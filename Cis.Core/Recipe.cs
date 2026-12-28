using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cis.Core;

/// <summary>
/// Immutable measurement and limit snapshot. A missing input means that no RAW layout was confirmed.
/// </summary>
public sealed record Recipe
{
	// Equivalent percentages such as 60% and 60.00% must hash to the same measurement key.
	sealed class NumericDecimal : JsonConverter<decimal>
	{
		public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDecimal();
		public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
			writer.WriteRawValue(value.ToString("G29", System.Globalization.CultureInfo.InvariantCulture));
	}

	public int SchemaVersion { get; init; } = 1;
	public string RecipeId { get; init; } = "统计";
	public string AlgorithmVersion { get; init; } = "flat-median-v1";
	public string Scene { get; init; } = "unknown";
	public Layout? Input { get; init; }
	public Detection Detection { get; init; } = new();
	public Limits Limits { get; init; } = new();
	public ImageRules Image { get; init; } = new();
	public string FramePolicy { get; init; } = "all_must_pass";
	public string Author { get; init; } = Environment.UserName;
	public string Note { get; init; } = "";
	public int Grid { get; init; } = 3;
	public double CenterFraction { get; init; } = .10;
	public int[][] Regions { get; init; } = [];
	public int[][] Masks { get; init; } = [];
	public int[]? TestRect { get; init; }
	public bool ClipBlack { get; init; }
	public bool ExcludeDefectsFromStats { get; init; }

	public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
	{
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		RespectNullableAnnotations = true,
		Converters = { new NumericDecimal() },
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	public static string Digest(string text) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

	public static Recipe Parse(string json)
	{
		var recipe = JsonSerializer.Deserialize<Recipe>(json, Json) ?? throw new InvalidDataException("配置为空");
		recipe.Validate();
		return recipe;
	}

	public string Serialize(bool indent = false) =>
		JsonSerializer.Serialize(this, indent ? new(Json) { WriteIndented = true } : Json);

	// Only settings which affect this data domain belong in a measurement key.
	public string MeasurementKey(bool raw) =>
		Digest(JsonSerializer.Serialize(new
		{
			engine = "cis-1.0-q16-15.1.2", this.AlgorithmVersion, raw,
			input = raw ? this.Input : null, scene = raw ? this.Scene : "image",
			detection = raw && this.Scene != "unknown" ? this.Detection : null,
			image = raw ? null : this.Image with { Limits = new() },
			this.Grid, this.CenterFraction, this.Regions, this.Masks, this.TestRect,
			clip = raw && this.ClipBlack, this.ExcludeDefectsFromStats,
		}, Json));

	public void Validate()
	{
		// reject unknown policies even when their numerical defaults happen to coincide
		if (this.SchemaVersion != 1 || this.AlgorithmVersion != "flat-median-v1" || this.FramePolicy != "all_must_pass"
			|| this.Scene is not ("flat" or "dark" or "unknown") || string.IsNullOrWhiteSpace(this.RecipeId))
			throw new InvalidDataException("不支持的方案版本、场景或帧策略，或缺少方案名");
		this.Input?.Validate();
		this.Detection.Validate();
		this.Image.Detection.Validate();
		this.Limits.Validate();
		this.Image.Limits.Validate();
		if (this.Grid is not (0 or 3 or 5) || this.CenterFraction is <= 0 or > 1
			|| this.Image.EdgeLimitPercent is <= 0 or > 100 || this.Image.DifferencePercent is <= 0 or > 100)
			throw new InvalidDataException("区域比例、网格或图像百分比无效");
		if (this.Detection.RelativeEnabled && this.Scene == "dark")
			throw new InvalidDataException("暗场不适用相对门槛");
		foreach (var rect in this.Regions.Concat(this.Masks))
			Area.From(rect);
		if (this.TestRect is not null)
			Area.From(this.TestRect);
	}
}
