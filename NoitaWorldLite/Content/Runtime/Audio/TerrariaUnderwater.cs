using System;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

internal static class TerrariaUnderwater
{
	internal static (bool HeadWet, float LackOfAir) Sample(Player player)
	{
		// DrownCollision is shared with CheckDrowning. PixelLiquidContact adds actual and replicated Noita water/honey.
		if (player is not { active: true, dead: false, ghost: false } ||
			!Collision.DrownCollision(player.position, player.width, player.height, player.gravDir))
			return default;

		float lackOfAir = player.breathMax > 0 ? Math.Clamp(1f - (float)player.breath / player.breathMax, 0f, 1f) : 0f;
		return (true, lackOfAir);
	}
}
