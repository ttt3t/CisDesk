using Cis.Batch;
using Cis.Core;
using Cis.Storage;
using Dapper;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

namespace Cis.Bench;

static class Program
{
	static async Task Main(string[] args)
	{
		if (args.Length < 3)
			throw new ArgumentException("Usage: Cis.Bench [source|query|rejudge|resume|verify|recognize] project_folder source_folder [recipe.json] [workers]");
		var folder = Path.GetFullPath(args[1]);
		var timer = Stopwatch.StartNew();
		var ct = CancellationToken.None;
		if (args[0] == "query")
		{
			// populate an isolated synthetic query fixture, never use an existing catalog
			if (Directory.Exists(folder))
				throw new InvalidOperationException("A new test directory is required.");
			using var test = new Catalog(folder);
			using var connection = new SqliteConnection($"Data Source={Path.Combine(folder, "catalog.sqlite")};Pooling=False");
			connection.Open();
			connection.Execute("""
				BEGIN;
				INSERT INTO SourceRoot VALUES(1,'synthetic-query',1);
				INSERT INTO RecipeSnapshot VALUES('1','{"scene":"flat"}','metrics');
				INSERT INTO Run VALUES(1,0,'fixture','synthetic-query','{}','已完成',100000);
				WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM ids WHERE i<100000)
				INSERT INTO Asset(Id,RootId,RelativePath,Type,Revision) SELECT i,1,printf('%06d.raw',i),'RAW',i FROM ids;
				INSERT INTO SourceRevision SELECT id,id,6298560,0,NULL FROM Asset;
				INSERT INTO RunItem(RunId,AssetId,Revision,PlanId,Expected,Meta,Status,Bad,Lines,MaxArea,Width,Height,Rg)
				SELECT 1,Id,Id,'1',1,'{}',iif(Id%17=0,'FAIL','PASS'),Id%19,iif(Id%17=0,1,0),Id%5,3272,2456,(700+Id%200)/1000.0 FROM Asset;
				COMMIT;
				""");
			test.End(1, "已完成");
			timer.Restart();
			var page = test.Query(1, new());
			Console.WriteLine($"100k first 200: {timer.Elapsed.TotalMilliseconds:F1} ms ({page.Count} rows)");
			var values = new List<double>();
			for (var i = 0; i < 20; ++i)
			{
				timer.Restart();
				var result = test.Query(1, new(Group: "FAIL", Sort: "Lines", Descending: true, Then: "Bad"));
				values.Add(timer.Elapsed.TotalMilliseconds);
				if (result.Rows.Count != 200 || result.Rows.Any(r => r.Status != "FAIL"))
					throw new InvalidOperationException("Query mismatch.");
			}
			Console.WriteLine($"100k FAIL + sort P95 {values.Order().ElementAt(18):F1} ms");
			var f = new Filter(Choices: new() { ["SceneGroup"] = [ "Light" ], ["Extension"] = [ ".raw" ], ["Resolution"] = [ "3272×2456" ] },
				Columns: new() { ["Rg"] = "!0.75..0.83" }, Low: .75, High: .83, Order: [ "-RawBad" ]);
			values.Clear();
			for (var i = 0; i < 6; ++i)
			{
				timer.Restart();
				var facets = new Distribution();
				var result = test.Query(1, f, facets: facets);
				if (result.Count != 59500 || facets.Within != 40500 || result.Rows.Count != 200)
					throw new InvalidOperationException($"Incorrect counts {result.Count} {facets.Within}");
				values.Add(timer.Elapsed.TotalMilliseconds);
			}
			Console.WriteLine($"100k filters + all facets worst of 6 {values.Max():F1} ms");
			return;
		}

		using var db = new Catalog(folder);
		using var engine = new BatchEngine(db);
		var library = new Library(db);
		if (args[0] == "recognize")
		{
			var n = library.Import([ args[2] ], null, ct);
			var rows = db.Query(0, new(), 0, -1, false).Rows;
			Console.WriteLine($"Scanned {n} files in {timer.Elapsed.TotalSeconds:F3}s");
			foreach (var g in rows.GroupBy(r => (r.Size, r.Bits, r.SceneGroup, r.Confidence)))
				Console.WriteLine($"{g.Key}: {g.Count()} mean {g.Min(r => r.ScanMean)}..{g.Max(r => r.ScanMean)}, split {g.First().CutDn}");
			if (args.Contains("--export") && n > 0)
				Console.WriteLine(Exporter.Export(db, 0, new(), rows, false, true, ct));
			return;
		}
		if (args[0] == "verify")
		{
			var last = db.Runs().First();
			var rows = db.Query(last.Id, new(), 0, -1).Rows;
			var facets = new Distribution();
			library.Rescan(null,ct);
			var assets = db.Query(0, new(), 0, -1, true, facets).Rows;
			var checkedCount = 0;
			foreach (var item in rows)
			{
				if (item.Frames is null || item.Issue.Length != 0)
					continue;
				var frame = BatchEngine.Preview(item, Recipe.Parse(item.Plan!), 0, ct);
				if (frame.Width != item.Width || frame.Height != item.Height)
					throw new InvalidDataException("Frame mismatch");
				++checkedCount;
			}
			Console.WriteLine($"Reopened {rows.Count}, verified {checkedCount}, indexed {assets.Count}, with source SBin {assets.Count(a => a.SBin.HasValue)}, current runs {db.Runs().Count}");
			return;
		}
		if (args[0] == "resume")
		{
			var interrupted = db.Runs().First(r => r.State is "已取消" or "中断");
			Console.WriteLine($"Prior {interrupted.State} {interrupted.Finished}/{interrupted.Total}");
			await engine.RunAsync(interrupted.Id, 4, null, ct);
			Console.WriteLine($"After restart: {db.Runs().First().Display}   source opens {engine.Opened}");
			return;
		}
		if (args[0] == "rejudge")
		{
			var prior = db.Runs()[0];
			var plan = Recipe.Parse(prior.Json);
			var rows = db.Query(prior.Id, new(), 0, -1).Rows;
			timer.Restart();
			var id = engine.Rejudge(prior.Id, plan with { Limits = plan.Limits with { ClusterCountMax = 1 } }, rows, ct);
			Console.WriteLine($"rejudge {rows.Count} in {timer.Elapsed.TotalSeconds:F3}s run {id} source opens {engine.Opened}");
			return;
		}
		var recipe = Recipe.Parse(File.ReadAllText(args[3]));
		var workers = args.Length >= 5 ? int.Parse(args[4]) : 2;
		var count = library.Import([ args[2] ], null, ct);
		Console.WriteLine($"index {count} in {timer.Elapsed.TotalSeconds:F3}s");
		var files = db.Query(0, new(), 0, -1).Rows;
		timer.Restart();
		var run = db.Begin(recipe, files, db.Runs().FirstOrDefault()?.Id ?? 0);
		await engine.RunAsync(run, workers, p =>
		{
			if (p.Finished % Math.Max(1, count / 10) == 0)
				Console.WriteLine($"done {p.Finished}/{p.Total} after {timer.Elapsed.TotalSeconds:F2}s");
		}, ct);
		var elapsed = timer.Elapsed.TotalSeconds;
		Console.WriteLine($"Run {run} {count} files {workers} workers {elapsed:F3}s {count / elapsed:F2}/s opens {engine.Opened} reused {engine.Reused} peak {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576d:F1} MiB");
		foreach (var group in db.Rates(run))
			Console.WriteLine(group);
		Console.WriteLine($"Exceptions {db.Query(run, new(Group: "待处理")).Count}");
		if (count <= 100)
			Console.WriteLine(Exporter.Export(db, run, new(), db.Query(run, new()).Rows, false, false, ct));
	}
}
