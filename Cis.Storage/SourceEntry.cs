namespace Cis.Storage;

public sealed record SourceEntry(string RelativePath, string Type, long Bytes, long Stamp, string Issue, string Meta);
