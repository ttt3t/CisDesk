using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using System;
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
			var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CisDesk");
			AppDomain.CurrentDomain.UnhandledException += (_,e) =>
				DeskLog.Write(settings,"未处理异常",0,error:e.ExceptionObject as Exception);
			var project = desktop.Args is [var folder, ..] && File.Exists(Path.Combine(folder, "catalog.sqlite")) ? folder : null;
			desktop.MainWindow = new AnalysisWindow(null, project, inputs: project is null ? desktop.Args : null);
		}
		base.OnFrameworkInitializationCompleted();
	}
}
