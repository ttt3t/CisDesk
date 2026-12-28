using Cis.Batch;
using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using NUnit.Framework;
using System.Text.Json;

namespace Cis.Tests;

[TestFixture]
public class Boundaries
{
	[TestCase("RGGB", 0)]
	[TestCase("GRBG", 1)]
	[TestCase("GBRG", 2)]
	[TestCase("BGGR", 3)]
	public void PhaseAndNegativeBlack(string cfa, int xor)
	{
		var layout = Vectors.A.Input! with { Width = 6, Height = 6, Format = "RAW8", WhiteLevelDn = 255, CfaAtFileOrigin = cfa,
			ActiveRectXYWH = [ 1, 1, 4, 4 ], BlackLevelDn = [ 10, 40, 35, 50 ], RowStrideBytes = 6 };
		var settings = new Recipe { Input = layout, Grid = 0 };
		var frame = new Frame(6, 6, 8, Enumerable.Repeat((ushort)30, 36).ToArray(), layout);
		Assert.That(frame.Phase(1, 1), Is.EqualTo(3 ^ xor));
		var metrics = Analyzer.Analyze(frame, settings, CancellationToken.None).Metrics;
		Assert.That(metrics.Channels.Take(4).Select(x => x.Mean), Is.EqualTo(new[] { 20, -10, -5, -20 }));
		Assert.That(metrics.Rg, Is.Null);
		Assert.That(metrics.Judge(new Limits { RgMin = .01 }).Status, Is.EqualTo("无效"));
		var clipped = Analyzer.Analyze(frame, settings with { ClipBlack = true }, CancellationToken.None).Metrics;
		Assert.That(clipped.Channels[1].Mean, Is.Zero);
		Assert.That(clipped.Saturation, Is.Zero);
		Assert.That(clipped.Bad, Is.Null);
	}

	[Test]
	public void HalfDnAndConnectivity()
	{
		var input = Vectors.A.Input! with { Width = 12, Height = 12, RowStrideBytes = 12, Format = "RAW8",
			ActiveRectXYWH = null, WhiteLevelDn = 255, BlackLevelDn = [ 0, 0, 0, 0 ] };
		var recipe = new Recipe { Input = input, Scene = "flat", Detection = new Detection
		{
			Line = new LineRules { Enabled = false }, NeighborRadiusInPhasePlane = 1, MinNeighbors = 3,
			BrightDn = 39.5, DarkDn = 40,
		} };
		var data = Enumerable.Repeat((byte)100, 144).ToArray();
		foreach (var i in new[] { 26, 28, 30, 50 })
			data[i] = 101;
		data[52] = 140;
		data[65] = 60;
		using var stream = new MemoryStream(data);
		var frame = FrameDecoder.Decode(stream, "test.raw", input, 0, CancellationToken.None);
		var first = Analyzer.Analyze(frame, recipe, CancellationToken.None);
		Assert.That(first.Details.Single(d => d.Kind == "point" && d.X == 4).Delta, Is.EqualTo(39.5));
		Assert.That(first.Metrics.MaxArea, Is.EqualTo(2));
		var four = recipe with { Detection = recipe.Detection with { Cluster = new ClusterRules(4) } };
		var next = Analyzer.Analyze(frame, four, CancellationToken.None);
		Assert.That(next.Metrics.Isolated, Is.EqualTo(2));
		var higher = recipe with { Detection = recipe.Detection with { BrightDn = 40 } };
		Assert.That(Analyzer.Analyze(frame, higher, CancellationToken.None).Metrics.Bad, Is.EqualTo(1));
	}

	[Test]
	public void MaskSplitsRun()
	{
		using var source = File.OpenRead(Path.Combine(Vectors.Samples, "A4.raw"));
		var data = FrameDecoder.Decode(source, "A4.raw", Vectors.A.Input, 0, CancellationToken.None);
		var settings = Vectors.A with { Masks = [ [ 32, 28, 1, 1 ] ] };
		var measured = Analyzer.Analyze(data, settings, CancellationToken.None);
		Assert.That(measured.Metrics.Masked, Is.EqualTo(1));
		Assert.That(measured.Metrics.Lines, Is.Zero);
		Assert.That(measured.Metrics.Clusters, Is.EqualTo(2));
		Assert.That(measured.Metrics.MaxArea, Is.EqualTo(20));
	}

	[TestCase(1)]
	[TestCase(2)]
	[TestCase(3)]
	[TestCase(4)]
	public void CacheMatchesFresh(int file)
	{
		using var source = File.OpenRead(Path.Combine(Vectors.Samples, $"A{file}.raw"));
		var frame = FrameDecoder.Decode(source, "input.raw", Vectors.A.Input, 0, CancellationToken.None);
		var old = Analyzer.Analyze(frame, Vectors.A, CancellationToken.None);
		var changed = Vectors.A with { Detection = Vectors.A.Detection with { Line = new LineRules { MinCoverage = .7m } } };
		foreach (var plan in new[] { changed, Vectors.B })
		{
			var fresh = Analyzer.Analyze(frame, plan, CancellationToken.None);
			var cached = Analyzer.Reclassify(old, Vectors.A, plan, CancellationToken.None);
			Assert.That(JsonSerializer.Serialize(cached), Is.EqualTo(JsonSerializer.Serialize(fresh)));
		}
		Assert.That(Analyzer.Reclassify(Analyzer.Analyze(frame, Vectors.B, CancellationToken.None), Vectors.B, Vectors.A, CancellationToken.None), Is.Null);
	}

	[Test]
	public async Task ChangedRevisionIsNeverReused()
	{
		var root = Directory.CreateTempSubdirectory("cis-changed-").FullName;
		var file = Path.Combine(root, "单图.raw");
		File.Copy(Path.Combine(Vectors.Samples, "A1.raw"), file);
		using (var db = new Catalog(Path.Combine(root, "catalog")))
		{
			var lib = new Library(db);
			lib.Import([ root ], null, CancellationToken.None);
			using var engine = new BatchEngine(db);
			var original = db.Begin(Vectors.A, db.Query(0, new()).Rows, 0);
			await engine.RunAsync(original, 1, null, CancellationToken.None);
			var item = db.Query(original, new()).Rows.Single();
			Assert.That(item.Bad, Is.EqualTo(6));
			File.Copy(Path.Combine(Vectors.Samples, "A0.raw"), file, true);
			File.SetLastWriteTimeUtc(file, new DateTime(item.Stamp, DateTimeKind.Utc));
			Assert.Throws<InvalidDataException>(() => BatchEngine.Preview(item, Vectors.A, 0, CancellationToken.None));
			var changed = db.Begin(Vectors.A, db.Query(0, new()).Rows, original);
			await engine.RunAsync(changed, 1, null, CancellationToken.None);
			Assert.That(db.Query(changed, new()).Rows.Single().Status, Is.EqualTo("源已变化"));
			lib.Rescan(null, CancellationToken.None);
			var latest = db.Begin(Vectors.A, db.Query(0, new()).Rows, original);
			await engine.RunAsync(latest, 1, null, CancellationToken.None);
			Assert.That(db.Query(latest, new(Compare: original)).Rows.Single().Compared, Is.EqualTo("不可比"));
			Assert.That(db.Query(original, new()).Rows.Single().Bad, Is.EqualTo(6));
		}
		Directory.Delete(root, true);
	}

	[Test]
	public async Task FolderRecoveryAndMultiFrame()
	{
		var root = Directory.CreateTempSubdirectory("cis-pause-").FullName;
		var sources = Directory.CreateDirectory(Path.Combine(root, "图像")).FullName;
		var project = Path.Combine(root, "catalog");
		var recipe = Vectors.A with { Input = Vectors.A.Input! with { FrameCount = 2 } };
		var a = File.ReadAllBytes(Path.Combine(Vectors.Samples, "A2.raw"));
		var b = File.ReadAllBytes(Path.Combine(Vectors.Samples, "A3.raw"));
		for (var i = 0; i < 8; ++i)
			File.WriteAllBytes(Path.Combine(sources, $"{i}.bin"), [ ..a, ..b ]);
		long run;
		using (var db = new Catalog(project))
		{
			new Library(db).Import([ sources ], null, CancellationToken.None);
			using var cancel = new CancellationTokenSource();
			using var engine = new BatchEngine(db);
			run = db.Begin(recipe, db.Query(0, new()).Rows, 0);
			await Assert.CatchAsync<OperationCanceledException>(async () =>
				await engine.RunAsync(run, 1, p => { if (p.Finished == 3) cancel.Cancel(); }, cancel.Token));
			Assert.That(db.Runs().Single().State, Is.EqualTo("已取消"));
		}
		using (var db = new Catalog(project))
		{
			using var engine = new BatchEngine(db);
			await engine.RunAsync(run, 2, null, CancellationToken.None);
			var rows = db.Query(run, new()).Rows;
			Assert.That(rows.Count, Is.EqualTo(8));
			Assert.That(rows.All(r => r.Bad == 1 && r.Lines == 2 && r.Frames == 2 && r.Duplicate), Is.True);
			Assert.That(rows.All(r => db.Frames(run, r.Id).Count == 2), Is.True);
			Assert.That(db.Query(run, new(Sort: "Bad", Descending: true), 2, 2).Rows.Select(r => r.Id), Is.EqualTo(rows.Skip(2).Take(2).Select(r => r.Id)));
			var lib = new Library(db);
			var moved = Path.Combine(root, "新图像");
			Directory.Move(sources, moved);
			lib.Rescan(null, CancellationToken.None);
			Assert.That(db.Query(run, new()).Rows.First().Issue, Is.EqualTo("源离线"));
			Assert.That(lib.Relocate(db.Roots().Single().Id, moved, CancellationToken.None), Is.EqualTo(8));
			Assert.That(db.Query(run, new()).Rows.First().Issue, Is.Empty);
		}
		Directory.Delete(root, true);
	}

	[Test]
	public void ImageScreeningAndProfiles()
	{
		var values = new ushort[64 * 64 * 4];
		Array.Fill(values, (ushort)128);
		for (var i = 3; i < values.Length; i += 4)
			values[i] = 255;
		for (var i = 0; i < 3; ++i)
			values[(19 * 64 + 8) * 4 + i] = 160;
		var frame = new Frame(64, 64, 8, values);
		var config = new Recipe { Image = new ImageRules { Screen = true, Limits = new Limits { BadCountMax = 0 } } };
		var result = Analyzer.Analyze(frame, config, CancellationToken.None);
		Assert.That(result.Metrics.Bad, Is.EqualTo(1));
		Assert.That(result.Metrics.Raw, Is.False);
		Assert.That(result.Metrics.Rg, Is.Null);
		Assert.That(result.Metrics.Judge(config.Image.Limits).Status, Is.EqualTo("FAIL"));
		var profiles = Profiles.Build(frame, config, result, CancellationToken.None);
		Assert.That(profiles.Rows.Single()[19], Is.EqualTo(128.5));
		Assert.That(profiles.Columns.Single()[8], Is.EqualTo(128.5));
		Assert.That(profiles.Histogram.Single()[128], Is.EqualTo(4095));
	}

	[Test]
	public async Task BadFilesDoNotBlockNeighbors()
	{
		var root = Directory.CreateTempSubdirectory("cis-isolate-").FullName;
		var inputs = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
		var nested = Directory.CreateDirectory(Path.Combine(inputs, "01")).FullName;
		File.Copy(Path.Combine(Vectors.Samples, "A0.raw"), Path.Combine(nested, "same.raw"));
		File.Copy(Path.Combine(Vectors.Samples, "A1.raw"), Path.Combine(inputs, "same.raw"));
		File.Copy(Path.Combine(Vectors.Samples, "wall.jpg"), Path.Combine(inputs, "wall.jpg"));
		File.WriteAllBytes(Path.Combine(inputs, "short.png"), [ 137, 80, 78, 71, 13, 10, 26, 10 ]);
		File.WriteAllText(Path.Combine(inputs, "manifest.csv"), "relative_path,sample_id,wafer,scene\n01/same.raw,001,03,flat\n");
		using (var db = new Catalog(Path.Combine(root, "catalog")))
		{
			var library = new Library(db);
			Assert.That(library.Import([ inputs ], null, CancellationToken.None), Is.EqualTo(4));
			var rootId = db.Roots().Single().Id;
			Assert.That(library.ImportManifest(Path.Combine(inputs, "manifest.csv"), rootId), Is.EqualTo(1));
			var pending = db.Begin(new Recipe(), db.Query(0, new()).Rows, 0);
			using var engine = new BatchEngine(db);
			await engine.RunAsync(pending, 2, null, CancellationToken.None);
			var first = db.Query(pending, new()).Rows;
			Assert.That(first.Count(r => r.Status == "模板待确认"), Is.EqualTo(2));
			Assert.That(first.Single(r => r.Type == "PNG").Status, Is.EqualTo("无效"));
			Assert.That(first.Single(r => r.Type == "JPEG").Status, Is.EqualTo("仅统计"));
			Assert.That(first.Single(r => r.RelativePath == "01/same.raw").SampleId, Is.EqualTo("001"));
			var raw = first.Where(r => r.Raw).Select(r => r.Id).ToArray();
			db.Assign(raw, Vectors.A.Input, "flat");
			var draft = Vectors.A with { Input = null, Scene = "unknown" };
			var run = db.Begin(draft, db.Query(0, new()).Rows, pending);
			await engine.RunAsync(run, 2, null, CancellationToken.None);
			var all = db.Query(run, new()).Rows;
			Assert.That(all.Count(r => r.Raw && r.Bad is not null), Is.EqualTo(2));
			Assert.That(all.Single(r => r.Type == "PNG").Bad, Is.Null);
			Assert.That(db.EstimateReuse(db.Query(0, new()).Rows, draft), Is.EqualTo(3));
			Assert.That(db.Query(run, new(Field: "Bad", Operator: "=", Value: 6)).Rows.Single().Name, Is.EqualTo("same.raw"));
			Assert.That(db.Query(run, new(Group: "RAW", Field: "Bad", Operator: "为空")).Count, Is.Zero);
			Assert.That(db.Query(run, new(Group: "JPEG", Field: "Bad", Operator: "为空")).Count, Is.EqualTo(1));
			db.SaveView("按文件", new(Group: "RAW"));
			Assert.That(db.Views()["按文件"].Group, Is.EqualTo("RAW"));
		}
		Directory.Delete(root, true);
	}

	[Test]
	public void UnusableConfig()
	{
		Assert.Throws<InvalidDataException>(() => (Vectors.A with { Detection = new() { BrightDn = -2 } }).Validate());
		Assert.Throws<InvalidDataException>(() => (Vectors.A.Input! with { Width = 93 }).Validate());
		Assert.Throws<InvalidDataException>(() => (Vectors.A.Input! with { ActiveRectXYWH = [ 0, 0, 99, 1 ] }).Validate());
		Assert.Throws<InvalidDataException>(() => (Vectors.A with { Limits = new() { RgMin = 1, RgMax = .9 } }).Validate());
		Assert.Throws<JsonException>(() => Recipe.Parse("""{"scene":"flat","limits":{"lineMax":1}}"""));
	}
}
