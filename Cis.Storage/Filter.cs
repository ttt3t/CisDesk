namespace Cis.Storage;

/// <summary>
/// Shared query for the grid, batch selection and export.
/// </summary>
public sealed record Filter(string Text = "", string Group = "全部", string Sort = "Id", bool Descending = false,
	string Field = "Bad", string Operator = "", double Value = 0, string Field2 = "Lines", string Operator2 = "",
	double Value2 = 0, bool Either = false, string Then = "Id", long Compare = 0, string? Site = null, string? Scene = null);
