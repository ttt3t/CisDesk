namespace Cis.Core;

public sealed record AnalysisResult(Measurement Metrics, IReadOnlyList<RegionStats> Regions, IReadOnlyList<Defect> Details);
