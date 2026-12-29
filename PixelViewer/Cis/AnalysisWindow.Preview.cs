using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Carina.PixelViewer.Media;
using Carina.PixelViewer.ViewModels;
using global::Cis.Batch;
using global::Cis.Codecs;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame = global::Cis.Core.Frame;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	CancellationTokenSource? preview;
	ResultRow? selected;
	Recipe? displayedRecipe;
	AnalysisResult? result;
	AnalysisResult? baseline;
	Profiles? profiles;
	RawImageDetection.Candidate? suggested;
	IReadOnlyList<Defect> objects = [];
	Difference[] differences = [];
	int frameIndex;
	bool loading;
	double gain = 1;
	int redraw;
	IReadOnlyList<Defect> visibleObjects = [];

	static string ObjectText(Defect d) => d.Kind switch
	{
		"row" => $"行 y={d.Y}   {d.Count}/{d.Valid}   连续 {d.Run}",
		"column" => $"列 x={d.X}   {d.Count}/{d.Valid}   连续 {d.Run}",
		"cluster" => $"簇 #{d.Cluster}   ({d.X},{d.Y})   {d.Count} px   {d.Width}×{d.Height}",
		_ => $"{d.Phase}  ({d.X},{d.Y})   Δ {d.Delta:+0.##;-0.##;0}   {d.Reason} {(d.Removed ? "· 剔线" : d.Cluster > 0 ? $"· 簇 {d.Cluster}" : "")}",
	};

	void SetupPreview()
	{
		this.SetChoices("MapKind", [ "区域均值 / 中心", "区域 R/G / 中心", "区域 B/G / 中心", "区域 Gr/Gb / 中心" ]);
		this.Get<ComboBox>("MapKind").SelectionChanged += (_, _) => this.UpdateHeatmap();
		this.SetChoices("PlotKind", [ "行均值 · 扣黑 DN / Y′", "列均值 · 扣黑 DN / Y′", "原始码值直方图 · 256 组" ]);
		this.Get<ComboBox>("PlotKind").SelectionChanged += async (_, _) => await this.GuardAsync(this.UpdatePlotAsync);
		this.Get<TabControl>("Details").SelectionChanged += async (sender, e) =>
		{
			if (e.Source == sender)
				await this.GuardAsync(this.UpdatePlotAsync);
		};
		this.canvas.Located += this.ShowPixel;
		this.canvas.ViewChanged += () => this.reference.Sync(this.canvas);
		this.reference.ViewChanged += () => this.canvas.Sync(this.reference);
		this.reference.Located += this.ShowPixel;
		this.SetupViewer();
		this.Get<CheckBox>("Dual").IsCheckedChanged += (_, _) => this.UpdateDual();
		this.Get<ComboBox>("Plane").SelectionChanged += async (_, _) =>
		{
			if (!this.loading)
				await this.GuardAsync(this.RedrawAsync);
		};
		this.Get<ComboBox>("Frames").SelectionChanged += async (_, _) =>
		{
			var index = this.Get<ComboBox>("Frames").SelectedIndex;
			if (!this.loading && index >= 0)
				await this.PreviewAsync(this.selected, index);
		};
		this.Get<ComboBox>("Kinds").SelectionChanged += (_, _) =>
		{
			if (!this.loading)
				this.FillObjects();
		};
		this.Get<ListBox>("Defects").SelectionChanged += (_, _) =>
		{
			var index = this.Get<ListBox>("Defects").SelectedIndex;
			if (index >= 0 && index < this.objects.Count)
				this.FocusDefect(this.objects[index]);
		};
		this.Get<ListBox>("Changes").SelectionChanged += (_, _) =>
		{
			var index = this.Get<ListBox>("Changes").SelectedIndex;
			if (index >= 0 && index < this.differences.Length)
				this.FocusDefect(this.differences[index].Object);
		};
		this.SetChoices("Kinds", [ "全部缺陷", "坏点 / 图像异常点", "坏列 / 疑似竖纹", "坏行 / 疑似横纹", "簇", "亮点", "暗点", "剔线点", "孤立点", "行与列" ]);
	}

	// Fixed 0.8–1.2 scale centered on the measured center ROI. An unavailable ratio has no color.
	void UpdateHeatmap()
	{
		var grid = this.Get<Grid>("Heatmap");
		var hint = this.Get<TextBlock>("MapHint");
		grid.Children.Clear();
		hint.Text = "需要已完成的网格测量和有效的中心区域。";
		if (this.result is not { } measured || this.displayedRecipe is not { } recipe)
			return;
		var kind = this.Get<ComboBox>("MapKind").SelectedIndex;
		double? Value(RegionStats? region) => kind switch
		{
			1 => region?.Rg, 2 => region?.Bg, 3 => region?.GrGb, _ => region?.Channels.LastOrDefault()?.Mean,
		};
		var center = Value(measured.Regions.FirstOrDefault(r => r.Name == "Center"));
		var size = measured.Metrics.Raw ? recipe.Tests?.ColorShading.Grid ?? recipe.Grid : recipe.Grid;
		if (size == 0)
			return;
		var defs = string.Join(",", Enumerable.Repeat("*", size));
		grid.ColumnDefinitions = new(defs);
		grid.RowDefinitions = new(defs);
		hint.Text = center > 0 ? $"中心 {center:F4}   蓝 ≤ 0.80   白 1.00   橙 ≥ 1.20   点击定位" : "中心无有效比值或均值，无法归一化。";
		for (var y = 0; y < size; ++y)
		{
			for (var x = 0; x < size; ++x)
			{
				var region = measured.Regions.FirstOrDefault(r => r.Name == $"G{y + 1}.{x + 1}");
				var ratio = kind switch { 1 => region?.RegionOverCenterRg, 2 => region?.RegionOverCenterBg,
					_ => RegionStats.OverCenter(Value(region),center) };
				var scale = Math.Clamp((ratio.GetValueOrDefault() - 1) * 5, -1, 1);
				var color = Color.FromRgb((byte)(246 + Math.Min(0, scale) * 132), (byte)(247 - Math.Abs(scale) * 82),
					(byte)(249 - Math.Max(0, scale) * 152));
				var cell = new Button
				{
					Content = ratio?.ToString("F3") ?? "—", FontSize = 11, Background = ratio.HasValue ? new SolidColorBrush(color) : Brushes.Gainsboro,
					Foreground = Brushes.Black, Padding = new(0), MinHeight = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
					VerticalAlignment = VerticalAlignment.Stretch, BorderThickness = new(0),
				};
				if (region is not null)
				{
					var rect = region.Rect;
					ToolTip.SetTip(cell, $"{region.Name}  ({rect.X}, {rect.Y})   {rect.Width}×{rect.Height}   " +
						string.Join("   ", region.Channels.Select(c => $"{c.Channel}  μ {c.Mean:F2}  n {c.Count}")));
					cell.Click += (_, _) => this.canvas.Locate(rect.X + rect.Width / 2, rect.Y + rect.Height / 2, Math.Max(rect.Width, rect.Height));
				}
				Grid.SetRow(cell, y);
				Grid.SetColumn(cell, x);
				grid.Children.Add(cell);
			}
		}
	}

	async Task UpdatePlotAsync()
	{
		if (this.Get<TabControl>("Details").SelectedIndex != 5 || this.canvas.Data is not { } frame || this.displayedRecipe is not { } recipe)
			return;
		var result = this.result;
		if (frame.Raw && frame.Gray)
			return;
		if (this.profiles is null)
		{
			var token = this.preview!.Token;
			try
			{
				var data = await Task.Run(() => Profiles.Build(frame, recipe, result, token), token);
				if (!token.IsCancellationRequested)
					this.profiles = data;
				else
					return;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
				return;
			}
			catch (InvalidOperationException ex)
			{
				this.Get<TextBlock>("ProfileRange").Text = ex.Message;
				return;
			}
		}
		var plot = this.Get<SignalPlot>("ProfilePlot");
		plot.Values = this.Get<ComboBox>("PlotKind").SelectedIndex switch
		{
			0 => this.profiles.Rows, 1 => this.profiles.Columns, _ => this.profiles.Histogram,
		};
		plot.InvalidateVisual();
		var values = plot.Values.SelectMany(x => x).Where(double.IsFinite).DefaultIfEmpty(0);
		var label = frame.Raw ? "R / Gr / Gb / B" : "Y′";
		this.Get<TextBlock>("ProfileRange").Text = $"{label}  {values.Min():0.##} ~ {values.Max():0.##}    码值 P1/50/99  {string.Join("/", this.profiles.Quantiles)}";
	}

	void UpdateDual()
	{
		var show = this.Get<CheckBox>("Dual").IsChecked == true && this.baseline is not null;
		this.Get<Grid>("CanvasGroup").ColumnDefinitions = new(show ? "*,*" : "0,*");
		if (this.canvas.Data is { } data)
			this.Get<TextBlock>("ImageInfo").Text = $"{(show ? "左 A · 右 B    " : "")}{data.Width} × {data.Height}    {data.Bits} bit   {(data.Raw ? data.Layout!.CfaAtFileOrigin : data.Gray ? "Gray" : "RGB")}";
	}

	internal async Task PreviewAsync(ResultRow? row, int index = 0, int mode = -1)
	{
		// Nested awaits may finish in a different order than the selection changes.
		this.preview?.Cancel();
		this.rendering?.Cancel();
		var stop = new CancellationTokenSource();
		this.preview = stop;
		var ct = stop.Token;
		this.defectEntry = mode >= 0 || row?.Id == this.selected?.Id && this.defectEntry;
		this.direct = false;
		this.previewCompare = this.compareId;
		this.displayed = null;
		this.visibleObjects = [];
		this.selected = row;
		this.result = this.baseline = null;
		this.UpdateHeatmap();
		this.profiles = null;
		this.Get<SignalPlot>("ProfilePlot").Values = [];
		this.Get<SignalPlot>("ProfilePlot").InvalidateVisual();
		this.Get<TextBlock>("ProfileRange").Text = "";
		this.suggested = null;
		this.displayedRecipe = null;
		this.canvas.Clear();
		this.reference.Clear();
		this.ReleaseKeys();
		this.frameIndex = index;
		this.loading = true;
		this.Get<TextBlock>("FileName").Text = row?.Name ?? "图像复核";
		if (this.full)
			this.Title = $"CIS Desk   ·   独立大图   ·   {row?.Name}";
		this.Get<TextBlock>("ImageInfo").Text = "";
		this.Get<TextBlock>("PixelInfo").Text = row?.Reason ?? "";
		this.Get<TextBox>("Matrix").Text = "";
		this.Get<TextBox>("Stats").Text = "";
		this.Get<TextBox>("ReviewNote").Text = row?.Note ?? "";
		this.Get<TextBlock>("ReviewHistory").Text = row?.Label is null ? "" : $"{row.Label} · {row.Reviewer}";
		this.Get<ListBox>("Defects").ItemsSource = null;
		this.Get<ListBox>("Changes").ItemsSource = null;
		this.objects = [];
		this.Get<Button>("NextDefect").Content = "下一处";
		this.differences = [];
		this.SetChoices("Frames", []);
		this.loading = false;
		var hint = this.Get<TextBlock>("Placeholder");
		hint.IsVisible = true;
		hint.Text = row is null ? "选择文件查看预览" : "正在读取…";
		if (row is null || this.catalog is not { } db)
			return;
		var settings = this.draft;
		var compare = this.compareId;
		var group = this.Get<ComboBox>("Kinds").SelectedIndex;
		try
		{
			// Read historical details even when the original is offline.
			await Task.Delay(60, ct);
			var history = await Task.Run(() =>
			{
				var plan = row.PreviewRecipe(settings);
				var frames = db.Frames(row.RunId, row.Id);
				if (mode >= 0 && frames.Count > 0)
				{
					index = frames.MaxBy(f => mode switch
					{
						1 => f.Metrics.Bad, 2 => f.Metrics.Columns, 3 => f.Metrics.Rows, 4 => f.Metrics.MaxArea,
						5 => f.Metrics.Bright, 6 => f.Metrics.Dark, 7 => f.Metrics.Removed, 8 => f.Metrics.Isolated,
						9 => f.Metrics.Lines, _ => f.Metrics.Candidates,
					})!.Index;
				}
				var found = frames.FirstOrDefault(f => f.Index == index);
				var measured = found is not null ? db.Load(found.Key) : null;
				var old = compare > 0 && row.Compared is not (null or "不可比" or "单边缺失")
					? db.Frames(compare, row.Id).FirstOrDefault(f => f.Index == index) : null;
				var a = old is null ? null : db.Load(old.Key);
				var changes = measured is not null && a is not null && !measured.Metrics.SummaryOnly && !a.Metrics.SummaryOnly
					? Difference.Compare(a.Details, measured.Details).OrderBy(c => c.Change == "仍存在").ToArray() : [];
				var reviews = db.Reviews(row.Id).Where(r => r.Revision == row.Revision && r.FrameIndex == index && r.RunId == row.RunId).ToArray();
				return (plan, frames, measured, a, changes, reviews);
			}, ct);
			ct.ThrowIfCancellationRequested();
			this.frameIndex = index;
			this.displayedRecipe = history.plan;
			this.result = history.measured;
			this.baseline = history.a;
			this.differences = history.changes;
			this.loading = true;
			this.SetChoices("Frames", history.frames.Count == 0 ? Enumerable.Range(1, row.Raw && history.plan.Input is { } input && input.Fits(row.Bytes)
				? input.ResolveFrames(row.Bytes) : 1).Select(n => $"帧 {n} · 未测量").ToArray() :
				history.frames.Select(f => $"帧 {f.Index + 1} / {history.frames.Count}   {f.Verdict.Status}").ToArray(), index);
			this.Get<ComboBox>("Kinds").SelectedIndex = mode >= 0 ? mode : Math.Max(0, group);
			this.Get<ListBox>("Changes").ItemsSource = this.differences.Select(c => $"{c.Change}  {ObjectText(c.Object)}  {c.MatchingClusters}").ToArray();
			this.Get<TextBox>("Stats").Text = row.RunId == 0 && row.Raw
				? $"{row.LayoutSource}   {row.DetectedFormat}   {row.Size}   {row.Bits} bit\n{row.SceneGroup} · {row.SceneSource}   置信度 {row.Confidence}\n{row.Evidence}\n饱和率 {row.ScanSaturation:P3}\n全图均值取解包后原始 DN。自动识别仅供浏览与分组。"
				: Describe(history.measured, history.plan,history.frames.FirstOrDefault(f=>f.Index==index)?.Verdict.Reason ?? row.Reason);
			this.UpdateHeatmap();
			this.FillObjects();
			this.loading = false;
			if (row.Issue.Length > 0)
				throw new InvalidDataException(row.Issue);

			// an unconfirmed layout can supply a visual suggestion only
			var loaded = await Task.Run(() =>
			{
				if (row.Raw && history.plan.Input is null)
				{
					using var file = File.OpenRead(row.PathName);
					var candidate = RawImageDetection.Detect(file, row.Name, ct)?.Candidates.FirstOrDefault();
					return (candidate, (Frame?)null);
				}
				return ((RawImageDetection.Candidate?)null, BatchEngine.Preview(row, history.plan, index, ct));
			}, ct);
			ct.ThrowIfCancellationRequested();
			if (loaded.Item2 is not { } frame)
			{
				this.suggested = loaded.Item1;
				hint.Text = (this.suggested is null ? "无法确定 RAW 布局" : $"识别建议   {this.suggested.Summary}") + "\n请在“分组与方案”中确认格式和相位";
				return;
			}
			if (row.RunId == 0 && frame.Layout is { } inputLayout)
			{
				var format = inputLayout.Format switch
				{
					"RAW8" => "Bayer_Pattern_8", "RAW16" => inputLayout.LeftAligned ? "Bayer_Pattern_16_MSB" : "Bayer_Pattern_16",
					_ => $"Bayer_Pattern_{inputLayout.Bits}_MIPI",
				};
				this.suggested = new(inputLayout.Width, inputLayout.Height, inputLayout.RowStrideBytes, inputLayout.Bits, format,
					inputLayout.BigEndian || inputLayout.Format.StartsWith("MIPI", StringComparison.Ordinal) ? ByteOrdering.BigEndian : ByteOrdering.LittleEndian,
					Enum.TryParse<BayerPattern>(inputLayout.CfaAtFileOrigin + "_2x2", out var pattern) ? pattern : null);
			}
			this.loading = true;
			this.SetChoices("Plane", frame.Gray ? [ "原图" ] : row.Raw ? [ "原图", "R", "Gr", "Gb", "B" ] : [ "原图", "R", "G", "B" ]);
			this.loading = false;
			var pixels = await Task.Run(() => this.RenderPixels(frame, -1, ct), ct);
			ct.ThrowIfCancellationRequested();
			hint.IsVisible = false;
			this.displayed = pixels;
			var overlay = new List<Defect>(history.measured?.Details ?? []);
			// Give coincident labels a single baseline, keeping every distinct measurement rectangle.
			var areas = (history.measured?.Regions ?? []).Where(r => r.Rect.Width > 0 && r.Rect.Height > 0
				&& !(r.Name is "All" or "Ratio" && r.Rect.Width == frame.Width && r.Rect.Height == frame.Height));
			foreach (var originGroup in areas.GroupBy(r => (r.Rect.X,r.Rect.Y)))
			{
				var label = string.Join(" · ",originGroup.Select(r => r.Name));
				foreach (var rect in originGroup.Select(r => r.Rect).Distinct())
				{
					overlay.Add(new("roi", rect.X, rect.Y, rect.Width, rect.Height, 0, Reason: label));
					label = "";
				}
			}
			foreach (var review in history.reviews)
				overlay.Add(new("review", review.X, review.Y, 1, 1, 0, Reason: review.Note));
			foreach (var change in history.changes.Where(c => c.Change != "仍存在"))
				overlay.Add(change.Object with { Kind = "change" });
			this.visibleObjects = overlay;
			this.canvas.Display(frame, pixels, 1, overlay);
			if (history.a is not null)
				this.reference.Display(frame, pixels, 1, history.a.Details);
			this.UpdateDual();
			this.UpdateMarks();
			this.canvas.Locate(frame.Width / 2, frame.Height / 2);
			if (this.full)
				this.canvas.Focus();
			await this.UpdatePlotAsync();
			ct.ThrowIfCancellationRequested();
			if (mode >= 0 && this.objects.Count > 0)
			{
				this.Get<TabControl>("Details").SelectedIndex = 1;
				this.Get<ListBox>("Defects").SelectedIndex = 0;
				if (this.canvas.HideMarks)
					this.Message("已定位，按 M 显示标注。");
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			// superseded preview
		}
		catch (Exception ex)
		{
			if (!ct.IsCancellationRequested)
			{
				hint.Text = ex.Message;
				hint.IsVisible = true;
				this.Get<TextBlock>("PixelInfo").Text = row.Reason;
			}
		}
		finally
		{
			if (this.preview == stop)
				this.loading = false;
		}
	}

	internal Task JumpAsync(ResultRow row, int mode) => this.PreviewAsync(row, 0, mode);

	internal static string Describe(AnalysisResult? result, Recipe plan, string reason)
	{
		if (result is null)
			return reason.Length == 0 ? "当前版本没有测量结果。" : reason;
		var m = result.Metrics;
		var s = new StringBuilder();
		if (reason.Length > 0)
			s.AppendLine(reason);
		s.AppendLine($"{(m.Raw ? "扣黑 DN" : m.Space)} · 区域 {m.Total} · 屏蔽 {m.Masked} · 可测 {m.Detectable?.ToString() ?? "—"}");
		foreach (var c in m.Channels)
			s.AppendLine($"{c.Channel}    n={c.Count}    μ={c.Mean:F3}    σ={c.Sdv:F3}    [{c.Min:F1}, {c.Max:F1}]");
		static string Num(double? v) => v?.ToString("F6", CultureInfo.InvariantCulture) ?? "—";
		if (m.Raw && plan.Input is { } layout)
		{
			var tests = plan.Upgrade().Tests!;
			string Black(TestSettings item) => (item.Black.Dn is null ? "跟随文件 " : "独立 ") + string.Join(",",item.Black.Dn ?? layout.BlackLevelDn);
			s.AppendLine($"Ratio   ·   {Black(tests.Ratio)} DN");
			s.AppendLine($"R/G {Num(m.Rg)}    B/G {Num(m.Bg)}    Gr/Gb {Num(m.GrGb)}");
			s.AppendLine($"Color Shading   ·   各角 ÷ 中心   ·   {Black(tests.ColorShading)} DN");
			if (plan.Tests is null)
				s.AppendLine(m.Corners.Length == 4 && m.Corners.All(c => c.Rg.HasValue && c.Bg.HasValue) ? "由历史区域色比派生，原判定保留" : "缺少区域色比，需要补算");
			foreach (var r in result.Regions.Where(r => r.Name is "Center" or "TL" or "TR" or "BL" or "BR"))
			{
				var corner = m.Corners.FirstOrDefault(c => c.Name == r.Name);
				var status = corner?.Check(tests.ColorShading.Limits).Status;
				if (tests.ColorShading.Mode != "judge" && status != "无效")
					status = "仅统计";
				s.AppendLine($"{r.Name}  R/G {Num(r.Rg)}  B/G {Num(r.Bg)}   {status} {r.Error}");
				s.AppendLine($"    CS_RG {Num(r.RegionOverCenterRg)}    CS_BG {Num(r.RegionOverCenterBg)}");
			}
			foreach (var error in m.ItemErrors)
				s.AppendLine($"{error.Key}  ·  {error.Value}");
		}
		foreach (var r in result.Regions)
		{
			s.AppendLine($"{r.Name}  ({r.Rect.X},{r.Rect.Y})  {r.Rect.Width}×{r.Rect.Height}    μ {Num(r.Channels.LastOrDefault()?.Mean)}");
			if (m.Raw)
				s.AppendLine(string.Join("  ",r.Channels.Take(4).Select(c => $"{c.Channel} {c.Mean:F2} ({c.Count})")));
		}
		return s.ToString();
	}

	void FillObjects()
	{
		var mode = this.Get<ComboBox>("Kinds").SelectedIndex;
		this.objects = (this.result?.Details ?? []).Where(d => mode switch
		{
			1 => d.Kind == "point" && !d.Removed, 2 => d.Kind == "column", 3 => d.Kind == "row",
			4 => d.Kind == "cluster", 5 => d.Kind == "point" && d.Bright == 1 && !d.Removed,
			6 => d.Kind == "point" && d.Bright == 0 && !d.Removed, 7 => d.Removed,
			8 => d.Kind == "point" && !d.Removed && d.Cluster == 0, 9 => d.Kind is "row" or "column", _ => true,
		}).OrderByDescending(d => d.Kind is "row" or "column" ? d.Coverage * 1000000 : d.Kind == "cluster" ? d.Count : Math.Abs(d.Delta ?? 0)).ToArray();
		this.Get<ListBox>("Defects").ItemsSource = this.objects.Select(ObjectText).ToArray();
	}

	void FocusDefect(Defect d)
	{
		var x = d.X + d.Width / 2;
		var y = d.Y + d.Height / 2;
		this.canvas.Locate(x, y, Math.Max(d.Width, d.Height));
		this.Get<TextBlock>("PixelInfo").Text = ObjectText(d) + "   " + this.Get<TextBlock>("PixelInfo").Text;
		var pos = this.Get<ListBox>("Defects").SelectedIndex;
		if (pos >= 0)
			this.Get<Button>("NextDefect").Content = $"下一处 {pos + 1}/{this.objects.Count}";
	}

	void Navigate(int step)
	{
		if (this.objects.Count == 0)
			return;
		var box = this.Get<ListBox>("Defects");
		this.Get<TabControl>("Details").SelectedIndex = 1;
		box.SelectedIndex = box.SelectedIndex < 0 ? 0 : (box.SelectedIndex + step + this.objects.Count) % this.objects.Count;
		box.ScrollIntoView(box.SelectedIndex);
	}

	void ShowPixel(int x, int y)
	{
		if (this.canvas.Data is not { } f)
			return;
		var v = f.Value(y * f.Width + x);
		var info = $"({x}, {y})   ";
		if (f.Raw && f.Gray)
			info += $"DN {v}  ·  CFA 未确认";
		else if (f.Layout is { } l)
		{
			var phase = f.Phase(x, y);
			info += $"{new[] { "R", "Gr", "Gb", "B" }[phase]}  原始 DN {v}";
			var tests = this.displayedRecipe?.Upgrade().Tests;
			if (tests is not null)
			{
				foreach (var (label,item) in new[] { ("Ratio",tests.Ratio), ("Shading",tests.ColorShading) })
				{
					var black = (item.Black.Dn ?? l.BlackLevelDn)[phase];
					info += $"   {label} 扣 {black} → {(item.ClipBlack ? Math.Max(0,v-black) : v-black)}";
				}
			}
		}
		else
		{
			var i = 4 * (y * f.Width + x);
			info += $"RGB {f.Samples[i]}, {f.Samples[i + 1]}, {f.Samples[i + 2]}   Y′ {v:F2}";
		}
		var hit = this.result?.Details.FirstOrDefault(d => d.Kind == "point" && d.X == x && d.Y == y);
		if (hit is not null)
			info += $"   M {hit.Reference:0.##}  Δ {hit.Delta:+0.##;-0.##;0}  阈值 {hit.Threshold:+0.##;-0.##;0}";
		if (this.displayed is { } pixels)
		{
			var (u,vv) = f.Display(x,y);
			var k = (vv * f.DisplayWidth + u) * 4;
			info += $"    显示 RGB {pixels[k+2]},{pixels[k+1]},{pixels[k]}";
		}
		this.Get<TextBlock>("PixelInfo").Text = info;
		var s = new StringBuilder();
		var digits = f.Bits > 12 ? 5 : 4;
		for (var py = y - 4; py <= y + 4; ++py)
		{
			for (var px = x - 4; px <= x + 4; ++px)
			{
				var code = (uint)px < f.Width && (uint)py < f.Height ? f.Value(py * f.Width + px).ToString("0") : "·";
				s.Append(px == x && py == y ? "[" : " ");
				s.Append(code.PadLeft(digits));
				s.Append(px == x && py == y ? "]" : " ");
			}
			if (py != y + 4)
				s.AppendLine();
		}
		this.Get<TextBox>("Matrix").Text = s.ToString();
	}

	async Task RedrawAsync()
	{
		if (this.canvas.Data is not { } f)
			return;
		++this.redraw;
		var id = this.redraw;
		var plane = this.Get<ComboBox>("Plane").SelectedIndex - 1;
		this.rendering?.Cancel();
		this.rendering = new();
		var token = this.rendering.Token;
		byte[] pixels;
		try
		{
			pixels = await Task.Run(() => this.RenderPixels(f, plane, token), token);
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			return;
		}
		if (this.canvas.Data != f || this.redraw != id)
			return;
		this.displayed = pixels;
		this.canvas.Display(f, pixels, 1, this.visibleObjects);
		if (this.baseline is not null)
			this.reference.Display(f, pixels, 1, this.baseline.Details);
		this.ShowPixel(this.canvas.X, this.canvas.Y);
		this.UpdateInfo();
	}

	async Task ReviewAsync()
	{
		if (this.selected is not { } item || this.canvas.Data is null)
			throw new InvalidOperationException("请先选择可预览的图片");
		var reviewer = this.Get<TextBox>("Reviewer").Text?.Trim();
		if (string.IsNullOrEmpty(reviewer))
			throw new InvalidDataException("请填写复核人");
		var review = new Review(item.Id, item.Revision, item.RunId, this.frameIndex, this.canvas.X, this.canvas.Y,
			this.Get<ComboBox>("ReviewLabel").SelectedItem!.ToString()!, this.Get<TextBox>("ReviewNote").Text ?? "", reviewer,
			DateTimeOffset.Now.ToString("O"));
		await Task.Run(() => this.catalog!.SaveReview(review));
		await this.RefreshAsync(false);
		this.Message("人工复核已保存，自动结论保持不变。");
	}
}
