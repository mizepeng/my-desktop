using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyDesktop.Core;
using MyDesktop.Models;
using MyDesktop.Native;
using MyDesktop.Services;
using static MyDesktop.Native.NativeMethods;

namespace MyDesktop.Views;

/// <summary>
/// 桌面上的一个分区窗口，挂在桌面层，支持拖放、右键菜单、卷起、吸附等。
/// 桌面分区只记录成员，展示桌面上被归入它的图标，文件始终留在桌面；映射分区展示任意一个文件夹的内容。
/// </summary>
internal partial class FenceWindow : Window
{
	const double TitleBarDip = 30;
	// 分区的边框粗细（Frame 的 BorderThickness）
	const double FrameBorderDip = 1;
	const double ResizeBorderDip = 5;
	const double SnapDistanceDip = 12;
	const double FadeMilliseconds = 180;
	// 毛玻璃在拖动开始时淡出、松手或换壁纸后淡入的时长
	const double BlurFadeOutMilliseconds = 100;
	const double BlurFadeInMilliseconds = 300;
	const double MinWidthDip = 120;
	// 离屏幕边缘这么近算贴着这条边，决定自动卷起方向
	const double DockDistanceDip = 24;
	// 松手时压住了别的分区，滑到空位的时长
	const double SlideMilliseconds = 180;

	static readonly BlurEffect TextShadowEffect = CreateShadow();
	// 调整大小时列数 × 行数提示：平时半透明黑底；两个方向都刚好装满时蓝底，只有一个方向刚好装满时那个数字用浅蓝色
	static readonly SolidColorBrush HintBackground = Frozen(Color.FromArgb(0xB3, 0x00, 0x00, 0x00));
	static readonly SolidColorBrush SnappedHintBackground = Frozen(Color.FromArgb(0xE6, 0x3B, 0x82, 0xF6));
	static readonly SolidColorBrush SnappedHintText = Frozen(Color.FromRgb(0x60, 0xA5, 0xFA));

	readonly FenceManager _manager;
	readonly ObservableCollection<FenceItem> _items = [];
	// 一键整理时正从桌面飞来的图标（完整解析名），飞到之前先不显示
	readonly HashSet<string> _arriving = new(StringComparer.OrdinalIgnoreCase);
	readonly DispatcherTimer _refreshTimer;
	readonly DispatcherTimer _collapseTimer;
	readonly DispatcherTimer _revealTimer;
	readonly DispatcherTimer _buttonsTimer;
	// 密码锁：解锁后鼠标离开分区一会儿就重新锁上
	readonly DispatcherTimer _relockTimer;
	// 上了密码锁的分区此刻是否已经输对密码、显示着内容
	bool _unlocked;
	// 刚解锁时鼠标还在密码框那边，给一点时间移回分区，过了这个时间鼠标仍不在分区上就重新锁上
	DateTime _relockGraceUntil;
	// 正在等密码框或 Windows Hello 验证框，这期间再点不重复弹
	bool _verifyingLock;
	IntPtr _hwnd;
	FileSystemWatcher? _watcher;

	/// <summary>
	/// 智能分区上次筛选的时间；按修改时间筛选的隔 SmartRefreshInterval 重新筛一次（见 CheckFolder）。
	/// </summary>
	DateTime _smartLoaded;

	static readonly TimeSpan SmartRefreshInterval = TimeSpan.FromMinutes(10);
	ScrollViewer? _scroller;
	Brush? _frameBorder;
	// 毛玻璃背景的画刷，开着毛玻璃且取到了壁纸时才有
	ImageBrush? _blurBrush;
	// 拖动或调整大小期间毛玻璃暂时淡出
	bool _blurHidden;
	// 背景效果是系统亚克力时垫在下面的窗口
	AcrylicBackdrop? _backdrop;
	bool _folderExisted;
	// 映射分区里进入的子文件夹；为空时显示映射的文件夹本身
	string? _subFolder;
	// 上一次点子文件夹路径里的某一级跳过去的时刻（Environment.TickCount64）：紧接着的第二下不算双击标题栏卷起
	long _crumbClickedAt;
	bool _allowClose;
	bool _tempExpanded;
	// 详细信息视图里名称列至少留的宽度，后三列拖动调整时至少留的宽度，类型、大小两列在 12 号字时的自动宽度
	const double DetailsNameMinWidth = 120;
	const double DetailsColumnMinWidth = 40;
	const double DetailsTypeWidth = 110;
	const double DetailsSizeWidth = 80;
	// 卷起、展开动画的裁剪区域，没在播时为 null
	RectangleGeometry? _rollClip;
	// 卷起、展开要挪窗口左上角时顶替显示的截图（见 MoveBehindStandIn）
	StandInWindow? _standIn;
	static readonly Duration RollDuration = TimeSpan.FromMilliseconds(180);
	bool _menuOpen;

	// 移动/缩放跟踪：按鼠标相对起点的绝对位移计算目标位置
	POINT _dragCursorStart;
	RECT _dragRectStart;
	RECT? _dragLastRect;
	bool _dragFinished;
	bool _inSizeMove;
	bool _heightResized;
	bool _widthResized;
	// 每次开始拖动加一，松手后的滑动发现它变了就停下
	int _slideVersion;
	// 拖动分区时鼠标所在的、松手就合并进去的分区标题栏
	FenceWindow? _mergeTarget;
	// 框选了多个分区后拖动其中一个：一起移动的其他分区和它们拖动前的位置
	List<(FenceWindow Window, RECT Start)> _companions = [];
	// 被框选中（边框标成蓝色）
	bool _fenceSelected;

	// 标签页：按住 Shift 拖动的标签、是否已拖出标题栏（松手就拆开）及拆开后位置的预览框
	FenceTab? _draggedTab;
	bool _tabDetaching;
	DrawFrameWindow? _detachPreview;
	// 拖着图标停留的别的标签，停够一会儿就切过去
	FenceWindow? _hoverTab;
	// 鼠标停留的别的标签（没拖东西），开了「悬停切换标签」时停够设定的时间就切过去
	FenceWindow? _mouseTab;
	readonly DispatcherTimer _mouseTabTimer;
	// 隐私模式：鼠标指着标题栏，标题露出；标签由模板按单个露出。切换标签时新标签接着露出鼠标下的标题、标签，
	// 鼠标没动就收不到 MouseEnter、MouseLeave，由定时器看鼠标是否还在原处（_carriedTab 是接着露出的那个标签）
	bool _titleRevealed;
	FrameworkElement? _carriedTab;
	readonly DispatcherTimer _titleRevealTimer;
	// 展开了完整名称的图标（选中的里面最后选中的那个）
	FenceItem? _expandedName;
	readonly DispatcherTimer _tabHoverTimer;

	// 标题栏当前摆在哪一侧、是否浮在内容上（隐藏标题栏时），没变时不重排布局
	RollEdge? _titleEdge;
	bool _titleFloating;
	// 隐藏标题栏的分区：标题栏现在浮出来了
	bool _titlePeek;
	// 隐藏标题栏时浮出来的标题栏用的背景：比平时的灰底不透明，盖在图标上也看得清
	Brush? _titleBackground;

	// 列表鼠标交互
	Point _pressPoint;
	FenceItem? _pressedItem;
	bool _deferSelection;
	bool _rubberBand;
	// 框选已越过拖动阈值、正在显示选框
	bool _rubberShown;
	// 按住的是右键：松开时弹出右键菜单
	bool _rubberRight;
	DrawFrameWindow? _marquee;
	HashSet<FenceItem> _rubberBase = [];

	// 拖入：本程序发起的拖动取其项目标识（系统图标没有文件路径）和其中的文件，外部拖动两者都是文件路径
	string[]? _dropKeys;
	string[] _dropFiles = [];
	bool _dropFromDesktop;
	bool _dragInside;
	int _dragVersion;
	int _insertIndex = -1;
	// 映射分区内筛选的输入（已经过 PinyinMatcher.NormalizeQuery），为空时不筛选
	string _filter = string.Empty;
	// 自由摆放时拖动经过、松手会放进去的格子
	(int Column, int Row)? _freeDropCell;
	readonly DropPreview _dropPreview = new();
	readonly ItemDropForwarder _forwarder = new();
	readonly ClickToRename _clickRename;

	public FenceWindow(FenceManager manager, FenceSettings model)
	{
		_manager = manager;
		Model = model;
		InitializeComponent();
		ItemsList.ItemsSource = _items;
		_clickRename = new ClickToRename(BeginRename, item => IsActive && ItemsList.SelectedItems.Count == 1 && ItemsList.SelectedItem == item);
		_titleRevealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
		_titleRevealTimer.Tick += TitleRevealTimer_Tick;
		TitleBar.MouseEnter += (_, _) => SetTitleRevealed(true);
		TitleBar.MouseLeave += (_, _) => SetTitleRevealed(false);
		ApplyPrivacy();
		Privacy.Changed += ApplyPrivacy;
		// 按在空白处时框选的处理会把事件标记为已处理，仍要收到它才能取消别处的选择
		ItemsList.AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(ItemsList_PreviewMouseDown), true);
		// 列表可用宽度变了（分区改大小）、出现或去掉滚动条（叠在内容上，不改变可用宽度，看内容和可视高度）时，详细信息视图重排各列
		ItemsList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
		{
			if (e.ViewportWidthChange != 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
			{
				UpdateDetailsColumns();
			}
		}));
		_refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
		_refreshTimer.Tick += (_, _) =>
		{
			_refreshTimer.Stop();
			RefreshItems();
		};
		_collapseTimer = new DispatcherTimer();
		ApplyCollapseDelay();
		_collapseTimer.Tick += CollapseTimer_Tick;
		_revealTimer = new DispatcherTimer();
		_revealTimer.Tick += RevealTimer_Tick;
		_buttonsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
		_buttonsTimer.Tick += (_, _) =>
		{
			_buttonsTimer.Stop();
			// 刚切换过来的标签在鼠标动之前收不到 MouseEnter，IsMouseOver 还是 false：鼠标实际还在分区上就过会儿再看
			if (!_menuOpen && !IsMouseOver && GetBounds().Contains(NativeMethods.GetCursorPos()))
			{
				_buttonsTimer.Start();
			}
			else if (!_menuOpen && !IsMouseOver)
			{
				ShowTitleButtons(false);
			}
		};
		_relockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
		_relockTimer.Tick += RelockTimer_Tick;
		ApplyPasswordLock();
		_tabHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
		_tabHoverTimer.Tick += (_, _) =>
		{
			_tabHoverTimer.Stop();
			if (_hoverTab is FenceWindow tab && _dragInside)
			{
				_hoverTab = null;
				_ = _manager.ActivateTabAsync(tab, false);
			}
		};
		_mouseTabTimer = new DispatcherTimer();
		_mouseTabTimer.Tick += (_, _) =>
		{
			_mouseTabTimer.Stop();
			var tab = _mouseTab;
			_mouseTab = null;
			// 按着鼠标时是在拖分区或标签，不切换
			if (tab != null && TitleBar.IsMouseOver && Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released)
			{
				_ = _manager.ActivateTabAsync(tab, false);
			}
		};
	}

	/// <summary>
	/// 标题栏上的一个标签，对应标签组里的一个分区。
	/// </summary>
	public sealed class FenceTab(FenceWindow window, bool isActive, bool isVertical, bool isFilled) : INotifyPropertyChanged
	{
		public event PropertyChangedEventHandler? PropertyChanged;

		public bool IsFilled => isFilled;

		public FenceWindow Window => window;

		public string Title => window.Model.Title;

		public string ToolTipText => $"{window.Model.Title}\n按住 Shift 拖动标签可以调整顺序，拖出标题栏就拆成独立分区";

		public string VerticalTitle => ToVerticalText(window.Model.Title);

		public bool IsActive => isActive;

		public bool IsVertical => isVertical;

		public bool IsPortal => window.Model.IsPortal;

		public ImageSource? FolderIcon => window.Model.IsPortal ? ShellIconLoader.FolderIcon : null;

		public bool IsPasswordLocked => window.Model.PasswordLocked;

		/// <summary>
		/// 隐私模式下这个标签的标题要打码：按标签所属分区的区域，不按显示着标签条的那个分区。
		/// </summary>
		public bool TitleObscured => Privacy.Current.For(Privacy.AreaOf(window.Model)).Titles;

		public string LockGlyph => window.IsLockedAway ? "\uE72E" : "\uE785";

		public string LockToolTip => window.IsLockedAway ? "验证后显示内容" : "立即锁上";

		/// <summary>
		/// 这个分区的密码锁状态变了，原地刷新对应标签上的锁图标，不重建整条标签。
		/// </summary>
		public void NotifyLockChanged()
		{
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPasswordLocked)));
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LockGlyph)));
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LockToolTip)));
		}

		public void NotifyPrivacyChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleObscured)));
	}

	public FenceSettings Model { get; }

	public IntPtr Handle => _hwnd;

	/// <summary>
	/// 亚克力窗口（没用系统亚克力时为 0），查层级问题用。
	/// </summary>
	public IntPtr BackdropHandle => _backdrop?.Handle ?? IntPtr.Zero;

	/// <summary>
	/// 桌面分区：成员是桌面上的项目，文件留在桌面；否则为映射分区。
	/// </summary>
	bool IsDesktopFence => !Model.IsPortal;

	/// <summary>
	/// 映射分区当前显示的文件夹：在分区里进入子文件夹后是该子文件夹，否则是映射的文件夹。
	/// </summary>
	string CurrentFolder => _subFolder ?? Model.FolderPath;

	/// <summary>
	/// 当前显示的内容要按哪个条件筛选：智能分区的顶层，以及开了「子文件夹里也筛选」时的子文件夹；其余为 null，和映射分区一样显示全部。
	/// </summary>
	SmartFilter? ActiveSmart => _subFolder == null || Model.Smart?.FilterSubfolders == true ? Model.Smart : null;

	/// <summary>
	/// 正在重命名其中的项目（自动整理会等改完名再处理）。
	/// </summary>
	public bool IsRenaming => _items.Any(i => i.IsRenaming);

	AppSettings Settings => _manager.Settings;

	// 开着的不透明度对话框（见 PickOpacity），同一个分区只开一个
	OpacityDialog? _opacityDialog;

	double ScaleFactor => VisualTreeHelper.GetDpi(this).DpiScaleX;

	bool IsCollapsed => Model.RolledUp && !_tempExpanded;

	/// <summary>
	/// 卷起后连标题栏也藏起来：分区单独设置优先，为空时跟随全局默认。
	/// </summary>
	bool AutoHides => !_peekReveal && ((Model.AutoHide ?? Settings.AutoHide) || !ShowsTitleBar);

	// 速览期间：隐藏的标题栏、卷起后藏起来的分区都露出来，免得忘了位置就再也找不到（Max 要求）
	bool _peekReveal;

	/// <summary>
	/// 进入或退出速览（FenceManager.StartPeek、EndPeek）：露出或重新藏起标题栏和自动隐藏的分区。
	/// </summary>
	public void SetPeekReveal(bool reveal)
	{
		if (_peekReveal == reveal)
		{
			return;
		}
		_peekReveal = reveal;
		UpdateRollVisuals();
	}

	/// <summary>
	/// 展开时显示标题栏（分区单独设置优先，为空时跟随全局）。不显示时卷起后也一起藏起来（见 AutoHides）。
	/// </summary>
	bool ShowsTitleBar => _peekReveal || (Model.ShowTitleBar ?? Settings.ShowTitleBars);

	/// <summary>
	/// 展开时不显示标题栏（分区单独设置优先，为空时跟随全局）：标题栏平时藏着，内容占满分区，鼠标移到标题栏那一条时浮在内容上面。
	/// 卷起时（包括悬停临时展开）照常显示收起的那一条。
	/// </summary>
	bool FloatsTitleBar => !ShowsTitleBar && !Model.RolledUp;

	/// <summary>
	/// 现在是否处于藏起来的状态（收起动画播完、只剩看不见的那一条）。
	/// </summary>
	bool _autoHidden;

	/// <summary>
	/// 自由摆放：只在图标视图、映射分区的顶层（和自定义顺序一样只记映射的文件夹本身）起作用。
	/// </summary>
	bool UsesFreeLayout => Model.FreeLayout && Model.View == FenceView.Icons && _subFolder == null && _filter.Length == 0;

	IconSizeMode EffectiveIconSize => Model.IconSize ?? Settings.DefaultIconSize;

	/// <summary>
	/// 图标视图里是否显示名称：分区单独设置过的用自己的，否则跟随全局设置。
	/// </summary>
	bool ShowIconNames => Model.ShowIconNames ?? Settings.ShowIconNames;

	double IconDip => Model.View == FenceView.Icons ? EffectiveIconSize.ToDip() : Appearance.ListIconDip;

	public IReadOnlyList<FenceItem> Items => _items;

	public List<FenceItem> SelectedItems => ItemsList.SelectedItems.Cast<FenceItem>().ToList();

	public bool HasSelection => ItemsList.SelectedItems.Count > 0;

	static bool IsAdditive => (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;

	#region 生命周期

	public void ShowOnDesktop()
	{
		new WindowInteropHelper(this).EnsureHandle();
		double scale = ScaleFactor;
		if (Model.Width < 60)
		{
			Model.Width = (int)(340 * scale);
		}
		if (Model.Height < 60)
		{
			Model.Height = (int)(240 * scale);
		}
		// 没卷起的分区按当前位置定标题栏在哪一侧，卷起的沿用保存的
		if (!Model.RolledUp)
		{
			Model.RollEdge = Model.RollDirection ?? AutoRollEdge(ExpandedRect);
		}
		UpdateTitle();
		ApplyFonts();
		ApplyAppearance();
		ApplyViewMode();
		// 首次定位若跨越不同 DPI 的显示器，WPF 会按新 DPI 缩放窗口，第二次把尺寸校正回保存的物理像素
		ApplyBounds();
		ApplyBounds();
		// 标签组里没显示的标签照常加载内容，只是不显示
		if (!_manager.IsHiddenTab(this))
		{
			Show();
			PlaceAboveDesktop();
		}
		OnFolderChanged();
	}

	protected override void OnSourceInitialized(EventArgs e)
	{
		base.OnSourceInitialized(e);
		_hwnd = new WindowInteropHelper(this).Handle;
		HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
		// 去掉 WPF 为隐藏任务栏按钮而设置的隐藏所有者：所有者会约束层级；任务栏与 Alt+Tab 由 WS_EX_TOOLWINDOW 隐藏
		SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
		long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
		SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr((exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW));
		long style = GetWindowLongPtr(_hwnd, GWL_STYLE).ToInt64();
		SetWindowLongPtr(_hwnd, GWL_STYLE, new IntPtr(style & ~(WS_MINIMIZEBOX | WS_MAXIMIZEBOX)));
		IsVisibleChanged += (_, _) =>
		{
			// 先记下展开置顶再摆亚克力，免得亚克力按平时的规则落到桌面层、再被提上来闪一下
			if (IsVisible && _tempExpanded)
			{
				SyncExpandedZOrder();
				UpdateBackdrop();
			}
			else
			{
				UpdateBackdrop();
				SyncExpandedZOrder();
			}
		};
		UpdateAcrylic();
	}

	public void CloseForReal()
	{
		_allowClose = true;
		StopWatcher();
		_clickRename.Cancel();
		_tempExpanded = false;
		// 关掉之前先退出悬停展开的置顶，别把已销毁的窗口留在置顶名单里
		SyncExpandedZOrder(deferCollapse: false);
		_standIn?.Dispose();
		_backdrop?.Dispose();
		_refreshTimer.Stop();
		_collapseTimer.Stop();
		_revealTimer.Stop();
		_buttonsTimer.Stop();
		_tabHoverTimer.Stop();
		_mouseTabTimer.Stop();
		_detachPreview?.Dispose();
		_marquee?.Dispose();
		CloseOpacityDialog();
		Close();
	}

	protected override void OnClosing(CancelEventArgs e)
	{
		// Alt+F4 等途径不能关掉分区，只有删除分区或退出程序时才真正关闭
		if (!_allowClose)
		{
			e.Cancel = true;
		}
		base.OnClosing(e);
	}

	protected override void OnClosed(EventArgs e)
	{
		base.OnClosed(e);
		Privacy.Changed -= ApplyPrivacy;
		_titleRevealTimer.Stop();
		StopWatcher();
		if (!_allowClose)
		{
			_manager.OnWindowLost(this);
		}
	}

	public void PlaceAboveDesktop()
	{
		if (_hwnd != IntPtr.Zero)
		{
			DesktopHost.PlaceAboveDesktop(_hwnd);
		}
	}

	public RECT GetBounds() => GetWindowRect(_hwnd);

	/// <summary>
	/// 散放图标排布时要避开的范围（物理像素）：按保存的位置和尺寸，卷起时只算收在边上的那一条，不受悬停临时展开影响。
	/// </summary>
	public RECT GetLayoutBounds() => LayoutBoundsOf(ExpandedRect);

	/// <summary>
	/// 展开范围是 expanded 时占的范围：卷起时只算收起的那一条（与 GetLayoutBounds 相同）。
	/// </summary>
	public RECT LayoutBoundsOf(RECT expanded) => Model.RolledUp ? CollapsedRect(expanded) : expanded;

	/// <summary>
	/// 标题栏在屏幕上的范围（物理像素），拖动别的分区到这里松手就合并成标签页。
	/// </summary>
	public RECT TitleBarRect() => ItemOps.ScreenRect(TitleBar);

	#endregion

	#region 窗口消息：置底、缩放边框、吸附

	IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		if (ShellContextMenu.TryHandleMenuMessage(msg, wParam, lParam, out var menuResult))
		{
			handled = true;
			return menuResult;
		}
		switch (msg)
		{
			case WM_WINDOWPOSCHANGING:
			{
				KeepDragResult(lParam);
				DesktopHost.KeepAboveDesktop(hwnd, lParam);
				break;
			}
			case WM_WINDOWPOSCHANGED:
			{
				UpdateBlurViewbox();
				UpdateBackdrop();
				break;
			}
			case WM_ENTERSIZEMOVE:
			{
				_slideVersion++;
				// 拖动、调整大小时盖住旁边的分区
				_manager.BringToFront(this);
				_dragCursorStart = NativeMethods.GetCursorPos();
				_dragRectStart = GetBounds();
				_dragLastRect = null;
				_companions = _manager.MoveCompanions(this).Select(w => (w, w.GetBounds())).ToList();
				_dragFinished = false;
				_inSizeMove = true;
				_heightResized = false;
				_widthResized = false;
				break;
			}
			case WM_NCHITTEST:
			{
				int hit = HitTestResizeBorder(lParam);
				if (hit != 0)
				{
					handled = true;
					return new IntPtr(hit);
				}
				break;
			}
			case WM_SYSCOMMAND:
			{
				int command = (int)wParam & 0xFFF0;
				if (command == SC_MINIMIZE || command == SC_MAXIMIZE || command == SC_CLOSE)
				{
					handled = true;
				}
				break;
			}
			case WM_MOVING:
			{
				HideBlurWhileMoving();
				// 鼠标停在别的分区标题栏上时，松手就合并成标签页；几个分区一起移动时不合并
				SetMergeTarget(_companions.Count == 0 ? _manager.MergeTargetAt(this, NativeMethods.GetCursorPos()) : null);
				if (Settings.SnapToEdges)
				{
					SnapMoving(lParam);
					MoveCompanionsWith(lParam);
					handled = true;
					return new IntPtr(1);
				}
				MoveCompanionsWith(lParam);
				break;
			}
			case WM_SIZING:
			{
				HideBlurWhileMoving();
				_heightResized |= (int)wParam is not (WMSZ_LEFT or WMSZ_RIGHT);
				_widthResized |= (int)wParam is not (WMSZ_TOP or WMSZ_BOTTOM);
				var grid = GridSizes();
				// 不吸附时也要接管：被拖动的边要止于相邻分区
				SnapSizing((int)wParam, lParam, grid);
				ShowGridHint(Marshal.PtrToStructure<RECT>(lParam), grid);
				handled = true;
				return new IntPtr(1);
			}
			case WM_EXITSIZEMOVE:
			{
				GridHint.Visibility = Visibility.Collapsed;
				_dragFinished = true;
				// 等系统的拖动循环完全结束后再收尾
				Dispatcher.InvokeAsync(FinishMoveSize, DispatcherPriority.Input);
				break;
			}
		}
		return IntPtr.Zero;
	}

	int HitTestResizeBorder(IntPtr lParam)
	{
		if (Model.Locked)
		{
			return 0;
		}
		long value = lParam.ToInt64();
		int x = unchecked((short)(value & 0xFFFF));
		int y = unchecked((short)((value >> 16) & 0xFFFF));
		var rect = GetWindowRect(_hwnd);
		int border = (int)Math.Ceiling(ResizeBorderDip * ScaleFactor);
		// 收起后只能顺着那一条的长边方向调整大小
		bool lengthwiseOnly = IsCollapsed;
		bool vertical = IsVerticalRoll;
		bool left = !(lengthwiseOnly && vertical) && x < rect.Left + border;
		bool right = !(lengthwiseOnly && vertical) && x >= rect.Right - border;
		bool top = !(lengthwiseOnly && !vertical) && y < rect.Top + border;
		bool bottom = !(lengthwiseOnly && !vertical) && y >= rect.Bottom - border;
		// 标题栏那一侧贴着屏幕边缘时，那条边不当作调整大小的边：鼠标顶到屏幕边缘时要点得到标题栏和标签
		// （原来这几个像素是调整大小的区域，实测）；贴着屏幕边缘本来也拉不出去，要调大小拖另外几条边
		var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
		if (GetMonitorInfo(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST), ref info))
		{
			var screen = info.rcMonitor;
			switch (Model.RollEdge)
			{
				case RollEdge.Top:
					top &= rect.Top > screen.Top;
					break;
				case RollEdge.Bottom:
					bottom &= rect.Bottom < screen.Bottom;
					break;
				case RollEdge.Left:
					left &= rect.Left > screen.Left;
					break;
				case RollEdge.Right:
					right &= rect.Right < screen.Right;
					break;
			}
		}
		if (top)
		{
			return left ? HTTOPLEFT : right ? HTTOPRIGHT : HTTOP;
		}
		if (bottom)
		{
			return left ? HTBOTTOMLEFT : right ? HTBOTTOMRIGHT : HTBOTTOM;
		}
		return left ? HTLEFT : right ? HTRIGHT : 0;
	}

	sealed class SnapLines
	{
		public readonly List<int> Left = [];
		public readonly List<int> Right = [];
		public readonly List<int> Top = [];
		public readonly List<int> Bottom = [];
	}

	/// <summary>
	/// 收集吸附线：所在显示器工作区边缘，以及相邻分区的对齐线与留缝邻接线。
	/// </summary>
	SnapLines CollectSnapLines(RECT rect)
	{
		var lines = new SnapLines();
		var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST));
		lines.Left.Add(work.Left);
		lines.Right.Add(work.Right);
		lines.Top.Add(work.Top);
		lines.Bottom.Add(work.Bottom);
		int gap = (int)Math.Round(Settings.SnapGap * ScaleFactor);
		int near = (int)(SnapDistanceDip * ScaleFactor);
		foreach (var other in _manager.Windows)
		{
			// 一起移动的分区不当作吸附对象，免得跟着自己的同伴抖动
			if (other == this || !other.IsVisible || _companions.Any(c => c.Window == other))
			{
				continue;
			}
			var o = other.GetBounds();
			// 只与另一方向上重叠或挨得很近的分区对齐，避免被远处分区的延长线"吸住"
			if (rect.Top < o.Bottom + near && o.Top < rect.Bottom + near)
			{
				lines.Left.Add(o.Left);
				lines.Left.Add(o.Right + gap);
				lines.Right.Add(o.Right);
				lines.Right.Add(o.Left - gap);
			}
			if (rect.Left < o.Right + near && o.Left < rect.Right + near)
			{
				lines.Top.Add(o.Top);
				lines.Top.Add(o.Bottom + gap);
				lines.Bottom.Add(o.Bottom);
				lines.Bottom.Add(o.Top - gap);
			}
		}
		return lines;
	}

	/// <summary>
	/// 系统按「上一次结果 + 鼠标增量」推算新位置，被吸附改写掉的位移会丢失，窗口因此被粘住拖不走；
	/// 这里改按鼠标相对拖动起点的绝对位移计算，越过吸附距离后自然脱离。
	/// </summary>
	void SnapMoving(IntPtr lParam)
	{
		var proposed = Marshal.PtrToStructure<RECT>(lParam);
		var cursor = NativeMethods.GetCursorPos();
		int left = _dragRectStart.Left + cursor.X - _dragCursorStart.X;
		int top = _dragRectStart.Top + cursor.Y - _dragCursorStart.Y;
		var rect = new RECT(left, top, left + proposed.Width, top + proposed.Height);
		var lines = CollectSnapLines(rect);
		int threshold = (int)(SnapDistanceDip * ScaleFactor);
		int dx = Closer(Snap(rect.Left, lines.Left, threshold), Snap(rect.Right, lines.Right, threshold));
		int dy = Closer(Snap(rect.Top, lines.Top, threshold), Snap(rect.Bottom, lines.Bottom, threshold));
		rect = new RECT(rect.Left + dx, rect.Top + dy, rect.Right + dx, rect.Bottom + dy);
		Marshal.StructureToPtr(rect, lParam, false);
		_dragLastRect = rect;
	}

	/// <summary>
	/// 与移动同理，被拖动的边按鼠标相对起点的绝对位移计算后再吸附，最后止于相邻分区。
	/// </summary>
	void SnapSizing(int edge, IntPtr lParam, (List<int> Widths, List<int> Heights) grid)
	{
		var rect = Marshal.PtrToStructure<RECT>(lParam);
		var cursor = NativeMethods.GetCursorPos();
		int dx = cursor.X - _dragCursorStart.X;
		int dy = cursor.Y - _dragCursorStart.Y;
		bool left = edge is WMSZ_LEFT or WMSZ_TOPLEFT or WMSZ_BOTTOMLEFT;
		bool right = edge is WMSZ_RIGHT or WMSZ_TOPRIGHT or WMSZ_BOTTOMRIGHT;
		bool top = edge is WMSZ_TOP or WMSZ_TOPLEFT or WMSZ_TOPRIGHT;
		bool bottom = edge is WMSZ_BOTTOM or WMSZ_BOTTOMLEFT or WMSZ_BOTTOMRIGHT;
		if (left)
		{
			rect.Left = _dragRectStart.Left + dx;
		}
		if (right)
		{
			rect.Right = _dragRectStart.Right + dx;
		}
		if (top)
		{
			rect.Top = _dragRectStart.Top + dy;
		}
		if (bottom)
		{
			rect.Bottom = _dragRectStart.Bottom + dy;
		}
		var lines = Settings.SnapToEdges ? CollectSnapLines(rect) : new SnapLines();
		if (Settings.SnapToGrid && !IsCollapsed)
		{
			// 按图标整行、整列吸附：候选尺寸换算成被拖动那条边的位置
			lines.Left.AddRange(grid.Widths.Select(w => rect.Right - w));
			lines.Right.AddRange(grid.Widths.Select(w => rect.Left + w));
			lines.Top.AddRange(grid.Heights.Select(h => rect.Bottom - h));
			lines.Bottom.AddRange(grid.Heights.Select(h => rect.Top + h));
		}
		int threshold = (int)(SnapDistanceDip * ScaleFactor);
		if (left)
		{
			rect.Left += Snap(rect.Left, lines.Left, threshold) ?? 0;
		}
		if (right)
		{
			rect.Right += Snap(rect.Right, lines.Right, threshold) ?? 0;
		}
		if (top)
		{
			rect.Top += Snap(rect.Top, lines.Top, threshold) ?? 0;
		}
		if (bottom)
		{
			rect.Bottom += Snap(rect.Bottom, lines.Bottom, threshold) ?? 0;
		}
		int minWidth = (int)Math.Ceiling(MinWidth * ScaleFactor);
		int minHeight = (int)Math.Ceiling(MinHeight * ScaleFactor);
		if (rect.Width < minWidth)
		{
			if (left)
			{
				rect.Left = rect.Right - minWidth;
			}
			else
			{
				rect.Right = rect.Left + minWidth;
			}
		}
		if (rect.Height < minHeight)
		{
			if (top)
			{
				rect.Top = rect.Bottom - minHeight;
			}
			else
			{
				rect.Bottom = rect.Top + minHeight;
			}
		}
		// 卷起的分区只占收起的那一条，窗口却可能是悬停展开的样子，松手后再统一处理重叠
		if (!Model.RolledUp)
		{
			StopAtNeighbors(ref rect, left, right, top, bottom);
		}
		Marshal.StructureToPtr(rect, lParam, false);
		_dragLastRect = rect;
	}

	/// <summary>
	/// 分区之间不重叠：调整大小时被拖动的边碰到相邻分区就停住（留出吸附间距），最多退回拖动前的位置；
	/// 拖动前就与之重叠的分区不管。同时压住一个分区的两条边时，退回得少的那条停住。
	/// </summary>
	void StopAtNeighbors(ref RECT rect, bool left, bool right, bool top, bool bottom)
	{
		var start = _dragRectStart;
		int gap = (int)Math.Round(Settings.SnapGap * ScaleFactor);
		foreach (var other in _manager.Windows)
		{
			var o = other.GetLayoutBounds();
			if (other == this || o.IntersectsWith(start) || !o.Inflate(gap).IntersectsWith(rect))
			{
				continue;
			}
			// 各条边需要退回多少，只算朝这个分区伸过去的边
			int pullRight = right && o.Left >= start.Right ? rect.Right - Math.Max(start.Right, o.Left - gap) : 0;
			int pullLeft = left && o.Right <= start.Left ? Math.Min(start.Left, o.Right + gap) - rect.Left : 0;
			int pullBottom = bottom && o.Top >= start.Bottom ? rect.Bottom - Math.Max(start.Bottom, o.Top - gap) : 0;
			int pullTop = top && o.Bottom <= start.Top ? Math.Min(start.Top, o.Bottom + gap) - rect.Top : 0;
			int pull = new[] { pullRight, pullLeft, pullBottom, pullTop }.Where(p => p > 0).DefaultIfEmpty(0).Min();
			if (pull == 0)
			{
				continue;
			}
			if (pull == pullRight)
			{
				rect.Right -= pull;
			}
			else if (pull == pullLeft)
			{
				rect.Left += pull;
			}
			else if (pull == pullBottom)
			{
				rect.Bottom -= pull;
			}
			else
			{
				rect.Top += pull;
			}
		}
	}

	/// <summary>
	/// 刚好容纳整数行、整数列图标时的窗口宽高（物理像素），按当前实际布局计算，超出现有内容的部分按行高/列宽外推。
	/// </summary>
	(List<int> Widths, List<int> Heights) GridSizes()
	{
		var widths = new List<int>();
		var heights = new List<int>();
		var containers = Enumerable.Range(0, _items.Count)
				.Select(i => ItemsList.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem)
				.OfType<ListBoxItem>()
				.Where(c => c.IsVisible)
				.ToList();
		if (containers.Count == 0 || VisualTreeHelper.GetParent(containers[0]) is not Panel panel)
		{
			return (widths, heights);
		}
		_scroller ??= FindDescendant<ScrollViewer>(ItemsList);
		if (_scroller == null)
		{
			return (widths, heights);
		}
		double scale = ScaleFactor;
		var rect = GetBounds();
		var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST));
		// 窗口外框（边框、标题栏、列表内边距、出现时的竖向滚动条）按当前实际布局量出：
		// 非整数缩放下边框会被取整得更宽，按固定数值算会少零点几像素，刚好装下时也会冒出滚动条
		double chromeWidth = ActualWidth - _scroller.ViewportWidth;
		double chromeHeight = ActualHeight - _scroller.ViewportHeight;
		// 向上取整，窗口宁可多一点也不能比内容小（减去的小量用于抵消浮点误差）
		int ToPixels(double dip) => (int)Math.Ceiling(dip * scale - 0.01);

		var slots = containers.Select(c =>
		{
			var bounds = c.TransformToAncestor(panel).TransformBounds(new Rect(c.RenderSize));
			var margin = c.Margin;
			return new Rect(bounds.Left - margin.Left, bounds.Top - margin.Top, bounds.Width + margin.Left + margin.Right, bounds.Height + margin.Top + margin.Bottom);
		}).ToList();
		var rowBottoms = slots.GroupBy(s => Math.Round(s.Top)).OrderBy(g => g.Key).Select(g => g.Max(s => s.Bottom)).ToList();
		double rowHeight = rowBottoms[0];
		for (double bottom = rowBottoms[^1] + rowHeight; (chromeHeight + bottom) * scale <= work.Height; bottom += rowHeight)
		{
			rowBottoms.Add(bottom);
		}
		heights.AddRange(rowBottoms.Select(b => ToPixels(chromeHeight + b)));

		// 列表视图只有一列，不按列吸附
		if (Model.View == FenceView.Icons)
		{
			double columnWidth = slots[0].Width;
			for (int n = 1; (chromeWidth + n * columnWidth) * scale <= work.Width; n++)
			{
				widths.Add(ToPixels(chromeWidth + n * columnWidth));
			}
		}
		return (widths, heights);
	}

	/// <summary>
	/// 调整大小时在分区中央显示装得下的列数 × 行数（列表视图只显示行数）：两个方向都刚好装满整列、整行时整个提示变蓝，
	/// 只有一个方向刚好装满时只把那个数字标成蓝色。
	/// </summary>
	void ShowGridHint(RECT rect, (List<int> Widths, List<int> Heights) grid)
	{
		if (IsCollapsed || grid.Heights.Count == 0)
		{
			GridHint.Visibility = Visibility.Collapsed;
			return;
		}
		// 留 1 像素余量，避免换算取整让刚好吸附到的尺寸少算一行
		int rows = grid.Heights.Count(h => h <= rect.Height + 1);
		int columns = grid.Widths.Count(w => w <= rect.Width + 1);
		bool list = Model.View != FenceView.Icons;
		bool rowsFit = grid.Heights.Any(h => Math.Abs(h - rect.Height) <= 1);
		// 列表视图只有一列，只看行
		bool columnsFit = list || grid.Widths.Any(w => Math.Abs(w - rect.Width) <= 1);
		bool allFit = rowsFit && columnsFit;
		GridHint.Background = allFit ? SnappedHintBackground : HintBackground;
		GridHintText.Inlines.Clear();
		if (!list)
		{
			GridHintText.Inlines.Add(HintRun(columns.ToString(), columnsFit && !allFit));
			GridHintText.Inlines.Add(new Run(" × "));
		}
		GridHintText.Inlines.Add(HintRun(list ? $"{rows} 行" : rows.ToString(), rowsFit && !allFit));
		GridHint.Visibility = Visibility.Visible;
	}

	/// <summary>
	/// 提示里的一个数字，这个方向刚好装满时标成蓝色。
	/// </summary>
	static Run HintRun(string text, bool fits) => fits ? new Run(text) { Foreground = SnappedHintText } : new Run(text);

	/// <summary>
	/// 拖动或缩放结束时，系统会按鼠标位置再定位一次而忽略最后的吸附结果，这里改回拖动中最后显示的位置；
	/// 按 Esc 取消（回到起点）时不干预。
	/// </summary>
	void KeepDragResult(IntPtr lParam)
	{
		if (!_dragFinished || _dragLastRect is not RECT last)
		{
			return;
		}
		var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
		bool moved = (pos.flags & SWP_NOMOVE) == 0 && (pos.x != last.Left || pos.y != last.Top);
		bool resized = (pos.flags & SWP_NOSIZE) == 0 && (pos.cx != last.Width || pos.cy != last.Height);
		bool atStartPosition = (pos.flags & SWP_NOMOVE) != 0 || (pos.x == _dragRectStart.Left && pos.y == _dragRectStart.Top);
		bool atStartSize = (pos.flags & SWP_NOSIZE) != 0 || (pos.cx == _dragRectStart.Width && pos.cy == _dragRectStart.Height);
		if ((!moved && !resized) || (atStartPosition && atStartSize))
		{
			return;
		}
		pos.x = last.Left;
		pos.y = last.Top;
		pos.cx = last.Width;
		pos.cy = last.Height;
		pos.flags &= ~(SWP_NOMOVE | SWP_NOSIZE);
		Marshal.StructureToPtr(pos, lParam, false);
	}

	/// <summary>
	/// 几个分区一起移动：其余分区跟着拖动的分区挪同样的距离（按拖动前的位置算，不累积误差）。
	/// </summary>
	void MoveCompanionsWith(IntPtr lParam)
	{
		if (_companions.Count == 0)
		{
			return;
		}
		var rect = Marshal.PtrToStructure<RECT>(lParam);
		int dx = rect.Left - _dragRectStart.Left;
		int dy = rect.Top - _dragRectStart.Top;
		foreach (var (window, start) in _companions)
		{
			window.MoveAlong(start.Left + dx, start.Top + dy);
		}
	}

	/// <summary>
	/// 跟着别的分区一起移动到 (left, top)：移动期间毛玻璃先淡出，和自己被拖动时一样。
	/// </summary>
	public void MoveAlong(int left, int top)
	{
		// 正在滑向空位时被带着一起移动：停下滑动，免得滑动和拖动抢着摆位置
		_slideVersion++;
		HideBlurWhileMoving();
		SetWindowPos(_hwnd, IntPtr.Zero, left, top, 0, 0, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSIZE);
	}

	/// <summary>
	/// 一起移动结束，记下各分区的新位置：按 Esc 取消时（拖动的分区回到了原处）其余分区跟着回去；
	/// 移动后整组保持相对位置避开别的分区（FenceManager.FindFreeOffset），压住了别的分区或跑出了工作区时一起滑到最近的空位，
	/// 放不下时一起滑回拖动前的位置，和单个分区一样（见 SaveAndAvoidOverlap）。本分区滑动途中又被拖动时返回 false，由那一次收尾。
	/// </summary>
	async Task<bool> FinishCompanions()
	{
		var companions = _companions;
		_companions = [];
		var bounds = GetBounds();
		bool cancelled = bounds.Equals(_dragRectStart);
		bool moved = !cancelled && bounds.Width == _dragRectStart.Width && bounds.Height == _dragRectStart.Height;
		(int X, int Y)? offset = (0, 0);
		if (moved)
		{
			// 整组现在占的范围：各分区保存的位置还是拖动前的，按各自实际挪过的距离平移
			var windows = companions.Select(c => c.Window).Prepend(this).ToList();
			var layouts = companions.Select(c => c.Window.GetLayoutBounds().Offset(c.Window.GetBounds().Left - c.Start.Left, c.Window.GetBounds().Top - c.Start.Top))
					.Prepend(GetLayoutBounds().Offset(bounds.Left - _dragRectStart.Left, bounds.Top - _dragRectStart.Top)).ToList();
			offset = _manager.FindFreeOffset(windows, layouts);
		}
		if (offset is { X: 0, Y: 0 })
		{
			foreach (var (window, start) in companions)
			{
				if (cancelled)
				{
					window.MoveAlong(start.Left, start.Top);
				}
				window.EndMoveAlong(!cancelled);
			}
			SaveBounds();
			return true;
		}
		var slides = companions.Select(c => c.Window.SlideAlong(offset is { } d ? c.Window.GetBounds().Offset(d.X, d.Y) : c.Start)).ToList();
		var leader = SlideTo(offset is { } o ? bounds.Offset(o.X, o.Y) : _dragRectStart);
		await Task.WhenAll(slides.Append(leader));
		if (!await leader)
		{
			return false;
		}
		SaveBounds();
		return true;
	}

	/// <summary>
	/// 一起移动结束后跟着整组滑到 target（物理像素）再记下位置；滑动途中被拖动时停下，由那一次收尾。
	/// </summary>
	public async Task SlideAlong(RECT target)
	{
		if (await SlideTo(target))
		{
			EndMoveAlong(true);
		}
	}

	public void EndMoveAlong(bool save)
	{
		// 自己拖动后滑向空位的途中被别的分区带着一起移动时，自己那次拖动没有收尾（见 FinishMoveSize），到这里才结束
		_inSizeMove = false;
		if (save)
		{
			SaveBounds();
		}
		ShowBlurAfterMoving();
	}

	/// <summary>
	/// 被框选中或取消：边框标成蓝色。
	/// </summary>
	public void SetFenceSelected(bool selected)
	{
		_fenceSelected = selected;
		SetDropHighlight(false);
	}

	async void FinishMoveSize()
	{
		// 系统若在 WM_EXITSIZEMOVE 之前就做了最终定位，这里补一次校正（取消拖动、回到起点的情况除外）
		if (_dragLastRect is RECT last)
		{
			var current = GetBounds();
			bool atLast = current.Left == last.Left && current.Top == last.Top && current.Width == last.Width && current.Height == last.Height;
			bool atStart = current.Left == _dragRectStart.Left && current.Top == _dragRectStart.Top
					&& current.Width == _dragRectStart.Width && current.Height == _dragRectStart.Height;
			if (!atLast && !atStart)
			{
				SetWindowPos(_hwnd, IntPtr.Zero, last.Left, last.Top, last.Width, last.Height, SWP_NOZORDER | SWP_NOACTIVATE);
			}
		}
		_dragLastRect = null;
		_dragFinished = false;
		var mergeTarget = _mergeTarget;
		SetMergeTarget(null);
		bool together = _companions.Count > 0;
		// 松手时鼠标在别的分区标题栏上：合并成标签页（按 Esc 取消、回到原处时不合并）；几个分区一起移动时不会合并
		if (mergeTarget != null && !GetBounds().Equals(_dragRectStart))
		{
			await _manager.MergeAsync(this, mergeTarget);
		}
		else if (together)
		{
			// 几个分区一起移动时保持相对位置，整组一起收进屏幕、避开别的分区
			if (!await FinishCompanions())
			{
				// 滑动途中又被拖动，由那一次收尾
				return;
			}
		}
		else if (!await SaveAndAvoidOverlap())
		{
			// 滑动途中又开始拖动，由那一次收尾
			return;
		}
		_inSizeMove = false;
		_heightResized = false;
		_widthResized = false;
		ShowBlurAfterMoving();
		// 悬停展开时调整完大小，鼠标若已移出，按正常节奏收起
		if (_tempExpanded)
		{
			RestartTimer(_collapseTimer);
		}
	}

	/// <summary>
	/// 保存拖动结果。移动（不是调整大小）后跑出屏幕或压在任务栏下面时，先收进所在显示器的工作区（FenceManager.PullIntoWorkArea）；
	/// 分区之间不重叠：松手时压住了别的分区，滑到最近的空位，所在屏幕上放不下时滑回拖动前的位置；
	/// 只单击标题栏、没有移动时不动，原本就重叠的旧布局等下次拖动时再处理。滑动途中又开始拖动时返回 false。
	/// </summary>
	async Task<bool> SaveAndAvoidOverlap()
	{
		SaveBounds();
		var bounds = GetBounds();
		if (bounds.Equals(_dragRectStart))
		{
			return true;
		}
		var layout = GetLayoutBounds();
		bool moved = bounds.Width == _dragRectStart.Width && bounds.Height == _dragRectStart.Height;
		var wanted = moved && FenceManager.PullIntoWorkArea(layout) is RECT pulled ? pulled : layout;
		var target = _manager.FindFreeSpot(this, wanted) is RECT spot
				? new RECT(bounds.Left + spot.Left - layout.Left, bounds.Top + spot.Top - layout.Top, bounds.Right + spot.Left - layout.Left, bounds.Bottom + spot.Top - layout.Top)
				: _dragRectStart;
		if (target.Equals(bounds))
		{
			return true;
		}
		if (!await SlideTo(target))
		{
			return false;
		}
		SaveBounds();
		return true;
	}

	/// <summary>
	/// 先快后慢地滑到 target（物理像素）；途中又开始拖动或分区被删除时停下，返回 false。
	/// </summary>
	public async Task<bool> SlideTo(RECT target)
	{
		int version = ++_slideVersion;
		var from = GetBounds();
		var clock = Stopwatch.StartNew();
		while (true)
		{
			double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / SlideMilliseconds);
			double k = 1 - Math.Pow(1 - t, 3);
			int Lerp(int a, int b) => a + (int)Math.Round((b - a) * k);
			int left = Lerp(from.Left, target.Left);
			int top = Lerp(from.Top, target.Top);
			SetWindowPos(_hwnd, IntPtr.Zero, left, top, Lerp(from.Right, target.Right) - left, Lerp(from.Bottom, target.Bottom) - top, SWP_NOZORDER | SWP_NOACTIVATE);
			if (t >= 1)
			{
				return true;
			}
			await FlyingIcon.NextFrame();
			if (version != _slideVersion || _allowClose)
			{
				return false;
			}
		}
	}

	static int? Snap(int edge, List<int> lines, int threshold)
	{
		int? best = null;
		foreach (var line in lines)
		{
			int delta = line - edge;
			if (Math.Abs(delta) <= threshold && (best == null || Math.Abs(delta) < Math.Abs(best.Value)))
			{
				best = delta;
			}
		}
		return best;
	}

	static int Closer(int? a, int? b)
	{
		if (a is int x && (b is not int y || Math.Abs(x) <= Math.Abs(y)))
		{
			return x;
		}
		return b ?? 0;
	}

	void SaveBounds()
	{
		var rect = GetBounds();
		if (Model.RolledUp)
		{
			SaveRolledBounds(rect);
		}
		else
		{
			Model.X = rect.Left;
			Model.Y = rect.Top;
			Model.Width = rect.Width;
			Model.Height = rect.Height;
			// 标题栏随新位置换到贴着的那一侧
			var edge = Model.RollDirection ?? AutoRollEdge(rect);
			if (edge != Model.RollEdge)
			{
				Model.RollEdge = edge;
				ApplyBounds();
			}
		}
		// 用户调整过的位置和大小属于当前所在显示器的缩放比例
		Model.LayoutDpi = GetDpiForRect(ExpandedRect);
		_manager.SyncGroup(this);
		_manager.SaveSoon();
		_manager.OnFenceLayoutChanged();
	}

	/// <summary>
	/// 卷起状态下移动或调整大小后反推展开后的范围：窗口是收起的那一条，或悬停临时展开时可能被屏幕边缘截短的分区。
	/// 收向的一侧与窗口对齐，另一方向上的尺寸只在用户拖动了对应的边时才更新；
	/// 自动方向时，收起的那一条被拖到屏幕下边或左右边就改为收向那条边，临时展开时按新位置重新确定。
	/// </summary>
	void SaveRolledBounds(RECT window)
	{
		bool vertical = IsVerticalRoll;
		int width = vertical && !_widthResized ? Model.Width : window.Width;
		int height = !vertical && !_heightResized ? Model.Height : window.Height;
		RECT Expanded(RollEdge edge)
		{
			int left = edge == RollEdge.Right ? window.Right - width : window.Left;
			int top = edge == RollEdge.Bottom ? window.Bottom - height : window.Top;
			return new RECT(left, top, left + width, top + height);
		}
		var edge = Model.RollEdge;
		var expanded = Expanded(edge);
		if (Model.RollDirection == null)
		{
			if (IsCollapsed)
			{
				var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref window, MONITOR_DEFAULTTONEAREST));
				int near = (int)(DockDistanceDip * ScaleFactor);
				edge = vertical
						? IsNear(window.Left, work.Left, near) ? RollEdge.Left : IsNear(window.Right, work.Right, near) ? RollEdge.Right : edge
						: IsNear(window.Bottom, work.Bottom, near) ? RollEdge.Bottom : RollEdge.Top;
				// 收起的那一条留在松手的位置，展开范围改按新的一侧推算
				expanded = Expanded(edge);
			}
			else
			{
				edge = AutoRollEdge(expanded);
			}
		}
		Model.X = expanded.Left;
		Model.Y = expanded.Top;
		Model.Width = expanded.Width;
		Model.Height = expanded.Height;
		if (edge != Model.RollEdge)
		{
			Model.RollEdge = edge;
			ApplyBounds();
		}
	}

	#endregion

	#region 尺寸、卷起、外观

	public void ApplyBounds()
	{
		// 别处直接摆放（缩放变化、同组同步、切换标签等）时，正在播的卷起、展开动画直接跳到结束
		StopRollAnimation();
		PlaceWindow();
		// 收起动画被跳过时，这里把展开置顶放回桌面层；仍该展开时不会重复摆
		SyncExpandedZOrder();
	}

	/// <summary>
	/// 按卷起状态窗口应占的范围（物理像素）。
	/// </summary>
	RECT TargetRect() => !Model.RolledUp ? ExpandedRect : IsCollapsed ? CollapsedRect() : TempExpandedRect();

	void PlaceWindow()
	{
		if (_hwnd == IntPtr.Zero)
		{
			return;
		}
		var rect = TargetRect();
		// WPF 在窗口尺寸变化时会立即重新布局并出一帧：展开时先让内容区可见再放大窗口，否则那一帧只有背景、没有图标；
		// 收起时先缩小窗口再折叠内容区，否则那一帧是空着的大窗口
		bool collapsed = IsCollapsed;
		if (!collapsed)
		{
			UpdateRollVisuals();
		}
		// 左右收起时窗口只有标题栏那么宽：先放开最小宽度再改大小，改完再按当前形态设回，免得被最小宽度撑开
		double minWidth = collapsed && IsVerticalRoll ? TitleBarDip + 2 : MinWidthDip;
		MinWidth = Math.Min(MinWidth, minWidth);
		SetWindowPos(_hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height, SWP_NOZORDER | SWP_NOACTIVATE);
		MinWidth = minWidth;
		if (collapsed)
		{
			UpdateRollVisuals();
		}
	}

	/// <summary>
	/// 卷起、展开（包括悬停临时展开和收回）时带动画：展开时窗口先放大到展开后的范围、只露出标题栏那一条，裁剪区域再伸展开；
	/// 收起时裁剪区域先缩回那一条，再缩小窗口。内容始终按展开的大小排好，不会边动边重新排版；动画中途反向时从当前位置接着走。
	/// </summary>
	void ApplyRollBounds()
	{
		bool running = _rollClip != null;
		bool shownCollapsed = ContentHost.Visibility != Visibility.Visible;
		if (_hwnd == IntPtr.Zero || !IsVisible || (!running && shownCollapsed == IsCollapsed))
		{
			ApplyBounds();
			return;
		}
		double? extent = _rollClip is { } clip ? RevealExtent(clip.Rect) : null;
		StopRollAnimation();
		double strip = CollapsedHeight() / ScaleFactor;
		var root = (FrameworkElement)Content;
		if (IsCollapsed)
		{
			var size = new Size(root.ActualWidth, root.ActualHeight);
			// 缩回那一条后再缩小窗口；挪窗口前裁剪还在，截图（如果要顶替）和屏幕上看到的一样
			AnimateReveal(size, extent ?? RevealExtent(size), strip, () => MoveWindow(RevealRect(size, strip), () =>
			{
				ClearRollClip();
				PlaceWindow();
				// 收起动画播完再回到桌面层，收起过程仍盖在原来挡住它的应用上面
				SyncExpandedZOrder();
			}, null));
		}
		else
		{
			var target = TargetRect();
			var size = new Size(target.Width / ScaleFactor, target.Height / ScaleFactor);
			double from = extent ?? strip;
			// 先设好裁剪再放大窗口（窗口尺寸一变 WPF 就会出一帧），放好后再伸展开
			MoveWindow(new Rect(0, 0, root.ActualWidth, root.ActualHeight), () =>
			{
				SetRollClip(RevealRect(size, from));
				PlaceWindow();
			}, () => AnimateReveal(size, from, RevealExtent(size), null));
		}
	}

	void AnimateReveal(Size size, double from, double to, Action? completed)
	{
		var clip = SetRollClip(RevealRect(size, from));
		var animation = new RectAnimation(RevealRect(size, from), RevealRect(size, to), RollDuration)
		{
			EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
		};
		// 结束事件在渲染过程中触发，收尾（可能要缩小窗口）挪到之后再做；在那之前裁剪停在终点，画面不变
		animation.Completed += (_, _) => Dispatcher.BeginInvoke(() =>
		{
			// 已被新的动画或直接摆放接替
			if (_rollClip != clip)
			{
				return;
			}
			if (completed != null)
			{
				completed();
			}
			else
			{
				ClearRollClip();
			}
		});
		clip.BeginAnimation(RectangleGeometry.RectProperty, animation);
	}

	RectangleGeometry SetRollClip(Rect rect)
	{
		var clip = new RectangleGeometry(rect, Radius, Radius);
		_rollClip = clip;
		((UIElement)Content).Clip = clip;
		// 动画期间亚克力窗口逐帧跟着裁剪改大小
		CompositionTarget.Rendering -= OnRollFrame;
		CompositionTarget.Rendering += OnRollFrame;
		return clip;
	}

	void ClearRollClip()
	{
		_rollClip = null;
		((UIElement)Content).Clip = null;
		CompositionTarget.Rendering -= OnRollFrame;
		// 收起时紧接着就缩小窗口，这时按整个窗口摆亚克力的话会在大窗口上闪一下；等那之后再按窗口摆
		Dispatcher.BeginInvoke(UpdateBackdrop);
	}

	void StopRollAnimation()
	{
		if (_rollClip == null)
		{
			return;
		}
		_rollClip.BeginAnimation(RectangleGeometry.RectProperty, null);
		ClearRollClip();
	}

	/// <summary>
	/// 执行 move 摆放窗口，再执行 then；要挪动窗口左上角时（标题栏在下边、右边的分区卷起和展开）先用截图顶替。
	/// </summary>
	/// <param name="visible">窗口里现在看得到的部分（DIP），顶替时截这一块。</param>
	void MoveWindow(Rect visible, Action move, Action? then)
	{
		var bounds = GetBounds();
		var target = TargetRect();
		// 窗口没显示时（比如动画途中标签被切走）直接挪
		if (IsVisible && (bounds.Left != target.Left || bounds.Top != target.Top))
		{
			MoveBehindStandIn(visible, move);
		}
		else
		{
			move();
		}
		then?.Invoke();
	}

	/// <summary>
	/// 透明窗口挪动左上角时，DWM 可能正好在窗口已经挪了、新画面还没给上的那一刻合成一帧，旧画面摆在新位置上闪一下
	/// （实测：展开时标题栏那一条闪到另一侧，收起时整条消失；标题栏在上边、左边时卷起展开不挪左上角，所以不闪）。
	/// 所以先用截图在同一次屏幕刷新里顶替分区（分区用 DWM 藏起来），挪好再换回：WPF 在 SetWindowPos 里就同步画好了新的一帧（实测），挪完马上就能换回。
	/// </summary>
	void MoveBehindStandIn(Rect visible, Action move)
	{
		bool shown = ShowStandIn(visible);
		move();
		if (shown)
		{
			DwmFlush();
			CloakWindow(false);
			_standIn?.Hide();
		}
	}

	/// <summary>
	/// 把分区 visible（DIP）里现在的画面放到截图窗口上，并在同一次屏幕刷新里把分区藏起来；失败时返回 false，分区照常显示。
	/// </summary>
	bool ShowStandIn(Rect visible)
	{
		try
		{
			double scale = ScaleFactor;
			var bounds = GetBounds();
			var screen = new RECT(bounds.Left + (int)Math.Round(visible.Left * scale), bounds.Top + (int)Math.Round(visible.Top * scale),
					bounds.Left + (int)Math.Round(visible.Right * scale), bounds.Top + (int)Math.Round(visible.Bottom * scale));
			var image = Snapshot(visible, screen.Width, screen.Height);
			_standIn ??= new StandInWindow();
			// 截图显示出来和分区藏起来要落在同一次屏幕刷新里：截图带透明度，两个叠着显示会更暗
			DwmFlush();
			_standIn.Show(image, screen, _hwnd);
			CloakWindow(true);
			return true;
		}
		catch (Exception ex)
		{
			Log.Warn("卷起、展开时截图顶替失败", ex);
			_standIn?.Hide();
			return false;
		}
	}

	/// <summary>
	/// 用 WPF 把窗口里 region（DIP）范围的画面画成图：width × height 物理像素、预乘透明度，和屏幕上的像素一一对应。
	/// 不截屏幕：动态壁纸（Wallpaper Engine）用 GDI 截屏是黑的，截进去后分区背后会变黑闪一下（实测）；带着透明度，后面的壁纸照常透出来。
	/// </summary>
	BitmapSource Snapshot(Rect region, int width, int height)
	{
		double scale = ScaleFactor;
		var visual = new DrawingVisual();
		using (var context = visual.RenderOpen())
		{
			var brush = new VisualBrush((Visual)Content) { Viewbox = region, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
			context.DrawRectangle(brush, null, new Rect(0, 0, width / scale, height / scale));
		}
		var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
		bitmap.Render(visual);
		bitmap.Freeze();
		return bitmap;
	}

	/// <summary>
	/// 用 DWM 把窗口藏起来（cloak）或取消：藏着时照常绘制，只是不显示在屏幕上，显示和隐藏都在下一次屏幕刷新时生效。
	/// </summary>
	/// <summary>
	/// 没显示的标签预热自己的亚克力窗口，第一次切过来时不闪（见 AcrylicBackdrop.WarmUpAsync）；显示着的、不用亚克力的什么也不做。
	/// </summary>
	public Task WarmUpBackdropAsync() => _backdrop != null && !IsVisible ? _backdrop.WarmUpAsync(TargetRect()) : Task.CompletedTask;

	/// <summary>
	/// 用 DWM 藏起（cloak）分区，亚克力窗口一起藏。
	/// </summary>
	public void SetCloaked(bool cloaked)
	{
		CloakWindow(cloaked);
		_backdrop?.SetCloaked(cloaked);
	}

	/// <summary>
	/// 只藏分区本身：截图顶替时亚克力窗口照常显示，截图里没有亚克力。
	/// </summary>
	void CloakWindow(bool cloaked)
	{
		if (_hwnd == IntPtr.Zero)
		{
			return;
		}
		DesktopHost.TraceZOrder(cloaked ? "{0} 藏起（cloak）" : "{0} 取消藏起", _hwnd);
		int value = cloaked ? 1 : 0;
		DwmSetWindowAttribute(_hwnd, DWMWA_CLOAK, ref value, sizeof(int));
	}

	/// <summary>
	/// 从标题栏所在的一侧露出 extent 那么高（上下收起时）或那么宽（左右收起时）的范围（DIP）。
	/// </summary>
	Rect RevealRect(Size size, double extent) => Model.RollEdge switch
	{
		RollEdge.Top => new Rect(0, 0, size.Width, extent),
		RollEdge.Bottom => new Rect(0, size.Height - extent, size.Width, extent),
		RollEdge.Left => new Rect(0, 0, extent, size.Height),
		RollEdge.Right => new Rect(size.Width - extent, 0, extent, size.Height),
	};

	double RevealExtent(Size size) => IsVerticalRoll ? size.Width : size.Height;

	double RevealExtent(Rect rect) => IsVerticalRoll ? rect.Width : rect.Height;

	/// <summary>
	/// 收起后剩下那一条的厚度（物理像素）：标题栏和两侧边框按 WPF 布局取整的方式各自取整再相加。
	/// 不能把 TitleBarDip + 2 乘缩放比例后整体取整：150% 时 1 DIP 的边框取整成 2 像素，三者共 49 像素，整体算只有 48，
	/// 收起时标题栏被挤偏 1 像素，标题栏在下边、右边的分区展开、收起时就会动一下（在上边、左边时不受影响）。
	/// </summary>
	int CollapsedHeight()
	{
		double scale = ScaleFactor;
		return (int)Math.Round(TitleBarDip * scale) + 2 * (int)Math.Round(FrameBorderDip * scale);
	}

	RECT ExpandedRect => new(Model.X, Model.Y, Model.X + Model.Width, Model.Y + Model.Height);

	bool IsVerticalRoll => Model.RollEdge is RollEdge.Left or RollEdge.Right;

	/// <summary>
	/// 收起后剩下的那一条：沿收向的一侧，宽度（或高度）正好是标题栏。
	/// </summary>
	RECT CollapsedRect() => CollapsedRect(ExpandedRect);

	RECT CollapsedRect(RECT r)
	{
		int thickness = CollapsedHeight();
		return Model.RollEdge switch
		{
			RollEdge.Top => new RECT(r.Left, r.Top, r.Right, r.Top + thickness),
			RollEdge.Bottom => new RECT(r.Left, r.Bottom - thickness, r.Right, r.Bottom),
			RollEdge.Left => new RECT(r.Left, r.Top, r.Left + thickness, r.Bottom),
			RollEdge.Right => new RECT(r.Right - thickness, r.Top, r.Right, r.Bottom),
		};
	}

	/// <summary>
	/// 悬停临时展开：从收向的一侧朝屏幕内展开，另一侧不超出工作区。
	/// </summary>
	RECT TempExpandedRect()
	{
		var r = ExpandedRect;
		var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST));
		int min = CollapsedHeight() * 3;
		return Model.RollEdge switch
		{
			RollEdge.Top => new RECT(r.Left, r.Top, r.Right, Math.Max(r.Top + min, Math.Min(r.Bottom, work.Bottom))),
			RollEdge.Bottom => new RECT(r.Left, Math.Min(r.Bottom - min, Math.Max(r.Top, work.Top)), r.Right, r.Bottom),
			RollEdge.Left => new RECT(r.Left, r.Top, Math.Max(r.Left + min, Math.Min(r.Right, work.Right)), r.Bottom),
			RollEdge.Right => new RECT(Math.Min(r.Right - min, Math.Max(r.Left, work.Left)), r.Top, r.Right, r.Bottom),
		};
	}

	/// <summary>
	/// 自动卷起方向：贴着屏幕上边或下边时上下收（同时贴着左右边也按上下），只贴左右边时左右收，不贴边时向上。
	/// </summary>
	RollEdge AutoRollEdge(RECT rect)
	{
		var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST));
		int near = (int)(DockDistanceDip * ScaleFactor);
		if (IsNear(rect.Top, work.Top, near))
		{
			return RollEdge.Top;
		}
		if (IsNear(rect.Bottom, work.Bottom, near))
		{
			return RollEdge.Bottom;
		}
		if (IsNear(rect.Left, work.Left, near))
		{
			return RollEdge.Left;
		}
		return IsNear(rect.Right, work.Right, near) ? RollEdge.Right : RollEdge.Top;
	}

	/// <summary>
	/// 分区的边离屏幕边足够近才算贴着；伸出屏幕外很多的不算，免得收起后那一条落到屏幕外。
	/// </summary>
	static bool IsNear(int edge, int screenEdge, int near) => Math.Abs(edge - screenEdge) <= near;

	void SetRollDirection(RollEdge? direction)
	{
		Model.RollDirection = direction;
		Model.RollEdge = direction ?? AutoRollEdge(ExpandedRect);
		ApplyBounds();
		_manager.SyncGroup(this);
		_manager.OnFenceLayoutChanged();
		_manager.SaveSoon();
	}

	public void ToggleRollUp()
	{
		// 收向标题栏所在的一侧，卷起和固定展开时标题栏都不动
		Model.RolledUp = !Model.RolledUp;
		_tempExpanded = false;
		_collapseTimer.Stop();
		// 固定展开后可能盖到旁边的分区，放在它们上面。固定展开不置顶，和一直展开的分区一样留在普通应用之下
		if (!Model.RolledUp)
		{
			_manager.BringToFront(this);
		}
		ApplyRollBounds();
		// 悬停展开时改成固定展开或卷起：立刻撤掉悬停置顶，不等收起动画（固定展开没有收起动画）
		SyncExpandedZOrder(deferCollapse: false);
		_manager.SyncGroup(this);
		_manager.SaveSoon();
		_manager.OnFenceLayoutChanged();
	}

	void UpdateRollVisuals()
	{
		bool collapsed = IsCollapsed;
		// 标题栏固定在收向的一侧（抽屉式），收起、悬停展开、固定展开时都不动
		var edge = Model.RollEdge;
		ApplyTitlePlacement(edge);
		RollButton.Content = Model.RolledUp ? "" : "";
		RollButton.ToolTip = Model.RolledUp ? "固定展开" : "卷起";
		double radius = Math.Max(0, Radius - 1);
		TitleBar.CornerRadius = collapsed ? new CornerRadius(radius) : edge switch
		{
			RollEdge.Top => new CornerRadius(radius, radius, 0, 0),
			RollEdge.Bottom => new CornerRadius(0, 0, radius, radius),
			RollEdge.Left => new CornerRadius(radius, 0, 0, radius),
			RollEdge.Right => new CornerRadius(0, radius, radius, 0),
		};
		ContentHost.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
		if (collapsed)
		{
			Relock();
		}
		UpdateAutoHideVisuals(collapsed && AutoHides && _rollClip == null);
	}

	/// <summary>
	/// 自动隐藏：藏起来时背景、标题栏都不画，只留一条看不见但能接收鼠标的条（可选带细线），亚克力窗口也一起藏。
	/// </summary>
	void UpdateAutoHideVisuals(bool hidden)
	{
		var shown = hidden ? Visibility.Hidden : Visibility.Visible;
		BlurLayer.Visibility = shown;
		Frame.Visibility = shown;
		HiddenStrip.Visibility = hidden ? Visibility.Visible : Visibility.Collapsed;
		if (hidden)
		{
			// 细线 2 物理像素，贴在收向的那一侧
			double thickness = 2 / ScaleFactor;
			bool vertical = IsVerticalRoll;
			HiddenLine.Visibility = Settings.AutoHideShowLine ? Visibility.Visible : Visibility.Collapsed;
			HiddenLine.Background = Frozen(Appearance.ParseColor(Settings.AutoHideLineColor, Colors.White));
			HiddenLine.Width = vertical ? thickness : double.NaN;
			HiddenLine.Height = vertical ? double.NaN : thickness;
			HiddenLine.HorizontalAlignment = Model.RollEdge switch
			{
				RollEdge.Top or RollEdge.Bottom => HorizontalAlignment.Stretch,
				RollEdge.Left => HorizontalAlignment.Left,
				RollEdge.Right => HorizontalAlignment.Right,
			};
			HiddenLine.VerticalAlignment = Model.RollEdge switch
			{
				RollEdge.Left or RollEdge.Right => VerticalAlignment.Stretch,
				RollEdge.Top => VerticalAlignment.Top,
				RollEdge.Bottom => VerticalAlignment.Bottom,
			};
		}
		else
		{
			_revealTimer.Stop();
		}
		if (_autoHidden != hidden)
		{
			_autoHidden = hidden;
			UpdateBackdrop();
		}
	}

	/// <summary>
	/// 设置里改了自动隐藏的默认开关或细线。
	/// </summary>
	public void ApplyAutoHide() => UpdateRollVisuals();

	void SetAutoHide(bool? autoHide)
	{
		Model.AutoHide = autoHide;
		// 打开时还展开着的分区顺带卷起，不然看不出效果
		if (AutoHides && !Model.RolledUp)
		{
			ToggleRollUp();
			return;
		}
		UpdateRollVisuals();
		_manager.SyncGroup(this);
		_manager.SaveSoon();
	}

	/// <summary>
	/// 把标题栏放到指定一侧，内容区占其余部分；左右两侧的标题栏竖着放，文字旋转 90°。
	/// </summary>
	void ApplyTitlePlacement(RollEdge edge)
	{
		bool floating = FloatsTitleBar;
		if (_titleEdge == edge && _titleFloating == floating)
		{
			return;
		}
		_titleEdge = edge;
		_titleFloating = floating;
		bool vertical = edge is RollEdge.Left or RollEdge.Right;
		int barIndex = edge is RollEdge.Top or RollEdge.Left ? 0 : 1;
		// 隐藏标题栏时那一行（列）不占位置，标题栏横跨整个分区、贴在原来那一侧浮在内容上面（见 ApplyTitleFloating）
		var bar = new GridLength(floating ? 0 : TitleBarDip);
		var rest = new GridLength(1, GridUnitType.Star);
		LayoutRoot.RowDefinitions.Clear();
		LayoutRoot.ColumnDefinitions.Clear();
		if (vertical)
		{
			LayoutRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = barIndex == 0 ? bar : rest });
			LayoutRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = barIndex == 0 ? rest : bar });
		}
		else
		{
			LayoutRoot.RowDefinitions.Add(new RowDefinition { Height = barIndex == 0 ? bar : rest });
			LayoutRoot.RowDefinitions.Add(new RowDefinition { Height = barIndex == 0 ? rest : bar });
		}
		Grid.SetRow(TitleBar, vertical ? 0 : barIndex);
		Grid.SetColumn(TitleBar, vertical ? barIndex : 0);
		Grid.SetRow(ContentHost, vertical ? 0 : 1 - barIndex);
		Grid.SetColumn(ContentHost, vertical ? 1 - barIndex : 0);
		TitleContent.LayoutTransform = vertical ? new RotateTransform(90) : Transform.Identity;
		TitleContent.Margin = vertical ? new Thickness(0, 10, 0, 4) : new Thickness(10, 0, 4, 0);
		ApplyTitleFloating(edge, floating);
		UpdateTabs();
	}

	/// <summary>
	/// 隐藏标题栏时标题栏横跨整个分区、贴在原来那一侧，盖在内容上面；平时看不见也点不到，鼠标移到那一条时浮出来（SetTitlePeek）。
	/// 不隐藏时恢复成占一行（列）的普通标题栏。
	/// </summary>
	void ApplyTitleFloating(RollEdge edge, bool floating)
	{
		bool vertical = edge is RollEdge.Left or RollEdge.Right;
		Grid.SetRowSpan(TitleBar, floating && !vertical ? 2 : 1);
		Grid.SetColumnSpan(TitleBar, floating && vertical ? 2 : 1);
		Panel.SetZIndex(TitleBar, floating ? 1 : 0);
		TitleBar.Height = floating && !vertical ? TitleBarDip : double.NaN;
		TitleBar.Width = floating && vertical ? TitleBarDip : double.NaN;
		TitleBar.VerticalAlignment = !floating || vertical ? VerticalAlignment.Stretch : edge == RollEdge.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
		TitleBar.HorizontalAlignment = !floating || !vertical ? HorizontalAlignment.Stretch : edge == RollEdge.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
		_titlePeek = !floating;
		UpdateTitlePeekVisuals(false);
	}

	/// <summary>
	/// 隐藏标题栏的分区：鼠标移到标题栏那一条（或别的分区拖到这里、正在改名、菜单开着）时浮出标题栏，离开后藏起。
	/// </summary>
	void SetTitlePeek(bool peek)
	{
		if (!_titleFloating)
		{
			return;
		}
		// 改名、菜单开着时一直显示；正在拖标签时也不藏
		// 隐藏的标题栏一直藏着，鼠标移过去也不浮出（Max 要求），只有改名、筛选时要用输入框才露出来；拖动分区按住 Alt 拖（见 OnPreviewMouseLeftButtonDown）
		peek = TitleEditor.IsVisible || FilterHost.IsVisible;
		if (peek == _titlePeek)
		{
			return;
		}
		_titlePeek = peek;
		UpdateTitlePeekVisuals(true);
	}

	void UpdateTitlePeekVisuals(bool animate)
	{
		bool shown = _titlePeek || !_titleFloating;
		TitleBar.IsHitTestVisible = shown;
		TitleBar.Background = _titleBackground;
		var animation = new DoubleAnimation(shown ? 1 : 0, TimeSpan.FromMilliseconds(animate ? (shown ? 90 : 160) : 0));
		TitleBar.BeginAnimation(OpacityProperty, animation);
	}

	void SetShowTitleBar(bool? show)
	{
		Model.ShowTitleBar = show;
		UpdateRollVisuals();
		_manager.SyncGroup(this);
		_manager.SaveSoon();
	}

	/// <summary>
	/// 合并成标签页时显示标签条，否则标题栏竖放时显示竖排标题、横放时显示横排标题；改名期间都不显示。
	/// </summary>
	void ShowTitleText(bool show)
	{
		// 筛选框开着时它占着标题的位置
		show &= FilterHost.Visibility != Visibility.Visible;
		bool vertical = _titleEdge is RollEdge.Left or RollEdge.Right;
		bool tabbed = TabStrip.ItemsSource != null;
		// 横放的标题栏在子文件夹里时显示逐级能点的路径，代替整行的标题
		bool crumbs = _subFolder != null && !tabbed && !vertical;
		TabStrip.Visibility = !tabbed ? Visibility.Collapsed : show ? Visibility.Visible : Visibility.Hidden;
		SingleTitleHost.Visibility = tabbed ? Visibility.Collapsed : show ? Visibility.Visible : Visibility.Hidden;
		TitleText.Visibility = tabbed || vertical || crumbs ? Visibility.Collapsed : show ? Visibility.Visible : Visibility.Hidden;
		Breadcrumb.Visibility = !crumbs ? Visibility.Collapsed : show ? Visibility.Visible : Visibility.Hidden;
		VerticalTitleText.Visibility = !tabbed && vertical && show ? Visibility.Visible : Visibility.Collapsed;
	}

	/// <summary>
	/// 按所在的标签组刷新标题栏：在组里时显示各成员分区的标签，自己的那个高亮；不在组里时显示标题。
	/// </summary>
	public void UpdateTabs()
	{
		var tabs = _manager.TabsOf(this);
		bool vertical = _titleEdge is RollEdge.Left or RollEdge.Right;
		bool fill = Settings.TabsFillWidth;
		TabStripPanel.SetFill(TabStrip, fill);
		TabStripPanel.SetAlignRight(TabStrip, Settings.TabAlignment == TabAlignment.Right);
		TabStrip.ItemsSource = tabs.Count > 1 ? tabs.Select(window => new FenceTab(window, window == this, vertical, fill)).ToList() : null;
		ShowTitleText(TitleEditor.Visibility != Visibility.Visible);
		UpdateBadges();
	}

	/// <summary>
	/// 看不到图标格子时飞行图标飞向的范围（物理像素）：标签组里没显示的标签飞向显示着的标签标题栏上它的那个标签，其余飞向整个分区。
	/// </summary>
	public RECT FlightFallbackRect()
	{
		if (_manager.IsHiddenTab(this) && _manager.TabsOf(this).FirstOrDefault(w => !_manager.IsHiddenTab(w)) is { } shown && shown.TabRectOf(this) is { } tab)
		{
			return tab;
		}
		return GetBounds();
	}

	/// <summary>
	/// 标题栏上 tab 那个标签的屏幕范围（物理像素）；没有这个标签或看不到时返回 null。
	/// </summary>
	RECT? TabRectOf(FenceWindow tab)
	{
		if (TabStrip.ItemsSource is not List<FenceTab> tabs || tabs.FindIndex(t => t.Window == tab) is var index && index < 0
				|| TabStrip.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement { IsVisible: true } container)
		{
			return null;
		}
		// 竖放的标题栏整体旋转了 90°，两角换算到屏幕上后可能左右、上下颠倒
		var a = container.PointToScreen(new Point(0, 0));
		var b = container.PointToScreen(new Point(container.ActualWidth, container.ActualHeight));
		return new RECT((int)Math.Round(Math.Min(a.X, b.X)), (int)Math.Round(Math.Min(a.Y, b.Y)), (int)Math.Round(Math.Max(a.X, b.X)), (int)Math.Round(Math.Max(a.Y, b.Y)));
	}

	// 标签的提示弹出时鼠标的位置，鼠标离开这里提示就消失
	POINT _tabToolTipCursor;

	void TabHit_ToolTipOpening(object sender, ToolTipEventArgs e) => _tabToolTipCursor = NativeMethods.GetCursorPos();

	/// <summary>
	/// 标签的提示弹出后鼠标一动就关掉，直到鼠标离开这个标签前不再弹出：提示盖在标签条旁边，挡着看别的标签和分区内容。
	/// </summary>
	void TabHit_MouseMove(object sender, MouseEventArgs e)
	{
		var hit = (FrameworkElement)sender;
		var cursor = NativeMethods.GetCursorPos();
		if (hit.ToolTip is ToolTip { IsOpen: true } tip && (cursor.X != _tabToolTipCursor.X || cursor.Y != _tabToolTipCursor.Y))
		{
			tip.IsOpen = false;
			ToolTipService.SetIsEnabled(hit, false);
		}
	}

	void TabHit_MouseLeave(object sender, MouseEventArgs e) => ToolTipService.SetIsEnabled((FrameworkElement)sender, true);

	/// <summary>
	/// 鼠标事件发生在哪个标签上；不在标签上时返回 null。
	/// </summary>
	static FenceTab? TabAt(object source)
	{
		for (var element = source as DependencyObject; element != null; element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
		{
			if (element is FrameworkElement { DataContext: FenceTab tab })
			{
				return tab;
			}
		}
		return null;
	}

	/// <summary>
	/// 鼠标沿标签条落在第几个标签的位置（超出两端算第一个或最后一个），按住 Shift 拖动标签时据此调整顺序；
	/// 标签刚重排、还没排好版时返回 -1。
	/// </summary>
	int TabIndexAt(POINT cursor)
	{
		bool vertical = _titleEdge is RollEdge.Left or RollEdge.Right;
		int count = TabStrip.Items.Count;
		for (int i = 0; i < count; i++)
		{
			if (TabStrip.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement { IsLoaded: true } container)
			{
				return -1;
			}
			// 竖放的标题栏整体旋转了 90°，两角换算到屏幕上后取靠后的一端
			var a = container.PointToScreen(new Point(0, 0));
			var b = container.PointToScreen(new Point(container.ActualWidth, container.ActualHeight));
			double end = vertical ? Math.Max(a.Y, b.Y) : Math.Max(a.X, b.X);
			if ((vertical ? cursor.Y : cursor.X) < end)
			{
				return i;
			}
		}
		return count - 1;
	}

	/// <summary>
	/// 拖出去拆开时的展开范围（物理像素）：标题栏中间对着鼠标，收进鼠标所在显示器的工作区。
	/// </summary>
	public RECT DetachedBoundsAt(POINT cursor)
	{
		var (work, scale) = GetMonitorWorkArea(MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST));
		int left = Math.Clamp(cursor.X - Model.Width / 2, work.Left, Math.Max(work.Left, work.Right - Model.Width));
		int top = Math.Clamp(cursor.Y - (int)Math.Round(TitleBarDip / 2 * scale), work.Top, Math.Max(work.Top, work.Bottom - Model.Height));
		return new RECT(left, top, left + Model.Width, top + Model.Height);
	}

	/// <summary>
	/// 切换标签时接替当前显示的标签：同样的位置和悬停展开状态。先用 DWM 藏着（cloak）显示出来、排到它正下方，
	/// 等画好后由 TakeOverFrom 在同一次屏幕刷新里换手：分区多是半透明的，两个叠着显示时下面那个会透出来，切换时会闪。
	/// </summary>
	public async Task ShowInPlaceOf(FenceWindow current)
	{
		CopyExpandStateFrom(current);
		// 隐私模式：鼠标停在标题栏上切换标签时，新标签的标题接着露出，不先打码再露出；藏起来之前留下的露出状态不算
		SetTitleRevealed(current._titleRevealed);
		if (current._titleRevealed)
		{
			_titleRevealTimer.Start();
		}
		// 标题栏按钮也接着显示：鼠标停在标题栏上切换时，新标签要等鼠标再动才收到 MouseEnter，否则按钮先消失再出现，看上去闪一下
		if (current.TitleButtons.Opacity > 0)
		{
			ShowTitleButtons(true);
			RestartTimer(_buttonsTimer);
		}
		ApplyBounds();
		SetCloaked(true);
		try
		{
			Show();
			// 不显示期间缩放比例变过的话，按现在的比例重新摆放
			if (HasStaleDpi())
			{
				RefreshDpi();
			}
			if (current._titleRevealed && Privacy.Current.RevealOnHover)
			{
				CarryTabReveal();
			}
			DesktopHost.PlaceBelow(_hwnd, current.Handle);
			// 第一帧排版，第二帧图标画出来，再等一帧送到屏幕上
			await FlyingIcon.NextFrame();
			await FlyingIcon.NextFrame();
			await FlyingIcon.NextFrame();
		}
		catch
		{
			SetCloaked(false);
			throw;
		}
		if (_tempExpanded)
		{
			RestartTimer(_collapseTimer);
		}
	}

	/// <summary>
	/// 和 current 在同一次屏幕刷新里换手：自己显示出来，current 藏起来（之后由调用方隐藏它、取消 cloak）。
	/// </summary>
	public void TakeOverFrom(FenceWindow current)
	{
		DwmFlush();
		SetCloaked(false);
		current.SetCloaked(true);
	}

	/// <summary>
	/// 拖动分区经过别的分区标题栏时，标出松手会合并进去的那个。
	/// </summary>
	void SetMergeTarget(FenceWindow? target)
	{
		if (target == _mergeTarget)
		{
			return;
		}
		_mergeTarget?.ShowMergeHint(false);
		_mergeTarget = target;
		target?.ShowMergeHint(true);
	}

	/// <summary>
	/// 别的分区拖到本分区标题栏上时：边框高亮，横放的标题栏上提示松手合并（竖放的标题栏太窄，只高亮边框）。
	/// </summary>
	public void ShowMergeHint(bool on)
	{
		SetDropHighlight(on);
		bool vertical = _titleEdge is RollEdge.Left or RollEdge.Right;
		MergeHint.Visibility = on && !vertical ? Visibility.Visible : Visibility.Collapsed;
		// 隐藏标题栏的分区：拖到它原来标题栏的位置上时浮出标题栏，看得出松手会合并进来
		SetTitlePeek(on);
	}

	/// <summary>
	/// 竖排标题：每个字单独一行，去掉空格，子文件夹路径的分隔符换成圆点。
	/// </summary>
	static string ToVerticalText(string text)
	{
		var characters = new List<string>();
		var elements = StringInfo.GetTextElementEnumerator(text.Replace("›", "·"));
		while (elements.MoveNext())
		{
			var element = elements.GetTextElement();
			if (!string.IsNullOrWhiteSpace(element))
			{
				characters.Add(element);
			}
		}
		return string.Join("\n", characters);
	}

	/// <summary>
	/// 按设置换字体、字号：标题和标签比图标名称大 1（最大 16，标题栏放得下）；图标名称最多两行的高度、
	/// 列表视图里名称和 20 高的图标对齐的上边距都按一行的高度算（12 号微软雅黑时就是原来的 34 和 2）。
	/// </summary>
	public void ApplyFonts()
	{
		var (family, size) = TextFont.Apply(this, Settings.FenceFontFamily, Settings.FenceFontSize);
		double line = family.LineSpacing * size;
		Resources["TitleFontSize"] = Math.Min(size + 1, TextFont.MaxSize);
		Resources["NameMaxHeight"] = Math.Ceiling(line * 2) + 2;
		Resources["ListNameMargin"] = new Thickness(0, Math.Max(0, Math.Round((20 - line) / 2)), 0, 0);
		// 详细信息视图没调过的列按字体自动算宽度
		UpdateDetailsColumns();
	}

	public void ApplyAppearance()
	{
		var baseColor = Appearance.ParseColor(Model.Color ?? Settings.DefaultColor, Color.FromRgb(0x1E, 0x1E, 0x1E));
		double opacity = Math.Clamp(Model.Opacity ?? Settings.DefaultOpacity, 0, 1);
		// 浅色且足够不透明的背景上改用深色文字
		bool light = Appearance.Luminance(baseColor) > 0.6 && opacity >= 0.35;
		// 设成 0% 时也至少留 1/255：分层窗口完全透明的像素不接收鼠标，分区空白处会点穿到桌面，1/255 看上去和全透明一样
		byte alpha = (byte)Math.Max(1, Math.Round(opacity * 255));
		Frame.Background = Frozen(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
		// 不显示边框时边框涂成和背景一样的颜色（背景只填边框里面，同色时那一圈和里面一模一样，实测），粗细不变：
		// 设成透明的话相邻分区之间会露出一道缝；卷起后那一条的厚度等按边框计算的尺寸也都不用改。拖放时的高亮边框照常显示
		_frameBorder = !(Model.Border ?? Settings.DefaultBorder) ? Frame.Background
				: Frozen(light ? Color.FromArgb(0x30, 0, 0, 0) : Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
		SetDropHighlight(false);
		Frame.CornerRadius = new CornerRadius(Radius);
		UpdateBlur();
		// 标题栏的灰底随背景不透明度一起变淡：45% 及以上和原来一样，低于 45% 按比例减，调到 0% 时几乎看不见，
		// 背景调成全透明、只留图标时不会剩一条灰底；至少留 1/255，标题栏照样能拖（见上面背景色的说明）
		double titleScale = Math.Min(1, opacity / 0.45);
		byte titleAlpha = (byte)Math.Max(1, Math.Round((light ? 0x12 : 0x30) * titleScale));
		_titleBackground = Frozen(Color.FromArgb(titleAlpha, 0, 0, 0));
		TitleBar.Background = _titleBackground;
		Resources["FenceForeground"] = Frozen(light ? Color.FromRgb(0x1F, 0x1F, 0x1F) : Colors.White);
		Resources["FenceHover"] = Frozen(light ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
		Resources["FenceSelected"] = Frozen(light ? Color.FromArgb(0x1E, 0, 0, 0) : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
		Resources["FenceSelectedBorder"] = Frozen(light ? Color.FromArgb(0x40, 0, 0, 0) : Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF));
		Resources["TextShadow"] = Settings.TextShadow && !light ? TextShadowEffect : null;
		// 图标和文字跟着背景一起变淡（设置「外观」里的开关），至少留 10%
		double content = Settings.ContentFollowsOpacity ? Math.Max(0.1, opacity) : 1;
		ContentHost.Opacity = content;
		TitleContent.Opacity = content;
		UpdateRollVisuals();
	}

	/// <summary>
	/// 毛玻璃：背景颜色下面铺一层模糊后的壁纸，截取分区在屏幕上所在的那一块；关掉毛玻璃或取不到壁纸时只有背景颜色，即半透明。
	/// </summary>
	void UpdateBlur()
	{
		UpdateAcrylic();
		// 用毛玻璃时让 WallpaperBlur 开始读壁纸，读好后会再刷新外观
		if (UsesBlur)
		{
			_manager.Wallpaper.Enabled = true;
		}
		var image = _manager.Wallpaper.Image;
		if (!UsesBlur || image == null)
		{
			_blurBrush = null;
			BlurLayer.Background = null;
			return;
		}
		BlurLayer.CornerRadius = Frame.CornerRadius;
		if (_blurBrush?.ImageSource != image)
		{
			_blurBrush = new ImageBrush(image) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
			BlurLayer.Background = _blurBrush;
			UpdateBlurViewbox();
			// 刚取到或换了壁纸时淡入，和系统换壁纸的过渡差不多，不会突然跳变；只改了模糊程度时直接换
			if (_manager.Wallpaper.WallpaperChanged)
			{
				BlurLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(BlurFadeInMilliseconds)));
			}
			return;
		}
		UpdateBlurViewbox();
	}

	BackgroundEffect BackgroundKind => Model.Background ?? Settings.DefaultBackground;

	public bool UsesBlur => BackgroundKind == BackgroundEffect.Blur;

	bool UsesAcrylic => BackgroundKind == BackgroundEffect.Acrylic;

	/// <summary>
	/// 分区的圆角。用系统亚克力时只能取 DWM 窗口圆角的三档：直角、小圆角 4、圆角 8，分区的背景、边框跟着取同样的值，和亚克力对齐。
	/// </summary>
	double Radius => !UsesAcrylic ? Settings.CornerRadius : Settings.CornerRadius <= 0 ? 0 : Settings.CornerRadius <= 4 ? 4 : 8;

	/// <summary>
	/// 毛玻璃改用系统亚克力时，由 DWM 实时模糊分区后面的内容，动态壁纸也能透出来，分区的背景颜色叠在上面当作叠色。
	/// 亚克力画在垫在分区下面的另一个窗口上（AcrylicBackdrop，原因见那里）。
	/// </summary>
	void UpdateAcrylic()
	{
		if (_hwnd == IntPtr.Zero)
		{
			return;
		}
		if (!UsesAcrylic)
		{
			_backdrop?.Dispose();
			_backdrop = null;
			SyncExpandedZOrder();
			return;
		}
		_backdrop ??= new AcrylicBackdrop();
		_backdrop.SetCorner(Radius <= 0 ? DWMWCP_DONOTROUND : Radius <= 4 ? DWMWCP_ROUNDSMALL : DWMWCP_ROUND);
		// 展开置顶时亚克力要跟着上去，先登记再摆位置，摆的时候才不会被按平时的规则拉回桌面层
		SyncExpandedZOrder();
		UpdateBackdrop();
	}

	/// <summary>
	/// 亚克力窗口跟着分区：摆在所有分区下面，范围是分区现在露出来的部分（卷起展开的动画期间按裁剪），整体透明度跟着分区的淡入淡出。
	/// </summary>
	void UpdateBackdrop()
	{
		if (_backdrop == null)
		{
			return;
		}
		if (!IsVisible || _autoHidden)
		{
			_backdrop.Hide();
			return;
		}
		var bounds = GetBounds();
		var rect = bounds;
		if (_rollClip != null)
		{
			var visible = _rollClip.Rect;
			double scale = ScaleFactor;
			rect = new RECT(bounds.Left + (int)Math.Round(visible.Left * scale), bounds.Top + (int)Math.Round(visible.Top * scale),
					bounds.Left + (int)Math.Round(visible.Right * scale), bounds.Top + (int)Math.Round(visible.Bottom * scale));
		}
		_backdrop.Show(rect, (byte)Math.Round(Math.Clamp(Opacity, 0, 1) * 255));
	}

	void OnRollFrame(object? sender, EventArgs e) => UpdateBackdrop();

	protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
	{
		base.OnPropertyChanged(e);
		if (e.Property == OpacityProperty)
		{
			UpdateBackdrop();
		}
	}

	/// <summary>
	/// 分区移动或改变大小后，毛玻璃改截取新位置上的那一块壁纸；拖动过程中不更新，见 HideBlurWhileMoving。
	/// </summary>
	void UpdateBlurViewbox()
	{
		if (_blurBrush != null && !_blurHidden && _hwnd != IntPtr.Zero)
		{
			_blurBrush.Viewbox = _manager.Wallpaper.ViewboxFor(GetBounds());
		}
	}

	/// <summary>
	/// 拖动或调整大小时位置每一步都在变，背景要等界面重绘后才跟上，看上去慢半拍；
	/// 所以一开始移动就把毛玻璃淡出，只剩半透明，后面的壁纸实时透出，松手后再按新位置淡入。只单击标题栏不移动时不淡出。
	/// </summary>
	void HideBlurWhileMoving()
	{
		if (_blurBrush == null || _blurHidden)
		{
			return;
		}
		_blurHidden = true;
		BlurLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(BlurFadeOutMilliseconds)));
	}

	void ShowBlurAfterMoving()
	{
		if (!_blurHidden)
		{
			return;
		}
		_blurHidden = false;
		UpdateBlurViewbox();
		BlurLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(BlurFadeInMilliseconds)));
	}

	public void ApplyViewMode()
	{
		var view = Model.View;
		double iconDip = EffectiveIconSize.ToDip();
		Resources["IconSize"] = iconDip;
		// 不显示名称时格子只留出图标和一点边距
		Resources["CellWidth"] = ShowIconNames ? iconDip + 44 : iconDip + 16;
		Resources["IconNameVisibility"] = ShowIconNames ? Visibility.Visible : Visibility.Collapsed;
		// 详细信息视图和不显示名称的图标视图不展开名称
		if (!CanExpandNames && _expandedName != null)
		{
			_expandedName.IsNameExpanded = false;
			_expandedName = null;
		}
		var template = view switch
		{
			FenceView.Icons => "IconTemplate",
			FenceView.List => "ListTemplate",
			FenceView.Details => "DetailsTemplate",
		};
		UpdateItemsPanel();
		ItemsList.ItemTemplate = (DataTemplate)FindResource(template);
		ItemsList.ItemContainerStyle = (Style)FindResource(view == FenceView.Icons ? "FenceItemContainer" : "FenceListItemContainer");
		DetailsHeader.Visibility = view == FenceView.Details && !IsLockedAway ? Visibility.Visible : Visibility.Collapsed;
		UpdateDetailsColumns();
		UpdateDetailsHeader();
		foreach (var item in _items)
		{
			RequestIcon(item);
		}
	}

	/// <summary>
	/// 按视图和是否自由摆放换图标的排列方式；没变时不换，免得重新生成所有图标。
	/// </summary>
	void UpdateItemsPanel()
	{
		var key = UsesFreeLayout ? "FreePanel" : Model.View switch
		{
			FenceView.Icons => "IconsPanel",
			FenceView.List => "ListPanel",
			FenceView.Details => "DetailsPanel",
		};
		var panel = (ItemsPanelTemplate)FindResource(key);
		if (ItemsList.ItemsPanel != panel)
		{
			ItemsList.ItemsPanel = panel;
		}
	}

	/// <summary>
	/// 选中时展开完整名称：列表视图总是展开，图标视图要显示名称才展开，详细信息视图和资源管理器一样不展开。
	/// </summary>
	bool CanExpandNames => Model.View switch
	{
		FenceView.Icons => ShowIconNames,
		FenceView.List => true,
		FenceView.Details => false,
	};

	/// <summary>
	/// 详细信息视图的列宽：表头和每一行一样宽（不含滚动条）；后三列用拖动调过的宽度，没调过的按当前字体自动计算；
	/// 名称至少留 DetailsNameMinWidth，放不下时从右往左依次不显示大小、类型、修改日期。
	/// </summary>
	void UpdateDetailsColumns()
	{
		if (Model.View != FenceView.Details)
		{
			return;
		}
		_scroller ??= FindDescendant<ScrollViewer>(ItemsList);
		if (_scroller == null)
		{
			return;
		}
		// 滚动条叠在内容上（见 FenceListBox），出现时表头和每一行都给它留出位置（宽 5、右边距 5），免得压住右对齐的大小列
		double gap = _scroller.ComputedVerticalScrollBarVisibility == Visibility.Visible ? 10 : 0;
		if (Resources["DetailsScrollGap"] is not Thickness current || current.Right != gap)
		{
			Resources["DetailsScrollGap"] = new Thickness(0, 0, gap, 0);
		}
		double width = _scroller.ViewportWidth - gap;
		DetailsHeader.Width = width;
		var auto = AutoDetailsWidths();
		double dateWidth = Model.DetailsDateWidth ?? auto.Date;
		double typeWidth = Model.DetailsTypeWidth ?? auto.Type;
		double sizeWidth = Model.DetailsSizeWidth ?? auto.Size;
		double rest = DetailsNameRoom(width);
		bool date = rest >= dateWidth;
		bool type = date && rest >= dateWidth + typeWidth;
		bool size = type && rest >= dateWidth + typeWidth + sizeWidth;
		SetColumnWidth("DetailsDateWidth", date ? dateWidth : 0);
		SetColumnWidth("DetailsTypeWidth", type ? typeWidth : 0);
		SetColumnWidth("DetailsSizeWidth", size ? sizeWidth : 0);
		DateSplitter.Visibility = date ? Visibility.Visible : Visibility.Collapsed;
		TypeSplitter.Visibility = type ? Visibility.Visible : Visibility.Collapsed;
		SizeSplitter.Visibility = size ? Visibility.Visible : Visibility.Collapsed;
	}

	/// <summary>
	/// 列表可用宽度里，名称列留够 DetailsNameMinWidth 后还能分给后三列的宽度。
	/// </summary>
	static double DetailsNameRoom(double viewportWidth)
	{
		// 每一行左右各有 5（选中框的边框和内边距），名称前面是 30 宽的图标
		return viewportWidth - 10 - 30 - DetailsNameMinWidth;
	}

	/// <summary>
	/// 后三列的自动宽度：修改日期按当前字体量出最宽的日期能完整显示（字号调大、换字体后写死的宽度会放不下，只看得到年月），
	/// 类型、大小按字号等比放大。
	/// </summary>
	(double Date, double Type, double Size) AutoDetailsWidths()
	{
		var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
		var text = new FormattedText("2026/12/28 23:59", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, FontSize, Brushes.Black,
				VisualTreeHelper.GetDpi(this).PixelsPerDip);
		// 左边距 12（DetailsInfoText），右边再留 8，免得紧贴下一列
		double date = Math.Ceiling(12 + text.WidthIncludingTrailingWhitespace + 8);
		double scale = FontSize / 12;
		return (date, Math.Ceiling(DetailsTypeWidth * scale), Math.Ceiling(DetailsSizeWidth * scale));
	}

	/// <summary>
	/// 拖动表头的列分隔线：分隔线左右两列此消彼长；左边是名称列时只改右边那一列，名称列至少留 DetailsNameMinWidth。
	/// 分隔线的 Tag 是它右边那一列。
	/// </summary>
	void DetailsSplitter_DragDelta(object sender, DragDeltaEventArgs e)
	{
		if (sender is not FrameworkElement { Tag: SortField right } || _scroller == null)
		{
			return;
		}
		double dx = e.HorizontalChange;
		double rightWidth = DetailsColumnWidth(right);
		if (DetailsLeftColumn(right) is SortField left)
		{
			double leftWidth = DetailsColumnWidth(left);
			// 不用 Math.Clamp：字号很小时自动宽度可能小于 DetailsColumnMinWidth，上下限颠倒会抛异常
			dx = Math.Min(Math.Max(dx, DetailsColumnMinWidth - leftWidth), rightWidth - DetailsColumnMinWidth);
			SetDetailsWidth(left, leftWidth + dx);
		}
		else
		{
			// 往左拖时右边那一列变宽，名称列变窄
			double used = DetailsColumnWidth(SortField.Modified) + DetailsColumnWidth(SortField.Type) + DetailsColumnWidth(SortField.Size);
			double spare = DetailsNameRoom(_scroller.ViewportWidth) - used;
			dx = Math.Min(Math.Max(dx, -spare), rightWidth - DetailsColumnMinWidth);
		}
		SetDetailsWidth(right, rightWidth - dx);
		UpdateDetailsColumns();
	}

	void DetailsSplitter_DragCompleted(object sender, DragCompletedEventArgs e) => _manager.SaveSoon();

	/// <summary>
	/// 双击分隔线：它两侧的列恢复自动宽度。
	/// </summary>
	void DetailsSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (sender is not FrameworkElement { Tag: SortField right })
		{
			return;
		}
		SetDetailsWidth(right, null);
		if (DetailsLeftColumn(right) is SortField left)
		{
			SetDetailsWidth(left, null);
		}
		UpdateDetailsColumns();
		_manager.SaveSoon();
		e.Handled = true;
	}

	/// <summary>
	/// 分隔线左边的列；左边是名称列时为 null。
	/// </summary>
	static SortField? DetailsLeftColumn(SortField right) => right switch
	{
		SortField.Modified => null,
		SortField.Type => SortField.Modified,
		SortField.Size => SortField.Type,
		SortField.Name or SortField.Custom => throw new ArgumentOutOfRangeException(nameof(right), right, "不是可以调整宽度的列"),
	};

	/// <summary>
	/// 这一列现在显示的宽度（隐藏时为 0）。
	/// </summary>
	double DetailsColumnWidth(SortField column)
	{
		var key = column switch
		{
			SortField.Modified => "DetailsDateWidth",
			SortField.Type => "DetailsTypeWidth",
			SortField.Size => "DetailsSizeWidth",
			SortField.Name or SortField.Custom => throw new ArgumentOutOfRangeException(nameof(column), column, "不是可以调整宽度的列"),
		};
		return Resources[key] is GridLength length ? length.Value : 0;
	}

	void SetDetailsWidth(SortField column, double? width)
	{
		switch (column)
		{
			case SortField.Modified:
				Model.DetailsDateWidth = width;
				break;
			case SortField.Type:
				Model.DetailsTypeWidth = width;
				break;
			case SortField.Size:
				Model.DetailsSizeWidth = width;
				break;
			case SortField.Name:
			case SortField.Custom:
				throw new ArgumentOutOfRangeException(nameof(column), column, "不是可以调整宽度的列");
		}
	}

	void SetColumnWidth(string key, double width)
	{
		if (Resources[key] is not GridLength current || current.Value != width)
		{
			Resources[key] = new GridLength(width);
		}
	}

	/// <summary>
	/// 表头上按哪一列排序就在列名旁标出升序或降序。
	/// </summary>
	void UpdateDetailsHeader()
	{
		foreach (var (glyph, field) in new[] { (NameSortGlyph, SortField.Name), (ModifiedSortGlyph, SortField.Modified), (TypeSortGlyph, SortField.Type), (SizeSortGlyph, SortField.Size) })
		{
			glyph.Text = Model.SortBy != field ? string.Empty : Model.SortDescending ? "\ue70d" : "\ue70e";
		}
	}

	/// <summary>
	/// 和资源管理器一样点表头按这一列排序，再点一次反过来。
	/// </summary>
	void DetailsHeaderCell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (sender is FrameworkElement { Tag: SortField field })
		{
			SetSort(field, Model.SortBy == field && !Model.SortDescending);
			e.Handled = true;
		}
	}

	public void UpdateTitle()
	{
		// 进入子文件夹后标题带上相对路径，如「下载 › 图片 › 2024」
		TitleText.Text = _subFolder == null ? Model.Title : $"{Model.Title} › {Path.GetRelativePath(Model.FolderPath, _subFolder).Replace("\\", " › ")}";
		// 智能分区不筛选的子文件夹里，提示和映射分区一样只写文件夹
		TitleText.ToolTip = ActiveSmart is SmartFilter smart ? $"{CurrentFolder}\n{smart.Describe()}" : Model.IsPortal ? CurrentFolder : null;
		VerticalTitleText.Text = ToVerticalText(TitleText.Text);
		VerticalTitleText.ToolTip = TitleText.ToolTip;
		BackButton.Visibility = _subFolder == null ? Visibility.Collapsed : Visibility.Visible;
		BuildBreadcrumb();
		ShowTitleText(TitleEditor.Visibility != Visibility.Visible);
		UpdateBadges();
	}

	/// <summary>
	/// 子文件夹路径逐级生成：除了当前所在的最后一级，每一级鼠标移上去有底色，单击回到那一级（见 TitleBar_MouseLeftButtonDown）。
	/// 第一个子元素是放不下时代替前面几级的省略号（见 BreadcrumbPanel）。
	/// </summary>
	void BuildBreadcrumb()
	{
		Breadcrumb.Children.Clear();
		if (_subFolder == null)
		{
			return;
		}
		Breadcrumb.Children.Add(CrumbText("… › "));
		var levels = new List<(string Name, string Path)> { (Model.Title, Model.FolderPath) };
		var path = Model.FolderPath;
		foreach (var part in Path.GetRelativePath(Model.FolderPath, _subFolder).Split(Path.DirectorySeparatorChar))
		{
			path = Path.Combine(path, part);
			levels.Add((part, path));
		}
		for (int i = 0; i < levels.Count; i++)
		{
			if (i > 0)
			{
				Breadcrumb.Children.Add(CrumbText("›"));
			}
			bool current = i == levels.Count - 1;
			var segment = new Border
			{
				Padding = new Thickness(5, 1, 5, 1),
				CornerRadius = new CornerRadius(4),
				Background = Brushes.Transparent,
				Child = CrumbText(levels[i].Name),
				ToolTip = levels[i].Path,
			};
			if (!current)
			{
				segment.Tag = levels[i].Path;
				segment.Cursor = Cursors.Hand;
				segment.MouseEnter += (_, _) => segment.SetResourceReference(Border.BackgroundProperty, "FenceHover");
				segment.MouseLeave += (_, _) => segment.Background = Brushes.Transparent;
			}
			Breadcrumb.Children.Add(segment);
		}
	}

	/// <summary>
	/// 路径里的一段文字：和标题一样的字号、粗细、颜色和阴影，放不下时末尾省略。
	/// </summary>
	static UIElement CrumbText(string text)
	{
		var block = new TextBlock
		{
			Text = text,
			FontWeight = FontWeights.SemiBold,
			TextTrimming = TextTrimming.CharacterEllipsis,
			VerticalAlignment = VerticalAlignment.Center,
		};
		block.SetResourceReference(TextBlock.FontSizeProperty, "TitleFontSize");
		block.SetResourceReference(TextBlock.ForegroundProperty, "FenceForeground");
		var shadow = new TextShadow { Child = block };
		shadow.SetResourceReference(TextShadow.ShadowProperty, "TextShadow");
		return shadow;
	}

	/// <summary>
	/// 点中的是子文件夹路径里能点的某一级时返回它的路径。
	/// </summary>
	string? CrumbAt(object source)
	{
		for (var element = source as DependencyObject; element != null && element != Breadcrumb; element = VisualTreeHelper.GetParent(element))
		{
			if (element is Border { Tag: string path })
			{
				return path;
			}
		}
		return null;
	}

	/// <summary>
	/// 标题栏角标：映射分区的文件夹图标、锁定、单分区标题前的密码锁按钮。合并成标签页后文件夹图标和密码锁都改到各自标签上。
	/// </summary>
	void UpdateBadges()
	{
		bool tabbed = TabStrip.ItemsSource != null;
		FilterButton.Visibility = Model.IsPortal && !IsLockedAway ? Visibility.Visible : Visibility.Collapsed;
		LockButton.Visibility = Model.PasswordLocked && !tabbed ? Visibility.Visible : Visibility.Collapsed;
		LockButton.Content = IsLockedAway ? "\uE72E" : "\uE785";
		LockButton.ToolTip = IsLockedAway ? "验证后显示内容" : "立即锁上";
		// 竖放的标题栏整体转了 90°，锁图标转回来保持正立
		LockButton.LayoutTransform = _titleEdge is RollEdge.Left or RollEdge.Right ? new RotateTransform(-90) : Transform.Identity;
		bool portal = Model.IsPortal && !tabbed;
		PortalIcon.Source = portal ? ShellIconLoader.FolderIcon : null;
		PortalIcon.Visibility = portal ? Visibility.Visible : Visibility.Collapsed;
		// 竖放的标题栏整体转了 90°，图标转回来保持正立
		PortalIcon.LayoutTransform = _titleEdge is RollEdge.Left or RollEdge.Right ? new RotateTransform(-90) : Transform.Identity;
		var badges = new List<string>();
		if (Model.Locked)
		{
			badges.Add("");
		}
		BadgeText.Text = string.Join(" ", badges);
		BadgeText.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
	}

	public void ApplyLockState() => UpdateTitle();

	/// <summary>
	/// 拖放经过时边框高亮；被框选中时一直标成蓝色。
	/// </summary>
	void SetDropHighlight(bool on)
	{
		Frame.BorderBrush = on ? Frozen(Color.FromArgb(0xE6, 0x60, 0xA5, 0xFA)) : _fenceSelected ? Frozen(Color.FromArgb(0xCC, 0x60, 0xA5, 0xFA)) : _frameBorder;
	}

	protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
	{
		base.OnDpiChanged(oldDpi, newDpi);
		foreach (var item in _items)
		{
			RequestIcon(item);
		}
	}

	/// <summary>
	/// 窗口的 DPI 与所在显示器的不一致：缩放比例变化后分区窗口有时收不到通知，一直停在旧的 DPI。
	/// </summary>
	public bool HasStaleDpi() => GetDpiForRect(GetBounds()) != GetDpiForWindow(_hwnd);

	/// <summary>
	/// 缩放比例变化后按新的 DPI 显示：停在旧 DPI 的窗口改一下大小，系统就会按所在显示器重新判断
	/// （实测悬停展开一次即恢复）；最后按保存的位置和大小重新摆放，标题栏高度按新比例计算。
	/// </summary>
	public void RefreshDpi()
	{
		if (HasStaleDpi())
		{
			var rect = GetBounds();
			SetWindowPos(_hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Width + 1, rect.Height + 1, SWP_NOZORDER | SWP_NOACTIVATE);
		}
		ApplyBounds();
	}

	static SolidColorBrush Frozen(Color color)
	{
		var brush = new SolidColorBrush(color);
		brush.Freeze();
		return brush;
	}

	/// <summary>
	/// 文字阴影：加在文字的黑色副本上（见 TextShadow），副本下移 1、不透明度 0.75，与原来的 DropShadowEffect 参数一致。
	/// </summary>
	static BlurEffect CreateShadow()
	{
		var effect = new BlurEffect { Radius = 3 };
		effect.Freeze();
		return effect;
	}

	#endregion

	#region 悬停展开、标题栏按钮、淡入淡出

	/// <summary>
	/// 隐私模式：按当前状态给整个分区打码。露出时机是「鼠标指着时露出」时，图标由项目样式按单个露出（FenceStyles.xaml），
	/// 标题在鼠标指着标题栏时露出（标签、竖排标题、子文件夹路径都在标题栏里）。
	/// </summary>
	void ApplyPrivacy()
	{
		var state = Privacy.Current;
		Privacy.Apply(this, state, Privacy.AreaOf(Model), false);
		// 标签不跟着整个标题栏露出，只露出鼠标指着的那个；每个标签按它所属分区的区域打码。都由模板里的触发器设，
		// 这里只断开从标题栏继承来的值，不给标签写本地值（本地值会盖过鼠标指着时露出的触发器）
		Privacy.SetTitlesHidden(TabStrip, false);
		if (TabStrip.ItemsSource is List<FenceTab> tabs)
		{
			foreach (var tab in tabs)
			{
				tab.NotifyPrivacyChanged();
			}
		}
		if (state.RevealOnHover && _titleRevealed)
		{
			Privacy.SetTitlesHidden(TitleBar, false);
		}
		else
		{
			TitleBar.ClearValue(Privacy.TitlesHiddenProperty);
		}
	}

	void SetTitleRevealed(bool revealed)
	{
		_titleRevealTimer.Stop();
		ReleaseCarriedTab();
		if (revealed != _titleRevealed)
		{
			_titleRevealed = revealed;
			ApplyPrivacy();
		}
	}

	/// <summary>
	/// 切换过来的标签接着露出标题后，鼠标进了标题栏就交给 MouseEnter、MouseLeave，离开了标题栏就打码。
	/// </summary>
	void TitleRevealTimer_Tick(object? sender, EventArgs e)
	{
		var cursor = NativeMethods.GetCursorPos();
		if (_carriedTab != null && (_carriedTab.IsMouseOver || !IsVisible || !ItemOps.ScreenRect(_carriedTab).Contains(cursor)))
		{
			ReleaseCarriedTab();
		}
		if (TitleBar.IsMouseOver)
		{
			if (_carriedTab == null)
			{
				_titleRevealTimer.Stop();
			}
		}
		else if (!IsVisible || !ItemOps.ScreenRect(TitleBar).Contains(cursor))
		{
			SetTitleRevealed(false);
		}
	}

	/// <summary>
	/// 接着露出的标签交还给模板：鼠标已经真的指着它（触发器接手），或者离开了它。
	/// </summary>
	void ReleaseCarriedTab()
	{
		_carriedTab?.ClearValue(Privacy.TitlesHiddenProperty);
		_carriedTab = null;
	}

	/// <summary>
	/// 切换标签时，新标签上鼠标下面那个标签接着露出（新标签刚显示、鼠标没动，收不到 MouseEnter）。
	/// </summary>
	void CarryTabReveal()
	{
		UpdateLayout();
		var point = PointFromScreen(new Point(NativeMethods.GetCursorPos().X, NativeMethods.GetCursorPos().Y));
		for (var element = InputHitTest(point) as DependencyObject; element != null; element = VisualTreeHelper.GetParent(element))
		{
			if (element is FrameworkElement { Name: "TabHit" } tab)
			{
				_carriedTab = tab;
				Privacy.SetTitlesHidden(tab, false);
				_titleRevealTimer.Start();
				return;
			}
		}
	}

	protected override void OnMouseEnter(MouseEventArgs e)
	{
		base.OnMouseEnter(e);
		// 悬停时立即出现，移开后延迟消失
		_buttonsTimer.Stop();
		_collapseTimer.Stop();
		ShowTitleButtons(true);
		if (!Model.RolledUp || _tempExpanded)
		{
			return;
		}
		// 藏起来的分区不管「悬停展开」开没开都要能呼出来，停一会儿再展开，免得鼠标路过时误弹出
		if (_autoHidden)
		{
			if (Settings.AutoHideRevealDelay <= 0)
			{
				HoverExpand();
				return;
			}
			_revealTimer.Interval = TimeSpan.FromMilliseconds(Settings.AutoHideRevealDelay);
			RestartTimer(_revealTimer);
		}
		else if (Settings.ExpandOnHover)
		{
			HoverExpand();
		}
	}

	void HoverExpand()
	{
		_tempExpanded = true;
		// 展开的部分盖住普通应用和旁边的分区，鼠标才点得到被挡住的图标
		SyncExpandedZOrder();
		_manager.BringToFront(this);
		ApplyRollBounds();
	}

	void RevealTimer_Tick(object? sender, EventArgs e)
	{
		_revealTimer.Stop();
		if (_autoHidden && Model.RolledUp && !_tempExpanded && GetBounds().Contains(NativeMethods.GetCursorPos()))
		{
			HoverExpand();
		}
	}

	/// <summary>
	/// 按住 Alt 在分区任意位置按下左键拖动：移动整个分区（隐藏了标题栏的分区靠它拖动，其他分区也可以这样拖），吸附、框选后一起移动照常。
	/// </summary>
	protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
	{
		base.OnPreviewMouseLeftButtonDown(e);
		if (e.Handled || Keyboard.Modifiers != ModifierKeys.Alt || Model.Locked || TitleEditor.IsVisible || IsInside<TextBox>(e.OriginalSource))
		{
			return;
		}
		e.Handled = true;
		CommitAllRenames();
		if (!_manager.IsFenceSelected(this))
		{
			_manager.ClearFenceSelection();
		}
		try
		{
			DragMove();
		}
		catch (InvalidOperationException)
		{
			// 鼠标已松开时 DragMove 会抛异常，忽略即可
		}
	}

	protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
	{
		base.OnPreviewMouseDown(e);
		_manager.BringToFront(this);
	}

	protected override void OnMouseLeave(MouseEventArgs e)
	{
		base.OnMouseLeave(e);
		SetTitlePeek(false);
		if (_unlocked)
		{
			// 能离开说明鼠标回到过分区，刚解锁的宽限到此为止
			_relockGraceUntil = DateTime.MinValue;
			_relockTimer.Interval = RelockDelay;
			RestartTimer(_relockTimer);
		}
		_revealTimer.Stop();
		RestartTimer(_buttonsTimer);
		if (_tempExpanded)
		{
			RestartTimer(_collapseTimer);
		}
	}

	protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
	{
		base.OnPreviewMouseUp(e);
		// 鼠标侧键「后退」返回上一级文件夹
		if (e.ChangedButton == MouseButton.XButton1 && _subFolder != null)
		{
			NavigateUp();
			e.Handled = true;
		}
	}

	void CollapseTimer_Tick(object? sender, EventArgs e)
	{
		_collapseTimer.Stop();
		if (!_tempExpanded)
		{
			return;
		}
		// 鼠标仍在窗口内、正在移动或调整大小（吸附时边框与鼠标会错开）、菜单打开、拖放或重命名进行中时保持展开，稍后再检查
		if (GetBounds().Contains(NativeMethods.GetCursorPos()) || _inSizeMove || _menuOpen || _dragInside || IsEditing())
		{
			RestartTimer(_collapseTimer);
			return;
		}
		_tempExpanded = false;
		ApplyRollBounds();
		// 没有收起动画时这里就放回桌面层；有动画时等播完（见 ApplyRollBounds）
		SyncExpandedZOrder();
	}

	/// <summary>
	/// 悬停展开或拖放展开期间临时盖住普通应用；收起动画播完、隐藏或关闭后再回到桌面层。固定展开不置顶。
	/// </summary>
	/// <param name="deferCollapse">收起动画还在播时先不放回去，让收起过程仍显示在应用上面。</param>
	void SyncExpandedZOrder(bool deferCollapse = true)
	{
		if (_hwnd == IntPtr.Zero)
		{
			return;
		}
		bool raise = IsVisible && _tempExpanded;
		if (deferCollapse && !raise && IsVisible && _rollClip != null)
		{
			return;
		}
		if (raise)
		{
			DesktopHost.RaiseExpanded(_hwnd, BackdropHandle);
		}
		else
		{
			DesktopHost.LowerExpanded(_hwnd);
		}
	}

	/// <summary>
	/// 切换标签或拆出标签时，新显示的分区接过悬停展开的置顶。窗口还没显示时先记下，显示时再摆。固定展开不置顶，不用接。
	/// </summary>
	public void CopyExpandStateFrom(FenceWindow current)
	{
		_tempExpanded = current._tempExpanded;
		if (_tempExpanded)
		{
			RestartTimer(_collapseTimer);
		}
	}

	/// <summary>
	/// 鼠标移开后多久收起悬停展开的分区（设置 → 分区）。
	/// </summary>
	public void ApplyCollapseDelay() => _collapseTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, Settings.CollapseDelay));

	static void RestartTimer(DispatcherTimer timer)
	{
		timer.Stop();
		timer.Start();
	}

	void ShowTitleButtons(bool visible)
	{
		var animation = new DoubleAnimation(visible ? 1 : 0, TimeSpan.FromMilliseconds(visible ? 0 : 200));
		TitleButtons.BeginAnimation(OpacityProperty, animation);
	}

	bool IsEditing() => TitleEditor.IsVisible || FilterBox.IsKeyboardFocusWithin || _items.Any(i => i.IsRenaming);

	public void FadeOut()
	{
		var animation = new DoubleAnimation(0, TimeSpan.FromMilliseconds(FadeMilliseconds));
		animation.Completed += (_, _) =>
		{
			// 淡出过程中可能又被要求显示
			if (_manager.FencesHidden)
			{
				Hide();
			}
		};
		BeginAnimation(OpacityProperty, animation);
	}

	public void FadeIn()
	{
		if (_manager.IsHiddenTab(this))
		{
			// 不显示的标签也跟着淡出过，不透明度停在 0：撤掉，否则之后切换到它时整个分区是透明的
			BeginAnimation(OpacityProperty, null);
			Opacity = 1;
			return;
		}
		if (!IsVisible)
		{
			BeginAnimation(OpacityProperty, null);
			Opacity = 0;
			Show();
			PlaceAboveDesktop();
		}
		BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(FadeMilliseconds)));
	}

	#endregion

	#region 内容加载

	public void OnFolderChanged()
	{
		if (_allowClose)
		{
			return;
		}
		// 映射的文件夹换了，或进入的子文件夹被删除、改名，回到映射的文件夹
		if (_subFolder != null && (!PathUtil.IsUnder(_subFolder, Model.FolderPath) || !Directory.Exists(_subFolder)))
		{
			_subFolder = null;
			UpdateTitle();
		}
		// 桌面分区的内容来自桌面视图，由管理器在桌面变化时刷新，不需要监视文件夹
		if (Model.IsPortal)
		{
			StartWatcher();
		}
		else
		{
			StopWatcher();
		}
		RefreshItems();
	}

	/// <summary>
	/// 映射的文件夹被外部删除或恢复时刷新（由管理器定时调用）。
	/// </summary>
	public void CheckFolder()
	{
		if (Model.IsPortal && Directory.Exists(CurrentFolder) != _folderExisted)
		{
			OnFolderChanged();
			return;
		}
		// 按修改时间筛选的智能分区：文件不变也会随时间过期，没有文件变化通知，隔一段时间重新筛一次；不筛选的子文件夹里不用重读
		if (ActiveSmart?.ModifiedWithinDays != null && DateTime.Now - _smartLoaded > SmartRefreshInterval)
		{
			RefreshItems();
		}
	}

	/// <summary>
	/// 文件操作之后稍后刷新：桌面分区要等资源管理器更新桌面视图，映射分区直接重读文件夹。
	/// </summary>
	public void ScheduleRefresh()
	{
		if (_allowClose)
		{
			return;
		}
		if (IsDesktopFence)
		{
			_manager.RefreshDesktopSoon();
			return;
		}
		_refreshTimer.Stop();
		_refreshTimer.Start();
	}

	/// <summary>
	/// 手动刷新（菜单「刷新」、F5）：重新读取项目，并作废这些图标的缓存、重新加载。缓存只按文件修改时间失效，
	/// 角标状态变了（如 git 提交）而没收到 Shell 变更通知时，手动刷新一下就能更新。
	/// </summary>
	void RefreshByUser()
	{
		if (IsDesktopFence)
		{
			_manager.DesktopItems?.RefreshAndRepair();
		}
		RefreshItems();
		var paths = _items.Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
		ShellIconLoader.Invalidate(paths.Contains);
		ReloadIcons(paths.Contains);
	}

	public void RefreshItems()
	{
		if (_allowClose)
		{
			return;
		}
		var fresh = IsDesktopFence ? LoadMembers() : LoadFolder();
		int loaded = fresh.Count;
		if (_filter.Length > 0)
		{
			fresh.RemoveAll(item => PinyinMatcher.Rank(item.DisplayName, _filter) == null);
		}
		Sort(fresh);
		ApplyFreeCells(fresh);
		SyncItems(fresh);
		foreach (var item in fresh)
		{
			item.IsInFlight = _arriving.Contains(item.FullPath);
			RequestIcon(item);
		}
		ApplyCutState();
		ApplyHighlights();
		EmptyHint.Text = loaded > 0 && _filter.Length > 0 ? $"没有名称匹配「{FilterBox.Text.Trim()}」的项目"
				: IsDesktopFence ? "把桌面图标拖到这里"
				: !_folderExisted ? $"文件夹不存在\n{CurrentFolder}"
				: ActiveSmart != null ? "没有符合条件的文件"
				: "拖放文件到这里";
		EmptyHint.Visibility = fresh.Count == 0 && !IsLockedAway ? Visibility.Visible : Visibility.Collapsed;
	}

	/// <summary>
	/// 桌面分区：按成员列表从桌面视图中取出项目，显示名与桌面上的一致；暂时不在桌面上的成员不显示。
	/// </summary>
	List<FenceItem> LoadMembers()
	{
		var desktop = _manager.DesktopItems;
		if (desktop?.Snapshot == null)
		{
			// 还没读到桌面视图（资源管理器未就绪），保留现有内容
			return _items.ToList();
		}
		var existing = new Dictionary<string, FenceItem>(StringComparer.OrdinalIgnoreCase);
		foreach (var item in _items)
		{
			existing.TryAdd(item.FullPath, item);
		}
		var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var fresh = new List<FenceItem>();
		foreach (var key in Model.Members)
		{
			if (desktop.Find(key) is not DesktopEntry entry || !added.Add(entry.Key))
			{
				continue;
			}
			// 仅大小写不同的重命名会命中旧条目，此时按新名称重建
			if (existing.TryGetValue(entry.Key, out var item) && string.Equals(item.FullPath, entry.Key, StringComparison.Ordinal))
			{
				if (item.Update(entry))
				{
					item.IconPixelSize = 0;
				}
			}
			else
			{
				item = FenceItem.Create(entry);
			}
			fresh.Add(item);
		}
		return fresh;
	}

	List<FenceItem> LoadFolder()
	{
		var folder = CurrentFolder;
		_folderExisted = Directory.Exists(folder);
		var existing = _items.ToDictionary(i => i.FullPath, StringComparer.OrdinalIgnoreCase);
		var fresh = new List<FenceItem>();
		if (!_folderExisted)
		{
			return fresh;
		}
		bool showHidden = Settings.ShowHiddenFiles;
		bool showProtected = showHidden && DesktopHost.ShowsProtectedFiles();
		var smart = ActiveSmart;
		var now = DateTime.Now;
		_smartLoaded = now;
		try
		{
			foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos())
			{
				if (smart != null && !smart.Matches(info, now))
				{
					continue;
				}
				// 和资源管理器一样只看隐藏属性，只带系统属性的照常显示；同时带系统属性的是 desktop.ini 这类受保护的文件，还要资源管理器设置了显示它们
				var attributes = info.Attributes;
				if ((attributes & FileAttributes.Hidden) != 0 && ((attributes & FileAttributes.System) != 0 ? !showProtected : !showHidden))
				{
					continue;
				}
				// 仅大小写不同的重命名会命中旧条目，此时按新名称重建
				if (existing.TryGetValue(info.FullName, out var item) && string.Equals(item.FullPath, info.FullName, StringComparison.Ordinal))
				{
					if (item.Refresh(info))
					{
						item.IconPixelSize = 0;
					}
				}
				else
				{
					item = FenceItem.Create(info);
				}
				fresh.Add(item);
			}
		}
		catch (Exception ex)
		{
			Log.Warn($"读取分区文件夹失败：{folder}", ex);
		}
		return fresh;
	}

	/// <summary>
	/// 剪贴板里被剪切的图标半透明显示。
	/// </summary>
	public void ApplyCutState()
	{
		foreach (var item in _items)
		{
			item.IsCut = _manager.IsCut(item.FullPath);
		}
	}

	/// <summary>
	/// 用户标了高亮的图标铺上彩色底块。
	/// </summary>
	public void ApplyHighlights()
	{
		foreach (var item in _items)
		{
			item.Highlight = _manager.HighlightOf(item.FullPath);
		}
	}

	/// <summary>
	/// 飞入动画全部落定后，飞过的图标的高亮底色一起淡入，见 FenceItem.IsHighlightPending。
	/// </summary>
	public void RevealHighlights()
	{
		foreach (var item in _items)
		{
			item.IsHighlightPending = false;
		}
	}

	/// <summary>
	/// 把桌面项目加入本分区（已从其他分区移出），新成员排在自定义顺序的最后。
	/// </summary>
	public void AddMembers(IEnumerable<string> keys)
	{
		foreach (var key in keys)
		{
			if (!Model.Members.Contains(key, StringComparer.OrdinalIgnoreCase))
			{
				Model.Members.Add(key);
			}
		}
		RefreshItems();
	}

	public FenceItem? FindItem(string key) => _items.FirstOrDefault(i => string.Equals(i.FullPath, key, StringComparison.OrdinalIgnoreCase));

	/// <summary>
	/// 一键整理时这些图标将从桌面飞来：归入本分区后先不显示，飞到时再由 CompleteArrival 显示。
	/// </summary>
	public void ExpectArrivals(IEnumerable<string> keys) => _arriving.UnionWith(keys);

	public void CompleteArrival(string key)
	{
		_arriving.Remove(key);
		if (FindItem(key) is { } item)
		{
			item.IsInFlight = false;
		}
	}

	/// <summary>
	/// 只留下这些还要飞来的图标，其余等着飞来的都直接显示（启动动画里没有起点或图像的图标不飞）。
	/// </summary>
	public void KeepArrivals(IEnumerable<string> keys)
	{
		_arriving.IntersectWith(keys);
		foreach (var item in _items)
		{
			item.IsInFlight = _arriving.Contains(item.FullPath);
		}
	}

	/// <summary>
	/// 图标图像在屏幕上的位置（物理像素），一键整理动画的终点、删除分区动画的起点；分区没显示、已卷起，或图标不在可见范围内（分区小了要滚动）时返回 null。
	/// </summary>
	public RECT? GetIconRect(string key)
	{
		if (!IsVisible || IsCollapsed || FindItem(key) is not { } item
				|| ItemsList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container
				|| ItemOps.FindChild<Image>(container, "IconImage") is not { IsVisible: true } image)
		{
			return null;
		}
		var rect = ItemOps.ScreenRect(image);
		var viewport = ItemOps.ScreenRect(ContentHost);
		bool inside = rect.Left >= viewport.Left && rect.Top >= viewport.Top && rect.Right <= viewport.Right && rect.Bottom <= viewport.Bottom;
		return inside ? rect : null;
	}

	/// <summary>
	/// 自定义顺序中记录项目的方式：桌面分区记完整解析名（用户桌面和公共桌面可能有同名文件），映射分区记文件名。
	/// </summary>
	string OrderKey(FenceItem item) => IsDesktopFence ? item.FullPath : item.FileName;

	string OrderKey(string key) => IsDesktopFence ? key : Path.GetFileName(key);

	void Sort(List<FenceItem> items)
	{
		// 自定义顺序只记映射的文件夹本身，进入子文件夹后按名称排列
		var sortBy = Model.SortBy == SortField.Custom && _subFolder != null ? SortField.Name : Model.SortBy;
		bool custom = sortBy == SortField.Custom;
		var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; custom && i < Model.CustomOrder.Count; i++)
		{
			rank.TryAdd(Model.CustomOrder[i], i);
		}
		// 自定义顺序里没有的（新加入的）项目排在最后
		int Rank(FenceItem item) => rank.TryGetValue(OrderKey(item), out int index) ? index : int.MaxValue;
		Comparison<FenceItem> byField = sortBy switch
		{
			SortField.Name => (a, b) => StrCmpLogicalW(a.DisplayName, b.DisplayName),
			SortField.Type => (a, b) => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase),
			SortField.Size => (a, b) => a.Size.CompareTo(b.Size),
			SortField.Modified => (a, b) => a.Modified.CompareTo(b.Modified),
			SortField.Custom => (a, b) => Rank(a).CompareTo(Rank(b)),
		};
		int direction = !custom && Model.SortDescending ? -1 : 1;
		// 置顶的图标按置顶的先后排在最前面（只记映射的文件夹本身，子文件夹里不置顶）
		var pinned = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; _subFolder == null && i < Model.Pinned.Count; i++)
		{
			pinned.TryAdd(Model.Pinned[i], i);
		}
		int PinRank(FenceItem item) => pinned.TryGetValue(OrderKey(item), out int index) ? index : int.MaxValue;
		items.Sort((a, b) =>
		{
			if (pinned.Count > 0 && PinRank(a).CompareTo(PinRank(b)) is int pin && pin != 0)
			{
				return pin;
			}
			// 与资源管理器一致：文件夹始终排在文件前面（自定义顺序完全按用户的摆放）
			if (!custom && a.IsFolder != b.IsFolder)
			{
				return a.IsFolder ? -1 : 1;
			}
			int result = byField(a, b);
			if (result == 0)
			{
				result = StrCmpLogicalW(a.DisplayName, b.DisplayName);
			}
			return result * direction;
		});
	}

	/// <summary>
	/// 自由摆放：按记下的格子设好每个图标的位置，没记的为 -1（接在最后面排）；不是自由摆放时都清成 -1。
	/// </summary>
	void ApplyFreeCells(List<FenceItem> items)
	{
		var cells = new Dictionary<string, FreeCell>(StringComparer.OrdinalIgnoreCase);
		if (UsesFreeLayout)
		{
			foreach (var cell in Model.FreeCells)
			{
				cells.TryAdd(cell.Key, cell);
			}
		}
		foreach (var item in items)
		{
			var cell = cells.GetValueOrDefault(OrderKey(item));
			item.FreeColumn = cell?.Column ?? -1;
			item.FreeRow = cell?.Row ?? -1;
		}
		FindDescendant<FreeGridPanel>(ItemsList)?.InvalidateMeasure();
	}

	/// <summary>
	/// 自由摆放时把这些项目（OrderKey 形式的键）挪到 target 格子：按现在的先后依次放进从 target 开始、没被别的图标占着的格子；
	/// target 为空时不挪。挪之前把所有图标现在所在的格子都记下来，没记过格子的图标不会因为别的图标挪动而跳位置。
	/// </summary>
	void MoveToFreeCell(IReadOnlyList<string> keys, (int Column, int Row)? target)
	{
		if (target is not (int column, int row) || FindDescendant<FreeGridPanel>(ItemsList) is not FreeGridPanel panel)
		{
			return;
		}
		int columns = panel.Columns;
		var placed = new Dictionary<string, (int Column, int Row)>(StringComparer.OrdinalIgnoreCase);
		// 现在看不到的图标（桌面分区暂时不在桌面上的成员）留着原来的记录
		foreach (var cell in Model.FreeCells)
		{
			placed.TryAdd(cell.Key, (cell.Column, cell.Row));
		}
		var shown = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		foreach (var item in _items)
		{
			var key = OrderKey(item);
			if (ItemsList.ItemContainerGenerator.ContainerFromItem(item) is UIElement container && panel.CellOf(container) is { } cell)
			{
				placed[key] = cell;
				shown.TryAdd(key, cell.Row * columns + cell.Column);
			}
		}
		// 挪动的图标按现在的先后排，新放进来的（还没显示）排在后面
		var queue = keys.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(k => shown.TryGetValue(k, out int index) ? index : int.MaxValue)
				.ToList();
		foreach (var key in queue)
		{
			placed.Remove(key);
		}
		var used = placed.Values.Where(c => c.Column < columns).ToHashSet();
		int next = row * columns + Math.Clamp(column, 0, columns - 1);
		foreach (var key in queue)
		{
			while (used.Contains((next % columns, next / columns)))
			{
				next++;
			}
			var cell = (next % columns, next / columns);
			used.Add(cell);
			placed[key] = cell;
		}
		Model.FreeCells = placed.Select(p => new FreeCell { Key = p.Key, Column = p.Value.Column, Row = p.Value.Row }).ToList();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 打开自由摆放：从现在的样子开始（清掉以前记的格子，按当前排序依次排好），只在图标视图里起作用，不是图标视图时切过去。
	/// </summary>
	void SetFreeLayout()
	{
		if (Model.View != FenceView.Icons)
		{
			Model.View = FenceView.Icons;
		}
		Model.FreeLayout = true;
		Model.FreeCells = [];
		ApplyViewMode();
		RefreshItems();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 自由摆放时去掉所有空格：清掉记下的格子，按当前排序重新排紧。
	/// </summary>
	void CompactFreeLayout()
	{
		Model.FreeCells = [];
		RefreshItems();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 增量同步到界面集合，保留已有项的容器与选中状态。
	/// </summary>
	void SyncItems(List<FenceItem> target)
	{
		var keep = new HashSet<FenceItem>(target);
		for (int i = _items.Count - 1; i >= 0; i--)
		{
			if (!keep.Contains(_items[i]))
			{
				_items.RemoveAt(i);
			}
		}
		for (int i = 0; i < target.Count; i++)
		{
			var item = target[i];
			int index = i < _items.Count && _items[i] == item ? i : _items.IndexOf(item);
			if (index < 0)
			{
				_items.Insert(i, item);
			}
			else if (index != i)
			{
				_items.Move(index, i);
			}
		}
	}

	/// <summary>
	/// 重新加载全部图标，加载完成前保留旧图标。
	/// </summary>
	/// <param name="match">只重新加载路径符合条件的图标；为空时全部重新加载。</param>
	public void ReloadIcons(Func<string, bool>? match = null)
	{
		foreach (var item in _items)
		{
			if (match != null && !match(item.FullPath))
			{
				continue;
			}
			item.IconPixelSize = 0;
			RequestIcon(item);
		}
	}

	void RequestIcon(FenceItem item)
	{
		int pixels = (int)Math.Round(IconDip * ScaleFactor);
		if (item.IconPixelSize == pixels)
		{
			return;
		}
		item.IconPixelSize = pixels;
		ShellIconLoader.Request(item.FullPath, pixels, item.Modified, image =>
		{
			if (image != null && item.IconPixelSize == pixels)
			{
				item.Icon = image;
			}
		}, item.IconKey);
	}

	void StartWatcher()
	{
		StopWatcher();
		var folder = CurrentFolder;
		if (!Directory.Exists(folder))
		{
			return;
		}
		try
		{
			var watcher = new FileSystemWatcher(folder)
			{
				IncludeSubdirectories = false,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
			};
			watcher.Created += OnFolderEvent;
			watcher.Deleted += OnFolderEvent;
			watcher.Changed += OnFolderEvent;
			watcher.Renamed += OnFolderEvent;
			// 映射文件夹里改名时高亮跟着走（桌面上的改名由 DesktopItems 统一处理）
			watcher.Renamed += (_, e) => Dispatcher.InvokeAsync(() => _manager.RenameHighlight(e.OldFullPath, e.FullPath));
			watcher.Error += (_, _) => Dispatcher.InvokeAsync(OnFolderChanged);
			watcher.EnableRaisingEvents = true;
			_watcher = watcher;
		}
		catch (Exception ex)
		{
			Log.Warn($"监视分区文件夹失败：{folder}", ex);
		}
	}

	public void StopWatcher()
	{
		_watcher?.Dispose();
		_watcher = null;
	}

	void OnFolderEvent(object sender, FileSystemEventArgs e) => Dispatcher.InvokeAsync(ScheduleRefresh);

	#endregion

	#region 鼠标：选择、框选、拖出、右键

	/// <summary>
	/// 在分区里按下鼠标（任意键，含空白处）时单选，取消桌面和其他分区的选择。按着 Ctrl/Shift 是追加选择，不取消；
	/// 按在已选中的图标上时先保留整组选择（可能要一起拖动或弹出它们的右键菜单），左键没拖动的话抬起时再只选它。
	/// </summary>
	void ItemsList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
	{
		if (IsAdditive || IsInside<ScrollBar>(e.OriginalSource) || IsInside<TextBox>(e.OriginalSource))
		{
			return;
		}
		if (ItemFromSource(e.OriginalSource) is FenceItem item && ItemsList.SelectedItems.Contains(item))
		{
			return;
		}
		_manager.OnSelectionScopeActivated(this);
	}

	/// <summary>
	/// 不是鼠标单击造成的选中（方向键、拖入后选中新项目等）同样是单选，取消别处的选择；按着 Ctrl/Shift 时是追加。
	/// </summary>
	void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		_expandedName = ItemOps.ExpandSelectedName(ItemsList, e, _expandedName, CanExpandNames);
		if (e.AddedItems.Count > 0 && !IsAdditive)
		{
			_manager.OnSelectionScopeActivated(this);
		}
	}

	void ItemsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (IsInside<ScrollBar>(e.OriginalSource) || IsInside<TextBox>(e.OriginalSource))
		{
			return;
		}
		CommitAllRenames();
		var item = ItemFromSource(e.OriginalSource);
		_clickRename.Press(e, item, _manager.AllSelectedItems() is [var only] && only == item);
		_pressPoint = e.GetPosition(ContentHost);
		_pressedItem = item;
		_deferSelection = false;

		if (item == null)
		{
			BeginRubberBand(false);
			e.Handled = true;
			return;
		}
		if (e.ClickCount >= 2)
		{
			// 单击打开时第一下抬起时已经打开过，双击的第二下不再打开
			if (!Settings.FenceSingleClickOpen)
			{
				if (ItemsList.SelectedItems.Contains(item))
				{
					OpenSelected();
				}
				else
				{
					OpenItems([item]);
				}
			}
			_pressedItem = null;
			e.Handled = true;
			return;
		}
		if (ItemsList.SelectedItems.Contains(item) && Keyboard.Modifiers == ModifierKeys.None)
		{
			// 在已选中的项上按下时先不改选择，便于拖动整组文件；没有拖动的话抬起时再单选它
			_deferSelection = true;
			FocusItem(item);
			e.Handled = true;
		}
	}

	void ItemsList_PreviewMouseMove(object sender, MouseEventArgs e)
	{
		if (_rubberBand)
		{
			if ((_rubberRight ? e.RightButton : e.LeftButton) == MouseButtonState.Pressed)
			{
				UpdateRubberBand(e.GetPosition(ContentHost));
			}
			else
			{
				EndRubberBand();
			}
			e.Handled = true;
			return;
		}
		if (_pressedItem == null)
		{
			return;
		}
		if (e.LeftButton != MouseButtonState.Pressed)
		{
			_pressedItem = null;
			return;
		}
		// 屏蔽列表自带的"按住拖动扩选"，改为拖出文件
		e.Handled = true;
		var position = e.GetPosition(ContentHost);
		if (!ExceedsDragThreshold(position))
		{
			return;
		}
		var item = _pressedItem;
		_pressedItem = null;
		_deferSelection = false;
		if (!ItemsList.SelectedItems.Contains(item))
		{
			ItemsList.UnselectAll();
			ItemsList.SelectedItem = item;
		}
		var (items, desktop) = _manager.SelectionForShell(this);
		StartDragOut(items, desktop, item);
	}

	void ItemsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (_rubberBand)
		{
			EndRubberBand();
			e.Handled = true;
			return;
		}
		if (_deferSelection && _pressedItem != null)
		{
			_manager.OnSelectionScopeActivated(this);
			ItemsList.UnselectAll();
			ItemsList.SelectedItem = _pressedItem;
		}
		if (Settings.FenceSingleClickOpen)
		{
			// 单击打开（B 站评论建议）：没有拖动、抬起时还在按下的图标上就打开它；按住 Ctrl、Shift 是多选，不打开
			if (_pressedItem != null && Keyboard.Modifiers == ModifierKeys.None)
			{
				OpenItems([_pressedItem]);
			}
		}
		else
		{
			// 没有拖动、抬起时还在按下的图标上：单击的是已选中图标的名称时，过一会儿开始改名
			_clickRename.Release(_pressedItem);
		}
		_deferSelection = false;
		_pressedItem = null;
	}

	/// <summary>
	/// 和资源管理器一样，在空白处按住右键拖动也是框选，松开时弹出右键菜单（见 ItemsList_MouseRightButtonUp）。
	/// </summary>
	void ItemsList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (_rubberBand || IsInside<ScrollBar>(e.OriginalSource) || IsInside<TextBox>(e.OriginalSource) || ItemFromSource(e.OriginalSource) != null)
		{
			return;
		}
		CommitAllRenames();
		_pressPoint = e.GetPosition(ContentHost);
		BeginRubberBand(true);
		e.Handled = true;
	}

	void ItemsList_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
	{
		_clickRename.Cancel();
		var point = NativeMethods.GetCursorPos();
		if (_rubberBand && _rubberRight)
		{
			bool dragged = _rubberShown;
			EndRubberBand();
			// 拖出了选框：框住了图标就弹出它们的右键菜单，没框住就弹出分区菜单；只是单击时照常处理
			if (dragged)
			{
				if (ItemsList.SelectedItems.Count > 0)
				{
					var (selected, onDesktop) = _manager.SelectionForShell(this);
					ShowItemMenu(selected, onDesktop, point, (FenceItem)ItemsList.SelectedItems[0]!);
				}
				else
				{
					ShowBackgroundMenu(point);
				}
				e.Handled = true;
				return;
			}
		}
		if (IsInside<ScrollBar>(e.OriginalSource) || IsInside<TextBox>(e.OriginalSource))
		{
			return;
		}
		CommitAllRenames();
		var item = ItemFromSource(e.OriginalSource);
		if (item == null)
		{
			ItemsList.UnselectAll();
			ShowBackgroundMenu(point);
		}
		else
		{
			if (!ItemsList.SelectedItems.Contains(item))
			{
				ItemsList.UnselectAll();
				ItemsList.SelectedItem = item;
			}
			var (items, desktop) = _manager.SelectionForShell(this);
			ShowItemMenu(items, desktop, point, item);
		}
		e.Handled = true;
	}

	/// <param name="right">按住的是右键。</param>
	void BeginRubberBand(bool right)
	{
		if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
		{
			ItemsList.UnselectAll();
		}
		_rubberBase = ItemsList.SelectedItems.Cast<FenceItem>().ToHashSet();
		_rubberBand = true;
		_rubberRight = right;
		ItemsList.Focus();
		ItemsList.CaptureMouse();
	}

	void UpdateRubberBand(Point current)
	{
		if (!_rubberShown)
		{
			if (!ExceedsDragThreshold(current))
			{
				return;
			}
			_rubberShown = true;
		}
		var rect = new Rect(_pressPoint, current);
		// 选框画在单独的小窗口里，不让整个分区跟着鼠标重画（见 DrawFrameWindow）；伸出放图标区域的部分不画
		var area = ItemOps.ScreenRect(ContentHost);
		var from = ContentHost.PointToScreen(rect.TopLeft);
		var to = ContentHost.PointToScreen(rect.BottomRight);
		_marquee ??= DrawFrameWindow.CreateMarquee();
		_marquee.ShowAt(new RECT(Math.Max(area.Left, (int)Math.Round(from.X)), Math.Max(area.Top, (int)Math.Round(from.Y)),
				Math.Min(area.Right, (int)Math.Round(to.X)), Math.Min(area.Bottom, (int)Math.Round(to.Y))));
		foreach (var item in _items)
		{
			if (ItemsList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container || !container.IsVisible)
			{
				continue;
			}
			var bounds = container.TransformToAncestor(ContentHost).TransformBounds(new Rect(container.RenderSize));
			bool selected = rect.IntersectsWith(bounds) || _rubberBase.Contains(item);
			if (container.IsSelected != selected)
			{
				container.IsSelected = selected;
			}
		}
	}

	void EndRubberBand()
	{
		_rubberBand = false;
		_rubberShown = false;
		_marquee?.Hide();
		ItemsList.ReleaseMouseCapture();
	}

	bool ExceedsDragThreshold(Point position)
	{
		return Math.Abs(position.X - _pressPoint.X) >= SystemParameters.MinimumHorizontalDragDistance
				|| Math.Abs(position.Y - _pressPoint.Y) >= SystemParameters.MinimumVerticalDragDistance;
	}

	/// <param name="items">拖动的图标，可能包含其他分区和桌面上一起选中的。</param>
	/// <param name="desktop">它们是不是桌面上的图标。</param>
	/// <param name="anchor">鼠标按下的那一项，拖动预览图按它生成。</param>
	void StartDragOut(List<FenceItem> items, bool desktop, FenceItem anchor)
	{
		if (items.Count == 0)
		{
			return;
		}
		Mouse.Capture(null);
		var image = ItemOps.CreateDragImage(ItemsList.ItemContainerGenerator.ContainerFromItem(anchor) as ListBoxItem, items.Count, ScaleFactor);
		ItemOps.DragOut(_hwnd, items, desktop, this, image);
		ScheduleRefresh();
	}

	FenceItem? ItemFromSource(object source)
	{
		if (source is not DependencyObject element)
		{
			return null;
		}
		return (ItemsControl.ContainerFromElement(ItemsList, element) as ListBoxItem)?.DataContext as FenceItem;
	}

	void FocusItem(FenceItem item)
	{
		if (ItemsList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
		{
			container.Focus();
		}
	}

	static bool IsInside<T>(object source) where T : DependencyObject => ItemOps.IsInside<T>(source);

	#endregion

	#region 标题栏

	/// <summary>
	/// 拖标题栏（包括标签）移动整个分区或整组标签；没有拖动、只是点了别的标签时切过去。
	/// 按住 Shift 拖标签时改为调整标签顺序，拖出标题栏就拆成独立分区。
	/// </summary>
	void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
	{
		if (TitleEditor.IsVisible)
		{
			return;
		}
		CommitAllRenames();
		// 拖动没被框选中的分区时取消框选
		if (!_manager.IsFenceSelected(this))
		{
			_manager.ClearFenceSelection();
		}
		if (e.ClickCount == 2)
		{
			// 刚点路径里的某一级跳过去，紧接着的这一下不当成双击卷起
			if (Environment.TickCount64 - _crumbClickedAt > GetDoubleClickTime())
			{
				ToggleRollUp();
			}
			e.Handled = true;
			return;
		}
		e.Handled = true;
		var tab = TabAt(e.OriginalSource);
		if (tab != null && !Model.Locked && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
		{
			_draggedTab = tab;
			_tabDetaching = false;
			TitleBar.CaptureMouse();
			return;
		}
		if (!Model.Locked)
		{
			var start = GetBounds();
			try
			{
				DragMove();
			}
			catch (InvalidOperationException)
			{
				// 鼠标已松开时 DragMove 会抛异常，忽略即可
			}
			if (!GetBounds().Equals(start))
			{
				return;
			}
		}
		if (tab != null && tab.Window != this)
		{
			_ = _manager.ActivateTabAsync(tab.Window, true);
		}
		// 没拖动、只是点了路径里的某一级：回到那一级
		if (CrumbAt(e.OriginalSource) is string folder)
		{
			_crumbClickedAt = Environment.TickCount64;
			NavigateTo(folder);
		}
	}

	void TitleBar_MouseMove(object sender, MouseEventArgs e)
	{
		if (_draggedTab is not FenceTab tab)
		{
			HoverTabByMouse(e);
			return;
		}
		var cursor = NativeMethods.GetCursorPos();
		// 离开标题栏超过一个标题栏的高度就是要拆出去，预览拆开后的位置
		int slack = (int)Math.Round(TitleBarDip * ScaleFactor);
		_tabDetaching = !TitleBarRect().Inflate(slack).Contains(cursor);
		if (_tabDetaching)
		{
			_detachPreview ??= DrawFrameWindow.CreateFrame();
			_detachPreview.ShowAt(tab.Window.LayoutBoundsOf(tab.Window.DetachedBoundsAt(cursor)));
			return;
		}
		_detachPreview?.Hide();
		if (TabIndexAt(cursor) is int index and >= 0)
		{
			_manager.MoveTab(tab.Window, index);
		}
	}

	/// <summary>
	/// 开了「悬停切换标签」时，鼠标停在别的标签上一会儿就切过去；移到别处重新计时，离开标题栏不切。
	/// </summary>
	void HoverTabByMouse(MouseEventArgs e)
	{
		var hovered = Settings.SwitchTabOnHover && e.LeftButton == MouseButtonState.Released ? TabAt(e.OriginalSource)?.Window : null;
		if (hovered == this)
		{
			hovered = null;
		}
		if (hovered == _mouseTab)
		{
			return;
		}
		_mouseTab = hovered;
		_mouseTabTimer.Stop();
		if (hovered != null)
		{
			_mouseTabTimer.Interval = TimeSpan.FromMilliseconds(Settings.TabHoverDelay);
			_mouseTabTimer.Start();
		}
	}

	void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (_draggedTab is not FenceTab tab)
		{
			return;
		}
		bool detach = _tabDetaching;
		EndTabDrag();
		if (detach)
		{
			_manager.DetachTab(tab.Window, NativeMethods.GetCursorPos());
		}
		e.Handled = true;
	}

	void TitleBar_LostMouseCapture(object sender, MouseEventArgs e) => EndTabDrag();

	void EndTabDrag()
	{
		_draggedTab = null;
		_tabDetaching = false;
		_detachPreview?.Hide();
		if (TitleBar.IsMouseCaptured)
		{
			TitleBar.ReleaseMouseCapture();
		}
	}

	async void TitleBar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
	{
		if (TitleEditor.IsVisible)
		{
			return;
		}
		e.Handled = true;
		var point = NativeMethods.GetCursorPos();
		// 右键点的是别的标签：先切过去，菜单作用于那个分区
		if (TabAt(e.OriginalSource) is FenceTab tab && tab.Window != this)
		{
			await _manager.ActivateTabAsync(tab.Window, true);
			tab.Window.ShowFenceMenu(point);
			return;
		}
		ShowFenceMenu(point);
	}

	/// <summary>
	/// 在标签条上滚动滚轮切换标签，到头不循环。
	/// </summary>
	void TitleBar_MouseWheel(object sender, MouseWheelEventArgs e)
	{
		var tabs = _manager.TabsOf(this);
		if (tabs.Count < 2)
		{
			return;
		}
		int index = tabs.IndexOf(this) + (e.Delta > 0 ? -1 : 1);
		if (index >= 0 && index < tabs.Count)
		{
			_ = _manager.ActivateTabAsync(tabs[index], IsActive);
		}
		e.Handled = true;
	}

	void RollButton_Click(object sender, RoutedEventArgs e) => ToggleRollUp();

	void FilterButton_Click(object sender, RoutedEventArgs e)
	{
		if (FilterHost.Visibility == Visibility.Visible)
		{
			CloseFilter(true);
		}
		else
		{
			OpenFilter();
		}
	}

	/// <summary>
	/// 映射分区内筛选（参考 Fences 7）：标题换成输入框，边输入边按名称筛选当前显示的文件夹，匹配规则和速览的搜索一样（全拼、首字母混输）。
	/// </summary>
	void OpenFilter()
	{
		if (!Model.IsPortal || IsLockedAway)
		{
			return;
		}
		ActivateForInput();
		FilterHost.Visibility = Visibility.Visible;
		FilterPlaceholder.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
		ShowTitleText(false);
		SetTitlePeek(true);
		Dispatcher.InvokeAsync(() =>
		{
			FilterBox.Focus();
			FilterBox.SelectAll();
		}, DispatcherPriority.Input);
	}

	/// <summary>
	/// 清空并收起筛选框；refresh 为 false 时不刷新图标（进入子文件夹时由调用方刷新，或者本来就没在筛选）。
	/// </summary>
	void CloseFilter(bool refresh)
	{
		if (FilterHost.Visibility != Visibility.Visible && _filter.Length == 0)
		{
			return;
		}
		bool filtered = _filter.Length > 0;
		_filter = string.Empty;
		FilterBox.Text = string.Empty;
		FilterHost.Visibility = Visibility.Collapsed;
		ShowTitleText(TitleEditor.Visibility != Visibility.Visible);
		if (filtered)
		{
			UpdateItemsPanel();
		}
		if (refresh && filtered)
		{
			RefreshItems();
		}
		SetTitlePeek(IsMouseOver && TitleBar.IsMouseOver);
	}

	void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
	{
		FilterPlaceholder.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
		var filter = PinyinMatcher.NormalizeQuery(FilterBox.Text);
		if (filter == _filter)
		{
			return;
		}
		bool panelChanged = (filter.Length == 0) != (_filter.Length == 0);
		_filter = filter;
		if (panelChanged)
		{
			UpdateItemsPanel();
		}
		RefreshItems();
		_scroller?.ScrollToTop();
	}

	/// <summary>
	/// Esc 清空并收起，回车打开第一个匹配的项目，下方向键转到图标上用方向键挑。
	/// </summary>
	void FilterBox_PreviewKeyDown(object sender, KeyEventArgs e)
	{
		switch (e.Key)
		{
			case Key.Escape:
				CloseFilter(true);
				e.Handled = true;
				break;
			case Key.Enter when _items.Count > 0:
				OpenItems([ItemsList.SelectedItem as FenceItem ?? _items[0]]);
				e.Handled = true;
				break;
			case Key.Down when _items.Count > 0:
				ItemsList.SelectedItem ??= _items[0];
				FocusItem((FenceItem)ItemsList.SelectedItem);
				e.Handled = true;
				break;
		}
	}

	/// <summary>
	/// 没输入东西就离开了筛选框：收起；输入了的留着，继续按它筛选，点放大镜或按 Esc 再收起。
	/// </summary>
	void FilterBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		if (FilterBox.Text.Length == 0)
		{
			CloseFilter(false);
		}
	}

	void MenuButton_Click(object sender, RoutedEventArgs e)
	{
		var corner = MenuButton.PointToScreen(new Point(0, MenuButton.ActualHeight));
		ShowFenceMenu(new POINT((int)corner.X, (int)corner.Y));
	}

	public void BeginTitleEdit()
	{
		ActivateForInput();
		TitleEditor.Text = Model.Title;
		ApplyTitleEditorOrientation();
		TitleEditor.Visibility = Visibility.Visible;
		SetTitlePeek(true);
		ShowTitleText(false);
		Dispatcher.InvokeAsync(() =>
		{
			TitleEditor.Focus();
			TitleEditor.SelectAll();
		}, DispatcherPriority.Input);
	}

	/// <summary>
	/// 标题栏竖放时改名框也竖排，和竖排标题一样每个字一行、字是正的：整个标题栏转了 90°，改名框再转回来，
	/// 宽度只放得下一个汉字、自动换行（两个西文字母也放不下，同样一个一行）。
	/// </summary>
	void ApplyTitleEditorOrientation()
	{
		bool vertical = _titleEdge is RollEdge.Left or RollEdge.Right;
		TitleEditor.LayoutTransform = vertical ? new RotateTransform(-90) : Transform.Identity;
		TitleEditor.TextWrapping = vertical ? TextWrapping.Wrap : TextWrapping.NoWrap;
		TitleEditor.TextAlignment = vertical ? TextAlignment.Center : TextAlignment.Left;
		// 文字宽一个字号，加上内边距、边框和 TextBox 内部给光标留的空
		TitleEditor.Width = vertical ? Math.Ceiling(TitleEditor.FontSize) + 10 : double.NaN;
		TitleEditor.HorizontalAlignment = HorizontalAlignment.Stretch;
	}

	void CommitTitleEdit(bool accept)
	{
		if (TitleEditor.Visibility != Visibility.Visible)
		{
			return;
		}
		TitleEditor.Visibility = Visibility.Collapsed;
		SetTitlePeek(IsMouseOver && TitleBar.IsMouseOver);
		ShowTitleText(true);
		var title = TitleEditor.Text.Trim();
		if (accept && title.Length > 0 && title != Model.Title)
		{
			_manager.RenameFence(this, title);
		}
	}

	void TitleEditor_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter)
		{
			CommitTitleEdit(true);
			e.Handled = true;
		}
		else if (e.Key == Key.Escape)
		{
			CommitTitleEdit(false);
			e.Handled = true;
		}
	}

	void TitleEditor_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitTitleEdit(true);

	#endregion

	#region 菜单

	void ShowFenceMenu(POINT point)
	{
		BeginFenceMenu();
		try
		{
			using var menu = new NativeMenu();
			menu.AddItems(FenceMenuItems(false));
			menu.Show(_hwnd, point);
		}
		finally
		{
			EndFenceMenu();
		}
	}

	/// <summary>
	/// 在分区空白处右键：映射分区和资源管理器一样弹出当前显示的文件夹（进了子文件夹就是子文件夹）的背景菜单，
	/// 分区菜单的各项插在「属性」前面；桌面分区、映射的文件夹不存在时弹出分区菜单。
	/// </summary>
	void ShowBackgroundMenu(POINT point)
	{
		var folder = CurrentFolder;
		if (IsDesktopFence || !Directory.Exists(folder))
		{
			ShowFenceMenu(point);
			return;
		}
		BeginFenceMenu();
		try
		{
			ShellContextMenu.ShowFolderBackground(_hwnd, folder, point, FenceMenuItems(true));
		}
		catch (Exception ex)
		{
			Log.Warn($"显示文件夹右键菜单失败：{folder}", ex);
		}
		finally
		{
			EndFenceMenu();
			ScheduleRefresh();
		}
	}

	void BeginFenceMenu()
	{
		_menuOpen = true;
		_buttonsTimer.Stop();
		ShowTitleButtons(true);
	}

	void EndFenceMenu()
	{
		_menuOpen = false;
		if (!IsMouseOver)
		{
			RestartTimer(_buttonsTimer);
			SetTitlePeek(false);
		}
	}

	/// <summary>
	/// 分区菜单的各项。
	/// </summary>
	/// <param name="inShellMenu">要插进系统的文件夹背景菜单：系统菜单里已有「粘贴」和「新建」→「文件夹」，不再重复。</param>
	List<ExtraMenuItem> FenceMenuItems(bool inShellMenu)
	{
		bool folderExists = IsDesktopFence || Directory.Exists(CurrentFolder);
		var separator = ExtraMenuItem.Separator;
		var items = new List<ExtraMenuItem>
		{
			new("新建", Children:
			[
				new("分区", () => _manager.CreateFence(near: this, editTitle: true)),
				new("文件夹映射分区…", () => _manager.CreatePortalFence(this)),
				new("智能分区", Children: _manager.SmartFenceMenuItems(this, null)),
			]),
			separator,
		};
		if (!inShellMenu)
		{
			items.Add(new("粘贴\tCtrl+V", PasteFromClipboard, Enabled: folderExists && !IsLockedAway && ItemOps.ClipboardHasFiles()));
			items.Add(new("新建文件夹", NewFolder, Enabled: folderExists && !IsLockedAway));
		}
		items.Add(new("刷新\tF5", RefreshByUser));
		items.Add(separator);

		bool free = Model.FreeLayout;
		bool custom = Model.SortBy == SortField.Custom || free;
		var sort = Enum.GetValues<SortField>()
				.Select(field => new ExtraMenuItem(field.DisplayName(), () => SetSort(field, Model.SortDescending), Checked: !free && Model.SortBy == field, Radio: true))
				.ToList();
		// 自由摆放只在图标视图里起作用，选了它会切到图标视图
		sort.Add(new("自由摆放（可以留空格）", SetFreeLayout, Checked: free, Radio: true));
		sort.Add(separator);
		sort.Add(new("递增", () => SetSort(Model.SortBy, false), Checked: !Model.SortDescending, Radio: true, Enabled: !custom));
		sort.Add(new("递减", () => SetSort(Model.SortBy, true), Checked: Model.SortDescending, Radio: true, Enabled: !custom));
		if (free)
		{
			sort.Add(separator);
			sort.Add(new("去掉空格，重新排紧", CompactFreeLayout, Enabled: Model.FreeCells.Count > 0));
		}
		items.Add(new("排序方式", Children: sort));

		var view = Enum.GetValues<IconSizeMode>()
				.Select(size => new ExtraMenuItem(size.DisplayName(), () => SetView(FenceView.Icons, size), Checked: Model.View == FenceView.Icons && EffectiveIconSize == size, Radio: true))
				.ToList();
		view.Add(new("列表", () => SetView(FenceView.List, Model.IconSize), Checked: Model.View == FenceView.List, Radio: true));
		view.Add(new("详细信息", () => SetView(FenceView.Details, Model.IconSize), Checked: Model.View == FenceView.Details, Radio: true));
		view.Add(separator);
		// 上面选了图标大小就是单独设置，勾上这一项清掉，改回跟随设置里的默认图标大小
		view.Add(new("图标大小跟随全局", () => SetView(Model.View, null), Checked: Model.IconSize == null));
		items.Add(new("查看", Children: view));

		// 颜色、不透明度、背景效果、边框、图标名称都收进「外观」
		var appearance = new List<ExtraMenuItem>();
		var colors = Appearance.ColorPresets
				.Select(preset => new ExtraMenuItem(preset.Name, () => SetColor(preset.Hex), Swatch: Appearance.ParseColor(preset.Hex, Colors.Black),
						Checked: string.Equals(Model.Color, preset.Hex, StringComparison.OrdinalIgnoreCase), Radio: true))
				.ToList();
		colors.Add(separator);
		colors.Add(new("自定义颜色…", PickCustomColor));
		colors.Add(new("跟随全局", () => SetColor(null), Checked: Model.Color == null, Radio: true));
		appearance.Add(new("背景颜色", Children: colors));

		// 单独设置的不透明度在对话框里用滑块精确调整；以前的预设档存的就是对应的小数（如 25% 存成 0.25），滑块直接显示成同样的百分比
		double opacityPercent = Math.Round(Math.Clamp(Model.Opacity ?? Settings.DefaultOpacity, 0, 1) * 100);
		appearance.Add(new("不透明度", Children:
		[
			new($"调整…（当前 {opacityPercent:0}%）", PickOpacity, Checked: Model.Opacity != null, Radio: true),
			separator,
			new("跟随全局", () =>
			{
				CloseOpacityDialog();
				SetOpacity(null);
			}, Checked: Model.Opacity == null, Radio: true),
		]));

		var effects = Enum.GetValues<BackgroundEffect>()
				.Select(effect => new ExtraMenuItem(effect.DisplayName(), () => SetBackground(effect), Checked: Model.Background == effect, Radio: true))
				.ToList();
		effects.Add(separator);
		effects.Add(new("跟随全局", () => SetBackground(null), Checked: Model.Background == null, Radio: true));
		appearance.Add(new("背景效果", Children: effects));

		appearance.Add(new("边框", Children:
		[
			new("显示", () => SetBorder(true), Checked: Model.Border == true, Radio: true),
			new("不显示", () => SetBorder(false), Checked: Model.Border == false, Radio: true),
			separator,
			new("跟随全局", () => SetBorder(null), Checked: Model.Border == null, Radio: true),
		]));
		// 只在图标视图里起作用；列表、详细信息视图总是显示名称
		appearance.Add(new("图标名称", Children:
		[
			new("显示", () => SetShowIconNames(true), Checked: Model.ShowIconNames == true, Radio: true),
			new("不显示", () => SetShowIconNames(false), Checked: Model.ShowIconNames == false, Radio: true),
			separator,
			new("跟随全局", () => SetShowIconNames(null), Checked: Model.ShowIconNames == null, Radio: true),
		]));
		appearance.Add(separator);
		appearance.Add(new("应用到所有分区…", () => _manager.ApplyAppearanceToAll(this), Enabled: Settings.Fences.Count > 1));
		items.Add(new("外观", Children: appearance));
		items.Add(separator);
		items.Add(new("重命名分区", BeginTitleEdit));
		var tabs = _manager.TabsOf(this);
		if (tabs.Count > 1)
		{
			int index = tabs.IndexOf(this);
			bool vertical = _titleEdge is RollEdge.Left or RollEdge.Right;
			items.Add(new("标签页", Children:
			[
				new(vertical ? "上移" : "左移", () => _manager.MoveTab(this, index - 1), Enabled: !Model.Locked && index > 0),
				new(vertical ? "下移" : "右移", () => _manager.MoveTab(this, index + 1), Enabled: !Model.Locked && index < tabs.Count - 1),
				separator,
				new("拆分为独立分区", () => _manager.DetachTab(this, null), Enabled: !Model.Locked),
			]));
		}
		items.Add(new(Model.RolledUp ? "展开分区" : "卷起分区", ToggleRollUp));
		// 卷起方向、卷起后自动隐藏、标题栏收进「卷起与标题栏」
		var edges = new List<ExtraMenuItem>
		{
			new("自动（按贴着的屏幕边）", () => SetRollDirection(null), Checked: Model.RollDirection == null, Radio: true),
			separator,
		};
		edges.AddRange(Enum.GetValues<RollEdge>().Select(edge => new ExtraMenuItem(edge.DisplayName(), () => SetRollDirection(edge), Checked: Model.RollDirection == edge, Radio: true)));
		var roll = new List<ExtraMenuItem> { new("卷起方向", Children: edges) };
		// 隐藏了标题栏的分区卷起后总是藏起来，这一项不起作用
		roll.Add(new(ShowsTitleBar ? "卷起后自动隐藏标题栏" : "卷起后自动隐藏标题栏（不显示标题栏时不可用）", Enabled: ShowsTitleBar, Children:
		[
			new("开启", () => SetAutoHide(true), Checked: Model.AutoHide == true, Radio: true),
			new("关闭", () => SetAutoHide(false), Checked: Model.AutoHide == false, Radio: true),
			separator,
			new(Settings.AutoHide ? "跟随全局（开启）" : "跟随全局（关闭）", () => SetAutoHide(null), Checked: Model.AutoHide == null, Radio: true),
		]));
		roll.Add(new("标题栏", Children:
		[
			new("显示", () => SetShowTitleBar(true), Checked: Model.ShowTitleBar == true, Radio: true),
			new("隐藏（按住 Alt 拖动分区）", () => SetShowTitleBar(false), Checked: Model.ShowTitleBar == false, Radio: true),
			separator,
			new(Settings.ShowTitleBars ? "跟随全局（显示）" : "跟随全局（隐藏）", () => SetShowTitleBar(null), Checked: Model.ShowTitleBar == null, Radio: true),
		]));
		items.Add(new("卷起与标题栏", Children: roll));
		items.Add(new("锁定", Children:
		[
			new("锁定位置和大小", ToggleLock, Checked: Model.Locked),
			new("密码锁（验证后才显示内容）", TogglePasswordLock, Checked: Model.PasswordLocked),
		]));
		if (Model.IsPortal)
		{
			items.Add(new("文件夹", Children:
			[
				new("在资源管理器中打开", OpenFolderInExplorer, Enabled: folderExists && !IsLockedAway),
				new("复制文件夹路径", CopyFolderPath),
				Model.Smart != null
						? new("修改筛选条件…", () => _manager.EditSmartFence(this))
						: new("更换映射文件夹…", () => _manager.ChangePortalFolder(this)),
			]));
		}
		items.Add(separator);
		var customized = CustomizedSettings();
		items.Add(new(customized.Count == 0 ? "全部跟随全局设置" : $"全部跟随全局设置…（单独改过 {customized.Count} 项）", FollowGlobalSettings, Enabled: customized.Count > 0));
		items.Add(new("MyDesktop 设置…", _manager.ShowSettings));
		items.Add(new("删除分区…", () => _manager.DeleteFence(this)));
		return items;
	}

	/// <param name="items">菜单作用的图标，可能包含其他分区和桌面上一起选中的。</param>
	/// <param name="desktop">它们是不是桌面上的图标。</param>
	/// <param name="renameTarget">选「重命名」时改名的图标：右键点中的那一个。</param>
	void ShowItemMenu(List<FenceItem> items, bool desktop, POINT point, FenceItem renameTarget)
	{
		if (items.Count == 0)
		{
			return;
		}
		_menuOpen = true;
		try
		{
			var paths = items.Select(i => i.FullPath).ToList();
			var extras = new List<ExtraMenuItem> { _manager.HighlightMenu(_hwnd, paths) };
			if (desktop)
			{
				extras.Add(new ExtraMenuItem("移出分区", () => _manager.AssignToFence(null, paths)));
			}
			else
			{
				extras.Add(new ExtraMenuItem("移回桌面", () => MoveToDesktop(paths)));
			}
			// 置顶只管本分区里选中的；自由摆放时位置由格子决定，子文件夹里不记顺序，都不显示
			var own = items.Where(_items.Contains).Select(OrderKey).ToList();
			if (own.Count > 0 && !UsesFreeLayout && _subFolder == null)
			{
				bool allPinned = own.All(k => Model.Pinned.Contains(k, StringComparer.OrdinalIgnoreCase));
				extras.Add(new ExtraMenuItem(allPinned ? "取消置顶" : "在分区里置顶", () => SetPinned(own, !allPinned)));
			}
			// 映射分区显示的是文件夹本身，整理规则只往桌面分区里归
			if (!Model.IsPortal)
			{
				extras.Add(new ExtraMenuItem("以后把这类文件都放到这里…", () => _manager.AddRuleFromItems(this, paths)));
			}
			ItemOps.ShowContextMenu(_hwnd, items, desktop, point, extras, verb =>
			{
				// Shell 自己不会处理重命名（需要视图配合），改为在分区内联编辑
				if (!string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				if (renameTarget.CanRename)
				{
					BeginRename(renameTarget);
				}
				return true;
			});
		}
		catch (Exception ex)
		{
			Log.Warn("显示文件右键菜单失败", ex);
		}
		finally
		{
			_menuOpen = false;
			ScheduleRefresh();
		}
	}

	/// <summary>
	/// 置顶或取消置顶：新置顶的按现在的先后排在已置顶的后面。
	/// </summary>
	void SetPinned(List<string> keys, bool pin)
	{
		var set = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
		Model.Pinned.RemoveAll(set.Contains);
		if (pin)
		{
			Model.Pinned.AddRange(keys);
		}
		RefreshItems();
		_manager.SaveSoon();
	}

	void SetSort(SortField field, bool descending)
	{
		// 切到自定义排序时以当前显示顺序为起点；在子文件夹里切换时，映射的文件夹本身的顺序保持不变
		if (field == SortField.Custom && Model.SortBy != SortField.Custom && _subFolder == null)
		{
			Model.CustomOrder = _items.Select(OrderKey).ToList();
		}
		Model.SortBy = field;
		Model.SortDescending = descending;
		if (Model.FreeLayout)
		{
			Model.FreeLayout = false;
			UpdateItemsPanel();
		}
		RefreshItems();
		UpdateDetailsHeader();
		_manager.SaveSoon();
	}

	void SetView(FenceView view, IconSizeMode? size)
	{
		Model.View = view;
		Model.IconSize = size;
		ApplyViewMode();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 这个分区单独改过、没有跟随全局的设置项的名称。
	/// </summary>
	List<string> CustomizedSettings()
	{
		var names = new List<string>();
		if (Model.Color != null)
		{
			names.Add("背景颜色");
		}
		if (Model.Opacity != null)
		{
			names.Add("不透明度");
		}
		if (Model.Background != null)
		{
			names.Add("背景效果");
		}
		if (Model.Border != null)
		{
			names.Add("边框");
		}
		if (Model.IconSize != null)
		{
			names.Add("图标大小");
		}
		if (Model.ShowIconNames != null)
		{
			names.Add("图标名称");
		}
		if (Model.ShowTitleBar != null)
		{
			names.Add("标题栏");
		}
		if (Model.AutoHide != null)
		{
			names.Add("卷起后自动隐藏标题栏");
		}
		return names;
	}

	/// <summary>
	/// 分区菜单「全部跟随全局设置」：列出单独改过的项，确认后都改回跟随全局（忘了改过什么时一次找回来）。
	/// 排序、卷起方向、锁定、密码锁不算：它们没有全局设置可跟随。
	/// </summary>
	void FollowGlobalSettings()
	{
		var custom = CustomizedSettings();
		if (custom.Count == 0
				|| MessageDialog.Show("全部跟随全局设置", $"「{Model.Title}」单独改过这些设置：\n\n{string.Join("\n", custom.Select(name => $"• {name}"))}\n\n都改回跟随全局设置吗？", "跟随全局", "取消") != 0)
		{
			return;
		}
		CloseOpacityDialog();
		Model.Color = null;
		Model.Opacity = null;
		Model.Background = null;
		Model.Border = null;
		Model.IconSize = null;
		Model.ShowIconNames = null;
		Model.ShowTitleBar = null;
		Model.AutoHide = null;
		Log.Info($"分区「{Model.Title}」全部跟随全局设置：{string.Join("、", custom)}");
		ApplyAppearance();
		ApplyViewMode();
		UpdateRollVisuals();
		_manager.SyncGroup(this);
		_manager.SaveSoon();
	}

	void SetColor(string? hex)
	{
		Model.Color = hex;
		ApplyAppearance();
		_manager.SaveSoon();
	}

	void SetOpacity(double? opacity)
	{
		Model.Opacity = opacity;
		ApplyAppearance();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 用滑块调整这个分区的不透明度，拖动时实时预览；对话框不是模态的，开着时照常能拖动分区。
	/// 已经开着时只激活它；取消时恢复原来的设置（包括原来跟随全局）。
	/// </summary>
	void PickOpacity()
	{
		if (_opacityDialog != null)
		{
			_opacityDialog.Activate();
			return;
		}
		var original = Model.Opacity;
		_opacityDialog = OpacityDialog.Open(original ?? Settings.DefaultOpacity, value =>
		{
			Model.Opacity = value;
			ApplyAppearance();
		}, picked =>
		{
			_opacityDialog = null;
			if (picked is double value)
			{
				SetOpacity(value);
				return;
			}
			Model.Opacity = original;
			ApplyAppearance();
		});
	}

	/// <summary>
	/// 关掉开着的不透明度对话框，按取消处理（恢复打开前的值）：删除分区、退出程序，或别处要改这个分区的外观之前调用。
	/// </summary>
	public void CloseOpacityDialog() => _opacityDialog?.Close();

	void SetBackground(BackgroundEffect? background)
	{
		Model.Background = background;
		ApplyAppearance();
		_manager.UpdateWallpaperUsage();
		_manager.SaveSoon();
	}

	void SetBorder(bool? border)
	{
		Model.Border = border;
		ApplyAppearance();
		_manager.SaveSoon();
	}

	void SetShowIconNames(bool? show)
	{
		Model.ShowIconNames = show;
		ApplyViewMode();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 上了密码锁、还没输对密码：内容藏起来，不接收拖放，不进速览的搜索。
	/// </summary>
	public bool IsLockedAway => Model.PasswordLocked && !_unlocked;

	/// <summary>
	/// 按密码锁的状态藏起或露出内容；藏起时取消选中、收起筛选框。
	/// </summary>
	void ApplyPasswordLock()
	{
		bool locked = IsLockedAway;
		if (locked)
		{
			_relockTimer.Stop();
			ItemsList.UnselectAll();
			if (IsLoaded)
			{
				CloseFilter(true);
			}
		}
		ItemsList.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
		LockCover.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
		DetailsHeader.Visibility = Model.View == FenceView.Details && !locked ? Visibility.Visible : Visibility.Collapsed;
		EmptyHint.Visibility = _items.Count == 0 && !locked ? Visibility.Visible : Visibility.Collapsed;
		if (IsLoaded)
		{
			UpdateBadges();
		}
		foreach (var window in _manager.TabsOf(this))
		{
			window.NotifyTabLockChanged(this);
		}
	}

	internal void NotifyTabLockChanged(FenceWindow target)
	{
		if (TabStrip.ItemsSource is List<FenceTab> tabs && tabs.FirstOrDefault(t => t.Window == target) is FenceTab tab)
		{
			tab.NotifyLockChanged();
		}
	}

	/// <summary>
	/// 验证分区密码锁（密码或 Windows Hello，见 FenceManager.VerifyFenceLockAsync）；已经在等验证框时直接返回 false。
	/// </summary>
	async Task<bool> VerifyLockAsync(string title, string message)
	{
		if (_verifyingLock)
		{
			// 这个分区已经在等验证框：再点一下时验证框又失去了焦点，找回前台，验证通过后解开的也改成它
			_manager.RetargetVerification(this);
			return false;
		}
		_verifyingLock = true;
		try
		{
			return await _manager.VerifyFenceLockAsync(this, title, message);
		}
		finally
		{
			_verifyingLock = false;
		}
	}

	/// <summary>
	/// 菜单里开关密码锁：上锁前确认能解锁（还没设密码就先设一个；用 Windows Hello 时确认它能用）；锁着时取消要先通过验证。
	/// </summary>
	async void TogglePasswordLock()
	{
		try
		{
			if (!Model.PasswordLocked)
			{
				if (!await _manager.PrepareFenceLockAsync())
				{
					return;
				}
				Model.PasswordLocked = true;
				Log.Info($"分区「{Model.Title}」上了密码锁");
			}
			else
			{
				if (IsLockedAway && !await VerifyLockAsync("取消密码锁", $"验证后取消「{Model.Title}」的密码锁。"))
				{
					return;
				}
				Model.PasswordLocked = false;
				Log.Info($"分区「{Model.Title}」取消了密码锁");
			}
			_unlocked = false;
			ApplyPasswordLock();
			_manager.SaveSoon();
		}
		catch (Exception ex)
		{
			Log.Error("开关分区密码锁失败", ex);
			MessageDialog.Show("密码锁", $"开关密码锁时出错：{ex.Message}", "确定");
		}
	}

	void LockCover_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
	{
		e.Handled = true;
		UnlockByUser();
	}

	/// <summary>
	/// 锁着时在内容区右键：弹分区菜单（不弹映射文件夹的系统背景菜单，那里的粘贴、新建会绕过锁往文件夹里放东西）。
	/// </summary>
	void LockCover_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
	{
		e.Handled = true;
		ShowFenceMenu(NativeMethods.GetCursorPos());
	}

	/// <summary>
	/// 单分区标题旁的锁按钮：锁着时验证后露出内容，解锁着时立即锁上。
	/// </summary>
	void LockButton_Click(object sender, RoutedEventArgs e)
	{
		if (IsLockedAway)
		{
			UnlockByUser();
		}
		else
		{
			Relock();
		}
	}

	/// <summary>
	/// 标签上的锁按钮：点的不是当前标签时先切过去，再验证解锁或立即锁上。
	/// </summary>
	async void TabLockButton_Click(object sender, RoutedEventArgs e)
	{
		e.Handled = true;
		if ((sender as FrameworkElement)?.DataContext is not FenceTab tab)
		{
			return;
		}
		var target = tab.Window;
		if (target != this)
		{
			try
			{
				await _manager.ActivateTabAsync(target, true);
			}
			catch (Exception ex)
			{
				Log.Error($"切换到标签「{target.Model.Title}」失败", ex);
				return;
			}
		}
		if (target.IsLockedAway)
		{
			target.UnlockByUser();
		}
		else
		{
			target.Relock();
		}
	}

	/// <summary>
	/// 点锁着的分区或锁按钮：通过验证就露出内容，之后卷起或鼠标离开分区时重新锁上。
	/// </summary>
	internal async void UnlockByUser()
	{
		try
		{
			// 验证框开着时又点了别的分区，只解开最后点的那个（见 FenceManager.VerifyFenceLockAsync），提示里不写分区名
			if (!IsLockedAway || !await VerifyLockAsync("解锁分区", "验证后查看分区里的内容。"))
			{
				return;
			}
		}
		catch (Exception ex)
		{
			Log.Error("验证分区密码锁失败", ex);
			MessageDialog.Show("解锁分区", $"验证时出错：{ex.Message}", "确定");
			return;
		}
		_unlocked = true;
		ApplyPasswordLock();
		_relockGraceUntil = DateTime.Now.AddSeconds(5);
		_relockTimer.Interval = RelockDelay;
		RestartTimer(_relockTimer);
	}

	/// <summary>
	/// 鼠标离开分区后多久重新锁上（设置「隐私模式」页，0 秒时离开就锁，计时器最短按 0.1 秒查一次）。
	/// </summary>
	TimeSpan RelockDelay => TimeSpan.FromSeconds(Math.Max(0.1, Settings.FenceRelockSeconds));

	/// <summary>
	/// 重新锁上（卷起、鼠标离开时）。
	/// </summary>
	public void Relock()
	{
		_relockTimer.Stop();
		if (!Model.PasswordLocked || !_unlocked)
		{
			return;
		}
		_unlocked = false;
		ApplyPasswordLock();
	}

	/// <summary>
	/// 设置里清除了密码：所有分区的密码锁一起取消。
	/// </summary>
	public void RemovePasswordLock()
	{
		_relockTimer.Stop();
		Model.PasswordLocked = false;
		_unlocked = false;
		ApplyPasswordLock();
	}

	void RelockTimer_Tick(object? sender, EventArgs e)
	{
		_relockTimer.Stop();
		bool inside = GetBounds().Contains(NativeMethods.GetCursorPos());
		// 鼠标回到过分区，宽限就结束：之后离开按设置的时长锁上（以前一直等满 5 秒，解锁后第一次移出不锁，Max 实测）
		if (inside)
		{
			_relockGraceUntil = DateTime.MinValue;
		}
		// 鼠标还在分区上、正在拖动或调整大小、菜单开着、拖放或重命名进行中、刚解锁还没移回分区的宽限期内：过会儿再看
		if (inside || _inSizeMove || _menuOpen || _dragInside || IsEditing() || DateTime.Now < _relockGraceUntil)
		{
			if (_unlocked)
			{
				_relockTimer.Start();
			}
			return;
		}
		Relock();
	}

	void ToggleLock()
	{
		Model.Locked = !Model.Locked;
		ApplyLockState();
		_manager.SyncGroup(this);
		_manager.SaveSoon();
	}

	void PickCustomColor()
	{
		var current = Appearance.ParseColor(Model.Color ?? Settings.DefaultColor, Colors.Black);
		if (ColorDialog.Pick(_hwnd, current) is Color picked)
		{
			SetColor(Appearance.ToHex(picked));
		}
	}

	#endregion

	#region 文件操作

	/// <summary>
	/// 打开整个桌面选中的图标；只有本分区有选中时按本分区的规则打开（映射分区里的单个文件夹在分区里进入）。
	/// </summary>
	void OpenSelected()
	{
		var all = _manager.AllSelectedItems();
		if (all.Count == ItemsList.SelectedItems.Count)
		{
			OpenItems(SelectedItems);
		}
		else
		{
			ItemOps.Open(_hwnd, all, true);
		}
	}

	void OpenItems(IEnumerable<FenceItem> items)
	{
		var list = items.ToList();
		// 映射分区（含智能分区）里打开单个文件夹时在分区里进入它，不用资源管理器打开；智能分区进入后显示全部内容，返回顶层再按条件筛选。
		// 设置里选了用资源管理器打开时照常交给资源管理器
		if (Model.IsPortal && !Settings.OpenPortalFoldersInExplorer && list is [{ IsFolder: true } folder] && Directory.Exists(folder.FullPath))
		{
			NavigateTo(folder.FullPath);
			return;
		}
		ItemOps.Open(_hwnd, list, IsDesktopFence);
	}

	/// <summary>
	/// 映射分区里显示另一个文件夹（为空或等于映射的文件夹时回到映射的文件夹）。
	/// </summary>
	void NavigateTo(string? folder)
	{
		_subFolder = folder == null || PathUtil.AreEqual(folder, Model.FolderPath) ? null : folder;
		CloseFilter(false);
		ItemsList.UnselectAll();
		UpdateItemsPanel();
		UpdateTitle();
		StartWatcher();
		RefreshItems();
		_scroller?.ScrollToTop();
	}

	void NavigateUp()
	{
		if (_subFolder is not string from)
		{
			return;
		}
		NavigateTo(Path.GetDirectoryName(PathUtil.Normalize(from)));
		// 与资源管理器一致，返回上一级后选中刚才所在的文件夹
		if (FindItem(from) is { } item)
		{
			ItemsList.SelectedItem = item;
			ItemsList.ScrollIntoView(item);
		}
	}

	void BackButton_Click(object sender, RoutedEventArgs e) => NavigateUp();

	/// <summary>
	/// 取消选择（单击桌面空白处时）。
	/// </summary>
	public void ClearSelection() => ItemsList.UnselectAll();

	void OpenFolderInExplorer()
	{
		try
		{
			// 经资源管理器打开，遵守用户设置的文件夹默认打开方式（如 Files），也不继承 MyDesktop 的 Job 限制；
			// 末尾补上分隔符，明确是目录
			var folder = CurrentFolder;
			ExplorerShell.Open(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, folder);
		}
		catch (Exception ex)
		{
			Log.Warn($"打开文件夹失败：{CurrentFolder}", ex);
		}
	}

	/// <summary>
	/// 映射分区当前显示的文件夹（进入子文件夹后是子文件夹）的路径复制成文本（B 站评论建议）。
	/// </summary>
	void CopyFolderPath()
	{
		try
		{
			Clipboard.SetText(CurrentFolder);
		}
		catch (Exception ex)
		{
			Log.Warn($"复制文件夹路径失败：{CurrentFolder}", ex);
		}
	}

	void MoveToDesktop(IEnumerable<string> paths)
	{
		ShellFileOps.Move(_hwnd, paths, AppPaths.Desktop);
		ScheduleRefresh();
	}

	void DeleteItems(List<FenceItem> items, bool permanent)
	{
		ItemOps.Delete(_hwnd, items, permanent);
		ScheduleRefresh();
	}

	/// <summary>
	/// 新建的文件或文件夹所在的位置：桌面分区放在桌面文件夹（再归入本分区），映射分区放在映射的文件夹。
	/// </summary>
	string TargetFolder => IsDesktopFence ? AppPaths.Desktop : CurrentFolder;

	void NewFolder()
	{
		var path = PathUtil.UniquePath(TargetFolder, "新建文件夹");
		try
		{
			Directory.CreateDirectory(path);
		}
		catch (Exception ex)
		{
			MessageDialog.Show("新建文件夹", $"创建失败：{ex.Message}", "确定");
			return;
		}
		if (IsDesktopFence)
		{
			// 要等资源管理器把新文件夹加进桌面视图后才能改名
			_manager.AssignToFence(this, [path]);
			_manager.RequestRename(path);
			return;
		}
		RefreshItems();
		var item = _items.FirstOrDefault(i => PathUtil.AreEqual(i.FullPath, path));
		if (item != null)
		{
			BeginRename(item);
		}
	}

	void CopyToClipboard(List<FenceItem> items, bool cut) => ItemOps.CopyToClipboard(items, cut);

	void PasteFromClipboard()
	{
		var pasted = ItemOps.Paste(_hwnd, TargetFolder);
		if (IsDesktopFence && pasted.Count > 0)
		{
			_manager.AssignToFence(this, pasted);
		}
		ScheduleRefresh();
	}

	#endregion

	#region 重命名

	public void BeginRename(FenceItem item)
	{
		if (!item.CanRename)
		{
			return;
		}
		CommitAllRenames();
		ActivateForInput();
		ItemsList.UnselectAll();
		ItemsList.SelectedItem = item;
		ItemsList.ScrollIntoView(item);
		item.RenameText = item.DisplayName;
		item.IsRenaming = true;
		Dispatcher.InvokeAsync(() =>
		{
			var box = FindRenameBox(item);
			if (box == null)
			{
				item.IsRenaming = false;
				return;
			}
			box.Focus();
			// 与资源管理器一致：只选中扩展名之前的部分
			int dot = item.IsFolder ? -1 : item.DisplayName.LastIndexOf('.');
			if (dot > 0)
			{
				box.Select(0, dot);
			}
			else
			{
				box.SelectAll();
			}
		}, DispatcherPriority.Loaded);
	}

	void RenameBox_KeyDown(object sender, KeyEventArgs e)
	{
		if (sender is not TextBox { DataContext: FenceItem item })
		{
			return;
		}
		if (e.Key == Key.Enter)
		{
			CommitRename(item);
			FocusItem(item);
			e.Handled = true;
		}
		else if (e.Key == Key.Escape)
		{
			item.IsRenaming = false;
			FocusItem(item);
			e.Handled = true;
		}
	}

	void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		if (sender is TextBox { DataContext: FenceItem item })
		{
			CommitRename(item);
		}
	}

	void CommitAllRenames()
	{
		foreach (var item in _items.Where(i => i.IsRenaming).ToList())
		{
			CommitRename(item);
		}
	}

	void CommitRename(FenceItem item)
	{
		if (!item.IsRenaming)
		{
			return;
		}
		item.IsRenaming = false;
		var oldPath = item.FullPath;
		if (ItemOps.Rename(_hwnd, item, item.RenameText) is not string newPath)
		{
			return;
		}
		if (IsDesktopFence)
		{
			// 成员和自定义顺序记的是完整路径，改名后同步更新，位置不变
			_manager.OnItemRenamed(oldPath, newPath);
		}
		else if (_subFolder == null)
		{
			// 自定义顺序和自由摆放的格子按文件名记录（只记映射的文件夹本身），改名后同步更新，位置不变
			Model.RenameKey(item.FileName, Path.GetFileName(newPath));
			_manager.SaveSoon();
		}
		ScheduleRefresh();
	}

	TextBox? FindRenameBox(FenceItem item)
	{
		return ItemsList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container ? FindChild<TextBox>(container, "RenameBox") : null;
	}

	static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject => ItemOps.FindDescendant<T>(parent);

	static T? FindChild<T>(DependencyObject parent, string name) where T : FrameworkElement => ItemOps.FindChild<T>(parent, name);

	/// <summary>
	/// 分区平时不抢焦点，需要键盘输入（重命名）时才主动激活。
	/// </summary>
	void ActivateForInput()
	{
		if (!IsActive)
		{
			NativeMethods.ForceForegroundWindow(_hwnd);
			Activate();
		}
	}

	#endregion

	#region 键盘

	protected override void OnPreviewKeyDown(KeyEventArgs e)
	{
		base.OnPreviewKeyDown(e);
		_clickRename.Cancel();
		// 锁着时不响应粘贴、删除、全选等按键
		if (e.Handled || e.OriginalSource is TextBox || IsLockedAway)
		{
			return;
		}
		var modifiers = Keyboard.Modifiers;
		bool ctrl = (modifiers & ModifierKeys.Control) != 0;
		bool shift = (modifiers & ModifierKeys.Shift) != 0;
		var key = e.Key == Key.System ? e.SystemKey : e.Key;
		switch (key)
		{
			case Key.Enter:
				OpenSelected();
				break;
			case Key.Space when !ctrl && !shift && (modifiers & ModifierKeys.Alt) == 0:
				var previewItems = SelectedItems.Count > 0 ? SelectedItems : _manager.AllSelectedItems();
				if (!FilePreview.Preview(Settings, previewItems))
				{
					return;
				}
				break;
			case Key.Back when _subFolder != null:
			case Key.Left when (modifiers & ModifierKeys.Alt) != 0 && _subFolder != null:
				NavigateUp();
				break;
			case Key.Delete:
				DeleteItems(_manager.AllSelectedItems(), shift);
				break;
			case Key.F2:
				if (SelectedItems.FirstOrDefault() is { } item)
				{
					BeginRename(item);
				}
				break;
			case Key.F5:
				RefreshByUser();
				break;
			case Key.Escape:
				// 和桌面上一样，按 Esc 取消选中
				ItemsList.UnselectAll();
				break;
			case Key.F when ctrl && Model.IsPortal:
				OpenFilter();
				break;
			case Key.A when ctrl:
				// 全选只选这个分区里的，别处的选择取消，免得接着删除时连带别处的图标
				_manager.OnSelectionScopeActivated(this);
				ItemsList.SelectAll();
				break;
			case Key.C when ctrl:
				CopyToClipboard(_manager.AllSelectedItems(), false);
				break;
			case Key.X when ctrl:
				CopyToClipboard(_manager.AllSelectedItems(), true);
				break;
			case Key.V when ctrl:
				PasteFromClipboard();
				break;
			case Key.F4 when (modifiers & ModifierKeys.Alt) != 0:
				// 吞掉 Alt+F4，分区不能被这样关掉
				break;
			default:
				return;
		}
		e.Handled = true;
	}

	#endregion

	#region 拖入

	protected override void OnDragEnter(DragEventArgs e)
	{
		base.OnDragEnter(e);
		_dragVersion++;
		bool firstEnter = !_dragInside;
		if (firstEnter)
		{
			_dragInside = true;
			var drag = DesktopDrag.Current;
			_dropKeys = drag?.Keys.ToArray() ?? GetDropPaths(e.Data);
			_dropFiles = drag?.Files.ToArray() ?? _dropKeys ?? [];
			_dropFromDesktop = drag?.FromDesktop == true;
			SetDropHighlight(true);
			if (Model.RolledUp && !_tempExpanded)
			{
				_tempExpanded = true;
				SyncExpandedZOrder();
				_manager.BringToFront(this);
				ApplyRollBounds();
			}
		}
		e.Effects = ComputeEffect(e);
		if (firstEnter)
		{
			_dropPreview.Enter(_hwnd, e);
		}
		else
		{
			_dropPreview.Over(e);
		}
		e.Handled = true;
	}

	protected override void OnDragOver(DragEventArgs e)
	{
		base.OnDragOver(e);
		_dragVersion++;
		e.Effects = ComputeEffect(e);
		_dropPreview.Over(e);
		HoverTab(e);
		e.Handled = true;
	}

	/// <summary>
	/// 拖着图标停在别的标签上一会儿就切到那个标签，方便放进去。
	/// </summary>
	void HoverTab(DragEventArgs e)
	{
		var hovered = TitleBar.InputHitTest(e.GetPosition(TitleBar)) is DependencyObject hit ? TabAt(hit)?.Window : null;
		if (hovered == this)
		{
			hovered = null;
		}
		if (hovered == _hoverTab)
		{
			return;
		}
		_hoverTab = hovered;
		_tabHoverTimer.Stop();
		if (hovered != null)
		{
			_tabHoverTimer.Start();
		}
	}

	/// <summary>
	/// 拖到图标上时交给图标自己处理（文件夹、程序、回收站等），否则按分区的规则（调整顺序、归入分区、放进文件夹）。
	/// </summary>
	DragDropEffects ComputeEffect(DragEventArgs e)
	{
		// 锁着的分区不接收拖放，也不交给里面的图标
		if (IsLockedAway)
		{
			InsertMarker.Visibility = Visibility.Collapsed;
			_insertIndex = -1;
			return DragDropEffects.None;
		}
		if (_forwarder.Over(_hwnd, DropItemAt(e), IsDesktopFence, e) is DragDropEffects forwarded)
		{
			InsertMarker.Visibility = Visibility.Collapsed;
			_insertIndex = -1;
			return forwarded;
		}
		var effect = ComputeDropEffect(e);
		TrackReorder(e, effect);
		// 调整顺序、桌面图标归入桌面分区都不动文件，和在桌面上挪图标一样不画放置说明的图标；每次经过都写，
		// 停在图标上时它自己的放置目标改写过说明（加号等），离开时改回默认，不重写的话回到空白处会出现默认的箭头（用户反馈）
		if (IsReorderDrag() || (IsDesktopFence && _dropFromDesktop))
		{
			_dropPreview.HideDropImage(e);
		}
		return effect;
	}

	/// <summary>
	/// 拖动经过的图标；正被拖动的图标自身不算。在本分区内调整顺序时只有拖到图标图像上才算，
	/// 落在名称、空隙处仍是调整顺序，免得拖过快捷方式时误把文件交给程序打开。
	/// </summary>
	FenceItem? DropItemAt(DragEventArgs e)
	{
		if (ContentHost.InputHitTest(e.GetPosition(ContentHost)) is not DependencyObject element
				|| ItemFromSource(element) is not FenceItem item
				|| (_dropKeys?.Contains(item.FullPath, StringComparer.OrdinalIgnoreCase) ?? false))
		{
			return null;
		}
		return IsReorderDrag() && !IsInside<Image>(element) ? null : item;
	}

	protected override void OnDragLeave(DragEventArgs e)
	{
		base.OnDragLeave(e);
		// 在窗口内的子元素之间移动也会触发 DragLeave（紧接着就是 DragEnter），延迟判断是否真的离开了窗口
		int version = ++_dragVersion;
		Dispatcher.InvokeAsync(() =>
		{
			if (version == _dragVersion && _dragInside)
			{
				_forwarder.Leave();
				EndDragInside(true);
			}
		}, DispatcherPriority.Input);
		e.Handled = true;
	}

	protected override void OnDrop(DragEventArgs e)
	{
		base.OnDrop(e);
		_dragVersion++;
		if (_forwarder.Drop(e) is DragDropEffects done)
		{
			// 图标自己完成了放置（移进文件夹、用程序打开、删除到回收站）
			_dropPreview.Drop(e, done);
			EndDragInside(false);
			e.Effects = done;
			e.Handled = true;
			ScheduleRefresh();
			return;
		}
		// 有的拖放源松手后才给出真正的文件，要和资源管理器一样在这时重新读取：PeaZip 从压缩包里拖出时，拖动期间只给一个空的占位文件夹
		// （临时目录下的 source），松手后解压好再换成解压出的文件（见其 dragdropfilesdll 源码），沿用拖入时读到的列表只会放进一个空的 source（#12）
		if (DesktopDrag.Current == null)
		{
			_dropKeys = GetDropPaths(e.Data);
			_dropFiles = _dropKeys ?? [];
		}
		var effect = ComputeDropEffect(e);
		var keys = _dropKeys;
		var paths = _dropFiles;
		bool fromDesktop = _dropFromDesktop;
		bool reorder = IsReorderDrag();
		int insertIndex = _insertIndex;
		var freeCell = UsesFreeLayout ? _freeDropCell : null;
		// 从别处拖进来：放在松手的位置（见 InsertsAtDrop）
		int dropIndex = !reorder && InsertsAtDrop(effect) ? insertIndex : -1;
		_dropPreview.Drop(e, effect);
		EndDragInside(false);
		e.Handled = true;
		if (reorder && keys != null)
		{
			// 同一分区内拖动只调整顺序，不动文件；回报 None，拖放源无需做任何事
			e.Effects = DragDropEffects.None;
			if (UsesFreeLayout)
			{
				MoveToFreeCell(keys.Select(OrderKey).ToList(), freeCell);
				RefreshItems();
				return;
			}
			ApplyReorder(keys, insertIndex);
			return;
		}
		if (keys == null || effect == DragDropEffects.None)
		{
			e.Effects = DragDropEffects.None;
			return;
		}
		if (IsDesktopFence && fromDesktop)
		{
			// 桌面上的图标拖进桌面分区只改归属，文件不动；先排好位置，图标出现时就在松手处
			e.Effects = DragDropEffects.None;
			PlaceDropped(keys, dropIndex, freeCell);
			_manager.AssignToFence(this, keys);
			return;
		}
		// 移动由本程序完成，回报 None 让拖放源不再自行删除源文件（防止非优化移动造成误删）
		e.Effects = effect == DragDropEffects.Move ? DragDropEffects.None : effect;
		// 压缩软件拖出的临时文件会在拖放结束后被删除，必须同步处理；其余情况异步执行，避免拖放源界面卡住
		if (paths.Any(p => PathUtil.IsUnder(p, Path.GetTempPath())))
		{
			PerformDrop(paths, effect, dropIndex, freeCell);
		}
		else
		{
			Dispatcher.InvokeAsync(() => PerformDrop(paths, effect, dropIndex, freeCell));
		}
	}

	void EndDragInside(bool notifyHelper)
	{
		_dragInside = false;
		_hoverTab = null;
		_tabHoverTimer.Stop();
		_dropKeys = null;
		_dropFiles = [];
		_dropFromDesktop = false;
		_insertIndex = -1;
		_freeDropCell = null;
		InsertMarker.Visibility = Visibility.Collapsed;
		SetDropHighlight(false);
		if (notifyHelper)
		{
			_dropPreview.Leave();
		}
		if (_tempExpanded)
		{
			RestartTimer(_collapseTimer);
		}
	}

	/// <summary>
	/// 拖动的全是本分区里的项目：视为调整顺序。
	/// </summary>
	bool IsReorderDrag()
	{
		if (_dropKeys is not { Length: > 0 } keys)
		{
			return false;
		}
		if (IsDesktopFence)
		{
			return _dropFromDesktop && keys.All(k => Model.Members.Contains(k, StringComparer.OrdinalIgnoreCase));
		}
		// 自定义顺序只记映射的文件夹本身，进入子文件夹后不调整顺序
		return _subFolder == null && _dropFiles.Length == keys.Length && keys.All(p => PathUtil.AreEqual(Path.GetDirectoryName(p), Model.FolderPath));
	}

	/// <summary>
	/// 自定义排序的分区从别处拖进来时按松手的位置插入（和在分区里拖动调整顺序一样显示插入标记），不用先放进来再拖一次。
	/// 按名称、日期等自动排列的分区不插入、不显示插入标记，拖进来的项目照常按排序排好，不切成自定义排序。
	/// 进入映射分区的子文件夹后不记顺序，不显示插入标记。
	/// </summary>
	bool InsertsAtDrop(DragDropEffects effect) => effect != DragDropEffects.None && _subFolder == null && (Model.SortBy == SortField.Custom || UsesFreeLayout);

	/// <summary>
	/// 把新放进来的项目（桌面项目的键或文件的完整路径）按插入序号排进自定义顺序（见 ApplyDropOrder）；
	/// 序号为负时不插入，自定义排序时照旧排在最后。自由摆放时放进松手处的格子（freeCell）。
	/// </summary>
	void PlaceDropped(IEnumerable<string> keys, int insertIndex, (int Column, int Row)? freeCell)
	{
		if (UsesFreeLayout)
		{
			MoveToFreeCell(keys.Select(OrderKey).ToList(), freeCell);
			return;
		}
		if (insertIndex < 0)
		{
			return;
		}
		var paths = keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		var incoming = paths.Select(OrderKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		var order = _items.Select(OrderKey).Where(k => !incoming.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
		order.InsertRange(Math.Clamp(insertIndex, 0, order.Count), incoming);
		ApplyDropOrder(order);
	}

	/// <summary>
	/// 记下拖放（分区里调整顺序，或从别处拖进自定义排序的分区）后的顺序 order（由分区当前显示的顺序加上松手的位置得来）。
	/// 按名称、类型、大小、修改日期排序时（只有分区里调整顺序会走到），order 和按排序本该得到的顺序一样就什么都不改、维持原排序；
	/// 不一样就切成自定义排序，用 order 覆盖掉自定义顺序里可能残留的旧记录，其他图标不跳位置。返回是否改了顺序。
	/// </summary>
	bool ApplyDropOrder(List<string> order)
	{
		if (Model.SortBy != SortField.Custom)
		{
			if (KeepsSort(order))
			{
				return false;
			}
			Model.SortBy = SortField.Custom;
			UpdateDetailsHeader();
		}
		Model.CustomOrder = order;
		_manager.SaveSoon();
		return true;
	}

	/// <summary>
	/// 分区现有的项目按当前排序排好，是不是正好就是 order。
	/// </summary>
	bool KeepsSort(List<string> order)
	{
		var sorted = _items.ToList();
		Sort(sorted);
		var keys = sorted.Select(OrderKey).ToList();
		var shown = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
		return keys.SequenceEqual(order.Where(shown.Contains), StringComparer.OrdinalIgnoreCase);
	}

	void TrackReorder(DragEventArgs e, DragDropEffects effect)
	{
		if (!IsReorderDrag() && !InsertsAtDrop(effect))
		{
			InsertMarker.Visibility = Visibility.Collapsed;
			return;
		}
		var position = e.GetPosition(ContentHost);
		AutoScroll(position);
		if (UsesFreeLayout)
		{
			TrackFreeCell(position);
			return;
		}
		InsertMarker.Opacity = 1;
		_insertIndex = GetInsertIndex(position, out var marker);
		if (marker is Rect rect)
		{
			Canvas.SetLeft(InsertMarker, rect.X);
			Canvas.SetTop(InsertMarker, rect.Y);
			InsertMarker.Width = rect.Width;
			InsertMarker.Height = rect.Height;
			InsertMarker.Visibility = Visibility.Visible;
		}
		else
		{
			InsertMarker.Visibility = Visibility.Collapsed;
		}
	}

	/// <summary>
	/// 自由摆放：鼠标下的格子就是松手后放进去的位置，在那里画一个淡淡的格子。
	/// </summary>
	void TrackFreeCell(Point position)
	{
		_insertIndex = -1;
		if (FindDescendant<FreeGridPanel>(ItemsList) is not { CellWidth: > 0, CellHeight: > 0 } panel)
		{
			_freeDropCell = null;
			InsertMarker.Visibility = Visibility.Collapsed;
			return;
		}
		var point = ContentHost.TranslatePoint(position, panel);
		int column = Math.Clamp((int)Math.Floor(point.X / panel.CellWidth), 0, panel.Columns - 1);
		int row = Math.Max(0, (int)Math.Floor(point.Y / panel.CellHeight));
		_freeDropCell = (column, row);
		var corner = panel.TranslatePoint(new Point(column * panel.CellWidth, row * panel.CellHeight), ContentHost);
		Canvas.SetLeft(InsertMarker, corner.X + 1);
		Canvas.SetTop(InsertMarker, corner.Y + 1);
		InsertMarker.Width = Math.Max(0, panel.CellWidth - 2);
		InsertMarker.Height = Math.Max(0, panel.CellHeight - 2);
		InsertMarker.Opacity = 0.3;
		InsertMarker.Visibility = Visibility.Visible;
	}

	/// <summary>
	/// 根据鼠标位置计算插入序号，并给出插入标记线的位置（ContentHost 坐标）。
	/// </summary>
	int GetInsertIndex(Point position, out Rect? marker)
	{
		marker = null;
		// 详细信息视图和只有一列的列表视图上下插入（横线），排成多列后和图标视图一样左右插入（竖线）
		bool list = Model.View == FenceView.Details || (Model.View == FenceView.List && ListColumns() <= 1);
		Rect? previous = null;
		for (int i = 0; i < _items.Count; i++)
		{
			if (ItemsList.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container || !container.IsVisible)
			{
				continue;
			}
			var bounds = container.TransformToAncestor(ContentHost).TransformBounds(new Rect(container.RenderSize));
			if (list)
			{
				if (position.Y < bounds.Top + bounds.Height / 2)
				{
					marker = new Rect(bounds.Left, bounds.Top - 1.5, bounds.Width, 3);
					return i;
				}
			}
			else if (position.Y < bounds.Top)
			{
				// 鼠标在上一行的空白处：标记画在上一行末尾
				marker = previous is Rect prev && position.Y >= prev.Top
						? new Rect(prev.Right - 1.5, prev.Top, 3, prev.Height)
						: new Rect(bounds.Left - 1.5, bounds.Top, 3, bounds.Height);
				return i;
			}
			else if (position.Y <= bounds.Bottom && position.X < bounds.Left + bounds.Width / 2)
			{
				marker = new Rect(bounds.Left - 1.5, bounds.Top, 3, bounds.Height);
				return i;
			}
			previous = bounds;
		}
		if (previous is Rect last)
		{
			marker = list ? new Rect(last.Left, last.Bottom - 1.5, last.Width, 3) : new Rect(last.Right - 1.5, last.Top, 3, last.Height);
		}
		return _items.Count;
	}

	/// <summary>
	/// 列表视图现在排成几列。
	/// </summary>
	int ListColumns()
	{
		return ItemsList.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem container && VisualTreeHelper.GetParent(container) is ListColumnsPanel panel
				? panel.Columns
				: 1;
	}

	/// <summary>
	/// 拖到列表上下边缘时自动滚动，方便把图标拖到看不见的位置。
	/// </summary>
	void AutoScroll(Point position)
	{
		_scroller ??= FindDescendant<ScrollViewer>(ItemsList);
		if (_scroller == null)
		{
			return;
		}
		const double edge = 24;
		if (position.Y < edge)
		{
			_scroller.ScrollToVerticalOffset(_scroller.VerticalOffset - 12);
		}
		else if (position.Y > ContentHost.ActualHeight - edge)
		{
			_scroller.ScrollToVerticalOffset(_scroller.VerticalOffset + 12);
		}
	}

	void ApplyReorder(string[] keys, int insertIndex)
	{
		var moving = new HashSet<string>(keys.Select(OrderKey), StringComparer.OrdinalIgnoreCase);
		var order = _items.Select(OrderKey).ToList();
		if (insertIndex < 0 || insertIndex > order.Count)
		{
			insertIndex = order.Count;
		}
		// 插入点之前被拖走的项目会让插入位置前移
		int target = insertIndex - order.Take(insertIndex).Count(moving.Contains);
		var dragged = order.Where(moving.Contains).ToList();
		order.RemoveAll(moving.Contains);
		order.InsertRange(Math.Clamp(target, 0, order.Count), dragged);
		if (ApplyDropOrder(order))
		{
			RefreshItems();
		}
	}

	/// <summary>
	/// 在同一分区内拖动是调整顺序；桌面上的图标拖进桌面分区只改归属；
	/// 其他文件按资源管理器的规则（同盘或来自桌面/其他分区时移动，跨盘复制；Ctrl 复制、Shift 移动、Alt 创建快捷方式）
	/// 放进映射的文件夹，桌面分区则放到桌面文件夹再归入本分区。
	/// </summary>
	DragDropEffects ComputeDropEffect(DragEventArgs e)
	{
		var keys = _dropKeys;
		if (keys == null || keys.Length == 0 || IsLockedAway)
		{
			return DragDropEffects.None;
		}
		if (IsReorderDrag() || (IsDesktopFence && _dropFromDesktop))
		{
			return (e.AllowedEffects & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.None;
		}
		var folder = TargetFolder;
		// 系统图标没有文件可以移动或复制
		var paths = _dropFiles;
		if (paths.Length == 0 || !Directory.Exists(folder))
		{
			return DragDropEffects.None;
		}
		// 把文件夹拖进它自己（及其子目录）对应的分区不处理
		if (paths.Any(p => PathUtil.AreEqual(p, folder) || PathUtil.IsUnder(folder, p)))
		{
			return DragDropEffects.None;
		}
		// 映射分区的子文件夹里原地拖动，不移动也不调整顺序
		if (!IsDesktopFence && paths.All(p => PathUtil.AreEqual(Path.GetDirectoryName(p), folder)))
		{
			return DragDropEffects.None;
		}
		return ItemOps.ChooseDropEffect(e, _manager.PrefersMove(paths, folder));
	}

	void PerformDrop(string[] paths, DragDropEffects effect, int insertIndex, (int Column, int Row)? freeCell)
	{
		var folder = TargetFolder;
		if (IsDesktopFence)
		{
			// 先登记预期的新路径，资源管理器更新视图时新图标直接出现在本分区；桌面上已有同名项目的不登记，免得把它拉进来
			var expected = paths.Select(p => Path.Combine(folder, Path.GetFileName(p.TrimEnd('\\'))))
					.Where(p => !File.Exists(p) && !Directory.Exists(p))
					.ToList();
			_manager.AssignToFence(this, expected);
		}
		var created = ItemOps.Transfer(_hwnd, paths, folder, effect);
		PlaceDropped(created, insertIndex, freeCell);
		if (ActiveSmart is SmartFilter smart)
		{
			ReportFilteredDrops(smart, created, folder);
		}
		if (IsDesktopFence && effect == DragDropEffects.Link)
		{
			_manager.AssignToFence(this, created);
		}
		ScheduleRefresh();
	}

	/// <summary>
	/// 智能分区照常接收拖放（和映射分区一样放进当前文件夹），但放进去的不符合筛选条件时不会显示，看上去像拖丢了，
	/// 所以在通知区提示一下放到了哪里。移动、复制都保留原来的修改时间，按「最近 N 天」筛选时常有这种情况。
	/// </summary>
	void ReportFilteredDrops(SmartFilter smart, IReadOnlyList<string> created, string folder)
	{
		var now = DateTime.Now;
		var hidden = new List<string>();
		foreach (var path in created)
		{
			FileSystemInfo? info = File.Exists(path) ? new FileInfo(path) : Directory.Exists(path) ? new DirectoryInfo(path) : null;
			if (info != null && !smart.Matches(info, now))
			{
				hidden.Add(info.Name);
			}
		}
		if (hidden.Count == 0)
		{
			return;
		}
		var names = string.Join("、", hidden.Take(3)) + (hidden.Count > 3 ? $" 等 {hidden.Count} 项" : string.Empty);
		Log.Info($"拖进智能分区「{Model.Title}」的 {hidden.Count} 项不符合筛选条件，已放入 {folder}：{string.Join("、", hidden)}");
		_manager.ShowNotice($"已放入 {folder}", $"{names} 不符合「{Model.Title}」的筛选条件，不在分区里显示。");
	}

	static string[]? GetDropPaths(IDataObject data)
	{
		try
		{
			return data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	#endregion
}
