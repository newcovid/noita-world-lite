using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.GameContent.UI.BigProgressBar;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Single host-side source of truth for classifying Terraria and third-party modded Boss NPCs,
/// multi-part Boss limbs/families, and shared-HP (<c>realLife</c>) worm/segment chains.
/// Combines universal tModLoader signals (live <c>npc.boss</c>, <c>ShouldBeCountedAsBoss</c>,
/// vanilla multi-part families, <c>BossHeadTextures</c>/<c>GetBossHeadTextureIndex</c>, valid
/// custom <c>BossBar</c>, optional zero-dependency BossChecklist Boss/MiniBoss registration,
/// and <c>Mod.Call("RegisterBossNpc", ...)</c>).
/// </summary>
public sealed class HostBossClassifier : ModSystem
{
	private static readonly HashSet<int> ModRegisteredBossTypes = new();
	private static readonly HashSet<int> BossChecklistBossTypes = new();
	private static int _hasExternalBossTypes;

	private static int SafeNpcSlotLimit() =>
		Main.npc is { } npcs ? Math.Min(Main.maxNPCs, npcs.Length) : 0;

	private static readonly Func<int, (bool Active, int RealLife)> ReadNpcSlot = static index => {
		NPC[] npcs = Main.npc;
		NPC slot = npcs != null && (uint)index < (uint)npcs.Length ? npcs[index] : null;
		return slot != null ? (slot.active, slot.realLife) : (false, -1);
	};

	private static readonly Func<int, bool> IsDirectBossSlot = static index => {
		NPC[] npcs = Main.npc;
		NPC slot = npcs != null && (uint)index < (uint)npcs.Length ? npcs[index] : null;
		return slot != null && IsDirectBossOrPart(slot);
	};

	public override void PostAddRecipes() => RefreshBossChecklistTypes();

	public override void Unload() => ClearExternalRegistrations();

	internal static void ClearExternalRegistrations()
	{
		ModRegisteredBossTypes.Clear();
		BossChecklistBossTypes.Clear();
		Volatile.Write(ref _hasExternalBossTypes, 0);
	}

	/// <summary>
	/// Registers one or more external modded NPC types as Boss/Boss-part targets via <c>Mod.Call("RegisterBossNpc", ...)</c>.
	/// Accepts <c>int</c>, <c>short</c>, <c>int[]</c>, <c>short[]</c>, or any <c>IEnumerable</c> of integer NPC IDs.
	/// </summary>
	internal static bool RegisterExternalBoss(object value)
	{
		bool addedAny = false;
		switch (value) {
			case int id when id > 0:
				ModRegisteredBossTypes.Add(id);
				addedAny = true;
				break;
			case short sid when sid > 0:
				ModRegisteredBossTypes.Add(sid);
				addedAny = true;
				break;
			case IEnumerable<int> ids:
				foreach (int id in ids) {
					if (id > 0) {
						ModRegisteredBossTypes.Add(id);
						addedAny = true;
					}
				}
				break;
			case IEnumerable sequence and not string:
				foreach (object item in sequence) {
					if (item is int id && id > 0) {
						ModRegisteredBossTypes.Add(id);
						addedAny = true;
					}
					else if (item is short sid && sid > 0) {
						ModRegisteredBossTypes.Add(sid);
						addedAny = true;
					}
				}
				break;
		}
		if (addedAny)
			Volatile.Write(ref _hasExternalBossTypes, 1);
		return addedAny;
	}

	private void RefreshBossChecklistTypes()
	{
		BossChecklistBossTypes.Clear();
		if (Mod != null && ModLoader.TryGetMod("BossChecklist", out Mod checklist)) {
			try {
				if (checklist.Call("GetBossInfoDictionary", Mod, "2.0") is Dictionary<string, Dictionary<string, object>> entries) {
					foreach (var entry in entries.Values) {
						if (entry == null)
							continue;
						bool isBoss = entry.TryGetValue("isBoss", out object b) && b is true;
						bool isMiniboss = entry.TryGetValue("isMiniboss", out object m) && m is true;
						bool isEvent = entry.TryGetValue("isEvent", out object ev) && ev is true;
						if (!NpcBossPolicy.ShouldAcceptBossChecklistEntry(isBoss, isMiniboss, isEvent))
							continue;
						if (!entry.TryGetValue("npcIDs", out object rawIds))
							continue;
						if (rawIds is IEnumerable<int> ids) {
							foreach (int id in ids)
								if (id > 0) BossChecklistBossTypes.Add(id);
						}
						else if (rawIds is IEnumerable seq and not string) {
							foreach (object item in seq) {
								if (item is int id && id > 0) BossChecklistBossTypes.Add(id);
								else if (item is short sid && sid > 0) BossChecklistBossTypes.Add(sid);
							}
						}
					}
				}
			}
			catch (Exception e) {
				Mod.Logger.Warn("HostBossClassifier: failed to read BossChecklist entries: " + e.Message);
			}
		}
		Volatile.Write(ref _hasExternalBossTypes, ModRegisteredBossTypes.Count > 0 || BossChecklistBossTypes.Count > 0 ? 1 : 0);
	}

	private static bool IsExternalBossType(int type) =>
		Volatile.Read(ref _hasExternalBossTypes) != 0 &&
		(ModRegisteredBossTypes.Contains(type) || BossChecklistBossTypes.Contains(type));

	/// <summary>Vanilla multi-part Boss families whose limb/segment NPCs lack <c>npc.boss</c> or Boss head icons.</summary>
	internal static int MultiPartBossFamily(int type) => type switch {
		NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail => NPCID.EaterofWorldsHead,
		NPCID.BrainofCthulhu or NPCID.Creeper => NPCID.BrainofCthulhu,
		NPCID.SkeletronHead or NPCID.SkeletronHand => NPCID.SkeletronHead,
		NPCID.WallofFlesh or NPCID.WallofFleshEye => NPCID.WallofFlesh,
		NPCID.TheDestroyer or NPCID.TheDestroyerBody or NPCID.TheDestroyerTail => NPCID.TheDestroyer,
		NPCID.SkeletronPrime or NPCID.PrimeCannon or NPCID.PrimeSaw or NPCID.PrimeVice or NPCID.PrimeLaser => NPCID.SkeletronPrime,
		NPCID.Plantera or NPCID.PlanterasHook or NPCID.PlanterasTentacle => NPCID.Plantera,
		NPCID.Golem or NPCID.GolemHead or NPCID.GolemHeadFree or NPCID.GolemFistLeft or NPCID.GolemFistRight => NPCID.Golem,
		NPCID.MoonLordCore or NPCID.MoonLordHead or NPCID.MoonLordHand or NPCID.MoonLordFreeEye => NPCID.MoonLordCore,
		NPCID.MartianSaucer or NPCID.MartianSaucerCore or NPCID.MartianSaucerTurret or NPCID.MartianSaucerCannon => NPCID.MartianSaucerCore,
		NPCID.PirateShip or NPCID.PirateShipCannon => NPCID.PirateShip,
		_ => 0,
	};

	internal static bool IsNativeNoitaNpc(NPC npc) =>
		npc?.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature;

	internal static bool IsCountsAsCritter(NPC npc) =>
		npc != null && (npc.CountsAsACritter ||
			(NPCID.Sets.CountsAsCritter is { } critters && (uint)npc.type < (uint)critters.Length && critters[npc.type]));

	internal static bool IsTeleportationImmune(NPC npc) =>
		npc != null && NPCID.Sets.TeleportationImmune is { } immune && (uint)npc.type < (uint)immune.Length &&
		immune[npc.type];

	private static bool HasBossHeadIcon(NPC npc, int type)
	{
		// Vanilla Old One's Army objectives carry map icons in BossHeadTextures but are not Bosses.
		if (type is NPCID.DD2EterniaCrystal or NPCID.DD2LanePortal)
			return false;
		int[] headTextures = NPCID.Sets.BossHeadTextures;
		if (headTextures == null || (uint)type >= (uint)headTextures.Length)
			return false;
		if (headTextures[type] >= 0)
			return true;
		try {
			return npc.GetBossHeadTextureIndex() >= 0;
		}
		catch {
			return false;
		}
	}

	/// <summary>Direct single-NPC Boss/miniboss/part classification without walking <c>realLife</c>.</summary>
	internal static bool IsDirectBossOrPart(NPC npc)
	{
		if (npc == null || !npc.active)
			return false;
		int type = npc.type;
		bool shouldBeCountedAsBoss = NPCID.Sets.ShouldBeCountedAsBoss is { } bossSet &&
			(uint)type < (uint)bossSet.Length && bossSet[type];
		bool multiPartFamily = MultiPartBossFamily(type) > 0;
		bool hasBossHead = HasBossHeadIcon(npc, type);
		bool hasValidBossBar = npc.BossBar is not null and not NeverValidProgressBar &&
			!ReferenceEquals(npc.BossBar, Main.BigBossProgressBar?.NeverValid);
		bool externalBoss = IsExternalBossType(type);
		return NpcBossPolicy.IsBossIdentity(
			npc.boss,
			shouldBeCountedAsBoss,
			multiPartFamily,
			hasBossHead,
			hasValidBossBar,
			externalBoss);
	}

	/// <summary>
	/// Live allocation-free check whether <paramref name="npc"/> is a Boss, sub-boss, miniboss, Boss part,
	/// or a segment whose bounded cycle-safe <c>realLife</c> chain resolves to an active Boss.
	/// </summary>
	internal static bool IsBossOrPart(NPC npc)
	{
		if (npc == null || !npc.active)
			return false;
		if (IsDirectBossOrPart(npc))
			return true;
		int maxSlots = SafeNpcSlotLimit();
		if (maxSlots <= 0 || npc.realLife < 0 || (uint)npc.realLife >= (uint)maxSlots)
			return false;
		if ((uint)npc.whoAmI < (uint)maxSlots && ReferenceEquals(Main.npc[npc.whoAmI], npc))
			return NpcBossPolicy.IsBossOrPartAlongRealLifeChain(npc.whoAmI, maxSlots, ReadNpcSlot, IsDirectBossSlot);
		return NpcBossPolicy.IsBossOrPartAlongRealLifeChain(npc.realLife, maxSlots, ReadNpcSlot, IsDirectBossSlot);
	}

	/// <summary>True for non-native Terraria or third-party modded Boss NPCs and their parts/segments.</summary>
	internal static bool IsHostOnlyBoss(NPC npc) =>
		npc != null && !IsNativeNoitaNpc(npc) && IsBossOrPart(npc);

	/// <summary>Resolves the active root NPC along a bounded, cycle-safe <c>realLife</c> chain.</summary>
	internal static NPC TryResolveRealLifeRoot(NPC npc)
	{
		if (npc == null)
			return null;
		int maxSlots = SafeNpcSlotLimit();
		if (!npc.active || maxSlots <= 0 || npc.realLife < 0 || (uint)npc.realLife >= (uint)maxSlots)
			return npc;
		int start = (uint)npc.whoAmI < (uint)maxSlots && ReferenceEquals(Main.npc[npc.whoAmI], npc)
			? npc.whoAmI
			: npc.realLife;
		int rootIndex = NpcBossPolicy.ResolveRealLifeRoot(start, maxSlots, ReadNpcSlot);
		return (uint)rootIndex < (uint)maxSlots && Main.npc[rootIndex] is { active: true } root ? root : npc;
	}

	/// <summary>
	/// Whether <paramref name="npc"/> must be spared by entity-to-material conversion (<c>TOUCH_*</c>, <c>convert_entities</c>).
	/// Non-native host Bosses (vanilla + all mods) and friendly/town/critter/immortal/invulnerable NPCs are protected;
	/// native Noita Bosses retain their authored XML <c>touchmagic_immunity</c> tag rules.
	/// </summary>
	internal static bool IsProtectedTouchTarget(NPC npc)
	{
		if (npc == null || !npc.active)
			return true;
		return NpcBossPolicy.IsProtectedTouchTarget(
			IsBossOrPart(npc),
			IsNativeNoitaNpc(npc),
			npc.townNPC,
			npc.friendly,
			IsCountsAsCritter(npc),
			npc.immortal,
			npc.dontTakeDamage);
	}

	/// <summary>Whether a host NPC must be spared from Lua <c>EntityKill</c> teardown (<c>TWorld.OnDying</c>).</summary>
	internal static bool IsProtectedFromLuaKill(NPC npc)
	{
		if (npc == null || !npc.active)
			return true;
		return NpcBossPolicy.IsProtectedFromLuaKill(
			IsBossOrPart(npc),
			npc.townNPC,
			npc.friendly,
			IsCountsAsCritter(npc),
			npc.immortal,
			npc.dontTakeDamage);
	}

	/// <summary>Whether an NPC is blocked from Noita teleportation, swapper repositioning, or Lua transform relocation.</summary>
	internal static bool IsTeleportBlocked(NPC npc, bool hasTeleportableNotTag = false)
	{
		if (npc == null || !npc.active)
			return true;
		return NpcBossPolicy.IsTeleportBlocked(
			IsBossOrPart(npc),
			IsTeleportationImmune(npc),
			npc.realLife,
			hasTeleportableNotTag,
			npc.townNPC,
			npc.friendly,
			npc.immortal,
			npc.dontTakeDamage);
	}

	/// <summary>Entity-level teleport/swapper guard covering both <c>NpcProxy</c> and <c>teleportable_NOT</c> tags.</summary>
	internal static bool IsTeleportBlocked(NoitaEntity entity)
	{
		if (entity == null)
			return true;
		bool taggedNot = entity.HasTag("teleportable_NOT");
		if (entity is NpcProxy npcProxy)
			return IsTeleportBlocked(npcProxy.Npc, taggedNot);
		return taggedNot;
	}

	/// <summary>Computes the allocation-free host proxy tag bitmask for a non-authored <c>NpcProxy</c>.</summary>
	internal static NpcBossPolicy.HostProxyTagState ComputeHostProxyTagState(NPC npc)
	{
		if (npc == null)
			return NpcBossPolicy.HostProxyTagState.None;
		return NpcBossPolicy.ComputeHostProxyTagState(
			IsBossOrPart(npc),
			npc.friendly,
			npc.townNPC,
			IsCountsAsCritter(npc),
			npc.immortal,
			npc.dontTakeDamage,
			IsTeleportationImmune(npc),
			npc.realLife);
	}
}
