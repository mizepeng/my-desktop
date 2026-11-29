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
	static long _nextInstallCheck;
	static int _installCheckQueued;
	static volatile HookAvailability? _hook;

	sealed record InstallPaths(string? QuickLook, string? Peek, string? Seer);

	sealed class HookAvailability(PreviewProvider provider, string? customPath)
	{
		public const int RefreshIntervalMs = 2000;
		public PreviewProvider Provider { get; } = provider;
		public string? CustomPath { get; } = customPath;
		public long AvailableUntil;
		// 0=空闲，1=后台刷新中，2=期间收到新请求需再刷一次
		public int RefreshState;
		public int InstallCheckRequested;
		public long NextRefresh;

		public void RecordResult(bool available)
		{
			long next = Environment.TickCount64 + RefreshIntervalMs;
			Volatile.Write(ref AvailableUntil, available ? next : 0);
			Volatile.Write(ref NextRefresh, next);
		}
	}

	static InstallPaths RefreshInstallPaths()
	{
		InstallPaths installed;
		lock (DetectGate)
		{
			installed = _installed = new(FindQuickLook(), FindPowerToysPeek(), FindSeer());
			Volatile.Write(ref _nextInstallCheck, Environment.TickCount64 + 60000);
		}
		QueueHookRefresh(_hook, allowInstallCheck: false);
		return installed;
	}

	public static void ScheduleInstallCheck()
	{
		if (Environment.TickCount64 < Volatile.Read(ref _nextInstallCheck) || Interlocked.CompareExchange(ref _installCheckQueued, 1, 0) != 0)
		{
			return;
		}
		_ = Task.Run(() =>
		{
			try
			{
				RefreshInstallPaths();
			}
			catch (Exception ex)
			{
				Volatile.Write(ref _nextInstallCheck, Environment.TickCount64 + 60000);
				Log.Warn("扫描预览工具安装路径失败", ex);
			}
			finally
			{
				Volatile.Write(ref _installCheckQueued, 0);
			}
		});
	}

	public static IReadOnlyList<DetectedPreviewTool> DetectAll(bool refresh = false) =>
		DetectAll(refresh ? RefreshInstallPaths() : _installed ?? RefreshInstallPaths());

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

	// 仅接管桌面键盘时预检。设置变化、安装扫描完成或切回桌面时异步刷新，平时不轮询。
	public static void ConfigureHook(PreviewProvider provider, string? customPath = null)
	{
		customPath = provider == PreviewProvider.Custom ? customPath?.Trim() : null;
		if (provider == PreviewProvider.None)
		{
			_hook = null;
			return;
		}
		if (_hook is { } current && current.Provider == provider && current.CustomPath == customPath)
		{
			return;
		}
		var monitor = new HookAvailability(provider, customPath);
		_hook = monitor;
		QueueHookRefresh(monitor, allowInstallCheck: false);
	}

	public static void NotifyDesktopFocused()
	{
		if (_hook is { } monitor)
		{
			QueueHookRefresh(monitor, allowInstallCheck: true);
		}
	}

	static void QueueHookRefresh(HookAvailability? monitor, bool allowInstallCheck)
	{
		if (monitor == null)
		{
			return;
		}
		if (allowInstallCheck)
		{
			Volatile.Write(ref monitor.InstallCheckRequested, 1);
		}
		while (true)
		{
			int state = Volatile.Read(ref monitor.RefreshState);
			if (state == 0)
			{
				if (Interlocked.CompareExchange(ref monitor.RefreshState, 1, 0) == 0)
				{
					break;
				}
				continue;
			}
			if (state == 1)
			{
				if (Interlocked.CompareExchange(ref monitor.RefreshState, 2, 1) == 1)
				{
					return;
				}
				continue;
			}
			return;
		}
		_ = Task.Run(() =>
		{
			bool released = false;
			try
			{
				while (true)
				{
					if (!ReferenceEquals(_hook, monitor))
					{
						return;
					}
					bool checkInstall = Interlocked.Exchange(ref monitor.InstallCheckRequested, 0) != 0;
					try
					{
						bool available = IsHookAvailable(monitor.Provider, monitor.CustomPath, _installed);
						monitor.RecordResult(available);
						if (!available && checkInstall && monitor.Provider != PreviewProvider.Custom)
						{
							ScheduleInstallCheck();
						}
					}
					catch (Exception ex)
					{
						monitor.RecordResult(false);
						Log.Warn("检测桌面空格预览工具失败", ex);
					}
					if (Interlocked.CompareExchange(ref monitor.RefreshState, 0, 1) == 1)
					{
						released = true;
						return;
					}
					Interlocked.Exchange(ref monitor.RefreshState, 1);
				}
			}
			finally
			{
				if (!released)
				{
					Volatile.Write(ref monitor.RefreshState, 0);
				}
			}
		});
	}

	static bool IsHookAvailable(PreviewProvider provider, string? customPath, InstallPaths? installed) => provider switch
	{
		PreviewProvider.None => false,
		PreviewProvider.Custom => File.Exists(customPath),
		PreviewProvider.PowerToysPeek => File.Exists(installed?.Peek),
		PreviewProvider.QuickLook => File.Exists(installed?.QuickLook) || DetectQuickLook(null).Running,
		PreviewProvider.Seer => File.Exists(installed?.Seer) || DetectSeer(null).Installed,
		PreviewProvider.Auto => File.Exists(installed?.Peek) || File.Exists(installed?.QuickLook) || File.Exists(installed?.Seer)
				|| DetectQuickLook(null).Running || DetectSeer(null).Installed,
	};

	public static bool CanPreviewFromHook()
	{
		if (_hook is not { } monitor)
		{
			return false;
		}
		long now = Environment.TickCount64;
		bool available = now < Volatile.Read(ref monitor.AvailableUntil);
		long next = Volatile.Read(ref monitor.NextRefresh);
		if (now >= next && Interlocked.CompareExchange(ref monitor.NextRefresh, now + HookAvailability.RefreshIntervalMs, next) == next)
		{
			QueueHookRefresh(monitor, allowInstallCheck: !available);
		}
		return available;
	}

	static void UpdateHookAvailability(PreviewProvider provider, string? customPath, bool available)
	{
		if (_hook is { } monitor && monitor.Provider == provider && monitor.CustomPath == customPath)
		{
			monitor.RecordResult(available);
		}
	}

	static DetectedPreviewTool? ResolveForPreview(PreviewProvider provider)
	{
		var tool = Resolve(provider, DetectAll(_installed));
		if (tool == null)
		{
			ScheduleInstallCheck();
		}
		return tool;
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
				UpdateHookAvailability(settings.PreviewTool, null, false);
				return false;
			case PreviewProvider.QuickLook:
			{
				UpdateHookAvailability(settings.PreviewTool, null, true);
				var path = paths[0];
				_ = Task.Run(() => InvokeQuickLook(path));
				return true;
			}
			case PreviewProvider.PowerToysPeek:
			{
				if (tool?.ExePath is not string exe || !File.Exists(exe))
				{
					UpdateHookAvailability(settings.PreviewTool, null, false);
					return false;
				}
				UpdateHookAvailability(settings.PreviewTool, null, true);
				PeekPreview.Enqueue(exe, paths);
				return true;
			}
			case PreviewProvider.Seer:
			{
				if (tool?.ExePath is not string exe || !File.Exists(exe))
				{
					UpdateHookAvailability(settings.PreviewTool, null, false);
					return false;
				}
				UpdateHookAvailability(settings.PreviewTool, null, true);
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
					UpdateHookAvailability(PreviewProvider.Custom, exe, false);
					return false;
				}
				UpdateHookAvailability(PreviewProvider.Custom, exe, true);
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

	static string? FindPowerToysPeek() => FindExistingFile(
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
