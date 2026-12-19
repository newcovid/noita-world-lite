using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

internal static class ClientTerrainView
{
	internal static int ViewWidth => Math.Clamp((int)Math.Ceiling(Main.screenWidth / Math.Max(.1f, Main.GameViewMatrix.Zoom.X)), 320, 4096);
	internal static int ViewHeight => Math.Clamp((int)Math.Ceiling(Main.screenHeight / Math.Max(.1f, Main.GameViewMatrix.Zoom.Y)), 200, 2160);

	internal static ChunkRect VisibleRegion()
	{
		Vector2 center = Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) / 2;
		return TerrainView.Region((int)(center.X / 16), (int)(center.Y / 16), ViewWidth, ViewHeight,
			0, 0, Main.maxTilesX, Main.maxTilesY, false);
	}
}
