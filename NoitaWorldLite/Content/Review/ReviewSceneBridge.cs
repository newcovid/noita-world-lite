// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Wand;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Review;

internal static class ReviewSceneBridge
{
	private const string Prefix = "Lite/";
	private const string Source = "ReviewScene";
	private static readonly (string Key, string File, string Name)[] Props = [
		("propane-tank", NaturalPropState.TankPath, "Propane tank"),
		("wooden-crate", NaturalPropState.CratePath, "Wooden crate"),
		("explosive-crate", BodyDamage.ExplosiveCrateFile, "Explosive crate"),
		("steel-barrel", "data/entities/props/physics_barrel.xml", "Steel barrel"),
		("lantern", "data/entities/props/physics_lantern.xml", "Lantern")
	];

	internal static object Call(object[] args)
	{
		if (args.Length < 2 || args[1] is not string command) return null;
		if (command is "version" or "creative-version") return 1;
		if (command == "catalog" && args is [_, _, string category]) return Catalog(category);
		if (Main.gameMenu || Main.netMode == NetmodeID.MultiplayerClient || !Program.IsMainThread || !Authority.Write())
			return null;
		switch (command) {
			case "affect-npc" when args is [_, _, NPC { } npc, bool kill, int owner] && (uint)owner < Main.maxPlayers:
				return AffectNpc(npc, kill, Main.player[owner]);
			case "clear-props" when args is [_, _, Rectangle area]:
				return ClearProps(area);
			case "matter-stroke" when args is [_, _, string tool, int x, int y, int w, int h]:
				return MatterStroke(tool, x, y, w, h);
			case "refill-wand" when args is [_, _, Player { HeldItem.ModItem: NoitaWand wand }]:
				wand.State.Mana = wand.State.Stats.ManaMax;
				return true;
			case "cast-marker":
				return WandCaster.LastResult;
			case "cast" when WandCaster.LastResult is { } cast:
				return string.Join(", ", cast.ActionsPlayed) + $" | Mana {cast.ManaAfter:0.##} | {cast.WaitFrames:0.##} frames";
			case "spawn" when args is [_, _, string key, Vector2 destination]:
				return Spawn(key, destination);
			case "item" when args is [_, _, string kind, string key, string spec, int value, Vector2 position]:
				return ItemFor(kind, key, spec, value, position);
			case "drop" when args is [_, _, Item { } item, Vector2 position, int owner] && (uint)owner <= Main.maxPlayers:
				return Drop(item, position, owner);
			case "note" when args is [_, _, Item { IsAir: false } item]:
				return Ledger.Note(Source, item);
			case "terrain" when args is [_, _, int x, int y]:
				return WorldGen.InWorld(x, y, 8) && !TerrainProtection.IsProtectedTile(x, y);
			case "terrain-changed" when args is [_, _, int x, int y]:
				if (WorldGen.InWorld(x, y, 8)) MatterSystem.TileChanged(x, y);
				return true;
			case "liquid" when args is [_, _, int x, int y, int type, int amount]:
				if (!WorldGen.InWorld(x, y, 8) || type is < -1 or > LiquidID.Shimmer || amount is < 0 or > 255) return false;
				new TerrariaLiquids().SetLiquid(x, y, (byte)(type + 1), (byte)amount);
				return true;
			case "material" when args is [_, _, string key, int x, int y, int w, int h]:
				return Material(key, x, y, w, h);
			case "progress" when args is [_, _, string key, bool value] && Unwrap(key) is { } id:
				return ModContent.GetInstance<LiteBossChecklist>().SetForReview(id, value);
			default: return null;
		}
	}

	private static string Unwrap(string key) => key?.StartsWith(Prefix, StringComparison.Ordinal) == true ? key[Prefix.Length..] : null;
	private static string[][] Catalog(string kind)
	{
		switch (kind) {
			case "Npc":
			case "Boss":
				return LiteEnemyRegistry.All.Where(e => e.Entry.Boss == (kind == "Boss"))
					.Select(e => new[] { Prefix + e.Entry.Id, Lang.GetNPCNameValue(e.NpcType) }).ToArray();
			case "Spell":
				return NoitaRuntime.Catalog.All.Select(a => new[] { Prefix + a.Id, LanguageOrId(NoitaRuntime.SpellKey(a.Id), a.Id) }).ToArray();
			case "Wand":
				return new[] { new[] { Prefix + "custom", "Custom wand" } }.Concat(new[] { 1, 2, 3, 4, 5, 6, 10 }
					.Select(level => new[] { Prefix + $"random-{level}", $"Random wand (Lv. {level})" })).ToArray();
			case "Perk":
				return ModContent.GetContent<ModItem>().OfType<LitePerkItem>()
					.Select(item => new[] { Prefix + item.Definition.Id, item.DisplayName.Value }).ToArray();
			case "Prop":
				return Props.Select(prop => new[] { Prefix + prop.Key, prop.Name }).ToArray();
			case "Material":
				var table = MatterSystem.Rules?.Table;
				return table == null ? [] : Enumerable.Range(1, table.Count - 1).Select(table.Name)
					.Select(name => new[] { Prefix + name, LanguageOrId(NoitaRuntime.MaterialKey(name), name) }).ToArray();
			case "Progress":
				return LiteEnemyRegistry.All.Where(e => e.Entry.Boss).Select(e =>
					new[] { Prefix + e.Entry.Id, Lang.GetNPCNameValue(e.NpcType) }).ToArray();
			default: return [];
		}
	}

	private static string LanguageOrId(string key, string id) =>
		Terraria.Localization.Language.Exists(key) ? Terraria.Localization.Language.GetTextValue(key) : id;

	private static Action[] Spawn(string key, Vector2 at)
	{
		if (Unwrap(key) is not { } id || TWorld.Instance is not { } world) return null;
		int tx = (int)at.X / 16, ty = (int)at.Y / 16;
		if (!WorldGen.InWorld(tx, ty, 10)) return null;
		float x = at.X / NoitaScale.Px, y = at.Y / NoitaScale.Px;
		var enemy = LiteEnemyRegistry.All.FirstOrDefault(e => e.Entry.Id == id);
		var root = enemy != null ? world.Spawn(enemy.Entry.File, x, y) :
			Props.FirstOrDefault(prop => prop.Key == id).File is { } file
				? NoitaSpawnReplay.LoadWorldThing(file, x, y, markWorldBorn: false) : null;
		if (root == null) return null;
		return [() => { if (ReferenceEquals(TWorld.Instance, world)) world.RemoveReviewEncounter(root); }];
	}

	private static Item ItemFor(string kind, string key, string spec, int value, Vector2 position)
	{
		var id = Unwrap(key);
		if (id == null) return null;
		switch (kind) {
			case "Spell":
				if (NoitaRuntime.Catalog[id] is not { } action) return null;
				int uses = action.MaxUses < 0 ? int.MinValue : Number(Options(spec), "uses", int.MinValue, -1, action.MaxUses);
				Item card = Progression.SpellItemFor(id, uses);
				if (card is { IsAir: false }) card.stack = Math.Clamp(value, 1, card.maxStack);
				return card;
			case "Wand":
				return Wand(id, spec, position);
			case "Perk":
				Item perk = LitePerks.Create(id);
				if (perk is { IsAir: false }) perk.stack = Math.Clamp(value, 1, perk.maxStack);
				return perk;
			default:
				return null;
		}
	}

	private static Dictionary<string, string> Options(string spec)
	{
		var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (string option in (spec ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
			int equal = option.IndexOf('=');
			if (equal > 0) settings[option[..equal].Trim()] = option[(equal + 1)..].Trim();
		}
		return settings;
	}

	private static int Number(Dictionary<string, string> options, string key, int fallback, int lower, int upper)
		=> options.TryGetValue(key, out string value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
			? Math.Clamp(parsed, lower, upper) : fallback;

	private static Item Wand(string id, string spec, Vector2 position)
	{
		var settings = Options(spec);
		if (id.StartsWith("random-", StringComparison.Ordinal) &&
			int.TryParse(id.AsSpan(7), out int level) && level is 1 or 2 or 3 or 4 or 5 or 6 or 10) {
			int seed = Number(settings, "seed", int.MinValue, -1000000, 1000000);
			Vector2 at = seed == int.MinValue ? position : new Vector2(seed * NoitaScale.Px, (seed / 3 + 17) * NoitaScale.Px);
			return Progression.RandomWand(at, level, exactSeed: seed != int.MinValue);
		}
		if (id != "custom") return null;
		int capacity = Number(settings, "capacity", 6, 1, 26);
		var deck = settings.GetValueOrDefault("deck", "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		var always = settings.GetValueOrDefault("always", "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		if (deck.Length > capacity || always.Length > 6 || deck.Concat(always).Any(spell => NoitaRuntime.Catalog[spell] == null))
			return null;
		var stats = new WandStats {
			Capacity = capacity,
			ManaMax = Number(settings, "mana", 180, 1, 30000),
			ManaChargeSpeed = Number(settings, "charge", 50, 0, 30000),
			FireRateWait = Number(settings, "delay", 12, -120, 3600),
			ReloadTime = Number(settings, "reload", 30, -120, 3600),
			ActionsPerRound = Number(settings, "casts", 1, 1, capacity),
			SpreadDegrees = Number(settings, "spread", 0, -180, 180),
			Shuffle = Number(settings, "shuffle", 0, 0, 1) == 1
		};
		stats.AlwaysCasts.AddRange(always);
		GeneratedWand wand = new() { Stats = stats, Spells = deck.ToList(), Level = 1 };
		return NoitaWand.Create(wand, Progression.Tier(), allowed: null);
	}

	private static int Drop(Item item, Vector2 position, int owner)
	{
		if (item == null || item.IsAir || (uint)owner > Main.maxPlayers || Array.FindIndex(Main.item, 0, Main.maxItems, existing => !existing.active) < 0)
			return -1;
		Ledger.Spawn(Source, new EntitySource_Misc(Source), position, item, owner, still: true);
		return item.whoAmI;
	}

	private static bool AffectNpc(NPC npc, bool kill, Player player)
	{
		if (!npc.active || TWorld.Instance is not { } world) return false;
		var proxy = world.NpcEntity(npc);
		if (proxy == null) return false;
		if (!kill) {
			world.RemoveReviewEncounter(proxy.Root);
			return !npc.active;
		}
		Damage.HitNpc(npc, Math.Max(npc.lifeMax, 1) * 4f, player, Vector2.UnitX * player.direction,
			crit: false, healing: false, knockback: 0, damageType: "melee");
		return true;
	}

	private static int ClearProps(Rectangle area)
	{
		if (TWorld.Instance is not { } world) return 0;
		var props = world.Live.Where(entity => entity.Alive && entity.Root == entity &&
			Props.Any(prop => string.Equals(prop.File, entity.FilePath, StringComparison.OrdinalIgnoreCase)) &&
			area.Contains((int)(entity.X * NoitaScale.Px), (int)(entity.Y * NoitaScale.Px))).ToArray();
		foreach (var prop in props) world.RemoveReviewEncounter(prop);
		return props.Length;
	}

	private static object MatterStroke(string key, int x, int y, int w, int h)
	{
		if (!ValidArea(x, y, w, h) || MatterSystem.World is not { } world) return null;
		bool erase = key == "clear-material";
		ushort material = erase ? (ushort)0 : Matter.Id(Unwrap(key) ?? "");
		if (!erase && material == 0) return null;
		var edits = new List<(int X, int Y, ushort Before)>();
		foreach (var (cx, cy) in ReviewCells(x, y, w, h)) {
			ushort before = world.Get(cx, cy);
			if (erase ? before == 0 : before != 0 || world.IsExternalSolid(cx, cy)) continue;
			if (world.Set(cx, cy, material, overwriteSolids: erase)) edits.Add((cx, cy, before));
		}
		Matter.CellsTouched += edits.Count;
		(Action undo, Func<bool> canUndo) = CreateMatterUndo(new WeakReference<Core.Cells.CellWorld>(world), edits, material, WorldScale.NoitaPixelsPerTile);
		return (edits.Count, undo, canUndo);
	}

	internal static (Action Undo, Func<bool> CanUndo) CreateMatterUndo(
		WeakReference<Core.Cells.CellWorld> weakWorld,
		List<(int X, int Y, ushort Before)> edits,
		ushort material,
		int scale)
	{
		bool CanUndo() => weakWorld.TryGetTarget(out var live) && ReferenceEquals(MatterSystem.World, live) && edits.All(e =>
			live.Get(e.X, e.Y) == material && !TerrainProtection.IsProtectedTile(e.X / scale, e.Y / scale)
			&& (e.Before == 0 || !live.IsExternalSolid(e.X, e.Y)));
		void Undo()
		{
			if (!weakWorld.TryGetTarget(out var live) || !ReferenceEquals(MatterSystem.World, live))
				return;
			foreach (var e in edits) live.Set(e.X, e.Y, e.Before, overwriteSolids: true);
			Matter.CellsTouched += edits.Count;
		}
		return (Undo, CanUndo);
	}

	private static bool ValidArea(int x, int y, int w, int h)
		=> w is >= 1 and <= 96 && h is >= 1 and <= 96 && w * h <= 4096 &&
			WorldGen.InWorld(x, y, 10) && WorldGen.InWorld(x + w - 1, y + h - 1, 10);

	private static IEnumerable<(int X, int Y)> ReviewCells(int x, int y, int w, int h)
	{
		int scale = WorldScale.NoitaPixelsPerTile;
		for (int ty = y; ty < y + h; ty++)
			for (int tx = x; tx < x + w; tx++) {
				if (TerrainProtection.IsProtectedTile(tx, ty)) continue;
				for (int sy = 0; sy < scale; sy++)
					for (int sx = 0; sx < scale; sx++)
						yield return (tx * scale + sx, ty * scale + sy);
			}
	}

	private static int Material(string key, int x, int y, int w, int h)
		=> Unwrap(key) is { } kind && ValidArea(x, y, w, h)
			? Matter.Place(ReviewCells(x, y, w, h), Matter.Id(kind)) : 0;
}
