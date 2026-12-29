using Cis.Batch;
using Cis.Core;
using Cis.Storage;
using NUnit.Framework;
using Dapper;
using Microsoft.Data.Sqlite;
using static Cis.Tests.ColorVector;

namespace Cis.Tests;

[TestFixture]
public sealed class IndependentTests
{
	static TestSettings Set(int b) => new() { Black = new("override",[b,b,b,b]) };
	static Recipe Plan(int ratio, int shading) => Recipe.NewProject() with { Input = Raw, Scene = "flat",
		Tests = new() { Ratio = Set(ratio), ColorShading = Set(shading) } };

	[TestCase(64,64,.79,.70,.78,1.121795,1.068841)]
	[TestCase(64,16,.79,.70,.803571,1.109179,1.067096)]
	[TestCase(16,16,.8125,.732143,.803571,1.109179,1.067096)]
	[TestCase(16,64,.8125,.732143,.78,1.121795,1.068841)]
	public void IndependentColor(int ratio, int shading, double rg, double bg, double center, double tl, double blue)
	{
		var frame = Vector();
		var result = Analyzer.Analyze(frame,Plan(ratio,shading),CancellationToken.None);
		var m = result.Metrics;
		Assert.That(m.Rg,Is.EqualTo(rg).Within(5e-7));
		Assert.That(m.Bg,Is.EqualTo(bg).Within(5e-7));
		Assert.That(result.Regions.Single(r=>r.Name=="Center").Rg,Is.EqualTo(center).Within(5e-7));
		Assert.That(m.Corners[0].Rg,Is.EqualTo(tl).Within(5e-7));
		Assert.That(m.Corners[0].Bg,Is.EqualTo(blue).Within(5e-7));
		if (shading == 16)
		{
			Assert.That(m.Corners.Select(c=>c.Rg),Is.EqualTo(new[] {1.109179,1.102415,1.088889,1.095652}).Within(5e-7));
			Assert.That(m.Corners.Select(c=>c.Bg),Is.EqualTo(new[] {1.067096,1.052067,1.044552,1.048309}).Within(5e-7));
		}
		Assert.That(RegionStats.OverCenter(.88,.8), Is.EqualTo(1.10).Within(1e-12));
	}

	[Test]
	public void InvalidCornerRetainsRatio()
	{
		var a = Plan(64,16);
		var b = a with { Tests = a.Tests! with { ColorShading = Set(16) with { Mode="judge",Masks=[[0,0,8,8]],Limits=new(){RgMax=1.09} } } };
		var result = Analyzer.Analyze(Vector(),b,CancellationToken.None);
		Assert.That(result.Metrics.Rg,Is.EqualTo(.79).Within(1e-9));
		Assert.That(result.Metrics.JudgePlan(b).Status,Is.EqualTo("无效"));
		Assert.That(result.Metrics.JudgePlan(b).Reason,Does.Contain("TL").And.Contain("TR"));
		Assert.That(result.Metrics.JudgePlan(a).Status,Is.EqualTo("仅统计"));
		var four = new BlackSetting("override", [0,1,2,3]);
		Assert.That(four.Resolve(Raw),Is.EqualTo(new[] {0,1,2,3}));
		Assert.Throws<InvalidDataException>(()=>new BlackSetting("override",[]).Validate());
		Assert.Throws<InvalidDataException>(()=>new BlackSetting("override",[1023,0,0,0]).Resolve(Raw));
	}

	[Test]
	public void IndependentMasks()
	{
		using var input = File.OpenRead(Path.Combine(Vectors.Samples,"A3.raw"));
		var f = Cis.Codecs.FrameDecoder.Decode(input,"A3.raw",Vectors.A.Input,0,CancellationToken.None);
		var a = Vectors.A.Upgrade();
		var suite = a.Tests!;
		var independent = suite.BadLine with { CandidateSource="independent" };
		var b = a with { Tests = suite with { BadLine = independent,
			BadPixel = suite.BadPixel with { Detection = suite.BadPixel.Detection with { BrightDn=900,DarkDn=900 } } } };
		var r = Analyzer.Analyze(f,b,CancellationToken.None);
		Assert.That(r.Metrics.Lines, Is.EqualTo(2));
		Assert.That(r.Metrics.Candidates,Is.Zero);
		Assert.That(r.Metrics.Removed,Is.Zero);
		var c = b with { Tests = b.Tests! with { BadPixel = suite.BadPixel with { BorderPx=8 } } };
		var changed = Analyzer.Analyze(f,c,CancellationToken.None,r);
		Assert.That(changed.Metrics.Corners,Is.EqualTo(r.Metrics.Corners));
		Assert.That(changed.Metrics.Rg,Is.EqualTo(r.Metrics.Rg));
		Assert.That(changed.Metrics.Lines,Is.EqualTo(r.Metrics.Lines));
	}

	[Test]
	public async Task ThirdFrameCacheAndExport()
	{
		var root=Directory.CreateTempSubdirectory("cis-v14-").FullName;
		var template=Raw with { FrameCount=3 };
		var data = Vector().Samples;
		var path = Path.Combine(root,"three.raw");
		using (var writer = new BinaryWriter(File.Create(path)))
		{
			for (var i=0;i<3;i++)
			foreach (var v in data)
				writer.Write((ushort)(v+2-i));
		}
		using (var db=new Catalog(Path.Combine(root,"db")))
		{
			new Library(db).Import([path],null,CancellationToken.None);
			var row=db.Query(0,new()).Rows.Single();
			db.Confirm([row],template,null);
			db.Confirm([row],null,"flat");
			var files=db.Query(0,new()).Rows;
			var a=db.SaveTests(Plan(64,16));
			var trialPlan=files[0].Resolve(a);
			var trial=Analyzer.Analyze(BatchEngine.Preview(files[0],trialPlan,2,CancellationToken.None),trialPlan,CancellationToken.None);
			using var engine=new BatchEngine(db);
			var run=db.Begin(a,files,0);
			await engine.RunAsync(run,1,null,CancellationToken.None);
			var third=db.Frames(run,row.Id)[2];
			Assert.That(third.Metrics.Corners,Is.EqualTo(trial.Metrics.Corners));
			var b=db.SaveTests(Plan(16,16));
			Assert.Throws<InvalidOperationException>(() => engine.Rejudge(run,b,db.Query(run,new()).Rows,CancellationToken.None));
			var next=db.Begin(b,db.Query(0,new()).Rows,run);
			await engine.RunAsync(next,1,null,CancellationToken.None);
			Assert.That(engine.ReusedTests["colorShading"], Is.EqualTo(3));
			Assert.That(engine.ReusedTests["badLine"], Is.EqualTo(3));
			var spec=b with { Tests=b.Tests! with { ColorShading=b.Tests.ColorShading with { Mode="judge",Limits=new(){RgMax=1.1091} } } };
			var judgment=engine.Rejudge(next,spec,db.Query(next,new()).Rows,CancellationToken.None);
			Assert.That(engine.Opened,Is.Zero);
			var results=db.Query(judgment,new()).Rows;
			Assert.That(results.Single().Status,Is.EqualTo("FAIL"));
			Assert.That(results.Single().WorstCorner,Is.EqualTo("TL"));
			var full=db.Begin(spec,db.Query(0,new()).Rows,judgment);
			await engine.RunAsync(full,1,null,CancellationToken.None,true);
			Assert.That(db.Frames(full,row.Id)[2].Metrics.Corners,Is.EqualTo(third.Metrics.Corners));
			var dir=Exporter.Export(db,judgment,new(),results,false,false,CancellationToken.None);
			var csv=File.ReadAllText(Path.Combine(dir,"roi.csv"));
			Assert.That(csv,Does.Contain("region_over_center_rg").And.Contain("1.10917").And.Not.Contain("center_over_rg"));
			Assert.That(File.ReadAllText(Path.Combine(dir,"run.json")),Does.Contain("region_over_center"));
		}
		using (var reopened=new Catalog(Path.Combine(root,"db")))
			Assert.That(reopened.CurrentPlan().Revision,Is.EqualTo(2));
		Directory.Delete(root,true);
	}

	[Test]
	public void ConfirmOnlyEligibleRevisions()
	{
		var root=Directory.CreateTempSubdirectory("cis-u02-").FullName;
		var folder=Directory.CreateDirectory(Path.Combine(root,"images")).FullName;
		for(var i=0;i<128;i++)
			File.WriteAllBytes(Path.Combine(folder,$"{i:D3}.raw"),new byte[i>=126?12799:12800]);
		using (var db=new Catalog(Path.Combine(root,"db")))
		{
			var library=new Library(db);
			library.Import([folder],null,CancellationToken.None);
			var all=db.Query(0,new()).Rows.OrderBy(r=>r.Name).ToArray();
			foreach(var r in all.Take(4))
				db.Confirm([r],Raw,null,true);
			all=db.Query(0,new()).Rows.OrderBy(r=>r.Name).ToArray();
			Assert.That(all.Count(r=>Catalog.SkipReason(r,Raw,null,false) is null),Is.EqualTo(122));
			var update=db.Confirm(all,Raw,null,false);
			Assert.That(update,Is.EqualTo((122,6)));
			var edited=Raw with { BlackLevelDn=[16,16,16,16] };
			db.Assign([all[5].Id],edited,"dark");
			db.UndoConfirmation();
			var restored=db.Query(0,new()).Rows;
			Assert.That(restored.Count(r=>r.Template!=null),Is.EqualTo(5));
			Assert.That(restored.Single(r=>r.Id==all[5].Id).Scene,Is.EqualTo("dark"));
			Assert.Throws<InvalidOperationException>(()=>db.Confirm(all, Raw,null,false));
			Assert.That(db.Query(0,new()).Rows.Count(r=>r.Template!=null),Is.EqualTo(5));
		}
		Directory.Delete(root,true);
	}

	[Test]
	public async Task UpgradeWithTwoBlackDefaults()
	{
		var root=Directory.CreateTempSubdirectory("cis-migration-").FullName;
		var dbfolder=Path.Combine(root,"db");
		var images=Directory.CreateDirectory(Path.Combine(root,"images")).FullName;
		foreach(var name in new[] {"A.raw","B.raw"})
			File.Copy(Path.Combine(Vectors.Samples,"A0.raw"),Path.Combine(images,name));
		string original;
		using (var db=new Catalog(dbfolder))
		{
			new Library(db).Import([images],null,CancellationToken.None);
			var rows=db.Query(0,new()).Rows;
			db.Assign([rows[0].Id],Vectors.A.Input,"flat");
			db.Assign([rows[1].Id],Vectors.A.Input! with {BlackLevelDn=[16,16,16,16]},"flat");
			var run=db.Begin(Vectors.A,db.Query(0,new()).Rows,0);
			using var engine=new BatchEngine(db);
			await engine.RunAsync(run,1,null,CancellationToken.None);
			original=db.Runs().Single().Json;
			db.SaveRule(new("test",Vectors.A,true));
		}
		using(var raw=new SqliteConnection($"Data Source={Path.Combine(dbfolder,"catalog.sqlite")};Pooling=False"))
		{
			raw.Open();
			raw.Execute("DROP TABLE TestPlan; DROP TABLE ColorResult; PRAGMA user_version=3;");
		}
		using (var db=new Catalog(dbfolder))
		{
			Assert.That(db.Runs().Single().Json,Is.EqualTo(original));
			Assert.That(db.Rules().Single().Plan.SchemaVersion,Is.EqualTo(1));
			var current=db.CurrentPlan();
			Assert.That(current.SchemaVersion,Is.EqualTo(2));
			Assert.That(current.Tests!.ColorShading.Mode,Is.EqualTo("statistics"));
			Assert.That(current.Tests.BadLine.CandidateSource,Is.EqualTo("points"));
			var old=db.Query(1,new()).Rows;
			Assert.That(old[0].CsRgMax,Is.EqualTo(1).Within(.00001));
			var run=db.Begin(current,db.Query(0,new()).Rows,1);
			using var engine=new BatchEngine(db);
			await engine.RunAsync(run,1,null,CancellationToken.None);
			var updated=db.Query(run,new()).Rows;
			Assert.That(updated.Select(r=>r.Rg).Distinct().Count(),Is.EqualTo(2));
			Assert.That(updated.Select(r=>(r.Rg,r.Bad,r.Lines,r.Clusters,r.Status)),Is.EqualTo(old.Select(r=>(r.Rg,r.Bad,r.Lines,r.Clusters,r.Status))));
			Assert.That(Directory.GetFiles(Path.Combine(dbfolder,"backups")).Length,Is.EqualTo(1));
		}
		Directory.Delete(root,true);
	}

	[Test]
	public void OldRoiNeedsMatchingOriginalRatios()
	{
		var root=Directory.CreateTempSubdirectory("cis-archive-").FullName;
		var file=Path.Combine(root,"roi.csv");
		File.WriteAllLines(file,[
			"asset_id,revision,frame_index,roi,rg,bg,center_over_rg",
			"10,3,0,Center,0.8,0.7,1",
			"10,3,0,TL,0.88,0.7,0.909",
			"10,3,0,TR,0.88,0.7,0.909",
			"10,3,0,BL,0.88,0.7,0.909",
			"10,3,0,BR,0.88,0.7,0.909",
			"10,3,1,TL,0.88,0.7,0.909",
			"10,4,0,TL,,,0.909"
		]);
		var report=LegacyRoi.Import(file,root,CancellationToken.None);
		var interval=LegacyRoi.ConvertRange(.81,.99)!.Value;
		Assert.That(interval.Min,Is.EqualTo(1.010101).Within(5e-7));
		Assert.That(interval.Max,Is.EqualTo(1.234568).Within(5e-7));
		Assert.That(LegacyRoi.ConvertRange(0,1),Is.Null);
		Assert.That((report.Frames,report.Missing),Is.EqualTo((3,2)));
		var rows=File.ReadAllLines(report.File);
		Assert.That(double.Parse(rows[1].Split(',')[4],System.Globalization.CultureInfo.InvariantCulture),Is.EqualTo(1.1).Within(1e-12));
		Assert.That(rows.Last(),Does.Contain("需要补算"));
		Directory.Delete(root,true);
	}

	[Test]
	public void PerChannelOverrideAndMaskedDependency()
	{
		var plan=Plan(64,16);
		var f=Vector();
		var suite=plan.Tests!;
		var ratio=Set(0) with { Black=new("override",[0,20,40,60]) };
		var configured=plan with { Tests=suite with { Ratio=ratio, BadPixel=suite.BadPixel with { BorderPx=8 } } };
		var r=Analyzer.Analyze(f,configured,CancellationToken.None);
		Assert.That(r.Metrics.Rg,Is.EqualTo(380d/434).Within(1e-9));
		Assert.That(r.Metrics.Bg,Is.EqualTo(284d/434).Within(1e-9));
		var other=Raw with { BlackLevelDn=[16,20,24,28] };
		var revised=Analyzer.Analyze(f with {Layout=other},configured with {Input=other},CancellationToken.None,r);
		Assert.That(revised.Metrics.Rg,Is.EqualTo(r.Metrics.Rg));
		Assert.That(revised.Metrics.Mean,Is.Not.EqualTo(r.Metrics.Mean));
		var missing=configured with {Tests=suite with { BadPixel=suite.BadPixel with { BorderPx=41 },Ratio=ratio with { Exclusion="points" } } };
		var invalid=Analyzer.Analyze(f,missing,CancellationToken.None,r);
		Assert.That(invalid.Metrics.ItemErrors["ratio"],Does.Contain("掩膜"));
		Assert.That(invalid.Metrics.Corners,Is.EqualTo(r.Metrics.Corners));
		var disabled=configured with {Tests=suite with { BadPixel=suite.BadPixel with {Mode="off"},Cluster=suite.Cluster with {Mode="off"} } };
		var lines=Analyzer.Analyze(f,disabled,CancellationToken.None);
		Assert.That(lines.Metrics.Candidates,Is.Null);
		Assert.That(lines.Metrics.Lines,Is.Not.Null);
	}
}
