using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Authoritative host-to-CellWorld coupling for actuators, one-way wiring electricity,
/// falling sand wake, and throttled dynamic fire/water projectile cell interactions.
/// </summary>
public sealed class TerrariaMatterCouplingSystem : ModSystem
{
	internal static readonly MatterCouplingBudget Budget = new();

	public override void Load()
	{
		On_Wiring.DeActive += OnWiringDeActive;
		On_Wiring.ReActive += OnWiringReActive;
		On_Wiring.HitWireSingle += OnWiringHitWireSingle;
	}

	public override void Unload()
	{
		On_Wiring.DeActive -= OnWiringDeActive;
		On_Wiring.ReActive -= OnWiringReActive;
		On_Wiring.HitWireSingle -= OnWiringHitWireSingle;
		Budget.Reset();
	}

	public override void OnWorldLoad() => Budget.Reset();

	public override void OnWorldUnload() => Budget.Reset();

	private static void OnWiringDeActive(On_Wiring.orig_DeActive orig, int i, int j)
	{
		orig(i, j);
		NotifyActuatorTileChanged(i, j);
	}

	private static void OnWiringReActive(On_Wiring.orig_ReActive orig, int i, int j)
	{
		orig(i, j);
		NotifyActuatorTileChanged(i, j);
	}

	private static void NotifyActuatorTileChanged(int i, int j)
	{
		if (!Authority.Write() || MatterSystem.World == null || !WorldGen.InWorld(i, j))
			return;
		MatterSystem.TileChanged(i, j, wake: true);
		if (Main.netMode == NetmodeID.Server)
			WorldReplication.TileChanged(i, j);
	}

	// Strictly one-way: Wiring -> CellWorld Electricity. Ordinary CellWorld Electricity never calls Wiring.TripWire.
	private static void OnWiringHitWireSingle(On_Wiring.orig_HitWireSingle orig, int i, int j)
	{
		orig(i, j);

		if (!Authority.Write() || TWorld.Instance == null || MatterSystem.World is not { } cells ||
			cells.Rules is not { } rules || NoitaWorldConfig.MatterOnTiles == MatterTileMode.Off ||
			!WorldGen.InWorld(i, j, 1) || !MatterSystem.ChemistryAllowed(i, j))
			return;

		if (!HasConductiveCouplingJunction(cells, rules, i, j))
			return;

		if (!Budget.TryConsumeWirePulse(i, j, Main.GameUpdateCount))
			return;

		var (cx, cy) = MatterCouplingBudget.TileCenterNoitaCell(i, j);
		NoitaEntity walker = Electric.SpawnWalker(TWorld.Instance, cx, cy, dpsOwnerSlot: -1);
		if (walker?.First<ElectricityBehaviour>()?.Spark is { } spark)
			spark.AllowHeat = static (x, y) => MatterSystem.ChemistryAllowed(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
	}

	private static bool HasConductiveCouplingJunction(CellWorld cells, NoitaMaterials rules, int tx, int ty)
	{
		Tile tile = Main.tile[tx, ty];
		if (!tile.RedWire && !tile.BlueWire && !tile.GreenWire && !tile.YellowWire && !tile.HasActuator)
			return false;

		if (tile.LiquidAmount > 0) {
			int liquidKind = tile.LiquidType + 1;
			ushort liquidMaterial = (uint)liquidKind < (uint)rules.LiquidMaterial.Length ? rules.LiquidMaterial[liquidKind] : (ushort)0;
			if (liquidMaterial != 0 && rules.ConductiveLiquid[liquidMaterial])
				return true;
		}

		int x0 = tx << WorldScale.TileBits;
		int y0 = ty << WorldScale.TileBits;
		for (int ly = 0; ly < WorldScale.NoitaPixelsPerTile; ly++) {
			int y = y0 + ly;
			for (int lx = 0; lx < WorldScale.NoitaPixelsPerTile; lx++) {
				int x = x0 + lx;
				ushort cellMat = cells.Get(x, y);
				if (cellMat != 0 && rules.Conductive[cellMat])
					return true;
				if (ElectricBodies.At(x, y) != 0)
					return true;
				ushort looked = cells.Electricity.Look(x, y, out bool occupied);
				if (occupied && looked != 0 && rules.ConductiveLiquid[looked])
					return true;
			}
		}

		if (tile.HasUnactuatedTile && IsMetalHazardTile(tile.TileType)) {
			int minX = x0 - 1;
			int maxX = x0 + WorldScale.NoitaPixelsPerTile;
			int minY = y0 - 1;
			int maxY = y0 + WorldScale.NoitaPixelsPerTile;
			for (int y = minY; y <= maxY; y++) {
				for (int x = minX; x <= maxX; x++) {
					if ((uint)x >= (uint)cells.Width || (uint)y >= (uint)cells.Height)
						continue;
					ushort looked = cells.Electricity.Look(x, y, out bool occupied);
					if (occupied && looked != 0 && (rules.Conductive[looked] || rules.ConductiveLiquid[looked]))
						return true;
				}
			}
		}

		return false;
	}

	private static bool IsMetalHazardTile(ushort tileType) => tileType is
		TileID.Traps or
		TileID.GeyserTrap or
		TileID.Spikes or
		TileID.InletPump or
		TileID.OutletPump or
		TileID.LandMine;
}

/// <summary>
/// Per-projectile coupling for falling sand/block wake and dynamic fire/water CellWorld interactions.
/// Static placed Torches, Campfires, and Furnaces are excluded and never auto-ignite CellWorld.
/// </summary>
public sealed class TerrariaMatterCouplingProjectile : GlobalProjectile
{
	private bool _hasTouchedCell;
	private ulong _lastCellTouchTick;

	public override bool InstancePerEntity => true;

	public override bool AppliesToEntity(Projectile projectile, bool lateInstantiation) =>
		lateInstantiation && (IsFallingBlockProjectile(projectile) ||
			IsIncendiaryProjectile(projectile.type) ||
			IsWaterExtinguishProjectile(projectile.type));

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		_hasTouchedCell = false;
		_lastCellTouchTick = 0;
	}

	public override void OnKill(Projectile projectile, int timeLeft)
	{
		if (!Authority.Write() || MatterSystem.World == null || !IsFallingBlockProjectile(projectile))
			return;

		int tx = (int)MathF.Floor(projectile.Center.X / WorldScale.TileWorldPixels);
		int ty = (int)MathF.Floor(projectile.Center.Y / WorldScale.TileWorldPixels);
		if (!WorldGen.InWorld(tx, ty))
			return;

		// Only refresh tile solids and wake neighbors; never generate free CellWorld sand pixels.
		MatterSystem.TileChanged(tx, ty, wake: true);
		if (Main.netMode == NetmodeID.Server)
			WorldReplication.TileChanged(tx, ty);
	}

	public override void PostAI(Projectile projectile)
	{
		if (!projectile.active || !Authority.Write() || MatterSystem.World is not { } cells ||
			cells.Rules is not { } rules || NoitaWorldConfig.MatterOnTiles == MatterTileMode.Off)
			return;

		bool incendiary = IsIncendiaryProjectile(projectile.type);
		bool waterSpray = !incendiary && IsWaterExtinguishProjectile(projectile.type);
		if (!incendiary && !waterSpray)
			return;

		ulong tick = Main.GameUpdateCount;
		if (incendiary) {
			if (!MatterCouplingBudget.CanProjectileTouchCells(_hasTouchedCell, _lastCellTouchTick, tick) ||
				!TerrariaMatterCouplingSystem.Budget.HasProjectileIgnitionBudget(tick))
				return;
			if (TryIgniteCellsNear(cells, rules, projectile.Center, tick)) {
				_hasTouchedCell = true;
				_lastCellTouchTick = tick;
			}
			return;
		}

		if (!MatterCouplingBudget.CanProjectileExtinguishCells(_hasTouchedCell, _lastCellTouchTick, tick) ||
			!TerrariaMatterCouplingSystem.Budget.HasProjectileExtinguishBudget(tick))
			return;
		if (TryExtinguishCellsNear(cells, projectile.Center, tick)) {
			_hasTouchedCell = true;
			_lastCellTouchTick = tick;
		}
	}

	private static bool TryIgniteCellsNear(CellWorld cells, NoitaMaterials rules, Vector2 worldCenter, ulong tick)
	{
		var (cx, cy) = Matter.Cell(worldCenter);
		const int radius = MatterCouplingBudget.FireIgnitionRadiusNoitaPx;
		const int radiusSq = radius * radius;
		bool hasRigid = cells.RigidCells is { Count: > 0 };
		bool any = false;

		for (int dy = -radius; dy <= radius; dy++) {
			int y = cy + dy;
			if ((uint)y >= (uint)cells.Height)
				continue;
			int ty = y >> WorldScale.TileBits;
			for (int dx = -radius; dx <= radius; dx++) {
				if (dx * dx + dy * dy > radiusSq)
					continue;
				int x = cx + dx;
				if ((uint)x >= (uint)cells.Width)
					continue;

				CellChunk chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
				if (chunk == null || (chunk.Population == 0 && !hasRigid))
					continue;

				int tx = x >> WorldScale.TileBits;
				if (!MatterSystem.ChemistryAllowed(tx, ty) || TerrainProtection.IsBuilding(tx, ty))
					continue;

				ushort mat = cells.Get(x, y);
				if (mat == 0) {
					if (!hasRigid || cells.RigidAt(x, y) is not { } rigid ||
						!rules.Burnable[rigid.Material] || rigid.Fire.Burning)
						continue;
				}
				else if (!rules.Burnable[mat] || cells.IsBurning(x, y)) {
					continue;
				}

				if (!TerrariaMatterCouplingSystem.Budget.HasProjectileIgnitionBudget(tick))
					return any;
				if (cells.Ignite(x, y)) {
					TerrariaMatterCouplingSystem.Budget.TryConsumeProjectileIgnition(tick);
					Matter.CellsTouched++;
					any = true;
				}
			}
		}

		return any;
	}

	private static bool TryExtinguishCellsNear(CellWorld cells, Vector2 worldCenter, ulong tick)
	{
		var (cx, cy) = Matter.Cell(worldCenter);
		const int radius = MatterCouplingBudget.WaterExtinguishRadiusNoitaPx;
		const int radiusSq = radius * radius;
		bool hasRigid = cells.RigidCells is { Count: > 0 };
		bool any = false;

		for (int dy = -radius; dy <= radius; dy++) {
			int y = cy + dy;
			if ((uint)y >= (uint)cells.Height)
				continue;
			int ty = y >> WorldScale.TileBits;
			for (int dx = -radius; dx <= radius; dx++) {
				if (dx * dx + dy * dy > radiusSq)
					continue;
				int x = cx + dx;
				if ((uint)x >= (uint)cells.Width)
					continue;

				CellChunk chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
				if (chunk == null || (chunk.Population == 0 && !hasRigid))
					continue;

				int tx = x >> WorldScale.TileBits;
				if (!MatterSystem.ChemistryAllowed(tx, ty) || TerrainProtection.IsBuilding(tx, ty))
					continue;

				if (!TerrariaMatterCouplingSystem.Budget.HasProjectileExtinguishBudget(tick))
					return any;
				if (cells.Extinguish(x, y)) {
					TerrariaMatterCouplingSystem.Budget.TryConsumeProjectileExtinguish(tick);
					Matter.CellsTouched++;
					any = true;
				}
			}
		}

		return any;
	}

	private static bool IsFallingBlockProjectile(Projectile projectile)
	{
		int type = projectile.type;
		if ((uint)type < (uint)ProjectileID.Sets.FallingBlockTileItem.Length &&
			ProjectileID.Sets.FallingBlockTileItem[type] != null)
			return true;
		return projectile.aiStyle == ProjAIStyleID.FallingTile;
	}

	internal static bool IsIncendiaryProjectile(int type) => type is
		ProjectileID.WandOfSparkingSpark or
		ProjectileID.Spark or
		ProjectileID.Flames or
		ProjectileID.FlamesTrap or
		ProjectileID.FireArrow or
		ProjectileID.HellfireArrow or
		ProjectileID.BallofFire or
		ProjectileID.Flamelash or
		ProjectileID.ImpFireball or
		ProjectileID.Fireball or
		ProjectileID.CultistBossFireBall or
		ProjectileID.MolotovCocktail or
		ProjectileID.MolotovFire or
		ProjectileID.MolotovFire2 or
		ProjectileID.MolotovFire3 or
		ProjectileID.GreekFire1 or
		ProjectileID.GreekFire2 or
		ProjectileID.GreekFire3 or
		ProjectileID.CursedFlameFriendly or
		ProjectileID.CursedFlameHostile or
		ProjectileID.CursedDartFlame or
		ProjectileID.EyeFire or
		ProjectileID.InfernoFriendlyBolt or
		ProjectileID.InfernoFriendlyBlast or
		ProjectileID.InfernoHostileBolt or
		ProjectileID.InfernoHostileBlast or
		ProjectileID.Flare or
		ProjectileID.BlueFlare or
		ProjectileID.SpelunkerFlare or
		ProjectileID.CursedFlare or
		ProjectileID.RainbowFlare or
		ProjectileID.ShimmerFlare or
		ProjectileID.DD2BetsyFireball or
		ProjectileID.DD2BetsyFlameBreath or
		ProjectileID.DD2PhoenixBowShot or
		ProjectileID.DD2FlameBurstTowerT1Shot or
		ProjectileID.DD2FlameBurstTowerT2Shot or
		ProjectileID.DD2FlameBurstTowerT3Shot or
		ProjectileID.Daybreak or
		ProjectileID.SolarWhipSwordExplosion or
		ProjectileID.SpiritFlame;

	internal static bool IsWaterExtinguishProjectile(int type) => type is
		ProjectileID.WaterGun or
		ProjectileID.WaterStream or
		ProjectileID.WaterBolt or
		ProjectileID.RainFriendly or
		ProjectileID.RainNimbus or
		ProjectileID.HolyWater or
		ProjectileID.UnholyWater or
		ProjectileID.BloodWater or
		ProjectileID.PureSpray or
		ProjectileID.Bubble or
		ProjectileID.FlaironBubble;
}
