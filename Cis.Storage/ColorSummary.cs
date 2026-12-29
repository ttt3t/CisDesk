using Cis.Core;

namespace Cis.Storage;

/// <summary>File extrema retain their exact frame and corner. Frame indices are zero based internally.</summary>
public sealed record ColorSummary
{
	public sealed record Sample(double Value, int Frame, string Corner, string Field, double? Region, double? Center, Area? Rect);

	public Sample? RgMin { get; init; }
	public Sample? RgMax { get; init; }
	public Sample? BgMin { get; init; }
	public Sample? BgMax { get; init; }
	public Sample? Worst { get; init; }
	public int ValidRatioFrames { get; init; }
	public int InvalidShadingFrames { get; init; }

	public static ColorSummary From(IEnumerable<MeasuredFrame> frames, Limits limits)
	{
		var rg = new List<Sample>();
		var bg = new List<Sample>();
		var valid = 0;
		var invalid = 0;
		foreach (var f in frames)
		{
			if (f.Metrics.Rg.HasValue)
				++valid;
			if (f.Metrics.Corners.Length != 4 || f.Metrics.Corners.Any(c => c.Rg is null || c.Bg is null))
				++invalid;
			foreach (var c in f.Metrics.Corners)
			{
				if (c.Rg is { } r)
					rg.Add(new(r, f.Index, c.Name, "CS_RG",c.RegionRg,c.CenterRg,c.Rect));
				if (c.Bg is { } b)
					bg.Add(new(b, f.Index, c.Name, "CS_BG",c.RegionBg,c.CenterBg,c.Rect));
			}
		}
		double Excess(Sample s)
		{
			var low = s.Field == "CS_RG" ? limits.RgMin : limits.BgMin;
			var high = s.Field == "CS_RG" ? limits.RgMax : limits.BgMax;
			return Math.Max((low ?? s.Value)-s.Value, s.Value-(high ?? s.Value));
		}
		return new()
		{
			RgMin = rg.MinBy(s => s.Value), RgMax = rg.MaxBy(s => s.Value),
			BgMin = bg.MinBy(s => s.Value), BgMax = bg.MaxBy(s => s.Value),
			Worst = rg.Concat(bg).OrderByDescending(Excess).ThenByDescending(s => Math.Abs(s.Value-1)).FirstOrDefault(),
			ValidRatioFrames = valid, InvalidShadingFrames = invalid,
		};
	}
}
