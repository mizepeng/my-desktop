using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyDesktop.Core;

/// <summary>
/// 商店版清单里的启动任务（desktop:StartupTask，开机自启方案 A），即 WinRT 的 Windows.ApplicationModel.StartupTask。
/// 不经 C#/WinRT 投影：为这几个调用引入 Microsoft.Windows.SDK.NET 要多带约 25 MB，这里按 Windows SDK 头文件 windows.applicationmodel.h 的虚表直接调用。
/// 异步操作轮询 IAsyncInfo.Status 同步等结果；只在界面线程上调用（已初始化 COM）。
/// </summary>
internal static class PackagedStartupTask
{
	/// <summary>
	/// 和 WinRT 的 StartupTaskState 取值相同。
	/// </summary>
	public enum TaskState
	{
		Disabled = 0,
		DisabledByUser = 1,
		Enabled = 2,
		DisabledByPolicy = 3,
		EnabledByPolicy = 4,
	}

	const string ClassName = "Windows.ApplicationModel.StartupTask";
	static readonly Guid StaticsIid = new("EE5B60BD-A148-41A7-B26E-E8B88A1E62F8");
	static readonly Guid AsyncInfoIid = new("00000036-0000-0000-C000-000000000046");
	static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(5);

	// 虚表序号：IUnknown 占 0～2、IInspectable 占 3～5，各接口自己的方法从 6 开始
	const int StaticsGetForCurrentPackageAsync = 6;
	const int AsyncOperationGetResults = 8;
	const int AsyncInfoGetStatus = 7;
	const int AsyncInfoGetErrorCode = 8;
	const int VectorViewGetAt = 6;
	const int VectorViewGetSize = 7;
	const int TaskRequestEnableAsync = 6;
	const int TaskDisable = 7;
	const int TaskGetState = 8;

	// IAsyncInfo.Status：0 进行中、1 完成、2 已取消、3 出错
	const int AsyncCompleted = 1;
	const int AsyncCanceled = 2;
	const int AsyncError = 3;

	delegate int OutPointer(IntPtr self, out IntPtr value);

	delegate int OutInt(IntPtr self, out int value);

	delegate int IndexOutPointer(IntPtr self, uint index, out IntPtr value);

	delegate int NoArguments(IntPtr self);

	/// <summary>
	/// 包里有没有声明启动任务：打方案 B（计划任务跳板）的包时脚本删掉了这一节。
	/// </summary>
	public static bool IsDeclared()
	{
		var task = FindTask();
		if (task == IntPtr.Zero)
		{
			return false;
		}
		Marshal.Release(task);
		return true;
	}

	public static TaskState GetState() => UseTask(ReadState);

	/// <summary>
	/// 开启启动任务，返回开启后的状态：用户在任务管理器里禁用过（DisabledByUser）的，程序不能再开启，只有用户自己能在那里重新启用。
	/// </summary>
	public static TaskState RequestEnable()
	{
		return UseTask(task =>
		{
			Check(Method<OutPointer>(task, TaskRequestEnableAsync)(task, out var operation));
			return (TaskState)AwaitInt(operation);
		});
	}

	public static void Disable()
	{
		UseTask(task =>
		{
			Check(Method<NoArguments>(task, TaskDisable)(task));
			return true;
		});
	}

	static TaskState ReadState(IntPtr task)
	{
		Check(Method<OutInt>(task, TaskGetState)(task, out int state));
		return (TaskState)state;
	}

	static T UseTask<T>(Func<IntPtr, T> action)
	{
		var task = FindTask();
		if (task == IntPtr.Zero)
		{
			throw new InvalidOperationException("包里没有声明启动任务");
		}
		try
		{
			return action(task);
		}
		finally
		{
			Marshal.Release(task);
		}
	}

	/// <summary>
	/// 包里声明的第一个启动任务（商店版只声明一个）；没有时返回 IntPtr.Zero。返回的接口用完要 Release。
	/// </summary>
	static IntPtr FindTask()
	{
		var statics = GetStatics();
		try
		{
			Check(Method<OutPointer>(statics, StaticsGetForCurrentPackageAsync)(statics, out var operation));
			var tasks = AwaitPointer(operation);
			try
			{
				Check(Method<OutInt>(tasks, VectorViewGetSize)(tasks, out int size));
				if (size == 0)
				{
					return IntPtr.Zero;
				}
				Check(Method<IndexOutPointer>(tasks, VectorViewGetAt)(tasks, 0, out var task));
				return task;
			}
			finally
			{
				Marshal.Release(tasks);
			}
		}
		finally
		{
			Marshal.Release(statics);
		}
	}

	static IntPtr GetStatics()
	{
		Check(WindowsCreateString(ClassName, (uint)ClassName.Length, out var name));
		try
		{
			var iid = StaticsIid;
			Check(RoGetActivationFactory(name, ref iid, out var statics));
			return statics;
		}
		finally
		{
			WindowsDeleteString(name);
		}
	}

	/// <summary>
	/// 等异步操作完成，取结果（接口指针），并释放异步操作本身。
	/// </summary>
	static IntPtr AwaitPointer(IntPtr operation)
	{
		try
		{
			Wait(operation);
			Check(Method<OutPointer>(operation, AsyncOperationGetResults)(operation, out var result));
			return result;
		}
		finally
		{
			Marshal.Release(operation);
		}
	}

	/// <summary>
	/// 等异步操作完成，取结果（枚举值），并释放异步操作本身。
	/// </summary>
	static int AwaitInt(IntPtr operation)
	{
		try
		{
			Wait(operation);
			Check(Method<OutInt>(operation, AsyncOperationGetResults)(operation, out int result));
			return result;
		}
		finally
		{
			Marshal.Release(operation);
		}
	}

	static void Wait(IntPtr operation)
	{
		var iid = AsyncInfoIid;
		Check(Marshal.QueryInterface(operation, in iid, out var info));
		try
		{
			var getStatus = Method<OutInt>(info, AsyncInfoGetStatus);
			var clock = Stopwatch.StartNew();
			while (true)
			{
				Check(getStatus(info, out int status));
				if (status == AsyncCompleted)
				{
					return;
				}
				if (status == AsyncError)
				{
					Check(Method<OutInt>(info, AsyncInfoGetErrorCode)(info, out int error));
					throw Marshal.GetExceptionForHR(error) ?? new InvalidOperationException($"启动任务的系统接口报告出错，错误码却是 0x{error:X8}");
				}
				if (status == AsyncCanceled)
				{
					throw new OperationCanceledException("启动任务的系统接口被取消");
				}
				if (clock.Elapsed > AsyncTimeout)
				{
					throw new TimeoutException($"启动任务的系统接口 {AsyncTimeout.TotalSeconds:0} 秒没有完成");
				}
				Thread.Sleep(5);
			}
		}
		finally
		{
			Marshal.Release(info);
		}
	}

	static T Method<T>(IntPtr instance, int slot) where T : Delegate
	{
		var table = Marshal.ReadIntPtr(instance);
		return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, slot * IntPtr.Size));
	}

	static void Check(int result) => Marshal.ThrowExceptionForHR(result);

	[DllImport("combase.dll", CharSet = CharSet.Unicode)]
	static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

	[DllImport("combase.dll")]
	static extern int WindowsDeleteString(IntPtr hstring);

	[DllImport("combase.dll")]
	static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
}
