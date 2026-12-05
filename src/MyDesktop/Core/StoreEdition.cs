using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using MyDesktop.Views;

namespace MyDesktop.Core;

/// <summary>
/// 商店版（赞助版）：以 MSIX 主包身份运行的 MyDesktop，程序文件和免费版相同，按有没有包身份区分（GetCurrentPackageFullName）。
/// 免费版的右键菜单服务进程也有包身份（外部位置稀疏包 MyDesktop.DesktopMenu），按包名排除。
/// 商店版由商店负责更新，不查 GitHub；右键菜单由主包清单提供，不注册扩展包；开机自启见 AutoStart。
/// 和免费版共用 %APPDATA%\MyDesktop（清单关掉了写入虚拟化），两个版本不能同时装：右键菜单的 COM 类相同，开机也会各启动一次。
/// </summary>
internal static class StoreEdition
{
	const int ErrorSuccess = 0;
	const int ErrorInsufficientBuffer = 122;
	const int AppModelErrorNoPackage = 15700;

	/// <summary>
	/// 免费版安装程序（Inno Setup，AppId {26C2B19F-…}）写的卸载项：安装程序要求管理员权限，只写在 HKLM 的 64 位视图里。
	/// </summary>
	const string FreeUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{26C2B19F-E49A-4CA1-B523-E8932B5A74F6}_is1";

	/// <summary>
	/// 包的完整名（名称_版本_架构_资源_发布者）；没有包身份时为 null。
	/// </summary>
	public static string? PackageFullName { get; } = ReadPackageName(GetCurrentPackageFullName);

	public static bool IsStore { get; } = PackageFullName != null
			&& !PackageFullName.StartsWith(DesktopMenuPackage.PackageName + "_", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// 清单里的应用别名（uap3:AppExecutionAlias）。安装目录带版本号，商店更新后就换了，从包外启动（计划任务、交给资源管理器启动）都走别名。
	/// </summary>
	public static string AliasPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "MyDesktop.exe");

	/// <summary>
	/// 包的本地数据目录（%LOCALAPPDATA%\Packages\包系列名\LocalState），卸载商店版时系统一并删除。只放商店版自己的状态，配置仍在 AppPaths.DataDir。
	/// </summary>
	public static string LocalStateDir
	{
		get
		{
			var family = ReadPackageName(GetCurrentPackageFamilyName) ?? throw new InvalidOperationException("不是以包身份运行，没有包的本地数据目录");
			return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", family, "LocalState");
		}
	}

	/// <summary>
	/// 商店版启动时（占单实例互斥体之前）检查免费版是否还装着，还装着就提示卸载。
	/// 返回 false 表示本次不再启动：用户去卸载（免费版的卸载程序会先让所有 MyDesktop 实例退出）或选择退出。
	/// </summary>
	public static bool EnsureFreeEditionRemoved()
	{
		string uninstaller;
		using (var key = Registry.LocalMachine.OpenSubKey(FreeUninstallKey))
		{
			if (key == null)
			{
				return true;
			}
			uninstaller = key.GetValue("UninstallString") as string ?? throw new InvalidDataException("免费版的卸载项里没有 UninstallString");
			Log.Info($"商店版：检测到免费版 {key.GetValue("DisplayVersion")} 还装着（{key.GetValue("InstallLocation")}），提示卸载");
		}
		// 卸载程序会删掉免费版的计划任务，先记下它开没开开机自启，换过来后照此设置
		AutoStart.RememberFreeEdition();
		int choice = MessageDialog.Show("MyDesktop 赞助版",
				"电脑上还装着免费版 MyDesktop。两个版本不能同时使用（桌面右键菜单、开机启动会冲突），请先卸载免费版。\n\n"
				+ "分区和设置两个版本共用：卸载最后问是否删除分区设置时选「保留」，换成赞助版后原样保留。\n\n"
				+ "卸载完成后，从开始菜单重新打开 MyDesktop。",
				"卸载免费版", "退出");
		if (choice != 0)
		{
			Log.Info("商店版：用户选择退出，没有卸载免费版");
			return false;
		}
		var (path, arguments) = SplitCommand(uninstaller);
		try
		{
			// 卸载程序要管理员权限；交给资源管理器启动，不带上本程序的包身份
			ExplorerShell.Open(path, arguments, Path.GetDirectoryName(path)!);
			Log.Info($"商店版：已打开免费版的卸载程序 {uninstaller}");
		}
		catch (Exception ex) when (ex is InvalidOperationException or COMException)
		{
			Log.Error("商店版：打开免费版的卸载程序失败", ex);
			MessageDialog.Show("MyDesktop 赞助版", $"没能打开免费版的卸载程序：{ex.Message}\n\n请到「设置 → 应用 → 已安装的应用」里卸载「MyDesktop 桌面分区」。", "确定");
		}
		return false;
	}

	/// <summary>
	/// 把卸载项的命令行拆成程序路径和参数；Inno Setup 写的是带引号的路径，后面可能跟参数。
	/// </summary>
	static (string Path, string? Arguments) SplitCommand(string command)
	{
		var text = command.Trim();
		if (!text.StartsWith('"'))
		{
			return (text, null);
		}
		int end = text.IndexOf('"', 1);
		if (end < 0)
		{
			throw new InvalidDataException($"免费版的卸载命令格式不对：{command}");
		}
		var rest = text[(end + 1)..].Trim();
		return (text[1..end], rest.Length == 0 ? null : rest);
	}

	delegate int PackageNameReader(ref uint length, StringBuilder? buffer);

	/// <summary>
	/// 按「先问长度、再取内容」读包的完整名或包系列名；没有包身份时返回 null，其余错误照实抛出。
	/// </summary>
	static string? ReadPackageName(PackageNameReader reader)
	{
		uint length = 0;
		int result = reader(ref length, null);
		if (result == AppModelErrorNoPackage)
		{
			return null;
		}
		if (result != ErrorInsufficientBuffer)
		{
			throw new Win32Exception(result);
		}
		var buffer = new StringBuilder((int)length);
		result = reader(ref length, buffer);
		if (result != ErrorSuccess)
		{
			throw new Win32Exception(result);
		}
		return buffer.ToString();
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, StringBuilder? packageFullName);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
	static extern int GetCurrentPackageFamilyName(ref uint packageFamilyNameLength, StringBuilder? packageFamilyName);
}
