using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

internal sealed class ProjectileGroundSprites
{
	private const float FadeDuration = .25f;
	private readonly record struct Fading(GroundSpriteAt At, long Frame, float Spin, float SpinDuration);
	private static readonly ConditionalWeakTable<CellWorld, ProjectileGroundSprites> Worlds = new();
	private readonly List<Fading> _fading = new();

	internal static void Bind(CellWorld grid, Func<SpellWorld> world)
	{
		var view = Worlds.GetValue(grid, static _ => new());
		grid.GroundSpriteRetired = at => {
			if (world() is { } active) view.Retire(active, at);
		};
	}

	internal static void Leave(NoitaEntity projectile)
	{
		if (projectile.World is not SpellWorld world || !(world.IsPrivateCast || Authority.Write()) ||
			!TerrainProtection.AllowsSource(projectile)) return;
		CellWorld grid = world is OwnerSpellWorld owner ? owner.Cells : MatterSystem.World;
		if (grid == null) return;
		int x = (int)projectile.X, y = (int)projectile.Y;
		if (!grid.InBounds(x, y) || TileRay.SolidPixelAt(NoitaScale.ToWorld(x, y)) || SpellTerrain.TryBodyPixel(x, y, out _))
			return;
		if (grid.Get(x, y) == 0 && grid.MaterialAt(x, y, out bool occupied) != 0 && occupied && !grid.TakeHostCell(x, y))
			return;

		CellGroundSprite sprite = null;
		foreach (var component in projectile.Components) {
			if (component is not SpriteBehaviour image || image.GroundAppearance() is not { } appearance) continue;
			sprite = appearance;
			break;
		}
		if (grid.PlaceGroundSpriteCell(x, y, Matter.Id("plant_material"), sprite)) Matter.CellsTouched++;
	}

	private void Retire(SpellWorld world, GroundSpriteAt at)
	{
		// The native pass consumes sign, angle and seconds after scheduling the quarter-second alpha tween.
		float sign = (world.RollEngine15() & 1) == 0 ? -1f : 1f;
		float spin = sign * (1.4500000476837158f + .2999999523162842f * world.RollEngineUnit());
		float seconds = .20000000298023224f + .14999999105930328f * world.RollEngineUnit();
		if (!Main.dedServ) _fading.Add(new(at, world.Frame, spin, seconds));
	}

	internal static void Draw(SpriteBatch batch)
	{
		bool client = Main.netMode == NetmodeID.MultiplayerClient;
		CellWorld grid = client ? ClientMatter.World : MatterSystem.World;
		OwnerSpellWorld owner = client ? OwnerCastRuntime.World : null;
		if (grid == null) return;
		var screen = new Vector2(Main.screenWidth, Main.screenHeight);
		Vector2 camera = (Main.screenPosition + screen * .5f) / NoitaScale.Px;
		Vector2 half = screen / Main.GameViewMatrix.Zoom * (.5f / NoitaScale.Px) + new Vector2(32);
		var left = camera - half;
		var right = camera + half;
		var target = ScreenTarget.For(batch);
		for (int cy = (int)MathF.Floor(left.Y / CellChunk.Size); cy <= (int)MathF.Floor(right.Y / CellChunk.Size); cy++)
		for (int cx = (int)MathF.Floor(left.X / CellChunk.Size); cx <= (int)MathF.Floor(right.X / CellChunk.Size); cx++) {
			CellWorld visible = client ? OwnerCastRuntime.ShownMatter(cx, cy) ?? grid : grid;
			if (visible.GetChunk(cx, cy) is not { HasGroundSprites: true } chunk) continue;
			foreach (var sprite in chunk.GroundSprites()) DrawSprite(target, sprite, grid: visible, chunk: chunk);
		}
		if (client && owner == null || !Worlds.TryGetValue(owner?.Cells ?? grid, out var view)) return;
		long now = owner?.Frame ?? TWorld.Instance?.Frame ?? 0;
		view._fading.RemoveAll(sprite => (now - sprite.Frame) * NoitaScale.EntityDelta >= FadeDuration);
		foreach (var sprite in view._fading) {
			var at = sprite.At;
			if (at.X < left.X || at.Y < left.Y || at.X > right.X || at.Y > right.Y) continue;
			if (owner != null && OwnerCastRuntime.ShownMatter(at.X >> CellChunk.Bits, at.Y >> CellChunk.Bits) != owner.Cells)
				continue;
			float elapsed = (now - sprite.Frame) * NoitaScale.EntityDelta;
			float spin = Math.Clamp(elapsed / sprite.SpinDuration, 0, 1);
			float square = spin * spin;
			DrawSprite(target, at, sprite.Spin * square * square, 1 - Math.Clamp(elapsed / FadeDuration, 0, 1));
		}
	}

	private static void DrawSprite(ScreenTarget target, GroundSpriteAt at, float spin = 0, float alpha = 1,
		CellWorld grid = null, CellChunk chunk = null)
	{
		var sprite = at.Appearance;
		if (sprite.Alpha <= 0 || SpriteDef.Load(NoitaRuntime.Vfs, sprite.File) is not { } def) return;
		var texture = NoitaRuntime.Texture1x(def.ImageFile);
		if (texture == null) return;
		if (!texture.IsLoaded) texture.Wait?.Invoke();
		if (!texture.IsLoaded) return;
		if (grid != null) at = grid.GroundGrowth(chunk, at, def);
		var position = NoitaScale.ToWorld(at.X + sprite.Offset.X, at.Y + sprite.Offset.Y);
		var animation = def.Get(sprite.Animation);
		int frame = at.GrowthFrame < 0 ? sprite.Frame : at.GrowthFrame;

		DrawFrame(frame, 1f - at.GrowthBlend);
		if (at.GrowthBlend > 0) DrawFrame(frame + 1, at.GrowthBlend);

		void DrawFrame(int index, float weight)
		{
			Color tint = Color.White * (sprite.Alpha * alpha * weight);
			if (sprite.Additive) tint.A = 0;
			SpriteRenderer.DrawSprite(target, def, animation, index, position, sprite.Rotation + spin,
				new(sprite.Scale.X, sprite.Scale.Y), tint, sprite.Lit, false, sprite.Anchor.X, sprite.Anchor.Y, texture.Value);
		}
	}
}
