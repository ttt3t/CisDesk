using Dapper;

namespace Cis.Storage;

public sealed partial class Catalog
{
	// Only these field names may be interpolated into SQL. Numbers and text always remain parameters.
	public static readonly string[] Fields = [ "Id", "RelativePath", "Type", "Bytes", "Stamp", "Status", "Frames", "Bits", "Width", "Height",
		"Candidates", "Removed", "Bad", "Bright", "Dark", "Isolated", "Rows", "Columns", "Lines", "Clusters", "MaxArea", "Longest",
		"Mean", "Sdv", "Rg", "Bg", "GrGb", "Saturation", "Label", "Lot", "Wafer", "Site", "DieX", "DieY",
		"Scene", "SampleId", "DeltaBad", "DeltaLines", "DeltaClusters", "Compared", "Duplicate", "Extension", "Resolution", "SceneGroup", "HBin", "SBin", "FileName", "Note", "Reason",
		"DetectedFormat", "LayoutSource", "SceneSource", "LayoutState", "RuleName", "DirectoryName", "Previous", "ImageBad", "Horizontal", "Vertical", "RawBad", "RawRows", "RawColumns", "ScanMean", "ScanSaturation", "Confidence", "Prediction", "CutDn", "CsRgMin", "CsRgMax", "CsBgMin", "CsBgMax", "WorstCorner" ];

	public (int Count, List<ResultRow> Rows) Query(long runId, Filter filter, int offset = 0, int limit = 200, bool count = true,
		Distribution? facets = null, CancellationToken ct = default, string? choicesFor = null, bool inspectPriorLayout = false)
	{
		// Both runs are matched by asset, revision and comparable geometry, never just the leaf name.
		using var db = this.Open();
		using var tx = db.BeginTransaction(deferred: true);
		ct.ThrowIfCancellationRequested();
		var compare = runId == 0 ? 0 : filter.Compare;
		var member = runId == 0 ? "1" : "i.AssetId IS NOT NULL";
		var direction = filter.Descending ? "DESC" : "ASC";
		var pageCount = -1;
		// First select a page of IDs on the covering index, then project its JSON, reviews and content identities.
		if (facets is null && filter.Order is null && filter.Columns?.Count is not > 0 && filter.Choices?.Count is not > 0 && runId > 0 && compare == 0 && limit >= 0 && filter.Text.Length == 0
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
			pageCount = count ? db.ExecuteScalar<int>("SELECT count(*) " + source, new { runId, groupName = filter.Group }, tx) : 0;
			member = $"a.Id IN (SELECT t.AssetId {source} ORDER BY {order} LIMIT @take OFFSET @skip)";
		}
		var join = runId == 0 ? "LEFT JOIN" : "JOIN";
		var scene = runId == 0 ? "a.Scene" : "CASE WHEN json_extract(i.Meta,'$.subtype')='other' THEN 'other' ELSE COALESCE(json_extract(p.Json,'$.scene'),'unknown') END";
		var width = runId == 0 ? "coalesce(rec.Width,json_extract(e.PreviewLayout,'$.width'))" : "i.Width";
		var height = runId == 0 ? "coalesce(rec.Height,json_extract(e.PreviewLayout,'$.height'))" : "i.Height";
		var validRg = "a.Type='RAW' AND " + scene + "='flat' AND (i.Status IN ('PASS','FAIL','仅统计') OR json_extract(p.Json,'$.schemaVersion')=2)";
		// Only recognition may inspect the old layout of this same revision, before validating its sample mapping.
		var readingGuard = inspectPriorLayout ? "" : "AND (a.Template IS NULL OR a.Template=e.PreviewLayout)";
		// JSON numbers such as 1 and 1.002 arrive as different SQLite types. Keep NULL but normalize all
		// four extrema to REAL before Dapper infers the result shape from the first row on each page.
		var query = $$"""
			SELECT a.Id, a.RootId, r.Path Root, a.RelativePath, a.Type, v.Id Revision, v.Bytes, v.Stamp, v.Hash,
				CASE WHEN v.Id<>a.Revision THEN '旧修订' ELSE a.Issue END Issue,
				coalesce(i.Meta,a.Meta) Meta, a.Template, {{scene}} Scene,
				suffix(a.RelativePath) Extension, leaf(a.RelativePath) FileName, r.Path||'/'||a.RelativePath DirectoryName,
				CASE WHEN {{width}} IS NULL OR {{height}} IS NULL THEN '待确认' ELSE {{width}}||'×'||{{height}} END Resolution,
				CASE WHEN a.Type<>'RAW' THEN '其他' WHEN {{scene}}='dark' THEN 'Dark' WHEN {{scene}}='flat' THEN 'Light'
					WHEN {{scene}}='other' THEN '其他' WHEN @runId=0 AND a.Scene IS NULL THEN coalesce(e.Prediction,'待确认') ELSE '待确认' END SceneGroup,
				cs.Data ColorJson,CAST(json_extract(cs.Data,'$.rgMin.value') AS REAL) CsRgMin,CAST(json_extract(cs.Data,'$.rgMax.value') AS REAL) CsRgMax,
				CAST(json_extract(cs.Data,'$.bgMin.value') AS REAL) CsBgMin,CAST(json_extract(cs.Data,'$.bgMax.value') AS REAL) CsBgMax,
				json_extract(cs.Data,'$.worst.corner') WorstCorner,
				e.Signature,e.PreviewLayout,e.Prediction,e.Confidence,e.Evidence,e.ScanMean,e.ScanSaturation,e.CutDn,
				CASE WHEN @runId=0 THEN rec.Suggestion END Suggestion,
				CASE WHEN @runId=0 THEN coalesce(rec.LayoutSource,CASE WHEN e.PreviewLayout IS NULL THEN NULL WHEN e.PreviewLayout=(SELECT Json FROM Preferences WHERE Name='default-layout') THEN '项目默认' ELSE '自动预览' END) ELSE coalesce(json_extract(i.Meta,'$.layoutSource'),'历史方案') END LayoutSource,
				CASE WHEN @runId=0 THEN coalesce(rec.SceneSource,iif(e.Prediction IS NULL,NULL,'画面均值')) ELSE coalesce(json_extract(i.Meta,'$.sceneSource'),'历史方案') END SceneSource,
				CASE WHEN @runId=0 THEN coalesce(rec.DetectedFormat,json_extract(e.PreviewLayout,'$.format')) WHEN a.Type='RAW' THEN json_extract(p.Json,'$.input.format') ELSE a.Type END DetectedFormat,
				CASE WHEN @runId=0 THEN rec.AutoPlan END AutoPlan, CASE WHEN @runId=0 THEN rec.RuleName ELSE json_extract(i.Meta,'$.rule') END RuleName,
				CAST(json_extract(coalesce(i.Meta,a.Meta),'$.hbin') AS INTEGER) HBin,
				CAST(json_extract(coalesce(i.Meta,a.Meta),'$.sbin') AS INTEGER) SBin,
				json_extract(coalesce(i.Meta,a.Meta),'$.lot') Lot, json_extract(coalesce(i.Meta,a.Meta),'$.wafer') Wafer,
				json_extract(coalesce(i.Meta,a.Meta),'$.site') Site, json_extract(coalesce(i.Meta,a.Meta),'$.sample_id') SampleId,
				CAST(json_extract(coalesce(i.Meta,a.Meta),'$.die_x') AS INTEGER) DieX, CAST(json_extract(coalesce(i.Meta,a.Meta),'$.die_y') AS INTEGER) DieY,
				@runId RunId, p.Json Plan, p.MeasureKey, i.Expected, coalesce(i.Status,
					CASE WHEN @runId<>0 THEN '单边缺失' WHEN a.Type='RAW' AND a.Template IS NULL AND (e.PreviewLayout IS NULL OR e.PreviewLayout IS NOT (SELECT Json FROM Preferences WHERE Name='default-layout')) THEN iif(e.PreviewLayout IS NULL,'模板待确认','自动预览') ELSE '未运行' END) Status,
				coalesce(i.Reason,'') Reason, {{(runId == 0 ? "rec.Frames" : "i.Frames")}} Frames, {{width}} Width, {{height}} Height,
				{{(runId == 0 ? "coalesce(rec.Bits,json_extract(e.PreviewLayout,'$.effectiveBits'))" : "i.Bits")}} Bits, i.Candidates, i.Removed, i.Bad, i.Bright, i.Dark,
				CASE WHEN a.Type='RAW' THEN i.Bad END RawBad, CASE WHEN a.Type='RAW' THEN i.Rows END RawRows,
				CASE WHEN a.Type='RAW' THEN i.Columns END RawColumns, CASE WHEN a.Type<>'RAW' THEN i.Bad END ImageBad,
				CASE WHEN a.Type<>'RAW' THEN i.Rows END Horizontal, CASE WHEN a.Type<>'RAW' THEN i.Columns END Vertical,
				i.Isolated, i.Rows, i.Columns, i.Lines, i.Clusters, i.MaxArea, i.Longest, i.Mean, i.Sdv, CASE WHEN {{validRg}} THEN i.Rg END Rg, i.Bg, i.GrGb, i.Saturation,
				CASE WHEN rev.Revision<>v.Id OR (rev.RunId<>@runId AND @runId<>0) THEN '待复核' ELSE rev.Label END Label,
				rev.Note, rev.Reviewer, b.Status Previous,
				EXISTS(SELECT 1 FROM SourceRevision s WHERE s.Hash=v.Hash AND s.AssetId<>a.Id AND s.Id=(SELECT Revision FROM Asset WHERE Id=s.AssetId)) Duplicate,
				CASE WHEN @compare=0 THEN NULL WHEN b.AssetId IS NULL OR i.AssetId IS NULL THEN '不可比'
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
			{{join}} RunItem i ON i.AssetId=a.Id AND i.RunId=@runId
			LEFT JOIN ColorResult cs ON cs.RunId=i.RunId AND cs.AssetId=i.AssetId
			LEFT JOIN RunItem b ON b.AssetId=a.Id AND b.RunId=@compare
			JOIN SourceRevision v ON v.Id=coalesce(i.Revision,b.Revision,a.Revision)
			LEFT JOIN Recognition rec ON rec.Revision=v.Id
			LEFT JOIN ScanReading e ON @runId=0 AND e.Revision=a.Revision AND a.Issue='' {{readingGuard}}
			LEFT JOIN RecipeSnapshot p ON p.Id=i.PlanId LEFT JOIN RecipeSnapshot q ON q.Id=b.PlanId
			LEFT JOIN Review rev ON rev.Id=(SELECT Id FROM Review WHERE AssetId=a.Id ORDER BY Id DESC LIMIT 1)
			WHERE {{member}}
			""";

		query = $"""
			SELECT *, CASE WHEN Issue<>'' THEN Issue WHEN Width IS NULL OR (RunId=0 AND Type='RAW' AND Template IS NULL AND coalesce(LayoutSource,'')<>'项目默认') THEN '布局待确认'
				WHEN SceneGroup='待确认' THEN '场景待确认' ELSE '已确认' END LayoutState FROM ({query})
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
			"有坏线" => "Type='RAW' AND Lines>0", "有簇" => "Type='RAW' AND Clusters>0",
			"待确认" => "LayoutState IN ('布局待确认','场景待确认')", "格式冲突" => "Issue LIKE '%签名%' OR Issue LIKE '%冲突%'",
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
		var args = new DynamicParameters(new { runId, compare, filter.Text, filter.Site, filter.Scene, groupName = filter.Group, v1 = filter.Value, v2 = filter.Value2,
			skip = offset, take = limit, offset = pageCount < 0 ? offset : 0, limit });
		var tests = new List<(string Field, string Test)>();
		foreach (var (field, values) in filter.Choices ?? [])
		{
			if (!Fields.Contains(field))
				throw new ArgumentException("未知分类");
			if (values.Length == 0)
				continue;
			var param = "choice" + tests.Count;
			args.Add(param, values);
			tests.Add((field, $"coalesce(cast({field} as text),'—') IN @{param}"));
		}
		foreach (var (field, text) in filter.Columns ?? [])
		{
			if (!Fields.Contains(field))
				throw new ArgumentException("未知列");
			var param = "col" + tests.Count;
			if (field is "FileName" or "RelativePath" or "DirectoryName" or "Note" or "Reason" or "SampleId" or "Lot" or "Wafer")
			{
				var exact = text.StartsWith('=');
				args.Add(param, exact ? text[1..] : text);
				tests.Add((field, exact ? $"{field}=@{param} COLLATE NOCASE" : $"instr(lower({field}), lower(@{param}))>0"));
				continue;
			}
			var condition = ColumnCondition.Parse(text);
			args.Add(param, condition.First);
			args.Add(param + "end", condition.Second);
			var predicate = condition.Op switch
			{
				"inside" => $"{field} BETWEEN @{param} AND @{param}end",
				"outside" => $"{field} NOT BETWEEN @{param} AND @{param}end",
				"为空" or "无值" => $"{field} IS NULL", "有值" => $"{field} IS NOT NULL",
				"未测" => $"{field} IS NULL AND Frames IS NULL AND Status NOT IN ('无效','源已变化')",
				"计算失败" => $"{field} IS NULL AND (Status IN ('无效','源已变化') OR (SceneGroup='Light' AND Frames IS NOT NULL))",
				"不适用" => $"{field} IS NULL AND " + (field == "Rg" ? "SceneGroup IN ('Dark','其他')" : "Frames IS NOT NULL AND Status<>'无效'"),
				_ => $"{field} {condition.Op} @{param}",
			};
			tests.Add((field, predicate));
		}
		var sorts = filter.Order ?? [ (filter.Descending ? "-" : "") + filter.Sort, filter.Then == "Id" ? "Id" : (filter.Descending ? "-" : "") + filter.Then ];
		string[] compact = [ "Id","Resolution","SceneGroup","Extension","Type","Width","Height","Bits","Frames","Status",
			"RawBad","RawRows","RawColumns","Lines","Isolated","Clusters","MaxArea","Rg","Bg","GrGb","Mean","Sdv" ];
		var fast = runId > 0 && limit is >= 0 and <= 500 && pageCount < 0 && filter.Text.Length == 0
			&& string.IsNullOrEmpty(filter.Site) && string.IsNullOrEmpty(filter.Scene) && filter.Operator == "" && filter.Operator2 == ""
			&& filter.Group is "全部" or "RAW" or "JPEG" or "PNG" or "有簇" or "有坏线" or "坏线或大簇"
			&& (choicesFor is null || compact.Contains(choicesFor)) && tests.All(t => compact.Contains(t.Field))
			&& sorts.All(t => compact.Contains(t.TrimStart('-'))) && db.ExecuteScalar<int>("SELECT 1 FROM Browse WHERE RunId=@runId LIMIT 1",new {runId},tx) == 1;
		var selection = fast ? "Browse WHERE RunId=@runId AND " : $"({query}) WHERE ";
		string From(string? omit = null) => $" FROM {selection}" +
			string.Join(" AND ", where.Concat(tests.Where(t => t.Field != omit).Select(t => t.Test)).Select(t => $"({t})"));
		var from = From();
		var n = pageCount >= 0 ? pageCount : count ? db.ExecuteScalar<int>("SELECT count(*)" + from, args, tx) : 0;
		if (facets is not null)
		{
			facets.Total = db.ExecuteScalar<int>(runId == 0 ? "SELECT count(*) FROM Asset" : "SELECT count(*) FROM RunItem WHERE RunId=@runId", args, tx);
			string[] groups = choicesFor is null ? [ "Resolution", "SceneGroup", "Extension" ] : [ choicesFor ];
			foreach (var field in groups)
			{
				ct.ThrowIfCancellationRequested();
				if (!Fields.Contains(field))
					throw new ArgumentException("未知分类");
				var entries = db.Query<(string Value, int Count)>($"SELECT coalesce(cast({field} AS text),'—'),count(*)" + From(field) + " GROUP BY 1", args, tx)
					.ToDictionary(p => p.Value, p => p.Count);
				foreach (var value in filter.Choices?.GetValueOrDefault(field) ?? [])
					entries.TryAdd(value, 0);
				facets.Groups[field] = entries;
			}
			if (choicesFor is null)
			{
				args.Add("low", filter.Low);
				args.Add("high", filter.High);
				var bins = db.QuerySingle<(int Low, int Middle, int High, int Missing)>("""
					SELECT count(*) FILTER(WHERE Rg<@low),count(Rg),count(*) FILTER(WHERE Rg>@high),count(*)-count(Rg)
					""" + From("Rg"), args, tx);
				facets.Below = bins.Low;
				facets.Above = bins.High;
				facets.Within = bins.Middle - bins.Low - bins.High;
				facets.Missing = bins.Missing;
			}
		}
		ct.ThrowIfCancellationRequested();
		var ordering = new List<string>();
		foreach (var token in sorts)
		{
			var name = token.TrimStart('-');
			if (!Fields.Contains(name))
				throw new ArgumentException("未知排序列");
			var dir = token.StartsWith('-') ? "DESC" : "ASC";
			if (name == "Resolution")
				ordering.Add($"Width*Height {dir} NULLS LAST, Width {dir} NULLS LAST, Height {dir} NULLS LAST");
			else if (name == "Rg" && filter.Reference is not null)
			{
				args.Add("reference", filter.Reference);
				ordering.Add("abs(Rg-@reference) DESC NULLS LAST");
			}
			else
				ordering.Add($"{name} {dir} NULLS LAST");
		}
		ordering.Add("Id");
		var sorted = $" ORDER BY {string.Join(",", ordering)}";
		var page = from + sorted + " LIMIT @limit OFFSET @offset";
		if (fast)
		{
			var ids = db.Query<long>("SELECT Id" + page, args, tx).ToArray();
			if (ids.Length == 0)
				return (n, []);
			args.Add("ids", ids);
			var projected = query.Replace("WHERE " + member, "WHERE i.AssetId IN @ids");
			page = $" FROM ({projected}) " + sorted;
		}
		var rows = db.Query<ResultRow>("SELECT *" + page, args, tx).ToList();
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
