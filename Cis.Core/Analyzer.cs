namespace Cis.Core;

/// <summary>
/// Scalar reference implementation. Each frame owns its buffers and may run independently.
/// </summary>
public static partial class Analyzer
{
	// Running population variance, including negative black-corrected samples.
	struct Moments
	{
		internal int Black;
		internal int Count;
		internal double Max;
		internal double Mean;
		internal double Min;
		internal int Saturated;
		double m2;

		internal void Add(double value, bool black, bool saturated)
		{
			++this.Count;
			this.Min = this.Count == 1 ? value : Math.Min(this.Min, value);
			this.Max = this.Count == 1 ? value : Math.Max(this.Max, value);
			var d = value - this.Mean;
			this.Mean += d / this.Count;
			this.m2 += d * (value - this.Mean);
			if (black)
				++this.Black;
			if (saturated)
				++this.Saturated;
		}

		internal ChannelStats Finish(string name) => new(name, this.Count, this.Mean,
			Math.Sqrt(Math.Max(0, this.m2 / this.Count)), this.Min, this.Max, this.Black, this.Saturated);
	}

	// One longest contiguous run in physical file coordinates.
	struct Run
	{
		internal int Count;
		internal int Longest;
		internal int Start;
		int current;

		internal void Add(int position, bool hit)
		{
			if (!hit)
			{
				this.current = 0;
				return;
			}
			++this.Count;
			++this.current;
			if (this.current <= this.Longest)
				return;
			this.Longest = this.current;
			this.Start = position + 1 - this.current;
		}
	}

	const int DetailLimit = 150000;
	static readonly string[] Phases = [ "R", "Gr", "Gb", "B" ];
	static readonly string[] Channels = [ "R", "G", "B", "Y" ];

	sealed record Plane(Area Rect, int Masked, int Valid, int Count, sbyte[] Flags, List<Defect> Points, List<string> Errors, double[] Values);

	// Legacy and independent detectors share the exact same neighborhood code.
	static Plane Detect(Frame frame, Recipe recipe, CancellationToken ct, bool excludeSaturated = false, bool keepValues = false)
	{
		// physical region, phase origin and scene-specific settings
		var width = frame.Width;
		var height = frame.Height;
		var bounds = new Area(0, 0, width, height);
		var layout = frame.Layout;
		var raw = frame.Raw;
		var active = layout?.ActiveRectXYWH is { } a ? Area.From(a) : bounds;
		if (recipe.TestRect is { } selection)
			active = active.Intersect(Area.From(selection).Inside(bounds));
		var d = raw ? recipe.Detection : recipe.Image.Detection;
		var detect = raw ? recipe.Scene != "unknown" : recipe.Image.Screen;
		var dark = raw && recipe.Scene == "dark";
		var border = detect ? d.BorderPx : 0;
		if (border * 2 >= Math.Min(active.Width, active.Height))
			throw new InvalidDataException("边缘排除后没有检测区域");
		active = new(active.X + border, active.Y + border, active.Width - border * 2, active.Height - border * 2);
		var phaseXor = layout?.PhaseXor ?? 0;
		var white = layout?.WhiteLevelDn ?? frame.FullScale;
		var samples = frame.Samples;
		var length = width * height;
		var masks = recipe.Masks.Select(rect => Area.From(rect).Inside(bounds)).ToArray();
		var values = new double[length];
		var flags = new sbyte[length];
		var masked = 0;
		var validCount = 0;
		var candidates = 0;
		var points = new List<Defect>();
		var errors = new List<string>();
		var total = active.Width * active.Height;
		int Phase(int x, int y) => ((y & 1) * 2 + (x & 1)) ^ phaseXor;

		// flags: -2 masked, -3 insufficient neighbors, 0 normal, +/-1 candidate, 3 removed, 4 visited
		for (var y = active.Y; y < active.Bottom; ++y)
		{
			ct.ThrowIfCancellationRequested();
			foreach (var mask in masks)
			{
				if (y >= mask.Y && y < mask.Bottom)
					flags.AsSpan(y * width + mask.X, mask.Width).Fill(-2);
			}
			for (var x = active.X; x < active.Right; ++x)
			{
				var i = y * width + x;
				if (flags[i] == -2 || excludeSaturated && raw && samples[i] >= white || (!raw && frame.HasAlpha && samples[4 * i + 3] < (recipe.Image.IncludePartialAlpha ? 1 : white)))
				{
					flags[i] = -2;
					++masked;
					continue;
				}
				var value = raw ? samples[i] - layout!.BlackLevelDn[Phase(x, y)] : frame.Value(i);
				values[i] = recipe.ClipBlack && raw ? Math.Max(value, 0) : value;
			}
		}

		// test all neighbors against the original plane, never against a repaired or demosaiced image
		if (detect)
		{
			var step = raw ? 2 : 1;
			var radius = d.NeighborRadiusInPhasePlane * step;
			Span<double> neighbors = stackalloc double[288];
			var percent = !raw ? recipe.Image.DifferencePercent * white / 100 : null;
			var edge = !raw ? recipe.Image.EdgeLimitPercent * white / 100 : null;
			// On uniform areas a median inside the local min/max cannot possibly cross either absolute threshold.
			var simple = !excludeSaturated && masks.Length == 0 && !frame.HasAlpha && !d.ExcludeSaturatedReferences && !edge.HasValue
				&& d.BrightByChannel is null && d.DarkByChannel is null;
			var absolute = Math.Min(percent ?? d.BrightDn, percent ?? d.DarkDn);
			for (var y = active.Y; y < active.Bottom; ++y)
			{
				ct.ThrowIfCancellationRequested();
				var top = Math.Max(active.Y + (y - active.Y) % step, y - radius);
				var bottom = Math.Min(active.Bottom - 1, y + radius);
				for (var x = active.X; x < active.Right; ++x)
				{
					var i = y * width + x;
					if (flags[i] == -2)
						continue;
					var left = Math.Max(active.X + (x - active.X) % step, x - radius);
					var right = Math.Min(active.Right - 1, x + radius);
					if (simple && !(dark && values[i] >= d.HotDn)
						&& ((right - left) / step + 1) * ((bottom - top) / step + 1) > d.MinNeighbors)
					{
						var uniform = true;
						var center = values[i];
						for (var yy = top; yy <= bottom && uniform; yy += step)
						{
							var start = yy * width;
							for (var xx = left; xx <= right; xx += step)
							{
								if (Math.Abs(values[start + xx] - center) < absolute)
									continue;
								uniform = false;
								break;
							}
						}
						if (uniform)
						{
							++validCount;
							continue;
						}
					}
					var n = 0;
					for (var yy = top; yy <= bottom; yy += step)
					{
						for (var xx = left; xx <= right; xx += step)
						{
							var j = yy * width + xx;
							if (j == i || flags[j] == -2 || (d.ExcludeSaturatedReferences && frame.Value(j) >= white))
								continue;
							neighbors[n] = values[j];
							++n;
						}
					}
					if (n < d.MinNeighbors)
					{
						flags[i] = -3;
						continue;
					}
					neighbors[..n].Sort();
					if (edge.HasValue && neighbors[n - 1] - neighbors[0] > edge.Value)
					{
						flags[i] = -3;
						continue;
					}
					++validCount;
					var median = (neighbors[n / 2] + neighbors[(n - 1) / 2]) / 2;
					var diff = values[i] - median;
					var phase = Phase(x, y);
					var plus = percent ?? (raw ? d.BrightByChannel?[phase] : null) ?? d.BrightDn;
					var minus = percent ?? (raw ? d.DarkByChannel?[phase] : null) ?? d.DarkDn;
					if (d.RelativeEnabled && median >= d.RelativeFloor)
					{
						plus = Math.Max(plus, median * d.RelativeFraction);
						minus = Math.Max(minus, median * d.RelativeFraction);
					}
					var hot = dark && values[i] >= d.HotDn;
					var sign = hot || diff >= plus ? 1 : !dark && diff <= -minus ? -1 : 0;
					if (sign == 0)
						continue;
					flags[i] = (sbyte)sign;
					++candidates;
					if (candidates <= DetailLimit)
					{
						points.Add(new("point", x, y, 1, 1, 1, Bright: sign > 0 ? 1 : 0, Phase: raw ? Phases[phase] : "Y",
							Raw: frame.Value(i), Value: values[i], Reference: median, Delta: diff,
							Threshold: hot ? d.HotDn : sign > 0 ? plus : -minus, Reason: hot ? "暗场热点" : sign > 0 ? "亮" : "暗"));
					}
				}
			}
			if (validCount == 0 || validCount < (total - masked) * d.MinValidFraction)
				errors.Add($"可检测像素不足 {validCount}/{total - masked}");

		}

		return new(active, masked, validCount, candidates, flags, points, errors, keepValues ? values : []);
	}

	public static AnalysisResult Analyze(Frame frame, Recipe recipe, CancellationToken ct, AnalysisResult? previous = null, Action<string>? reused = null)
	{
		if (frame.Raw && recipe.Tests is not null)
			return AnalyzeTests(frame, recipe, ct, previous, reused);

		var (active, masked, validCount, candidates, flags, points, errors, values) = Detect(frame, recipe, ct, keepValues: true);
		var lines = new List<Defect>();
		var width = frame.Width;
		var height = frame.Height;
		var layout = frame.Layout;
		var raw = frame.Raw;
		var white = layout?.WhiteLevelDn ?? frame.FullScale;
		var samples = frame.Samples;
		var total = active.Width * active.Height;
		var phaseXor = layout?.PhaseXor ?? 0;
		int Phase(int x, int y) => ((y & 1) * 2 + (x & 1)) ^ phaseXor;
		var d = raw ? recipe.Detection : recipe.Image.Detection;
		var detect = raw ? recipe.Scene != "unknown" : recipe.Image.Screen;
		// classify the mask before measuring optional defect-excluded regions
		var counts = Classify(width, height, active, raw, phaseXor, d, detect, candidates, flags, points, lines, errors, ct);

		// statistics share the same corrected samples and mask, independent of detector thresholds by default
		RegionStats Measure(string name, Area rect)
		{
			var acc = new Moments[4];
			var joint = new Moments();
			for (var y = rect.Y; y < rect.Bottom; ++y)
			{
				ct.ThrowIfCancellationRequested();
				for (var x = rect.X; x < rect.Right; ++x)
				{
					var i = y * width + x;
					if (flags[i] == -2 || (recipe.ExcludeDefectsFromStats && flags[i] is 3 or 4))
						continue;
					if (raw)
					{
						var ph = Phase(x, y);
						acc[ph].Add(values[i], samples[i] <= layout!.BlackLevelDn[ph], samples[i] >= white);
						joint.Add(values[i], samples[i] <= layout.BlackLevelDn[ph], samples[i] >= white);
					}
					else
					{
						if (!frame.Gray)
						{
							for (var c = 0; c < 3; ++c)
							{
								var code = samples[4 * i + c];
								acc[c].Add(code, code == 0, code >= white);
							}
						}
						joint.Add(values[i], values[i] <= 0, values[i] >= white);
					}
				}
			}
			var stats = new List<ChannelStats>();
			for (var c = 0; c < acc.Length; ++c)
			{
				if (acc[c].Count > 0)
					stats.Add(acc[c].Finish(raw ? Phases[c] : Channels[c]));
			}
			if (joint.Count > 0)
				stats.Add(joint.Finish(raw ? "All" : "Y"));
			var g = (acc[1].Mean + acc[2].Mean) / 2;
			var greens = raw && acc[1].Count > 0 && acc[2].Count > 0;
			return new(name, rect, stats.ToArray(),
				greens && g > 0 && acc[0].Count > 0 ? acc[0].Mean / g : null,
				greens && g > 0 && acc[3].Count > 0 ? acc[3].Mean / g : null,
				greens && acc[2].Mean > 0 ? acc[1].Mean / acc[2].Mean : null);
		}

		// round automatic regions inward to complete Bayer cells
		var full = Measure("All", active);
		var regions = new List<RegionStats> { full };
		void AddRegion(string name, int x, int y, int w, int h)
		{
			if (raw)
			{
				w = ((x + w) & ~1) - ((x + 1) & ~1);
				h = ((y + h) & ~1) - ((y + 1) & ~1);
				x = (x + 1) & ~1;
				y = (y + 1) & ~1;
			}
			if (w > 0 && h > 0)
				regions.Add(Measure(name, new(x, y, w, h)));
		}
		var rw = (int)Math.Round(active.Width * recipe.CenterFraction);
		var rh = (int)Math.Round(active.Height * recipe.CenterFraction);
		AddRegion("Center", active.X + (active.Width - rw) / 2, active.Y + (active.Height - rh) / 2, rw, rh);
		AddRegion("TL", active.X, active.Y, rw, rh);
		AddRegion("TR", active.Right - rw, active.Y, rw, rh);
		AddRegion("BL", active.X, active.Bottom - rh, rw, rh);
		AddRegion("BR", active.Right - rw, active.Bottom - rh, rw, rh);
		var grid = recipe.Grid;
		for (var j = 0; j < grid; ++j)
		{
			for (var i = 0; i < grid; ++i)
			{
				var x = active.Width * i / grid;
				var y = active.Height * j / grid;
				AddRegion($"G{j + 1}.{i + 1}", active.X + x, active.Y + y,
					active.Width * (i + 1) / grid - x, active.Height * (j + 1) / grid - y);
			}
		}
		for (var i = 0; i < recipe.Regions.Length; ++i)
			regions.Add(Measure($"ROI{i + 1}", Area.From(recipe.Regions[i]).Inside(active)));

		// preserve null metrics when a detector was not run or eligibility was incomplete
		var joint = full.Channels.LastOrDefault();
		if (joint is null)
			errors.Add("没有有效统计像素");
		var metrics = counts with
		{
			Bits = frame.Bits, Orientation = frame.Orientation, Space = frame.Space,
			Error = string.Join("，", errors), Total = total, Masked = masked, Detectable = detect ? validCount : null,
			Mean = joint?.Mean, Sdv = joint?.Sdv, Channels = full.Channels, Rg = full.Rg, Bg = full.Bg, GrGb = full.GrGb,
			Saturation = joint is null ? null : (double)joint.Saturated / joint.Count,
			BlackFraction = joint is null ? null : (double)joint.Black / joint.Count,
		};
		if (!raw)
			return new(metrics,regions,lines);
		var normalized = RegionStats.Normalize(regions);
		return new(metrics with { Corners = Corner.From(normalized) }, normalized, lines);
	}


	// Reclassify a complete pre-line candidate list without decoding or estimating the same backgrounds again.
	public static AnalysisResult? Reclassify(AnalysisResult source, Recipe old, Recipe next, CancellationToken ct)
	{
		var metrics = source.Metrics;
		if (old.Tests is not null || next.Tests is not null || !metrics.Raw || metrics.Error.Length != 0 || metrics.SummaryOnly || metrics.Detectable != metrics.Total
			|| metrics.Masked != 0 || next.ExcludeDefectsFromStats || old.Scene != "flat")
			return null;

		// A lower threshold, channel override, changed mask or incomplete eligibility requires new evidence.
		var a = old.Detection;
		var b = next.Detection;
		var samePointRule = b.BrightDn == a.BrightDn && b.DarkDn == a.DarkDn;
		if (!samePointRule && (b.BrightDn < a.BrightDn || b.DarkDn < a.DarkDn || a.BrightByChannel is not null
			|| a.DarkByChannel is not null || a.RelativeEnabled))
			return null;
		var comparable = next with { Detection = b with { BrightDn = a.BrightDn, DarkDn = a.DarkDn, Line = a.Line, Column = a.Column, Cluster = a.Cluster } };
		if (old.MeasurementKey(true) != comparable.MeasurementKey(true))
			return null;

		// Restore line pixels too, so that a disappearing line can turn into a cluster.
		var points = new List<Defect>();
		var flags = new sbyte[metrics.Width * metrics.Height];
		foreach (var p in source.Details)
		{
			if (p.Kind != "point")
				continue;
			var threshold = samePointRule ? p.Threshold : p.Bright == 1 ? b.BrightDn : -b.DarkDn;
			if (!samePointRule && (p.Bright == 1 ? p.Delta < threshold : p.Delta > threshold))
				continue;
			flags[p.Y * metrics.Width + p.X] = (sbyte)(p.Bright == 1 ? 1 : -1);
			points.Add(p with { Removed = false, Cluster = 0, Threshold = threshold });
		}
		var errors = new List<string>();
		var objects = new List<Defect>();
		var counts = Classify(metrics.Width, metrics.Height, source.Regions[0].Rect, true, next.Input!.PhaseXor,
			b, true, points.Count, flags, points, objects, errors, ct);
		var updated = counts with
		{
			Corners = metrics.Corners, Bits = metrics.Bits, Error = string.Join("，", errors), Total = metrics.Total, Detectable = metrics.Detectable,
			Mean = metrics.Mean, Sdv = metrics.Sdv, Channels = metrics.Channels,
			Rg = metrics.Rg, Bg = metrics.Bg, GrGb = metrics.GrGb, Saturation = metrics.Saturation, BlackFraction = metrics.BlackFraction,
		};
		return new(updated, source.Regions, objects);
	}


	// Line and connected component classification is shared by full analysis and cached parameter changes.
	static Measurement Classify(int width, int height, Area active, bool raw, int phaseXor, Detection d, bool detect, int candidates,
		sbyte[] flags, List<Defect> points, List<Defect> lines, List<string> errors, CancellationToken ct, bool onlyLines = false, IReadOnlyList<Defect>? knownLines = null)
	{
		int Phase(int x, int y) => ((y & 1) * 2 + (x & 1)) ^ phaseXor;
		var rows = 0;
		var columns = 0;
		var removed = 0;
		var bright = 0;
		var isolated = 0;
		var unclustered = 0;
		var clusters = 0;
		var largest = 0;
		var longest = 0;
		var columnRules = d.Column ?? d.Line;
		if (!detect)
			return new() { Raw = raw, Width = width, Height = height, Bits = 0 };

		// compute both axes on the same untouched mask, including intersection pixels
		var badRows = new bool[height];
		var badColumns = new bool[width];
		int FindLines(bool column, LineRules rules, bool[] output)
		{
			if (!rules.Enabled)
				return 0;
			var size = column ? active.Height : active.Width;
			var origin = column ? active.Y : active.X;
			var step = column ? width : 1;
			var count = 0;
			var missing = 0;
			var firstMissing = -1;
			for (var index = column ? active.X : active.Y; index < (column ? active.Right : active.Bottom); ++index)
			{
				ct.ThrowIfCancellationRequested();
				var start = column ? active.Y * width + index : index * width + active.X;
				var all = new Run();
				var positive = new Run();
				var negative = new Run();
				var valid = 0;
				var available = 0;
				for (var j = 0; j < size; ++j)
				{
					var flag = flags[start + step * j];
					if (flag != -2)
						++available;
					if (flag >= -1)
						++valid;
					all.Add(j, flag is -1 or 1);
					positive.Add(j, flag == 1);
					negative.Add(j, flag == -1);
				}
				if (available == 0)
					continue;
				if (valid < rules.MinValidPx || valid < d.MinValidFraction * size)
				{
					if (firstMissing < 0)
						firstMissing = index;
					++missing;
					continue;
				}
				bool Hit(Run r) => r.Count >= rules.MinCoverage * valid && r.Longest >= rules.MinRunPx;
				var best = all;
				if (rules.SamePolarity)
					best = Hit(positive) && (!Hit(negative) || positive.Count >= negative.Count) ? positive : negative;
				if (!Hit(best))
					continue;
				output[index] = true;
				++count;
				longest = Math.Max(longest, best.Longest);
				var from = origin + best.Start;
				lines.Add(new(column ? "column" : "row", column ? index : from, column ? from : index,
					column ? 1 : best.Longest, column ? best.Longest : 1, best.Count, valid, best.Longest, positive.Count,
					Reason: $"亮 {positive.Count} 暗 {negative.Count}"));
			}
			if (missing > 0)
				errors.Add($"{(column ? "列" : "行")} {firstMissing} 等 {missing} 条有效数不足");
			return count;
		}
		if (knownLines is null)
		{
			rows = FindLines(false, d.Line, badRows);
			columns = FindLines(true, columnRules, badColumns);
		}
		else
		{
			foreach (var line in knownLines)
			{
				if (line.Kind == "row")
					badRows[line.Y] = true;
				else
					badColumns[line.X] = true;
			}
		}
		if (onlyLines)
			return new Measurement { Raw = raw, Width = width, Height = height, Bits = 0,
				Rows = d.Line.Enabled ? rows : null, Columns = columnRules.Enabled ? columns : null, Longest = longest };

		// subtract the union only once; remember each pixel's membership for review
		if (candidates > DetailLimit)
			points.Clear();
		var pointIndex = new Dictionary<int, int>(points.Count);
		var k = 0;
		for (var y = active.Y; y < active.Bottom; ++y)
		{
			ct.ThrowIfCancellationRequested();
			for (var x = active.X; x < active.Right; ++x)
			{
				var i = y * width + x;
				if (flags[i] is not (-1 or 1))
					continue;
				var drop = badRows[y] && d.Line.RemoveLineCandidates || badColumns[x] && columnRules.RemoveLineCandidates;
				if (drop)
				{
					++removed;
					flags[i] = 3;
				}
				else if (flags[i] == 1)
					++bright;
				if (points.Count == 0)
					continue;
				if (drop)
					points[k] = points[k] with { Removed = true };
				else
					pointIndex.Add(i, k);
				++k;
			}
		}

		// flood fill on physical neighbors, allowing the component to cross CFA phases
		var queue = new List<int>();
		var clustered = 0;
		var phaseCounts = new int[4];
		for (var y = active.Y; y < active.Bottom; ++y)
		{
			ct.ThrowIfCancellationRequested();
			for (var x = active.X; x < active.Right; ++x)
			{
				var first = y * width + x;
				var polarity = flags[first];
				if (polarity is not (-1 or 1))
					continue;
				queue.Clear();
				queue.Add(first);
				flags[first] = 4;
				Array.Clear(phaseCounts);
				int x0 = x, x1 = x, y1 = y;
				long sx = 0, sy = 0;
				var peak = 0d;
				var positive = polarity == 1 ? 1 : 0;
				for (var head = 0; head < queue.Count; ++head)
				{
					if ((head & 4095) == 0)
						ct.ThrowIfCancellationRequested();
					var p = queue[head];
					var px = p % width;
					var py = p / width;
					x0 = Math.Min(x0, px);
					x1 = Math.Max(x1, px);
					y1 = Math.Max(y1, py);
					sx += px;
					sy += py;
					++phaseCounts[Phase(px, py)];
					if (points.Count > 0)
					{
						var delta = points[pointIndex[p]].Delta.GetValueOrDefault();
						if (Math.Abs(delta) > Math.Abs(peak))
							peak = delta;
					}
					for (var dy = -1; dy <= 1; ++dy)
					{
						for (var dx = -1; dx <= 1; ++dx)
						{
							if (!active.Contains(px + dx, py + dy) || (d.Cluster.Connectivity == 4 && dx * dy != 0))
								continue;
							var j = p + dy * width + dx;
							if (flags[j] is not (-1 or 1) || (d.Cluster.SplitPolarity && flags[j] != polarity))
								continue;
							if (flags[j] == 1)
								++positive;
							flags[j] = 4;
							queue.Add(j);
						}
					}
				}
				if (queue.Count < d.Cluster.MinAreaPx)
				{
					unclustered += queue.Count;
					if (queue.Count == 1)
						++isolated;
					continue;
				}
				++clusters;
				clustered += queue.Count;
				largest = Math.Max(largest, queue.Count);
				if (points.Count == 0)
					continue;
				foreach (var i in queue)
				{
					var index = pointIndex[i];
					points[index] = points[index] with { Cluster = clusters };
				}
				lines.Add(new("cluster", x0, y, x1 - x0 + 1, y1 - y + 1, queue.Count, Bright: positive,
					Phase: raw ? string.Join('/', phaseCounts) : "Y", Delta: peak, Cluster: clusters,
					CenterX: (double)sx / queue.Count, CenterY: (double)sy / queue.Count));
			}
		}
		if (removed + unclustered + clustered != candidates)
			throw new InvalidDataException("剔线、未成簇点和簇面积计数不守恒");
		lines.AddRange(points);
		var ok = errors.Count == 0;
		return new()
		{
			Raw = raw, Width = width, Height = height, Bits = 0,
			Candidates = ok ? candidates : null, Removed = ok ? removed : null, Bad = ok ? candidates - removed : null,
			Bright = ok ? bright : null, Dark = ok ? candidates - removed - bright : null,
			Isolated = ok ? isolated : null, Unclustered = ok ? unclustered : null,
			Rows = ok && d.Line.Enabled ? rows : null, Columns = ok && columnRules.Enabled ? columns : null,
			Longest = ok && (d.Line.Enabled || columnRules.Enabled) ? longest : null,
			Clusters = ok ? clusters : null, MaxArea = ok ? largest : null, SummaryOnly = candidates > DetailLimit,
		};
	}
}
