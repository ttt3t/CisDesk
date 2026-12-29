using Cis.Batch;
using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using Dapper;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Cis.Tests;

[TestFixture]
public class Upgrade
{
	[Test]
	public void NativeGrayCfaAndDemosaic()
	{
		var template = Vectors.A.Input! with { Width = 8, Height = 8, RowStrideBytes = 10, ActiveRectXYWH = null };
		var source = new Frame(8,8,10,Enumerable.Repeat((ushort)512,64).ToArray(),template);
		var gray = PreviewPixels.Bgra(source,1,-1,1,true,CancellationToken.None);
		Assert.That(gray.All(v => v == 128 || v == 255), Is.True);
		var colors = PreviewPixels.Bgra(source,1,-1,1,true,CancellationToken.None,true);
		Assert.That(colors.Take(8), Is.EqualTo(new byte[] {0,0,128,255,0,128,0,255}));
		foreach (var nearest in new[] { true, false })
		{
			foreach (var rgb in new[] { true, false })
				Assert.That(PreviewPixels.Bgra(source,1,-1,1,true,CancellationToken.None,rgb,true,nearest), Is.EqualTo(gray));
		}
		Assert.That(source.Samples.All(v => v == 512), Is.True);
	}

	[Test]
	public void MigrationPreservesOldData()
	{
		var root = Directory.CreateTempSubdirectory("cis-legacy-").FullName;
		using (var catalog = new Catalog(root))
		{
			var lib = new Library(catalog);
			lib.Import([ Vectors.Samples ],null,CancellationToken.None);
			var row = catalog.Query(0,new()).Rows.First(r=>r.Name=="A0.raw");
			catalog.Assign([row.Id], Vectors.A.Input, "flat");
			catalog.SaveReview(new(row.Id,row.Revision,0,0,10,12,"测试","旧复核","tester","2026"));
		}
		using (var legacy = new SqliteConnection($"Data Source={Path.Combine(root,"catalog.sqlite")};Pooling=False"))
		{
			legacy.Open();
			legacy.Execute("DROP TABLE Recognition; DROP TABLE Browse; PRAGMA user_version=1;");
		}
		using (var db = new Catalog(root))
		{
			var row = db.Query(0,new()).Rows.First(r=>r.Name=="A0.raw");
			Assert.That(row.Size, Is.EqualTo("96×64"));
			Assert.That(db.Reviews(row.Id).Single().Note, Is.EqualTo("旧复核"));
			Assert.That(Directory.GetFiles(Path.Combine(root,"backups"),"*.sqlite").Length, Is.EqualTo(1));
			Assert.That(db.Runs(), Is.Empty);
		}
	}

	[Test]
	public async Task SameSizeSceneChangeAndContentReplacement()
	{
		var root = Directory.CreateTempSubdirectory("cis-mixed-").FullName;
		var sources = Directory.CreateDirectory(Path.Combine(root,"samples")).FullName;
		var path = Path.Combine(sources, "S5_Flat_001.raw");
		var bytes = File.ReadAllBytes(Path.Combine(Vectors.Samples, "A0.raw"));
		File.WriteAllBytes(path,bytes[..200]);
		File.Copy(Path.Combine(Vectors.Samples, "wall.jpg"),Path.Combine(sources,"mismatch.raw"));
		using var db = new Catalog(Path.Combine(root, "project"));
		var lib = new Library(db);
		db.SaveRule(new("S5 Flat",Vectors.A,true));
		lib.Import([sources],null,CancellationToken.None);
		using var engine = new BatchEngine(db);
		Assert.That(await lib.AutoAnalyzeAsync(engine,2,null,CancellationToken.None), Is.Zero);
		Assert.That(db.Query(0,new(Group:"格式冲突")).Count, Is.EqualTo(1));
		File.WriteAllBytes(path,bytes);
		lib.Rescan(null,CancellationToken.None);
		var run = await lib.AutoAnalyzeAsync(engine,1,null,CancellationToken.None);
		Assert.That(run, Is.Positive);
		var saved = db.Query(run,new()).Rows.Single();
		Assert.That(saved.SceneGroup, Is.EqualTo("Light"));
		var row = db.Query(0,new()).Rows.Single(r => r.Id==saved.Id);
		db.Confirm([row],null,"dark");
		Assert.That(db.Query(run,new()).Rows.Single().SceneGroup, Is.EqualTo("Light"));
		Assert.That(db.Query(0,new(Group:"RAW")).Rows.Single(r => r.Id==row.Id).SceneGroup, Is.EqualTo("Dark"));
		lib.Rescan(null,CancellationToken.None);
		Assert.That(db.Query(0,new(Group:"格式冲突")).Count, Is.EqualTo(2));
		File.WriteAllBytes(path,bytes[..300]);
		lib.Rescan(null,CancellationToken.None);
		Assert.That(db.Query(run,new()).Rows.Single().Issue, Is.EqualTo("旧修订"));
		Assert.That(await lib.AutoAnalyzeAsync(engine,2,null,CancellationToken.None), Is.Zero);
	}

	[Test]
	public void ResultPagesAllowMissingIntegralAndFractionalShadingTogether()
	{
		var path = Directory.CreateTempSubdirectory("cis-mixed-shading-").FullName;
		using (var db = new Catalog(path))
		using (var sqlite = new SqliteConnection($"Data Source={Path.Combine(path,"catalog.sqlite")};Pooling=False"))
		{
			sqlite.Open();
			sqlite.Execute("""
				INSERT INTO SourceRoot VALUES(1,'samples',1);
				INSERT INTO RecipeSnapshot VALUES('light','{"scene":"flat"}','light'),('dark','{"scene":"dark"}','dark');
				INSERT INTO Run VALUES(1,0,'test','mixed','{}','已完成',2031);
				WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM ids WHERE i<2031)
				INSERT INTO Asset(Id,RootId,RelativePath,Type,Revision) SELECT i,1,i||'.raw','RAW',i FROM ids;
				INSERT INTO SourceRevision SELECT Id,Id,12800,0,NULL FROM Asset;
				INSERT INTO RunItem(RunId,AssetId,Revision,PlanId,Expected,Meta,Status,Frames,Width,Height)
				SELECT 1,Id,Id,iif(Id%3=1,'dark','light'),0,'{}','仅统计',1,80,80 FROM Asset;
				INSERT INTO ColorResult
				SELECT 1,Id,CASE WHEN Id%3=2
				THEN '{"rgMin":{"value":1},"rgMax":{"value":1},"bgMin":{"value":1},"bgMax":{"value":1}}'
				ELSE '{"rgMin":{"value":0.97},"rgMax":{"value":1.03},"bgMin":{"value":0.94},"bgMax":{"value":1.06}}'
				END FROM Asset WHERE Id%3<>1;
				""");
			db.End(1,"已完成");
			for (var offset = 0; offset < 2031; offset += 200)
			{
				var page = db.Query(1,new(),offset,200);
				Assert.That(page.Count,Is.EqualTo(2031));
				Assert.That(page.Rows.Count,Is.EqualTo(Math.Min(200,2031-offset)));
				foreach (var row in page.Rows.Take(3))
				{
					var fields = new[] {row.CsRgMin,row.CsRgMax,row.CsBgMin,row.CsBgMax};
					double?[] expected = (row.Id % 3) switch
					{
						1 => [null,null,null,null],
						2 => [1,1,1,1],
						_ => [.97,1.03,.94,1.06],
					};
					Assert.That(fields,Is.EqualTo(expected));
				}
			}
			Assert.That(db.Query(1,new(Columns:new() {["CsBgMax"]="=1"})).Count,Is.EqualTo(677));
			Assert.That(db.Query(1,new(Order:["-CsRgMax"]),0,-1).Rows.Last().CsRgMax,Is.Null);
		}
		Directory.Delete(path,true);
	}

	[Test]
	public void FacetCountsAndExport()
	{
		var folder = Directory.CreateTempSubdirectory("cis-list-").FullName;
		using var db = new Catalog(folder);
		using var connection = new SqliteConnection($"Data Source={Path.Combine(folder, "catalog.sqlite")};Pooling=False");
		connection.Open();
		connection.Execute("""
			BEGIN;
			INSERT INTO SourceRoot VALUES(1,'samples',1);
			INSERT INTO RecipeSnapshot VALUES('d','{"scene":"dark"}','dark'),('l','{"scene":"flat"}','flat'),('u','{}','unknown');
			INSERT INTO Run VALUES(1,0,'test','test','{}','已完成',2031);
			WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM ids WHERE i<2031)
			INSERT INTO Asset(Id,RootId,RelativePath,Type,Revision)
				SELECT i,1,printf('%06d',i)||CASE WHEN i BETWEEN 298 AND 464 THEN '.bin' WHEN i%2=1 THEN '.RAW' ELSE '.raw' END,'RAW',i FROM ids;
			INSERT INTO SourceRevision SELECT id,id,0,0,NULL FROM Asset;
			INSERT INTO RunItem(RunId,AssetId,Revision,PlanId,Expected,Meta,Status,Width,Height,Frames,Bad,Rg)
			SELECT 1,Id,Id,CASE WHEN Id<=464 THEN 'd' WHEN Id<=928 THEN 'l' ELSE 'u' END,1,'{}','仅统计',
				iif(Id<=1160,3272,1920),iif(Id<=1160,2456,1080),1,
				iif(Id<=138 OR Id BETWEEN 465 AND 602 OR Id BETWEEN 929 AND 993,1000,0),
				CASE Id WHEN 465 THEN 0.7499 WHEN 466 THEN 0.75 WHEN 467 THEN 0.79 WHEN 468 THEN 0.83 WHEN 469 THEN 0.83004 WHEN 1 THEN 0.5 END FROM Asset;
			COMMIT;
			""");
		db.End(1, "已完成");
		var choices = new Dictionary<string, string[]>();
		var filter = new Filter(Choices: choices);
		Assert.That(db.Query(1, filter).Count, Is.EqualTo(2031));
		choices["Resolution"] = [ "3272×2456" ];
		Assert.That(db.Query(1, filter).Count, Is.EqualTo(1160));
		choices["SceneGroup"] = [ "Dark" ];
		Assert.That(db.Query(1, filter).Count, Is.EqualTo(464));
		choices["Extension"] = [ ".raw" ];
		var second = db.Query(1, filter, 200);
		Assert.That((second.Count, second.Rows.Count), Is.EqualTo((297, 97)));
		var selected = db.Query(1, filter, 0, -1).Rows;
		Assert.That(selected.Select(r => r.Id).Distinct().Count(), Is.EqualTo(297));
		Assert.That(selected[0].Rg, Is.Null);
		var dir = Exporter.Export(db, 1, filter, selected, false, false, CancellationToken.None);
		Assert.That(File.ReadLines(Path.Combine(dir, "summary.csv")).Count(), Is.EqualTo(298));
		var facets = new Distribution();
		filter = filter with { Columns = new() { ["RawBad"] = "≥1000" } };
		Assert.That(db.Query(1, filter, facets: facets).Count, Is.EqualTo(138));
		Assert.That(facets.Groups["SceneGroup"], Is.EquivalentTo(new Dictionary<string,int> { ["Dark"]=138, ["Light"]=138, ["待确认"]=65 }));
		choices["SceneGroup"] = [ "Dark", "Light" ];
		Assert.That(db.Query(1, filter).Count, Is.EqualTo(276));
		var rg = new Filter(Columns: new() { ["Rg"]="!0.75..0.83", ["Id"]="465..470" }, Low:.75, High:.83);
		var result = db.Query(1, rg, facets: facets);
		Assert.That(result.Rows.Select(r => r.Id), Is.EqualTo(new[] { 465, 469 }));
		Assert.That((facets.Below, facets.Within, facets.Above, facets.Missing), Is.EqualTo((1, 3, 1, 1)));
		Assert.Throws<FormatException>(() => ColumnCondition.Parse("1..0"));
	}

	[Test]
	public async Task RecognitionAndLocks()
	{
		var folder = Directory.CreateTempSubdirectory("cis-scan-").FullName;
		var data = Directory.CreateDirectory(Path.Combine(folder,"data")).FullName;
		foreach (var file in new[] { "S5_Dark_xPos_15_yPos_13_hBin4_sBin33.RAW", "S5_Flat.raw", "S5_NotDark.raw", "S5A_Dark.raw", "unknown.bin" })
			File.Copy(Path.Combine(Vectors.Samples, "A0.raw"), Path.Combine(data,file));
		File.WriteAllBytes(Path.Combine(data,"S5_Dark_xPos_15_yPos_13_hBin4_sBin33.RAW"),new byte[7680]);
		File.Copy(Path.Combine(Vectors.Samples, "wall.jpg"), Path.Combine(data,"a.JPEG"));
		File.Copy(Path.Combine(Vectors.Samples, "wall.jpg"), Path.Combine(data,"without-extension"));
		File.Copy(Path.Combine(Vectors.Samples, "ref.png"), Path.Combine(data,"b.png"));
		using var db = new Catalog(Path.Combine(folder, "project"));
		var lib = new Library(db);
		lib.Import([ data ], null, CancellationToken.None);
		var rows = db.Query(0,new()).Rows;
		var dark = rows.Single(r => r.Name.StartsWith("S5_Dark"));
		Assert.That((dark.DieX, dark.DieY, dark.HBin, dark.SBin), Is.EqualTo((15L,13L,4L,33L)));
		Assert.That(dark.SceneGroup, Is.EqualTo("待确认"));
		Assert.That(rows.Single(r => r.Extension=="无后缀").Type, Is.EqualTo("JPEG"));
		Assert.That(rows.Single(r => r.Extension==".jpeg").Size, Is.EqualTo("16×8"));
		Assert.That(rows.Single(r => r.Name.Contains("NotDark")).Suggestion, Is.Empty);
		db.Confirm([ dark ], null, "dark");
		db.Confirm(rows.Where(r=>r.Extension==".raw").ToArray(), Vectors.A.Input, null);
		Assert.That(db.Query(0,new(Choices:new(){ ["SceneGroup"]=[ "Dark" ] })).Rows.Single().Size, Is.EqualTo("96×64"));
		db.UndoConfirmation();
		var restored = db.Query(0,new(Group:"RAW")).Rows;
		Assert.That(restored.All(r => r.Template is null), Is.True);
		Assert.That(restored.Select(r => r.Size), Is.EqualTo(rows.Where(r => r.Raw).Select(r => r.Size)));
		db.SaveRule(new("S5 Flat", Vectors.A, true));
		db.SaveRule(new("S5 Dark", Vectors.A with { Scene = "dark" }, true));
		lib.Recognize(CancellationToken.None);
		using var engine = new BatchEngine(db);
		await lib.AutoAnalyzeAsync(engine, 2, null, CancellationToken.None);
		Assert.That(db.Runs().Sum(r=>r.Total), Is.EqualTo(2));
		lib.Rescan(null,CancellationToken.None);
		Assert.That(await lib.AutoAnalyzeAsync(engine,2,null,CancellationToken.None), Is.Zero);
		Assert.That(db.Query(0,new()).Rows.Single(r=>r.Name=="unknown.bin").Width, Is.Null);
	}
}
