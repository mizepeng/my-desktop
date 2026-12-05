using System.Windows;
using System.Windows.Controls;
using MyDesktop.Native;
using static MyDesktop.Native.NativeMethods;

namespace MyDesktop.Views;

/// <summary>
/// 可自定义按钮文字的消息对话框（Win11 风格）。
/// </summary>
internal partial class MessageDialog : Window
{
	int _result = -1;

	MessageDialog()
	{
		InitializeComponent();
		// 没有 owner 时 CenterScreen 在鼠标所在显示器的工作区里居中、不管放不放得下；高度限制在这个工作区内，放不下时说明区域滚动，按钮始终在屏幕上
		var (work, scale) = GetMonitorWorkArea(MonitorFromPoint(NativeMethods.GetCursorPos(), MONITOR_DEFAULTTONEAREST));
		MaxHeight = work.Height / scale;
	}

	/// <summary>
	/// 显示对话框并返回被点击按钮的序号，直接关闭窗口返回 -1。
	/// 第一个按钮是主按钮（回车触发），最后一个按钮响应 Esc。
	/// </summary>
	public static int Show(string title, string message, params string[] buttons)
	{
		var dialog = Create(title, message, buttons);
		dialog.ShowDialog();
		return dialog._result;
	}

	static MessageDialog Create(string title, string message, string[] buttons)
	{
		var dialog = new MessageDialog { Title = title };
		dialog.HeaderText.Text = title;
		dialog.SetMessage(message);
		for (int i = 0; i < buttons.Length; i++)
		{
			int index = i;
			var button = new Button
			{
				Content = buttons[i],
				MinWidth = 96,
				Margin = new Thickness(8, 0, 0, 0),
				IsDefault = i == 0,
				IsCancel = i == buttons.Length - 1,
			};
			if (i == 0)
			{
				button.SetResourceReference(StyleProperty, "AccentButtonStyle");
			}
			button.Click += (_, _) =>
			{
				dialog._result = index;
				dialog.Close();
			};
			dialog.ButtonPanel.Children.Add(button);
		}
		return dialog;
	}

	/// <summary>
	/// 按行排出说明：空行是段落间距；以「• 」开头的行是列表项，圆点单独一列，文字折行后和第一行对齐（悬挂缩进），
	/// 不像整段文字那样折行后从行首开始。
	/// </summary>
	/// <summary>
	/// 说明里单独一行写这个，显示成一条分隔线（更新内容里新增功能、功能改进、问题修复之间用，见 Updater.FormatNotes）。
	/// 以「# 」开头的行显示成大一号的小标题（隔了几个版本时每一版的版本号），以「## 」开头的行显示成小标题（每类更新的标题）。
	/// </summary>
	public const string Separator = "---";

	void SetMessage(string message) => FillMessage(MessagePanel, message);

	/// <summary>
	/// 按上面的规则把说明排进 panel（设置「关于」页的更新内容也用它，和对话框里排版一致）。
	/// </summary>
	public static void FillMessage(Panel panel, string message)
	{
		panel.Children.Clear();
		bool gap = false;
		foreach (var line in message.Replace("\r", string.Empty).Split('\n'))
		{
			if (line.Trim().Length == 0)
			{
				gap = panel.Children.Count > 0;
				continue;
			}
			if (line == Separator)
			{
				var rule = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 8) };
				rule.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
				panel.Children.Add(rule);
				gap = false;
				continue;
			}
			if (line.StartsWith("# ", StringComparison.Ordinal) || line.StartsWith("## ", StringComparison.Ordinal))
			{
				bool major = line[1] == ' ';
				var title = Line(line[(major ? 2 : 3)..], new Thickness(0, gap ? 12 : 0, 0, 4));
				title.FontWeight = FontWeights.SemiBold;
				if (major)
				{
					title.FontSize = 16;
				}
				panel.Children.Add(title);
				gap = false;
				continue;
			}
			var margin = new Thickness(0, gap ? 12 : 0, 0, 0);
			gap = false;
			if (line.StartsWith("• ", StringComparison.Ordinal))
			{
				var item = new Grid { Margin = margin };
				item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
				item.ColumnDefinitions.Add(new ColumnDefinition());
				item.Children.Add(Line("•", new Thickness(0, 0, 8, 0)));
				var text = Line(line[2..], default);
				Grid.SetColumn(text, 1);
				item.Children.Add(text);
				panel.Children.Add(item);
			}
			else
			{
				panel.Children.Add(Line(line, margin));
			}
		}
	}

	static TextBlock Line(string text, Thickness margin) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 21, Margin = margin };
}
