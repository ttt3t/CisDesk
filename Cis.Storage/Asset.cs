using Cis.Core;

namespace Cis.Storage;

/// <summary>
/// A path in the catalog. Revision and metadata in a run are frozen at submission.
/// </summary>
public class Asset
{
	public long Id { get; set; }
	public long RootId { get; set; }
	public string Root { get; set; } = "";
	public string RelativePath { get; set; } = "";
	public string Type { get; set; } = "";
	public long Revision { get; set; }
	public long Bytes { get; set; }
	public long Stamp { get; set; }
	public string? Hash { get; set; }
	public string Issue { get; set; } = "";
	public string Meta { get; set; } = "{}";
	public string? Template { get; set; }
	public string? Scene { get; set; }
	public string PathName => Path.Combine(this.Root, this.RelativePath);
	public string Name => Path.GetFileName(this.RelativePath);
	public bool Raw => this.Type == "RAW";

	public Recipe Resolve(Recipe draft)
	{
		if (!this.Raw)
			return draft;
		var scene = this.Scene switch { "other" => "unknown", null => draft.Scene, _ => this.Scene };
		return draft with
		{
			Input = this.Template is not null ? System.Text.Json.JsonSerializer.Deserialize<Layout>(this.Template, Recipe.Json)
				: draft.Tests is null || draft.Input?.Fits(this.Bytes) == true ? draft.Input : null,
			Scene = scene,
			Limits = this.Scene == "other" ? new() : draft.Limits,
		};
	}
}
