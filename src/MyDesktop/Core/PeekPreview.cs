using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;

namespace MyDesktop.Core;

/// <summary>
/// Peek 的命令行预览有独立的进程。按空格的顺序处理请求，只关闭上次启动的那个实例。
/// </summary>
internal static class PeekPreview
{
	public const string LaunchArgument = "--launch-peek";
	static readonly object Gate = new();
	static Task _pending = Task.CompletedTask;
	static (Process Process, IReadOnlyList<string> Paths)? _active;

	public static void Enqueue(string exe, IReadOnlyList<string> paths)
	{
		lock (Gate)
		{
			_pending = _pending.ContinueWith(_ =>
			{
				try
				{
					Preview(exe, paths);
				}
				catch (Exception ex)
				{
					Log.Warn("切换 PowerToys Peek 预览失败", ex);
				}
			}, TaskScheduler.Default);
		}
	}

	static void Preview(string exe, IReadOnlyList<string> paths)
	{
		if (_active is { } previous)
		{
			bool closed = ClosePreview(previous.Process);
			previous.Process.Dispose();
			_active = null;
			if (closed && paths.SequenceEqual(previous.Paths, StringComparer.OrdinalIgnoreCase))
			{
				return;
			}
		}
		_active = (StartViaExplorer(exe, paths), paths);
	}

	static bool ClosePreview(Process process)
	{
		// 连按空格时上一个进程可能还没创建窗口。超时则保留它，下次仍能重试。
		var timer = Stopwatch.StartNew();
		while (!process.HasExited)
		{
			process.Refresh();
			try
			{
				if (process.CloseMainWindow())
				{
					if (!process.WaitForExit(3000))
					{
						throw new TimeoutException("Peek 收到关闭请求后仍未退出");
					}
					return true;
				}
			}
			catch (InvalidOperationException) when (process.HasExited)
			{
				// 用户在检查窗口期间自行关掉了预览。
				return false;
			}
			if (timer.ElapsedMilliseconds >= 5000)
			{
				throw new TimeoutException("等待 Peek 预览窗口可以关闭时超时");
			}
			Thread.Sleep(50);
		}
		return false;
	}

	// Explorer 的 ShellExecute 不返回进程。由它启动一个短暂的辅助实例，把实际启动的 Peek 进程身份交回来，
	// 保留资源管理器的权限和 Job 环境，也能区分同时用原生快捷键或命令行打开的其他 Peek。
	static Process StartViaExplorer(string exe, IReadOnlyList<string> paths)
	{
		var request = Guid.NewGuid().ToString("N");
		var arguments = string.Join(" ", new[] { LaunchArgument, request }.Concat(paths).Select(FilePreview.QuoteArg));
		ExplorerShell.Open(Environment.ProcessPath!, arguments, AppContext.BaseDirectory);
		using var pipe = new NamedPipeClientStream(".", $"MyDesktop.Peek.{request}", PipeDirection.In, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
		pipe.Connect(5000);
		using var reader = new StreamReader(pipe);
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		var reply = reader.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
		var fields = reply?.Split(' ');
		if (fields is not [var id, var started] || !int.TryParse(id, out int pid) || !long.TryParse(started, out long ticks))
		{
			throw new IOException($"启动 Peek 失败：{reply}");
		}
		var process = Process.GetProcessById(pid);
		try
		{
			// 持有进程句柄，并核对创建时间，防止辅助实例返回后 PID 已被重用。
			_ = process.Handle;
			if (process.StartTime.ToUniversalTime().Ticks != ticks || !string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidOperationException("启动的 Peek 进程身份已改变");
			}
			return process;
		}
		catch
		{
			process.Dispose();
			throw;
		}
	}

	public static void RunLauncher(Guid request, string[] paths)
	{
		using var pipe = new NamedPipeServerStream($"MyDesktop.Peek.{request:N}", PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		try
		{
			pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
		}
		catch (OperationCanceledException)
		{
			// 主程序已退出或已放弃本次启动，避免迟到的窗口覆盖下一次预览。
			return;
		}
		using var writer = new StreamWriter(pipe) { AutoFlush = true };
		string reply;
		try
		{
			var exe = FilePreview.FindPowerToysPeek() ?? throw new FileNotFoundException("未找到 PowerToys Peek");
			var info = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(paths[0]) ?? Path.GetDirectoryName(exe)! };
			foreach (var path in paths)
			{
				info.ArgumentList.Add(path);
			}
			using var peek = Process.Start(info)!;
			reply = $"{peek.Id} {peek.StartTime.ToUniversalTime().Ticks}";
		}
		catch (Exception ex)
		{
			reply = ex.Message;
		}
		try
		{
			writer.WriteLine(reply);
		}
		catch (IOException)
		{
			// 主程序在进程交接时退出了。
		}
	}
}
