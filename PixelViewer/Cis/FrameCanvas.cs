using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using global::Cis.Core;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Globalization;

namespace Carina.PixelViewer.Cis;

/// <summary>
/// Viewport in device independent pixels. Defect geometry always belongs to the encoded frame.
/// </summary>
sealed class FrameCanvas : Control
{
	static readonly Pen bright = new(Brushes.OrangeRed, 1.7);
	static readonly Pen dark = new(Brushes.DeepSkyBlue, 1.7);
	static readonly Pen line = new(Brushes.Gold, 2);
	static readonly Pen cluster = new(Brushes.SpringGreen, 2);
	static readonly Pen cursor = new(Brushes.White, 1);
	WriteableBitmap? bitmap;
	Point? drag;
	Point? selected;
	Point? center;
	double zoom = 1;

	internal event Action<int, int>? Located;
	internal event Action? ViewChanged;
	internal Frame? Data { get; private set; }
	internal IReadOnlyList<Defect> Details { get; set; } = [];
	internal HashSet<string> Layers { get; set; } = [];
	internal double PhysicalScale => this.Scale * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
	internal byte[]? Buffer { get; private set; }

	internal void OneToOne()
	{
		this.zoom /= this.PhysicalScale;
		this.InvalidateVisual();
		this.ViewChanged?.Invoke();
	}

	internal bool HideMarks { get; set; }
	internal bool HideImage { get; set; }
	internal int X { get; private set; }
	internal int Y { get; private set; }

	// Fit with a small gutter, then apply the user's zoom around the selected file pixel.
	double Scale => this.Data is { } f ? this.zoom * Math.Max(.00001, Math.Min(this.Bounds.Width / f.DisplayWidth, this.Bounds.Height / f.DisplayHeight)) : 1;

	internal void Clear()
	{
		this.bitmap?.Dispose();
		this.bitmap = null;
		this.Buffer = null;
		this.Data = null;
		this.Details = [];
		this.center = null;
		this.selected = null;
		this.InvalidateVisual();
	}

	internal void Display(Frame data, byte[] pixels, int step, IReadOnlyList<Defect> details, bool preserveView = false)
	{
		var reset = this.Data != data && !preserveView;
		this.bitmap?.Dispose();
		this.Data = data;
		this.Details = details;
		var w = (data.DisplayWidth + step - 1) / step;
		var h = (data.DisplayHeight + step - 1) / step;
		this.Buffer = pixels;
		RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
		this.bitmap = new(new(w, h), new(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
		using (var buffer = this.bitmap.Lock())
		{
			for (var i = 0; i < h; ++i)
				Marshal.Copy(pixels, i * w * 4, buffer.Address + i * buffer.RowBytes, w * 4);
		}
		if (reset)
			this.Fit();
		this.InvalidateVisual();
	}

	internal void Fit()
	{
		if (this.Data is not { } data)
			return;
		this.zoom = 1;
		this.center = new(data.DisplayWidth * .5, data.DisplayHeight * .5);
		this.selected = null;
		this.InvalidateVisual();
		this.ViewChanged?.Invoke();
	}

	internal void Locate(int x, int y, int extent = 0)
	{
		if (this.Data is not { } f || (uint)x >= f.Width || (uint)y >= f.Height)
			return;
		this.X = x;
		this.Y = y;
		this.selected = new(x, y);
		if (extent > 0)
		{
			var (u, v) = f.Display(x, y);
			this.center = new(u + .5, v + .5);
			this.zoom = Math.Clamp((double)Math.Min(f.Width, f.Height) / Math.Max(15, extent * 1.3), 1, 2048);
		}
		this.Located?.Invoke(x, y);
		this.InvalidateVisual();
		this.ViewChanged?.Invoke();
	}

	internal void Sync(FrameCanvas source)
	{
		if (source.Data is null || this.Data is null || this.Data.Width != source.Data.Width || this.Data.Height != source.Data.Height)
			return;
		this.zoom = source.zoom;
		this.center = source.center;
		this.selected = source.selected;
		this.InvalidateVisual();
	}

	protected override void OnPointerMoved(PointerEventArgs e)
	{
		if (this.drag is not { } previous || this.center is null)
			return;
		var p = e.GetPosition(this);
		this.center = this.center.Value - (p - previous) / this.Scale;
		this.drag = p;
		this.InvalidateVisual();
		this.ViewChanged?.Invoke();
	}

	protected override void OnPointerPressed(PointerPressedEventArgs e)
	{
		if (this.Data is not { } f || this.center is not { } center)
			return;
		this.Focus();
		var p = e.GetPosition(this);
		var u = (int)Math.Floor(center.X + (p.X - this.Bounds.Width / 2) / this.Scale);
		var v = (int)Math.Floor(center.Y + (p.Y - this.Bounds.Height / 2) / this.Scale);
		var (x, y) = f.Source(u, v);
		this.Locate(x, y);
		this.drag = p;
		e.Pointer.Capture(this);
		e.Handled = true;
	}

	protected override void OnPointerReleased(PointerReleasedEventArgs e)
	{
		this.drag = null;
		e.Pointer.Capture(null);
	}

	protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
	{
		if (this.center is not { } center)
			return;
		var offset = e.GetPosition(this) - new Point(this.Bounds.Width / 2, this.Bounds.Height / 2);
		var previous = this.Scale;
		this.zoom = Math.Clamp(this.zoom * Math.Pow(1.25, e.Delta.Y), .001, 4096);
		this.center = center + offset * (1 / previous - 1 / this.Scale);
		this.InvalidateVisual();
		this.ViewChanged?.Invoke();
		e.Handled = true;
	}

	internal void Export(string fileName, bool annotations)
	{
		if (this.Data is not { } frame)
			return;
		using var target = new RenderTargetBitmap(new(frame.DisplayWidth, frame.DisplayHeight), new(96,96));
		using (var context = target.CreateDrawingContext())
			this.Draw(context, new Rect(0,0,frame.DisplayWidth,frame.DisplayHeight), 1, new Point(frame.DisplayWidth / 2d, frame.DisplayHeight / 2d), annotations);
		target.Save(fileName, PngBitmapEncoderOptions.Default);
	}

	public override void Render(DrawingContext context) =>
		this.Draw(context, new Rect(this.Bounds.Size), this.Scale, this.center, !this.HideMarks);

	void Draw(DrawingContext context, Rect bounds, double s, Point? origin, bool annotations)
	{
		context.FillRectangle(Brushes.Transparent, bounds);
		if (this.Data is not { } f || this.bitmap is null || origin is not { } center)
			return;
		using var clip = context.PushClip(bounds);
		Point Project(int x, int y)
		{
			var (u,v) = f.Display(x,y);
			return new((u + .5 - center.X) * s + bounds.Width / 2, (v + .5 - center.Y) * s + bounds.Height / 2);
		}
		if (!this.HideImage)
			context.DrawImage(this.bitmap, new Rect(bounds.Width / 2 - center.X * s, bounds.Height / 2 - center.Y * s,
				f.DisplayWidth * s, f.DisplayHeight * s));
		if (!annotations)
			return;
		if (this.Layers.Count > 0)
		{
			foreach (var d in this.Details)
			{
				if (d.Removed)
					continue;
				var kind = d.Kind == "point" ? d.Bright == 0 ? "暗点" : "亮点" : d.Kind switch
				{
					"row" => "坏行", "column" => "坏列", "cluster" => "簇框", "roi" => "ROI", "review" => "人工", _ => "差异",
				};
				if (!this.Layers.Contains(kind))
					continue;
				var a = Project(d.X, d.Y);
				if (d.Kind is "review" or "change")
				{
					context.DrawEllipse(null, d.Kind == "review" ? cluster : dark, a, 8, 8);
					continue;
				}
				if (d.Kind == "point")
				{
					if (!bounds.Contains(a))
						continue;
					var r = Math.Clamp(s * .4, 3, 7);
					if (d.Bright == 0)
						context.DrawEllipse(null, dark, a, r, r);
					else
					{
						context.DrawLine(bright, a - new Vector(r, 0), a + new Vector(r, 0));
						context.DrawLine(bright, a - new Vector(0, r), a + new Vector(0, r));
					}
					continue;
				}
				var b = Project(d.X + d.Width - 1, d.Y + d.Height - 1);
				if (d.Kind is "cluster" or "roi")
				{
					context.DrawRectangle(null, d.Kind == "roi" ? dark : cluster, new Rect(a, b).Normalize().Inflate(Math.Max(3, s / 2)));
					if (this.Layers.Contains("编号") && (d.Kind != "roi" || d.Reason.Length > 0))
						context.DrawText(new FormattedText(d.Kind == "roi" ? d.Reason : $"#{d.Cluster}", CultureInfo.CurrentCulture,
							FlowDirection.LeftToRight, Typeface.Default, 12, Brushes.White), a);
				}
				else
					context.DrawLine(line, a, b);
			}
		}
		if (this.Layers.Contains("选中框") && this.selected is { } p)
		{
			var c = Project((int)p.X, (int)p.Y);
			context.DrawEllipse(null, cursor, c, 10, 10);
		}
	}
}
