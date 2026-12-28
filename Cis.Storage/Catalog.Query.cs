using Dapper;

namespace Cis.Storage;

public sealed partial class Catalog
{
	// Only these field names may be interpolated into SQL. Numbers and text always remain parameters.
	public static readonly string[] Fields = [ "Id", "RelativePath", "Type", "Bytes", "Stamp", "Status", "Frames", "Bits", "Width", "Height",
		"Candidates", "Removed", "Bad", "Bright", "Dark", "Isolated", "Rows", "Columns", "Lines", "Clusters", "MaxArea", "Longest",
		"Mean", "Sdv", "Rg", "Bg", "GrGb", "Saturation", "Label", "Lot", "Wafer", "Site", "DieX", "DieY",
		"Scene", "SampleId", "DeltaBad", "DeltaLines", "DeltaClusters", "Compared", "Duplicate" ];

	public (int Count, List<ResultRow> Rows) Query(long runId, Filter filter, int offset = 0, int limit = 200, bool count = true)
	{
		// Both runs are matched by asset, revision and comparable geometry, never just the leaf name.
		using var db = this.Open();
		var compare = filter.Compare;
		var member = runId == 0 ? "1" : compare == 0 ? "i.AssetId IS NOT NULL" : "(i.AssetId IS NOT NULL OR b.AssetId IS NOT NULL)";
		var direction = filter.Descending ? "DESC" : "ASC";
		var pageCount = -1;
		// First select a page of IDs on the covering index, then project its JSON, reviews and content identities.
		if (runId > 0 && compare == 0 && limit >= 0 && filter.Text.Length == 0
			&& string.IsNullOrWhiteSpace(filter.Site) && string.IsNullOrWhiteSpace(filter.Scene)
			&& filter.Operator.Length == 0 && filter.Operator2.Length == 0
			&& filter.Group is "全部" or "PASS" or "FAIL" or "仅统计"
			&& (filter.Sort == "Id" || (filter.Sort == "Lines" && filter.Then == "Bad") || (filter.Sort == "Bad" && filter.Then == "Id")))
		{
			var source = filter.Group == "全部" ? "FROM RunItem t WHERE t.RunId=@runId" :
				"FROM RunItem t JOIN Asset s ON s.Id=t.AssetId AND s.Revision=t.Revision AND s.Issue='' WHERE t.RunId=@runId AND t.Status=@groupName";
			var order = filter.Sort switch
			{
				"Lines" => $"t.Lines {direction} NULLS LAST,t.Bad {direction} NULLS LAST,t.AssetId",
				"Bad" => $"t.Bad {direction} NULLS LAST,t.AssetId",
				_ => $"t.AssetId {direction}",
			};
			pageCount = count ? db.ExecuteScalar<int>("SELECT count(*) " + source, new { runId, groupName = filter.Group }) : 0;
			member = $"a.Id IN (SELECT t.AssetId {source} ORDER BY {order} LIMIT @take OFFSET @skip)";
		}
		var query = $$"""
			SELECT a.Id, a.RootId, r.Path Root, a.RelativePath, a.Type, v.Id Revision, v.Bytes, v.Stamp, v.Hash,
				CASE WHEN v.Id<>a.Revision THEN '旧修订' ELSE a.Issue END Issue,
				coalesce(i.Meta,a.Meta) Meta, a.Template, coalesce(json_extract(p.Json,'$.scene'),a.Scene) Scene,
				json_extract(coalesce(i.Meta,a.Meta),'$.lot') Lot, json_extract(coalesce(i.Meta,a.Meta),'$.wafer') Wafer,
				json_extract(coalesce(i.Meta,a.Meta),'$.site') Site, json_extract(coalesce(i.Meta,a.Meta),'$.sample_id') SampleId,
				json_extract(coalesce(i.Meta,a.Meta),'$.die_x') DieX, json_extract(coalesce(i.Meta,a.Meta),'$.die_y') DieY,
				@runId RunId, p.Json Plan, p.MeasureKey, i.Expected, coalesce(i.Status,
					CASE WHEN @runId<>0 THEN '单边缺失' WHEN a.Type='RAW' AND a.Template IS NULL THEN '模板待确认' ELSE '未运行' END) Status,
				coalesce(i.Reason,'') Reason, i.Frames, i.Width, i.Height, i.Bits, i.Candidates, i.Removed, i.Bad, i.Bright, i.Dark,
				i.Isolated, i.Rows, i.Columns, i.Lines, i.Clusters, i.MaxArea, i.Longest, i.Mean, i.Sdv, i.Rg, i.Bg, i.GrGb, i.Saturation,
				CASE WHEN rev.Revision<>v.Id OR (rev.RunId<>@runId AND @runId<>0) THEN '待复核' ELSE rev.Label END Label,
				rev.Note, rev.Reviewer, b.Status Previous,
				EXISTS(SELECT 1 FROM SourceRevision s WHERE s.Hash=v.Hash AND s.AssetId<>a.Id AND s.Id=(SELECT Revision FROM Asset WHERE Id=s.AssetId)) Duplicate,
				CASE WHEN @compare=0 THEN NULL WHEN b.AssetId IS NULL OR i.AssetId IS NULL THEN '单边缺失'
					WHEN b.Revision<>i.Revision OR b.Frames IS NOT i.Frames OR b.Width IS NOT i.Width OR b.Height IS NOT i.Height
						OR b.Bits IS NOT i.Bits OR i.Status NOT IN ('PASS','FAIL','仅统计') OR b.Status NOT IN ('PASS','FAIL','仅统计')
						OR (a.Type='RAW' AND (json_extract(q.Json,'$.input') IS NOT json_extract(p.Json,'$.input')
						OR json_extract(q.Json,'$.scene') IS NOT json_extract(p.Json,'$.scene')))
						OR json_extract(q.Json,'$.testRect') IS NOT json_extract(p.Json,'$.testRect')
						OR json_extract(q.Json,'$.masks') IS NOT json_extract(p.Json,'$.masks') THEN '不可比'
					WHEN i.Status<>b.Status THEN b.Status||' → '||i.Status
					WHEN i.Bad IS NOT b.Bad OR i.Lines IS NOT b.Lines OR i.Clusters IS NOT b.Clusters THEN '计数变化'
					ELSE '结论相同' END Compared,
				i.Bad-b.Bad DeltaBad, i.Lines-b.Lines DeltaLines, i.Clusters-b.Clusters DeltaClusters
			FROM Asset a JOIN SourceRoot r ON a.RootId=r.Id
			LEFT JOIN RunItem i ON i.AssetId=a.Id AND i.RunId=@runId
			LEFT JOIN RunItem b ON b.AssetId=a.Id AND b.RunId=@compare
			JOIN SourceRevision v ON v.Id=coalesce(i.Revision,b.Revision,a.Revision)
			LEFT JOIN RecipeSnapshot p ON p.Id=i.PlanId LEFT JOIN RecipeSnapshot q ON q.Id=b.PlanId
			LEFT JOIN Review rev ON rev.Id=(SELECT Id FROM Review WHERE AssetId=a.Id ORDER BY Id DESC LIMIT 1)
			WHERE {{member}}
			""";

		// Compose filters used by both the grid and the export.
		var where = new List<string>();
		if (filter.Text.Length > 0)
			where.Add("instr(lower(Root||'/'||RelativePath||Meta||ifnull(Note,'')),lower(@Text))>0");
		if (!string.IsNullOrWhiteSpace(filter.Site))
			where.Add("Site=@Site");
		if (!string.IsNullOrWhiteSpace(filter.Scene))
			where.Add("Scene=@Scene");
		where.Add(filter.Group switch
		{
			"RAW" or "PNG" or "JPEG" => "Type=@groupName",
			"FAIL" or "PASS" or "仅统计" => "Status=@groupName AND Issue=''",
			"坏线或大簇" => "Type='RAW' AND (Lines>0 OR MaxArea>=4)",
			"待处理" => "(Issue<>'' OR Status NOT IN ('PASS','FAIL','仅统计'))",
			"已标注" => "Label IS NOT NULL", "重复" => "Duplicate=1",
			"翻判" => "Compared IN ('FAIL → PASS','PASS → FAIL')",
			"变化" => "Compared IS NOT NULL AND Compared<>'结论相同'",
			_ => "1",
		});
		static string Condition(string field, string op, string value)
		{
			if (!Fields.Contains(field))
				throw new ArgumentException("未知的筛选字段");
			return op switch
			{
				"<" or ">" or "=" or "<=" or ">=" or "<>" => $"{field} {op} @{value}",
				"为空" => $"{field} IS NULL", "有值" => $"{field} IS NOT NULL", "" => "",
				_ => throw new ArgumentException("未知比较符"),
			};
		}
		var conditions = new[] { Condition(filter.Field, filter.Operator, "v1"), Condition(filter.Field2, filter.Operator2, "v2") }
			.Where(s => s.Length > 0).ToArray();
		if (conditions.Length > 0)
			where.Add("(" + string.Join(filter.Either ? " OR " : " AND ", conditions) + ")");
		if (!Fields.Contains(filter.Sort) || !Fields.Contains(filter.Then))
			throw new ArgumentException("未知的排序字段");
		var from = $" FROM ({query}) WHERE {string.Join(" AND ", where)}";
		var args = new { runId, compare, filter.Text, filter.Site, filter.Scene, groupName = filter.Group, v1 = filter.Value, v2 = filter.Value2,
			skip = offset, take = limit, offset = pageCount < 0 ? offset : 0, limit };
		var n = pageCount >= 0 ? pageCount : count ? db.ExecuteScalar<int>("SELECT count(*)" + from, args) : 0;
		var then = filter.Then == "Id" ? "" : $"{filter.Then} {direction} NULLS LAST, ";
		var rows = db.Query<ResultRow>("SELECT *" + from +
			$" ORDER BY {filter.Sort} {direction} NULLS LAST, {then}Id LIMIT @limit OFFSET @offset", args).ToList();
		foreach (var item in rows)
		{
			if (item.Compared is "不可比" or "单边缺失")
			{
				item.DeltaBad = null;
				item.DeltaLines = null;
				item.DeltaClusters = null;
			}
		}
		return (n, rows);
	}

	public IReadOnlyList<(string Type, string Scene, int Total, int Expected, int Pass, int Fail)> Rates(long runId)
	{
		using var db = this.Open();
		return db.Query<(string, string, int, int, int, int)>("""
			SELECT a.Type, CASE WHEN a.Type='RAW' THEN json_extract(p.Json,'$.scene') ELSE 'image' END Scene,
				count(*), sum(i.Expected), sum(i.Status='PASS'), sum(i.Status='FAIL')
			FROM RunItem i JOIN Asset a ON i.AssetId=a.Id JOIN RecipeSnapshot p ON p.Id=i.PlanId
			WHERE i.RunId=@runId GROUP BY a.Type,2
			""", new { runId }).ToArray();
	}
}
