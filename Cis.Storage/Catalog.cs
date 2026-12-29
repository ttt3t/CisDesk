using Cis.Core;
using Dapper;
using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Text.Json;

namespace Cis.Storage;

/// <summary>
/// A local catalog with one writer and independent WAL readers.
/// </summary>
public sealed partial class Catalog : IDisposable
{
	readonly string connectionString;
	readonly FileStream projectLock;
	readonly Lock writer = new();
	readonly SqliteConnection writeConnection;

	public Catalog(string folder)
	{
		this.Folder = Path.GetFullPath(folder);
		Directory.CreateDirectory(this.Folder);
		this.projectLock = new(Path.Combine(this.Folder, ".cis.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
		this.connectionString = new SqliteConnectionStringBuilder
		{
			DataSource = Path.Combine(this.Folder, "catalog.sqlite"),
			Pooling = false, ForeignKeys = true, DefaultTimeout = 15,
		}.ToString();
		this.writeConnection = this.Open();
		var db = this.writeConnection;
		var version = db.ExecuteScalar<int>("PRAGMA user_version");
		if (version > 4)
			throw new InvalidDataException("项目版本较新，请使用相应版本的分析工具");
		if (version is 1 or 2 or 3)
			this.Backup();
		db.Execute("PRAGMA journal_mode=WAL;");
		using var migration = db.BeginTransaction();
		db.Execute("""
			CREATE TABLE IF NOT EXISTS SourceRoot(Id INTEGER PRIMARY KEY, Path TEXT NOT NULL UNIQUE COLLATE NOCASE, Recursive INTEGER NOT NULL);
			CREATE TABLE IF NOT EXISTS Asset(
				Id INTEGER PRIMARY KEY, RootId INTEGER NOT NULL REFERENCES SourceRoot, RelativePath TEXT NOT NULL COLLATE NOCASE,
				Type TEXT NOT NULL, Revision INTEGER, Issue TEXT NOT NULL DEFAULT '', Seen INTEGER, Meta TEXT NOT NULL DEFAULT '{}',
				Template TEXT, Scene TEXT, UNIQUE(RootId,RelativePath));
			CREATE TABLE IF NOT EXISTS SourceRevision(
				Id INTEGER PRIMARY KEY, AssetId INTEGER NOT NULL REFERENCES Asset, Bytes INTEGER NOT NULL, Stamp INTEGER NOT NULL, Hash TEXT);
			CREATE INDEX IF NOT EXISTS ContentIdentity ON SourceRevision(Hash);
			CREATE TABLE IF NOT EXISTS RecipeSnapshot(Id TEXT PRIMARY KEY, Json TEXT NOT NULL, MeasureKey TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS Run(Id INTEGER PRIMARY KEY, Parent INTEGER NOT NULL, Created TEXT NOT NULL,
				Title TEXT NOT NULL, Json TEXT NOT NULL, State TEXT NOT NULL, Total INTEGER NOT NULL);
			CREATE TABLE IF NOT EXISTS RunItem(
				RunId INTEGER NOT NULL REFERENCES Run, AssetId INTEGER NOT NULL REFERENCES Asset, Revision INTEGER NOT NULL,
				PlanId TEXT NOT NULL REFERENCES RecipeSnapshot, Expected INTEGER NOT NULL, Meta TEXT NOT NULL,
				Status TEXT NOT NULL DEFAULT '排队', Reason TEXT NOT NULL DEFAULT '', Frames INTEGER, Width INTEGER, Height INTEGER, Bits INTEGER,
				Candidates INTEGER, Removed INTEGER, Bad INTEGER, Bright INTEGER, Dark INTEGER, Isolated INTEGER, Rows INTEGER,
				Columns INTEGER, Lines INTEGER, Clusters INTEGER, MaxArea INTEGER, Longest INTEGER, Mean REAL, Sdv REAL,
				Rg REAL, Bg REAL, GrGb REAL, Saturation REAL, PRIMARY KEY(RunId, AssetId));
			CREATE INDEX IF NOT EXISTS ByResult ON RunItem(RunId,Status,Lines DESC,Bad DESC,AssetId);
			CREATE INDEX IF NOT EXISTS ByBad ON RunItem(RunId,Bad DESC,AssetId);
			CREATE TABLE IF NOT EXISTS FrameMeasurement(
				Key TEXT PRIMARY KEY, Metrics TEXT NOT NULL, Regions TEXT NOT NULL, Details BLOB NOT NULL);
			CREATE TABLE IF NOT EXISTS FrameResult(
				RunId INTEGER NOT NULL, AssetId INTEGER NOT NULL, FrameIndex INTEGER NOT NULL, MeasurementKey TEXT NOT NULL REFERENCES FrameMeasurement,
				Status TEXT NOT NULL, Reason TEXT NOT NULL, PRIMARY KEY(RunId,AssetId,FrameIndex),
				FOREIGN KEY(RunId,AssetId) REFERENCES RunItem);
			CREATE TABLE IF NOT EXISTS Review(Id INTEGER PRIMARY KEY, AssetId INTEGER NOT NULL, Revision INTEGER NOT NULL, RunId INTEGER NOT NULL,
				FrameIndex INTEGER NOT NULL, X INTEGER NOT NULL, Y INTEGER NOT NULL, Label TEXT NOT NULL, Note TEXT NOT NULL,
				Reviewer TEXT NOT NULL, Created TEXT NOT NULL);
			CREATE INDEX IF NOT EXISTS ByReview ON Review(AssetId,Revision,Id DESC);
			CREATE TABLE IF NOT EXISTS SavedView(Name TEXT PRIMARY KEY, Json TEXT NOT NULL);
			UPDATE Run SET State='中断' WHERE State='运行中';
			UPDATE RunItem SET Status='中断' WHERE Status IN ('排队','运行中');
			CREATE TABLE IF NOT EXISTS Browse(
				RunId INTEGER,Id INTEGER,Resolution TEXT,SceneGroup TEXT,Extension TEXT,Type TEXT,Width INTEGER,Height INTEGER,
				Bits INTEGER,Frames INTEGER,Status TEXT,RawBad INTEGER,RawRows INTEGER,RawColumns INTEGER,Lines INTEGER,
				Isolated INTEGER,Clusters INTEGER,MaxArea INTEGER,Rg REAL,Bg REAL,GrGb REAL,Mean REAL,Sdv REAL,
				PRIMARY KEY(RunId,Id)) WITHOUT ROWID;
			CREATE INDEX IF NOT EXISTS ByFacet ON Browse(RunId,Resolution,SceneGroup,Extension,Rg);
			CREATE TABLE IF NOT EXISTS Recognition(
				Revision INTEGER PRIMARY KEY, Width INTEGER, Height INTEGER, Bits INTEGER, Frames INTEGER,
				DetectedFormat TEXT, LayoutSource TEXT, SceneSource TEXT, Suggestion TEXT, AutoPlan TEXT, RuleName TEXT);
			CREATE TABLE IF NOT EXISTS Preferences(Name TEXT PRIMARY KEY, Json TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS UndoAssignment(Revision INTEGER PRIMARY KEY, Template TEXT, Scene TEXT, Metadata TEXT, Recognition TEXT);
			CREATE TABLE IF NOT EXISTS ImportRule(Id INTEGER PRIMARY KEY, Token TEXT UNIQUE, Json TEXT, Enabled INTEGER NOT NULL);
			CREATE INDEX IF NOT EXISTS BySize ON RunItem(RunId,Width,Height);
			CREATE INDEX IF NOT EXISTS ByRg ON RunItem(RunId,Rg);
			CREATE TABLE IF NOT EXISTS ScanReading(Revision INTEGER PRIMARY KEY REFERENCES SourceRevision,
				Signature TEXT NOT NULL,PreviewLayout TEXT,ScanMean REAL,ScanSaturation REAL,CutDn REAL,
				Prediction TEXT,Confidence TEXT NOT NULL,Evidence TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS TestPlan(Id INTEGER PRIMARY KEY,Created TEXT NOT NULL,Json TEXT NOT NULL);
			CREATE TABLE IF NOT EXISTS ColorResult(RunId INTEGER,AssetId INTEGER,Data TEXT NOT NULL,PRIMARY KEY(RunId,AssetId));
			PRAGMA user_version=4;
			""", transaction: migration);
		if (version == 1)
		{
			db.Execute("""
				INSERT OR IGNORE INTO Recognition(Revision,Width,Height,Bits,Frames,DetectedFormat,LayoutSource,SceneSource)
				SELECT Revision,json_extract(Template,'$.width'),json_extract(Template,'$.height'),
					CASE json_extract(Template,'$.format') WHEN 'MIPI_RAW10' THEN 10 WHEN 'MIPI_RAW12' THEN 12
					WHEN 'RAW8' THEN 8 ELSE json_extract(Template,'$.effectiveBits') END,
					json_extract(Template,'$.frameCount'),json_extract(Template,'$.format'),
					iif(Template IS NULL,NULL,'手工锁定'),iif(Scene IS NULL,NULL,'手工锁定')
				FROM Asset WHERE Revision IS NOT NULL;
				""", transaction: migration);
			foreach (var run in db.Query<long>("SELECT Id FROM Run WHERE State='已完成'", transaction: migration))
				IndexRun(db, migration, run);
		}
		if (version < 4 && db.ExecuteScalar<int>("SELECT count(*) FROM TestPlan", transaction: migration) == 0
			&& db.QueryFirstOrDefault<string>("SELECT Json FROM Run ORDER BY Id DESC LIMIT 1", transaction: migration) is { } legacy)
		{
			var source = Recipe.Parse(legacy);
			var plan = source.Upgrade() with { RecipeId = "迁移方案 · " + source.RecipeId, Revision = 1, Input = null };
			db.Execute("INSERT INTO TestPlan VALUES(1,@created,@json)", new { created = DateTimeOffset.Now.ToString("O"), json = plan.Serialize() }, migration);
			if (source.Input is not null)
				db.Execute("INSERT OR IGNORE INTO Preferences VALUES('default-layout',@json)", new { json = JsonSerializer.Serialize(source.Input, Recipe.Json) }, migration);
		}
		// Only create a new display projection. Never rewrite a historical measurement or verdict.
		if (version is >= 1 and <= 3)
		{
			var legacyColors = db.Query<(long RunId,long AssetId)>("""
				SELECT i.RunId,i.AssetId FROM RunItem i JOIN RecipeSnapshot p ON p.Id=i.PlanId
				JOIN Asset a ON a.Id=i.AssetId WHERE a.Type='RAW' AND i.Frames>0 AND json_extract(p.Json,'$.scene')='flat'
				AND NOT EXISTS (SELECT 1 FROM ColorResult c WHERE c.RunId=i.RunId AND c.AssetId=i.AssetId)
				""",transaction:migration);
			foreach (var (runId,assetId) in legacyColors)
			{
				var frames = db.Query<(int Id,string Regions,double? Rg)>("""
					SELECT f.FrameIndex,m.Regions,CAST(json_extract(m.Metrics,'$.rg') AS REAL) FROM FrameResult f
					JOIN FrameMeasurement m ON m.Key=f.MeasurementKey WHERE f.RunId=@runId AND f.AssetId=@assetId
					""",new {runId,assetId},migration).Select(frame =>
				{
					var regions = RegionStats.Normalize(JsonSerializer.Deserialize<RegionStats[]>(frame.Regions,Recipe.Json)!);
					var metrics = new Measurement { Raw=true,Width=0,Height=0,Bits=0,Rg=frame.Rg,Corners=Corner.From(regions) };
					return new MeasuredFrame("",frame.Id,metrics,new("",""));
				});
				var summary = ColorSummary.From(frames,new());
				db.Execute("INSERT INTO ColorResult VALUES(@runId,@assetId,@data)",
					new {runId,assetId,data=JsonSerializer.Serialize(summary,Recipe.Json)},migration);
			}
		}
		migration.Commit();
	}

	public string Folder { get; }

	public int EstimateReuse(IReadOnlyList<ResultRow> items, Recipe recipe)
	{
		// Only count matching first-frame identities. The actual run verifies each file's hash.
		using var db = this.Open();
		var plans = new Dictionary<(bool Raw, string? Template, string? Scene,long Length), string>();
		var cached = db.Query<string>("SELECT Key FROM FrameMeasurement WHERE Key LIKE '%/0'").ToHashSet();
		var hits = 0;
		foreach (var row in items)
		{
			if (row.Hash is null || row.Issue.Length > 0)
				continue;
			var identity = (row.Raw, row.Template, row.Scene, row.Raw && row.Template is null ? row.Bytes : 0L);
			if (!plans.TryGetValue(identity, out var key))
			{
				key = row.Resolve(recipe).MeasurementKey(row.Raw);
				plans.Add(identity, key);
			}
			if (cached.Contains($"{row.Hash}/{key}/0"))
				++hits;
		}
		return hits;
	}

	public int WorkerLimit(long runId)
	{
		using var db = this.Open();
		var pixels = db.ExecuteScalar<long>("""
			SELECT coalesce(max(CASE WHEN a.Type='RAW' THEN
				json_extract(p.Json,'$.input.width') * json_extract(p.Json,'$.input.height')
				ELSE 40000000 END),0)
			FROM RunItem i JOIN Asset a ON i.AssetId=a.Id JOIN RecipeSnapshot p ON p.Id=i.PlanId WHERE i.RunId=@runId
			""", new { runId });
		var available = Math.Min(4L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2);
		var perWorker = 32 * pixels + (128L << 20);
		return (int)Math.Clamp(available / perWorker, 1, Math.Min(Environment.ProcessorCount, 8));
	}

	public void Backup()
	{
		var path = Directory.CreateDirectory(Path.Combine(this.Folder, "backups")).FullName;
		using var db = this.Open();
		using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
		{
			DataSource = Path.Combine(path, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.sqlite"), Pooling = false,
		}.ToString());
		copy.Open();
		db.BackupDatabase(copy);
	}

	public void Dispose()
	{
		this.writeConnection.Dispose();
		this.projectLock.Dispose();
	}

	public IReadOnlyList<MeasuredFrame> Frames(long runId, long assetId)
	{
		using var db = this.Open();
		return db.Query<(string Key, int Index, string Data, string Status, string Reason)>("""
			SELECT f.MeasurementKey, f.FrameIndex, m.Metrics, f.Status, f.Reason FROM FrameResult f
			JOIN FrameMeasurement m ON m.Key=f.MeasurementKey
			WHERE f.RunId=@runId AND f.AssetId=@assetId ORDER BY f.FrameIndex
			""", new { runId, assetId }).Select(f => new MeasuredFrame(f.Key, f.Index,
				JsonSerializer.Deserialize<Measurement>(f.Data, Recipe.Json)!, new(f.Status, f.Reason))).ToArray();
	}

	public AnalysisResult Load(string key)
	{
		using var db = this.Open();
		var row = db.QuerySingle<(string Metrics, string Regions, byte[] Block)>(
			"SELECT Metrics,Regions,Details FROM FrameMeasurement WHERE Key=@key", new { key });
		using var input = new MemoryStream(row.Block);
		using var gz = new GZipStream(input, CompressionMode.Decompress);
		var metrics = JsonSerializer.Deserialize<Measurement>(row.Metrics, Recipe.Json)!;
		var regions = JsonSerializer.Deserialize<RegionStats[]>(row.Regions, Recipe.Json)!;
		if (metrics.Raw && metrics.ItemKeys.Count == 0)
		{
			regions = RegionStats.Normalize(regions);
			metrics = metrics with { Corners = Corner.From(regions) };
		}
		return new(metrics, regions,
			JsonSerializer.Deserialize<Defect[]>(gz, Recipe.Json)!);
	}

	public Measurement? Lookup(string key)
	{
		using var db = this.Open();
		var json = db.QuerySingleOrDefault<string>("SELECT Metrics FROM FrameMeasurement WHERE Key=@key", new { key });
		return json is null ? null : JsonSerializer.Deserialize<Measurement>(json, Recipe.Json);
	}

	public (string? Key, string? Json) ParentFrame(long runId, long assetId, int index)
	{
		using var db = this.Open();
		return db.QuerySingleOrDefault<(string?, string?)>("""
			SELECT f.MeasurementKey,p.Json FROM Run r
			JOIN RunItem i ON i.RunId=r.Id AND i.AssetId=@assetId
			JOIN RunItem a ON a.RunId=r.Parent AND a.AssetId=i.AssetId AND a.Revision=i.Revision
			JOIN RecipeSnapshot p ON p.Id=a.PlanId
			JOIN FrameResult f ON f.RunId=a.RunId AND f.AssetId=a.AssetId AND f.FrameIndex=@index
			WHERE r.Id=@runId
			""", new { runId, assetId, index });
	}

	SqliteConnection Open()
	{
		var db = new SqliteConnection(this.connectionString);
		db.Open();
		db.CreateFunction<string, string>("suffix", path => Path.GetExtension(path).ToLowerInvariant() is { Length: > 0 } ext ? ext : "无后缀", isDeterministic: true);
		db.CreateFunction<string, string>("leaf", path => Path.GetFileName(path), isDeterministic: true);
		return db;
	}

	public IReadOnlyList<Review> Reviews(long assetId)
	{
		using var db = this.Open();
		return db.Query<(long Asset, long Revision, long Run, int Frame, int X, int Y, string Label, string Note, string Reviewer, string Created)>(
			"SELECT AssetId,Revision,RunId,FrameIndex,X,Y,Label,Note,Reviewer,Created FROM Review WHERE AssetId=@assetId ORDER BY Id DESC",
			new { assetId }).Select(r => new Review(r.Asset, r.Revision, r.Run, r.Frame, r.X, r.Y, r.Label, r.Note, r.Reviewer, r.Created)).ToArray();
	}

	public IReadOnlyList<BatchRun> Runs()
	{
		using var db = this.Open();
		return db.Query<BatchRun>("""
			SELECT *, (SELECT count(*) FROM RunItem i WHERE i.RunId=Run.Id AND i.Status NOT IN ('排队','运行中','中断','已取消')) Finished
			FROM Run ORDER BY Id DESC
			""").ToArray();
	}

	public void SaveReview(Review review) => this.Write((db, tx) => db.Execute("""
		INSERT INTO Review(AssetId,Revision,RunId,FrameIndex,X,Y,Label,Note,Reviewer,Created)
		VALUES(@AssetId,@Revision,@RunId,@FrameIndex,@X,@Y,@Label,@Note,@Reviewer,@Created)
		""", review, tx));

	public void SaveView(string name, Filter filter) => this.Write((db, tx) =>
		db.Execute("INSERT OR REPLACE INTO SavedView VALUES(@name,@json)", new { name, json = JsonSerializer.Serialize(filter) }, tx));

	public IReadOnlyDictionary<string, Filter> Views()
	{
		using var db = this.Open();
		return db.Query<(string Name, string Data)>("SELECT Name,Json FROM SavedView ORDER BY Name")
			.ToDictionary(p => p.Name, p => JsonSerializer.Deserialize<Filter>(p.Data)!);
	}

	void Write(Action<SqliteConnection, SqliteTransaction> write)
	{
		lock (this.writer)
		{
			using var tx = this.writeConnection.BeginTransaction();
			write(this.writeConnection, tx);
			tx.Commit();
		}
	}
}
