namespace Cis.Storage;

/// <summary>
/// Cached inspection of a source revision, kept separate from confirmed recipes and judgments.
/// </summary>
public sealed record ScanReading(long Revision, string Signature, string? PreviewLayout, double? ScanMean,
	double? ScanSaturation, double? CutDn, string? Prediction, string Confidence, string Evidence);
