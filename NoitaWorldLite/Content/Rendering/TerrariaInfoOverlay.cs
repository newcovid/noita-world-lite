using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>
/// Client-only, read-only visual overlay translating Terraria info accessories
/// (<c>dangerSense</c>, <c>detectCreature</c>, <c>findTreasure</c>, <c>accCritterGuide</c>)
/// to Noita matter hazards, cloaked/dark Noita creatures, Noita pickups, and rare Noita critters
/// across both singleplayer and multiplayer clients with a strict 64-hint/frame budget and zero network writes.
/// </summary>
public sealed class TerrariaInfoOverlay : ModSystem
{
	private const float SensorRangePx = 960f;
	private const int MaxViewportScanTiles = 160;

	private static NoitaMaterials _cachedRules;
	private static ushort _acidId, _lavaId, _radioactiveId, _poisonId;

	internal static int LastDangerCount { get; private set; }
	internal static int LastCreatureCount { get; private set; }
	internal static int LastTreasureCount { get; private set; }
	internal static int LastCritterGuideCount { get; private set; }
	internal static int LastTotalHints { get; private set; }
	internal static string LastCritterGuideName { get; private set; } = "";

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void OnWorldUnload() => ResetDiagnostics();

	public override void Unload()
	{
		ResetDiagnostics();
		_cachedRules = null;
		_acidId = _lavaId = _radioactiveId = _poisonId = 0;
	}

	private static void ResetDiagnostics()
	{
		LastDangerCount = 0;
		LastCreatureCount = 0;
		LastTreasureCount = 0;
		LastCritterGuideCount = 0;
		LastTotalHints = 0;
		LastCritterGuideName = "";
	}

	public override void PostUpdateEverything()
	{
		if (Main.dedServ || Main.gameMenu)
			return;
		Player player = Main.LocalPlayer;
		if (player is not { active: true, dead: false, ghost: false }) {
			ResetDiagnostics();
			return;
		}
		if (!player.dangerSense && !player.detectCreature && !player.findTreasure && !player.accCritterGuide) {
			ResetDiagnostics();
			return;
		}
		EvaluateForPlayer(player, cellsOverride: null, spWorldOverride: TWorld.Instance, forceClientPath: false, emitDust: true);
	}

	internal static void EvaluateForPlayer(Player player, CellWorld cellsOverride, TWorld spWorldOverride, bool forceClientPath, bool emitDust)
	{
		ResetDiagnostics();
		if (Main.dedServ || player is not { active: true, dead: false, ghost: false })
			return;

		int budget = WeatherAndPowderPolicy.MaxInfoOverlayHintsPerFrame;
		int dangerCount = 0, creatureCount = 0, treasureCount = 0, critterCount = 0;
		string critterName = "";

		bool hasOtherSensors = player.dangerSense || player.findTreasure || player.accCritterGuide;
		int creatureCap = hasOtherSensors ? 16 : WeatherAndPowderPolicy.MaxInfoOverlayHintsPerFrame;
		int treasureCap = player.dangerSense ? 16 : WeatherAndPowderPolicy.MaxInfoOverlayHintsPerFrame;
		int critterCap = 8;

		// 1. Hunter Potion / detectCreature: highlight Noita creatures (especially cloaked/invisible or darkened ones).
		if (player.detectCreature && budget > 0) {
			creatureCount = ScanCreatures(player, ref budget, creatureCap, emitDust);
		}

		// 2. Spelunker / findTreasure: highlight dropped Noita wands/tablets/potions/spells and world pickups (SP & MP).
		if (player.findTreasure && budget > 0) {
			treasureCount = ScanTreasures(player, spWorldOverride, forceClientPath, ref budget, treasureCap, emitDust);
		}

		// 3. Lifeform Analyzer / accCritterGuide: surface rare Noita creatures/critters nearby.
		if (player.accCritterGuide && budget > 0) {
			critterCount = ScanRareCritters(player, ref budget, critterCap, emitDust, out critterName);
		}

		// 4. Dangersense / dangerSense: highlight exposed Noita acid/lava/toxic cells (MatterSystem.World ?? ClientMatter.World) and traps.
		if (player.dangerSense && budget > 0) {
			CellWorld cells = cellsOverride ?? (forceClientPath ? ClientMatter.World : (MatterSystem.World ?? ClientMatter.World));
			dangerCount = ScanDangers(player, cells, spWorldOverride, forceClientPath, ref budget, emitDust);
		}

		LastCreatureCount = creatureCount;
		LastTreasureCount = treasureCount;
		LastCritterGuideCount = critterCount;
		LastDangerCount = dangerCount;
		LastCritterGuideName = critterName;
		LastTotalHints = creatureCount + treasureCount + critterCount + dangerCount;
	}

	private static int ScanCreatures(Player player, ref int budget, int cap, bool emitDust)
	{
		int count = 0;
		float rangeSq = SensorRangePx * SensorRangePx;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (count >= cap || budget <= 0)
				break;
			if (npc.life <= 0 || npc.ModNPC is not (NoitaCreature or PhysicsCreature))
				continue;
			if (npc.ModNPC is NoitaCreature { PuppetOf: >= 0 })
				continue;
			if (Vector2.DistanceSquared(npc.Center, player.Center) > rangeSq)
				continue;
			bool cloaked = npc.alpha > 80 ||
				(npc.TryGetGlobalNPC<NoitaEffectsNPC>(out var fx) &&
				(fx.Has(null, "INVISIBILITY") || (npc.ModNPC is NoitaCreature nc && nc.Proxy != null && fx.IsSpriteInvisible(nc.Proxy))));
			if (npc.friendly && npc.CountsAsACritter && !cloaked)
				continue;
			if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
				break;
			count++;
			if (emitDust && ((Main.GameUpdateCount + (uint)npc.whoAmI) & 3) == 0) {
				Color tint = cloaked ? new Color(255, 110, 80) : new Color(255, 175, 90);
				SpawnSparkle(npc.Center, DustID.MagicMirror, tint, scale: cloaked ? 1.15f : 0.85f);
			}
		}
		return count;
	}

	private static int ScanTreasures(Player player, TWorld spWorld, bool forceClientPath, ref int budget, int cap, bool emitDust)
	{
		int count = 0;
		float rangeSq = SensorRangePx * SensorRangePx;

		foreach (Item item in Main.ActiveItems) {
			if (count >= cap || budget <= 0)
				break;
			if (item.IsAir || item.playerIndexTheItemIsReservedFor is >= 0 and < Main.maxPlayers &&
				item.playerIndexTheItemIsReservedFor != player.whoAmI)
				continue;
			if (Vector2.DistanceSquared(item.Center, player.Center) > rangeSq)
				continue;
			bool valuable = item.ModItem is NoitaWand or SpellItem ||
				item.ModItem is NoitaThing thing && (thing.IsTablet || thing.IsContainer || thing.IsSunSeed || thing.IsEvilEye);
			if (!valuable)
				continue;
			if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
				break;
			count++;
			if (emitDust && ((Main.GameUpdateCount + (uint)item.whoAmI) & 3) == 0)
				SpawnSparkle(item.Center, DustID.TreasureSparkle, new Color(255, 225, 95), scale: 0.95f);
		}

		if (!forceClientPath && spWorld != null) {
			foreach (NoitaEntity entity in spWorld.ItemEntities) {
				if (count >= cap || budget <= 0)
					break;
				if (!entity.Alive || entity.Parent != null)
					continue;
				bool valuable = Pickups.PickupItem(entity) != null || NativeGold.IsNugget(entity) ||
					entity.HasTag("wand") || entity.HasTag("item_pickup");
				if (!valuable)
					continue;
				Vector2 worldPos = NoitaScale.ToWorld(entity);
				if (Vector2.DistanceSquared(worldPos, player.Center) > rangeSq)
					continue;
				if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
					break;
				count++;
				if (emitDust && ((Main.GameUpdateCount + (uint)entity.Id) & 3) == 0)
					SpawnSparkle(worldPos, DustID.TreasureSparkle, new Color(255, 230, 110), scale: 0.95f);
			}
			return count;
		}

		// Multiplayer client path (TWorld.Instance == null): read local synced PickupHints + EntityReplica treasure sprites.
		foreach (var hint in NetworkStory.Near) {
			if (count >= cap || budget <= 0)
				break;
			Vector2 hintPos = new(hint.X, hint.Y);
			if (Vector2.DistanceSquared(hintPos, player.Center) > rangeSq)
				continue;
			if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
				break;
			count++;
			if (emitDust && ((Main.GameUpdateCount + (uint)hint.Id) & 3) == 0)
				SpawnSparkle(hintPos, DustID.TreasureSparkle, new Color(255, 230, 110), scale: 0.95f);
		}

		foreach (var (id, image) in EntityReplica.Seen()) {
			if (count >= cap || budget <= 0)
				break;
			if (!IsReplicaTreasureImage(image))
				continue;
			var parts = EntityReplica.PiecesOf(id);
			if (parts == null || parts.Length == 0)
				continue;
			Vector2 pos = new(parts[0].X, parts[0].Y);
			if (Vector2.DistanceSquared(pos, player.Center) > rangeSq)
				continue;
			if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
				break;
			count++;
			if (emitDust && ((Main.GameUpdateCount + (uint)id) & 3) == 0)
				SpawnSparkle(pos, DustID.TreasureSparkle, new Color(255, 230, 110), scale: 0.9f);
		}

		return count;
	}

	private static int ScanRareCritters(Player player, ref int budget, int cap, bool emitDust, out string bestName)
	{
		int count = 0;
		bestName = "";
		int bestScore = int.MinValue;
		float rangeSq = SensorRangePx * SensorRangePx;

		foreach (NPC npc in Main.ActiveNPCs) {
			if (count >= cap || budget <= 0)
				break;
			if (npc.life <= 0 || npc.ModNPC is not (NoitaCreature or PhysicsCreature))
				continue;
			if (npc.ModNPC is NoitaCreature { PuppetOf: >= 0 })
				continue;
			if (Vector2.DistanceSquared(npc.Center, player.Center) > rangeSq)
				continue;

			var entry = LiteEnemyRegistry.ForType(npc.type)?.Entry;
			bool isMimic = npc.ModNPC is NoitaCreature nc && nc.File.Contains("mimic", StringComparison.OrdinalIgnoreCase);
			bool isRare = npc.CountsAsACritter || npc.rarity > 0 || isMimic ||
				(entry != null && (entry.Critter || entry.Boss || entry.EarliestTier >= 3));
			if (!isRare)
				continue;

			if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
				break;
			count++;
			int score = npc.rarity * 100 + (entry?.Boss == true ? 50 : 0) + (entry?.EarliestTier ?? 0) * 10 + (npc.CountsAsACritter ? 5 : 0);
			if (score > bestScore) {
				bestScore = score;
				bestName = npc.GivenOrTypeName;
			}
			if (emitDust && ((Main.GameUpdateCount + (uint)npc.whoAmI) & 3) == 0)
				SpawnSparkle(npc.Center, DustID.Enchanted_Gold, new Color(110, 235, 255), scale: 0.9f);
		}
		return count;
	}

	private static int ScanDangers(Player player, CellWorld cells, TWorld spWorld, bool forceClientPath, ref int budget, bool emitDust)
	{
		int count = 0;
		float rangeSq = SensorRangePx * SensorRangePx;

		// 1. Noita explosive/trap props (SP TWorld or MP EntityReplica).
		if (!forceClientPath && spWorld != null) {
			foreach (NoitaEntity entity in spWorld.Live) {
				if (budget <= 0)
					break;
				if (!entity.Alive || entity.Parent != null || entity is PlayerProxy or NpcProxy)
					continue;
				if (!IsTrapEntity(entity))
					continue;
				Vector2 pos = NoitaScale.ToWorld(entity);
				if (Vector2.DistanceSquared(pos, player.Center) > rangeSq)
					continue;
				if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
					break;
				count++;
				if (emitDust && ((Main.GameUpdateCount + (uint)entity.Id) & 3) == 0)
					SpawnSparkle(pos, DustID.Torch, new Color(255, 90, 50), scale: 1.0f);
			}
		}
		else {
			foreach (var (id, image) in EntityReplica.Seen()) {
				if (budget <= 0)
					break;
				if (!IsReplicaTrapImage(image))
					continue;
				var parts = EntityReplica.PiecesOf(id);
				if (parts == null || parts.Length == 0)
					continue;
				Vector2 pos = new(parts[0].X, parts[0].Y);
				if (Vector2.DistanceSquared(pos, player.Center) > rangeSq)
					continue;
				if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
					break;
				count++;
				if (emitDust && ((Main.GameUpdateCount + (uint)id) & 3) == 0)
					SpawnSparkle(pos, DustID.Torch, new Color(255, 90, 50), scale: 1.0f);
			}
		}

		// 2. Exposed dangerous Noita cells (acid, lava, radioactive_liquid, poison) in viewport.
		if (cells?.Rules == null || budget <= 0)
			return count;
		EnsureDangerMaterialIds(cells.Rules);
		if (_acidId == 0 && _lavaId == 0 && _radioactiveId == 0 && _poisonId == 0)
			return count;

		int centerTileX = (int)(player.Center.X / WorldScale.TileWorldPixels);
		int centerTileY = (int)(player.Center.Y / WorldScale.TileWorldPixels);
		int halfSpanTiles = MaxViewportScanTiles / 2;
		int maxTilesX = cells.Width > 0 ? cells.Width >> WorldScale.TileBits : Main.maxTilesX;
		int maxTilesY = cells.Height > 0 ? cells.Height >> WorldScale.TileBits : Main.maxTilesY;
		var box = WeatherAndPowderPolicy.ClampTileBox(
			centerTileX - halfSpanTiles, centerTileY - halfSpanTiles,
			centerTileX + halfSpanTiles, centerTileY + halfSpanTiles,
			maxTilesX, maxTilesY);
		if (!box.Valid)
			return count;

		int cx0 = box.X0 << WorldScale.TileBits;
		int cy0 = box.Y0 << WorldScale.TileBits;
		int cx1 = (box.X1 << WorldScale.TileBits) + WorldScale.TileMask;
		int cy1 = (box.Y1 << WorldScale.TileBits) + WorldScale.TileMask;
		const int stride = WorldScale.NoitaPixelsPerTile; // 1 cell sample per tile per phase
		int phaseX = (int)(Main.GameUpdateCount & 3);
		int phaseY = (int)((Main.GameUpdateCount >> 2) & 3);

		for (int cy = cy0 + phaseY; cy <= cy1 && budget > 0; cy += stride) {
			for (int cx = cx0 + phaseX; cx <= cx1 && budget > 0; cx += stride) {
				if (!cells.InBounds(cx, cy) || cells.IsExternalSolid(cx, cy))
					continue;
				ushort mat = cells.Get(cx, cy);
				if (mat == 0 || (mat != _acidId && mat != _lavaId && mat != _radioactiveId && mat != _poisonId))
					continue;
				Vector2 worldPos = new((cx + 0.5f) * WorldScale.WorldPixelsPerNoitaPixel,
					(cy + 0.5f) * WorldScale.WorldPixelsPerNoitaPixel);
				if (Vector2.DistanceSquared(worldPos, player.Center) > rangeSq)
					continue;
				if (!WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
					break;
				count++;
				if (emitDust)
					SpawnSparkle(worldPos, DustID.Torch, DangerColor(mat), scale: 0.9f);
			}
		}

		return count;
	}

	private static void EnsureDangerMaterialIds(NoitaMaterials rules)
	{
		if (ReferenceEquals(_cachedRules, rules))
			return;
		_cachedRules = rules;
		_acidId = rules.Id("acid");
		_lavaId = rules.Id("lava");
		_radioactiveId = rules.Id("radioactive_liquid");
		_poisonId = rules.Id("poison");
	}

	private static Color DangerColor(ushort mat) =>
		mat == _acidId ? new Color(110, 255, 90) :
		mat == _radioactiveId ? new Color(145, 255, 70) :
		mat == _poisonId ? new Color(195, 90, 255) :
		new Color(255, 110, 50);

	private static bool IsTrapEntity(NoitaEntity entity)
	{
		if (entity.HasTag("trap") || entity.HasTag("mine") || entity.HasTag("explosive_prop"))
			return true;
		string path = entity.FilePath;
		return !string.IsNullOrEmpty(path) &&
			(path.Contains("mine", StringComparison.OrdinalIgnoreCase) ||
			 path.Contains("trap", StringComparison.OrdinalIgnoreCase) ||
			 path.Contains("tnt", StringComparison.OrdinalIgnoreCase) ||
			 path.Contains("propane", StringComparison.OrdinalIgnoreCase));
	}

	private static bool IsReplicaTrapImage(string image) =>
		!string.IsNullOrEmpty(image) &&
		(image.Contains("mine", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("trap", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("tnt", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("propane", StringComparison.OrdinalIgnoreCase));

	private static bool IsReplicaTreasureImage(string image) =>
		!string.IsNullOrEmpty(image) &&
		(image.Contains("wand", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("goldnugget", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("bloodmoney", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("potion", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("tablet", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("chest", StringComparison.OrdinalIgnoreCase) ||
		 image.Contains("orb", StringComparison.OrdinalIgnoreCase));

	private static void SpawnSparkle(Vector2 worldPos, int dustType, Color color, float scale)
	{
		Dust dust = Dust.NewDustPerfect(worldPos, dustType, new Vector2(0f, -0.45f), Alpha: 90, newColor: color, Scale: scale);
		dust.noGravity = true;
		dust.velocity *= 0.35f;
	}
}
