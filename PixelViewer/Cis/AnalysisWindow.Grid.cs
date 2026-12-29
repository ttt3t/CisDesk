using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using global::Cis.Batch;
using global::Cis.Codecs;
using global::Cis.Core;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;
using global::Cis.Storage;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	readonly SemaphoreSlim thumbSlot = new(1);
	readonly Dictionary<(long Revision, string? Profile), (byte[] Bytes, int W, int H)> thumbnails = [];

	// Thumbnails are disposable view-only copies. Never use their pixels for measurement or full-size review.
	Control FileCell(ResultRow row, TextBlock label)
	{
		if (row.Width is null || row.Issue != "" || row.Raw && row.Template is null && row.Plan is null && row.PreviewLayout is null)
			return label;
		var image = new Image { Width = 22, Height = 18, Margin = new(5,0,0,0), Stretch = Stretch.Uniform };
		var panel = new DockPanel();
		DockPanel.SetDock(image, Dock.Left);
		panel.Children.Add(image);
		panel.Children.Add(label);
		CancellationTokenSource? pending = null;
		image.DetachedFromVisualTree += (_, _) =>
		{
			pending?.Cancel();
			(image.Source as IDisposable)?.Dispose();
			image.Source = null;
		};
		image.AttachedToVisualTree += async (_, _) =>
		{
			pending = new();
			var ct = pending.Token;
			var identity = (row.Revision, row.Plan ?? row.Template ?? row.PreviewLayout);
			var db = this.catalog;
			try
			{
				if (!this.thumbnails.TryGetValue(identity, out var thumbnail))
				{
					await Task.Delay(180, ct);
					await this.thumbSlot.WaitAsync(ct);
					try
					{
						thumbnail = await Task.Run(() =>
						{
							var recipe = row.PreviewRecipe(new Recipe());
							var frame = BatchEngine.Preview(row, recipe, 0, ct);
							var step = Math.Max(1, (Math.Max(frame.Width, frame.Height) + 47) / 48);
							return (PreviewPixels.Bgra(frame, step, -1, 1, true, ct), (frame.DisplayWidth + step - 1) / step,
								(frame.DisplayHeight + step - 1) / step);
						}, ct);
					}
					finally
					{
						this.thumbSlot.Release();
					}
					if (ct.IsCancellationRequested || this.catalog != db)
						return;
					if (this.thumbnails.Count >= 96)
						this.thumbnails.Remove(this.thumbnails.Keys.First());
					this.thumbnails[identity] = thumbnail;
				}
				var bitmap = new WriteableBitmap(new(thumbnail.W,thumbnail.H),new(96,96),PixelFormat.Bgra8888,AlphaFormat.Unpremul);
				using (var buffer = bitmap.Lock())
				{
					for (var y = 0; y < thumbnail.H; ++y)
						Marshal.Copy(thumbnail.Bytes,y * thumbnail.W * 4,buffer.Address + buffer.RowBytes * y,thumbnail.W * 4);
				}
				image.Source = bitmap;
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
			catch (Exception ex)
			{
				ToolTip.SetTip(image, ex.Message);
			}
		};
		return panel;
	}

	// Measure the current page in the grid font. Keep room for measurements on narrow screens.
	void FitNameColumn()
	{
		if (this.grid.Bounds.Width <= 0 || this.current.Count == 0)
			return;
		var probe = new TextBlock { FontFamily = this.FontFamily, FontSize = 12 };
		var width = Math.Max(150, this.filter.Widths?.GetValueOrDefault("FileName") ?? 0);
		foreach (var row in this.current)
		{
			probe.Text = row.Name;
			probe.Measure(Size.Infinity);
			width = Math.Max(width, Math.Ceiling(probe.DesiredSize.Width) + 44);
		}
		this.grid.Columns[0].Width = new(Math.Min(width, Math.Max(150, Math.Floor(this.grid.Bounds.Width * .59))));
	}

	// Use strongly typed accessors. SQL sorting always applies before paging.
	void SetupColumns()
	{
		var normal = Brush.Parse("#253953");
		var link = Brush.Parse("#006C75");
		var error = Brush.Parse("#BA4231");
		var success = Brush.Parse("#007352");
		var muted = Brush.Parse("#8291A5");
		void Add(string title, string sort, int width, Func<ResultRow, object?> read, int mode = -1, bool show = true)
		{
			var column = new DataGridTemplateColumn
			{
				Header = this.CreateHeader(title, sort), Tag = sort, SortMemberPath = sort, Width = new DataGridLength(width),
				CanUserSort = false, IsVisible = show,
				CellTemplate = new FuncDataTemplate<ResultRow>((row, _) =>
				{
					var value = read(row);
					var text = value switch
					{
						null => "—",
						double n when sort == "Rg" => n.ToString(n != Math.Round(n, 4) && (Math.Round(n,4) == this.filter.Low || Math.Round(n,4) == this.filter.High) ? "0.0000####" : "F4", CultureInfo.InvariantCulture),
						double n => n.ToString("0.####", CultureInfo.InvariantCulture),
						int n => n.ToString("N0", CultureInfo.InvariantCulture),
						_ => value.ToString(),
					};
					var jump = sort is "Rg" or "Bg" && value is double || sort.StartsWith("Cs") && value is double || sort == "WorstCorner" && value is not null || mode >= 0 && value is int n1 && n1 > 0;
					var label = new TextBlock
					{
						Tag = sort, Text = text, TextAlignment = value is int or double or long || sort is "ScanSaturation" or "Saturation" ? TextAlignment.Right : TextAlignment.Left, FontSize = 12,
						TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.None, MaxLines = 1, ClipToBounds = true,
						Margin = new Thickness(5, 1), MinHeight = 16,
						VerticalAlignment = VerticalAlignment.Center,
						FontWeight = jump || sort == "Status" ? FontWeight.SemiBold : FontWeight.Normal,
						Foreground = value is null ? muted : text is "FAIL" or "无效" or "源已变化" or "PASS → FAIL" ? error
							: text is "PASS" or "FAIL → PASS" ? success : jump ? link : normal,
					};
					var explanation = value is null ? row.Reason.Length > 0 ? row.Reason : row.State + " · 未测量或不适用"
						: sort == "RelativePath" ? row.PathName : sort == "Status" ? row.Reason : text;
					ToolTip.SetTip(label, sort switch
					{
						"FileName" => row.PathName,
						"SceneGroup" or "ScanMean" or "Confidence" or "ScanSaturation" or "CutDn" => $"{row.SceneGroup} · {row.SceneSource}  {row.Evidence}",
						"Rg" or "Bg" => row.RatioHint,
						"CsRgMin" or "CsRgMax" or "CsBgMin" or "CsBgMax" or "WorstCorner" => row.ColorHint(sort),
						"Resolution" => $"{row.DetectedFormat}  {row.LayoutSource}  {row.Size}  {row.Evidence}",
						_ => explanation,
					});
					if (jump)
					{
						label.Background = Brushes.Transparent;
						label.Cursor = new(Avalonia.Input.StandardCursorType.Hand);
						label.TextDecorations = TextDecorations.Underline;
						label.PointerPressed += async (_, e) =>
						{
							e.Handled = true;
							if (!e.GetCurrentPoint(label).Properties.IsLeftButtonPressed)
								return;
							this.grid.SelectedItem = row;
							if (sort.StartsWith("Cs") || sort == "WorstCorner")
							{
								var colors = row.Colors!;
								var sample = sort switch { "CsRgMin" => colors.RgMin, "CsBgMin" => colors.BgMin, "CsRgMax" => colors.RgMax, "CsBgMax" => colors.BgMax, _ => colors.Worst };
								if (sample is not null)
								{
									await this.PreviewAsync(row,sample.Frame);
									this.Get<TabControl>("Details").SelectedIndex = 2;
									if (this.result?.Regions.FirstOrDefault(r => r.Name == sample.Corner) is { } corner)
									{
										var rect = corner.Rect;
										this.canvas.Locate(rect.X+rect.Width/2,rect.Y+rect.Height/2,Math.Max(rect.Width,rect.Height));
										this.Message($"第 {sample.Frame+1} 帧 · {corner.Name} · {sample.Field} {sample.Value:F6} · 右键调整 Color Shading");
									}
								}
								return;
							}
							if (sort is "Rg" or "Bg")
							{
								this.Get<TabControl>("Details").SelectedIndex = 2;
								return;
							}
							await this.GuardAsync(() => this.JumpAsync(row, mode));
						};
					}
					return sort == "FileName" ? this.FileCell(row, label) : label;
				}),
			};
			this.grid.Columns.Add(column);
		}
		Add("文件名", "FileName", 150, r => r.Name);
		this.grid.SizeChanged += (_, e) =>
		{
			if (e.WidthChanged)
				this.FitNameColumn();
		};
		Add("分辨率", "Resolution", 88, r => r.Size);
		Add("场景", "SceneGroup", 88, r => r.SceneSource == "画面均值" ? $"{r.SceneGroup} · 自动" : r.SceneGroup == "待确认" && !string.IsNullOrEmpty(r.Suggestion) ? "建议 " + r.Suggestion : r.SceneGroup);
		Add("格式", "DetectedFormat", 86, r => r.DetectedFormat);
		Add("位深", "Bits", 54, r => r.Bits);
		Add("全图均值", "ScanMean", 81, r => r.ScanMean);
		Add("饱和率", "ScanSaturation", 75, r => r.ScanSaturation?.ToString("P2"));
		Add("扩展名", "Extension", 63, r => r.Extension);
		Add("字节数", "Bytes", 87, r => r.Bytes);
		Add("置信度", "Confidence", 65, r => r.Confidence);
		Add("分界 DN", "CutDn", 77, r => r.CutDn);
		Add("R/G", "Rg", 76, r => r.Rg);
		Add("B/G", "Bg", 76, r => r.Bg);
		Add("CS_RG 最小", "CsRgMin", 92, r => r.CsRgMin, show:false);
		Add("CS_RG 最大", "CsRgMax", 92, r => r.CsRgMax, show:false);
		Add("CS_BG 最小", "CsBgMin", 92, r => r.CsBgMin, show:false);
		Add("CS_BG 最大", "CsBgMax", 92, r => r.CsBgMax, show:false);
		Add("最差角", "WorstCorner", 86, r => r.Colors?.Worst is { } w ? $"{w.Corner} · 帧 {w.Frame+1}" : null, show:false);
		Add("结论", "Status", 90, r => r.State);
		Add("坏点", "RawBad", 64, r => r.RawBad, 1);
		Add("孤立", "Isolated", 64, r => r.Raw ? r.Isolated : null, 8);
		Add("坏行", "RawRows", 64, r => r.RawRows, 3);
		Add("坏列", "RawColumns", 64, r => r.RawColumns, 2);
		Add("簇数", "Clusters", 64, r => r.Raw ? r.Clusters : null, 4);
		Add("最大簇", "MaxArea", 78, r => r.Raw ? r.MaxArea : null, 4);
		Add("A → B", "Compared", 123, r => r.Compared);
		Add("Δ点", "DeltaBad", 62, r => r.DeltaBad);
		Add("Δ线", "DeltaLines", 62, r => r.DeltaLines);
		Add("Δ簇", "DeltaClusters", 62, r => r.DeltaClusters);
		Add("类型", "Type", 70, r => r.Type);
		Add("帧数", "Frames", 62, r => r.Frames);
		Add("候选", "Candidates", 75, r => r.Raw ? r.Candidates : null, 0);
		Add("剔线", "Removed", 68, r => r.Raw ? r.Removed : null, 7);
		Add("亮点", "Bright", 63, r => r.Raw ? r.Bright : null, 5);
		Add("暗点", "Dark", 63, r => r.Raw ? r.Dark : null, 6);
		Add("坏线", "Lines", 65, r => r.Raw ? r.Lines : null, 9);
		Add("最长段", "Longest", 80, r => r.Longest);
		Add("均值", "Mean", 95, r => r.Mean);
		Add("SDV", "Sdv", 85, r => r.Sdv);
		Add("Gr/Gb", "GrGb", 78, r => r.GrGb);
		Add("饱和", "Saturation", 88, r => r.Saturation?.ToString("P3"));
		Add("图像异常点", "ImageBad", 109, r => r.ImageBad, 1);
		Add("疑似横纹", "Horizontal", 95, r => r.Horizontal, 3);
		Add("疑似竖纹", "Vertical", 95, r => r.Vertical, 2);
		Add("源 HBin", "HBin", 90, r => r.HBin);
		Add("源 SBin", "SBin", 90, r => r.SBin);
		Add("解析来源", "LayoutSource", 110, r => r.LayoutSource);
		Add("场景来源", "SceneSource", 110, r => r.SceneSource);
		Add("识别状态", "LayoutState", 125, r => r.LayoutState);
		Add("规则", "RuleName", 110, r => r.RuleName);
		Add("A 结论", "Previous", 100, r => r.Previous);
		Add("备注", "Note", 180, r => r.Note);
		Add("Lot", "Lot", 90, r => r.Lot);
		Add("Wafer", "Wafer", 81, r => r.Wafer);
		Add("Site", "Site", 65, r => r.Site);
		Add("Die X", "DieX", 72, r => r.DieX);
		Add("Die Y", "DieY", 72, r => r.DieY);
		Add("样本", "SampleId", 96, r => r.SampleId);
		Add("人工复核", "Label", 106, r => r.Label);
		Add("失败原因", "Reason", 300, r => r.Reason);
		Add("重复", "Duplicate", 66, r => r.Hash is null ? null : r.Duplicate ? "是" : "否");
		Add("相对路径", "RelativePath", 350, r => r.RelativePath);
		Add("修改时间", "Stamp", 172, r => new DateTime(r.Stamp, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), show: false);
		this.grid.Sorting += (_, e) => e.Handled = true;
		this.grid.SelectionChanged += (_, _) =>
		{
			if (this.binding)
				return;
			foreach (var item in this.current)
				this.picked.Remove(item.Id);
			foreach (var item in this.grid.SelectedItems.OfType<ResultRow>())
				this.picked.Add(item.Id);
			this.SelectionInfo();
			_ = this.PreviewAsync(this.grid.SelectedItem as ResultRow);
		};
		this.grid.DoubleTapped += async (_, e) =>
		{
			if (e.Source is Control c && c.FindAncestorOfType<DataGridCell>() is not null)
				await this.GuardAsync(this.OpenFullAsync);
		};
		var copy = new MenuItem { Header = "复制完整路径" };
		copy.Click += async (_, _) =>
		{
			if (this.selected is { } item && this.Clipboard is { } clipboard)
				await clipboard.SetTextAsync(item.PathName);
		};
		var scene = new MenuItem { Header = "设置场景…" };
		scene.Click += async (_, _) => await this.GuardAsync(() => this.EditPlanAsync("scene"));
		var container = new MenuItem { Header = "加入所在目录" };
		container.Click += async (_, _) =>
		{
			if (this.selected is { } item && this.operation is null)
				await this.GuardAsync(() => this.ImportAsync([ System.IO.Path.GetDirectoryName(item.PathName)! ]));
		};
		var layout = new MenuItem { Header = "修改解析…" };
		layout.Click += async (_, _) => await this.GuardAsync(() => this.EditPlanAsync());
		var ratio = new MenuItem { Header = "调整 Ratio…" };
		ratio.Click += async (_, _) => await this.GuardAsync(() => this.EditPlanAsync("ratio"));
		var shading = new MenuItem { Header = "调整 Color Shading…" };
		shading.Click += async (_, _) => await this.GuardAsync(() => this.EditPlanAsync("colorShading"));
		var actions = new ContextMenu { Items = { layout, scene, ratio, shading, copy, container } };
		this.grid.ContextRequested += async (_, e) =>
		{
			if (e.Source is not Control hit)
				return;
			e.Handled = true;
			if (hit.FindAncestorOfType<DataGridColumnHeader>(true) is { Content: Control { Tag: string key } } header)
				await this.GuardAsync(() => this.ShowColumnFilterAsync(key, header));
			else if (hit.FindAncestorOfType<DataGridCell>(true) is { DataContext: ResultRow row })
			{
				if (!this.grid.SelectedItems.Contains(row))
					this.grid.SelectedItem = row;
				scene.IsEnabled = layout.IsEnabled = ratio.IsEnabled = shading.IsEnabled = row.Raw;
				actions.Open(this.grid);
			}
		};
	}
}
