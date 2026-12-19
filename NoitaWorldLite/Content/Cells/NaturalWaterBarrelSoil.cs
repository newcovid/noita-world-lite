using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

internal static class NaturalBarrelSoilRuntime
{
	internal static void Apply(CellWorld world)
	{
		if (!Authority.Write() || world.BarrelSoilRequests.Count == 0) return;
		try {
			foreach (var request in world.BarrelSoilRequests)
				ApplyOne(world, request);
		}
		finally {
			world.BarrelSoilRequests.Clear();
		}
	}

	private static void ApplyOne(CellWorld world, NaturalBarrelSoil r)
	{
		int tx = r.SoilX >> WorldScale.TileBits, ty = r.SoilY >> WorldScale.TileBits;
		ulong bit = 1UL << ((r.SoilY & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (r.SoilX & WorldScale.TileMask));
		using var origin = CellOrigin.Enter(r.Flags);
		if (!Permits(tx, ty)) {
			return;
		}
		if (!WorldGen.CanKillTile(tx, ty) || !TileLoader.CanExplode(tx, ty) || !Permits(tx, ty) ||
			!GroundBites.TryPrepareBarrelBite(tx, ty, bit, r.Soil, out var ground)) {
			return;
		}
		var host = world.Liquids;
		byte amount = 0;
		byte kind = host != null ? host.LiquidAt(tx, ty, out amount) : (byte)0;
		ushort material = kind > 0 && amount > 0 && kind < world.Rules.LiquidMaterial.Length
			? world.Rules.LiquidMaterial[kind] : (ushort)0;
		ulong hostMask = material == 0 ? 0 : HostLiquid.Occupied(ground.Remaining, amount);
		if (BodyCells.TryCell(r.X, r.Y, out _, out _) || BodyCells.TryCell(r.SoilX, r.SoilY, out _, out _) ||
			!world.TryPrepareBarrelSoil(r, material, hostMask, out var prepared) ||
			!GroundBites.BarrelBiteStillCurrent(ground) || !Permits(tx, ty)) {
			return;
		}

		if (LiteWorldState.IsSaving(TWorld.Instance)) {
			world.WakeAround(r.X, r.Y);
			world.MarkForced(r.X - 1, r.Y - 1, r.X + 1, r.Y + 1);
			return;
		}
		GroundBites.CommitBarrelBite(ground);
		world.CommitBarrelSoil(prepared);

		world.PublishBarrelSoil(r);
		MatterSystem.TileChanged(tx, ty);
		GroundBites.SettleTiles([new(tx, ty)]);
	}

	private static bool Permits(int x, int y) =>
		MatterSystem.ChemistryAllowed(x, y) && TerrainProtection.AllowsSource() &&
		!TerrainProtection.ProtectsMechanism(x, y);

}
