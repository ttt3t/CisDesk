namespace Cis.Core;

/// <summary>Measurement conditions and specification owned by one RAW test.</summary>
public sealed record TestSettings
{
	public string Mode { get; init; } = "statistics";
	public BlackSetting Black { get; init; } = new();
	public bool ClipBlack { get; init; }
	public int[]? Roi { get; init; }
	public int[][] Masks { get; init; } = [];
	public string Exclusion { get; init; } = "none";
	public bool ExcludeSaturated { get; init; }
	public int BorderPx { get; init; }
	public Detection Detection { get; init; } = new();
	public Limits Limits { get; init; } = new();
	public string CandidateSource { get; init; } = "independent";
	public string Input { get; init; } = "pointsAfterLineRemoval";
	public double CenterFraction { get; init; } = .10;
	public double CornerFraction { get; init; } = .10;
	public int InsetPx { get; init; }
	public int Grid { get; init; } = 3;
	public string Green { get; init; } = "average";
	public double MinimumSignal { get; init; }
	public string Channel { get; init; } = "All";

	public void Validate()
	{
		this.Black.Validate();
		this.Detection.Validate();
		this.Limits.Validate();
		if (this.Mode is not ("off" or "statistics" or "judge") || this.BorderPx is < 0 or > 65535
			|| this.CenterFraction is <= 0 or > 1 || this.CornerFraction is <= 0 or > 1 || this.InsetPx is < 0 or > 65535
			|| this.Grid is not (0 or 3 or 5) || this.MinimumSignal < 0 || this.Green is not ("average" or "weighted")
			|| this.Channel is not ("All" or "R" or "Gr" or "Gb" or "B")
			|| this.Exclusion is not ("none" or "points" or "pointsAfterLineRemoval" or "lines")
			|| this.Input is not ("points" or "pointsAfterLineRemoval") || this.CandidateSource is not ("independent" or "points"))
			throw new InvalidDataException("测试模式、候选来源、区域比例或掩膜设置无效");
		if (this.Roi is not null)
			Area.From(this.Roi);
		foreach (var rect in this.Masks)
			Area.From(rect);
	}

	public EffectiveTestSettings Resolve(Layout layout)
	{
		var bounds = new Area(0, 0, layout.Width, layout.Height);
		var active = layout.ActiveRectXYWH is { } a ? Area.From(a) : bounds;
		if (this.Roi is { } rect)
			active = active.Intersect(Area.From(rect));
		var b = this.BorderPx;
		if (b * 2 >= Math.Min(active.Width, active.Height))
			throw new InvalidDataException("边缘排除后没有测试区域");
		return new(this, this.Black.Resolve(layout), new(active.X + b, active.Y + b, active.Width - b * 2, active.Height - b * 2),
			this.Masks.Select(Area.From).ToArray());
	}
}
