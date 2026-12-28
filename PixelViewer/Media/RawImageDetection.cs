using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Carina.PixelViewer.Media;

/// <summary>
/// Ranked layouts of one headerless RAW frame.
/// </summary>
sealed record RawImageDetection(IReadOnlyList<RawImageDetection.Candidate> Candidates, bool AutoApply, bool IsUncertain, int? ObservedWordBits)
{
	// Parameters consumed by the existing image renderers.
	public sealed record Candidate(int Width, int Height, int RowStride, int EffectiveBits, string FormatName,
		ByteOrdering ByteOrdering, BayerPattern? Pattern)
	{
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


	// Keep the viewer types at the UI boundary while sharing the actual scoring with the scanner.
	internal static RawImageDetection? Detect(Stream stream, string fileName, CancellationToken cancellationToken)
	{
		var result = global::Cis.Codecs.RawLayoutDetection.Detect(stream, fileName, cancellationToken);
		if (result is null)
			return null;
		return new(result.Candidates.Select(c => new Candidate(c.Width, c.Height, c.RowStride, c.EffectiveBits, c.FormatName,
			c.ByteOrdering == global::Cis.Codecs.RawLayoutDetection.ByteOrdering.LittleEndian ? ByteOrdering.LittleEndian : ByteOrdering.BigEndian,
			c.Pattern is null ? null : Enum.Parse<BayerPattern>(c.Pattern + "_2x2"))).ToArray(), result.AutoApply, result.IsUncertain, result.ObservedWordBits);
	}

	// Identify the headerless sources to probe after the file format parsers have declined them.
	internal static bool IsRawFile(string fileName) =>
		Path.GetExtension(fileName).ToUpperInvariant() is ".RAW" or ".RAW8" or ".RAW10" or ".RAW12" or ".RAW14"
			or ".RAW16" or ".RAW10P" or ".RAW12P" or ".RAW14P" or ".BAYER" or ".RGGB" or ".BGGR" or ".GBRG" or ".GRBG";
}
