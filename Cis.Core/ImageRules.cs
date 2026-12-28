namespace Cis.Core;

public sealed record ImageRules
{
	public bool Screen { get; init; }
	public bool IncludePartialAlpha { get; init; }
	public double? DifferencePercent { get; init; }
	public double? EdgeLimitPercent { get; init; }
	public Detection Detection { get; init; } = new() { BrightDn = 16, DarkDn = 16 };
	public Limits Limits { get; init; } = new();
}
