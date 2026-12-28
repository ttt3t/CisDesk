using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Controls.Primitives;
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
				await VerifyAsync(artifacts, args.ElementAtOrDefault(1));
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

	static async Task VerifyAsync(string output, string? folderToInspect)
	{
		var project = Path.Combine(output, Guid.NewGuid().ToString("N"));
		var window = new AnalysisWindow(null, settingsPath: output);
		async Task ShotAsync(Window view, string name)
		{
			await Task.Delay(300);
			using var image = view.CaptureRenderedFrame() ?? throw new InvalidOperationException("No rendered frame.");
			image.Save(Path.Combine(output, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
		}
		async Task<StackPanel> FilterAsync(AnalysisWindow owner, string key)
		{
			var grid = owner.Get<DataGrid>("Grid");
			var column = grid.Columns.Single(c => c.Tag as string == key);
			if (grid.SelectedItem is { } item)
				grid.ScrollIntoView(item, column);
			await Task.Delay(230);
			var header = grid.GetVisualDescendants().OfType<DataGridColumnHeader>().Single(h => h.Content == column.Header);
			var point = header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), owner)!.Value;
			owner.MouseDown(point, MouseButton.Right);
			owner.MouseUp(point, MouseButton.Right);
			await Task.Delay(350);
			var flyout = FlyoutBase.GetAttachedFlyout(header) as Flyout;
			Check(flyout?.IsOpen == true, "No right-click popup for " + key);
			return (StackPanel)flyout!.Content!;
		}
		static void Click(Control parent, string name) => parent.GetVisualDescendants().OfType<Button>()
			.Single(b => b.Content as string == name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

		if (folderToInspect is not null)
		{
			window.Width = 1120;
			window.Height = 720;
			window.Show();
			await Task.Delay(400);
			await ShotAsync(window, "recent-projects");
			Console.WriteLine($"Recent projects: {window.Get<ListBox>("RecentProjects").ItemCount}");
			window.Close();
			var inspection = new AnalysisWindow(null, settingsPath: output) { Width = 1920, Height = 1080 };
			inspection.Show();
			await inspection.OpenInputsAsync([ folderToInspect ]);
			await Task.Delay(4200);
			await ShotAsync(inspection, "folder-1080");
			var files = inspection.Get<DataGrid>("Grid");
			var entry = files.ItemsSource.Cast<ResultRow>().First();
			foreach (var dpi in new[] { 1d, 1.25, 1.5 })
			{
				inspection.SetRenderScaling(dpi);
				await Task.Delay(300);
				var extension = files.GetVisualDescendants().OfType<DataGridColumnHeader>()
					.Single(h => h.Content is TextBlock { Tag: "Extension" });
				foreach (var header in files.GetVisualDescendants().OfType<DataGridColumnHeader>())
				{
					if (header.Content is not TextBlock title || !header.IsVisible || title.Bounds.Width == 0)
						continue;
					var probe = new TextBlock { FontFamily = title.FontFamily, FontSize = title.FontSize, FontWeight = title.FontWeight, Text = title.Text };
					probe.Measure(Size.Infinity);
					Check(title.Bounds.Width + 1 >= probe.DesiredSize.Width, $"Clipped {title.Text} at {dpi:P0} ({title.Bounds.Width} / {probe.DesiredSize.Width})");
				}
				Console.WriteLine($"Extension at {dpi:P0} width={extension.Bounds.Width:F1} label={((TextBlock)extension.Content!).Bounds.Width:F1}");
				await ShotAsync(inspection, $"header-{dpi}");
				var wide = files.Columns[0].ActualWidth;
				var originalHeight = files.GetVisualDescendants().OfType<DataGridRow>().First(r => r.DataContext is ResultRow).Bounds.Height;
				files.Columns[0].Width = new DataGridLength(68);
				await ShotAsync(inspection, $"narrow-{dpi}");
				var visibleRows = files.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.DataContext is ResultRow && r.IsVisible).ToArray();
				var heights = visibleRows.Select(r => r.Bounds.Height).Distinct().ToArray();
				Console.WriteLine($"Narrow column at {dpi:P0}: {files.Columns[0].ActualWidth:F1}, {visibleRows.Length} rows, heights {string.Join(", ", heights)}");
				Check(files.Columns[0].ActualWidth < 72 && heights.Length > 0 && heights.All(h => Math.Abs(h - originalHeight) < 0.01 && Math.Abs(h - 23) <= 1),
					"Shrinking the name column changed row height.");
				files.Columns[0].Width = new DataGridLength(wide);
			}
			inspection.SetRenderScaling(1);
			var extensionPanel = await FilterAsync(inspection, "Extension");
			extensionPanel.GetVisualDescendants().OfType<CheckBox>().First().IsChecked = true;
			Click(extensionPanel, "应用");
			await Task.Delay(350);
			var titleBox = files.GetVisualDescendants().OfType<DataGridColumnHeader>().Single(h => h.Content is TextBlock { Tag: "Extension" });
			var click = titleBox.TranslatePoint(new Point(titleBox.Bounds.Width / 2, titleBox.Bounds.Height / 2), inspection)!.Value;
			inspection.MouseDown(click, MouseButton.Left);
			inspection.MouseUp(click, MouseButton.Left);
			await ShotAsync(inspection, "sorted-filter");
			var decorated = (TextBlock)titleBox.Content!;
			Check(decorated.Text == "扩展名↑ •" && decorated.Bounds.Width >= decorated.TextLayout.Width, "Missing or clipped header decoration");
			var labels = files.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Tag as string == "FileName" && t.DataContext is ResultRow).ToArray();
			Check(labels.All(t => t.Text == ((ResultRow)t.DataContext!).Name), "Filename text was shortened.");
			Console.WriteLine($"Visible names: {labels.Length}, first row height: {labels.First().FindAncestorOfType<DataGridRow>()!.Bounds.Height}");
			Console.WriteLine($"Folder: {files.ItemsSource.Cast<ResultRow>().Count()} files, {entry.Size} · {entry.Bits} bit, name column {files.Columns[0].ActualWidth}");
			inspection.Width = 1120;
			inspection.Height = 720;
			await ShotAsync(inspection, "folder-small");
			inspection.Width = 1920;
			inspection.Height = 1080;
			inspection.Get<Button>("Recognize").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
			await Task.Delay(1800);
			var grouping = inspection.OwnedWindows.OfType<DeskDialog>().Single();
			await ShotAsync(grouping, "folder-group");
			grouping.Close();
			var menu = await FilterAsync(inspection, "SceneGroup");
			using var popupImage = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(menu.Bounds.Size, 1));
			popupImage.Render(menu);
			popupImage.Save(Path.Combine(output, "scene-filter.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
			inspection.Close();
			return;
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
		var mergedTabs = recognition.GetVisualDescendants().OfType<TabControl>().Single();
		Check(mergedTabs.ItemCount == 7 && mergedTabs.SelectedIndex == 0, "Missing group tab in recipe editor.");
		Click(recognition, "填入解析页");
		await ShotAsync(recognition, "group-layout");
		Check(mergedTabs.SelectedIndex == 1 && recognition.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text == "96"), "Failed to transfer selected layout.");
		recognition.Close();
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
		var editor = new RecipeEditor(recipe, null, row);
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
		async Task FilterRatioAsync(string text)
		{
			var panel = await FilterAsync(window, "Rg");
			var box = panel.GetVisualDescendants().OfType<TextBox>().Single(c => c.Name == "FilterRg");
			box.Text = text;
			Click(panel, "应用");
			await Task.Delay(420);
		}
		await FilterRatioAsync(">5");
		Check(!table.ItemsSource.Cast<ResultRow>().Any() && canvas.Data == null, "Empty result did not clear the preview.");
		await FilterRatioAsync("0.79..0.8");
		Check(table.ItemsSource.Cast<ResultRow>().Any(), "Header range input did not apply.");
		var count = table.ItemsSource.Cast<ResultRow>().Count();
		await FilterRatioAsync("1..0");
		Check(table.ItemsSource.Cast<ResultRow>().Count() == count, "Invalid input discarded previous query.");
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
		var child = Directory.CreateDirectory(Path.Combine(samples, "nested")).FullName;
		var longName = "晶圆_" + new string('W', 142) + "_96x64_RAW10_LE.raw";
		File.Move(Path.Combine(samples, "sample_64_96x64_RAW10_LE.raw"), Path.Combine(child, longName));
		File.WriteAllText(Path.Combine(child, "notes.txt"), "not an image");
		var automatic = new AnalysisWindow(null, settingsPath: folder, inputs: [ samples ]);
		automatic.Show();
		var autoGrid = automatic.Get<DataGrid>("Grid");
		for (var i = 0; i < 100 && (autoGrid.ItemsSource?.Cast<ResultRow>().Count(r => r.ScanMean != null) != 3 || automatic.Get<FrameCanvas>("CanvasB").Data is null); ++i)
			await Task.Delay(80);
		await ShotAsync(automatic,"mean-index");
		var nameCell = autoGrid.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Tag as string == "FileName" && t.Text == longName);
		Check(ToolTip.GetTip(nameCell) as string == ((ResultRow)nameCell.DataContext!).PathName, "Missing full path tooltip.");
		autoGrid.Columns[0].Width = new DataGridLength(68);
		await ShotAsync(automatic, "narrow-cells");
		var cells = autoGrid.GetVisualDescendants().OfType<DataGridCell>().Where(c => c.DataContext is ResultRow && c.IsVisible).ToArray();
		Check(cells.Length > 0 && cells.All(c => c.ClipToBounds && c.FindAncestorOfType<DataGridRow>()!.Bounds.Height == 23),
			"Narrow cells must keep the same row height.");
		var texts = cells.SelectMany(c => c.GetVisualDescendants().OfType<TextBlock>()).Where(t => t.Tag is string).ToArray();
		Check(texts.Any(t => t.Text == longName && t.Bounds.Width < 68) && texts.All(t => t.TextWrapping == Avalonia.Media.TextWrapping.NoWrap
			&& t.MaxLines == 1 && t.TextTrimming == Avalonia.Media.TextTrimming.None && t.TextLayout.TextLines.Count == 1),
			"Result cells must clip to a single line without shortening the source text.");
		Check(!File.Exists(Path.Combine(samples, "catalog.sqlite")), "Catalog written into the source folder.");
		var catalogPath = automatic.Project!.Folder;
		var scenePanel = await FilterAsync(automatic, "SceneGroup");
		scenePanel.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Tag as string == "Dark").IsChecked = true;
		Click(scenePanel, "应用");
		await ShotAsync(automatic, "filtered");
		Check(autoGrid.ItemsSource!.Cast<ResultRow>().Single().Name == longName, "Scene choices did not filter the full index.");
		automatic.Get<Button>("Reset").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		await Task.Delay(280);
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
		File.Copy(Path.Combine(AppContext.BaseDirectory, "Cis.Examples", "samples", "wall.jpg"), Path.Combine(child, "new.jpg"));
		var again = new AnalysisWindow(null, settingsPath: folder);
		again.Show();
		await Task.Delay(400);
		var history = again.Get<ListBox>("RecentProjects");
		Check(history.ItemCount == 1 && history.SelectedItem is ProjectHistory single && single.Folder == samples, "Duplicate recent or internal catalog shown.");
		history.GetVisualDescendants().OfType<ListBoxItem>().Single().Focus();
		again.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
		again.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
		for (var i = 0; i < 50 && again.Get<DataGrid>("Grid").ItemsSource?.Cast<ResultRow>().Count() != 4; ++i)
			await Task.Delay(80);
		Console.WriteLine($"Enter selection: {again.Title} {again.Get<TextBlock>("Status").Text}");
		Check(again.Project?.Folder == catalogPath && again.Get<DataGrid>("Grid").ItemsSource.Cast<ResultRow>().Count() == 4, "Reopen did not reuse the source catalog and scan for changes.");
		Check(again.Get<DataGrid>("Grid").ItemsSource.Cast<ResultRow>().Count(r => r.SceneGroup == "Dark") == 2, "Cutoff lost on reopen.");
		again.Get<Button>("Recognize").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		await Task.Delay(700);
		var settingsDialog = again.OwnedWindows.OfType<DeskDialog>().Single();
		Click(settingsDialog, "填入解析页");
		await Task.Delay(200);
		var cfa = settingsDialog.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Items.Contains("RGGB"));
		cfa.SelectedItem = "RGGB";
		Click(settingsDialog, "绑定解析到本组");
		await Task.Delay(750);
		var applied = again.Project!.Query(0, new()).Rows;
		Check(applied.Count(r => r.Raw && r.Template?.Contains("RGGB") == true) == 3 && applied.Single(r => !r.Raw).Template is null,
			"Binding missed the selected size group or affected JPEG.");
		again.Close();

		// Recover both the old one-line history and an older local source project.
		var offline = Path.Combine(folder, "offline");
		var legacy = Directory.CreateDirectory(Path.Combine(output, "legacy-" + Guid.NewGuid().ToString("N"))).FullName;
		File.WriteAllText(Path.Combine(legacy, "recent.txt"), offline);
		var oldCatalog = Directory.CreateDirectory(ProjectHistory.CatalogFolder(legacy, samples)).FullName;
		File.Copy(Path.Combine(catalogPath, "catalog.sqlite"), Path.Combine(oldCatalog, "catalog.sqlite"));
		var home = new AnalysisWindow(null, settingsPath: legacy);
		home.Show();
		await Task.Delay(500);
		var list = home.Get<ListBox>("RecentProjects");
		Check(list.ItemCount == 2 && list.SelectedIndex == 0, "Legacy folders were not recovered.");
		Click(home, "打开选中项目");
		await Task.Delay(100);
		Check(home.Project is null && home.Get<TextBlock>("RecentHint").Text!.Contains("不可用"), "Missing directory created an empty project.");
		var rows = list.GetVisualDescendants().OfType<ListBoxItem>().OrderBy(r => r.Bounds.Y).ToArray();
		var from = rows[0].TranslatePoint(new Point(52, 14), home)!.Value;
		var to = rows[1].TranslatePoint(new Point(52, 14), home)!.Value;
		home.MouseDown(from, MouseButton.Left);
		home.MouseMove(to, RawInputModifiers.LeftMouseButton);
		home.MouseUp(to, MouseButton.Left);
		await ShotAsync(home, "drag-select");
		Check(list.SelectedItem is ProjectHistory chosen && chosen.Folder == samples, "Drag selection did not follow the pointer.");
		home.MouseDown(to, MouseButton.Left);
		home.MouseUp(to, MouseButton.Left);
		home.MouseDown(to, MouseButton.Left);
		home.MouseUp(to, MouseButton.Left);
		await Task.Delay(850);
		Check(home.Project?.Folder == oldCatalog, "Double click did not reopen existing catalog.");
		home.Close();
		var remembered = ProjectHistory.Load(legacy);
		Check(remembered.Length == 2 && remembered[0].Folder == samples && remembered[1].Folder == offline, "Recent order or de-duplication incorrect.");
		Console.WriteLine("Recent history, missing path, drag, double click and Enter passed.");
		Console.WriteLine("UI checks passed. " + project);
	}
}
