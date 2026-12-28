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

	public int Import(IEnumerable<string> paths, Action<int>? progress, CancellationToken ct)
	{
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
		this.Recognize(ct);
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
				var dark = Regex.IsMatch(relative, @"(?i)(?<![a-z0-9])(?:dark|otpdark)(?![a-z0-9])");
				var light = Regex.IsMatch(relative, @"(?i)(?<![a-z0-9])(?:light|otplight|flat)(?![a-z0-9])");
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
						continue;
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
		this.Recognize(ct);
	}

	public void Recognize(CancellationToken ct)
	{
		var rules = catalog.Rules();
		if (rules.Length == 0)
			return;
		for (var skip = 0; ; skip += 200)
		{
			var rows = catalog.Query(0, new(Group: "RAW"), skip, 200, false).Rows;
			if (rows.Count == 0)
				break;
			foreach (var row in rows)
			{
				ct.ThrowIfCancellationRequested();
				gate?.Wait(ct);
				if (row.Issue != "" || row.Hash is not null)
					continue;
				var input = rules.FirstOrDefault(r => r.Matches(row.RelativePath) && r.Plan.Input!.Fits(row.Bytes))?.Plan.Input;
				if (input is null)
					continue;
				// Sparse two-row strips provide scene evidence only; they never produce a measurement.
				try
				{
					using var stream = File.OpenRead(row.PathName);
					var sample = SuggestScene(stream, row.PathName, input, ct);
					if (sample is null)
						continue;
					row.Suggestion = !string.IsNullOrEmpty(row.Suggestion) && row.Suggestion != sample ? "冲突" : sample;
				}
				catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
				{
					row.Suggestion = "冲突";
				}
			}
			catalog.ApplyRules(rows, rules, ct);
		}
	}

	public static string? SuggestScene(Stream stream, string path, Layout input, CancellationToken ct)
	{
		if (input.Height < 4 || input.Width < 8 || input.CfaAtFileOrigin == "UNKNOWN")
			return null;
		var values = new List<double>();
		double gradient = 0;
		for (var k = 1; k <= 3; ++k)
		{
			var first = input.FileHeaderBytes + (long)((input.Height - 2) * k / 4 & ~1) * input.RowStrideBytes;
			var strip = input with { FileHeaderBytes = first, FileTrailerBytes = stream.Length - first - 2L * input.RowStrideBytes,
				FrameCount = 1, FrameGapBytes = 0, Height = 2, ActiveRectXYWH = null };
			var frame = FrameDecoder.Decode(stream, path, strip, 0, ct);
			for (var y = 0; y < 2; ++y)
			{
				for (var x = 0; x < input.Width - 2; x += Math.Max(1, input.Width / 257) | 1)
				{
					var black = input.BlackLevelDn[frame.Phase(x,y)];
					var i = y * input.Width + x;
					var scale = input.WhiteLevelDn - black;
					values.Add((double)(frame.Samples[i] - black) / scale);
					gradient += (double)Math.Abs(frame.Samples[i] - frame.Samples[i + 2]) / scale;
				}
			}
		}
		values.Sort();
		if (values[values.Count / 10] >= .99)
			return "饱和";
		if (values[values.Count * 9 / 10] < .04)
			return "Dark";
		if (values[values.Count / 2] is > .18 and < .88 && gradient / values.Count < .03)
			return "Light";
		return null;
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
				if (FrameDecoder.Supported(path))
					yield return path;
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
