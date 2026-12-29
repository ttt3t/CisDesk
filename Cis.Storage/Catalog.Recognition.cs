using Cis.Core;
using Dapper;
using System.Text.Json;

namespace Cis.Storage;

public sealed partial class Catalog
{
	public const string Locked = "手工锁定";

	public (int Total, int Ready, int Pending, int Invalid, int Auto) ScanStatus()
	{
		using var db = this.Open();
		return db.QuerySingle<(int,int,int,int,int)>("""
			SELECT count(*),count(*) FILTER(WHERE Issue='' AND Ready),count(*) FILTER(WHERE Issue='' AND NOT Ready),
				count(*) FILTER(WHERE Issue<>''),count(*) FILTER(WHERE Issue='' AND NOT Ready AND Predicted) FROM
				(SELECT Issue, (e.Prediction IS NOT NULL AND a.Scene IS NULL) Predicted, (Type<>'RAW' OR (Width IS NOT NULL AND coalesce(Scene,'unknown')<>'unknown'
				AND coalesce(json_extract(a.Template,'$.cfaAtFileOrigin'),'UNKNOWN')<>'UNKNOWN')
					OR (a.Template IS NULL AND coalesce(e.PreviewLayout=(SELECT Json FROM Preferences WHERE Name='default-layout'),0)
					AND json_extract(e.PreviewLayout,'$.cfaAtFileOrigin')<>'UNKNOWN' AND coalesce(Scene,'unknown')<>'unknown')) Ready
				FROM Asset a LEFT JOIN Recognition r ON r.Revision=a.Revision LEFT JOIN ScanReading e ON e.Revision=a.Revision)
			""");
	}

	public void SaveReadings(IEnumerable<ScanReading> readings)
	{
		this.Write((db, tx) => db.Execute("""
			INSERT OR REPLACE INTO ScanReading(Revision,Signature,PreviewLayout,ScanMean,ScanSaturation,CutDn,Prediction,Confidence,Evidence)
			VALUES(@Revision,@Signature,@PreviewLayout,@ScanMean,@ScanSaturation,@CutDn,@Prediction,@Confidence,@Evidence)
			""", readings, tx));
	}

	public string? Preference(string key)
	{
		using var db = this.Open();
		return db.QuerySingleOrDefault<string>("SELECT Json FROM Preferences WHERE Name=@key", new { key });
	}

	public void Remember(string key, string json) => this.Write((db, tx) =>
		db.Execute("INSERT OR REPLACE INTO Preferences VALUES(@key,@json)", new { key, json }, tx));

	public HashSet<long> AlreadyMeasured(string json)
	{
		using var db = this.Open();
		return db.Query<long>("""
			SELECT i.Revision FROM RunItem i JOIN RecipeSnapshot p ON i.PlanId=p.Id
			WHERE p.Json=@json AND i.Status IN ('PASS','FAIL','仅统计')
			""", new { json }).ToHashSet();
	}

	// Reconstruct missing file ratios from original per-frame means, without mutating a verdict or reading a source.
	public int RestoreRatios(long runId, HashSet<long> members, CancellationToken ct)
	{
		var count = 0;
		this.Write((db, tx) =>
		{
			var eligible = db.Query<(long Id, int Frames)>("""
				SELECT i.AssetId,i.Frames FROM RunItem i JOIN Browse b ON b.Id=i.AssetId AND b.RunId=i.RunId
				WHERE i.RunId=@runId AND b.SceneGroup='Light' AND i.Rg IS NULL AND i.Status IN ('PASS','FAIL','仅统计')
				""", new { runId }, tx);
			foreach (var (id, frames) in eligible)
			{
				ct.ThrowIfCancellationRequested();
				if (!members.Contains(id))
					continue;
				var ratios = new List<double>();
				foreach (var data in db.Query<string>("""
					SELECT m.Metrics FROM FrameResult f JOIN FrameMeasurement m ON f.MeasurementKey=m.Key
					WHERE f.RunId=@runId AND f.AssetId=@id ORDER BY f.FrameIndex
					""", new { runId, id }, tx))
				{
					var m = JsonSerializer.Deserialize<Measurement>(data, Recipe.Json)!;
					if (m.ItemKeys.Count > 0)
					{
						if (m.Rg is { } measured)
							ratios.Add(measured);
						continue;
					}
					var channels = m.Channels.ToDictionary(c => c.Channel);
					if (!channels.TryGetValue("R", out var r) || !channels.TryGetValue("Gr", out var gr) || !channels.TryGetValue("Gb", out var gb))
						continue;
					if (gr.Mean + gb.Mean > 0)
						ratios.Add(2 * r.Mean / (gr.Mean + gb.Mean));
				}
				if (ratios.Count == 0 || ratios.Count != frames)
					continue;
				db.Execute("""
					UPDATE RunItem SET Rg=@value WHERE AssetId=@id AND RunId=@runId AND Rg IS NULL;
					UPDATE Browse SET Rg=@value WHERE Id=@id AND RunId=@runId;
					""", new { runId, id, value = ratios.Average() }, tx);
				++count;
			}
		});
		return count;
	}

	public ImportRule[] Rules()
	{
		using var db = this.Open();
		return db.Query<string>("SELECT Json FROM ImportRule WHERE Enabled=1 ORDER BY Id")
			.Select(json => JsonSerializer.Deserialize<ImportRule>(json, Recipe.Json)!).ToArray();
	}

	public void SaveRule(ImportRule rule, bool enable = true)
	{
		rule.Plan.Validate();
		if (string.IsNullOrWhiteSpace(rule.Token) || rule.Plan.Input is null || rule.Plan.Input.CfaAtFileOrigin == "UNKNOWN" || rule.Automatic && rule.Plan.Scene == "unknown")
			throw new InvalidDataException("规则需要完整匹配词、解析模板，自动执行还需要明确的场景。");
		this.Write((db, tx) =>
		{
			db.Execute("INSERT OR REPLACE INTO ImportRule(Token,Json,Enabled) VALUES(@Token,@json,@enable)",
				new { rule.Token, json = JsonSerializer.Serialize(rule, Recipe.Json), enable }, tx);
			db.Execute("UPDATE Recognition SET AutoPlan=NULL WHERE RuleName=@Token", new { rule.Token }, tx);
		});
	}

	// The preview and commit use the same priority and count each asset once.
	public static string? SkipReason(ResultRow row, Layout? layout, string? scene, bool single)
	{
		if (!row.Raw)
			return "普通图像不适用";
		if (!single && (scene is null ? row.LayoutSource : row.SceneSource) == Locked)
			return "手工锁定";
		if (row.Issue.Length > 0 && !row.Issue.StartsWith("规则"))
			return row.Issue;
		if (scene == "mean" && (row.Prediction is not ("Dark" or "Light") || row.SceneSource is Locked or "清单" || row.Confidence == "低"))
			return "均值不足、低置信或已有保护";
		if (layout is not null && !layout.Fits(row.Bytes))
			return "长度不符";
		if (scene is null && layout is null && (row.Template is null || row.LayoutSource == "规则"))
			return "无指定解析";
		return null;
	}

	public (int Applied, int Skipped) Confirm(IReadOnlyList<ResultRow> rows, Layout? layout, string? scene, bool? direct = null, Action<int>? progress = null)
	{
		layout?.Validate();
		var single = direct ?? rows.Count == 1;
		var applied = 0;
		var rules = layout is null && scene is null ? this.Rules() : [];
		var sharedTemplate = layout is null ? null : JsonSerializer.Serialize(layout, Recipe.Json);
		this.Write((db, tx) =>
		{
			foreach (var row in rows.DistinctBy(r => r.Id))
			{
				if (SkipReason(row, layout, scene, single) is not null)
					continue;
				if (direct.HasValue)
				{
					var current = db.ExecuteScalar<int>("""
						SELECT count(*) FROM Asset WHERE Id=@Id AND Revision=@Revision AND Template IS @Template AND Scene IS @Scene AND Issue=@Issue
						""", new {row.Id,row.Revision,row.Template,row.Scene,row.Issue},tx);
					var file = new FileInfo(row.PathName);
					if (current != 1 || !file.Exists || file.Length != row.Bytes || file.LastWriteTimeUtc.Ticks != row.Stamp)
						throw new InvalidOperationException($"{row.Name} 已变化，请重新扫描并核对范围。");
				}
				if (applied == 0)
					db.Execute("DELETE FROM UndoAssignment", transaction: tx);
				var selectedScene = scene == "mean" ? row.Prediction switch { "Dark" => "dark", "Light" => "flat", _ => null } : scene;
				var matches = rules.Where(rule => rule.Matches(row.RelativePath) && rule.Plan.Input!.Fits(row.Bytes)).Take(2).ToArray();
				var assigned = matches.Length==1 ? matches[0].Plan.Input : layout;
				var template = matches.Length == 1 ? JsonSerializer.Serialize(assigned,Recipe.Json) : sharedTemplate;
				int? frames = assigned?.ResolveFrames(row.Bytes);
				var source = matches.Length==1 ? "规则" : single ? Locked : "组确认";
				var id = row.Revision;
				var saved = db.Execute("""
					INSERT INTO UndoAssignment SELECT a.Revision,a.Template,a.Scene,a.Meta,
					json_object('w',r.Width,'h',r.Height,'b',r.Bits,'f',r.Frames,'format',r.DetectedFormat,
					'l',r.LayoutSource,'s',r.SceneSource,'plan',r.AutoPlan,'rule',r.RuleName,'issue',a.Issue,'field',@field,'after',@after,'owner',@owner)
					FROM Asset a LEFT JOIN Recognition r ON r.Revision=a.Revision WHERE a.Revision=@id AND a.Id=@IdAsset
					""", new { id, IdAsset = row.Id, field = scene is null ? "layout" : "scene", after = scene is null ? template : selectedScene, owner = scene is null && assigned is null ? null : source }, tx);
				if (saved == 0)
					continue;
				db.Execute("INSERT OR IGNORE INTO Recognition(Revision) VALUES(@id)", new { id }, tx);
				if (scene is null)
				{
					db.Execute("UPDATE Asset SET Template=@template,Issue='' WHERE Revision=@id", new { id, template }, tx);
					db.Execute("""
						UPDATE Recognition SET Width=@w,Height=@h,Bits=@bits,Frames=@frames,DetectedFormat=@format,
							LayoutSource=@source,AutoPlan=NULL,RuleName=@token WHERE Revision=@id
						""", new { id, w = assigned?.Width, h = assigned?.Height, bits = assigned?.Bits, frames, format = assigned?.Format,
							token = matches.Length==1 ? matches[0].Token : null, source = assigned is null ? null : source }, tx);
				}
				else
				{
					db.Execute("UPDATE Asset SET Scene=@selectedScene WHERE Revision=@id", new { id, selectedScene }, tx);
					db.Execute("UPDATE Recognition SET SceneSource=@source,AutoPlan=NULL,RuleName=NULL WHERE Revision=@id", new { id, source }, tx);
				}
				++applied;
				if (applied % 16 == 0)
					progress?.Invoke(applied);
			}
		});
		progress?.Invoke(applied);
		return (applied, rows.Count - applied);
	}

	public void UndoConfirmation() => this.Write((db, tx) => db.Execute("""
		DELETE FROM UndoAssignment AS u WHERE NOT EXISTS (
			SELECT 1 FROM Asset a JOIN Recognition r ON r.Revision=a.Revision WHERE a.Revision=u.Revision AND
			CASE json_extract(u.Recognition,'$.field')
				WHEN 'layout' THEN a.Template IS json_extract(u.Recognition,'$.after') AND r.LayoutSource IS json_extract(u.Recognition,'$.owner')
				WHEN 'scene' THEN a.Scene IS json_extract(u.Recognition,'$.after') AND r.SceneSource IS json_extract(u.Recognition,'$.owner')
				ELSE 0 END);
		UPDATE Asset AS a SET Template=u.Template,Issue=CASE WHEN a.Issue='' THEN json_extract(u.Recognition,'$.issue') ELSE a.Issue END
			FROM UndoAssignment u WHERE u.Revision=a.Revision AND json_extract(u.Recognition,'$.field')='layout';
		UPDATE Asset AS a SET Scene=u.Scene FROM UndoAssignment u WHERE u.Revision=a.Revision AND json_extract(u.Recognition,'$.field')='scene';
		UPDATE Recognition AS r SET Width=json_extract(u.Recognition,'$.w'),Height=json_extract(u.Recognition,'$.h'),
			Bits=json_extract(u.Recognition,'$.b'),Frames=json_extract(u.Recognition,'$.f'),DetectedFormat=json_extract(u.Recognition,'$.format'),
			LayoutSource=json_extract(u.Recognition,'$.l')
			FROM UndoAssignment u WHERE u.Revision=r.Revision AND json_extract(u.Recognition,'$.field')='layout';
		UPDATE Recognition AS r SET SceneSource=json_extract(u.Recognition,'$.s')
			FROM UndoAssignment u WHERE u.Revision=r.Revision AND json_extract(u.Recognition,'$.field')='scene';
		UPDATE Recognition AS r SET AutoPlan=json_extract(u.Recognition,'$.plan'),RuleName=json_extract(u.Recognition,'$.rule')
			FROM UndoAssignment u WHERE u.Revision=r.Revision AND r.AutoPlan IS NULL
			AND r.LayoutSource IS json_extract(u.Recognition,'$.l') AND r.SceneSource IS json_extract(u.Recognition,'$.s');
		DELETE FROM UndoAssignment;
		""", transaction: tx));

	public void ApplyRules(IEnumerable<ResultRow> rows, ImportRule[] rules, CancellationToken ct)
	{
		this.Write((db, tx) =>
		{
			foreach (var row in rows)
			{
				ct.ThrowIfCancellationRequested();
				if (!row.Raw || row.Issue.Length > 0 && !row.Issue.StartsWith("规则"))
					continue;
				var matches = rules.Where(r => r.Matches(row.RelativePath)).ToList();
				var revision = row.Revision;
				if (matches.Count == 0)
				{
					if (row.RuleName is not null)
						db.Execute("UPDATE Recognition SET AutoPlan=NULL,RuleName=NULL WHERE Revision=@revision", new { revision }, tx);
					continue;
				}
				var eligible = matches.Where(r => r.Plan.Input!.Fits(row.Bytes)).ToArray();
				var rule = eligible.FirstOrDefault();
				var layout = rule?.Plan.Input;
				var template = JsonSerializer.Serialize(layout, Recipe.Json);
				var lockedLayout = row.LayoutSource is Locked or "组确认" or "清单";
				var lockedScene = row.SceneSource is Locked or "组确认" or "清单";
				var scene = rule?.Plan.Scene;
				var conflict = eligible.Length != 1 || row.Suggestion == "冲突" || row.ScanMean is null || lockedLayout && row.Template != template ||
					lockedScene && scene != "unknown" && scene != row.Scene ||
					scene == "dark" && (row.Suggestion == "Light" || row.Prediction == "Light") ||
					scene == "flat" && (row.Suggestion == "Dark" || row.Prediction == "Dark");
				if (conflict)
				{
					db.Execute("UPDATE Recognition SET AutoPlan=NULL WHERE Revision=@revision", new { revision }, tx);
					db.Execute("UPDATE Asset SET Issue=@issue WHERE Revision=@revision",
						new { revision, issue = eligible.Length == 0 ? "规则长度不符" : "规则冲突 · 需复核" }, tx);
					continue;
				}
				db.Execute("""
					UPDATE Asset SET Issue='',Template=@template,Scene=CASE WHEN @scene='unknown' THEN Scene ELSE @scene END
					WHERE Revision=@revision AND Id=@Id
					""", new { template, scene, revision, row.Id }, tx);
				db.Execute("""
					UPDATE Recognition SET Width=@Width,Height=@Height,Bits=@Bits,Frames=@frames,DetectedFormat=@Format,
						LayoutSource=CASE WHEN @lockedLayout THEN LayoutSource ELSE '规则' END,
						SceneSource=CASE WHEN @lockedScene OR @scene='unknown' THEN SceneSource ELSE '规则' END,
						AutoPlan=@auto,RuleName=@Token WHERE Revision=@revision
					""", new { revision, layout!.Width, layout.Height, layout.Bits, frames = layout.ResolveFrames(row.Bytes), layout.Format,
						lockedLayout, lockedScene, scene, auto = rule!.Automatic && scene is "flat" or "dark" ? rule.Plan.Serialize() : null, rule.Token }, tx);
			}
		});
	}
}
