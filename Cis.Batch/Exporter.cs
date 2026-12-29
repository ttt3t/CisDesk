using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cis.Batch;

/// <summary>
/// Export a frozen result selection to a new folder. The source directory is never used for output.
/// </summary>
public static class Exporter
{
	public static string Export(Catalog catalog, long runId, Filter filter, IReadOnlyList<ResultRow> rows,
		bool overlays, bool excel, CancellationToken ct)
	{
		var run = runId == 0 ? new BatchRun { Title = "文件索引" } : catalog.Runs().Single(r => r.Id == runId);
		if (rows.Count == 0 || rows.Any(r => r.RunId != runId))
			throw new InvalidOperationException("请选择同一运行中的文件");
		var directory = Path.Combine(catalog.Folder, "exports", $"run-{runId}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
		var temp = directory + ".partial";
		Directory.CreateDirectory(temp);
		if (overlays)
			Directory.CreateDirectory(Path.Combine(temp, "overlays"));

		// Text mode protects spreadsheet formula cells. Machine mode preserves the exact original strings.
		string Cell(object? value)
		{
			var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
			if (excel && value is string && text.Length > 0 && ("=+-@\t\r\n".Contains(text[0]) || (text[0] == '0' && text.Length > 1)))
				text = "'" + text;
			return text.IndexOfAny([ '"', ',', '\n', '\r' ]) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
		}
		void Row(StreamWriter file, params object?[] fields) => file.WriteLine(string.Join(",", fields.Select(Cell)));
		StreamWriter Open(string file, string header)
		{
			var output = new StreamWriter(Path.Combine(temp, file), false, new UTF8Encoding(excel));
			output.WriteLine(header);
			return output;
		}
		if (runId == 0)
		{
			using (var csv = Open("recognition.csv", "asset_id,revision,root,relative_path,type,bytes,width,height,bits,format,layout_source,scene,scene_source,mean_dn,split_dn,saturation_fraction,prediction,confidence,evidence,state,preview_layout"))
			{
				foreach (var r in rows)
				{
					ct.ThrowIfCancellationRequested();
					Row(csv, r.Id, r.Revision, r.Root, r.RelativePath, r.Type, r.Bytes, r.Width, r.Height, r.Bits, r.DetectedFormat,
						r.LayoutSource, r.SceneGroup, r.SceneSource, r.ScanMean, r.CutDn, r.ScanSaturation, r.Prediction, r.Confidence, r.Evidence, r.State, r.PreviewLayout);
				}
			}
			Directory.Move(temp, directory);
			return directory;
		}
		using (var summary = Open("summary.csv", "asset_id,revision,run_id,root,relative_path,sha256,type,sample_id,lot,wafer,die_x,die_y,site,scene,width,height,bits,frames,status,reason,raw_candidates,raw_removed,raw_bad,raw_bright,raw_dark,raw_isolated,raw_rows,raw_columns,raw_lines,raw_clusters,max_area,image_points,image_horizontal,image_vertical,mean,sdv,rg,bg,gr_gb,saturation,review,reviewer,note,source_status,metadata,scene_status,extension,detected_format,ratio_rg,ratio_rg_status,ratio_rg_roi,ratio_rg_frame,source_hbin,source_sbin,valid_ratio_frames,cs_rg_min,cs_rg_max,cs_bg_min,cs_bg_max,worst_metric,worst_corner,worst_frame_index,invalid_shading_frames,shading_source"))
		using (var frames = Open("frames.csv", "asset_id,revision,frame_index,width,height,bits,orientation,space,total,masked,detectable,candidates,removed,bad,isolated,bright,dark,rows,columns,lines,clusters,max_area,mean,sdv,rg,bg,gr_gb,saturation,verdict,reason,measurement_key,summary_only,bad_pixel_status,bad_line_status,cluster_status,ratio_status,shading_status,statistics_status,cs_rg_min,cs_rg_max,cs_bg_min,cs_bg_max,worst_corner,test_reasons"))
		using (var points = Open("defects.csv", "asset_id,revision,frame_index,domain,kind,x,y,width,height,area_or_hits,valid,longest,bright,phase,dn,corrected,reference,delta,threshold,removed,cluster_id,center_x,center_y,reason"))
		using (var areas = Open("roi.csv", "asset_id,revision,frame_index,roi,x,y,w,h,channel,n,mean,sdv,min,max,black,saturated,spatial_snr,rg,bg,gr_gb,region_over_center_rg,region_over_center_bg,unit,test_id,roi_role,blc_r,blc_gr,blc_gb,blc_b,clip_black,validity,black_source"))
		using (var comparison = Open("comparison.csv", "asset_id,relative_path,run_a,run_b,verdict_a,verdict_b,change,bad_a,bad_b,delta_bad,lines_a,lines_b,delta_lines,clusters_a,clusters_b,delta_clusters"))
		using (var diffs = Open("changes.csv", "asset_id,frame_index,kind,x,y,change,matching_clusters"))
		using (var errors = Open("errors.csv", "asset_id,relative_path,state,reason"))
		using (var reviews = Open("reviews.csv", "asset_id,revision,run_id,frame_index,x,y,label,reviewer,created,note"))
		{
			foreach (var r in rows)
			{
				ct.ThrowIfCancellationRequested();
				var plan = r.Plan is null ? null : Recipe.Parse(r.Plan);
				var measurements = catalog.Frames(runId, r.Id);
				var legacy = plan?.Tests is null;
				var color = r.Colors;
				if (legacy && r.Raw && r.SceneGroup == "Light")
				{
					var derived = measurements.Select(f => f with { Metrics = catalog.Load(f.Key).Metrics });
					color = ColorSummary.From(derived, new());
				}
				var area = plan?.Tests?.Ratio.Roi ?? plan?.TestRect;
				Row(summary, r.Id, r.Revision, runId, r.Root, r.RelativePath, r.Hash, r.Type, r.SampleId, r.Lot, r.Wafer,
					r.DieX, r.DieY, r.Site, r.Raw ? r.Scene : "image", r.Width, r.Height, r.Bits, r.Frames, r.Status, r.Reason,
					r.Raw ? r.Candidates : null, r.Raw ? r.Removed : null, r.RawBad, r.Raw ? r.Bright : null, r.Raw ? r.Dark : null,
					r.Raw ? r.Isolated : null, r.RawRows, r.RawColumns, r.Raw ? r.Lines : null, r.Raw ? r.Clusters : null,
					r.Raw ? r.MaxArea : null, r.ImageBad, r.Horizontal, r.Vertical, r.Mean, r.Sdv, r.Rg, r.Bg, r.GrGb,
					r.Saturation, r.Label, r.Reviewer, r.Note, r.Issue, r.Meta, r.SceneGroup == "待确认" ? "待确认" : "已确认", r.Extension, r.DetectedFormat,
					r.Rg, r.RatioStatus, !r.Raw ? "" : area is null ? "active" : string.Join(",",area), r.Raw ? r.RatioFrame : "", r.HBin, r.SBin,
					color?.ValidRatioFrames, color?.RgMin?.Value, color?.RgMax?.Value, color?.BgMin?.Value, color?.BgMax?.Value,
					color?.Worst?.Field,color?.Worst?.Corner,color?.Worst?.Frame,color?.InvalidShadingFrames,
					color is null ? "" : legacy ? color.InvalidShadingFrames > 0 ? "缺少区域色比，需要补算" : "历史区域色比派生" : "colorShading");
				if (r.State is not ("PASS" or "FAIL" or "仅统计"))
					Row(errors, r.Id, r.RelativePath, r.State, r.Reason);
				foreach (var review in catalog.Reviews(r.Id))
					Row(reviews, r.Id, review.Revision, review.RunId, review.FrameIndex, review.X, review.Y,
						review.Label, review.Reviewer, review.Created, review.Note);
				if (filter.Compare > 0)
				{
					Row(comparison, r.Id, r.RelativePath, filter.Compare, runId, r.Previous, r.Status, r.Compared,
						r.Bad - r.DeltaBad, r.Bad, r.DeltaBad, r.Lines - r.DeltaLines, r.Lines, r.DeltaLines,
						r.Clusters - r.DeltaClusters, r.Clusters, r.DeltaClusters);
				}
				var other = filter.Compare > 0 && r.Compared is not ("不可比" or "单边缺失")
					? catalog.Frames(filter.Compare, r.Id).ToDictionary(f => f.Index) : null;
				foreach (var f in measurements)
				{
					var result = catalog.Load(f.Key);
					var m = result.Metrics;
					var frameColor = ColorSummary.From([ f with { Metrics = m } ],plan?.Tests?.ColorShading.Limits ?? new());
					var verdicts = TestSuite.Ids.Select(id => legacy || !r.Raw ? new Verdict("","") : m.ItemVerdict(plan!,id)).ToArray();
					Row(frames, r.Id, r.Revision, f.Index, m.Width, m.Height, m.Bits, m.Orientation, m.Space, m.Total, m.Masked, m.Detectable,
						m.Candidates, m.Removed, m.Bad, m.Isolated, m.Bright, m.Dark, m.Rows, m.Columns, m.Lines, m.Clusters, m.MaxArea,
						m.Mean, m.Sdv, m.Rg, m.Bg, m.GrGb, m.Saturation, f.Verdict.Status, f.Verdict.Reason, f.Key, m.SummaryOnly,
						verdicts[0].Status,verdicts[1].Status,verdicts[2].Status,verdicts[3].Status,verdicts[4].Status,verdicts[5].Status,
						frameColor.RgMin?.Value,frameColor.RgMax?.Value,frameColor.BgMin?.Value,frameColor.BgMax?.Value,frameColor.Worst?.Corner,
						string.Join(" / ",verdicts.Select(v => v.Reason).Where(x => x.Length > 0)));
					foreach (var g in result.Regions)
					{
						var test = plan?.Tests is not null && r.Raw ? plan.Tests[g.TestId] : null;
						var black = r.Raw ? test?.Black.Dn ?? plan?.Input?.BlackLevelDn : null;
						var channels = g.Channels.Length != 0 ? g.Channels : [ new ChannelStats("",0,0,0,0,0,0,0) ];
						foreach (var c in channels)
						{
							Row(areas, r.Id, r.Revision, f.Index, g.Name, g.Rect.X, g.Rect.Y, g.Rect.Width, g.Rect.Height,
								c.Channel, c.Count, c.Count > 0 ? c.Mean : null, c.Count > 0 ? c.Sdv : null, c.Count > 0 ? c.Min : null, c.Count > 0 ? c.Max : null, c.Black, c.Saturated, c.Snr, g.Rg, g.Bg, g.GrGb,
								g.RegionOverCenterRg,g.RegionOverCenterBg, r.Raw ? "DN" : "code", r.Raw ? g.TestId : "image",g.Name,
								black?[0],black?[1],black?[2],black?[3],test?.ClipBlack ?? plan?.ClipBlack,
								g.Error != "" ? g.Error : g.TestId == "colorShading" && (g.RegionOverCenterRg is null || g.RegionOverCenterBg is null)
									? "缺少区域色比，需要补算" : "有效", !r.Raw ? "" : test?.Black.Source ?? "layout");
						}
					}
					if (m.SummaryOnly)
					{
						Row(errors, r.Id, r.RelativePath, "仅摘要", $"帧 {f.Index + 1} 明细超限，未导出坐标");
						continue;
					}
					foreach (var d in result.Details)
					{
						Row(points, r.Id, r.Revision, f.Index, r.Type, d.Kind, d.X, d.Y, d.Width, d.Height, d.Count, d.Valid, d.Run,
							d.Bright, d.Phase, d.Raw, d.Value, d.Reference, d.Delta, d.Threshold, d.Removed, d.Cluster, d.CenterX, d.CenterY, d.Reason);
					}
					if (other is not null && other.TryGetValue(f.Index, out var earlier) && !earlier.Metrics.SummaryOnly)
					{
						foreach (var change in Difference.Compare(catalog.Load(earlier.Key).Details, result.Details))
							Row(diffs, r.Id, f.Index, change.Object.Kind, change.Object.X, change.Object.Y, change.Change, change.MatchingClusters);
					}
					if (overlays && r.Issue.Length == 0 && r.Plan is not null)
					{
						var data = BatchEngine.Preview(r, Recipe.Parse(r.Plan), f.Index, ct);
						PreviewPixels.SaveOverlay(Path.Combine(temp, "overlays", $"{r.Id}-{f.Index + 1}.png"), data, result.Details, ct);
					}
				}
			}
		}

		// include normalized per-file plans and the exact source identities used in this export
		var manifest = new
		{
			exportVersion = 2, colorShadingDirection = "region_over_center",
			software = "CIS Desk 1.4.0 / PixelViewer 5308951", decoder = "Magick.NET Q16 15.1.2",
			run.Id, run.Parent, run.Created, run.Title, filter, excel, recipe = Recipe.Parse(run.Json),
			coordinates = "File pixel origin top left. x, y, frame_index zero based. Rectangles exclude right and bottom.",
			counts = "Bad includes clustered pixels. Lines count rows plus columns in a single frame. Null means unavailable.",
			sources = rows.Select(r => new { r.Id, r.Root, r.RelativePath, r.Revision, r.Hash, r.Bytes, r.Stamp,
				plan = r.Plan is null ? null : Recipe.Digest(r.Plan) }),
			plans = rows.Where(r => r.Plan is not null).Select(r => r.Plan!).Distinct().ToDictionary(Recipe.Digest, Recipe.Parse),
		};
		File.WriteAllText(Path.Combine(temp, "run.json"), JsonSerializer.Serialize(manifest, new JsonSerializerOptions(Recipe.Json) { WriteIndented = true }));
		ct.ThrowIfCancellationRequested();
		Directory.Move(temp, directory);
		return directory;
	}
}
