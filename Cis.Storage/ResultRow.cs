namespace Cis.Storage;

/// <summary>
/// One table row, including domain-specific nullable projections.
/// </summary>
public sealed class ResultRow : Asset
{
	public long RunId { get; set; }
	public string Status { get; set; } = "";
	public string Reason { get; set; } = "";
	public string? Plan { get; set; }
	public string? MeasureKey { get; set; }
	public int Expected { get; set; }
	public long? AutoWidth { get; set; }
	public long? AutoHeight { get; set; }
	public long? AutoBits { get; set; }
	public int? Width { get => field ?? (int?)this.AutoWidth; set; }
	public int? Height { get => field ?? (int?)this.AutoHeight; set; }
	public int? Bits { get => field ?? (int?)this.AutoBits; set; }
	public string? Signature { get; set; }
	public string? PreviewLayout { get; set; }
	public string? Prediction { get; set; }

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
		if (this.Template is null && this.PreviewLayout is not null)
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
			return $"{this.Rg:G17}  ·  All  ·  {this.RatioFrame}  ·  G = (Gr + Gb) / 2\n黑电平 {string.Join(",", recipe.Input?.BlackLevelDn ?? [])}  ·  规格 {recipe.Limits.RgMin?.ToString() ?? "—"} ~ {recipe.Limits.RgMax?.ToString() ?? "—"}";
		}
	}
	public string? AutoPlan { get; set; }
	public string? RuleName { get; set; }
	public string LayoutState => this.Issue != "" ? this.Issue : this.Raw && this.RunId == 0 && this.Template is null ? "布局待确认" : this.Width is null ? "布局待确认" :
		this.SceneGroup == "待确认" ? "场景待确认" : "已确认";
	public int? RawBad => this.Raw ? this.Bad : null;
	public int? RawRows => this.Raw ? this.Rows : null;
	public int? RawColumns => this.Raw ? this.Columns : null;
	public int? ImageBad => this.Raw ? null : this.Bad;
	public int? Horizontal => this.Raw ? null : this.Rows;
	public int? Vertical => this.Raw ? null : this.Columns;
	public string State => this.Issue.Length == 0 ? this.Status : this.Issue;
}
