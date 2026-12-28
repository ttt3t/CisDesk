using Cis.Core;
using Cis.Batch;
using Cis.Storage;
using NUnit.Framework;

namespace Cis.Tests;

[TestFixture]
public class Projects
{
	[Test]
	public async Task MixedLibrary()
	{
		var project = Directory.CreateTempSubdirectory("cis-test-").FullName;
		using (var catalog = new Catalog(project))
		{
			var library = new Library(catalog);
			Assert.That(library.Import([ Vectors.Samples ], null, CancellationToken.None), Is.EqualTo(9));
			var assets = catalog.Query(0, new()).Rows;
			Assert.That(assets.Count, Is.EqualTo(9));
			var a = catalog.Begin(Vectors.A, assets, 0);
			using var engine = new BatchEngine(catalog);
			await engine.RunAsync(a, 2, null, CancellationToken.None);
			var raw = catalog.Rates(a).Single(r => r.Type == "RAW");
			Assert.That((raw.Pass, raw.Fail, raw.Expected), Is.EqualTo((1, 4, 6)));
			var rows = catalog.Query(a, new()).Rows;
			Assert.That(rows.Single(r => r.Name == "A5.raw").Bad, Is.Null);
			Assert.That(rows.Count(r => r.Status == "仅统计"), Is.EqualTo(3));
			Assert.That(rows.Single(r => r.Name == "A3.raw").Lines, Is.EqualTo(2));
			var b = catalog.Begin(Vectors.B, catalog.Query(0, new()).Rows, a);
			await engine.RunAsync(b, 1, null, CancellationToken.None);
			Assert.That(engine.Reused, Is.EqualTo(3));
			Assert.That(engine.Reclassified, Is.EqualTo(5));
			var flipped = catalog.Query(b, new(Group: "翻判", Compare: a)).Rows.Single();
			Assert.That(flipped.Name, Is.EqualTo("A2.raw"));
			Assert.That(flipped.DeltaLines, Is.EqualTo(-1));
			var spec = Vectors.A with { Limits = Vectors.A.Limits with { ClusterCountMax = 1 } };
			var c = engine.Rejudge(a, spec, rows, CancellationToken.None);
			Assert.That(engine.Opened, Is.Zero);
			Assert.That(catalog.Query(c, new(Group: "翻判", Compare: a)).Rows.Single().Name, Is.EqualTo("A1.raw"));
			var frame = catalog.Frames(a, flipped.Id).Single();
			var details = catalog.Load(frame.Key).Details;
			Assert.That(details.Count, Is.EqualTo(66));
			Assert.That(details.Count(d => d.Removed), Is.EqualTo(64));
			catalog.SaveReview(new(flipped.Id, flipped.Revision, b, 0, 62, 10, "需复测", "复核交叉线", "测试", "2026"));
			Assert.That(catalog.Query(b, new(Group: "已标注")).Rows.Single().Id, Is.EqualTo(flipped.Id));
			var filter = new Filter(Compare: a);
			var folder = Exporter.Export(catalog, b, filter, catalog.Query(b, filter).Rows, true, true, CancellationToken.None);
			Assert.That(File.ReadAllLines(Path.Combine(folder, "summary.csv")).Length, Is.EqualTo(10));
			Assert.That(File.ReadAllText(Path.Combine(folder, "changes.csv")), Does.Contain("column,62,0,消失"));
			Assert.That(Directory.GetFiles(Path.Combine(folder, "overlays")).Length, Is.EqualTo(8));
			Assert.That(File.ReadAllText(Path.Combine(folder, "reviews.csv")), Does.Contain("需复测"));
			catalog.Backup();
		}
		using (var reopened = new Catalog(project))
		{
			Assert.That(reopened.Runs().Count, Is.EqualTo(3));
			Assert.That(reopened.Query(1, new(Group: "坏线或大簇")).Count, Is.EqualTo(4));
		}
		Directory.Delete(project, true);
	}
}
