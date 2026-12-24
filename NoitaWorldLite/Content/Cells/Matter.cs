using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using Terraria;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// What spells and components do to the matter layer, in Terraria world pixels. Every call is a no-op while
/// there is no matter layer (multiplayer client, Noita not found), so callers keep their phase-1 fallback for that case.
/// One cell is one Noita pixel, converted to world pixels by WorldScale.
/// </summary>
public static class Matter
{
	public static bool Active => MatterSystem.World != null;

	/// <summary>Cells made, converted, blown away or eaten through this facade (tests: did a spell touch matter?).</summary>
	public static long CellsTouched;

	private static CellWorld W => MatterSystem.World;

	public static ushort Id(string material) =>
		MatterSystem.Rules == null || string.IsNullOrEmpty(material) ? (ushort)0 : MatterSystem.Rules.Id(material.Trim());

	public static (int x, int y) Cell(Vector2 world) => ((int)MathF.Floor(world.X / (float)WorldScale.WorldPixelsPerNoitaPixel), (int)MathF.Floor(world.Y / (float)WorldScale.WorldPixelsPerNoitaPixel));

	/// <summary>
	/// Real particles of <paramref name="material"/> (velocity in world px per frame, spread in world px) that land as cells;
	/// each gets up to 0.2 Noita px a frame of jitter.
	/// </summary>
	public static int Emit(Vector2 world, Vector2 velocity, string material, int count, float spreadPx = Runtime.NoitaScale.Px, float gravityScale = 1f)
	{
		ushort m = Id(material);
		if (!Active || m == 0)
			return 0;
		var random = Runtime.CastEvents.Current.HasValue ?
			new Terraria.Utilities.UnifiedRandom((int)(Runtime.CastEvents.UnitRandom() * int.MaxValue)) : Main.rand;
		for (int i = 0; i < count; i++) {
			Vector2 p = world + random.NextVector2Circular(spreadPx, spreadPx);
			Vector2 v = velocity + random.NextVector2Circular(0.2f, 0.2f) * Runtime.NoitaScale.Px;
			W.Particles.Add(p.X / (float)WorldScale.WorldPixelsPerNoitaPixel, p.Y / (float)WorldScale.WorldPixelsPerNoitaPixel, v.X / (float)WorldScale.WorldPixelsPerNoitaPixel, v.Y / (float)WorldScale.WorldPixelsPerNoitaPixel, m, CellParticles.NoitaGravity * gravityScale);
		}
		CellsTouched += count;
		return count;
	}

	/// <summary>
	/// One real particle: world position, velocity in world px per frame, gravity in world px per frame² (Noita's grid
	/// particle gravity when not given), the share of its velocity it loses a frame; <paramref name="bounces"/> for an
	/// emitter's real particle (Noita lets a solid material's bounce).
	/// </summary>
	public static void EmitOne(Vector2 world, Vector2 velocity, ushort material, float gravityPx = float.NaN, int life = 0, float drag = 0,
		float airForce = 0, float airScale = 1, bool bounces = false, short pull = -1, bool drawLong = false, bool drawOnGrid = false,
		bool thrown = false, bool bounded = false, bool renderBack = true) =>
		EmitOne(world, velocity, material, false, gravityPx, life, drag, airForce, airScale, bounces, pull, drawLong, drawOnGrid, thrown: thrown, bounded: bounded, renderBack: renderBack);

	internal static bool EmitOne(Vector2 world, Vector2 velocity, ushort material, bool useMaterialAlpha, float gravityPx = float.NaN,
		int life = 0, float drag = 0, float airForce = 0, float airScale = 1, bool bounces = false, short pull = -1,
		bool drawLong = false, bool drawOnGrid = false, bool fungalBurst = false, bool thrown = false, bool bounded = false,
		bool barrelWater = false, int landingOwner = 0, bool sampleMaterialAppearance = false, bool renderBack = true,
		CellParticles.EmitterAppearance? emitter = null, float gravityXPx = 0, bool inventorySpill = false)
	{
		if (Active && material != 0) {
			if (emitter == null && !W.Particles.HasCapacity(material, renderBack)) return false;
			float px = (float)WorldScale.WorldPixelsPerNoitaPixel;
			bool accepted = W.Particles.Add(world.X / px, world.Y / px, velocity.X / px, velocity.Y / px, material, float.IsNaN(gravityPx) ? CellParticles.NoitaGravity : gravityPx / px, life, drag,
				airForce: airForce, airScale: airScale, bounces: bounces, pull: pull, drawLong: drawLong, drawOnGrid: drawOnGrid,
				useMaterialAlpha: useMaterialAlpha, fungalBurst: fungalBurst, thrown: thrown, thrownDensity: thrown ? 0 : null,
				bounded: bounded, barrelWater: barrelWater, landingOwner: landingOwner, sampleMaterialAppearance: sampleMaterialAppearance,
				renderBack: renderBack, emitter: emitter, gravityX: gravityXPx / px, inventorySpill: inventorySpill);
			if (!barrelWater || accepted) CellsTouched++;
			return accepted;
		}
		return false;
	}

	/// <summary>
	/// The cell a create_real_particles emitter makes where its particle starts: on a free cell, or on gas or fire
	/// when the emitter does not collide with them; true when it was made.
	/// </summary>
	public static bool CreateAt(Vector2 world, ushort material, bool overGasAndFire)
	{
		if (!Active || material == 0)
			return false;
		var (x, y) = Cell(world);
		ushort here = W.MaterialAt(x, y, out bool occupied);
		if (occupied && !(overGasAndFire && here != 0 && !W.IsExternalSolid(x, y) && W.M.Kind[here] is CellKind.Gas or CellKind.Fire))
			return false;
		if (!W.CreateFromEmitter(x, y, material))
			return false;
		CellsTouched++;
		return true;
	}

	/// <summary>Write a native emitter's cell, returning true when its candidate reaches the grid setter.</summary>
	internal static bool WriteFromEmitter(int x, int y, ushort material, bool overGasAndFire, ImageEmitterOcclusion occlusion,
		Point center, bool magicCreation, bool noIgnition)
	{
		if (W is not { } grid || material == 0 || !grid.InBounds(x, y)) return false;
		int bearing = 0;
		float distance = 0;
		if (occlusion != null && !occlusion.CanReach(x - center.X, y - center.Y, out bearing, out distance))
			return false;

		ushort existing = grid.MaterialAt(x, y, out bool occupied);
		bool body = !occupied && Runtime.SpellTerrain.TryBodyPixel(x, y, out existing);
		bool replaceable = !body && (!occupied ||
			overGasAndFire && existing != 0 && grid.M.Kind[existing] is CellKind.Gas or CellKind.Fire && !grid.IsExternalSolid(x, y));
		if (!replaceable) {
			bool blocksRay = body || grid.IsExternalSolid(x, y) ||
				(existing != 0 && !Core.Cells.LiquidContact.IsLiquid(grid, existing) && grid.M.Kind[existing] is not (CellKind.Gas or CellKind.Fire));
			if (occlusion == null || existing == material || !blocksRay) return true;
			occlusion.Block(bearing, distance);
			return false;
		}
		if (grid.CreateFromEmitter(x, y, material, magicCreation, noIgnition))
			CellsTouched++;
		return true;
	}

	/// <summary>Nothing at all at this point (no matter, no tile, no liquid: Noita's empty cell); true without a matter layer.</summary>
	public static bool Empty(Vector2 world)
	{
		if (!Active)
			return true;
		var (x, y) = Cell(world);
		W.MaterialAt(x, y, out bool occupied);
		return !occupied;
	}

	/// <summary>Is the cell at a world position free, or gas or fire (an emitter's emit_only_if_there_is_space)?</summary>
	public static bool Roomy(Vector2 world)
	{
		if (!Active)
			return false;
		var (x, y) = Cell(world);
		ushort here = W.MaterialAt(x, y, out bool occupied);
		return !occupied || here != 0 && !W.IsExternalSolid(x, y) && W.M.Kind[here] is CellKind.Gas or CellKind.Fire;
	}

	/// <summary>Is the cell open to pouring from a held container (air, gas, fire, or liquid — blocked only by solids/powders)?</summary>
	public static bool Sprayable(Vector2 world)
	{
		if (!Active)
			return false;
		var (x, y) = Cell(world);
		if (!W.InBounds(x, y) || W.IsExternalSolid(x, y))
			return false;
		ushort here = W.MaterialAt(x, y, out bool occupied);
		return !occupied || (here != 0 && (W.M.Kind[here] is CellKind.Gas or CellKind.Fire || Core.Cells.LiquidContact.IsLiquid(W, here)));
	}

	/// <summary>
	/// An explosion's rays over the matter, tiles and liquids as they are now (radius in Noita px; see
	/// <see cref="CellWorld.CastBlast"/>); null while there is no matter layer.
	/// </summary>
	public static Blast CastBlast(Vector2 world, float radiusNoita, int maxDurability, int rayEnergy, bool prepareChunks = true)
	{
		if (!Active || radiusNoita < 1)
			return null;
		float p = WorldScale.WorldPixelsPerNoitaPixel;
		var cells = W;
		var key = Runtime.CastEvents.Current;
		var spells = key.HasValue ? MatterSystem.ReactionWorld : null;
		// The blast consumes its engine stream when its event executes, independent of the host update.
		uint? state = spells == null ? key?.RandomSeed(1) : spells.MaterialEffectRandom;
		var blast = cells.CastBlast(world.X / p, world.Y / p, radiusNoita, maxDurability, rayEnergy,
			Runtime.BodyDamage.PixelsNear(world.X / p, world.Y / p, radiusNoita), prepareChunks, state);
		if (spells != null) spells.MaterialEffectRandom = blast.Seed;
		ObserveCastBlast(blast);
		return blast;
	}

	internal static void ObserveCastBlast(Blast blast)
	{
		if (blast != null && Diagnostics.RuntimeDiagnostics.Observer is { } observer && Runtime.CastEvents.Current is { } birth)
			observer.Event("cast_chain_blast_rays", new { key = birth, x = blast.X, y = blast.Y,
				gridFrame = W.Frame, effectFrame = MatterSystem.ReactionWorld?.CastFrameForDiagnostics(birth.Cast),
				postRaySeed = blast.Seed, blast.ScorchOffset, blast.RagPhase });
	}

	internal static Blast CastBlastFromEngine(Vector2 world, float radius, int maxDurability, int rayEnergy, bool prepareChunks,
		uint state, int scorchOffset, float[] scorchTable)
	{
		if (!Active || !float.IsFinite(radius) || radius <= 0) return null;
		float x = world.X / WorldScale.WorldPixelsPerNoitaPixel, y = world.Y / WorldScale.WorldPixelsPerNoitaPixel;
		return W.CastBlastFromEngine(x, y, radius, maxDurability, rayEnergy, Runtime.BodyDamage.PixelsNear(x, y, radius),
			prepareChunks, state, scorchOffset, scorchTable);
	}

	/// <summary>Maximum number of cosmetic pieces sampled from host terrain per blast.</summary>
	public const int MaxShards = 3000;

	/// <summary>Draws native broken pixels with their material colour and lifespan, plus a bounded sample of host debris.</summary>
	public static void ShowShards(Runtime.Particles fx)
	{
		if (!Active || fx == null || W.Shards.Count == 0) return;
		var shards = W.Shards;
		float p = WorldScale.WorldPixelsPerNoitaPixel;
		int hostCount = 0;
		if (shards.Count > MaxShards)
			foreach (var s in shards) if (s.LifeSeconds == 0) hostCount++;
		int hostStep = Math.Max(1, (hostCount + MaxShards - 1) / MaxShards);
		int hostIndex = 0;
		while (W.TakeShard(out var s)) {
			if (s.LifeSeconds > 0) {
				ShowNativeShard(W, fx, s);
				continue;
			}
			if (hostIndex++ % hostStep != 0) continue;
			var look = Runtime.Particles.MaterialLook(W.M.Name(s.Material));
			var color = s.Colour != 0 ? new Color { PackedValue = s.Colour } : look.Item1;
			fx.Emit(new Vector2(s.X, s.Y) * p, new Vector2(s.VX, s.VY) * p, color, Main.rand.Next(20, 50), 0.1f * p, glow: look.Item2);
		}
	}

	internal static void ShowNativeShard(CellWorld world, Runtime.Particles fx, in CellWorld.Shard shard)
	{
		float p = WorldScale.WorldPixelsPerNoitaPixel;
		uint rgba = shard.Fragment.IsPresent ? TileSkins.FragmentColour(shard.Fragment, shard.Colour, out _) : shard.Colour;
		bool glow = world.Rules != null && world.Rules.Glow[shard.Material] > 0;
		fx.Emit(new Vector2(shard.X, shard.Y) * p, new Vector2(shard.VX, shard.VY) * p, new Color { PackedValue = rgba }, NoitaScale.SecondsToTicks(shard.LifeSeconds),
			NoitaScale.GravityToTick(100f), glow: glow, fade: false, noitaAlpha: true, drawLong: shard.DrawLong, drawOnGrid: shard.DrawOnGrid,
			appearance: GridParticleGlow.Classify(glow, true, false), cellType: ParticleContactGrid.MaterialType(shard.Material));
	}

	/// <summary>
	/// Fallback for callers supplying an empty material. ConfigExplosion supplies its own default fire before this call.
	/// </summary>
	public const string UnnamedCreate = "fire";

	/// <summary>The explosion on the matter from rays cast before, using the host's tile protection for host liquid.</summary>
	public static int Explode(Blast blast, string createMaterial = null, float createProbability = 0, bool holeDestroyLiquid = false, Func<int, int, bool> debris = null)
	{
		if (!Active || blast == null)
			return 0;
		bool unnamed = string.IsNullOrWhiteSpace(createMaterial);
		ushort material = Id(unnamed ? UnnamedCreate : createMaterial);
		int probability = (int)Math.Clamp(createProbability, 0, 101);
		int n = W.Explode(blast, material, probability,
			holeDestroyLiquid, debris, createInAir: !unnamed, allowHostLiquid: static (tx, ty) => Runtime.TerrainProtection.CanDamageTile(tx, ty),
			bodyPixel: Runtime.BodyDamage.BlastVisitor(blast, material, probability));
		CellsTouched += n;
		return n;
	}

	/// <summary>Eats cells in a disc (black holes, worm shot): anything with durability ≤ max, with a probability.</summary>
	public static int Eat(Vector2 world, float radiusNoita, int maxDurability, int probability, Func<ushort, bool> accepts)
	{
		if (!Active)
			return 0;
		var (cx, cy) = Cell(world);
		int r = (int)MathF.Ceiling(radiusNoita), n = 0;
		float r2 = radiusNoita * radiusNoita;
		for (int y = cy - r; y <= cy + r; y++) {
			for (int x = cx - r; x <= cx + r; x++) {
				if ((x - cx) * (x - cx) + (y - cy) * (y - cy) >= r2)
					continue;
				ushort m = W.Get(x, y);
				if (m == 0 || MatterSystem.Rules.IsProtectedLiquid(m) || !accepts(m) || MatterSystem.Rules.Durability[m] > maxDurability || Runtime.SpellTerrain.Roll(101) >= probability)
					continue;
				if (W.Set(x, y, 0)) {
					n++;
					Runtime.CellEaterParticles.Emit(x, y, m);
				}
			}
		}
		CellsTouched += n;
		return n;
	}

	/// <summary>One update of a MaterialSeaSpawnerComponent whose entity stands at (x, y) Noita px; the cells it made.</summary>
	public static int SpawnSea(float x, float y, in Core.Cells.MaterialSea.Shape shape, string material, ref int position, int framesRun = 0)
	{
		if (!Active)
			return 0;
		int n = Core.Cells.MaterialSea.Step(W, x, y, shape, Id(material), ref position,
			static (cellX, cellY) => Runtime.SpellTerrain.TryBodyPixel(cellX, cellY, out _), framesRun);
		CellsTouched += n;
		return n;
	}

	/// <summary>Puts a material into the free cells (no matter, no tile) at these Noita cells; how many it took.</summary>
	public static int Place(IEnumerable<(int x, int y)> cells, ushort material)
	{
		if (!Active || material == 0)
			return 0;
		int n = 0;
		foreach (var (x, y) in cells)
			if (W.Get(x, y) == 0 && !W.IsExternalSolid(x, y) && W.Set(x, y, material))
				n++;
		CellsTouched += n;
		return n;
	}

	/// <summary>
	/// Converts matter in a growing ring around a point (Noita px), including the center on its first pass: every cell whose material
	/// <paramref name="target"/> maps to something else becomes that. Returns the cells changed.
	/// </summary>
	public static int Convert(Vector2 world, float prevRadius, float radius, bool circle, Func<ushort, ushort> target, int max,
		Core.Cells.ConverterFire fire = default, Core.Cells.ConverterStains stains = default, bool[] replaceSame = null)
	{
		if (!Active)
			return 0;
		var (cx, cy) = Cell(world);
		using var temperature = fire.Temperature != 0 ? HostTemperature.Begin() : default;
		int n = Core.Cells.MaterialConversion.Convert(W, cx, cy, prevRadius, radius, circle, target, max, fire, stains, replaceSame);
		CellsTouched += n;
		return n;
	}

	public static bool Matches(ushort m, string name) => m != 0 && MatterSystem.Rules.Table.Name(m) == name;

	public static bool HasTag(ushort m, string tag) => m != 0 && MatterSystem.Rules.HasTag(m, tag);
}
