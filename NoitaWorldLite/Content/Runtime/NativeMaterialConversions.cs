using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public sealed partial class TWorld : IMaterialConversionHost
{
	public void ConvertMaterialEverywhere(string from, string to) =>
		ModContent.GetInstance<NativeMaterialConversions>().Request(from, to, UpdatedEntity);
}

/// <summary>
/// Native ConvertMaterialEverywhere is a saved, gradual conversion, not a one-shot explosion (native). Lite
/// materializes it within simulation regions, so remote pools are converted when approached without allocating an
/// entire Terraria world's gas. Each write still observes enemy, terrain, chemistry and building protection.
/// </summary>
public sealed class NativeMaterialConversions : ModSystem
{
	private sealed record Rule(string From, string To, bool Enemy);
	private readonly Dictionary<string, Rule> _rules = new(StringComparer.Ordinal);
	private readonly List<Point> _scan = new();
	private int _cursor;
	private ChunkCursor _progress;
	private struct ChunkCursor { public int Cells, Tiles; }
	private sealed class FrameBudget
	{
		public int CellScans = 4096, HostScans = 256, Changes = 1024, HostConversions = 64;
	}
	public int RuleCount => _rules.Count;
	public long ConvertedCells { get; private set; }
	public long ConvertedHostUnits { get; private set; }
	private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);

	public bool Request(string from, string to, NoitaEntity source)
	{
		if (!Authority.Write() || MatterSystem.Rules is not { } materials || from == to || materials.Id(from) == 0 || materials.Id(to) == 0) return false;
		// The currently requested native use is fish death water -> smoke. Other native material kinds require host
		// tile/rigid-body conversion semantics; do not silently claim those through the liquid bridge.
		if (from != "water" || to != "smoke") {
			if (Noted.Add(from + ":" + to)) Mod.Logger.Warn($"ConvertMaterialEverywhere '{from}' -> '{to}' needs a host conversion rule.");
			return false;
		}
		bool enemy = TerrainProtection.FromEnemy(source) || (CellOrigin.Flags & CellChunk.EnemyMatter) != 0;
		var rule = new Rule(from, to, enemy);
		if (!Enabled(rule)) return false;
		if (_rules.TryGetValue(from, out var existing) && existing.To == to) {
			// Repeated fish deaths are idempotent; an independently permitted player conversion keeps that origin.
			_rules[from] = existing with { Enemy = existing.Enemy && enemy };
			return true;
		}
		_rules[from] = rule;
		_scan.Clear(); _cursor = 0; _progress = default;
		if (source != null) _scan.Add(new Point((int)source.X >> CellChunk.Bits, (int)source.Y >> CellChunk.Bits));
		return true;
	}

	private static bool Enabled(Rule rule) => (!rule.Enemy || NoitaWorldConfig.EnemyTerrainDestruction) &&
		NoitaWorldConfig.TerrainOnTiles != MatterTileMode.Off && NoitaWorldConfig.MatterOnTiles != MatterTileMode.Off;
	private static bool Allowed(Rule rule, int x, int y) => Enabled(rule) && WorldGen.InWorld(x, y, 2) &&
		TerrainProtection.CanDamageTile(x, y) && MatterSystem.ChemistryAllowed(x, y);

	public override void PostUpdateEverything()
	{
		if (!Authority.Write() || !_rules.Values.Any(Enabled) || MatterSystem.World == null) return;
		if (_cursor >= _scan.Count) RebuildScan();
		var budget = new FrameBudget();
		while (_cursor < _scan.Count) {
			var point = _scan[_cursor];
			// A scan lasts several frames: a teleport/death must not allocate gas in an abandoned region.
			if (CurrentlySimulated(point) && !ConvertChunk(point.X, point.Y, ref _progress, budget)) break;
			_cursor++; _progress = default;
		}
	}

	private static bool CurrentlySimulated(Point point)
	{
		if (MatterSystem.World.Simulated != null && !MatterSystem.World.Simulated(point.X, point.Y)) return false;
		foreach (Player player in Main.ActivePlayers) {
			if (player.dead) continue;
			int x = (int)(player.Center.X / 16), y = (int)(player.Center.Y / 16);
			if (point.X >= Math.Max(0, x - MatterSystem.RangeX) / CellChunk.TilesPerSide &&
				point.X <= Math.Min(Main.maxTilesX - 1, x + MatterSystem.RangeX) / CellChunk.TilesPerSide &&
				point.Y >= Math.Max(0, y - MatterSystem.RangeY) / CellChunk.TilesPerSide &&
				point.Y <= Math.Min(Main.maxTilesY - 1, y + MatterSystem.RangeY) / CellChunk.TilesPerSide) return true;
		}
		return false;
	}

	private void RebuildScan()
	{
		_scan.Clear(); _cursor = 0; _progress = default;
		var visited = new HashSet<Point>();
		foreach (Player player in Main.ActivePlayers) {
			if (player.dead) continue;
			int x = (int)(player.Center.X / 16), y = (int)(player.Center.Y / 16);
			int left = Math.Max(0, x - MatterSystem.RangeX) / CellChunk.TilesPerSide;
			int right = Math.Min(Main.maxTilesX - 1, x + MatterSystem.RangeX) / CellChunk.TilesPerSide;
			int top = Math.Max(0, y - MatterSystem.RangeY) / CellChunk.TilesPerSide;
			int bottom = Math.Min(Main.maxTilesY - 1, y + MatterSystem.RangeY) / CellChunk.TilesPerSide;
			for (int cy = top; cy <= bottom; cy++) for (int cx = left; cx <= right; cx++)
				if (visited.Add(new Point(cx, cy))) _scan.Add(new Point(cx, cy));
		}
	}

	/// <summary>Exhaust one fixture chunk through the same budgeted cursor, for the isolated effect probe.</summary>
	internal void ConvertChunk(int cx, int cy)
	{
		var progress = new ChunkCursor();
		while (!ConvertChunk(cx, cy, ref progress, new FrameBudget())) { }
	}

	private bool ConvertChunk(int cx, int cy, ref ChunkCursor progress, FrameBudget budget)
	{
		if (!Authority.Write() || MatterSystem.World is not { } world || MatterSystem.Rules is not { } materials ||
			!_rules.TryGetValue("water", out var rule) || !Enabled(rule)) return true;
		ushort from = materials.Id(rule.From), to = materials.Id(rule.To);
		if (from == 0 || to == 0) return true;
		using var origin = CellOrigin.Enter((byte)(CellOrigin.Flags | (rule.Enemy ? CellChunk.EnemyMatter : 0)));
		if (world.GetChunk(cx, cy) is { } chunk) {
			while (progress.Cells < CellChunk.Area) {
				if (budget.CellScans <= 0 || budget.Changes <= 0) return false;
				int i = progress.Cells++; budget.CellScans--;
				if (chunk.Mat[i] != from) continue;
				int x = cx * CellChunk.Size + (i & CellChunk.Mask), y = cy * CellChunk.Size + (i >> CellChunk.Bits);
				if (Allowed(rule, x >> WorldScale.TileBits, y >> WorldScale.TileBits) && world.Set(x, y, to)) { ConvertedCells++; budget.Changes--; }
			}
		}
		else progress.Cells = CellChunk.Area;
		while (progress.Tiles < CellChunk.TilesPerSide * CellChunk.TilesPerSide) {
			if (budget.HostScans <= 0 || budget.HostConversions <= 0 || budget.Changes < 15) return false;
			int i = progress.Tiles++; budget.HostScans--;
			int x = cx * CellChunk.TilesPerSide + i % CellChunk.TilesPerSide, y = cy * CellChunk.TilesPerSide + i / CellChunk.TilesPerSide;
			if (!Allowed(rule, x, y) || MatterSystem.LiquidMaterial(x, y) != from || Main.tile[x, y].LiquidAmount < WorldScale.LiquidPerPixel) continue;
			budget.HostConversions--;
			int made = MatterSystem.LiquidToMatter(x, y, to);
			if (made <= 0) continue;
			ConvertedCells += made; budget.Changes -= made; ConvertedHostUnits += made * WorldScale.LiquidPerPixel;
			world.HostChanged(x, y);
		}
		return true;
	}

	internal List<TagCompound> CaptureRules() => _rules.Values.Select(rule => new TagCompound {
		["from"] = rule.From, ["to"] = rule.To, ["enemy"] = rule.Enemy,
	}).ToList();
	internal void RestoreRules(IEnumerable<TagCompound> saved)
	{
		_rules.Clear(); _scan.Clear(); _cursor = 0; _progress = default;
		foreach (var tag in saved) {
			string from = tag.GetString("from"), to = tag.GetString("to");
			if (from == "water" && to == "smoke") _rules[from] = new Rule(from, to, tag.GetBool("enemy"));
		}
	}
	public override void ClearWorld() { RestoreRules(Array.Empty<TagCompound>()); ConvertedCells = ConvertedHostUnits = 0; }
	public override void SaveWorldData(TagCompound tag)
	{
		if (!Program.IsMainThread && !WorldGen.generatingWorld && TWorld.Instance != null) {
			if (Main.netMode == NetmodeID.Server) { World.LiteWorldState.CaptureForSave(() => SaveWorldData(tag)); return; }
			if (!Main.gameMenu) { Main.RunOnMainThread(() => SaveWorldData(tag)).GetAwaiter().GetResult(); return; }
		}
		if (_rules.Count > 0) tag["nativeMaterialConversions"] = CaptureRules();
	}
	public override void LoadWorldData(TagCompound tag) => RestoreRules(tag.GetList<TagCompound>("nativeMaterialConversions"));
}
