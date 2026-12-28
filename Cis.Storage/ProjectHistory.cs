using Cis.Core;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Cis.Storage;

/// <summary>
/// Local folder history. Ordinary source directories and explicit project directories keep their original entry paths.
/// </summary>
public sealed record ProjectHistory(string Folder)
{
	// Constants.
	const int Capacity = 30;
	const string FileName = "recent-projects.txt";


	/// <summary>Display the directory name and retain the whole path to distinguish namesakes.</summary>
	public string Name => Path.GetFileName(this.Folder) is { Length: > 0 } name ? name : this.Folder;


	/// <summary>Map a source directory to its local project without writing into the source.</summary>
	public static string CatalogFolder(string settings, string source) =>
		Path.Combine(settings, "Projects", Recipe.Digest(OperatingSystem.IsWindows() ? source.ToUpperInvariant() : source));


	/// <summary>Load recent entries or recover locally indexed folders on first use of the list.</summary>
	public static ProjectHistory[] Load(string settings)
	{
		var file = Path.Combine(settings, FileName);
		var paths = new List<string>();
		if (File.Exists(file))
			paths.AddRange(File.ReadLines(file));
		else
		{
			// The previous build kept one path. Its local databases also identify previously opened sources.
			var previous = Path.Combine(settings, "recent.txt");
			if (File.Exists(previous))
				paths.AddRange(File.ReadLines(previous));
			var catalogs = new[] { "Projects", "Examples" }.Select(folder => Path.Combine(settings, folder))
				.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateDirectories(folder))
				.Select(p => new FileInfo(Path.Combine(p, "catalog.sqlite"))).Where(info => info.Exists)
				.OrderByDescending(info => info.LastWriteTimeUtc).Take(Capacity);
			foreach (var catalog in catalogs)
			{
				var folder = catalog.DirectoryName!;
				if (Path.GetFileName(folder).Length == 64)
				{
					// Only hashed projects can be reopened by source path without losing the original catalog.
					using var db = new SqliteConnection(new SqliteConnectionStringBuilder
					{
						DataSource = catalog.FullName, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
					}.ToString());
					try
					{
						var source = db.QueryFirstOrDefault<string>("SELECT Path FROM SourceRoot WHERE Recursive=1 ORDER BY Id LIMIT 1");
						if (source is null)
							continue;
						if (CatalogFolder(settings, source) == folder)
							folder = source;
					}
					catch (SqliteException ex)
					{
						// One unavailable project must not prevent the user from opening the others.
						System.Diagnostics.Trace.TraceWarning($"Cannot read project history from {folder}: {ex.Message}");
						continue;
					}
				}
				paths.Add(folder);
			}
		}
		return paths.Where(Path.IsPathFullyQualified).Select(Path.TrimEndingDirectorySeparator)
			.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
			.Take(Capacity).Select(path => new ProjectHistory(path)).ToArray();
	}


	/// <summary>Remember a successful open once, at the front of the list.</summary>
	public static async Task RememberAsync(string settings, string path, CancellationToken cancellationToken)
	{
		var entries = await Task.Run(() => Load(settings), cancellationToken);
		var paths = entries.Select(item => item.Folder).Prepend(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
			.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
			.Take(Capacity);
		Directory.CreateDirectory(settings);
		await File.WriteAllLinesAsync(Path.Combine(settings, FileName), paths, cancellationToken);
	}
}
