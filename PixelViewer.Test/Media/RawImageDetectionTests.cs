using Carina.PixelViewer.Media;
using CarinaStudio;
using NUnit.Framework;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace Carina.PixelViewer.Test.Media;

/// <summary>
/// Detection of single-plane frames without file headers.
/// </summary>
[TestFixture]
class RawImageDetectionTests
{
	// Build a textured target with four different Bayer phases and nonzero low bits.
	static int[] CreateSamples(int width, int height, int bits)
	{
		var random = new Random(73);
		var samples = new int[width * height];
		for (var y = 0; y < height; ++y)
		{
			for (var x = 0; x < width; ++x)
			{
				var phase = (x & 1) + (y & 1) * 2;
				var signal = 0.4 + 0.06 * phase + 0.19 * Math.Sin(0.08 * x) + 0.18 * Math.Sin(0.065 * y + x * 0.02);
				samples[y * width + x] = (int)(signal * ((1 << bits) - 1)) + random.Next(4);
			}
		}
		return samples;
	}


	/// <summary>
	/// A few high values outside the sample windows still establish the word depth.
	/// </summary>
	[Test]
	public void DarkFrameTest()
	{
		// the frame has almost no spatial signal, the dimensions are close to 4:3
		var data = new byte[2600 * 1952 * 2];
		var random = new Random(19);
		for (var i = 0; i < data.Length; i += 2)
			data[i] = (byte)random.Next(48, 80);
		BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2000000), 4095);

		// ignore coordinates and dates, scan the gap between the first and middle windows
		using var stream = new MemoryStream(data);
		var result = RawImageDetection.Detect(stream, "2026_12_03_xPos_25_yPos_16.raw", CancellationToken.None).AsNonNull();
		Assert.That(result.AutoApply, Is.True);
		Assert.That(result.Candidates[0], Is.EqualTo(new RawImageDetection.Candidate(2600, 1952, 5200, 12, "Bayer_Pattern_16", ByteOrdering.LittleEndian, null)));
	}


	/// <summary>
	/// Test exact dimensions, named Bayer order and a padded row.
	/// </summary>
	[Test]
	public void FileNameTest()
	{
		var data = new byte[640 * 240];
		Array.Fill(data, (byte)0xff);
		var samples = CreateSamples(312, 240, 10);
		for (var i = 0; i < samples.Length; ++i)
			BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i / 312 * 640 + i % 312 * 2), (ushort)samples[i]);
		using var stream = new MemoryStream(data);
		var result = RawImageDetection.Detect(stream, "RGGB_w312_h240_RAW10_LE.RAW", CancellationToken.None).AsNonNull();
		Assert.That(result.AutoApply, Is.True);
		Assert.That(result.Candidates[0], Is.EqualTo(new RawImageDetection.Candidate(312, 240, 640, 10, "Bayer_Pattern_16", ByteOrdering.LittleEndian, BayerPattern.RGGB_2x2)));
		Assert.That(result.ObservedWordBits, Is.EqualTo(10));
	}


	/// <summary>
	/// Reject a short payload and leave a featureless frame for manual selection.
	/// </summary>
	[Test]
	public void InconclusiveTest()
	{
		using var empty = new MemoryStream();
		using var black = new MemoryStream(new byte[320 * 240 * 2]);
		Assert.That(RawImageDetection.Detect(empty, "a.raw", CancellationToken.None), Is.Null);
		Assert.That(RawImageDetection.Detect(black, "a.raw", CancellationToken.None).AsNonNull().AutoApply, Is.False);
		Assert.That(RawImageDetection.IsRawFile("frame.raw12"), Is.True);
		Assert.That(RawImageDetection.IsRawFile("raw10.png"), Is.False);
	}


	/// <summary>
	/// Distinguish MIPI groups from a continuous bit stream with the same payload size.
	/// </summary>
	[Test]
	public void PackedTest([Values(10, 12, 14)] int bits, [Values] ByteOrdering order, [Values] bool mipi)
	{
		// write a frame with no hints, using a different algorithm to encode the bit stream
		const int width = 320;
		const int height = 240;
		var values = CreateSamples(width, height, bits);
		var data = new byte[values.Length * bits / 8];
		var count = bits == 12 ? 2 : 4;
		for (var i = 0; i < values.Length; ++i)
		{
			var value = values[i];
			if (mipi)
			{
				var offset = i / count * (count * bits / 8);
				data[offset + i % count] = (byte)(order == ByteOrdering.BigEndian ? value >> (bits - 8) : value);
				if (order == ByteOrdering.LittleEndian)
					value >>= 8;
				for (var b = 0; b < bits - 8; ++b)
				{
					var position = i % count * (bits - 8) + b;
					data[offset + count + position / 8] |= (byte)(((value >> b) & 1) << (position % 8));
				}
			}
			else
			{
				for (var b = 0; b < bits; ++b)
				{
					var position = i * bits + b;
					var big = order == ByteOrdering.BigEndian;
					var bit = (value >> (big ? bits - 1 - b : b)) & 1;
					data[position / 8] |= (byte)(bit << (big ? 7 - position % 8 : position % 8));
				}
			}
		}

		// detect the correct packing and the byte order expected by the renderer
		using var stream = new MemoryStream(data);
		var result = RawImageDetection.Detect(stream, "frame.raw", CancellationToken.None).AsNonNull();
		var format = $"Bayer_Pattern_{bits}_" + (mipi ? "MIPI" : "Packed");
		Assert.That(result.Candidates[0], Is.EqualTo(new RawImageDetection.Candidate(width, height, width * bits / 8, bits, format, order, null)));
		Assert.That(result.AutoApply, Is.True);
	}


	/// <summary>
	/// Infer dimensions and effective bits independently of the container.
	/// </summary>
	[TestCase(320, 240, 8, false, ByteOrdering.LittleEndian)]
	[TestCase(320, 240, 10, false, ByteOrdering.LittleEndian)]
	[TestCase(240, 320, 12, false, ByteOrdering.BigEndian)]
	[TestCase(352, 232, 14, false, ByteOrdering.LittleEndian)]
	[TestCase(320, 240, 16, false, ByteOrdering.BigEndian)]
	[TestCase(320, 240, 10, true, ByteOrdering.LittleEndian)]
	[TestCase(320, 240, 12, true, ByteOrdering.BigEndian)]
	[TestCase(320, 240, 14, true, ByteOrdering.LittleEndian)]
	public void UnpackedTest(int width, int height, int bits, bool left, ByteOrdering order)
	{
		// serialize the frame in sensor order
		var samples = CreateSamples(width, height, bits);
		using var stream = new MemoryStream();
		foreach (var sample in samples)
		{
			var value = left ? sample << (16 - bits) : sample;
			if (bits > 8 && order == ByteOrdering.BigEndian)
				stream.WriteByte((byte)(value >> 8));
			stream.WriteByte((byte)value);
			if (bits > 8 && order == ByteOrdering.LittleEndian)
				stream.WriteByte((byte)(value >> 8));
		}

		// no name hints, including a contradictory parent folder
		var result = RawImageDetection.Detect(stream, Path.Combine("1920x1080_MIPI", "frame.raw"), CancellationToken.None).AsNonNull();
		var format = bits == 8 ? "Bayer_Pattern_8" : left ? "Bayer_Pattern_16_MSB" : "Bayer_Pattern_16";
		Assert.That(result.Candidates[0], Is.EqualTo(new RawImageDetection.Candidate(width, height, width * (bits == 8 ? 1 : 2), bits, format, order, null)));
		Assert.That(result.AutoApply, Is.True);
	}
}
