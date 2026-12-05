using System.IO.Enumeration;
using System.Text.Json.Serialization;

namespace MyDesktop.Models;

public enum SortField
{
	Name,
	Type,
	Size,
	Modified,
	/// <summary>
	/// 用户拖动图标调整的顺序。
	/// </summary>
	Custom,
}

/// <summary>
/// 角标处理程序（ShellIconOverlayIdentifiers）的角标怎么取。
/// </summary>
public enum OverlayMode
{
	/// <summary>
	/// 和资源管理器一样，用系统加载的处理程序、按它们报告的优先级取角标。
	/// </summary>
	FollowSystem,
	/// <summary>
	/// 由本程序加载勾选的处理程序，和「系统角标」（Windows 内置的角标）排成一个列表，按列表顺序取第一个认领的。
	/// </summary>
	Custom,
}

/// <summary>
/// 选中图标后按空格键调用的第三方预览工具（同时只能启用一个）。
/// </summary>
public enum PreviewProvider
{
	None = 0,
	Auto = 1,
	QuickLook = 2,
	PowerToysPeek = 3,
	Seer = 4,
	Custom = 5,
}

public enum IconSizeMode
{
	Small,
	Medium,
	Large,
	ExtraLarge,
}

public enum FenceView
{
	Icons,
	List,
	/// <summary>
	/// 和资源管理器的「详细信息」一样一行一项，名称后面是修改日期、类型、大小。
	/// </summary>
	Details,
}

/// <summary>
/// 分区卷起后收向哪条边，标题栏就在这一侧。
/// </summary>
public enum RollEdge
{
	Top,
	Bottom,
	Left,
	Right,
}

/// <summary>
/// 隐藏/显示的对象。
/// </summary>
public enum HideTarget
{
	All,
	Icons,
	Fences,
}

/// <summary>
/// 程序启动时图标和分区显示还是隐藏。
/// </summary>
public enum StartupVisibility
{
	Show,
	/// <summary>
	/// 按 AppSettings.StartupHideTarget 隐藏。
	/// </summary>
	Hide,
	/// <summary>
	/// 和上次退出时一样（AppSettings.LastHidden）。
	/// </summary>
	Restore,
}

/// <summary>
/// 分区的背景效果。
/// </summary>
public enum BackgroundEffect
{
	/// <summary>
	/// 只有背景颜色。
	/// </summary>
	Translucent,
	/// <summary>
	/// 自己画的毛玻璃：背景颜色下面铺一层模糊后的壁纸（Services/WallpaperBlur）。
	/// </summary>
	Blur,
	/// <summary>
	/// 系统亚克力（实验性，Views/AcrylicBackdrop）：能透出动态壁纸，用的是系统未公开的接口。
	/// </summary>
	Acrylic,
}

/// <summary>
/// 标签不铺满标题栏时靠哪一边排。
/// </summary>
public enum TabAlignment
{
	Left,
	Right,
}

/// <summary>
/// 分区密码锁的解锁方式。
/// </summary>
public enum FenceLockMethod
{
	/// <summary>
	/// 输入自定义的密码（AppSettings.FenceLockPassword）。
	/// </summary>
	Password,
	/// <summary>
	/// Windows Hello（PIN、指纹、人脸），系统显示验证框；设过密码的话，Hello 用不了时改用密码。
	/// </summary>
	WindowsHello,
}

/// <summary>
/// 隐私模式下打码的内容什么时候露出来。
/// </summary>
public enum PrivacyReveal
{
	/// <summary>
	/// 鼠标指着的那一块露出：散放图标按单个图标，分区按整个分区。
	/// </summary>
	Hover,
	/// <summary>
	/// 桌面（包括分区、桌面图标、速览的搜索框）成为前台时全部露出。
	/// </summary>
	DesktopActive,
	/// <summary>
	/// 一直打码，名称提示也不显示。
	/// </summary>
	Never,
}

/// <summary>
/// 隐私模式分开设置的区域，按图标画在哪个窗口判定（见 Views/Privacy.AreaOf）。
/// </summary>
public enum PrivacyArea
{
	/// <summary>
	/// 桌面上散放的图标（图标层）。
	/// </summary>
	DesktopIcons,
	DesktopFences,
	PortalFences,
	SmartFences,
}

/// <summary>
/// 隐私模式下一个区域打码哪些内容。
/// </summary>
public sealed class PrivacyContent
{
	public bool Icons { get; set; }

	/// <summary>
	/// 图标名称（详细信息视图里的日期、类型、大小也算）。
	/// </summary>
	public bool Names { get; set; }

	/// <summary>
	/// 分区标题，包括标签页的标题和映射分区进入子文件夹后的路径；桌面图标区域没有标题，始终为 false。
	/// </summary>
	public bool Titles { get; set; }

	public PrivacyContent Clone() => new() { Icons = Icons, Names = Names, Titles = Titles };
}

/// <summary>
/// 隐私模式各区域打码的内容。
/// </summary>
public sealed class PrivacyAreas
{
	public PrivacyContent DesktopIcons { get; set; } = new();

	public PrivacyContent DesktopFences { get; set; } = new();

	public PrivacyContent PortalFences { get; set; } = new();

	public PrivacyContent SmartFences { get; set; } = new();

	public PrivacyContent For(PrivacyArea area)
	{
		return area switch
		{
			PrivacyArea.DesktopIcons => DesktopIcons,
			PrivacyArea.DesktopFences => DesktopFences,
			PrivacyArea.PortalFences => PortalFences,
			PrivacyArea.SmartFences => SmartFences,
		};
	}

	/// <summary>
	/// 新装的默认值：桌面图标不打码，三种分区三项全打码（Max 2026-12-05 定）。
	/// </summary>
	public static PrivacyAreas CreateDefaults()
	{
		return new PrivacyAreas
		{
			DesktopIcons = new PrivacyContent(),
			DesktopFences = new PrivacyContent { Icons = true, Names = true, Titles = true },
			PortalFences = new PrivacyContent { Icons = true, Names = true, Titles = true },
			SmartFences = new PrivacyContent { Icons = true, Names = true, Titles = true },
		};
	}

	/// <summary>
	/// 旧配置升级：四个区域都照搬旧的三个全局开关，保留升级前的样子（桌面图标没有标题）。
	/// </summary>
	public static PrivacyAreas FromLegacy(bool icons, bool names, bool titles)
	{
		return new PrivacyAreas
		{
			DesktopIcons = new PrivacyContent { Icons = icons, Names = names },
			DesktopFences = new PrivacyContent { Icons = icons, Names = names, Titles = titles },
			PortalFences = new PrivacyContent { Icons = icons, Names = names, Titles = titles },
			SmartFences = new PrivacyContent { Icons = icons, Names = names, Titles = titles },
		};
	}

	public PrivacyAreas Clone()
	{
		return new PrivacyAreas
		{
			DesktopIcons = DesktopIcons.Clone(),
			DesktopFences = DesktopFences.Clone(),
			PortalFences = PortalFences.Clone(),
			SmartFences = SmartFences.Clone(),
		};
	}
}

/// <summary>
/// 全局设置与全部分区布局，序列化为数据目录下的 settings.json。
/// </summary>
public sealed class AppSettings : IJsonOnDeserializing, IJsonOnDeserialized
{
	public bool DoubleClickToHide { get; set; } = true;

	/// <summary>
	/// 双击桌面空白处时隐藏/显示的对象，默认图标和分区一起。
	/// </summary>
	public HideTarget DoubleClickTarget { get; set; } = HideTarget.All;

	/// <summary>
	/// 启动时显示还是隐藏；隐藏后只能双击桌面恢复，所以关掉「双击桌面隐藏」时一律显示。
	/// </summary>
	public StartupVisibility StartupVisibility { get; set; } = StartupVisibility.Show;

	/// <summary>
	/// 启动时隐藏的对象（StartupVisibility 为 Hide 时）。
	/// </summary>
	public HideTarget StartupHideTarget { get; set; } = HideTarget.All;

	/// <summary>
	/// 最近一次隐藏着的对象，null 表示都显示着；每次隐藏或显示时记下，下次启动「和上次退出时一样」据此恢复。
	/// </summary>
	public HideTarget? LastHidden { get; set; }

	/// <summary>
	/// 合并成标签页后，标签平分标题栏的宽度、名称居中。
	/// </summary>
	public bool TabsFillWidth { get; set; } = true;

	/// <summary>
	/// 标签不平分宽度时靠哪一边排。
	/// </summary>
	public TabAlignment TabAlignment { get; set; } = TabAlignment.Left;

	/// <summary>
	/// 鼠标停在标签上一会儿就切换过去，不用点击。
	/// </summary>
	public bool SwitchTabOnHover { get; set; } = true;

	/// <summary>
	/// 鼠标停在标签上多久切换（毫秒）。
	/// </summary>
	public int TabHoverDelay { get; set; } = 200;

	public bool ExpandOnHover { get; set; } = true;

	/// <summary>
	/// 单击分区里的图标就打开，不用双击；按住 Ctrl、Shift 单击仍是多选。开着时不再「单击已选中图标的名称开始改名」，改名用 F2 或右键菜单。
	/// </summary>
	public bool FenceSingleClickOpen { get; set; }

	/// <summary>
	/// 单击桌面上散放的图标就打开，其余同 FenceSingleClickOpen。
	/// </summary>
	public bool DesktopSingleClickOpen { get; set; }

	/// <summary>
	/// 1.7.2 及以前分区和桌面共用的「单击打开图标」开关：只读不写，读到时两个开关都取它的值。
	/// </summary>
	[JsonPropertyName("SingleClickOpen")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? LegacySingleClickOpen
	{
		get => null;
		set
		{
			if (value is bool open)
			{
				FenceSingleClickOpen = open;
				DesktopSingleClickOpen = open;
			}
		}
	}

	/// <summary>
	/// 鼠标移开后多久收起悬停展开的分区（毫秒）；收起前鼠标还在分区上时按这个间隔再看，所以不能为 0。
	/// </summary>
	public int CollapseDelay { get; set; } = 400;

	/// <summary>
	/// 卷起的分区连标题栏也藏起来，鼠标移到收起那一条所在的位置时再展开；分区单独设置 FenceSettings.AutoHide 时以分区为准。默认关闭。
	/// </summary>
	public bool AutoHide { get; set; }

	/// <summary>
	/// 展开的分区显示标题栏；关掉后标题栏平时不显示、内容占满整个分区，鼠标移到原来标题栏那一条时才浮出来（拖动、卷起、菜单都在上面）。
	/// 卷起的分区照常显示收起的那一条。各分区可以单独设置（FenceSettings.ShowTitleBar）。
	/// </summary>
	public bool ShowTitleBars { get; set; } = true;

	/// <summary>
	/// 自动隐藏的分区藏起来后，在收起那一条靠收向的一侧留一道细线，提示分区藏在这里。
	/// </summary>
	public bool AutoHideShowLine { get; set; }

	/// <summary>
	/// 自动隐藏后那道细线的颜色（#RRGGBB）；浅色桌面上可以改成深色。
	/// </summary>
	public string AutoHideLineColor { get; set; } = "#FFFFFF";

	/// <summary>
	/// 鼠标在自动隐藏的分区那一条上停多久才展开（毫秒），免得鼠标路过时误弹出；0 为立即展开。
	/// </summary>
	public int AutoHideRevealDelay { get; set; } = 50;

	public bool SnapToEdges { get; set; } = true;

	/// <summary>
	/// 吸附到相邻分区时两者之间的间距（DIP），0 表示紧贴。
	/// </summary>
	public double SnapGap { get; set; } = 0;

	/// <summary>
	/// 调整分区大小时按图标的整行、整列吸附。
	/// </summary>
	public bool SnapToGrid { get; set; } = true;

	/// <summary>
	/// 在桌面空白处用左键框选后，在选框旁弹出新建分区、新建映射分区的选项。
	/// </summary>
	public bool DrawToCreate { get; set; } = true;

	/// <summary>
	/// 在桌面右键菜单中显示 MyDesktop 子菜单。
	/// </summary>
	public bool DesktopContextMenu { get; set; } = true;

	/// <summary>
	/// 启动后和之后每天自动检查一次新版本。
	/// </summary>
	public bool AutoCheckUpdates { get; set; } = true;

	/// <summary>
	/// 上次检查新版本的时间（手动检查也算）；程序一直开着时，自动检查据此每天查一次。
	/// </summary>
	public DateTime? LastUpdateCheck { get; set; }

	/// <summary>
	/// 用户选择「跳过此版本」的发行版标签（如 v1.0.2），自动检查时不再提示它。
	/// </summary>
	public string? SkippedVersion { get; set; }

	/// <summary>
	/// 映射分区显示隐藏文件，desktop.ini 这类受保护的系统文件另外跟随资源管理器的「隐藏受保护的操作系统文件」；
	/// 桌面分区和散放图标跟随资源管理器的「隐藏的项目」设置。
	/// </summary>
	public bool ShowHiddenFiles { get; set; }

	/// <summary>
	/// 映射分区（含智能分区）里双击文件夹用资源管理器打开（GitHub #22）；默认关，在分区里进入这个文件夹。
	/// </summary>
	public bool OpenPortalFoldersInExplorer { get; set; }

	/// <summary>
	/// 桌面上新出现的文件按整理规则自动归入分区。
	/// </summary>
	public bool AutoOrganize { get; set; }

	public const string DefaultPeekHotkey = "Ctrl+Alt+Space";

	/// <summary>
	/// 速览的全局快捷键，如「Ctrl+Alt+Space」：把所有分区和桌面图标临时提到当前窗口上面，同时弹出搜索框；空字符串表示不用快捷键。
	/// </summary>
	public string PeekHotkey { get; set; } = DefaultPeekHotkey;

	/// <summary>
	/// 1.11.0 及以前单独的「搜索桌面图标」快捷键：只读不写，搜索已并进速览，读到时沿用为速览快捷键。
	/// 清除过的（空字符串）保持清除；还是当时默认的 Alt+Space 的改用速览的默认快捷键：
	/// Alt+Space 是系统的窗口菜单键，常被其他启动器占用，注册不上（实测用户日志里一直报占用）。
	/// 配置里同时有 PeekHotkey（测试版写过）时，后读到的 PeekHotkey 为准。
	/// </summary>
	[JsonPropertyName("SearchHotkey")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string? LegacySearchHotkey
	{
		get => null;
		set
		{
			if (value != null)
			{
				PeekHotkey = value == "Alt+Space" ? DefaultPeekHotkey : value;
			}
		}
	}

	/// <summary>
	/// 隐私模式：把图标图片、名称、分区标题打码，用于共享屏幕、录屏、身边有人时；重启后保持。
	/// </summary>
	public bool PrivacyMode { get; set; }

	/// <summary>
	/// 隐私模式下各区域打码哪些内容。配置里没有这一项的是 1.15.3 及以前的旧配置，读完后按旧的三个全局开关填（见 OnDeserialized）。
	/// </summary>
	public PrivacyAreas PrivacyAreas { get; set; } = PrivacyAreas.CreateDefaults();

	// 旧配置的三个全局开关（没写过时就是当时的默认值 true），只在迁移时用
	bool _legacyPrivacyIcons = true;
	bool _legacyPrivacyNames = true;
	bool _legacyPrivacyTitles = true;

	/// <summary>
	/// 1.15.3 及以前全局的「打码图标图片」：只读不写，迁移成 PrivacyAreas。
	/// </summary>
	[JsonPropertyName("PrivacyIcons")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? LegacyPrivacyIcons
	{
		get => null;
		set => _legacyPrivacyIcons = value ?? true;
	}

	/// <summary>
	/// 1.15.3 及以前全局的「打码图标名称」：只读不写，迁移成 PrivacyAreas。
	/// </summary>
	[JsonPropertyName("PrivacyNames")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? LegacyPrivacyNames
	{
		get => null;
		set => _legacyPrivacyNames = value ?? true;
	}

	/// <summary>
	/// 1.15.3 及以前全局的「打码分区标题」：只读不写，迁移成 PrivacyAreas。
	/// </summary>
	[JsonPropertyName("PrivacyTitles")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? LegacyPrivacyTitles
	{
		get => null;
		set => _legacyPrivacyTitles = value ?? true;
	}

	/// <summary>
	/// 从配置文件读入前先清掉 PrivacyAreas：读完还是空的，说明是没有这一项的旧配置（新装不经过反序列化，直接用默认值）。
	/// </summary>
	void IJsonOnDeserializing.OnDeserializing() => PrivacyAreas = null!;

	void IJsonOnDeserialized.OnDeserialized()
	{
		if (PrivacyAreas == null)
		{
			// 旧配置升级保留现状：四个区域都按旧的全局开关打码，桌面图标也照旧打码，不用新装的默认值；下次保存时写回新字段，只迁移这一次
			PrivacyAreas = PrivacyAreas.FromLegacy(_legacyPrivacyIcons, _legacyPrivacyNames, _legacyPrivacyTitles);
			PrivacyAreasMigrated = true;
		}
	}

	/// <summary>
	/// 这次读入的是旧配置，PrivacyAreas 刚由旧的全局开关迁移过来（启动时记日志用，不保存）。
	/// </summary>
	[JsonIgnore]
	public bool PrivacyAreasMigrated { get; private set; }

	/// <summary>
	/// 隐私模式下打码的内容什么时候露出来。
	/// </summary>
	public PrivacyReveal PrivacyReveal { get; set; } = PrivacyReveal.Hover;

	public const int DefaultPrivacyBlurLevel = 8;

	/// <summary>
	/// 隐私模式的模糊程度，1～10，越大越模糊（见 Views/Privacy）。
	/// </summary>
	public int PrivacyBlurLevel { get; set; } = DefaultPrivacyBlurLevel;

	public const string DefaultPrivacyHotkey = "Ctrl+Alt+P";

	/// <summary>
	/// 开关隐私模式的全局快捷键；空字符串表示不用快捷键。
	/// </summary>
	public string PrivacyHotkey { get; set; } = DefaultPrivacyHotkey;

	/// <summary>
	/// 分区密码锁的密码，只存 PBKDF2 的校验值（格式见 Core/FenceLockPassword），不存明文；为空表示还没设密码。
	/// </summary>
	public string? FenceLockPassword { get; set; }

	/// <summary>
	/// 分区密码锁的解锁方式；选 Windows Hello 时密码可以不设，设了就是 Hello 用不了时的备用。
	/// </summary>
	public FenceLockMethod FenceLockMethod { get; set; }

	/// <summary>
	/// 解锁后鼠标离开分区多少秒重新锁上；0 表示离开就锁。卷起时总是立即锁上。
	/// </summary>
	public double FenceRelockSeconds { get; set; } = 3;

	/// <summary>
	/// 空格预览文件使用的第三方工具；默认自动选择本机检测到的已安装工具（同时只能启用一个）。
	/// </summary>
	public PreviewProvider PreviewTool { get; set; } = PreviewProvider.Auto;

	/// <summary>
	/// 自定义预览工具的可执行文件路径（PreviewTool 为 Custom 时使用）。
	/// </summary>
	public string? CustomPreviewPath { get; set; }

	/// <summary>
	/// 自定义预览工具的参数模板，{path} 会替换为选中文件的路径。
	/// </summary>
	public string CustomPreviewArgs { get; set; } = "\"{path}\"";

	/// <summary>
	/// 已经给升级上来的配置补过快捷方式分类规则（见 FenceManager.MigrateCategoryRules）；只补一次，之后用户删掉也不再加回来。
	/// </summary>
	public bool CategoryRulesMigrated { get; set; }

	public bool TextShadow { get; set; } = true;

	/// <summary>
	/// 默认显示缩略图的扩展名：图片和视频。PDF、Office 文档等的首页预览缩小后像白纸、看不出类型，默认显示类型图标。
	/// </summary>
	public const string DefaultThumbnailExtensions = "jpg jpeg png gif bmp webp heic tif tiff ico mp4 mkv mov avi wmv flv webm m4v";

	/// <summary>
	/// 显示缩略图（内容预览）的扩展名，空格或逗号分隔、带不带点都行，按 OrganizeRule.ParseExtensions 解析；
	/// 其他文件显示类型图标，文件夹始终显示图标。为空表示所有文件都显示图标。
	/// </summary>
	public string ThumbnailExtensions { get; set; } = DefaultThumbnailExtensions;

	/// <summary>
	/// 快捷方式图标左下角叠加系统的小箭头角标，与资源管理器一致。
	/// </summary>
	public bool ShowShortcutArrows { get; set; } = true;

	public OverlayMode OverlayMode { get; set; } = OverlayMode.FollowSystem;

	/// <summary>
	/// 自定义顺序时「系统角标」里的共享角标（跟随系统时用系统的结果，不看这一项）。
	/// </summary>
	public bool ShowShareOverlay { get; set; } = true;

	/// <summary>
	/// 自定义顺序时「系统角标」里共享、快捷方式箭头以外的系统角标（如脱机文件；跟随系统时用系统的结果，不看这一项）。
	/// </summary>
	public bool ShowOtherSystemOverlays { get; set; } = true;

	/// <summary>
	/// 自定义顺序时的角标列表（「系统角标」和处理程序），顺序即优先级（越靠前越优先）。为空表示还没切到过自定义顺序，切过去时按系统的优先级生成。
	/// </summary>
	public List<OverlayHandlerSetting> CustomOverlayHandlers { get; set; } = [];

	/// <summary>
	/// 分区的图标视图里显示图标名称；关掉后只显示图标、格子变窄，鼠标停在图标上仍能看到名称。各分区可以单独设置（FenceSettings.ShowIconNames）。
	/// </summary>
	public bool ShowIconNames { get; set; } = true;

	/// <summary>
	/// 硬件加速：用显卡绘制界面。关掉后改用 CPU 绘制，不占显卡、少占内存，也不会在游戏占满显卡时跟着卡。
	/// </summary>
	public bool HardwareAcceleration { get; set; } = true;

	/// <summary>
	/// 图标飞入动画：开机启动、一键整理和自动整理时图标从桌面飞进分区，删除分区时飞回桌面。关掉后图标直接出现在新位置。
	/// </summary>
	public bool FlightAnimation { get; set; } = true;

	public string DefaultColor { get; set; } = "#1E1E1E";

	public double DefaultOpacity { get; set; } = 0.25;

	/// <summary>
	/// 图标和文字跟着分区背景的不透明度一起变（分区单独设置的不透明度也算），整体统一；默认关，不透明度只管背景。
	/// 至少留 10%，调到 0% 时也看得出分区在哪里。
	/// </summary>
	public bool ContentFollowsOpacity { get; set; }

	public double CornerRadius { get; set; } = 8;

	public IconSizeMode DefaultIconSize { get; set; } = IconSizeMode.Medium;

	public BackgroundEffect DefaultBackground { get; set; } = BackgroundEffect.Blur;

	/// <summary>
	/// 1.2.0 及以前的「毛玻璃背景」开关：只读不写，关着的改成半透明。
	/// </summary>
	[JsonPropertyName("DefaultBlur")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? LegacyDefaultBlur
	{
		get => null;
		set
		{
			if (value == false)
			{
				DefaultBackground = BackgroundEffect.Translucent;
			}
		}
	}

	/// <summary>
	/// 自己画的毛玻璃的模糊程度：屏幕上的模糊半径约为它的 8 倍（物理像素），默认 6 约 50 像素。系统亚克力的模糊程度是固定的。
	/// </summary>
	public double BlurRadius { get; set; } = 6;

	/// <summary>
	/// 分区默认显示边框；默认不显示。
	/// </summary>
	public bool DefaultBorder { get; set; }

	/// <summary>
	/// 分区文字的字体（字体族名称）；为空时用系统界面字体。
	/// </summary>
	public string? FenceFontFamily { get; set; }

	/// <summary>
	/// 分区里图标名称的字号（DIP）；分区标题、标签比它大 1。
	/// </summary>
	public double FenceFontSize { get; set; } = 12;

	/// <summary>
	/// 分区和桌面图标的字号跟随系统「设置 → 辅助功能 → 文本大小」：设置里的字号再乘上系统的放大比例，系统改了立即生效。
	/// 资源管理器桌面的图标文字也跟随它。
	/// </summary>
	public bool FollowTextScale { get; set; } = true;

	/// <summary>
	/// 桌面上散放图标名称的字体（字体族名称）；为空时用系统界面字体。
	/// </summary>
	public string? DesktopFontFamily { get; set; }

	/// <summary>
	/// 桌面上散放图标名称的字号（DIP）。
	/// </summary>
	public double DesktopFontSize { get; set; } = 12;

	/// <summary>
	/// 高亮的图标：完整路径 → 颜色（#RRGGBB），分区和桌面上的图标都按它铺一层彩色底块。路径不区分大小写。
	/// </summary>
	public Dictionary<string, string> Highlights
	{
		get;
		set => field = new(value, StringComparer.OrdinalIgnoreCase);
	} = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// 上次运行的程序版本；升级后（不论自动更新还是手动安装）第一次启动时据此提示已更新。
	/// </summary>
	public string? LastRunVersion { get; set; }

	/// <summary>
	/// 已提示过「以管理员身份运行时右键菜单会缺项」；只提示一次，之后仍以管理员身份运行也不再提示。
	/// </summary>
	public bool ElevatedNoticeShown { get; set; }

	/// <summary>
	/// 上次提示「.NET 运行时版本过旧」的日期；同一天最多提示一次，运行时升级后不再提示。
	/// </summary>
	public DateTime? RuntimeNoticeDate { get; set; }

	/// <summary>
	/// 各分区现在的位置与尺寸所属的显示器组合（见 FenceManager.CurrentDisplayKey）；为空时是旧版本配置，按当前组合看待。
	/// </summary>
	public string? DisplayKey { get; set; }

	public List<FenceSettings> Fences { get; set; } = [];

	/// <summary>
	/// 合并成标签页的分区组；不在任何组里的分区单独显示。
	/// </summary>
	public List<FenceGroup> Groups { get; set; } = [];

	public List<OrganizeRule> Rules { get; set; } = OrganizeRule.CreateDefaults();
}

/// <summary>
/// 合并成标签页的一组分区（至少两个），外框只管显示：
/// 各成员的图标、映射文件夹、外观、排序和整理规则都还是自己的，拆开后原样恢复；
/// 位置、大小、卷起和锁定由 FenceManager 在组内保持一致，同一时间只显示当前标签那一个分区。
/// </summary>
public sealed class FenceGroup
{
	/// <summary>
	/// 成员分区的 Id，按标签从左到右（竖放标题栏时从上到下）的顺序。
	/// </summary>
	public List<Guid> Members { get; set; } = [];

	/// <summary>
	/// 当前显示的标签。
	/// </summary>
	public Guid Active { get; set; }
}

/// <summary>
/// 分区在某个缩放比例下的位置与尺寸（屏幕物理像素）。
/// </summary>
public sealed record FenceBounds(int X, int Y, int Width, int Height);

/// <summary>
/// 分区在某个显示器组合下的布局：位置与尺寸（屏幕物理像素）、它们对应的 DPI，以及标题栏所在的一侧。
/// </summary>
public sealed record FenceLayout(int X, int Y, int Width, int Height, int Dpi, RollEdge RollEdge);

public sealed class FenceSettings
{
	public Guid Id { get; set; } = Guid.NewGuid();

	public string Title { get; set; } = "新建分区";

	/// <summary>
	/// 映射分区所映射的文件夹；桌面分区为空（旧版本的托管分区在启动时转换）。
	/// </summary>
	public string FolderPath { get; set; } = string.Empty;

	/// <summary>
	/// 映射分区：直接展示任意已有文件夹；否则为桌面分区，展示归入它的桌面图标，文件始终留在桌面。
	/// </summary>
	public bool IsPortal { get; set; }

	/// <summary>
	/// 智能分区的筛选条件：不为空时是智能分区（IsPortal 也为 true，FolderPath 是来源文件夹），只显示来源文件夹里符合条件的项目。
	/// </summary>
	public SmartFilter? Smart { get; set; }

	/// <summary>
	/// 桌面分区的成员：桌面项目的完整解析名（文件为完整路径，此电脑等系统图标为 ::{CLSID}）。
	/// </summary>
	public List<string> Members { get; set; } = [];

	/// <summary>
	/// 位置与尺寸均为屏幕物理像素；Height 为展开状态下的高度。
	/// </summary>
	public int X { get; set; }

	public int Y { get; set; }

	public int Width { get; set; }

	public int Height { get; set; }

	/// <summary>
	/// 上面的位置与尺寸对应的显示器 DPI（缩放比例）；为 0 时是旧版本配置，按当前的 DPI 看待。
	/// </summary>
	public int LayoutDpi { get; set; }

	/// <summary>
	/// 在其他缩放比例下的位置与尺寸，切回那个缩放比例时原样恢复。
	/// </summary>
	public Dictionary<int, FenceBounds> BoundsByDpi { get; set; } = [];

	/// <summary>
	/// 在其他显示器组合下的布局，切回那个组合（如重新接上外接显示器）时原样恢复。
	/// </summary>
	public Dictionary<string, FenceLayout> LayoutByDisplay { get; set; } = [];

	public bool RolledUp { get; set; }

	/// <summary>
	/// 用户指定的卷起方向；为空时自动：贴着屏幕上边或下边时上下收（同时贴着左右边也按上下），只贴左右边时左右收，不贴边时向上。
	/// </summary>
	public RollEdge? RollDirection { get; set; }

	/// <summary>
	/// 标题栏所在、卷起时收向的边：按卷起方向和位置确定，移动分区后随之更新（收起状态下拖到屏幕下边或左右边时也更新）。
	/// </summary>
	public RollEdge RollEdge { get; set; }

	/// <summary>
	/// 卷起后是否连标题栏也藏起来；为空时跟随全局 AppSettings.AutoHide。
	/// </summary>
	public bool? AutoHide { get; set; }

	/// <summary>
	/// 展开时是否显示标题栏；为空时跟随全局 AppSettings.ShowTitleBars。标签组内同步。
	/// </summary>
	public bool? ShowTitleBar { get; set; }

	public bool Locked { get; set; }

	/// <summary>
	/// 上了密码锁：内容藏起来，验证（AppSettings.FenceLockMethod：密码或 Windows Hello）后才显示，卷起或鼠标离开后重新锁上。
	/// </summary>
	public bool PasswordLocked { get; set; }

	/// <summary>
	/// 以下外观项为空时跟随全局默认设置。
	/// </summary>
	public string? Color { get; set; }

	public double? Opacity { get; set; }

	public BackgroundEffect? Background { get; set; }

	/// <summary>
	/// 1.2.0 及以前单独设置的「毛玻璃背景」开关：只读不写，开着的改成毛玻璃、关着的改成半透明。
	/// </summary>
	[JsonPropertyName("Blur")]
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public bool? LegacyBlur
	{
		get => null;
		set
		{
			if (value is bool blur)
			{
				Background = blur ? BackgroundEffect.Blur : BackgroundEffect.Translucent;
			}
		}
	}

	public bool? Border { get; set; }

	public IconSizeMode? IconSize { get; set; }

	/// <summary>
	/// 图标视图里显示图标名称；为空时跟随全局的 AppSettings.ShowIconNames。
	/// </summary>
	public bool? ShowIconNames { get; set; }

	public FenceView View { get; set; } = FenceView.Icons;

	public SortField SortBy { get; set; } = SortField.Name;

	public bool SortDescending { get; set; }

	/// <summary>
	/// 详细信息视图里修改日期、类型、大小三列的宽度（DIP）：在表头拖动分隔线调过的列才有值，为空时按当前字体自动计算。
	/// </summary>
	public double? DetailsDateWidth { get; set; }

	public double? DetailsTypeWidth { get; set; }

	public double? DetailsSizeWidth { get; set; }

	/// <summary>
	/// 自定义排序时的顺序：桌面分区记完整解析名，映射分区记文件名；不在列表中的新项目排在最后。
	/// </summary>
	public List<string> CustomOrder { get; set; } = [];

	/// <summary>
	/// 置顶的图标（右键「在分区里置顶」）：不管按什么排序，都按置顶的先后排在最前面；键和 CustomOrder 一样。自由摆放时不起作用。
	/// </summary>
	public List<string> Pinned { get; set; } = [];

	/// <summary>
	/// 自由摆放（#35，只在图标视图、映射分区的顶层起作用）：图标放在各自的格子里，中间可以留空，见 Views/FreeGridPanel。
	/// 没记格子的图标按 SortBy 的顺序接在最后面；关掉后回到按 SortBy 排列，FreeCells 留着，下次打开时清空重新开始。
	/// </summary>
	public bool FreeLayout { get; set; }

	/// <summary>
	/// 自由摆放时各图标所在的格子；键和 CustomOrder 一样（桌面分区记完整解析名，映射分区记文件名）。
	/// </summary>
	public List<FreeCell> FreeCells { get; set; } = [];

	/// <summary>
	/// 项目改名或换了位置：自定义顺序、置顶和自由摆放的格子跟着换成新的键，图标留在原位置。
	/// </summary>
	public void RenameKey(string oldKey, string newKey)
	{
		int order = CustomOrder.FindIndex(k => string.Equals(k, oldKey, StringComparison.OrdinalIgnoreCase));
		if (order >= 0)
		{
			CustomOrder[order] = newKey;
		}
		int pinned = Pinned.FindIndex(k => string.Equals(k, oldKey, StringComparison.OrdinalIgnoreCase));
		if (pinned >= 0)
		{
			Pinned[pinned] = newKey;
		}
		foreach (var cell in FreeCells.Where(c => string.Equals(c.Key, oldKey, StringComparison.OrdinalIgnoreCase)))
		{
			cell.Key = newKey;
		}
	}
}

/// <summary>
/// 自由摆放时一个图标所在的格子（从 0 开始的列、行）。
/// </summary>
public sealed class FreeCell
{
	public string Key { get; set; } = string.Empty;

	public int Column { get; set; }

	public int Row { get; set; }
}

/// <summary>
/// 智能分区的筛选条件：分区显示来源文件夹（FenceSettings.FolderPath）里符合全部条件的项目，只是显示，文件不移动。
/// 留空的条件不参与；只看来源文件夹这一层，不进子文件夹。设了扩展名或大小条件时不显示文件夹（文件夹没有扩展名和大小）。
/// 双击文件夹在分区里进入后默认显示全部内容，开了 FilterSubfolders 时按同样的条件筛选。
/// </summary>
public sealed class SmartFilter
{
	const double BytesPerMB = 1024 * 1024;

	/// <summary>
	/// 修改时间在最近这么多天以内；为空表示不限。文件夹看它自己的修改时间（直接包含的项目有新建、删除、改名时才变）。
	/// </summary>
	public int? ModifiedWithinDays { get; set; }

	/// <summary>
	/// 双击文件夹进入后，子文件夹里也按这些条件筛选；默认关，进入后显示全部内容。
	/// </summary>
	public bool FilterSubfolders { get; set; }

	/// <summary>
	/// 扩展名，格式同 OrganizeRule.Extensions。
	/// </summary>
	public string Extensions { get; set; } = string.Empty;

	/// <summary>
	/// 名称条件，格式同 OrganizeRule.NamePatterns（带 * ? 的是通配符，不带的是包含）。
	/// </summary>
	public string NamePatterns { get; set; } = string.Empty;

	/// <summary>
	/// 文件大于（MB）；为空表示不限。
	/// </summary>
	public double? MinSizeMB { get; set; }

	/// <summary>
	/// 文件小于（MB）；为空表示不限。
	/// </summary>
	public double? MaxSizeMB { get; set; }

	public bool Matches(FileSystemInfo info, DateTime now)
	{
		if (ModifiedWithinDays is int days && now - info.LastWriteTime > TimeSpan.FromDays(days))
		{
			return false;
		}
		var extensions = OrganizeRule.ParseExtensions(Extensions);
		bool sized = MinSizeMB != null || MaxSizeMB != null;
		if (info is not FileInfo file)
		{
			return extensions.Count == 0 && !sized && NameMatches(info.FullName);
		}
		if (extensions.Count > 0 && !extensions.Contains(file.Extension))
		{
			return false;
		}
		if (MinSizeMB is double min && file.Length <= min * BytesPerMB)
		{
			return false;
		}
		if (MaxSizeMB is double max && file.Length >= max * BytesPerMB)
		{
			return false;
		}
		return NameMatches(file.FullName);
	}

	bool NameMatches(string path)
	{
		var patterns = OrganizeRule.ParsePatterns(NamePatterns);
		return patterns.Count == 0 || patterns.Any(p => OrganizeRule.NameMatches(p, path));
	}

	/// <summary>
	/// 条件的简短说明，显示在分区标题的提示里，如「最近 7 天修改 · 大于 1024 MB」。
	/// </summary>
	public string Describe()
	{
		var parts = new List<string>();
		if (ModifiedWithinDays is int days)
		{
			parts.Add($"最近 {days} 天修改");
		}
		if (OrganizeRule.ParseExtensions(Extensions) is { Count: > 0 } extensions)
		{
			parts.Add(string.Join(" ", extensions));
		}
		if (!string.IsNullOrWhiteSpace(NamePatterns))
		{
			parts.Add($"名称 {NamePatterns.Trim()}");
		}
		if (MinSizeMB is double min)
		{
			parts.Add($"大于 {min} MB");
		}
		if (MaxSizeMB is double max)
		{
			parts.Add($"小于 {max} MB");
		}
		if (FilterSubfolders)
		{
			parts.Add("子文件夹里也筛选");
		}
		return parts.Count > 0 ? string.Join(" · ", parts) : "全部项目";
	}

	public SmartFilter Clone() => (SmartFilter)MemberwiseClone();
}

/// <summary>
/// 整理规则：把匹配的桌面文件归入同名分区。
/// 条件分四类：类型（扩展名、文件夹）、名称、快捷方式目标、快捷方式类别。
/// 同一类里的多个值满足一个即可（或），填了的几类都要满足（且），留空的那一类不参与；
/// 一类条件都没填的规则不匹配任何项目（兜底规则除外）。旧版本只有类型这一类，升级后行为不变。
/// </summary>
public sealed class OrganizeRule
{
	static readonly char[] Separators = [';', ',', ' ', '；', '，'];

	/// <summary>
	/// 名称、快捷方式目标的分隔符：名称和程序名里常有空格、逗号，只按分号和换行分隔。
	/// </summary>
	static readonly char[] PatternSeparators = [';', '；', '\r', '\n'];

	public string Name { get; set; } = string.Empty;

	/// <summary>
	/// 扩展名列表，分号、逗号或空格分隔，例如 ".jpg; .png"。
	/// </summary>
	public string Extensions { get; set; } = string.Empty;

	/// <summary>
	/// 类型条件里的「文件夹」：和扩展名同属一类，文件夹看这一项、文件看扩展名。
	/// </summary>
	public bool MatchFolders { get; set; }

	/// <summary>
	/// 名称条件，分号分隔：带 * 或 ? 的是通配符，和完整文件名或去掉扩展名的名称匹配；
	/// 不带的是包含，文件名里有这段文字就算。不区分大小写。
	/// </summary>
	public string NamePatterns { get; set; } = string.Empty;

	/// <summary>
	/// 快捷方式目标条件，分号分隔，只对快捷方式（.lnk 看目标路径，.url 看网址）起作用：
	/// 不含 \、/、: 的按目标的文件名匹配（如 photoshop.exe、*Code*.exe），不带通配符时要完全相同；
	/// 含有的按完整目标匹配（如 D:\Games\*、steam://*），不带通配符时包含即可。不区分大小写。
	/// </summary>
	public string TargetPatterns { get; set; } = string.Empty;

	/// <summary>
	/// 快捷方式类别条件：快捷方式分类表（数据目录的 shortcut-categories.json）里的类别名，
	/// 目标按该类别的程序列表匹配，规则同 TargetPatterns。
	/// </summary>
	public string ShortcutCategory { get; set; } = string.Empty;

	/// <summary>
	/// 兜底规则：收纳所有未被其他规则命中的项目。
	/// </summary>
	public bool IsFallback { get; set; }

	/// <summary>
	/// 关联的分区，首次整理时自动创建并记录。
	/// </summary>
	public Guid? FenceId { get; set; }

	/// <param name="context">取快捷方式目标和类别的程序列表；只在规则带这两类条件时才用到。</param>
	public bool Matches(string path, bool isDirectory, RuleContext context)
	{
		bool any = false;
		if (MatchFolders || !string.IsNullOrWhiteSpace(Extensions))
		{
			any = true;
			bool typeMatched = isDirectory
					? MatchFolders
					: Path.GetExtension(path) is { Length: > 0 } extension && ParseExtensions(Extensions).Contains(extension);
			if (!typeMatched)
			{
				return false;
			}
		}
		var names = ParsePatterns(NamePatterns);
		if (names.Count > 0)
		{
			any = true;
			if (!names.Any(p => NameMatches(p, path)))
			{
				return false;
			}
		}
		var targets = ParsePatterns(TargetPatterns);
		bool hasCategory = !string.IsNullOrWhiteSpace(ShortcutCategory);
		if (targets.Count > 0 || hasCategory)
		{
			any = true;
			var target = isDirectory ? null : context.ResolveTarget(path);
			if (string.IsNullOrEmpty(target))
			{
				return false;
			}
			if (targets.Count > 0 && !targets.Any(p => TargetMatches(p, target)))
			{
				return false;
			}
			if (hasCategory && !context.CategoryPatterns(ShortcutCategory.Trim()).Any(p => TargetMatches(p, target)))
			{
				return false;
			}
		}
		return any;
	}

	/// <summary>
	/// 按列表顺序取第一条命中的规则，都不命中时返回兜底规则（没有则为 null）。
	/// </summary>
	public static OrganizeRule? Match(IEnumerable<OrganizeRule> rules, string path, bool isDirectory, RuleContext context)
	{
		OrganizeRule? fallback = null;
		foreach (var rule in rules)
		{
			if (rule.IsFallback)
			{
				fallback ??= rule;
			}
			else if (rule.Matches(path, isDirectory, context))
			{
				return rule;
			}
		}
		return fallback;
	}

	static bool HasWildcard(string pattern) => pattern.IndexOfAny(['*', '?']) >= 0;

	/// <summary>
	/// 文件名是否符合一个名称条件，规则见 NamePatterns。
	/// </summary>
	public static bool NameMatches(string pattern, string path)
	{
		var fileName = Path.GetFileName(path);
		if (HasWildcard(pattern))
		{
			return FileSystemName.MatchesSimpleExpression(pattern, fileName)
					|| FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileNameWithoutExtension(fileName));
		}
		return fileName.Contains(pattern, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 快捷方式目标是否符合一个条件，规则见 TargetPatterns。
	/// </summary>
	public static bool TargetMatches(string pattern, string target)
	{
		bool wildcard = HasWildcard(pattern);
		if (pattern.IndexOfAny(['\\', '/', ':']) >= 0)
		{
			return wildcard
					? FileSystemName.MatchesSimpleExpression(pattern, target)
					: target.Contains(pattern, StringComparison.OrdinalIgnoreCase);
		}
		var fileName = Path.GetFileName(target.TrimEnd('\\', '/'));
		return wildcard
				? FileSystemName.MatchesSimpleExpression(pattern, fileName)
				: string.Equals(pattern, fileName, StringComparison.OrdinalIgnoreCase);
	}

	public static HashSet<string> ParseExtensions(string text)
	{
		return text.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
				.Select(e => e.StartsWith('.') ? e : "." + e)
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 名称、快捷方式目标条件：按分号、换行分隔，去掉首尾空白。
	/// </summary>
	public static List<string> ParsePatterns(string text)
	{
		return text.Split(PatternSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
	}

	/// <summary>
	/// 按快捷方式分类表归类的规则，要排在「快捷方式」规则前面；分类表里识别不到的快捷方式仍归入「快捷方式」。
	/// </summary>
	public static List<OrganizeRule> CreateCategoryRules(IEnumerable<string> categories)
	{
		return categories.Select(c => new OrganizeRule { Name = c, ShortcutCategory = c }).ToList();
	}

	public static List<OrganizeRule> CreateDefaults()
	{
		return
		[
			.. CreateCategoryRules(DefaultShortcutCategories.Keys),
			new() { Name = "快捷方式", Extensions = ".lnk; .url; .appref-ms; .website" },
			new() { Name = "文件夹", MatchFolders = true },
			new() { Name = "文档", Extensions = ".doc; .docx; .xls; .xlsx; .xlsm; .ppt; .pptx; .pdf; .txt; .md; .rtf; .wps; .et; .dps; .csv; .odt; .ods; .odp; .ofd; .xmind; .vsdx; .epub" },
			new() { Name = "图片", Extensions = ".jpg; .jpeg; .png; .gif; .bmp; .webp; .svg; .ico; .tif; .tiff; .heic; .heif; .psd; .ai; .raw" },
			new() { Name = "影音", Extensions = ".mp4; .mkv; .avi; .mov; .wmv; .flv; .webm; .m4v; .rmvb; .mp3; .wav; .flac; .aac; .m4a; .ogg; .wma; .ape" },
			new() { Name = "压缩包", Extensions = ".zip; .rar; .7z; .tar; .gz; .tgz; .bz2; .xz; .iso; .cab" },
			new() { Name = "程序", Extensions = ".exe; .msi; .bat; .cmd; .ps1; .vbs; .jar; .appx; .msix" },
			new() { Name = "其他", IsFallback = true },
		];
	}

	/// <summary>
	/// 内置的快捷方式分类表：类别 → 目标程序（规则同 TargetPatterns）。
	/// 第一次用到时写进数据目录的 shortcut-categories.json，之后以那个文件为准。
	/// </summary>
	public static readonly IReadOnlyDictionary<string, string[]> DefaultShortcutCategories = new Dictionary<string, string[]>
	{
		["设计"] =
		[
			"Photoshop.exe", "Illustrator.exe", "InDesign.exe", "AfterFX.exe", "Adobe Premiere Pro.exe", "Lightroom.exe", "Adobe Lightroom Classic.exe",
			"XD.exe", "Animate.exe", "Dreamweaver.exe", "Figma.exe", "blender.exe", "SketchUp.exe", "CorelDRW.exe", "3dsmax.exe", "maya.exe",
			"Cinema 4D.exe", "ZBrush.exe", "krita.exe", "gimp*.exe", "inkscape.exe", "Pixso.exe", "MasterGo.exe", "acad.exe", "Rhino.exe",
			"CapCut.exe", "JianyingPro.exe", "Resolve.exe", "Affinity*.exe",
		],
		["社交"] =
		[
			"WeChat.exe", "Weixin.exe", "WXWork.exe", "QQ.exe", "QQNT.exe", "TIM.exe", "DingTalk.exe", "Feishu.exe", "Lark.exe", "Telegram.exe",
			"Discord.exe", "Slack.exe", "Teams.exe", "ms-teams.exe", "Skype.exe", "WhatsApp.exe", "LINE.exe", "KOOK.exe", "YY.exe", "Zoom.exe",
			"wemeetapp.exe",
		],
		["下载"] =
		[
			"Thunder.exe", "IDMan.exe", "Motrix.exe", "qbittorrent.exe", "BitComet.exe", "uTorrent.exe", "fdm.exe", "BaiduNetdisk.exe",
			"aDrive.exe", "115*.exe", "NDM.exe", "FlashGet*.exe",
		],
		["多媒体"] =
		[
			"PotPlayerMini64.exe", "PotPlayerMini.exe", "PotPlayer*.exe", "vlc.exe", "mpc-hc64.exe", "mpc-be64.exe", "cloudmusic.exe", "QQMusic.exe",
			"KuGou.exe", "KwMusic.exe", "Spotify.exe", "foobar2000.exe", "AIMP.exe", "哔哩哔哩.exe", "QyClient.exe", "QQLive.exe", "YoukuDesktop.exe",
			"obs64.exe", "Kodi.exe", "mpv.exe", "Honeyview.exe", "ImageGlass.exe", "Huya.exe", "DouyuLive*.exe", "FormatFactory.exe",
		],
		["开发"] =
		[
			"Code.exe", "Code - Insiders.exe", "Cursor.exe", "Windsurf.exe", "devenv.exe", "idea64.exe", "pycharm64.exe", "webstorm64.exe", "clion64.exe",
			"goland64.exe", "rider64.exe", "datagrip64.exe", "phpstorm64.exe", "studio64.exe", "sublime_text.exe", "notepad++.exe", "HBuilderX.exe",
			"wechatdevtools.exe", "git-bash.exe", "WindowsTerminal.exe", "wt.exe", "Postman.exe", "navicat.exe", "dbeaver.exe", "Docker Desktop.exe",
			"Xshell.exe", "MobaXterm*.exe", "Termius.exe", "putty.exe", "WinSCP.exe", "GitHubDesktop.exe", "Fork.exe", "SourceTree.exe", "Apifox.exe",
		],
		["游戏"] =
		[
			"steam.exe", "steam://*", "EpicGamesLauncher.exe", "com.epicgames.launcher://*", "WeGame.exe", "Battle.net.exe", "Battle.net Launcher.exe",
			"EADesktop.exe", "Origin.exe", "UbisoftConnect.exe", "upc.exe", "GalaxyClient.exe", "MinecraftLauncher.exe", "HYP.exe", "YuanShen.exe",
			"GenshinImpact.exe", "StarRail.exe", "LeagueClient.exe", "NetEase*Launcher*.exe", "XboxPcApp.exe", "PlayniteDesktopApp.exe",
		],
	};
}

/// <summary>
/// 规则匹配时要从外部取的信息。
/// </summary>
/// <param name="ResolveTarget">快捷方式的目标（.lnk 为目标路径，.url 为网址），不是快捷方式或取不到时为 null。</param>
/// <param name="CategoryPatterns">快捷方式分类表里某个类别的程序列表，没有这个类别时为空。</param>
public sealed record RuleContext(Func<string, string?> ResolveTarget, Func<string, IReadOnlyList<string>> CategoryPatterns);

// <summary>
/// 自定义顺序里的一个角标处理程序。
/// </summary>
public sealed class OverlayHandlerSetting
{
	/// <summary>
	/// 处理程序为 ShellIconOverlayIdentifiers 子键默认值里的 CLSID，「系统角标」为 system。
	/// </summary>
	public string Id { get; set; } = "";

	/// <summary>
	/// 是否启用；「系统角标」不看这一项，由 ShowShortcutArrows、ShowShareOverlay、ShowOtherSystemOverlays 三项决定。
	/// </summary>
	public bool Enabled { get; set; }
}
