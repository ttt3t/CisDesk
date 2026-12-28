using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Carina.PixelViewer.Cis;
using Cis.Core;
using Cis.Storage;

namespace Cis.UiTests;

static class Program
{
	static void Check(bool ok, string reason)
	{
		if (!ok)
			throw new InvalidOperationException(reason);
	}

	[STAThread]
	public static int Main(string[] args)
	{
		var artifacts = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts");
		Directory.CreateDirectory(artifacts);
		using var end = new CancellationTokenSource(TimeSpan.FromMinutes(2));
		var success = false;
		AppBuilder.Configure<DeskApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
			.SetupWithoutStarting();
		Dispatcher.UIThread.Post(async () =>
		{
			try
			{
				await VerifyAsync(artifacts);
				success = true;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine(ex);
			}
			finally
			{
				end.Cancel();
			}
		});
		Dispatcher.UIThread.MainLoop(end.Token);
		return success ? 0 : 1;
	}

	static async Task VerifyAsync(string output)
	{
		var project = Path.Combine(output, Guid.NewGuid().ToString("N"));
		var window = new AnalysisWindow(null, settingsPath: output);
		async Task ShotAsync(Window view, string name)
		{
			await Task.Delay(300);
			using var image = view.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame.");
			image.Save(Path.Combine(output, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
		}
		window.Show();
		await ShotAsync(window, "home");
		await window.CreateDemoAsync(project);
		await Task.Delay(550);
		await ShotAsync(window, "results");
		var catalog = window.Project!;
		Check(catalog.Runs().Count == 2, "Expected the A and B runs.");
		var tabs = window.Get<TabControl>("Details");
		window.Get<CheckBox>("Dual").IsChecked = true;
		tabs.SelectedIndex = 3;
		await ShotAsync(window, "comparison");
		Check(window.Get<ListBox>("Changes").ItemCount > 0, "Missing A/B details");
		window.Get<CheckBox>("Dual").IsChecked = false;
		tabs.SelectedIndex = 5;
		await ShotAsync(window, "profile");
		Check(window.Get<SignalPlot>("ProfilePlot").Values.Length == 4, "Missing CFA curves.");
		tabs.SelectedIndex = 6;
		await ShotAsync(window, "map");
		Check(window.Get<Grid>("Heatmap").Children.Count == 9, "Missing 3x3 regions");
		tabs.SelectedIndex = 0;
		window.Get<Button>("Recognize").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		await Task.Delay(700);
		var recognition = window.OwnedWindows.OfType<DeskDialog>().Single();
		await ShotAsync(recognition, "recognition");
		Check(recognition.GetVisualDescendants().OfType<FrameCanvas>().Any(), "Group preview did not render.");
		recognition.Close(false);
		var runs = window.Get<ComboBox>("Runs");
		runs.SelectedIndex = 2;
		await Task.Delay(300);
		var table = window.Get<DataGrid>("Grid");
		var row = table.ItemsSource.Cast<ResultRow>().Single(r => r.Name == "A2.raw");
		Check(row.Columns == 1 && row.Status == "FAIL", "Expected A2 to fail in A.");
		table.SelectedItem = row;
		await Task.Delay(300);
		table.ScrollIntoView(row, table.Columns.First(c => c.Tag as string == "RawColumns"));
		await Task.Delay(120);
		var cell = table.GetVisualDescendants().OfType<DataGridCell>().FirstOrDefault(c =>
			c.DataContext == row && c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.TextDecorations is not null && t.Text == "1" && t.Tag as string == "RawColumns"));
		if (cell is not null)
		{
			var pos = cell.TranslatePoint(new Point(cell.Bounds.Width - 13, cell.Bounds.Height / 2), window)!.Value;
			window.MouseDown(pos, MouseButton.Left);
			window.MouseUp(pos, MouseButton.Left);
		}
		await Task.Delay(500);
		Console.WriteLine("Pointer selection " + window.Get<TextBlock>("PixelInfo").Text);
		Check(window.Get<FrameCanvas>("CanvasB").X == 62, "Column click did not select x=62.");
		await window.JumpAsync(row, 2);
		await ShotAsync(window, "A2");
		Check(window.Get<FrameCanvas>("CanvasB").X == 62, "Column not selected.");
		Check(window.Get<TextBlock>("PixelInfo").Text?.Contains("64/64") == true, "Column count missing.");
		await window.OpenFullAsync();
		await ShotAsync(window, "large");
		var canvas = window.Get<FrameCanvas>("CanvasB");
		canvas.Focus();
		canvas.OneToOne();
		Check(Math.Abs(canvas.PhysicalScale - 1) < .0001, "Incorrect 1:1 scale");
		canvas.Locate(62,32,12);
		var scale = canvas.PhysicalScale;
		var original = canvas.Data;
		var initial = canvas.Buffer;
		void Press(PhysicalKey key)
		{
			window.KeyPressQwerty(key, RawInputModifiers.None);
			window.KeyReleaseQwerty(key, RawInputModifiers.None);
		}
		Check(!canvas.HideMarks, "Expected markers on defect entry.");
		window.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.None);
		Check(canvas.HideMarks, "H must suppress marks.");
		await ShotAsync(window, "hidden");
		window.KeyReleaseQwerty(PhysicalKey.H, RawInputModifiers.None);
		Check(!canvas.HideMarks, "H release did not restore preference.");
		Press(PhysicalKey.M);
		Press(PhysicalKey.H);
		Check(canvas.HideMarks && canvas.Buffer == initial, "Overlay toggle changed the base image.");
		var seen = new HashSet<(bool, bool, bool)>();
		for (var n = 0; n < 8; ++n)
		{
			seen.Add((!canvas.HideMarks,window.Get<CheckBox>("Color").IsChecked == true,window.Get<CheckBox>("Demosaic").IsChecked == true));
			Press(n % 2 == 0 ? PhysicalKey.M : n % 4 == 1 ? PhysicalKey.C : PhysicalKey.D);
			await Task.Delay(90);
			Check(canvas.Data == original && canvas.PhysicalScale == scale && canvas.X == 62, "Switching modes moved the view.");
		}
		Check(seen.Count == 8, "Not all eight states reachable");
		canvas.Export(Path.Combine(output,"clean.png"),false);
		canvas.Export(Path.Combine(output,"marked.png"),true);
		Check(!File.ReadAllBytes(Path.Combine(output,"clean.png")).SequenceEqual(File.ReadAllBytes(Path.Combine(output,"marked.png"))), "Overlay export does not differ.");
		await window.OpenFullAsync();
		window.Get<CheckBox>("Demosaic").IsChecked = false;
		table.SelectedItem = table.ItemsSource.Cast<ResultRow>().First(r => r.Name == "wall.jpg");
		await Task.Delay(350);
		Check(!window.Get<CheckBox>("Demosaic").IsEnabled, "JPEG must not expose CFA.");
		table.SelectedItem = table.ItemsSource.Cast<ResultRow>().First(r => r.Name == "ref.png");
		await Task.Delay(350);
		Check(!window.Get<CheckBox>("Color").IsEnabled && canvas.Data?.Bits == 16, "Gray16 controls");
		table.SelectedItem = row;
		await Task.Delay(350);
		Check(window.Get<CheckBox>("Demosaic").IsChecked == false && canvas.HideMarks, "RAW preference lost");
		var recipe = Recipe.Parse(catalog.Runs().Last().Json);
		var editor = new RecipeEditor(recipe, null, row, "选中行");
		var editing = editor.ShowAsync(window);
		await ShotAsync(editor.Window, "recipe");
		var settings = editor.Window.GetVisualDescendants().OfType<TabControl>().Single();
		settings.SelectedIndex = 1;
		await ShotAsync(editor.Window, "thresholds");
		settings.SelectedIndex = 3;
		await ShotAsync(editor.Window, "limits");
		var button = editor.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "保存草稿");
		button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		await Task.Delay(100);
		Check(editing.IsCompleted, "Recipe validation failed.");
		var saved = (await editing).Recipe!;
		Check(saved.MeasurementKey(true) == recipe.MeasurementKey(true), "Recipe changed on save. " + saved.Serialize() + " vs " + recipe.Serialize());
		for (var i = 0; i < 8; ++i)
			table.SelectedIndex = i;
		await Task.Delay(500);
		Check(window.Get<TextBlock>("FileName").Text!.EndsWith(((ResultRow)table.SelectedItem!).Name), "Preview out of date.");
		var input = table.GetVisualDescendants().OfType<TextBox>().First(c => c.Name == "FilterRg");
		input.Focus();
		input.Text = ">5";
		await Task.Delay(620);
		Check(!table.ItemsSource.Cast<ResultRow>().Any() && canvas.Data == null, "Empty result did not clear the preview.");
		input.Text = "0.79..0.8";
		await Task.Delay(520);
		Check(table.ItemsSource.Cast<ResultRow>().Any(), "Header range input did not apply.");
		var count = table.ItemsSource.Cast<ResultRow>().Count();
		input.Text = "1..0";
		await Task.Delay(520);
		Check(table.ItemsSource.Cast<ResultRow>().Count()==count, "Invalid input discarded previous query.");
		window.Close();
		var reopened = new AnalysisWindow(null, project, output);
		reopened.Show();
		await Task.Delay(600);
		Check(reopened.SelectedRun == 2 && reopened.Get<DataGrid>("Grid").ItemsSource.Cast<ResultRow>().Count() == 9, "Project did not reopen.");
		reopened.Close();
		// No template, no scene tokens. Read the actual scan, filter it and override its boundary.
		var folder = Directory.CreateDirectory(Path.Combine(output, "mean-" + Guid.NewGuid().ToString("N"))).FullName;
		var samples = Directory.CreateDirectory(Path.Combine(folder,"images")).FullName;
		foreach (var mean in new[] { 64, 512, 1022 })
		{
			var data = new byte[96 * 64 * 2];
			for (var i = 0; i < data.Length / 2; ++i)
				System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), (ushort)(mean + (i % 2 == 0 ? -1 : 1)));
			File.WriteAllBytes(Path.Combine(samples, $"sample_{mean}_96x64_RAW10_LE.raw"), data);
		}
		var automatic = new AnalysisWindow(null, settingsPath: folder, inputs: [ samples ]);
		automatic.Show();
		var autoGrid = automatic.Get<DataGrid>("Grid");
		for (var i = 0; i < 100 && (autoGrid.ItemsSource?.Cast<ResultRow>().Count(r => r.ScanMean != null) != 3 || automatic.Get<FrameCanvas>("CanvasB").Data is null); ++i)
			await Task.Delay(80);
		await ShotAsync(automatic,"mean-index");
		Check(autoGrid.ItemsSource!.Cast<ResultRow>().Count(r => r.SceneGroup == "Dark") == 1, "Automatic scene grouping failed.");
		Check(automatic.Get<FrameCanvas>("CanvasB").Data?.Width == 96, "No automatic preview.");
		automatic.Get<Button>("AutoDetect").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		await Task.Delay(300);
		var meanDialog = automatic.OwnedWindows.OfType<DeskDialog>().Single();
		await ShotAsync(meanDialog,"mean-options");
		meanDialog.GetVisualDescendants().OfType<TextBox>().Single(t => t.PlaceholderText == "自动").Text = "600";
		meanDialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "保存并重新识别")
			.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		await Task.Delay(700);
		Check(autoGrid.ItemsSource!.Cast<ResultRow>().Count(r => r.SceneGroup == "Dark") == 2, "Manual mean cutoff not applied.");
		Check(automatic.Project!.Runs().Count == 0, "Recognition should not publish grades.");
		automatic.Close();
		Console.WriteLine("UI checks passed. " + project);
	}
}
