using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MyDesktop.Core;
using MyDesktop.Native;
using static MyDesktop.Native.NativeMethods;

namespace MyDesktop.Views;

/// <summary>
/// 分区密码锁的密码对话框：解锁时输入密码，设置或修改时输入两遍新密码（修改、清除时先验证当前密码）。
/// 只经手密码校验串（见 Core/FenceLockPassword），明文不出这个窗口。
/// </summary>
internal partial class PasswordDialog : Window
{
	string? _stored;
	bool _askNew;
	string? _result;

	PasswordDialog()
	{
		InitializeComponent();
		var (work, scale) = GetMonitorWorkArea(MonitorFromPoint(NativeMethods.GetCursorPos(), MONITOR_DEFAULTTONEAREST));
		MaxHeight = work.Height / scale;
		Loaded += (_, _) =>
		{
			// 点的是分区（不抢前台），系统不让新窗口直接到前台，输入框拿不到键盘焦点、还要再点一下（Max 实测）：强制切到前台
			NativeMethods.ForceForegroundWindow(new WindowInteropHelper(this).Handle);
			Activate();
			(CurrentBox.Visibility == Visibility.Visible ? CurrentBox : NewBox).Focus();
			UpdateCapsLock();
		};
		Activated += (_, _) => UpdateCapsLock();
		PreviewKeyUp += (_, _) => UpdateCapsLock();
	}

	/// <summary>
	/// 验证密码：输对了返回 true，取消返回 false；输错了留在对话框里提示重输。
	/// </summary>
	public static bool Verify(string title, string message, string stored)
	{
		var dialog = Create(title, message, stored, askNew: false);
		dialog.ShowDialog();
		return dialog._result != null;
	}

	/// <summary>
	/// 设置新密码：stored 不为空时先验证当前密码。返回新密码的校验串，取消返回 null。
	/// </summary>
	public static string? AskNew(string title, string message, string? stored)
	{
		var dialog = Create(title, message, stored, askNew: true);
		dialog.ShowDialog();
		return dialog._result;
	}

	static PasswordDialog Create(string title, string message, string? stored, bool askNew)
	{
		var dialog = new PasswordDialog { Title = title, _stored = stored, _askNew = askNew };
		dialog.HeaderText.Text = title;
		dialog.MessageText.Text = message;
		dialog.MessageText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
		var current = stored != null ? Visibility.Visible : Visibility.Collapsed;
		dialog.CurrentLabel.Visibility = current;
		dialog.CurrentBox.Visibility = current;
		// 只验证时不显示「当前密码」这几个字，免得像是还有下一步
		if (!askNew)
		{
			dialog.CurrentLabel.Visibility = Visibility.Collapsed;
		}
		var fresh = askNew ? Visibility.Visible : Visibility.Collapsed;
		dialog.NewLabel.Visibility = fresh;
		dialog.NewBox.Visibility = fresh;
		dialog.ConfirmLabel.Visibility = fresh;
		dialog.ConfirmBox.Visibility = fresh;
		return dialog;
	}

	void OkButton_Click(object sender, RoutedEventArgs e)
	{
		if (_stored != null && !FenceLockPassword.Verify(CurrentBox.Password, _stored))
		{
			ShowError(_askNew ? "当前密码不对" : "密码不对，请重新输入", CurrentBox);
			Log.Info("分区密码锁：密码输错");
			return;
		}
		if (!_askNew)
		{
			_result = _stored;
			Close();
			return;
		}
		if (NewBox.Password.Length == 0)
		{
			ShowError("新密码不能为空", NewBox);
			return;
		}
		if (NewBox.Password != ConfirmBox.Password)
		{
			ShowError("两次输入的新密码不一样", ConfirmBox);
			return;
		}
		_result = FenceLockPassword.Hash(NewBox.Password);
		Close();
	}

	void UpdateCapsLock() => CapsLockText.Visibility = Keyboard.IsKeyToggled(Key.CapsLock) ? Visibility.Visible : Visibility.Collapsed;

	void ShowError(string text, PasswordBox box)
	{
		ErrorText.Text = text;
		ErrorText.Visibility = Visibility.Visible;
		box.Clear();
		box.Focus();
	}
}
