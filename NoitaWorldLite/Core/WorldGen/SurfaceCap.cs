using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The original surface's twelve tile rows over one side block.</summary>
public sealed class SurfaceCap
{
	public const int Depth = 12;
	public string Name { get; }
	public int X { get; }
	public int BlockTop { get; }
	public int[] Surface { get; }
	public int Columns => Surface.Length - _lake.Count(v => v);
	private readonly bool[] _lake;

	public SurfaceCap(string name, int x, int width, int blockTop, int[] surface, Func<int, bool> lake = null)
	{
		Name = name;
		X = x;
		BlockTop = blockTop;
		Surface = new int[width];
		_lake = Enumerable.Range(x, width).Select(tx => lake?.Invoke(tx) == true).ToArray();
		Array.Copy(surface, x, Surface, 0, width);
	}

	public bool IsLake(int x) => x >= X && x < X + Surface.Length && _lake[x - X];

	public int Floor(int x) => Surface[x - X] + Depth - 1;

	/// <summary>Each falling-sand run needs its own base, including runs above a hollow in the cap.</summary>
	public static IEnumerable<int> SandSupports(IReadOnlyList<bool> falling, IReadOnlyList<bool> supporting = null)
	{
		for (int y = 0; y < falling.Count; y++)
			if (falling[y] && (y + 1 == falling.Count || !falling[y + 1] && supporting?[y + 1] != true))
				yield return y;
	}

	public bool Keeps(int x, int y, bool surfaceRoom = false) => !surfaceRoom && x >= X && x < X + Surface.Length &&
		!IsLake(x) && y >= Surface[x - X] && y < Surface[x - X] + Depth;
}
