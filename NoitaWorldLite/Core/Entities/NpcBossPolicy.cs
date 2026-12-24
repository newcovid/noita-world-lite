using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Pure host-independent rules for identifying Terraria/mod Boss NPCs and multi-part/worm segments,
/// resolving bounded cycle-safe <c>realLife</c> chains, computing live <c>NpcProxy</c> immunity tags,
/// and gating entity-to-material conversion, Lua <c>EntityKill</c> teardown, and teleportation.
/// </summary>
internal static class NpcBossPolicy
{
	/// <summary>Maximum <c>realLife</c> links followed when resolving a multi-segment or multi-part NPC root.</summary>
	internal const int MaxRealLifeHops = 4;

	/// <summary>Standard Terraria/tModLoader signals describing whether an NPC itself is a Boss, sub-boss, miniboss, or known Boss part.</summary>
	internal readonly record struct BossSignals(
		bool BossFlag,
		bool ShouldBeCountedAsBoss,
		bool MultiPartBossFamily,
		bool HasBossHead,
		bool HasValidBossBar,
		bool ExternalBossRegistered);

	/// <summary>Pure Boss/sub-boss/miniboss identity check combining universal Terraria/tModLoader signals.</summary>
	internal static bool IsBossIdentity(in BossSignals signals) =>
		signals.BossFlag ||
		signals.ShouldBeCountedAsBoss ||
		signals.MultiPartBossFamily ||
		signals.HasBossHead ||
		signals.HasValidBossBar ||
		signals.ExternalBossRegistered;

	internal static bool IsBossIdentity(
		bool bossFlag,
		bool shouldBeCountedAsBoss,
		bool multiPartBossFamily,
		bool hasBossHead,
		bool hasValidBossBar,
		bool externalBossRegistered) =>
		bossFlag ||
		shouldBeCountedAsBoss ||
		multiPartBossFamily ||
		hasBossHead ||
		hasValidBossBar ||
		externalBossRegistered;

	/// <summary>
	/// Whether a BossChecklist entry should contribute NPC types to the external Boss registry.
	/// Strictly accepts Boss and MiniBoss entries while excluding Event entries (which contain ordinary invasion mobs).
	/// </summary>
	internal static bool ShouldAcceptBossChecklistEntry(bool isBoss, bool isMiniboss, bool isEvent) =>
		!isEvent && (isBoss || isMiniboss);

	/// <summary>
	/// Walks a bounded, cycle-safe <c>realLife</c> chain starting at <paramref name="startIndex"/> and returns the
	/// resolved active root index (or <paramref name="startIndex"/> if unlinked, inactive, out of bounds, or cyclic).
	/// </summary>
	internal static int ResolveRealLifeRoot(int startIndex, int maxSlots, Func<int, (bool Active, int RealLife)> readSlot)
	{
		if (readSlot == null || (uint)startIndex >= (uint)maxSlots)
			return startIndex;
		var (startActive, startNext) = readSlot(startIndex);
		if (!startActive)
			return startIndex;

		Span<int> visited = stackalloc int[MaxRealLifeHops + 1];
		int visitedCount = 1;
		visited[0] = startIndex;
		int current = startIndex;
		int next = startNext;
		for (int hop = 0; hop < MaxRealLifeHops; hop++) {
			if (next < 0 || (uint)next >= (uint)maxSlots)
				return current;
			bool seen = false;
			for (int i = 0; i < visitedCount; i++) {
				if (visited[i] == next) {
					seen = true;
					break;
				}
			}
			if (seen)
				return current;
			var (nextActive, afterNext) = readSlot(next);
			if (!nextActive)
				return current;
			current = next;
			if (visitedCount < visited.Length)
				visited[visitedCount++] = current;
			next = afterNext;
		}
		return current;
	}

	/// <summary>
	/// Evaluates whether <paramref name="startIndex"/> or any active ancestor along its bounded, cycle-safe
	/// <c>realLife</c> chain satisfies <paramref name="isBossSlot"/>.
	/// </summary>
	internal static bool IsBossOrPartAlongRealLifeChain(
		int startIndex,
		int maxSlots,
		Func<int, (bool Active, int RealLife)> readSlot,
		Func<int, bool> isBossSlot)
	{
		if (readSlot == null || isBossSlot == null || (uint)startIndex >= (uint)maxSlots)
			return false;
		var (startActive, startNext) = readSlot(startIndex);
		if (!startActive)
			return false;
		if (isBossSlot(startIndex))
			return true;

		Span<int> visited = stackalloc int[MaxRealLifeHops + 1];
		int visitedCount = 1;
		visited[0] = startIndex;
		int current = startNext;
		for (int hop = 0; hop < MaxRealLifeHops; hop++) {
			if (current < 0 || (uint)current >= (uint)maxSlots)
				return false;
			bool seen = false;
			for (int i = 0; i < visitedCount; i++) {
				if (visited[i] == current) {
					seen = true;
					break;
				}
			}
			if (seen)
				return false;
			var (active, next) = readSlot(current);
			if (!active)
				return false;
			if (isBossSlot(current))
				return true;
			if (visitedCount < visited.Length)
				visited[visitedCount++] = current;
			current = next;
		}
		return false;
	}

	/// <summary>
	/// Whether an NPC must be spared by entity-to-material conversion (<c>TOUCH_*</c>, <c>convert_entities</c>).
	/// Native Noita creatures (<paramref name="isNativeNoita"/> == true) keep their authored XML <c>touchmagic_immunity</c>
	/// tag rules for Bosses, while still protecting friendly/town/critter/immortal/invulnerable hosts.
	/// Non-native host Bosses (vanilla + all third-party mods) are always protected.
	/// </summary>
	internal static bool IsProtectedTouchTarget(
		bool isBossOrPart,
		bool isNativeNoita,
		bool townNpc,
		bool friendly,
		bool countsAsCritter,
		bool immortal,
		bool dontTakeDamage) =>
		(!isNativeNoita && isBossOrPart) || townNpc || friendly || countsAsCritter || immortal || dontTakeDamage;

	/// <summary>
	/// Whether a non-native host NPC must be spared from Lua <c>EntityKill</c> forced teardown (<c>TWorld.OnDying</c>).
	/// </summary>
	internal static bool IsProtectedFromLuaKill(
		bool isBossOrPart,
		bool townNpc,
		bool friendly,
		bool countsAsCritter,
		bool immortal,
		bool dontTakeDamage) =>
		isBossOrPart || townNpc || friendly || countsAsCritter || immortal || dontTakeDamage;

	/// <summary>
	/// Whether an NPC is immune to Noita teleportation, swapper repositioning, and Lua transform relocation.
	/// Covers Bosses/parts, <c>TeleportationImmune</c>, shared-<c>realLife</c> segments, explicit <c>teleportable_NOT</c>,
	/// and anchored/protected non-hostile or invulnerable host NPCs (town NPCs, friendly objectives, Target Dummies, portals).
	/// </summary>
	internal static bool IsTeleportBlocked(
		bool isBossOrPart,
		bool teleportationImmune,
		int realLife,
		bool hasTeleportableNotTag,
		bool townNpc,
		bool friendly,
		bool immortal,
		bool dontTakeDamage) =>
		isBossOrPart || teleportationImmune || realLife >= 0 || hasTeleportableNotTag ||
		townNpc || friendly || immortal || dontTakeDamage;

	/// <summary>Bit-packed host proxy tag profile for zero-allocation incremental synchronization in <c>NpcProxy</c>.</summary>
	[Flags]
	internal enum HostProxyTagState : byte
	{
		None = 0,
		Boss = 1 << 0,
		Friendly = 1 << 1,
		ProtectedNonHostile = 1 << 2,
		TeleportImmune = 1 << 3,
	}

	internal static HostProxyTagState ComputeHostProxyTagState(
		bool isBossOrPart,
		bool friendly,
		bool townNpc,
		bool countsAsCritter,
		bool immortal,
		bool dontTakeDamage,
		bool teleportationImmune,
		int realLife)
	{
		HostProxyTagState state = HostProxyTagState.None;
		if (isBossOrPart) state |= HostProxyTagState.Boss;
		if (friendly) state |= HostProxyTagState.Friendly;
		if (friendly || townNpc || countsAsCritter || immortal) state |= HostProxyTagState.ProtectedNonHostile;
		if (isBossOrPart || teleportationImmune || realLife >= 0 || townNpc || friendly || immortal || dontTakeDamage)
			state |= HostProxyTagState.TeleportImmune;
		return state;
	}

	/// <summary>
	/// Applies the computed host-NPC tag profile directly to a non-authored <c>NpcProxy</c> entity (zero allocations):
	/// - Boss / Boss part: +boss, +touchmagic_immunity, +polymorphable_NOT, +teleportable_NOT; -destruction_target, -teleportable.
	/// - Friendly / town / critter / immortal: +touchmagic_immunity, +polymorphable_NOT; -destruction_target (and -enemy/-homing_target when friendly).
	/// - Ordinary hostile non-boss: +enemy, +homing_target, +glue_NOT, +destruction_target; -boss, -touchmagic_immunity, -polymorphable_NOT.
	/// - TeleportImmune (boss, TeleportationImmune, realLife &gt;= 0, town, friendly, immortal, or dontTakeDamage): +teleportable_NOT, -teleportable; else +teleportable, -teleportable_NOT.
	/// </summary>
	internal static void ApplyHostProxyTags(HostProxyTagState state, NoitaEntity entity)
	{
		if (entity == null)
			return;
		bool isBoss = (state & HostProxyTagState.Boss) != 0;
		bool friendly = (state & HostProxyTagState.Friendly) != 0;
		bool protectedNonHostile = (state & HostProxyTagState.ProtectedNonHostile) != 0;
		bool teleportImmune = (state & HostProxyTagState.TeleportImmune) != 0;

		if (friendly) {
			entity.RemoveEntityTag("enemy");
			entity.RemoveEntityTag("homing_target");
			entity.RemoveEntityTag("glue_NOT");
		}
		else {
			entity.AddEntityTag("enemy");
			entity.AddEntityTag("homing_target");
			entity.AddEntityTag("glue_NOT");
		}

		if (isBoss) {
			entity.AddEntityTag("boss");
			entity.AddEntityTag("touchmagic_immunity");
			entity.AddEntityTag("polymorphable_NOT");
			entity.RemoveEntityTag("destruction_target");
		}
		else {
			entity.RemoveEntityTag("boss");
			if (protectedNonHostile) {
				entity.AddEntityTag("touchmagic_immunity");
				entity.AddEntityTag("polymorphable_NOT");
				entity.RemoveEntityTag("destruction_target");
			}
			else {
				entity.RemoveEntityTag("touchmagic_immunity");
				entity.RemoveEntityTag("polymorphable_NOT");
				entity.AddEntityTag("destruction_target");
			}
		}

		if (teleportImmune) {
			entity.AddEntityTag("teleportable_NOT");
			entity.RemoveEntityTag("teleportable");
		}
		else {
			entity.RemoveEntityTag("teleportable_NOT");
			entity.AddEntityTag("teleportable");
		}
	}
}
