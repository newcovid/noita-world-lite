using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>The local foreground drawn by Terraria and queried by cast and player collision.</summary>
internal static partial class TerrainPrediction
{
	private static long _drawFrame = -1;
	internal static uint ReadVersion { get; private set; }
	internal static int Count => LocalGround.Count;
	internal static void Clear()
	{
		if (LocalGround.Count > 0) Invalidate();
		LocalGround.Clear();
		_drawFrame = -1;
	}

	internal static bool TryMask(int x, int y, out ulong mask)
	{
		if (TryLocalChange(x, y, out var terrain)) { mask = terrain.Pixels; return true; }
		mask = 0;
		return false;
	}

	internal static void Drawn(int x, int y, ulong mask)
	{
		if (RuntimeDiagnostics.Observer is not { } observer || _drawFrame == NoitaWand.Frame) return;
		_drawFrame = NoitaWand.Frame;
		observer.Event("terrain_preview_drawn", new { frame = _drawFrame, x, y, mask });
	}

	private static void Invalidate()
	{
		ReadVersion++;
		if (!Lighting.UpdateEveryFrame) Main.renderNow = true;
	}
}
