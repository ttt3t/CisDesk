namespace Cis.Core;

public sealed record LineRules
{
	public bool Enabled { get; init; } = true;
	public decimal MinCoverage { get; init; } = .60m;
	public int MinRunPx { get; init; } = 32;
	public int MinValidPx { get; init; } = 32;
	public bool SamePolarity { get; init; }
	public bool RemoveLineCandidates { get; init; } = true;
}
