using System;

namespace NoitaWorld.Core.Cells;

/// <summary>The complete body bridge pixel list, frozen by its owner before grid workers run.</summary>
public sealed class BodyBurnSource
{
	private readonly (int X, int Y)[] _pixels;
	public float Mass { get; }
	public int Count => _pixels.Length;
	public BodyBurnSource(float mass, bool isStatic, ReadOnlySpan<(int X, int Y)> pixels)
	{
		Mass = isStatic ? 1 : mass;
		_pixels = pixels.ToArray();
	}

	public (int X, int Y) Pixel(int index) => _pixels[index];
}

/// <summary>Noita's immutable worker request; the host samples and executes it after the grid passes.</summary>
public readonly record struct BodyBurnExplosion(BodyBurnSource Source, float Radius, int SparksMin, int SparksMax, int Additional)
{
	public static BodyBurnExplosion? Plan(BodyBurnSource source, float power, float radiusMin)
	{
		if (source == null || source.Count == 0) return null;
		float radius = Math.Min(75, MathF.Sqrt(power * source.Mass));
		if (!(radius > radiusMin)) return null;
		float basis = Math.Min(200, source.Mass);
		float area = radius * MathF.PI * radius * 0.075f;
		int additional = Math.Min(49, (int)(source.Count / area));
		return new(source, radius, (int)(basis / 1.2f), (int)(basis * 1.2f), additional);
	}

	/// <param name="pick">One draw in [0, Count - 1], with replacement, from the host's global RNG.</param>
	public (int X, int Y)[] Centres(int x, int y, Func<int, int> pick)
	{
		var points = new (int X, int Y)[Additional + 1];
		points[0] = (x, y);
		for (int i = 1; i < points.Length; i++) points[i] = Source.Pixel(pick(Source.Count));
		// The native small-list insertion sort keeps equal distances in their sampled order.
		// Larger native introsort lists can order ties differently; global RNG parity is not assumed.
		long Distance((int X, int Y) p) => ((long)p.X - x) * (p.X - (long)x) + ((long)p.Y - y) * (p.Y - (long)y);
		if (points.Length > 32) Array.Sort(points, (a, b) => Distance(a).CompareTo(Distance(b)));
		else for (int i = 1; i < points.Length; i++) {
			var value = points[i];
			int j = i;
			while (j > 0 && Distance(value) < Distance(points[j - 1])) { points[j] = points[j - 1]; j--; }
			points[j] = value;
		}
		return points;
	}
}
