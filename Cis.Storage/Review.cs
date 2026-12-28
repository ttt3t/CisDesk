namespace Cis.Storage;

public sealed record Review(long AssetId, long Revision, long RunId, int FrameIndex, int X, int Y, string Label,
	string Note, string Reviewer, string Created);
