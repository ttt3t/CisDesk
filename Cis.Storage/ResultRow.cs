namespace Cis.Storage;

/// <summary>
/// One table row, including domain-specific nullable projections.
/// </summary>
public sealed class ResultRow : Asset
{
	public string? ColorJson { get; set; }
	public ColorSummary? Colors => this.ColorJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<ColorSummary>(this.ColorJson, Cis.Core.Recipe.Json);
	public double? CsRgMin { get; set; }
	public double? CsRgMax { get; set; }
	public double? CsBgMin { get; set; }
	public double? CsBgMax { get; set; }
	public string? WorstCorner { get; set; }
	public long RunId { get; set; }
	public string Status { get; set; } = "";
	public string Reason { get; set; } = "";
	public string? Plan { get; set; }
	public string? MeasureKey { get; set; }
	public int Expected { get; set; }
	public long? Width { get; set; }
	public long? Height { get; set; }
	public long? Bits { get; set; }
	public string? Signature { get; set; }
	public string? PreviewLayout { get; set; }
	public string? Prediction { get; set; }

	public Cis.Core.Recipe ForRun(Cis.Core.Recipe current, bool useMeans)
	{
		var scene = useMeans ? this.MeanScene(current) : null;
		return this.Resolve(scene is null ? current : current with { Scene = scene });
	}

	// A scene can be adopted for a run only if its input matches the inspected packing.
	public string? MeanScene(Cis.Core.Recipe draft)
	{
		if (!this.Raw || this.Scene is not null || this.PreviewLayout is null || this.Confidence == "低" || this.Issue.Length != 0)
			return null;
		var proposed = System.Text.Json.JsonSerializer.Deserialize<Cis.Core.Layout>(this.PreviewLayout, Cis.Core.Recipe.Json)!;
		var layout = this.Resolve(draft).Input;
		if (layout is null || layout.CfaAtFileOrigin == "UNKNOWN" || layout.Width != proposed.Width || layout.Height != proposed.Height
			|| layout.Bits != proposed.Bits || layout.Format != proposed.Format || layout.RowStrideBytes != proposed.RowStrideBytes
			|| layout.FileHeaderBytes != proposed.FileHeaderBytes || layout.FrameGapBytes != proposed.FrameGapBytes
			|| layout.FileTrailerBytes != proposed.FileTrailerBytes || layout.Format == "RAW16" &&
				(layout.BigEndian != proposed.BigEndian || layout.LeftAligned != proposed.LeftAligned))
			return null;
		return this.Prediction switch { "Dark" => "dark", "Light" => "flat", _ => null };
	}
	public string Confidence { get; set; } = "";
	public string Evidence { get; set; } = "";
	public double? ScanMean { get; set; }
	public double? ScanSaturation { get; set; }
	public double? CutDn { get; set; }

	// Explicit layout bindings always win. Inference is not used by Asset.Resolve for formal runs.
	public Cis.Core.Recipe PreviewRecipe(Cis.Core.Recipe draft)
	{
		if (this.Plan is not null)
			return Cis.Core.Recipe.Parse(this.Plan);
		if (this.Template is null && draft.Input?.Fits(this.Bytes) != true && this.PreviewLayout is not null)
			return draft with { Input = System.Text.Json.JsonSerializer.Deserialize<Cis.Core.Layout>(this.PreviewLayout, Cis.Core.Recipe.Json) };
		return this.Resolve(draft);
	}
	public int? Frames { get; set; }
	public int? Candidates { get; set; }
	public int? Removed { get; set; }
	public int? Bad { get; set; }
	public int? Bright { get; set; }
	public int? Dark { get; set; }
	public int? Isolated { get; set; }
	public int? Rows { get; set; }
	public int? Columns { get; set; }
	public int? Lines { get; set; }
	public int? Clusters { get; set; }
	public int? MaxArea { get; set; }
	public int? Longest { get; set; }
	public double? Mean { get; set; }
	public double? Sdv { get; set; }
	public double? Rg { get; set; }
	public double? Bg { get; set; }
	public double? GrGb { get; set; }
	public double? Saturation { get; set; }
	public string? Label { get; set; }
	public string? Note { get; set; }
	public string? Reviewer { get; set; }
	public string? Lot { get; set; }
	public string? Wafer { get; set; }
	public string? Site { get; set; }
	public string? SampleId { get; set; }
	public long? DieX { get; set; }
	public long? DieY { get; set; }
	public string? Compared { get; set; }
	public long? DeltaBad { get; set; }
	public long? DeltaLines { get; set; }
	public long? DeltaClusters { get; set; }
	public string? Previous { get; set; }
	public bool Duplicate { get; set; }
	public string Size => this.Width is null || this.Height is null ? "待确认" : $"{this.Width}×{this.Height}";
	public string Extension { get; set; } = "";
	public string SceneGroup { get; set; } = "待确认";
	public string Suggestion { get; set; } = "";
	public string SceneSource { get; set; } = "";
	public string LayoutSource { get; set; } = "";
	public string DetectedFormat { get; set; } = "";
	public long? HBin { get; set; }
	public long? SBin { get; set; }
	public string RatioStatus => !this.Raw || this.SceneGroup is "Dark" or "其他" ? "不适用"
		: this.SceneGroup != "Light" ? "场景待确认" : this.Rg.HasValue ? "有效"
		: this.Status is "无效" or "源已变化" ? "计算失败" : this.Frames is null ? "未测" : "缺相位或 G 不足";
	public string RatioFrame => this.Frames switch { null => "", 1 => "1", _ => "有效帧均值" };
	public string RatioHint
	{
		get
		{
			if (!this.Rg.HasValue || this.Plan is null)
				return this.RatioStatus;
			var recipe = Cis.Core.Recipe.Parse(this.Plan);
			var item = recipe.Tests?.Ratio;
			var black = item?.Black.Dn ?? recipe.Input?.BlackLevelDn ?? [];
			var limits = item?.Limits ?? recipe.Limits;
			var roi = item?.Roi ?? recipe.TestRect;
			return $"R/G {this.Rg:G17} · B/G {this.Bg:G17} · 有效帧 {this.Colors?.ValidRatioFrames ?? this.Frames}/{this.Frames} · {(roi is null ? "有效区" : string.Join(",",roi))} · {this.RatioFrame} · {(item?.Green == "weighted" ? "按绿色样本数加权" : "G = (Gr + Gb) / 2")}\n"
				+ $"Ratio · {(item?.Black.Source == "override" ? "独立" : "文件默认")} {string.Join(",",black)} DN · 规格 {limits.RgMin?.ToString() ?? "—"} ~ {limits.RgMax?.ToString() ?? "—"}";
		}
	}
	public string ColorHint(string field)
	{
		var c = this.Colors;
		var sample = field switch { "CsRgMin" => c?.RgMin, "CsRgMax" => c?.RgMax, "CsBgMin" => c?.BgMin, "CsBgMax" => c?.BgMax, _ => c?.Worst };
		if (sample is null || this.Plan is null)
			return "缺少区域色比，需要补算";
		var plan = Cis.Core.Recipe.Parse(this.Plan);
		var item = plan.Upgrade().Tests!.ColorShading;
		return $"各角 ÷ 中心 · {sample.Field} {sample.Value:F6} · 帧 {sample.Frame+1} · {sample.Corner}\n"
			+ $"角 {sample.Region:F6} ÷ 中心 {sample.Center:F6}    ROI ({sample.Rect?.X},{sample.Rect?.Y}) {sample.Rect?.Width}×{sample.Rect?.Height}\n"
			+ $"BLC {string.Join(",",item.Black.Dn ?? plan.Input?.BlackLevelDn ?? [])} DN · 中心 {item.CenterFraction:P1} · 角 {item.CornerFraction:P1} · 内缩 {item.InsetPx}px\n"
			+ $"RG [{item.Limits.RgMin}, {item.Limits.RgMax}]   BG [{item.Limits.BgMin}, {item.Limits.BgMax}]   无效帧 {c!.InvalidShadingFrames}";
	}
	public string? AutoPlan { get; set; }
	public string? RuleName { get; set; }
	public string LayoutState => this.Issue != "" ? this.Issue : this.Raw && this.RunId == 0 && this.Template is null && this.LayoutSource!="项目默认" ? "布局待确认" : this.Width is null ? "布局待确认" :
		this.SceneGroup == "待确认" ? "场景待确认" : "已确认";
	public int? RawBad => this.Raw ? this.Bad : null;
	public int? RawRows => this.Raw ? this.Rows : null;
	public int? RawColumns => this.Raw ? this.Columns : null;
	public int? ImageBad => this.Raw ? null : this.Bad;
	public int? Horizontal => this.Raw ? null : this.Rows;
	public int? Vertical => this.Raw ? null : this.Columns;
	public string State => this.Issue.Length == 0 ? this.Status : this.Issue;
}
