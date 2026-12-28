using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using global::Cis.Batch;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using static Carina.PixelViewer.Cis.DeskDialog;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	// Per-resolution cutoffs are stored as fractions so different native bit depths stay comparable.
	async Task AutoSettingsAsync()
	{
		if (this.catalog is not { } db)
			return;
		var rows = await Task.Run(() => db.Query(0, new(Group: "RAW"), 0, -1, false).Rows);
		var dialog = new DeskDialog("自动识别   ·   全图均值", 805, 660);
		var sizes = new TextBox
		{
			Text = db.Preference("raw-sizes") ?? Library.DefaultSizes, TextWrapping = TextWrapping.Wrap,
			AcceptsReturn = true, Height = 80, FontSize = 13,
		};
		dialog.Body.Children.Add(Hint("每张 RAW 独立识别。常用分辨率用于候选排序，仍会校验长度与像素排列。已有模板和手工锁定优先。"));
		dialog.Body.Children.Add(Field("项目常用分辨率 · 逗号或空格分隔", sizes, 718));
		var groups = rows.Where(r => r.ScanMean.HasValue && r.Bits.HasValue).GroupBy(r => r.Size)
			.OrderByDescending(g => g.Count()).ToArray();
		dialog.Body.Children.Add(Hint($"已取得 {groups.Sum(g => g.Count())} / {rows.Count} 张全图均值，分为 {groups.Length} 种分辨率。低于分界记为 Dark，达到分界记为 Light。留空使用自动分界。"));
		var fields = new List<(string Key, TextBox Input, int Scale)>();
		foreach (var group in groups)
		{
			var first = group.First();
			var key = $"mean/{first.Width}x{first.Height}";
			var scale = (1 << (int)first.Bits!.Value) - 1;
			var manual = db.Preference(key);
			var input = new TextBox { PlaceholderText = "自动", Width = 120 };
			if (!string.IsNullOrEmpty(manual))
				input.Text = (double.Parse(manual, CultureInfo.InvariantCulture) * scale).ToString("G12", CultureInfo.InvariantCulture);
			fields.Add((key, input, scale));
			var panel = new Grid { ColumnDefinitions = new("*,145"), Margin = new(0, 6) };
			var means = group.Select(r => r.ScanMean!.Value / ((1 << (int)r.Bits!.Value) - 1)).ToArray();
			var level = first.CutDn / scale;
			var split = level.HasValue ? $"分界 {first.CutDn:F2} DN ({level:P2})" : "单群 · ≤12% 暗 / ≥20% 亮";
			var counts = group.GroupBy(r => r.Prediction ?? "待确认").Select(g => $"{g.Key} {g.Count()}");
			panel.Children.Add(new StackPanel
			{
				Spacing = 3,
				Children =
				{
					new TextBlock { Text = $"{group.Key}   ·   {string.Join("    ", counts)}", FontWeight = FontWeight.SemiBold },
					Hint($"均值范围 {means.Min():P2} ～ {means.Max():P2}    {split}"),
					Hint($"饱和像素 ≥ 90% 的图共 {group.Count(r => r.ScanSaturation >= .90)} 张。饱和率独立统计。"),
				},
			});
			var field = Field($"手动分界 · {first.Bits} 位 DN", input, 140);
			Grid.SetColumn(field, 1);
			panel.Children.Add(field);
			dialog.Body.Children.Add(panel);
		}
		dialog.Body.Children.Add(Hint("均值使用解包后的原始 DN，不扣黑、不调增益。不同位深按满量程折算后比较。单一亮度群默认 ≤12% 判暗、≥20% 判亮，中间待确认。规则匹配或手工确认后才能执行正式判退。"));
		var updates = new Dictionary<string, string>();
		dialog.Action("恢复默认", () =>
		{
			sizes.Text = Library.DefaultSizes;
			foreach (var (_, input, _) in fields)
				input.Text = "";
		});
		dialog.Action("保存并重新识别", () =>
		{
			try
			{
				var text = sizes.Text?.Trim() ?? "";
				_ = Library.ParseSizes(text);
				updates["raw-sizes"] = text;
				foreach (var (key, box, scale) in fields)
				{
					var value = box.Text?.Trim() ?? "";
					if (value.Length == 0)
						updates[key] = "";
					else if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dn) && dn > 0 && dn <= scale)
						updates[key] = (dn / scale).ToString("R", CultureInfo.InvariantCulture);
					else
						throw new FormatException($"请输入大于 0 且不超过 {scale} 的 DN，或留空。");
				}
				dialog.Close(true);
			}
			catch (FormatException ex)
			{
				dialog.Message.Text = ex.Message;
			}
		}, true);
		if (!await dialog.ShowDialog<bool>(this))
			return;
		foreach (var (key, value) in updates)
			db.Remember(key, value);
		await this.BusyAsync(ct =>
		{
			new Library(db).Recognize(ct);
			return Task.CompletedTask;
		});
		this.runId = this.compareId = 0;
		this.ResetFilter();
		await this.LoadRunsAsync();
		this.Message("已重新按分辨率计算亮暗场。历史测量和判退未改动。");
	}
}
