using Cis.Core;
using Microsoft.VisualBasic.FileIO;
using System.Globalization;
using System.Text;

namespace Cis.Batch;

/// <summary>Derive a separate color report from the same frame's original regional ratios.</summary>
public static class LegacyRoi
{
	// Only used for explicitly identified historical specifications, never for measurements.
	public static (double Min, double Max)? ConvertRange(double low, double high)
	{
		if (!(low > 0 && low <= high) || !double.IsFinite(high) || !double.IsFinite(1 / low))
			return null;
		return (1 / high, 1 / low);
	}

	public static (string File, int Frames, int Missing) Import(string source, string project, CancellationToken ct)
	{
		using var csv = new TextFieldParser(source,Encoding.UTF8) { HasFieldsEnclosedInQuotes = true };
		csv.SetDelimiters(",");
		var header = csv.ReadFields() ?? throw new InvalidDataException("ROI 表为空");
		int Column(string name) => Array.IndexOf(header,name);
		var id = Column("asset_id");
		var revision = Column("revision");
		var frame = Column("frame_index");
		var role = Column("roi");
		var rg = Column("rg");
		var bg = Column("bg");
		var domain = Column("test_id");
		var unit = Column("unit");
		if (id<0 || revision<0 || frame<0 || role<0)
			throw new InvalidDataException("需要 asset_id、revision、frame_index、roi 列。");
		var groups = new Dictionary<(long Id,long Revision,int Frame), Dictionary<string,RegionStats>>();
		while (!csv.EndOfData && csv.ReadFields() is { } row)
		{
			ct.ThrowIfCancellationRequested();
			if (row.Length!=header.Length)
				throw new InvalidDataException($"第 {csv.LineNumber} 行列数不一致");
			if (unit>=0 && row[unit]=="code" || domain>=0 && row[domain]!="colorShading")
				continue;
			var key = (long.Parse(row[id]),long.Parse(row[revision]),int.Parse(row[frame]));
			if (!groups.TryGetValue(key,out var regions))
			{
				regions = [];
				groups.Add(key,regions);
			}
			var name=row[role];
			if (name != "Center" && !Corner.Names.Contains(name))
				continue;
			double? Number(int col) => col>=0 && double.TryParse(row[col],NumberStyles.Float,CultureInfo.InvariantCulture,out var v)
				&& double.IsFinite(v) ? v : null;
			var current=new RegionStats(name,new(0,0,0,0),[],Number(rg),Number(bg),null);
			if (regions.TryGetValue(name,out var previous) && (previous.Rg,previous.Bg)!=(current.Rg,current.Bg))
				throw new InvalidDataException($"文件、修订、帧 {key} 的 {name} 原始色比有冲突");
			regions[name]=current;
		}
		var dir=Directory.CreateDirectory(Path.Combine(project,"exports")).FullName;
		var path=Path.Combine(dir,$"historical-colors-{DateTime.Now:yyyyMMdd-HHmmss-fff}.csv");
		using var writer = new StreamWriter(path,false,new UTF8Encoding(true));
		writer.WriteLine("asset_id,revision,frame_index,roi_role,region_over_center_rg,region_over_center_bg,validity");
		var missing=0;
		foreach (var (key,regions) in groups)
		{
			var corners=Corner.From(RegionStats.Normalize(regions.Values.ToList()));
			if (corners.Any(c=>c.Rg is null || c.Bg is null))
				++missing;
			foreach (var c in corners)
			{
				var status=c.Rg is null || c.Bg is null ? "缺少区域色比，需要补算" : "历史区域色比派生";
				writer.WriteLine(FormattableString.Invariant($"{key.Id},{key.Revision},{key.Frame},{c.Name},{c.Rg:R},{c.Bg:R},{status}"));
			}
		}
		return (path,groups.Count,missing);
	}
}
