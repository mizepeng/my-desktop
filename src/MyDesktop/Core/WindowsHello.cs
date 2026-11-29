using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MyDesktop.Core;

/// <summary>
/// 用 Windows Hello（PIN、指纹、人脸）验证当前用户，分区密码锁的另一种解锁方式。
/// 调的是系统的 Windows.Security.Credentials.UI.UserConsentVerifier，验证框由系统进程（CredentialUIBroker）显示，样式跟随系统。
/// 不把目标框架换成带 Windows SDK 版本号的那种（会多带 25 MB 的 WinRT 投影，调用后工作集多约 9 MB，2026-11 实测），
/// 而是手写 WinRT 激活：RoGetActivationFactory 取激活工厂，按虚函数表的序号调接口方法，异步操作按 IAsyncInfo 的状态轮询。
/// </summary>
static class WindowsHello
{
	/// <summary>
	/// 和 UserConsentVerifierAvailability 的取值一一对应。
	/// </summary>
	public enum Availability
	{
		Available = 0,
		DeviceNotPresent = 1,
		NotConfiguredForUser = 2,
		DisabledByPolicy = 3,
		DeviceBusy = 4,
	}

	/// <summary>
	/// 和 UserConsentVerificationResult 的取值一一对应。
	/// </summary>
	public enum Result
	{
		Verified = 0,
		DeviceNotPresent = 1,
		NotConfiguredForUser = 2,
		DisabledByPolicy = 3,
		DeviceBusy = 4,
		RetriesExhausted = 5,
		Canceled = 6,
	}

	const string ClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";
	static readonly Guid IID_IUserConsentVerifierStatics = new("AF4F3F91-564C-4DDC-B8B5-973447627C65");
	static readonly Guid IID_IUserConsentVerifierInterop = new("39E050C3-4E74-441A-8DC0-B81104DF949C");
	static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");
	// IAsyncOperation<UserConsentVerificationResult>：泛型接口的 IID 按 WinRT 的规则由签名算出（IAsyncOperation`1 的 PIID 是 9fc2b0bb-…）
	static readonly Guid IID_VerificationOperation =
			ParameterizedIid("pinterface({9fc2b0bb-e446-44e2-aa61-9cab8f636af2};enum(Windows.Security.Credentials.UI.UserConsentVerificationResult;i4))");

	[DllImport("combase.dll")]
	static extern int RoGetActivationFactory(IntPtr classId, in Guid iid, out IntPtr factory);

	[DllImport("combase.dll", CharSet = CharSet.Unicode)]
	static extern int WindowsCreateString(string text, int length, out IntPtr hstring);

	[DllImport("combase.dll")]
	static extern int WindowsDeleteString(IntPtr hstring);

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	delegate int GetPointer(IntPtr self, out IntPtr value);

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	delegate int GetInt(IntPtr self, out int value);

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	delegate int RequestForWindow(IntPtr self, IntPtr window, IntPtr message, in Guid riid, out IntPtr operation);

	/// <summary>
	/// 这台电脑上的 Windows Hello 能不能用（没有设备、没设 PIN、被策略禁用等）。不弹任何界面。
	/// </summary>
	public static async Task<Availability> CheckAvailabilityAsync()
	{
		var statics = Factory(IID_IUserConsentVerifierStatics);
		try
		{
			// IUserConsentVerifierStatics：0～2 IUnknown，3～5 IInspectable，6 CheckAvailabilityAsync
			Check(Method<GetPointer>(statics, 6)(statics, out var operation));
			try
			{
				return (Availability)await WaitResultAsync(operation);
			}
			finally
			{
				Marshal.Release(operation);
			}
		}
		finally
		{
			Marshal.Release(statics);
		}
	}

	/// <summary>
	/// 弹出系统的验证框，挂在 owner 窗口上，等用户验证完或取消。
	/// </summary>
	public static async Task<Result> RequestVerificationAsync(IntPtr owner, string message)
	{
		var interop = Factory(IID_IUserConsentVerifierInterop);
		Check(WindowsCreateString(message, message.Length, out var text));
		try
		{
			// IUserConsentVerifierInterop：6 RequestVerificationForWindowAsync(HWND, HSTRING, REFIID, void**)
			Check(Method<RequestForWindow>(interop, 6)(interop, owner, text, IID_VerificationOperation, out var operation));
			try
			{
				return (Result)await WaitResultAsync(operation);
			}
			finally
			{
				Marshal.Release(operation);
			}
		}
		finally
		{
			WindowsDeleteString(text);
			Marshal.Release(interop);
		}
	}

	public static string Describe(Availability availability) => availability switch
	{
		Availability.Available => "可以使用",
		Availability.DeviceNotPresent => "这台电脑没有可用的 Windows Hello 设备",
		Availability.NotConfiguredForUser => "还没有设置 Windows Hello（PIN、指纹或人脸）",
		Availability.DisabledByPolicy => "Windows Hello 被组策略禁用了",
		Availability.DeviceBusy => "Windows Hello 设备正忙",
	};

	public static string Describe(Result result) => result switch
	{
		Result.Verified => "验证通过",
		Result.DeviceNotPresent => "这台电脑没有可用的 Windows Hello 设备",
		Result.NotConfiguredForUser => "还没有设置 Windows Hello（PIN、指纹或人脸）",
		Result.DisabledByPolicy => "Windows Hello 被组策略禁用了",
		Result.DeviceBusy => "Windows Hello 设备正忙",
		Result.RetriesExhausted => "验证失败次数太多",
		Result.Canceled => "取消了验证",
	};

	/// <summary>
	/// 等 WinRT 异步操作结束（每 50 毫秒看一次 IAsyncInfo 的状态，不阻塞界面线程），完成时取它的结果（枚举值）。
	/// 出错时抛出它的错误码，被取消时抛 OperationCanceledException。
	/// </summary>
	static async Task<int> WaitResultAsync(IntPtr operation)
	{
		Check(Marshal.QueryInterface(operation, in IID_IAsyncInfo, out var info));
		try
		{
			while (true)
			{
				// IAsyncInfo：6 get_Id，7 get_Status，8 get_ErrorCode；状态 0 进行中、1 完成、2 取消、3 出错
				Check(Method<GetInt>(info, 7)(info, out int status));
				switch (status)
				{
					case 0:
						await Task.Delay(50);
						break;
					case 1:
						// IAsyncOperation<T>：6 put_Completed，7 get_Completed，8 GetResults
						Check(Method<GetInt>(operation, 8)(operation, out int value));
						return value;
					case 2:
						throw new OperationCanceledException("Windows Hello 的异步操作被取消");
					default:
						Check(Method<GetInt>(info, 8)(info, out int error));
						Check(error);
						throw new InvalidOperationException($"Windows Hello 的异步操作状态异常：{status}");
				}
			}
		}
		finally
		{
			Marshal.Release(info);
		}
	}

	static IntPtr Factory(Guid iid)
	{
		Check(WindowsCreateString(ClassName, ClassName.Length, out var name));
		try
		{
			Check(RoGetActivationFactory(name, iid, out var factory));
			return factory;
		}
		finally
		{
			WindowsDeleteString(name);
		}
	}

	/// <summary>
	/// 取 COM 接口虚函数表里第 index 个方法。
	/// </summary>
	static T Method<T>(IntPtr instance, int index) where T : Delegate
			=> Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size));

	static void Check(int hresult) => Marshal.ThrowExceptionForHR(hresult);

	/// <summary>
	/// WinRT 泛型接口实例的 IID：以固定的命名空间 GUID 加上类型签名（UTF-8）做 SHA-1，按 UUID 第 5 版的规则取前 16 字节。
	/// </summary>
	static Guid ParameterizedIid(string signature)
	{
		var data = new Guid("11f47ad5-7b73-42c0-abae-878b1e16adee").ToByteArray(bigEndian: true).Concat(Encoding.UTF8.GetBytes(signature)).ToArray();
		var bytes = SHA1.HashData(data)[..16];
		bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
		bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
		return new Guid(bytes, bigEndian: true);
	}
}
