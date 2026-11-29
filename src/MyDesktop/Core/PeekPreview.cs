using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static MyDesktop.Native.NativeMethods;

namespace MyDesktop.Core;

/// <summary>
/// 合并尚未执行的空格预览请求，只操作本次启动并核实过的 Peek 实例。
/// </summary>
internal static class PeekPreview
{
	public const string LaunchArgument = "--launch-peek";
	static readonly object Gate = new();
	static List<Request> _pending = [];
	static bool _working;
	static bool _hasDeferred;
	static Request? _deferred;
	static bool _wakeRequested;
	static Instance? _active;

	enum CloseResult
	{
		Closed,
		AlreadyGone,
		StillStarting,
	}

	sealed record Request(string Exe, IReadOnlyList<string> Paths);

	sealed record Instance(Request Request, Process Process, SafeProcessHandle? Identity = null) : IDisposable
	{
		readonly CancellationTokenSource _watchCts = new();
		volatile bool _windowSeen;
		public long WindowDeadline { get; } = Environment.TickCount64 + 5000;
		public bool WindowSeen => _windowSeen;

		public void StartWatchingWindow(Action onReady)
		{
			uint pid = (uint)Process.Id;
			var token = _watchCts.Token;
			_ = Task.Run(async () =>
			{
				try
				{
					while (!token.IsCancellationRequested)
					{
						if (Process.HasExited)
						{
							onReady();
							return;
						}
						if (FindPreviewWindow(pid) != IntPtr.Zero)
						{
							_windowSeen = true;
							onReady();
							return;
						}
						// 冷启动超时后降低检查频率，保留唤醒待处理请求的机会，直到出窗、退出或取消跟踪。
						await Task.Delay(Environment.TickCount64 < WindowDeadline ? 100 : 1000, token).ConfigureAwait(false);
					}
				}
				catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
				{
				}
			}, CancellationToken.None);
		}

		public void Dispose()
		{
			try
			{
				_watchCts.Cancel();
			}
			catch (ObjectDisposedException)
			{
			}
			_watchCts.Dispose();
			Process.Dispose();
			Identity?.Dispose();
		}
	}

	public static void Enqueue(string exe, IReadOnlyList<string> paths)
	{
		lock (Gate)
		{
			_pending.Add(new Request(exe, paths));
			if (!_working)
			{
				_working = true;
				_ = Task.Run(ProcessRequests);
			}
		}
	}

	static void OnActiveReady()
	{
		lock (Gate)
		{
			if (!_hasDeferred && _pending.Count == 0)
			{
				return;
			}
			_wakeRequested = true;
			if (!_working)
			{
				_working = true;
				_ = Task.Run(ProcessRequests);
			}
		}
	}

	static void ProcessRequests()
	{
		while (true)
		{
			List<Request> batch;
			bool hadDeferred;
			Request? deferred;
			lock (Gate)
			{
				if (_pending.Count == 0 && !_wakeRequested)
				{
					_working = false;
					return;
				}
				batch = _pending;
				_pending = [];
				_wakeRequested = false;
				hadDeferred = _hasDeferred;
				deferred = _deferred;
				_hasDeferred = false;
				_deferred = null;
			}
			try
			{
				Preview(batch, hadDeferred, deferred);
			}
			catch (Exception ex)
			{
				Log.Warn("切换 PowerToys Peek 预览失败", ex);
			}
		}
	}

	static Request? ApplyToggles(Request? selected, List<Request> batch)
	{
		foreach (var request in batch)
		{
			selected = selected != null && selected.Paths.SequenceEqual(request.Paths, StringComparer.OrdinalIgnoreCase) ? null : request;
		}
		return selected;
	}

	static void Preview(List<Request> batch, bool hadDeferred, Request? deferred)
	{
		if (_active is { } exited && exited.Process.HasExited)
		{
			exited.Dispose();
			_active = null;
		}
		var desired = ApplyToggles(hadDeferred ? deferred : _active?.Request, batch);
		if (_active is { } previous)
		{
			if (desired != null && desired.Paths.SequenceEqual(previous.Request.Paths, StringComparer.OrdinalIgnoreCase)
					&& (!previous.WindowSeen || FindPreviewWindow((uint)previous.Process.Id) != IntPtr.Zero))
			{
				return;
			}
			switch (ClosePreview(previous.Process, previous.WindowDeadline, () => previous.WindowSeen))
			{
				case CloseResult.Closed:
					break;
				case CloseResult.AlreadyGone:
					if (!hadDeferred)
					{
						// 用户已经自行关窗，第一下空格要从「没有预览」开始计算。
						desired = ApplyToggles(null, batch);
					}
					break;
				case CloseResult.StillStarting:
					lock (Gate)
					{
						desired = ApplyToggles(desired, _pending);
						_pending.Clear();
						if (desired != null && desired.Paths.SequenceEqual(previous.Request.Paths, StringComparer.OrdinalIgnoreCase))
						{
							return;
						}
						_hasDeferred = true;
						_deferred = desired;
						if (previous.WindowSeen || previous.Process.HasExited)
						{
							_wakeRequested = true;
						}
					}
					Log.Warn("等待 Peek 的预览窗口出现超时，将在窗口出现或进程退出后继续切换");
					return;
			}
			previous.Dispose();
			_active = null;
		}
		lock (Gate)
		{
			// 等旧窗关闭期间的按键也一起算；A → B → C 可以直接开 C，B → B 仍然是切换两次。
			desired = ApplyToggles(desired, _pending);
			_pending.Clear();
		}
		if (desired != null)
		{
			_active = StartViaExplorer(desired);
		}
	}

	static IntPtr FindPreviewWindow(uint pid)
	{
		IntPtr window = IntPtr.Zero;
		EnumWindows((hwnd, _) =>
		{
			// 有 owner 的 WinUI 预览窗也是顶层窗口，Process.MainWindowHandle 会漏掉它。
			if (GetWindowThreadProcessId(hwnd, out uint ownerPid) == 0 || ownerPid != pid || !IsWindowVisible(hwnd)
					|| GetClassName(hwnd) != "WinUIDesktopWin32WindowClass")
			{
				return true;
			}
			window = hwnd;
			return false;
		}, IntPtr.Zero);
		return window;
	}

	static CloseResult ClosePreview(Process process, long windowDeadline, Func<bool> wasWindowSeen)
	{
		uint pid = (uint)process.Id;
		while (!process.HasExited)
		{
			// 先读已见过标记再枚举窗口，避免枚举返回空后观察线程刚好看到出窗。
			bool sawBefore = wasWindowSeen();
			var window = FindPreviewWindow(pid);
			if (window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint ownerPid) != 0 && ownerPid == pid)
			{
				if (PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
				{
					// 已隐藏或销毁的预览窗口也算关闭；有些版本在窗口关闭后还会继续清理进程。
					if (!process.WaitForExit(3000) && FindPreviewWindow(pid) != IntPtr.Zero)
					{
						throw new TimeoutException("Peek 收到关闭请求后预览窗口仍然可见");
					}
					return CloseResult.Closed;
				}
				var error = Marshal.GetLastWin32Error();
				if (IsWindowVisible(window) && GetWindowThreadProcessId(window, out ownerPid) != 0 && ownerPid == pid)
				{
					throw new Win32Exception(error, "无法关闭 Peek 预览窗口");
				}
			}
			if (sawBefore)
			{
				// 窗口曾经出现过且已被用户关掉（进程还在清理），按「无预览」处理。
				return CloseResult.AlreadyGone;
			}
			if (Environment.TickCount64 >= windowDeadline)
			{
				return CloseResult.StillStarting;
			}
			if (process.WaitForExit(50))
			{
				break;
			}
		}
		return CloseResult.AlreadyGone;
	}

	static Instance StartViaExplorer(Request request)
	{
		var id = Guid.NewGuid().ToString("N");
		var arguments = string.Join(" ", new[] { LaunchArgument, id, request.Exe }.Concat(request.Paths).Select(FilePreview.QuoteArg));
		try
		{
			ExplorerShell.Open(Environment.ProcessPath!, arguments, AppContext.BaseDirectory);
		}
		catch (Exception ex) when (!Environment.IsPrivilegedProcess)
		{
			// 辅助实例要等管道连接后才会启动 Peek，Explorer 调用失败时直接启动也不会开两份。
			Log.Warn("资源管理器未能启动 Peek 辅助实例，改由 MyDesktop 直接启动", ex);
			var direct = new Instance(request, StartPeek(request.Exe, request.Paths));
			direct.StartWatchingWindow(OnActiveReady);
			return direct;
		}
		// 不用 PipeOptions.CurrentUserOnly：提权主程序（Owner 为管理员组）需要连接普通权限 Explorer 启动的辅助实例。
		using var pipe = new NamedPipeClientStream(".", $"MyDesktop.Peek.{id}", PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
		pipe.Connect(5000);
		VerifyPipeOwner(pipe);
		using var reader = new StreamReader(pipe);
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		var reply = reader.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
		var fields = reply?.Split(' ');
		if (fields is not [var processId, var started] || !int.TryParse(processId, out int pid) || !long.TryParse(started, out long ticks))
		{
			throw new IOException($"启动 Peek 失败：{reply}");
		}
		var process = Process.GetProcessById(pid);
		var identity = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
		try
		{
			int size = 32768;
			var image = new StringBuilder(size);
			if (identity.IsInvalid || !QueryFullProcessImageName(identity, 0, image, ref size))
			{
				throw new Win32Exception(Marshal.GetLastWin32Error(), "无法核对 Peek 进程路径");
			}
			if (process.StartTime.ToUniversalTime().Ticks != ticks || !string.Equals(image.ToString(), request.Exe, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("启动的 Peek 进程身份已改变");
			}
			pipe.WriteByte(1);
			var instance = new Instance(request, process, identity);
			instance.StartWatchingWindow(OnActiveReady);
			return instance;
		}
		catch
		{
			identity.Dispose();
			process.Dispose();
			throw;
		}
	}

	static Process StartPeek(string exe, IReadOnlyList<string> paths)
	{
		if (!Path.IsPathFullyQualified(exe) || !string.Equals(Path.GetFileName(exe), "PowerToys.Peek.UI.exe", StringComparison.OrdinalIgnoreCase))
		{
			throw new ArgumentException("Peek 程序路径无效");
		}
		var info = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(paths[0]) ?? Path.GetDirectoryName(exe)! };
		foreach (var path in paths)
		{
			info.ArgumentList.Add(path);
		}
		return Process.Start(info) ?? throw new InvalidOperationException("Peek 没有返回新进程");
	}

	static void VerifyPipeOwner(NamedPipeClientStream pipe)
	{
		using var current = WindowsIdentity.GetCurrent();
		var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
		if (owner == null || (owner != current.User && owner != current.Owner))
		{
			throw new UnauthorizedAccessException("Peek 辅助管道的所有者与当前用户不匹配");
		}
	}

	static PipeSecurity CreateCurrentUserPipeSecurity()
	{
		var security = new PipeSecurity();
		using var current = WindowsIdentity.GetCurrent();
		if (current.User is { } user)
		{
			security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
		}
		return security;
	}

	public static void RunLauncher(Guid request, string exe, string[] paths)
	{
		using var pipe = NamedPipeServerStreamAcl.Create($"MyDesktop.Peek.{request:N}", PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
				PipeOptions.Asynchronous, 0, 0, CreateCurrentUserPipeSecurity());
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		Process? peek = null;
		bool accepted = false;
		try
		{
			pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
			using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
			try
			{
				peek = StartPeek(exe, paths);
				writer.WriteLine($"{peek.Id} {peek.StartTime.ToUniversalTime().Ticks}");
			}
			catch (Exception ex) when (peek == null)
			{
				writer.WriteLine(ex.Message);
				return;
			}
			timeout.CancelAfter(TimeSpan.FromSeconds(5));
			var ack = new byte[1];
			accepted = pipe.ReadAsync(ack.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult() == 1 && ack[0] == 1;
		}
		catch (Exception ex) when (ex is OperationCanceledException or IOException)
		{
			// 主程序已退出、超时或拒绝了交接。
		}
		finally
		{
			using (peek)
			{
				if (!accepted && peek != null)
				{
					try
					{
						ClosePreview(peek, Environment.TickCount64 + 5000, () => false);
					}
					catch (Exception ex) when (ex is TimeoutException or Win32Exception)
					{
					}
					// 只回收本辅助实例刚创建、主程序还没接收且仍未退出的进程。
					try
					{
						if (!peek.HasExited)
						{
							peek.Kill();
						}
					}
					catch (Exception)
					{
					}
				}
			}
		}
	}
}
