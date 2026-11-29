using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using MyDesktop.Models;
using MyDesktop.Native;
using MyDesktop.Views;
using static MyDesktop.Native.NativeMethods;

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
	static readonly object PeekGate = new();
	static IReadOnlyList<DetectedPreviewTool>? _cached;
	static string? _lastPeekKey;

	public static IReadOnlyList<DetectedPreviewTool> DetectAll(bool refresh = false)
	{
		lock (DetectGate)
		{
			if (!refresh && _cached != null)
			{
				return _cached;
			}
		}
		var result = new DetectedPreviewTool[]
		{
			DetectQuickLook(),
			DetectPowerToysPeek(),
			DetectSeer(),
		};
		lock (DetectGate)
		{
			_cached = result;
		}
		return result;
	}

	public static DetectedPreviewTool? ResolveAuto(IReadOnlyList<DetectedPreviewTool> detected)
	{
		// 优先正在运行的常驻工具，其次按常见安装顺序挑选已安装的
		return detected.FirstOrDefault(t => t.Provider == PreviewProvider.QuickLook && t.Running)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.Seer && t.Running)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.PowerToysPeek && t.Installed)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.QuickLook && t.Installed)
				?? detected.FirstOrDefault(t => t.Provider == PreviewProvider.Seer && t.Installed);
	}

	public static bool IsEnabled(AppSettings settings)
	{
		var detected = DetectAll();
		return settings.PreviewTool switch
		{
			PreviewProvider.None => false,
			PreviewProvider.Auto => ResolveAuto(detected) != null,
			PreviewProvider.QuickLook => detected.FirstOrDefault(t => t.Provider == PreviewProvider.QuickLook)?.Installed == true,
			PreviewProvider.PowerToysPeek => detected.FirstOrDefault(t => t.Provider == PreviewProvider.PowerToysPeek)?.Installed == true,
			PreviewProvider.Seer => detected.FirstOrDefault(t => t.Provider == PreviewProvider.Seer)?.Installed == true,
			PreviewProvider.Custom => !string.IsNullOrWhiteSpace(settings.CustomPreviewPath) && File.Exists(settings.CustomPreviewPath),
		};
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
		var detected = DetectAll();
		var target = settings.PreviewTool switch
		{
			PreviewProvider.None => PreviewProvider.None,
			PreviewProvider.Auto => ResolveAuto(detected)?.Provider ?? PreviewProvider.None,
			PreviewProvider.QuickLook => PreviewProvider.QuickLook,
			PreviewProvider.PowerToysPeek => PreviewProvider.PowerToysPeek,
			PreviewProvider.Seer => PreviewProvider.Seer,
			PreviewProvider.Custom => PreviewProvider.Custom,
		};
		switch (target)
		{
			case PreviewProvider.None:
				return false;
			case PreviewProvider.QuickLook:
			{
				var tool = detected.FirstOrDefault(t => t.Provider == PreviewProvider.QuickLook);
				if (tool?.Installed != true)
				{
					return false;
				}
				var path = paths[0];
				_ = Task.Run(() => InvokeQuickLook(path, tool.ExePath, tool.Running));
				return true;
			}
			case PreviewProvider.PowerToysPeek:
			{
				var tool = detected.FirstOrDefault(t => t.Provider == PreviewProvider.PowerToysPeek);
				if (tool?.ExePath is not string exe || !File.Exists(exe))
				{
					return false;
				}
				_ = Task.Run(() => InvokePowerToysPeek(exe, paths));
				return true;
			}
			case PreviewProvider.Seer:
			{
				var tool = detected.FirstOrDefault(t => t.Provider == PreviewProvider.Seer);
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

	static DetectedPreviewTool DetectQuickLook()
	{
		var (running, processExe) = FindRunningProcess("QuickLook");
		string? exe = processExe ?? FindExistingFile(
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "QuickLook", "QuickLook.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "QuickLook", "QuickLook.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "QuickLook", "QuickLook.exe"))
			?? FindAppPath("QuickLook.exe")
			?? FindInUninstall("QuickLook", "QuickLook.exe");
		bool storeApp = exe?.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) == true;
		bool installed = running || exe != null;
		string status = running
			? (storeApp ? "运行中（商店版可能受沙盒限制）" : "运行中")
			: exe != null ? "已安装（未运行）" : "未检测到";
		return new DetectedPreviewTool(PreviewProvider.QuickLook, "QuickLook", installed, running, exe, status);
	}

	static DetectedPreviewTool DetectPowerToysPeek()
	{
		string? exe = FindExistingFile(
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PowerToys", "WinUI3Apps", "PowerToys.Peek.UI.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerToys", "WinUI3Apps", "PowerToys.Peek.UI.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PowerToys", "WinUI3Apps", "PowerToys.Peek.UI.exe"))
			?? FindInUninstall("PowerToys", @"WinUI3Apps\PowerToys.Peek.UI.exe");
		bool installed = exe != null;
		return new DetectedPreviewTool(PreviewProvider.PowerToysPeek, "PowerToys Peek", installed, false, exe, installed ? "已安装" : "未检测到");
	}

	static DetectedPreviewTool DetectSeer()
	{
		var (running, processExe) = FindRunningProcess("Seer");
		string? exe = processExe ?? FindExistingFile(
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Seer", "Seer.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Seer", "Seer.exe"),
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Seer", "Seer.exe"))
			?? FindAppPath("Seer.exe")
			?? FindInUninstall("Seer", "Seer.exe");
		bool installed = running || exe != null;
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

	static void InvokePowerToysPeek(string exePath, IReadOnlyList<string> paths)
	{
		string key = string.Join("\0", paths);
		lock (PeekGate)
		{
			int closed = CloseVisiblePeekWindows();
			// 上次打开的同一组文件还在显示着：再按一次空格就把它关掉，不再重复拉起
			if (closed > 0 && string.Equals(_lastPeekKey, key, StringComparison.OrdinalIgnoreCase))
			{
				_lastPeekKey = null;
				return;
			}
			_lastPeekKey = key;
		}
		var args = string.Join(" ", paths.Select(QuoteArg));
		var workDir = Path.GetDirectoryName(paths[0]) ?? Path.GetDirectoryName(exePath)!;
		Launch(exePath, args, workDir);
	}

	/// <summary>
	/// 向当前所有可见的 PowerToys Peek 预览窗口发送 WM_CLOSE（只关预览窗，不杀后台常驻进程），返回关掉的数量。
	/// </summary>
	static int CloseVisiblePeekWindows()
	{
		var pids = new HashSet<uint>();
		foreach (var proc in Process.GetProcessesByName("PowerToys.Peek.UI"))
		{
			using (proc)
			{
				pids.Add((uint)proc.Id);
			}
		}
		if (pids.Count == 0)
		{
			return 0;
		}
		int closed = 0;
		EnumWindows((hwnd, _) =>
		{
			if (!IsWindowVisible(hwnd))
			{
				return true;
			}
			GetWindowThreadProcessId(hwnd, out uint pid);
			if (!pids.Contains(pid))
			{
				return true;
			}
			var rect = NativeMethods.GetWindowRect(hwnd);
			if (rect.Width > 50 && rect.Height > 50)
			{
				PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
				closed++;
			}
			return true;
		}, IntPtr.Zero);
		return closed;
	}

	static void InvokeQuickLook(string filePath, string? exePath, bool wasRunning)
	{
		if (TrySendQuickLookPipe(filePath))
		{
			return;
		}
		if (!wasRunning && !string.IsNullOrEmpty(exePath) && File.Exists(exePath))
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

	static string QuoteArg(string arg)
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
