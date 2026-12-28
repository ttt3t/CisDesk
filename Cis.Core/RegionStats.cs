namespace Cis.Core;

public sealed record RegionStats(string Name, Area Rect, ChannelStats[] Channels, double? Rg, double? Bg, double? GrGb);
