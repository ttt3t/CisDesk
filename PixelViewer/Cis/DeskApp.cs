using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using System.IO;

namespace Carina.PixelViewer.Cis;

/// <summary>
/// Standalone offline entry point. Uses the same analysis window as the viewer.
/// </summary>
public sealed class DeskApp : Application
{
	public override void Initialize()
	{
		this.Styles.Add(new FluentTheme());
		this.RequestedThemeVariant = ThemeVariant.Light;
	}

	public override void OnFrameworkInitializationCompleted()
	{
		if (this.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			var project = desktop.Args is [var folder, ..] && Directory.Exists(folder) ? folder : null;
			desktop.MainWindow = new AnalysisWindow(null, project);
		}
		base.OnFrameworkInitializationCompleted();
	}
}
