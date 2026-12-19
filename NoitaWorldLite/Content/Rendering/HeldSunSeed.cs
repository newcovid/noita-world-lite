using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Rendering;

/// <summary>The selected Sun Seed projects the stock aperture at the holder's hand.</summary>
internal static class HeldSunSeed
{
	private const int HotbarSlots = 10, FrameSize = 32;
	private const float Pivot = FrameSize * 0.5f;
	private static readonly uint Tint = (Color.White * 0.9f).PackedValue;

	internal static bool IsHeld(Player player)
	{
		if (player is not { active: true, dead: false, ghost: false }) return false;
		int slot = player.selectedItem;
		return (uint)slot < HotbarSlots && player.inventory[slot] is { IsAir: false, ModItem: NoitaThing { IsSunSeed: true } } &&
			!PlayerCessation.IsAbsent(player) && player.GetModPlayer<PlayerShape>().Shape == null;
	}

	internal static void SubmitApertures(int width, int height, Matrix worldToScreen)
	{
		if (!ScenePostEffects.CapturesFog) return;
		// Bound the rotated quad conservatively in screen space before using a shared mask slot.
		float radius = Pivot * NoitaScale.Px * MathF.Sqrt(2f);
		float marginX = radius * MathF.Sqrt(worldToScreen.M11 * worldToScreen.M11 + worldToScreen.M21 * worldToScreen.M21);
		float marginY = radius * MathF.Sqrt(worldToScreen.M12 * worldToScreen.M12 + worldToScreen.M22 * worldToScreen.M22);
		foreach (Player player in Main.ActivePlayers) {
			if (!IsHeld(player)) continue;
			float aim = HeldWandLayer.AimAngle(player);
			Vector2 grip = HeldWandLayer.GripWorld(player, aim);
			Vector2 screen = Vector2.Transform(grip, worldToScreen);
			if (!float.IsFinite(screen.X) || !float.IsFinite(screen.Y) || screen.X + marginX < 0f || screen.X - marginX > width || screen.Y + marginY < 0f || screen.Y - marginY > height)
				continue;
			var aperture = new DrawPart(DrawPart.SunSeedFogAtlas, 0, 1, FrameSize, FrameSize, grip.X, grip.Y, aim,
				Pivot, Pivot, NoitaScale.Px, NoitaScale.Px, 0, Tint, 0, Picture: DrawPictureKind.FogAperture);
			NoitaLocalLights.SubmitFogAperture(aperture);
		}
	}
}
