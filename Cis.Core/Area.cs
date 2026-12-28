namespace Cis.Core;

/// <summary>
/// Zero-based file coordinates, with exclusive right and bottom edges.
/// </summary>
public readonly record struct Area(int X, int Y, int Width, int Height)
{
	public int Right => this.X + this.Width;
	public int Bottom => this.Y + this.Height;
	public bool Contains(int x, int y) => x >= this.X && x < this.Right && y >= this.Y && y < this.Bottom;

	public static Area From(int[] a)
	{
		if (a is not [>= 0, >= 0, > 0, > 0] || (long)a[0] + a[2] > int.MaxValue || (long)a[1] + a[3] > int.MaxValue)
			throw new InvalidDataException("矩形应为非负原点和正宽高 [x,y,w,h]");
		return new(a[0], a[1], a[2], a[3]);
	}

	public Area Inside(Area bounds)
	{
		if (!bounds.Contains(this.X, this.Y) || this.Right > bounds.Right || this.Bottom > bounds.Bottom)
			throw new InvalidDataException($"矩形越界 ({this.X},{this.Y},{this.Width},{this.Height})");
		return this;
	}

	public Area Intersect(Area other)
	{
		var x = Math.Max(this.X, other.X);
		var y = Math.Max(this.Y, other.Y);
		var w = Math.Min(this.Right, other.Right) - x;
		var h = Math.Min(this.Bottom, other.Bottom) - y;
		if (w <= 0 || h <= 0)
			throw new InvalidDataException("检测区域与有效区无交集");
		return new(x, y, w, h);
	}
}
