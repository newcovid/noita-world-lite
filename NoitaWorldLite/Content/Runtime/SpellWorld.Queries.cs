using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	/// <summary>Stock wand homing also sees the Terraria ground slots that own converted native wands.</summary>
	internal Vector2? NearestGroundWandOffset(NoitaEntity source, float range, NoitaEntity entityTarget)
	{
		Vector2 from = new(source.X, source.Y);
		float best = entityTarget == null ? range * range :
			Vector2.DistanceSquared(from, new Vector2(entityTarget.X, entityTarget.Y));
		Vector2? result = null;
		foreach (Item item in Main.ActiveItems) {
			if (!GroundWandSlots.Managed(item)) continue;
			Vector2 offset = NoitaScale.FromWorld(item.Center) - from;
			float distance = offset.LengthSquared();
			if (distance < best) {
				best = distance;
				result = offset;
			}
		}
		return result;
	}

	/// <summary>
	/// Noita's Lua raytraces (<see cref="EntityWorld.Raytrace"/>) use the same unit-step cell walk as lasers and return
	/// the last passed point. A short/zero-length ray reads its endpoint cell. Terraria's solid tiles stop every kind, its platforms the ones that
	/// stop where a character stands, its liquids the ones that stop at liquid; cells by their kind.
	/// </summary>
	public override (bool hit, float x, float y) Raytrace(float x1, float y1, float x2, float y2, int mode)
		=> RaytraceCells(x1, y1, x2, y2, mode, true);

	// PhysicsAI's existing terrain planner/visibility bridge is distinct from native Lua ray predicates.
	// Its body-aware visibility and path jobs remain in the documented AI parity work.
	internal (bool hit, float x, float y) RaytraceTerrain(float x1, float y1, float x2, float y2, int mode)
		=> RaytraceCells(x1, y1, x2, y2, mode, false);

	private static (bool hit, float x, float y) RaytraceCells(float x1, float y1, float x2, float y2, int mode, bool bodies)
	{
		bool hit = Core.Cells.CellRay.Walk(x1, y1, x2, y2, (x, y) => !RayStops(x, y, mode, bodies), out float hx, out float hy);
		return (hit, hx, hy);
	}

	private static bool RayStops(int cx, int cy, int mode, bool bodies)
	{
		int tx = cx >> WorldScale.TileBits, ty = cy >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx, ty, 2))
			return true;
		var tile = new SpellTerrain.Foreground(tx, ty);
		if (tile.Active && (Main.tileSolidTop[tile.Type] ? mode is 2 or 3 : tile.Solid) &&
			Core.Cells.PixelMasks.Has(tile.Pixels, cx & WorldScale.TileMask, cy & WorldScale.TileMask))
			return true;
		var cells = Multiplayer.TerrainPrediction.Simulating ? Multiplayer.TerrainPrediction.SimulationMatter : Cells.MatterSystem.World;
		if (mode is 1 or 3) {
			if (cells is { Liquids: not null, Rules: not null }) {
				if (cells.LiveHostLiquidAt(cx, cy) != 0)
					return true;
			}
			else if (SpellTerrain.Liquids.LiquidAt(tx, ty, out byte amount) != 0 && amount > 0 &&
				(Core.Cells.HostLiquid.Occupied(tile.Active ? tile.Pixels : 0UL, amount) >> ((cy & WorldScale.TileMask) << WorldScale.TileBits | cx & WorldScale.TileMask) & 1UL) != 0)
				return true;
		}
		if (cells == null)
			return false;
		if (bodies) {
			ushort bodyMaterial;
			if (Multiplayer.TerrainPrediction.Simulating)
				bodyMaterial = cells.RigidAt(cx, cy) is { RemoveRequested: false } pixel ? pixel.Material : (ushort)0;
			else
				Cells.BodyCells.TryCell(cx, cy, out _, out bodyMaterial);
			if (bodyMaterial != 0)
				return mode != 2 || Core.Physics.BodyPlatform.CarriesCharacters(cells.Rules.Defs[bodyMaterial]);
		}
		ushort m = cells.Get(cx, cy);
		if (m == 0)
			return false;
		return cells.M.Kind[m] switch {
			Core.Cells.CellKind.Solid or Core.Cells.CellKind.Powder => true,
			Core.Cells.CellKind.Liquid => mode == 1 || mode == 3,
			Core.Cells.CellKind.Gas or Core.Cells.CellKind.Fire => mode == 3,
			_ => false,
		};
	}

	public override (bool found, float nx, float ny, float distance) SurfaceNormal(float x, float y, float rayLength, int rayCount)
		=> Core.Cells.CellSurfaceNormal.Sample(x, y, rayLength, rayCount, Cells.MatterSystem.World, SurfaceCellAt);

	private static Core.Cells.SurfaceCell SurfaceCellAt(Core.Cells.CellWorld grid, int x, int y)
	{
		if (TileRay.SolidPixelAt(NoitaScale.ToWorld(x, y))) return Core.Cells.SurfaceCell.Solid;
		if (grid?.BlocksProjectile(x, y, endpointOnly: true,
			OwnerCastReconciliation.ReadingTerrain ? OwnerCastReconciliation.MatterRayRead : null) == true)
			return Core.Cells.SurfaceCell.Solid;
		bool body = SpellTerrain.TryBodyPixel(x, y, out ushort material);
		if (!body && grid?.Rules is { } rules) {
			material = grid.Get(x, y);
			body = rules.IsBox2D[material];
		}
		if (!body) return Core.Cells.SurfaceCell.Open;
		return Core.Physics.BodyPlatform.Type(grid?.Rules?.Defs[material]) == 1
			? Core.Cells.SurfaceCell.Solid : Core.Cells.SurfaceCell.Rigid;
	}

	public override float SkyVisibility(float x, float y)
	{
		int i = (int)(x * NoitaScale.Px / 16), j = (int)(y * NoitaScale.Px / 16);
		if (!WorldGen.InWorld(i, j, 2) || j > Main.worldSurface)
			return 0;
		for (int k = j - 1; k > 10; k--)
			if (TileRay.SolidTile(i, k))
				return 0;
		return Main.tile[i, j].WallType == Terraria.ID.WallID.None ? 1 : 0.3f;
	}

	/// <summary>
	/// GameCreateParticle: how_many real particles of the material from (x, y), each at (xvel, yvel) or, with
	/// randomize_velocity (default), at U(−xvel, xvel) and U(−yvel, yvel) drawn anew for each; Noita makes every one,
	/// the emitters' real particle, carrying a cell either way (vanilla 2026-10-28: one water particle and a pile of
	/// 200 leave 1 and 200 cells with just_visual off and on). just_visual selects the bounded collision grid;
	/// draw_as_long changes the in-flight raster. Real births keep their lifetime timer disabled; unbounded ones can
	/// leave the visible screen while remaining in the simulated region.
	/// </summary>
	public override void CreateParticles(string material, float x, float y, int count, float vx, float vy, bool visual, bool drawLong, bool randomVelocity)
		=> EmitParticles(Cells.Matter.Id(material), x, y, count, vx, vy, visual, drawLong, randomVelocity);

	public override void AddRandomStains(NoitaEntity entity, string material, int count) =>
		Cells.Stains.AddRandom(entity, Cells.Matter.Id(material), count, ref MaterialEffectRandom);

	private float ScriptParticleSpeed(float span) => RollEngineUnit() * (span - -span) - span;

	internal void EmitParticles(ushort material, float x, float y, int count, float vx, float vy, bool visual, bool drawLong,
		bool randomVelocity, bool fungalBurst = false)
	{
		Vector2 at = NoitaScale.ToWorld(x, y) + new Vector2(NoitaScale.Px / 2f);
		// The native pass calls the real-cell factory in both modes. The visual argument selects the bounded grid.
		var appearance = new Core.Cells.CellParticles.EmitterAppearance(0, false, false, false, -1, false, UseConstructorGrid: true);
		for (int i = 0; i < count; i++) {
			float ySpeed = randomVelocity ? ScriptParticleSpeed(vy) : vy;
			float xSpeed = randomVelocity ? ScriptParticleSpeed(vx) : vx;
			Cells.Matter.EmitOne(at, NoitaScale.VelToWorld(new Vector2(xSpeed, ySpeed)), material, useMaterialAlpha: true,
				bounces: true, drawLong: drawLong, fungalBurst: fungalBurst, bounded: visual, emitter: appearance);
		}
	}

	public override void ShootProjectile(NoitaEntity shooter, float x, float y, float tx, float ty, NoitaEntity projectile, bool sendMessage = true, NoitaEntity verletParent = null)
	{
		try { ShootAt(shooter, x, y, tx, ty, projectile, -1, sendMessage, verletParent); }
		catch (Exception error) when (this is OwnerSpellWorld && projectile != null &&
			CastPredictionBridge.TryKey(projectile, out var birth) && OwnerSpellWorld.MissingActorRead(error) is { } missing) {
			// The Lua invocation unwinds before the private object is removed; later carrier updates can still run.
			missing.LaunchedProjectile ??= birth;
			throw;
		}
	}

	internal override void DeliverShot(NoitaComponent component, string file, NoitaEntity projectile)
	{
		var message = CastEvents.Next(CastEventSite.Shot);
		if (message.HasValue && CastPredictionBridge.TryKey(projectile, out var birth))
			OwnerCastReconciliation.ReadFrom(birth, message.Value);
		using var delivery = new CastEvents.Scope(message);
		base.DeliverShot(component, file, projectile);
	}

	internal void ShootAt(NoitaEntity shooter, float x, float y, float tx, float ty, NoitaEntity projectile, int index,
		bool sendMessage = true, NoitaEntity verletParent = null, Vector2? targetVelocity = null)
	{
		if (projectile == null)
			return;
		// The actor outline carries ancestry, herd, active effects and shot callback headers.
		// Each subscribed LuaComponent checks its own VM when the shot message is delivered.
		ValidateHandle(shooter, query: "@shoot");
		TerrainProtection.Inherit(projectile, shooter);
		if (this is TWorld host) host.TrackBossSpawn(projectile, shooter);
		MagicConvertMaterialBehaviour.SetCaster(projectile, shooter);
		Damage.InheritDpsOwner(projectile, shooter ?? UpdatedEntity);
		if (verletParent != null) Damage.InheritDpsOwner(projectile, verletParent);
		ProjectileBehaviour pb = projectile.First<ProjectileBehaviour>(true);
		if (pb != null) {
			pb.Set("mWhoShot", shooter?.Id ?? 0);
			pb.Shooter = shooter?.Root is PlayerProxy or CastActor { PlayerActor: true }
				? shooter.Root
				: shooter?.Root.First<ProjectileBehaviour>(includeDisabled: true)?.Shooter ?? shooter;
			string herd = shooter == null ? "-1" : Core.Physics.CreatureAllegiance.Herd(pb.Shooter?.Root ?? shooter.Root);
			pb.Set("mShooterHerdId", HerdRelations?.IdOf(herd) ?? -1);
			pb.Launch(new Vector2(x, y), new Vector2(tx - x, ty - y), verletParent ?? shooter, index, ballistic: true, targetVelocity);
			if (shooter?.Root.First<ProjectileBehaviour>() is { } parent) {
				pb.DamageScale = parent.DamageScale;
				pb.HostileStrength = parent.HostileStrength;
			}
			if (index == 0 && pb.F("camera_shake_when_shot") is > 0 and var shake)
				Cosmetics.Shake(NoitaScale.ToWorld(x, y), shake);
		}
		if (sendMessage)
			NoitaEffectsNPC.RevealSprite(shooter);
		EnemyPerkEffects.ProjectileShot(shooter, projectile, sendMessage);
		// Noita's tanks and turrets shooting under water electrify it now and then (in_liquid_shooting_electrify_prob, %)
		if (Electric.DamageModelOf(shooter) is { } model && model.I("in_liquid_shooting_electrify_prob") is > 0 and var chance &&
			Cells.MatterSystem.World is { } cells && cells.Electricity.Submerged((int)shooter.X, (int)shooter.Y) && SpellTerrain.Roll(101) < chance) {
			Electric.Note("in_liquid", "a shooter is in liquid when the cell at its position is (Noita asks its air check)");
			Electric.SpawnWalker(this, projectile.X, projectile.Y, dpsOwnerSlot: Damage.DpsOwnerSlotOf(shooter));
		}
	}
}
