using System;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public sealed partial class FallingGround
{
	private int MaterialHpAt(int x, int y) => MaterialAt(x, y) is var material and > 0 && MatterSystem.Rules is { } rules
		? rules.Hp[material] : 100;

	internal uint ShownColour(int x, int y) => ShownColourAt(y * _mask.GetLength(0) + x);

	internal uint ShownColourAt(int index) => Surface?.Encoded(index) == true ? Surface.Colors[index] : _rgba[index];

	internal bool IsCracked(int x, int y) => _pixelHp != null && _pixelHp[y * _mask.GetLength(0) + x] < MaterialHpAt(x, y);

	/// <summary>A native crack changes this cell's HP and current colour, which travel with subsequent fragments.</summary>
	internal void Crack(int x, int y)
	{
		LoseHp(x, y, 1);
		Recolour(x, y, (_, shown) => BodyPixels.CrackColour(shown));
	}
	internal void LoseHp(int x, int y, int amount)
	{
		if (amount <= 0) return;
		int width = _mask.GetLength(0), height = _mask.GetLength(1);
		if (_pixelHp == null) {
			_pixelHp = new int[_mask.Length];
			for (int iy = 0; iy < height; iy++)
				for (int ix = 0; ix < width; ix++) _pixelHp[iy * width + ix] = MaterialHpAt(ix, iy);
		}
		_pixelHp[y * width + x] -= amount;
	}

}
