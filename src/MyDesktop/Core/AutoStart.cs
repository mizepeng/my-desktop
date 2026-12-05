using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using MyDesktop.Views;

namespace MyDesktop.Core;

/// <summary>
/// 开机自启：当前用户的登录计划任务，以普通权限只启动轻量的跳板（--autostart-launch）。
/// 跳板等资源管理器的桌面就绪后，经 ExplorerShell 让资源管理器拉起真正的主程序（--autostart），然后退出。
/// 为什么不用 Run 项：资源管理器按顺序逐个拉起 Run 项，开机自动登录（ARSO）后解锁时还要排队 8～34 秒才轮到本程序（2026-12 实测）。
/// 为什么不让计划任务直接启动主程序：任务进程在任务计划程序的作业对象里，主程序打开的程序会继承它的限制（1.0.9，GitHub #9）；
/// 所以跳板超时或失败时也绝不自己运行主程序，只提示用户。
/// 创建计划任务失败时退回 Run 项（主程序 --autostart）并记日志。两者只留一个，免得开机启动两次（单实例互斥体也会挡住第二个）。
/// 程序启动时迁移：Run 项换成计划任务（任务管理器里禁用了的保持原样），1.0.9 直接启动主程序的旧任务换成跳板。
/// </summary>
internal static class AutoStart
{
	public const string Argument = "--autostart";
	public const string LauncherArgument = "--autostart-launch";
	const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
	const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
	const string ValueName = "MyDesktop";

	/// <summary>
	/// 计划任务名的前缀，每个用户一个任务；卸载程序按这个前缀删除全部用户的任务。
	/// </summary>
	const string TaskPrefix = "MyDesktop 开机启动";

	// ITaskFolder.RegisterTask 的 TASK_CREATE_OR_UPDATE 与 TASK_LOGON_INTERACTIVE_TOKEN
	const int CreateOrUpdate = 6;
	const int InteractiveToken = 3;
	const int TaskNotFound = unchecked((int)0x80070002);

	/// <summary>
	/// 跳板最多等资源管理器的桌面这么久；ARSO 自动登录后锁屏期间资源管理器照样启动，正常几秒内就绪。
	/// </summary>
	static readonly TimeSpan LauncherTimeout = TimeSpan.FromMinutes(3);

	static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

	static bool _migrationAttempted;

	static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("取不到当前程序的路径");

	static string TaskName => $"{TaskPrefix}（{Environment.UserName}）";

	/// <summary>
	/// 本用户的计划任务（启动的是当前这个程序的才算）。
	/// </summary>
	sealed record TaskInfo(bool Enabled, string Arguments);

	public static bool IsEnabled()
	{
		Migrate();
		TaskInfo? task;
		try
		{
			task = ReadTask();
		}
		catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
		{
			// 任务计划程序用不了时计划任务也不会运行，只看 Run 项（创建任务失败时退回的就是它）
			Log.Warn("开机自启：读取登录计划任务失败，只按 Run 项判断", ex);
			task = null;
		}
		return task is { Enabled: true } || RunValueExists() && IsRunApproved();
	}

	public static void SetEnabled(bool enabled)
	{
		Migrate();
		if (!enabled)
		{
			// 先删 Run 项：任务计划程序出错时至少 Run 项已经删了，错误照常报给用户
			DeleteRunValue();
			DeleteApprovalValue();
			DeleteTask();
			return;
		}
		var data = DataArguments();
		try
		{
			RegisterTask(LauncherArgument + data, true);
		}
		catch (Exception ex)
		{
			// 任务计划程序不可用、被策略禁止、安全软件拦截等，原因各不相同，一律退回 Run 项：开机照样启动，只是要排队
			Log.Warn("开机自启：创建登录计划任务失败，改用 Run 项", ex);
			WriteRunValue(Argument + data);
			// 用户明确开启时解除 Windows 的禁用
			DeleteApprovalValue();
			return;
		}
		DeleteRunValue();
		DeleteApprovalValue();
		Log.Info("开机自启：已创建登录计划任务（跳板）");
	}

	/// <summary>
	/// 把旧的开机自启方式换成计划任务跳板，每个进程只做一次；失败时保留原来的方式，下次启动再试。
	/// Run 项在任务管理器里被禁用的保持原样（尊重用户的选择，任务管理器里也还能重新启用），在设置里重新打开时才换成计划任务。
	/// </summary>
	public static void Migrate()
	{
		if (_migrationAttempted)
		{
			return;
		}
		_migrationAttempted = true;
		try
		{
			var task = ReadTask();
			if (task != null && !HasArgument(task.Arguments, LauncherArgument))
			{
				// 1.0.9 的计划任务直接启动主程序：换成跳板，保留启用状态和其余参数（自定义数据目录）
				RegisterTask(ReplaceArgument(task.Arguments, Argument, LauncherArgument), task.Enabled);
				Log.Info("开机自启：旧版本直接启动主程序的计划任务已换成跳板");
				task = task with { Arguments = ReplaceArgument(task.Arguments, Argument, LauncherArgument) };
			}
			if (ReadRunArguments() is not string runArguments)
			{
				return;
			}
			if (!IsRunApproved())
			{
				Log.Info("开机自启：Run 项在任务管理器里被禁用，保持原样，不换成计划任务");
				return;
			}
			// 启用着的 Run 项：换成计划任务（已有任务的按 Run 项的参数覆盖、启用），建好后才删 Run 项，免得开机启动两次
			RegisterTask(ReplaceArgument(runArguments, Argument, LauncherArgument), true);
			DeleteRunValue();
			DeleteApprovalValue();
			Log.Info(task == null ? "开机自启：Run 项已换成登录计划任务（跳板）" : "开机自启：同时有 Run 项和计划任务，留下计划任务（跳板）");
		}
		catch (Exception ex)
		{
			Log.Warn("开机自启：换成登录计划任务失败，保留原来的方式，下次启动再试", ex);
		}
	}

	/// <summary>
	/// 跳板（计划任务以 --autostart-launch 启动）：等资源管理器的桌面就绪，交给它启动主程序（参数换成 --autostart，其余照传），然后退出。
	/// 主程序已在运行时什么也不做。等不到时绝不在本进程里运行主程序（会落进计划任务的作业对象，GitHub #9），提示用户，可以重试。
	/// </summary>
	public static void Launch(string[] args, Func<bool> instanceRunning)
	{
		var clock = Stopwatch.StartNew();
		Log.Info($"开机跳板：已由计划任务启动，距开机 {Environment.TickCount64 / 1000.0:0.0} 秒，会话{SessionState.Query()}");
		var arguments = string.Join(" ", args.Select(a => string.Equals(a, LauncherArgument, StringComparison.OrdinalIgnoreCase) ? Argument : QuoteArgument(a)));
		var timeout = LauncherTimeout;
		while (true)
		{
			var error = TryLaunch(arguments, timeout, clock, instanceRunning);
			if (error == null)
			{
				return;
			}
			Log.Error($"开机跳板：等了 {clock.Elapsed.TotalSeconds:0} 秒，没能交给资源管理器启动 MyDesktop", error);
			if (MessageDialog.Show("MyDesktop 开机启动", $"等了 {clock.Elapsed.TotalSeconds:0} 秒，资源管理器的桌面还没就绪，MyDesktop 没有启动。\n\n{error.Message}",
					"重试", "关闭") != 0)
			{
				return;
			}
			timeout = clock.Elapsed + TimeSpan.FromSeconds(30);
		}
	}

	/// <summary>
	/// 在 timeout（从跳板启动算起）之前反复尝试；成功或主程序已在运行时返回 null，超时返回最后一次的错误。
	/// </summary>
	static Exception? TryLaunch(string arguments, TimeSpan timeout, Stopwatch clock, Func<bool> instanceRunning)
	{
		Exception last = new InvalidOperationException("资源管理器的桌面窗口还没出现");
		bool waitingLogged = false;
		while (true)
		{
			if (instanceRunning())
			{
				Log.Info("开机跳板：MyDesktop 已在运行，不再启动");
				return null;
			}
			// 先看桌面窗口出来没有，再去连资源管理器的 COM 对象，免得资源管理器还没启动时去创建它
			if (DesktopHost.FindFolderView() != IntPtr.Zero)
			{
				try
				{
					ExplorerShell.Open(ExePath, arguments, Path.GetDirectoryName(ExePath)!);
					Log.Info($"开机跳板：资源管理器的桌面就绪（距跳板启动 {clock.Elapsed.TotalSeconds:0.00} 秒），已交给它启动 MyDesktop {arguments}");
					return null;
				}
				catch (Exception ex) when (ex is InvalidOperationException or COMException)
				{
					// 桌面窗口有了、ShellWindows 里还没登记桌面（ExplorerShell 抛 InvalidOperationException），或资源管理器还在启动、COM 调用失败：稍后重试
					last = ex;
				}
			}
			if (!waitingLogged)
			{
				waitingLogged = true;
				Log.Info($"开机跳板：资源管理器的桌面还没就绪，等待（{last.Message}）");
			}
			if (clock.Elapsed >= timeout)
			{
				return last;
			}
			Thread.Sleep(250);
		}
	}

	/// <summary>
	/// 按 CommandLineToArgvW 的规则给一个参数加引号：有空白或引号时整个括起来，引号前和末尾的反斜杠成对写。
	/// </summary>
	static string QuoteArgument(string argument)
	{
		if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '"'))
		{
			return argument;
		}
		var text = new StringBuilder("\"");
		int slashes = 0;
		foreach (char c in argument)
		{
			if (c == '\\')
			{
				slashes++;
				continue;
			}
			text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
			slashes = 0;
			text.Append(c);
		}
		text.Append('\\', slashes * 2).Append('"');
		return text.ToString();
	}

	static string DataArguments()
	{
		// 引号前的末尾反斜杠要成对写入，否则盘符根目录会把结束引号变成参数内容。
		var dataDir = Regex.Replace(AppPaths.DataDir, @"\\+$", "$0$0");
		return AppPaths.IsCustomDataDir ? $" --data \"{dataDir}\"" : string.Empty;
	}

	static bool HasArgument(string arguments, string argument) => Regex.IsMatch(arguments, $@"(?<!\S){Regex.Escape(argument)}(?!\S)", RegexOptions.IgnoreCase);

	/// <summary>
	/// 把参数里的 from 换成 to；没有 from 时把 to 加在最前面。
	/// </summary>
	static string ReplaceArgument(string arguments, string from, string to)
	{
		var pattern = $@"(?<!\S){Regex.Escape(from)}(?!\S)";
		return Regex.IsMatch(arguments, pattern, RegexOptions.IgnoreCase)
				? Regex.Replace(arguments, pattern, to, RegexOptions.IgnoreCase)
				: $"{to} {arguments}".TrimEnd();
	}

	static bool RunValueExists() => ReadRunArguments() != null;

	/// <summary>
	/// 启动当前这个程序的 Run 项里程序路径后面的参数；没有这样的 Run 项时返回 null。
	/// </summary>
	static string? ReadRunArguments()
	{
		using var key = Registry.CurrentUser.OpenSubKey(RunKey);
		if (key?.GetValue(ValueName) is not string command || !command.Contains(ExePath, StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		var rest = command.TrimStart();
		int end = rest.StartsWith('"') ? rest.IndexOf('"', 1) + 1 : rest.IndexOf(' ');
		return end <= 0 ? string.Empty : rest[end..].Trim();
	}

	static bool IsRunApproved()
	{
		using var key = Registry.CurrentUser.OpenSubKey(ApprovalKey);
		var value = key?.GetValue(ValueName);
		if (value == null)
		{
			return true;
		}
		if (value is not byte[] { Length: >= 4 } data)
		{
			throw new InvalidDataException("Windows 开机自启状态的格式不正确");
		}
		// StartupApproved 的状态最低位为 1 表示禁用（3、7），为 0 表示启用（2、6）。
		return (BitConverter.ToUInt32(data, 0) & 1) == 0;
	}

	static void WriteRunValue(string arguments)
	{
		var command = $"\"{ExePath}\" {arguments}".TrimEnd();
		if (command.Length > 260)
		{
			throw new InvalidOperationException("开机自启命令超过 Windows Run 项的 260 字符限制，请缩短程序路径或数据目录");
		}
		using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
		key.SetValue(ValueName, command, RegistryValueKind.String);
	}

	static void DeleteRunValue()
	{
		using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
		key?.DeleteValue(ValueName, false);
	}

	static void DeleteApprovalValue()
	{
		using var key = Registry.CurrentUser.OpenSubKey(ApprovalKey, true);
		key?.DeleteValue(ValueName, false);
	}

	/// <summary>
	/// 读本用户的计划任务；没有任务、或任务启动的不是当前这个程序（换过安装位置的旧任务）时返回 null。
	/// </summary>
	static TaskInfo? ReadTask()
	{
		return UseTaskFolder(folder =>
		{
			dynamic task;
			try
			{
				task = folder.GetTask(TaskName);
			}
			catch (Exception ex) when (ex.HResult == TaskNotFound)
			{
				return null;
			}
			try
			{
				var xml = XDocument.Parse((string)task.Xml);
				var action = xml.Root?.Element(TaskNs + "Actions")?.Element(TaskNs + "Exec");
				if (!string.Equals((string?)action?.Element(TaskNs + "Command"), ExePath, StringComparison.OrdinalIgnoreCase))
				{
					return null;
				}
				return new TaskInfo((bool)task.Enabled, (string?)action?.Element(TaskNs + "Arguments") ?? string.Empty);
			}
			finally
			{
				Marshal.ReleaseComObject(task);
			}
		});
	}

	/// <summary>
	/// 登录时启动：普通权限、普通优先级（任务默认是低于正常），不限运行时长、不因使用电池而不启动或被停止，已在运行时不再启动第二个。
	/// </summary>
	static void RegisterTask(string arguments, bool enabled)
	{
		var user = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("取不到当前用户的 SID");
		var xml = $"""
				<?xml version="1.0" encoding="UTF-16"?>
				<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
				  <RegistrationInfo>
				    <Description>登录 Windows 时启动 MyDesktop 桌面分区（等资源管理器的桌面就绪后由它启动主程序）</Description>
				  </RegistrationInfo>
				  <Triggers>
				    <LogonTrigger>
				      <Enabled>true</Enabled>
				      <UserId>{user}</UserId>
				    </LogonTrigger>
				  </Triggers>
				  <Principals>
				    <Principal id="Author">
				      <UserId>{user}</UserId>
				      <LogonType>InteractiveToken</LogonType>
				      <RunLevel>LeastPrivilege</RunLevel>
				    </Principal>
				  </Principals>
				  <Settings>
				    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
				    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
				    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
				    <AllowHardTerminate>false</AllowHardTerminate>
				    <StartWhenAvailable>false</StartWhenAvailable>
				    <IdleSettings>
				      <StopOnIdleEnd>false</StopOnIdleEnd>
				      <RestartOnIdle>false</RestartOnIdle>
				    </IdleSettings>
				    <AllowStartOnDemand>true</AllowStartOnDemand>
				    <Enabled>{(enabled ? "true" : "false")}</Enabled>
				    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
				    <Priority>4</Priority>
				  </Settings>
				  <Actions Context="Author">
				    <Exec>
				      <Command>{SecurityElement.Escape(ExePath)}</Command>
				      <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
				    </Exec>
				  </Actions>
				</Task>
				""";
		UseTaskFolder(folder =>
		{
			Marshal.ReleaseComObject(folder.RegisterTask(TaskName, xml, CreateOrUpdate, null, null, InteractiveToken, null));
			return true;
		});
	}

	static void DeleteTask()
	{
		UseTaskFolder(folder =>
		{
			try
			{
				folder.DeleteTask(TaskName, 0);
			}
			catch (Exception ex) when (ex.HResult == TaskNotFound)
			{
				// 本来就没有
			}
			return true;
		});
	}

	/// <summary>
	/// 通过任务计划程序的 COM 接口操作根文件夹。
	/// </summary>
	static T UseTaskFolder<T>(Func<dynamic, T> action)
	{
		var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("系统中没有任务计划程序");
		dynamic service = Activator.CreateInstance(type) ?? throw new InvalidOperationException("无法连接任务计划程序");
		try
		{
			service.Connect();
			dynamic folder = service.GetFolder(@"\");
			try
			{
				return action(folder);
			}
			finally
			{
				Marshal.ReleaseComObject(folder);
			}
		}
		finally
		{
			Marshal.ReleaseComObject(service);
		}
	}
}
