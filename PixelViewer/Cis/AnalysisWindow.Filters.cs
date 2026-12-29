using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	readonly Dictionary<string, string> captions = [];
	readonly Dictionary<string, TextBlock> titles = [];
	readonly HashSet<long> picked = [];
	CancellationTokenSource? query;
	int selectOnPage = -1;
	string selectionKey = "";

	static bool Category(string key) => key is "Resolution" or "SceneGroup" or "Extension" or "Status" or "Site" or "Type"
		or "Compared" or "LayoutSource" or "SceneSource" or "LayoutState" or "RuleName" or "Previous" or "Label" or "DetectedFormat" or "Confidence" or "Bits" or "WorstCorner";
	static bool FreeText(string key) => key is "FileName" or "RelativePath" or "Note" or "Reason" or "SampleId" or "Lot" or "Wafer";

	// A single line leaves the full header available as a right-click target.
	Control CreateHeader(string title, string key)
	{
		this.captions[key] = title;
		var label = new TextBlock
		{
			Text = title, Tag = key, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
			Cursor = new(StandardCursorType.Hand), Background = Brushes.Transparent,
		};
		this.titles[key] = label;
		ToolTip.SetTip(label, "左键排序，Shift 追加排序，右键筛选");
		label.PointerPressed += async (_, e) =>
		{
			if (!e.GetCurrentPoint(label).Properties.IsLeftButtonPressed)
				return;
			e.Handled = true;
			var order = (this.filter.Order ?? []).ToList();
			var found = order.FindIndex(t => t.TrimStart('-') == key);
			var next = found < 0 ? key : order[found] == key ? "-" + key : "";
			if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift))
				order.Clear();
			else if (found >= 0)
				order.RemoveAt(found);
			if (next.Length != 0)
				order.Insert(Math.Clamp(found < 0 ? order.Count : found, 0, order.Count), next);
			this.filter = this.filter with { Order = order.ToArray(), Reference = null };
			await this.GuardAsync(() => this.RefreshAsync(true));
		};
		return label;
	}

	void ApplyState(Filter value)
	{
		this.filter = value;
		if (this.catalog is not null)
			_ = this.GuardAsync(() => this.RefreshAsync(true));
	}

	// The popup edits one column at a time. The table changes only on Apply or Enter.
	async Task ShowColumnFilterAsync(string key, Control anchor)
	{
		if (this.catalog is not { } db)
			return;
		var category = Category(key);
		var text = FreeText(key);
		var filter = this.ActiveFilter;
		var box = new TextBox
		{
			Name = "Filter" + key, Text = filter.Columns?.GetValueOrDefault(key),
			PlaceholderText = category ? "搜索可选项" : text ? "包含文字，= 开头精确匹配" : "例如 ≥10、10..50 或 !10..50",
		};
		var panel = new StackPanel { Width = 278, Spacing = 7, Background = Brushes.White, Margin = new(1) };
		var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
		panel.Children.Add(new TextBlock { Text = "筛选 · " + this.captions[key], FontWeight = FontWeight.SemiBold });
		panel.Children.Add(box);
		var choices = new StackPanel();
		var reference = new TextBox { Text = filter.Reference?.ToString(CultureInfo.InvariantCulture), PlaceholderText = "按与参考值的偏差排序，可留空" };
		var error = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, IsVisible = false };
		var buttons = new WrapPanel();
		Button Action(Panel owner, string title, Action click)
		{
			var button = new Button { Content = title, FontSize = 12, MinHeight = 24, Padding = new(7, 2), Margin = new(0,0,3,2) };
			button.Click += (_, _) => click();
			owner.Children.Add(button);
			return button;
		}
		if (category)
		{
			var dist = new Distribution();
			var id = this.runId;
			await Task.Run(() => db.Query(id, filter, 0, 0, false, dist, choicesFor: key));
			foreach (var (value, count) in dist.Groups[key].OrderByDescending(p => p.Value).ThenBy(p => p.Key))
			{
				var selected = filter.Choices?.GetValueOrDefault(key)?.Contains(value) == true || key == "Site" && value == filter.Site;
				choices.Children.Add(new CheckBox { Content = $"{value}    {count:N0}", Tag = value, IsChecked = selected, MinHeight = 25, FontSize = 12 });
			}
			box.TextChanged += (_, _) =>
			{
				var term = box.Text ?? "";
				if (key == "Resolution")
					term = term.Replace('x','×').Replace('X','×');
				foreach (var item in choices.Children.OfType<CheckBox>())
					item.IsVisible = ((string)item.Tag!).Contains(term, StringComparison.OrdinalIgnoreCase);
			};
			foreach (var label in new[] { "全选", "反选", "全不选" })
				Action(buttons, label, () =>
				{
					foreach (var item in choices.Children.OfType<CheckBox>().Where(c => c.IsVisible))
						item.IsChecked = label == "全选" || label == "反选" && item.IsChecked != true;
				});
			panel.Children.Add(buttons);
			panel.Children.Add(new ScrollViewer { MaxHeight = 230, Content = choices });
		}
		else if (!text)
		{
			foreach (var value in new[] { "有值", "无值", "未测", "不适用", "计算失败" })
				Action(buttons, value, () => box.Text = value);
			panel.Children.Add(buttons);
			if (key == "Rg")
			{
				panel.Children.Add(new TextBlock { Text = "区间内  0.75..0.83     区间外  !0.75..0.83", FontSize = 12 });
				panel.Children.Add(reference);
				var dist = new Distribution();
				var id = this.runId;
				await Task.Run(() => db.Query(id, filter, 0, 0, false, dist));
				var bins = new WrapPanel();
				if (filter.Low is { } low)
					Action(bins, $"偏低 {dist.Below:N0}", () => box.Text = "<" + low.ToString(CultureInfo.InvariantCulture));
				if (filter.Low is not null && filter.High is not null)
					Action(bins, $"范围内 {dist.Within:N0}", () => box.Text = FormattableString.Invariant($"{filter.Low}..{filter.High}"));
				if (filter.High is { } high)
					Action(bins, $"偏高 {dist.Above:N0}", () => box.Text = ">" + high.ToString(CultureInfo.InvariantCulture));
				Action(bins, $"无值 {dist.Missing:N0}", () => box.Text = "无值");
				panel.Children.Add(bins);
			}
			else if (key is "Saturation" or "ScanSaturation")
				panel.Children.Add(new TextBlock { Text = "占比按 0 到 1 输入，90% 填 0.9", FontSize = 12 });
		}

		void Apply()
		{
			var updated = this.filter;
			if (category)
			{
				var keys = choices.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray();
				var active = new Dictionary<string, string[]>(updated.Choices ?? []);
				if (keys.Length == 0)
					active.Remove(key);
				else
					active[key] = keys;
				updated = updated with { Choices = active, Site = key == "Site" ? null : updated.Site };
			}
			else
			{
				var expression = box.Text?.Trim() ?? "";
				var columns = new Dictionary<string,string>(updated.Columns ?? []);
				if (expression == "")
					columns.Remove(key);
				else
					columns[key] = expression;
				updated = updated with { Columns = columns };
				try
				{
					if (!text && expression.Length > 0)
					{
						var condition = ColumnCondition.Parse(expression, key is not ("CsRgMin" or "CsRgMax" or "CsBgMin" or "CsBgMax" or "Rg" or "Bg" or "GrGb" or "Mean" or "Sdv" or "Saturation" or "ScanMean" or "CutDn" or "ScanSaturation"));
						if (key == "Rg")
						{
							if (condition.Op is "inside" or "outside")
								updated = updated with { Low = condition.First, High = condition.Second };
							else if (condition.Op is "<" or "<=" or ">" or ">=")
								updated = updated with { Low = condition.Op[0] == '>' ? condition.First : null, High = condition.Op[0] == '<' ? condition.First : null };
						}
					}
					if (key == "Rg")
					{
						double? number = string.IsNullOrWhiteSpace(reference.Text) ? null : double.Parse(reference.Text, CultureInfo.InvariantCulture);
						if (number is { } n && !double.IsFinite(n))
							throw new FormatException("请输入有限的参考值");
						updated = updated with { Reference = number, Order = number.HasValue ? [ "-Rg" ] : updated.Order };
						if (expression.Length == 0)
							updated = updated with { Low = null, High = null };
					}
				}
				catch (FormatException ex)
				{
					error.Text = ex.Message;
					error.IsVisible = true;
					return;
				}
			}
			flyout.Hide();
			this.ApplyState(updated);
		}
		panel.Children.Add(error);
		var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
		Action(footer, "清除此列", () =>
		{
			flyout.Hide();
			this.ClearColumn(key);
		});
		Action(footer, "取消", flyout.Hide);
		var apply = Action(footer, "应用", Apply);
		apply.Background = Brush.Parse("#205AB4");
		apply.Foreground = Brushes.White;
		panel.Children.Add(footer);
		panel.KeyDown += (_, e) =>
		{
			if (e.Key is not (Key.Enter or Key.Escape))
				return;
			e.Handled = true;
			if (e.Key == Key.Enter)
				Apply();
			else
				flyout.Hide();
		};
		flyout.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
		if (this.catalog == db && anchor.IsLoaded)
		{
			FlyoutBase.SetAttachedFlyout(anchor, flyout);
			flyout.Closed += (_, _) => anchor.ClearValue(FlyoutBase.AttachedFlyoutProperty);
			flyout.ShowAt(anchor);
		}
	}

	void ClearColumn(string key)
	{
		var columns = new Dictionary<string,string>(this.filter.Columns ?? []);
		var choices = new Dictionary<string,string[]>(this.filter.Choices ?? []);
		columns.Remove(key);
		choices.Remove(key);
		var updated = this.filter with { Columns = columns, Choices = choices };
		if (key == "Rg")
			updated = updated with { Low = null, High = null, Reference = null };
		if (key == "Site")
			updated = updated with { Site = null };
		this.ApplyState(updated);
	}

	void SyncFilters()
	{
		var chips = this.Get<WrapPanel>("Conditions");
		chips.Children.Clear();
		void Chip(string title, Action remove, string? key = null)
		{
			var chip = new Button { Content = title + "   ×", Margin = new(0, 1, 4, 2), FontSize = 11, Padding = new(5, 0),
				MinHeight = 20, Height = 21, MaxWidth = 230, Background = Brush.Parse("#E1EDFC") };
			ToolTip.SetTip(chip, title + "  ·  点击移除");
			chip.Click += (_, _) => remove();
			if (key is not null)
				chip.ContextRequested += async (_, e) =>
				{
					e.Handled = true;
					await this.GuardAsync(() => this.ShowColumnFilterAsync(key, chip));
				};
			chips.Children.Add(chip);
		}
		var f = this.filter;
		if (f.Text != "")
			Chip("搜索 " + f.Text, () => this.ApplyState(this.filter with { Text = "" }));
		if (f.Operator != "" || f.Operator2 != "")
			Chip($"{f.Field}{f.Operator}{f.Value} {(f.Either ? "或" : "且")} {f.Field2}{f.Operator2}{f.Value2}", () => this.ApplyState(this.filter with { Operator = "", Operator2 = "" }));
		if (f.Group != "全部")
			Chip(f.Group, () => this.ApplyState(this.filter with { Group = "全部" }));
		var probe = new TextBlock { FontFamily = this.FontFamily, FontSize = 12, FontWeight = FontWeight.SemiBold };
		foreach (var column in this.grid.Columns)
		{
			var key = (string)column.Tag!;
			var label = this.titles[key];
			var expr = Category(key) ? string.Join(",", f.Choices?.GetValueOrDefault(key) ?? []) : f.Columns?.GetValueOrDefault(key) ?? "";
			if (key == "Site" && f.Site is not null)
				expr = f.Site;
			var order = f.Order ?? [];
			var pos = Array.FindIndex(order, x => x.TrimStart('-') == key);
			var sort = pos < 0 ? "" : (order[pos].StartsWith('-') ? "↓" : "↑") + (order.Length > 1 ? (pos + 1).ToString() : "");
			label.Text = this.captions[key] + sort + (expr.Length > 0 ? " •" : "");
			label.Foreground = Brush.Parse(expr.Length > 0 ? "#1759B5" : "#283C56");
			probe.Text = label.Text;
			probe.Measure(Size.Infinity);
			column.MinWidth = Math.Ceiling(probe.DesiredSize.Width) + 14;
			if (expr != "")
				Chip(this.captions[key] + " " + expr, () => this.ClearColumn(key), key);
		}
		this.Get<Button>("Reset").IsVisible = f.Narrowed;
	}

	void SelectionInfo()
	{
		var scope = this.Get<ComboBox>("Scope").SelectedIndex;
		var n = scope switch { 1 => this.count, 2 => this.picked.Count, 4 => this.current.Count, _ => -1 };
		var label = n >= 0 ? $"{(scope == 1 ? "命中" : scope == 2 ? "已选" : "本页")} {n}" : scope == 0 ? "全项目" : "已标注";
		this.Get<TextBlock>("AnalyzeLabel").Text = "分析 " + label;
		this.Get<TextBlock>("ExportLabel").Text = "导出 " + label;
		this.Get<TextBlock>("Selection").Text = $"已选 {this.picked.Count:N0}   ·   本页 {this.current.Count}   ·   命中 {this.count:N0}";
	}
}
