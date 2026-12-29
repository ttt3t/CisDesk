namespace Cis.Core;

public static partial class Analyzer
{
	// All automatic color cells are rounded inward to whole Bayer tiles, in file coordinates.
	public static IEnumerable<(string Name, Area Rect)> ColorAreas(EffectiveTestSettings context)
	{
		var a = context.Area;
		var settings = context.Settings;
		static Area Tile(int x, int y, int w, int h)
		{
			var left = (x + 1) & ~1;
			var top = (y + 1) & ~1;
			return new(left, top, Math.Max(0, ((x + w) & ~1) - left), Math.Max(0, ((y + h) & ~1) - top));
		}
		var cw = (int)Math.Round(a.Width * settings.CenterFraction);
		var ch = (int)Math.Round(a.Height * settings.CenterFraction);
		yield return ("Center", Tile(a.X + (a.Width-cw)/2, a.Y + (a.Height-ch)/2, cw,ch));
		var w = (int)Math.Round(a.Width * settings.CornerFraction);
		var h = (int)Math.Round(a.Height * settings.CornerFraction);
		var inset = settings.InsetPx;
		var valid = w + inset <= a.Width && h + inset <= a.Height;
		foreach (var name in Corner.Names)
		{
			var x = name[1] == 'L' ? a.X + inset : a.Right - w - inset;
			var y = name[0] == 'T' ? a.Y + inset : a.Bottom - h - inset;
			yield return (name, valid ? Tile(x,y,w,h) : new Area(0,0,0,0));
		}
		var n = settings.Grid;
		for (var j = 0; j < n; ++j)
		{
			for (var i = 0; i < n; ++i)
			{
				var x = a.Width * i / n;
				var y = a.Height * j / n;
				yield return ($"G{j+1}.{i+1}", Tile(a.X+x,a.Y+y,a.Width*(i+1)/n-x,a.Height*(j+1)/n-y));
			}
		}
	}

	static RegionStats[] MeasureRegions(Frame frame, Recipe plan, string id, EffectiveTestSettings effective,
		Func<int,int,bool> exclude, CancellationToken ct)
	{
		var item = effective.Settings;
		var white = frame.Layout!.WhiteLevelDn;
		RegionStats Measure(string name, Area rect)
		{
			var acc = new Moments[4];
			var all = new Moments();
			for (var y = rect.Y; y < rect.Bottom; ++y)
			{
				ct.ThrowIfCancellationRequested();
				for (var x = rect.X; x < rect.Right; ++x)
				{
					var raw = frame.Samples[y * frame.Width + x];
					if (item.ExcludeSaturated && raw >= white || exclude(x,y))
						continue;
					var skip = false;
					foreach (var mask in effective.Masks)
					{
						if (mask.Contains(x,y))
						{
							skip = true;
							break;
						}
					}
					if (skip)
						continue;
					var phase = frame.Phase(x,y);
					var v = effective.Correct(raw, phase);
					acc[phase].Add(v, raw <= effective.Black[phase], raw >= white);
					all.Add(v, raw <= effective.Black[phase], raw >= white);
				}
			}
			var channels = new List<ChannelStats>();
			for (var i = 0; i < 4; ++i)
			{
				if (acc[i].Count > 0)
					channels.Add(acc[i].Finish(Phases[i]));
			}
			if (all.Count > 0)
				channels.Add(all.Finish("All"));
			var valid = channels.Count == 5;
			var g = item.Green == "weighted" && valid
				? (acc[1].Mean * acc[1].Count + acc[2].Mean * acc[2].Count) / (acc[1].Count + acc[2].Count)
				: (acc[1].Mean + acc[2].Mean) / 2;
			var green = valid && g > 0 && g >= item.MinimumSignal;
			var gb = valid && acc[2].Mean > 0 && acc[2].Mean >= item.MinimumSignal;
			var error = all.Count == 0 ? "无有效像素" : id == "statistics"
				? channels.Any(c => c.Channel == item.Channel) ? "" : "指定通道无有效像素"
				: !valid ? "缺少 Bayer 相位" : !green || id == "ratio" && !gb ? "绿色参考信号不足" : "";
			return new RegionStats(name, rect, channels.ToArray(), green ? acc[0].Mean/g : null, green ? acc[3].Mean/g : null,
				gb ? acc[1].Mean/acc[2].Mean : null) { TestId = id, Error = error };
		}
		if (id == "colorShading")
			return RegionStats.Normalize(ColorAreas(effective).Select(pair => Measure(pair.Name,pair.Rect)).ToArray());
		if (id == "ratio")
			return [ Measure("Ratio", effective.Area) ];
		var regions = new List<RegionStats> { Measure("All", effective.Area) };
		for (var i = 0; i < plan.Regions.Length; ++i)
			regions.Add(Measure($"ROI{i+1}", Area.From(plan.Regions[i]).Inside(effective.Area)));
		return regions.ToArray();
	}
}
