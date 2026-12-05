using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static MyDesktop.Native.NativeMethods;

namespace MyDesktop.Core;

/// <summary>
/// 本会话此刻的状态（WTSQuerySessionInformation 的 WTSSessionInfoEx）。查询失败时 Error 写明原因，State、Flags 无意义。
/// </summary>
internal readonly record struct SessionState(int State, int Flags, string? Error)
{
	/// <summary>
	/// 会话活动（WTSActive）并且已解锁：只有这时用户看得到桌面，启动动画才有意义。
	/// 锁屏、断开、锁定状态未知（WTS_SESSIONSTATE_UNKNOWN）、查询失败都不算。
	/// </summary>
	public bool IsActiveAndUnlocked => Error == null && State == WTSActive && Flags == WTS_SESSIONSTATE_UNLOCK;

	/// <summary>
	/// 确认处于锁屏（会话活动、锁定状态为已锁定）；ARSO 自动登录后立即锁屏就是这种。
	/// </summary>
	public bool IsLocked => Error == null && State == WTSActive && Flags == WTS_SESSIONSTATE_LOCK;

	public static SessionState Query()
	{
		if (!WTSQuerySessionInformation(IntPtr.Zero, WTS_CURRENT_SESSION, WTSSessionInfoEx, out var buffer, out int bytes))
		{
			return new SessionState(0, 0, $"查询会话状态失败（错误码 {Marshal.GetLastWin32Error()}）");
		}
		try
		{
			// WTSINFOEX：Level（4 字节）之后是按 8 字节对齐的 WTSINFOEX_LEVEL1，依次是 SessionId、SessionState、SessionFlags
			if (bytes < 20 || Marshal.ReadInt32(buffer) != 1)
			{
				return new SessionState(0, 0, $"会话信息的格式不对（{bytes} 字节，Level {Marshal.ReadInt32(buffer)}）");
			}
			return new SessionState(Marshal.ReadInt32(buffer, 12), Marshal.ReadInt32(buffer, 16), null);
		}
		finally
		{
			WTSFreeMemory(buffer);
		}
	}

	public override string ToString()
	{
		if (Error != null)
		{
			return Error;
		}
		// WTS_CONNECTSTATE_CLASS：0 活动、1 已连接、2 正在连接、3 影子、4 断开、5 空闲、6 监听、7 重置、8 关闭、9 初始化
		var state = State switch
		{
			WTSActive => "活动",
			4 => "断开",
			_ => $"状态 {State}",
		};
		var flags = Flags switch
		{
			WTS_SESSIONSTATE_LOCK => "已锁定",
			WTS_SESSIONSTATE_UNLOCK => "已解锁",
			_ => $"锁定状态未知（{Flags}）",
		};
		return $"{state}、{flags}";
	}
}

/// <summary>
/// 启动分段日志：开机慢时按同一次开机把系统事件（Winlogon/Operational 812、TaskScheduler/Operational）和 app.log 对齐，看时间花在哪一段。
/// 记录是否开机自启、距开机多久、启动时的会话状态、是否在作业对象里、等资源管理器桌面视图多久、接管用时；
/// 启动时确认处于锁屏的，另记随后第一次解锁到接管完成的时差（启动时已解锁的不监听，免得把几小时后的解锁误算进来）。
/// </summary>
internal static class StartupTimeline
{
	static readonly Stopwatch Clock = Stopwatch.StartNew();
	static readonly object Gate = new();
	static TimeSpan? _readyAt;
	static TimeSpan? _unlockAt;

	public static void Begin(bool autostart, SessionState session)
	{
		Log.Info($"启动分段：{(autostart ? "开机自启（--autostart）" : "不是开机自启")}，距开机 {Environment.TickCount64 / 1000.0:0.0} 秒，"
				+ $"会话{session}，{DescribeJob()}");
		if (session.IsLocked)
		{
			Log.Info("启动分段：启动时处于锁屏，记下随后第一次解锁的时刻");
			SystemEvents.SessionSwitch += OnSessionSwitch;
		}
	}

	public static void DesktopViewReady()
	{
		Log.Info($"启动分段：资源管理器的桌面视图就绪，距进程启动 {Clock.Elapsed.TotalSeconds:0.00} 秒");
	}

	/// <summary>
	/// 第一次接管完成（藏起资源管理器的图标列表、改由本程序显示）。
	/// </summary>
	public static void TakenOver()
	{
		TimeSpan? unlock;
		lock (Gate)
		{
			if (_readyAt != null)
			{
				return;
			}
			_readyAt = Clock.Elapsed;
			unlock = _unlockAt;
		}
		Log.Info($"启动分段：接管桌面完成，距进程启动 {_readyAt.Value.TotalSeconds:0.00} 秒");
		if (unlock != null)
		{
			Log.Info($"启动分段：解锁时还在接管，解锁到就绪 {(_readyAt.Value - unlock.Value).TotalSeconds:0.00} 秒");
		}
	}

	static void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
	{
		if (e.Reason != SessionSwitchReason.SessionUnlock)
		{
			return;
		}
		SystemEvents.SessionSwitch -= OnSessionSwitch;
		bool ready;
		lock (Gate)
		{
			_unlockAt = Clock.Elapsed;
			ready = _readyAt != null;
		}
		Log.Info(ready
				? $"启动分段：解锁（距进程启动 {_unlockAt.Value.TotalSeconds:0.00} 秒），解锁时已就绪，体感等待 0 秒"
				: $"启动分段：解锁（距进程启动 {_unlockAt.Value.TotalSeconds:0.00} 秒），还没接管完，接管完成时记下时差");
	}

	/// <summary>
	/// 主程序在不在作业对象里：计划任务直接启动的进程在任务的作业对象里，打开的程序会继承它的限制（GitHub #9），
	/// 开机跳板经资源管理器启动主程序就是为了避开它。
	/// </summary>
	static string DescribeJob()
	{
		using var process = Process.GetCurrentProcess();
		if (!IsProcessInJob(process.Handle, IntPtr.Zero, out bool inJob))
		{
			return $"查不到是否在作业对象里（错误码 {Marshal.GetLastWin32Error()}）";
		}
		if (!inJob)
		{
			return "不在作业对象里（IsProcessInJob 为假）";
		}
		// 有的电脑上资源管理器启动的未签名程序也会进作业（2026-12 在作者电脑上实测，原因未查清），只看真假分不出是不是计划任务的作业，
		// 另记限制标志（JOB_OBJECT_LIMIT_*：0x2000 关作业时结束进程，0x800、0x1000 允许脱离）和作业里的进程数
		var limits = new byte[144];
		var accounting = new byte[48];
		if (!QueryInformationJobObject(IntPtr.Zero, JobObjectExtendedLimitInformation, limits, limits.Length, out _)
				|| !QueryInformationJobObject(IntPtr.Zero, JobObjectBasicAccountingInformation, accounting, accounting.Length, out _))
		{
			return $"在作业对象里（IsProcessInJob 为真），查不到作业的限制（错误码 {Marshal.GetLastWin32Error()}）";
		}
		uint flags = BitConverter.ToUInt32(limits, 16);
		uint active = BitConverter.ToUInt32(accounting, 40);
		uint total = BitConverter.ToUInt32(accounting, 36);
		return $"在作业对象里（IsProcessInJob 为真，限制标志 0x{flags:X}，作业里现有 {active} 个进程、累计 {total} 个）";
	}
}
