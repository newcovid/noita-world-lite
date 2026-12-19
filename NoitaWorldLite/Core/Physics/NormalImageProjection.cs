using System;

namespace NoitaWorld.Core.Physics;

/// <summary>The image's unrotated corner in world pixels, and the physical body's double-precision angle.</summary>
public readonly record struct ImageGridPose(double X, double Y, double Angle)
{
	public bool Valid => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Angle) &&
		Math.Abs(X) <= 1e7 && Math.Abs(Y) <= 1e7 && Math.Abs(Angle) <= 1e6;
}

/// <summary>World-cell bounds of a projected image, excluding the transparent border.</summary>
public readonly record struct ImageGridBounds(int X, int Y, int Width, int Height);

/// <summary>One prepared image transform, shared by authoritative cell placement and visual rasterization.</summary>
public readonly struct ImageGridTransform
{
	private readonly double _x, _y, _sin, _cos;
	public ImageGridTransform(ImageGridPose pose)
	{
		_x = (pose.X - NormalImageProjection.OriginX) / NormalImageProjection.RateX;
		_y = (pose.Y - NormalImageProjection.OriginY) / NormalImageProjection.RateY;
		_sin = Math.Sin(pose.Angle); _cos = Math.Cos(pose.Angle);
	}
	public (int X, int Y) Cell(int x, int y) => Cell(ColumnTerms(x), RowTerms(y));

	internal (double Cos, double Sin) ColumnTerms(int x)
	{
		double dx = (x + .5) / NormalImageProjection.RateX;
		return (_cos * dx, _sin * dx);
	}

	internal (double Sin, double Cos) RowTerms(int y)
	{
		double dy = (y + .5) / NormalImageProjection.RateX;
		return (_sin * dy, _cos * dy);
	}

	// Keep the same grouping as the native conversion, particularly next to an integer cell boundary.
	internal (int X, int Y) Cell((double Cos, double Sin) column, (double Sin, double Cos) row) =>
		(checked((int)Math.Floor(NormalImageProjection.OriginX + NormalImageProjection.RateX * (_x + (column.Cos - row.Sin)))),
			checked((int)Math.Floor(NormalImageProjection.OriginY + NormalImageProjection.RateY * (_y + (column.Sin + row.Cos)))));
}

/// <summary>
/// Image projection: transform source pixel centres, floor world coordinates, and let later row-major source cells
/// replace earlier cells of the same body. The image uses the horizontal physics scale on both axes; the world
/// conversion retains the reference build's independently rounded horizontal/vertical scales.
/// </summary>
public static class NormalImageProjection
{
	internal const double OriginX = WorldScale.HalfPhysicsViewWidthD, OriginY = WorldScale.HalfPhysicsViewHeightD;
	public static readonly double RateX = (double)WorldScale.PhysicsViewWidth / (WorldScale.PhysicsViewWidth / PhysicsWorld.PxPerMeter),
		RateY = (double)WorldScale.PhysicsViewHeight / (WorldScale.PhysicsViewHeight / PhysicsWorld.PxPerMeter);
	public static readonly double AxisRatio = RateY / RateX;

	public static ImageGridPose FromAnchor(double x, double y, double angle, double pivotX, double pivotY)
	{
		double sin = Math.Sin(angle), cos = Math.Cos(angle);
		return new(x - (pivotX * cos - pivotY * sin), y - AxisRatio * (pivotX * sin + pivotY * cos), angle);
	}

	/// <summary>A reusable square holds every rotation, including a transparent pixel on each side.</summary>
	public static int CanvasSide(int width, int height)
	{
		if (width is < 1 or > 1024 || height is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(width));
		return (int)Math.Ceiling(Math.Sqrt((double)width * width + (double)height * height)) + 2;
	}

	/// <summary>
	/// Write source-index + 1 into a padded reusable canvas; zero is empty. The returned world bounds start at canvas
	/// (1,1). Occupancy is the source alpha, independent of material colour or its current lighting.
	/// </summary>
	public static ImageGridBounds Rasterize(ReadOnlySpan<uint> source, int width, int height, ImageGridPose pose,
		Span<int> canvas, int stride)
	{
		int side = CanvasSide(width, height);
		if (source.Length != checked(width * height) || !pose.Valid || stride < side || canvas.Length < checked(stride * side))
			throw new ArgumentException("Invalid physics-image projection.");
		canvas.Clear();
		var transform = new ImageGridTransform(pose);
		var a = transform.Cell(0, 0); var b = transform.Cell(width - 1, 0);
		var c = transform.Cell(width - 1, height - 1); var d = transform.Cell(0, height - 1);
		int left = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X)), right = Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X));
		int top = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y)), bottom = Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y));
		Span<(double Cos, double Sin)> columns = stackalloc (double, double)[width];
		for (int x = 0; x < width; x++)
			columns[x] = transform.ColumnTerms(x);
		for (int y = 0; y < height; y++) {
			var row = transform.RowTerms(y);
			for (int x = 0; x < width; x++) {
				int pixel = y * width + x;
				if (source[pixel] >> 24 == 0) continue;
				var (gx, gy) = transform.Cell(columns[x], row);
				canvas[(gy - top + 1) * stride + gx - left + 1] = pixel + 1;
			}
		}
		return new(left, top, right - left + 1, bottom - top + 1);
	}
}
