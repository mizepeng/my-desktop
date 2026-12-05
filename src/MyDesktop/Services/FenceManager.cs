using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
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
/// 管理全部分区窗口与全局功能：托盘菜单、显示/隐藏、桌面双击、布局保存、Explorer 重启恢复，以及桌面分区的成员归属。
/// </summary>
internal sealed class FenceManager
{
	const double DefaultWidthDip = 340;
	const double DefaultHeightDip = 240;
	// 换算到新显示器组合时分区至少保留的大小
	const double RemapMinWidthDip = 120;
	const double RemapMinHeightDip = 80;

	/// <summary>
	/// 成员对应的文件消失这么久之后才移出分区：改名时旧路径会短暂消失，要等改名通知把成员换成新路径。
	/// </summary>
	static readonly TimeSpan MissingMemberGrace = TimeSpan.FromSeconds(10);

	static readonly HashSet<string> GeneratedFiles = new(StringComparer.OrdinalIgnoreCase) { "desktop.ini", "Thumbs.db" };

	/// <summary>
	/// 建议的最低 .NET 运行时版本，低于它时启动后在通知区提示更新（NotifyIfRuntimeOutdated）。
	/// 要和 installer/MyDesktop.iss 的 RuntimeVersion 同步修改，下载链接也是安装包用的那一个。
	/// </summary>
	static readonly Version MinimumRuntime = new(10, 0, 14);

	const string RuntimeDownloadUrl = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.14/windowsdesktop-runtime-10.0.14-win-x64.exe";

	readonly List<FenceWindow> _windows = [];
	readonly Dispatcher _dispatcher;
	readonly DispatcherTimer _saveTimer;
	readonly DispatcherTimer _watchdogTimer;
	readonly DispatcherTimer _zOrderTimer;
	readonly DispatcherTimer _unliftTimer;
	readonly DispatcherTimer _iconReloadTimer;
	readonly List<RegistryWatcher> _registryWatchers = [];
	ShellChangeWatcher? _shellChanges;
	readonly WinEventProc _foregroundCallback;
	readonly WinEventProc _reorderCallback;
	readonly WinEventProc _privacyForegroundCallback;
	readonly IntPtr _rootWindow = GetDesktopWindow();
	IntPtr _foregroundHook;
	IntPtr _reorderHook;
	// 隐私模式「桌面在前台时露出」：本程序自己的窗口成为前台也要知道，单独一个不跳过本进程的钩子
	IntPtr _privacyForegroundHook;
	bool _desktopActive;
	TrayIcon? _tray;
	// 框选后弹出新建分区菜单时留在原处的选框
	DrawFrameWindow? _bandFrame;
	// 右键框选框住图标时接住右键松开的小窗口
	ClickCatcherWindow? _clickCatcher;
	DesktopMouseWatcher? _mouse;
	SettingsWindow? _settingsWindow;
	SearchWindow? _searchWindow;
	PeekBackdrop? _peekBackdrop;
	// 速览中（分区和图标层临时置顶）；进入速览时的前台窗口，退出时还给它
	bool _peeking;
	IntPtr _peekPreviousForeground;
	DesktopTakeover? _takeover;
	readonly Dictionary<string, DateTime> _missingMembers = new(StringComparer.OrdinalIgnoreCase);
	// 剪贴板里被剪切的文件，显示成半透明
	HashSet<string> _cutPaths = new(StringComparer.OrdinalIgnoreCase);
	// 是否处于隐藏状态（双击切换）；下面两个是按「双击桌面隐藏」的对象实际生效的结果
	bool _hidden;
	bool _iconsHidden;
	bool _fencesHidden;
	bool _shutdown;
	// 启动时是否开着硬件加速：运行中关掉后，显卡驱动已经占用的内存要重启才还
	readonly bool _startedWithHardware;
	// 启动后第一次接管桌面图标之前：分区里的图标先不显示，接管那一刻从资源管理器桌面上的原处飞进分区
	bool _flyInAtStartup;
	// 正在切换标签的标签组（见 ActivateTabAsync）
	readonly HashSet<FenceGroup> _switchingGroups = [];
	// 刚换算到新显示器组合、还要避开别的分区的分区（见 RemapToDisplays、ResolveRemappedOverlaps）
	readonly HashSet<Guid> _remapped = [];

	public FenceManager(AppSettings settings)
	{
		Settings = settings;
		_startedWithHardware = settings.HardwareAcceleration;
		ShellIconLoader.ShowShortcutArrows = settings.ShowShortcutArrows;
		ShellIconLoader.ThumbnailExtensions = OrganizeRule.ParseExtensions(settings.ThumbnailExtensions);
		ConfigureOverlays();
		_dispatcher = Dispatcher.CurrentDispatcher;
		_saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
		_saveTimer.Tick += (_, _) => SaveNow();
		_watchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
		_watchdogTimer.Tick += (_, _) => Watchdog();
		_zOrderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
		_zOrderTimer.Tick += (_, _) =>
		{
			_zOrderTimer.Stop();
			KeepFencesAboveDesktop();
		};
		// 桌面被激活后多久撤销分区的临时置顶：资源管理器提起桌面通常在几十毫秒内完成，留足余量
		_unliftTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
		_unliftTimer.Tick += (_, _) =>
		{
			_unliftTimer.Stop();
			// 速览期间一直置顶，由 EndPeek 撤销
			if (_peeking)
			{
				return;
			}
			DesktopHost.Unlift(_windows.Select(w => w.Handle));
			KeepFencesAboveDesktop();
		};
		_iconReloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
		_iconReloadTimer.Tick += (_, _) =>
		{
			_iconReloadTimer.Stop();
			ReloadIcons();
		};
		// 委托必须由字段持有，防止被 GC 回收
		_foregroundCallback = OnForegroundChanged;
		_reorderCallback = OnZOrderChanged;
		_privacyForegroundCallback = OnPrivacyForegroundChanged;
		Organizer = new DesktopOrganizer(this);
		Updater = new Updater(this);
	}

	public AppSettings Settings { get; }

	public DesktopOrganizer Organizer { get; }

	public Updater Updater { get; }

	/// <summary>
	/// 分区毛玻璃背景用的模糊壁纸。
	/// </summary>
	public WallpaperBlur Wallpaper { get; } = new();

	public IReadOnlyList<FenceWindow> Windows => _windows;

	public bool FencesHidden => _fencesHidden;

	/// <summary>
	/// 桌面上的全部项目（资源管理器桌面视图）；启动前为 null。
	/// </summary>
	public DesktopItems? DesktopItems => _takeover?.Items;

	/// <summary>
	/// 正在重命名分区或桌面上的项目（自动整理会等改完名再处理）。
	/// </summary>
	public bool IsRenaming => _takeover?.IsRenaming == true || _windows.Any(w => w.IsRenaming);

	public bool AllLocked => _windows.Count > 0 && _windows.All(w => w.Model.Locked);

	public void Start(bool firstRun)
	{
		FilePreview.ScheduleInstallCheck();
		_tray = new TrayIcon("MyDesktop 桌面分区", AppCommands.MessageName, AppCommands.StateMessageName)
		{
			StateProvider = () => AppCommands.EncodeState(Settings.DoubleClickTarget, Settings.DoubleClickToHide, Settings.DesktopContextMenu, Settings.PrivacyMode),
		};
		_tray.LeftClick += ShowSettings;
		_tray.RightClick += ShowTrayMenu;
		_tray.CommandReceived += code =>
		{
			if (Enum.IsDefined((AppCommand)code))
			{
				ExecuteCommand((AppCommand)code);
			}
		};
		_tray.TaskbarCreated += OnExplorerRestarted;
		_tray.DisplayChanged += () => _dispatcher.InvokeAsync(() =>
		{
			ApplyDisplayLayout();
			EnsureAllOnScreen();
			_takeover?.OnDisplayChanged();
			Wallpaper.Refresh();
		}, DispatcherPriority.Background);
		_tray.ThemeChanged += SystemTheme.ApplyToMenus;
		_tray.ClipboardChanged += () => _dispatcher.InvokeAsync(UpdateCutState, DispatcherPriority.Background);
		_tray.WallpaperChanged += Wallpaper.Refresh;
		// 查 Win10 桌面背景变黑：解锁、唤醒、显示器和壁纸变化后检测一轮，并定时看桌面窗口布局有没有变
		if (DesktopHost.IsWindows10)
		{
			_tray.SessionResumed += DesktopDiagnostics.Trigger;
			_tray.DisplayChanged += () => DesktopDiagnostics.Trigger("显示器变化");
			_tray.WallpaperChanged += () => DesktopDiagnostics.Trigger("壁纸变化");
			DesktopDiagnostics.Start();
		}
		_tray.HotkeyPressed += OnHotkeyPressed;
		_tray.DataReceived = OnDataReceived;
		ItemOps.Opening += () => EndPeek(false);
		if (!ApplyPeekHotkey())
		{
			_dispatcher.InvokeAsync(() => _tray?.ShowBalloon($"快捷键 {Settings.PeekHotkey} 已被其他程序占用", "速览的快捷键没有生效，可以在 MyDesktop 设置里换一个。"),
					DispatcherPriority.Background);
		}
		if (!ApplyPrivacyHotkey())
		{
			_dispatcher.InvokeAsync(() => _tray?.ShowBalloon($"快捷键 {Settings.PrivacyHotkey} 已被其他程序占用", "隐私模式的快捷键没有生效，可以在 MyDesktop 设置里换一个。"),
					DispatcherPriority.Background);
		}
		StartZOrderCheck();
		Wallpaper.Changed += RefreshAllAppearance;
		// 用毛玻璃的分区打开时才开始读壁纸（见 FenceWindow.UpdateBlur）
		Wallpaper.BlurRadius = Settings.BlurRadius;
		MigrateCategoryRules(firstRun);
		NotifyIfUpgraded(firstRun);
		NotifyIfElevated();
		NotifyIfRuntimeOutdated();
		// Run 项、旧版本直接启动主程序的计划任务换成计划任务跳板，不耽误接管桌面
		_dispatcher.InvokeAsync(() =>
		{
			AutoStart.Migrate();
			// 商店版第一次运行默认开启了开机自启：告诉用户怎么关（改系统设置要让用户知情）；第一次使用的在欢迎语里说（ShowWelcome 排在这之后），这里不重复
			if (AutoStart.StoreEnabledByDefault && !firstRun)
			{
				_tray?.ShowBalloon("已开启开机自动启动", "MyDesktop 会在登录 Windows 时自动启动。不需要的话，右键托盘图标，取消勾选「开机自动启动」。");
			}
		}, DispatcherPriority.Background);

		// 上次异常退出时桌面图标可能停留在隐藏状态，启动时先恢复
		if (!DesktopHost.IconsHiddenBySystem())
		{
			DesktopHost.SetIconsVisible(true);
		}

		ConvertLegacyFences();
		// 程序没运行时接上或拔掉过显示器的，先换成当前显示器组合下的布局
		if (SwitchDisplayLayout())
		{
			SaveSoon();
		}
		// 程序没运行时改过缩放比例的，先按新比例调整分区再打开
		if (AdaptLayoutToDpi())
		{
			SaveSoon();
		}
		if (NormalizeGroups())
		{
			SaveSoon();
		}
		// 打开分区之前就监视前台切换和层级变化：安装程序关闭等让桌面窗口提到最前的变化，要是发生在打开分区的那一会儿，
		// 分区会被压在桌面下面没人纠正，要等看门狗或点一下桌面才露出来
		_foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _foregroundCallback, 0, 0,
				WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
		_reorderHook = SetWinEventHook(EVENT_OBJECT_REORDER, EVENT_OBJECT_REORDER, IntPtr.Zero, _reorderCallback, 0, 0,
				WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
		_privacyForegroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _privacyForegroundCallback, 0, 0,
				WINEVENT_OUTOFCONTEXT);
		// 用密码解锁、上了密码锁的分区却没有密码（配置被手动改过）：没法验证，取消这些分区的密码锁，记进日志
		if (Settings.FenceLockMethod == FenceLockMethod.Password && Settings.FenceLockPassword == null && Settings.Fences.Any(f => f.PasswordLocked))
		{
			Log.Warn("配置里没有分区密码锁的密码，取消了各分区的密码锁");
			foreach (var model in Settings.Fences)
			{
				model.PasswordLocked = false;
			}
		}
		// 分区打开前定好隐私模式的状态，开着时分区一出现就是打码的
		_desktopActive = IsPrivacyDesktop(GetForegroundWindow());
		ApplyPrivacy();
		ApplyStartupHidden();
		// 系统关掉了「显示桌面图标」时桌面上没有图标可以飞；启动时就藏起了图标或分区的、关掉了飞入动画的也不播。
		// 用户看不到桌面时（开机自动登录后锁屏、会话断开、查不到状态）也不播，立即接管：以前在这里等登录界面退出再接管，
		// 开机走 ARSO 时白等约 20 秒。在打开分区窗口之前定下来，不用先藏起待飞的图标再补救
		_flyInAtStartup = Settings.FlightAnimation && !DesktopHost.IconsHiddenBySystem() && !_iconsHidden && !_fencesHidden;
		if (_flyInAtStartup)
		{
			var session = SessionState.Query();
			if (!session.IsActiveAndUnlocked)
			{
				_flyInAtStartup = false;
				Log.Info($"启动分段：用户看不到桌面（会话{session}），不播启动动画，立即接管");
			}
		}
		else
		{
			Log.Info($"启动分段：不播启动动画（{StartupFlightOffReason()}）");
		}
		PruneHighlights();
		// 分区和桌面图标层打开时就按系统文本大小排字
		TextFont.Scale = Settings.FollowTextScale ? TextFont.ReadSystemScale() : 1;
		foreach (var model in Settings.Fences.ToList())
		{
			OpenWindow(model);
		}
		RefreshAllTabs();
		ResolveRemappedOverlaps();
		EnsureAllOnScreen();
		// 同组没显示的标签先让 DWM 准备好亚克力，第一次切过去时不闪（见 AcrylicBackdrop.WarmUpAsync）
		_dispatcher.InvokeAsync(() =>
		{
			if (_fencesHidden)
			{
				return;
			}
			foreach (var window in _windows)
			{
				_ = window.WarmUpBackdropAsync();
			}
		}, DispatcherPriority.ApplicationIdle);
		// 要播启动动画时，接管后先等分区里的图标加载好再藏起资源管理器的图标列表（见 WaitForFenceIconsAsync）
		StartTakeover();
		UpdateCutState();
		ApplyMouseHookSettings();
		Organizer.ApplyWatchSetting();
		WatchElevationSettings();
		WatchTextScale();
		WatchShellChanges();
		DesktopMenu.Apply(Settings.DesktopContextMenu);
		_watchdogTimer.Start();
		// 启动这一阵子别的程序（比如刚装完点「完成」的安装程序）还在关闭、切换前台，稍后再校正一次层级
		_zOrderTimer.Stop();
		_zOrderTimer.Start();
		// 启动一分钟、各种加载和动画都结束后记一次内存，排查占用时对照
		var memoryLog = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
		memoryLog.Tick += (_, _) =>
		{
			memoryLog.Stop();
			LogMemory();
		};
		memoryLog.Start();
		// 启动动画播完、程序空闲下来以后预热弹出窗口，见 WarmUpPopup；动画还在播就等下一次
		var warmUp = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
		warmUp.Tick += (_, _) =>
		{
			if (FlyingIcon.OpenWindows.Count > 0)
			{
				return;
			}
			warmUp.Stop();
			_dispatcher.InvokeAsync(WarmUpPopup, DispatcherPriority.ApplicationIdle);
		};
		warmUp.Start();
		// 用 --data 启动的测试实例不自动检查更新，免得和正式实例重复提示；商店版由商店更新，查 GitHub 的话会被「更新」成免费版
		if (!AppPaths.IsCustomDataDir && !StoreEdition.IsStore)
		{
			Updater.Start();
		}
		Log.Info($"启动完成，共 {_windows.Count} 个分区");

		if (firstRun)
		{
			_dispatcher.InvokeAsync(ShowWelcome, DispatcherPriority.Background);
		}
	}

	/// <summary>
	/// 进程里第一次打开弹出窗口（下拉框、提示、菜单）时，WPF 要初始化辅助功能（UI Automation）、同步辅助功能树，
	/// 界面线程要多忙一两百毫秒，之后就快了：用户反馈启动后第一次打开设置窗口时，第一次展开下拉框会晚零点几秒才打开，
	/// 性能采样显示首次展开约 230 毫秒，大部分在 AutomationPeer.UpdateSubtree 和给辅助功能客户端发通知上。
	/// 所以在屏幕外开合一次透明的弹出窗口，把这笔开销提前付掉（测试程序实测：第一个设置窗口首次展开下拉框 175 → 23 毫秒）。
	/// </summary>
	void WarmUpPopup()
	{
		var popup = new System.Windows.Controls.Primitives.Popup
		{
			Placement = System.Windows.Controls.Primitives.PlacementMode.Absolute,
			HorizontalOffset = -32000,
			VerticalOffset = -32000,
			AllowsTransparency = true,
			Child = new System.Windows.Controls.Border { Width = 1, Height = 1 },
		};
		popup.IsOpen = true;
		_dispatcher.InvokeAsync(() => popup.IsOpen = false, DispatcherPriority.ApplicationIdle);
	}

	void LogMemory()
	{
		using var process = Process.GetCurrentProcess();
		var gc = GC.GetGCMemoryInfo();
		Log.Info($"内存：私有 {process.PrivateMemorySize64 / 1048576} MB，工作集 {process.WorkingSet64 / 1048576} MB，"
				+ $"托管堆 {GC.GetTotalMemory(false) / 1048576} MB（已提交 {gc.TotalCommittedBytes / 1048576} MB），"
				+ $"显卡驱动 {DriverMemoryBytes() / 1048576} MB，"
				+ $"分区窗口 {_windows.Count} 个，硬件加速{(Settings.HardwareAcceleration ? "开" : "关")}");
	}

	/// <summary>
	/// 接管桌面图标：读到资源管理器的桌面视图后隐藏系统图标、由图标层画出散放图标。
	/// </summary>
	void StartTakeover()
	{
		if (_shutdown)
		{
			return;
		}
		_takeover = new DesktopTakeover(this);
		// 要播启动动画时，播完之前散放图标先留在资源管理器排的原处，免得挪进还没飞走的分区图标的格子
		_takeover.KeepExplorerPlaces = _flyInAtStartup;
		// 接管之前就藏起了桌面图标（启动时隐藏，或等桌面显示出来期间双击了桌面），图标层接着藏着
		if (_iconsHidden)
		{
			_takeover.SetLayersHidden(true);
		}
		UpdateCutState();
		ApplyMouseHookSettings();
		if (!_flyInAtStartup)
		{
			return;
		}
		// 迟迟接管不了（读不到资源管理器的桌面视图）时不再等，分区里的图标直接显示
		var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
		timeout.Tick += (_, _) =>
		{
			timeout.Stop();
			if (_flyInAtStartup)
			{
				_flyInAtStartup = false;
				EndStartupFlight();
				Log.Warn("30 秒内没能接管桌面图标，分区里的图标不播启动动画");
				foreach (var window in _windows)
				{
					window.KeepArrivals([]);
				}
			}
		};
		timeout.Start();
	}

	/// <summary>
	/// 启动时不播飞入动画的原因（写进启动分段日志）。
	/// </summary>
	string StartupFlightOffReason()
	{
		if (!Settings.FlightAnimation)
		{
			return "关掉了飞入动画";
		}
		if (DesktopHost.IconsHiddenBySystem())
		{
			return "系统关掉了显示桌面图标";
		}
		return _iconsHidden ? "启动时隐藏桌面图标" : "启动时隐藏分区";
	}

	/// <summary>
	/// 启动后第一次接管、藏起资源管理器的图标列表之前，等分区里的图标图像加载好（最多 3 秒）：分区读到桌面视图才有图标，
	/// 接管时才开始加载，图像还没出来的图标飞不起来、只能直接显示。
	/// 散放图标层里的也要等：列表藏起时它们的图像还没出来，就空着一下只剩名字（用户反馈「此电脑」消失了一下）。
	/// </summary>
	public async Task WaitForFenceIconsAsync()
	{
		var started = DateTime.UtcNow;
		while (_flyInAtStartup && !(FenceIconsLoaded() && _takeover?.IconsLoaded != false) && DateTime.UtcNow - started < TimeSpan.FromSeconds(3))
		{
			await Task.Delay(100);
		}
	}

	bool FenceIconsLoaded() => _windows.Where(w => !w.Model.IsPortal).All(w => w.Items.All(i => i.Icon != null));

	public void Shutdown()
	{
		if (_shutdown)
		{
			return;
		}
		_shutdown = true;
		_watchdogTimer.Stop();
		Updater.Stop();
		Wallpaper.Enabled = false;
		Wallpaper.Changed -= RefreshAllAppearance;
		_zOrderTimer.Stop();
		_unliftTimer.Stop();
		_iconReloadTimer.Stop();
		_registryWatchers.ForEach(w => w.Dispose());
		_shellChanges?.Dispose();
		foreach (var hook in new[] { _foregroundHook, _reorderHook, _privacyForegroundHook })
		{
			if (hook != IntPtr.Zero)
			{
				UnhookWinEvent(hook);
			}
		}
		_foregroundHook = IntPtr.Zero;
		_reorderHook = IntPtr.Zero;
		_privacyForegroundHook = IntPtr.Zero;
		// 先关设置窗口，它关闭时会写回未保存的规则修改
		_settingsWindow?.Close();
		EndPeek(false);
		_peekBackdrop?.Dispose();
		_searchWindow?.Close();
		// 不透明度对话框里没点确定的预览值不保存
		CloseOpacityDialogs();
		SaveNow();
		FilePreview.ConfigureHook(PreviewProvider.None);
		_mouse?.Dispose();
		_bandFrame?.Dispose();
		_clickCatcher?.Dispose();
		Organizer.Dispose();
		// 退出接管时恢复资源管理器的桌面图标
		_takeover?.Dispose();
		if (_iconsHidden && !DesktopHost.IconsHiddenBySystem())
		{
			DesktopHost.SetIconsVisible(true);
		}
		foreach (var window in _windows.ToList())
		{
			window.CloseForReal();
		}
		_tray?.Dispose();
		if (DesktopHost.IsWindows10)
		{
			DesktopDiagnostics.Stop();
		}
	}

	#region 分区增删改

	/// <param name="bounds">指定位置与大小（屏幕物理像素）；为空时自动找空位。</param>
	/// <param name="reveal">处于隐藏状态时是否恢复显示；后台自动整理时不打扰用户的隐藏状态。</param>
	/// <param name="smart">智能分区的筛选条件，这时 portalFolder 是来源文件夹。</param>
	public FenceWindow CreateFence(string? title = null, string? portalFolder = null, FenceWindow? near = null, bool editTitle = false, bool reveal = true,
			RECT? bounds = null, SmartFilter? smart = null)
	{
		// 新建的分区要让用户看到，分区正被隐藏时退出隐藏状态
		if (reveal && _fencesHidden)
		{
			ToggleHidden();
		}
		title ??= UniqueTitle("新建分区");
		var model = new FenceSettings
		{
			Title = title,
			IsPortal = portalFolder != null,
			FolderPath = portalFolder ?? string.Empty,
			Smart = portalFolder != null ? smart : null,
		};
		var rect = bounds ?? FindFreeSlot(near?.GetBounds());
		// 框选新建或在鼠标处新建时压住了别的分区，挪到最近的空位
		if (bounds != null && FindFreeSpot(null, rect) is RECT spot)
		{
			rect = spot;
		}
		model.LayoutDpi = GetDpiForRect(rect);
		model.X = rect.Left;
		model.Y = rect.Top;
		model.Width = rect.Width;
		model.Height = rect.Height;
		Settings.Fences.Add(model);
		var window = OpenWindow(model);
		SaveSoon();
		_takeover?.RelayoutSoon();
		if (editTitle)
		{
			window.BeginTitleEdit();
		}
		return window;
	}

	public void CreatePortalFence(FenceWindow? near = null, RECT? bounds = null)
	{
		var folder = PickFolder("选择要映射到分区的文件夹", null);
		if (folder == null || !CheckPortalFolder("新建映射分区", folder))
		{
			return;
		}
		if (IsFolderUsed(folder, null))
		{
			MessageDialog.Show("新建映射分区", "这个文件夹已经有对应的分区了。", "确定");
			return;
		}
		var name = Path.GetFileName(PathUtil.Normalize(folder));
		CreateFence(UniqueTitle(string.IsNullOrEmpty(name) ? folder : name), folder, near, bounds: bounds);
	}

	/// <summary>
	/// 新建分区菜单里「新建智能分区」的子菜单：各个模板直接创建，「自定义…」弹出对话框填条件。
	/// </summary>
	public List<ExtraMenuItem> SmartFenceMenuItems(FenceWindow? near, RECT? bounds)
	{
		var items = SmartTemplates.All.Select(t => new ExtraMenuItem(t.Title, () => CreateSmartFence(t, near, bounds))).ToList();
		items.Add(ExtraMenuItem.Separator);
		items.Add(new ExtraMenuItem("自定义条件…", () => CreateSmartFence(null, near, bounds)));
		return items;
	}

	/// <summary>
	/// 新建智能分区：按模板直接创建；template 为空时弹出对话框，默认来源是「下载」、最近 7 天。
	/// </summary>
	/// <param name="sourceFolder">对话框里预先填好的来源文件夹（「发送到」、文件夹右键菜单），名称默认用文件夹名；为空时用「下载」。</param>
	public void CreateSmartFence(SmartTemplate? template, FenceWindow? near = null, RECT? bounds = null, string? sourceFolder = null)
	{
		string title;
		string folder;
		SmartFilter filter;
		try
		{
			if (template != null)
			{
				(title, folder, filter) = (UniqueTitle(template.Title), template.Folder(), template.Filter());
			}
			else if (SmartFenceDialog.Show(UniqueTitle(sourceFolder != null ? FolderTitle(sourceFolder) : "智能分区"), sourceFolder ?? SmartTemplates.Downloads,
					new SmartFilter { ModifiedWithinDays = 7 }, true) is { } result)
			{
				(title, folder, filter) = (result.Title, result.Folder, result.Filter);
			}
			else
			{
				return;
			}
		}
		catch (Exception ex)
		{
			Log.Warn("新建智能分区时取来源文件夹失败", ex);
			MessageDialog.Show("新建智能分区", $"取不到来源文件夹：{ex.Message}", "确定");
			return;
		}
		if (!Directory.Exists(folder))
		{
			MessageDialog.Show("新建智能分区", $"来源文件夹不存在：{folder}", "确定");
			return;
		}
		var window = CreateFence(title, folder, near, bounds: bounds, smart: filter);
		Log.Info($"新建智能分区「{title}」：{folder}，{filter.Describe()}");
		BringToFront(window);
	}

	/// <summary>
	/// 用文件夹名作分区名；盘符根目录这类没有名字的用完整路径。
	/// </summary>
	static string FolderTitle(string folder)
	{
		var name = Path.GetFileName(PathUtil.Normalize(folder));
		return string.IsNullOrEmpty(name) ? folder : name;
	}

	/// <summary>
	/// 智能分区菜单「修改筛选条件…」：改名称、来源文件夹和条件，确定后立即按新条件刷新。
	/// </summary>
	public void EditSmartFence(FenceWindow window)
	{
		var model = window.Model;
		if (model.Smart is not SmartFilter filter)
		{
			return;
		}
		if (SmartFenceDialog.Show(model.Title, model.FolderPath, filter.Clone(), false) is not { } result)
		{
			return;
		}
		model.Title = result.Title;
		model.FolderPath = result.Folder;
		model.Smart = result.Filter;
		window.UpdateTitle();
		window.OnFolderChanged();
		RefreshAllTabs();
		SaveSoon();
		Log.Info($"修改智能分区「{model.Title}」：{model.FolderPath}，{result.Filter.Describe()}");
	}

	/// <summary>
	/// 其他进程（「发送到」、文件夹右键菜单）交来文件夹，要映射成分区或新建智能分区：在窗口过程里只确认收下，稍后再处理，发送方不用等弹窗。
	/// </summary>
	bool OnDataReceived(int id, string text)
	{
		if (id is not (AppCommands.MapFolderData or AppCommands.SmartFolderData) || AppCommands.ParseFolders(text, AppPaths.DataDir) is not List<string> folders)
		{
			return false;
		}
		if (id == AppCommands.SmartFolderData)
		{
			Log.Info($"收到要新建智能分区的文件夹：{string.Join("、", folders)}");
			_dispatcher.InvokeAsync(() => CreateSmartFencesFor(folders), DispatcherPriority.Background);
		}
		else
		{
			Log.Info($"收到要映射的文件夹：{string.Join("、", folders)}");
			_dispatcher.InvokeAsync(() => _ = MapFoldersAsync(folders), DispatcherPriority.Background);
		}
		return true;
	}

	/// <summary>
	/// 「发送到」、文件夹右键菜单交来的文件夹：逐个弹出智能分区的条件对话框，来源文件夹填好这个文件夹、名称用文件夹名；不是文件夹的一起提示。
	/// </summary>
	public void CreateSmartFencesFor(IReadOnlyList<string> folders)
	{
		var notFolders = folders.Where(f => !Directory.Exists(f)).ToList();
		foreach (var folder in folders.Where(Directory.Exists))
		{
			CreateSmartFence(null, sourceFolder: folder);
		}
		if (notFolders.Count > 0)
		{
			MessageDialog.Show("新建智能分区", $"只能用文件夹新建智能分区，下面这些不是文件夹：\n\n{string.Join("\n", notFolders)}", "确定");
		}
	}

	/// <summary>
	/// 把文件夹各建成一个映射分区，放在屏幕上的空位，名字用文件夹名；已经映射过的不重复建，定位到那个分区并提示。
	/// </summary>
	public async Task MapFoldersAsync(IReadOnlyList<string> folders)
	{
		const string title = "映射到桌面分区";
		var notFolders = new List<string>();
		foreach (var folder in folders)
		{
			if (!Directory.Exists(folder))
			{
				notFolders.Add(folder);
				continue;
			}
			if (!CheckPortalFolder(title, folder))
			{
				continue;
			}
			var existing = Settings.Fences.FirstOrDefault(f => f.IsPortal && f.Smart == null && PathUtil.AreEqual(f.FolderPath, folder));
			if (existing != null && WindowOf(existing.Id) is FenceWindow window)
			{
				await LocateFenceAsync(window);
				MessageDialog.Show(title, $"「{folder}」已经映射成分区「{existing.Title}」了。", "确定");
				continue;
			}
			var name = Path.GetFileName(PathUtil.Normalize(folder));
			var created = CreateFence(UniqueTitle(string.IsNullOrEmpty(name) ? folder : name), folder);
			BringToFront(created);
			Log.Info($"映射文件夹 {folder} → 分区「{created.Model.Title}」");
		}
		if (notFolders.Count > 0)
		{
			MessageDialog.Show(title, $"只能把文件夹映射成分区，下面这些不是文件夹：\n\n{string.Join("\n", notFolders)}", "确定");
		}
	}

	/// <summary>
	/// 让用户看到这个分区：分区被隐藏时恢复显示，在标签组里没显示的切过去，再提到其他分区之上。
	/// </summary>
	async Task LocateFenceAsync(FenceWindow window)
	{
		if (_fencesHidden)
		{
			ToggleHidden();
		}
		await ActivateTabAsync(window, false);
		BringToFront(window);
	}

	public void ChangePortalFolder(FenceWindow window)
	{
		var folder = PickFolder("选择要映射的文件夹", window.Model.FolderPath);
		if (folder == null || PathUtil.AreEqual(folder, window.Model.FolderPath) || !CheckPortalFolder("更换映射文件夹", folder))
		{
			return;
		}
		if (IsFolderUsed(folder, window.Model))
		{
			MessageDialog.Show("更换映射文件夹", "这个文件夹已经有对应的分区了。", "确定");
			return;
		}
		window.Model.FolderPath = folder;
		window.OnFolderChanged();
		SaveSoon();
	}

	public void RenameFence(FenceWindow window, string title)
	{
		window.Model.Title = title;
		window.UpdateTitle();
		if (GroupOf(window.Model) is FenceGroup group)
		{
			RefreshTabs(group);
		}
		SaveSoon();
	}

	public void DeleteFence(FenceWindow window)
	{
		var model = window.Model;
		var message = model.IsPortal
				? $"确定删除映射分区「{model.Title}」吗？\n\n只删除分区本身，被映射的文件夹及其中的文件不受影响。"
				: $"确定删除分区「{model.Title}」吗？\n\n分区中的图标会回到桌面上，文件不受影响。";
		if (MessageDialog.Show("删除分区", message, "删除", "取消") != 0)
		{
			return;
		}
		if (!SettingsBackup.CreateBefore(Settings, BackupReason.DeleteFence, "删除分区", false))
		{
			return;
		}
		// 桌面分区里的图标飞回桌面：起点要在关闭分区之前取
		var homing = Settings.FlightAnimation && !model.IsPortal && window.IsVisible && _takeover?.LayersVisible == true ? LiftIcons(window) : [];
		LeaveGroup(window);
		_windows.Remove(window);
		Settings.Fences.Remove(model);
		foreach (var rule in Settings.Rules.Where(r => r.FenceId == model.Id))
		{
			rule.FenceId = null;
		}
		// 直接关掉活动的分区，系统会把前台交给 Z 序里的下一个窗口，可能是别的程序不可见的窗口；
		// 它以管理员身份运行时（如 PixPin），本程序注入的输入会被系统丢弃，桌面右键重放失效。先把前台交给桌面，和点一下桌面一样
		if (window.IsActive)
		{
			SetForegroundWindow(DesktopHost.FindDesktopWindow());
		}
		window.CloseForReal();
		SaveSoon();
		if (homing.Count > 0)
		{
			_ = FlyHomeAsync(homing);
		}
		else
		{
			_takeover?.RelayoutSoon();
		}
	}

	/// <summary>
	/// 删除分区动画里飞回桌面的一个图标；From 为空表示在分区里看不到它（要滚动才看得到、分区卷起了），从分区中央淡入起飞。
	/// </summary>
	sealed record HomingIcon(string Key, FlyingIcon Icon, RECT? From, RECT Fence);

	/// <summary>
	/// 分区关闭之前，在分区里每个图标的位置放上飞行的图标接替它；这些图标回到桌面上后，落地前先不显示。
	/// </summary>
	List<HomingIcon> LiftIcons(FenceWindow window)
	{
		var fence = window.GetBounds();
		var insertAfter = FlightInsertAfter();
		var icons = new List<HomingIcon>();
		foreach (var item in window.Items)
		{
			if (item.Icon is not { } image)
			{
				continue;
			}
			var from = window.GetIconRect(item.FullPath);
			var flying = new FlyingIcon(image, insertAfter, Privacy.Current.IconsBetween(Privacy.AreaOf(window.Model), PrivacyArea.DesktopIcons));
			// 看不到的图标先藏在分区中央，起飞时淡入
			flying.Place(from ?? FlyingIcon.CenteredIn(fence, 1, 1), from == null ? 0 : 1);
			flying.Show();
			icons.Add(new HomingIcon(item.FullPath, flying, from, fence));
		}
		_takeover?.ExpectArrivals(icons.Select(i => i.Key));
		return icons;
	}

	/// <summary>
	/// 删除分区动画：分区关掉后图标停在原处，再依次飞回桌面上的格子，落地后在桌面上显示。
	/// </summary>
	async Task FlyHomeAsync(List<HomingIcon> icons)
	{
		// 重排出错也要接着让每个图标落地（不飞），否则它们会一直藏着
		try
		{
			_takeover?.RelayoutNow();
			// 等图标层排好版，才知道每个图标落在哪一格
			await Dispatcher.Yield(DispatcherPriority.Loaded);
		}
		catch (Exception ex)
		{
			Log.Warn("删除分区后重排桌面图标出错", ex);
		}
		var flights = icons.Select((icon, i) => FlyHomeAsync(icon, FlyingIcon.Stagger * i)).ToList();
		try
		{
			await Task.WhenAll(flights);
		}
		catch (Exception ex)
		{
			// 只是动画出错，分区已经删除，每个图标结束时都已显示出来
			Log.Warn("删除分区的动画出错", ex);
		}
		RevealHighlights();
	}

	async Task FlyHomeAsync(HomingIcon icon, TimeSpan delay)
	{
		try
		{
			await Task.Delay(delay);
			// 落点按此刻的排布取；桌面上没有它（文件刚被删掉）或图标层没显示时不飞
			if (_takeover?.GetIconRect(icon.Key) is RECT target)
			{
				var from = icon.From ?? FlyingIcon.CenteredIn(icon.Fence, target.Width, target.Height);
				await icon.Icon.FlyAsync(from, target, fadeIn: icon.From == null, fadeOut: false);
			}
		}
		finally
		{
			icon.Icon.Close();
			_takeover?.CompleteArrival(icon.Key);
		}
	}

	/// <summary>
	/// 窗口被意外销毁（例如 Explorer 崩溃牵连）时重新创建。
	/// </summary>
	public void OnWindowLost(FenceWindow window)
	{
		if (_shutdown || !_windows.Remove(window))
		{
			return;
		}
		Log.Warn($"分区窗口意外关闭，正在重建：{window.Model.Title}");
		_dispatcher.InvokeAsync(() =>
		{
			OpenWindow(window.Model);
			RefreshAllTabs();
		}, DispatcherPriority.Background);
	}

	/// <summary>
	/// 整理规则对应的分区：优先按记录的分区 Id，其次按同名桌面分区，都没有就新建。
	/// </summary>
	public FenceWindow GetOrCreateRuleFence(OrganizeRule rule, bool reveal)
	{
		var window = (rule.FenceId is Guid id ? _windows.FirstOrDefault(w => w.Model.Id == id && !w.Model.IsPortal) : null)
				?? _windows.FirstOrDefault(w => !w.Model.IsPortal && w.Model.Title == rule.Name)
				?? CreateFence(UniqueTitle(rule.Name), reveal: reveal);
		rule.FenceId = window.Model.Id;
		SaveSoon();
		return window;
	}

	/// <summary>
	/// 图标右键菜单「以后把这类文件都放到这里…」：按这些图标的类型在这个分区建整理规则，排在规则列表最前面。
	/// 快捷方式能读到目标的按目标程序（.lnk 取 exe 文件名，steam:// 这类非网页的网址取协议），其余文件按扩展名，文件夹按「文件夹」。
	/// 只影响以后的整理（一键整理、自动整理新文件），已在桌面上的图标不动。
	/// </summary>
	public void AddRuleFromItems(FenceWindow window, IReadOnlyList<string> paths)
	{
		var extensions = new List<string>();
		var targets = new List<string>();
		bool folders = false;
		foreach (var path in paths)
		{
			if (Directory.Exists(path))
			{
				folders = true;
				continue;
			}
			if (TargetPatternOf(path) is string target)
			{
				targets.Add(target);
				continue;
			}
			var extension = Path.GetExtension(path);
			if (extension.Length > 0)
			{
				extensions.Add(extension.ToLowerInvariant());
			}
		}
		extensions = extensions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		targets = targets.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		var title = window.Model.Title;
		var rules = new List<OrganizeRule>();
		var lines = new List<string>();
		if (extensions.Count > 0 || folders)
		{
			rules.Add(new OrganizeRule { Name = title, Extensions = string.Join("; ", extensions), MatchFolders = folders, FenceId = window.Model.Id });
			if (extensions.Count > 0)
			{
				lines.Add($"    · 扩展名为 {string.Join("、", extensions)} 的文件");
			}
			if (folders)
			{
				lines.Add("    · 所有文件夹");
			}
		}
		if (targets.Count > 0)
		{
			rules.Add(new OrganizeRule { Name = title, TargetPatterns = string.Join("; ", targets), FenceId = window.Model.Id });
			lines.Add($"    · 指向 {string.Join("、", targets)} 的快捷方式");
		}
		if (rules.Count == 0)
		{
			MessageDialog.Show("添加整理规则", "这些图标既没有扩展名也不是能读出目标的快捷方式，没法按类型建规则。", "确定");
			return;
		}
		var message = $"以后整理桌面时，下面这些项目归入「{title}」分区：\n\n{string.Join("\n", lines)}\n\n"
				+ "新规则排在整理规则的最前面，可以在设置的「整理规则」里修改。已经在桌面上的图标不受影响，下次一键整理或自动整理新文件时才按它归入。";
		if (MessageDialog.Show("添加整理规则", message, "添加规则", "取消") != 0)
		{
			return;
		}
		Settings.Rules.InsertRange(0, rules);
		SaveSoon();
		_settingsWindow?.ReloadRules();
		Log.Info($"从图标右键菜单添加整理规则：分区「{title}」，扩展名 {string.Join(" ", extensions)}，文件夹 {folders}，目标 {string.Join(" ", targets)}");
	}

	/// <summary>
	/// 快捷方式按目标建规则时的条件：.lnk 取目标的文件名，非网页的网址（如 steam://rungameid/1）取「协议://*」；
	/// 不是快捷方式、读不出目标或是普通网页链接时为 null，改按扩展名。
	/// </summary>
	static string? TargetPatternOf(string path)
	{
		var target = ShortcutTargets.Resolve(path);
		if (string.IsNullOrEmpty(target))
		{
			return null;
		}
		if (Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
		{
			var name = Path.GetFileName(target.TrimEnd('\\', '/'));
			return name.Length > 0 ? name : null;
		}
		if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is not ("http" or "https" or "file"))
		{
			return uri.Scheme + "://*";
		}
		return null;
	}

	#endregion

	#region 标签页

	FenceGroup? GroupOf(FenceSettings model) => Settings.Groups.FirstOrDefault(g => g.Members.Contains(model.Id));

	FenceWindow? WindowOf(Guid id) => _windows.FirstOrDefault(w => w.Model.Id == id);

	/// <summary>
	/// 分区所在标签组的全部分区窗口，按标签顺序；不在组里时只有它自己。
	/// </summary>
	public List<FenceWindow> TabsOf(FenceWindow window)
	{
		return GroupOf(window.Model) is FenceGroup group ? group.Members.Select(WindowOf).OfType<FenceWindow>().ToList() : [window];
	}

	/// <summary>
	/// 是不是标签组里当前没显示的标签：窗口照常加载内容，只是不显示。
	/// </summary>
	public bool IsHiddenTab(FenceWindow window) => GroupOf(window.Model) is FenceGroup group && group.Active != window.Model.Id;

	void RefreshTabs(FenceGroup group)
	{
		foreach (var id in group.Members)
		{
			WindowOf(id)?.UpdateTabs();
		}
	}

	public void RefreshAllTabs()
	{
		foreach (var group in Settings.Groups)
		{
			RefreshTabs(group);
		}
	}

	/// <summary>
	/// 位置、大小、缩放和显示器布局记忆、卷起和锁定：标签组内各分区保持一致的那部分设置。
	/// </summary>
	static void CopyFrame(FenceSettings from, FenceSettings to)
	{
		(to.X, to.Y, to.Width, to.Height, to.LayoutDpi) = (from.X, from.Y, from.Width, from.Height, from.LayoutDpi);
		(to.RolledUp, to.RollDirection, to.RollEdge, to.Locked) = (from.RolledUp, from.RollDirection, from.RollEdge, from.Locked);
		to.AutoHide = from.AutoHide;
		to.ShowTitleBar = from.ShowTitleBar;
		to.BoundsByDpi = new Dictionary<int, FenceBounds>(from.BoundsByDpi);
		to.LayoutByDisplay = new Dictionary<string, FenceLayout>(from.LayoutByDisplay);
	}

	/// <summary>
	/// 标签组里显示着的分区移动、调整大小、卷起或锁定后，同组的其他分区跟着一致（它们不显示，切过去时就在原处）。
	/// </summary>
	public void SyncGroup(FenceWindow source)
	{
		foreach (var window in TabsOf(source).Where(w => w != source))
		{
			CopyFrame(source.Model, window.Model);
			window.ApplyBounds();
			window.ApplyLockState();
		}
	}

	/// <summary>
	/// 启动时整理标签组：去掉已不存在或重复归组的分区，不足两个的组解散，组内各分区的框架设置按当前标签统一。
	/// </summary>
	/// <returns>配置被改动时返回 true。</returns>
	bool NormalizeGroups()
	{
		bool changed = false;
		var fences = Settings.Fences.ToDictionary(f => f.Id);
		var grouped = new HashSet<Guid>();
		foreach (var group in Settings.Groups.ToList())
		{
			var members = new List<Guid>();
			foreach (var id in group.Members)
			{
				if (fences.ContainsKey(id) && grouped.Add(id))
				{
					members.Add(id);
				}
			}
			changed |= members.Count != group.Members.Count;
			group.Members = members;
			if (members.Count < 2)
			{
				Settings.Groups.Remove(group);
				changed = true;
				continue;
			}
			if (!members.Contains(group.Active))
			{
				group.Active = members[0];
				changed = true;
			}
			foreach (var id in members.Where(id => id != group.Active))
			{
				CopyFrame(fences[group.Active], fences[id]);
			}
		}
		return changed;
	}

	/// <summary>
	/// 拖动分区时鼠标所在的、可以合并进去的分区标题栏：别的、显示着的、没锁定的分区，同组的不算。
	/// </summary>
	public FenceWindow? MergeTargetAt(FenceWindow dragged, POINT cursor)
	{
		var group = GroupOf(dragged.Model);
		return _windows.FirstOrDefault(w => w != dragged && w.IsVisible && !w.Model.Locked
				&& (group == null || !group.Members.Contains(w.Model.Id))
				&& w.TitleBarRect().Contains(cursor));
	}

	/// <summary>
	/// 把拖过来的分区（连同它所在的整组标签）合并进目标分区的标签组，排在最后并切到拖过来的那个：
	/// 它们套上目标的位置、大小、卷起和锁定，被拖的窗口滑进目标的位置，目标随后隐藏。
	/// </summary>
	public async Task MergeAsync(FenceWindow dragged, FenceWindow target)
	{
		var incoming = TabsOf(dragged);
		if (GroupOf(dragged.Model) is FenceGroup old)
		{
			Settings.Groups.Remove(old);
		}
		if (GroupOf(target.Model) is not FenceGroup group)
		{
			group = new FenceGroup { Members = [target.Model.Id] };
			Settings.Groups.Add(group);
		}
		group.Members.AddRange(incoming.Select(w => w.Model.Id));
		group.Active = dragged.Model.Id;
		foreach (var window in incoming)
		{
			CopyFrame(target.Model, window.Model);
			if (window != dragged)
			{
				window.ApplyBounds();
			}
		}
		Log.Info($"分区「{dragged.Model.Title}」合并到「{target.Model.Title}」的标签组");
		SaveSoon();
		await dragged.SlideTo(target.GetBounds());
		dragged.ApplyBounds();
		dragged.ApplyLockState();
		target.ClearSelection();
		target.Hide();
		RefreshTabs(group);
		BringToFront(dragged);
		_takeover?.RelayoutSoon();
	}

	/// <summary>
	/// 切换到组里的另一个标签：新标签先藏着在当前标签的正下方显示、画好，再在同一次屏幕刷新里换手，切换时不闪。
	/// </summary>
	/// <param name="activate">让新标签成为活动窗口；原来的标签是活动窗口时总会这样，免得隐藏它后前台落到别的程序上。</param>
	public async Task ActivateTabAsync(FenceWindow target, bool activate)
	{
		if (GroupOf(target.Model) is not FenceGroup group || group.Active == target.Model.Id)
		{
			return;
		}
		var current = WindowOf(group.Active);
		group.Active = target.Model.Id;
		// 不刷新标签条：各分区的标签条都把自己那个标签标为当前，换了当前标签也不用变；
		// 重建标签条时鼠标停着的标签会丢掉悬停底色，切换前闪一下（实测）
		SaveSoon();
		// 分区整体隐藏着时只换记录，重新显示时显示新标签；正在切换时由那一次接着换到最后选的标签
		if (current == null || _fencesHidden || !_switchingGroups.Add(group))
		{
			return;
		}
		try
		{
			await SwitchTabAsync(current, target, activate);
			// 切换要等几帧，期间又选了别的标签（比如在标签上快速滚动滚轮）：接着换过去
			while (!_fencesHidden && WindowOf(group.Active) is { } latest && latest != target)
			{
				current = target;
				target = latest;
				await SwitchTabAsync(current, target, activate);
			}
		}
		catch (Exception ex)
		{
			// 调用方大多不等这个任务，出错时记下来：记录的当前标签已经换了、画面没换，之后再切到它会被当成已是当前标签
			Log.Error($"切换到标签「{target.Model.Title}」出错", ex);
			throw;
		}
		finally
		{
			_switchingGroups.Remove(group);
		}
	}

	async Task SwitchTabAsync(FenceWindow current, FenceWindow target, bool activate)
	{
		DesktopHost.TraceZOrder("切换标签 {0} → {1}", current.Handle, target.Handle);
		CopyFrame(current.Model, target.Model);
		// 框选中的标签组换了显示的标签（比如鼠标去拖它时在别的标签上停了一下，自动切过去）：选中跟到新标签上，
		// 否则新标签没有蓝框、拖动时也不跟着一起移动，看上去就是没框中
		if (_selectedFences.Remove(current))
		{
			current.SetFenceSelected(false);
			_selectedFences.Add(target);
			target.SetFenceSelected(true);
		}
		await target.ShowInPlaceOf(current);
		target.TakeOverFrom(current);
		if (activate || current.IsActive)
		{
			target.Activate();
		}
		// 不显示的标签不留选择，免得删除、剪切等操作带上看不见的图标
		current.ClearSelection();
		current.Hide();
		current.SetCloaked(false);
		BringToFront(target);
	}

	/// <summary>
	/// 调整标签顺序：把分区的标签移到第 index 个。
	/// </summary>
	public void MoveTab(FenceWindow window, int index)
	{
		if (GroupOf(window.Model) is not FenceGroup group)
		{
			return;
		}
		int from = group.Members.IndexOf(window.Model.Id);
		index = Math.Clamp(index, 0, group.Members.Count - 1);
		if (from == index)
		{
			return;
		}
		group.Members.RemoveAt(from);
		group.Members.Insert(index, window.Model.Id);
		RefreshTabs(group);
		SaveSoon();
	}

	/// <summary>
	/// 把一个标签拆出来成为独立的分区：拖出去时放在松手处（标题栏中间对着鼠标），用菜单拆时放在组的右边，都避开别的分区。
	/// </summary>
	public void DetachTab(FenceWindow window, POINT? cursor)
	{
		if (GroupOf(window.Model) is null)
		{
			return;
		}
		LeaveGroup(window);
		var model = window.Model;
		if (cursor is POINT point)
		{
			var bounds = window.DetachedBoundsAt(point);
			(model.X, model.Y) = (bounds.Left, bounds.Top);
		}
		else
		{
			var (work, scale) = GetMonitorWorkArea(MonitorFromPoint(new POINT(model.X + model.Width / 2, model.Y), MONITOR_DEFAULTTONEAREST));
			model.X = Math.Clamp(model.X + model.Width + (int)Math.Round(Settings.SnapGap * scale), work.Left, Math.Max(work.Left, work.Right - model.Width));
		}
		var layout = window.GetLayoutBounds();
		if (FindFreeSpot(window, layout) is RECT spot)
		{
			model.X += spot.Left - layout.Left;
			model.Y += spot.Top - layout.Top;
		}
		model.LayoutDpi = GetDpiForRect(window.GetLayoutBounds());
		window.ApplyBounds();
		window.UpdateTabs();
		if (!_fencesHidden && !window.IsVisible)
		{
			window.Show();
		}
		BringToFront(window);
		Log.Info($"分区「{model.Title}」拆出标签组");
		SaveSoon();
		_takeover?.RelayoutSoon();
	}

	/// <summary>
	/// 分区离开所在的标签组（拆出或删除）：它正显示着时先在原处显示相邻的标签；组里只剩一个分区时解散，剩下的那个照常单独显示。
	/// </summary>
	void LeaveGroup(FenceWindow window)
	{
		if (GroupOf(window.Model) is not FenceGroup group)
		{
			return;
		}
		int index = group.Members.IndexOf(window.Model.Id);
		group.Members.RemoveAt(index);
		if (group.Active == window.Model.Id)
		{
			group.Active = group.Members[Math.Min(index, group.Members.Count - 1)];
			if (WindowOf(group.Active) is FenceWindow next && !_fencesHidden)
			{
				CopyFrame(window.Model, next.Model);
				next.CopyExpandStateFrom(window);
				next.ApplyBounds();
				next.Show();
				BringToFront(next);
			}
		}
		if (group.Members.Count < 2)
		{
			Settings.Groups.Remove(group);
		}
		RefreshTabs(group);
		SaveSoon();
	}

	#endregion

	#region 桌面分区成员

	/// <summary>
	/// 这些桌面图标此刻在桌面上的位置（物理像素）与图像，一键整理动画的起点；没接管桌面图标或图标层没显示时为空。
	/// </summary>
	public Dictionary<string, (RECT Rect, ImageSource Icon)> CaptureDesktopIcons(IEnumerable<string> keys)
	{
		return _takeover?.CaptureIcons(keys) ?? new Dictionary<string, (RECT Rect, ImageSource Icon)>(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 一键整理动画里图标起飞，桌面原处不再显示。
	/// </summary>
	public void TakeOff(string key) => _takeover?.TakeOff(key);

	/// <summary>
	/// 启动动画里要从资源管理器原处挪到自动排列格子的散放图标，见 DesktopTakeover.IconsAtExplorerPlaces。
	/// </summary>
	public Dictionary<string, (RECT Rect, ImageSource Icon)> IconsAtExplorerPlaces()
	{
		return _takeover?.IconsAtExplorerPlaces() ?? new Dictionary<string, (RECT Rect, ImageSource Icon)>(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 散放图标按自动排列重排，返回换了格子的图标挪动的距离，见 DesktopTakeover.ReleaseExplorerPlaces。
	/// </summary>
	public Dictionary<string, POINT> ReleaseExplorerPlaces(IReadOnlyCollection<string> keys)
	{
		return _takeover?.ReleaseExplorerPlaces(keys) ?? new Dictionary<string, POINT>(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 飞到桌面上的图标落地，在图标层里显示出来。
	/// </summary>
	public void CompleteDesktopArrival(string key) => _takeover?.CompleteArrival(key);

	/// <summary>
	/// 这些图标在资源管理器图标列表里的位置（物理像素），启动动画的起点；没接管桌面图标时为空。
	/// </summary>
	public Dictionary<string, RECT> ExplorerIconRects(IEnumerable<string> keys)
	{
		return _takeover?.ExplorerIconRects(keys) ?? new Dictionary<string, RECT>(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 接管了桌面图标、正要藏起资源管理器的图标列表：启动后的第一次接管，让分区里的图标从列表里的原处飞进分区。
	/// </summary>
	public void OnDesktopTakenOver()
	{
		StartupTimeline.TakenOver();
		if (!_flyInAtStartup)
		{
			return;
		}
		_flyInAtStartup = false;
		_ = Organizer.FlyInAtStartupAsync();
	}

	/// <summary>
	/// 启动动画播完（或不播了）：散放图标不再留在资源管理器排的原处，按自动排列重排。
	/// </summary>
	public void EndStartupFlight()
	{
		if (_takeover != null)
		{
			_takeover.KeepExplorerPlaces = false;
		}
	}

	/// <summary>
	/// 所有桌面分区的成员，不在其中的桌面项目由散放图标层显示。
	/// </summary>
	public HashSet<string> FencedKeys()
	{
		var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var model in Settings.Fences.Where(f => !f.IsPortal))
		{
			keys.UnionWith(model.Members);
		}
		return keys;
	}

	/// <summary>
	/// 把桌面项目归入某个桌面分区（同一项目只属于一个分区）；target 为 null 时移出分区、回到桌面上。只改记录，不动文件。
	/// </summary>
	public void AssignToFence(FenceWindow? target, IEnumerable<string> keys)
	{
		var list = keys.ToList();
		if (list.Count == 0)
		{
			return;
		}
		var set = list.ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var window in _windows.Where(w => !w.Model.IsPortal && w != target))
		{
			int removed = window.Model.Members.RemoveAll(set.Contains);
			window.Model.CustomOrder.RemoveAll(set.Contains);
			window.Model.FreeCells.RemoveAll(c => set.Contains(c.Key));
			window.Model.Pinned.RemoveAll(set.Contains);
			if (removed > 0)
			{
				window.RefreshItems();
			}
		}
		target?.AddMembers(list);
		SaveSoon();
		_takeover?.RelayoutSoon();
	}

	/// <summary>
	/// 桌面上的文件改名后，分区成员、自定义顺序和打开记录跟着换成新路径，图标留在原分区的原位置。
	/// </summary>
	public void OnItemRenamed(string oldPath, string newPath)
	{
		UsageStats.Rename(oldPath, newPath);
		RenameHighlight(oldPath, newPath);
		foreach (var model in Settings.Fences.Where(f => !f.IsPortal))
		{
			int index = model.Members.FindIndex(k => string.Equals(k, oldPath, StringComparison.OrdinalIgnoreCase));
			if (index < 0)
			{
				continue;
			}
			model.Members[index] = newPath;
			model.RenameKey(oldPath, newPath);
			SaveSoon();
		}
	}

	/// <summary>
	/// 分区里的图标和桌面上的图标同属一个桌面，共用一组选择，规则与系统桌面一致：单击图标只选中它，
	/// 按住 Ctrl/Shift 单击可以跨分区和桌面追加，点空白处全部取消。这里在单选时取消其他地方的选择。
	/// </summary>
	/// <param name="fence">正在操作的分区；为 null 表示正在操作桌面上的图标。</param>
	public void OnSelectionScopeActivated(FenceWindow? fence)
	{
		ClearFenceSelection();
		foreach (var window in _windows.Where(w => w != fence))
		{
			window.ClearSelection();
		}
		if (fence != null)
		{
			_takeover?.ClearSelection();
		}
	}

	// 在桌面空白处框选选中的分区（参考 Fences 7）：拖动其中一个的标题栏时一起移动
	readonly HashSet<FenceWindow> _selectedFences = [];

	public bool IsFenceSelected(FenceWindow window) => _selectedFences.Contains(window);

	/// <summary>
	/// 选中这些分区（边框标成蓝色），之前选中的取消。
	/// </summary>
	void SelectFences(IEnumerable<FenceWindow> windows)
	{
		ClearFenceSelection();
		foreach (var window in windows)
		{
			_selectedFences.Add(window);
			window.SetFenceSelected(true);
		}
	}

	/// <summary>
	/// 取消框选的分区：点桌面空白处、点分区里的图标、拖动没选中的分区时。
	/// </summary>
	public void ClearFenceSelection()
	{
		foreach (var window in _selectedFences)
		{
			window.SetFenceSelected(false);
		}
		_selectedFences.Clear();
	}

	/// <summary>
	/// 拖动 leader 时要跟着一起移动的分区：leader 是框选的分区之一时，其余显示着、没锁定的选中分区；否则为空。
	/// </summary>
	public List<FenceWindow> MoveCompanions(FenceWindow leader)
	{
		if (!_selectedFences.Contains(leader))
		{
			return [];
		}
		return _selectedFences.Where(w => w != leader && _windows.Contains(w) && w.IsVisible && !w.Model.Locked).ToList();
	}

	/// <summary>
	/// 框选完：选框框住的分区（卷起的按收起的那一条算，判定范围见 FenceSelectReach）被选中，之后拖动其中一个就一起移动。返回是否选中了分区。
	/// </summary>
	bool SelectFencesIn(RECT band)
	{
		var reach = FenceSelectReach(band);
		var inside = _windows.Where(w => w.IsVisible && !IsHiddenTab(w) && w.GetLayoutBounds() is var r
				&& r.Left >= reach.Left && r.Top >= reach.Top && r.Right <= reach.Right && r.Bottom <= reach.Bottom).ToList();
		if (inside.Count == 0)
		{
			return false;
		}
		SelectFences(inside);
		Log.Info($"框选了 {inside.Count} 个分区");
		return true;
	}

	/// <summary>
	/// 框选分区时用来判定的范围（物理像素）：选框某条边离所在显示器的工作区边缘不到 24 DIP（同 SnapToScreenEdges）或已越过时，
	/// 当作已经到了工作区边缘；再向四周放宽 8 DIP。按选框原样判定的话，鼠标最远只到屏幕宽高减 1，贴着屏幕右边、下边的分区差 1 像素框不住，
	/// 贴着上边、左边的分区要从屏幕最边上那一行开始拖才框得住，选框差几个像素没框全也不算。
	/// 左、上两边按选框左上角所在的显示器算，右、下两边按右下角所在的显示器算。
	/// </summary>
	static RECT FenceSelectReach(RECT band)
	{
		var (startWork, startScale) = GetMonitorWorkArea(MonitorFromPoint(new POINT(band.Left, band.Top), MONITOR_DEFAULTTONEAREST));
		var (endWork, endScale) = GetMonitorWorkArea(MonitorFromPoint(new POINT(band.Right, band.Bottom), MONITOR_DEFAULTTONEAREST));
		int startNear = (int)(24 * startScale);
		int endNear = (int)(24 * endScale);
		int left = band.Left - startWork.Left <= startNear ? Math.Min(band.Left, startWork.Left) : band.Left;
		int top = band.Top - startWork.Top <= startNear ? Math.Min(band.Top, startWork.Top) : band.Top;
		int right = endWork.Right - band.Right <= endNear ? Math.Max(band.Right, endWork.Right) : band.Right;
		int bottom = endWork.Bottom - band.Bottom <= endNear ? Math.Max(band.Bottom, endWork.Bottom) : band.Bottom;
		int startSlack = (int)Math.Round(8 * startScale);
		int endSlack = (int)Math.Round(8 * endScale);
		return new RECT(left - startSlack, top - startSlack, right + endSlack, bottom + endSlack);
	}

	/// <summary>
	/// 整个桌面选中的图标（各分区里的和桌面上的）。打开、删除、复制、剪切都作用于它们全部。
	/// </summary>
	public List<FenceItem> AllSelectedItems()
	{
		var items = _windows.SelectMany(w => w.SelectedItems).ToList();
		items.AddRange(_takeover?.SelectedItems ?? []);
		return items;
	}

	/// <summary>
	/// 右键菜单、属性、拖动要把选中的图标合成一组 Shell 项：都是桌面上的图标（散放图标和桌面分区里的），或都在同一个映射分区里时合在一起；
	/// 混有映射分区里的文件、合不到一起时，只保留发起处自己的选择并取消别处的，所见即所得。
	/// </summary>
	/// <param name="origin">发起操作的分区；为 null 表示桌面上的图标层。</param>
	/// <returns>实际作用的图标，以及它们是不是桌面上的图标。</returns>
	public (List<FenceItem> Items, bool Desktop) SelectionForShell(FenceWindow? origin)
	{
		var portals = _windows.Where(w => w.Model.IsPortal && w.HasSelection).ToList();
		bool desktopSelected = _takeover?.SelectedItems.Count > 0 || _windows.Any(w => !w.Model.IsPortal && w.HasSelection);
		if (portals.Count == 0)
		{
			return (AllSelectedItems(), true);
		}
		if (portals.Count == 1 && !desktopSelected)
		{
			return (portals[0].SelectedItems, false);
		}
		OnSelectionScopeActivated(origin);
		return origin == null ? (_takeover?.SelectedItems ?? [], true) : (origin.SelectedItems, !origin.Model.IsPortal);
	}

	public bool IsCut(string path) => _cutPaths.Contains(path);

	/// <summary>
	/// 高亮可选的颜色（#RRGGBB）和名称。
	/// </summary>
	static readonly (string Name, string Hex)[] HighlightColors =
	[
		("红色", "#E5484D"),
		("橙色", "#F76B15"),
		("黄色", "#FFC53D"),
		("绿色", "#30A46C"),
		("蓝色", "#0090FF"),
		("紫色", "#8E4EC6"),
	];

	readonly Dictionary<string, Brush> _highlightBrushes = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// 图标的高亮底色：颜色按 45% 的不透明度铺在图标下面，深色、浅色背景上都看得出来，又不盖住图标；没高亮时为 null。
	/// </summary>
	public Brush? HighlightOf(string path)
	{
		if (!Settings.Highlights.TryGetValue(path, out var hex))
		{
			return null;
		}
		if (!_highlightBrushes.TryGetValue(hex, out var brush))
		{
			var color = Appearance.ParseColor(hex, Colors.Transparent);
			color.A = 0x73;
			brush = new SolidColorBrush(color);
			brush.Freeze();
			_highlightBrushes[hex] = brush;
		}
		return brush;
	}

	/// <summary>
	/// 图标右键菜单里的「高亮」子菜单：各颜色、「自定义颜色…」和「取消高亮」，选中的图标都是同一种颜色时那一项打勾；
	/// 这种颜色不在预设里时勾在「自定义颜色…」上，色块显示这种颜色。owner 是颜色对话框的所有者窗口。
	/// </summary>
	public ExtraMenuItem HighlightMenu(IntPtr owner, IReadOnlyList<string> paths)
	{
		var current = paths.Select(p => Settings.Highlights.GetValueOrDefault(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		string? shared = current.Count == 1 ? current[0] : null;
		bool customShared = shared != null && !HighlightColors.Any(c => string.Equals(c.Hex, shared, StringComparison.OrdinalIgnoreCase));
		var children = HighlightColors
				.Select(c => new ExtraMenuItem(c.Name, () => SetHighlight(paths, c.Hex), Swatch: Appearance.ParseColor(c.Hex, Colors.Transparent),
						Checked: string.Equals(shared, c.Hex, StringComparison.OrdinalIgnoreCase), Radio: true))
				.Append(new ExtraMenuItem("自定义颜色…", () => PickHighlight(owner, paths, shared),
						Swatch: customShared ? Appearance.ParseColor(shared, Colors.Transparent) : null, Checked: customShared, Radio: true))
				.Append(ExtraMenuItem.Separator)
				.Append(new ExtraMenuItem("取消高亮", () => SetHighlight(paths, null), Enabled: current.Any(h => h != null)))
				.ToList();
		return new ExtraMenuItem("高亮", Children: children);
	}

	/// <summary>
	/// 用系统颜色对话框挑高亮颜色：初始选中这些图标共同的高亮色，没有时选中第一种预设色；取消时不变。
	/// </summary>
	void PickHighlight(IntPtr owner, IReadOnlyList<string> paths, string? shared)
	{
		var initial = Appearance.ParseColor(shared ?? HighlightColors[0].Hex, Colors.Black);
		if (ColorDialog.Pick(owner, initial) is Color picked)
		{
			SetHighlight(paths, Appearance.ToHex(picked));
		}
	}

	/// <summary>
	/// 给这些图标设上高亮颜色（hex 为 null 时取消），分区和桌面上的图标立即更新。
	/// </summary>
	void SetHighlight(IReadOnlyList<string> paths, string? hex)
	{
		foreach (var path in paths)
		{
			if (hex == null)
			{
				Settings.Highlights.Remove(path);
			}
			else
			{
				Settings.Highlights[path] = hex;
			}
		}
		SaveSoon();
		ApplyHighlights();
	}

	void ApplyHighlights()
	{
		foreach (var window in _windows)
		{
			window.ApplyHighlights();
		}
		_takeover?.ApplyHighlights();
	}

	/// <summary>
	/// 一轮飞行动画（启动飞入、整理、删除分区飞回桌面）全部落定后调用：飞过的图标的高亮底色一起淡入。
	/// </summary>
	public void RevealHighlights()
	{
		foreach (var window in _windows)
		{
			window.RevealHighlights();
		}
		_takeover?.RevealHighlights();
	}

	/// <summary>
	/// 文件、文件夹改名后高亮跟着走；改名的是文件夹时，记在它里面的高亮（映射分区浏览子文件夹时标的）一起改。
	/// </summary>
	public void RenameHighlight(string oldPath, string newPath)
	{
		string prefix = oldPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
		var moved = Settings.Highlights.Keys
				.Where(k => string.Equals(k, oldPath, StringComparison.OrdinalIgnoreCase) || k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				.ToList();
		if (moved.Count == 0)
		{
			return;
		}
		foreach (var key in moved)
		{
			string hex = Settings.Highlights[key];
			Settings.Highlights.Remove(key);
			Settings.Highlights[newPath + key[oldPath.Length..]] = hex;
		}
		SaveSoon();
		ApplyHighlights();
	}

	/// <summary>
	/// 启动时清掉已经删除的文件的高亮，免得以后出现同名文件时被高亮。只清所在文件夹还在、文件却没了的：
	/// 文件夹也不在的（移动硬盘、网络位置没接上）可能只是暂时访问不到，先留着。
	/// </summary>
	void PruneHighlights()
	{
		var stale = Settings.Highlights.Keys.Where(k => Path.IsPathFullyQualified(k) && !File.Exists(k) && !Directory.Exists(k)
				&& Path.GetDirectoryName(k) is { } parent && Directory.Exists(parent)).ToList();
		foreach (var key in stale)
		{
			Settings.Highlights.Remove(key);
		}
		if (stale.Count > 0)
		{
			SaveSoon();
		}
	}

	void UpdateCutState()
	{
		_cutPaths = ItemOps.GetCutPaths();
		foreach (var window in _windows)
		{
			window.ApplyCutState();
		}
		_takeover?.ApplyCutState();
	}

	/// <summary>
	/// 桌面视图变化：刷新桌面分区，并清理文件已被删除的成员。
	/// </summary>
	public void OnDesktopItemsChanged()
	{
		PruneMembers();
		foreach (var window in _windows.Where(w => !w.Model.IsPortal))
		{
			window.RefreshItems();
		}
	}

	/// <summary>
	/// 文件被删除或移走的成员在宽限期后移出分区，免得以后桌面上出现同名文件时被自动拉进分区。
	/// 系统图标（此电脑等）只是可能被设置为不显示，一律保留。返回成员是否有变化。
	/// </summary>
	bool PruneMembers()
	{
		var snapshot = _takeover?.Items.Snapshot;
		if (snapshot == null)
		{
			return false;
		}
		var now = DateTime.Now;
		bool changed = RemapMovedMembers(snapshot);
		foreach (var model in Settings.Fences.Where(f => !f.IsPortal))
		{
			changed |= model.Members.RemoveAll(key =>
			{
				if (snapshot.ByKey.ContainsKey(key) || !Path.IsPathFullyQualified(key) || File.Exists(key) || Directory.Exists(key))
				{
					_missingMembers.Remove(key);
					return false;
				}
				if (!_missingMembers.TryGetValue(key, out var since))
				{
					_missingMembers[key] = now;
					return false;
				}
				return now - since > MissingMemberGrace;
			}) > 0;
		}
		if (changed)
		{
			SaveSoon();
		}
		return changed;
	}

	/// <summary>
	/// 桌面文件夹被迁移（如 OneDrive 的「备份桌面」）后，成员里指向旧位置的路径换成新位置上的同名项目。
	/// 只处理父目录已不是当前桌面文件夹的成员；仍在当前桌面里却找不到的是被删除了，交给清理。
	/// </summary>
	bool RemapMovedMembers(DesktopSnapshot snapshot)
	{
		string[] desktops = [AppPaths.Desktop, AppPaths.CommonDesktop];
		var fenced = FencedKeys();
		// 同名的只认唯一一个，有歧义时不动
		var byName = snapshot.Items.Where(e => e.IsFileSystem && !fenced.Contains(e.Key))
				.GroupBy(e => Path.GetFileName(e.Key), StringComparer.OrdinalIgnoreCase)
				.Where(g => g.Count() == 1)
				.ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);
		bool changed = false;
		foreach (var model in Settings.Fences.Where(f => !f.IsPortal))
		{
			for (int i = 0; i < model.Members.Count; i++)
			{
				var key = model.Members[i];
				if (snapshot.ByKey.ContainsKey(key)
						|| !Path.IsPathFullyQualified(key)
						|| Path.GetDirectoryName(key) is not string parent
						|| desktops.Any(d => PathUtil.AreEqual(d, parent))
						|| File.Exists(key)
						|| Directory.Exists(key)
						|| !byName.Remove(Path.GetFileName(key), out var moved))
				{
					continue;
				}
				model.Members[i] = moved;
				model.RenameKey(key, moved);
				changed = true;
				Log.Info($"桌面文件夹已迁移，分区成员改为新位置：{key} -> {moved}");
			}
		}
		return changed;
	}

	public bool TryBeginRenameInFence(string key)
	{
		foreach (var window in _windows)
		{
			if (window.FindItem(key) is FenceItem item && !item.IsVirtual)
			{
				_ = BeginRenameAsync(window, item);
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// 图标在标签组里没显示的标签上时，先切到那个标签再改名。
	/// </summary>
	async Task BeginRenameAsync(FenceWindow window, FenceItem item)
	{
		await ActivateTabAsync(window, true);
		window.BeginRename(item);
	}

	/// <summary>
	/// 等项目出现在桌面视图中后开始改名（刚新建的项目要等资源管理器更新视图）。
	/// </summary>
	public void RequestRename(string key) => _takeover?.RequestRename(key);

	public void RefreshDesktopSoon() => _takeover?.Items.RefreshSoon();

	/// <summary>
	/// 散放图标排布时要避开的分区范围。
	/// </summary>
	public List<RECT> FenceLayoutBounds() => _windows.Select(w => w.GetLayoutBounds()).ToList();

	/// <summary>
	/// 分区移动、缩放或卷起后，散放图标重新避让。
	/// </summary>
	public void OnFenceLayoutChanged() => _takeover?.RelayoutSoon();

	/// <summary>
	/// 旧版本的托管分区把文件移进了「桌面分区」下的文件夹。现在文件留在桌面，不再需要这些文件夹：
	/// 文件夹里还有东西的转成映射分区（文件原地不动，照常显示），空的转成桌面分区并删除空文件夹。整个过程不移动任何文件。
	/// </summary>
	void ConvertLegacyFences()
	{
		var legacy = Settings.Fences.Where(f => !f.IsPortal && !string.IsNullOrWhiteSpace(f.FolderPath)).ToList();
		foreach (var model in legacy)
		{
			var folder = model.FolderPath;
			// 读不出内容时按有内容处理，不能删
			var entries = Directory.Exists(folder) ? ListEntries(folder) : [];
			if (entries == null || entries.Count > 0)
			{
				model.IsPortal = true;
				Log.Info($"旧托管分区「{model.Title}」转为映射分区：{folder}");
				continue;
			}
			model.FolderPath = string.Empty;
			TryDeleteEmptyFolder(folder);
			// 存放这些文件夹的根目录（默认是与桌面同级的「桌面分区」）也已用不上，空了就一并删除
			if (Path.GetDirectoryName(PathUtil.Normalize(folder)) is string root)
			{
				TryDeleteEmptyFolder(root);
			}
			Log.Info($"旧托管分区「{model.Title}」为空，转为桌面分区");
		}
		if (legacy.Count > 0)
		{
			SaveSoon();
		}
	}

	#endregion

	#region 全局状态

	/// <summary>
	/// 双击桌面空白处：在隐藏与显示之间切换，隐藏的对象由「双击桌面隐藏」决定。
	/// </summary>
	public void ToggleHidden()
	{
		_hidden = !_hidden;
		ApplyHidden();
	}

	/// <summary>
	/// 更换「双击桌面隐藏」的对象；正处于隐藏状态时立即按新对象生效，不会留下无法恢复的隐藏。
	/// </summary>
	public void SetDoubleClickTarget(HideTarget target)
	{
		Settings.DoubleClickTarget = target;
		SaveSoon();
		ApplyHidden();
		_settingsWindow?.RefreshDoubleClickTarget();
	}

	void ApplyHidden()
	{
		var (icons, fences) = Settings.DoubleClickTarget.Parts();
		SetHidden(_hidden && icons, _hidden && fences);
	}

	/// <summary>
	/// 按「启动时」设置隐藏图标或分区，在打开分区窗口、接管桌面之前调用。隐藏的对象可以和双击隐藏的不同，
	/// 双击一次全部显示出来，之后照常按「双击桌面隐藏」的对象切换。
	/// </summary>
	void ApplyStartupHidden()
	{
		// 隐藏后只能双击桌面恢复
		if (!Settings.DoubleClickToHide)
		{
			return;
		}
		HideTarget? target = Settings.StartupVisibility switch
		{
			StartupVisibility.Show => null,
			StartupVisibility.Hide => Settings.StartupHideTarget,
			StartupVisibility.Restore => Settings.LastHidden,
		};
		if (target is not HideTarget hidden)
		{
			return;
		}
		var (icons, fences) = hidden.Parts();
		_hidden = true;
		SetHidden(icons, fences);
	}

	void SetHidden(bool iconsHidden, bool fencesHidden)
	{
		// 先切换桌面图标（接管时淡入淡出图标层，否则直接显示/隐藏资源管理器的图标），再让分区淡入淡出，两者同时开始
		if (_iconsHidden != iconsHidden)
		{
			_iconsHidden = iconsHidden;
			if (_takeover?.IsActive == true)
			{
				_takeover.SetLayersHidden(iconsHidden);
			}
			else if (!DesktopHost.IconsHiddenBySystem())
			{
				DesktopHost.SetIconsVisible(!iconsHidden);
			}
		}
		if (_fencesHidden != fencesHidden)
		{
			_fencesHidden = fencesHidden;
			foreach (var window in _windows)
			{
				if (fencesHidden)
				{
					window.FadeOut();
				}
				else
				{
					window.FadeIn();
				}
			}
		}
		// 记下来，下次启动「和上次退出时一样」时恢复
		HideTarget? last = (iconsHidden, fencesHidden) switch
		{
			(true, true) => HideTarget.All,
			(true, false) => HideTarget.Icons,
			(false, true) => HideTarget.Fences,
			(false, false) => null,
		};
		if (Settings.LastHidden != last)
		{
			Settings.LastHidden = last;
			SaveSoon();
		}
	}

	/// <summary>
	/// 执行来自桌面右键菜单、托盘或第二个实例的命令。
	/// </summary>
	public void ExecuteCommand(AppCommand command)
	{
		Action action = command switch
		{
			AppCommand.ShowSettings => ShowSettings,
			AppCommand.NewFence => () => CreateFence(editTitle: true, bounds: BoundsAtCursor()),
			// 先按菜单弹出处的鼠标位置定好范围，选文件夹期间鼠标会移走
			AppCommand.NewPortalFence => () => CreatePortalFence(bounds: BoundsAtCursor()),
			AppCommand.NewSmartFence => () => CreateSmartFence(null, bounds: BoundsAtCursor()),
			AppCommand.Organize => Organizer.OrganizeInteractive,
			AppCommand.ToggleHidden => ToggleHidden,
			AppCommand.DoubleClickHidesAll => () => SetDoubleClickTarget(HideTarget.All),
			AppCommand.DoubleClickHidesIcons => () => SetDoubleClickTarget(HideTarget.Icons),
			AppCommand.DoubleClickHidesFences => () => SetDoubleClickTarget(HideTarget.Fences),
			AppCommand.Exit => App.Current.ExitApp,
			AppCommand.TogglePrivacy => () => SetPrivacyMode(!Settings.PrivacyMode),
		};
		action();
	}

	/// <summary>
	/// 以鼠标位置为左上角的默认大小分区范围，桌面右键菜单新建分区时用。
	/// </summary>
	RECT BoundsAtCursor()
	{
		var cursor = NativeMethods.GetCursorPos();
		var (work, scale) = GetMonitorWorkArea(MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST));
		int width = (int)(DefaultWidthDip * scale);
		int height = (int)(DefaultHeightDip * scale);
		int left = Math.Clamp(cursor.X, work.Left, Math.Max(work.Left, work.Right - width));
		int top = Math.Clamp(cursor.Y, work.Top, Math.Max(work.Top, work.Bottom - height));
		return new RECT(left, top, left + width, top + height);
	}

	public void SetAllLocked(bool locked)
	{
		foreach (var window in _windows)
		{
			window.Model.Locked = locked;
			window.ApplyLockState();
		}
		SaveSoon();
	}

	/// <summary>
	/// 「双击桌面隐藏」「框选后新建分区」和接管桌面图标后的框选、键盘保护共用一套钩子，都用不上时卸载。
	/// </summary>
	public void ApplyMouseHookSettings()
	{
		// 双击是唯一的显示/隐藏入口，关掉它时先恢复显示，免得图标或分区一直藏着
		if (!Settings.DoubleClickToHide && _hidden)
		{
			ToggleHidden();
		}
		bool takeover = _takeover?.IsActive == true;
		FilePreview.ConfigureHook(takeover ? Settings.PreviewTool : PreviewProvider.None, Settings.CustomPreviewPath);
		if (!Settings.DoubleClickToHide && !Settings.DrawToCreate && !takeover)
		{
			_mouse?.Stop();
			return;
		}
		if (_mouse == null)
		{
			_mouse = new DesktopMouseWatcher(_dispatcher, FilePreview.CanPreviewFromHook);
			_mouse.DoubleClicked += ToggleHidden;
			_mouse.BlankPressed += additive =>
			{
				_takeover?.OnBlankPressed(additive);
				// 点桌面空白处取消所有选择；按着 Ctrl/Shift 时是追加框选，保留分区里的选择
				if (!additive)
				{
					OnSelectionScopeActivated(null);
				}
			};
			_mouse.BandUpdated += rect => _takeover?.OnBandUpdated(rect);
			_mouse.BandFinished += (band, alt) =>
			{
				_takeover?.OnBandFinished();
				OnBandFinished(band, alt);
			};
			// 右键框选：框住了图标时把接住松开的小窗口放在鼠标下，桌面就收不到这次松开、不弹桌面右键菜单，改由本程序弹出图标的菜单
			_mouse.RightBandUpdated += rect =>
			{
				_takeover?.OnBandUpdated(rect);
				if (DesktopHost.AnyLayerIconIn(rect))
				{
					_clickCatcher ??= new ClickCatcherWindow();
					_clickCatcher.ShowAt(NativeMethods.GetCursorPos());
				}
				else
				{
					_clickCatcher?.Hide();
				}
			};
			_mouse.RightBandFinished += point =>
			{
				// 松开落在哪个窗口上以它此刻是否显示为准：显示着就是本程序接住了，没显示就是系统弹了桌面菜单
				bool caught = _clickCatcher?.IsShown == true;
				_clickCatcher?.Hide();
				_takeover?.OnBandFinished();
				if (caught)
				{
					_takeover?.ShowMenuForBand(point);
				}
			};
			_mouse.DesktopActivationNeeded += ActivateDesktopKeepingFences;
			_mouse.FencesLiftNeeded += () =>
			{
				DesktopHost.Lift(_windows.Select(w => w.Handle));
				_unliftTimer.Stop();
				_unliftTimer.Start();
			};
			_mouse.MenuDismissRequested += () => EndMenu();
			_mouse.KeyIntercepted += (key, shift) => _takeover?.HandleKey(key, shift);
			_mouse.CharIntercepted += character => _takeover?.TypeAhead(character.ToString());
		}
		_mouse.DoubleClickEnabled = Settings.DoubleClickToHide;
		_mouse.CreateEnabled = Settings.DrawToCreate;
		_mouse.TakeoverEnabled = takeover;
		_mouse.Start();
	}

	/// <summary>
	/// 由本程序激活桌面：先把图标层和分区临时置顶，桌面被提到最前时它们仍在上面，稍后再放回桌面之上。
	/// 只有桌面已在普通窗口最上层（如按过 Win+D）时激活才会把它提到分区之上，才要临时置顶；别的程序挡在桌面前面时
	/// 不置顶，否则撤销置顶后分区会留在那个程序上面。右键时前台可能是别的程序，SetForegroundWindow 会被拒绝，用 ForceForegroundWindow。
	/// </summary>
	void ActivateDesktopKeepingFences()
	{
		bool lift = DesktopHost.IsDesktopOnTop();
		if (lift)
		{
			DesktopHost.Lift(_windows.Select(w => w.Handle));
		}
		var desktop = DesktopHost.FindDesktopWindow();
		if (!ForceForegroundWindow(desktop, foreground => DesktopHost.IsDesktopActivated(foreground, desktop)))
		{
			Log.Warn($"激活桌面失败，桌面快捷键和右键菜单可能无法响应：目标 {DesktopDiagnostics.Describe(desktop)}，"
					+ $"前台 {DesktopDiagnostics.DescribeWithProcess(GetForegroundWindow())}，{(lift ? "已临时置顶" : "未临时置顶")}");
		}
		if (lift)
		{
			_unliftTimer.Stop();
			_unliftTimer.Start();
		}
	}

	/// <summary>
	/// 在桌面空白处框选完：框住了分区时选中它们（见 SelectFencesIn）；否则开着「框选后新建分区」时在选框右下角旁弹出创建分区、创建映射分区的菜单（照 Fences），点了才创建；菜单开着时选框留在原处。
	/// 框住了散放图标时，多半只是想选中它们，按着 Alt 松开才弹菜单，创建的桌面分区直接收进这些图标；映射分区显示的是别的文件夹，不收。
	/// </summary>
	void OnBandFinished(RECT band, bool alt)
	{
		// 框住了整个分区：选中这些分区，拖动其中一个时一起移动；这时不弹新建分区的菜单（新分区会压在它们上面）
		if (!alt && SelectFencesIn(band))
		{
			return;
		}
		if (!Settings.DrawToCreate)
		{
			return;
		}
		var keys = _takeover?.SelectedItems.Select(i => i.FullPath).ToList() ?? [];
		if (keys.Count > 0 && !alt)
		{
			return;
		}
		var (work, scale) = GetMonitorWorkArea(MonitorFromRect(ref band, MONITOR_DEFAULTTONEAREST));
		// 框得太小多半是手滑或只想选一两个图标，不弹
		if (band.Width < 60 * scale || band.Height < 40 * scale)
		{
			return;
		}
		int minWidth = (int)(160 * scale);
		int minHeight = (int)(100 * scale);
		var bounds = SnapToScreenEdges(new RECT(band.Left, band.Top, band.Left + Math.Max(band.Width, minWidth), band.Top + Math.Max(band.Height, minHeight)), work, scale);
		void CreateDesktop()
		{
			var window = CreateFence(editTitle: true, bounds: bounds);
			if (keys.Count > 0)
			{
				AssignToFence(window, keys);
			}
		}
		void CreatePortal() => CreatePortalFence(bounds: bounds);
		_bandFrame ??= DrawFrameWindow.CreateMarquee();
		var frame = _bandFrame;
		frame.ShowAt(band);
		static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
		if (!IsDown(VK_MENU))
		{
			ShowMenu();
			return;
		}
		// 菜单弹出后再松开 Alt，系统会把菜单关掉（实测一闪就没），所以选框先留在原处，等 Alt 松开再弹；
		// 等待期间按了鼠标或 Esc 视为放弃
		var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
		wait.Tick += (_, _) =>
		{
			if (IsDown(VK_LBUTTON) || IsDown(VK_RBUTTON) || IsDown(VK_ESCAPE))
			{
				wait.Stop();
				frame.Hide();
			}
			else if (!IsDown(VK_MENU))
			{
				wait.Stop();
				ShowMenu();
			}
		};
		wait.Start();

		void ShowMenu()
		{
			// 菜单关掉、选框收起后才执行选中的项（映射分区还要弹出选文件夹的对话框）
			Action? chosen = null;
			using (var menu = new NativeMenu())
			{
				menu.Add("创建分区", () => chosen = CreateDesktop, isDefault: true);
				menu.Add("创建映射分区…", () => chosen = CreatePortal);
				menu.AddSubMenu("创建智能分区", sub =>
				{
					foreach (var template in SmartTemplates.All)
					{
						sub.Add(template.Title, () => chosen = () => CreateSmartFence(template, bounds: bounds));
					}
					sub.AddSeparator();
					sub.Add("自定义条件…", () => chosen = () => CreateSmartFence(null, bounds: bounds));
				});
				if (_mouse != null)
				{
					_mouse.MenuOpen = true;
				}
				try
				{
					menu.Show(_tray!.Handle, new POINT(band.Right + 2, band.Bottom), bottomAlign: true);
				}
				finally
				{
					frame.Hide();
					if (_mouse != null)
					{
						_mouse.MenuOpen = false;
					}
				}
			}
			chosen?.Invoke();
		}
	}

	/// <summary>
	/// 框选新建的分区离屏幕边不到 24 DIP（自动卷起方向判断贴边的距离，见 FenceWindow.AutoRollEdge）时整体挪过去贴住，标题栏按贴边的规则放；
	/// 不挪的话分区离边还有一点却被当成贴边，标题栏竖着，看上去莫名其妙。离得远的不动，标题栏在上边。
	/// </summary>
	static RECT SnapToScreenEdges(RECT rect, RECT work, double scale)
	{
		int near = (int)(24 * scale);
		int dx = Math.Abs(rect.Left - work.Left) <= near ? work.Left - rect.Left : Math.Abs(rect.Right - work.Right) <= near ? work.Right - rect.Right : 0;
		int dy = Math.Abs(rect.Top - work.Top) <= near ? work.Top - rect.Top : Math.Abs(rect.Bottom - work.Bottom) <= near ? work.Bottom - rect.Bottom : 0;
		return new RECT(rect.Left + dx, rect.Top + dy, rect.Right + dx, rect.Bottom + dy);
	}

	/// <summary>
	/// 角标状态变了而文件没变（git 提交、网盘同步完成）时，角标软件会发 Shell 变更通知，收到后重新加载相应的图标。
	/// 注册失败只是角标不能及时更新，图标照常显示，所以记日志后继续。
	/// </summary>
	void WatchShellChanges()
	{
		try
		{
			_shellChanges = new ShellChangeWatcher();
		}
		catch (Exception ex)
		{
			Log.Warn("注册 Shell 变更通知失败，角标不会随状态变化及时更新", ex);
			return;
		}
		_shellChanges.Changed += OnShellChanged;
	}

	void OnShellChanged(IconChanges changes)
	{
		if (changes.All)
		{
			ReloadIcons();
			return;
		}
		bool Match(string path)
		{
			if (changes.Items.Contains(path) || changes.Folders.Contains(path))
			{
				return true;
			}
			string? folder = Path.GetDirectoryName(path);
			return !string.IsNullOrEmpty(folder) && changes.Folders.Contains(folder.TrimEnd('\\'));
		}
		// 只换图标图像，加载完成前保留旧图标，分区不重新排版
		ShellIconLoader.Invalidate(Match);
		foreach (var window in _windows)
		{
			window.ReloadIcons(Match);
		}
		_takeover?.ReloadIcons(Match);
	}

	/// <summary>
	/// 快捷方式属性「兼容性」页的「以管理员身份运行此程序」记在这两个键里（当前用户 / 所有用户），
	/// 改动不会触碰快捷方式文件，要单独监视才能及时更新图标上的管理员盾牌。
	/// </summary>
	/// <summary>
	/// 系统的文本大小（辅助功能）改了就重新套用字号：值在 HKCU\Software\Microsoft\Accessibility 的 TextScaleFactor。
	/// </summary>
	void WatchTextScale()
	{
		var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Accessibility", false);
		var watcher = new RegistryWatcher(key);
		watcher.Changed += () => _dispatcher.BeginInvoke(() =>
		{
			if (Settings.FollowTextScale && TextFont.ReadSystemScale() != TextFont.Scale)
			{
				Log.Info($"系统文本大小改为 {TextFont.ReadSystemScale():P0}");
				ApplyFonts();
			}
		});
		_registryWatchers.Add(watcher);
	}

	void WatchElevationSettings()
	{
		const string layers = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
		var keys = new[] { Registry.CurrentUser.CreateSubKey(layers, false), Registry.LocalMachine.OpenSubKey(layers) };
		foreach (var key in keys.OfType<RegistryKey>())
		{
			var watcher = new RegistryWatcher(key);
			watcher.Changed += () => _dispatcher.BeginInvoke(() =>
			{
				_iconReloadTimer.Stop();
				_iconReloadTimer.Start();
			});
			_registryWatchers.Add(watcher);
		}
	}

	/// <summary>
	/// 设置里开关快捷方式小箭头后，按新设置重新加载全部图标。
	/// </summary>
	public void ApplyShortcutArrows()
	{
		ConfigureOverlays();
		ReloadIcons();
	}

	/// <summary>
	/// 设置里改了角标模式或自定义顺序后，按新设置重新加载全部图标。
	/// </summary>
	public void ApplyOverlayHandlers()
	{
		ConfigureOverlays();
		ReloadIcons();
	}

	/// <summary>
	/// 设置里改了「显示缩略图的扩展名」后，按新设置重新加载全部图标。
	/// </summary>
	public void ApplyThumbnails()
	{
		ShellIconLoader.ThumbnailExtensions = OrganizeRule.ParseExtensions(Settings.ThumbnailExtensions);
		ReloadIcons();
	}

	void ConfigureOverlays()
	{
		ShellIconLoader.ShowShortcutArrows = Settings.ShowShortcutArrows;
		ShellIconLoader.ShowShareOverlay = Settings.ShowShareOverlay;
		ShellIconLoader.ShowOtherSystemOverlays = Settings.ShowOtherSystemOverlays;
		// 「系统角标」由它下面的三项决定，一项都不显示时整个跳过
		bool system = Settings.ShowShortcutArrows || Settings.ShowShareOverlay || Settings.ShowOtherSystemOverlays;
		var enabled = Settings.CustomOverlayHandlers
				.Where(h => h.Id == IconOverlayHandlers.SystemId ? system : h.Enabled)
				.Select(h => h.Id);
		IconOverlayHandlers.Configure(Settings.OverlayMode == OverlayMode.Custom, enabled);
	}

	void ReloadIcons()
	{
		ShellIconLoader.ClearCache();
		foreach (var window in _windows)
		{
			window.ReloadIcons();
		}
		_takeover?.ReloadIcons();
	}

	public bool ShuttingDown => _shutdown;

	/// <summary>
	/// 改过的设置里，要重启程序才完全生效的那些（设置都是改完立即生效的，这里是生效后还留在进程里、重启才清掉的东西）。
	/// </summary>
	public List<string> RestartReasons()
	{
		var reasons = new List<string>();
		if (IconOverlayHandlers.HasUnusedLoaded())
		{
			reasons.Add("取消勾选的角标处理程序：角标已不再显示，但已经载入的扩展要重启 MyDesktop 才会卸载");
		}
		if (_startedWithHardware && !Settings.HardwareAcceleration)
		{
			reasons.Add("关掉了硬件加速：已改用 CPU 绘制，但显卡驱动已经占用的内存要重启 MyDesktop 才会释放");
		}
		return reasons;
	}

	public void ApplyCollapseDelay()
	{
		foreach (var window in _windows)
		{
			window.ApplyCollapseDelay();
		}
	}

	/// <summary>
	/// 设置里改了自动隐藏的默认开关或细线：卷起的分区按新设置藏起或露出来。
	/// </summary>
	public void ApplyAutoHide()
	{
		foreach (var window in _windows)
		{
			window.ApplyAutoHide();
		}
	}

	/// <summary>
	/// 设置里换了字体或字号：分区和桌面图标层一起换。
	/// </summary>
	public void ApplyFonts()
	{
		TextFont.Scale = Settings.FollowTextScale ? TextFont.ReadSystemScale() : 1;
		foreach (var window in _windows)
		{
			window.ApplyFonts();
		}
		_takeover?.ApplyFonts();
	}

	public void RefreshAllAppearance()
	{
		foreach (var window in _windows)
		{
			window.ApplyAppearance();
		}
		UpdateWallpaperUsage();
	}

	/// <summary>
	/// 有分区用毛玻璃时才让 WallpaperBlur 检查壁纸、生成模糊图；改了背景效果后调用，没有分区用了就停下、放掉模糊图。
	/// </summary>
	public void UpdateWallpaperUsage() => Wallpaper.Enabled = _windows.Any(w => w.UsesBlur);

	/// <summary>
	/// 硬件加速开关：之后创建的窗口按进程设置，已经打开的窗口逐个改，不用重启。
	/// </summary>
	public static void ApplyRenderMode(bool hardware)
	{
		var mode = hardware ? RenderMode.Default : RenderMode.SoftwareOnly;
		RenderOptions.ProcessRenderMode = mode;
		foreach (var source in PresentationSource.CurrentSources.OfType<HwndSource>())
		{
			if (source.CompositionTarget is HwndTarget target)
			{
				target.RenderMode = mode;
			}
		}
	}

	public void RefreshAllViewMode()
	{
		foreach (var window in _windows)
		{
			window.ApplyViewMode();
		}
	}

	public void RefreshAllItems()
	{
		foreach (var window in _windows)
		{
			window.RefreshItems();
		}
	}

	/// <summary>
	/// 分区菜单「外观应用到所有分区」：确认后把这个分区的颜色、不透明度、背景效果、边框、图标大小和图标名称（含「跟随全局」）
	/// 照搬到其他所有分区，不动位置、大小、名称和内容；照搬前先备份配置。
	/// </summary>
	public void ApplyAppearanceToAll(FenceWindow source)
	{
		var model = source.Model;
		var others = Settings.Fences.Where(f => f != model).ToList();
		if (others.Count == 0)
		{
			return;
		}
		var message = $"把分区「{model.Title}」的外观应用到其他 {others.Count} 个分区？\n\n"
				+ "会照搬背景颜色、不透明度、背景效果、边框、图标大小和是否显示图标名称；各分区的位置、大小、名称和里面的内容不变。\n\n"
				+ "应用前会自动备份当前配置，可以在设置里恢复。";
		if (MessageDialog.Show("外观应用到所有分区", message, "应用", "取消") != 0)
		{
			return;
		}
		// 开着的不透明度对话框按取消处理，免得之后取消时把照搬来的不透明度改回去
		CloseOpacityDialogs();
		if (!SettingsBackup.CreateBefore(Settings, BackupReason.ApplyAppearance, "外观应用到所有分区", true))
		{
			return;
		}
		foreach (var other in others)
		{
			(other.Color, other.Opacity, other.Background, other.Border) = (model.Color, model.Opacity, model.Background, model.Border);
			(other.IconSize, other.ShowIconNames) = (model.IconSize, model.ShowIconNames);
		}
		Log.Info($"分区「{model.Title}」的外观应用到其他 {others.Count} 个分区");
		RefreshAllAppearance();
		RefreshAllViewMode();
		UpdateWallpaperUsage();
		SaveSoon();
	}

	void CloseOpacityDialogs()
	{
		foreach (var window in _windows)
		{
			window.CloseOpacityDialog();
		}
	}

	/// <summary>
	/// 清除各分区单独设置的颜色、不透明度、背景效果、边框、图标大小和图标名称，统一跟随全局。
	/// </summary>
	public void ResetAllAppearance()
	{
		CloseOpacityDialogs();
		foreach (var model in Settings.Fences)
		{
			model.Color = null;
			model.Opacity = null;
			model.Background = null;
			model.Border = null;
			model.IconSize = null;
			model.ShowIconNames = null;
		}
		RefreshAllAppearance();
		RefreshAllViewMode();
		SaveSoon();
	}

	/// <summary>
	/// 拖入分区时的默认动作：来自桌面或映射分区、或同一磁盘时移动，跨磁盘时复制（与资源管理器一致）。
	/// </summary>
	public bool PrefersMove(IEnumerable<string> paths, string targetFolder)
	{
		foreach (var path in paths)
		{
			var directory = Path.GetDirectoryName(path);
			if (directory == null)
			{
				return false;
			}
			bool fromDesktopOrFence = PathUtil.AreEqual(directory, AppPaths.Desktop)
					|| PathUtil.AreEqual(directory, AppPaths.CommonDesktop)
					|| _windows.Any(w => w.Model.IsPortal && PathUtil.AreEqual(w.Model.FolderPath, directory));
			if (!fromDesktopOrFence && !PathUtil.SameVolume(path, targetFolder))
			{
				return false;
			}
		}
		return true;
	}

	/// <summary>
	/// 用备份或导出的配置文件替换当前的全部分区和设置，程序随即重新启动；替换前先把当前配置备份一份，恢复错了还能撤回。
	/// </summary>
	public void RestoreSettings(string file)
	{
		AppSettings restored;
		try
		{
			// 先读进内存：要恢复的可能是最旧的那份备份，接下来新建备份时会被清理掉
			restored = SettingsStore.ReadFrom(file);
		}
		catch (Exception ex)
		{
			Log.Warn($"读取配置文件失败：{file}", ex);
			MessageDialog.Show("恢复配置", $"无法读取这个配置文件：{ex.Message}", "确定");
			return;
		}
		var message = "将用这份配置替换当前的全部分区和设置，程序会重新启动。\n\n当前配置会先自动备份一份，恢复错了可以再恢复回来。";
		if (MessageDialog.Show("恢复配置", message, "恢复并重启", "取消") != 0)
		{
			return;
		}
		if (!SettingsBackup.CreateBefore(Settings, BackupReason.Restore, "恢复配置", false))
		{
			return;
		}
		Log.Info($"恢复配置：{file}");
		App.Current.RestartWithSettings(restored);
	}

	/// <summary>
	/// 分辨率或显示器变化后，把跑到屏幕外的分区拉回可见区域。
	/// </summary>
	public void EnsureAllOnScreen()
	{
		foreach (var window in _windows)
		{
			var model = window.Model;
			// 卷起的分区看收在边上的那一条（向下卷起时在展开范围的底部）
			var visible = window.GetLayoutBounds();
			var probe = new POINT(visible.Left + visible.Width / 2, visible.Top + Math.Min(10, visible.Height / 2));
			if (MonitorFromPoint(probe, MONITOR_DEFAULTTONULL) != IntPtr.Zero)
			{
				continue;
			}
			var (work, _) = GetMonitorWorkArea(MonitorFromPoint(probe, MONITOR_DEFAULTTONEAREST));
			model.Width = Math.Min(model.Width, work.Width);
			model.X = Math.Clamp(model.X, work.Left, work.Right - model.Width);
			bool rolledDown = model.RolledUp && model.RollEdge == RollEdge.Bottom;
			if (rolledDown)
			{
				model.Height = Math.Min(model.Height, work.Height);
			}
			model.Y = Math.Clamp(model.Y, work.Top, Math.Max(work.Top, rolledDown ? work.Bottom - model.Height : work.Bottom - 40));
			window.ApplyBounds();
			SaveSoon();
			_takeover?.RelayoutSoon();
		}
	}

	/// <summary>
	/// 托盘菜单「重置分区位置」：把跑出屏幕、压在任务栏下面的分区拉回所在显示器的工作区，拉回后压住别的分区时滑到最近的空位。
	/// 同组的标签位置相同，各自算出的结果也相同。
	/// </summary>
	public void ResetFencePositions()
	{
		int count = 0;
		foreach (var window in _windows)
		{
			var layout = window.GetLayoutBounds();
			if (PullIntoWorkArea(layout) is not RECT pulled)
			{
				continue;
			}
			var target = FindFreeSpot(window, pulled) ?? pulled;
			window.Model.X += target.Left - layout.Left;
			window.Model.Y += target.Top - layout.Top;
			window.ApplyBounds();
			count++;
		}
		Log.Info($"重置分区位置：拉回 {count} 个分区");
		if (count > 0)
		{
			SaveSoon();
			_takeover?.RelayoutSoon();
		}
	}

	/// <summary>
	/// rect（物理像素，卷起的分区传收起的那一条）四个角都在某个显示器的工作区里时返回 null；否则返回收进最近的显示器工作区后的范围，
	/// 大小不变，比工作区还大时靠左上对齐。跑出屏幕、压在任务栏下面的分区据此拉回来，跨在两个显示器上的不算。
	/// </summary>
	public static RECT? PullIntoWorkArea(RECT rect)
	{
		if (InWorkArea(rect.Left, rect.Top) && InWorkArea(rect.Right - 1, rect.Top)
				&& InWorkArea(rect.Left, rect.Bottom - 1) && InWorkArea(rect.Right - 1, rect.Bottom - 1))
		{
			return null;
		}
		var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST));
		int left = Math.Clamp(rect.Left, work.Left, Math.Max(work.Left, work.Right - rect.Width));
		int top = Math.Clamp(rect.Top, work.Top, Math.Max(work.Top, work.Bottom - rect.Height));
		return new RECT(left, top, left + rect.Width, top + rect.Height);
	}

	static bool InWorkArea(int x, int y)
	{
		var monitor = MonitorFromPoint(new POINT(x, y), MONITOR_DEFAULTTONULL);
		if (monitor == IntPtr.Zero)
		{
			return false;
		}
		var (work, _) = GetMonitorWorkArea(monitor);
		return x >= work.Left && x < work.Right && y >= work.Top && y < work.Bottom;
	}

	public void SaveSoon()
	{
		_saveTimer.Stop();
		_saveTimer.Start();
	}

	public void SaveNow()
	{
		_saveTimer.Stop();
		try
		{
			SettingsStore.Save(Settings);
		}
		catch (Exception ex)
		{
			Log.Error("保存配置失败", ex);
		}
	}

	#endregion

	#region 界面入口

	public void ShowSettings()
	{
		if (ComponentDispatcher.IsThreadModal)
		{
			return;
		}
		if (_settingsWindow == null)
		{
			_settingsWindow = new SettingsWindow(this);
			_settingsWindow.Closed += (_, _) => _settingsWindow = null;
			_settingsWindow.Show();
		}
		if (_settingsWindow.WindowState == WindowState.Minimized)
		{
			_settingsWindow.WindowState = WindowState.Normal;
		}
		_settingsWindow.Activate();
	}

	/// <summary>
	/// 设置窗口开着（下载失败时据此决定要不要另发通知）。
	/// </summary>
	public bool IsSettingsOpen => _settingsWindow != null;

	/// <summary>
	/// 打开设置窗口并切到指定的页（导航里的名称）。
	/// </summary>
	public void ShowSettingsPage(string page)
	{
		ShowSettings();
		_settingsWindow?.ShowPage(page);
	}

	/// <summary>
	/// 托盘「检查更新…」和自动检查的通知点开：打开设置的「关于」页，在页里手动检查一次（不弹对话框）。
	/// </summary>
	public void ShowUpdateInSettings()
	{
		ShowSettingsPage("关于");
		_ = Updater.CheckAsync(true);
	}

	void ShowTrayMenu(POINT point)
	{
		if (_tray == null || ComponentDispatcher.IsThreadModal)
		{
			return;
		}
		bool autoStart = AutoStart.IsEnabled();
		bool allLocked = AllLocked;
		using var menu = new NativeMenu();
		menu.Add("新建分区", () => CreateFence(editTitle: true));
		menu.Add("新建文件夹映射分区…", () => CreatePortalFence());
		menu.AddSubMenu("新建智能分区", sub =>
		{
			foreach (var template in SmartTemplates.All)
			{
				sub.Add(template.Title, () => CreateSmartFence(template));
			}
			sub.AddSeparator();
			sub.Add("自定义条件…", () => CreateSmartFence(null));
		});
		menu.Add("一键整理桌面…", Organizer.OrganizeInteractive);
		menu.AddSeparator();
		menu.AddSubMenu("双击桌面隐藏", sub =>
		{
			foreach (var target in Enum.GetValues<HideTarget>())
			{
				sub.Add(target.DisplayName(), () => SetDoubleClickTarget(target), isChecked: Settings.DoubleClickTarget == target, radio: true);
			}
		}, enabled: Settings.DoubleClickToHide);
		menu.Add("隐私模式", () => SetPrivacyMode(!Settings.PrivacyMode), isChecked: Settings.PrivacyMode);
		menu.Add("锁定所有分区", () => SetAllLocked(!allLocked), isChecked: allLocked, enabled: _windows.Count > 0);
		menu.Add("重置分区位置", ResetFencePositions, enabled: _windows.Count > 0);
		menu.AddSeparator();
		menu.Add("设置…", ShowSettings, isDefault: true);
		menu.Add("开机自动启动", () => SetAutoStart(!autoStart), isChecked: autoStart);
		if (!StoreEdition.IsStore)
		{
			menu.Add("检查更新…", ShowUpdateInSettings);
		}
		menu.AddSeparator();
		menu.Add("退出", App.Current.ExitApp);
		menu.Show(_tray.Handle, point);
	}

	/// <summary>
	/// 开关开机自启，写入失败时提示；返回是否成功。
	/// </summary>
	public bool SetAutoStart(bool enabled)
	{
		try
		{
			AutoStart.SetEnabled(enabled);
			return true;
		}
		catch (Exception ex)
		{
			Log.Warn("设置开机自启失败", ex);
			MessageDialog.Show("开机自动启动", $"设置失败：{ex.Message}", "确定");
			return false;
		}
	}

	/// <summary>
	/// 按设置注册速览的全局快捷键；返回是否成功（没设快捷键也算成功），被其他程序占用时失败。
	/// </summary>
	public bool ApplyPeekHotkey()
	{
		if (_tray == null || _tray.SetHotkey(TrayIcon.PeekHotkeyId, Hotkey.Parse(Settings.PeekHotkey)))
		{
			return true;
		}
		Log.Warn($"速览快捷键 {Settings.PeekHotkey} 注册失败，可能已被其他程序占用");
		return false;
	}

	/// <summary>
	/// 在设置里录入新快捷键期间先注销速览的快捷键，免得按下时进入速览；录完由 ApplyPeekHotkey 重新注册。
	/// </summary>
	public void SuspendPeekHotkey() => _tray?.SetHotkey(TrayIcon.PeekHotkeyId, null);

	void OnHotkeyPressed(int id)
	{
		switch (id)
		{
			case TrayIcon.PeekHotkeyId:
				if (_peeking)
				{
					EndPeek(true);
				}
				else
				{
					StartPeek();
				}
				break;
			case TrayIcon.EscapeHotkeyId:
				EndPeek(true);
				break;
			case TrayIcon.PrivacyHotkeyId:
				SetPrivacyMode(!Settings.PrivacyMode);
				break;
		}
	}

	#region 隐私模式

	/// <summary>
	/// 按设置注册隐私模式的全局快捷键；返回是否成功（没设快捷键也算成功），被其他程序占用时失败。
	/// </summary>
	public bool ApplyPrivacyHotkey()
	{
		if (_tray == null || _tray.SetHotkey(TrayIcon.PrivacyHotkeyId, Hotkey.Parse(Settings.PrivacyHotkey)))
		{
			return true;
		}
		Log.Warn($"隐私模式快捷键 {Settings.PrivacyHotkey} 注册失败，可能已被其他程序占用");
		return false;
	}

	/// <summary>
	/// 在设置里录入新快捷键期间先注销隐私模式的快捷键，录完由 ApplyPrivacyHotkey 重新注册。
	/// </summary>
	public void SuspendPrivacyHotkey() => _tray?.SetHotkey(TrayIcon.PrivacyHotkeyId, null);

	/// <summary>
	/// 打开或关掉隐私模式（托盘菜单、快捷键、桌面右键菜单、设置），设置窗口开着时跟着更新。
	/// </summary>
	public void SetPrivacyMode(bool on)
	{
		if (Settings.PrivacyMode == on)
		{
			return;
		}
		Settings.PrivacyMode = on;
		Log.Info(on ? "打开隐私模式" : "关掉隐私模式");
		SaveSoon();
		ApplyPrivacy();
		_settingsWindow?.RefreshPrivacyMode();
	}

	/// <summary>
	/// 给分区上密码锁之前：用密码解锁时还没设密码就先设一个；用 Windows Hello 时确认它能用，用不了又没有备用密码就不能上锁。
	/// 返回能不能上锁。
	/// </summary>
	public async Task<bool> PrepareFenceLockAsync()
	{
		if (Settings.FenceLockMethod == FenceLockMethod.Password)
		{
			if (Settings.FenceLockPassword != null)
			{
				return true;
			}
			var stored = PasswordDialog.AskNew("设置分区密码",
					"上了密码锁的分区要输入这个密码才显示里面的图标，卷起或鼠标离开后自动重新锁上。所有分区共用这一个密码，可以在设置的「隐私模式」页修改，也可以改用 Windows Hello 解锁。", null);
			if (stored == null)
			{
				return false;
			}
			Settings.FenceLockPassword = stored;
			Log.Info("设置了分区密码锁的密码");
			SaveSoon();
			return true;
		}
		var availability = await WindowsHello.CheckAvailabilityAsync();
		if (availability == WindowsHello.Availability.Available || Settings.FenceLockPassword != null)
		{
			return true;
		}
		Log.Warn($"上密码锁失败：解锁方式是 Windows Hello，但{WindowsHello.Describe(availability)}，也没有备用密码");
		MessageDialog.Show("没法上锁", $"解锁方式选的是 Windows Hello，但{WindowsHello.Describe(availability)}，也没有设备用密码，上了锁就打不开了。\n\n可以在 Windows 设置里设置 Windows Hello，或者在 MyDesktop 设置的「隐私模式」页改用密码解锁、设一个备用密码。", "确定");
		return false;
	}

	/// <summary>
	/// 验证分区密码锁：按设置用密码或 Windows Hello。
	/// Windows Hello 用不了（没设 PIN、没有设备、被策略禁用、设备正忙）时说明原因：设了备用密码就改用密码，没设就验证不了。返回是否通过。
	/// </summary>
	public async Task<bool> VerifyFenceLockAsync(FenceWindow requester, string title, string message)
	{
		_verifyTarget = requester;
		if (Settings.FenceLockMethod == FenceLockMethod.Password)
		{
			return PasswordDialog.Verify(title, message, Settings.FenceLockPassword!);
		}
		// 系统的 Hello 验证框没法由程序关掉（取消异步操作、关掉它所属的窗口都关不掉，实测），
		// 所以开着时再点别的分区不再弹第二个，共用这一个；验证通过只解开最后点的那个分区。
		// 点别的分区时验证框失去了焦点，点击处理完后把它找回前台，接着就能输 PIN（Max 要求）
		if (_helloVerify != null)
		{
			_dispatcher.BeginInvoke(FocusHelloDialog, DispatcherPriority.Input);
		}
		var verify = _helloVerify ??= VerifyWithHelloAsync(title, message);
		bool verified;
		try
		{
			verified = await verify;
		}
		finally
		{
			if (_helloVerify == verify)
			{
				_helloVerify = null;
			}
		}
		return verified && _verifyTarget == requester;
	}

	// 正在进行的 Windows Hello 验证；最后点的、验证通过后要解开的分区；验证框所属的临时窗口
	Task<bool>? _helloVerify;
	FenceWindow? _verifyTarget;
	IntPtr _helloOwner;

	/// <summary>
	/// 正在等验证框的分区又被点了（第三次及以后的点击）：验证通过后改成解开它，并把验证框找回前台。
	/// </summary>
	public void RetargetVerification(FenceWindow requester)
	{
		if (_helloVerify == null)
		{
			return;
		}
		_verifyTarget = requester;
		_dispatcher.BeginInvoke(FocusHelloDialog, DispatcherPriority.Input);
	}

	/// <summary>
	/// 把正开着的 Hello 验证框（系统进程的窗口，挂在 _helloOwner 名下）切回前台，键盘焦点回到它的 PIN 输入框。
	/// </summary>
	void FocusHelloDialog()
	{
		if (_helloOwner == IntPtr.Zero)
		{
			return;
		}
		IntPtr dialog = IntPtr.Zero;
		EnumWindows((hwnd, _) =>
		{
			if (IsWindowVisible(hwnd) && GetWindow(hwnd, GW_OWNER) == _helloOwner)
			{
				dialog = hwnd;
				return false;
			}
			return true;
		}, IntPtr.Zero);
		if (dialog == IntPtr.Zero)
		{
			Log.Warn("没找到正开着的 Windows Hello 验证框，没法切回前台");
			return;
		}
		if (!ForceForegroundWindow(dialog))
		{
			Log.Warn("把 Windows Hello 验证框切回前台失败");
		}
	}

	async Task<bool> VerifyWithHelloAsync(string title, string message)
	{
		string reason;
		var availability = await WindowsHello.CheckAvailabilityAsync();
		if (availability == WindowsHello.Availability.Available)
		{
			WindowsHello.Result result;
			// 验证框不挂在分区上：分区在桌面层（普通窗口最下面），挂在它名下的验证框跟着落到下面、和分区叠在一起（实测）。
			// 挂在一个临时的、看不见的置顶小窗口上，验证框就在所有窗口上面；也免得系统进程的窗口和分区窗口建立跨进程的所属关系
			var owner = CreateVerifyOwner();
			_helloOwner = new WindowInteropHelper(owner).Handle;
			try
			{
				result = await WindowsHello.RequestVerificationAsync(_helloOwner, message);
			}
			finally
			{
				_helloOwner = IntPtr.Zero;
				owner.Close();
			}
			Log.Info($"Windows Hello 验证：{WindowsHello.Describe(result)}");
			// 用户自己取消、或者失败次数太多：就是没通过，不再换成密码
			if (result is WindowsHello.Result.Verified or WindowsHello.Result.Canceled or WindowsHello.Result.RetriesExhausted)
			{
				return result == WindowsHello.Result.Verified;
			}
			reason = WindowsHello.Describe(result);
		}
		else
		{
			reason = WindowsHello.Describe(availability);
		}
		Log.Warn($"Windows Hello 用不了：{reason}；{(Settings.FenceLockPassword != null ? "改用备用密码" : "没有备用密码")}");
		if (Settings.FenceLockPassword is string stored)
		{
			return PasswordDialog.Verify(title, $"Windows Hello 现在用不了（{reason}），请输入备用密码。", stored);
		}
		MessageDialog.Show(title, $"Windows Hello 现在用不了：{reason}。\n\n设置好 Windows Hello 后再试；或者在 MyDesktop 设置的「隐私模式」页设一个备用密码，用密码解锁。", "确定");
		return false;
	}

	/// <summary>
	/// Windows Hello 验证框的所属窗口：鼠标所在显示器工作区正中的 1×1 透明置顶窗口，不进任务栏。用完由调用方关掉。
	/// </summary>
	static Window CreateVerifyOwner()
	{
		var (work, scale) = GetMonitorWorkArea(MonitorFromPoint(NativeMethods.GetCursorPos(), MONITOR_DEFAULTTONEAREST));
		var owner = new Window
		{
			Title = "MyDesktop",
			WindowStyle = WindowStyle.None,
			AllowsTransparency = true,
			Background = Brushes.Transparent,
			ResizeMode = ResizeMode.NoResize,
			ShowInTaskbar = false,
			Topmost = true,
			WindowStartupLocation = WindowStartupLocation.Manual,
			Width = 1,
			Height = 1,
			Left = (work.Left + work.Width / 2) / scale,
			Top = (work.Top + work.Height / 2) / scale,
		};
		owner.Show();
		return owner;
	}

	/// <summary>
	/// 在设置里换分区密码锁的解锁方式。换成 Windows Hello：先确认它能用，并当场验证一次；换成密码：还没设密码就先设一个。返回是否换了。
	/// </summary>
	public async Task<bool> SetFenceLockMethodAsync(FenceLockMethod method, IntPtr owner)
	{
		if (method == Settings.FenceLockMethod)
		{
			return false;
		}
		switch (method)
		{
			case FenceLockMethod.WindowsHello:
				var availability = await WindowsHello.CheckAvailabilityAsync();
				if (availability != WindowsHello.Availability.Available)
				{
					MessageDialog.Show("Windows Hello 用不了", $"{WindowsHello.Describe(availability)}。可以在 Windows 设置 → 账户 → 登录选项里设置 PIN、指纹或人脸。", "确定");
					return false;
				}
				var result = await WindowsHello.RequestVerificationAsync(owner, "验证一次，之后分区密码锁用 Windows Hello 解锁");
				if (result != WindowsHello.Result.Verified)
				{
					Log.Info($"改用 Windows Hello 解锁未完成：{WindowsHello.Describe(result)}");
					return false;
				}
				break;
			case FenceLockMethod.Password:
				if (Settings.FenceLockPassword == null && !ChangeFenceLockPassword())
				{
					return false;
				}
				break;
		}
		Settings.FenceLockMethod = method;
		Log.Info($"分区密码锁改用{(method == FenceLockMethod.WindowsHello ? " Windows Hello" : "密码")}解锁");
		SaveSoon();
		return true;
	}

	/// <summary>
	/// 设置或修改分区密码锁的密码（设置窗口里，修改时先验证当前密码）。返回是否改了。
	/// </summary>
	public bool ChangeFenceLockPassword()
	{
		bool change = Settings.FenceLockPassword != null;
		var stored = PasswordDialog.AskNew(change ? "修改分区密码" : "设置分区密码",
				Settings.FenceLockMethod == FenceLockMethod.WindowsHello
						? "解锁方式是 Windows Hello，这个密码在 Hello 用不了时备用。所有分区共用这一个密码。"
						: "上了密码锁的分区要输入这个密码才显示里面的图标。所有分区共用这一个密码。", Settings.FenceLockPassword);
		if (stored == null)
		{
			return false;
		}
		Settings.FenceLockPassword = stored;
		Log.Info(change ? "修改了分区密码锁的密码" : "设置了分区密码锁的密码");
		SaveSoon();
		return true;
	}

	/// <summary>
	/// 清除分区密码锁的密码（先验证当前密码）。用密码解锁时所有分区的密码锁一起取消；用 Windows Hello 时只是去掉备用密码。返回是否清除了。
	/// </summary>
	public bool ClearFenceLockPassword()
	{
		bool hello = Settings.FenceLockMethod == FenceLockMethod.WindowsHello;
		if (Settings.FenceLockPassword is not string stored
				|| !PasswordDialog.Verify("清除分区密码", hello ? "输入当前密码。清除后 Windows Hello 用不了时就没有备用的解锁办法了。" : "输入当前密码。清除后所有分区的密码锁一起取消。", stored))
		{
			return false;
		}
		Settings.FenceLockPassword = null;
		if (hello)
		{
			Log.Info("清除了分区密码锁的备用密码");
			SaveSoon();
			return true;
		}
		foreach (var window in _windows)
		{
			window.RemovePasswordLock();
		}
		Log.Info("清除了分区密码锁的密码，取消了所有分区的密码锁");
		SaveSoon();
		return true;
	}

	/// <summary>
	/// 按设置和此刻前台算出要打码的内容，交给各窗口（见 Views/Privacy）。
	/// </summary>
	public void ApplyPrivacy()
	{
		var reveal = Settings.PrivacyReveal;
		bool obscure = Settings.PrivacyMode && !(reveal == PrivacyReveal.DesktopActive && _desktopActive);
		var areas = Settings.PrivacyAreas;
		PrivacyMask Mask(PrivacyContent content) => new(obscure && content.Icons, obscure && content.Names, obscure && content.Titles);
		Privacy.Update(new PrivacyState(Mask(areas.DesktopIcons), Mask(areas.DesktopFences), Mask(areas.PortalFences), Mask(areas.SmartFences),
				reveal == PrivacyReveal.Hover, Settings.PrivacyBlurLevel));
	}

	/// <summary>
	/// 「桌面在前台」：资源管理器的桌面，或本程序除设置窗口（和它弹出的对话框）以外的窗口（分区、桌面图标层、速览的搜索框、对话框）。
	/// </summary>
	bool IsPrivacyDesktop(IntPtr hwnd)
	{
		if (DesktopHost.IsDesktopSurface(hwnd))
		{
			return true;
		}
		GetWindowThreadProcessId(hwnd, out uint process);
		if (process != (uint)Environment.ProcessId)
		{
			return false;
		}
		var settings = _settingsWindow == null ? IntPtr.Zero : new WindowInteropHelper(_settingsWindow).Handle;
		return settings == IntPtr.Zero || (hwnd != settings && GetWindow(hwnd, GW_OWNER) != settings);
	}

	void OnPrivacyForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint time)
	{
		// 由系统直接回调，异常不会进入 WPF 的未处理异常流程，必须就地捕获，否则进程会被终止
		try
		{
			// 点击、框选时前台可能短暂变成「无」（见 DesktopMouseWatcher），不算离开桌面
			if (hwnd == IntPtr.Zero)
			{
				return;
			}
			if (DesktopHost.IsDesktopSurface(hwnd))
			{
				FilePreview.NotifyDesktopFocused();
			}
			bool active = IsPrivacyDesktop(hwnd);
			if (active != _desktopActive)
			{
				_desktopActive = active;
				ApplyPrivacy();
			}
		}
		catch (Exception ex)
		{
			Log.Warn("隐私模式处理前台切换失败", ex);
		}
	}

	#endregion

	/// <summary>
	/// 速览：把图标层、亚克力和分区临时置顶（和显示桌面时的临时置顶同一套，DesktopHost.Lift），压在当前窗口上面，
	/// 下面垫一层半透明遮罩接住空白处的点击，同时弹出搜索框（列出常用和全部图标，可以直接打字搜索）。
	/// 按 Esc、点空白处、再按一次快捷键或打开了图标时恢复（EndPeek）。不改任何窗口的 owner 或 parent。
	/// </summary>
	void StartPeek()
	{
		if (_peeking || ComponentDispatcher.IsThreadModal)
		{
			return;
		}
		_peeking = true;
		foreach (var window in _windows)
		{
			window.SetPeekReveal(true);
		}
		_peekPreviousForeground = GetForegroundWindow();
		_unliftTimer.Stop();
		_searchWindow?.Dismiss();
		try
		{
			if (_peekBackdrop == null)
			{
				_peekBackdrop = new PeekBackdrop();
				_peekBackdrop.Clicked += () => EndPeek(true);
			}
			_peekBackdrop.Show();
		}
		catch (Exception ex)
		{
			// 没有遮罩就接不住空白处的点击，仍可用 Esc 和快捷键退出
			Log.Warn("显示速览遮罩失败", ex);
		}
		DesktopHost.Lift(_windows.Select(w => w.Handle));
		bool escape = _tray?.SetEscapeHotkey(true) == true;
		if (!escape)
		{
			Log.Warn("速览时注册 Esc 失败，可能已被其他程序占用：只能点空白处或再按一次快捷键退出");
		}
		_searchWindow ??= new SearchWindow(OpenFromSearch);
		_searchWindow.Popup(SearchEntries());
		Log.Info($"进入速览：{_windows.Count(w => w.IsVisible)} 个分区");
	}

	/// <summary>
	/// 结束速览，分区和图标层回到桌面之上、普通窗口之下。
	/// </summary>
	/// <param name="restoreForeground">把前台还给进入速览前的窗口；打开图标时不还，让打开的程序在前面。</param>
	void EndPeek(bool restoreForeground)
	{
		if (!_peeking)
		{
			return;
		}
		_peeking = false;
		foreach (var window in _windows)
		{
			window.SetPeekReveal(false);
		}
		_tray?.SetEscapeHotkey(false);
		_peekBackdrop?.Hide();
		_searchWindow?.Dismiss();
		DesktopHost.Unlift(_windows.Select(w => w.Handle));
		KeepFencesAboveDesktop();
		if (restoreForeground && _peekPreviousForeground != IntPtr.Zero && IsWindow(_peekPreviousForeground))
		{
			SetForegroundWindow(_peekPreviousForeground);
		}
		_peekPreviousForeground = IntPtr.Zero;
		Log.Info(restoreForeground ? "退出速览" : "打开图标，退出速览");
	}

	/// <summary>
	/// 在通知区显示一条提示，不打断正在做的事。
	/// </summary>
	public void ShowNotice(string title, string text) => _tray?.ShowBalloon(title, text);

	void OpenFromSearch(FenceItem item) => ItemOps.Open(_tray?.Handle ?? IntPtr.Zero, [item], true);

	/// <summary>
	/// 可以搜索的图标：各桌面分区里的和桌面上散放的；映射分区显示的是文件夹内容，不算桌面图标。
	/// </summary>
	List<SearchWindow.Entry> SearchEntries()
	{
		var entries = new List<SearchWindow.Entry>();
		// 上了密码锁的分区里的图标不进搜索（解锁着也不进：速览不经过分区本身，没法跟着它重新锁上）
		foreach (var window in _windows.Where(w => !w.Model.IsPortal && !w.Model.PasswordLocked))
		{
			entries.AddRange(window.Items.Select(item => new SearchWindow.Entry(item, $"分区：{window.Model.Title}", PrivacyArea.DesktopFences)));
		}
		if (_takeover != null)
		{
			entries.AddRange(_takeover.LooseItems.Select(item => new SearchWindow.Entry(item, "桌面", PrivacyArea.DesktopIcons)));
		}
		return entries;
	}

	void ShowWelcome()
	{
		var message = "MyDesktop 用分区把桌面上的图标分门别类地收纳起来。\n\n"
				+ "要现在按文件类型一键整理桌面吗？整理只是把图标归入各个分区，文件仍留在桌面文件夹里，不会被移动；随时可以把图标拖回桌面。\n\n"
				+ (AutoStart.StoreEnabledByDefault ? "已开启开机自动启动。不需要的话，右键托盘图标，取消勾选「开机自动启动」。\n\n" : string.Empty)
				+ "小提示：双击桌面空白处可以隐藏/显示所有图标和分区；右键托盘图标可以新建分区或打开设置。";
		int choice = MessageDialog.Show("欢迎使用 MyDesktop", message, "一键整理桌面", "先创建一个空分区", "稍后");
		if (choice == 0)
		{
			Organizer.OrganizeInteractive();
		}
		else if (choice == 1)
		{
			CreateFence(editTitle: true);
		}
		else
		{
			_tray?.ShowBalloon("MyDesktop 已在后台运行", "右键托盘图标可以新建分区或打开设置。");
		}
	}

	/// <summary>
	/// 升级后第一次启动时（不论自动更新还是手动安装）在通知区域提示一次已更新到的版本；第一次安装、重装同一版本不提示。
	/// 旧版本没有记录上次运行的版本，有配置文件就算是从旧版本升级上来的。
	/// </summary>
	/// <summary>
	/// 升级上来的配置第一次启动时补上快捷方式分类规则，插在「快捷方式」规则前面，用户原有的规则、顺序和内容都不动；
	/// 同名的、同一类别已经有规则的跳过。找不到名为「快捷方式」的规则（删了或改了名）时不插，不猜位置。
	/// 只做一次（CategoryRulesMigrated），之后用户删掉这几条也不再加回来。新装的默认规则里已经有，直接记为做过。
	/// </summary>
	void MigrateCategoryRules(bool firstRun)
	{
		if (Settings.CategoryRulesMigrated)
		{
			return;
		}
		Settings.CategoryRulesMigrated = true;
		SaveSoon();
		if (firstRun)
		{
			return;
		}
		var rules = Settings.Rules;
		var added = new List<string>();
		var skipped = new List<string>();
		int index = rules.FindIndex(r => !r.IsFallback && r.Name == "快捷方式");
		if (index < 0)
		{
			Log.Info($"补快捷方式分类规则：没有名为「快捷方式」的规则（可能删了或改了名），不插入 {string.Join("、", OrganizeRule.DefaultShortcutCategories.Keys)}");
			return;
		}
		foreach (var category in OrganizeRule.DefaultShortcutCategories.Keys)
		{
			if (rules.Any(r => r.Name == category || string.Equals(r.ShortcutCategory.Trim(), category, StringComparison.OrdinalIgnoreCase)))
			{
				skipped.Add(category);
				continue;
			}
			rules.Insert(index++, OrganizeRule.CreateCategoryRules([category])[0]);
			added.Add(category);
		}
		Log.Info($"补快捷方式分类规则：插在「快捷方式」规则前面 {(added.Count > 0 ? string.Join("、", added) : "无")}；"
				+ $"已有同名或同类别规则而跳过 {(skipped.Count > 0 ? string.Join("、", skipped) : "无")}");
	}

	void NotifyIfUpgraded(bool firstRun)
	{
		var current = Updater.CurrentVersion;
		bool upgraded = Version.TryParse(Settings.LastRunVersion, out var last) ? last < current : !firstRun;
		if (Settings.LastRunVersion != current.ToString(3))
		{
			Settings.LastRunVersion = current.ToString(3);
			SaveSoon();
		}
		if (upgraded)
		{
			_dispatcher.InvokeAsync(() => _tray?.ShowBalloon($"MyDesktop 已更新到 {current.ToString(3)}", "新版本已安装完成，分区和设置保持不变。"), DispatcherPriority.Background);
		}
	}

	/// <summary>
	/// 以管理员身份运行时，Windows 不给本进程加载以打包方式注册的右键扩展（火绒、WinRAR 等新版都这样注册），图标右键菜单会少这些项（实测）。
	/// 第一次以管理员身份运行时在通知区提示一次。
	/// </summary>
	void NotifyIfElevated()
	{
		if (!Environment.IsPrivilegedProcess || Settings.ElevatedNoticeShown)
		{
			return;
		}
		Settings.ElevatedNoticeShown = true;
		SaveSoon();
		_dispatcher.InvokeAsync(() => _tray?.ShowBalloon("MyDesktop 正以管理员身份运行", "图标右键菜单会缺少火绒、WinRAR 等部分软件的菜单项。以普通权限启动即可恢复。"),
				DispatcherPriority.Background);
	}

	/// <summary>
	/// 运行本程序的 .NET 运行时低于安装包要求的最低版本时（装过旧版运行时、安装包更新运行时又失败了），在通知区提示，
	/// 点击通知用默认浏览器下载新版运行时。同一天最多提示一次（RuntimeNoticeDate）。
	/// </summary>
	void NotifyIfRuntimeOutdated()
	{
		var current = Environment.Version;
		if (current >= MinimumRuntime)
		{
			return;
		}
		Log.Warn($".NET 运行时 {current} 低于最低版本 {MinimumRuntime}");
		var today = DateTime.Today;
		if (Settings.RuntimeNoticeDate?.Date == today)
		{
			return;
		}
		Settings.RuntimeNoticeDate = today;
		SaveSoon();
		_dispatcher.InvokeAsync(() => _tray?.ShowBalloon(".NET 运行时版本过旧",
				$"MyDesktop 正在用 .NET 桌面运行时 {current.ToString(3)}，建议更新到 {MinimumRuntime.ToString(3)} 或更新版本。点击此处下载。",
				OpenRuntimeDownload), DispatcherPriority.Background);
	}

	static void OpenRuntimeDownload()
	{
		try
		{
			// 经资源管理器打开，下载用的浏览器不继承 MyDesktop 的 Job 限制
			ExplorerShell.Open(RuntimeDownloadUrl, AppPaths.DataDir);
		}
		catch (Exception ex)
		{
			Log.Warn("打开 .NET 运行时下载链接失败", ex);
			MessageDialog.Show(".NET 运行时版本过旧", $"没能打开浏览器，请手动打开下面的链接下载：\n\n{RuntimeDownloadUrl}", "确定");
		}
	}

	/// <summary>
	/// 在通知区弹出通知（系统显示为 Windows 通知）；clicked 是用户点击这条通知时要做的事。
	/// </summary>
	public void ShowNotification(string title, string text, Action clicked) => _tray?.ShowBalloon(title, text, clicked);

	#endregion

	#region 内部实现

	/// <summary>
	/// 缩放比例变化后让各分区按新的比例显示：先调整位置和大小，再让窗口按新的 DPI 重新摆放；
	/// 改大小也没跟上 DPI 的窗口关掉重开。
	/// </summary>
	public void RefreshWindowsDpi()
	{
		// 缩放比例的变化可能伴随着显示器增减，先换成新显示器组合下的布局
		if (SwitchDisplayLayout())
		{
			SaveSoon();
		}
		if (AdaptLayoutToDpi())
		{
			SaveSoon();
		}
		foreach (var window in _windows.ToList())
		{
			window.RefreshDpi();
			// 标签组里没显示的标签收不到缩放变化，等切过去显示时再按新比例摆放，不用重开
			if (!IsHiddenTab(window) && window.HasStaleDpi())
			{
				Log.Warn($"分区「{window.Model.Title}」没跟上缩放比例变化，重新打开窗口");
				_windows.Remove(window);
				window.CloseForReal();
				OpenWindow(window.Model);
			}
		}
		RefreshAllTabs();
		ResolveRemappedOverlaps();
		_takeover?.RelayoutSoon();
	}

	/// <summary>
	/// 显示器组合变了（接上或拔掉显示器、改分辨率）时换成新组合下的布局，并按新位置摆放分区窗口。
	/// </summary>
	void ApplyDisplayLayout()
	{
		if (!SwitchDisplayLayout())
		{
			return;
		}
		foreach (var window in _windows)
		{
			// 移到 DPI 不同的显示器上时 WPF 会按新 DPI 缩放窗口，第二次把尺寸校正回保存的物理像素
			window.ApplyBounds();
			window.ApplyBounds();
		}
		ResolveRemappedOverlaps();
		SaveSoon();
		_takeover?.RelayoutSoon();
	}

	/// <summary>
	/// 显示器组合变了：分区现在的布局记到原来的组合下，新组合以前用过的恢复当时的布局（如重新接上外接显示器时分区回到原处），
	/// 没用过的按原显示器上的相对位置和比例换算到新组合的显示器上（RemapToDisplays），换算后压住别的分区的，
	/// 等窗口按新位置摆好后由 ResolveRemappedOverlaps 挪到空位。
	/// </summary>
	/// <returns>显示器组合变了时返回 true。</returns>
	bool SwitchDisplayLayout()
	{
		var key = CurrentDisplayKey();
		var old = Settings.DisplayKey;
		// 显示器切换过程中可能短暂枚举不到显示器，不当作新组合
		if (key.Length == 0 || key == old)
		{
			return false;
		}
		Settings.DisplayKey = key;
		// 旧版本配置没记录显示器组合，按当前的看待
		if (old == null)
		{
			return true;
		}
		Log.Info($"显示器组合变化：{old} → {key}");
		var unsaved = new List<FenceSettings>();
		foreach (var model in Settings.Fences)
		{
			model.LayoutByDisplay[old] = new FenceLayout(model.X, model.Y, model.Width, model.Height, model.LayoutDpi, model.RollEdge);
			if (model.LayoutByDisplay.TryGetValue(key, out var saved))
			{
				(model.X, model.Y, model.Width, model.Height) = (saved.X, saved.Y, saved.Width, saved.Height);
				(model.LayoutDpi, model.RollEdge) = (saved.Dpi, saved.RollEdge);
			}
			else
			{
				unsaved.Add(model);
			}
		}
		if (unsaved.Count > 0)
		{
			RemapToDisplays(unsaved, ParseDisplayKey(old));
		}
		return true;
	}

	/// <summary>
	/// 第一次到某个显示器组合时，把分区从原来的显示器换算到新组合的显示器上：
	/// 原显示器还在（范围不变）的不动；同样大小的显示器只是挪了坐标（如拔掉主显示器后笔记本屏幕成了主显示器）的整体平移；
	/// 原显示器没了的，优先放到新组合里没对应上的显示器，否则放到主显示器，位置和大小按原显示器到新显示器工作区的比例换算，
	/// 这样一块屏幕上的分区仍按原来的相对位置排开、彼此不重叠。换算过的分区记进 _remapped，之后再避开别的分区。
	/// </summary>
	void RemapToDisplays(List<FenceSettings> models, List<RECT> oldMonitors)
	{
		var newMonitors = new List<(RECT Bounds, RECT Work, double Scale)>();
		EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
		{
			var (work, scale) = GetMonitorWorkArea(monitor);
			newMonitors.Add((rect, work, scale));
			return true;
		}, IntPtr.Zero);
		if (newMonitors.Count == 0)
		{
			return;
		}
		var (primaryWork, _) = GetMonitorWorkArea(MonitorFromPoint(new POINT(0, 0), MONITOR_DEFAULTTOPRIMARY));
		int primary = Math.Max(0, newMonitors.FindIndex(m => SameRect(m.Work, primaryWork)));
		// 每个原显示器对应到新组合里的哪个显示器：先找范围完全相同的，再找大小相同的，剩下的找还没对应上的，都没有就是主显示器
		var targets = new int[oldMonitors.Count];
		var used = new HashSet<int>();
		Array.Fill(targets, -1);
		for (int i = 0; i < oldMonitors.Count; i++)
		{
			int same = newMonitors.FindIndex(m => SameRect(m.Bounds, oldMonitors[i]));
			if (same >= 0 && used.Add(same))
			{
				targets[i] = same;
			}
		}
		for (int i = 0; i < oldMonitors.Count; i++)
		{
			if (targets[i] < 0)
			{
				var old = oldMonitors[i];
				int sameSize = Enumerable.Range(0, newMonitors.Count).FirstOrDefault(j => !used.Contains(j)
						&& newMonitors[j].Bounds.Width == old.Width && newMonitors[j].Bounds.Height == old.Height, -1);
				if (sameSize >= 0 && used.Add(sameSize))
				{
					targets[i] = sameSize;
				}
			}
		}
		for (int i = 0; i < oldMonitors.Count; i++)
		{
			if (targets[i] < 0)
			{
				int spare = Enumerable.Range(0, newMonitors.Count).FirstOrDefault(j => !used.Contains(j), -1);
				targets[i] = spare >= 0 && used.Add(spare) ? spare : primary;
			}
		}
		foreach (var model in models)
		{
			var rect = new RECT(model.X, model.Y, model.X + model.Width, model.Y + model.Height);
			int from = OldMonitorOf(rect, oldMonitors);
			if (from < 0)
			{
				continue;
			}
			var source = oldMonitors[from];
			var (bounds, work, scale) = newMonitors[targets[from]];
			if (SameRect(bounds, source))
			{
				continue;
			}
			string before = $"({model.X},{model.Y},{model.Width}×{model.Height})";
			if (bounds.Width == source.Width && bounds.Height == source.Height)
			{
				model.X += bounds.Left - source.Left;
				model.Y += bounds.Top - source.Top;
			}
			else
			{
				double sx = (double)work.Width / source.Width;
				double sy = (double)work.Height / source.Height;
				int width = Math.Min(work.Width, Math.Max((int)Math.Round(model.Width * sx), (int)Math.Ceiling(RemapMinWidthDip * scale)));
				int height = Math.Min(work.Height, Math.Max((int)Math.Round(model.Height * sy), (int)Math.Ceiling(RemapMinHeightDip * scale)));
				int left = work.Left + (int)Math.Round((model.X - source.Left) * sx);
				int top = work.Top + (int)Math.Round((model.Y - source.Top) * sy);
				model.X = Math.Clamp(left, work.Left, work.Right - width);
				model.Y = Math.Clamp(top, work.Top, work.Bottom - height);
				(model.Width, model.Height) = (width, height);
				// 已按新显示器的大小换算过，不再按缩放比例之差缩放一次（见 AdaptLayoutToDpi）
				model.LayoutDpi = (int)Math.Round(scale * 96);
			}
			_remapped.Add(model.Id);
			Log.Info($"分区「{model.Title}」换算到新的显示器组合：{before} → ({model.X},{model.Y},{model.Width}×{model.Height})");
		}
	}

	/// <summary>
	/// 分区原来在哪个显示器上：中心所在的那个，中心不在任何显示器里时取离中心最近的；没有显示器时返回 -1。
	/// </summary>
	static int OldMonitorOf(RECT rect, List<RECT> monitors)
	{
		var center = new POINT((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
		int best = -1;
		long bestDistance = long.MaxValue;
		for (int i = 0; i < monitors.Count; i++)
		{
			var m = monitors[i];
			long dx = Math.Max(0, Math.Max(m.Left - center.X, center.X - (m.Right - 1)));
			long dy = Math.Max(0, Math.Max(m.Top - center.Y, center.Y - (m.Bottom - 1)));
			if (dx * dx + dy * dy < bestDistance)
			{
				best = i;
				bestDistance = dx * dx + dy * dy;
			}
		}
		return best;
	}

	static bool SameRect(RECT a, RECT b) => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

	/// <summary>
	/// 解析 CurrentDisplayKey 生成的显示器组合；格式不对说明配置被改坏了，直接抛出。
	/// </summary>
	static List<RECT> ParseDisplayKey(string key)
	{
		return key.Split(';').Select(part =>
		{
			var v = part.Split(',').Select(int.Parse).ToArray();
			if (v.Length != 4)
			{
				throw new FormatException($"显示器组合格式不对：{key}");
			}
			return new RECT(v[0], v[1], v[2], v[3]);
		}).ToList();
	}

	/// <summary>
	/// 换算到新显示器组合的分区压住了别的分区（如外接显示器上的分区挤到笔记本屏幕上原有的分区上）时，滑到最近的空位；
	/// 放不下的留在换算的位置并记日志。要在分区窗口按新位置摆好之后调用。
	/// </summary>
	void ResolveRemappedOverlaps()
	{
		if (_remapped.Count == 0)
		{
			return;
		}
		foreach (var window in _windows.Where(w => _remapped.Contains(w.Model.Id)))
		{
			var layout = window.GetLayoutBounds();
			if (FindFreeSpot(window, layout) is not RECT spot)
			{
				Log.Warn($"分区「{window.Model.Title}」换算到新的显示器组合后压住了别的分区，屏幕上没有足够的空位");
				continue;
			}
			if (spot.Left != layout.Left || spot.Top != layout.Top)
			{
				window.Model.X += spot.Left - layout.Left;
				window.Model.Y += spot.Top - layout.Top;
				window.ApplyBounds();
			}
		}
		_remapped.Clear();
		SaveSoon();
		_takeover?.RelayoutSoon();
	}

	/// <summary>
	/// 当前的显示器组合：各显示器的范围（物理像素）按位置排序后拼成的字符串，显示器增减、改分辨率或调整排列时都会变。
	/// </summary>
	static string CurrentDisplayKey()
	{
		var monitors = new List<RECT>();
		EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
		{
			monitors.Add(rect);
			return true;
		}, IntPtr.Zero);
		return string.Join(";", monitors.OrderBy(r => r.Left).ThenBy(r => r.Top).Select(r => $"{r.Left},{r.Top},{r.Right},{r.Bottom}"));
	}

	/// <summary>
	/// 分区所在显示器的缩放比例与保存位置大小时不同（包括程序没运行时改的），调整分区的位置和大小，让里面的图标排布和原来一样：
	/// 切回以前用过的缩放比例时恢复当时的布局；第一次到某个缩放比例时按新旧 DPI 之比缩放，
	/// 彼此相邻的分区作为一组整体缩放，贴着的屏幕边保持贴边，放大后屏幕放不下时缩到刚好放下。
	/// </summary>
	/// <returns>有分区的配置被改动时返回 true。</returns>
	bool AdaptLayoutToDpi()
	{
		bool changed = false;
		var toScale = new List<(FenceSettings Model, RECT Old, int OldDpi, int NewDpi)>();
		foreach (var model in Settings.Fences)
		{
			var rect = new RECT(model.X, model.Y, model.X + model.Width, model.Y + model.Height);
			int dpi = GetDpiForRect(rect);
			if (model.LayoutDpi == dpi)
			{
				continue;
			}
			changed = true;
			int oldDpi = model.LayoutDpi;
			model.LayoutDpi = dpi;
			// 旧版本配置没记录缩放比例，按当前的看待
			if (oldDpi == 0)
			{
				continue;
			}
			model.BoundsByDpi[oldDpi] = new FenceBounds(model.X, model.Y, model.Width, model.Height);
			if (model.BoundsByDpi.TryGetValue(dpi, out var saved))
			{
				(model.X, model.Y, model.Width, model.Height) = (saved.X, saved.Y, saved.Width, saved.Height);
			}
			else
			{
				toScale.Add((model, rect, oldDpi, dpi));
			}
		}
		foreach (var group in GroupAdjacent(toScale))
		{
			ScaleGroup(group);
		}
		return changed;
	}

	/// <summary>
	/// 把彼此相邻（间隔不超过吸附间距）的分区分成一组，一组分区整体缩放才不会互相重叠或拉开距离。
	/// </summary>
	List<List<(FenceSettings Model, RECT Old, int OldDpi, int NewDpi)>> GroupAdjacent(List<(FenceSettings Model, RECT Old, int OldDpi, int NewDpi)> items)
	{
		var groups = new List<List<(FenceSettings Model, RECT Old, int OldDpi, int NewDpi)>>();
		foreach (var item in items)
		{
			int near = (int)Math.Ceiling((Settings.SnapGap + 8) * item.OldDpi / 96.0);
			var touching = groups.Where(g => g.Any(other => Touches(item.Old, other.Old, near))).ToList();
			var merged = new List<(FenceSettings Model, RECT Old, int OldDpi, int NewDpi)> { item };
			foreach (var group in touching)
			{
				merged.AddRange(group);
				groups.Remove(group);
			}
			groups.Add(merged);
		}
		return groups;
	}

	static bool Touches(RECT a, RECT b, int near)
	{
		return a.Left < b.Right + near && b.Left < a.Right + near && a.Top < b.Bottom + near && b.Top < a.Bottom + near;
	}

	/// <summary>
	/// 以整组所贴的屏幕边（不贴边时为中心）为基点按新旧 DPI 之比缩放，再整体挪回工作区内。
	/// </summary>
	static void ScaleGroup(List<(FenceSettings Model, RECT Old, int OldDpi, int NewDpi)> group)
	{
		var box = group[0].Old;
		foreach (var (_, old, _, _) in group)
		{
			box = new RECT(Math.Min(box.Left, old.Left), Math.Min(box.Top, old.Top), Math.Max(box.Right, old.Right), Math.Max(box.Bottom, old.Bottom));
		}
		var (work, _) = GetMonitorWorkArea(MonitorFromRect(ref box, MONITOR_DEFAULTTONEAREST));
		double factor = (double)group[0].NewDpi / group[0].OldDpi;
		// 放大后整组超出屏幕的，只放大到刚好放下
		if (factor > 1)
		{
			factor = Math.Max(1, Math.Min(factor, Math.Min((double)work.Width / box.Width, (double)work.Height / box.Height)));
		}
		int edge = (int)Math.Ceiling(24 * group[0].OldDpi / 96.0);
		double anchorX = Math.Abs(box.Left - work.Left) <= edge ? box.Left
				: Math.Abs(box.Right - work.Right) <= edge ? box.Right : (box.Left + box.Right) / 2.0;
		double anchorY = Math.Abs(box.Top - work.Top) <= edge ? box.Top
				: Math.Abs(box.Bottom - work.Bottom) <= edge ? box.Bottom : (box.Top + box.Bottom) / 2.0;
		int Scale(int value, double anchor) => (int)Math.Round(anchor + (value - anchor) * factor);
		var scaled = group.Select(item => new RECT(Scale(item.Old.Left, anchorX), Scale(item.Old.Top, anchorY), Scale(item.Old.Right, anchorX), Scale(item.Old.Bottom, anchorY))).ToList();
		int left = scaled.Min(r => r.Left), top = scaled.Min(r => r.Top), right = scaled.Max(r => r.Right), bottom = scaled.Max(r => r.Bottom);
		int dx = left < work.Left ? work.Left - left : right > work.Right ? Math.Max(work.Left - left, work.Right - right) : 0;
		int dy = top < work.Top ? work.Top - top : bottom > work.Bottom ? Math.Max(work.Top - top, work.Bottom - bottom) : 0;
		for (int i = 0; i < group.Count; i++)
		{
			var model = group[i].Model;
			var rect = scaled[i];
			(model.X, model.Y, model.Width, model.Height) = (rect.Left + dx, rect.Top + dy, rect.Width, rect.Height);
		}
	}

	FenceWindow OpenWindow(FenceSettings model)
	{
		var window = new FenceWindow(this, model);
		_windows.Add(window);
		if (_flyInAtStartup && !model.IsPortal)
		{
			window.ExpectArrivals(model.Members);
		}
		window.ShowOnDesktop();
		if (_fencesHidden)
		{
			window.Hide();
		}
		return window;
	}

	/// <summary>
	/// Win+D 会把桌面窗口提到最前，切回其他窗口时桌面又回到底层；前台每次切换后都把分区摆回桌面正上方。
	/// </summary>
	void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint time)
	{
		// 由系统直接回调，异常不会进入 WPF 的未处理异常流程，必须就地捕获，否则进程会被终止
		try
		{
			DesktopHost.TraceZOrder("前台换成 {0}", hwnd);
			KeepFencesAboveDesktop();
			if (DesktopHost.IsWindows10)
			{
				DesktopDiagnostics.OnForegroundChanged(hwnd);
			}
			// Explorer 调整层级可能晚于前台切换，稍后再校正一次
			_zOrderTimer.Stop();
			_zOrderTimer.Start();
		}
		catch (Exception ex)
		{
			Log.Warn("处理前台切换失败", ex);
		}
	}

	/// <summary>
	/// 顶层窗口层级变化时立即响应：「显示桌面」把桌面提到最前的那一刻就把分区放回其上，
	/// 比等前台切换事件更早，避免能看到分区"后弹出来"。事件的 hwnd 为桌面根窗口时才是顶层窗口的层级变化。
	/// </summary>
	void OnZOrderChanged(IntPtr hook, uint eventType, IntPtr hwnd, int objectId, int childId, uint threadId, uint time)
	{
		if (hwnd != _rootWindow)
		{
			return;
		}
		try
		{
			DesktopHost.TraceZOrder("其他程序调整了层级");
			KeepFencesAboveDesktop();
		}
		catch (Exception ex)
		{
			Log.Warn("处理层级变化失败", ex);
		}
	}

	/// <summary>
	/// 查层级问题用：每 2 秒检查一次分区、亚克力窗口和桌面的上下关系（见 DesktopHost.CheckZOrder），连续两次不对才记日志，
	/// 免得把切换标签等一两帧的中间状态当成问题；恢复正常前不重复记。
	/// </summary>
	void StartZOrderCheck()
	{
		int failures = 0;
		var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		timer.Tick += (_, _) =>
		{
			var labels = new Dictionary<IntPtr, string>();
			var pairs = new List<(IntPtr, IntPtr)>();
			// 没显示的标签也查：分区没显示、它的亚克力却显示着也是问题
			foreach (var window in _windows)
			{
				labels[window.Handle] = $"分区「{window.Model.Title}」";
				if (window.BackdropHandle != IntPtr.Zero)
				{
					labels[window.BackdropHandle] = $"亚克力「{window.Model.Title}」";
				}
				pairs.Add((window.Handle, window.BackdropHandle));
			}
			var problem = DesktopHost.CheckZOrder(pairs, labels);
			failures = problem == null ? 0 : failures + 1;
			if (failures == 2)
			{
				Log.Warn($"层级不对：{problem}");
			}
		};
		timer.Start();
	}

	void KeepFencesAboveDesktop()
	{
		// 先摆好紧贴桌面的散放图标层，分区再压在它们之上
		_takeover?.KeepLayersAboveDesktop();
		var visible = _windows.Where(w => w.IsVisible).Select(w => w.Handle).ToList();
		// 分区夹在图标层和亚克力之间时，仅检查它是否在桌面上方会漏判；亚克力也必须紧贴图标层，不能隔着分区。
		if (visible.Any(hwnd => DesktopHost.GetInsertAfterAboveDesktop(hwnd) != null)
				|| DesktopHost.Backdrops.Any(hwnd => IsWindowVisible(hwnd) && DesktopHost.GetBackdropInsertAfter(hwnd) != null))
		{
			// 亚克力会整体调整，分区也必须整批同步，不能只移动落到桌面下面的那个分区
			DesktopHost.PlaceAboveFloor(DesktopHost.TopToBottom(visible));
		}
		// 展开中的分区若被别的校正拉出置顶层，重新盖回普通应用之上
		DesktopHost.EnsureExpandedAboveApps();
		// 飞行图标必须在全部可见分区之上并跟随其置顶状态，只检查是否在桌面上方会漏掉被亚克力盖住的图标
		var flights = FlyingIcon.OpenWindows;
		if (flights.Count > 0)
		{
			var insertAfter = FlightInsertAfter();
			bool topmost = insertAfter == HWND_TOPMOST;
			var order = DesktopHost.TopToBottom(_windows.Where(w => w.IsVisible).Select(w => w.Handle).Concat(flights));
			if (order.Take(flights.Count).Any(hwnd => !flights.Contains(hwnd))
					|| flights.Any(hwnd => ((GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0) != topmost)
					|| DesktopHost.GetInsertAfterAboveDesktop(flights[0]) != null)
			{
				FlyingIcon.Restack(insertAfter);
			}
		}
	}

	/// <summary>
	/// 把分区提到其他分区之上：点击、拖动、悬停展开或固定展开时，正在操作的分区盖住旁边的分区。
	/// </summary>
	/// <summary>
	/// 飞行的图标（整理、启动、删除分区的动画）在层级上排在哪个窗口之后：紧贴在最上面的分区之上、其他程序的窗口之下，
	/// 显示桌面时跟随分区临时置顶，分区回到普通窗口层后一起撤销，桌面被别的窗口挡住时动画也被挡住。
	/// </summary>
	public IntPtr FlightInsertAfter() => DesktopHost.InsertAfterAbove(_windows.Where(w => w.IsVisible).Select(w => w.Handle), FlyingIcon.OpenWindows);

	public void BringToFront(FenceWindow window)
	{
		DesktopHost.BringAboveFences(window.Handle, _windows.Select(w => w.Handle).ToHashSet());
	}

	/// <summary>
	/// 分区之间不重叠：rect（物理像素）压住了别的分区（卷起的只算收起的那一条）时，在所在显示器的工作区里找最近的空位，
	/// 与相邻分区留出吸附间距；没压住时原样返回，放不下时返回 null。
	/// </summary>
	/// <param name="window">正在摆放的分区，不跟自己比；新建分区时为 null。</param>
	public RECT? FindFreeSpot(FenceWindow? window, RECT rect)
	{
		// 同组的标签叠在同一个位置，不算别的分区
		var group = window != null ? GroupOf(window.Model) : null;
		var others = _windows.Where(w => w != window && group?.Members.Contains(w.Model.Id) != true).Select(w => w.GetLayoutBounds()).ToList();
		if (!others.Any(o => o.IntersectsWith(rect)))
		{
			return rect;
		}
		var (work, scale) = GetMonitorWorkArea(MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST));
		int gap = (int)Math.Round(Settings.SnapGap * scale);
		int width = rect.Width;
		int height = rect.Height;
		int maxLeft = Math.Max(work.Left, work.Right - width);
		int maxTop = Math.Max(work.Top, work.Bottom - height);
		// 候选位置：贴着各个分区的四边（留出间距）、贴着工作区边缘，以及原位置收进工作区
		var lefts = new List<int> { Math.Clamp(rect.Left, work.Left, maxLeft), work.Left, maxLeft };
		var tops = new List<int> { Math.Clamp(rect.Top, work.Top, maxTop), work.Top, maxTop };
		foreach (var o in others)
		{
			lefts.Add(o.Right + gap);
			lefts.Add(o.Left - gap - width);
			tops.Add(o.Bottom + gap);
			tops.Add(o.Top - gap - height);
		}
		RECT? best = null;
		long bestDistance = long.MaxValue;
		foreach (int left in lefts.Where(x => x >= work.Left && x <= maxLeft).Distinct())
		{
			foreach (int top in tops.Where(y => y >= work.Top && y <= maxTop).Distinct())
			{
				long dx = left - rect.Left;
				long dy = top - rect.Top;
				var candidate = new RECT(left, top, left + width, top + height);
				if (dx * dx + dy * dy < bestDistance && !others.Any(o => o.IntersectsWith(candidate)))
				{
					best = candidate;
					bestDistance = dx * dx + dy * dy;
				}
			}
		}
		return best;
	}

	/// <summary>
	/// 几个分区一起移动后保持相对位置避开别的分区（同 FindFreeSpot）：各分区现在占的范围是 layouts（物理像素，卷起的只算收起的那一条），
	/// 整组压住了组外的分区或有分区跑出了所在显示器的工作区时，找整组挪动最少、都放得下的平移量，与相邻分区留出吸附间距。
	/// 不用挪时返回 (0, 0)，放不下时返回 null。
	/// </summary>
	/// <param name="windows">一起移动的分区，与 layouts 一一对应；它们所在标签组的其他标签叠在同一个位置，也不算别的分区。</param>
	public (int X, int Y)? FindFreeOffset(List<FenceWindow> windows, List<RECT> layouts)
	{
		var moving = windows.SelectMany(TabsOf).ToHashSet();
		var others = _windows.Where(w => !moving.Contains(w)).Select(w => w.GetLayoutBounds()).ToList();
		// 每个分区都留在自己现在所在显示器的工作区里，由此得出平移量的范围
		var works = layouts.Select(r => GetMonitorWorkArea(MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST))).ToList();
		int minX = layouts.Select((r, i) => works[i].WorkArea.Left - r.Left).Max();
		int maxX = layouts.Select((r, i) => works[i].WorkArea.Right - r.Right).Min();
		int minY = layouts.Select((r, i) => works[i].WorkArea.Top - r.Top).Max();
		int maxY = layouts.Select((r, i) => works[i].WorkArea.Bottom - r.Bottom).Min();
		if (minX > maxX || minY > maxY)
		{
			return null;
		}
		int gap = (int)Math.Round(Settings.SnapGap * works[0].Scale);
		// 候选平移量：收进工作区的最少挪动、贴着工作区边缘、各分区贴着别的分区的四边（留出间距）
		var xs = new List<int> { Math.Clamp(0, minX, maxX), minX, maxX };
		var ys = new List<int> { Math.Clamp(0, minY, maxY), minY, maxY };
		foreach (var r in layouts)
		{
			foreach (var o in others)
			{
				xs.Add(o.Right + gap - r.Left);
				xs.Add(o.Left - gap - r.Right);
				ys.Add(o.Bottom + gap - r.Top);
				ys.Add(o.Top - gap - r.Bottom);
			}
		}
		var candidates = xs.Where(x => x >= minX && x <= maxX).Distinct()
				.SelectMany(x => ys.Where(y => y >= minY && y <= maxY).Distinct().Select(y => (X: x, Y: y)))
				.OrderBy(d => (long)d.X * d.X + (long)d.Y * d.Y);
		foreach (var d in candidates)
		{
			if (!layouts.Any(r => others.Any(o => o.IntersectsWith(r.Offset(d.X, d.Y)))))
			{
				return d;
			}
		}
		return null;
	}

	void Watchdog()
	{
		if (DesktopHost.FindDesktopWindow() == IntPtr.Zero)
		{
			return;
		}
		// 兜底校正层级（Explorer 重启、桌面图标视图被挪到 WorkerW 等情况）
		KeepFencesAboveDesktop();
		_takeover?.Watchdog();
		if (_takeover?.IsActive != true && _iconsHidden && DesktopHost.AreIconsVisible())
		{
			DesktopHost.SetIconsVisible(false);
		}
		foreach (var window in _windows)
		{
			window.CheckFolder();
		}
		if (PruneMembers())
		{
			foreach (var window in _windows.Where(w => !w.Model.IsPortal))
			{
				window.RefreshItems();
			}
			_takeover?.RelayoutSoon();
		}
		// 桌面文件夹被迁移后，自动整理改为监视新位置
		Organizer.ApplyWatchSetting();
	}

	void OnExplorerRestarted()
	{
		Log.Info("检测到 Explorer 重启，稍后校正分区层级");
		var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
		timer.Tick += (_, _) =>
		{
			timer.Stop();
			Watchdog();
		};
		timer.Start();
	}

	bool IsFolderUsed(string folder, FenceSettings? except)
	{
		// 智能分区只显示来源文件夹里的一部分，和映射同一个文件夹的分区不冲突
		return Settings.Fences.Any(f => f != except && f.IsPortal && f.Smart == null && PathUtil.AreEqual(f.FolderPath, folder));
	}

	/// <summary>
	/// 桌面文件夹本身的图标已由桌面分区和散放图标层显示，再映射一次会重复出现。
	/// </summary>
	static bool CheckPortalFolder(string title, string folder)
	{
		if (!PathUtil.AreEqual(folder, AppPaths.Desktop) && !PathUtil.AreEqual(folder, AppPaths.CommonDesktop))
		{
			return true;
		}
		MessageDialog.Show(title, "桌面上的图标请直接拖进普通分区收纳，不需要映射桌面文件夹。", "确定");
		return false;
	}

	string UniqueTitle(string baseName)
	{
		var title = baseName;
		for (int i = 2; Settings.Fences.Any(f => f.Title == title); i++)
		{
			title = $"{baseName} {i}";
		}
		return title;
	}

	/// <summary>
	/// 按列优先在显示器工作区中找一块不与现有分区重叠的位置（物理像素）。
	/// </summary>
	RECT FindFreeSlot(RECT? near)
	{
		var monitor = near is { } n
				? MonitorFromPoint(new POINT((n.Left + n.Right) / 2, (n.Top + n.Bottom) / 2), MONITOR_DEFAULTTONEAREST)
				: MonitorFromPoint(new POINT(0, 0), MONITOR_DEFAULTTOPRIMARY);
		var (work, scale) = GetMonitorWorkArea(monitor);
		int width = (int)(DefaultWidthDip * scale);
		int height = (int)(DefaultHeightDip * scale);
		int gap = (int)(16 * scale);
		// 左侧让出一列，避免盖住回收站等留在桌面上的系统图标
		int left = work.Left + (int)(110 * scale);
		int top = work.Top + gap;
		var occupied = _windows.Select(w => w.GetBounds().Inflate(gap - 1)).ToList();
		for (int x = left; x + width <= work.Right - gap; x += gap)
		{
			for (int y = top; y + height <= work.Bottom - gap; y += gap)
			{
				var rect = new RECT(x, y, x + width, y + height);
				if (!occupied.Any(o => o.IntersectsWith(rect)))
				{
					return rect;
				}
			}
		}
		int cx = (work.Left + work.Right - width) / 2;
		int cy = (work.Top + work.Bottom - height) / 2;
		return new RECT(cx, cy, cx + width, cy + height);
	}

	static string? PickFolder(string title, string? initialDirectory)
	{
		var dialog = new OpenFolderDialog { Title = title };
		if (initialDirectory != null && Directory.Exists(initialDirectory))
		{
			dialog.InitialDirectory = initialDirectory;
		}
		return dialog.ShowDialog() == true ? dialog.FolderName : null;
	}

	/// <summary>
	/// 列出文件夹中的项目，跳过 desktop.ini 这类「隐藏 + 系统」文件；读取失败返回 null，调用方不能把它当成空文件夹。
	/// </summary>
	static List<string>? ListEntries(string folder)
	{
		const FileAttributes systemHidden = FileAttributes.Hidden | FileAttributes.System;
		try
		{
			return new DirectoryInfo(folder).EnumerateFileSystemInfos()
					.Where(i => (i.Attributes & systemHidden) != systemHidden)
					.Select(i => i.FullName)
					.ToList();
		}
		catch (Exception ex)
		{
			Log.Warn($"读取文件夹失败：{folder}", ex);
			return null;
		}
	}

	/// <summary>
	/// 只删除真正空的旧分区文件夹：里面最多只有 desktop.ini、Thumbs.db 这类系统生成的文件，
	/// 并且非递归删除，还有任何其他内容时一律保留。
	/// </summary>
	static void TryDeleteEmptyFolder(string folder)
	{
		try
		{
			if (!Directory.Exists(folder))
			{
				return;
			}
			var entries = new DirectoryInfo(folder).GetFileSystemInfos();
			if (entries.Any(e => e is not FileInfo || !GeneratedFiles.Contains(e.Name)))
			{
				return;
			}
			foreach (var entry in entries)
			{
				entry.Attributes = FileAttributes.Normal;
				entry.Delete();
			}
			Directory.Delete(folder, false);
		}
		catch (Exception ex)
		{
			Log.Warn($"删除分区文件夹失败，已保留：{folder}", ex);
		}
	}

	#endregion
}
