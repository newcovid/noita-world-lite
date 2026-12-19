using System;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Perks;

internal static class PerkKillAttribution
{
	[ThreadStatic] private static NPC _target;
	[ThreadStatic] private static Player _killer;
	[ThreadStatic] private static bool _trick, _summon;
	[ThreadStatic] private static bool _suppress;
	internal static bool Eligible(NPC npc) => Authority.Write() && npc is { friendly: false, townNPC: false, SpawnedFromStatue: false, lifeMax: > 5 }
		&& !npc.CountsAsACritter && !Terraria.ID.NPCID.Sets.CountsAsCritter[npc.type];

	internal static Player Owner(NPC npc)
	{
		if (_suppress || !Eligible(npc)) return null;
		if (ReferenceEquals(npc, _target)) return _killer is { active: true, dead: false } ? _killer : null;
		int id = npc.lastInteraction;
		return id >= 0 && id < Main.maxPlayers && npc.playerInteraction[id] && Main.player[id] is { active: true, dead: false } player
			? player : null;
	}

	internal static Suppression Suppress()
	{
		var previous = new Suppression(_suppress);
		_suppress = true;
		return previous;
	}

	internal readonly struct Suppression(bool previous) : IDisposable
	{
		public void Dispose() => _suppress = previous;
	}

	internal static bool IsTrickDamage(string type, NoitaEntity source, Damage.Blow? blow) =>
		(type == "physics_hit" && blow?.DirectTelekineticThrow != true) || source?.HasTag("lite_perk_trick_kill") == true;

	internal static bool IsTrick(NPC npc) => ReferenceEquals(npc, _target) && _trick && _killer != null;
	internal static bool IsSummon(NPC npc) => ReferenceEquals(npc, _target) && _summon;

	// Observe the actual damage source during a nested StrikeNPC/death callback. An unowned environmental death
	// must not inherit the old lastInteraction of someone who hit the NPC earlier.
	internal static Scope Enter(NPC npc, Player killer, bool trick, bool summon = false)
	{
		var old = new Scope(_target, _killer, _trick, _summon);
		_target = npc;
		_killer = killer;
		_trick = trick;
		_summon = summon;
		return old;
	}

	internal readonly struct Scope(NPC target, Player killer, bool trick, bool summon) : IDisposable
	{
		public void Dispose() => (_target, _killer, _trick, _summon) = (target, killer, trick, summon);
	}
}
