using Cis.Core;

namespace Cis.Storage;

public sealed record MeasuredFrame(string Key, int Index, Measurement Metrics, Verdict Verdict);
