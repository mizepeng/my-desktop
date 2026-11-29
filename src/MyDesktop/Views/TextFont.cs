using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyDesktop.Views;

/// <summary>
/// 分区、桌面图标文字的字体和字号（设置 → 外观，两者分开设置）。
/// </summary>
internal static class TextFont
{
	public const double MinSize = 9;

	public const double MaxSize = 16;

	/// <summary>
	/// 系统「设置 → 辅助功能 → 文本大小」的比例（1～2.25）：和显示缩放是两回事，WPF 不会自动跟随，
	/// 开着「字号跟随系统文本大小」时由 FenceManager 读注册表设置，设置里的字号再乘上它；关着时为 1。
	/// </summary>
	public static double Scale { get; set; } = 1;

	/// <summary>
	/// 读系统的文本大小比例（HKCU\Software\Microsoft\Accessibility 的 TextScaleFactor，100～225，没有这个值时是 100）。
	/// </summary>
	public static double ReadSystemScale()
	{
		using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility");
		return key?.GetValue("TextScaleFactor") is int percent ? Math.Clamp(percent, 100, 225) / 100.0 : 1;
	}

	/// <summary>
	/// 给窗口指定字体和字号；没选字体时清掉，用系统界面字体（WPF 默认）。字号乘上系统文本大小的比例（Scale）。返回实际的字体和字号。
	/// </summary>
	public static (FontFamily Family, double Size) Apply(Window window, string? family, double size)
	{
		if (string.IsNullOrEmpty(family))
		{
			window.ClearValue(Control.FontFamilyProperty);
		}
		else
		{
			window.FontFamily = new FontFamily(family);
		}
		size = Math.Clamp(size, MinSize, MaxSize) * Scale;
		window.FontSize = size;
		return (window.FontFamily, size);
	}
}
