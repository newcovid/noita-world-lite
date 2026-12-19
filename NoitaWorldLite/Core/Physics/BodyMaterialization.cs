using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>The native passes camera gates and Noita's transfer from body cells to ordinary material.</summary>
public static class BodyMaterialization
{
	public readonly record struct Pixel(int X, int Y, ushort Material, uint Colour, bool Placed);

	/// <summary>The same 64-cell truncation and one-tile padding as the native camera activation rectangle.</summary>
	public static Vector2 CameraCenter(int x, int y, int width, int height) => new(
		((int)(x - width / 2.0) / 64 - 1) * 64 + (width + 128) * .5f,
		((int)(y - height / 2.0) / 64 - 1) * 64 + (height + 128) * .5f);

	public static bool AdvanceCamera(ref Vector2 previous, Vector2 current)
	{
		if (Vector2.DistanceSquared(previous, current) <= 512 * 512) return false;
		previous = current;
		return true;
	}

	/// <summary>A static body stays. Sleeping bodies qualify from 350 px, awake bodies from 750 px.</summary>
	public static bool Eligible(bool isStatic, bool awake, Vector2 origin, IReadOnlyList<Vector2> cameras)
	{
		if (isStatic || cameras.Count == 0) return false;
		float limit = awake ? 750 * 750 : 350 * 350;
		foreach (var camera in cameras)
			if (Vector2.DistanceSquared(origin, camera) < limit) return false;
		return true;
	}

	/// <summary>
	/// Release each cell from the physical grid, then create its replacement only where empty. A rotated body also
	/// closes horizontal gaps of one or two pixels, using the current source cell's colour. Duplicate projected cells
	/// retain their original last-owner semantics. Callbacks supply the rest of the world and commit successful writes.
	/// </summary>
	public static int Transfer(IReadOnlyList<Pixel> pixels, ushort target, bool rotated,
		Func<int, int, ushort> read, Func<int, int, ushort, uint, bool> create)
	{
		var own = new Dictionary<long, int>();
		for (int i = 0; i < pixels.Count; i++)
			if (pixels[i].Placed) own[Key(pixels[i].X, pixels[i].Y)] = i;
		ushort At(int x, int y) => own.TryGetValue(Key(x, y), out int index) ? pixels[index].Material : read(x, y);
		int count = 0;
		for (int i = 0; i < pixels.Count; i++) {
			Pixel pixel = pixels[i];
			long key = Key(pixel.X, pixel.Y);
			if (own.TryGetValue(key, out int owner) && owner == i) own.Remove(key);
			ushort material = target != 0 ? target : pixel.Material;
			void Put(int x) {
				if (At(x, pixel.Y) == 0 && create(x, pixel.Y, material, pixel.Colour)) count++;
			}
			Put(pixel.X);
			if (!rotated || pixel.X < int.MinValue + 3) continue;
			bool Same(int x) => At(x, pixel.Y) is var m && (m == material || m == pixel.Material);
			if (Same(pixel.X - 2)) Put(pixel.X - 1);
			else if (Same(pixel.X - 3)) { Put(pixel.X - 1); Put(pixel.X - 2); }
		}
		return count;
	}

	private static long Key(int x, int y) => (long)x << 32 | (uint)y;
}
