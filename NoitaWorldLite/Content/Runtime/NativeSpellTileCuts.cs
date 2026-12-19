using System;
using NoitaWorld.Core;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Enums;
using Terraria.GameContent.Achievements;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>Terraria weapon-cuttable props hit by the authoritative travel of a damaging Noita shot.</summary>
internal static class NativeSpellTileCuts
{
	internal static void Along(ProjectileBehaviour shot, Vector2 from, Vector2 to, Point? impact)
	{
		if ((!shot.World.IsPrivateCast && !Authority.Write()) || NoitaWorldConfig.TerrainOnTiles == MatterTileMode.Off || shot.DamageScale <= 0)
			return;
		var path = CastEvents.Next(CastEventSite.Terrain);
		if (float.IsFinite(from.X) && float.IsFinite(from.Y) && float.IsFinite(to.X) && float.IsFinite(to.Y) &&
			Main.tile.Width > 0 && Main.tile.Height > 0) {
			int minTx = (int)Math.Floor(MathF.Min(from.X, to.X) / (double)WorldScale.TileWorldPixels);
			int maxTx = (int)Math.Floor(MathF.Max(from.X, to.X) / (double)WorldScale.TileWorldPixels);
			int minTy = (int)Math.Floor(MathF.Min(from.Y, to.Y) / (double)WorldScale.TileWorldPixels);
			int maxTy = (int)Math.Floor(MathF.Max(from.Y, to.Y) / (double)WorldScale.TileWorldPixels);
			if (impact is { } impactTile) {
				if (impactTile.X < minTx) minTx = impactTile.X;
				if (impactTile.X > maxTx) maxTx = impactTile.X;
				if (impactTile.Y < minTy) minTy = impactTile.Y;
				if (impactTile.Y > maxTy) maxTy = impactTile.Y;
			}
			int cMinTx = Math.Max(1, minTx), cMaxTx = Math.Min(Math.Min(Main.maxTilesX - 2, (int)Main.tile.Width - 1), maxTx);
			int cMinTy = Math.Max(1, minTy), cMaxTy = Math.Min(Math.Min(Main.maxTilesY - 2, (int)Main.tile.Height - 1), maxTy);
			if (cMinTx > cMaxTx || cMinTy > cMaxTy)
				return;
			if (cMaxTx - cMinTx <= 64 && cMaxTy - cMinTy <= 64) {
				bool anyCuttable = false;
				for (int ty = cMinTy; ty <= cMaxTy && !anyCuttable; ty++)
					for (int tx = cMinTx; tx <= cMaxTx; tx++) {
						Tile t = Main.tile[tx, ty];
						if (t.HasUnactuatedTile && Main.tileCut[t.TileType]) {
							anyCuttable = true;
							break;
						}
					}
				if (!anyCuttable)
					return;
			}
		}

		using var terrain = TerrainProtection.Enter(shot.Entity);
		bool? damaging = null;
		bool[] ignored = null;
		var walk = new TileRay.GridWalk(from, to);
		Point? last = null;
		if (walk.Exit > 0f) CutAt(walk.At);
		for (int step = 0; step < TileRay.MaximumTileSteps && walk.Next(out float entry, out _); step++)
			if (walk.Exit > entry) CutAt(walk.At);
		// The collision ray stops just before a solid tile's edge, including a rolling cactus.
		if (impact is { } tile && tile != last)
			CutAt(tile);

		void CutAt(Point at)
		{
			last = at;
			if (damaging == false || !WorldGen.InWorld(at.X, at.Y, 1))
				return;
			var foreground = new SpellTerrain.Foreground(at.X, at.Y);
			Tile tile = foreground.Host;
			ushort type = foreground.Type;
			if (!foreground.Active || !Main.tileCut[type])
				return;
			damaging ??= shot.TotalDamage() > 0f;
			if (damaging != true)
				return;
			ignored ??= Damage.OwnerOf(shot.Entity)?.GetTileCutIgnorance(allowRegrowth: false, fromTrap: false) ??
				TileID.Sets.TileCutIgnore.None;
			if (ignored[type] || !TerrainProtection.CanDamageFootprint(TerrainProtection.Footprint(at.X, at.Y, tile), shot.Entity))
				return;
			if (!CanCutHostTile(at.X, at.Y))
				return;

			var footprint = TerrainProtection.Footprint(at.X, at.Y, tile);
			CastEventKey? key = path is { } parent ? OwnerCastReconciliation.Link(parent,
				parent.Child((uint)CastEventSite.Terrain, (uint)at.X, (uint)at.Y)) : null;
			short frameX = tile.TileFrameX, frameY = tile.TileFrameY;
			if (shot.World is TWorld host && host.ElectricTerminals.TryHoldNativeCut(shot, at, type, current => {
				if (!current() || !SameTile() || !TerrainProtection.CanDamageFootprint(footprint, shot.Entity) ||
					!CanCutHostTile(at.X, at.Y) ||
					!current() || !SameTile() || !TerrainProtection.CanDamageFootprint(footprint, shot.Entity)) return;
				Commit();
			})) return;
			Commit();

			bool CanCutHostTile(int x, int y)
			{
				if (shot.World.IsPrivateCast)
					return WorldGen.CanCutTile(x, y, TileCuttingContext.AttackProjectile) && WorldGen.CanKillTile(x, y);
				try {
					return WorldGen.CanCutTile(x, y, TileCuttingContext.AttackProjectile) && WorldGen.CanKillTile(x, y);
				}
				catch (Exception ex) {
					ComponentErrors.Report(shot, ex);
					return false;
				}
			}

			bool SameTile()
			{
				Tile actual = Main.tile[at.X, at.Y];
				return actual.HasUnactuatedTile && actual.TileType == type && actual.TileFrameX == frameX && actual.TileFrameY == frameY &&
					TerrainProtection.Footprint(at.X, at.Y, actual) == footprint;
			}

			void Commit()
			{
				using var operation = new SpellTerrain.Operation(key);
				if (shot.World.IsPrivateCast) {
					if (key is not { } origin) return;
					for (int y = footprint.Top; y < footprint.Bottom; y++)
						for (int x = footprint.Left; x < footprint.Right; x++) {
							var member = new SpellTerrain.Foreground(x, y);
							if (member.Active && member.Type == type) TerrainPrediction.TryCut(origin, x, y, PixelMasks.Full, out _);
						}
					return;
				}
				var previous = key.HasValue ? new System.Collections.Generic.List<Point>() : null;
				if (previous != null)
					for (int y = footprint.Top; y < footprint.Bottom; y++)
						for (int x = footprint.Left; x < footprint.Right; x++) {
							var member = Main.tile[x, y];
							if (member.HasTile && member.TileType == type) {
								previous.Add(new(x, y));
								TerrainPrediction.BeforeAuthoritative(x, y);
							}
						}
				bool mining = AchievementsHelper.CurrentlyMining;
				try {
					AchievementsHelper.CurrentlyMining = true;
					TileBreakSounds.KillTile(at.X, at.Y, nativeRelayOnClear: true);
				}
				catch (Exception ex) {
					ComponentErrors.Report(shot, ex);
				}
				finally {
					AchievementsHelper.CurrentlyMining = mining;
				}
				if (previous != null)
					foreach (var member in previous)
						if (!Main.tile[member.X, member.Y].HasTile || Main.tile[member.X, member.Y].TileType != type)
							TerrainPrediction.NoteAuthoritative(member.X, member.Y);
				// Vanilla clients process the break message for sound, dust and framing. Spawns and drops are host-only.
				if (!Main.tile[at.X, at.Y].HasTile && Main.netMode == NetmodeID.Server)
					NetMessage.SendData(MessageID.TileManipulation, number: 0, number2: at.X, number3: at.Y);
			}
		}
	}

	/// <summary>Terraria weapon-cuttable props (pots, rolling cacti, cobwebs, vines, etc.) struck by a moving Emerald Tablet.</summary>
	internal static void CutRegion(NoitaWorld.Core.Entities.NoitaEntity source, Rectangle worldBounds)
	{
		if (!Authority.Write() || NoitaWorldConfig.TerrainOnTiles == MatterTileMode.Off || source == null)
			return;
		int minX = Math.Max(1, worldBounds.Left >> 4);
		int maxX = Math.Min(Main.maxTilesX - 2, worldBounds.Right >> 4);
		int minY = Math.Max(1, worldBounds.Top >> 4);
		int maxY = Math.Min(Main.maxTilesY - 2, worldBounds.Bottom >> 4);
		if (minX > maxX || minY > maxY)
			return;

		bool[] ignored = null;
		for (int y = minY; y <= maxY; y++) {
			for (int x = minX; x <= maxX; x++) {
				Tile tile = Main.tile[x, y];
				if (!tile.HasUnactuatedTile) continue;
				ushort type = tile.TileType;
				if (!Main.tileCut[type]) continue;
				ignored ??= Damage.OwnerOf(source)?.GetTileCutIgnorance(allowRegrowth: false, fromTrap: false) ??
					TileID.Sets.TileCutIgnore.None;
				if (ignored[type] || !TerrainProtection.CanDamageFootprint(TerrainProtection.Footprint(x, y, tile), source))
					continue;
				bool canCut;
				try {
					canCut = WorldGen.CanCutTile(x, y, TileCuttingContext.AttackProjectile) && WorldGen.CanKillTile(x, y);
				}
				catch (Exception ex) {
					NoitaWorldMod.Instance?.Logger.Warn($"Noita tile cut hook error: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
					continue;
				}
				if (!canCut)
					continue;
				bool mining = AchievementsHelper.CurrentlyMining;
				try {
					AchievementsHelper.CurrentlyMining = true;
					TileBreakSounds.KillTile(x, y, nativeRelayOnClear: true);
				}
				catch (Exception ex) {
					NoitaWorldMod.Instance?.Logger.Warn($"Noita tile cut kill error: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
				}
				finally {
					AchievementsHelper.CurrentlyMining = mining;
				}
				if (!Main.tile[x, y].HasTile && Main.netMode == NetmodeID.Server)
					NetMessage.SendData(MessageID.TileManipulation, number: 0, number2: x, number3: y);
			}
		}
	}
}
