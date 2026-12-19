using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Wand;

/// <summary>A wand produced by Noita's own generator (gun_procedural.lua).</summary>
public sealed class GeneratedWand
{
	public WandStats Stats { get; init; }
	public List<string> Spells { get; init; } = new();
	/// <summary>Live spell charges in slot order; an empty list uses each action's initial limit.</summary>
	public List<int> SpellUses { get; init; } = new();
	public string Sprite { get; init; } = "";
	public string Name { get; init; } = "";
	public int Level { get; init; }
	/// <summary>Grip and tip offsets in sprite pixels (from the sprite's top-left).</summary>
	public float GripX { get; init; }
	public float GripY { get; init; }
	public float TipX { get; init; }
	public float TipY { get; init; }
	/// <summary>The mana it has, for a wand read as it lies in a world; null = full.</summary>
	public float? Mana { get; init; }

	public WandState ToState(ActionCatalog catalog) => new() {
		Stats = Stats.Clone(),
		Slots = Enumerable.Range(0, Stats.Capacity).Select(i => i < Spells.Count
			? new WandSlot(Spells[i], i < SpellUses.Count ? SpellUses[i] : catalog[Spells[i]]?.MaxUses ?? -1) : null).ToArray(),
		Mana = Mana ?? Stats.ManaMax,
	};
}

/// <summary>
/// Generates wands by loading Noita's wand entities (data/entities/items/wand_level_0N.xml, starting_wand_rng.xml...)
/// in a private headless world: their LuaComponent runs generate_gun on add, which writes the AbilityComponent and adds
/// spell card children. Seeded by the position like Noita (SetRandomSeed(x, y) inside the scripts).
/// </summary>
public sealed class WandGenerator
{
	private readonly HeadlessWorld _world;

	public WandGenerator(NoitaVfs vfs, EntityFactory factory, ActionCatalog catalog, Materials materials)
	{
		_world = new HeadlessWorld { Factory = factory, Actions = catalog, Materials = materials };
		_world.Scripts = new EntityScripts(vfs, () => _world);
	}

	public Dictionary<string, int> Errors => _world.Scripts.Errors;

	/// <summary>Noita wand file for a level 1-6 (10 = end-game), "better" variants have more spells / always-casts.</summary>
	public static string FileFor(int level, bool better = false) =>
		level >= 10 ? "data/entities/items/wand_level_10.xml"
		: $"data/entities/items/wand_level_{Math.Clamp(level, 1, 6):00}{(better ? "_better" : "")}.xml";

	/// <param name="newGamePlus">Combat generation round; scoped to this new wand without changing existing items or later calls.</param>
	public GeneratedWand Generate(string file, float x, float y, int newGamePlus = 0)
	{
		Core.Multiplayer.Authority.RequireOwner();
		int previous = _world.NewGamePlusCount;
		_world.NewGamePlusCount = Math.Max(0, newGamePlus);
		NoitaEntity e = null;
		try {
			e = _world.Load(file, x, y);
			return e == null ? null : Read(e);
		}
		finally {
			try { if (e != null) _world.Kill(e); }
			finally { _world.Live.Clear(); _world.NewGamePlusCount = previous; }
		}
	}

	/// <summary>
	/// The wand an entity is: its AbilityComponent and its spell card children, as generated or as it lies in a world (a
	/// wand left as an entity, picked up from the ground). Null when it has no gun ability. <paramref name="live"/> keeps
	/// the mana it has now instead of a full charge.
	/// </summary>
	public static GeneratedWand Read(NoitaEntity e, bool live = false)
	{
		NoitaComponent ab = e.First("AbilityComponent", includeDisabled: live);
		if (ab == null)
			return null;
		var stats = new WandStats {
			ActionsPerRound = Math.Max(1, (int)ab.OF("gun_config", "actions_per_round", 1)),
			Shuffle = ab.OB("gun_config", "shuffle_deck_when_empty"),
			ReloadTime = (int)ab.OF("gun_config", "reload_time", 20),
			Capacity = Math.Max(1, (int)ab.OF("gun_config", "deck_capacity", 5)),
			FireRateWait = (int)ab.OF("gunaction_config", "fire_rate_wait", 10),
			SpreadDegrees = ab.OF("gunaction_config", "spread_degrees"),
			SpeedMultiplier = ab.OF("gunaction_config", "speed_multiplier", 1) is var sm && sm > 0 ? sm : 1,
			ManaMax = ab.F("mana_max", 300),
			ManaChargeSpeed = ab.F("mana_charge_speed", 100),
		};
		var spells = new List<string>();
		var uses = new List<int>();
		foreach (NoitaEntity card in e.Children) {
			string id = card.First("ItemActionComponent", includeDisabled: live)?.S("action_id") ?? "";
			if (id.Length == 0)
				continue;
			if (card.First("ItemComponent", includeDisabled: live)?.B("permanently_attached") == true) {
				stats.AlwaysCasts.Add(id);
				// AddGunActionPermanent grows the deck by one for the always-cast; it does not take a slot
				stats.Capacity = Math.Max(1, stats.Capacity - 1);
			}
			else {
				spells.Add(id);
				if (live) uses.Add(card.First("ItemComponent", includeDisabled: true)?.I("uses_remaining", -1) ?? -1);
			}
		}
		string sprite = ab.S("sprite_file");
		NoitaComponent sc = e.First("SpriteComponent", includeDisabled: live);
		NoitaComponent item = e.First("ItemComponent", includeDisabled: live);
		string name = ab.S("ui_name");
		if (item?.B("always_use_item_name_in_ui") == true) {
			name = item.S("item_name");
			if (item.S("ui_sprite") is { Length: > 0 } uiSprite)
				sprite = uiSprite;
		}
		Vec2 tip = e.ComponentsOf("HotspotComponent", includeDisabled: live, tag: "shoot_pos").FirstOrDefault()?.V("offset") ?? default;
		float gx = sc?.F("offset_x") ?? 0, gy = sc?.F("offset_y") ?? 0;
		return new GeneratedWand {
			Stats = stats,
			Spells = spells,
			SpellUses = uses,
			Sprite = sprite,
			Name = name,
			Level = ab.I("gun_level"),
			GripX = gx,
			GripY = gy,
			TipX = gx + tip.X,
			TipY = gy + tip.Y,
			Mana = live ? Math.Clamp(ab.F("mana", stats.ManaMax), 0, stats.ManaMax) : null,
		};
	}
}
