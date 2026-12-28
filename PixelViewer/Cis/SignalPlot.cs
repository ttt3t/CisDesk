using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System;
using System.Linq;

namespace Carina.PixelViewer.Cis;

/// <summary>
/// Per-phase profile, retaining the extrema in each display column.
/// </summary>
sealed class SignalPlot : Control
{
	static readonly Pen[] pens = [ new(Brushes.OrangeRed, 1), new(Brushes.LimeGreen, 1), new(Brushes.Turquoise, 1), new(Brushes.CornflowerBlue, 1) ];

	internal double[][] Values { get; set; } = [];

	public override void Render(DrawingContext context)
	{
		var size = this.Bounds.Size;
		context.FillRectangle(Brush.Parse("#14263C"), new Rect(size));
		if (this.Values.Length == 0 || size.Width < 2 || size.Height < 2)
			return;
		var valid = this.Values.SelectMany(v => v).Where(double.IsFinite);
		var lo = valid.DefaultIfEmpty(0).Min();
		var hi = valid.DefaultIfEmpty(1).Max();
		double Y(double v) => 5 + (size.Height - 10) * (1 - (v - lo) / Math.Max(1e-6, hi - lo));
		for (var phase = 0; phase < this.Values.Length; ++phase)
		{
			var values = this.Values[phase];
			var stride = Math.Max(1, (int)Math.Ceiling(values.Length / size.Width));
			Point? previous = null;
			for (var i = 0; i < values.Length; i += stride)
			{
				var min = double.PositiveInfinity;
				var max = double.NegativeInfinity;
				for (var j = i; j < Math.Min(i + stride, values.Length); ++j)
				{
					if (!double.IsFinite(values[j]))
						continue;
					min = Math.Min(min, values[j]);
					max = Math.Max(max, values[j]);
				}
				if (!double.IsFinite(max))
					continue;
				var x = i * size.Width / values.Length;
				var p = new Point(x, Y(max));
				if (previous.HasValue)
					context.DrawLine(pens[phase], previous.Value, p);
				previous = new Point(x, Y(min));
				context.DrawLine(pens[phase], p, previous.Value);
			}
		}
	}
}
