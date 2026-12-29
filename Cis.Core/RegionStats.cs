namespace Cis.Core;

public sealed record RegionStats(string Name, Area Rect, ChannelStats[] Channels, double? Rg, double? Bg, double? GrGb)
{
	public string TestId { get; init; } = "";
	public double? RegionOverCenterRg { get; init; }
	public double? RegionOverCenterBg { get; init; }
	public string Error { get; init; } = "";

	public static double? OverCenter(double? value, double? center) => center > 0 ? value / center : null;

	public static RegionStats[] Normalize(IReadOnlyList<RegionStats> regions)
	{
		var center = regions.FirstOrDefault(r => r.Name == "Center");
		return regions.Select(r => r with
		{
			TestId = r.TestId.Length > 0 ? r.TestId : r.Name == "All" ? "ratio" : "colorShading",
			RegionOverCenterRg = r.Name == "All" || r.TestId is "ratio" or "statistics" ? null : OverCenter(r.Rg, center?.Rg),
			RegionOverCenterBg = r.Name == "All" || r.TestId is "ratio" or "statistics" ? null : OverCenter(r.Bg, center?.Bg),
		}).ToArray();
	}
}
