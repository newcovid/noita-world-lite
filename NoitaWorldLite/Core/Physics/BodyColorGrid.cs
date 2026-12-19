using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Physics;

/// <summary>Native Noita's display-only horizontal gap writes, in global row-major order.</summary>
internal static class BodyColorGrid
{
	/// <summary>Return the pixels whose final colour writes differ from the original cell.</summary>
	public static Dictionary<long, byte> Resolve<TBody>(
		BodyTileIndex<TBody> grid, Predicate<TBody> rotated, Func<int, int, ushort> materialAt,
		Dictionary<long, byte> reuseChanges = null) where TBody : class
	{
		var changes = reuseChanges ?? new Dictionary<long, byte>(CoordinateKeyComparer.Instance);
		changes.Clear();
		grid.VisitLeftEdges(rotated, (source, body, material) => ResolveEdge(grid, materialAt, changes, source, body, material));
		return changes;
	}

	public static Dictionary<long, byte> ResolveInBox<TBody>(
		BodyTileIndex<TBody> grid, int minTileX, int minTileY, int maxTileX, int maxTileY,
		Predicate<TBody> rotated, Func<int, int, ushort> materialAt,
		Dictionary<long, byte> reuseChanges) where TBody : class
	{
		var changes = reuseChanges ?? new Dictionary<long, byte>(CoordinateKeyComparer.Instance);
		changes.Clear();
		grid.VisitLeftEdgesInBox(minTileX, minTileY, maxTileX, maxTileY, rotated,
			(source, body, material) => ResolveEdge(grid, materialAt, changes, source, body, material));
		return changes;
	}

	private static void ResolveEdge<TBody>(
		BodyTileIndex<TBody> grid, Func<int, int, ushort> materialAt, Dictionary<long, byte> changes,
		long source, TBody body, ushort material) where TBody : class
	{
		const byte current = NormalBodyColorMap.Current, left1 = NormalBodyColorMap.Left1, left2 = NormalBodyColorMap.Left2;
		int x = (int)(source >> 32), y = (int)source;
		if (x < int.MinValue + 3) return;
		long nearest = Key(x - 1, y);
		bool occupied = grid.TryGet(nearest, out _, out ushort leftMaterial);
		if (occupied && leftMaterial == material) return;
		int distance = Same(x - 2) ? 1 : Same(x - 3) ? 2 : 0;
		if (distance == 0 || (!occupied && materialAt(x - 1, y) == material)) return;

		// Only a source one cell to our right can win against our one-cell fill.
		byte writes = distance == 2 ? left2 : (byte)0;
		if (x == int.MaxValue || (changes.GetValueOrDefault(Key(x + 1, y)) & left2) == 0)
			writes |= left1;
		changes[source] = (byte)(changes.GetValueOrDefault(source, current) | writes);
		if (occupied)
			Clear(nearest, distance == 2 ? current | left1 : current);
		if (distance == 2) {
			long second = Key(x - 2, y);
			if (grid.TryGet(second, out _, out _)) Clear(second, current);
		}

		bool Same(int neighbour) => grid.TryGet(Key(neighbour, y), out var owner, out ushort otherMaterial) &&
			ReferenceEquals(owner, body) && otherMaterial == material;

		void Clear(long coordinate, int flags) =>
			changes[coordinate] = (byte)(changes.GetValueOrDefault(coordinate, current) & ~flags);
	}

	private static long Key(int x, int y) => (long)x << 32 | (uint)y;
}
