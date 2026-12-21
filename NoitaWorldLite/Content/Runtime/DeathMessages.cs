using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.DataStructures;
using Terraria.Localization;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// The Terraria death message of a Noita blow: a line from the cause's pool
/// (<c>{ModIdentity.LocalizationPrefix}DeathMessages.Group.Side.n</c>, {0} the player, {1} the creature, {2} the
/// material), chosen by the blow's Noita damage type, its death cause (EntityInflictDamage's description, an area's
/// death_cause) and whose blow it was: the player's own, a creature's, the world's. Every pool also holds
/// Terraria's "slain by" with each of its generic lines, naming who or what killed (the player and the spell, the
/// creature, the material, the cause); causes Terraria has lines for (lava, poison, burning, electricity) mix those
/// in, and drowning, a fall and hunger take Terraria's own lines alone, as there is no one to name.
/// </summary>
public static class DeathMessages
{
	private const string Root = ModIdentity.LocalizationPrefix + "DeathMessages.";
	private static readonly Dictionary<string, int> Counts = new();

	private static readonly string[] Burned = { "Burned_1", "Burned_2", "Burned_3", "Burned_4" };
	private static readonly string[] Electrocuted = { "Electrocuted_1", "Electrocuted_2", "Electrocuted_3", "Electrocuted_4" };
	private static readonly string[] Poisoned = { "Poisoned" };
	private static readonly string[] Starved = { "Starved_1", "Starved_2", "Starved_3" };
	private static readonly string[] Drowned = { "Drowned_1", "Drowned_2", "Drowned_3", "Drowned_4", "Drowned_5", "Drowned_6", "Drowned_7" };
	private static readonly string[] Fell = { "Fell_1", "Fell_2", "Fell_3", "Fell_4", "Fell_5", "Fell_6", "Fell_7", "Fell_8", "Fell_9" };
	private static readonly string[] Lava = { "Lava_1", "Lava_2", "Lava_3", "Lava_4", "Lava_5" };
	private static readonly string[] ToxicGas = { "Poisoned", "Suffocated_1" };

	/// <summary>Noita's damage types (damage_multipliers' names) to the pools' groups.</summary>
	private static string GroupOf(string type) => type switch {
		"projectile" => "Projectile",
		"explosion" => "Explosion",
		"fire" => "Fire",
		"electricity" => "Electricity",
		"ice" => "Ice",
		"slice" => "Slice",
		"melee" => "Melee",
		"drill" => "Drill",
		"physics_hit" or "physicshit" => "PhysicsHit",
		"poison" => "Poison",
		"radioactive" => "Toxic",
		"curse" => "Curse",
		"holy" => "Holy",
		"healing" => "Healing",
		"overeating" => "Overeating",
		"midas" => "Midas",
		"water" => "Wetness",
		"kick" => "Kick",
		"plasmabeam" => "PlasmaBeam",
		_ => "Generic",
	};

	/// <summary>Death causes (the $damage_ keys Noita's scripts and areas name) that have a pool of their own.</summary>
	private static string CauseOf(string cause) => cause switch {
		"$damage_holy_mountains_curse" => "Special.HolyMountain",
		"$damage_rock_curse" => "Special.RockCurse",
		"$damage_orb_blood" => "Special.BloodLink",
		"$damage_sun" => "Special.Sun",
		"$damage_darksun" => "Special.DarkSun",
		"$damage_supernova" => "Special.Supernova",
		"$damage_hunger" => "Special.Hunger",
		"$animal_islandspirit" => "Special.IslandSpirit",
		"$action_blood_to_power" => "Special.BloodToPower",
		"$damage_plasmabeam" => "PlasmaBeam",
		"$damage_hitfx_curse" or "$damage_curse" => "Curse",
		"$damage_kick" => "Kick",
		"$damage_midas" => "Midas",
		"$damage_water" => "Wetness",
		"$damage_overeating" => "Overeating",
		"$damage_fall" => "Fall",
		"$damage_drowning" => "Drowning",
		"$damage_holy" => "Holy",
		_ => null,
	};

	/// <summary>Material names to the material pools (Material.generic names the material itself).</summary>
	private static string MaterialPool(string material)
	{
		if (string.IsNullOrEmpty(material))
			return "generic";
		if (material == "acid")
			return "acid";
		if (material is "lava")
			return "lava";
		if (material.StartsWith("blood_cold", StringComparison.Ordinal))
			return "freezing";
		if (material == "poison")
			return "poison";
		if (material.StartsWith("radioactive_gas", StringComparison.Ordinal))
			return "toxic_gas";
		if (material == "rock_static_radioactive" || material.StartsWith("ice_radioactive", StringComparison.Ordinal))
			return "toxic_rock";
		if (material == "rock_static_poison")
			return "poison_rock";
		if (material.StartsWith("ice_acid", StringComparison.Ordinal))
			return "frozen_acid";
		if (material == "rock_static_cursed")
			return "cursed_rock";
		if (material.StartsWith("gold_radioactive", StringComparison.Ordinal))
			return "toxic_gold";
		if (material == "rock_static_cursed_green")
			return "greed_rock";
		if (material == "cursed_liquid")
			return "greed_liquid";
		if (material == "poo_gas")
			return "nauseating_gas";
		return "generic";
	}

	/// <summary>The death reason of a blow to <paramref name="victim"/>.</summary>
	/// <param name="type">Noita damage type (DAMAGE_X or x), or "material".</param>
	/// <param name="owner">The player whose blow it is, if any.</param>
	/// <param name="source">The entity that dealt it (its root's host names the creature, its shot the spell).</param>
	/// <param name="cause">The blow's death cause ($damage_… key), if it names one.</param>
	/// <param name="material">For material damage, the material that dealt the most.</param>
	public static PlayerDeathReason For(Player victim, string type, Player owner = null, NoitaEntity source = null, string cause = null, string material = null)
	{
		string t = (type ?? "projectile").Replace("DAMAGE_", "", StringComparison.Ordinal).ToLowerInvariant();
		NPC killer = KillerOf(source);
		string side = owner == victim ? "Own" : killer != null ? "Creature" : "Env";
		object who = killer != null ? global::NoitaWorld.Content.Creatures.LiteEnemyRegistry.NetworkName(killer) : NetworkText.Empty;
		var pool = new List<NetworkText>();
		// Terraria's "slain by" with every one of its generic lines, naming who or what did it
		void Slain() => AddSlain(pool, victim, owner, killer, source, cause, t, material);

		if (victim.GetModPlayer<NoitaEffectsPlayer>() is { } fx && (fx.Has("POLYMORPH") || fx.Has("POLYMORPH_RANDOM") || fx.Has("POLYMORPH_UNSTABLE"))) {
			Add(pool, "Special.Polymorphed", victim, who);
			Slain();
			return Pick(pool, victim);
		}
		if (killer?.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature { IsKolmi: true }) {
			Add(pool, "Special.Kolmi", victim, who);
			Slain();
			return Pick(pool, victim);
		}
		if (killer != null && IsSteve(killer)) {
			Add(pool, "Special.Steve", victim, who);
			Slain();
			return Pick(pool, victim);
		}

		string group = CauseOf(cause);
		if (group == null && t == "material") {
			string m = MaterialPool(material);
			switch (m) {
				case "lava":
					AddVanilla(pool, Lava, victim);
					break;
				case "poison" or "poison_rock" or "toxic_rock":
					AddVanilla(pool, Poisoned, victim);
					break;
				case "toxic_gas":
					AddVanilla(pool, ToxicGas, victim);
					break;
				default:
					Add(pool, "Material." + m, victim, who, MaterialName(material));
					break;
			}
			Slain();
			return Pick(pool, victim);
		}
		group ??= GroupOf(t);
		switch (group) {
			// Terraria's own lines, which name no one: there is no one to name
			case "Fall":
				return Vanilla(Fell, victim);
			case "Drowning":
				return Vanilla(Drowned, victim);
			case "Special.Hunger":
				return Vanilla(Starved, victim);
		}
		if (group.StartsWith("Special.", StringComparison.Ordinal)) {
			Add(pool, group, victim, who);
		}
		else if (group is not ("Melee" or "Generic") || killer == null) {
			Add(pool, group + "." + side, victim, who);
			// a type without lines for this side: ice from the world freezes, the player's own the side's generic death
			if (pool.Count == 0 && group == "Ice" && side == "Env")
				Add(pool, "Status.Freezing", victim, who);
			if (pool.Count == 0 && side == "Own")
				Add(pool, "Generic.Own", victim, who);
			// Terraria's own lines for fire, electricity and poison, mixed into ours
			if (group == "Fire")
				AddVanilla(pool, Burned, victim);
			else if (group == "Electricity")
				AddVanilla(pool, Electrocuted, victim);
			else if (group is "Poison" or "Toxic")
				AddVanilla(pool, Poisoned, victim);
		}
		Slain();
		return Pick(pool, victim);
	}

	/// <summary>One line of the pool, else Terraria's plain death.</summary>
	private static PlayerDeathReason Pick(List<NetworkText> pool, Player victim) =>
		PlayerDeathReason.ByCustomReason(pool.Count > 0 ? pool[Main.rand.Next(pool.Count)]
			: NetworkText.FromKey(Language.RandomFromCategory("DeathTextGeneric").Key, victim.name, Main.worldName));

	private static string[] _generic;

	/// <summary>Terraria's generic deaths (DeathTextGeneric), the lines its "slain by" takes.</summary>
	public static string[] Generic() =>
		_generic ??= Language.FindAll((key, _) => key.StartsWith("DeathTextGeneric.", StringComparison.Ordinal)).Select(x => x.Key).ToArray();

	/// <summary>
	/// Terraria's "slain by" (DeathSource) with each of its generic lines, as it words its own deaths with a source: a
	/// player's blow names the player and the spell (else the blow's cause), a creature's names the creature (and its
	/// spell when it cast one), otherwise the material or the cause names what killed; Noita's names of causes are the
	/// ones its death screen shows. Nothing to name adds nothing.
	/// </summary>
	private static void AddSlain(List<NetworkText> pool, Player victim, Player owner, NPC killer, NoitaEntity source, string cause, string type, string material)
	{
		NetworkText spell = SpellName(source);
		NetworkText how = CauseName(cause) ?? (type == "material" ? null : CauseName("$damage_" + type.Replace("_", "")));
		string key;
		NetworkText by, with = NetworkText.Empty;
		if (owner != null) {
			(key, by, with) = ("DeathSource.Player", NetworkText.FromLiteral(owner.name), spell ?? how);
			if (with == null)
				(key, with) = ("DeathSource.Projectile", NetworkText.Empty);
		}
		else if (killer != null) {
			(key, by) = ("DeathSource.NPC", global::NoitaWorld.Content.Creatures.LiteEnemyRegistry.NetworkName(killer));
			if (spell != null)
				(key, with) = ("DeathSource.Player", spell);
		}
		else {
			key = "DeathSource.Projectile";
			by = type == "material" && !string.IsNullOrEmpty(material) ? MaterialName(material) : how;
		}
		if (by == null)
			return;
		foreach (string g in Generic()) {
			NetworkText line = NetworkText.FromKey(g, victim.name, Main.worldName);
			pool.Add(key == "DeathSource.Player" ? NetworkText.FromKey(key, line, by, with) : NetworkText.FromKey(key, line, by));
		}
	}

	/// <summary>A death cause's or damage type's name as Noita gives it, in each side's language; null if Noita names none.</summary>
	private static NetworkText CauseName(string cause) =>
		!string.IsNullOrEmpty(cause) && Language.Exists(NoitaRuntime.CauseKey(cause)) ? NetworkText.FromKey(NoitaRuntime.CauseKey(cause)) : null;

	/// <summary>The spell that cast the blow (its shot's card), in each side's language; null for blows of no spell.</summary>
	private static NetworkText SpellName(NoitaEntity source)
	{
		for (NoitaEntity e = source; e != null; e = e.Parent) {
			ProjectileBehaviour pb = e.First<ProjectileBehaviour>();
			if (pb?.Shot?.ActionId is { Length: > 0 } id)
				return Language.Exists(NoitaRuntime.SpellKey(id)) ? NetworkText.FromKey(NoitaRuntime.SpellKey(id)) : null;
		}
		return null;
	}

	private static PlayerDeathReason Vanilla(string[] keys, Player victim) =>
		PlayerDeathReason.ByCustomReason(NetworkText.FromKey("DeathText." + keys[Main.rand.Next(keys.Length)], victim.name));

	private static void AddVanilla(List<NetworkText> pool, string[] keys, Player victim)
	{
		foreach (string k in keys)
			pool.Add(NetworkText.FromKey("DeathText." + k, victim.name));
	}

	private static void Add(List<NetworkText> pool, string key, Player victim, object who, object material = null)
	{
		int n = Count(key);
		for (int i = 1; i <= n; i++)
			pool.Add(NetworkText.FromKey(Root + key + "." + i, victim.name, who, material ?? NetworkText.Empty));
	}

	/// <summary>How many lines a pool has (keys 1..n in the localization).</summary>
	public static int Count(string key)
	{
		lock (Counts) {
			if (Counts.TryGetValue(key, out int n))
				return n;
			while (Language.Exists(Root + key + "." + (n + 1)))
				n++;
			return Counts[key] = n;
		}
	}

	/// <summary>A material's name as Noita's translation gives it, in each side's language.</summary>
	private static NetworkText MaterialName(string material) =>
		string.IsNullOrEmpty(material) ? NetworkText.Empty
		: Language.Exists(NoitaRuntime.MaterialKey(material)) ? NetworkText.FromKey(NoitaRuntime.MaterialKey(material))
		: NetworkText.FromLiteral(NoitaRuntime.MaterialName(material));

	/// <summary>The creature behind a blow: the NPC its root entity is, or the one that shot it.</summary>
	private static NPC KillerOf(NoitaEntity source)
	{
		for (NoitaEntity e = source; e != null; e = e.Parent) {
			if (e is NpcProxy np)
				return np.Npc;
			if (e.First<ProjectileBehaviour>() is { Shooter: NpcProxy shooter })
				return shooter.Npc;
		}
		return null;
	}

	/// <summary>The Holy Mountain's guardian (Noita's necromancer_shop).</summary>
	private static bool IsSteve(NPC npc) => npc.ModNPC switch {
		global::NoitaWorld.Content.Creatures.NoitaCreature c => c.File.Contains("necromancer_shop", StringComparison.Ordinal),
		global::NoitaWorld.Content.Creatures.PhysicsCreature c => c.File.Contains("necromancer_shop", StringComparison.Ordinal),
		_ => false,
	};
}
