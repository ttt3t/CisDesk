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
	public int? Width { get; set; }
	public int? Height { get; set; }
	public int? Bits { get; set; }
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
	public string? DieX { get; set; }
	public string? DieY { get; set; }
	public string? Compared { get; set; }
	public int? DeltaBad { get; set; }
	public int? DeltaLines { get; set; }
	public int? DeltaClusters { get; set; }
	public string? Previous { get; set; }
	public bool Duplicate { get; set; }
	public string Size => this.Width is null ? "—" : $"{this.Width} × {this.Height}";
	public int? RawBad => this.Raw ? this.Bad : null;
	public int? RawRows => this.Raw ? this.Rows : null;
	public int? RawColumns => this.Raw ? this.Columns : null;
	public int? ImageBad => this.Raw ? null : this.Bad;
	public int? Horizontal => this.Raw ? null : this.Rows;
	public int? Vertical => this.Raw ? null : this.Columns;
	public string State => this.Issue.Length == 0 ? this.Status : this.Issue;
}
