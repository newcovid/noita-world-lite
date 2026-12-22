using NoitaWorld.Core;
using System;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>A terrain operation runs the same protection and pixel rules against the selected foreground.
/// Only the authoritative operation enters Terraria's mutable world, item and message paths.</summary>
internal static class SpellTerrain
{
	internal readonly struct Operation : IDisposable
	{
		private readonly CastEvents.Scope _event;
		private readonly TerrainPrediction.AuthoritativeScope _receipt;
		private readonly CellCastOrigin.Scope _matter;
		internal Operation(CastEventKey? key, CastEventKey[] aliases = null, CellCastSource source = null, bool ownsFormalGround = false)
		{
			_event = new(key, ownsFormalGround);
			_matter = CellCastOrigin.Enter(CellCastSource.Join(source, CellCastOrigin.Current));
			_receipt = new TerrainPrediction.AuthoritativeScope(key.GetValueOrDefault(), aliases);
		}
		public void Dispose() { _receipt.Dispose(); _matter.Dispose(); _event.Dispose(); }
	}
	internal static Operation Begin(bool ownsFormalGround = false) => new(CastEvents.Next(CastEventSite.Terrain), ownsFormalGround: ownsFormalGround);
	internal static bool CanWrite => TerrainPrediction.Simulating || Authority.Write();
	private static readonly TerrariaLiquids NativeWater = new();
	internal static ILiquidHost Liquids => TerrainPrediction.Simulating
		? TerrainPrediction.SimulationMatter?.Liquids ?? throw new InvalidOperationException("Private cast liquid host is missing")
		: MatterSystem.World?.Liquids ?? NativeWater;
	internal enum SettlementKind : byte { Crystal, PixelChemistry, WholeChemistry, Water, TerminalHeat, Temperature, ConnectedConversion }
	private static readonly ConditionalWeakTable<CellWorld, CastSettlement> Settlements = new();
	internal static Operation Settle(CellCastSource sources, int x, int y, SettlementKind kind)
	{
		if (sources == null) return new(CastEvents.Next(CastEventSite.MatterSettlement));
		var cells = TerrainPrediction.SimulationMatter ?? MatterSystem.World;
		if (cells == null) return new(null, source: sources);
		var primaryKey=SettlementKey(sources,cells,(byte)kind,x,y);
		if (primaryKey is not { } primary) return new(null,source:sources);
		if (CellCastOrigin.DirectWrite is { } writer) CastOwnerGround.InheritRoot(writer, primary);
		if (TerrainPrediction.Simulating) return new(primary,source:sources);
		var others = CastSettlement.OtherInputs(sources);
		if (Main.netMode != NetmodeID.Server || others == null) return new(primary, source: sources);
		var aliases = new CastEventKey[others.Count];
		for (int i = 0; i < others.Count; i++) aliases[i] = primary with { Cast = others[i] };
		return new(primary, aliases, sources);
	}
	// Foreground operations use low kind numbers. Material-worker events use the high half at cell coordinates.
	internal static CastEventKey? SettlementKey(CellCastSource sources, CellWorld cells, byte kind, int x, int y)
	{
		var primary = Settlements.GetOrCreateValue(cells).Next(sources.First.Cast, cells.Frame, kind, x, y);
		if (TerrainPrediction.Simulating) {
			var guard = NetworkSession.Client?.Guard;
			bool Owns(CastEventKey cause) => !OwnerCastReconciliation.Abandoned(cause) &&
				(guard == null || cause.Cast.ActorSession == guard.ActorSession && cause.Cast.WorldSession == guard.World.Session) &&
				(!OwnerCastReconciliation.Closed(cause.Cast) || OwnerCastReconciliation.TracksGround(cause));
			if (!Owns(sources.First)) {
				CastInputKey? alive = null;
				foreach (var cause in sources) if (Owns(cause)) { alive = cause.Cast; break; }
				if (alive == null) return null;
				primary = primary with { Cast = alive.Value };
			}
			foreach (var cause in sources) {
				if (OwnerCastReconciliation.Abandoned(cause)) continue;
				OwnerCastReconciliation.ReadFrom(cause, primary);
			}
		}
		return primary;
	}
	internal static int Roll(int exclusive) => CastEvents.Current.HasValue ?
		Math.Min(exclusive - 1, (int)(CastEvents.UnitRandom() * exclusive)) : Main.rand.Next(exclusive);
	internal static int BodyRoll(int x, int y)
	{
		if (CastEvents.Current is not { } key) return Main.rand.Next(101);
		using var pixel = new CastEvents.Scope(key.Child((uint)CastEventSite.Terrain, (uint)x, (uint)y));
		return Roll(101);
	}

	internal static bool ConsumeBody(int x, int y, out ushort material)
	{
		if (!TerrainPrediction.Simulating) return BodyDamage.ConsumeGridCell(x, y, out material);
		var cells = TerrainPrediction.SimulationMatter;
		var pixel = cells?.RigidAt(x, y);
		material = pixel?.Material ?? 0;
		return pixel is { RemoveRequested: false } && cells.ChangeRigid(x, y, 0);
	}

	internal static bool HasProjectileCorpses => TerrainPrediction.Simulating
		? OwnerBodies.Current?.HasCorpseCells == true : BodyCells.HasCorpseCells;

	internal static bool IsProjectileCorpse(Body body) => TerrainPrediction.Simulating
		? OwnerBodies.Current?.IsCorpseBody(body) == true : BodyCells.IsCorpseBody(body);

	internal static bool TryProjectileCorpse(int x, int y, out Body body, out ushort material)
	{
		if (!TerrainPrediction.Simulating) return BodyCells.TryCorpseCell(x, y, out body, out material);
		if (OwnerBodies.Current is { } owner) return owner.TryCorpseCell(x, y, out body, out material);
		body = null;
		material = 0;
		return false;
	}

	internal static bool TryBodyPixel(int x, int y, out ushort material) => TryBodyPixel(x, y, out _, out material);

	internal static bool TryBodyPixel(int x, int y, out Body body, out ushort material)
	{
		if (!TerrainPrediction.Simulating) return BodyCells.TryCell(x, y, out body, out material);
		if (OwnerBodies.Current is { } bodies) return bodies.TryPlacedPixel(x, y, out body, out material);
		throw new PredictionTerrainUnavailableException(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
	}

	internal readonly struct Foreground
	{
		internal readonly int X, Y;
		internal readonly Tile Host;
		internal readonly bool Changed;
		internal readonly PredictedTerrainTile State;
		internal Foreground(int x, int y)
		{
			X = x; Y = y; Host = Main.tile[x, y];
			State = default;
			Changed = TerrainPrediction.Simulating && TerrainPrediction.ReadCollision(x, y, out State);
		}
		internal bool HasTile => Changed ? State.HasTile : Host.HasTile;
		internal bool Active => Changed ? State.Active : Host.HasUnactuatedTile;
		internal bool Solid => HasTile && Main.tileSolid[Type];
		internal ushort Type => Changed ? State.Type : Host.TileType;
		internal ushort Material => Changed ? State.Material : MatterSystem.MaterialOfTile(X, Y, Host);
		internal ulong Pixels => Changed ? State.Pixels : GroundBites.MaskOf(X, Y, Host);
		internal int Durability => Balance.TileDurability(X, Y, Type);
		internal bool Bitable(out ushort material, bool allowCursed = false)
		{
			if (!Changed) return GroundBites.Bitable(X, Y, Host, out material, allowCursed);
			material = State.Material;
			if (!State.BlocksRay || Main.tileFrameImportant[State.Type] || FusionMap.DropsInsteadOfMatter(State.Type)) return false;
			if (material == 0 && allowCursed && Cursed) material = NoitaTileData.MaterialAt(X, Y);
			return material != 0;
		}
		internal bool Cursed => Host.HasTile && (!Changed || Host.TileType == State.Type) && WorldBoundary.HasCursedRock(X, Y, Host);
		internal bool Breakable(int limit, NoitaEntity source = null, int margin = 0, bool allowSupportedTree = false) =>
			CheckBreakable(limit, source, margin, delegatedBore: false, allowSupportedTree: allowSupportedTree);

		internal bool BreakableForDelegatedBore(int limit, NoitaEntity source, int margin) =>
			CheckBreakable(limit, source, margin, delegatedBore: true);

		internal bool CheckBreakable(int limit, NoitaEntity source, int margin, bool delegatedBore,
			bool allowSupportedTree = false, bool blackHole = false)
		{
			if (!HasTile || !WorldGen.InWorld(X, Y, margin)) return false;
			bool allowed = delegatedBore ? TerrainProtection.AllowsTileDamageInWorld(X, Y, source) :
				TerrainProtection.CanDamageTile(X, Y, source);
			if (!allowed) return false;
			ushort type = Type;
			if (Main.tileContainer[type] || TileID.Sets.BasicChest[type] || TileID.Sets.BasicDresser[type] ||
				type is TileID.DemonAltar or TileID.ShadowOrbs or TileID.LihzahrdAltar or TileID.PlanteraBulb) return false;
			bool cursedBlackHole = blackHole && Cursed;
			if (!cursedBlackHole && (Durability > limit || !TileLoader.CanExplode(X, Y))) return false;
			if (WorldGen.CanKillTile(X, Y)) return true;
			return allowSupportedTree && !delegatedBore && CanBreakWithSupportedTree(limit, source, margin, type);
		}

		private bool CanBreakWithSupportedTree(int limit, NoitaEntity source, int margin, ushort type)
		{
			if (TileID.Sets.Boulders[type] || type is TileID.ClosedDoor or TileID.Teleporter)
				return false;
			bool blockDamaged = false;
			if (!TileLoader.CanKillTile(X, Y, type, ref blockDamaged) || !HasSupportedCuttableTree(X, Y))
				return false;
			var above = new Foreground(X, Y - 1);
			return !above.Active || above.CheckBreakable(limit, source, margin, delegatedBore: false);
		}
	}

	/// <summary>True when raw tile (<paramref name="x"/>, <paramref name="y"/> - 1) is an active axe-cuttable tree, cactus, fallen log, or bamboo stalk.</summary>
	internal static bool HasSupportedCuttableTree(int x, int y) =>
		y > 1 && WorldGen.InWorld(x, y - 1) && Main.tile[x, y - 1] is { HasTile: true } above &&
		TerrainCut.IsCuttableTreeOrStalk(above.TileType);

	/// <summary>
	/// Fells an axe-cuttable tree/stalk directly supported by (<paramref name="x"/>, <paramref name="y"/>) (dropping wood/bamboo)
	/// immediately before breaking or biting its root ground block, so <c>WorldGen.CanKillTile</c> unlocks cleanly.
	/// </summary>
	internal static void FellSupportedTreeIfAny(int x, int y, int limit, NoitaEntity source = null, int margin = 0)
	{
		if (!HasSupportedCuttableTree(x, y)) return;
		var above = new Foreground(x, y - 1);
		if (!above.Active || !TerrainCut.IsCuttableTreeOrStalk(above.Type) || !above.Breakable(limit, source, margin))
			return;
		if (CutWhole(x, y - 1, drop: true))
			Explosion.TilesDestroyed++;
	}

	internal static bool CutWhole(int x, int y, bool drop, bool vanillaMessage = true)
	{
		if (TerrainPrediction.Simulating) return CastEvents.Current is { } key && TerrainPrediction.TryCut(key, x, y, PixelMasks.Full, out _);
		if (!Authority.Write() || CastOwnerGround.DelegatesCut(x, y)) return false;
		TerrainPrediction.BeforeAuthoritative(x, y);
		TileBreakSounds.KillTile(x, y, noItem: !drop, nativeRelayOnClear: vanillaMessage);
		if (Main.tile[x, y].HasTile) return false;
		TerrainPrediction.NoteAuthoritative(x, y);
		if (vanillaMessage && Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.TileManipulation, -1, -1, null, 0, x, y);
		return true;
	}

	internal static bool Place(int x, int y, ushort type, bool forced)
	{
		if (TerrainPrediction.Simulating)
			return CastEvents.Current is { } key && TerrainPrediction.TryPlace(key, x, y, type, MatterSystem.HostMaterial(type), PixelMasks.Full);
		if (!Authority.Write() || CastOwnerGround.DelegatesPlacement(x, y, type)) return false;
		TerrainPrediction.BeforeAuthoritative(x, y);
		if (!WorldGen.PlaceTile(x, y, type, mute: true, forced: forced)) return false;
		TerrainPrediction.NoteAuthoritative(x, y);
		return true;
	}
}
