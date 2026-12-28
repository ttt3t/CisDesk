namespace Cis.Storage;

/// <summary>
/// Shared query for the grid, batch selection and export.
/// </summary>
public sealed record Filter(string Text = "", string Group = "全部", string Sort = "Id", bool Descending = false,
	string Field = "Bad", string Operator = "", double Value = 0, string Field2 = "Lines", string Operator2 = "",
	double Value2 = 0, bool Either = false, string Then = "Id", long Compare = 0, string? Site = null, string? Scene = null,
	Dictionary<string, string>? Columns = null, Dictionary<string, string[]>? Choices = null,
	string[]? Order = null, double? Reference = null, double? Low = null, double? High = null,
	string[]? Visible = null, Dictionary<string, double>? Widths = null, bool Collapsed = false)
{
	public bool Narrowed => Text.Length != 0 || Group != "全部" || !string.IsNullOrWhiteSpace(Site)
		|| !string.IsNullOrWhiteSpace(Scene) || Operator.Length != 0 || Operator2.Length != 0 || Columns?.Count > 0 || Choices?.Count > 0;
}
