using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Carina.PixelViewer.Media;
using global::Cis.Batch;
using global::Cis.Core;
using global::Cis.Storage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using static Carina.PixelViewer.Cis.DeskDialog;

namespace Carina.PixelViewer.Cis;

/// <summary>
/// Edit a private draft. Publishing is a separate operation that freezes both inputs and recipe.
/// </summary>
sealed class RecipeEditor
{
	readonly DeskDialog dialog = new("分组与方案", 866, 748);
	readonly List<Action<JsonObject>> bindings = [];
	readonly List<(string Key, Action<JsonObject> Set)> setters = [];
	internal readonly TabControl Tabs = new() { Height = 447 };
	readonly TextBox json = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 314, FontSize = 12, FontFamily = new("Consolas") };
	readonly ComboBox format = Choice([ "未配置 RAW", "RAW8", "MIPI_RAW10", "MIPI_RAW12", "RAW16" ]);
	readonly ComboBox phase = Choice([ "待确认", "RGGB", "GRBG", "GBRG", "BGGR" ]);
	readonly ComboBox scene = Choice([ "未知 · 只统计", "均匀亮场", "暗场 · 热点" ]);
	readonly ComboBox bits = Choice([ "8", "10", "12", "14", "16" ]);
	readonly ComboBox order = Choice([ "小端 LE", "大端 BE" ]);
	readonly ComboBox alignment = Choice([ "右对齐 LSB", "左对齐 MSB" ]);
	readonly CheckBox live = new() { Content = "自动试算本图" };
	readonly ResultRow? item;
	readonly Dictionary<string, TextBox> inputs = [];
	JsonObject model = new();
	CancellationTokenSource? pending;
	bool loading;

	internal RecipeEditor(Recipe draft, RawImageDetection.Candidate? suggestion, ResultRow? row)
	{
		this.item = row;
		this.format.SelectionChanged += (_, _) =>
		{
			var word = this.format.SelectedIndex == 4;
			this.bits.IsEnabled = word;
			this.order.IsEnabled = word;
			this.alignment.IsEnabled = word;
			if (this.format.SelectedIndex is > 0 and < 4)
				this.bits.SelectedIndex = this.format.SelectedIndex - 1;
			if (word && this.bits.SelectedIndex <= 0)
				this.bits.SelectedIndex = 1;
			this.Changed();
		};
		foreach (var selector in new[] { this.scene, this.phase, this.bits, this.order, this.alignment })
			selector.SelectionChanged += (_, _) => this.Changed();
		var general = new WrapPanel();
		this.Input(general, "方案名称", "recipeId", "text", 228);
		this.Input(general, "创建人", "author", "text", 150);
		this.Input(general, "变更说明", "note", "text", 358);
		this.dialog.Body.Children.Add(general);

		var raw = new WrapPanel();
		raw.Children.Add(Field("打包 / 容器", this.format));
		raw.Children.Add(Field("原点 CFA", this.phase));
		raw.Children.Add(Field("场景", this.scene));
		raw.Children.Add(Field("容器有效位", this.bits));
		this.Input(raw, "宽 · px", "input.width", "int");
		this.Input(raw, "高 · px", "input.height", "int");
		this.Input(raw, "行跨度 · B", "input.rowStrideBytes", "int");
		this.Input(raw, "帧数 · 0 自动", "input.frameCount", "int");
		raw.Children.Add(Field("16 位容器端序", this.order));
		raw.Children.Add(Field("16 位容器对齐", this.alignment));
		this.Input(raw, "白电平 · 原始 DN", "input.whiteLevelDn", "int");
		this.Input(raw, "黑电平 R Gr Gb B", "input.blackLevelDn", "array");
		this.Input(raw, "文件头 · B", "input.fileHeaderBytes", "int");
		this.Input(raw, "帧间隔 · B", "input.frameGapBytes", "int");
		this.Input(raw, "文件尾 · B", "input.fileTrailerBytes", "int");
		this.Input(raw, "有效区 x,y,w,h", "input.activeRectXYWH", "array");
		var suggest = new Button { Content = suggestion is null ? "当前无可用建议" : "填入识别建议   " + suggestion.Summary,
			IsEnabled = suggestion is not null && !suggestion.FormatName.EndsWith("Packed", StringComparison.Ordinal)
				&& (suggestion.FormatName.Contains("16") || suggestion.EffectiveBits == 8 || suggestion.EffectiveBits is 10 or 12 && suggestion.ByteOrdering == ByteOrdering.BigEndian) };
		suggest.Click += (_, _) =>
		{
			if (suggestion is null)
				return;
			this.format.SelectedIndex = suggestion.FormatName.Contains("16") ? 4 : suggestion.EffectiveBits == 8 ? 1 : suggestion.EffectiveBits == 10 ? 2 : 3;
			this.bits.SelectedIndex = Math.Clamp((suggestion.EffectiveBits - 8) / 2, 0, 4);
			this.order.SelectedIndex = suggestion.ByteOrdering == ByteOrdering.BigEndian ? 1 : 0;
			this.alignment.SelectedIndex = suggestion.FormatName.EndsWith("_MSB", StringComparison.Ordinal) ? 1 : 0;
			this.phase.SelectedItem = suggestion.Pattern?.ToString().Split('_')[0] ?? "待确认";
			this.inputs["input.width"].Text = suggestion.Width.ToString();
			this.inputs["input.height"].Text = suggestion.Height.ToString();
			this.inputs["input.rowStrideBytes"].Text = suggestion.RowStride.ToString();
			this.inputs["input.whiteLevelDn"].Text = ((1 << suggestion.EffectiveBits) - 1).ToString();
			this.inputs["input.activeRectXYWH"].Text = "";
			this.dialog.Message.Text = "请核对原点 CFA、黑白电平、帧布局和场景。自动建议不代表机台参数。";
		};
		this.Page("RAW 解析", raw, suggest, Hint("已绑定的模板优先于草稿。选择“未配置 RAW”再绑定可解除该组模板。"));

		var detection = new WrapPanel();
		this.Input(detection, "亮差 ≥ DN", "detection.brightDn");
		this.Input(detection, "暗差 ≥ DN", "detection.darkDn");
		this.Input(detection, "同相位半径", "detection.neighborRadiusInPhasePlane", "int");
		this.Input(detection, "最少邻居数", "detection.minNeighbors", "int");
		this.Input(detection, "排除边缘 · px", "detection.borderPx", "int");
		this.Input(detection, "最低有效比例 · %", "detection.minValidFraction", "percent");
		this.Input(detection, "暗场热点 ≥ 扣黑 DN", "detection.hotDn");
		this.Input(detection, "相对差 · %", "detection.relativeFraction", "percent");
		this.Input(detection, "线覆盖率 ≥ %", "detection.line.minCoverage", "percent");
		this.Input(detection, "最短连续段 · px", "detection.line.minRunPx", "int");
		this.Input(detection, "最少有效数 · px", "detection.line.minValidPx", "int");
		this.Input(detection, "连通性 · 4 或 8", "detection.cluster.connectivity", "int");
		this.Input(detection, "最小簇 · px", "detection.cluster.minAreaPx", "int");
		this.Toggle(detection, "同极性线", "detection.line.samePolarity");
		this.Toggle(detection, "剔除线上候选", "detection.line.removeLineCandidates");
		this.Toggle(detection, "按极性拆簇", "detection.cluster.splitPolarity");
		this.Toggle(detection, "启用线检测", "detection.line.enabled");
		this.Toggle(detection, "启用相对差", "detection.relativeEnabled");
		this.Toggle(detection, "排除饱和参考", "detection.excludeSaturatedReferences");
		this.Toggle(detection, "扣黑后截零", "clipBlack");
		this.Page("检测", detection, Hint("行列默认共用条件。JSON 中的 column 可单独指定列条件。亮暗差按等于门槛也命中。"));

		var area = new WrapPanel();
		this.Input(area, "检测矩形 x,y,w,h", "testRect", "array", 276);
		this.Input(area, "中心宽高占比 · %", "centerFraction", "percent");
		this.Input(area, "网格 · 0 / 3 / 5", "grid", "int");
		this.Input(area, "自定义 ROI 数组，如 [[4,4,20,20]]", "regions", "json", 365);
		this.Input(area, "排除矩形数组，如 [[0,0,4,8]]", "masks", "json", 365);
		this.Input(area, "亮差覆盖 R,Gr,Gb,B · DN", "detection.brightByChannel", "array", 365);
		this.Input(area, "暗差覆盖 R,Gr,Gb,B · DN", "detection.darkByChannel", "array", 365);
		this.Toggle(area, "统计剔除异常像素", "excludeDefectsFromStats");
		this.Page("区域", area, Hint("矩形均为文件坐标，左上角 (0,0)。空检测矩形沿用有效区。留空通道覆盖值时使用全局亮暗差。"));

		var limits = new WrapPanel();
		foreach (var (label, field) in new[] { ("候选", "candidateCountMax"), ("剔线后坏点", "badCountMax"), ("孤立点", "isolatedCountMax"),
			("坏线", "lineCountMax"), ("坏行", "rowCountMax"), ("坏列", "columnCountMax"), ("簇数", "clusterCountMax"), ("最大簇面积", "maxAreaPx") })
			this.Input(limits, label + " ≤", "limits." + field, "int");
		foreach (var (label, field) in new[] { ("R/G", "rg"), ("B/G", "bg"), ("Gr/Gb", "grGb"), ("均值 DN", "mean") })
		{
			this.Input(limits, label + " ≥", "limits." + field + "Min");
			this.Input(limits, label + " ≤", "limits." + field + "Max");
		}
		this.Input(limits, "饱和占比 ≤ %", "limits.saturationMax", "percent");
		this.Page("RAW 规格", limits, Hint("只修改此页后可点击主界面的“仅重判”。未知场景禁用 RAW 判退，请先确认拍摄场景。"));

		var image = new WrapPanel();
		this.Toggle(image, "均匀图像筛查", "image.screen");
		this.Toggle(image, "含半透明像素", "image.includePartialAlpha");
		this.Input(image, "局部亮差 ≥ 码值", "image.detection.brightDn");
		this.Input(image, "局部暗差 ≥ 码值", "image.detection.darkDn");
		this.Input(image, "改用满量程差 · %", "image.differencePercent");
		this.Input(image, "邻域极差屏蔽 > %", "image.edgeLimitPercent");
		this.Input(image, "最少有效数 · px", "image.detection.line.minValidPx", "int");
		this.Input(image, "最短连续段 · px", "image.detection.line.minRunPx", "int");
		this.Input(image, "图像异常点 ≤", "image.limits.badCountMax", "int");
		this.Input(image, "疑似条纹 ≤", "image.limits.lineCountMax", "int");
		this.Input(image, "图像均值 ≥", "image.limits.meanMin");
		this.Input(image, "图像均值 ≤", "image.limits.meanMax");
		this.Page("普通图像", image, Hint("JPEG / PNG 默认只统计。只对已知均匀背景启用筛查。带 ICC 的图像也按编码值描述，不由图像异常推断芯片失效。"));

		var sync = new Button { Content = "从表单生成 JSON" };
		var parse = new Button { Content = "将 JSON 应用到表单" };
		sync.Click += (_, _) => this.WithValidDraft(r => this.json.Text = r.Serialize(true));
		parse.Click += (_, _) => this.LoadJson(this.json.Text ?? "");
		this.Page("JSON", this.json, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { sync, parse } });
		this.dialog.Body.Children.Add(this.Tabs);
		this.dialog.Body.Children.Add(this.live);
		var import = this.dialog.Action("导入 JSON", () => { });
		import.Click += async (_, _) =>
		{
			var files = await this.dialog.StorageProvider.OpenFilePickerAsync(new() { AllowMultiple = false,
				FileTypeFilter = [ new("JSON") { Patterns = [ "*.json" ] } ] });
			if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
				this.LoadJson(await File.ReadAllTextAsync(path, CancellationToken.None));
		};
		var save = this.dialog.Action("导出 JSON", () => { });
		save.Click += async (_, _) =>
		{
			var file = await this.dialog.StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = "recipe.json", DefaultExtension = "json" });
			if (file?.TryGetLocalPath() is { } path)
				this.WithValidDraft(r => File.WriteAllText(path, r.Serialize(true)));
		};
		this.dialog.Action("本图试算", () => this.WithValidDraft(r => _ = this.TrialAsync(r)));
		this.dialog.Action("保存草稿", () => this.WithValidDraft(r => this.dialog.Close((r, false))), true);
		this.dialog.Closing += (_, _) => this.pending?.Cancel();
		this.Load(draft);
	}

	internal DeskDialog Window => this.dialog;

	// Keep edited limits, detection settings and notes when adopting a candidate from the group.
	internal void UseCandidate(Layout layout)
	{
		this.loading = true;
		this.model["input"] = JsonSerializer.SerializeToNode(layout, Recipe.Json);
		this.format.SelectedItem = layout.Format;
		this.bits.SelectedItem = layout.Bits.ToString();
		this.order.SelectedIndex = layout.BigEndian ? 1 : 0;
		this.alignment.SelectedIndex = layout.LeftAligned ? 1 : 0;
		this.phase.SelectedItem = layout.CfaAtFileOrigin is "UNKNOWN" or "" ? "待确认" : layout.CfaAtFileOrigin;
		foreach (var (key, set) in this.setters)
		{
			if (key.StartsWith("input.", StringComparison.Ordinal))
				set(this.model);
		}
		this.loading = false;
		this.Tabs.SelectedIndex = 1;
		this.dialog.Message.Text = "已填入分组候选，请核对原点 CFA、黑白电平和帧布局。";
	}

	internal Task<(Recipe? Recipe, bool Assign)> ShowAsync(Window owner) => this.dialog.ShowDialog<(Recipe?, bool)>(owner);

	void Changed()
	{
		if (this.loading)
			return;
		this.pending?.Cancel();
		if (this.live.IsChecked == true)
			this.WithValidDraft(r => _ = this.TrialAsync(r));
	}

	void Input(Panel parent, string label, string key, string kind = "number", double width = 177)
	{
		var box = new TextBox { PlaceholderText = kind == "array" ? "逗号分隔" : "留空不启用", MinHeight = 25 };
		this.inputs.Add(key, box);
		box.TextChanged += (_, _) => this.Changed();
		var parts = key.Split('.');
		this.setters.Add((key, root =>
		{
			var node = parts.Aggregate((JsonNode?)root, (n, p) => n?[p]);
			box.Text = node is null ? "" : kind switch
			{
				"array" => node.ToJsonString().Trim('[', ']'),
				"percent" => (node.GetValue<decimal>() * 100).ToString("0.######", CultureInfo.InvariantCulture),
				_ => node.ToString(),
			};
		}));
		this.bindings.Add(root =>
		{
			var node = parts[..^1].Aggregate((JsonNode)root, (n, p) => n[p]!);
			var value = box.Text?.Trim() ?? "";
			if (value.Length == 0 && kind != "text" && !key.StartsWith("limits.") && !key.StartsWith("image.limits.")
				&& kind != "array" && key is not ("detection.hotDn" or "image.edgeLimitPercent" or "image.differencePercent"))
				throw new InvalidDataException($"请填写 {label}");
			node[parts[^1]] = kind == "text" ? JsonValue.Create(value) : value.Length == 0 ? null : kind switch
			{
				"int" => JsonValue.Create(long.Parse(value, CultureInfo.InvariantCulture)),
				"percent" => JsonValue.Create(decimal.Parse(value, CultureInfo.InvariantCulture) / 100),
				"array" => JsonNode.Parse("[" + value.Replace('，', ',') + "]"),
				"json" => JsonNode.Parse(value),
				_ => JsonValue.Create(double.Parse(value, CultureInfo.InvariantCulture)),
			};
		});
		parent.Children.Add(Field(label, box, width));
	}

	void Load(Recipe recipe)
	{
		this.loading = true;
		this.model = JsonNode.Parse(recipe.Serialize())!.AsObject();
		var layout = recipe.Input ?? new Layout { Format = "RAW16", Width = 0, Height = 0, WhiteLevelDn = 1023, CfaAtFileOrigin = "", EffectiveBits = 10, RowStrideBytes = 0 };
		this.model["input"] = JsonSerializer.SerializeToNode(layout, Recipe.Json);
		this.format.SelectedItem = recipe.Input?.Format ?? "未配置 RAW";
		this.bits.SelectedItem = layout.EffectiveBits.ToString();
		this.phase.SelectedItem = recipe.Input?.CfaAtFileOrigin ?? "待确认";
		this.scene.SelectedIndex = recipe.Scene switch { "flat" => 1, "dark" => 2, _ => 0 };
		this.order.SelectedIndex = layout.BigEndian ? 1 : 0;
		this.alignment.SelectedIndex = layout.LeftAligned ? 1 : 0;
		foreach (var (_, set) in this.setters)
			set(this.model);
		this.json.Text = recipe.Serialize(true);
		this.loading = false;
	}

	void LoadJson(string text)
	{
		try
		{
			this.Load(Recipe.Parse(text));
			this.dialog.Message.Text = "已导入到草稿，正式运行前请确认参数。";
		}
		catch (Exception ex)
		{
			this.dialog.Message.Text = ex.Message;
		}
	}

	void Page(string title, params Control[] fields)
	{
		var panel = new StackPanel { Margin = new(2, 5), Spacing = 5 };
		foreach (var field in fields)
			panel.Children.Add(field);
		this.Tabs.Items.Add(new TabItem { Header = title, FontSize = 12, Content = new ScrollViewer { Content = panel } });
	}

	void Toggle(Panel parent, string label, string key)
	{
		var box = new CheckBox { Content = label, Width = 176, Margin = new(0, 9, 10, 4) };
		box.IsCheckedChanged += (_, _) => this.Changed();
		var parts = key.Split('.');
		this.setters.Add((key, root => box.IsChecked = parts.Aggregate((JsonNode)root, (n, p) => n[p]!).GetValue<bool>()));
		this.bindings.Add(root => parts[..^1].Aggregate((JsonNode)root, (n, p) => n[p]!)[parts[^1]] = box.IsChecked == true);
		parent.Children.Add(box);
	}

	async Task TrialAsync(Recipe draft)
	{
		if (this.item is not { } row)
		{
			this.dialog.Message.Text = "请先在列表中选择样本。";
			return;
		}
		this.pending?.Cancel();
		this.pending = new();
		var ct = this.pending.Token;
		try
		{
			await Task.Delay(300, ct);
			var m = await Task.Run(() => Analyzer.Analyze(BatchEngine.Preview(row, draft, 0, ct), draft, ct).Metrics, ct);
			ct.ThrowIfCancellationRequested();
			var verdict = m.Judge(row.Raw ? draft.Limits : draft.Image.Limits);
			this.dialog.Message.Text = $"草稿 · 第 1 帧  {verdict.Status}    均值 {m.Mean:F3}    点 {m.Bad?.ToString() ?? "—"}   线 {m.Lines?.ToString() ?? "—"}    簇 {m.Clusters?.ToString() ?? "—"}    {verdict.Reason}";
		}
		catch (Exception ex)
		{
			if (!ct.IsCancellationRequested)
				this.dialog.Message.Text = ex.Message;
		}
	}

	internal void WithValidDraft(Action<Recipe> use)
	{
		try
		{
			var root = this.model.DeepClone().AsObject();
			foreach (var bind in this.bindings)
				bind(root);
			var input = root["input"]!;
			if (this.format.SelectedIndex == 0)
				root["input"] = null;
			else
			{
				input["format"] = this.format.SelectedItem!.ToString();
				input["cfaAtFileOrigin"] = this.phase.SelectedItem!.ToString();
				input["effectiveBits"] = int.Parse(this.bits.SelectedItem!.ToString()!);
				input["bigEndian"] = this.order.SelectedIndex == 1;
				input["leftAligned"] = this.alignment.SelectedIndex == 1;
			}
			root["scene"] = this.scene.SelectedIndex switch { 1 => "flat", 2 => "dark", _ => "unknown" };
			use(Recipe.Parse(root.ToJsonString()));
		}
		catch (Exception ex)
		{
			this.dialog.Message.Text = ex.Message;
		}
	}
}
