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
		var runs = window.Get<ComboBox>("Runs");
		runs.SelectedIndex = 2;
		await Task.Delay(300);
		var table = window.Get<DataGrid>("Grid");
		var row = table.ItemsSource.Cast<ResultRow>().Single(r => r.Name == "A2.raw");
		Check(row.Columns == 1 && row.Status == "FAIL", "Expected A2 to fail in A.");
		table.SelectedItem = row;
		await Task.Delay(300);
		var cell = table.GetVisualDescendants().OfType<DataGridCell>().FirstOrDefault(c =>
			c.DataContext == row && c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.TextDecorations is not null && t.Text == "1")
			&& c.TranslatePoint(default, window)?.X > 455 && c.TranslatePoint(default, window)?.X < 530);
		if (cell is not null)
		{
			var pos = cell.TranslatePoint(new Point(11, cell.Bounds.Height / 2), window)!.Value;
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
		Check(window.Get<TextBlock>("FileName").Text == (table.SelectedItem as ResultRow)?.Name, "Preview out of date.");
		window.Close();
		var reopened = new AnalysisWindow(null, project, output);
		reopened.Show();
		await Task.Delay(600);
		Check(reopened.SelectedRun == 2 && reopened.Get<DataGrid>("Grid").ItemsSource.Cast<ResultRow>().Count() == 9, "Project did not reopen.");
		reopened.Close();
		Console.WriteLine("UI checks passed. " + project);
	}
}
