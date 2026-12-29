using Cis.Core;
using Dapper;
using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Text.Json;

namespace Cis.Storage;

public sealed partial class Catalog
{
	public long Begin(Recipe draft, IReadOnlyList<ResultRow> members, long parent, bool useMeans = false)
	{
		draft.Validate();
		if (members.Count == 0)
			throw new InvalidOperationException("当前范围没有文件");
		long runId = 0;
		this.Write((db, tx) =>
		{
			runId = db.ExecuteScalar<long>("""
				INSERT INTO Run(Parent,Created,Title,Json,State,Total) VALUES(@parent,@created,@title,@json,'运行中',@total) RETURNING Id
				""", new { parent, created = DateTimeOffset.Now.ToString("O"), title = draft.RecipeId, json = draft.Serialize(), total = members.Count }, tx);
			var plans = new Dictionary<(bool Raw, string? Template, string? Scene,long Length), (string Id, bool Expected)>();
			foreach (var member in members)
			{
				var meanScene = useMeans ? member.MeanScene(draft) : null;
				var key = (member.Raw, member.Template, member.Scene ?? meanScene, member.Template is null && member.Raw ? member.Bytes : 0L);
				if (!plans.TryGetValue(key, out var plan))
				{
					var recipe = member.ForRun(draft,useMeans);
					recipe.Validate();
					if (recipe.Tests is null && member.Raw && recipe.Input is not null && recipe.Scene == "unknown" && recipe.Limits.Enabled)
						throw new InvalidDataException("未知场景仅可统计，启用 RAW 判退前请明确选择亮场或暗场");
					var json = recipe.Serialize();
					var measureKey = recipe.MeasurementKey(member.Raw);
					var id = Recipe.Digest(json + measureKey);
					plan = (id, member.Raw ? recipe.JudgesRaw : recipe.Image.Limits.Enabled);
					db.Execute("INSERT OR IGNORE INTO RecipeSnapshot VALUES(@id,@json,@measureKey)", new { id, json, measureKey }, tx);
					plans.Add(key, plan);
				}
				db.Execute("""
					INSERT INTO RunItem(RunId,AssetId,Revision,PlanId,Expected,Meta)
					VALUES(@runId,@Id,@Revision,@planId,@Expected,json_set(@Meta,'$.layoutSource',@layout,'$.sceneSource',@source,'$.rule',@rule,'$.subtype',@scene))
					""", new { runId, member.Id, member.Revision, planId = plan.Id, plan.Expected, member.Meta, layout = member.Template is null && draft.Input is not null && member.Raw ? "项目默认" : member.LayoutSource,
					source = meanScene is not null ? "本次采用均值" : member.Scene is null && member.Raw ? "方案默认" : member.SceneSource,
					rule = member.RuleName, scene = member.Scene ?? meanScene }, tx);
			}
		});
		return runId;
	}

	public void CommitFrame(long runId, long assetId, MeasuredFrame frame, AnalysisResult? result)
	{
		// keep compressed detail blocks in the same SQLite transaction as the frame reference
		byte[]? block = null;
		if (result is not null)
		{
			using var stream = new MemoryStream();
			using (var gz = new GZipStream(stream, CompressionLevel.Fastest, true))
				JsonSerializer.Serialize(gz, result.Details, Recipe.Json);
			block = stream.ToArray();
		}
		this.Write((db, tx) =>
		{
			if (result is not null)
			{
				db.Execute("INSERT OR IGNORE INTO FrameMeasurement VALUES(@Key,@metrics,@regions,@block)",
					new { frame.Key, metrics = JsonSerializer.Serialize(frame.Metrics, Recipe.Json), regions = JsonSerializer.Serialize(result.Regions, Recipe.Json), block }, tx);
			}
			db.Execute("""
				INSERT OR REPLACE INTO FrameResult VALUES(@runId,@assetId,@Index,@Key,@Status,@Reason)
				""", new { runId, assetId, frame.Index, frame.Key, frame.Verdict.Status, frame.Verdict.Reason }, tx);
		});
	}

	// Immutable completed runs have a narrow projection for facet counts and sorting.
	static void IndexRun(SqliteConnection db, SqliteTransaction tx, long runId)
	{
		db.Execute("""
			INSERT OR REPLACE INTO Browse SELECT i.RunId,i.AssetId,
				CASE WHEN i.Width IS NULL OR i.Height IS NULL THEN '待确认' ELSE i.Width||'×'||i.Height END,
				CASE WHEN a.Type<>'RAW' OR json_extract(i.Meta,'$.subtype')='other' THEN '其他'
					WHEN json_extract(p.Json,'$.scene')='dark' THEN 'Dark' WHEN json_extract(p.Json,'$.scene')='flat' THEN 'Light' ELSE '待确认' END,
				suffix(a.RelativePath),a.Type,i.Width,i.Height,i.Bits,i.Frames,i.Status,
				iif(a.Type='RAW',i.Bad,NULL),iif(a.Type='RAW',i.Rows,NULL),iif(a.Type='RAW',i.Columns,NULL),
				i.Lines,i.Isolated,i.Clusters,i.MaxArea,
				CASE WHEN (i.Status IN ('PASS','FAIL','仅统计') OR json_extract(p.Json,'$.schemaVersion')=2) AND a.Type='RAW' AND json_extract(p.Json,'$.scene')='flat' THEN i.Rg END,
				i.Bg,i.GrGb,i.Mean,i.Sdv
			FROM RunItem i JOIN Asset a ON a.Id=i.AssetId JOIN RecipeSnapshot p ON p.Id=i.PlanId WHERE i.RunId=@runId
			""", new { runId }, tx);
	}

	public void End(long runId, string state)
	{
		this.Write((db, tx) =>
		{
			if (state == "已完成")
				IndexRun(db, tx, runId);
			db.Execute("UPDATE Run SET State=@state WHERE Id=@runId", new { runId, state }, tx);
			db.Execute("""
				UPDATE RunItem SET Status=@state WHERE RunId=@runId AND Status IN ('排队','运行中')
				""", new { runId, state }, tx);
		});
	}

	public void Fail(long runId, long assetId, string status, string reason)
	{
		this.Write((db, tx) =>
		{
			db.Execute("UPDATE RunItem SET Status=@status,Reason=@reason WHERE RunId=@runId AND AssetId=@assetId",
				new { runId, assetId, status, reason }, tx);
			if (status == "源已变化")
				db.Execute("UPDATE Asset SET Issue='源已变化' WHERE Id=@assetId AND Revision=(SELECT Revision FROM RunItem WHERE AssetId=@assetId AND RunId=@runId)",
					new { runId, assetId }, tx);
		});
	}

	public void Finish(long runId, long assetId, IReadOnlyList<MeasuredFrame> frames) =>
		this.Write((db, tx) => Summarize(db, tx, runId, assetId, frames));

	public void RecordHash(long revision, string hash) => this.Write((db, tx) =>
		db.Execute("UPDATE SourceRevision SET Hash=@hash WHERE Id=@revision AND Hash IS NULL", new { revision, hash }, tx));

	// Rejudge only the measurements of the frozen source revisions. Never open source files here.
	public long Rejudge(long parent, Recipe draft, IReadOnlyList<ResultRow> rows, CancellationToken ct)
	{
		if (rows.Any(r => r.RunId != parent || r.MeasureKey != r.Resolve(draft).MeasurementKey(r.Raw)))
			throw new InvalidOperationException("测量参数发生变化，需要重新分析");
		var runId = this.Begin(draft, rows, parent);
		this.Write((db, tx) =>
		{
			foreach (var item in rows)
			{
				ct.ThrowIfCancellationRequested();
				if (item.Frames is null || item.Issue.Length > 0 || item.Status is not ("PASS" or "FAIL" or "仅统计" or "无效"))
				{
					db.Execute("UPDATE RunItem SET Status=@state,Reason=@reason WHERE RunId=@runId AND AssetId=@Id",
						new { runId, item.Id, state = item.State, reason = item.Reason }, tx);
					continue;
				}
				var values = db.Query<(string Key, int Index, string Data)>("""
					SELECT f.MeasurementKey,f.FrameIndex,m.Metrics FROM FrameResult f
					JOIN FrameMeasurement m ON m.Key=f.MeasurementKey WHERE f.AssetId=@Id AND f.RunId=@parent ORDER BY f.FrameIndex
					""", new { item.Id, parent }, tx);
				var frames = new List<MeasuredFrame>();
				foreach (var (key, index, data) in values)
				{
					var metrics = JsonSerializer.Deserialize<Measurement>(data, Recipe.Json)!;
					var verdict = metrics.JudgePlan(item.Resolve(draft));
					frames.Add(new(key, index, metrics, verdict));
					db.Execute("INSERT INTO FrameResult VALUES(@runId,@Id,@idx,@key,@Status,@Reason)",
						new { runId, item.Id, idx = index, key, verdict.Status, verdict.Reason }, tx);
				}
				if (frames.Count != item.Frames)
					throw new InvalidDataException("历史帧记录不完整");
				Summarize(db, tx, runId, item.Id, frames);
			}
			IndexRun(db, tx, runId);
			db.Execute("UPDATE Run SET State='已完成' WHERE Id=@runId", new { runId }, tx);
		});
		return runId;
	}

	public void Resume(long runId)
	{
		this.Write((db, tx) =>
		{
			db.Execute("DELETE FROM Browse WHERE RunId=@runId", new { runId }, tx);
			db.Execute("UPDATE Run SET State='运行中' WHERE Id=@runId", new { runId }, tx);
			db.Execute("UPDATE RunItem SET Status='排队', Reason='' WHERE RunId=@runId AND Status IN ('中断','已取消','运行中')", new { runId }, tx);
		});
	}

	static void Summarize(SqliteConnection db, SqliteTransaction tx, long runId, long assetId, IReadOnlyList<MeasuredFrame> frames)
	{
		var status = frames.Any(f => f.Verdict.Status == "无效") ? "无效" : frames.Any(f => f.Verdict.Status == "FAIL") ? "FAIL" : frames[0].Verdict.Status;
		var reason = string.Join("；", frames.Where(f => f.Verdict.Reason.Length > 0 || f.Metrics.SummaryOnly)
			.Select(f => $"帧 {f.Index + 1} {f.Verdict.Reason}{(f.Metrics.SummaryOnly ? " 超出明细容量，仅摘要" : "")}"));
		var values = frames.Select(f => f.Metrics).ToArray();
		var first = values[0];
		if (first.Raw)
		{
			var json = db.QuerySingle<string>("SELECT p.Json FROM RunItem i JOIN RecipeSnapshot p ON p.Id=i.PlanId WHERE i.RunId=@runId AND i.AssetId=@assetId",
				new {runId,assetId},tx);
			var plan = Recipe.Parse(json);
			if (plan.Scene == "flat")
			{
				var summary = ColorSummary.From(frames, plan.Tests?.ColorShading.Limits ?? new());
				db.Execute("INSERT OR REPLACE INTO ColorResult VALUES(@runId,@assetId,@data)",
					new {runId,assetId,data = JsonSerializer.Serialize(summary,Recipe.Json)},tx);
			}
		}
		db.Execute("""
			UPDATE RunItem SET Status=@status,Reason=@reason,Frames=@n,Width=@Width,Height=@Height,Bits=@Bits,
				Candidates=@candidates,Removed=@removed,Bad=@bad,Bright=@bright,Dark=@dark,Isolated=@isolated,
				Rows=@rows,Columns=@columns,Lines=@lines,Clusters=@clusters,MaxArea=@maxArea,Longest=@longest,
				Mean=@mean,Sdv=@sdv,Rg=@rg,Bg=@bg,GrGb=@grgb,Saturation=@saturation WHERE RunId=@runId AND AssetId=@assetId
			""", new
		{
			runId, assetId, status, reason, n = values.Length, first.Width, first.Height, first.Bits,
			candidates = values.Max(f => f.Candidates), removed = values.Max(f => f.Removed),
			bad = values.Max(f => f.Bad), bright = values.Max(f => f.Bright), dark = values.Max(f => f.Dark),
			isolated = values.Max(f => f.Isolated), rows = values.Max(f => f.Rows), columns = values.Max(f => f.Columns),
			lines = values.Max(f => f.Lines), clusters = values.Max(f => f.Clusters), maxArea = values.Max(f => f.MaxArea),
			longest = values.Max(f => f.Longest), mean = values.Average(f => f.Mean), sdv = values.Max(f => f.Sdv),
			rg = values.Average(f => f.Rg), bg = values.Average(f => f.Bg), grgb = values.Average(f => f.GrGb),
			saturation = values.Max(f => f.Saturation),
		}, tx);
	}
}
