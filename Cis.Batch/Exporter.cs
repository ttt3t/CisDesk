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
		using (var summary = Open("summary.csv", "asset_id,revision,run_id,root,relative_path,sha256,type,sample_id,lot,wafer,die_x,die_y,site,scene,width,height,bits,frames,status,reason,raw_candidates,raw_removed,raw_bad,raw_bright,raw_dark,raw_isolated,raw_rows,raw_columns,raw_lines,raw_clusters,max_area,image_points,image_horizontal,image_vertical,mean,sdv,rg,bg,gr_gb,saturation,review,reviewer,note,source_status,metadata,scene_status,extension,detected_format,ratio_rg,ratio_rg_status,ratio_rg_roi,ratio_rg_frame,source_hbin,source_sbin"))
		using (var frames = Open("frames.csv", "asset_id,revision,frame_index,width,height,bits,orientation,space,total,masked,detectable,candidates,removed,bad,isolated,bright,dark,rows,columns,lines,clusters,max_area,mean,sdv,rg,bg,gr_gb,saturation,verdict,reason,measurement_key,summary_only"))
		using (var points = Open("defects.csv", "asset_id,revision,frame_index,domain,kind,x,y,width,height,area_or_hits,valid,longest,bright,phase,dn,corrected,reference,delta,threshold,removed,cluster_id,center_x,center_y,reason"))
		using (var areas = Open("roi.csv", "asset_id,revision,frame_index,roi,x,y,w,h,channel,n,mean,sdv,min,max,black,saturated,spatial_snr,rg,bg,gr_gb,center_over_rg,center_over_bg,unit"))
		using (var comparison = Open("comparison.csv", "asset_id,relative_path,run_a,run_b,verdict_a,verdict_b,change,bad_a,bad_b,delta_bad,lines_a,lines_b,delta_lines,clusters_a,clusters_b,delta_clusters"))
		using (var diffs = Open("changes.csv", "asset_id,frame_index,kind,x,y,change,matching_clusters"))
		using (var errors = Open("errors.csv", "asset_id,relative_path,state,reason"))
		using (var reviews = Open("reviews.csv", "asset_id,revision,run_id,frame_index,x,y,label,reviewer,created,note"))
		{
			foreach (var r in rows)
			{
				ct.ThrowIfCancellationRequested();
				Row(summary, r.Id, r.Revision, runId, r.Root, r.RelativePath, r.Hash, r.Type, r.SampleId, r.Lot, r.Wafer,
					r.DieX, r.DieY, r.Site, r.Raw ? r.Scene : "image", r.Width, r.Height, r.Bits, r.Frames, r.Status, r.Reason,
					r.Raw ? r.Candidates : null, r.Raw ? r.Removed : null, r.RawBad, r.Raw ? r.Bright : null, r.Raw ? r.Dark : null,
					r.Raw ? r.Isolated : null, r.RawRows, r.RawColumns, r.Raw ? r.Lines : null, r.Raw ? r.Clusters : null,
					r.Raw ? r.MaxArea : null, r.ImageBad, r.Horizontal, r.Vertical, r.Mean, r.Sdv, r.Rg, r.Bg, r.GrGb,
					r.Saturation, r.Label, r.Reviewer, r.Note, r.Issue, r.Meta, r.SceneGroup == "待确认" ? "待确认" : "已确认", r.Extension, r.DetectedFormat,
					r.Rg, r.RatioStatus, r.Raw ? "All" : "", r.Raw ? r.RatioFrame : "", r.HBin, r.SBin);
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
				foreach (var f in catalog.Frames(runId, r.Id))
				{
					var m = f.Metrics;
					Row(frames, r.Id, r.Revision, f.Index, m.Width, m.Height, m.Bits, m.Orientation, m.Space, m.Total, m.Masked, m.Detectable,
						m.Candidates, m.Removed, m.Bad, m.Isolated, m.Bright, m.Dark, m.Rows, m.Columns, m.Lines, m.Clusters, m.MaxArea,
						m.Mean, m.Sdv, m.Rg, m.Bg, m.GrGb, m.Saturation, f.Verdict.Status, f.Verdict.Reason, f.Key, m.SummaryOnly);
					var result = catalog.Load(f.Key);
					var center = result.Regions.FirstOrDefault(g => g.Name == "Center");
					foreach (var g in result.Regions)
					{
						foreach (var c in g.Channels)
						{
							Row(areas, r.Id, r.Revision, f.Index, g.Name, g.Rect.X, g.Rect.Y, g.Rect.Width, g.Rect.Height,
								c.Channel, c.Count, c.Mean, c.Sdv, c.Min, c.Max, c.Black, c.Saturated, c.Snr, g.Rg, g.Bg, g.GrGb,
								g.Rg > 0 ? center?.Rg / g.Rg : null, g.Bg > 0 ? center?.Bg / g.Bg : null, r.Raw ? "DN" : "code");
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
			software = "CIS Desk 1.3.0 / PixelViewer 5308951", decoder = "Magick.NET Q16 15.1.2",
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
