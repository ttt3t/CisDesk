namespace Cis.Core;

/// <summary>
/// Inspect one selected frame, using file coordinates. The plots are computed on demand.
/// </summary>
public sealed record Profiles(double[][] Rows, double[][] Columns, double[][] Histogram, int[] Quantiles)
{
	public static Profiles Build(Frame frame, Recipe recipe, AnalysisResult? result, CancellationToken ct)
	{
		var width = frame.Width;
		var height = frame.Height;
		var raw = frame.Raw;
		var count = raw ? 4 : 1;
		var layout = frame.Layout;
		var area = result?.Regions[0].Rect ?? (layout?.ActiveRectXYWH is { } rect ? Area.From(rect) : new Area(0, 0, width, height));
		var masks = recipe.Masks.Select(Area.From).ToArray();
		var skip = recipe.ExcludeDefectsFromStats && result is not null ? result.Details.Where(d => d.Kind == "point").Select(d => d.Y * width + d.X).ToHashSet() : null;
		if (skip is not null && result!.Metrics.SummaryOnly)
			throw new InvalidOperationException("仅摘要模式无法复原剔除掩膜");
		double[][] Arrays(int n) => Enumerable.Range(0, count).Select(_ => new double[n]).ToArray();
		var rows = Arrays(height);
		var cols = Arrays(width);
		var hist = Arrays(256);
		var rn = Arrays(height);
		var cn = Arrays(width);
		var values = new int[frame.FullScale + 1];
		var total = 0;
		for (var y = area.Y; y < area.Bottom; ++y)
		{
			ct.ThrowIfCancellationRequested();
			for (var x = area.X; x < area.Right; ++x)
			{
				var i = y * width + x;
				if (skip?.Contains(i) == true || (!raw && frame.HasAlpha && frame.Samples[4 * i + 3] < (recipe.Image.IncludePartialAlpha ? 1 : frame.FullScale)))
					continue;
				var invalid = false;
				foreach (var mask in masks)
				{
					if (mask.Contains(x, y))
					{
						invalid = true;
						break;
					}
				}
				if (invalid)
					continue;
				var phase = raw ? frame.Phase(x, y) : 0;
				var code = frame.Value(i);
				var value = raw ? code - layout!.BlackLevelDn[phase] : code;
				if (raw && recipe.ClipBlack)
					value = Math.Max(0, value);
				rows[phase][y] += value;
				cols[phase][x] += value;
				++rn[phase][y];
				++cn[phase][x];
				++hist[phase][(int)code >> (frame.Bits - 8)];
				++values[(int)Math.Round(code)];
				++total;
			}
		}
		for (var c = 0; c < count; ++c)
		{
			for (var y = 0; y < height; ++y)
				rows[c][y] = rn[c][y] == 0 ? double.NaN : rows[c][y] / rn[c][y];
			for (var x = 0; x < width; ++x)
				cols[c][x] = cn[c][x] == 0 ? double.NaN : cols[c][x] / cn[c][x];
		}
		int Quantile(double q)
		{
			var sum = 0;
			for (var i = 0; i < values.Length; ++i)
			{
				sum += values[i];
				if (sum >= q * total)
					return i;
			}
			return 0;
		}
		return new(rows, cols, hist, total == 0 ? [] : [ Quantile(.01), Quantile(.5), Quantile(.99) ]);
	}
}
