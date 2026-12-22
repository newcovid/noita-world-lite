using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>Normal-body emission shares the native grid-glow history, before scene lighting and grading.</summary>
internal sealed class NormalBodyGlow : IDrawTarget
{
	private static readonly NormalBodyGlow Target = new();
	private SpriteBatch _batch;
	public bool Remote => false;

	internal static bool HasSource
	{
		get {
			if (Main.netMode == NetmodeID.MultiplayerClient) return EntityReplica.HasNormalGlow || OwnerCastRuntime.World?.Bodies.HasGlow == true;
			if (TWorld.Instance is not { } world) return false;
			var sources = world.NormalGlowComponents;
			for (int i = 0; i < sources.Length; i++) {
				var c = sources[i];
				if (!c.Enabled || c.Entity is not { Alive: true, LiveSerial: > 0 }) continue;
				if (c is PhysicsImageShapeBehaviour shape && (shape.NormalMapped || shape.FirePixels.HasBurning) || c is FallingGround { Surface: not null })
					return true;
			}
			return false;
		}
	}

	internal static void Draw(SpriteBatch batch)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			EntityReplica.DrawNormalGlow(batch);
			Target._batch = batch;
			try { OwnerCastRuntime.World?.Bodies.DrawGlow(Target); } finally { Target._batch = null; }
			return;
		}
		if (TWorld.Instance is not { } world) return;
		var sources = world.NormalGlowComponents;
		if (sources.IsEmpty) return;
		Target._batch = batch;
		try {
			for (int i = 0; i < sources.Length; i++) {
				var c = sources[i];
				if (!c.Enabled || c.Entity is not { Alive: true, LiveSerial: > 0 }) continue;
				if (c is PhysicsImageShapeBehaviour shape && (shape.NormalMapped || shape.FirePixels.HasBurning)) shape.Draw(Target, 1f);
				else if (c is FallingGround { Surface: not null } loose) loose.Draw(Target, 1f);
			}
		}
		finally {
			Target._batch = null;
		}
	}

	internal static void Picture(SpriteBatch batch, NormalImageDisplay display, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint,
		NormalBodyStyle style)
	{
		display.Prepare(rotation, style, world / NoitaScale.Px, origin);
		if (display.GlowTexture is { } texture)
			batch.Draw(texture, display.WorldPosition, null, tint, 0f, Vector2.One, scale, SpriteEffects.None, 0f);
	}

	public void NormalBodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint,
		bool lit, bool solid, NormalBodyStyle style)
	{
		if (image.NormalDisplay is { } display) Picture(_batch, display, world, rotation, origin, scale, tint, style);
	}

	public void Image(string file, Texture2D texture, Rectangle? source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit, bool solid = false) { }
	public void Quad(Vector2 world, float rotation, Vector2 origin, Vector2 size, Color tint, bool lit) { }
	public void Texture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false) { }
	public void Light(Vector2 world, Vector3 color) { }
	public void XRay(Vector2 world, float radius) { }
}
