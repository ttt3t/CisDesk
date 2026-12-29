namespace Cis.Core;

public static partial class Analyzer
{
	// Decode once. Each detector releases its corrected plane before the next one starts.
	static AnalysisResult AnalyzeTests(Frame frame, Recipe plan, CancellationToken ct, AnalysisResult? previous, Action<string>? reused)
	{
		var suite = plan.Tests!;
		var layout = frame.Layout!;
		var width = frame.Width;
		var height = frame.Height;
		var keys = suite.Keys(plan);
		var errors = new Dictionary<string,string>();
		bool On(string id) => suite.Applies(id, plan.Scene);
		bool Cached(string id) => previous is not null && previous.Metrics.ItemKeys.GetValueOrDefault(id) == keys[id]
			&& !previous.Metrics.ItemErrors.ContainsKey(id);
		var settings = new Dictionary<string,EffectiveTestSettings>();
		var stats = new[] { "statistics", "ratio", "colorShading" }.Where(On).ToArray();
		var masks = stats.Select(id => suite[id].Exclusion).ToArray();
		var clusterP = suite.Cluster.Input == "points";
		var needQ = On("badPixel") || On("cluster") && !clusterP || masks.Contains("pointsAfterLineRemoval");
		var needP = needQ || On("cluster") || masks.Contains("points");
		var needH = keys["H"] != "off";
		foreach (var id in TestSuite.Ids.Where(id => id != "cluster" && (On(id) || id == "badPixel" && needP || id == "badLine" && needH)))
		{
			try
			{
				settings[id] = suite.Effective(id).Resolve(layout);
			}
			catch (InvalidDataException ex)
			{
				errors[id] = ex.Message;
			}
		}

		Plane Candidates(EffectiveTestSettings effective)
		{
			var item = effective.Settings;
			var a = effective.Area;
			var input = layout with { BlackLevelDn = effective.Black };
			return Detect(frame with { Layout = input }, plan with
			{
				Input = input, ClipBlack = item.ClipBlack, TestRect = [ a.X, a.Y, a.Width, a.Height ],
				Masks = item.Masks.Where(r => r[0] < width && r[1] < height)
					.Select(r => new[] { r[0], r[1], Math.Min(r[2], width-r[0]), Math.Min(r[3], height-r[1]) }).ToArray(),
				Detection = item.Detection with { BorderPx = 0 },
			}, ct, item.ExcludeSaturated);
		}

		var empty = new Measurement { Raw = true, Width = width, Height = height, Bits = frame.Bits };
		var points = empty;
		var lines = empty;
		var clusters = empty;
		var details = new List<Defect>();
		var lineObjects = new List<Defect>();
		var d = suite.Effective("badLine").Detection with { Cluster = suite.Cluster.Detection.Cluster };
		Plane? p = null;
		var old = previous?.Metrics;
		var reuseDefects = old is not null && !old.SummaryOnly && Cached("badPixel") && Cached("badLine") && Cached("cluster")
			&& Cached("P") && Cached("H") && Cached("Q") && !old.ItemErrors.ContainsKey("P") && !old.ItemErrors.ContainsKey("H")
			&& (!masks.Any(m => m != "none") || On("badPixel") && On("badLine") && old.Candidates.HasValue);
		if (reuseDefects)
		{
			points = lines = clusters = old!;
			details.AddRange(previous!.Details);
			lineObjects.AddRange(details.Where(v => v.Kind is "row" or "column"));
			foreach (var id in new[] { "badPixel", "badLine", "cluster" }.Where(On))
				reused?.Invoke(id);
		}
		else
		{
			if (needP && settings.TryGetValue("badPixel", out var px))
			{
				if (Cached("P") && old is { SummaryOnly: false, Candidates: not null } && !old.ItemErrors.ContainsKey("P"))
				{
					var saved = previous!.Details.Where(v => v.Kind == "point").Select(v => v with { Removed = false, Cluster = 0 }).ToList();
					var flags = new sbyte[width * height];
					foreach (var hit in saved)
						flags[hit.Y * width + hit.X] = (sbyte)(hit.Bright == 1 ? 1 : -1);
					p = new(px.Area, 0, old.Detectable ?? 0, saved.Count, flags, saved, [], []);
					reused?.Invoke("P");
				}
				else
					p = Candidates(px);
				if (p.Errors.Count > 0)
					errors["badPixel"] = string.Join("，", p.Errors);
			}
			if (needH && settings.TryGetValue("badLine", out var lx))
			{
				if (!d.Line.Enabled && !(d.Column?.Enabled ?? false))
					errors["badLine"] = "行列检测均已关闭";
				else if (Cached("H") && old is not null && old.Lines.HasValue && !old.ItemErrors.ContainsKey("badLine"))
				{
					lines = old;
					lineObjects.AddRange(previous!.Details.Where(v => v.Kind is "row" or "column"));
					reused?.Invoke("badLine");
				}
				else
				{
					// Reconstructed point coordinates alone cannot tell us which neighbors were invalid.
					var l = keys["P"] == keys["L"] && p is not null && !(Cached("P") && old?.Candidates is not null)
						? p : Candidates(lx);
					var issues = new List<string>(l.Errors);
					lines = Classify(width,height,l.Rect,true,layout.PhaseXor,d,true,l.Count,l.Flags,[],lineObjects,issues,ct,onlyLines:true);
					if (issues.Count > 0)
						errors["badLine"] = string.Join("，", issues);
				}
				details.AddRange(lineObjects);
			}
			if (p is not null && !errors.ContainsKey("badPixel"))
			{
				List<Defect> classified = [];
				var rawMask = clusterP && On("cluster") ? (sbyte[])p.Flags.Clone() : null;
				points = Classify(width,height,p.Rect,true,layout.PhaseXor,d,true,p.Count,p.Flags,p.Points,classified,[],ct,knownLines:lineObjects)
					with { Detectable = p.Valid };
				clusters = points;
				if (rawMask is not null)
				{
					var rawObjects = new List<Defect>();
					clusters = Classify(width,height,p.Rect,true,layout.PhaseXor,d,true,p.Count,rawMask,
						p.Points.Select(v => v with { Removed = false, Cluster = 0 }).ToList(),rawObjects,[],ct,knownLines:[]);
					classified.RemoveAll(v => v.Kind == "cluster");
					var ids = rawObjects.Where(v => v.Kind == "point").ToDictionary(v => (v.X,v.Y), v => v.Cluster);
					for (var i = 0; i < classified.Count; ++i)
						classified[i] = classified[i] with { Cluster = ids[(classified[i].X, classified[i].Y)] };
					classified.AddRange(rawObjects.Where(v => v.Kind == "cluster"));
				}
				details.AddRange(classified.Where(v => v.Kind != "cluster" || On("cluster")));
			}
		}

		var missingP = errors.ContainsKey("badPixel");
		var missingH = errors.ContainsKey("badLine");
		var missingQ = missingP || keys["Q"] != keys["P"] && missingH;
		if (missingP)
			errors["P"] = errors["badPixel"];
		if (missingH)
			errors["H"] = errors["badLine"];
		if (missingQ && !missingP)
			errors["badPixel"] = "剔线依赖的线掩膜不可用";
		if (On("cluster") && (clusterP ? missingP : missingQ))
			errors["cluster"] = "依赖的点掩膜不可用";
		var rowMask = lineObjects.Where(v => v.Kind == "row").Select(v => v.Y).ToHashSet();
		var columnMask = lineObjects.Where(v => v.Kind == "column").Select(v => v.X).ToHashSet();
		var pointMask = reuseDefects && masks.Any(m => m.StartsWith("points", StringComparison.Ordinal))
			? details.Where(v => v.Kind == "point").ToDictionary(v => v.Y * width + v.X, v => v.Removed) : null;
		var regions = new List<RegionStats>();
		foreach (var id in stats)
		{
			if (!settings.TryGetValue(id, out var effective))
				continue;
			var item = effective.Settings;
			var unavailable = item.Exclusion switch
			{
				"points" => missingP, "pointsAfterLineRemoval" => missingQ, "lines" => missingH, _ => false,
			};
			if (unavailable)
			{
				errors[id] = "所选剔除掩膜不可用";
				continue;
			}
			if (Cached(id))
			{
				regions.AddRange(previous!.Regions.Where(r => r.TestId == id));
				reused?.Invoke(id);
				continue;
			}
			bool Exclude(int x, int y)
			{
				var i = y * width + x;
				if (item.Exclusion == "lines")
					return rowMask.Contains(y) || columnMask.Contains(x);
				if (item.Exclusion == "none")
					return false;
				if (pointMask is not null)
					return pointMask.TryGetValue(i, out var removed) && (!removed || item.Exclusion == "points");
				return p!.Flags[i] == 4 || item.Exclusion == "points" && p.Flags[i] == 3;
			}
			RegionStats[] measured;
			try
			{
				measured = MeasureRegions(frame, plan, id, effective, Exclude, ct);
			}
			catch (InvalidDataException ex)
			{
				errors[id] = ex.Message;
				continue;
			}
			regions.AddRange(measured);
			var invalid = measured.Where(r => r.Error != "" && !r.Name.StartsWith('G') && !r.Name.StartsWith("ROI")).ToArray();
			if (invalid.Length > 0)
				errors[id] = string.Join("，",invalid.Select(r => r.Name + " " + r.Error));
		}

		var basic = regions.FirstOrDefault(r => r.Name == "All");
		var value = basic?.Channels.FirstOrDefault(c => c.Channel == suite.Statistics.Channel);
		var ratio = regions.FirstOrDefault(r => r.TestId == "ratio");
		var corners = On("colorShading") ? Corner.From(regions) : [];
		if (corners.Any(c => c.Rg is null || c.Bg is null))
			errors.TryAdd("colorShading", "中心参考不足或四角缺失");
		var showP = On("badPixel") && !missingQ;
		var showH = On("badLine") && !missingH;
		var showClusters = On("cluster") && !errors.ContainsKey("cluster");
		var total = basic is null ? 0 : basic.Rect.Width * basic.Rect.Height;
		var metrics = empty with
		{
			ItemKeys = keys, ItemErrors = errors, Corners = corners, Space = frame.Space,
			Total = total, Masked = total - (basic?.Channels.LastOrDefault()?.Count ?? 0),
			Detectable = On("badPixel") ? points.Detectable : null,
			Candidates = On("badPixel") && !missingP ? points.Candidates : null,
			Removed = showP ? points.Removed : null, Bad = showP ? points.Bad : null,
			Bright = showP ? points.Bright : null, Dark = showP ? points.Dark : null,
			Isolated = showP ? points.Isolated : null, Unclustered = showP ? points.Unclustered : null,
			Rows = showH ? lines.Rows : null, Columns = showH ? lines.Columns : null, Longest = showH ? lines.Longest : null,
			Clusters = showClusters ? clusters.Clusters : null, MaxArea = showClusters ? clusters.MaxArea : null,
			SummaryOnly = points.SummaryOnly, Mean = value?.Mean, Sdv = value?.Sdv, Channels = basic?.Channels ?? [],
			Saturation = value is null ? null : (double)value.Saturated/value.Count,
			BlackFraction = value is null ? null : (double)value.Black/value.Count,
			Rg = ratio?.Rg, Bg = ratio?.Bg, GrGb = ratio?.GrGb,
		};
		return new(metrics, regions, details);
	}
}
