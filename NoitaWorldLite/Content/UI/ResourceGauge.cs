using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.UI;

/// <summary>World-anchored resource bars use a two-pixel HUD unit at 720p and 1080p.</summary>
internal static class ResourceGauge
{
	internal const int Scale = WandUiLayout.Px;
	internal const float Width = 42.1f * Scale;
	internal const float Height = 4.1f * Scale;
	internal const int IconSize = 8 * Scale;
	internal const int IconGap = 2 * Scale;
	private const int WarningFrames = WandState.ManaFlashFrames;
	private const float ShakeAmplitude = 10f;
	private const float DampingHalfTurn = 3.1415f;

	private static float WarningOffset(long remaining)
	{
		float elapsed = WarningFrames - remaining;
		float envelope = (1 + MathF.Cos(elapsed / WarningFrames * DampingHalfTurn)) * .5f;
		return MathF.Round(Scale * ShakeAmplitude * envelope * MathF.Sin(elapsed));
	}

	internal static float Left(Player player) => player.Center.X - Main.screenPosition.X - Width / 2;

	internal static Vector2 HeldItemOrigin(Player player) => new(Left(player),
		MathF.Round(player.VisualPosition.Y - Main.screenPosition.Y + player.height + 10 - player.HeightOffsetVisual));

	internal static void Begin(SpriteBatch batch)
	{
		batch.End();
		batch.Begin(SpriteSortMode.Deferred, null, SamplerState.PointClamp, null, null, null, Main.GameViewMatrix.ZoomMatrix);
	}

	internal static void End(SpriteBatch batch)
	{
		batch.End();
		batch.Begin(SpriteSortMode.Deferred, null, null, null, null, null, Main.GameViewMatrix.ZoomMatrix);
	}

	internal static readonly Color BackupManaTint = new(140, 120, 255);

	internal static void Draw(SpriteBatch batch, Vector2 at, string icon, string fill, float fraction, long warning = 0,
		float secondaryFraction = 0f, Color? secondaryTint = null)
	{
		if (NoitaGui.Tex(icon) is { } glyph)
			batch.Draw(glyph, at + new Vector2(-IconSize - IconGap, (Height - IconSize) / 2), null, Color.White, 0,
				Vector2.Zero, new Vector2(IconSize / (float)glyph.Width, IconSize / (float)glyph.Height), SpriteEffects.None, 0);
		bool flash = warning is > 0 and < WarningFrames;
		if (NoitaGui.Tex(flash ? WandUiFiles.HudFlash : WandUiFiles.HudBarBack) is not { } background) return;
		if (flash)
			at.X += WarningOffset(warning);

		void Quad(Texture2D texture, float x, float y, float width, float height, Color tint) =>
			batch.Draw(texture, at + new Vector2(x, y) * Scale, null, tint, 0, Vector2.Zero,
				new Vector2(width * Scale / texture.Width, height * Scale / texture.Height), SpriteEffects.None, 0);
		Quad(background, 0, 0, 42.1f, 4.1f, Color.White);
		Quad(background, 0, 0, 42.1f, 1, Color.White);
		Quad(background, 41.1f, 0, 1, 4.1f, Color.White);
		Quad(background, 0, 3.1f, 42.1f, 1, Color.White);
		Quad(background, 0, 1, 1, 3.1f, Color.White);
		float total = Math.Clamp(fraction, 0f, 1f);
		if (total > 0 && NoitaGui.Tex(fill) is { } color) {
			float secondary = secondaryTint.HasValue ? Math.Clamp(secondaryFraction, 0f, total) : 0f;
			if (secondary > 0f) {
				float secondaryWidth = 40f * secondary;
				Quad(color, 1, 1, secondaryWidth + (total <= secondary ? .1f : 0f), 2.1f, secondaryTint.Value);
				if (total > secondary)
					Quad(color, 1 + secondaryWidth, 1, 40f * (total - secondary) + .1f, 2.1f, Color.White);
			}
			else {
				Quad(color, 1, 1, 40f * total + .1f, 2.1f, Color.White);
			}
		}
	}
}
