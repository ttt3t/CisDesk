using Cis.Batch;
using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using NUnit.Framework;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Cis.Tests;

[TestFixture]
public sealed class AutomaticRecognition
{
	[Test]
	public void MixedSizesMeanAndSaturation()
	{
		var root = Directory.CreateTempSubdirectory("cis-mean-").FullName;
		var input = Directory.CreateDirectory(Path.Combine(root, "mixed")).FullName;
		// All files have the same byte length. Neither the dimensions nor the scene of the first file are reusable.
		void Write(string name, int width, int height, int mean)
		{
			var data = new byte[width * height * 2];
			for (var i = 0; i < data.Length / 2; ++i)
				BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), (ushort)(mean + (i % 2 == 0 ? -1 : 1)));
			File.WriteAllBytes(Path.Combine(input, $"{name}_{width}x{height}_RAW10_LE.raw"), data);
		}
		Write("unknown", 128, 96, 66);
		Write("over", 128, 96, 1022);
		Write("NotDark", 96, 128, 40);
		Write("other", 96, 128, 350);
		Write("Dark", 128, 96, 990);
		File.WriteAllText(Path.Combine(input, "notes.txt"), "source metadata");
		var baseline = Directory.GetFiles(input).ToDictionary(f => f, f => SHA256.HashData(File.ReadAllBytes(f)));
		using (var db = new Catalog(Path.Combine(root, "db")))
		{
			var lib = new Library(db);
			lib.Import([input], null, CancellationToken.None);
			var rows = db.Query(0, new()).Rows;
			Assert.That(lib.SkippedFiles, Is.EqualTo(1));
			Assert.That(db.Query(0, new(Choices: new() { ["Bits"] = [ "10" ], ["Resolution"] = [ "128×96" ] })).Count, Is.EqualTo(3));
			Assert.That(db.Query(0, new(Choices: new() { ["LayoutState"] = [ "布局待确认" ] })).Count, Is.EqualTo(5));
			Assert.That(rows.All(r => r.Template is null && r.Scene is null && r.Status == "自动预览"), Is.True);
			var high = rows.Single(r => r.Name.StartsWith("over"));
			Assert.That(high.Size, Is.EqualTo("128×96"));
			Assert.That(high.ScanMean, Is.EqualTo(1022));
			Assert.That(high.ScanSaturation, Is.EqualTo(.5));
			Assert.That(high.CutDn, Is.EqualTo(528).Within(1e-8));
			Assert.That(high.SceneGroup, Is.EqualTo("Light"));
			var portrait = rows.Single(r => r.Name.StartsWith("other"));
			Assert.That(portrait.Size, Is.EqualTo("96×128"));
			Assert.That(portrait.CutDn, Is.EqualTo(195).Within(1e-8));
			Assert.That(portrait.SceneGroup, Is.EqualTo("Light"));
			Assert.That(rows.Single(r => r.Name.StartsWith("Dark")).Confidence, Is.EqualTo("低"));
			Assert.That(BatchEngine.Preview(high, high.PreviewRecipe(new()), 0, CancellationToken.None).Samples[1], Is.EqualTo(1023));
			Assert.That(db.Query(0,new(Choices: new() { ["SceneGroup"] = [ "Dark" ] })).Count, Is.EqualTo(2));
			Assert.That(db.Query(0,new(Columns: new() { ["ScanMean"] = ">800" })).Count, Is.EqualTo(2));
			db.Remember("mean/96x128", "0.5");
			lib.Recognize(CancellationToken.None);
			var changed = db.Query(0, new()).Rows;
			Assert.That(changed.Single(r=>r.Id==portrait.Id).SceneGroup, Is.EqualTo("Dark"));
			Assert.That(changed.Single(r=>r.Id==high.Id).CutDn, Is.EqualTo(high.CutDn));
			Assert.That(db.Runs(), Is.Empty);
			var confirmed = Vectors.A with { Scene = "unknown", Limits = new(), Input = Vectors.A.Input! with
			{
				Format = "RAW16", Width = 128, Height = 96, EffectiveBits = 10, RowStrideBytes = 256, ActiveRectXYWH = null,
			} };
			Assert.That(high.MeanScene(new()), Is.Null);
			Assert.That(portrait.MeanScene(confirmed), Is.Null);
			var run = db.Begin(confirmed, [ high ], 0, useMeans: true);
			db.Confirm([ high ], null, "dark");
			lib.Rescan(null, CancellationToken.None);
			Assert.That(db.Query(0,new()).Rows.Single(r=>r.Id==high.Id).MeanScene(confirmed), Is.Null);
			Assert.That(db.Query(run, new()).Rows.Single().SceneGroup, Is.EqualTo("Light"));
			Assert.That(db.Query(0,new()).Rows.Single(r => r.Id == high.Id).SceneGroup, Is.EqualTo("Dark"));
			var folder = Exporter.Export(db, 0, new(), rows, false, false, CancellationToken.None);
			Assert.That(File.ReadAllLines(Path.Combine(folder, "recognition.csv")).Length, Is.EqualTo(6));
		}
		foreach (var (file, digest) in baseline)
			Assert.That(SHA256.HashData(File.ReadAllBytes(file)), Is.EqualTo(digest));
		Directory.Delete(root, true);
	}

	[Test]
	public void GroupCfaChangeUsesOriginalDnWithoutReopeningOtherFiles()
	{
		var root = Directory.CreateTempSubdirectory("cis-cfa-").FullName;
		var source = Directory.CreateDirectory(Path.Combine(root,"images")).FullName;
		var ct = CancellationToken.None;
		foreach (var level in new[] { 64, 800, 1000 })
		{
			var data = new byte[96 * 64 * 2];
			for (var i = 0; i < data.Length; i += 2)
				BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i), (ushort)(level + i / 2 % 2));
			File.WriteAllBytes(Path.Combine(source,$"sample_{level}_96x64_RAW10_LE.raw"),data);
		}
		File.WriteAllBytes(Path.Combine(source,"unrelated.bin"),new byte[1100]);
		using (var db = new Catalog(Path.Combine(root,"project")))
		{
			var lib = new Library(db);
			lib.Import([source],null,ct);
			var all = db.Query(0,new()).Rows;
			var group = all.Where(r => r.ScanMean>500).ToArray();
			Assert.That(group,Has.Length.EqualTo(2));
			var target = group.Select(r => r.Revision).ToHashSet();
			var prior = group[0].PreviewRecipe(new()).Input!;
			var applied = prior with { CfaAtFileOrigin="BGGR", BlackLevelDn=[64,64,64,64] };
			var writes = new List<int>();
			Assert.That(db.Confirm(group,applied,null,false,writes.Add),Is.EqualTo((2,0)));
			Assert.That(writes.Last(),Is.EqualTo(2));
			Assert.That(db.Query(0,new()).Rows.Where(r => target.Contains(r.Revision)).All(r => r.ScanMean is null),Is.True);
			var reports = new List<int>();
			// Exclusive handles ensure the fast path cannot silently decode or reopen these samples.
			using (File.Open(group[0].PathName,FileMode.Open,FileAccess.Read,FileShare.None))
			using (File.Open(group[1].PathName,FileMode.Open,FileAccess.Read,FileShare.None))
				lib.Recognize(ct,reports.Add,applyRules:false,revisions:target);
			Assert.That(reports,Is.EqualTo(new[] {0,2}));
			Assert.That((lib.RecognitionTotal,lib.ReusedReadings,lib.InspectedFiles),Is.EqualTo((2,2,0)));
			var updated = db.Query(0,new()).Rows;
			foreach (var old in all)
			{
				var next = updated.Single(r=>r.Id==old.Id);
				Assert.That((next.ScanMean,next.ScanSaturation,next.CutDn,next.Prediction),Is.EqualTo((old.ScanMean,old.ScanSaturation,old.CutDn,old.Prediction)));
				if (target.Contains(old.Revision))
					Assert.That(next.PreviewLayout,Is.EqualTo(next.Template).And.Contains("BGGR"));
			}
			var selected = updated.Single(r => r.Id==group[0].Id);
			db.Confirm([selected],applied with { WhiteLevelDn=700 },null,true);
			var one = new HashSet<long> {selected.Revision};
			lib.Recognize(ct,applyRules:false,revisions:one);
			Assert.That((lib.ReusedReadings,lib.InspectedFiles),Is.EqualTo((0,1)));
			Assert.That(db.Query(0,new()).Rows.Single(r=>r.Id==selected.Id).ScanSaturation,Is.EqualTo(1));
			lib.Recognize(ct,force:true,applyRules:false,revisions:one);
			Assert.That((lib.ReusedReadings,lib.InspectedFiles),Is.EqualTo((0,1)));
			Assert.That(db.Runs(),Is.Empty);
		}
		Directory.Delete(root,true);
	}

	[Test]
	public void BrightnessReuseRequiresIdenticalSampleMapping()
	{
		var layout = ColorVector.Raw;
		const long size = 80 * 80 * 2;
		Assert.That((layout with { FrameCount=0, CfaAtFileOrigin="BGGR", BlackLevelDn=[0,0,0,0], ActiveRectXYWH=[2,2,70,70] })
			.SameBrightnessSamples(layout,size),Is.True);
		foreach (var changed in new[] {
			layout with { BigEndian=true }, layout with { LeftAligned=true }, layout with { EffectiveBits=12 },
			layout with { WhiteLevelDn=900 }, layout with { Format="RAW8" }, layout with { Width=78 },
			layout with { FileHeaderBytes=160, Height=79 }, layout with { FileTrailerBytes=160, Height=79 },
			layout with { RowStrideBytes=200, Height=64 }, layout with { Height=40, FrameCount=2 },
		})
			Assert.That(changed.SameBrightnessSamples(layout,size),Is.False);
	}

	[Test]
	public void DoesNotInventTwoClasses()
	{
		foreach (var group in new double[][] { [ .05,.06,.07 ], [ .27,.42,.98 ], [ .99 ], [ .60,.60 ] })
		{
			var boundary = SceneBoundary.Estimate(group);
			Assert.That(group.Select(boundary.Classify).Distinct().Count(), Is.EqualTo(1));
		}
		Assert.That(SceneBoundary.Estimate([.16]).Classify(.16), Is.Null);
		Assert.That(SceneBoundary.Estimate([.15],.15).Classify(.15), Is.EqualTo("Light"));
	}

	[Test]
	public void FullFrameNotSixStrips()
	{
		var template = Vectors.A.Input! with { Format = "RAW16", EffectiveBits = 10, Width = 64, Height = 64,
			RowStrideBytes = 132, FileHeaderBytes = 10, FileTrailerBytes = 12, FrameGapBytes = 8, FrameCount = 2, ActiveRectXYWH = null };
		var data = Enumerable.Repeat((byte)255, (int)template.FrameStart(1) + 132 * 64 + 12).ToArray();
		for (var k = 0; k < 2; ++k)
		{
			for (var y = 0; y < 64; ++y)
			{
				for (var x = 0; x < 64; ++x)
				{
					var i = (int)template.FrameStart(k) + 132 * y + x * 2;
					BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i), (ushort)(y is 14 or 15 or 30 or 31 or 46 or 47 ? 0 : k == 0 ? 1023 : 501));
				}
			}
		}
		using var stream = new MemoryStream(data);
		var (mean, saturation) = FrameDecoder.MeasureBrightness(stream, template, CancellationToken.None);
		Assert.That(mean, Is.EqualTo(762d * 58 / 64));
		Assert.That(saturation, Is.EqualTo(58d / 128));
	}

	[Test]
	public void PeerSupportRemainsProvisional()
	{
		var root = Directory.CreateTempSubdirectory("cis-flat-").FullName;
		var input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
		foreach (var level in new[] { 64, 512, 1023, 0 })
		{
			var data = new byte[640 * 480 * 2];
			for (var i = 0; i < data.Length; i += 2)
				BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i), (ushort)level);
			File.WriteAllBytes(Path.Combine(input, $"sample-{level}.raw"), data);
		}
		using (var db = new Catalog(Path.Combine(root, "db")))
		{
			var library = new Library(db);
			library.Import([input], null, CancellationToken.None);
			var rows = db.Query(0, new()).Rows;
			Assert.That(rows.All(r => r.Size == "640×480" && r.Template is null), Is.True);
			Assert.That(rows.Single(r => r.ScanMean == 512).Confidence, Is.EqualTo("低"));
			Assert.That(rows.Single(r => r.ScanMean == 0).SceneGroup, Is.EqualTo("Dark"));
			Assert.That(rows.Single(r => r.ScanMean == 1023).SceneGroup, Is.EqualTo("Light"));
			Assert.That(rows.Single(r => r.ScanMean == 1023).ScanSaturation, Is.EqualTo(1));
			library.Rescan(null, CancellationToken.None);
			Assert.That(db.Query(0, new()).Rows.Select(r => r.ScanMean), Is.EqualTo(rows.Select(r => r.ScanMean)));
		}
		Directory.Delete(root, true);
	}

	[Test]
	public void KnownResolutionDoesNotOverrideContradictoryByteLayout()
	{
		var known = Library.ParseSizes("128x96, 160×120");
		Assert.That(known.Count, Is.EqualTo(2));
		Assert.Throws<FormatException>(() => Library.ParseSizes("99999x64"));
		using var stream = new MemoryStream(new byte[127]);
		Assert.That(RawLayoutDetection.Detect(stream, "128x96.raw", CancellationToken.None, known, true), Is.Null);
	}
}
