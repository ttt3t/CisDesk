namespace Cis.Core;

/// <summary>
/// Compact frame metrics, stored separately from position lists and regions.
/// </summary>
public sealed partial record Measurement
{
	public Dictionary<string,string> ItemKeys { get; init; } = [];
	public Dictionary<string,string> ItemErrors { get; init; } = [];
	public Corner[] Corners { get; init; } = [];
	public required bool Raw { get; init; }
	public required int Width { get; init; }
	public required int Height { get; init; }
	public required int Bits { get; init; }
	public int Orientation { get; init; } = 1;
	public string Space { get; init; } = "";
	public string Error { get; init; } = "";
	public int Total { get; init; }
	public int Masked { get; init; }
	public int? Detectable { get; init; }
	public int? Candidates { get; init; }
	public int? Removed { get; init; }
	public int? Bad { get; init; }
	public int? Bright { get; init; }
	public int? Dark { get; init; }
	public int? Isolated { get; init; }
	public int? Unclustered { get; init; }
	public int? Rows { get; init; }
	public int? Columns { get; init; }
	public int? Lines => this.Rows is null && this.Columns is null ? null : this.Rows.GetValueOrDefault() + this.Columns.GetValueOrDefault();
	public int? Longest { get; init; }
	public int? Clusters { get; init; }
	public int? MaxArea { get; init; }
	public double? Mean { get; init; }
	public double? Sdv { get; init; }
	public double? Rg { get; init; }
	public double? Bg { get; init; }
	public double? GrGb { get; init; }
	public double? Saturation { get; init; }
	public double? BlackFraction { get; init; }
	public ChannelStats[] Channels { get; init; } = [];
	public bool SummaryOnly { get; init; }

	public Verdict Judge(Limits limits)
	{
		var failures = new List<string>();
		var missing = new List<string>();
		if (this.Error.Length != 0)
			missing.Add(this.Error);
		void Check(string name, double? value, double? low, double? high)
		{
			if (low is null && high is null)
				return;
			if (value is null)
				missing.Add(name + " 不可测");
			else if (value < low)
				failures.Add(FormattableString.Invariant($"{name} {value:G12} < {low:G12}"));
			else if (value > high)
				failures.Add(FormattableString.Invariant($"{name} {value:G12} > {high:G12}"));
		}
		Check("候选", this.Candidates, null, limits.CandidateCountMax);
		Check(this.Raw ? "坏点" : "图像异常点", this.Bad, null, limits.BadCountMax);
		Check("孤立点", this.Isolated, null, limits.IsolatedCountMax);
		Check(this.Raw ? "坏行" : "疑似横纹", this.Rows, null, limits.RowCountMax);
		Check(this.Raw ? "坏列" : "疑似竖纹", this.Columns, null, limits.ColumnCountMax);
		Check(this.Raw ? "坏线" : "疑似条纹", this.Lines, null, limits.LineCountMax);
		Check("簇数", this.Clusters, null, limits.ClusterCountMax);
		Check("最大簇", this.MaxArea, null, limits.MaxAreaPx);
		Check("R/G", this.Rg, limits.RgMin, limits.RgMax);
		Check("B/G", this.Bg, limits.BgMin, limits.BgMax);
		Check("Gr/Gb", this.GrGb, limits.GrGbMin, limits.GrGbMax);
		Check("均值", this.Mean, limits.MeanMin, limits.MeanMax);
		Check("SDV", this.Sdv, limits.SdvMin, limits.SdvMax);
		Check("饱和占比", this.Saturation, null, limits.SaturationMax);
		var status = missing.Count > 0 ? "无效" : !limits.Enabled ? "仅统计" : failures.Count > 0 ? "FAIL" : "PASS";
		return new(status, string.Join("，", missing.Concat(failures)));
	}
}
