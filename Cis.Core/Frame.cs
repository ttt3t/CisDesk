namespace Cis.Core;

/// <summary>
/// Native samples in unchanged file coordinates. Ordinary images use straight RGBA.
/// </summary>
public sealed record Frame(int Width, int Height, int Bits, ushort[] Samples, Layout? Layout = null,
	int Orientation = 1, bool Gray = false, bool HasAlpha = false, string Space = "")
{
	public bool Raw => this.Layout is not null;
	public int FullScale => (1 << this.Bits) - 1;
	public int DisplayWidth => this.Orientation >= 5 ? this.Height : this.Width;
	public int DisplayHeight => this.Orientation >= 5 ? this.Width : this.Height;

	public (int X, int Y) Source(int x, int y) => this.Orientation switch
	{
		2 => (this.Width - 1 - x, y),
		3 => (this.Width - 1 - x, this.Height - 1 - y),
		4 => (x, this.Height - 1 - y),
		5 => (y, x),
		6 => (y, this.Height - 1 - x),
		7 => (this.Width - 1 - y, this.Height - 1 - x),
		8 => (this.Width - 1 - y, x),
		_ => (x, y),
	};

	public (int X, int Y) Display(int x, int y) => this.Orientation switch
	{
		6 => (this.Height - 1 - y, x),
		7 => (this.Height - 1 - y, this.Width - 1 - x),
		8 => (y, this.Width - 1 - x),
		_ => this.Source(x, y),
	};

	public int Phase(int x, int y) => ((y & 1) * 2 + (x & 1)) ^ this.Layout!.PhaseXor;

	public double Value(int i) => this.Raw ? this.Samples[i] : this.Gray ? this.Samples[4 * i]
		: (2126d * this.Samples[4 * i] + 7152d * this.Samples[4 * i + 1] + 722d * this.Samples[4 * i + 2]) / 10000;
}
