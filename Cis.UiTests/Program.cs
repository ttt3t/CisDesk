using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Carina.PixelViewer.Cis;
using Cis.Core;
using Cis.Batch;
using static Cis.Tests.ColorVector;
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
		using var end = new CancellationTokenSource(TimeSpan.FromMinutes(args.Any(a=>a is "--progress" or "--batch") ? 10 : 2));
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

		static void PressButton(Window dialog,string id) => Field<Button>(dialog,id).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
		static T Field<T>(Window dialog,string id) where T:Control => dialog.GetVisualDescendants().OfType<T>().Single(c=>c.Name==id);

		if (folderToInspect == "--reopen")
		{
			// The fixture is a database snapshot from a failed display of an already committed batch.
			Directory.CreateDirectory(project);
			File.Copy(Path.Combine(output,"completed.sqlite"),Path.Combine(project,"catalog.sqlite"));
			var recovered = new AnalysisWindow(null,project,output);
			recovered.Show();
			await Task.Delay(1600);
			var db = recovered.Project!;
			var historyRun = db.Runs().Single();
			Check(recovered.SelectedRun == historyRun.Id && historyRun.State=="已完成", "Existing run was not restored.");
			var grid = recovered.Get<DataGrid>("Grid");
			Check(grid.ItemsSource.Cast<ResultRow>().Count()==200, "First page missing");
			for (var offset=0;offset<historyRun.Total;offset+=200)
			{
				var page=db.Query(historyRun.Id,new(),offset,200);
				Check(page.Rows.Count==Math.Min(200,historyRun.Total-offset),"Missing results on page "+offset);
			}
			var ordered=db.Query(historyRun.Id,new(Order:["CsRgMax"]),0,-1).Rows;
			Check(ordered.Any(r=>r.CsRgMax==1) && ordered.Any(r=>r.CsRgMax is null) && ordered.Any(r=>r.CsRgMax>1),
				"Missing integer, decimal or null shading results.");
			foreach (var col in grid.Columns)
				col.IsVisible = col.Tag is "FileName" or "Resolution" or "SceneGroup" or "Rg" or "CsRgMax" or "CsRgMin" or "CsBgMax" or "CsBgMin" or "Status";
			await ShotAsync(recovered,"restored-results");
			Console.WriteLine($"Recovered {ordered.Count} items in {db.Runs().Count} existing run, {ordered.Count(r=>r.CsRgMax==1)} integral maxima.");
			// Damage one result only in the disposable copy. A failed refresh must not escape the UI callback.
			var selection = recovered.Get<ComboBox>("Runs");
			selection.SelectedIndex=0;
			await Task.Delay(600);
			using (var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(project,"catalog.sqlite")};Pooling=False"))
			{
				connection.Open();
				using var command=connection.CreateCommand();
				command.CommandText="UPDATE ColorResult SET Data='malformed' WHERE AssetId=2";
				Check(command.ExecuteNonQuery()==1,"Missing test row");
			}
			selection.SelectedIndex=1;
			await Task.Delay(600);
			Check(recovered.IsVisible && recovered.Get<Button>("Diagnostics").Content as string=="查看错误日志",
				"Error was not reported safely");
			DeskLog.Write(output,"测试错误",1,error:new System.Data.DataException("Error parsing column 20 (CsRgMax=1 - Int64)",
				new IOException(Path.Combine(project,"SECRET-RAW.raw"))));
			var log=File.ReadAllText(DeskLog.PathFor(output));
			Check(log.Contains("SqliteException") && log.Contains("列=CsRgMax") && !log.Contains("SECRET-RAW") && !log.Contains(project),
				"Diagnostics are missing or expose input details");
			PressButton(recovered,"Diagnostics");
			await Task.Delay(250);
			var diagnostics = recovered.OwnedWindows.OfType<DeskDialog>().Single();
			diagnostics.Close();
			selection.SelectedIndex=0;
			await Task.Delay(500);
			Check(grid.ItemsSource.Cast<ResultRow>().Any(),"File index no longer usable after result display failure");
			Console.WriteLine("Fault injection: diagnostics available, no data paths or image names, UI survived");
			recovered.Close();
			return;
		}

		if (folderToInspect == "--batch")
		{
			// A copied mixed-layout fixture or a fresh set of individually decoded RAWs.
			Directory.CreateDirectory(project);
			var fixture=Path.Combine(output,"fixture.sqlite");
			if (File.Exists(fixture))
				File.Copy(fixture,Path.Combine(project,"catalog.sqlite"));
			else
			{
				var source=Directory.CreateDirectory(Path.Combine(project,"frames")).FullName;
				using var setup=new Catalog(project);
				foreach (var (size,w,h) in new[] { (2025,320,240), (6,3272,2456) })
				{
					var data=new ushort[w*h];
					var entries=new List<SourceEntry>();
					for (var i=0; i<size; ++i)
					{
						var name=$"frame_{w}_{i:D4}.raw";
						var path=Path.Combine(source,name);
						var level = i%2==0 ? 64 : 624;
						Array.Fill(data,(ushort)level);
						data[0]=(ushort)(i%1024);
						data[1]=(ushort)(i/1024);
						using (var rawFile=File.Create(path))
							rawFile.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan()));
						entries.Add(new(name,"RAW",data.LongLength*2,File.GetLastWriteTimeUtc(path).Ticks,"","{}"));
					}
					setup.Index(source,false,entries,null,CancellationToken.None);
					var subset=setup.Query(0,new(),0,-1).Rows.Where(r=>r.Bytes==data.LongLength*2).ToArray();
					setup.Confirm(subset,Raw with {Width=w,Height=h,RowStrideBytes=w*2},null);
				}
			}
			var desk=new AnalysisWindow(null,project,output);
			desk.Show();
			var timer=System.Diagnostics.Stopwatch.StartNew();
			var status=desk.Get<TextBlock>("Status");
			while (status.Text?.StartsWith("扫描完成")!=true && timer.Elapsed.TotalSeconds<90)
				await Task.Delay(120);
			Console.WriteLine($"Index ready {timer.Elapsed} {status.Text}  {desk.Get<TextBlock>("AnalyzeLabel").Text}");
			var db=desk.Project!;
			var total=db.Query(0,new(),0,0).Count;
			Check(total>=2000,"Expected at least 2000 files");
			var previousRun=desk.SelectedRun;
			PressButton(desk,"Analyze");
			for (var i=0;i<150 && desk.OwnedWindows.Count==0;++i)
				await Task.Delay(100);
			var dialog=desk.OwnedWindows.OfType<DeskDialog>().SingleOrDefault();
			Check(dialog is not null,"No confirmation: "+status.Text);
			await ShotAsync(dialog!,"batch-confirm");
			Console.WriteLine($"Confirmation {timer.Elapsed} · {dialog!.Title}");
			Click(dialog,"确认运行");
			await Task.Delay(500);
			var process=System.Diagnostics.Process.GetCurrentProcess();
			var last="";
			while (desk.SelectedRun==previousRun && timer.Elapsed.TotalMinutes<8 && desk.IsVisible)
			{
				await Task.Delay(500);
				process.Refresh();
				if (last!=status.Text)
				{
					last=status.Text;
					Console.WriteLine($"{timer.Elapsed.TotalSeconds:F1}s RSS {process.WorkingSet64>>20} MB / peak {process.PeakWorkingSet64>>20} MB · {last}");
				}
				if (!desk.Get<Button>("Cancel").IsVisible && desk.SelectedRun==previousRun)
					break;
			}
			await Task.Delay(900);
			Console.WriteLine($"Final {status.Text} · run #{desk.SelectedRun}");
			await ShotAsync(desk,"batch-results");
			var report=File.ReadAllText(DeskLog.PathFor(output));
			Check(report.Contains("结果显示完成") && !report.Contains(".raw") && !report.Contains(project),"Missing or unsafe batch log");
			PressButton(desk,"Diagnostics");
			await Task.Delay(250);
			var logWindow=desk.OwnedWindows.OfType<DeskDialog>().Single();
			await ShotAsync(logWindow,"batch-diagnostics");
			logWindow.Close();
			var run=db.Runs().FirstOrDefault();
			Check(run is not null && run.Id!=previousRun && run.Total==total && run.Finished==total && run.State=="已完成","Batch failed: "+status.Text);
			var resultRows=db.Query(run!.Id,new(),0,-1).Rows;
			Console.WriteLine($"Completed {run.Finished}/{run.Total}, peak RSS {process.PeakWorkingSet64>>20} MB");
			if (!File.Exists(fixture))
			{
				Check(resultRows.All(r=>r.Frames==1 && r.Status=="仅统计"),"Incomplete measurements");
				Check(resultRows.Any(r=>r.Rg.HasValue) && resultRows.Any(r=>r.Rg is null),"Expected both flat and dark rows");
				Check(resultRows.Select(r=>r.Hash).Distinct().Count()==total,"Expected unique RAW inputs");
			}
			desk.Close();
			return;
		}

		if (folderToInspect is not null && File.Exists(Path.Combine(folderToInspect,"catalog.sqlite")))
		{
			var clone = Directory.CreateDirectory(Path.Combine(output,"legacy-copy-"+Guid.NewGuid().ToString("N"))).FullName;
			File.Copy(Path.Combine(folderToInspect,"catalog.sqlite"),Path.Combine(clone,"catalog.sqlite"));
			using var migrated = new Catalog(clone);
			var oldRuns = migrated.Runs();
			var plan = migrated.CurrentPlan();
			Check(plan.SchemaVersion==2 && plan.Revision>0,"Expected migrated plan");
			var selection = migrated.Query(oldRuns[0].Id,new(),0,-1).Rows;
			var colors = selection.Where(r=>r.SceneGroup=="Light" && r.Frames>0).ToArray();
			Check(colors.Length>0 && colors.All(r=>r.CsRgMax.HasValue),"Could not reconstruct historical ROI ratios.");
			var target = Exporter.Export(migrated,oldRuns[0].Id,new(),selection,false,false,CancellationToken.None);
			Console.WriteLine($"Copy {clone} · {oldRuns.Count} runs, {colors.Length} derived color summaries. New export {target}");
			return;
		}
		// A large, already indexed group exercises the same apply button as a user choosing the CFA.
		if (folderToInspect == "--progress")
		{
			var source = Path.Combine(output,"images");
			using var db = new Catalog(project);
			var library = new Library(db);
			var elapsed = System.Diagnostics.Stopwatch.StartNew();
			await Task.Run(() => library.Import([ source ],null,CancellationToken.None));
			var all = db.Query(0,new(),0,-1).Rows;
			var largest = all.Where(r => r.Raw).GroupBy(r => (r.Bytes,r.Extension)).MaxBy(g => g.Key.Bytes)!;
			Console.WriteLine($"Initial scan: {all.Count} files in {elapsed.Elapsed.TotalSeconds:F2}s. Target: {largest.Count()} x {largest.Key.Bytes} bytes");
			Check(largest.All(r => r.ScanMean.HasValue && r.PreviewLayout is not null),"Expected automatic RAW detection");
			var first = largest.First();
			window.Show();
			var edit = new RecipeEditor(db,all,first,0,[],all.Select(r => r.Id).ToHashSet(),false,"layout");
			var closed = edit.ShowDialog(window);
			await Task.Delay(500);
			var scopes = edit.Get<ComboBox>("ScopeChoice");
			scopes.SelectedIndex = scopes.Items.Cast<string>().ToList().FindIndex(v => v.StartsWith(first.Extension+" · ") && v.Contains(first.Bytes.ToString("N0")));
			Field<ComboBox>(edit,"layout.cfaAtFileOrigin").SelectedIndex=4;
			PressButton(edit,"Adopt");
			await Task.Delay(650);
			Check(edit.Get<Button>("Primary").Content as string == $"应用解析到 {largest.Count()} 个文件", "Group count mismatch");
			var strip = edit.Get<StackPanel>("OperationProgress");
			var bar = edit.Get<ProgressBar>("OperationBar");
			elapsed.Restart();
			PressButton(edit,"Primary");
			Check(strip.IsVisible && !edit.Get<Button>("Primary").IsEffectivelyEnabled,"Missing immediate progress or duplicate action blocked incorrectly");
			var captured=false;
			var ticks=0;
			while (strip.IsVisible && elapsed.Elapsed.TotalSeconds<180)
			{
				await Task.Delay(20);
				++ticks;
				if (!captured && strip.IsVisible && !bar.IsIndeterminate && bar.Value is >0 and <100)
				{
					using var snapshot=edit.CaptureRenderedFrame()!;
					snapshot.Save(Path.Combine(output,"applying.png"),new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
					captured=true;
				}
			}
			var feedback = edit.Get<TextBlock>("Feedback").Text!;
			Console.WriteLine($"Apply: {elapsed.Elapsed.TotalSeconds:F3}s · UI ticks {ticks} · {feedback}");
			Check(!strip.IsVisible && edit.Get<Button>("Primary").IsEffectivelyEnabled && feedback.Contains("重读 0 张"),"CFA change read RAWs or UI was not restored");
			Check(db.Query(0,new(),0,-1).Rows.Count(r => r.Template?.Contains("BGGR")==true)==largest.Count(),"Unexpected group membership after CFA apply");
			await Task.Delay(450);
			await ShotAsync(edit,"done");
			Check(edit.Get<TextBlock>("TrialTitle").Text=="已生效 · 解析预览","Stale candidate label after a successful apply");

			// A different white level changes saturation and requires new readings.
			Field<TextBox>(edit,"layout.whiteLevelDn").Text="600";
			PressButton(edit,"Primary");
			await Task.Delay(150);
			var overwrite = edit.OwnedWindows.OfType<DeskDialog>().Single();
			Click(overwrite,$"应用解析到 {largest.Count()} 个文件");
			elapsed.Restart();
			await Task.Delay(80);
			var sampled=false;
			while (strip.IsVisible && elapsed.Elapsed.TotalSeconds<180)
			{
				await Task.Delay(35);
				if (!sampled && strip.IsVisible && edit.Get<TextBlock>("OperationStage").Text=="核对画面亮度" && bar.Value is >20 and <95)
				{
					using var snapshot=edit.CaptureRenderedFrame()!;
					snapshot.Save(Path.Combine(output,"reading.png"),new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
					sampled=true;
				}
			}
			var slow = edit.Get<TextBlock>("Feedback").Text!;
			Console.WriteLine($"Changed white level: {elapsed.Elapsed.TotalSeconds:F3}s · {slow}");
			Check(!strip.IsVisible && slow.Contains($"重读 {largest.Count():N0} 张") && db.Runs().Count==0,"White level was not remeasured");
			edit.Close();
			await closed;
			window.Close();
			return;
		}

		if (folderToInspect == "--review")
		{
			var directory = Directory.CreateDirectory(Path.Combine(output,"group-"+Guid.NewGuid().ToString("N"))).FullName;
			var source = Directory.CreateDirectory(Path.Combine(directory,"RAW")).FullName;
			var plan = Recipe.NewProject() with { RecipeId="亮场复核 · 10 bit", Scene="flat",
				Tests=new TestSuite { Ratio=new() { Mode="judge", Black=new("override",[64,64,64,64]),Limits=new() { RgMin=.76,RgMax=.82,BgMin=.68,BgMax=.72 } },
					ColorShading=new() { Mode="judge", Black=new("override",[16,16,16,16]), Limits=new(){RgMin=.90,RgMax=1.1091,BgMin=.92,BgMax=1.08} } } };
			var template=Raw with {FrameCount=3};
			var vector=Vector();
			var path=Path.Combine(source,"Light_01_80x80.raw");
			using (var writer=new BinaryWriter(File.Create(path)))
			{
				for (var frame=0;frame<3;++frame)
				foreach (var v in vector.Samples)
					writer.Write((ushort)(v+2-frame));
			}
			for (var i=2;i<=126;++i)
			{
				var target=Path.Combine(source,$"Light_{i:D3}_80x80.raw");
				if (i>28)
				{
					File.Copy(path,target);
					continue;
				}
				using var writer=new BinaryWriter(File.Create(target));
				for (var frame=0;frame<3;++frame)
				foreach (var v in vector.Samples)
					writer.Write((ushort)(v+2-frame+(i*7%15)-3));
			}
			File.WriteAllBytes(Path.Combine(source,"Short_127.raw"),new byte[700]);
			File.WriteAllBytes(Path.Combine(source,"Short_128.raw"),new byte[700]);
			var caseFolder=Path.Combine(directory,"色比验证");
			using (var db=new Catalog(caseFolder))
			{
				db.SetDefault(template);
				var current=db.SaveTests(plan);
				new Library(db).Import([source],null,CancellationToken.None);
				var all=db.Query(0,new(),0,-1).Rows;
				db.Confirm(all,null,"flat");
				all=db.Query(0,new(),0,-1).Rows;
				foreach(var item in all.Where(r=>r.Bytes>700 && !r.Name.Contains("_01_")).Take(4))
					db.Confirm([item],template,null,true);
				var files=db.Query(0,new(),0,-1).Rows.Where(r=>r.Bytes>700).OrderByDescending(r=>r.Name.Contains("_01_")).ThenBy(r=>r.Name).Take(28).ToList();
				var id=db.Begin(current,files,0);
				using var engine=new BatchEngine(db);
				await engine.RunAsync(id,1,null,CancellationToken.None);
				var outputRows=db.Query(id,new()).Rows;
				Check(outputRows.Any(r=>r.Name.Contains("_01_") && r.WorstCorner=="TL" && r.Colors!.Worst!.Frame==2 && r.Status=="FAIL"),"No frame 3 worst corner");
				var export=Exporter.Export(db,id,new(),outputRows,false,false,CancellationToken.None);
				Console.WriteLine("Synthetic export " + export);
			}
			var review = new AnalysisWindow(null,caseFolder,output) { Width=1830,Height=940 };
			review.Show();
			await Task.Delay(1200);
			var grid=review.Get<DataGrid>("Grid");
			var first=grid.ItemsSource.Cast<ResultRow>().First(r=>r.Name.Contains("_01_"));
			grid.SelectedItem=first;
			foreach (var column in grid.Columns)
				column.IsVisible=column.Tag is "FileName" or "Resolution" or "SceneGroup" or "Rg" or "Bg" or "Status" or "CsRgMin" or "CsRgMax" or "CsBgMin" or "CsBgMax" or "WorstCorner";
			await review.PreviewAsync(first,2);
			review.Get<TabControl>("Details").SelectedIndex=2;
			await ShotAsync(review,"01-results");
			PressButton(review,"Recognize");
			await Task.Delay(600);
			var edit=review.OwnedWindows.OfType<RecipeEditor>().Single();
			edit.Get<ComboBox>("ScopeChoice").SelectedIndex=6;
			await Task.Delay(650);
			await ShotAsync(edit,"02-group");
			Check(edit.Get<Button>("Primary").Content as string == "应用解析到 122 个文件","Incorrect scope: "+edit.Get<TextBlock>("ScopeSummary").Text);
			PressButton(edit,"TestTask");
			PressButton(edit,"Select.colorShading");
			var blc=Field<TextBox>(edit,"tests.colorShading.black");
			blc.Text="";
			Check(!edit.Get<Button>("Primary").IsEnabled,"Blank BLC must not turn into zero");
			blc.Text="1023";
			Check(!edit.Get<Button>("Primary").IsEnabled,"White level accepted as black");
			blc.Text="0";
			Check(edit.Get<Button>("Primary").IsEnabled,"Explicit zero BLC rejected");
			blc.Focus();
			blc.Text="6";
			blc.Text="64";
			edit.Get<ComboBox>("SampleFrame").SelectedIndex=1;
			blc.Text="16";
			edit.Get<ComboBox>("SampleFrame").SelectedIndex=2;
			await Task.Delay(750);
			await ShotAsync(edit,"03-shading");
			var comparison=edit.Get<TextBlock>("TrialValue").Text!;
			Check(comparison.Contains("1.109179") && comparison.Contains("0.790000") && edit.Get<TextBlock>("Source").Text!.Contains("帧 3"),
				"Frame preview mismatch "+comparison+" "+edit.Get<TextBlock>("Feedback").Text);
			PressButton(edit,"Select.ratio");
			await ShotAsync(edit,"04-ratio");
			PressButton(edit,"Select.badLine");
			edit.Get<ScrollViewer>("Scroller").ScrollToEnd();
			await ShotAsync(edit,"05-line");
			edit.Width=1030;
			edit.Height=620;
			PressButton(edit,"Select.colorShading");
			edit.Get<ScrollViewer>("Scroller").ScrollToHome();
			foreach (var dpi in new[] {1d,1.25,1.5})
			{
				edit.SetRenderScaling(dpi);
				await ShotAsync(edit,$"compact-{dpi}");
				var apply=edit.Get<Button>("Primary");
				var corner=apply.TranslatePoint(new Point(apply.Bounds.Width,apply.Bounds.Height),edit)!.Value;
				Check(corner.X<=edit.Bounds.Width+1 && corner.Y<=edit.Bounds.Height+1,"Primary clipped");
			}
			blc.Text="32";
			edit.Close();
			await Task.Delay(250);
			Click(edit.OwnedWindows.OfType<DeskDialog>().Single(),"保留编辑稍后继续");
			await Task.Delay(450);
			Check(review.Project!.CurrentPlan().Tests!.ColorShading.Black.Dn![0]==16,"Unsubmitted draft took effect");
			PressButton(review,"DraftName");
			await Task.Delay(450);
			var restored=review.OwnedWindows.OfType<RecipeEditor>().Single();
			PressButton(restored,"Restore");
			Check(Field<TextBox>(restored,"tests.colorShading.black").Text=="32","Draft was not recovered");
			restored.Close();
			await Task.Delay(250);
			Click(restored.OwnedWindows.OfType<DeskDialog>().Single(),"放弃未提交修改");
			await Task.Delay(400);
			await review.OpenFullAsync();
			var large=review.Viewers.Single();
			Check(large.Get<ComboBox>("Frames").SelectedIndex==2, "Detached frame lost after closing editor");
			large.Get<TabControl>("Details").SelectedIndex=2;
			PressButton(large,"LayerMenu");
			await Task.Delay(220);
			var layerDialog = large.OwnedWindows.OfType<DeskDialog>().Single();
			foreach (var layer in layerDialog.GetVisualDescendants().OfType<CheckBox>())
				layer.IsChecked = layer.Content is "ROI" or "编号";
			Click(layerDialog,"确定");
			await Task.Delay(180);
			large.Get<CheckBox>("Marks").IsChecked = true;
			var labelsAtOrigin=large.Get<FrameCanvas>("CanvasB").Details.Where(d=>d.Kind=="roi" && d.X==0 && d.Y==0 && d.Reason!="").ToArray();
			Check(labelsAtOrigin.Length==1 && labelsAtOrigin[0].Reason.Contains("TL"), "Overlapping ROI labels at file origin");
			await ShotAsync(large,"06-large");
			large.Get<TabControl>("Details").SelectedIndex=6;
			large.Get<ComboBox>("MapKind").SelectedIndex=1;
			await ShotAsync(large,"07-grid");
			large.Close();
			review.Close();
			return;
		}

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
			var grouping = inspection.OwnedWindows.OfType<RecipeEditor>().Single();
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
		var recognition = window.OwnedWindows.OfType<RecipeEditor>().Single();
		await ShotAsync(recognition, "recognition");
		Check(recognition.Get<ComboBox>("ScopeChoice").SelectedIndex==0,"Must default to one file");
		Check(recognition.Get<FrameCanvas>("TrialCanvas").Data is not null,"Missing preview");
		PressButton(recognition,"TestTask");
		Field<TextBox>(recognition,"tests.ratio.black").Text="64";
		Field<TextBox>(recognition,"tests.colorShading.black").Text="16";
		await Task.Delay(800);
		await ShotAsync(recognition,"tests");
		Check(recognition.Get<TextBlock>("TrialValue").Text!.Contains("CS_RG"), "No shading comparison: "+recognition.Get<TextBlock>("Feedback").Text);
		PressButton(recognition,"FileTask");
		var revisionBefore = catalog.CurrentPlan().Revision;
		Check(recognition.Get<Button>("Primary").Content as string == "应用解析到 1 个文件","Primary label");
		PressButton(recognition,"Primary");
		await Task.Delay(700);
		Check(recognition.IsVisible && catalog.CurrentPlan().Revision==revisionBefore && catalog.Runs().Count==2,"Layout applied unrelated test edits.");
		PressButton(recognition,"TestTask");
		Check(Field<TextBox>(recognition,"tests.colorShading.black").Text=="16","Cross-page edit lost");
		PressButton(recognition,"Primary");
		await Task.Delay(600);
		Check(recognition.IsVisible && catalog.CurrentPlan().Tests!.ColorShading.Black.Dn?[0]==16 && catalog.Runs().Count==2,"Save must not start a run");
		recognition.Close();
		await Task.Delay(350);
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
		var viewer = window.Viewers.Single();
		Check(window.Get<Grid>("ResultsPane").IsVisible && viewer.IsVisible,"Expected separate viewer");
		await ShotAsync(viewer, "large");
		var canvas = viewer.Get<FrameCanvas>("CanvasB");
		canvas.Focus();
		canvas.OneToOne();
		Check(Math.Abs(canvas.PhysicalScale - 1) < .0001, "Incorrect 1:1 scale");
		canvas.Locate(62,32,12);
		var scale = canvas.PhysicalScale;
		var original = canvas.Data;
		var initial = canvas.Buffer;
		void Press(PhysicalKey key)
		{
			viewer.KeyPressQwerty(key, RawInputModifiers.None);
			viewer.KeyReleaseQwerty(key, RawInputModifiers.None);
		}
		Check(!canvas.HideMarks, "Expected markers on defect entry.");
		viewer.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.None);
		Check(canvas.HideMarks, "H must suppress marks.");
		await ShotAsync(viewer, "hidden");
		viewer.KeyReleaseQwerty(PhysicalKey.H, RawInputModifiers.None);
		Check(!canvas.HideMarks, "H release did not restore preference.");
		Press(PhysicalKey.M);
		Press(PhysicalKey.H);
		Check(canvas.HideMarks && canvas.Buffer == initial, "Overlay toggle changed the base image.");
		var seen = new HashSet<(bool, bool, bool)>();
		for (var n = 0; n < 8; ++n)
		{
			seen.Add((!canvas.HideMarks,viewer.Get<CheckBox>("Color").IsChecked == true,viewer.Get<CheckBox>("Demosaic").IsChecked == true));
			Press(n % 2 == 0 ? PhysicalKey.M : n % 4 == 1 ? PhysicalKey.C : PhysicalKey.D);
			await Task.Delay(90);
			Check(canvas.Data == original && canvas.PhysicalScale == scale && canvas.X == 62, "Switching modes moved the view.");
		}
		Check(seen.Count == 8, "Not all eight states reachable");
		canvas.Export(Path.Combine(output,"clean.png"),false);
		canvas.Export(Path.Combine(output,"marked.png"),true);
		Check(!File.ReadAllBytes(Path.Combine(output,"clean.png")).SequenceEqual(File.ReadAllBytes(Path.Combine(output,"marked.png"))), "Overlay export does not differ.");
		table.SelectedItem = table.ItemsSource.Cast<ResultRow>().First(r=>r.Name=="A0.raw");
		await Task.Delay(420);
		Check(canvas.Data==original && canvas.X==62,"Main selection changed the detached viewer.");
		viewer.Close();
		Check(window.IsVisible && window.Viewers.Count==0 && window.Project!.Runs().Count==2,"Viewer closed project.");
		canvas = window.Get<FrameCanvas>("CanvasB");
		window.Get<CheckBox>("Demosaic").IsChecked = false;
		table.SelectedItem = table.ItemsSource.Cast<ResultRow>().First(r => r.Name == "wall.jpg");
		await Task.Delay(350);
		Check(!window.Get<CheckBox>("Demosaic").IsEnabled, "JPEG must not expose CFA.");
		table.SelectedItem = table.ItemsSource.Cast<ResultRow>().First(r => r.Name == "ref.png");
		await Task.Delay(350);
		Check(!window.Get<CheckBox>("Color").IsEnabled && canvas.Data?.Bits == 16, "Gray16 controls");
		table.SelectedItem = row;
		await Task.Delay(350);
		Check(window.Get<CheckBox>("Demosaic").IsChecked == false,"RAW preference lost");
		Check(catalog.CurrentPlan().Revision==revisionBefore+1,"History replaced the current revision.");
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
		var settingsDialog = again.OwnedWindows.OfType<RecipeEditor>().Single();
		settingsDialog.Get<ComboBox>("ScopeChoice").SelectedIndex=6;
		await Task.Delay(350);
		Field<ComboBox>(settingsDialog,"layout.cfaAtFileOrigin").SelectedIndex=1;
		Check(settingsDialog.Get<Button>("Primary").Content as string=="应用解析到 3 个文件","Unexpected scope "+settingsDialog.Get<TextBlock>("ScopeSummary").Text);
		PressButton(settingsDialog,"Primary");
		await Task.Delay(250);
		Click(settingsDialog.OwnedWindows.OfType<DeskDialog>().Single(),"应用解析到 3 个文件");
		await Task.Delay(850);
		Check(!settingsDialog.Get<StackPanel>("OperationProgress").IsVisible &&
			settingsDialog.Get<TextBlock>("Feedback").Text!.Contains("亮度复用 3 张，重读 0 张"),"Missing CFA cache feedback");
		var applied = again.Project!.Query(0, new()).Rows;
		Check(applied.Count(r => r.Raw && r.Template?.Contains("RGGB") == true) == 3 && applied.Single(r => !r.Raw).Template is null,
			"Binding missed the selected size group or affected JPEG.");
		settingsDialog.Close();
		await Task.Delay(350);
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
