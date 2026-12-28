using Cis.Codecs;
using Cis.Core;
using Cis.Storage;
using Microsoft.VisualBasic.FileIO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cis.Batch;

/// <summary>
/// Read-only source discovery and metadata import.
/// </summary>
public sealed class Library(Catalog catalog)
{
	// Only named captures are imported. Repeated sites and dice remain independent assets.
	static readonly Regex capture = new(@"(?:^|/)(?<site>\d{1,3})/(?:[^/]+/)?|(?<lot>[A-Z]{2,5}\d{4})-(?<wafer>\d+[A-Z]\d+)|xPos_(?<die_x>-?\d+)_yPos_(?<die_y>-?\d+)",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	public int Import(IEnumerable<string> paths, Action<int>? progress, CancellationToken ct)
	{
		var inputs = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		var count = 0;
		foreach (var folder in inputs.Where(Directory.Exists))
		{
			var root = Path.TrimEndingDirectorySeparator(folder);
			catalog.Index(root, true, this.Read(root, this.Walk(root, ct), ct), n => progress?.Invoke(count + n), ct);
			count = catalog.Query(0, new(), 0, 0).Count;
		}
		foreach (var group in inputs.Where(File.Exists).Where(FrameDecoder.Supported).GroupBy(path => Path.GetDirectoryName(path)!))
			catalog.Index(group.Key, false, this.Read(group.Key, group, ct), null, ct);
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
			long bytes = 0, stamp = 0;
			try
			{
				bytes = file.Length;
				stamp = file.LastWriteTimeUtc.Ticks;
				using var stream = File.OpenRead(path);
				issue = FrameDecoder.Probe(stream, path);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				issue = ex.Message;
			}
			yield return new(relative, type, bytes, stamp, issue, JsonSerializer.Serialize(meta, Recipe.Json));
		}
	}

	public int Relocate(long rootId, string folder, CancellationToken ct)
	{
		var root = Path.GetFullPath(folder);
		var stamps = new Dictionary<long, long>();
		foreach (var asset in catalog.Query(0, new(), 0, -1, false).Rows.Where(a => a.RootId == rootId))
		{
			ct.ThrowIfCancellationRequested();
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
	}

	IEnumerable<string> Walk(string root, CancellationToken ct)
	{
		var pending = new Stack<string>();
		pending.Push(root);
		var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
		while (pending.TryPop(out var current))
		{
			ct.ThrowIfCancellationRequested();
			foreach (var path in Directory.EnumerateFiles(current, "*", options))
			{
				if (FrameDecoder.Supported(path))
					yield return path;
			}
			foreach (var folder in Directory.EnumerateDirectories(current, "*", options))
			{
				if (File.Exists(Path.Combine(folder, "catalog.sqlite")) || File.Exists(Path.Combine(folder, "run.json"))
					|| (current.Equals(catalog.Folder, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(folder) is "exports" or "cache" or "backups"))
					continue;
				pending.Push(folder);
			}
		}
	}
}
