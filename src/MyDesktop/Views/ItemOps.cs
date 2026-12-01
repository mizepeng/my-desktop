using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyDesktop.Core;
using MyDesktop.Native;
using MyDesktop.Services;
using static MyDesktop.Native.NativeMethods;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace MyDesktop.Views;

/// <summary>
/// 本程序发起的拖动，只在拖动期间存在。放置目标据此识别拖来的是哪些项目，系统图标（没有文件路径）也能拖进分区。
/// </summary>
/// <param name="Keys">项目标识：桌面项目为完整解析名，映射分区的项目为文件路径。</param>
/// <param name="Files">其中真正的文件和文件夹，只有它们可以移动、复制（系统图标不行，用户文件夹的解析名虽是路径也不行）。</param>
/// <param name="FromDesktop">是否为桌面上的项目（散放图标或桌面分区中的图标）。</param>
/// <param name="Source">发起拖动的窗口。</param>
internal sealed record DesktopDrag(IReadOnlyList<string> Keys, IReadOnlyList<string> Files, bool FromDesktop, object Source)
{
	public static DesktopDrag? Current { get; private set; }

	/// <summary>
	/// 拖动开始和结束时在界面线程上触发，散放图标层据此在拖动期间接收放置。
	/// </summary>
	public static event Action? CurrentChanged;

	public static void Run(DesktopDrag drag, Action doDragDrop)
	{
		Current = drag;
		CurrentChanged?.Invoke();
		try
		{
			doDragDrop();
		}
		finally
		{
			Current = null;
			CurrentChanged?.Invoke();
		}
	}
}

/// <summary>
/// 驱动系统的拖放预览图（与资源管理器一样显示文件缩略图和"移动到 xx"提示）。
/// </summary>
internal sealed class DropPreview
{
	// DROPDESCRIPTION 的图标类型：不画放置说明的图标
	const int DropImageNoImage = 8;

	// 当前接收拖动的那个（分区或图标层）。系统的拖动预览在各窗口之间是共用的：分区、图标层的离开要延后一拍才处理，
	// 那时拖动可能已经进了另一个窗口，再通知离开会把那边刚显示的预览图一起关掉，经过分区再出来预览图就不见了（用户反馈）
	static DropPreview? _current;

	IDropTargetHelper? _helper;
	IntPtr _hwnd;

	public void Enter(IntPtr hwnd, DragEventArgs e)
	{
		_current = this;
		_hwnd = hwnd;
		try
		{
			_helper ??= (IDropTargetHelper)new DragDropHelper();
			if (e.Data is ComIDataObject data)
			{
				var point = NativeMethods.GetCursorPos();
				_helper.DragEnter(hwnd, data, ref point, (int)e.Effects);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("初始化拖放预览失败", ex);
			_helper = null;
		}
	}

	public void Over(DragEventArgs e)
	{
		// 拖出去又很快拖回来时，本窗口延后的离开被取消、不会再收到拖入，期间另一个窗口接手过：重新接手，免得那边迟到的离开关掉预览图
		if (_current != this && _hwnd != IntPtr.Zero)
		{
			Enter(_hwnd, e);
			return;
		}
		if (_helper == null)
		{
			return;
		}
		var point = NativeMethods.GetCursorPos();
		_helper.DragOver(ref point, (int)e.Effects);
	}

	public void Leave()
	{
		if (_current != this)
		{
			return;
		}
		_current = null;
		_helper?.DragLeave();
	}

	public void Drop(DragEventArgs e, DragDropEffects effect)
	{
		_current = null;
		if (_helper == null || e.Data is not ComIDataObject data)
		{
			return;
		}
		var point = NativeMethods.GetCursorPos();
		_helper.Drop(data, ref point, (int)effect);
	}

	/// <summary>
	/// 在桌面上挪动图标位置时不画放置说明的图标，在 Enter、Over 之前调用：放置目标不写说明时，系统在鼠标处画一个默认的移动箭头，
	/// 随按住图标的位置不同还会压在图标名称上（用户反馈），资源管理器挪图标时也不显示它。
	/// 分区里写「移动到 xx」的说明文字试过，没有显示（说明文字要拖动源开始拖动时声明允许，本程序拖出时没有声明，用户实机反馈）。
	/// </summary>
	public void HideDropImage(DragEventArgs e)
	{
		if (e.Data is not ComIDataObject data)
		{
			return;
		}
		// DROPDESCRIPTION：图标类型，再是两个各 260 个字符（MAX_PATH）的字符串，这里都留空
		int size = 4 + 260 * 2 * 2;
		var memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)size);
		if (memory == IntPtr.Zero)
		{
			Log.Warn($"写入放置说明失败：{Marshal.GetLastWin32Error()}");
			return;
		}
		var bytes = new byte[size];
		BitConverter.GetBytes(DropImageNoImage).CopyTo(bytes, 0);
		Marshal.Copy(bytes, 0, GlobalLock(memory), size);
		GlobalUnlock(memory);
		var format = new System.Runtime.InteropServices.ComTypes.FORMATETC
		{
			cfFormat = unchecked((short)DataFormats.GetDataFormat("DropDescription").Id),
			dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
			lindex = -1,
			tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
		};
		var medium = new System.Runtime.InteropServices.ComTypes.STGMEDIUM
		{
			tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
			unionmember = memory,
		};
		try
		{
			// fRelease 为 true：成功后内存归数据对象所有
			data.SetData(ref format, ref medium, true);
		}
		catch (Exception ex)
		{
			// 拖动源的数据对象不一定接受写入（如部分第三方程序），那样就照旧显示系统默认的样子
			GlobalFree(memory);
			Log.Warn("写入放置说明失败", ex);
		}
	}
}

/// <summary>
/// 把拖动转给图标自己的放置目标：拖到文件夹里、拖给程序打开、拖进回收站删除，与资源管理器一致。
/// 图标不接受这次拖动时，由调用方按自己的规则处理（调整位置、归入分区等）。
/// </summary>
internal sealed class ItemDropForwarder
{
	FenceItem? _item;
	IOleDropTarget? _target;
	bool _accepts;

	/// <summary>
	/// 拖动经过 item（为 null 表示不在图标上）。图标接受时返回它给出的效果，否则返回 null。
	/// </summary>
	public DragDropEffects? Over(IntPtr hwnd, FenceItem? item, bool desktop, DragEventArgs e)
	{
		var point = NativeMethods.GetCursorPos();
		uint keys = (uint)e.KeyStates;
		uint effect = (uint)e.AllowedEffects;
		if (item != _item)
		{
			Leave();
			if (item == null || e.Data is not ComIDataObject data || CreateTarget(hwnd, item, desktop) is not IOleDropTarget target)
			{
				return null;
			}
			_item = item;
			_target = target;
			_accepts = Call(() => target.DragEnter(data, keys, point, ref effect)) && effect != 0;
		}
		else if (_target != null)
		{
			var target = _target;
			_accepts = Call(() => target.DragOver(keys, point, ref effect)) && effect != 0;
		}
		if (_item != null)
		{
			_item.IsDropTarget = _accepts;
		}
		return _accepts ? (DragDropEffects)effect : null;
	}

	public void Leave()
	{
		if (_target != null)
		{
			var target = _target;
			Call(target.DragLeave);
		}
		Release();
	}

	/// <summary>
	/// 松手：图标接受时由它完成放置并返回效果，否则返回 null。
	/// </summary>
	public DragDropEffects? Drop(DragEventArgs e)
	{
		if (_target == null || !_accepts || e.Data is not ComIDataObject data)
		{
			Leave();
			return null;
		}
		var target = _target;
		var point = NativeMethods.GetCursorPos();
		uint keys = (uint)e.KeyStates;
		uint effect = (uint)e.AllowedEffects;
		if (!Call(() => target.Drop(data, keys, point, ref effect)))
		{
			effect = 0;
		}
		Release();
		return (DragDropEffects)effect;
	}

	void Release()
	{
		if (_target != null)
		{
			Marshal.ReleaseComObject(_target);
			_target = null;
		}
		if (_item != null)
		{
			_item.IsDropTarget = false;
			_item = null;
		}
		_accepts = false;
	}

	static bool Call(Func<int> action)
	{
		try
		{
			return action() == 0;
		}
		catch (Exception ex)
		{
			Log.Warn("转发拖放到图标失败", ex);
			return false;
		}
	}

	// 取放置目标时资源管理器表示“这个项目不接受放置”的返回码：有些文件带着可放置的属性，真去取时却回答不支持，
	// 资源管理器自己也不让往上面放，是正常情况，不记警告
	const int E_NOTIMPL = unchecked((int)0x80004001);
	const int E_NOINTERFACE = unchecked((int)0x80004002);
	const int DV_E_FORMATETC = unchecked((int)0x80040064);

	static IOleDropTarget? CreateTarget(IntPtr hwnd, FenceItem item, bool desktop)
	{
		try
		{
			using var set = ItemOps.CreateItemSet([item], desktop);
			if (set == null || set.GetAttributes(SFGAO_DROPTARGET) == 0)
			{
				return null;
			}
			int hr = set.TryGetUIObject(hwnd, typeof(IOleDropTarget).GUID, out var ptr);
			if (hr is E_NOTIMPL or E_NOINTERFACE or DV_E_FORMATETC)
			{
				return null;
			}
			Marshal.ThrowExceptionForHR(hr);
			try
			{
				return (IOleDropTarget)Marshal.GetObjectForIUnknown(ptr);
			}
			finally
			{
				Marshal.Release(ptr);
			}
		}
		catch (Exception ex)
		{
			Log.Warn($"获取图标的放置目标失败：{item.FullPath}", ex);
			return null;
		}
	}
}

/// <summary>
/// 分区和散放图标层共用的项目操作：打开、删除、剪贴板、改名、右键菜单、拖出（含预览图）。
/// 系统图标（此电脑、回收站等）不对应文件：不能复制，改名、删除走它们自己的 Shell 命令（删除即从桌面移除图标）。
/// </summary>
internal static class ItemOps
{
	const int ErrorCancelled = 1223;

	// 多选拖动时数量徽标的底色，与资源管理器一致的系统蓝
	static readonly SolidColorBrush CountBadgeBrush = new(Color.FromRgb(0x00, 0x78, 0xD4));

	/// <summary>
	/// 为一组项目创建 Shell 项集合：桌面项目统一以桌面根为父（系统图标、用户桌面和公共桌面的文件可以混选），
	/// 其他项目按所在文件夹；没有可用项时返回 null。
	/// </summary>
	public static ShellItemSet? CreateItemSet(IReadOnlyList<FenceItem> items, bool desktop)
	{
		var keys = items.Select(i => i.FullPath).ToList();
		return desktop ? ShellItemSet.CreateDesktop(keys) : ShellItemSet.Create(keys);
	}

	/// <summary>
	/// 选择变化后决定哪个图标展开完整名称：刚选中的里面最后一个，它不再选中时换成还选中的里面最后一个，都没有就不展开。
	/// </summary>
	/// <param name="enabled">为 false 时（列表视图）不展开，原来展开的收起。</param>
	/// <returns>现在展开名称的图标，调用方记住它，下次传回来。</returns>
	public static FenceItem? ExpandSelectedName(ListBox list, SelectionChangedEventArgs e, FenceItem? expanded, bool enabled)
	{
		var next = e.AddedItems.Count > 0 ? e.AddedItems[e.AddedItems.Count - 1] as FenceItem : expanded;
		if (next == null || !list.SelectedItems.Contains(next))
		{
			next = list.SelectedItems.Count > 0 ? list.SelectedItems[list.SelectedItems.Count - 1] as FenceItem : null;
		}
		if (!enabled)
		{
			next = null;
		}
		if (next != expanded)
		{
			if (expanded != null)
			{
				expanded.IsNameExpanded = false;
			}
			if (next != null)
			{
				next.IsNameExpanded = true;
			}
		}
		return next;
	}

	/// <summary>
	/// 打开了图标（分区里、桌面上、搜索框里都算），在打开之前触发；速览据此恢复原来的层级。
	/// </summary>
	public static event Action? Opening;

	public static void Open(IntPtr hwnd, IEnumerable<FenceItem> items, bool desktop)
	{
		// 诊断「打开后新窗口不到最前面」：记下打开前后的前台窗口
		var foregroundBefore = GetForegroundWindow();
		Log.Info($"打开项目：前台 {DesktopHost.DescribeWindow(foregroundBefore)}，发起窗口 {DesktopHost.DescribeWindow(hwnd)}");
		Opening?.Invoke();
		// 打开由资源管理器执行，它不在前台，启动的程序、打开的窗口拿不到前台，被压在原来的窗口后面（实测）。
		// 本进程这时有前台权限（刚被点击），转让给所有进程，到下次用户输入时系统自动收回。
		AllowSetForegroundWindow(ASFW_ANY);
		_ = LogForegroundAfterOpen(foregroundBefore);
		foreach (var item in items)
		{
			var path = OpenPath(item);
			Log.Info($"打开 {item.FullPath}：{(path == null ? "本进程默认命令" : $"资源管理器 ShellExecute {path}")}");
			// 给搜索框排「常用」；映射分区里的图标不在搜索范围内，不用记
			if (desktop)
			{
				UsageStats.Add(item.FullPath);
			}
			if (path == null)
			{
				OpenVirtual(hwnd, item, desktop);
				continue;
			}
			try
			{
				ExplorerShell.Open(path, item.IsVirtual ? string.Empty : Path.GetDirectoryName(item.FullPath) ?? string.Empty);
			}
			catch (Exception ex) when (ex is Win32Exception { NativeErrorCode: ErrorCancelled } || ex.HResult == unchecked((int)0x800704C7))
			{
				// 用户在 UAC 等提示中取消
			}
			catch (Exception ex)
			{
				Log.Warn($"打开失败：{item.FullPath}", ex);
				MessageDialog.Show("打开失败", $"无法打开「{item.DisplayName}」：\n{ex.Message}", "确定");
			}
		}
	}

	/// <summary>
	/// 打开后 0.3、1.5 秒各记一次前台窗口，看新窗口有没有到前台。
	/// </summary>
	static async Task LogForegroundAfterOpen(IntPtr before)
	{
		await Task.Delay(300);
		Log.Info($"打开后 0.3 秒前台 {DesktopHost.DescribeWindow(GetForegroundWindow())}");
		await Task.Delay(1200);
		var after = GetForegroundWindow();
		Log.Info($"打开后 1.5 秒前台 {DesktopHost.DescribeWindow(after)}{(after == before ? "（与打开前相同）" : "")}");
	}

	/// <summary>
	/// 交给资源管理器 ShellExecute 的路径，效果和在资源管理器里双击一样（默认文件管理器换成 Files 等时由它们接手）。
	/// 系统图标也交给资源管理器：在本进程里执行默认命令的话，被启动的程序继承本进程的环境，
	/// 自动更新后由安装程序拉起的实例里 Files 当场崩溃，双击此电脑、回收站没反应（Max 公司电脑上遇到，推断是继承了安装程序那条链上的环境）。
	/// 解析名认不出来的系统图标返回 null，只能在本进程里执行默认命令。
	/// </summary>
	static string? OpenPath(FenceItem item)
	{
		if (item.IsVirtual)
		{
			// 此电脑、回收站、控制面板等，解析名是 ::{CLSID}
			if (item.FullPath.StartsWith("::", StringComparison.Ordinal))
			{
				return "shell:" + item.FullPath;
			}
			// 用户文件夹、OneDrive 等，解析名是真实路径
			if (!Path.IsPathFullyQualified(item.FullPath))
			{
				return null;
			}
		}
		// 明确目录路径，避免 Shell 给无扩展名的文件夹补上 .lnk 后打开同名快捷方式。
		return item.IsFolder && !Path.EndsInDirectorySeparator(item.FullPath)
				? item.FullPath + Path.DirectorySeparatorChar
				: item.FullPath;
	}

	/// <summary>
	/// 在本进程里执行默认命令，只用于解析名认不出来、没法交给资源管理器的系统图标。
	/// </summary>
	static void OpenVirtual(IntPtr hwnd, FenceItem item, bool desktop)
	{
		try
		{
			using var set = CreateItemSet([item], desktop);
			if (set != null)
			{
				ShellContextMenu.InvokeDefault(hwnd, set, NativeMethods.GetCursorPos());
			}
		}
		catch (Exception ex)
		{
			Log.Warn($"打开失败：{item.FullPath}", ex);
		}
	}

	public static void ShowContextMenu(IntPtr hwnd, IReadOnlyList<FenceItem> items, bool desktop, POINT point, IReadOnlyList<ExtraMenuItem> extras,
			Func<string, bool> handleVerb)
	{
		using var set = CreateItemSet(items, desktop);
		if (set != null)
		{
			ShellContextMenu.Show(hwnd, set, point, extras, handleVerb);
		}
	}

	/// <summary>
	/// 打开属性对话框（Alt+Enter）。
	/// </summary>
	public static void ShowProperties(IntPtr hwnd, IReadOnlyList<FenceItem> items, bool desktop)
	{
		try
		{
			using var set = CreateItemSet(items, desktop);
			if (set != null)
			{
				ShellContextMenu.InvokeVerb(hwnd, set, "properties");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("打开属性失败", ex);
		}
	}

	public static void Delete(IntPtr hwnd, IEnumerable<FenceItem> items, bool permanent)
	{
		var list = items.ToList();
		var paths = list.Where(i => !i.IsVirtual).Select(i => i.FullPath).ToList();
		// 此电脑、控制面板这类系统图标交给它们自己的「删除」命令，效果是从桌面移除图标，与在资源管理器里删除一致。
		// 用户文件夹等解析名是真实路径的系统图标不经键盘删除（可以用右键菜单），以免误伤整个文件夹
		var shellItems = list.Where(i => i.IsVirtual && i.CanDelete && i.FullPath.StartsWith("::", StringComparison.Ordinal)).ToList();
		bool mixed = paths.Count > 0 && shellItems.Count > 0;
		if (mixed)
		{
			// 系统的文件删除确认框只统计真实文件；混选时先确认完整范围，再分别执行两类操作
			var fileAction = permanent ? "被永久删除，无法从回收站恢复" : "被移入回收站";
			var message = $"确定删除这 {paths.Count + shellItems.Count} 项吗？\n\n"
					+ $"• {paths.Count} 个文件或文件夹将{fileAction}。\n"
					+ $"• {shellItems.Count} 个系统图标仅从桌面移除，系统功能不受影响。";
			if (MessageDialog.Show("删除多个项目", message, "删除", "取消") != 0)
			{
				return;
			}
		}
		if (paths.Count > 0 && !ShellFileOps.Delete(hwnd, paths, !permanent, confirmed: mixed))
		{
			// 用户取消或文件删除失败后，不能继续移除一起选中的系统图标
			return;
		}
		if (shellItems.Count == 0)
		{
			return;
		}
		try
		{
			using var set = CreateItemSet(shellItems, true);
			if (set != null)
			{
				ShellContextMenu.InvokeVerb(hwnd, set, "delete");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("删除系统图标失败", ex);
		}
	}

	/// <summary>
	/// 剪贴板里被剪切（而不是复制）的文件，用于把它们显示成半透明；不是剪切时返回空集合。
	/// </summary>
	public static HashSet<string> GetCutPaths()
	{
		var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		try
		{
			if (Clipboard.ContainsFileDropList()
					&& Clipboard.GetData("Preferred DropEffect") is MemoryStream stream
					&& stream.Length >= 4
					&& (BitConverter.ToInt32(stream.ToArray(), 0) & 2) != 0)
			{
				foreach (var file in Clipboard.GetFileDropList())
				{
					if (file != null)
					{
						result.Add(file);
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("读取剪贴板失败", ex);
		}
		return result;
	}

	public static void CopyToClipboard(IEnumerable<FenceItem> items, bool cut)
	{
		var paths = items.Where(i => !i.IsVirtual).Select(i => i.FullPath).ToArray();
		if (paths.Length == 0)
		{
			return;
		}
		try
		{
			// 资源管理器的约定：剪切为 DROPEFFECT_MOVE(2)，复制为 COPY|LINK(5)
			int effect = cut ? 2 : 5;
			// 同一文件夹里的项目放资源管理器同款的 Shell 数据对象：粘贴回原文件夹时，资源管理器据此自动命名为「- 副本」；
			// 只放路径列表时它会报「源文件名和目标文件名相同」（实测）。跨文件夹的选择无法合成一个 Shell 数据对象，仍放路径列表
			bool sameFolder = paths.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
			using var set = sameFolder ? ShellItemSet.Create(paths) : null;
			if (set != null)
			{
				SetShellClipboard(set, effect);
				return;
			}
			var files = new StringCollection();
			files.AddRange(paths);
			var data = new DataObject();
			data.SetFileDropList(files);
			data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(effect)));
			Clipboard.SetDataObject(data, true);
		}
		catch (Exception ex)
		{
			Log.Warn("写入剪贴板失败", ex);
		}
	}

	/// <summary>
	/// 把 Shell 数据对象（与资源管理器 Ctrl+C 写入的相同）连同首选放置效果放上剪贴板，并立即渲染到剪贴板，本程序退出后仍可粘贴。
	/// </summary>
	static void SetShellClipboard(ShellItemSet set, int effect)
	{
		var dataPtr = set.GetUIObject(IntPtr.Zero, typeof(ComIDataObject).GUID);
		try
		{
			var data = (ComIDataObject)Marshal.GetObjectForIUnknown(dataPtr);
			var memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)sizeof(int));
			if (memory == IntPtr.Zero)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error());
			}
			Marshal.WriteInt32(GlobalLock(memory), effect);
			GlobalUnlock(memory);
			var format = new System.Runtime.InteropServices.ComTypes.FORMATETC
			{
				cfFormat = unchecked((short)DataFormats.GetDataFormat("Preferred DropEffect").Id),
				dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
				lindex = -1,
				tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
			};
			var medium = new System.Runtime.InteropServices.ComTypes.STGMEDIUM
			{
				tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
				unionmember = memory,
			};
			try
			{
				// fRelease 为 true：成功后内存归数据对象所有
				data.SetData(ref format, ref medium, true);
			}
			catch
			{
				GlobalFree(memory);
				throw;
			}
			Marshal.ThrowExceptionForHR(OleSetClipboard(dataPtr));
			Marshal.ThrowExceptionForHR(OleFlushClipboard());
		}
		finally
		{
			Marshal.Release(dataPtr);
		}
	}

	/// <summary>
	/// 把剪贴板中的文件粘贴到文件夹，返回粘贴后预期出现的路径（重名改名时可能不准）。
	/// </summary>
	public static List<string> Paste(IntPtr hwnd, string folder)
	{
		try
		{
			if (!Clipboard.ContainsFileDropList())
			{
				return [];
			}
			var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
			bool cut = Clipboard.GetData("Preferred DropEffect") is MemoryStream stream
					&& stream.Length >= 4
					&& (BitConverter.ToInt32(stream.ToArray(), 0) & 2) != 0;
			if (!cut)
			{
				ShellFileOps.Copy(hwnd, files, folder);
			}
			else if (ShellFileOps.Move(hwnd, files, folder))
			{
				Clipboard.Clear();
			}
			return files.Select(f => Path.Combine(folder, Path.GetFileName(f.TrimEnd('\\')))).ToList();
		}
		catch (Exception ex)
		{
			Log.Warn("粘贴失败", ex);
			return [];
		}
	}

	public static bool ClipboardHasFiles()
	{
		try
		{
			return Clipboard.ContainsFileDropList();
		}
		catch (Exception)
		{
			return false;
		}
	}

	/// <summary>
	/// 按用户输入的新显示名改名，返回新的完整路径；没有改动、名称不合法或改名失败时返回 null。
	/// 系统图标（如此电脑）用 Shell 改显示名，完整解析名不变。
	/// </summary>
	public static string? Rename(IntPtr hwnd, FenceItem item, string input)
	{
		var newName = input.Trim();
		if (!item.CanRename || newName.Length == 0 || newName == item.DisplayName)
		{
			return null;
		}
		if (item.IsVirtual)
		{
			try
			{
				using var set = CreateItemSet([item], true);
				return set?.SetName(hwnd, newName) == true ? item.FullPath : null;
			}
			catch (Exception ex)
			{
				Log.Warn($"重命名系统图标失败：{item.FullPath}", ex);
				return null;
			}
		}
		var target = newName;
		var extension = Path.GetExtension(item.FileName);
		// 显示名省略了扩展名（快捷方式，或系统设置为隐藏已知扩展名）时保留原扩展名
		if (!item.IsFolder && extension.Length > 0 && !item.DisplayName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
		{
			target += extension;
		}
		if (target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
		{
			MessageDialog.Show("重命名", "文件名不能包含下列任何字符：\n\\ / : * ? \" < > |", "确定");
			return null;
		}
		var directory = Path.GetDirectoryName(item.FullPath);
		if (directory == null)
		{
			return null;
		}
		var path = Path.Combine(directory, target);
		return ShellFileOps.Rename(hwnd, item.FullPath, path) ? path : null;
	}

	/// <summary>
	/// 拖入时的动作，与资源管理器一致：默认按 preferMove 移动或复制；Ctrl 复制、Shift 移动、Alt（或 Ctrl+Shift）创建快捷方式。
	/// </summary>
	public static DragDropEffects ChooseDropEffect(DragEventArgs e, bool preferMove)
	{
		var keys = e.KeyStates;
		bool ctrl = keys.HasFlag(DragDropKeyStates.ControlKey);
		bool shift = keys.HasFlag(DragDropKeyStates.ShiftKey);
		bool alt = keys.HasFlag(DragDropKeyStates.AltKey);
		DragDropEffects wanted;
		if (alt || (ctrl && shift))
		{
			wanted = DragDropEffects.Link;
		}
		else if (ctrl)
		{
			wanted = DragDropEffects.Copy;
		}
		else if (shift)
		{
			wanted = DragDropEffects.Move;
		}
		else
		{
			wanted = preferMove ? DragDropEffects.Move : DragDropEffects.Copy;
		}
		if ((e.AllowedEffects & wanted) != 0)
		{
			return wanted;
		}
		foreach (var fallback in new[] { DragDropEffects.Move, DragDropEffects.Copy, DragDropEffects.Link })
		{
			if ((e.AllowedEffects & fallback) != 0)
			{
				return fallback;
			}
		}
		return DragDropEffects.None;
	}

	/// <summary>
	/// 把文件移动、复制到文件夹，或在其中创建快捷方式；返回操作后预期出现的路径。
	/// </summary>
	public static List<string> Transfer(IntPtr hwnd, IReadOnlyList<string> paths, string folder, DragDropEffects effect)
	{
		try
		{
			if (effect == DragDropEffects.Link)
			{
				return ShellFileOps.CreateShortcuts(paths, folder);
			}
			if (effect == DragDropEffects.Move)
			{
				ShellFileOps.Move(hwnd, paths, folder);
			}
			else if (effect == DragDropEffects.Copy)
			{
				ShellFileOps.Copy(hwnd, paths, folder);
			}
			else
			{
				return [];
			}
			return paths.Select(p => Path.Combine(folder, Path.GetFileName(p.TrimEnd('\\')))).ToList();
		}
		catch (Exception ex)
		{
			Log.Error("拖放文件失败", ex);
			MessageDialog.Show("拖放失败", ex.Message, "确定");
			return [];
		}
	}

	/// <summary>
	/// 以 Shell 数据对象拖出项目，拖动期间登记为本程序的拖动。
	/// </summary>
	public static void DragOut(IntPtr hwnd, IReadOnlyList<FenceItem> items, bool desktop, object source, SHDRAGIMAGE? image)
	{
		var bitmap = image?.hbmpDragImage ?? IntPtr.Zero;
		try
		{
			using var set = CreateItemSet(items, desktop);
			if (set == null)
			{
				return;
			}
			// 位图交给拖放后由系统释放
			bitmap = IntPtr.Zero;
			var drag = new DesktopDrag(items.Select(i => i.FullPath).ToList(), items.Where(i => !i.IsVirtual).Select(i => i.FullPath).ToList(), desktop, source);
			DesktopDrag.Run(drag, () => ShellFileOps.DoDragDrop(hwnd, set, image));
		}
		catch (Exception ex)
		{
			Log.Warn("拖出文件失败", ex);
		}
		finally
		{
			if (bitmap != IntPtr.Zero)
			{
				DeleteObject(bitmap);
			}
		}
	}

	/// <summary>
	/// 按项目在界面上的实际样子（图标 + 名称，不含选中底色）生成拖动预览图，与原图标重合地跟随鼠标；
	/// 多选时在图标右上角标出数量。生成失败返回 null，由系统生成默认预览图。
	/// </summary>
	public static SHDRAGIMAGE? CreateDragImage(ListBoxItem? container, int count, double scale)
	{
		if (container == null
				|| FindDescendant<ContentPresenter>(container) is not ContentPresenter content
				|| content.ActualWidth <= 0
				|| content.ActualHeight <= 0)
		{
			return null;
		}
		var size = new Size(content.ActualWidth, content.ActualHeight);
		var visual = new DrawingVisual();
		using (var context = visual.RenderOpen())
		{
			var brush = new VisualBrush(content)
			{
				Viewbox = new Rect(size),
				ViewboxUnits = BrushMappingMode.Absolute,
			};
			context.DrawRectangle(brush, null, new Rect(size));
			if (count > 1 && FindDescendant<Image>(content) is Image icon)
			{
				DrawCountBadge(context, icon.TransformToAncestor(content).TransformBounds(new Rect(icon.RenderSize)), size, count, scale);
			}
		}
		var image = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
		image.Render(visual);
		var bitmap = CreateDragBitmap(image);
		if (bitmap == IntPtr.Zero)
		{
			return null;
		}
		var origin = content.PointToScreen(new Point());
		var cursor = NativeMethods.GetCursorPos();
		return new SHDRAGIMAGE
		{
			sizeDragImage = new SIZE(image.PixelWidth, image.PixelHeight),
			ptOffset = new POINT(Math.Clamp(cursor.X - (int)Math.Round(origin.X), 0, image.PixelWidth), Math.Clamp(cursor.Y - (int)Math.Round(origin.Y), 0, image.PixelHeight)),
			hbmpDragImage = bitmap,
			// 带 alpha 通道的位图不需要透明色
			crColorKey = 0xFFFFFFFF,
		};
	}

	static void DrawCountBadge(DrawingContext context, Rect icon, Size bounds, int count, double scale)
	{
		var text = new FormattedText(count.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
				new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 11, Brushes.White, scale);
		double height = 18;
		double width = Math.Max(height, text.Width + 10);
		// 徽标中心落在图标右上角，同时不超出预览图范围
		double x = Math.Clamp(icon.Right - width / 2, 0, Math.Max(0, bounds.Width - width));
		double y = Math.Clamp(icon.Top - height / 2, 0, Math.Max(0, bounds.Height - height));
		context.DrawRoundedRectangle(CountBadgeBrush, null, new Rect(x, y, width, height), height / 2, height / 2);
		context.DrawText(text, new Point(x + (width - text.Width) / 2, y + (height - text.Height) / 2));
	}

	/// <summary>
	/// 转成 32 位自上而下、预乘 alpha 的 DIB，这是拖放预览图要求的格式。
	/// </summary>
	static IntPtr CreateDragBitmap(BitmapSource source)
	{
		int width = source.PixelWidth;
		int height = source.PixelHeight;
		var info = new BITMAPINFO
		{
			bmiHeader = new BITMAPINFOHEADER
			{
				biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
				biWidth = width,
				biHeight = -height,
				biPlanes = 1,
				biBitCount = 32,
			},
		};
		var bitmap = CreateDIBSection(IntPtr.Zero, ref info, 0, out var bits, IntPtr.Zero, 0);
		if (bitmap != IntPtr.Zero)
		{
			source.CopyPixels(Int32Rect.Empty, bits, width * height * 4, width * 4);
		}
		return bitmap;
	}

	public static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
	{
		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
		{
			var child = VisualTreeHelper.GetChild(parent, i);
			if (child is T match)
			{
				return match;
			}
			var nested = FindDescendant<T>(child);
			if (nested != null)
			{
				return nested;
			}
		}
		return null;
	}

	public static T? FindChild<T>(DependencyObject parent, string name) where T : FrameworkElement
	{
		for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
		{
			var child = VisualTreeHelper.GetChild(parent, i);
			if (child is T match && match.Name == name)
			{
				return match;
			}
			var nested = FindChild<T>(child, name);
			if (nested != null)
			{
				return nested;
			}
		}
		return null;
	}

	/// <summary>
	/// 界面元素在屏幕上的范围（物理像素）。
	/// </summary>
	public static RECT ScreenRect(FrameworkElement element)
	{
		var topLeft = element.PointToScreen(new Point(0, 0));
		var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
		return new RECT((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y), (int)Math.Round(bottomRight.X), (int)Math.Round(bottomRight.Y));
	}

	public static bool IsInside<T>(object source) where T : DependencyObject
	{
		var current = source as DependencyObject;
		while (current != null)
		{
			if (current is T)
			{
				return true;
			}
			current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
		}
		return false;
	}
}
