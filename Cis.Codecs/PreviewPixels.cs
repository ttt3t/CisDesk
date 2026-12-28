using Cis.Core;
using ImageMagick;

namespace Cis.Codecs;

/// <summary>
/// Preview-only conversion. Measurement samples remain read-only.
/// </summary>
public static class PreviewPixels
{
	public static byte[] Bgra(Frame frame, int step, int plane, double gain, bool orient, CancellationToken ct, bool color = false, bool demosaic = false, bool nearest = false, bool grayscale = false)
	{
		var w = ((orient ? frame.DisplayWidth : frame.Width) + step - 1) / step;
		var h = ((orient ? frame.DisplayHeight : frame.Height) + step - 1) / step;
		var pixels = new byte[w * h * 4];
		var scale = 255 * gain / frame.FullScale;
		byte Show(int sample) => (byte)Math.Clamp(sample * scale + .5, 0, 255);
		for (var y = 0; y < h; ++y)
		{
			ct.ThrowIfCancellationRequested();
			for (var x = 0; x < w; ++x)
			{
				var (px, py) = orient ? frame.Source(x * step, y * step) : (x * step, y * step);
				var offset = 4 * (y * w + x);
				if (frame.Raw)
				{
					if (plane >= 0 && plane < 4)
					{
						var parity = plane ^ frame.Layout!.PhaseXor;
						px = Math.Min((px & ~1) | (parity & 1), frame.Width - 1);
						py = Math.Min((py & ~1) | (parity >> 1), frame.Height - 1);
					}
					var value = frame.Samples[py * frame.Width + px];
					if (plane >= 0 || !color && !demosaic)
					{
						// Native CFA gray has exactly one mapping for all four phases.
						var code = Show(value);
						pixels[offset] = code;
						pixels[offset + 1] = code;
						pixels[offset + 2] = code;
					}
					else
					{
						var phase = frame.Phase(px, py);
						var channel = phase switch { 0 => 0, 3 => 2, _ => 1 };
						if (!demosaic)
							pixels[offset + 2 - channel] = Show(value);
						else
						{
							var red = channel == 0 ? value : Interpolate(px, py, 0);
							var green = channel == 1 ? value : Interpolate(px, py, 1);
							var blue = channel == 2 ? value : Interpolate(px, py, 2);
							var gray = Show((int)Math.Round(.2126 * red + .7152 * green + .0722 * blue));
							pixels[offset] = color ? Show(blue) : gray;
							pixels[offset + 1] = color ? Show(green) : gray;
							pixels[offset + 2] = color ? Show(red) : gray;
						}
					}
					pixels[offset + 3] = 255;
				}
				else
				{
					var i = 4 * (py * frame.Width + px);
					for (var c = 0; c < 3; ++c)
						pixels[offset + c] = grayscale && plane < 0 ? Show((int)Math.Round(frame.Value(i / 4))) : Show(frame.Samples[i + (plane is >= 0 and < 3 ? plane : 2 - c)]);
					pixels[offset + 3] = (byte)(255L * frame.Samples[i + 3] / frame.FullScale);
				}
			}
		}
		return pixels;

		// The nearest available samples of a missing color are axial or diagonal in a Bayer cell.
		int Interpolate(int x, int y, int channel)
		{
			int sum = 0, n = 0;
			for (var yy = Math.Max(0, y - 1); yy <= Math.Min(frame.Height - 1, y + 1); ++yy)
			{
				for (var xx = Math.Max(0, x - 1); xx <= Math.Min(frame.Width - 1, x + 1); ++xx)
				{
					if ((frame.Phase(xx, yy) switch { 0 => 0, 3 => 2, _ => 1 }) != channel)
						continue;
					var code = frame.Samples[yy * frame.Width + xx];
					if (nearest)
						return code;
					sum += code;
					++n;
				}
			}
			return n == 0 ? 0 : (sum + n / 2) / n;
		}
	}

	public static void SaveOverlay(string path, Frame frame, IReadOnlyList<Defect> objects, CancellationToken ct)
	{
		var pixels = Bgra(frame, 1, -1, 1, false, ct);
		void Mark(int x, int y, int color)
		{
			if ((uint)x >= frame.Width || (uint)y >= frame.Height)
				return;
			var i = (y * frame.Width + x) * 4;
			pixels[i] = (byte)color;
			pixels[i + 1] = (byte)(color >> 8);
			pixels[i + 2] = (byte)(color >> 16);
			pixels[i + 3] = 255;
		}
		foreach (var d in objects)
		{
			if (d.Kind == "point")
			{
				if (d.Removed)
					continue;
				for (var j = -2; j <= 2; ++j)
				{
					if (d.Bright > 0)
					{
						Mark(d.X + j, d.Y, 0xff5252);
						Mark(d.X, d.Y + j, 0xff5252);
					}
					else
					{
						Mark(d.X + j, d.Y - 2, 0x26d1ff);
						Mark(d.X + j, d.Y + 2, 0x26d1ff);
						Mark(d.X - 2, d.Y + j, 0x26d1ff);
						Mark(d.X + 2, d.Y + j, 0x26d1ff);
					}
				}
				continue;
			}
			var color = d.Kind == "cluster" ? 0x24e6a2 : 0xffbc42;
			for (var x = d.X; x < d.X + d.Width; ++x)
			{
				Mark(x, d.Y, color);
				Mark(x, d.Y + d.Height - 1, color);
			}
			for (var y = d.Y; y < d.Y + d.Height; ++y)
			{
				Mark(d.X, y, color);
				Mark(d.X + d.Width - 1, y, color);
			}
		}
		using var image = new MagickImage();
		image.ReadPixels(pixels, new PixelReadSettings((uint)frame.Width, (uint)frame.Height, StorageType.Char, "BGRA"));
		image.Write(path, MagickFormat.Png);
	}
}
