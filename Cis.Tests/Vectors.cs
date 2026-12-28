using Cis.Codecs;
using Cis.Core;
using NUnit.Framework;

namespace Cis.Tests;

[TestFixture]
public class Vectors
{
	internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Cis.Examples");
	internal static readonly string Samples = Path.Combine(Root, "samples");
	internal static readonly Recipe A = Recipe.Parse(File.ReadAllText(Path.Combine(Root, "DEMO_FLAT_A.json")));
	internal static readonly Recipe B = Recipe.Parse(File.ReadAllText(Path.Combine(Root, "DEMO_FLAT_B.json")));

	static Frame Read(string name)
	{
		using var file = File.OpenRead(Path.Combine(Samples, name));
		return FrameDecoder.Decode(file, name, A.Input, 0, CancellationToken.None);
	}

	[TestCase(0, 0, 0, 0, 0, 0, 0, 0, 0)]
	[TestCase(1, 6, 0, 6, 2, 0, 0, 1, 4)]
	[TestCase(2, 65, 64, 1, 1, 0, 1, 0, 0)]
	[TestCase(3, 159, 159, 0, 0, 1, 1, 0, 0)]
	[TestCase(4, 40, 40, 0, 0, 0, 1, 0, 0)]
	public void Counts(int file, int candidates, int removed, int bad, int isolated, int rows, int columns, int clusters, int area)
	{
		var frame = Read($"A{file}.raw");
		var result = Analyzer.Analyze(frame, A, CancellationToken.None);
		var m = result.Metrics;
		Assert.That(new[] { m.Candidates, m.Removed, m.Bad, m.Isolated, m.Rows, m.Columns, m.Clusters, m.MaxArea },
			Is.EqualTo(new[] { candidates, removed, bad, isolated, rows, columns, clusters, area }));
		Assert.That(m.Judge(A.Limits).Status, Is.EqualTo(file == 0 ? "PASS" : "FAIL"));
		var b = Analyzer.Analyze(frame, B, CancellationToken.None).Metrics;
		Assert.That(b.Judge(B.Limits).Status, Is.EqualTo(file is 0 or 2 ? "PASS" : "FAIL"));
		Assert.That(b.Bad, Is.EqualTo(file == 1 ? 4 : bad));
		Assert.That(b.Lines, Is.EqualTo(file == 2 ? 0 : rows + columns));
		if (file == 0)
		{
			Assert.That(m.Channels.Take(4).Select(c => c.Mean), Is.EqualTo(new[] { 316, 400, 400, 280 }));
			Assert.That(m.Channels.Take(4).All(c => c.Sdv == 0), Is.True);
			Assert.That(new[] { m.Rg, m.Bg, m.GrGb }, Is.EqualTo(new[] { .79, .7, 1 }));
		}
		if (file == 2)
			Assert.That(result.Details.Single(it => it.Kind == "column"), Is.EqualTo(new Defect("column", 62, 0, 1, 64, 64, 64, 64, 64, Reason: "亮 64 暗 0")));
		if (file == 4)
		{
			var changed = A with { Detection = A.Detection with { Line = A.Detection.Line with { MinCoverage = .7m } } };
			var x = Analyzer.Analyze(frame, changed, CancellationToken.None).Metrics;
			Assert.That(new[] { x.Columns, x.Bad, x.Clusters, x.MaxArea }, Is.EqualTo(new[] { 0, 40, 1, 40 }));
		}
	}

	[Test]
	public void ImageCodes()
	{
		var gray = Read("ref.png");
		Assert.That(gray.Bits, Is.EqualTo(16));
		Assert.That(Enumerable.Range(0, 6).Select(gray.Value), Is.EqualTo(new[] { 0, 1, 1023, 1024, 32768, 65535 }));
		var m = Analyzer.Analyze(gray, A, CancellationToken.None).Metrics;
		Assert.That(m.Mean, Is.EqualTo(16725.166667).Within(.000001));
		Assert.That(m.Bad, Is.Null);
		var alpha = Analyzer.Analyze(Read("alpha.png"), A, CancellationToken.None).Metrics;
		Assert.That(alpha.Channels.Length, Is.EqualTo(4));
		Assert.That(alpha.Channels.All(it => it.Count == 3 && Math.Abs(it.Mean - 85) < .000001), Is.True);
		var jpg = Read("wall.jpg");
		Assert.That((jpg.Width, jpg.Height, jpg.DisplayWidth, jpg.DisplayHeight), Is.EqualTo((16, 8, 8, 16)));
		Assert.That(jpg.Value(0), Is.EqualTo(128).Within(1));
	}

	[Test]
	public void Orientation()
	{
		for (var orientation = 1; orientation <= 8; ++orientation)
		{
			var image = new Frame(3, 2, 8, [], Orientation: orientation);
			for (var y = 0; y < 2; ++y)
			{
				for (var x = 0; x < 3; ++x)
				{
					var (u, v) = image.Display(x, y);
					Assert.That(image.Source(u, v), Is.EqualTo((x, y)));
				}
			}
		}
	}

	[Test]
	public void StrictFrames()
	{
		Assert.Throws<InvalidDataException>(() => Read("A5.raw"));
		Assert.Throws<InvalidDataException>(() => A.Input!.ResolveFrames(7681));
		var layout = A.Input! with { Width = 4, Height = 1, RowStrideBytes = 6, FrameCount = 0, FileHeaderBytes = 1, FrameGapBytes = 1, FileTrailerBytes = 2 };
		using var raw = new MemoryStream([ 9, 0, 0, 0, 0, 0, 1, 2, 0, 0, 0, 255, 228, 8, 9, 9 ]);
		Assert.That(layout.ResolveFrames(raw.Length), Is.EqualTo(2));
		Assert.That(FrameDecoder.Decode(raw, "t.bin", layout, 1, CancellationToken.None).Samples, Is.EqualTo(new int[] { 0, 1, 2, 1023 }));
		using var mipi12 = new MemoryStream([ 0x12, 0xab, 0xc3 ]);
		layout = A.Input with { Width = 2, Height = 1, RowStrideBytes = 3, Format = "MIPI_RAW12" };
		Assert.That(FrameDecoder.Decode(mipi12, "t.raw", layout, 0, CancellationToken.None).Samples, Is.EqualTo(new[] { 0x123, 0xabc }));
	}

	[Test]
	public void Words([Values] bool left, [Values] bool big)
	{
		var layout = A.Input! with { Format = "RAW16", Width = 1, Height = 1, RowStrideBytes = 2, EffectiveBits = 10, LeftAligned = left, BigEndian = big };
		var word = left ? 0x812a : 0xfe04;
		using var data = new MemoryStream(big ? [ (byte)(word >> 8), (byte)word ] : [ (byte)word, (byte)(word >> 8) ]);
		Assert.That(FrameDecoder.Decode(data, "f.raw", layout, 0, CancellationToken.None).Samples.Single(), Is.EqualTo(516));
	}
}
