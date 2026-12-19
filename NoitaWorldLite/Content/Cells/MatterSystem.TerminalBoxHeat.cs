using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

internal readonly record struct TerminalHostHeat(CellWorld World, CellEvent Event, ushort Type,
	ulong Mask, long ProjectionVersion);

public sealed partial class MatterSystem
{
	private static void StageTerminalHostHeat(CellEvent heat)
	{
		int tx = heat.X >> WorldScale.TileBits, ty = heat.Y >> WorldScale.TileBits;
		if (World is not { } cells || !WorldGen.InWorld(tx, ty, 2) ||
			cells.GetChunk(heat.X >> CellChunk.Bits, heat.Y >> CellChunk.Bits) is not { } chunk)
			return;
		long version = chunk.SolidVersion;
		var tile = new SpellTerrain.Foreground(tx, ty);
		if (Reactions.TerminalHeatSites.Add((heat.X, heat.Y, version)))
			Reactions.TerminalHeat.Add(new(cells, heat, tile.Type, tile.Pixels, version));
	}

	private static bool TerminalTargetPermitted(int x, int y) =>
		TerrainProtection.AllowsSource() && ChemistryAllowed(x, y) && !TerrainProtection.ProtectsMechanism(x, y);

	private static void ApplyTerminalHostHeat()
	{
		if (Reactions.TerminalHeat.Count == 0 || ReactionWorld is not { } spells || spells is TWorld host && LiteWorldState.IsSaving(host)) return;
		var changed = new HashSet<Point>();
		var published = new List<(CellWorld.PreparedTerminalHeat Ignition, bool Spread, CellCastSource Cause)>();
		var versions = new Dictionary<CellChunk, (long Before, long After)>();
		var removed = new Dictionary<Point, (ulong Original, ulong Bits)>();
		foreach (var request in Reactions.TerminalHeat) {
			if (request.World != World) continue;
			var e = request.Event;
			int tx = e.X >> WorldScale.TileBits, ty = e.Y >> WorldScale.TileBits;
			using var source = CellOrigin.Enter(e.SourceFlags);
			if (!TerminalTargetPermitted(tx, ty) || !WorldGen.CanKillTile(tx, ty) || !TileLoader.CanExplode(tx, ty) ||
				!TerminalTargetPermitted(tx, ty)) continue;
			var tile = new Point(tx, ty);
			var local = new SpellTerrain.Foreground(tx, ty);
			if (World.GetChunk(e.X >> CellChunk.Bits, e.Y >> CellChunk.Bits) is not { } chunk) continue;
			long projection = request.ProjectionVersion;
			if (versions.TryGetValue(chunk, out var version) && version.Before == projection) projection = version.After;
			ulong mask = request.Mask;
			ulong bit = PixelBit(e.X, e.Y);
			if (removed.TryGetValue(tile, out var prior) && prior.Original == mask) mask &= ~prior.Bits;
			if (!local.Bitable(out ushort material) || material != e.A ||
				!GroundBites.TryPrepareTerminalBite(tx, ty, request.Type, mask, bit, out var bite) ||
				!World.TryPrepareTerminalHeat(e.X, e.Y, material, e.B,
					projection, out var ignition)) {
				World.NoteNaturalHeatBoundary();
				continue;
			}
			using var cast = SpellTerrain.Settle(World.ActiveSources(e.CastSource), e.X, e.Y, SpellTerrain.SettlementKind.TerminalHeat);
			if (!GroundBites.CommitTerminalBite(bite)) continue;
			World.CommitTerminalHeat(ignition);
			versions[chunk] = (request.ProjectionVersion, chunk.SolidVersion);
			removed[tile] = (request.Mask, prior.Bits | bit);
			published.Add((ignition, e.Kind == CellEventKind.SolidIgnited, CellCastOrigin.Current));
			changed.Add(tile);
		}
		foreach (var (heat, spread, cause) in published) {
			using var cast = CellCastOrigin.Enter(cause);
			World.PublishTerminalHeat(heat);
			if (spread) World.EmitFire(heat.X, heat.Y, 2);
		}
		GroundBites.SettleTiles(changed);
		Reactions.TerminalHeat.Clear();
		Reactions.TerminalHeatSites.Clear();
	}
}
