using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;
using MyDesktop.Core;
using MyDesktop.Models;
using MyDesktop.Native;
using MyDesktop.Services;

namespace MyDesktop.Views;

internal partial class SettingsWindow : Window
{
	/// <summary>
	/// GitHub 上新建 Issue 的页面，先选「问题反馈」或「功能建议」模板。
	/// </summary>
	const string IssuesPage = "https://github.com/mizepeng/my-desktop/issues/new/choose";

	/// <summary>
	/// 「使用说明」页的一组说明，界面按 Title、Items 绑定。
	/// </summary>
	internal sealed record HelpSection(string Title, string[] Items);

	static readonly HelpSection[] Help =
	[
		new("收纳图标",
		[
			"把桌面上的图标拖进分区即可收纳，从分区拖回桌面即可还原；文件始终留在桌面文件夹里，退出后桌面保持原样",
			"拖入时按住 Ctrl 为复制，按住 Alt 为创建快捷方式",
			"在分区内拖动图标可以自由调整顺序",
		]),
		new("新建分区",
		[
			"用左键在桌面空白处拖出选框，松开后在选框旁点「创建分区」或「创建映射分区」",
			"框住图标时只是选中它们；按住 Alt 框选，新建的分区会把框住的图标一起收进去",
		]),
		new("调整分区",
		[
			"拖动标题栏移动分区、拖动边缘调整大小（会按整行整列吸附），双击标题栏卷起/展开",
			"把一个分区拖到另一个分区的标题栏上松手，就合并成标签页；按住 Shift 拖动标签可以调整顺序，拖出标题栏就拆成独立分区",
			"右键分区空白处或点击标题栏的「⋯」打开分区菜单，可修改颜色、排序、视图等；映射分区的菜单里可以复制文件夹路径",
		]),
		new("文件操作",
		[
			"右键文件弹出系统右键菜单",
			"想突出重要的文件，右键选「高亮」给它铺上一种颜色，分区和桌面上的图标都可以",
			"F2 重命名，Delete 删除到回收站",
			"想单击就打开图标，分区里的在「分区」页、桌面上的在「桌面」页分别打开「单击打开」",
		]),
		new("桌面与搜索",
		[
			"双击桌面空白处可以一键隐藏/显示图标和分区；隐藏哪些可以在「桌面」页、托盘菜单或桌面右键菜单里选",
			"按速览快捷键（默认 Ctrl+Alt+Space，可在「常规」里修改），分区和桌面图标浮到当前窗口上面，同时弹出搜索框：输入名称、全拼或首字母找到图标，回车打开；按 Esc 或点空白处退出",
			"桌面空白处的右键菜单里有 MyDesktop 子菜单",
		]),
	];

	readonly FenceManager _manager;
	readonly ObservableCollection<OrganizeRule> _rules;
	bool _loading = true;
	// 打开设置窗口时已经存在的、要重启才完全生效的改动；关闭时只为这次新增的提示重启
	readonly List<string> _restartReasons;
	// 关闭时用户选了现在重启
	bool _restart;
	// 正在录入速览快捷键：这期间 Alt+空格等组合键不能弹出窗口的系统菜单
	bool _capturingHotkey;

	public SettingsWindow(FenceManager manager)
	{
		_manager = manager;
		InitializeComponent();
		_rules = new ObservableCollection<OrganizeRule>(manager.Settings.Rules);
		RulesList.ItemsSource = _rules;
		_rules.CollectionChanged += (_, _) => UpdateAddFallbackButton();
		UpdateAddFallbackButton();
		OverlaySettings.Bind(manager);
		LoadValues();
		BlockComboBoxWheel();
		_restartReasons = manager.RestartReasons();
		Loaded += (_, _) => _ = RefreshPreviewToolsAsync();
		if (StoreEdition.IsStore)
		{
			UpdateCard.Visibility = Visibility.Collapsed;
			StoreUpdateCard.Visibility = Visibility.Visible;
			return;
		}
		// 关掉设置窗口只退订，下载照常进行
		manager.Updater.StateChanged += RenderUpdate;
		Closed += (_, _) => manager.Updater.StateChanged -= RenderUpdate;
		RenderUpdate();
	}

	/// <summary>
	/// 下拉框没展开时滚轮不改选项（鼠标停在下拉框上滚动页面，很容易误改设置），交给页面滚动；展开后照常滚动选项列表。
	/// </summary>
	void BlockComboBoxWheel()
	{
		foreach (var box in new[] { DoubleClickTargetBox, StartupVisibilityBox, StartupHideTargetBox, TabAlignmentBox,
				BackgroundBox, RadiusChoiceBox, IconSizeBox, FenceFontBox, DesktopFontBox, PrivacyRevealBox, OverlaySettings.ModeBox })
		{
			box.PreviewMouseWheel += ComboBox_PreviewMouseWheel;
		}
	}

	AppSettings Settings => _manager.Settings;

	void ComboBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
	{
		if (sender is ComboBox { IsDropDownOpen: false } box)
		{
			e.Handled = true;
			// 阻止下拉框改选项，把滚轮交给父级，让设置页面照常滚动
			if (VisualTreeHelper.GetParent(box) is UIElement parent)
			{
				parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
				{
					RoutedEvent = MouseWheelEvent,
					Source = box,
				});
			}
		}
	}

	/// <summary>
	/// 「关于」页的更新内容限高滚动：ScrollViewer 不论能不能滚都会吃掉滚轮，鼠标停在更新内容上时页面滚不动。
	/// 内容没超出限高、或已经滚到头时，把滚轮交给父级，让设置页面照常滚动。
	/// </summary>
	void UpdateNotesScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
	{
		var scroll = UpdateNotesScroll;
		bool atEdge = e.Delta > 0 ? scroll.VerticalOffset <= 0 : scroll.VerticalOffset >= scroll.ScrollableHeight;
		if (!atEdge)
		{
			return;
		}
		e.Handled = true;
		if (VisualTreeHelper.GetParent(scroll) is UIElement parent)
		{
			parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
			{
				RoutedEvent = MouseWheelEvent,
				Source = scroll,
			});
		}
	}

	void LoadValues()
	{
		_loading = true;
		AutoStartBox.IsChecked = AutoStart.IsEnabled();
		HotkeyBox.Text = HotkeyText();
		LoadPrivacy();
		DoubleClickBox.IsChecked = Settings.DoubleClickToHide;
		DoubleClickTargetBox.ItemsSource = Enum.GetValues<HideTarget>().Select(t => t.DisplayName()).ToList();
		DoubleClickTargetBox.SelectedIndex = (int)Settings.DoubleClickTarget;
		StartupVisibilityBox.ItemsSource = Enum.GetValues<StartupVisibility>().Select(v => v.DisplayName()).ToList();
		StartupVisibilityBox.SelectedIndex = (int)Settings.StartupVisibility;
		StartupHideTargetBox.ItemsSource = Enum.GetValues<HideTarget>().Select(t => t.DisplayName()).ToList();
		StartupHideTargetBox.SelectedIndex = (int)Settings.StartupHideTarget;
		UpdateStartupHideTargetBox();
		TabsFillBox.IsChecked = Settings.TabsFillWidth;
		TabAlignmentBox.ItemsSource = Enum.GetValues<TabAlignment>().Select(a => a.DisplayName()).ToList();
		TabAlignmentBox.SelectedIndex = (int)Settings.TabAlignment;
		TabAlignmentCard.IsEnabled = !Settings.TabsFillWidth;
		SwitchTabOnHoverBox.IsChecked = Settings.SwitchTabOnHover;
		TabHoverDelaySlider.Value = Settings.TabHoverDelay;
		CollapseDelaySlider.Value = Settings.CollapseDelay;
		ShowTitleBarsBox.IsChecked = Settings.ShowTitleBars;
		AutoHideBox.IsChecked = Settings.AutoHide;
		// 标题栏总开关关着时卷起后本来就藏起来，这一项不起作用
		AutoHideBox.IsEnabled = Settings.ShowTitleBars;
		AutoHideLineBox.IsChecked = Settings.AutoHideShowLine;
		UpdateAutoHideLineColor();
		AutoHideRevealDelaySlider.Value = Settings.AutoHideRevealDelay;
		DrawToCreateBox.IsChecked = Settings.DrawToCreate;
		DesktopMenuBox.IsChecked = Settings.DesktopContextMenu;
		ExpandOnHoverBox.IsChecked = Settings.ExpandOnHover;
		FenceSingleClickOpenBox.IsChecked = Settings.FenceSingleClickOpen;
		DesktopSingleClickOpenBox.IsChecked = Settings.DesktopSingleClickOpen;
		SnapBox.IsChecked = Settings.SnapToEdges;
		SnapGridBox.IsChecked = Settings.SnapToGrid;
		ShowHiddenBox.IsChecked = Settings.ShowHiddenFiles;
		PortalExplorerBox.IsChecked = Settings.OpenPortalFoldersInExplorer;
		AutoOrganizeBox.IsChecked = Settings.AutoOrganize;
		TextShadowBox.IsChecked = Settings.TextShadow;
		ContentOpacityBox.IsChecked = Settings.ContentFollowsOpacity;
		BackgroundBox.ItemsSource = Enum.GetValues<BackgroundEffect>().Select(b => b.DisplayName()).ToList();
		BackgroundBox.SelectedIndex = (int)Settings.DefaultBackground;
		BorderBox.IsChecked = Settings.DefaultBorder;
		LoadFonts();
		FenceFontSizeSlider.Value = Settings.FenceFontSize;
		DesktopFontSizeSlider.Value = Settings.DesktopFontSize;
		OverlaySettings.LoadValues();
		ShowIconNamesBox.IsChecked = Settings.ShowIconNames;
		FollowTextScaleBox.IsChecked = Settings.FollowTextScale;
		ThumbnailExtensionsBox.Text = Settings.ThumbnailExtensions;
		HardwareAccelerationBox.IsChecked = Settings.HardwareAcceleration;
		FlightAnimationBox.IsChecked = Settings.FlightAnimation;
		AutoUpdateBox.IsChecked = Settings.AutoCheckUpdates;
		OpacitySlider.Value = Math.Round(Settings.DefaultOpacity * 100);
		RadiusSlider.Value = Settings.CornerRadius;
		RadiusChoiceBox.ItemsSource = RadiusChoices.Select(c => c.Name).ToList();
		BlurRadiusSlider.Value = Settings.BlurRadius;
		UpdateBlurControls();
		SnapGapSlider.Value = Settings.SnapGap;
		IconSizeBox.ItemsSource = Enum.GetValues<IconSizeMode>().Select(s => s.DisplayName()).ToList();
		IconSizeBox.SelectedIndex = (int)Settings.DefaultIconSize;
		BuildColorSwatches();
		UpdateColorPreview();
		var version = typeof(App).Assembly.GetName().Version;
		VersionText.Text = $"版本 {version?.ToString(3)}";
		DataDirText.Text = AppPaths.DataDir;
		HelpList.ItemsSource = Help;
		LoadThanks();
		UpdateSliderTexts();
		// 快捷键被其他程序占用时，打开设置就能看到提示
		ApplyHotkey();
		ApplyPrivacyHotkey();
		LoadPreviewSettings(refresh: false);
		_loading = false;
	}

	async Task RefreshPreviewToolsAsync()
	{
		var detected = await Task.Run(() => FilePreview.DetectAll(refresh: true));
		ApplyPreviewToolStates(detected);
		_manager.ApplyMouseHookSettings();
	}

	void LoadPreviewSettings(bool refresh)
	{
		var detected = FilePreview.DetectAll(refresh);
		ApplyPreviewToolStates(detected);
		bool prevLoading = _loading;
		_loading = true;
		PreviewNoneRadio.IsChecked = Settings.PreviewTool == PreviewProvider.None;
		PreviewAutoRadio.IsChecked = Settings.PreviewTool == PreviewProvider.Auto;
		PreviewQuickLookRadio.IsChecked = Settings.PreviewTool == PreviewProvider.QuickLook;
		PreviewPeekRadio.IsChecked = Settings.PreviewTool == PreviewProvider.PowerToysPeek;
		PreviewSeerRadio.IsChecked = Settings.PreviewTool == PreviewProvider.Seer;
		PreviewCustomRadio.IsChecked = Settings.PreviewTool == PreviewProvider.Custom;
		CustomPreviewPathBox.Text = Settings.CustomPreviewPath ?? string.Empty;
		CustomPreviewArgsBox.Text = Settings.CustomPreviewArgs;
		PreviewCustomPanel.Visibility = Settings.PreviewTool == PreviewProvider.Custom ? Visibility.Visible : Visibility.Collapsed;
		_loading = prevLoading;
	}

	void ApplyPreviewToolStates(IReadOnlyList<DetectedPreviewTool> detected)
	{
		var auto = FilePreview.ResolveAuto(detected);
		PreviewAutoStatus.Text = auto != null ? $"当前：{auto.Name}（{auto.StatusText}）" : "未检测到已安装的预览工具";
		ApplyToolRadioState(PreviewQuickLookRadio, PreviewQuickLookStatus, detected.First(t => t.Provider == PreviewProvider.QuickLook), PreviewProvider.QuickLook);
		ApplyToolRadioState(PreviewPeekRadio, PreviewPeekStatus, detected.First(t => t.Provider == PreviewProvider.PowerToysPeek), PreviewProvider.PowerToysPeek);
		ApplyToolRadioState(PreviewSeerRadio, PreviewSeerStatus, detected.First(t => t.Provider == PreviewProvider.Seer), PreviewProvider.Seer);
	}

	void ApplyToolRadioState(RadioButton radio, TextBlock status, DetectedPreviewTool tool, PreviewProvider provider)
	{
		status.Text = tool.StatusText;
		bool enabled = tool.Installed || Settings.PreviewTool == provider;
		radio.IsEnabled = enabled;
		radio.Opacity = enabled ? 1 : 0.5;
	}

	void PreviewTool_Click(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		Settings.PreviewTool = sender switch
		{
			_ when ReferenceEquals(sender, PreviewNoneRadio) => PreviewProvider.None,
			_ when ReferenceEquals(sender, PreviewAutoRadio) => PreviewProvider.Auto,
			_ when ReferenceEquals(sender, PreviewQuickLookRadio) => PreviewProvider.QuickLook,
			_ when ReferenceEquals(sender, PreviewPeekRadio) => PreviewProvider.PowerToysPeek,
			_ when ReferenceEquals(sender, PreviewSeerRadio) => PreviewProvider.Seer,
			_ when ReferenceEquals(sender, PreviewCustomRadio) => PreviewProvider.Custom,
			_ => Settings.PreviewTool,
		};
		PreviewCustomPanel.Visibility = Settings.PreviewTool == PreviewProvider.Custom ? Visibility.Visible : Visibility.Collapsed;
		_manager.ApplyMouseHookSettings();
		_manager.SaveSoon();
	}

	async void RefreshPreviewTools_Click(object sender, RoutedEventArgs e)
	{
		await RefreshPreviewToolsAsync();
	}

	void BrowseCustomPreview_Click(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Title = "选择预览程序",
			Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*",
		};
		if (dialog.ShowDialog(this) != true)
		{
			return;
		}
		CustomPreviewPathBox.Text = dialog.FileName;
		Settings.CustomPreviewPath = dialog.FileName;
		_manager.ApplyMouseHookSettings();
		_manager.SaveSoon();
	}

	void CustomPreview_LostFocus(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		Settings.CustomPreviewPath = string.IsNullOrWhiteSpace(CustomPreviewPathBox.Text) ? null : CustomPreviewPathBox.Text.Trim();
		Settings.CustomPreviewArgs = string.IsNullOrWhiteSpace(CustomPreviewArgsBox.Text) ? "\"{path}\"" : CustomPreviewArgsBox.Text;
		_manager.ApplyMouseHookSettings();
		_manager.SaveSoon();
	}

	protected override void OnSourceInitialized(EventArgs e)
	{
		base.OnSourceInitialized(e);
		HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
	}

	protected override void OnClosing(CancelEventArgs e)
	{
		base.OnClosing(e);
		// 程序退出时也会关闭设置窗口，这时不问
		if (e.Cancel || _manager.ShuttingDown)
		{
			return;
		}
		var reasons = _manager.RestartReasons().Except(_restartReasons).ToList();
		if (reasons.Count > 0)
		{
			string message = "这次改的设置已经生效，但下面这些要重启 MyDesktop 软件才能完全清掉：\n\n"
					+ string.Join("\n", reasons.Select(r => $"· {r}"))
					+ "\n\n只是关掉再打开 MyDesktop，几秒钟就好，不会重启电脑。现在重启 MyDesktop 吗？";
			_restart = MessageDialog.Show("重启 MyDesktop 软件", message, "现在重启 MyDesktop", "稍后") == 0;
		}
	}

	protected override void OnClosed(EventArgs e)
	{
		SaveRules();
		base.OnClosed(e);
		if (_restart)
		{
			Dispatcher.BeginInvoke(App.Current.Restart);
		}
	}

	IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
	{
		// 录入快捷键时按下 Alt+某键，系统会接着发 WM_SYSCHAR 弹出窗口菜单或发出提示音，这里吞掉
		if (_capturingHotkey && msg == NativeMethods.WM_SYSCHAR)
		{
			handled = true;
		}
		return IntPtr.Zero;
	}

	void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		// InitializeComponent 期间导航先于页面创建，此时页面还是 null
		if (GeneralPage == null)
		{
			return;
		}
		var pages = new[] { GeneralPage, DesktopPage, FencesPage, AppearancePage, PrivacyPage, OverlaysPage, RulesPage, BackupPage, ResetDefaultsPage, HelpPage, ThanksPage, AboutPage };
		for (int i = 0; i < pages.Length; i++)
		{
			pages[i].Visibility = i == NavList.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
		}
		// 设置窗口开着时也可能自动备份（如删除分区），每次切过来都重新列出
		if (BackupPage.Visibility == Visibility.Visible)
		{
			LoadBackups();
		}
	}

	#region 常规

	void AutoStartBox_Click(object sender, RoutedEventArgs e)
	{
		if (!_manager.SetAutoStart(AutoStartBox.IsChecked == true))
		{
			AutoStartBox.IsChecked = AutoStart.IsEnabled();
		}
	}

	string HotkeyText() => string.IsNullOrEmpty(Settings.PeekHotkey) ? "未设置" : Settings.PeekHotkey;

	void HotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		_capturingHotkey = true;
		_manager.SuspendPeekHotkey();
		HotkeyBox.Text = "请按下组合键";
	}

	/// <summary>
	/// 录完（或点了别处）重新注册快捷键，被其他程序占用时在下面提示。
	/// </summary>
	void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		_capturingHotkey = false;
		HotkeyBox.Text = HotkeyText();
		ApplyHotkey();
	}

	void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
	{
		var key = e.Key == Key.System ? e.SystemKey : e.Key;
		// 单按 Tab 照常切换焦点，免得困在录入框里
		if (key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
		{
			return;
		}
		e.Handled = true;
		if (key == Key.Escape)
		{
			EndHotkeyCapture();
			return;
		}
		var hotkey = new Hotkey(Keyboard.Modifiers, key);
		if (!hotkey.IsValid)
		{
			// 只按了修饰键，或少了 Ctrl、Alt、Win：先显示已按下的修饰键，等用户按全
			HotkeyBox.Text = Keyboard.Modifiers == ModifierKeys.None ? "请按下组合键" : Hotkey.ModifiersText(Keyboard.Modifiers);
			return;
		}
		Settings.PeekHotkey = hotkey.ToString();
		_manager.SaveSoon();
		EndHotkeyCapture();
	}

	void ClearHotkey_Click(object sender, RoutedEventArgs e)
	{
		Settings.PeekHotkey = string.Empty;
		_manager.SaveSoon();
		HotkeyBox.Text = HotkeyText();
		ApplyHotkey();
	}

	/// <summary>
	/// 把焦点从录入框移开，触发重新注册。
	/// </summary>
	void EndHotkeyCapture() => Keyboard.Focus(NavList);

	void ApplyHotkey()
	{
		bool ok = _manager.ApplyPeekHotkey();
		HotkeyStatus.Text = $"{Settings.PeekHotkey} 已被其他程序占用，请换一个组合键";
		HotkeyStatus.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
	}

	void LoadPrivacy()
	{
		PrivacyModeBox.IsChecked = Settings.PrivacyMode;
		foreach (var area in Enum.GetValues<PrivacyArea>())
		{
			var content = Settings.PrivacyAreas.For(area);
			var (icons, names, titles) = PrivacyBoxes(area);
			icons.IsChecked = content.Icons;
			names.IsChecked = content.Names;
			if (titles != null)
			{
				titles.IsChecked = content.Titles;
			}
		}
		UpdatePrivacyNothingHint();
		PrivacyRevealBox.ItemsSource = Enum.GetValues<PrivacyReveal>().Select(r => r.DisplayName()).ToList();
		PrivacyRevealBox.SelectedIndex = (int)Settings.PrivacyReveal;
		PrivacyHotkeyBox.Text = PrivacyHotkeyText();
		PrivacyBlurLevelSlider.Value = Settings.PrivacyBlurLevel;
		PrivacyBlurLevelText.Text = $"{Settings.PrivacyBlurLevel}";
		LoadFenceLock();
	}

	// 正在按设置摆解锁方式的下拉框，这时的选择变化不当成用户操作
	bool _fenceLockLoading;

	void LoadFenceLock()
	{
		bool hasPassword = Settings.FenceLockPassword != null;
		bool hello = Settings.FenceLockMethod == FenceLockMethod.WindowsHello;
		FenceLockPasswordButton.Content = hasPassword ? hello ? "修改备用密码" : "修改密码" : hello ? "设置备用密码" : "设置密码";
		ClearFenceLockPasswordButton.IsEnabled = hasPassword;
		int locked = Settings.Fences.Count(f => f.PasswordLocked);
		string lockedText = locked == 0 ? "还没有分区上锁" : $"{locked} 个分区上了密码锁";
		FenceLockStatus.Text = hello ? $"用 Windows Hello 解锁，{(hasPassword ? "设了备用密码" : "没设备用密码")}，{lockedText}"
				: !hasPassword ? "还没设密码" : $"已设密码，{lockedText}";
		_fenceLockLoading = true;
		FenceLockMethodBox.SelectedIndex = (int)Settings.FenceLockMethod;
		// 配置里手动改成了列表里没有的秒数时，按原值加一项显示
		var delays = RelockDelays.ToList();
		if (!delays.Contains(Settings.FenceRelockSeconds))
		{
			delays.Add(Settings.FenceRelockSeconds);
			delays.Sort();
		}
		FenceRelockBox.ItemsSource = delays.Select(RelockDelayText).ToList();
		FenceRelockBox.Tag = delays;
		FenceRelockBox.SelectedIndex = delays.IndexOf(Settings.FenceRelockSeconds);
		_fenceLockLoading = false;
		CheckWindowsHello();
	}

	/// <summary>
	/// 看这台电脑上 Windows Hello 能不能用：没设置（很多用户没开）、没有设备、被策略禁用时选项灰掉并写出原因；
	/// 已经选了 Hello 却用不了时提示会改用备用密码（或者没法解锁）。
	/// </summary>
	async void CheckWindowsHello()
	{
		WindowsHello.Availability availability;
		try
		{
			availability = await WindowsHello.CheckAvailabilityAsync();
		}
		catch (Exception ex)
		{
			Log.Warn("检查 Windows Hello 是否可用失败", ex);
			FenceLockHelloItem.IsEnabled = Settings.FenceLockMethod == FenceLockMethod.WindowsHello;
			ShowHelloStatus($"检查 Windows Hello 时出错：{ex.Message}");
			return;
		}
		bool available = availability == WindowsHello.Availability.Available;
		// 已经选着 Hello 的不灰掉，免得下拉框里当前选项变成不可选
		FenceLockHelloItem.IsEnabled = available || Settings.FenceLockMethod == FenceLockMethod.WindowsHello;
		if (available)
		{
			ShowHelloStatus(null);
		}
		else if (Settings.FenceLockMethod == FenceLockMethod.WindowsHello)
		{
			ShowHelloStatus(Settings.FenceLockPassword != null
					? $"Windows Hello 现在用不了：{WindowsHello.Describe(availability)}，解锁时会改用备用密码"
					: $"Windows Hello 现在用不了：{WindowsHello.Describe(availability)}，又没设备用密码，上了锁的分区暂时打不开");
		}
		else
		{
			ShowHelloStatus($"Windows Hello 不可选：{WindowsHello.Describe(availability)}");
		}
	}

	void ShowHelloStatus(string? text)
	{
		FenceLockHelloStatus.Text = text ?? string.Empty;
		FenceLockHelloStatus.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
	}

	// 「鼠标离开后多久重新锁上」的选项（秒）
	static readonly double[] RelockDelays = [0, 1, 3, 5, 10, 30, 60, 300];

	static string RelockDelayText(double seconds) => seconds switch
	{
		0 => "离开就锁",
		>= 60 when seconds % 60 == 0 => $"{seconds / 60:0} 分钟",
		_ => $"{seconds:0.#} 秒",
	};

	void FenceRelockBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_fenceLockLoading || FenceRelockBox.SelectedIndex < 0 || FenceRelockBox.Tag is not List<double> delays)
		{
			return;
		}
		Settings.FenceRelockSeconds = delays[FenceRelockBox.SelectedIndex];
		Log.Info($"分区密码锁：鼠标离开后 {Settings.FenceRelockSeconds} 秒重新锁上");
		_manager.SaveSoon();
	}

	async void FenceLockMethodBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_fenceLockLoading || FenceLockMethodBox.SelectedIndex < 0)
		{
			return;
		}
		try
		{
			await _manager.SetFenceLockMethodAsync((FenceLockMethod)FenceLockMethodBox.SelectedIndex, new WindowInteropHelper(this).Handle);
		}
		catch (Exception ex)
		{
			Log.Error("更换分区密码锁的解锁方式失败", ex);
			MessageDialog.Show("解锁方式", $"更换时出错：{ex.Message}", "确定");
		}
		// 没换成（取消、验证没通过、Hello 用不了）时下拉框回到原来的选项
		LoadFenceLock();
	}

	void FenceLockPasswordButton_Click(object sender, RoutedEventArgs e)
	{
		if (_manager.ChangeFenceLockPassword())
		{
			LoadFenceLock();
		}
	}

	void ClearFenceLockPasswordButton_Click(object sender, RoutedEventArgs e)
	{
		if (_manager.ClearFenceLockPassword())
		{
			LoadFenceLock();
		}
	}

	void PrivacyBlurLevelSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || PrivacyBlurLevelText == null)
		{
			return;
		}
		Settings.PrivacyBlurLevel = (int)PrivacyBlurLevelSlider.Value;
		PrivacyBlurLevelText.Text = $"{Settings.PrivacyBlurLevel}";
		_manager.SaveSoon();
		_manager.ApplyPrivacy();
	}

	/// <summary>
	/// 在托盘菜单、快捷键或桌面右键菜单里开关了隐私模式时同步勾选框。
	/// </summary>
	public void RefreshPrivacyMode()
	{
		_loading = true;
		PrivacyModeBox.IsChecked = Settings.PrivacyMode;
		_loading = false;
	}

	void PrivacyModeBox_Click(object sender, RoutedEventArgs e) => _manager.SetPrivacyMode(PrivacyModeBox.IsChecked == true);

	void PrivacyOption_Changed(object sender, RoutedEventArgs e)
	{
		if (_loading || PrivacyRevealBox.SelectedIndex < 0)
		{
			return;
		}
		foreach (var area in Enum.GetValues<PrivacyArea>())
		{
			var content = Settings.PrivacyAreas.For(area);
			var (icons, names, titles) = PrivacyBoxes(area);
			content.Icons = icons.IsChecked == true;
			content.Names = names.IsChecked == true;
			content.Titles = titles?.IsChecked == true;
		}
		UpdatePrivacyNothingHint();
		Settings.PrivacyReveal = (PrivacyReveal)PrivacyRevealBox.SelectedIndex;
		_manager.SaveSoon();
		_manager.ApplyPrivacy();
	}

	/// <summary>
	/// 隐私模式页上一个区域那张卡片的勾选框；桌面图标没有分区标题，Titles 为 null。
	/// </summary>
	(CheckBox Icons, CheckBox Names, CheckBox? Titles) PrivacyBoxes(PrivacyArea area)
	{
		return area switch
		{
			PrivacyArea.DesktopIcons => (PrivacyDesktopIconsIconsBox, PrivacyDesktopIconsNamesBox, null),
			PrivacyArea.DesktopFences => (PrivacyDesktopFencesIconsBox, PrivacyDesktopFencesNamesBox, PrivacyDesktopFencesTitlesBox),
			PrivacyArea.PortalFences => (PrivacyPortalFencesIconsBox, PrivacyPortalFencesNamesBox, PrivacyPortalFencesTitlesBox),
			PrivacyArea.SmartFences => (PrivacySmartFencesIconsBox, PrivacySmartFencesNamesBox, PrivacySmartFencesTitlesBox),
		};
	}

	/// <summary>
	/// 四个区域一项都没勾时提示打开隐私模式也不会打码。
	/// </summary>
	void UpdatePrivacyNothingHint()
	{
		bool any = Enum.GetValues<PrivacyArea>().Any(area => Settings.PrivacyAreas.For(area) is { } content && (content.Icons || content.Names || content.Titles));
		PrivacyNothingHint.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
	}

	string PrivacyHotkeyText() => string.IsNullOrEmpty(Settings.PrivacyHotkey) ? "未设置" : Settings.PrivacyHotkey;

	void PrivacyHotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		_capturingHotkey = true;
		_manager.SuspendPrivacyHotkey();
		PrivacyHotkeyBox.Text = "请按下组合键";
	}

	/// <summary>
	/// 录完（或点了别处）重新注册快捷键，被其他程序占用时在下面提示。
	/// </summary>
	void PrivacyHotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
	{
		_capturingHotkey = false;
		PrivacyHotkeyBox.Text = PrivacyHotkeyText();
		ApplyPrivacyHotkey();
	}

	void PrivacyHotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
	{
		var key = e.Key == Key.System ? e.SystemKey : e.Key;
		// 单按 Tab 照常切换焦点，免得困在录入框里
		if (key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
		{
			return;
		}
		e.Handled = true;
		if (key == Key.Escape)
		{
			EndHotkeyCapture();
			return;
		}
		var hotkey = new Hotkey(Keyboard.Modifiers, key);
		if (!hotkey.IsValid)
		{
			// 只按了修饰键，或少了 Ctrl、Alt、Win：先显示已按下的修饰键，等用户按全
			PrivacyHotkeyBox.Text = Keyboard.Modifiers == ModifierKeys.None ? "请按下组合键" : Hotkey.ModifiersText(Keyboard.Modifiers);
			return;
		}
		Settings.PrivacyHotkey = hotkey.ToString();
		_manager.SaveSoon();
		EndHotkeyCapture();
	}

	void ClearPrivacyHotkey_Click(object sender, RoutedEventArgs e)
	{
		Settings.PrivacyHotkey = string.Empty;
		_manager.SaveSoon();
		PrivacyHotkeyBox.Text = PrivacyHotkeyText();
		ApplyPrivacyHotkey();
	}

	void ApplyPrivacyHotkey()
	{
		bool ok = _manager.ApplyPrivacyHotkey();
		PrivacyHotkeyStatus.Text = $"{Settings.PrivacyHotkey} 已被其他程序占用，请换一个组合键";
		PrivacyHotkeyStatus.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
	}

	void Setting_Changed(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		bool showHidden = ShowHiddenBox.IsChecked == true;
		bool textShadow = TextShadowBox.IsChecked == true;
		bool hiddenChanged = Settings.ShowHiddenFiles != showHidden;
		bool shadowChanged = Settings.TextShadow != textShadow;
		bool border = BorderBox.IsChecked == true;
		bool borderChanged = Settings.DefaultBorder != border;
		bool contentOpacity = ContentOpacityBox.IsChecked == true;
		bool contentOpacityChanged = Settings.ContentFollowsOpacity != contentOpacity;
		Settings.ContentFollowsOpacity = contentOpacity;
		bool desktopMenu = DesktopMenuBox.IsChecked == true;
		bool desktopMenuChanged = Settings.DesktopContextMenu != desktopMenu;
		bool names = ShowIconNamesBox.IsChecked == true;
		bool namesChanged = Settings.ShowIconNames != names;
		bool followScale = FollowTextScaleBox.IsChecked == true;
		bool followScaleChanged = Settings.FollowTextScale != followScale;
		Settings.FollowTextScale = followScale;
		bool hardware = HardwareAccelerationBox.IsChecked == true;
		bool hardwareChanged = Settings.HardwareAcceleration != hardware;
		Settings.FlightAnimation = FlightAnimationBox.IsChecked == true;
		Settings.DoubleClickToHide = DoubleClickBox.IsChecked == true;
		Settings.DrawToCreate = DrawToCreateBox.IsChecked == true;
		Settings.ExpandOnHover = ExpandOnHoverBox.IsChecked == true;
		Settings.FenceSingleClickOpen = FenceSingleClickOpenBox.IsChecked == true;
		Settings.DesktopSingleClickOpen = DesktopSingleClickOpenBox.IsChecked == true;
		Settings.SnapToEdges = SnapBox.IsChecked == true;
		Settings.SnapToGrid = SnapGridBox.IsChecked == true;
		Settings.AutoOrganize = AutoOrganizeBox.IsChecked == true;
		Settings.ShowHiddenFiles = showHidden;
		Settings.OpenPortalFoldersInExplorer = PortalExplorerBox.IsChecked == true;
		Settings.TextShadow = textShadow;
		Settings.DefaultBorder = border;
		Settings.DesktopContextMenu = desktopMenu;
		Settings.ShowIconNames = names;
		Settings.HardwareAcceleration = hardware;
		Settings.AutoCheckUpdates = AutoUpdateBox.IsChecked == true;
		_manager.ApplyMouseHookSettings();
		_manager.Organizer.ApplyWatchSetting();
		if (desktopMenuChanged)
		{
			DesktopMenu.Apply(desktopMenu);
		}
		if (hiddenChanged)
		{
			_manager.RefreshAllItems();
		}
		if (shadowChanged || borderChanged || contentOpacityChanged)
		{
			_manager.RefreshAllAppearance();
		}
		if (namesChanged)
		{
			_manager.RefreshAllViewMode();
		}
		if (followScaleChanged)
		{
			_manager.ApplyFonts();
		}
		if (hardwareChanged)
		{
			FenceManager.ApplyRenderMode(hardware);
		}
		_manager.SaveSoon();
	}

	void ThumbnailExtensionsBox_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter)
		{
			ApplyThumbnailExtensions(ThumbnailExtensionsBox.Text);
		}
	}

	void ThumbnailExtensionsBox_LostFocus(object sender, RoutedEventArgs e) => ApplyThumbnailExtensions(ThumbnailExtensionsBox.Text);

	void ResetThumbnailExtensions_Click(object sender, RoutedEventArgs e)
	{
		ThumbnailExtensionsBox.Text = AppSettings.DefaultThumbnailExtensions;
		ApplyThumbnailExtensions(AppSettings.DefaultThumbnailExtensions);
	}

	/// <summary>
	/// 扩展名集合变了才重新加载图标；只改了分隔符、大小写或点时只保存文字。
	/// </summary>
	void ApplyThumbnailExtensions(string text)
	{
		if (_loading || text == Settings.ThumbnailExtensions)
		{
			return;
		}
		bool changed = !OrganizeRule.ParseExtensions(text).SetEquals(OrganizeRule.ParseExtensions(Settings.ThumbnailExtensions));
		Settings.ThumbnailExtensions = text;
		if (changed)
		{
			_manager.ApplyThumbnails();
		}
		_manager.SaveSoon();
	}

	void DoubleClickTargetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || DoubleClickTargetBox.SelectedIndex < 0)
		{
			return;
		}
		_manager.SetDoubleClickTarget((HideTarget)DoubleClickTargetBox.SelectedIndex);
	}

	/// <summary>
	/// 在托盘菜单或桌面右键菜单里改了「双击桌面隐藏」时同步下拉框。
	/// </summary>
	public void RefreshDoubleClickTarget()
	{
		_loading = true;
		DoubleClickTargetBox.SelectedIndex = (int)Settings.DoubleClickTarget;
		_loading = false;
	}

	void StartupBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || StartupVisibilityBox.SelectedIndex < 0 || StartupHideTargetBox.SelectedIndex < 0)
		{
			return;
		}
		Settings.StartupVisibility = (StartupVisibility)StartupVisibilityBox.SelectedIndex;
		Settings.StartupHideTarget = (HideTarget)StartupHideTargetBox.SelectedIndex;
		UpdateStartupHideTargetBox();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 隐藏哪些只在启动时「隐藏」时可选；「和上次退出时一样」按上次实际隐藏着的来。
	/// </summary>
	void UpdateStartupHideTargetBox() => StartupHideTargetBox.IsEnabled = Settings.StartupVisibility == StartupVisibility.Hide;

	void TabSetting_Changed(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		Settings.TabsFillWidth = TabsFillBox.IsChecked == true;
		Settings.SwitchTabOnHover = SwitchTabOnHoverBox.IsChecked == true;
		TabAlignmentCard.IsEnabled = !Settings.TabsFillWidth;
		_manager.RefreshAllTabs();
		_manager.SaveSoon();
	}

	void TabAlignmentBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || TabAlignmentBox.SelectedIndex < 0)
		{
			return;
		}
		Settings.TabAlignment = (TabAlignment)TabAlignmentBox.SelectedIndex;
		_manager.RefreshAllTabs();
		_manager.SaveSoon();
	}

	void CollapseDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || CollapseDelayText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.CollapseDelay = (int)CollapseDelaySlider.Value;
		_manager.ApplyCollapseDelay();
		_manager.SaveSoon();
	}

	void AutoHide_Changed(object sender, RoutedEventArgs e)
	{
		if (_loading)
		{
			return;
		}
		Settings.ShowTitleBars = ShowTitleBarsBox.IsChecked == true;
		Settings.AutoHide = AutoHideBox.IsChecked == true;
		AutoHideBox.IsEnabled = Settings.ShowTitleBars;
		Settings.AutoHideShowLine = AutoHideLineBox.IsChecked == true;
		_manager.ApplyAutoHide();
		_manager.SaveSoon();
	}

	void UpdateAutoHideLineColor()
	{
		var color = Appearance.ParseColor(Settings.AutoHideLineColor, Colors.White);
		AutoHideLineColorPreview.Background = new SolidColorBrush(color);
		AutoHideLineColorBox.Text = Appearance.ToHex(color);
	}

	void SetAutoHideLineColor(Color color)
	{
		Settings.AutoHideLineColor = Appearance.ToHex(color);
		UpdateAutoHideLineColor();
		_manager.ApplyAutoHide();
		_manager.SaveSoon();
	}

	void AutoHideLineColor_Click(object sender, RoutedEventArgs e)
	{
		var current = Appearance.ParseColor(Settings.AutoHideLineColor, Colors.White);
		if (ColorDialog.Pick(new WindowInteropHelper(this).Handle, current) is Color picked)
		{
			SetAutoHideLineColor(picked);
		}
	}

	void AutoHideLineColorBox_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter)
		{
			ApplyAutoHideLineColorText();
		}
	}

	void AutoHideLineColorBox_LostFocus(object sender, RoutedEventArgs e) => ApplyAutoHideLineColorText();

	void ApplyAutoHideLineColorText()
	{
		var text = AutoHideLineColorBox.Text.Trim();
		if (!text.StartsWith('#'))
		{
			text = "#" + text;
		}
		if (Appearance.TryParseColor(text, out var color))
		{
			SetAutoHideLineColor(color);
		}
		else
		{
			UpdateAutoHideLineColor();
		}
	}

	void AutoHideRevealDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || AutoHideRevealDelayText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.AutoHideRevealDelay = (int)AutoHideRevealDelaySlider.Value;
		_manager.SaveSoon();
	}

	void TabHoverDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || TabHoverDelayText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.TabHoverDelay = (int)TabHoverDelaySlider.Value;
		_manager.SaveSoon();
	}

	void NewFence_Click(object sender, RoutedEventArgs e) => _manager.CreateFence(editTitle: true);

	void NewPortal_Click(object sender, RoutedEventArgs e) => _manager.CreatePortalFence();

	void Organize_Click(object sender, RoutedEventArgs e)
	{
		SaveRules();
		_manager.Organizer.OrganizeInteractive();
	}

	#endregion

	#region 外观

	void BuildColorSwatches()
	{
		ColorPanel.Children.Clear();
		foreach (var (name, hex) in Appearance.ColorPresets)
		{
			var swatch = new Border
			{
				Width = 26,
				Height = 26,
				CornerRadius = new CornerRadius(4),
				BorderThickness = new Thickness(1),
				BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
				Background = new SolidColorBrush(Appearance.ParseColor(hex, Colors.Black)),
			};
			var button = new Button
			{
				Content = swatch,
				Padding = new Thickness(4),
				Margin = new Thickness(0, 0, 8, 8),
				ToolTip = name,
			};
			button.Click += (_, _) => SetDefaultColor(hex);
			ColorPanel.Children.Add(button);
		}
	}

	void SetDefaultColor(string hex)
	{
		Settings.DefaultColor = hex;
		UpdateColorPreview();
		_manager.RefreshAllAppearance();
		_manager.SaveSoon();
	}

	void UpdateColorPreview()
	{
		var color = Appearance.ParseColor(Settings.DefaultColor, Colors.Black);
		ColorPreview.Background = new SolidColorBrush(color);
		ColorBox.Text = Appearance.ToHex(color);
	}

	void ColorBox_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter)
		{
			ApplyColorText();
		}
	}

	void ColorBox_LostFocus(object sender, RoutedEventArgs e) => ApplyColorText();

	void ApplyColorText()
	{
		var text = ColorBox.Text.Trim();
		if (!text.StartsWith('#'))
		{
			text = "#" + text;
		}
		if (Appearance.TryParseColor(text, out var color))
		{
			SetDefaultColor(Appearance.ToHex(color));
		}
		else
		{
			UpdateColorPreview();
		}
	}

	void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		// 构造过程中控件可能尚未全部创建
		if (_loading || OpacityText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.DefaultOpacity = OpacitySlider.Value / 100.0;
		_manager.RefreshAllAppearance();
		_manager.SaveSoon();
	}

	void RadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || RadiusText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.CornerRadius = RadiusSlider.Value;
		_manager.RefreshAllAppearance();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 系统亚克力的三档圆角（DWM 窗口圆角）：名称和对应的圆角大小。
	/// </summary>
	static readonly (string Name, double Radius)[] RadiusChoices = [("直角", 0), ("小圆角", 4), ("圆角", 8)];

	void RadiusChoiceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || RadiusChoiceBox.SelectedIndex < 0)
		{
			return;
		}
		Settings.CornerRadius = RadiusChoices[RadiusChoiceBox.SelectedIndex].Radius;
		_loading = true;
		RadiusSlider.Value = Settings.CornerRadius;
		_loading = false;
		UpdateSliderTexts();
		_manager.RefreshAllAppearance();
		_manager.SaveSoon();
	}

	void BlurRadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || BlurRadiusText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.BlurRadius = BlurRadiusSlider.Value;
		_manager.Wallpaper.BlurRadius = Settings.BlurRadius;
		_manager.Wallpaper.Refresh();
		_manager.SaveSoon();
	}

	void BackgroundBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || BackgroundBox.SelectedIndex < 0)
		{
			return;
		}
		Settings.DefaultBackground = (BackgroundEffect)BackgroundBox.SelectedIndex;
		UpdateBlurControls();
		_manager.RefreshAllAppearance();
		_manager.SaveSoon();
	}

	/// <summary>
	/// 背景效果的说明跟着选项换；系统亚克力时圆角改成三选一；不是毛玻璃时模糊程度拉条变灰。
	/// </summary>
	void UpdateBlurControls()
	{
		BackgroundHint.Text = Settings.DefaultBackground switch
		{
			BackgroundEffect.Translucent => "只有背景颜色，后面的壁纸原样透出来",
			BackgroundEffect.Blur => "分区后面的壁纸模糊后透出来，不透明度越低越通透；用动态壁纸或视频壁纸时自动改为半透明",
			BackgroundEffect.Acrylic => "由系统实时模糊，动态壁纸、视频壁纸也能透出来；用的是系统未公开的功能，可能有显示问题，以后的 Windows 版本也可能失效；"
					+ "圆角只有直角、小圆角、圆角三档。系统关掉透明效果或开着节电模式时没有模糊",
		};
		bool acrylic = Settings.DefaultBackground == BackgroundEffect.Acrylic;
		RadiusSliderPanel.Visibility = acrylic ? Visibility.Collapsed : Visibility.Visible;
		RadiusChoicePanel.Visibility = acrylic ? Visibility.Visible : Visibility.Collapsed;
		bool loading = _loading;
		_loading = true;
		RadiusChoiceBox.SelectedIndex = Settings.CornerRadius <= 0 ? 0 : Settings.CornerRadius <= 4 ? 1 : 2;
		_loading = loading;
		BlurRadiusCard.IsEnabled = Settings.DefaultBackground == BackgroundEffect.Blur;
		BlurRadiusHint.Visibility = acrylic ? Visibility.Visible : Visibility.Collapsed;
	}

	void SnapGapSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || SnapGapText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.SnapGap = SnapGapSlider.Value;
		_manager.SaveSoon();
	}

	// 字体下拉框各项对应的字体族名称，第一项「系统默认」为 null
	List<string?> _fontSources = [];

	/// <summary>
	/// 列出本机已安装的字体，按中文名称（没有时用英文名）排序。
	/// </summary>
	void LoadFonts()
	{
		var zh = XmlLanguage.GetLanguage("zh-cn");
		var en = XmlLanguage.GetLanguage("en-us");
		var fonts = Fonts.SystemFontFamilies
				.Select(f => (Source: f.Source, Name: f.FamilyNames.TryGetValue(zh, out var name) || f.FamilyNames.TryGetValue(en, out name) ? name : f.Source))
				.DistinctBy(f => f.Source, StringComparer.OrdinalIgnoreCase)
				.OrderBy(f => f.Name, StringComparer.CurrentCulture)
				.ToList();
		_fontSources = [null, .. fonts.Select(f => (string?)f.Source)];
		var names = new[] { "系统默认" }.Concat(fonts.Select(f => f.Name)).ToList();
		FenceFontBox.ItemsSource = names;
		DesktopFontBox.ItemsSource = names;
		FenceFontBox.SelectedIndex = FontIndex(Settings.FenceFontFamily);
		DesktopFontBox.SelectedIndex = FontIndex(Settings.DesktopFontFamily);
	}

	int FontIndex(string? family) => Math.Max(0, _fontSources.FindIndex(s => string.Equals(s, family, StringComparison.OrdinalIgnoreCase)));

	void FontBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || FenceFontBox.SelectedIndex < 0 || DesktopFontBox.SelectedIndex < 0)
		{
			return;
		}
		Settings.FenceFontFamily = _fontSources[FenceFontBox.SelectedIndex];
		Settings.DesktopFontFamily = _fontSources[DesktopFontBox.SelectedIndex];
		_manager.ApplyFonts();
		_manager.SaveSoon();
	}

	void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		if (_loading || FenceFontSizeText == null || DesktopFontSizeText == null)
		{
			return;
		}
		UpdateSliderTexts();
		Settings.FenceFontSize = FenceFontSizeSlider.Value;
		Settings.DesktopFontSize = DesktopFontSizeSlider.Value;
		_manager.ApplyFonts();
		_manager.SaveSoon();
	}

	void UpdateSliderTexts()
	{
		FenceFontSizeText.Text = $"{FenceFontSizeSlider.Value:0}";
		DesktopFontSizeText.Text = $"{DesktopFontSizeSlider.Value:0}";
		OpacityText.Text = $"{OpacitySlider.Value:0}%";
		RadiusText.Text = $"{RadiusSlider.Value:0}";
		BlurRadiusText.Text = $"{BlurRadiusSlider.Value:0}";
		SnapGapText.Text = SnapGapSlider.Value == 0 ? "紧贴" : $"{SnapGapSlider.Value:0}";
		TabHoverDelayText.Text = TabHoverDelaySlider.Value == 0 ? "立即" : $"{TabHoverDelaySlider.Value:0} 毫秒";
		CollapseDelayText.Text = $"{CollapseDelaySlider.Value:0} 毫秒";
		AutoHideRevealDelayText.Text = AutoHideRevealDelaySlider.Value == 0 ? "立即" : $"{AutoHideRevealDelaySlider.Value:0} 毫秒";
	}

	void IconSizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loading || IconSizeBox.SelectedIndex < 0)
		{
			return;
		}
		Settings.DefaultIconSize = (IconSizeMode)IconSizeBox.SelectedIndex;
		_manager.RefreshAllViewMode();
		_manager.SaveSoon();
	}

	void ResetAppearance_Click(object sender, RoutedEventArgs e)
	{
		if (MessageDialog.Show("重置外观", "所有分区单独设置的颜色、不透明度、背景效果、边框、图标大小和图标名称都将清除，改用默认外观。", "全部重置", "取消") == 0)
		{
			_manager.ResetAllAppearance();
		}
	}

	/// <summary>
	/// 「常规」「桌面」「分区」「外观」各页底部的「恢复默认」：这一页的设置改回新装时的默认值（取自新建的 AppSettings），
	/// 照各项改动时的做法生效，再重新载入界面。「外观」页只恢复默认外观，不动各分区单独的设置（那是「全部重置」）。
	/// </summary>
	void ResetPage_Click(object sender, RoutedEventArgs e)
	{
		if (sender is not FrameworkElement { Tag: string page }
				|| MessageDialog.Show("恢复默认", $"把「{page}」页的设置恢复成默认值吗？", "恢复默认", "取消") != 0)
		{
			return;
		}
		ResetPage(page, new AppSettings());
		_manager.SaveSoon();
		LoadValues();
	}

	/// <summary>
	/// 「恢复默认」页的「恢复全部默认设置」：各页的设置和整理规则都恢复成默认值，先自动备份一份，恢复错了可以从「备份」页找回。
	/// 分区本身（位置、成员）和各分区单独设置的外观不动，那是数据而不是设置；后者另有「外观」页的「全部重置」。
	/// </summary>
	void ResetAll_Click(object sender, RoutedEventArgs e)
	{
		if (MessageDialog.Show("恢复全部默认设置", "常规、桌面、分区、外观、隐私模式、角标各页的选项和整理规则都将恢复成默认值，自己加的整理规则会被删除。\n\n已经建好的分区、分区里的图标和各分区单独设置的外观都不受影响。\n\n恢复前会自动备份一份，可以在「备份」页的备份列表里找回。",
				"全部恢复", "取消") != 0)
		{
			return;
		}
		SaveRules();
		if (!SettingsBackup.CreateBefore(Settings, BackupReason.ResetAll, "恢复全部默认设置", false))
		{
			return;
		}
		var defaults = new AppSettings();
		foreach (var page in new[] { "常规", "桌面", "分区", "外观", "隐私模式", "角标" })
		{
			ResetPage(page, defaults);
		}
		ResetRulesToDefaults();
		_manager.SaveSoon();
		LoadValues();
		LoadBackups();
	}

	/// <summary>
	/// 把一页的设置改回默认值，并照各项改动时的做法生效。
	/// </summary>
	void ResetPage(string page, AppSettings defaults)
	{
		switch (page)
		{
			case "常规":
				_manager.SetAutoStart(true);
				Settings.PeekHotkey = defaults.PeekHotkey;
				Settings.PreviewTool = defaults.PreviewTool;
				Settings.CustomPreviewPath = defaults.CustomPreviewPath;
				Settings.CustomPreviewArgs = defaults.CustomPreviewArgs;
				_manager.ApplyMouseHookSettings();
				if (Settings.HardwareAcceleration != defaults.HardwareAcceleration)
				{
					Settings.HardwareAcceleration = defaults.HardwareAcceleration;
					FenceManager.ApplyRenderMode(defaults.HardwareAcceleration);
				}
				break;
			case "隐私模式":
				// 还原成新装的默认值（桌面图标不打码、三种分区全打码），不是升级前的旧设置
				Settings.PrivacyAreas = defaults.PrivacyAreas;
				Settings.PrivacyBlurLevel = defaults.PrivacyBlurLevel;
				Settings.PrivacyReveal = defaults.PrivacyReveal;
				Settings.PrivacyHotkey = defaults.PrivacyHotkey;
				Settings.FenceRelockSeconds = defaults.FenceRelockSeconds;
				_manager.SetPrivacyMode(defaults.PrivacyMode);
				_manager.ApplyPrivacy();
				break;
			case "桌面":
				Settings.DoubleClickToHide = defaults.DoubleClickToHide;
				Settings.StartupVisibility = defaults.StartupVisibility;
				Settings.StartupHideTarget = defaults.StartupHideTarget;
				Settings.DrawToCreate = defaults.DrawToCreate;
				Settings.DesktopSingleClickOpen = defaults.DesktopSingleClickOpen;
				if (Settings.DesktopContextMenu != defaults.DesktopContextMenu)
				{
					Settings.DesktopContextMenu = defaults.DesktopContextMenu;
					DesktopMenu.Apply(defaults.DesktopContextMenu);
				}
				_manager.SetDoubleClickTarget(defaults.DoubleClickTarget);
				_manager.ApplyMouseHookSettings();
				break;
			case "分区":
				bool hiddenChanged = Settings.ShowHiddenFiles != defaults.ShowHiddenFiles;
				Settings.ExpandOnHover = defaults.ExpandOnHover;
				Settings.FenceSingleClickOpen = defaults.FenceSingleClickOpen;
				Settings.CollapseDelay = defaults.CollapseDelay;
				Settings.ShowTitleBars = defaults.ShowTitleBars;
				Settings.AutoHide = defaults.AutoHide;
				Settings.AutoHideShowLine = defaults.AutoHideShowLine;
				Settings.AutoHideLineColor = defaults.AutoHideLineColor;
				Settings.AutoHideRevealDelay = defaults.AutoHideRevealDelay;
				Settings.TabsFillWidth = defaults.TabsFillWidth;
				Settings.TabAlignment = defaults.TabAlignment;
				Settings.SwitchTabOnHover = defaults.SwitchTabOnHover;
				Settings.TabHoverDelay = defaults.TabHoverDelay;
				Settings.SnapToEdges = defaults.SnapToEdges;
				Settings.SnapToGrid = defaults.SnapToGrid;
				Settings.SnapGap = defaults.SnapGap;
				Settings.ShowHiddenFiles = defaults.ShowHiddenFiles;
				Settings.OpenPortalFoldersInExplorer = defaults.OpenPortalFoldersInExplorer;
				_manager.ApplyCollapseDelay();
				_manager.ApplyAutoHide();
				_manager.RefreshAllTabs();
				if (hiddenChanged)
				{
					_manager.RefreshAllItems();
				}
				break;
			case "外观":
				Settings.DefaultColor = defaults.DefaultColor;
				Settings.DefaultOpacity = defaults.DefaultOpacity;
				Settings.ContentFollowsOpacity = defaults.ContentFollowsOpacity;
				Settings.DefaultBackground = defaults.DefaultBackground;
				Settings.BlurRadius = defaults.BlurRadius;
				_manager.Wallpaper.BlurRadius = defaults.BlurRadius;
				_manager.Wallpaper.Refresh();
				Settings.DefaultBorder = defaults.DefaultBorder;
				Settings.CornerRadius = defaults.CornerRadius;
				Settings.DefaultIconSize = defaults.DefaultIconSize;
				Settings.FenceFontFamily = defaults.FenceFontFamily;
				Settings.FenceFontSize = defaults.FenceFontSize;
				Settings.DesktopFontFamily = defaults.DesktopFontFamily;
				Settings.DesktopFontSize = defaults.DesktopFontSize;
				Settings.ShowIconNames = defaults.ShowIconNames;
				Settings.FollowTextScale = defaults.FollowTextScale;
				Settings.TextShadow = defaults.TextShadow;
				Settings.FlightAnimation = defaults.FlightAnimation;
				bool thumbnailsReset = !OrganizeRule.ParseExtensions(Settings.ThumbnailExtensions).SetEquals(OrganizeRule.ParseExtensions(defaults.ThumbnailExtensions));
				Settings.ThumbnailExtensions = defaults.ThumbnailExtensions;
				_manager.ApplyFonts();
				_manager.RefreshAllAppearance();
				_manager.RefreshAllViewMode();
				if (thumbnailsReset)
				{
					_manager.ApplyThumbnails();
				}
				break;
			case "角标":
				Settings.OverlayMode = defaults.OverlayMode;
				Settings.ShowShortcutArrows = defaults.ShowShortcutArrows;
				Settings.ShowShareOverlay = defaults.ShowShareOverlay;
				Settings.ShowOtherSystemOverlays = defaults.ShowOtherSystemOverlays;
				Settings.CustomOverlayHandlers = defaults.CustomOverlayHandlers;
				_manager.ApplyShortcutArrows();
				break;
		}
	}

	#endregion

	#region 整理规则

	void Rule_LostFocus(object sender, RoutedEventArgs e) => SaveRules();

	/// <summary>
	/// 别处（图标右键菜单「以后把这类文件都放到这里…」）改了规则列表，设置窗口开着时重新载入，免得下次保存时用旧列表把它盖掉。
	/// </summary>
	public void ReloadRules()
	{
		_rules.Clear();
		foreach (var rule in Settings.Rules)
		{
			_rules.Add(rule);
		}
	}

	void SaveRules()
	{
		Settings.Rules = _rules.ToList();
		_manager.SaveSoon();
	}

	void AddRule_Click(object sender, RoutedEventArgs e)
	{
		// 扩展名留空，由输入框里的提示文字说明格式；预填示例会被当成能匹配所有文件
		var rule = new OrganizeRule { Name = "新规则" };
		// 新规则放在兜底规则之前，否则永远匹配不到
		int fallbackIndex = _rules.ToList().FindIndex(r => r.IsFallback);
		if (fallbackIndex >= 0)
		{
			_rules.Insert(fallbackIndex, rule);
		}
		else
		{
			_rules.Add(rule);
		}
		SaveRules();
	}

	/// <summary>
	/// 兜底规则删掉后单独补回来，放在最后：它收纳其他规则都没匹配到的项目，排在前面会挡住后面的规则。
	/// </summary>
	void AddFallbackRule_Click(object sender, RoutedEventArgs e)
	{
		if (_rules.Any(r => r.IsFallback))
		{
			return;
		}
		var fallback = OrganizeRule.CreateDefaults().Single(r => r.IsFallback);
		_rules.Add(fallback);
		SaveRules();
	}

	/// <summary>
	/// 列表里没有兜底规则时才显示「添加兜底规则」。
	/// </summary>
	void UpdateAddFallbackButton()
	{
		AddFallbackRuleButton.Visibility = _rules.Any(r => r.IsFallback) ? Visibility.Collapsed : Visibility.Visible;
	}

	void DeleteRule_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.DataContext is OrganizeRule rule)
		{
			_rules.Remove(rule);
			SaveRules();
		}
	}

	/// <summary>
	/// 给分类表里还没有规则的类别各建一条规则，排在第一条按快捷方式扩展名归类的规则前面（没有就排在兜底规则前面）：
	/// 排在后面的话快捷方式先被「快捷方式」规则收走，类别规则永远匹配不到。旧配置升级上来不会自动加，由用户在这里决定。
	/// </summary>
	void AddCategoryRules_Click(object sender, RoutedEventArgs e)
	{
		var names = ShortcutCategories.Names();
		if (ShortcutCategories.LastError is string error)
		{
			MessageDialog.Show("添加分类规则", $"快捷方式分类表读不出来：\n\n{error}\n\n请先改好 {ShortcutCategories.FilePath}。", "确定");
			return;
		}
		var existing = _rules.Select(r => r.ShortcutCategory.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var added = OrganizeRule.CreateCategoryRules(names.Where(n => !existing.Contains(n)));
		if (added.Count == 0)
		{
			MessageDialog.Show("添加分类规则", "分类表里的每个类别都已经有规则了。", "确定");
			return;
		}
		var list = _rules.ToList();
		int index = list.FindIndex(r => !r.IsFallback && OrganizeRule.ParseExtensions(r.Extensions).Contains(".lnk"));
		if (index < 0)
		{
			index = list.FindIndex(r => r.IsFallback);
		}
		if (index < 0)
		{
			index = list.Count;
		}
		foreach (var rule in added)
		{
			_rules.Insert(index++, rule);
		}
		SaveRules();
		Log.Info($"添加分类规则：{string.Join("、", added.Select(r => r.Name))}");
	}

	void EditCategories_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			var file = ShortcutCategories.EnsureFile();
			ExplorerShell.Open("notepad.exe", $"\"{file}\"", Path.GetDirectoryName(file)!);
		}
		catch (Exception ex)
		{
			Log.Warn("打开快捷方式分类表失败", ex);
			MessageDialog.Show("编辑分类表", $"打不开分类表：{ex.Message}", "确定");
		}
	}

	void ResetRules_Click(object sender, RoutedEventArgs e)
	{
		if (MessageDialog.Show("恢复默认规则", "当前规则将被替换为默认规则，确定吗？", "恢复默认", "取消") != 0)
		{
			return;
		}
		ResetRulesToDefaults();
	}

	void ResetRulesToDefaults()
	{
		_rules.Clear();
		foreach (var rule in OrganizeRule.CreateDefaults())
		{
			_rules.Add(rule);
		}
		SaveRules();
	}

	#endregion

	#region 备份

	void LoadBackups()
	{
		var backups = SettingsBackup.List();
		BackupList.ItemsSource = backups;
		NoBackupText.Visibility = backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
	}

	void BackupNow_Click(object sender, RoutedEventArgs e)
	{
		SaveRules();
		if (SettingsBackup.Create(Settings, BackupReason.Manual))
		{
			LoadBackups();
		}
	}

	void ExportSettings_Click(object sender, RoutedEventArgs e)
	{
		SaveRules();
		var dialog = new SaveFileDialog
		{
			Title = "导出当前配置",
			FileName = $"MyDesktop 配置 {DateTime.Now:yyyy-MM-dd}.json",
			Filter = "MyDesktop 配置 (*.json)|*.json",
		};
		if (dialog.ShowDialog(this) != true)
		{
			return;
		}
		try
		{
			SettingsStore.SaveTo(Settings, dialog.FileName);
		}
		catch (Exception ex)
		{
			Log.Warn($"导出配置失败：{dialog.FileName}", ex);
			MessageDialog.Show("导出当前配置", $"导出失败：{ex.Message}", "确定");
		}
	}

	void ImportSettings_Click(object sender, RoutedEventArgs e)
	{
		var dialog = new OpenFileDialog
		{
			Title = "从文件恢复配置",
			Filter = "MyDesktop 配置 (*.json)|*.json",
		};
		if (dialog.ShowDialog(this) == true)
		{
			_manager.RestoreSettings(dialog.FileName);
		}
	}

	void RestoreBackup_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.DataContext is BackupEntry entry)
		{
			_manager.RestoreSettings(entry.File);
		}
	}

	void DeleteBackup_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.DataContext is BackupEntry entry)
		{
			SettingsBackup.Delete(entry);
			LoadBackups();
		}
	}

	#endregion

	void OpenDataDir_Click(object sender, RoutedEventArgs e) => OpenInExplorer(AppPaths.DataDir);

	void CheckUpdate_Click(object sender, RoutedEventArgs e) => _ = _manager.Updater.CheckAsync(true);

	void InstallUpdate_Click(object sender, RoutedEventArgs e) => _ = _manager.Updater.InstallAsync();

	void SkipUpdate_Click(object sender, RoutedEventArgs e) => _manager.Updater.Skip();

	void CancelUpdate_Click(object sender, RoutedEventArgs e) => _manager.Updater.CancelDownload();

	void OpenReleasesPage_Click(object sender, RoutedEventArgs e) => Updater.OpenReleasesPage();

	void OpenReleaseNotes_Click(object sender, RoutedEventArgs e)
	{
		if (_manager.Updater.Latest is { } release)
		{
			Updater.OpenPage(release);
		}
	}

	/// <summary>
	/// 切到导航里叫这个名字的页（托盘「检查更新…」、更新通知打开「关于」页）。
	/// </summary>
	public void ShowPage(string page)
	{
		var item = NavList.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string)i.Content == page)
				?? throw new ArgumentException($"设置里没有「{page}」这一页", nameof(page));
		item.IsSelected = true;
		item.BringIntoView();
	}

	// 「关于」页更新内容区当前显示的是哪个版本的说明，没变就不重排
	Updater.Release? _shownNotes;

	/// <summary>
	/// 按 Updater 的状态刷新「关于」页的更新区域；设置窗口开着时每次状态变化都调用，重新打开时按当前状态显示（下载照常在后台进行）。
	/// </summary>
	void RenderUpdate()
	{
		var updater = _manager.Updater;
		var status = updater.Status;
		bool checking = status == UpdateStatus.Checking;
		UpdateCheckingBar.IsIndeterminate = checking;
		UpdateCheckingBar.Visibility = checking ? Visibility.Visible : Visibility.Collapsed;
		CheckUpdateButton.IsEnabled = status is not (UpdateStatus.Checking or UpdateStatus.Downloading or UpdateStatus.Verifying or UpdateStatus.Installing);
		UpdateStatusRun.Text = status switch
		{
			UpdateStatus.Idle => updater.Message ?? LastCheckText(),
			UpdateStatus.Checking => "正在检查…",
			UpdateStatus.UpToDate => $"已是最新版本 {Updater.CurrentVersion.ToString(3)}",
			UpdateStatus.Available => updater.Message ?? $"发现新版本 {updater.Latest?.Version.ToString(3)}",
			UpdateStatus.Downloading => $"正在下载 {updater.Latest?.Version.ToString(3)}",
			UpdateStatus.Verifying => "正在核对安装包的签名…",
			UpdateStatus.Installing => updater.Message ?? "正在启动安装程序…",
			UpdateStatus.Failed => $"{updater.Message} ",
		};
		UpdateReleasesLink.Inlines.Clear();
		if (status == UpdateStatus.Failed)
		{
			UpdateReleasesLink.Inlines.Add("打开发行版页面");
		}
		var release = updater.Latest;
		UpdateAvailableCard.Visibility = release != null ? Visibility.Visible : Visibility.Collapsed;
		if (release == null)
		{
			_shownNotes = null;
			return;
		}
		UpdateVersionText.Text = $"MyDesktop {release.Version.ToString(3)}（当前版本 {Updater.CurrentVersion.ToString(3)}）";
		if (release != _shownNotes)
		{
			_shownNotes = release;
			MessageDialog.FillMessage(UpdateNotesPanel, release.Notes ?? string.Empty);
			UpdateNotesScroll.ScrollToTop();
		}
		UpdateNotesScroll.Visibility = string.IsNullOrEmpty(release.Notes) ? Visibility.Collapsed : Visibility.Visible;
		UpdateNotesMissing.Visibility = release.Notes == null ? Visibility.Visible : Visibility.Collapsed;
		bool waiting = status is UpdateStatus.Available or UpdateStatus.Failed;
		UpdateActions.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
		UpdateProgressPanel.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
		bool downloading = status == UpdateStatus.Downloading;
		CancelUpdateButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
		// 校验、启动安装只要一会儿，进度条停在满格
		UpdateProgressBar.Value = downloading ? updater.Progress : 1;
		double total = release.AssetSize / 1048576.0;
		UpdateProgressText.Text = downloading ? $"{total * updater.Progress:0.0} / {total:0.0} MB" : status == UpdateStatus.Verifying ? "下载完成" : string.Empty;
	}

	/// <summary>
	/// 空闲时显示上次检查的时间：今天、昨天只写时刻，更早的写日期。
	/// </summary>
	string LastCheckText()
	{
		if (Settings.LastUpdateCheck is not DateTime last)
		{
			return "尚未检查";
		}
		var day = (DateTime.Today - last.Date).Days switch
		{
			0 => "今天",
			1 => "昨天",
			_ => last.Year == DateTime.Today.Year ? $"{last.Month} 月 {last.Day} 日" : $"{last.Year} 年 {last.Month} 月 {last.Day} 日",
		};
		return $"上次检查：{day} {last:HH:mm}";
	}

	/// <summary>
	/// 填充「致谢」页和关于页的「感谢 N 位用户」链接；名单读不出来时记日志，两处都显示读取失败，不显示空名单。
	/// </summary>
	void LoadThanks()
	{
		try
		{
			var people = ThanksList.Load();
			ThanksItems.ItemsSource = people;
			ThanksLinkText.Text = $"感谢 {people.Count} 位用户的帮助 →";
		}
		catch (Exception ex)
		{
			Log.Error("读取致谢名单失败", ex);
			ThanksError.Text = $"致谢名单读取失败：{ex.Message}";
			ThanksError.Visibility = Visibility.Visible;
			ThanksLinkText.Text = "致谢名单读取失败 →";
		}
	}

	void ThanksLink_Click(object sender, RoutedEventArgs e) => ThanksNavItem.IsSelected = true;

	void Feedback_Click(object sender, RoutedEventArgs e)
	{
		try
		{
			Process.Start(new ProcessStartInfo(IssuesPage) { UseShellExecute = true })?.Dispose();
		}
		catch (Exception ex)
		{
			Log.Warn("打开反馈页面失败", ex);
		}
	}

	static void OpenInExplorer(string folder)
	{
		try
		{
			// 经资源管理器打开，遵守用户设置的文件夹默认打开方式（如 Files），也不继承 MyDesktop 的 Job 限制；
			// 末尾补上分隔符，明确是目录
			ExplorerShell.Open(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, folder);
		}
		catch (Exception ex)
		{
			Log.Warn($"打开文件夹失败：{folder}", ex);
		}
	}
}
