using Microsoft.Xna.Framework;
using NoitaWorld.Core;
using Terraria;

namespace NoitaWorld.Content;

internal static class WorldLight
{
	public static Color At(Vector2 position)
	{
		if (Main.gameMenu)
			return Color.White;
		if (!Lighting.NotRetro)
			return Lighting.GetColor((int)(position.X / WorldScale.TileWorldPixels), (int)(position.Y / WorldScale.TileWorldPixels));
		return new Color(Lighting.GetSubLight(position) * Lighting.GlobalBrightness);
	}
}
