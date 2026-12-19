using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>Noita creatures (data/entities/animals/*): spawned as hosted creatures.</summary>
public static class Creatures
{
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Known = new();

	/// <summary>
	/// A creature (carried by a NoitaCreature NPC): anything under data/entities/animals/ (bosses and shops aside), or an
	/// entity elsewhere built like one: a worm, or a character with an animal / worm AI. Projectiles with an animal AI
	/// (exploding deer, fish) stay projectiles, and the player is not a creature.
	/// </summary>
	public static bool IsCreature(string file) => Known.GetOrAdd(file, f => {
		if (global::NoitaWorld.Content.Creatures.LiteEnemyRegistry.ForFile(f) != null)
			return true;
		if (!f.StartsWith("data/entities/", StringComparison.Ordinal) || f.StartsWith("data/entities/projectiles/", StringComparison.Ordinal))
			return false;
		Core.Entities.EntityDef def = NoitaRuntime.Factory?.Xml.Load(f);
		if (def == null || def.Tags.Contains("player_unit") || def.Components.Any(c => c.Type == "ProjectileComponent"))
			return false;
		bool Has(string type) => def.Components.Any(c => c.Type == type);
		return Has("DamageModelComponent") && (Has("WormComponent") || (Has("CharacterDataComponent") &&
			(Has("AnimalAIComponent") || Has("WormAIComponent") || Has("AdvancedFishAIComponent") || Has("FishAIComponent"))));
	});

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> KnownPhysics = new();

	/// <summary>A creature carried by a PhysicsCreature NPC: a physics body steered by its PhysicsAI, with a damage model.</summary>
	public static bool IsPhysicsCreature(string file) => KnownPhysics.GetOrAdd(file, f =>
		global::NoitaWorld.Content.Creatures.PhysicsCreature.Accepts(NoitaRuntime.Factory?.Xml.Load(f)));

	/// <summary>
	/// A Noita creature, carried by a <see cref="global::NoitaWorld.Content.Creatures.NoitaCreature"/> NPC (phase 2): returns its
	/// entity. A creature the player's spells bring forth (summons, their eggs) is charmed when <paramref name="charmed"/>.
	/// </summary>
	public static NoitaEntity Spawn(TWorld w, string file, float x, float y, bool charmed = false) =>
		global::NoitaWorld.Content.Creatures.NoitaCreature.Spawn(w, file, x, y, charmed);
}
