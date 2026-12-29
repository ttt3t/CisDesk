using Cis.Core;
using Dapper;
using System.Text.Json;

namespace Cis.Storage;

public sealed partial class Catalog
{
	public Recipe CurrentPlan()
	{
		using var db = this.Open();
		var saved = db.QueryFirstOrDefault<string>("SELECT Json FROM TestPlan ORDER BY Id DESC LIMIT 1");
		var plan = saved is null ? Recipe.NewProject() : Recipe.Parse(saved);
		return plan with { Input = this.DefaultLayout() };
	}

	public Layout? DefaultLayout() => this.Preference("default-layout") is { Length: > 0 } json
		? JsonSerializer.Deserialize<Layout>(json, Recipe.Json) : null;

	public Recipe SaveTests(Recipe edited)
	{
		var current = this.CurrentPlan();
		var next = edited.Upgrade() with { Input = null, Scene = current.Scene, Revision = current.Revision + 1 };
		next.Validate();
		this.Write((db,tx) => db.Execute("INSERT INTO TestPlan VALUES(@Revision,@created,@json)",
			new {next.Revision, created = DateTimeOffset.Now.ToString("O"), json = next.Serialize()},tx));
		return next with { Input = current.Input };
	}

	public IReadOnlyList<Recipe> Plans()
	{
		using var db = this.Open();
		return db.Query<string>("SELECT Json FROM TestPlan ORDER BY Id DESC").Select(Recipe.Parse).ToArray();
	}

	public void SetDefault(Layout? layout)
	{
		layout?.Validate();
		this.Remember("default-layout", layout is null ? "" : JsonSerializer.Serialize(layout, Recipe.Json));
	}

	// A prior calculation may supply only those parts whose keys match, on this exact source revision.
	public AnalysisResult? PreviousResult(ResultRow row, int frameIndex)
	{
		using var db = this.Open();
		var key = db.QueryFirstOrDefault<string>("""
			SELECT f.MeasurementKey FROM FrameResult f JOIN RunItem i ON f.RunId=i.RunId AND f.AssetId=i.AssetId
			JOIN RecipeSnapshot p ON i.PlanId=p.Id
			WHERE i.AssetId=@Id AND i.Revision=@Revision AND f.FrameIndex=@frameIndex AND i.RunId<@RunId
			AND json_extract(p.Json,'$.schemaVersion')=2 ORDER BY i.RunId DESC LIMIT 1
			""", new {row.Id,row.Revision,frameIndex,row.RunId});
		return key is null ? null : this.Load(key);
	}
}
