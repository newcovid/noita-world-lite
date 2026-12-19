using System;
using System.Collections;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The connected Noita liquid to enclose, including its open surface without a backdrop.</summary>
public static class LiquidSeal
{
	/// <summary>A kept object holding a different liquid consumes incoming water without forming a solid merge tile.</summary>
	public static bool Isolate(int kind, int neighbourKind, int amount, bool breaksObject) =>
		breaksObject || amount > 0 && kind != neighbourKind;

	/// <summary>Liquid in one part of a kept object can be reached through its dry parts too.</summary>
	public static Dictionary<int, int> ObjectLiquids(int width, int height, IEnumerable<int> wetObjects,
		Func<int, int> objectType, Func<int, int> liquidMask)
	{
		var result = new Dictionary<int, int>();
		var part = new List<int>();
		foreach (int start in wetObjects) {
			if (result.ContainsKey(start)) continue;
			int type = objectType(start), mask = 0;
			if (type < 0) continue;
			part.Clear();
			part.Add(start);
			result[start] = 0;
			for (int i = 0; i < part.Count; i++) {
				int p = part[i], x = p % width, y = p / width;
				mask |= liquidMask(p);
				if (x > 0) Add(p - 1);
				if (x + 1 < width) Add(p + 1);
				if (y > 0) Add(p - width);
				if (y + 1 < height) Add(p + width);
			}
			foreach (int p in part) result[p] = mask;
			void Add(int p)
			{
				if (result.ContainsKey(p) || objectType(p) != type) return;
				result[p] = 0;
				part.Add(p);
			}
		}
		return result;
	}

	/// <summary>Submerged wet cells fill their coarse capacity; the waterline and raised puddles keep their pixel amount.</summary>
	public static byte LakeAmount(int waterPixels, int pixelY, float level) =>
		waterPixels > 0 && pixelY >= level ? (byte)255 : (byte)Math.Min(255, waterPixels * WorldScale.LiquidPerPixel);

	/// <summary>Fill the connected sealed basin to its source head, including the capacity of kept objects.</summary>
	public static void FillLake(int start, int width, int height, int levelRow, byte surfaceAmount,
		Func<int, bool> passable, Action<int, byte> fill) =>
		FillLake(start, width, height, levelRow, surfaceAmount, p => passable(p) ? WorldScale.FullTileMask : 0, fill);

	/// <summary>
	/// As above, through the open pixels of partly solid tiles too (<paramref name="open"/>: a tile's open pixels, row-major
	/// bits at WorldScale): a pocket the lake's water reaches pixel by pixel fills as the open tiles do, the way the matter
	/// would pour into it from the lake. Only wholly open tiles take water.
	/// </summary>
	public static void FillLake(int start, int width, int height, int levelRow, byte surfaceAmount,
		Func<int, ulong> open, Action<int, byte> fill)
	{
		const int N = WorldScale.NoitaPixelsPerTile;
		const ulong Full = WorldScale.FullTileMask;
		if (start < 0 || start >= width * height || start / width < levelRow || open(start) != Full) return;
		var reached = new OrderedCellMasks();
		var queue = new Queue<int>();
		Enter(start, Full);
		while (queue.Count > 0) {
			int p = queue.Dequeue(), x = p % width, y = p / width;
			ulong m = reached[p];
			ulong left = 0, right = 0, up = 0, down = 0;
			for (int k = 0; k < N; k++) {
				if ((m >> (k * N) & 1) != 0) left |= 1UL << (k * N + N - 1);
				if ((m >> (k * N + N - 1) & 1) != 0) right |= 1UL << (k * N);
				if ((m >> k & 1) != 0) up |= 1UL << ((N - 1) * N + k);
				if ((m >> ((N - 1) * N + k) & 1) != 0) down |= 1UL << k;
			}
			if (x > 0) Enter(p - 1, left);
			if (x + 1 < width) Enter(p + 1, right);
			if (y > levelRow) Enter(p - width, up);
			if (y + 1 < height) Enter(p + width, down);
		}
		foreach (var (p, m) in reached)
			if (open(p) == Full)
				fill(p, p / width == levelRow ? surfaceAmount : (byte)255);

		// the pixels of tile p the water reaches from seeds on its edge, spread over its open pixels
		void Enter(int p, ulong seeds)
		{
			ulong o = open(p) & Full, had = reached.GetValueOrDefault(p);
			ulong m = (seeds & o) | had;
			if (m == had)
				return;
			for (ulong grown = 0; grown != m;) {
				grown = m;
				for (int i = 0; i < N * N; i++)
					if ((m >> i & 1) != 0) {
						int px = i % N;
						ulong near = (i >= N ? 1UL << (i - N) : 0) | (i < N * (N - 1) ? 1UL << (i + N) : 0) |
							(px > 0 ? 1UL << (i - 1) : 0) | (px < N - 1 ? 1UL << (i + 1) : 0);
						m |= near & o;
					}
			}
			reached[p] = m;
			queue.Enqueue(p);
		}
	}

	public static int SkyBottom(int surface, Func<int, bool> solid, int fromY = 1)
	{
		int y = fromY;
		while (y < surface && !solid(y)) y++;
		return y;
	}

	public readonly record struct Cell(int Kind, bool Wet, bool Backdrop, bool Biome)
	{
		public bool Native => Wet && (Backdrop || Biome);
	}

	public static void Collect(int start, int width, int height, Func<int, Cell> cell, BitArray seen, List<int> body, int margin = 5)
	{
		body.Clear();
		Cell first = cell(start);
		if (!first.Native || seen[start])
			return;
		body.Add(start);
		seen[start] = true;
		for (int i = 0; i < body.Count; i++) {
			int p = body[i], x = p % width, y = p / width;
			if (x > margin) Add(p - 1);
			if (x + 1 < width - margin) Add(p + 1);
			if (y > margin) Add(p - width);
			if (y + 1 < height - margin) Add(p + width);
		}
		void Add(int p)
		{
			if (seen[p])
				return;
			Cell next = cell(p);
			if (!next.Native || next.Kind != first.Kind)
				return;
			seen[p] = true;
			body.Add(p);
		}
	}
}
