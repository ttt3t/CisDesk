using Cis.Core;
using ImageMagick;
using System.Buffers;
using System.Buffers.Binary;

namespace Cis.Codecs;

/// <summary>
/// Strict frame reader. No display transform or padding recovery is applied.
/// </summary>
public static class FrameDecoder
{
	public static bool IsRaw(string path) => Path.GetExtension(path).ToLowerInvariant() is ".raw" or ".bin" or ".raw8" or ".raw10" or ".raw12" or ".raw14" or ".raw16" or ".bayer" or ".rggb" or ".grbg" or ".bggr" or ".gbrg";
	public static bool Supported(string path) => IsRaw(path) || Path.GetExtension(path).ToLowerInvariant() is ".jpeg" or ".jpg" or ".png" or "";

	public static string Probe(Stream stream, string path)
	{
		Span<byte> header = stackalloc byte[8];
		stream.Position = 0;
		var length = stream.ReadAtLeast(header, 8, false);
		stream.Position = 0;
		var png = length == 8 && header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
		var jpeg = length >= 3 && header[0] == 255 && header[1] == 216 && header[2] == 255;
		if (IsRaw(path))
			return png || jpeg ? "签名与 RAW 扩展名冲突" : length == 0 ? "空文件" : "";
		if (!Path.HasExtension(path))
			return png || jpeg ? "" : "未知签名";
		return (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ? png : jpeg) ? "" : "图像签名错误";
	}

	public static Frame Decode(Stream stream, string path, Layout? input, int frameIndex, CancellationToken ct)
	{
		// ordinary images retain stored orientation and native depth
		ct.ThrowIfCancellationRequested();
		var error = Probe(stream, path);
		if (error.Length > 0)
			throw new InvalidDataException(error);
		if (!IsRaw(path))
			return DecodeImage(stream, path, ct);
		var layout = input ?? throw new InvalidDataException("RAW 模板待确认");
		var frames = layout.ResolveFrames(stream.Length);
		if ((uint)frameIndex >= frames)
			throw new InvalidDataException("帧序号超出文件范围");
		stream.Position = layout.FrameStart(frameIndex);

		// never use padded bytes as neighboring pixels
		var data = GC.AllocateUninitializedArray<ushort>(checked(layout.Width * layout.Height));
		var row = ArrayPool<byte>.Shared.Rent(layout.RowStrideBytes);
		try
		{
			for (var y = 0; y < layout.Height; ++y)
			{
				ct.ThrowIfCancellationRequested();
				ReadRow(stream, layout, row, data.AsSpan(y * layout.Width, layout.Width));
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(row);
		}
		return new(layout.Width, layout.Height, layout.Bits, data, layout, Gray: layout.CfaAtFileOrigin == "UNKNOWN");
	}

	// Use exactly the same bit extraction and physical stride for the viewer, scanner and measurement paths.
	static void ReadRow(Stream stream, Layout layout, byte[] row, Span<ushort> dst)
	{
		var bits = layout.Bits;
		var shift = layout.LeftAligned ? 16 - bits : 0;
		var mask = (1 << bits) - 1;
		stream.ReadExactly(row.AsSpan(0, layout.RowStrideBytes));
		switch (layout.Format)
		{
			case "RAW8":
				for (var x = 0; x < dst.Length; ++x)
					dst[x] = row[x];
				break;
			case "MIPI_RAW10":
				for (int x = 0, k = 0; x < dst.Length; x += 4, k += 5)
				{
					for (var p = 0; p < 4; ++p)
						dst[x + p] = (ushort)((row[k + p] << 2) | ((row[k + 4] >> (2 * p)) & 3));
				}
				break;
			case "MIPI_RAW12":
				for (int x = 0, k = 0; x < dst.Length; x += 2, k += 3)
				{
					dst[x] = (ushort)((row[k] << 4) | (row[k + 2] & 15));
					dst[x + 1] = (ushort)((row[k + 1] << 4) | (row[k + 2] >> 4));
				}
				break;
			case "RAW16":
				for (var x = 0; x < dst.Length; ++x)
				{
					var pair = row.AsSpan(x * 2, 2);
					var value = layout.BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(pair) : BinaryPrimitives.ReadUInt16LittleEndian(pair);
					dst[x] = (ushort)((value >> shift) & mask);
				}
				break;
		}
	}

	/// <summary>
	/// Uncorrected whole-image DN and fractional saturation across all stored pixels and frames.
	/// </summary>
	public static (double Mean, double Saturation) MeasureBrightness(Stream stream, Layout layout, CancellationToken ct)
	{
		var frames = layout.ResolveFrames(stream.Length);
		var row = new byte[layout.RowStrideBytes];
		var pixels = new ushort[layout.Width];
		long sum = 0, saturated = 0;
		for (var k = 0; k < frames; ++k)
		{
			stream.Position = layout.FrameStart(k);
			for (var y = 0; y < layout.Height; ++y)
			{
				ct.ThrowIfCancellationRequested();
				ReadRow(stream, layout, row, pixels);
				foreach (var code in pixels)
				{
					sum += code;
					if (code >= layout.WhiteLevelDn)
						++saturated;
				}
			}
		}
		var total = (double)frames * layout.Width * layout.Height;
		return (sum / total, saturated / total);
	}

	// Probe the original PNG header because a Q16 image whose values are all small may still have a 16-bit source.
	static Frame DecodeImage(Stream stream, string path, CancellationToken ct)
	{
		var bits = 8;
		var gray = false;
		var png = stream.ReadByte() == 137;
		stream.Position = 0;
		if (png)
		{
			Span<byte> header = stackalloc byte[26];
			stream.ReadExactly(header);
			if (!header.Slice(12, 4).SequenceEqual("IHDR"u8))
				throw new InvalidDataException("PNG 缺少 IHDR");
			gray = header[25] is 0 or 4;
			bits = header[25] == 3 ? 8 : header[24];
			if (bits is not (8 or 16))
				throw new InvalidDataException("只支持 8/16 位 PNG 和调色板 PNG");
			stream.Position = 8;
			while (stream.Position < stream.Length)
			{
				ct.ThrowIfCancellationRequested();
				var chunk = header[..8];
				stream.ReadExactly(chunk);
				var size = BinaryPrimitives.ReadUInt32BigEndian(chunk);
				if (chunk[4..].SequenceEqual("acTL"u8))
					throw new InvalidDataException("APNG 未启用批量分析");
				stream.Position += (long)size + 4;
				if (stream.Position > stream.Length)
					throw new InvalidDataException("PNG 数据块截断");
				if (chunk[4..].SequenceEqual("IEND"u8))
					break;
			}
		}

		// inspect dimensions before decoding the image at full resolution
		stream.Position = 0;
		var info = new MagickImageInfo(stream);
		if ((long)info.Width * info.Height > 40000000 || info.Width > 65535 || info.Height > 65535)
			throw new InvalidDataException("图像超出 4000 万像素或单边 65535 像素限制");
		if (info.ColorSpace == ColorSpace.CMYK)
			throw new InvalidDataException("CMYK 图像未启用测量");
		stream.Position = 0;
		using var image = new MagickImage(stream, png ? MagickFormat.Png : MagickFormat.Jpeg);
		if (!png)
		{
			if (image.Depth != 8 || image.ColorSpace == ColorSpace.CMYK)
				throw new InvalidDataException("仅支持 8 位灰度或 RGB JPEG");
			gray = image.ColorSpace == ColorSpace.Gray;
		}
		using var pixels = image.GetPixels();
		var values = pixels.ToShortArray(PixelMapping.RGBA) ?? throw new InvalidDataException("图像没有有效像素");
		if (bits == 8)
		{
			for (var i = 0; i < values.Length; ++i)
				values[i] = (ushort)((values[i] + 128) / 257);
		}
		ct.ThrowIfCancellationRequested();
		var orientation = Math.Max(1, (int)image.Orientation);
		var space = $"{image.ColorSpace} · {(image.GetColorProfile() is null ? "无 ICC" : "含 ICC")} · 编码值";
		return new((int)image.Width, (int)image.Height, bits, values, null, orientation, gray, image.HasAlpha, space);
	}
}
