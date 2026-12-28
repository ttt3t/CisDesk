using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using global::Cis.Storage;
using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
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
				Header = title, Tag = sort, SortMemberPath = sort, Width = new DataGridLength(width),
				CanUserSort = sort.Length > 0, IsVisible = show,
				CellTemplate = new FuncDataTemplate<ResultRow>((row, _) =>
				{
					var value = read(row);
					var text = value switch
					{
						null => "—",
						double n => n.ToString("0.####", CultureInfo.InvariantCulture),
						_ => value.ToString(),
					};
					var jump = mode >= 0 && value is int n1 && n1 > 0;
					var label = new TextBlock
					{
						Text = text, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0),
						VerticalAlignment = VerticalAlignment.Center,
						FontWeight = jump || sort == "Status" ? FontWeight.SemiBold : FontWeight.Normal,
						Foreground = value is null ? muted : text is "FAIL" or "无效" or "源已变化" or "PASS → FAIL" ? error
							: text is "PASS" or "FAIL → PASS" ? success : jump ? link : normal,
					};
					var explanation = value is null ? row.Reason.Length > 0 ? row.Reason : row.State + " · 未测量或不适用"
						: sort == "RelativePath" ? row.PathName : sort == "Status" ? row.Reason : text;
					ToolTip.SetTip(label, explanation);
					if (jump)
					{
						label.Cursor = new(Avalonia.Input.StandardCursorType.Hand);
						label.TextDecorations = TextDecorations.Underline;
						label.PointerPressed += async (_, e) =>
						{
							e.Handled = true;
							this.grid.SelectedItem = row;
							await this.GuardAsync(() => this.JumpAsync(row, mode));
						};
					}
					return label;
				}),
			};
			this.grid.Columns.Add(column);
		}
		Add("文件名", "RelativePath", 166, r => r.Name);
		Add("结论", "Status", 95, r => r.State);
		Add("坏点", "Bad", 64, r => r.RawBad, 1);
		Add("孤立", "Isolated", 64, r => r.Raw ? r.Isolated : null, 8);
		Add("坏行", "Rows", 64, r => r.RawRows, 3);
		Add("坏列", "Columns", 64, r => r.RawColumns, 2);
		Add("簇数", "Clusters", 64, r => r.Raw ? r.Clusters : null, 4);
		Add("最大簇", "MaxArea", 78, r => r.Raw ? r.MaxArea : null, 4);
		Add("R/G", "Rg", 77, r => r.Rg);
		Add("A → B", "Compared", 123, r => r.Compared);
		Add("Δ点", "DeltaBad", 62, r => r.DeltaBad);
		Add("Δ线", "DeltaLines", 62, r => r.DeltaLines);
		Add("Δ簇", "DeltaClusters", 62, r => r.DeltaClusters);
		Add("类型", "Type", 70, r => r.Type);
		Add("尺寸", "Width", 120, r => r.Size);
		Add("位深", "Bits", 63, r => r.Bits);
		Add("帧数", "Frames", 62, r => r.Frames);
		Add("候选", "Candidates", 75, r => r.Raw ? r.Candidates : null, 0);
		Add("剔线", "Removed", 68, r => r.Raw ? r.Removed : null, 7);
		Add("亮点", "Bright", 63, r => r.Raw ? r.Bright : null, 5);
		Add("暗点", "Dark", 63, r => r.Raw ? r.Dark : null, 6);
		Add("坏线", "Lines", 65, r => r.Raw ? r.Lines : null, 9);
		Add("最长段", "Longest", 80, r => r.Longest);
		Add("均值", "Mean", 95, r => r.Mean);
		Add("SDV", "Sdv", 85, r => r.Sdv);
		Add("B/G", "Bg", 78, r => r.Bg);
		Add("Gr/Gb", "GrGb", 78, r => r.GrGb);
		Add("饱和", "Saturation", 88, r => r.Saturation?.ToString("P3"));
		Add("图像异常点", "Bad", 109, r => r.ImageBad, 1);
		Add("疑似横纹", "Rows", 95, r => r.Horizontal, 3);
		Add("疑似竖纹", "Columns", 95, r => r.Vertical, 2);
		Add("场景", "Scene", 85, r => r.Raw ? r.Scene : "image");
		Add("Lot", "Lot", 90, r => r.Lot);
		Add("Wafer", "Wafer", 81, r => r.Wafer);
		Add("Site", "Site", 65, r => r.Site);
		Add("Die X", "DieX", 72, r => r.DieX);
		Add("Die Y", "DieY", 72, r => r.DieY);
		Add("样本", "SampleId", 96, r => r.SampleId);
		Add("人工复核", "Label", 106, r => r.Label);
		Add("失败原因", "", 300, r => r.Reason);
		Add("重复", "Duplicate", 66, r => r.Hash is null ? null : r.Duplicate ? "是" : "否");
		Add("字节数", "Bytes", 110, r => r.Bytes);
		Add("相对路径", "RelativePath", 350, r => r.RelativePath);
		Add("修改时间", "Stamp", 172, r => new DateTime(r.Stamp, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), show: false);
		this.grid.Sorting += async (_, e) =>
		{
			e.Handled = true;
			if (e.Column.Tag is not string { Length: > 0 } key || this.catalog is null)
				return;
			this.filter = this.filter with { Sort = key, Then = this.filter.Sort == key ? this.filter.Then : this.filter.Sort,
				Descending = this.filter.Sort != key || !this.filter.Descending };
			foreach (var column in this.grid.Columns)
			{
				var text = column.Header?.ToString()?.TrimEnd('↑', '↓', ' ') ?? "";
				column.Header = column == e.Column ? text + (this.filter.Descending ? " ↓" : " ↑") : text;
			}
			await this.GuardAsync(() => this.RefreshAsync(true));
		};
		this.grid.SelectionChanged += (_, _) =>
		{
			this.Get<TextBlock>("Selection").Text = $"选中 {this.grid.SelectedItems.Count}   ·   本页 {this.current.Count}   ·   筛选 {this.count}   |   F 下一处";
			_ = this.PreviewAsync(this.grid.SelectedItem as ResultRow);
		};
		this.grid.DoubleTapped += async (_, _) => await this.GuardAsync(this.OpenFullAsync);
	}
}
