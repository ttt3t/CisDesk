namespace Cis.Core;

/// <summary>
/// Spatial detector settings independent of reject limits.
/// </summary>
public sealed record Detection
{
	public int NeighborRadiusInPhasePlane { get; init; } = 2;
	public int MinNeighbors { get; init; } = 8;
	public double BrightDn { get; init; } = 40;
	public double DarkDn { get; init; } = 40;
	public double[]? BrightByChannel { get; init; }
	public double[]? DarkByChannel { get; init; }
	public bool RelativeEnabled { get; init; }
	public double RelativeFraction { get; init; } = .1;
	public double RelativeFloor { get; init; } = 1;
	public double? HotDn { get; init; }
	public int BorderPx { get; init; }
	public decimal MinValidFraction { get; init; } = .8m;
	public bool ExcludeSaturatedReferences { get; init; }
	public LineRules Line { get; init; } = new();
	public LineRules? Column { get; init; }
	public ClusterRules Cluster { get; init; } = new();

	public void Validate()
	{
		if (this.NeighborRadiusInPhasePlane is < 1 or > 8 || this.MinNeighbors < 1
			|| this.MinNeighbors > (2 * this.NeighborRadiusInPhasePlane + 1) * (2 * this.NeighborRadiusInPhasePlane + 1) - 1
			|| this.BrightDn <= 0 || this.DarkDn <= 0 || this.RelativeFraction < 0 || this.RelativeFloor < 0 || this.HotDn is <= 0
			|| this.BorderPx is < 0 or > 65535 || this.MinValidFraction is <= 0 or > 1 || this.Cluster.Connectivity is not (4 or 8)
			|| this.Cluster.MinAreaPx < 2)
			throw new InvalidDataException("检测门槛、邻居数、有效比例、边界或簇定义无效");
		foreach (var levels in new[] { this.BrightByChannel, this.DarkByChannel })
		{
			if (levels is not null && (levels.Length != 4 || levels.Any(n => n <= 0)))
				throw new InvalidDataException("通道门槛必须为四个正数");
		}
		foreach (var line in new[] { this.Line, this.Column })
		{
			if (line is not null && (line.MinCoverage is <= 0 or > 1 || line.MinRunPx < 1 || line.MinValidPx < 1))
				throw new InvalidDataException("线覆盖率、连续长度或最少有效数无效");
		}
	}
}
