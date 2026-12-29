using System.Text.Json;

namespace Cis.Core;

public sealed record TestSuite
{
	public static readonly string[] Ids = [ "badPixel", "badLine", "cluster", "ratio", "colorShading", "statistics" ];
	public static readonly string[] Titles = [ "坏点", "坏线", "簇", "Ratio", "Color Shading", "基础统计" ];

	public TestSettings BadPixel { get; init; } = new();
	public TestSettings BadLine { get; init; } = new();
	public TestSettings Cluster { get; init; } = new();
	public TestSettings Ratio { get; init; } = new();
	public TestSettings ColorShading { get; init; } = new();
	public TestSettings Statistics { get; init; } = new();

	public TestSettings this[string id] => id switch
	{
		"badPixel" => this.BadPixel, "badLine" => this.BadLine, "cluster" => this.Cluster,
		"ratio" => this.Ratio, "colorShading" => this.ColorShading, "statistics" => this.Statistics,
		_ => throw new ArgumentException("未知测试项"),
	};

	public TestSuite With(string id, TestSettings item) => id switch
	{
		"badPixel" => this with { BadPixel = item }, "badLine" => this with { BadLine = item },
		"cluster" => this with { Cluster = item }, "ratio" => this with { Ratio = item },
		"colorShading" => this with { ColorShading = item }, "statistics" => this with { Statistics = item },
		_ => throw new ArgumentException("未知测试项"),
	};

	public TestSettings Effective(string id)
	{
		if (id != "badLine" || this.BadLine.CandidateSource != "points")
			return this[id];
		var d = this.BadLine.Detection;
		return this.BadPixel with
		{
			Mode = this.BadLine.Mode, Limits = this.BadLine.Limits, CandidateSource = "points",
			Detection = this.BadPixel.Detection with { Line = d.Line, Column = d.Column },
		};
	}

	public bool Applies(string id, string scene) => this[id].Mode != "off" && (id switch
	{
		"ratio" or "colorShading" => scene == "flat",
		"statistics" => true,
		_ => scene is "flat" or "dark",
	});

	// The batch also scopes these keys to a source digest and frame.
	public Dictionary<string,string> Keys(Recipe plan)
	{
		static string Hash(object data) => Recipe.Digest(JsonSerializer.Serialize(data, Recipe.Json));
		var layout = plan.Input;
		var origin = Hash(new { physical = layout is null ? null : layout with { BlackLevelDn = [ 0,0,0,0 ] }, plan.Scene, plan.AlgorithmVersion });
		string Calibration(TestSettings t) => Hash(new { origin, levels = t.Black.Dn ?? layout?.BlackLevelDn,
			t.ClipBlack, t.Roi, t.Masks, t.BorderPx, t.ExcludeSaturated });
		string Candidates(TestSettings t) => Hash(new { calibration = Calibration(t),
			detection = t.Detection with { Line = new(), Column = null, Cluster = new(), BorderPx = 0 } });
		var p = Candidates(this.BadPixel);
		var line = this.Effective("badLine");
		var l = line.CandidateSource == "points" ? p : Candidates(line);
		var row = line.Detection.Line;
		var col = line.Detection.Column ?? row;
		var h = Hash(new { l, row = row with { RemoveLineCandidates = false }, col = col with { RemoveLineCandidates = false } });
		var q = row.Enabled && row.RemoveLineCandidates || col.Enabled && col.RemoveLineCandidates
			? Hash(new { p, h, rows = row.RemoveLineCandidates, cols = col.RemoveLineCandidates }) : p;
		var keys = new Dictionary<string,string> { ["P"] = p, ["L"] = l, ["H"] = h, ["Q"] = q };
		foreach (var id in Ids)
		{
			var item = this[id];
			var mask = item.Exclusion switch { "points" => p, "pointsAfterLineRemoval" => q, "lines" => h, _ => null };
			var key = id switch
			{
				"badPixel" => Hash(new { q, this.Cluster.Detection.Cluster.Connectivity, this.Cluster.Detection.Cluster.SplitPolarity }),
				"badLine" => h,
				"cluster" => Hash(new { input = item.Input == "points" ? p : q, item.Detection.Cluster }),
				"colorShading" => Hash(new { c = Calibration(item), mask, item.Green, item.MinimumSignal, item.CenterFraction, item.CornerFraction, item.InsetPx, item.Grid }),
				"ratio" => Hash(new { c = Calibration(item), mask, item.Green, item.MinimumSignal }),
				_ => Hash(new { c = Calibration(item), mask, item.Channel, plan.Regions }),
			};
			keys[id] = this.Applies(id, plan.Scene) ? key : "off";
		}
		var masks = new[] {"ratio","statistics","colorShading"}.Where(id=>keys[id]!="off").Select(id=>this[id].Exclusion).ToHashSet();
		var qNeeded = keys["badPixel"]!="off" || keys["cluster"]!="off" && this.Cluster.Input=="pointsAfterLineRemoval" || masks.Contains("pointsAfterLineRemoval");
		var pNeeded = qNeeded || keys["cluster"]!="off" || masks.Contains("points");
		var lineNeeded = keys["badLine"]!="off" || qNeeded && p!=q || masks.Contains("lines");
		if (!pNeeded)
			keys["P"]="off";
		if (!qNeeded)
			keys["Q"]="off";
		if (!lineNeeded)
		{
			keys["L"]="off";
			keys["H"]="off";
		}
		return keys;
	}
}
