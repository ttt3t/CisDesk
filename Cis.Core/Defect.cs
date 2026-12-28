namespace Cis.Core;

public sealed record Defect(string Kind, int X, int Y, int Width, int Height, int Count,
	int Valid = 0, int Run = 0, int Bright = 0, string Phase = "", double? Raw = null,
	double? Value = null, double? Reference = null, double? Delta = null, double? Threshold = null,
	bool Removed = false, int Cluster = 0, string Reason = "", double? CenterX = null, double? CenterY = null)
{
	public double Coverage => this.Valid == 0 ? 0 : (double)this.Count / this.Valid;
	public string Key => this.Kind switch { "row" => $"Y{this.Y}", "column" => $"X{this.X}", _ => $"{this.Kind}:{this.X},{this.Y}" };
}
