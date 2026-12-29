using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using Microsoft.VisualBasic.FileIO;
using System.Security.Cryptography;

using ImageMagick;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cis.Batch;

/// <summary>
/// Read-only source discovery and metadata import.
/// </summary>
public sealed class Library(Catalog catalog, ManualResetEventSlim? gate = null)
{
	// Only named captures are imported. Repeated sites and dice remain independent assets.
	static readonly Regex capture = new(@"(?:^|/)(?<site>\d{1,3})/(?:[^/]+/)?|(?<lot>[A-Z]{2,5}\d{4})-(?<wafer>\d+[A-Z]\d+)|(?<![a-z0-9])xPos_(?<die_x>-?\d+)_yPos_(?<die_y>-?\d+)(?![a-z0-9])|(?<![a-z0-9])hBin_?(?<hbin>\d+)(?![a-z0-9])|(?<![a-z0-9])sBin_?(?<sbin>\d+)(?![a-z0-9])",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	/// <summary>Number of revisions whose brightness was reused during the last recognition.</summary>
	public int ReusedReadings { get; private set; }

	/// <summary>Number of source revisions reopened for inspection during recognition.</summary>
	public int InspectedFiles { get; private set; }

	/// <summary>Number of in-scope RAW revisions eligible for recognition.</summary>
	public int RecognitionTotal { get; private set; }

	/// <summary>Files enumerated but excluded from the image index in this scan.</summary>
	public int SkippedFiles { get; private set; }

	public int Import(IEnumerable<string> paths, Action<int>? progress, CancellationToken ct)
	{
		this.SkippedFiles = 0;
		var inputs = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		var count = 0;
		var folders = inputs.Where(Directory.Exists).Select(Path.TrimEndingDirectorySeparator).OrderBy(p => p.Length).ToArray();
		var roots = catalog.Roots().Where(r => r.Recursive).Select(r => r.Path).ToList();
		static bool Below(string path, string root) => path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
		foreach (var folder in folders)
		{
			var root = roots.FirstOrDefault(p => Below(folder, p)) ?? folder;
			if (folders.Any(p => Below(folder, p)))
				continue;
			roots.Add(root);
			catalog.Index(root, true, this.Read(root, this.Walk(root, ct), ct), n => progress?.Invoke(count + n), ct);
			count = catalog.Query(0, new(), 0, 0).Count;
		}
		foreach (var group in inputs.Where(File.Exists).Where(FrameDecoder.Supported).GroupBy(path => roots.FirstOrDefault(r => Below(path,r)) ?? Path.GetDirectoryName(path)!))
			catalog.Index(group.Key, false, this.Read(group.Key, group, ct), null, ct);
		this.Recognize(ct, progress);
		return catalog.Query(0, new(), 0, 0).Count;
	}

	public int ImportManifest(string path, long rootId)
	{
		using var csv = new TextFieldParser(path, System.Text.Encoding.UTF8) { HasFieldsEnclosedInQuotes = true };
		csv.SetDelimiters(",");
		var header = csv.ReadFields() ?? throw new InvalidDataException("清单为空");
		var index = Array.IndexOf(header, "relative_path");
		if (index < 0)
			throw new InvalidDataException("清单需要 relative_path 列");
		var fields = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
		while (!csv.EndOfData && csv.ReadFields() is { } row)
		{
			if (row.Length != header.Length)
				throw new InvalidDataException($"清单列数不符，行 {csv.LineNumber}");
			var key = row[index].Replace('\\', '/');
			if (!fields.TryAdd(key, header.Zip(row).Where(kv => kv.Second.Length > 0).ToDictionary(kv => kv.First, kv => kv.Second)))
				throw new InvalidDataException($"清单有重复路径，请确认 {key}");
		}
		var updates = new List<(long, string, string?)>();
		foreach (var item in catalog.Query(0, new(), 0, -1, false).Rows.Where(a => a.RootId == rootId))
		{
			if (!fields.TryGetValue(item.RelativePath, out var values))
				continue;
			var meta = JsonSerializer.Deserialize<Dictionary<string, string>>(item.Meta)!;
			foreach (var (key, value) in values)
				meta[key] = value;
			var scene = values.GetValueOrDefault("scene");
			meta["source"] = "manifest";
			updates.Add((item.Id, JsonSerializer.Serialize(meta, Recipe.Json), scene is "flat" or "dark" ? scene : null));
		}
		catalog.UpdateMetadata(updates);
		return updates.Count;
	}

	IEnumerable<SourceEntry> Read(string root, IEnumerable<string> files, CancellationToken ct)
	{
		foreach (var path in files)
		{
			ct.ThrowIfCancellationRequested();
			gate?.Wait(ct);
			var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
			var type = FrameDecoder.IsRaw(path) ? "RAW" : Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ? "PNG" : "JPEG";
			var file = new FileInfo(path);
			var meta = new Dictionary<string, string>();
			foreach (Match match in capture.Matches(relative))
			{
				foreach (var key in capture.GetGroupNames().Skip(1))
				{
					if (match.Groups[key].Success)
						meta[key] = match.Groups[key].Value;
				}
			}
			if (meta.Count > 0)
				meta["source"] = "filename";
			var issue = "";
			int? width = null, height = null, bits = null;
			string? suggestion = null;
			if (type == "RAW")
			{
				var dark = Regex.IsMatch(Path.Combine(Path.GetFileName(root),relative), @"(?i)(?<![a-z0-9])(?:dark|otpdark)(?![a-z0-9])");
				var light = Regex.IsMatch(Path.Combine(Path.GetFileName(root),relative), @"(?i)(?<![a-z0-9])(?:light|otplight|flat)(?![a-z0-9])");
				suggestion = dark && light ? "冲突" : dark ? "Dark" : light ? "Light" : null;
			}
			long bytes = 0, stamp = 0;
			try
			{
				bytes = file.Length;
				stamp = file.LastWriteTimeUtc.Ticks;
				using var stream = File.OpenRead(path);
				issue = FrameDecoder.Probe(stream, path);
				if (!Path.HasExtension(path))
				{
					if (issue != "")
					{
						++this.SkippedFiles;
						continue;
					}
					type = stream.ReadByte() == 137 ? "PNG" : "JPEG";
					stream.Position = 0;
				}
				if (issue == "" && type != "RAW")
				{
					var info = new MagickImageInfo(stream);
					width = (int)info.Width;
					height = (int)info.Height;
					bits = 8;
					if (type == "PNG")
					{
						stream.Position = 24;
						var depth = stream.ReadByte();
						bits = stream.ReadByte() == 3 ? 8 : depth;
					}
					if (bits is not (8 or 16) || info.ColorSpace == ColorSpace.CMYK || (long)width * height > 40000000)
						issue = "不支持的图像格式或尺寸";
				}
				file.Refresh();
				if (!file.Exists || file.Length != bytes || file.LastWriteTimeUtc.Ticks != stamp)
					issue = "等待稳定";
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException)
			{
				issue = ex.Message;
			}
			yield return new(relative, type, bytes, stamp, issue, JsonSerializer.Serialize(meta, Recipe.Json), issue == "" ? width : null, issue == "" ? height : null, issue == "" ? bits : null, suggestion);
		}
	}

	public int Relocate(long rootId, string folder, CancellationToken ct)
	{
		var root = Path.GetFullPath(folder);
		var stamps = new Dictionary<long, long>();
		foreach (var asset in catalog.Query(0, new(), 0, -1, false).Rows.Where(a => a.RootId == rootId))
		{
			ct.ThrowIfCancellationRequested();
			gate?.Wait(ct);
			var file = new FileInfo(Path.Combine(root, asset.RelativePath));
			if (!file.Exists || file.Length != asset.Bytes || asset.Hash is null)
				continue;
			using var stream = file.OpenRead();
			if (Convert.ToHexString(SHA256.HashData(stream)) == asset.Hash)
				stamps[asset.Id] = file.LastWriteTimeUtc.Ticks;
		}
		catalog.Relocate(rootId, root, stamps);
		return stamps.Count;
	}

	public void Rescan(Action<int>? progress, CancellationToken ct)
	{
		this.SkippedFiles = 0;
		foreach (var (id, path, recursive) in catalog.Roots())
		{
			if (!Directory.Exists(path))
			{
				catalog.Offline(id);
				continue;
			}
			var files = recursive ? this.Walk(path, ct) : catalog.Query(0, new(), 0, -1, false).Rows.Where(a => a.RootId == id).Select(a => a.PathName);
			catalog.Index(path, recursive, this.Read(path, files, ct), progress, ct);
		}
		this.Recognize(ct, progress);
	}

	public const string DefaultSizes = "640x480,1280x720,1920x1080,2048x1536,2560x1440,2592x1944,2600x1952,3264x2448,3272x2456,3840x2160,4000x3000,4032x3024,4096x2160";

	public static HashSet<(int Width, int Height)> ParseSizes(string text)
	{
		var sizes = new HashSet<(int,int)>();
		foreach (var word in text.Split([ ',', '，', ' ', '\r', '\n', ';' ], StringSplitOptions.RemoveEmptyEntries))
		{
			var pair = word.Split('x','X','×');
			if (pair.Length != 2 || !int.TryParse(pair[0], out var w) || !int.TryParse(pair[1], out var h)
				|| w < 16 || h < 16 || w > 65535 || h > 65535 || (long)w * h > 40000000)
				throw new FormatException("常用分辨率请填写为 1920x1080,2600x1952");
			sizes.Add((w,h));
		}
		return sizes;
	}

	// Inspect every revision independently before comparing whole-frame means by resolution.
	public void Recognize(CancellationToken ct, Action<int>? progress = null, bool force = false, bool applyRules = true,
		IReadOnlySet<long>? revisions = null)
	{
		this.ReusedReadings = 0;
		this.InspectedFiles = 0;
		var rules = catalog.Rules();
		var fallback = catalog.DefaultLayout();
		var sizeText = catalog.Preference("raw-sizes") ?? DefaultSizes;
		var sizes = ParseSizes(sizeText);
		var rows = catalog.Query(0, new(Group: "RAW"), 0, -1, false, ct: ct, inspectPriorLayout: true).Rows;
		var samples = new List<(ResultRow Row, Layout Layout, bool Uncertain)>();
		var readings = new List<ScanReading>();
		var ambiguous = new List<(ResultRow Row, RawLayoutDetection Detection)>();
		var unboundKey = Recipe.Digest("mean-v3/" + sizeText);
		var work = rows.Where(r => (r.Issue.Length == 0 || r.Issue.StartsWith("规则"))
			&& (revisions is null || revisions.Contains(r.Revision))).ToArray();
		this.RecognitionTotal = work.Length;
		progress?.Invoke(0);
		var affectedSizes = new HashSet<(int Width, int Height)>();
		var borrowed = new HashSet<long>();
		if (revisions is not null)
		{
			// Other files can affect the same resolution's split. Use their index only, never open their RAWs.
			foreach (var row in rows)
			{
				ct.ThrowIfCancellationRequested();
				if (row.PreviewLayout is null || row.ScanMean is null)
					continue;
				var prior = JsonSerializer.Deserialize<Layout>(row.PreviewLayout, Recipe.Json)!;
				if (revisions.Contains(row.Revision))
					affectedSizes.Add((prior.Width, prior.Height));
				else if (row.Template is null || row.Template == row.PreviewLayout)
				{
					if (row.Signature == "peer")
						borrowed.Add(row.Revision);
					samples.Add((row, prior, row.Signature?.EndsWith("/estimated", StringComparison.Ordinal) == true));
				}
			}
		}
		var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) };
		var inspected = 0;
		foreach (var chunk in work.Chunk(revisions is null ? 32 : 8))
		{
			// Decode on a bounded set of workers. Group membership is resolved only after all files have been checked.
			var outcomes = new (Layout? Input, bool Uncertain, RawLayoutDetection? Ambiguous, bool Reused)[chunk.Length];
			Parallel.For(0, chunk.Length, parallel, i =>
			{
				gate?.Wait(ct);
				outcomes[i] = Inspect(chunk[i]);
			});
			for (var i = 0; i < chunk.Length; ++i)
			{
				var row = chunk[i];
				var (layout, uncertain, unresolved, reused) = outcomes[i];
				if (reused)
					++this.ReusedReadings;
				else
					++this.InspectedFiles;
				if (row.ScanMean is not null && layout is not null)
					samples.Add((row, layout, uncertain));
				else if (unresolved is not null)
					ambiguous.Add((row, unresolved));
				else
					readings.Add(new(row.Revision, row.Signature!, null, null, null, null, null, "低", "布局有歧义、暂不可读或文件长度不符，请核对模板"));
			}
			inspected += chunk.Length;
			progress?.Invoke(inspected);
		}

		(Layout?, bool, RawLayoutDetection?, bool) Inspect(ResultRow row)
		{
			var matching = rules.Where(r => r.Matches(row.RelativePath) && r.Plan.Input!.Fits(row.Bytes)).Take(2).ToArray();
			var input = row.Template is not null && row.LayoutSource != "规则" ? JsonSerializer.Deserialize<Layout>(row.Template, Recipe.Json)
				: matching.Length == 1 ? matching[0].Plan.Input : matching.Length == 0 && fallback?.Fits(row.Bytes) == true ? fallback : null;
			var signature = input is null ? unboundKey : Recipe.Digest("mean-v3/" + JsonSerializer.Serialize(input, Recipe.Json));
			var uncertain = row.Signature == signature + "/estimated";
			RawLayoutDetection? unresolved = null;
			if (!force && row.PreviewLayout is not null && row.ScanMean.HasValue && row.ScanSaturation.HasValue)
			{
				var prior = JsonSerializer.Deserialize<Layout>(row.PreviewLayout, Recipe.Json)!;
				if (row.Signature == signature || uncertain)
					return (prior, uncertain, null, true);
				if (input is not null && input.SameBrightnessSamples(prior, row.Bytes))
				{
					// An explicit CFA choice supersedes a provisional layout but preserves raw brightness.
					row.Signature = signature;
					row.PreviewLayout = JsonSerializer.Serialize(input, Recipe.Json);
					return (input, false, null, true);
				}
			}
			row.ScanMean = null;
			row.ScanSaturation = null;
			row.Prediction = null;
			row.Signature = signature;
			row.PreviewLayout = null;
			uncertain = false;
			try
			{
				using var stream = File.OpenRead(row.PathName);
				if (input is null && (row.Extension != ".bin" || Regex.IsMatch(row.Name, @"\d{2,5}[xX×]\d{2,5}")))
				{
					var detection = RawLayoutDetection.Detect(stream, row.PathName, ct, sizes, true);
					if (detection is { AutoApply:true })
					{
						input = detection.Candidates[0].AsLayout();
						uncertain = detection.IsUncertain;
					}
					else if (detection is not null && row.Extension == ".raw")
						unresolved = detection;
				}
				if (input is not null && input.Fits(stream.Length) && stream.Length == row.Bytes)
				{
					ReadMean(row, input, stream, ct);
					if (uncertain)
						row.Signature = signature + "/estimated";
				}
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
			{
				row.Suggestion = "冲突";
			}
			return (input, uncertain, unresolved, false);
		}

		// Resolve flat frames only when independent evidence agrees on a single candidate.
		// Never use a borrowed layout as evidence for another file or as a formal binding.
		var peers = samples.Where(s => !borrowed.Contains(s.Row.Revision) && s.Row.Extension == ".raw" && s.Layout.FrameCount == 1
				&& s.Layout is { FileHeaderBytes: 0, FileTrailerBytes: 0 })
			.GroupBy(s => s.Row.Bytes).Where(g => g.Count() >= 2)
			.ToDictionary(g => g.Key, g => g.Select(s => (s.Layout.Width, s.Layout.Height, s.Layout.Format,
				s.Layout.RowStrideBytes, s.Layout.BigEndian, s.Layout.LeftAligned, s.Layout.Bits)).Distinct().ToArray());
		foreach (var (row, detection) in ambiguous)
		{
			ct.ThrowIfCancellationRequested();
			gate?.Wait(ct);
			if (peers.TryGetValue(row.Bytes, out var matches) && matches.Length == 1)
			{
				var peer = matches[0];
				var input = detection.Candidates.Select(c => c.AsLayout()).FirstOrDefault(l => l is not null
					&& (l.Width, l.Height, l.Format, l.RowStrideBytes, l.BigEndian, l.LeftAligned) ==
					(peer.Width, peer.Height, peer.Format, peer.RowStrideBytes, peer.BigEndian, peer.LeftAligned)
					&& l.Bits <= peer.Bits);
				if (input is not null && sizes.Contains((input.Width, input.Height)))
				{
					input = input with { EffectiveBits = peer.Bits, WhiteLevelDn = (1 << peer.Bits) - 1 };
					try
					{
						using var stream = File.OpenRead(row.PathName);
						ReadMean(row, input, stream, ct);
						row.Signature = "peer";
						borrowed.Add(row.Revision);
						samples.Add((row, input, true));
						continue;
					}
					catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
					{
						row.Suggestion = "冲突";
					}
				}
			}
			readings.Add(new(row.Revision, row.Signature!, null, null, null, null, null, "低", "候选不唯一，请核对模板"));
		}

		if (revisions is not null)
			affectedSizes.UnionWith(samples.Where(s => revisions.Contains(s.Row.Revision)).Select(s => (s.Layout.Width,s.Layout.Height)));
		foreach (var group in samples.GroupBy(s => (s.Layout.Width, s.Layout.Height)))
		{
			if (revisions is not null && !affectedSizes.Contains(group.Key))
				continue;
			ct.ThrowIfCancellationRequested();
			var key = $"mean/{group.Key.Width}x{group.Key.Height}";
			var custom = catalog.Preference(key);
			var boundary = SceneBoundary.Estimate(group.Where(s => !borrowed.Contains(s.Row.Revision)).Select(s => s.Row.ScanMean!.Value / ((1 << s.Layout.Bits) - 1)),
				string.IsNullOrEmpty(custom) ? null : double.Parse(custom, System.Globalization.CultureInfo.InvariantCulture));
			var count = group.Count();
			foreach (var (row, layout, uncertain) in group)
			{
				var scale = (1 << layout.Bits) - 1;
				var level = row.ScanMean!.Value / scale;
				var predicted = boundary.Classify(level);
				row.Prediction = predicted;
				var conflict = row.Suggestion == "冲突" || !string.IsNullOrEmpty(row.Suggestion) && predicted is not null && row.Suggestion != predicted;
				var near = Math.Abs(level - boundary.Cut) < .03;
				var confidence = predicted is null || conflict || borrowed.Contains(row.Revision) ? "低" : uncertain || near || boundary.DarkCenter is null ? "中" : "高";
				var basis = $"{layout.Width}×{layout.Height} · {count} 张 · {boundary.Method} · 均值 {row.ScanMean:F2} DN ({level:P2})";
				basis += boundary.Conservative ? " · ≤12% 暗 / ≥20% 亮" : $" · 分界 {boundary.Cut * scale:F2} DN";
				if (boundary.DarkCenter is { } dark)
					basis += $" · 暗组中位 {dark * scale:F2} DN";
				if (!string.IsNullOrEmpty(row.Suggestion))
					basis += $" · 路径 {row.Suggestion}";
				if (conflict)
					basis += " · 线索冲突，请核对";
				if (borrowed.Contains(row.Revision))
					basis += " · 同批布局辅助，仅供预览";
				if (uncertain)
					basis += " · 布局或位深为估计值";
				readings.Add(new(row.Revision, row.Signature!, row.PreviewLayout, row.ScanMean, row.ScanSaturation,
					boundary.Conservative ? null : boundary.Cut * scale, predicted, confidence, basis));
			}
		}
		catalog.SaveReadings(readings);
		if (applyRules && rules.Length > 0)
			catalog.ApplyRules(work, rules, ct);
	}

	// Only publish evidence from a complete revision of the source.
	static void ReadMean(ResultRow row, Layout input, FileStream stream, CancellationToken ct)
	{
		var stats = FrameDecoder.MeasureBrightness(stream, input, ct);
		if (File.GetLastWriteTimeUtc(row.PathName).Ticks != row.Stamp || stream.Length != row.Bytes)
			throw new IOException("读取时源文件发生变化");
		row.ScanMean = stats.Mean;
		row.ScanSaturation = stats.Saturation;
		row.PreviewLayout = JsonSerializer.Serialize(input, Recipe.Json);
	}

	public async Task<long> AutoAnalyzeAsync(BatchEngine engine, int workers, Action<BatchProgress>? progress, CancellationToken ct)
	{
		// Require a second stable observation plus layout validation before scheduling an opted-in rule.
		var selected = catalog.Query(0, new(Group: "RAW"), 0, -1, false).Rows.Where(r => r.Issue == "" && r.AutoPlan is not null
			&& r.Template is not null && r.Scene is "flat" or "dark").ToArray();
		if (selected.Length == 0)
			return 0;
		await Task.Delay(500, ct);
		long last = 0;
		foreach (var group in selected.GroupBy(r => r.AutoPlan))
		{
			var recipe = Recipe.Parse(group.Key!);
			var completed = catalog.AlreadyMeasured(group.Key!);
			var stable = group.Where(r =>
			{
				var f = new FileInfo(r.PathName);
				return f.Exists && f.Length == r.Bytes && f.LastWriteTimeUtc.Ticks == r.Stamp
					&& r.Scene == recipe.Scene && !completed.Contains(r.Revision);
			}).ToList();
			if (stable.Count == 0)
				continue;
			last = catalog.Begin(recipe, stable, last);
			await engine.RunAsync(last, workers, progress, ct);
		}
		return last;
	}

	IEnumerable<string> Walk(string root, CancellationToken ct)
	{
		var pending = new Stack<string>();
		pending.Push(root);
		var nested = catalog.Roots().Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
		while (pending.TryPop(out var current))
		{
			ct.ThrowIfCancellationRequested();
			gate?.Wait(ct);
			foreach (var path in Directory.EnumerateFiles(current, "*", options))
			{
				ct.ThrowIfCancellationRequested();
				if (FrameDecoder.Supported(path))
					yield return path;
				else
					++this.SkippedFiles;
			}
			foreach (var folder in Directory.EnumerateDirectories(current, "*", options))
			{
				if (nested.Contains(folder) || File.Exists(Path.Combine(folder, "catalog.sqlite")) || File.Exists(Path.Combine(folder, "run.json"))
					|| (current.Equals(catalog.Folder, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(folder) is "exports" or "cache" or "backups"))
					continue;
				pending.Push(folder);
			}
		}
	}
}
