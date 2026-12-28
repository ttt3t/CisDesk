namespace Cis.Batch;

public sealed record BatchProgress(long RunId, int Finished, int Total, int Reused, int Failed, string File);
