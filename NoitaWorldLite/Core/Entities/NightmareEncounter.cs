using System;
using System.Linq;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Entities;

/// <summary>The Nightmare director's random enemy additions, applied by Lite's authoritative natural-spawn entry.</summary>
public static class NightmareEncounter
{
	public const string Script = "mods/nightmare/files/director_helpers_appends.lua";
	public const string PerkAppend = "mods/nightmare/files/perk_list_appends.lua";
	public const string InitializedTag = "lite_nightmare_initialized";
	public readonly record struct Roll(bool Perk, bool Wand);
	public readonly record struct Result(bool Started, bool Perk, NoitaEntity Wand, bool Held);

	public static bool Active(bool enabled, bool master, bool journey, float journeyStrength) =>
		enabled && (journey ? journeyStrength >= 3 : master);

	/// <summary>director_helpers_appends.lua: one Random(1,15), then one Random(1,20), with no extra draw between them.</summary>
	public static Roll Draw(uint seed, float x, float y)
	{
		var random = new NoitaRandom { WorldSeed = seed };
		random.SetSeed(x, y);
		return new(random.Next(1, 15) == 1, random.Next(1, 20) == 1);
	}

	public static bool Eligible(NoitaEntity entity) => entity is { Alive: true, Dying: false, Parent: null } &&
		entity.HasTag("enemy") && entity.FilePath.StartsWith("data/entities/animals/", StringComparison.Ordinal) &&
		entity.First("GenomeDataComponent")?.S("herd_id") != "player" &&
		!entity.Components.Any(c => c.Enabled && c.TypeName is "WormAIComponent" or "BossDragonComponent" or "GhostComponent" or "LimbBossComponent");

	/// <summary>
	/// The caller admits only a newly and naturally spawned creature. Tags also reject a repeated delivery on that
	/// same instance. Script summons, polymorphs, inventory restores and clients never call this entry.
	/// </summary>
	public static Result Apply(EntityWorld world, NoitaVfs vfs, NoitaEntity enemy, Roll roll, float? wandNativeY = null)
	{
		if (!Authority.Write() || world?.Scripts == null || !Eligible(enemy) || !enemy.Tags.Add(InitializedTag)) return default;
		if (!roll.Perk && !roll.Wand) return new(true, false, null, false);
		if (!vfs.Exists(Script) || !vfs.Exists(PerkAppend))
			throw new InvalidOperationException("The installed Noita Nightmare director and perk scripts are required for Nightmare encounters.");
		var context = new NoitaComponent("LuaComponent") { Entity = enemy };
		// Use the installed table and callbacks. The official Nightmare perk append removes Invisibility from its pool.
		if (!world.Scripts.Run(context, Script)) return new(true, false, null, false);
		LuaHost host = world.Scripts.HostFor(context, Script);
		if (!host.Script.Globals.Get("lite_nightmare_perks_prepared").CastToBool()) {
			host.DoFile(PerkAppend);
			host.Script.Globals["lite_nightmare_perks_prepared"] = true;
		}
		bool perk = roll.Perk && world.Scripts.Call(context, Script, "enemy_perks", enemy.Id);
		if (!roll.Wand || !enemy.Alive) return new(true, perk, null, false);
		var existing = world.Entities.Select(e => e.Id).ToHashSet();
		float realY = enemy.Y;
		NoitaEntity wand;
		bool created;
		try {
			if (wandNativeY.HasValue) enemy.Y = wandNativeY.Value;
			created = world.Scripts.Call(context, Script, "enemy_give_wand", enemy.Id);
		}
		finally {
			if (wandNativeY.HasValue) enemy.Y = realY;
			wand = world.Entities.FirstOrDefault(e => e.Alive && e.Parent == null && !existing.Contains(e.Id) &&
				e.First("AbilityComponent", true)?.B("use_gun_script") == true);
			if (wandNativeY.HasValue && wand != null) wand.Y = realY;
		}
		if (!created) return new(true, perk, null, false);
		// The original places the wand at the enemy's feet for its picker. Lite projects loose wands to Terraria
		// items on the following tick, so perform the same pickup now while retaining the original entity and deck.
		bool held = wand != null && enemy.First("ControlsComponent") != null && world.PickUpInventoryItem(enemy, wand);
		return new(true, perk, wand, held);
	}
}
