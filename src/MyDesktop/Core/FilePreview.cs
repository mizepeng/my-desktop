using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using MyDesktop.Models;
using MyDesktop.Views;

namespace MyDesktop.Core;

internal sealed record DetectedPreviewTool(PreviewProvider Provider, string Name, bool Installed, bool Running, string? ExePath, string StatusText);

/// <summary>
/// 空格键预览文件（#32）：自动检测本机常见的第三方文件预览工具（QuickLook、PowerToys Peek、Seer），
/// 同时只激活一个；按空格时直接把选中文件的路径传给它，不依赖资源管理器的桌面选区，桌面分区和映射分区都有效。
/// </summary>
internal static class FilePreview
{
	static readonly UTF8Encoding Utf8NoBom = new(false);
	static readonly object DetectGate = new();
	static volatile InstallPaths? _installed;
	// 只有键盘钩子线程会访问；慢磁盘上的一次检测尚未完成时，连续空格共用它。
	static (PreviewProvider Provider, string? CustomPath, Task<bool> Check)? _pendingHookCheck;

	sealed record InstallPaths(string? QuickLook, string? Peek, string? Seer);

	static InstallPaths RefreshInstallPaths()
	{
		lock (DetectGate)
		{
			return _installed = new(FindQuickLook(), FindPowerToysPeek(), FindSeer());
		}
	}

	public static IReadOnlyList<DetectedPreviewTool> DetectAll(bool refresh = false)
	{
		var installed = refresh ? RefreshInstallPaths() : _installed ?? RefreshInstallPaths();
		return DetectAll(installed);
	}

	static DetectedPreviewTool[] DetectAll(InstallPaths? installed)
	{
		var quickLook = DetectQuickLook(installed?.QuickLook);
		var peek = installed?.Peek;
		bool hasPeek = File.Exists(peek);
		return [quickLook, new(PreviewProvider.PowerToysPeek, "PowerToys Peek", hasPeek, false, peek, hasPeek ? "已安装" : "未检测到"), DetectSeer(installed?.Seer)];
	}

	public static DetectedPreviewTool? ResolveAuto(IReadOnlyList<DetectedPreviewTool> detected)
	{
		// 优先正在运行的常驻工具，其次按常见安装顺序挑选已安装的
		return detected.FirstOrDefault(t => t.Provider == PreviewProvider.QuickLook && t.Running)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.Seer && t.Running && t.Installed)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.PowerToysPeek && t.Installed)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.QuickLook && t.Installed)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.Seer && t.Installed);
	}

	static DetectedPreviewTool? Resolve(PreviewProvider provider, IReadOnlyList<DetectedPreviewTool> tools) =>
		provider == PreviewProvider.Auto ? ResolveAuto(tools) : tools.FirstOrDefault(t => t.Provider == provider && t.Installed);

	public static bool CanPreviewFromHook(AppSettings settings)
	{
		var provider = settings.PreviewTool;
		if (provider == PreviewProvider.None)
		{
			return false;
		}
		string? customPath = provider == PreviewProvider.Custom ? settings.CustomPreviewPath?.Trim() : null;
		if (_pendingHookCheck is { } pending && pending.Provider == provider && pending.CustomPath == customPath)
		{
			if (!pending.Check.IsCompleted)
			{
				return false;
			}
			_pendingHookCheck = null;
			if (pending.Check.GetAwaiter().GetResult())
			{
				// 离开钩子后 Preview 还会按当前进程和文件状态重新选取工具。
				return true;
			}
		}
		// 安装位置可能在断开的共享盘上。给同步按键判定限定时间，慢查询留在后台完成。
		var check = Task.Run(() => provider == PreviewProvider.Custom ? File.Exists(customPath) : ResolveForPreview(provider) != null);
		if (check.Wait(35))
		{
			_pendingHookCheck = null;
			return check.Result;
		}
		_pendingHookCheck = (provider, customPath, check);
		return false;
	}

	static DetectedPreviewTool? ResolveForPreview(PreviewProvider provider)
	{
		var cached = _installed;
		if (cached != null && Resolve(provider, DetectAll(cached)) is { } tool)
		{
			return tool;
		}
		return Resolve(provider, DetectAll(refresh: true));
	}

	/// <summary>
	/// 预览选中的项目；没有可预览的真实文件/文件夹、或当前没有可用的预览工具时返回 false（不吞掉按键）。
	/// 实际通信和启动在后台线程执行，不阻塞界面线程。
	/// </summary>
	public static bool Preview(AppSettings settings, IReadOnlyList<FenceItem> items)
	{
		if (settings.PreviewTool == PreviewProvider.None)
		{
			return false;
		}
		var paths = ExtractValidPaths(items);
		if (paths.Count == 0)
		{
			return false;
		}
		var tool = settings.PreviewTool == PreviewProvider.Custom ? null : ResolveForPreview(settings.PreviewTool);
		var target = tool?.Provider ?? (settings.PreviewTool == PreviewProvider.Custom ? PreviewProvider.Custom : PreviewProvider.None);
		switch (target)
		{
			case PreviewProvider.None:
				return false;
			case PreviewProvider.QuickLook:
			{
				var path = paths[0];
				_ = Task.Run(() => InvokeQuickLook(path));
				return true;
			}
			case PreviewProvider.PowerToysPeek:
			{
				if (tool?.ExePath is not string exe || !File.Exists(exe))
				{
					return false;
				}
				PeekPreview.Enqueue(exe, paths);
				return true;
			}
			case PreviewProvider.Seer:
			{
				if (tool?.ExePath is not string exe || !File.Exists(exe))
				{
					return false;
				}
				var args = QuoteArg(paths[0]);
				var workDir = Path.GetDirectoryName(paths[0]) ?? Path.GetDirectoryName(exe)!;
				_ = Task.Run(() => Launch(exe, args, workDir));
				return true;
			}
			case PreviewProvider.Custom:
			{
				var exe = settings.CustomPreviewPath?.Trim();
				if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
				{
					return false;
				}
				var args = BuildCustomArgs(settings.CustomPreviewArgs, paths[0]);
				var workDir = Path.GetDirectoryName(paths[0]) ?? Path.GetDirectoryName(exe)!;
				_ = Task.Run(() => Launch(exe, args, workDir));
				return true;
			}
		}
		return false;
	}

	static List<string> ExtractValidPaths(IReadOnlyList<FenceItem> items)
	{
		var paths = new List<string>(items.Count);
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var item in items)
		{
			var path = item.FullPath;
			if (string.IsNullOrWhiteSpace(path) || path.StartsWith("::", StringComparison.Ordinal))
			{
				continue;
			}
			if ((File.Exists(path) || Directory.Exists(path)) && seen.Add(path))
			{
				paths.Add(path);
			}
		}
		return paths;
	}

	static string? FindQuickLook() => FindExistingFile(
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "QuickLook", "QuickLook.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "QuickLook", "QuickLook.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "QuickLook", "QuickLook.exe"))
			?? FindAppPath("QuickLook.exe")
			?? FindInUninstall("QuickLook", "QuickLook.exe");

	static DetectedPreviewTool DetectQuickLook(string? installedPath)
	{
		var (running, processExe) = FindRunningProcess("QuickLook");
		string? exe = processExe ?? (File.Exists(installedPath) ? installedPath : null);
		bool storeApp = exe?.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) == true;
		bool installed = running || exe != null;
		string status = running
			? (storeApp ? "运行中（商店版可能受沙盒限制）" : "运行中")
			: exe != null ? "已安装（未运行）" : "未检测到";
		return new DetectedPreviewTool(PreviewProvider.QuickLook, "QuickLook", installed, running, exe, status);
	}

	internal static string? FindPowerToysPeek() => FindExistingFile(
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PowerToys", "WinUI3Apps", "PowerToys.Peek.UI.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerToys", "WinUI3Apps", "PowerToys.Peek.UI.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PowerToys", "WinUI3Apps", "PowerToys.Peek.UI.exe"))
			?? FindInUninstall("PowerToys", @"WinUI3Apps\PowerToys.Peek.UI.exe");

	static string? FindSeer() => FindExistingFile(
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Seer", "Seer.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Seer", "Seer.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Seer", "Seer.exe"))
			?? FindAppPath("Seer.exe")
			?? FindInUninstall("Seer", "Seer.exe");

	static DetectedPreviewTool DetectSeer(string? installedPath)
	{
		var (running, processExe) = FindRunningProcess("Seer");
		string? exe = processExe ?? (File.Exists(installedPath) ? installedPath : null);
		bool installed = exe != null;
		string status = running ? "运行中" : exe != null ? "已安装" : "未检测到";
		return new DetectedPreviewTool(PreviewProvider.Seer, "Seer", installed, running, exe, status);
	}

	static (bool Running, string? ExePath) FindRunningProcess(string processName)
	{
		var procs = Process.GetProcessesByName(processName);
		if (procs.Length == 0)
		{
			return (false, null);
		}
		string? exe = null;
		foreach (var proc in procs)
		{
			using (proc)
			{
				if (exe == null)
				{
					try
					{
						var path = proc.MainModule?.FileName;
						if (!string.IsNullOrEmpty(path) && File.Exists(path))
						{
							exe = path;
						}
					}
					catch (Exception)
					{
						// 提权或受保护进程读不到路径时忽略
					}
				}
			}
		}
		return (true, exe);
	}

	static string? FindExistingFile(params string[] candidates)
	{
		foreach (var path in candidates)
		{
			if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
			{
				return path;
			}
		}
		return null;
	}

	static string? FindAppPath(string exeName)
	{
		string subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
		foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
		{
			try
			{
				using var key = root.OpenSubKey(subKey);
				var path = TrimQuotes(key?.GetValue(null) as string);
				if (!string.IsNullOrEmpty(path) && File.Exists(path))
				{
					return path;
				}
			}
			catch (Exception)
			{
			}
		}
		return null;
	}

	static string? FindInUninstall(string namePart, string relativeExe)
	{
		const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
		foreach (var (hive, view) in new[]
		{
			(RegistryHive.CurrentUser, RegistryView.Default),
			(RegistryHive.LocalMachine, RegistryView.Registry64),
			(RegistryHive.LocalMachine, RegistryView.Registry32),
		})
		{
			try
			{
				using var baseKey = RegistryKey.OpenBaseKey(hive, view);
				using var uninstall = baseKey.OpenSubKey(uninstallPath);
				if (uninstall == null)
				{
					continue;
				}
				foreach (var subName in uninstall.GetSubKeyNames())
				{
					using var sub = uninstall.OpenSubKey(subName);
					if (sub?.GetValue("DisplayName") is not string displayName || !displayName.Contains(namePart, StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					var installLoc = TrimQuotes(sub.GetValue("InstallLocation") as string);
					if (!string.IsNullOrEmpty(installLoc))
					{
						var candidate = Path.Combine(installLoc, relativeExe);
						if (File.Exists(candidate))
						{
							return candidate;
						}
					}
					if (sub.GetValue("DisplayIcon") is string icon)
					{
						int comma = icon.LastIndexOf(',');
						var iconPath = TrimQuotes(comma > 0 ? icon[..comma] : icon);
						if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath)
								&& iconPath.EndsWith(Path.GetFileName(relativeExe), StringComparison.OrdinalIgnoreCase))
						{
							return iconPath;
						}
					}
				}
			}
			catch (Exception)
			{
			}
		}
		return null;
	}

	static string? TrimQuotes(string? value) => value?.Trim().Trim('"');

	static void InvokeQuickLook(string filePath)
	{
		if (TrySendQuickLookPipe(filePath))
		{
			return;
		}
		// 管道连接失败时重新检测一次，处理选定工具后进程刚退出或安装路径已改变的情况。
		var tool = DetectAll(refresh: true).First(t => t.Provider == PreviewProvider.QuickLook);
		if (!tool.Running && tool.ExePath is string exePath)
		{
			Launch(exePath, string.Empty, Path.GetDirectoryName(exePath)!);
		}
		if (tool.Installed)
		{
			for (int i = 0; i < 10; i++)
			{
				Thread.Sleep(150);
				if (TrySendQuickLookPipe(filePath))
				{
					return;
				}
			}
		}
		Log.Warn("连接 QuickLook 命名管道失败：QuickLook 可能未启动，或商店版受沙盒限制无法接收外部管道指令");
	}

	static bool TrySendQuickLookPipe(string filePath)
	{
		try
		{
			string? sid = WindowsIdentity.GetCurrent().User?.Value;
			if (string.IsNullOrEmpty(sid))
			{
				return false;
			}
			string pipeName = $"QuickLook.App.Pipe.{sid}";
			using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
			client.Connect(250);
			using var writer = new StreamWriter(client, Utf8NoBom);
			writer.WriteLine($"QuickLook.App.PipeMessages.Toggle|{filePath}");
			writer.Flush();
			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}

	static string BuildCustomArgs(string? template, string filePath)
	{
		var quoted = QuoteArg(filePath);
		if (string.IsNullOrWhiteSpace(template))
		{
			return quoted;
		}
		string result = template;
		bool replaced = false;
		if (result.Contains("\"{path}\"", StringComparison.OrdinalIgnoreCase))
		{
			result = result.Replace("\"{path}\"", quoted, StringComparison.OrdinalIgnoreCase);
			replaced = true;
		}
		if (result.Contains("{path}", StringComparison.OrdinalIgnoreCase))
		{
			result = result.Replace("{path}", quoted, StringComparison.OrdinalIgnoreCase);
			replaced = true;
		}
		return replaced ? result : $"{result} {quoted}";
	}

	internal static string QuoteArg(string arg)
	{
		var sb = new StringBuilder(arg.Length + 4);
		sb.Append('"');
		int backslashes = 0;
		foreach (char c in arg)
		{
			if (c == '\\')
			{
				backslashes++;
			}
			else if (c == '"')
			{
				sb.Append('\\', backslashes * 2 + 1);
				sb.Append('"');
				backslashes = 0;
			}
			else
			{
				if (backslashes > 0)
				{
					sb.Append('\\', backslashes);
					backslashes = 0;
				}
				sb.Append(c);
			}
		}
		if (backslashes > 0)
		{
			sb.Append('\\', backslashes * 2);
		}
		sb.Append('"');
		return sb.ToString();
	}

	static void Launch(string exePath, string arguments, string workingDir)
	{
		try
		{
			ExplorerShell.Open(exePath, string.IsNullOrEmpty(arguments) ? null : arguments, workingDir);
		}
		catch (Exception)
		{
			try
			{
				Process.Start(new ProcessStartInfo(exePath, arguments)
				{
					UseShellExecute = true,
					WorkingDirectory = workingDir,
				})?.Dispose();
			}
			catch (Exception ex)
			{
				Log.Warn($"启动预览工具失败：{exePath}", ex);
			}
		}
	}
}
