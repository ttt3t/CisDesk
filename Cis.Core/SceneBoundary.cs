namespace Cis.Core;

/// <summary>
/// A scene boundary expressed as a fraction of the native ADC range, shared by equal dimensions.
/// </summary>
public readonly record struct SceneBoundary(double Cut, double? DarkCenter, bool Conservative)
{
	public string Method => this.Conservative ? "单群保守分界" : this.DarkCenter.HasValue ? "同分辨率均值间隔" : "手动分界";

	public static SceneBoundary Estimate(IEnumerable<double> brightness, double? manual = null)
	{
		if (manual is { } cutoff)
			return new(cutoff, null, false);

		// Split only when there is a distinct low-signal population. A bright-only or dark-only
		// folder must not acquire a second class just because the means differ slightly.
		var levels = brightness.Order().ToArray();
		var best = 0;
		var gap = 0.08;
		for (var i = 1; i < levels.Length; ++i)
		{
			if (levels[i - 1] > .25 || levels[i] < .20 || levels[i] - levels[i - 1] < gap)
				continue;
			gap = levels[i] - levels[i - 1];
			best = i;
		}
		if (best == 0)
			return new(.16, null, true);
		var middle = (levels[(best - 1) / 2] + levels[best / 2]) * .5;
		return new((levels[best - 1] + levels[best]) * .5, middle, false);
	}

	public string? Classify(double level)
	{
		if (this.Conservative && level is > .12 and < .20)
			return null;
		return level < Cut ? "Dark" : "Light";
	}
}
