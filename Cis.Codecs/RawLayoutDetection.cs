using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;

using Cis.Core;

namespace Cis.Codecs;

/// <summary>
/// Ranked layouts of one headerless RAW frame.
/// </summary>
public sealed record RawLayoutDetection(IReadOnlyList<RawLayoutDetection.Candidate> Candidates, bool AutoApply, bool IsUncertain, int? ObservedWordBits)
{
	public enum ByteOrdering { LittleEndian, BigEndian }

	// Parameters consumed by the existing image renderers.
	public sealed record Candidate(int Width, int Height, int RowStride, int EffectiveBits, string FormatName,
		ByteOrdering ByteOrdering, string? Pattern)
	{
		// Batch measurement supports byte/word containers and standard MIPI RAW10/12 only.
		public Layout? AsLayout()
		{
			if (this.FormatName.EndsWith("_Packed", StringComparison.Ordinal) ||
				(this.FormatName.EndsWith("_MIPI", StringComparison.Ordinal) && (this.ByteOrdering != ByteOrdering.BigEndian || this.EffectiveBits == 14))
				|| (long)this.Width * this.Height > 40000000)
				return null;
			var format = this.FormatName.Contains("16") ? "RAW16" : this.EffectiveBits == 8 ? "RAW8" : $"MIPI_RAW{this.EffectiveBits}";
			return new Layout { Format = format, Width = this.Width, Height = this.Height, EffectiveBits = this.EffectiveBits,
				BigEndian = format == "RAW16" && this.ByteOrdering == ByteOrdering.BigEndian,
				LeftAligned = this.FormatName.EndsWith("_MSB", StringComparison.Ordinal), RowStrideBytes = this.RowStride,
				WhiteLevelDn = (1 << this.EffectiveBits) - 1, CfaAtFileOrigin = this.Pattern ?? "UNKNOWN" };
		}

		/// <summary>
		/// Compact description for the rendering parameters panel.
		/// </summary>
		public string Summary
		{
			get
			{
				var order = this.ByteOrdering == ByteOrdering.LittleEndian ? "LE" : "BE";
				var format = this.FormatName switch
				{
					"Bayer_Pattern_8" or "L8" => "8 bit",
					"Bayer_Pattern_16" or "L16" => $"{this.EffectiveBits}/16 {order}",
					"Bayer_Pattern_16_MSB" or "L16_MSB" => $"{this.EffectiveBits}/16 MSB {order}",
					_ when this.FormatName.EndsWith("_MIPI", StringComparison.Ordinal) => $"MIPI{this.EffectiveBits} {order}",
					_ => $"Packed{this.EffectiveBits} {order}",
				};
				return $"{this.Width} × {this.Height} · {format}";
			}
		}
	}


	// Read one sample in the same order as the corresponding renderer, without unpacking a whole frame.
	readonly record struct Encoding(int Bits, bool Mipi, ByteOrdering Order)
	{
		internal int Read(ReadOnlySpan<byte> row, int x)
		{
			// byte and word containers
			if (this.Bits == 8)
				return row[x];
			var little = this.Order == ByteOrdering.LittleEndian;
			if (this.Bits == 16)
			{
				var word = row[(x * 2)..];
				return little ? BinaryPrimitives.ReadUInt16LittleEndian(word) : BinaryPrimitives.ReadUInt16BigEndian(word);
			}

			// MIPI stores a byte per pixel followed by the shared extra bits
			if (this.Mipi)
			{
				var count = this.Bits == 12 ? 2 : 4;
				var group = row[(x / count * (count * this.Bits / 8))..];
				var position = x % count;
				var extra = (int)group[count];
				if (this.Bits == 14)
					extra |= (group[5] << 8) | (group[6] << 16);
				var n = this.Bits - 8;
				extra = (extra >> (position * n)) & ((1 << n) - 1);
				return little ? (extra << 8) | group[position] : (group[position] << n) | extra;
			}

			// continuous bit stream, starting at a byte boundary on each row
			var bit = x * this.Bits;
			var bytes = row[(bit >> 3)..];
			var shift = bit & 7;
			var third = shift + this.Bits > 16 ? bytes[2] : 0;
			var value = little
				? (bytes[0] | (bytes[1] << 8) | (third << 16)) >> shift
				: ((bytes[0] << 16) | (bytes[1] << 8) | third) >> (24 - shift - this.Bits);
			return value & ((1 << this.Bits) - 1);
		}
	}


	// Constants.
	const int BlockSize = 512 * 1024;
	const int FullScanLimit = 64 * 1024 * 1024;


	// Evaluate layouts off the UI thread. A name is a hint only if its dimensions fit the payload.
	public static RawLayoutDetection? Detect(Stream stream, string fileName, CancellationToken cancellationToken,
		IReadOnlySet<(int Width, int Height)>? sizes = null, bool useDirectory = false)
	{
		// use only the leaf name, ignoring dates, lot numbers and coordinates in the path
		var size = stream.Length;
		if (size is < 256 or > int.MaxValue)
			return null;
		var name = Path.GetFileName(fileName).ToUpperInvariant();
		var dimensions = Regex.Match(name, @"(?<!\d)W?(\d{2,5})\s*(?:[X×*]|[_-]?H)\s*(\d{2,5})(?!\d)");
		if (!dimensions.Success)
			dimensions = Regex.Match(name, @"(?<!\d)(\d{3,5})[_-](\d{3,5})(?!\d)");
		if (useDirectory && !dimensions.Success)
		{
			var path = Path.GetDirectoryName(fileName) ?? "";
			dimensions = Regex.Match(path, @"(?<!\d)(\d{2,5})\s*[xX×]\s*(\d{2,5})(?!\d)", RegexOptions.RightToLeft);
		}
		int.TryParse(dimensions.Groups[1].ValueSpan, out var namedWidth);
		int.TryParse(dimensions.Groups[2].ValueSpan, out var namedHeight);
		var depth = Regex.Match(name, @"(?:RAW|BAYER|MONO|MIPI|PACKED|BITS?|[LY])[_ -]?(8|10|12|14|16)(?!\d)|(?<!\d)(8|10|12|14|16)[_ -]?BIT");
		int.TryParse(depth.Groups[1].Success ? depth.Groups[1].ValueSpan : depth.Groups[2].ValueSpan, out var namedBits);
		var packed = Regex.IsMatch(name, @"(?<!UN)PACKED|RAW(10|12|14)P");
		var mipi = name.Contains("MIPI");
		var mono = Regex.IsMatch(name, @"MONO|GR[AE]Y|(?:^|[_.-])[LY](?:8|16)(?!\d)");
		var endian = Regex.Match(name, @"(?:^|[^A-Z])(LE|BE)(?![A-Z])").Groups[1].Value;
		string? pattern = Regex.Match(name, "RGGB|GRBG|GBRG|BGGR").Value switch
		{
			"RGGB" => "RGGB",
			"GRBG" => "GRBG",
			"GBRG" => "GBRG",
			"BGGR" => "BGGR",
			_ => null,
		};

		// keep a few complete runs of rows, including the center of the sensor
		var blocks = new List<(int Offset, byte[] Data)>();
		var count = size <= 3 * BlockSize ? 1 : 3;
		var length = count == 1 ? (int)size : BlockSize;
		for (var i = 0; i < count; ++i)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var offset = (int)((size - length) * i / 2) & ~1;
			stream.Position = offset;
			var data = new byte[length];
			stream.ReadExactly(data);
			blocks.Add((offset, data));
		}

		// a dark frame can have just a few saturated pixels anywhere in the file
		var mask = 0;
		var namedStride = namedHeight >= 16 && size % namedHeight == 0 ? (int)(size / namedHeight) : 0;
		var skipPadding = namedWidth >= 16 && namedStride > namedWidth * 2 && FitsRow(namedWidth * 2, namedStride);
		void IncludeWords(ReadOnlySpan<byte> data, int offset)
		{
			// exclude arbitrary padding bytes from the bit mask of a named, padded frame
			while (data.Length > 1)
			{
				var column = skipPadding ? offset % namedStride : 0;
				var length = skipPadding ? Math.Min(data.Length, namedStride - column) : data.Length;
				var active = skipPadding ? Math.Min(length, namedWidth * 2 - column) : length;
				for (var i = 0; i < active - 1; i += 2)
					mask |= BinaryPrimitives.ReadUInt16LittleEndian(data[i..]);
				offset += length;
				data = data[length..];
			}
		}
		foreach (var block in blocks)
			IncludeWords(block.Data, block.Offset);
		if (count > 1 && size <= FullScanLimit && (size & 1) == 0 && mask != 0xffff)
		{
			var buffer = new byte[128 * 1024];
			for (var i = 0; i < blocks.Count - 1; ++i)
			{
				stream.Position = blocks[i].Offset + length;
				while (stream.Position < blocks[i + 1].Offset && mask != 0xffff)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var slice = buffer.AsSpan(0, (int)Math.Min(buffer.Length, blocks[i + 1].Offset - stream.Position));
					var offset = (int)stream.Position;
					stream.ReadExactly(slice);
					IncludeWords(slice, offset);
				}
			}
		}

		// enumerate only exact frame sizes, including row padding when the active dimensions are known
		var ranked = new List<(Candidate Layout, double Score, bool HasEvidence, int? ObservedBits)>();
		for (var height = 16; height <= Math.Min(65535, size / 16); ++height)
		{
			if (size % height != 0)
				continue;
			cancellationToken.ThrowIfCancellationRequested();
			var stride = (int)(size / height);
			if (stride > 2 * 65535 + 255)
				continue;
			for (var bits = 8; bits <= 16; bits += 2)
			{
				// accept up to one alignment unit of padding
				var width = stride * 8 / bits;
				var activeBytes = (namedWidth * bits + 7) / 8;
				var named = height == namedHeight && namedWidth is >= 16 and <= 65535
					&& FitsRow(activeBytes, stride);
				if (named)
					width = namedWidth;
				else if (width * bits != stride * 8 || width < height / 4.0 || width > height * 4)
					continue;
				if (width is < 16 or > 65535)
					continue;

				// favor regular sensor shapes slightly, so neighboring rows still dominate on textured images
				var ratio = (double)Math.Max(width, height) / Math.Min(width, height);
				var standard = Math.Abs(ratio - 4.0 / 3) < 0.01 || Math.Abs(ratio - 16.0 / 9) < 0.01
					|| Math.Abs(ratio - 1.5) < 0.01 || ratio == 1;
				var known = sizes?.Contains((width, height)) == true;
				var geometry = (known ? 1.45 : 0) + (named ? (activeBytes == stride ? 11 : 10) : 0) + (standard ? 0.8 : 0) + (width >= height ? 0.18 : 0)
					+ ((width | height) % 8 == 0 ? 0.12 : 0);
				var isPacked = bits is > 8 and < 16;
				var groupSize = bits == 12 ? 2 : 4;
				var modes = bits == 8 ? 1 : isPacked && width % groupSize == 0 && height % groupSize == 0 ? 4 : 2;
				for (var mode = 0; mode < modes; ++mode)
				{
					// estimate the active end of each word and round up to a common sensor depth
					var order = mode % 2 == 0 ? ByteOrdering.LittleEndian : ByteOrdering.BigEndian;
					var encoding = new Encoding(bits, mode >= 2, order);
					var word = order == ByteOrdering.LittleEndian ? (uint)mask : BinaryPrimitives.ReverseEndianness((ushort)mask);
					var trailing = BitOperations.TrailingZeroCount(word);
					var wordBits = 32 - BitOperations.LeadingZeroCount(word);
					var left = bits == 16 && trailing is >= 2 and < 8 && (16 - trailing <= wordBits || name.Contains("MSB"));
					var used = left ? 16 - trailing : wordBits;
					var effectiveBits = bits == 16 ? Math.Max(10, (used + 1) & ~1) : bits;
					if (bits == 16 && namedBits is >= 10 and < 16 && namedBits >= used)
						effectiveBits = namedBits;

					// compare same-color neighbors two pixels and two rows away against distant samples
					var (horizontal, vertical) = MeasureContinuity(blocks, width, stride, encoding);
					var paddedWord = bits == 16 && effectiveBits < 16 && word != 0;
					var score = geometry + 2.5 * horizontal + 4 * vertical;
					if (paddedWord)
						score += effectiveBits <= 12 ? 5 : 3;
					if (namedBits == effectiveBits || (namedBits == 16 && bits == 16))
						score += 1.5;
					if ((mipi && encoding.Mipi) || (packed && isPacked && !encoding.Mipi))
						score += 1.2;
					if (endian == (order == ByteOrdering.LittleEndian ? "LE" : "BE"))
						score += 0.6;
					if (encoding.Mipi && order == ByteOrdering.BigEndian)
						score += 0.1;

					// bind to a renderer by its stable name on the application thread
					var format = bits switch
					{
						8 => mono ? "L8" : "Bayer_Pattern_8",
						16 => (mono ? "L16" : "Bayer_Pattern_16") + (left ? "_MSB" : ""),
						_ => $"Bayer_Pattern_{bits}_" + (encoding.Mipi ? "MIPI" : "Packed"),
					};
					var evidence = named || (known && (bits == 8 || paddedWord)) || (standard && (paddedWord || namedBits == bits))
						|| (vertical > 0.15 && (horizontal > 0.1 || paddedWord));
					var layout = new Candidate(width, height, stride, effectiveBits, format, order, pattern);
					var observed = left ? Math.Max(0, wordBits - (16 - effectiveBits)) : wordBits;
					ranked.Add((layout, score, evidence, bits == 16 ? observed : null));
				}
			}
		}

		// avoid automatically choosing among indistinguishable layouts
		if (ranked.Count == 0)
			return null;
		var best = ranked.OrderByDescending(it => it.Score).Take(5).ToArray();
		var margin = best.Length > 1 ? best[0].Score - best[1].Score : double.PositiveInfinity;
		var flat = blocks.All(it => it.Data.AsSpan(2).SequenceEqual(it.Data.AsSpan(0, it.Data.Length - 2)));
		var first = best[0].Layout;
		var declared = namedWidth == first.Width && namedHeight == first.Height;
		var autoApply = best[0].HasEvidence && margin > 0.05 && (!flat || (namedBits > 0 && declared)
			|| (sizes?.Contains((first.Width,first.Height)) == true && mask != 0 && first.EffectiveBits < 16));
		var uncertain = flat || !autoApply || margin < 0.4 || best[0].ObservedBits < best[0].Layout.EffectiveBits;
		return new(best.Select(it => it.Layout).ToArray(), autoApply, uncertain, best[0].ObservedBits);
	}


	// A padded row must reach the next 4, 8, 16, ... or 256 byte alignment boundary.
	static bool FitsRow(int activeBytes, int stride)
	{
		var padding = stride - activeBytes;
		return padding == 0 || (padding is > 0 and < 256 && stride % 4 == 0 && padding < (stride & -stride));
	}


	// Normalize the local differences by the contrast of each candidate so a smaller numeric range gets no advantage.
	static (double Horizontal, double Vertical) MeasureContinuity(List<(int Offset, byte[] Data)> blocks, int width, int stride, Encoding encoding)
	{
		// sample reproducibly without locking onto a repeating packing group or a particular Bayer phase
		var random = new Random(42);
		double horizontal = 0;
		double vertical = 0;
		double distant = 0;
		foreach (var (offset, data) in blocks)
		{
			var start = (stride - offset % stride) % stride;
			var rows = (data.Length - start) / stride;
			if (rows < 3)
				continue;
			var samples = encoding.Bits == 16 ? 4096 : 1024;
			for (var i = 0; i < samples; ++i)
			{
				// keep column parity but mix row phases so a wrong width cannot inflate the reference contrast of a Bayer image
				var x = random.Next(width - 2);
				var y = random.Next(rows - 2);
				var otherX = random.Next(width / 2) * 2 + (x & 1);
				var otherY = random.Next(rows);
				var row = data.AsSpan(start + y * stride, stride);
				var below = data.AsSpan(start + (y + 2) * stride, stride);
				var other = data.AsSpan(start + otherY * stride, stride);

				// reduce the influence of isolated hot pixels in dark frames
				var value = encoding.Read(row, x);
				horizontal += Math.Sqrt(Math.Abs(value - encoding.Read(row, x + 2)));
				vertical += Math.Sqrt(Math.Abs(value - encoding.Read(below, x)));
				distant += Math.Sqrt(Math.Abs(value - encoding.Read(other, otherX)));
			}
		}

		// no spatial information in a uniform image
		if (distant == 0)
			return (0, 0);
		return (Math.Max(0, 1 - horizontal / distant), Math.Max(0, 1 - vertical / distant));
	}
}
