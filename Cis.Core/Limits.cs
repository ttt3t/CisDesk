using System.Text.Json.Serialization;

namespace Cis.Core;

/// <summary>
/// Null limits leave the corresponding measurements descriptive only.
/// </summary>
public sealed record Limits
{
	public int? CandidateCountMax { get; init; }
	public int? BadCountMax { get; init; }
	public int? IsolatedCountMax { get; init; }
	public int? LineCountMax { get; init; }
	public int? RowCountMax { get; init; }
	public int? ColumnCountMax { get; init; }
	public int? ClusterCountMax { get; init; }
	public int? MaxAreaPx { get; init; }
	public double? RgMin { get; init; }
	public double? RgMax { get; init; }
	public double? BgMin { get; init; }
	public double? BgMax { get; init; }
	public double? GrGbMin { get; init; }
	public double? GrGbMax { get; init; }
	public double? MeanMin { get; init; }
	public double? MeanMax { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public double? SdvMin { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public double? SdvMax { get; init; }
	public double? SaturationMax { get; init; }

	[JsonIgnore]
	public bool Enabled => this != new Limits();

	public void Validate()
	{
		if (this.CandidateCountMax is < 0 || this.BadCountMax is < 0 || this.IsolatedCountMax is < 0
			|| this.LineCountMax is < 0 || this.RowCountMax is < 0 || this.ColumnCountMax is < 0
			|| this.ClusterCountMax is < 0 || this.MaxAreaPx is < 0 || this.SaturationMax is < 0 or > 1
			|| this.RgMin > this.RgMax || this.BgMin > this.BgMax || this.GrGbMin > this.GrGbMax || this.MeanMin > this.MeanMax || this.SdvMin > this.SdvMax)
			throw new InvalidDataException("计数上限不能为负，下限不能高于上限，饱和比例为 0 到 1");
	}
}
