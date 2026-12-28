using Avalonia;
using Carina.PixelViewer.Cis;
using System;

namespace Cis.Desktop;

static class Program
{
	[STAThread]
	public static void Main(string[] args) => AppBuilder.Configure<DeskApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
