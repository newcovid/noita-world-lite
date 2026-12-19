using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Entities;
using ReLogic.Content;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Draws Noita sprites (PNG or sprite XML frames) at the world scale (<see cref="NoitaScale.Px"/>) in Terraria world space.</summary>
public static class SpriteRenderer
{
	// Asset textures and sprite tints are premultiplied. SourceAlpha would apply opacity twice.
	internal static readonly BlendState AdditiveBlend = new() {
		ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
		AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One
	};
	// The older particle renderer uses source alpha for RGB. Keep that response without adding foreground coverage.
	internal static readonly BlendState ParticleAdditiveBlend = new() {
		ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.One,
		AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One
	};

	/// <param name="worldPos">Terraria world pixel position of the entity.</param>
	/// <param name="scale">Extra scale on top of the Noita→Terraria factor.</param>
	public static bool DrawSprite(IDrawTarget target, SpriteDef sprite, RectAnimation anim, int frame, Vector2 worldPos, float rotation, Vector2 scale,
		Color tint, bool lit, bool flipX, float offsetX = float.NaN, float offsetY = float.NaN, Texture2D textureOverride = null) =>
		DrawSprite(target, sprite, anim, frame, worldPos, rotation, scale, tint, lit, flipX, offsetX, offsetY, textureOverride, pixelFilter: false);

	internal static bool DrawSprite(IDrawTarget target, SpriteDef sprite, RectAnimation anim, int frame, Vector2 worldPos, float rotation, Vector2 scale,
		Color tint, bool lit, bool flipX, float offsetX, float offsetY, Texture2D textureOverride, bool pixelFilter,
		SpriteBehaviour stainSource = null, bool invisible = false, bool smoothFilter = false, bool nativeCoverage = false)
	{
		if (sprite == null)
			return false;
		Texture2D tex = textureOverride ?? (NoitaRuntime.Texture1x(sprite.ImageFile) is { IsLoaded: true } asset ? asset.Value : null);
		if (tex == null && !target.Remote)
			return false;
		Rectangle src;
		float ox = float.IsNaN(offsetX) ? sprite.OffsetX : offsetX, oy = float.IsNaN(offsetY) ? sprite.OffsetY : offsetY;
		if (anim != null && anim.FrameWidth > 0 && anim.FrameHeight > 0) {
			var (fx, fy, fw, fh) = anim.Frame(Math.Clamp(frame, 0, anim.FrameCount - 1));
			src = new Rectangle(fx, fy, fw, fh);
			if (anim.HasOffset) {
				ox = anim.OffsetX;
				oy = anim.OffsetY;
			}
		}
		else if (tex != null)
			src = tex.Bounds;
		else if (NoitaRuntime.Image(sprite.ImageFile) is { } img)
			src = new Rectangle(0, 0, img.Width, img.Height);
		else
			return false;
		if (stainSource != null && target is ScreenTarget && SpriteStainRenderer.MappedFrame(stainSource, src, invisible) is { } stained) {
			tex = stained;
			src = stained.Bounds;
		}
		SpriteEffects effects = flipX ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
		if (scale.X < 0) {
			// a mirrored entity (creatures facing left: scale x -1). A negative scale makes a back-facing quad the
			// rasterizer culls, so flip the texture instead and mirror the anchor
			scale.X = -scale.X;
			effects ^= SpriteEffects.FlipHorizontally;
			ox = src.Width - ox;
		}
		if (scale.Y < 0) {
			scale.Y = -scale.Y;
			effects ^= SpriteEffects.FlipVertically;
			oy = src.Height - oy;
		}
		Vector2 origin = new(ox, oy);
		scale *= NoitaScale.Px;
		if (smoothFilter && target is ScreenTarget smooth)
			smooth.SmoothSprite(sprite.ImageFile, tex, src, worldPos, rotation, origin, scale, effects, tint, lit);
		else if (smoothFilter && target is PartRecorder recorder)
			recorder.SmoothSprite(sprite.ImageFile, tex, src, worldPos, rotation, origin, scale, effects, tint, lit);
		else if (pixelFilter && target is ScreenTarget screen)
			screen.DefaultSprite(sprite.ImageFile, tex, src, worldPos, rotation, origin, scale, effects, tint, lit, nativeCoverage);
		else if (pixelFilter && target is PartRecorder filtered)
			filtered.DefaultSprite(sprite.ImageFile, tex, src, worldPos, rotation, origin, scale, effects, tint, lit);
		else
			target.Image(sprite.ImageFile, tex, src, worldPos, rotation, origin, scale, effects, tint, lit);
		return true;
	}
}
