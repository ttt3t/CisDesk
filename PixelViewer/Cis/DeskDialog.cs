using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using System;
using System.Linq;

namespace Carina.PixelViewer.Cis;

/// <summary>
/// Common presentation of the workbench's modal tasks.
/// </summary>
sealed class DeskDialog : Window
{
	internal readonly StackPanel Actions = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
	internal readonly StackPanel Body = new() { Spacing = 10 };
	internal readonly TextBlock Message = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#166766"), MaxHeight = 80 };

	internal DeskDialog(string title, int width = 590, int height = 430)
	{
		this.Title = title;
		this.Width = width;
		this.Height = height;
		this.MinWidth = Math.Min(width, 530);
		this.MinHeight = Math.Min(height, 340);
		this.WindowStartupLocation = WindowStartupLocation.CenterOwner;
		this.RequestedThemeVariant = ThemeVariant.Light;
		this.FontFamily = new("Microsoft YaHei UI, Segoe UI, sans-serif");
		this.FontSize = 13;
		this.Background = Brushes.White;
		var root = new DockPanel { Margin = new(21, 16) };
		var footer = new StackPanel { Spacing = 10, Margin = new(0, 12, 0, 0), Children = { this.Message, this.Actions } };
		DockPanel.SetDock(footer, Dock.Bottom);
		root.Children.Add(footer);
		var heading = new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 18, Margin = new(0, 0, 0, 14) };
		DockPanel.SetDock(heading, Dock.Top);
		root.Children.Add(heading);
		root.Children.Add(new ScrollViewer { Content = this.Body });
		this.Content = root;
		this.Action("取消", () => this.Close());
	}

	internal Button Action(string text, Action action, bool primary = false)
	{
		var button = new Button { Content = text, Padding = new(13, 7), CornerRadius = new(4) };
		if (primary)
		{
			button.Background = Brush.Parse("#006D68");
			button.Foreground = Brushes.White;
		}
		button.Click += (_, _) => action();
		this.Actions.Children.Add(button);
		return button;
	}

	internal static ComboBox Choice(string[] options, int selected = 0) => new()
	{
		ItemsSource = options, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch,
	};

	internal static StackPanel Field(string caption, Control control, double width = 178) => new()
	{
		Spacing = 4, Margin = new(0, 0, 10, 9), Width = width,
		Children = { new TextBlock { Text = caption, Foreground = Brush.Parse("#455970"), FontSize = 12 }, control },
	};

	internal static TextBlock Hint(string text) => new()
	{
		Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#48617A"), LineHeight = 22,
	};
}
