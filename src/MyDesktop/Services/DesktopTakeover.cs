using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using MyDesktop.Core;
using MyDesktop.Models;
using MyDesktop.Native;
using MyDesktop.Views;
using static MyDesktop.Native.NativeMethods;

namespace MyDesktop.Services;

/// <summary>
/// 接管桌面图标：运行期间隐藏资源管理器的图标视图，没进分区的图标由各显示器上的散放图标层画出。
/// 排列、顺序、位置、间距和图标大小都取自资源管理器的桌面视图，在桌面右键菜单「查看」「排序方式」里的改动随之生效；
/// 在图标层上拖动的位置写回资源管理器，退出后系统桌面的排列与运行时一致。
/// 退出时恢复资源管理器的图标，主程序被强制结束时由守护进程恢复。
/// </summary>
internal sealed class DesktopTakeover : IDisposable
{
	const string AdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
	const int OBJID_WINDOW = 0;

	/// <summary>
	/// 先显示图标层、等图标加载一会儿再隐藏资源管理器的图标，切换时桌面不会闪空。
	/// </summary>
	static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(400);

	/// <summary>
	/// 缩放比例变化后，最多等资源管理器这么久按新比例重新排列图标；期间每隔一会儿读一次视图看排好没有。
	/// </summary>
	static readonly TimeSpan DpiRelayoutTimeout = TimeSpan.FromSeconds(4);

	static readonly TimeSpan DpiRelayoutPoll = TimeSpan.FromMilliseconds(500);

	static readonly TimeSpan RenameWait = TimeSpan.FromSeconds(5);

	/// <summary>
	/// 按首字母定位时，两次按键间隔超过它就重新开始匹配。
	/// </summary>
	static readonly TimeSpan TypeAheadTimeout = TimeSpan.FromSeconds(1);

	/// <summary>
	/// 拖到桌面的文件要等复制完、出现在桌面视图里才能摆到松手的位置，最多等这么久。
	/// </summary>
	static readonly TimeSpan PlacementWait = TimeSpan.FromSeconds(15);

	/// <summary>
	/// 看门狗隔这么久全面检查一次桌面图标列表有没有都藏住（要枚举所有窗口的子窗口，不每次都查）。
	/// </summary>
	static readonly TimeSpan IconListCheckInterval = TimeSpan.FromSeconds(30);

	/// <summary>
	/// 资源管理器的图标列表又显示出来、被重新隐藏时，前几次都记日志，之后至多隔这么久记一条。
	/// </summary>
	static readonly TimeSpan RehideLogInterval = TimeSpan.FromMinutes(10);

	/// <summary>
	/// 把新图标挪出分区底下后，最多等资源管理器这么久报告新位置；期间图标层直接把它画在要挪到的格子上。
	/// </summary>
	static readonly TimeSpan MoveOutWait = TimeSpan.FromSeconds(3);

	readonly FenceManager _manager;
	readonly Dispatcher _dispatcher;

	readonly List<DesktopLayerWindow> _layers = [];
	readonly DispatcherTimer _layoutTimer;
	readonly WinEventProc _objectCallback;
	readonly WinEventProc _menuEndCallback;
	RegistryWatcher? _advancedWatcher;
	Process? _guard;
	IntPtr _objectHook;
	IntPtr _focusHook;
	IntPtr _menuEndHook;
	IntPtr _handedOffEdit;
	uint _explorerProcess;
	bool _active;
	bool _layersHidden;
	bool _disposed;
	bool _dpiRelayoutPending;
	// 接管后是否已经藏起过资源管理器的图标列表；藏起之前它本来就显示着，不检查
	bool _listHidden;
	// 上一次全面检查桌面图标列表的结果和时刻，结果变了才记日志
	string? _iconListState;
	DateTime _lastIconListCheck;
	// 资源管理器的图标列表又显示出来、被重新隐藏的次数，和上次为此记日志的时刻
	int _rehideCount;
	DateTime _lastRehideLog;
	// 散放图标格子左上角的屏幕位置（物理像素），拖动后据此算出新位置；_order 是它们的排列顺序（逐列从上到下）
	Dictionary<string, POINT> _placement = new(StringComparer.OrdinalIgnoreCase);
	List<string> _order = [];
	POINT? _dragStart;
	// 键盘定位的起点（最近点选或键盘选中的图标）与按首字母定位已输入的字符
	FenceItem? _anchor;
	string _typed = string.Empty;
	DateTime _typedAt;
	// 拖到桌面的文件出现后要摆到的位置
	(List<string> Keys, POINT Cursor, DateTime Until)? _pendingPlacement;
	int _hitRectCount = -1;
	string? _pendingRename;
	DateTime _pendingRenameUntil;
	// 一键整理动画里还没起飞的图标：已经归入分区，起飞前仍留在桌面原处显示
	readonly HashSet<string> _waitingToFly = new(StringComparer.OrdinalIgnoreCase);
	// 删除分区时正从分区飞回桌面的图标：已经排在桌面上，落地前先不显示
	readonly HashSet<string> _arriving = new(StringComparer.OrdinalIgnoreCase);
	// 启动动画播完之前，散放图标留在资源管理器排的原处，不按自动排列补到分区图标空出的格子里（见 KeepExplorerPlaces）
	bool _keepExplorerPlaces;
	// 桌面空白处框选时的选框
	DrawFrameWindow? _marquee;
	// 见过的桌面项目，用来认出新出现的文件；为 null 时下一次读到的是全量（接管、资源管理器重启），不算新文件
	HashSet<string>? _seenKeys;
	// 正被挪出分区底下的新图标：资源管理器报告的原格子、要挪到的格子和开始挪的时刻。
	// 资源管理器报告新位置之前，图标层直接画在要挪到的格子上，不在分区底下露一下再跳过去
	readonly Dictionary<string, (POINT From, POINT To, DateTime Since)> _movingOut = new(StringComparer.OrdinalIgnoreCase);
	// 上一次处理的桌面视图，用来认出关着自动排列时的「排序方式」和刚关掉自动排列（见 ArrangeAroundFences）；为 null 时下一次读到的不和它比
	DesktopSnapshot? _lastSnapshot;

	public DesktopTakeover(FenceManager manager)
	{
		_manager = manager;
		_dispatcher = Dispatcher.CurrentDispatcher;
		_layoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
		_layoutTimer.Tick += (_, _) =>
		{
			_layoutTimer.Stop();
			Relayout();
		};
		// 委托必须由字段持有，防止被 GC 回收
		_objectCallback = OnObjectEvent;
		_menuEndCallback = OnMenuEnded;
		Items = new DesktopItems(_dispatcher);
		Items.Changed += OnItemsChanged;
		Items.Renamed += _manager.OnItemRenamed;
		DesktopDrag.CurrentChanged += OnDragChanged;
		WatchAdvancedSettings();
		HookExplorer();
	}

	public DesktopItems Items { get; }

	public AppSettings Settings => _manager.Settings;

	/// <summary>
	/// 是否已隐藏资源管理器的图标、由图标层画出散放图标。读不到资源管理器的桌面视图时不接管。
	/// </summary>
	public bool IsActive => _active;

	/// <summary>
	/// 图标层当前是否应当显示：接管中、没有被「双击桌面隐藏」藏起来、用户也没有在系统里关闭「显示桌面图标」。
	/// </summary>
	public bool LayersVisible => _active && !_layersHidden && !_dpiRelayoutPending && !DesktopHost.IconsHiddenBySystem();

	public bool IsRenaming => _layers.Any(l => l.IsRenaming);

	/// <summary>
	/// 桌面上散放（没放进分区）的图标。
	/// </summary>
	public IEnumerable<FenceItem> LooseItems => _layers.SelectMany(l => l.Items);

	/// <summary>
	/// 这些图标此刻在桌面上的位置（物理像素）与图像，一键整理动画的起点；图标层没显示时为空。
	/// 取到的图标归入分区后仍留在桌面原处，直到 TakeOff 起飞。
	/// </summary>
	public Dictionary<string, (RECT Rect, ImageSource Icon)> CaptureIcons(IEnumerable<string> keys)
	{
		var result = new Dictionary<string, (RECT Rect, ImageSource Icon)>(StringComparer.OrdinalIgnoreCase);
		if (!LayersVisible)
		{
			return result;
		}
		foreach (var key in keys)
		{
			foreach (var layer in _layers)
			{
				if (layer.GetIcon(key) is { } icon)
				{
					result[key] = icon;
					_waitingToFly.Add(key);
					break;
				}
			}
		}
		return result;
	}

	/// <summary>
	/// 一键整理动画里图标起飞：桌面原处立即不再显示，随后从图标层移除。
	/// </summary>
	public void TakeOff(string key)
	{
		_waitingToFly.Remove(key);
		foreach (var layer in _layers)
		{
			if (layer.FindItem(key) is { } item)
			{
				item.IsInFlight = true;
			}
		}
		RelayoutSoon();
	}

	/// <summary>
	/// 删除分区时这些图标将飞回桌面：回到桌面上后先不显示，落地时再由 CompleteArrival 显示。
	/// </summary>
	public void ExpectArrivals(IEnumerable<string> keys) => _arriving.UnionWith(keys);

	public void CompleteArrival(string key)
	{
		_arriving.Remove(key);
		foreach (var layer in _layers)
		{
			if (layer.FindItem(key) is { } item)
			{
				item.IsInFlight = false;
			}
		}
	}

	/// <summary>
	/// 这些图标在资源管理器图标列表里的图像范围（屏幕物理像素），启动动画的起点：接管之前它们就显示在这些位置。
	/// 按图标层画图标的方式推算（格子里水平居中、贴着格子上沿），列表里没有的不在结果里。
	/// </summary>
	public Dictionary<string, RECT> ExplorerIconRects(IEnumerable<string> keys)
	{
		var result = new Dictionary<string, RECT>(StringComparer.OrdinalIgnoreCase);
		if (Items.Snapshot is not DesktopSnapshot snapshot)
		{
			return result;
		}
		var wanted = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in snapshot.Items.Where(e => wanted.Contains(e.Key)))
		{
			var cell = ToCell(snapshot, entry.Position);
			var (_, scale) = GetMonitorWorkArea(MonitorFromPoint(cell, MONITOR_DEFAULTTONEAREST));
			int size = (int)Math.Round(snapshot.IconSize * scale);
			int left = cell.X + Math.Max(0, (snapshot.Spacing.X - size) / 2);
			int top = cell.Y + (int)Math.Round(4 / 3.0 * scale);
			result[entry.Key] = new RECT(left, top, left + size, top + size);
		}
		return result;
	}

	/// <summary>
	/// 图标在桌面上的位置（物理像素），删除分区动画的终点；图标层没显示或桌面上没有这个图标时返回 null。
	/// </summary>
	public RECT? GetIconRect(string key)
	{
		if (!LayersVisible)
		{
			return null;
		}
		foreach (var layer in _layers)
		{
			if (layer.GetIconRect(key) is RECT rect)
			{
				return rect;
			}
		}
		return null;
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}
		_disposed = true;
		DesktopDrag.CurrentChanged -= OnDragChanged;
		_layoutTimer.Stop();
		UnhookExplorer();
		_advancedWatcher?.Dispose();
		if (_active && !DesktopHost.IconsHiddenBySystem())
		{
			DesktopHost.SetIconsVisible(true);
		}
		_active = false;
		StopGuard();
		foreach (var layer in _layers)
		{
			layer.CloseForReal();
		}
		_layers.Clear();
		DesktopHost.SetLayers([], []);
		_marquee?.Dispose();
		Items.Dispose();
	}

	#region 接管与恢复

	void OnItemsChanged()
	{
		if (_disposed)
		{
			return;
		}
		if (!_active && Items.Snapshot != null)
		{
			Activate();
		}
		var fresh = TakeNewKeys();
		var previous = _lastSnapshot;
		_lastSnapshot = Items.Snapshot;
		_manager.OnDesktopItemsChanged();
		SettleMovingOut();
		// 先决定落在分区底下的图标挪到哪里，图标层第一次画它就画在那里，不在分区底下露一下（Max 实测）。
		// 认成排序或刚关掉自动排列时全部散放图标都重新排过，新图标也在里面
		if (!ArrangeAroundFences(previous))
		{
			MoveOutFromUnderFences(fresh);
		}
		Relayout();
		TryPendingRename();
		PlacePending();
	}

	void Activate()
	{
		_active = true;
		_listHidden = false;
		EnsureLayers();
		Relayout();
		ApplyLayerVisibility(false);
		var timer = new DispatcherTimer { Interval = HideDelay };
		timer.Tick += async (_, _) =>
		{
			timer.Stop();
			// 启动后第一次接管时，分区里的图标从资源管理器图标列表里的原处飞进分区：等图标图像加载好、放好飞行的图标，再藏起列表
			await _manager.WaitForFenceIconsAsync();
			if (_active && !_disposed)
			{
				_manager.OnDesktopTakenOver();
				DesktopHost.SetIconsVisible(false);
				_listHidden = true;
			}
		};
		timer.Start();
		StartGuard();
		Items.ClearExplorerSelection();
		_manager.ApplyMouseHookSettings();
		Log.Info($"已接管桌面图标，共 {Items.Snapshot?.Items.Count} 个项目");
	}

	/// <summary>
	/// 由管理器定时调用：资源管理器重启后重新隐藏它的图标并重新挂钩，守护进程意外退出时重新启动。
	/// </summary>
	public void Watchdog()
	{
		if (_disposed)
		{
			return;
		}
		Items.CheckFolders();
		var desktop = DesktopHost.FindDesktopWindow();
		if (desktop != IntPtr.Zero)
		{
			GetWindowThreadProcessId(desktop, out uint process);
			if (process != _explorerProcess)
			{
				// 资源管理器重启后重新读到的是全量，不算新文件，图标位置也不和重启前比
				_seenKeys = null;
				_lastSnapshot = null;
				HookExplorer();
				Items.RefreshSoon();
			}
		}
		if (!_active)
		{
			return;
		}
		// 缩放比例变化后正在让资源管理器的图标列表短暂显示、重新排列，这时不要把它藏回去
		if (DesktopHost.AreIconsVisible() && !DesktopHost.IconsHiddenBySystem() && !_dpiRelayoutPending)
		{
			if (_listHidden)
			{
				// 藏起后又显示出来、事件钩子没拦住（拦住的话这时已经藏好了）：和本程序画的图标叠着显示了最多一个看门狗周期
				LogRehide("看门狗", DesktopHost.FindFolderView());
			}
			DesktopHost.SetIconsVisible(false);
			Items.RefreshSoon();
		}
		CheckIconLists();
		ApplyLayerVisibility(true);
		if (_guard is { HasExited: true })
		{
			// 守护进程只会被外部结束：记下退出码，主程序随后也消失时能看出是被一起结束的
			Log.Warn($"守护进程（进程 {_guard.Id}）意外退出，退出码 0x{_guard.ExitCode:X8}，退出时间 {_guard.ExitTime:HH:mm:ss}，重新启动");
			StartGuard();
		}
	}

	/// <summary>
	/// 资源管理器的图标列表藏起后又显示出来、要重新隐藏：前三次都记，之后限频，带上累计次数。
	/// 查「图标名称画了两遍」用（B 站反馈）：列表显示着的时候，名称和本程序画的叠成两份。
	/// </summary>
	void LogRehide(string source, IntPtr view)
	{
		_rehideCount++;
		var now = DateTime.UtcNow;
		if (_rehideCount > 3 && now - _lastRehideLog < RehideLogInterval)
		{
			return;
		}
		_lastRehideLog = now;
		Log.Info($"资源管理器的桌面图标列表又显示出来了，重新隐藏（{source}发现，累计第 {_rehideCount} 次）：{DesktopHost.DescribeWindow(view)}");
	}

	/// <summary>
	/// 隔一段时间全面检查桌面图标列表都藏住了没有，结果变了才记日志（第一次检查记一条现状）。只读、不做补救：
	/// 「图标名称画了两遍」（B 站反馈）可能是资源管理器的列表没藏住，和本程序画的图标叠在一起；
	/// 要隐藏的那个找不到、或者另有一份显示着的桌面图标列表（比如被别的桌面软件挪进了它自己的窗口），本程序都藏不到。
	/// </summary>
	void CheckIconLists()
	{
		var now = DateTime.UtcNow;
		if (!_listHidden || _dpiRelayoutPending || DesktopHost.IconsHiddenBySystem() || now - _lastIconListCheck < IconListCheckInterval)
		{
			return;
		}
		_lastIconListCheck = now;
		var target = DesktopHost.FindFolderView();
		var lists = DesktopHost.FindAllIconLists();
		// 要隐藏的那个刚被看门狗重新隐藏时是异步的，这时可能还显示着，由 LogRehide 记，这里不算
		var shown = lists.Where(h => h != target && IsWindowVisible(h)).ToList();
		bool normal = target != IntPtr.Zero && shown.Count == 0;
		string state = target == IntPtr.Zero
				? $"找不到要隐藏的资源管理器桌面图标列表（桌面窗口 {DesktopHost.DescribeWindow(DesktopHost.FindDesktopWindow())}），"
						+ $"所有窗口里共有 {lists.Count} 个桌面图标列表：{string.Join("、", lists.Select(Describe))}"
				: shown.Count > 0
						? $"除了已隐藏的 {DesktopHost.DescribeWindow(target)}，还有 {shown.Count} 个桌面图标列表显示着，本程序藏不到："
								+ string.Join("、", shown.Select(Describe))
						: $"桌面图标列表只有已隐藏的 {DesktopHost.DescribeWindow(target)}"
								+ (lists.Count > 1 ? $"，另有 {lists.Count - 1} 个不显示的：{string.Join("、", lists.Where(h => h != target).Select(Describe))}" : "");
		if (state == _iconListState)
		{
			return;
		}
		_iconListState = state;
		if (normal)
		{
			Log.Info(state);
		}
		else
		{
			Log.Warn($"{state}；显示着的列表会和本程序画的图标叠在一起");
		}

		static string Describe(IntPtr hwnd) => $"{DesktopHost.DescribeWindow(hwnd)}{(IsWindowVisible(hwnd) ? "显示着" : "不显示")}";
	}

	/// <summary>
	/// 缩放比例变化：资源管理器隐藏着的图标列表不会按新比例重新排列（实测间距一直停在旧比例，显示出来才更新），
	/// 而且它处理缩放变化比图标层晚。先藏起图标层、让它的图标列表显示出来，反复读取视图，
	/// 等排列变了并且稳定下来（最多等 4 秒）再藏回去、重新接管；几个显示器的图标层同时收到通知时只做一次。
	/// </summary>
	public void OnDpiChanged()
	{
		if (!_active || _dpiRelayoutPending)
		{
			return;
		}
		if (DesktopHost.IconsHiddenBySystem())
		{
			_manager.RefreshWindowsDpi();
			OnDisplayChanged();
			return;
		}
		_dpiRelayoutPending = true;
		var before = Items.Snapshot?.Signature;
		string? last = null;
		var started = DateTime.UtcNow;
		ApplyLayerVisibility(false);
		DesktopHost.SetIconsVisible(true);
		var timer = new DispatcherTimer { Interval = DpiRelayoutPoll };
		timer.Tick += (_, _) =>
		{
			var current = Items.Snapshot?.Signature;
			bool settled = current != null && current != before && current == last;
			last = current;
			if (!_disposed && !settled && DateTime.UtcNow - started < DpiRelayoutTimeout)
			{
				Items.RefreshSoon();
				return;
			}
			timer.Stop();
			_dpiRelayoutPending = false;
			if (_disposed)
			{
				return;
			}
			Log.Info($"缩放比例变化，资源管理器重新排列图标用时 {(DateTime.UtcNow - started).TotalSeconds:0.0} 秒{(settled ? string.Empty : "（等待超时）")}");
			if (_active && !DesktopHost.IconsHiddenBySystem())
			{
				DesktopHost.SetIconsVisible(false);
			}
			// 这时各窗口的缩放通知都已处理完，分区窗口统一按新比例重新摆放
			_manager.RefreshWindowsDpi();
			OnDisplayChanged();
		};
		timer.Start();
		Items.RefreshSoon();
	}

	public void OnDisplayChanged()
	{
		if (!_active)
		{
			return;
		}
		EnsureLayers();
		ApplyLayerVisibility(false);
		Relayout();
		// 资源管理器会按新的分辨率重新排列图标，稍后再读一次
		Items.RefreshSoon();
	}

	public void ApplyFonts()
	{
		foreach (var layer in _layers)
		{
			layer.ApplyFonts(_manager.Settings);
		}
		// 名称变高变矮，图标层要跟着调整覆盖的范围
		RelayoutSoon();
	}

	public void KeepLayersAboveDesktop()
	{
		foreach (var layer in _layers)
		{
			if (layer.IsVisible && DesktopHost.GetInsertAfterAboveDesktop(layer.Handle) != null)
			{
				layer.PlaceAboveDesktop();
			}
		}
	}

	/// <summary>
	/// 「双击桌面隐藏」隐藏或显示散放图标。
	/// </summary>
	public void SetLayersHidden(bool hidden)
	{
		_layersHidden = hidden;
		ApplyLayerVisibility(true);
	}

	void ApplyLayerVisibility(bool fade)
	{
		bool visible = LayersVisible;
		foreach (var layer in _layers)
		{
			if (visible && (!layer.IsVisible || layer.Opacity < 1))
			{
				if (fade)
				{
					layer.FadeIn();
				}
				else
				{
					layer.ShowOnDesktop();
				}
			}
			else if (!visible && layer.IsVisible)
			{
				layer.ClearSelection();
				if (fade)
				{
					layer.FadeOut();
				}
				else
				{
					layer.Hide();
				}
			}
		}
		_dispatcher.InvokeAsync(UpdateHitRects, DispatcherPriority.Loaded);
	}

	void StartGuard()
	{
		StopGuard();
		try
		{
			_guard = DesktopGuard.Start();
		}
		catch (Exception ex)
		{
			Log.Warn("启动守护进程失败", ex);
		}
	}

	void StopGuard()
	{
		try
		{
			if (_guard is { HasExited: false })
			{
				_guard.Kill();
			}
		}
		catch (Exception ex)
		{
			Log.Warn("结束守护进程失败", ex);
		}
		_guard?.Dispose();
		_guard = null;
	}

	/// <summary>
	/// 「显示桌面图标」「隐藏的项目」「文件扩展名」等设置都记在这个键里，变化时更新图标层的显示与内容；
	/// 映射分区也重新读取，跟着「隐藏受保护的操作系统文件」显示或藏起 desktop.ini 这类文件。
	/// </summary>
	void WatchAdvancedSettings()
	{
		try
		{
			var key = Registry.CurrentUser.OpenSubKey(AdvancedKey);
			if (key == null)
			{
				return;
			}
			_advancedWatcher = new RegistryWatcher(key);
			_advancedWatcher.Changed += () => _dispatcher.BeginInvoke(() =>
			{
				if (_disposed)
				{
					return;
				}
				ApplyLayerVisibility(true);
				Items.RefreshSoon();
				_manager.RefreshAllItems();
			});
		}
		catch (Exception ex)
		{
			Log.Warn("监视资源管理器设置失败", ex);
		}
	}

	/// <summary>
	/// 监视资源管理器进程的几类事件：窗口创建、显示与获得焦点（图标视图被它自己重新显示、开始在隐藏的视图里改名），
	/// 以及菜单关闭（可能改了查看方式或排序）。隐藏视图里的改名框不会触发「显示」事件，要靠创建和获得焦点来发现。
	/// </summary>
	void HookExplorer()
	{
		UnhookExplorer();
		var desktop = DesktopHost.FindDesktopWindow();
		if (desktop == IntPtr.Zero)
		{
			return;
		}
		GetWindowThreadProcessId(desktop, out _explorerProcess);
		_objectHook = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_SHOW, IntPtr.Zero, _objectCallback, _explorerProcess, 0, WINEVENT_OUTOFCONTEXT);
		_focusHook = SetWinEventHook(EVENT_OBJECT_FOCUS, EVENT_OBJECT_FOCUS, IntPtr.Zero, _objectCallback, _explorerProcess, 0, WINEVENT_OUTOFCONTEXT);
		_menuEndHook = SetWinEventHook(EVENT_SYSTEM_MENUPOPUPEND, EVENT_SYSTEM_MENUPOPUPEND, IntPtr.Zero, _menuEndCallback, _explorerProcess, 0,
				WINEVENT_OUTOFCONTEXT);
	}

	void UnhookExplorer()
	{
		foreach (var hook in new[] { _objectHook, _focusHook, _menuEndHook })
		{
			if (hook != IntPtr.Zero)
			{
				UnhookWinEvent(hook);
			}
		}
		_objectHook = IntPtr.Zero;
		_focusHook = IntPtr.Zero;
		_menuEndHook = IntPtr.Zero;
	}

	void OnObjectEvent(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint time)
	{
		// 由系统直接回调，异常必须就地捕获，否则进程会被终止
		try
		{
			if (!_active || _disposed || hwnd == IntPtr.Zero || eventType == EVENT_OBJECT_DESTROY)
			{
				return;
			}
			// 资源管理器的任务栏、通知区等界面事件很多，先用只看本窗口的条件筛掉，再去找图标视图
			bool viewShown = eventType == EVENT_OBJECT_SHOW && objectId == OBJID_WINDOW && GetClassName(hwnd) == "SysListView32";
			if (!viewShown && (hwnd == _handedOffEdit || GetClassName(hwnd) != "Edit"))
			{
				return;
			}
			var folderView = DesktopHost.FindFolderView();
			if (viewShown && hwnd == folderView)
			{
				// 缩放比例变化后是我们自己让它显示出来重新排列的，排好之前不要藏回去
				if (_dpiRelayoutPending)
				{
					return;
				}
				// 资源管理器自己又显示了图标视图（例如重新勾选了「显示桌面图标」），立即重新隐藏
				if (!DesktopHost.IconsHiddenBySystem())
				{
					if (_listHidden)
					{
						LogRehide("事件钩子", hwnd);
					}
					DesktopHost.SetIconsVisible(false);
				}
				ApplyLayerVisibility(true);
				Items.RefreshSoon();
			}
			else if (viewShown && _listHidden && GetClassName(GetParent(hwnd)) == "SHELLDLL_DefView")
			{
				// 显示出来的是另一份桌面图标列表，本程序藏不到它，会和画的图标叠在一起（查「图标名称画了两遍」，B 站反馈）
				Log.Warn($"资源管理器显示了另一份桌面图标列表 {DesktopHost.DescribeWindow(hwnd)}，要隐藏的是 {DesktopHost.DescribeWindow(folderView)}");
			}
			else if (hwnd != _handedOffEdit && GetParent(hwnd) == folderView && GetClassName(hwnd) == "Edit")
			{
				// 同一个改名框会先后触发创建、获得焦点等多个事件，只接手一次
				_handedOffEdit = hwnd;
				HandOffRename(folderView);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("处理资源管理器窗口事件失败", ex);
		}
	}

	void OnMenuEnded(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint time)
	{
		try
		{
			Items.RefreshSoon();
		}
		catch (Exception ex)
		{
			Log.Warn("处理菜单关闭事件失败", ex);
		}
	}

	/// <summary>
	/// 资源管理器在隐藏的图标视图里开始改名（桌面右键「新建」文件夹等）：取消它，改在本程序这边对同一项目改名。
	/// </summary>
	void HandOffRename(IntPtr folderView)
	{
		PostMessage(folderView, LVM_CANCELEDITLABEL, IntPtr.Zero, IntPtr.Zero);
		Items.QueryFocused(key =>
		{
			if (key == null)
			{
				// 取消了资源管理器的改名框，自己这边又不知道改哪个，用户看到的就是「新建了没反应」
				Log.Warn("资源管理器在隐藏的图标列表里开始改名，但取不到它正在改名的项目，没能接手改名");
				return;
			}
			RequestRename(key);
		});
	}

	/// <summary>
	/// 等项目出现在图标层或分区中后开始改名（新建的项目要等资源管理器更新视图后才读得到）。
	/// </summary>
	public void RequestRename(string key)
	{
		_pendingRename = key;
		_pendingRenameUntil = DateTime.Now + RenameWait;
		Items.RefreshSoon();
		TryPendingRename();
	}

	void TryPendingRename()
	{
		if (_pendingRename is not string key)
		{
			return;
		}
		if (DateTime.Now > _pendingRenameUntil)
		{
			Log.Warn($"{RenameWait.TotalSeconds:0} 秒内图标层和分区里都没出现 {Path.GetFileName(key)}，没能接手改名");
			_pendingRename = null;
			return;
		}
		foreach (var layer in _layers)
		{
			if (layer.Find(key) is FenceItem item && !item.IsVirtual)
			{
				_pendingRename = null;
				layer.BeginRename(item);
				return;
			}
		}
		if (_manager.TryBeginRenameInFence(key))
		{
			_pendingRename = null;
		}
	}

	#endregion

	#region 图标层与排布

	/// <summary>
	/// 每个显示器一个图标层，左上角在其工作区左上角，只盖住图标所在的范围。
	/// </summary>
	void EnsureLayers()
	{
		var monitors = new List<IntPtr>();
		EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
		{
			monitors.Add(monitor);
			return true;
		}, IntPtr.Zero);
		foreach (var layer in _layers.Where(l => !monitors.Contains(l.Monitor)).ToList())
		{
			layer.CloseForReal();
			_layers.Remove(layer);
		}
		foreach (var monitor in monitors)
		{
			var layer = _layers.FirstOrDefault(l => l.Monitor == monitor);
			if (layer == null)
			{
				layer = new DesktopLayerWindow(this, monitor);
				layer.ApplyFonts(_manager.Settings);
				_layers.Add(layer);
			}
			var (work, scale) = GetMonitorWorkArea(monitor);
			layer.Place(work, scale);
		}
		DesktopHost.SetLayers(_layers.Select(l => l.Handle), []);
	}

	/// <summary>
	/// 启动动画期间设为 true：散放图标留在资源管理器排的原处。资源管理器开着自动排列时，接管那一刻散放图标会补进分区图标空出的格子，
	/// 而分区图标这时还停在原处排队起飞，两个图标就叠在一起（用户反馈）。动画播完设回 false，立即按自动排列重排。
	/// </summary>
	public bool KeepExplorerPlaces
	{
		get => _keepExplorerPlaces;
		set
		{
			if (_keepExplorerPlaces == value)
			{
				return;
			}
			_keepExplorerPlaces = value;
			RelayoutNow();
		}
	}

	/// <summary>
	/// 散放图标层里的图标图像都已加载。
	/// </summary>
	public bool IconsLoaded => _layers.All(l => l.Items.All(i => i.Icon != null));

	/// <summary>
	/// 启动动画开始时，停在资源管理器原处、要挪到自动排列格子里的散放图标的位置和图像（飞行的起点）；不用挪时为空。
	/// 调用方在这些起点放好飞行的图标后，再用 ReleaseExplorerPlaces 把它们排到新格子里。
	/// </summary>
	public Dictionary<string, (RECT Rect, ImageSource Icon)> IconsAtExplorerPlaces()
	{
		var result = new Dictionary<string, (RECT Rect, ImageSource Icon)>(StringComparer.OrdinalIgnoreCase);
		if (!_keepExplorerPlaces || Items.Snapshot is not { AutoArrange: true } || !LayersVisible)
		{
			return result;
		}
		foreach (var layer in _layers)
		{
			foreach (var item in layer.Items)
			{
				if (layer.GetIcon(item.FullPath) is { } icon)
				{
					result.TryAdd(item.FullPath, icon);
				}
			}
		}
		return result;
	}

	/// <summary>
	/// 散放图标不再停在资源管理器原处，立即按自动排列重排。返回 keys 里换了格子的图标挪动的距离（物理像素），
	/// 它们由飞行的图标挪过去，在新格子里先不显示，落地时由 CompleteArrival 显示；没换格子的照常显示。
	/// 落点按格子的挪动算，不取图标层里图像的位置：重排后要等排版完才取得到，取不到时图标就不飞、直接出现在新格子里。
	/// </summary>
	public Dictionary<string, POINT> ReleaseExplorerPlaces(IReadOnlyCollection<string> keys)
	{
		var moves = new Dictionary<string, POINT>(StringComparer.OrdinalIgnoreCase);
		if (Items.Snapshot is DesktopSnapshot snapshot && _keepExplorerPlaces && snapshot.AutoArrange)
		{
			// 先算出自动排列后的格子，只把换了格子的标成正在飞来：重排时它们在新格子里不显示，没换格子的一直照常显示
			var arranged = Arrange(snapshot, LooseEntries(snapshot)).ToDictionary(p => p.Entry.Key, p => p.Cell, StringComparer.OrdinalIgnoreCase);
			foreach (var key in keys)
			{
				if (_placement.TryGetValue(key, out var from) && arranged.TryGetValue(key, out var to) && (from.X != to.X || from.Y != to.Y))
				{
					moves[key] = new POINT(to.X - from.X, to.Y - from.Y);
				}
			}
		}
		ExpectArrivals(moves.Keys);
		KeepExplorerPlaces = false;
		return moves;
	}

	/// <summary>
	/// 分区移动、缩放、卷起或成员变化后重新排布散放图标（合并短时间内的多次请求）。
	/// </summary>
	public void RelayoutSoon()
	{
		_layoutTimer.Stop();
		_layoutTimer.Start();
	}

	/// <summary>
	/// 立即重新排布，删除分区动画要马上知道图标回到桌面的哪一格。
	/// </summary>
	public void RelayoutNow()
	{
		_layoutTimer.Stop();
		Relayout();
	}

	void Relayout()
	{
		var snapshot = Items.Snapshot;
		if (!_active || snapshot == null || _layers.Count == 0)
		{
			return;
		}
		var loose = LooseEntries(snapshot);
		var placed = snapshot.AutoArrange && !_keepExplorerPlaces
				? Arrange(snapshot, loose)
				: loose.Select(e => (Entry: e, Cell: _movingOut.TryGetValue(e.Key, out var move) ? move.To : ToCell(snapshot, e.Position))).ToList();
		var placement = new Dictionary<string, POINT>(StringComparer.OrdinalIgnoreCase);
		var groups = _layers.ToDictionary(l => l, _ => new List<(DesktopEntry Entry, POINT Cell)>());
		foreach (var item in placed)
		{
			placement.TryAdd(item.Entry.Key, item.Cell);
			var probe = new POINT(item.Cell.X + snapshot.Spacing.X / 2, item.Cell.Y + snapshot.Spacing.Y / 4);
			groups[LayerAt(probe)].Add(item);
		}
		_placement = placement;
		_order = placed.Select(p => p.Entry.Key).ToList();
		foreach (var (layer, items) in groups)
		{
			layer.SetItems(items, snapshot.Spacing, snapshot.IconSize);
			foreach (var item in layer.Items.Where(i => _arriving.Contains(i.FullPath)))
			{
				item.IsInFlight = true;
			}
		}
		ApplyCutState();
		ApplyHighlights();
		_dispatcher.InvokeAsync(UpdateHitRects, DispatcherPriority.Loaded);
	}

	/// <summary>
	/// 散放图标层要显示的项目：不在分区里的，加上已经归入分区、还没起飞的。
	/// </summary>
	List<DesktopEntry> LooseEntries(DesktopSnapshot snapshot)
	{
		var fenced = _manager.FencedKeys();
		fenced.ExceptWith(_waitingToFly);
		return snapshot.Items.Where(e => !fenced.Contains(e.Key)).ToList();
	}

	/// <summary>
	/// 自动排列：按资源管理器的顺序（逐列从上到下）去掉分区里的项目，再从资源管理器的首格起按列依次排开，
	/// 跳过被分区挡住的格子；间距与每列行数都与资源管理器一致。
	/// </summary>
	List<(DesktopEntry Entry, POINT Cell)> Arrange(DesktopSnapshot snapshot, List<DesktopEntry> loose)
	{
		var spacing = snapshot.Spacing;
		var list = snapshot.ListBounds;
		if (loose.Count == 0 || spacing.X <= 0 || spacing.Y <= 0)
		{
			return loose.Select(e => (e, new POINT(list.Left + e.Position.X, list.Top + e.Position.Y))).ToList();
		}
		// 首格是资源管理器排出的左上角，即使原本在那里的图标已放进分区，格子的位置也不变
		var origin = new POINT(list.Left + snapshot.Items.Min(e => e.Position.X), list.Top + snapshot.Items.Min(e => e.Position.Y));
		var (work, _) = GetMonitorWorkArea(MonitorFromPoint(origin, MONITOR_DEFAULTTONEAREST));
		int rows = Math.Max(1, (work.Bottom - origin.Y) / spacing.Y);
		var cells = FreeCells(origin, rows, spacing, _manager.FenceLayoutBounds(), loose.Count);
		return loose.OrderBy(e => e.Position.X).ThenBy(e => e.Position.Y).Select((e, i) => (e, cells[i])).ToList();
	}

	/// <summary>
	/// 从首格起按列（每列 rows 行）依次取 count 个没被分区挡住的格子（格子左上角，屏幕物理像素）；分区边缘只压到格子一点点时不算挡住。
	/// </summary>
	static List<POINT> FreeCells(POINT origin, int rows, POINT spacing, List<RECT> blocked, int count)
	{
		int insetX = spacing.X / 8;
		int insetY = spacing.Y / 8;
		int limit = count + rows * 100;
		int cell = 0;
		var result = new List<POINT>(count);
		while (result.Count < count)
		{
			POINT point;
			do
			{
				point = new POINT(origin.X + cell / rows * spacing.X, origin.Y + cell % rows * spacing.Y);
				cell++;
			}
			while (cell < limit && blocked.Any(b => b.IntersectsWith(new RECT(point.X + insetX, point.Y + insetY, point.X + spacing.X - insetX, point.Y + spacing.Y - insetY))));
			result.Add(point);
		}
		return result;
	}

	/// <summary>
	/// 和上一次读到的桌面视图比，新出现的项目。第一次读到（接管、资源管理器重启后）是全量，不算；
	/// 消失后又出现的、改名得到的也算：它们只有落在分区底下才会被挪，而散放图标在分区底下本来就看不见。
	/// 以前这两种都排除（为了替换文件、改名时不动用户摆好的图标），结果删掉后马上重新下载的同名文件、
	/// 浏览器下载最后一步从临时文件（如 .crdownload）改成正式名字的文件，都留在分区底下（B 站反馈，Max 实测）。
	/// </summary>
	List<string> TakeNewKeys()
	{
		if (Items.Snapshot is not DesktopSnapshot snapshot)
		{
			return [];
		}
		var current = snapshot.Items.Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var seen = _seenKeys;
		_seenKeys = current;
		return seen == null ? [] : current.Where(k => !seen.Contains(k)).ToList();
	}

	/// <summary>
	/// 关掉自动排列时，资源管理器不知道分区，会把新文件放进分区盖住的空格，图标被挡在分区后面（issue #7）。
	/// 新出现的散放图标落在分区底下时，挪到同一个显示器上最近的空格并写回资源管理器；用户自己摆好的图标不动。
	/// “挡住”的判断和自动排列一样：分区边缘只压到格子一点点不算。
	/// </summary>
	void MoveOutFromUnderFences(List<string> fresh)
	{
		if (fresh.Count == 0 || !_active || Items.Snapshot is not DesktopSnapshot snapshot || snapshot.AutoArrange)
		{
			return;
		}
		var spacing = snapshot.Spacing;
		if (spacing.X <= 0 || spacing.Y <= 0)
		{
			return;
		}
		var fenced = _manager.FencedKeys();
		// 拖到桌面的文件要摆到松手的位置，不归这里管
		var pending = _pendingPlacement?.Keys ?? [];
		var candidates = fresh.Where(k => !fenced.Contains(k) && !pending.Contains(k, StringComparer.OrdinalIgnoreCase))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (candidates.Count == 0)
		{
			return;
		}
		var blocked = _manager.FenceLayoutBounds();
		int insetX = spacing.X / 8;
		int insetY = spacing.Y / 8;
		RECT Inner(POINT c) => new(c.X + insetX, c.Y + insetY, c.X + spacing.X - insetX, c.Y + spacing.Y - insetY);
		bool Covered(POINT c) => blocked.Any(b => b.IntersectsWith(Inner(c)));
		// 分区里的图标在资源管理器的隐藏列表里也还占着格子（归入分区前的位置）。开着「将图标与网格对齐」时，
		// 写到这种格子上会被资源管理器顺延到下一个空格，可能又落回分区底下（Max 实测），所以它们也算占用
		var occupied = snapshot.Items.Where(e => !candidates.Contains(e.Key))
				.Select(e => Inner(ToCell(snapshot, e.Position))).ToList();
		bool Free(POINT c) => !Covered(c) && !occupied.Any(o => o.IntersectsWith(Inner(c)));
		var keys = new List<string>();
		var points = new List<POINT>();
		// 每个新图标的去向：查「新文件又被分区挡住」的反馈时，看日志就分得清是没认出新文件、没判成挡住，还是找不到空格
		var notes = new List<string>();
		foreach (var entry in snapshot.Items.Where(e => candidates.Contains(e.Key)))
		{
			var cell = ToCell(snapshot, entry.Position);
			if (!Covered(cell))
			{
				notes.Add($"{entry.DisplayName} 在 ({cell.X}, {cell.Y}) 没被挡住");
				occupied.Add(Inner(cell));
				continue;
			}
			// 以原来的格子为基准按间距找格子，和资源管理器的网格对得上；只在它所在显示器的工作区里找
			var (work, _) = GetMonitorWorkArea(MonitorFromPoint(cell, MONITOR_DEFAULTTONEAREST));
			POINT? best = null;
			long bestDistance = long.MaxValue;
			for (int x = cell.X - (cell.X - work.Left) / spacing.X * spacing.X; x + spacing.X <= work.Right; x += spacing.X)
			{
				for (int y = cell.Y - (cell.Y - work.Top) / spacing.Y * spacing.Y; y + spacing.Y <= work.Bottom; y += spacing.Y)
				{
					long distance = (long)(x - cell.X) * (x - cell.X) + (long)(y - cell.Y) * (y - cell.Y);
					var point = new POINT(x, y);
					if (distance < bestDistance && Free(point))
					{
						best = point;
						bestDistance = distance;
					}
				}
			}
			if (best is POINT free)
			{
				notes.Add($"{entry.DisplayName} 在 ({cell.X}, {cell.Y}) 被分区挡住，挪到 ({free.X}, {free.Y})");
				keys.Add(entry.Key);
				points.Add(ToPosition(snapshot, free));
				occupied.Add(Inner(free));
				_movingOut[entry.Key] = (cell, free, DateTime.UtcNow);
			}
			else
			{
				notes.Add($"{entry.DisplayName} 在 ({cell.X}, {cell.Y}) 被分区挡住，所在显示器上找不到空格");
			}
		}
		Log.Info($"新出现的散放图标：{string.Join("；", notes)}");
		if (keys.Count > 0)
		{
			MoveAndSettle(keys, points);
		}
	}

	/// <summary>
	/// 把 _movingOut 里登记好的图标写回资源管理器，到时候核对一次。
	/// </summary>
	void MoveAndSettle(List<string> keys, List<POINT> points)
	{
		Items.Move(keys, points);
		// 资源管理器一直不报告新位置时，也要按时结束「先画在要挪到的格子上」
		var timer = new DispatcherTimer { Interval = MoveOutWait + TimeSpan.FromMilliseconds(500) };
		timer.Tick += (_, _) =>
		{
			timer.Stop();
			if (!_disposed && _movingOut.Count > 0)
			{
				SettleMovingOut();
				Relayout();
			}
		};
		timer.Start();
	}

	/// <summary>
	/// 关着自动排列时用户在桌面右键「排序方式」排了一次（#33）：资源管理器不知道分区，把全部图标按新顺序从首格起逐列排满，
	/// 排进分区盖住的格子里的就看不见了，「此电脑」「回收站」也跟着跑位。认出这种排列后，按新顺序把散放图标从首格起逐列排开，
	/// 跳过被分区挡住的格子（和自动排列一样，见 Arrange），并写回资源管理器，退出本程序后图标也在看得见的地方。
	/// 菜单在资源管理器里，本程序不知道用户点了什么，只能按结果认：和上一次比，视图设置（间距、图标大小、列表范围）没变，
	/// 不是本程序刚写回的位置，至少两个图标换了格子，而且现在全部图标（含分区里的，它们在资源管理器里仍占着格子）
	/// 恰好从首格起逐列排满、中间没有空格。用户拖动图标经过本程序、写回后一段时间内不认；刷新、新建文件不挪已有图标；
	/// 本程序排过以后分区挡住的格子空着，下一次读到时不会再认成排序。
	/// 刚关掉自动排列时也这样排一次：开着时散放图标避开分区只是本程序画出来的，资源管理器里仍是从首格起逐列排满，
	/// 关掉后按资源管理器的位置画，原来被分区挡住的那几格里的图标就掉进分区底下（Max 实测）；按同样的顺序和避让写回后，图标留在关掉前看到的位置。
	/// </summary>
	/// <returns>是否认成了排序或刚关掉自动排列（不论有没有图标要挪）。</returns>
	bool ArrangeAroundFences(DesktopSnapshot? previous)
	{
		if (!_active || _dpiRelayoutPending || previous == null || Items.Snapshot is not DesktopSnapshot snapshot || ReferenceEquals(snapshot, previous)
				|| snapshot.AutoArrange || snapshot.Items.Count < 2)
		{
			return false;
		}
		var spacing = snapshot.Spacing;
		if (spacing.X <= 0 || spacing.Y <= 0 || spacing.X != previous.Spacing.X || spacing.Y != previous.Spacing.Y || snapshot.IconSize != previous.IconSize
				|| !snapshot.ListBounds.Equals(previous.ListBounds))
		{
			return false;
		}
		// 关掉自动排列时图标不动，只是报告位置的方式变了（见 ToCell），不看换了格子的数量
		bool turnedOff = previous.AutoArrange;
		int changed = 0;
		if (!turnedOff)
		{
			if (DateTime.UtcNow - Items.LastMoveAt < MoveOutWait)
			{
				return false;
			}
			changed = snapshot.Items.Count(e => previous.ByKey.GetValueOrDefault(e.Key) is DesktopEntry old
					&& (old.Position.X != e.Position.X || old.Position.Y != e.Position.Y));
			if (changed < 2)
			{
				return false;
			}
		}
		if (PackedGrid(snapshot, out string reason) is not { } packed)
		{
			Log.Info(turnedOff
					? $"刚关掉自动排列，但资源管理器的图标不是逐列排满的（{reason}），散放图标按资源管理器的位置显示"
					: $"关着自动排列时资源管理器挪了 {changed} 个图标，{reason}，不当成排序");
			return false;
		}
		var (origin, rows, grid) = packed;
		POINT At((int Col, int Row) g) => new(origin.X + g.Col * spacing.X, origin.Y + g.Row * spacing.Y);
		(int Col, int Row) IndexOf(POINT p) => ((p.X - origin.X) / spacing.X, (p.Y - origin.Y) / spacing.Y);
		// 散放图标按资源管理器排的顺序（逐列从上到下）排开
		var loose = LooseEntries(snapshot).Where(e => grid.ContainsKey(e.Key)).OrderBy(e => grid[e.Key].Col).ThenBy(e => grid[e.Key].Row).ToList();
		var cells = FreeCells(origin, rows, spacing, _manager.FenceLayoutBounds(), loose.Count);
		var targets = new Dictionary<string, (int Col, int Row)>(StringComparer.OrdinalIgnoreCase);
		for (int i = 0; i < loose.Count; i++)
		{
			targets[loose[i].Key] = IndexOf(cells[i]);
		}
		var targetCells = targets.Values.ToHashSet();
		var occupied = grid.ToDictionary(p => p.Value, p => p.Key);
		var moves = new List<(string Key, (int Col, int Row) To)>();
		// 分区里的图标在资源管理器里仍占着格子。开着「将图标与网格对齐」时写到被占的格子上会被顺延（见 MoveTo），
		// 所以占着散放图标要去的格子的，先挪到后面没人占、也没人要去的格子上，腾出位置
		int spare = 0;
		foreach (var (key, from) in grid.Where(p => !targets.ContainsKey(p.Key) && targetCells.Contains(p.Value)).OrderBy(p => p.Value.Col).ThenBy(p => p.Value.Row).ToList())
		{
			(int Col, int Row) to;
			do
			{
				to = (spare / rows, spare % rows);
				spare++;
			}
			while (occupied.ContainsKey(to) || targetCells.Contains(to));
			occupied.Remove(from);
			occupied[to] = key;
			moves.Add((key, to));
		}
		// 散放图标先后次序和格子次序一致，不会互相占着对方要去的格子转圈；每一轮先摆要去的格子已经空出来的
		var pending = loose.Select(e => e.Key).Where(k => targets[k] != grid[k]).ToList();
		while (pending.Count > 0)
		{
			var ready = pending.Where(k => !occupied.ContainsKey(targets[k])).ToList();
			if (ready.Count == 0)
			{
				Log.Warn($"排序后重排散放图标：{pending.Count} 个图标要去的格子一直被占着，照原样写回，可能被资源管理器顺延");
				ready = pending;
			}
			foreach (var key in ready.ToList())
			{
				occupied.Remove(grid[key]);
				occupied[targets[key]] = key;
				moves.Add((key, targets[key]));
				pending.Remove(key);
			}
		}
		int looseMoved = moves.Count(m => targets.ContainsKey(m.Key));
		Log.Info($"{(turnedOff ? "刚关掉自动排列" : "关着自动排列时资源管理器按新顺序排满了全部图标（排序方式）")}：共 {grid.Count} 个图标，每列 {rows} 行；"
				+ $"散放图标 {loose.Count} 个按顺序排到分区以外，挪动 {looseMoved} 个，另挪开 {moves.Count - looseMoved} 个分区里的图标");
		if (moves.Count == 0)
		{
			return true;
		}
		var keys = new List<string>(moves.Count);
		var points = new List<POINT>(moves.Count);
		foreach (var (key, to) in moves)
		{
			var cell = At(to);
			keys.Add(key);
			points.Add(ToPosition(snapshot, cell));
			if (targets.ContainsKey(key) && snapshot.ByKey.GetValueOrDefault(key) is DesktopEntry entry)
			{
				_movingOut[key] = (ToCell(snapshot, entry.Position), cell, DateTime.UtcNow);
			}
		}
		MoveAndSettle(keys, points);
		return true;
	}

	/// <summary>
	/// 全部图标是否恰好从首格起逐列排满（每列排满同样多行再换列，中间没有空格），关着自动排列时「排序方式」排出来就是这样。
	/// 是的话返回首格（屏幕物理像素）、每列行数和各图标所在的列、行；不是的话返回 null，reason 写明哪里对不上（记日志用）。
	/// </summary>
	static (POINT Origin, int Rows, Dictionary<string, (int Col, int Row)> Grid)? PackedGrid(DesktopSnapshot snapshot, out string reason)
	{
		var spacing = snapshot.Spacing;
		var cells = snapshot.Items.Select(e => (e.Key, Cell: ToCell(snapshot, e.Position))).ToList();
		var origin = new POINT(cells.Min(c => c.Cell.X), cells.Min(c => c.Cell.Y));
		var grid = new Dictionary<string, (int Col, int Row)>(StringComparer.OrdinalIgnoreCase);
		foreach (var (key, cell) in cells)
		{
			int dx = cell.X - origin.X;
			int dy = cell.Y - origin.Y;
			int col = (int)Math.Round((double)dx / spacing.X);
			int row = (int)Math.Round((double)dy / spacing.Y);
			if (Math.Abs(dx - col * spacing.X) > spacing.X / 8 || Math.Abs(dy - row * spacing.Y) > spacing.Y / 8)
			{
				reason = "有图标不在格子上";
				return null;
			}
			grid.TryAdd(key, (col, row));
		}
		var ordered = grid.Values.OrderBy(g => g.Col).ThenBy(g => g.Row).ToList();
		int rows = ordered.Count(g => g.Col == 0);
		if (ordered[^1].Col == 0)
		{
			// 只有一列时看不出资源管理器每列排几行，按首格所在显示器的工作区算，和自动排列一样
			var (work, _) = GetMonitorWorkArea(MonitorFromPoint(origin, MONITOR_DEFAULTTONEAREST));
			rows = Math.Max(rows, (work.Bottom - origin.Y) / spacing.Y);
		}
		for (int i = 0; i < ordered.Count; i++)
		{
			if (ordered[i] != (i / rows, i % rows))
			{
				reason = $"第 {ordered[i].Col + 1} 列第 {ordered[i].Row + 1} 行的图标前面有空格或重叠";
				return null;
			}
		}
		reason = string.Empty;
		return (origin, rows, grid);
	}

	/// <summary>
	/// 核对正被挪出分区底下的图标：资源管理器报告了新位置（或项目没了）就不再替它决定画在哪里；
	/// 新位置不是要挪到的格子时记下来，又被分区挡住时记警告；超时还没动也记警告。
	/// </summary>
	void SettleMovingOut()
	{
		if (_movingOut.Count == 0 || Items.Snapshot is not DesktopSnapshot snapshot)
		{
			return;
		}
		var spacing = snapshot.Spacing;
		var blocked = _manager.FenceLayoutBounds();
		var now = DateTime.UtcNow;
		foreach (var (key, move) in _movingOut.ToList())
		{
			if (snapshot.ByKey.GetValueOrDefault(key) is not DesktopEntry entry)
			{
				_movingOut.Remove(key);
				continue;
			}
			var cell = ToCell(snapshot, entry.Position);
			if (cell.X == move.From.X && cell.Y == move.From.Y)
			{
				if (now - move.Since > MoveOutWait)
				{
					Log.Warn($"资源管理器 {MoveOutWait.TotalSeconds:0} 秒内没有把 {entry.DisplayName} 从 ({cell.X}, {cell.Y}) 挪到 ({move.To.X}, {move.To.Y})，仍在分区底下");
					_movingOut.Remove(key);
				}
				continue;
			}
			_movingOut.Remove(key);
			if (cell.X == move.To.X && cell.Y == move.To.Y)
			{
				continue;
			}
			var inner = new RECT(cell.X + spacing.X / 8, cell.Y + spacing.Y / 8, cell.X + spacing.X - spacing.X / 8, cell.Y + spacing.Y - spacing.Y / 8);
			string message = $"资源管理器把 {entry.DisplayName} 摆到了 ({cell.X}, {cell.Y})，不是要挪到的 ({move.To.X}, {move.To.Y})";
			if (blocked.Any(b => b.IntersectsWith(inner)))
			{
				Log.Warn($"{message}，又被分区挡住");
			}
			else
			{
				Log.Info(message);
			}
		}
	}

	/// <summary>
	/// 把资源管理器报告的位置换算成格子左上角（屏幕物理像素）。自动排列时报告的就是格子左上角；
	/// 关闭自动排列后报告的是图标图像的左边缘、比图标顶端高约 2 DIP 处（实测），要减去图标在格子里水平居中的距离并往下移。
	/// </summary>
	static POINT ToCell(DesktopSnapshot snapshot, POINT position)
	{
		var list = snapshot.ListBounds;
		var point = new POINT(list.Left + position.X, list.Top + position.Y);
		if (snapshot.AutoArrange)
		{
			return point;
		}
		var (dx, dy) = FreeOffset(snapshot, point);
		return new POINT(point.X - dx, point.Y + dy);
	}

	/// <summary>
	/// 格子左上角（屏幕物理像素）换算回资源管理器的位置坐标，用于写回。
	/// </summary>
	static POINT ToPosition(DesktopSnapshot snapshot, POINT cell)
	{
		var list = snapshot.ListBounds;
		var (dx, dy) = snapshot.AutoArrange ? (0, 0) : FreeOffset(snapshot, cell);
		return new POINT(cell.X + dx - list.Left, cell.Y - dy - list.Top);
	}

	static (int Dx, int Dy) FreeOffset(DesktopSnapshot snapshot, POINT near)
	{
		var (_, scale) = GetMonitorWorkArea(MonitorFromPoint(near, MONITOR_DEFAULTTONEAREST));
		int iconPixels = (int)Math.Round(snapshot.IconSize * scale);
		return (Math.Max(0, (snapshot.Spacing.X - iconPixels) / 2), (int)Math.Round(2 * scale));
	}

	DesktopLayerWindow LayerAt(POINT point)
	{
		var layer = _layers.FirstOrDefault(l => l.WorkArea.Contains(point));
		if (layer != null)
		{
			return layer;
		}
		var monitor = MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
		return _layers.FirstOrDefault(l => l.Monitor == monitor) ?? _layers[0];
	}

	void UpdateHitRects()
	{
		if (_disposed)
		{
			return;
		}
		var rects = _layers.SelectMany(l => l.GetIconRects()).ToList();
		DesktopHost.SetLayers(_layers.Select(l => l.Handle), rects);
		if (rects.Count != _hitRectCount)
		{
			_hitRectCount = rects.Count;
			Log.Info($"散放图标层显示 {rects.Count} 个图标");
		}
	}

	/// <summary>
	/// 图标占的范围变了（如展开了完整名称），排好版后更新判断点击是否落在图标上用的范围。
	/// </summary>
	public void RefreshHitRects() => _dispatcher.InvokeAsync(UpdateHitRects, DispatcherPriority.Loaded);

	public void ReloadIcons(Func<string, bool>? match = null)
	{
		foreach (var layer in _layers)
		{
			layer.ReloadIcons(match);
		}
	}

	/// <summary>
	/// 剪贴板里被剪切的图标半透明显示。
	/// </summary>
	public void ApplyCutState()
	{
		foreach (var item in _layers.SelectMany(l => l.Items))
		{
			item.IsCut = _manager.IsCut(item.FullPath);
		}
	}

	/// <summary>
	/// 用户标了高亮的图标铺上彩色底块。
	/// </summary>
	public void ApplyHighlights()
	{
		foreach (var item in _layers.SelectMany(l => l.Items))
		{
			item.Highlight = _manager.HighlightOf(item.FullPath);
		}
	}

	/// <summary>
	/// 飞回桌面的动画全部落定后，飞过的图标的高亮底色一起淡入，见 FenceItem.IsHighlightPending。
	/// </summary>
	public void RevealHighlights()
	{
		foreach (var item in _layers.SelectMany(l => l.Items))
		{
			item.IsHighlightPending = false;
		}
	}

	/// <summary>
	/// 图标右键菜单里的「高亮」子菜单，见 FenceManager.HighlightMenu。
	/// </summary>
	public ExtraMenuItem HighlightMenu(IntPtr owner, IReadOnlyList<string> paths) => _manager.HighlightMenu(owner, paths);

	#endregion

	#region 选择、按键与文件操作

	/// <summary>
	/// 与系统桌面一样，多个显示器上的图标共用一个选择：在某一层上点击（不带 Ctrl/Shift）时取消其他层的选择。
	/// 点中的图标同时成为键盘定位的起点。
	/// </summary>
	public void OnLayerPressed(DesktopLayerWindow layer, bool additive, FenceItem? item = null)
	{
		if (item != null)
		{
			_anchor = item;
		}
		if (additive)
		{
			return;
		}
		// 单选桌面上的图标时，分区里的选择也一并取消
		_manager.OnSelectionScopeActivated(null);
		foreach (var other in _layers.Where(l => l != layer))
		{
			other.ClearSelection();
		}
	}

	/// <summary>
	/// 在桌面空白处按下左键：取消选择并准备框选。
	/// </summary>
	public void OnBlankPressed(bool additive)
	{
		foreach (var layer in _layers)
		{
			layer.BeginBand(additive);
		}
		Items.ClearExplorerSelection();
	}

	public void OnBandUpdated(RECT rect)
	{
		// 选框画在单独的小窗口里，不让整个图标层跟着鼠标重画（见 DrawFrameWindow）
		if (LayersVisible)
		{
			_marquee ??= DrawFrameWindow.CreateMarquee();
			_marquee.ShowAt(rect);
		}
		foreach (var layer in _layers.Where(l => l.IsVisible))
		{
			layer.UpdateBand(rect);
		}
	}

	/// <summary>
	/// 取消所有显示器上桌面图标的选择（操作分区时调用）。
	/// </summary>
	public void ClearSelection()
	{
		foreach (var layer in _layers)
		{
			layer.ClearSelection();
		}
	}

	/// <summary>
	/// 图标层上有图标被单选（键盘、新建后选中等，不只是鼠标点击）：取消分区里的选择。
	/// </summary>
	public void OnLayerSelected() => _manager.OnSelectionScopeActivated(null);

	/// <summary>
	/// 所有显示器上选中的桌面图标。
	/// </summary>
	public List<FenceItem> SelectedItems => _layers.SelectMany(l => l.SelectedItems).ToList();

	/// <summary>
	/// 整个桌面选中的图标，包括分区里一起选中的。
	/// </summary>
	public List<FenceItem> AllSelectedItems() => _manager.AllSelectedItems();

	/// <summary>
	/// 从桌面上发起右键菜单、属性、拖动时实际作用的图标，见 FenceManager.SelectionForShell。
	/// </summary>
	public (List<FenceItem> Items, bool Desktop) SelectionForShell() => _manager.SelectionForShell(null);

	public void OnBandFinished()
	{
		_marquee?.Hide();
		foreach (var layer in _layers)
		{
			layer.EndBand();
		}
	}

	/// <summary>
	/// 右键框选松开后，与资源管理器一样在鼠标处弹出框住的图标的右键菜单。
	/// </summary>
	public void ShowMenuForBand(POINT point)
	{
		var layer = _layers.FirstOrDefault(l => l.SelectedItems.Count > 0);
		if (layer == null)
		{
			return;
		}
		var (items, desktop) = SelectionForShell();
		layer.ShowItemMenu(items, desktop, point, layer.SelectedItems[0]);
	}

	/// <summary>
	/// 按键命令：来自获得焦点的图标层，或桌面在前台时被键盘钩子拦下的按键。
	/// </summary>
	/// <param name="shift">是否按着 Shift（方向键追加选择）。</param>
	public bool HandleKey(DesktopKey key, bool shift = false)
	{
		var selected = _layers.SelectMany(l => l.SelectedItems).ToList();
		// 打开、删除、复制、剪切作用于整个桌面选中的图标，包括分区里一起选中的
		var all = _manager.AllSelectedItems();
		var owner = _layers.FirstOrDefault(l => l.SelectedItems.Count > 0) ?? _layers.FirstOrDefault();
		if (owner == null)
		{
			return false;
		}
		bool handled = true;
		Action action = key switch
		{
			DesktopKey.Open => () => Open(all, owner.Handle),
			DesktopKey.Delete => () => DeleteFromKeyboard(owner, all, false),
			DesktopKey.DeletePermanently => () => DeleteFromKeyboard(owner, all, true),
			DesktopKey.Rename => () => BeginRename(selected.FirstOrDefault(i => i.CanRename)),
			DesktopKey.SelectAll => SelectAllOnDesktop,
			DesktopKey.Copy => () => ItemOps.CopyToClipboard(all, false),
			DesktopKey.Cut => () => ItemOps.CopyToClipboard(all, true),
			DesktopKey.Paste => () => DesktopHost.PostViewCommand(DesktopHost.ViewCommand.Paste),
			DesktopKey.Undo => () => DesktopHost.PostViewCommand(DesktopHost.ViewCommand.Undo),
			DesktopKey.Redo => () => DesktopHost.PostViewCommand(DesktopHost.ViewCommand.Redo),
			DesktopKey.ContextMenu => () => ShowMenuForSelection(owner, selected),
			DesktopKey.Properties => () => ShowPropertiesForSelection(owner),
			DesktopKey.Preview => () => handled = FilePreview.Preview(Settings, selected.Count > 0 ? selected : all),
			DesktopKey.Left or DesktopKey.Up or DesktopKey.Right or DesktopKey.Down or DesktopKey.Home or DesktopKey.End => () => Navigate(key, shift),
		};
		action();
		if (key is not (DesktopKey.Left or DesktopKey.Up or DesktopKey.Right or DesktopKey.Down or DesktopKey.Home or DesktopKey.End or DesktopKey.Preview))
		{
			Items.RefreshSoon();
		}
		return handled;
	}

	/// <summary>
	/// 方向键、Home、End 在桌面图标之间移动选择（跨显示器），按住 Shift 时追加选择。
	/// </summary>
	void Navigate(DesktopKey key, bool extend)
	{
		var all = OrderedItems();
		if (all.Count == 0)
		{
			return;
		}
		var spacing = Items.Snapshot?.Spacing ?? new POINT(1, 1);
		var current = CurrentItem(all);
		var target = key switch
		{
			DesktopKey.Home => all[0],
			DesktopKey.End => all[^1],
			_ => current is { } from ? Neighbor(all, from, key, spacing) : all[0],
		};
		if (target is { } found)
		{
			SelectItem(found, extend);
		}
	}

	/// <summary>
	/// 输入字母或数字时选中名称以它开头的图标：快速连续输入按整个前缀匹配，连按同一个字母依次跳到下一个。
	/// </summary>
	public void TypeAhead(string text)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}
		var now = DateTime.Now;
		if (now - _typedAt > TypeAheadTimeout)
		{
			_typed = string.Empty;
		}
		_typedAt = now;
		_typed += text;
		var all = OrderedItems();
		if (all.Count == 0)
		{
			return;
		}
		bool repeated = _typed.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(_typed[0]));
		var prefix = repeated ? _typed[..1] : _typed;
		int start = CurrentItem(all) is { } current ? all.FindIndex(i => i.Item == current.Item) : -1;
		// 新开始的输入或连按同一个字母从下一个图标找起，继续输入的前缀从当前图标找起
		int offset = repeated ? 1 : 0;
		for (int i = 0; i < all.Count; i++)
		{
			var candidate = all[((start < 0 ? 0 : start + offset) + i) % all.Count];
			if (candidate.Item.DisplayName.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase))
			{
				SelectItem(candidate, false);
				return;
			}
		}
	}

	/// <summary>
	/// 散放图标按排列顺序（逐列从上到下）及其所在的图标层、格子位置。
	/// </summary>
	List<(DesktopLayerWindow Layer, FenceItem Item, POINT Cell)> OrderedItems()
	{
		var result = new List<(DesktopLayerWindow Layer, FenceItem Item, POINT Cell)>(_order.Count);
		foreach (var key in _order)
		{
			foreach (var layer in _layers)
			{
				if (layer.Find(key) is FenceItem item)
				{
					result.Add((layer, item, layer.CellOrigin(item)));
					break;
				}
			}
		}
		return result;
	}

	/// <summary>
	/// 键盘定位的当前图标：最近点选或键盘选中的那个（仍被选中时），否则是排在最前的选中图标。
	/// </summary>
	(DesktopLayerWindow Layer, FenceItem Item, POINT Cell)? CurrentItem(List<(DesktopLayerWindow Layer, FenceItem Item, POINT Cell)> all)
	{
		var selected = all.Where(i => i.Layer.SelectedItems.Contains(i.Item)).ToList();
		if (selected.FirstOrDefault(i => i.Item == _anchor) is { Item: not null } anchor)
		{
			return anchor;
		}
		return selected.Count > 0 ? selected[0] : null;
	}

	/// <summary>
	/// 指定方向上最近的图标：上下要求在同一列；左右优先同一行，同一行没有时取该方向上最近的。
	/// </summary>
	static (DesktopLayerWindow Layer, FenceItem Item, POINT Cell)? Neighbor(List<(DesktopLayerWindow Layer, FenceItem Item, POINT Cell)> all,
			(DesktopLayerWindow Layer, FenceItem Item, POINT Cell) from, DesktopKey key, POINT spacing)
	{
		(DesktopLayerWindow Layer, FenceItem Item, POINT Cell)? best = null;
		long bestScore = long.MaxValue;
		foreach (var candidate in all)
		{
			if (candidate.Item == from.Item)
			{
				continue;
			}
			long dx = candidate.Cell.X - from.Cell.X;
			long dy = candidate.Cell.Y - from.Cell.Y;
			long score;
			if (key is DesktopKey.Up or DesktopKey.Down)
			{
				if (Math.Sign(dy) != (key == DesktopKey.Down ? 1 : -1) || Math.Abs(dx) >= spacing.X / 2)
				{
					continue;
				}
				score = Math.Abs(dy);
			}
			else
			{
				if (Math.Sign(dx) != (key == DesktopKey.Right ? 1 : -1))
				{
					continue;
				}
				bool sameRow = Math.Abs(dy) < spacing.Y / 2;
				score = sameRow ? Math.Abs(dx) : 1_000_000 + dx * dx + dy * dy;
			}
			if (score < bestScore)
			{
				bestScore = score;
				best = candidate;
			}
		}
		return best;
	}

	void SelectItem((DesktopLayerWindow Layer, FenceItem Item, POINT Cell) target, bool extend)
	{
		if (!extend)
		{
			foreach (var layer in _layers.Where(l => l != target.Layer))
			{
				layer.ClearSelection();
			}
		}
		target.Layer.SelectFromKeyboard(target.Item, extend);
		_anchor = target.Item;
	}

	public void Open(List<FenceItem> items, IntPtr hwnd) => ItemOps.Open(hwnd, items, true);

	public void OnRenamed(string oldPath, string newPath)
	{
		_manager.OnItemRenamed(oldPath, newPath);
		Items.RefreshSoon();
	}

	void BeginRename(FenceItem? item)
	{
		if (item != null && _layers.FirstOrDefault(l => l.Items.Contains(item)) is DesktopLayerWindow layer)
		{
			layer.BeginRename(item);
		}
	}

	/// <summary>
	/// 菜单键：在第一个选中的桌面图标处弹出整个桌面选中的图标的右键菜单（合不到一起时只对桌面上的，见 SelectionForShell）。
	/// </summary>
	void ShowMenuForSelection(DesktopLayerWindow owner, List<FenceItem> selected)
	{
		if (selected.Count == 0)
		{
			return;
		}
		var layer = _layers.FirstOrDefault(l => l.Items.Contains(selected[0])) ?? owner;
		var cell = layer.CellOrigin(selected[0]);
		var spacing = Items.Snapshot?.Spacing ?? new POINT(0, 0);
		var (items, desktop) = SelectionForShell();
		layer.ShowItemMenu(items, desktop, new POINT(cell.X + spacing.X / 2, cell.Y + spacing.Y / 2), selected[0]);
	}

	/// <summary>
	/// 框选后桌面还在前台，这时按删除键由键盘钩子转过来，本程序不在前台，系统不让弹出的确认框（Shift+Delete 永久删除）到前面，
	/// 用户反馈多选后按 Shift+Delete 没反应；和桌面在前台时按 F2 改名一样，先把图标层切到前台。
	/// 确认框不挂在图标层名下：从属窗口必须在所有者之上，而图标层在 WM_WINDOWPOSCHANGING 里总把自己摆回紧贴桌面（KeepAboveDesktop），
	/// 确认框一提到前面就连带图标层上来、又被一起压回去，用户反馈「删除多个项目」确认框一直闪烁；不指定所有者时它是独立的顶层窗口。
	/// </summary>
	void DeleteFromKeyboard(DesktopLayerWindow owner, List<FenceItem> items, bool permanent)
	{
		if (!owner.IsActive && !NativeMethods.ForceForegroundWindow(owner.Handle))
		{
			Log.Warn("删除前没能切到前台，确认框可能被挡住");
		}
		ItemOps.Delete(IntPtr.Zero, items, permanent);
	}

	void ShowPropertiesForSelection(DesktopLayerWindow owner)
	{
		var (items, desktop) = SelectionForShell();
		ItemOps.ShowProperties(owner.Handle, items, desktop);
	}

	/// <summary>
	/// 全选只选桌面上的图标，分区里的选择取消，免得接着删除时连带分区里的图标。
	/// </summary>
	void SelectAllOnDesktop()
	{
		_manager.OnSelectionScopeActivated(null);
		_layers.ForEach(l => l.SelectAll());
	}

	#endregion

	#region 拖放

	void OnDragChanged()
	{
		bool capture = DesktopDrag.Current != null;
		foreach (var layer in _layers)
		{
			layer.SetCaptureDrops(capture);
		}
		if (!capture)
		{
			_dragStart = null;
		}
	}

	/// <summary>
	/// 从图标层拖动时记下按下鼠标的位置，松手时按位移算出各图标的新位置。
	/// </summary>
	public void OnLayerDragStarting(POINT pressPoint) => _dragStart = pressPoint;

	/// <summary>
	/// 图标层只在本程序发起拖动期间接收放置；外部拖来的文件只会落在图标上（空白处穿透给资源管理器），暂不处理。
	/// </summary>
	public DragDropEffects GetLayerDropEffect(DragEventArgs e)
	{
		var drag = DesktopDrag.Current;
		if (drag == null)
		{
			return DragDropEffects.None;
		}
		if (drag.FromDesktop)
		{
			return (e.AllowedEffects & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.None;
		}
		return drag.Files.Count == 0 ? DragDropEffects.None : ItemOps.ChooseDropEffect(e, _manager.PrefersMove(drag.Files, AppPaths.Desktop));
	}

	/// <summary>
	/// 放到图标层上：桌面项目移出分区并移到松手的位置（写回资源管理器）；映射分区里的文件按资源管理器规则移动或复制到桌面。
	/// 返回回报给拖放源的效果：移动由本程序完成，回报 None，拖放源不再自行删除源文件。
	/// </summary>
	public DragDropEffects DropOnLayer(DragEventArgs e, DragDropEffects effect, IntPtr hwnd)
	{
		var drag = DesktopDrag.Current;
		if (drag == null || effect == DragDropEffects.None)
		{
			return DragDropEffects.None;
		}
		if (!drag.FromDesktop)
		{
			var paths = drag.Files.ToList();
			var cursor = NativeMethods.GetCursorPos();
			// 异步执行，避免拖放源界面卡住；新文件出现在桌面上后摆到松手的位置
			_dispatcher.InvokeAsync(() =>
			{
				var created = ItemOps.Transfer(hwnd, paths, AppPaths.Desktop, effect);
				if (created.Count > 0)
				{
					_pendingPlacement = (created, cursor, DateTime.Now + PlacementWait);
				}
				Items.RefreshSoon();
			});
			return effect == DragDropEffects.Move ? DragDropEffects.None : effect;
		}
		var keys = drag.Keys.Where(k => Items.Find(k) != null).ToList();
		if (keys.Count == 0)
		{
			return DragDropEffects.None;
		}
		// 从图标层拖动时也可能带着分区里一起选中的图标
		var fenced = _manager.FencedKeys();
		bool fromFence = drag.Source is FenceWindow || keys.Any(fenced.Contains);
		if (fromFence)
		{
			_manager.AssignToFence(null, keys);
		}
		MoveTo(keys, NativeMethods.GetCursorPos(), fromFence);
		return DragDropEffects.None;
	}

	/// <summary>
	/// 拖到桌面的文件全部出现在桌面视图里后，摆到松手的位置。
	/// </summary>
	void PlacePending()
	{
		if (_pendingPlacement is not { } pending)
		{
			return;
		}
		var (keys, cursor, until) = pending;
		if (DateTime.Now > until)
		{
			_pendingPlacement = null;
			return;
		}
		if (keys.Any(k => Items.Find(k) == null))
		{
			return;
		}
		_pendingPlacement = null;
		MoveTo(keys, cursor, true);
	}

	/// <summary>
	/// 把图标移到松手的位置：从图标层拖来的保持相对位置整体平移，从分区或别处拖来的从松手处往下依次排开。
	/// 自动排列开着时由资源管理器按位置重新排序。
	/// </summary>
	void MoveTo(List<string> keys, POINT cursor, bool fromFence)
	{
		if (Items.Snapshot is not DesktopSnapshot snapshot)
		{
			return;
		}
		var spacing = snapshot.Spacing;
		POINT? delta = !fromFence && _dragStart is POINT start ? new POINT(cursor.X - start.X, cursor.Y - start.Y) : null;
		// 在原地松手（没拖出拖动阈值）视为没有移动
		if (delta is POINT d && Math.Abs(d.X) < GetSystemMetrics(SM_CXDRAG) && Math.Abs(d.Y) < GetSystemMetrics(SM_CYDRAG))
		{
			return;
		}
		var points = new List<POINT>(keys.Count);
		int stacked = 0;
		foreach (var key in keys)
		{
			POINT cell;
			if (delta is POINT offset && _placement.TryGetValue(key, out var origin))
			{
				cell = new POINT(origin.X + offset.X, origin.Y + offset.Y);
			}
			else
			{
				cell = new POINT(cursor.X - spacing.X / 2, cursor.Y - spacing.Y / 4 + stacked * spacing.Y);
				stacked++;
			}
			points.Add(ToPosition(snapshot, cell));
		}
		if (snapshot.AutoArrange)
		{
			Items.Move(keys, points);
			return;
		}
		// 收进分区的图标在资源管理器里仍占着原来的格子，桌面上看是空位，放过去会被资源管理器挤到相邻的空格（用户反馈「想放到 A，它跳到 C」）。
		// 占着目标格子的分区图标换到被拖图标原来的格子上：它显示在分区里，在资源管理器里的位置看不见。排在前面先摆，先腾出目标格子
		var fenced = _manager.FencedKeys();
		var moving = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
		var vacated = new Queue<POINT>(keys.Select(Items.Find).OfType<DesktopEntry>().Select(e => e.Position));
		var swapKeys = new List<string>();
		var swapPoints = new List<POINT>();
		foreach (var target in points)
		{
			var occupant = snapshot.Items.FirstOrDefault(e => fenced.Contains(e.Key) && !moving.Contains(e.Key) && !swapKeys.Contains(e.Key)
					&& Math.Abs(e.Position.X - target.X) < spacing.X / 2 && Math.Abs(e.Position.Y - target.Y) < spacing.Y / 2);
			if (occupant != null && vacated.Count > 0)
			{
				swapKeys.Add(occupant.Key);
				swapPoints.Add(vacated.Dequeue());
			}
		}
		Items.Move([.. swapKeys, .. keys], [.. swapPoints, .. points]);
	}

	#endregion
}
