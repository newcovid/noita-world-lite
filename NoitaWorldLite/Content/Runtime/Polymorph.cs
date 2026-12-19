using NoitaWorld.Content.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Noita's polymorphs (game effect pass): POLYMORPH becomes the effect's polymorph_target (a sheep; one time in 6.7
/// a flying or a bat sheep instead, half each), POLYMORPH_RANDOM, an empty target or "[RANDOM]" a random animal of
/// Noita's polymorph table (not the creature's own), POLYMORPH_UNSTABLE one of twenty humanoids,
/// POLYMORPH_CESSATION a nibbana. An entity tagged polymorphable_NOT (or with a child that is) is not polymorphed,
/// nor one under PROTECTION_POLYMORPH unless it is cessation. A non-boss NPC becomes that Noita creature (<see
/// cref="NoitaCreature"/>) and turns back, at the same share of its life, when the effect ends; a Noita creature
/// turns back into the creature of its own file. Killing the creature kills the original: it reappears on the spot
/// and dies at once, so its loot, banner and kill count go by Terraria's rules, a Noita creature's by its own
/// death. State lives here, not in a GlobalNPC, because NPC.Transform re-runs SetDefaults and resets per-NPC
/// globals.
/// </summary>
public sealed class Polymorph : ModSystem
{
	public const string Sheep = "data/entities/animals/sheep.xml";
	public const string SheepFly = "data/entities/animals/sheep_fly.xml", SheepBat = "data/entities/animals/sheep_bat.xml";
	public const string Nibbana = "data/entities/animals/nibbana.xml";

	/// <summary>POLYMORPH_UNSTABLE's humanoids, as listed in the game.</summary>
	public static readonly string[] Unstable = new[] {
		"miner", "miner_chef", "miner_fire", "miner_weak", "scavenger_clusterbomb", "scavenger_glue", "scavenger_grenade",
		"scavenger_heal", "scavenger_invis", "scavenger_leader", "scavenger_mine", "scavenger_poison", "scavenger_shield",
		"scavenger_smg", "shotgunner", "shotgunner_weak", "sniper", "coward", "goblin_bomb", "alchemist",
	}.Select(n => $"data/entities/animals/{n}.xml").ToArray();

	/// <summary>Names the game keeps out of its common polymorph table (any file of data/entities/animals/ containing one).</summary>
	private static readonly string[] NotInTable = {
		"pebble", "_test_walk", "_physics", "eel", "boss_dragon", "miner_santa", "wand_ghost", "ghost", "darkghost", "monk",
		"ethereal_being", "nibbana",
	};

	/// <summary>The rare table (names), taken one time in 20001 when it has anything.</summary>
	private static readonly string[] RareNames = {
		"boss_dragon", "miner_santa", "wand_ghost", "chest_leggy", "ultimate_killer", "necrobot", "necrobot_super", "friend",
	};

	/// <summary>
	/// A morphed NPC: its original type (and file, when it was a Noita creature), what it became (the creature's own entity:
	/// a new NPC in the slot is not the morph), its share of life.
	/// </summary>
	private sealed record Morph(int OriginalType, string OriginalFile, NoitaEntity Shape, double LifeRatio, uint RevertAt, EntityDef EffectDefinition)
	{
		public bool Is(NPC npc) => npc.active && npc.ModNPC is NoitaCreature c && c.Proxy == Shape;
	}

	private static readonly Dictionary<int, Morph> Active = new();
	private static string[] _animals;

	/// <summary>Originals killed because their morph was (tests read it).</summary>
	public static int OriginalsKilled;

	public static bool IsMorphed(NPC npc) => Active.TryGetValue(npc.whoAmI, out Morph m) && m.Is(npc);

	internal static bool IsEffect(string effect) => effect is "POLYMORPH" or "POLYMORPH_RANDOM" or "POLYMORPH_UNSTABLE" or "POLYMORPH_CESSATION";

	public static bool Apply(NPC npc, string effect, int frames, string target = null, EntityDef effectDefinition = null)
	{
		if (RuntimeTestHooks.IsDummy(npc) || TWorld.Instance is not { } world)
			return false;
		if (!npc.active || npc.boss || npc.townNPC || NPCID.Sets.ShouldBeCountedAsBoss[npc.type] || npc.realLife >= 0 || npc.immortal || npc.dontTakeDamage)
			return false;
		uint until = frames < 0 ? uint.MaxValue : Main.GameUpdateCount + (uint)Math.Max(1, frames);
		if (Active.TryGetValue(npc.whoAmI, out Morph m) && m.Is(npc)) {
			Active[npc.whoAmI] = m with { RevertAt = Math.Max(m.RevertAt, until) };
			return true;
		}
		if (npc.ModNPC is NoitaCreature { Charmed: true } || npc.ModNPC is PhysicsCreature && npc.friendly)
			return false;
		NpcProxy recipient = world.NpcEntity(npc);
		if (!Polymorphable(recipient, effect))
			return false;
		string originalFile = npc.ModNPC switch { NoitaCreature ordinary => ordinary.File, PhysicsCreature rigid => rigid.File, _ => null };
		string file = TargetOf(world, effect, target, originalFile);
		// A rigid creature's Terraria bar is a rounded projection (even 0.4f native HP can produce an 11-point bar).
		// Retain the source fraction before transforming, rather than turning its displayed rounding into healing.
		double ratio = npc.ModNPC is PhysicsCreature { Health: { MaxHp: > 0 } health }
			? health.Hp / health.MaxHp : npc.lifeMax > 0 ? npc.life / (double)npc.lifeMax : 1;
		int original = npc.type;
		Vector2 bottom = npc.Bottom;
		Vector2 soundAt = new(recipient.X, recipient.Y);
		world.Retire(npc);
		npc.Transform(ModContent.NPCType<NoitaCreature>());
		if (npc.ModNPC is not NoitaCreature c || !c.Become(file, bottom)) {
			Restore(npc, original, originalFile, bottom);
			return false;
		}
		Active[npc.whoAmI] = new Morph(original, originalFile, c.Proxy, ratio, until, effectDefinition);
		Burst(npc);
		PlayCue(effectDefinition, soundAt, "create");
		return true;
	}

	/// <summary>Whether the entity can be polymorphed by <paramref name="effect"/>: no polymorphable_NOT on it or a child, no protection (cessation goes through).</summary>
	private static bool Polymorphable(NoitaEntity e, string effect)
	{
		static bool Tagged(NoitaEntity x) => x.HasTag("polymorphable_NOT") || x.Children.Any(Tagged);
		return !Tagged(e) && (effect == "POLYMORPH_CESSATION" || !Electric.HasEffect(e, "PROTECTION_POLYMORPH"));
	}

	/// <summary>
	/// What a polymorph turns an entity (of file <paramref name="own"/>, null for a Terraria NPC) into; a
	/// <paramref name="player"/> made a sheep is always the flying or the bat one.
	/// </summary>
	internal static string TargetOf(TWorld world, string effect, string target, string own, bool player = false)
	{
		if (effect == "POLYMORPH_RANDOM" || string.IsNullOrEmpty(target) || target == "[RANDOM]")
			return RandomAnimal(own);
		if (effect == "POLYMORPH_UNSTABLE")
			return Unstable[world.RollEngine15() % Unstable.Length];
		if (effect == "POLYMORPH_CESSATION")
			return Nibbana;
		// The native pass takes the shared sample before testing the explicit sheep asset or player flag.
		bool winged = world.RollEngine15() % 100 < 15;
		if ((winged || player) && target == Sheep)
			return world.RollEngine15() % 100 < 50 ? SheepFly : SheepBat;
		return target;
	}

	private static string[] _rare;

	/// <summary>
	/// A random animal of the polymorph table: the files in data/entities/animals/ the game keeps in it (here those a
	/// Noita creature can be hosted as), one time in 20001 the rare table's; never the entity's own file.
	/// </summary>
	private static void EnsureTables()
	{
		if (_animals == null) {
			string[] files = NoitaRuntime.Vfs?.List("data/entities/animals/")
				.Where(f => f.EndsWith(".xml") && f.Count(ch => ch == '/') == 3 && Creatures.IsCreature(f)).ToArray() ?? Array.Empty<string>();
			_animals = files.Where(f => !NotInTable.Any(f.Contains)).ToArray();
			_rare = files.Where(f => RareNames.Any(f.Contains)).ToArray();
		}
	}

	/// <summary>Saved player shapes must belong to a target table or one of the explicit vanilla targets.</summary>
	internal static bool PlayerTarget(string file)
	{
		EnsureTables();
		return file is Sheep or SheepFly or SheepBat or Nibbana || Unstable.Contains(file) ||
			_animals.Contains(file) || _rare.Contains(file);
	}

	private static string RandomAnimal(string own)
	{
		EnsureTables();
		string[] table = _rare.Length > 0 && (int)(Main.rand.NextDouble() * 20001) == 95 ? _rare : _animals;
		if (table.Length == 0)
			return Sheep;
		for (int tries = 0; tries < 100; tries++) {
			string pick = table[Main.rand.Next(table.Length)];
			if (pick != own || table.Length == 1)
				return pick;
		}
		return table[0];
	}

	/// <summary>The creature a morphed NPC became was killed: the original dies on the spot, by Terraria's rules.</summary>
	public static void MorphKilled(NPC creature)
	{
		if (!Active.TryGetValue(creature.whoAmI, out Morph m) || creature.ModNPC is not NoitaCreature { Proxy: var shape } || shape != m.Shape)
			return;
		Active.Remove(creature.whoAmI);
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return;
		NPC original;
		if (m.OriginalFile != null) {
			Vector2 at = creature.Bottom / NoitaScale.Px - new Vector2(0, 2);
			if (TWorld.Instance is not { } w || w.Spawn(m.OriginalFile, at.X, at.Y) is not NpcProxy { Npc: { } n })
				return;
			original = n;
		}
		else {
			int i = NPC.NewNPC(new EntitySource_Misc("NoitaWorld.Polymorph"), (int)creature.Center.X, (int)creature.Bottom.Y, m.OriginalType);
			if (i >= Main.maxNPCs)
				return;
			original = Main.npc[i];
		}
		original.lastInteraction = creature.lastInteraction;
		for (int p = 0; p < Main.maxPlayers; p++)
			original.playerInteraction[p] = creature.playerInteraction[p];
		original.StrikeInstantKill();
		OriginalsKilled++;
	}

	public override void PostUpdateNPCs()
	{
		if (Active.Count == 0)
			return;
		foreach (var (who, m) in Active.ToArray()) {
			NPC npc = Main.npc[who];
			if (!m.Is(npc)) {
				Active.Remove(who);
				continue;
			}
			if (Main.GameUpdateCount < m.RevertAt)
				continue;
			Active.Remove(who);
			Vector2 soundAt = new(m.Shape.X, m.Shape.Y);
			if (!Restore(npc, m.OriginalType, m.OriginalFile, npc.Bottom))
				continue;
			npc.life = Math.Max(1, (int)(npc.lifeMax * m.LifeRatio));
			if (npc.ModNPC is PhysicsCreature physics) {
				physics.Health.Set("hp", Math.Max(double.Epsilon, physics.Health.MaxHp * m.LifeRatio));
				physics.SyncHealth();
			}
			Burst(npc);
			PlayCue(m.EffectDefinition, soundAt, "destroy");
		}
	}

	/// <summary>Makes a morphed NPC what it was: its Terraria type, or the Noita creature of its file standing where it stands.</summary>
	private static bool Restore(NPC npc, int type, string file, Vector2 bottom)
	{
		TWorld.Instance?.Retire(npc);
		npc.Transform(type);
		if (file == null)
			return true;
		if (npc.ModNPC switch {
			NoitaCreature c => c.Become(file, bottom), PhysicsCreature c => c.Become(file, bottom), _ => false,
		})
			return true;
		npc.active = false; // the creature's file is gone (a reload without it): nothing to turn back into
		return false;
	}

	public override void OnWorldUnload() => Active.Clear();

	private static void PlayCue(EntityDef effectDefinition, Vector2 position, string action)
	{
		if (effectDefinition == null || Main.netMode == NetmodeID.MultiplayerClient || !NativeAudioSystem.CanPublish)
			return;
		// Only the host changes NPC shape. These cues sit outside the shared cast's audio sequence.
		using var presentation = new CastEvents.Scope(null);
		foreach (ComponentDef audio in effectDefinition.Components) {
			if (audio.Type != "AudioComponent" || audio.Attr("_enabled", "1") == "0")
				continue;
			string bank = audio.Attr("file", "");
			string root = audio.Attr("event_root", "");
			if (bank.Length == 0 || root.Length == 0)
				continue;
			string cue = root + "/" + action;
			bool visibleOnly = audio.Attr("play_only_if_visible", "0") is "1" or "true";
			if (Main.netMode == NetmodeID.Server)
				NativeSoundReplica.TryQueueEvent(bank, cue, position.X, position.Y, visibleOnly: visibleOnly);
			else if (!visibleOnly || ScenePostEffects.IsAudioSourceVisible(NoitaScale.ToWorld(position.X, position.Y)))
				NativeAudioSystem.TryPlay(bank, cue, position.X, position.Y, null);
		}
	}

	private static void Burst(NPC npc)
	{
		for (int i = 0; i < 20; i++)
			Dust.NewDust(npc.position, npc.width, npc.height, DustID.MagicMirror, 0, 0, 100, default, 1.3f);
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, npc.whoAmI);
	}
}
