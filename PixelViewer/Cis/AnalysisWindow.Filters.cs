using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Carina.PixelViewer.Cis.DeskDialog;

namespace Carina.PixelViewer.Cis;

sealed partial class AnalysisWindow
{
	readonly Dictionary<string, string> captions = [];
	readonly Dictionary<string, TextBlock> titles = [];
	readonly Dictionary<string, Control> editors = [];
	readonly HashSet<long> picked = [];
	readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
	Action? pendingEdit;
	CancellationTokenSource? query;
	Distribution distribution = new();
	bool syncing;
	bool folded;
	int selectOnPage = -1;
	string selectionKey = "";
	double facetHeight = 152;

	static bool Category(string key) => key is "Resolution" or "SceneGroup" or "Extension" or "Status" or "Site" or "Type"
		or "Compared" or "LayoutSource" or "SceneSource" or "LayoutState" or "RuleName" or "Previous" or "Label" or "DetectedFormat" or "Confidence";
	static bool FreeText(string key) => key is "FileName" or "RelativePath" or "Note" or "Reason" or "SampleId" or "Lot" or "Wafer";

	// The header owns both rows, so resize, freeze and horizontal scrolling cannot drift apart.
	Control CreateHeader(string title, string key)
	{
		this.captions[key] = title;
		var header = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(3,0,-10,0) };
		var label = new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Cursor = new(StandardCursorType.Hand) };
		this.titles[key] = label;
		label.PointerPressed += async (_, e) =>
		{
			e.Handled = true;
			if (!e.GetCurrentPoint(label).Properties.IsLeftButtonPressed)
				return;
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
		var row = new Grid { ColumnDefinitions = new("*,Auto"), Height = 23 };
		row.Children.Add(label);
		var menu = new Button { Content = "▾", FontSize = 12, Padding = new(2, 0), MinHeight = 18, Height = 21, Background = Brushes.Transparent };
		menu.Click += async (_, e) => { e.Handled = true; await this.GuardAsync(() => this.AdvancedAsync(key)); };
		Grid.SetColumn(menu, 1);
		row.Children.Add(menu);
		header.Children.Add(row);
		Control editor;
		if (Category(key))
		{
			var button = new Button { Name = "Filter" + key, Padding = new(3, 0), Content = "不限", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 26 };
			button.Click += async (_, e) => { e.Handled = true; await this.GuardAsync(() => this.AdvancedAsync(key)); };
			editor = button;
		}
		else
		{
			var box = new TextBox { Name = "Filter" + key, PlaceholderText = FreeText(key) ? "关键字" : "≥ / ..", FontSize = 12, Padding = new(3, 1),
				MinHeight = 26, Height = 27, VerticalContentAlignment = VerticalAlignment.Center };
			this.Watch(box, () => this.ApplyExpression(key, box));
			editor = box;
		}
		this.editors[key] = editor;
		header.Children.Add(editor);
		return header;
	}

	void Watch(TextBox box, Action submit)
	{
		box.TextChanged += (_, _) =>
		{
			if (this.syncing || this.binding || !box.IsFocused)
				return;
			this.pendingEdit = submit;
			this.debounce.Stop();
			this.debounce.Start();
		};
		box.KeyDown += (_, e) =>
		{
			if (e.Key is not (Key.Enter or Key.Escape))
				return;
			e.Handled = true;
			this.debounce.Stop();
			this.pendingEdit = null;
			if (e.Key == Key.Enter)
				submit();
			else
			{
				this.Focus();
				this.SyncFilters(true);
			}
		};
	}

	void SetupFilters()
	{
		this.debounce.Tick += (_, _) =>
		{
			this.debounce.Stop();
			var edit = this.pendingEdit;
			this.pendingEdit = null;
			edit?.Invoke();
		};
		this.Watch(this.Get<TextBox>("Search"), () => this.ApplyState(this.filter with { Text = this.Get<TextBox>("Search").Text?.Trim() ?? "" }));
		this.Watch(this.Get<TextBox>("Site"), () => this.SetChoice("Site", (this.Get<TextBox>("Site").Text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)));
		this.Watch(this.Get<TextBox>("Low"), () => this.ApplyRatio(""));
		this.Watch(this.Get<TextBox>("High"), () => this.ApplyRatio(""));
		this.Get<CheckBox>("Outside").IsCheckedChanged += (_, _) => { if (!this.syncing) this.ApplyRatio(""); };
		this.Get<TextBox>("FindSize").TextChanged += (_, _) => this.DrawList("Resolution");
		this.Get<TextBox>("FindExtension").TextChanged += (_, _) => this.DrawList("Extension");
		this.Get<ComboBox>("Scope").SelectionChanged += (_, _) => this.SelectionInfo();
		this.Get<ComboBox>("Scope").SelectedIndex = 1;
	}

	void ApplyState(Filter value)
	{
		this.filter = value;
		if (this.catalog is not null)
			_ = this.GuardAsync(() => this.RefreshAsync(true));
	}

	void ApplyExpression(string key, TextBox box)
	{
		var text = box.Text?.Trim() ?? "";
		var changes = new Dictionary<string,string>(this.filter.Columns ?? []);
		var updated = this.filter;
		if (!FreeText(key) && text.Length > 0)
		{
			try
			{
				var parsed = ColumnCondition.Parse(text, key is not ("Rg" or "Bg" or "GrGb" or "Mean" or "Sdv" or "Saturation" or "ScanMean" or "CutDn" or "ScanSaturation"));
				if (key == "Rg")
				{
					if (parsed.Op is "inside" or "outside")
						updated = updated with { Low = parsed.First, High = parsed.Second };
					else if (parsed.Op is "<" or "<=" or ">" or ">=")
						updated = updated with { Low = parsed.Op[0] == '>' ? parsed.First : null, High = parsed.Op[0] == '<' ? parsed.First : null };
				}
			}
			catch (FormatException ex)
			{
				box.BorderBrush = Brushes.OrangeRed;
				ToolTip.SetTip(box, ex.Message);
				this.Message(ex.Message + "，保留上次有效结果。");
				return;
			}
		}
		box.ClearValue(TextBox.BorderBrushProperty);
		if (text.Length == 0)
			changes.Remove(key);
		else
			changes[key] = text;
		if (key == "Rg" && text.Length == 0)
			updated = updated with { Low = null, High = null };
		this.ApplyState(updated with { Columns = changes });
	}

	void ApplyRatio(string action)
	{
		var lo = this.Get<TextBox>("Low");
		var hi = this.Get<TextBox>("High");
		var low = lo.Text?.Trim() ?? "";
		var high = hi.Text?.Trim() ?? "";
		const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
		double left = 0, right = 0;
		var invalid = action != "ClearRg" && ((low.Length > 0 && !double.TryParse(low, style, CultureInfo.InvariantCulture, out left))
			|| (high.Length > 0 && !double.TryParse(high, style, CultureInfo.InvariantCulture, out right))
			|| !double.IsFinite(left) || !double.IsFinite(right) || low.Length > 0 && high.Length > 0 && left > right);
		if (invalid)
		{
			lo.BorderBrush = hi.BorderBrush = Brushes.OrangeRed;
			this.Message("请输入有效的 R/G 上下限，下限不能高于上限，已保留上次查询。");
			return;
		}
		lo.ClearValue(TextBox.BorderBrushProperty);
		hi.ClearValue(TextBox.BorderBrushProperty);
		var outside = action != "Within" && this.Get<CheckBox>("Outside").IsChecked == true;
		var expr = action switch
		{
			"ClearRg" => "", "Missing" => "无值", "Below" => "<" + low, "Above" => ">" + high,
			_ when low == "" && high == "" => "",
			_ when low == "" => (outside ? ">" : "<=") + high,
			_ when high == "" => (outside ? "<" : ">=") + low,
			_ => (outside ? "!" : "") + low + ".." + high,
		};
		var changes = new Dictionary<string, string>(this.filter.Columns ?? []);
		if (expr == "")
			changes.Remove("Rg");
		else
			changes["Rg"] = expr;
		this.ApplyState(this.filter with { Columns = changes, Low = low != "" && expr != "" ? left : null, High = high != "" && expr != "" ? right : null });
	}

	void SetChoice(string key, string[] choices)
	{
		var next = new Dictionary<string, string[]>(this.filter.Choices ?? []);
		if (choices.Length == 0)
			next.Remove(key);
		else
			next[key] = choices;
		this.ApplyState(this.filter with { Choices = next, Site = key == "Site" ? null : this.filter.Site });
	}

	void DrawList(string key)
	{
		if (!this.distribution.Groups.TryGetValue(key, out var options))
			return;
		var panel = this.Get<StackPanel>(key + "List");
		panel.Children.Clear();
		var find = key == "SceneGroup" ? "" : this.Get<TextBox>(key == "Resolution" ? "FindSize" : "FindExtension").Text ?? "";
		var checkedKeys = this.filter.Choices?.GetValueOrDefault(key) ?? [];
		foreach (var (value, n) in options.OrderBy(p => p.Key switch { "Dark" => 0, "Light" => 1, _ => 2 }).ThenByDescending(p => p.Value))
		{
			if (!value.Contains(find.Replace('x','×').Replace('X','×'), StringComparison.OrdinalIgnoreCase) && !checkedKeys.Contains(value))
				continue;
			var check = new CheckBox { Content = $"{value}   {n:N0}", FontSize = 12, MinHeight = 29, Height = 30,
				IsChecked = checkedKeys.Contains(value), Padding = new(5, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
			check.IsCheckedChanged += (_, _) =>
			{
				var values = (this.filter.Choices?.GetValueOrDefault(key) ?? []).ToHashSet();
				if (check.IsChecked == true)
					values.Add(value);
				else
					values.Remove(value);
				this.SetChoice(key, values.ToArray());
			};
			panel.Children.Add(check);
		}
	}

	void SyncFilters(bool force = false)
	{
		this.syncing = true;
		var chips = this.Get<WrapPanel>("Conditions");
		chips.Children.Clear();
		void Chip(string title, Action remove, string? key = null)
		{
			var b = new Button { Content = title + "   ×", Margin = new(0, 1, 5, 1), FontSize = 11, Padding = new(5, 0),
				MinHeight = 21, Height = 22, MaxWidth = 230, Background = Brush.Parse("#D8ECEB") };
			ToolTip.SetTip(b, title + "  · 点击移除，右键编辑");
			b.Click += (_, _) => remove();
			if (key is not null)
				b.PointerPressed += async (_, e) =>
				{
					if (e.GetCurrentPoint(b).Properties.IsRightButtonPressed)
						await this.GuardAsync(() => this.AdvancedAsync(key));
				};
			chips.Children.Add(b);
		}
		void SyncBox(TextBox box, string? value)
		{
			if (!force && box.IsFocused)
				return;
			box.Text = value ?? "";
			box.ClearValue(TextBox.BorderBrushProperty);
		}
		var f = this.filter;
		SyncBox(this.Get<TextBox>("Search"), f.Text);
		SyncBox(this.Get<TextBox>("Site"), f.Site ?? string.Join(",", f.Choices?.GetValueOrDefault("Site") ?? []));
		SyncBox(this.Get<TextBox>("Low"), f.Low?.ToString(CultureInfo.InvariantCulture));
		SyncBox(this.Get<TextBox>("High"), f.High?.ToString(CultureInfo.InvariantCulture));
		this.Get<CheckBox>("Outside").IsChecked = f.Columns?.GetValueOrDefault("Rg") is { } rg && (rg.StartsWith('!') || rg.StartsWith("区间外"));
		if (f.Text != "")
			Chip("搜索 " + f.Text, () => this.ApplyState(this.filter with { Text = "" }));
		if (f.Operator != "" || f.Operator2 != "")
			Chip($"{f.Field}{f.Operator}{f.Value} {(f.Either ? "或" : "且")} {f.Field2}{f.Operator2}{f.Value2}", () => this.ApplyState(this.filter with { Operator = "", Operator2 = "" }));
		foreach (var (key, control) in this.editors)
		{
			var isSet = Category(key);
			var expr = isSet ? string.Join(",", f.Choices?.GetValueOrDefault(key) ?? []) : f.Columns?.GetValueOrDefault(key) ?? "";
			var order = f.Order ?? [];
			var pos = Array.FindIndex(order, x => x.TrimStart('-') == key);
			this.titles[key].Text = this.captions[key] + (pos < 0 ? "" : (order[pos].StartsWith('-') ? "↓" : "↑") + (pos + 1)) + (expr.Length > 0 ? " •" : "");
			control.IsVisible = !f.Collapsed;
			if (control is TextBox box)
				SyncBox(box, expr);
			if (control is Button button)
				button.Content = expr == "" ? "不限" : expr;
			if (expr != "")
				Chip(this.captions[key] + " " + expr, () =>
				{
					if (isSet)
						this.SetChoice(key, []);
					else
					{
						var input = (TextBox)control;
						input.Text = "";
						this.ApplyExpression(key, input);
					}
				}, key);
		}
		this.grid.ColumnHeaderHeight = f.Collapsed ? 35 : 68;
		if (f.Group != "全部")
			Chip(f.Group, () => this.Get<ComboBox>("Group").SelectedIndex = 0);
		foreach (var key in this.distribution.Groups.Keys)
			this.DrawList(key);
		foreach (var (id, name, n, usable) in new[] { ("Below", "偏低", this.distribution.Below, f.Low.HasValue),
			("Within", "范围内", this.distribution.Within, f.Low.HasValue || f.High.HasValue),
			("Above", "偏高", this.distribution.Above, f.High.HasValue), ("Missing", "无值", this.distribution.Missing, true) })
		{
			var button = this.Get<Button>(id);
			button.Content = usable ? $"{name} {n:N0}" : $"{name} —";
			button.IsEnabled = usable;
		}
		this.syncing = false;
	}

	async Task AdvancedAsync(string key)
	{
		if (this.catalog is not { } db)
			return;
		var dialog = new DeskDialog("筛选  ·  " + this.captions[key], 530, 510);
		var box = new TextBox();
		dialog.Body.Children.Add(box);
		if (Category(key))
		{
			var dist = new Distribution();
			var filter = this.ActiveFilter;
			var id = this.runId;
			await Task.Run(() => db.Query(id, filter, 0, 0, false, dist, choicesFor: key));
			var checks = new StackPanel();
			var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
			box.PlaceholderText = "搜索选项";
			foreach (var (value, count) in dist.Groups[key])
				checks.Children.Add(new CheckBox { Content = $"{value}    {count:N0}", Tag = value, IsChecked = filter.Choices?.GetValueOrDefault(key)?.Contains(value) == true });
			box.TextChanged += (_, _) =>
			{
				foreach (var item in checks.Children.OfType<CheckBox>())
					item.IsVisible = ((string)item.Tag!).Contains((box.Text ?? "").Replace('x','×').Replace('X','×'), StringComparison.OrdinalIgnoreCase);
			};
			foreach (var label in new[] { "全选", "反选", "清空" })
			{
				var btn = new Button { Content = label };
				btn.Click += (_, _) =>
				{
					foreach (var item in checks.Children.OfType<CheckBox>().Where(c => c.IsVisible || label == "清空"))
						item.IsChecked = label == "全选" || label == "反选" && item.IsChecked != true;
				};
				buttons.Children.Add(btn);
			}
			dialog.Body.Children.Add(buttons);
			dialog.Body.Children.Add(checks);
			dialog.Action("应用", () => dialog.Close(true), true);
			if (await dialog.ShowDialog<bool>(this))
				this.SetChoice(key, checks.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToArray());
		}
		else
		{
			box.Text = this.filter.Columns?.GetValueOrDefault(key);
			dialog.Body.Children.Add(Hint(FreeText(key) ? "默认包含匹配。使用 = 前缀精确匹配。" : "例如 0、≥10、10..50、!0.75..0.83（区间外）。"));
			if (!FreeText(key))
			{
				var buttons = new WrapPanel();
				foreach (var text in new[] { "有值", "无值", "未测", "不适用", "计算失败" })
				{
					var button = new Button { Content = text };
					button.Click += (_, _) => box.Text = text;
					buttons.Children.Add(button);
				}
				dialog.Body.Children.Add(buttons);
			}
			var reference = new TextBox { Text = this.filter.Reference?.ToString(CultureInfo.InvariantCulture) };
			if (key == "Rg")
				dialog.Body.Children.Add(Field("按距参考值的绝对偏差降序，留空取消", reference, 410));
			dialog.Action("应用", () => dialog.Close(true), true);
			if (!await dialog.ShowDialog<bool>(this))
				return;
			if (key == "Rg")
			{
				double? number = string.IsNullOrWhiteSpace(reference.Text) ? null : double.Parse(reference.Text, CultureInfo.InvariantCulture);
				this.filter = this.filter with { Reference = number, Order = number.HasValue ? [ "-Rg" ] : this.filter.Order };
			}
			this.ApplyExpression(key, box);
		}
	}

	void SelectionInfo()
	{
		var scope = this.Get<ComboBox>("Scope").SelectedIndex;
		var n = scope switch { 1 => this.count, 2 => this.picked.Count, 4 => this.current.Count, _ => -1 };
		var label = n >= 0 ? $"{(scope == 1 ? "命中" : scope == 2 ? "已选" : "本页")} {n}" : scope == 0 ? "全项目" : "已标注";
		this.Get<Button>("Analyze").Content = "分析" + label;
		this.Get<Button>("Export").Content = "导出" + label;
		this.Get<TextBlock>("Selection").Text = $"已选 {this.picked.Count:N0}   ·   本页 {this.current.Count}   ·   命中 {this.count:N0}";
	}
}
