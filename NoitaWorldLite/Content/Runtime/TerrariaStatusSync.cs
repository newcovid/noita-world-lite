using System;
using System.IO;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Host-side synchronization for Terraria NPC control exclusions, CHARM/BERSERK interactions on
/// eligible single non-Boss Terraria enemies, host Oiled detection, and MoonLeech tracking.
/// </summary>
public static class TerrariaStatusSync
{
	internal static bool IsSpecialControlExcluded(NPC npc)
	{
		if (npc == null)
			return true;
		bool shouldBeCountedAsBoss = (uint)npc.type < (uint)NPCID.Sets.ShouldBeCountedAsBoss.Length &&
			NPCID.Sets.ShouldBeCountedAsBoss[npc.type];
		return NpcControlPolicy.IsSpecialControlExcluded(
			npc.boss,
			shouldBeCountedAsBoss,
			npc.townNPC,
			npc.friendly,
			npc.CountsAsACritter,
			npc.immortal,
			npc.dontTakeDamage,
			npc.realLife);
	}

	internal static NPC ResolveAggregateNpc(NPC npc)
	{
		if (npc == null)
			return null;
		bool realLifeActive = (uint)npc.realLife < (uint)Main.maxNPCs && Main.npc[npc.realLife].active;
		int index = NpcControlPolicy.ResolveAggregateNpcIndex(npc.whoAmI, npc.realLife, realLifeActive);
		return (uint)index < (uint)Main.maxNPCs ? Main.npc[index] : npc;
	}

	internal static bool HasHostOiled(NoitaEntity entity) => entity switch {
		PlayerProxy player => player.Player.active && player.Player.HasBuff(BuffID.Oiled),
		NpcProxy npc => npc.Npc.active && npc.Npc.HasBuff(BuffID.Oiled),
		_ => false,
	};

	internal static bool IsMoonLeechActive(Player player) =>
		player is { active: true, dead: false } &&
		!NpcControlPolicy.CanRestoreVampiricHealth(
			player.HasBuff(BuffID.MoonLeech) || player.GetModPlayer<TerrariaStatusSyncPlayer>().MoonLeechActive,
			player.moonLeech);

	internal static bool IsMoonLeechActive(NoitaEntity target) =>
		target is PlayerProxy player && IsMoonLeechActive(player.Player);

	internal static bool HasNoitaEffect(NPC npc, string effect)
	{
		if (npc == null || !npc.active || string.IsNullOrEmpty(effect))
			return false;
		NoitaEntity proxy = TWorld.Instance?.NpcEntityIfAny(npc);
		return npc.GetGlobalNPC<NoitaEffectsNPC>().Has(proxy, effect);
	}

	internal static bool IsPlayerCharmed(NPC npc)
	{
		if (npc == null || !npc.active || IsSpecialControlExcluded(npc))
			return false;
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return npc.TryGetGlobalNPC(out TerrariaStatusSyncNpc sync) && sync.SyncedPlayerCharmed;
		NoitaEntity proxy = TWorld.Instance?.NpcEntityIfAny(npc);
		var effects = npc.GetGlobalNPC<NoitaEffectsNPC>();
		if (!effects.Has(proxy, "CHARM"))
			return false;
		if (proxy != null && CreatureAllegiance.HasEffect(proxy, "CHARM")) {
			string herd = CreatureAllegiance.Herd(proxy, charmed: true);
			return herd is "player" or "0";
		}
		return effects.Has(null, "CHARM");
	}

	internal static bool IsBerserkHostEnemy(NPC npc)
	{
		if (npc == null || !npc.active || npc.life <= 0 || IsSpecialControlExcluded(npc))
			return false;
		if (npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature)
			return false;
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return npc.TryGetGlobalNPC(out TerrariaStatusSyncNpc sync) && sync.SyncedBerserkHostEnemy;
		return HasNoitaEffect(npc, "BERSERK");
	}
}

public sealed class TerrariaStatusSyncPlayer : ModPlayer
{
	internal bool MoonLeechActive { get; private set; }

	public override void ResetEffects()
	{
		MoonLeechActive = false;
	}

	public override void PostUpdateBuffs()
	{
		MoonLeechActive = Player.HasBuff(BuffID.MoonLeech) || Player.moonLeech;
	}
}

public sealed class TerrariaStatusSyncNpc : GlobalNPC
{
	private const int BerserkFriendlyFireCooldownTicks = 30;
	private const byte FlagPlayerCharmed = 1 << 0;
	private const byte FlagBerserkHostEnemy = 1 << 1;
	[ThreadStatic] private static bool _inBerserkFriendlyFire;
	private ulong _nextBerserkStrikeFrame;
	private volatile byte _syncedControlFlags;

	public override bool InstancePerEntity => true;

	internal bool SyncedPlayerCharmed => (_syncedControlFlags & FlagPlayerCharmed) != 0;
	internal bool SyncedBerserkHostEnemy => (_syncedControlFlags & FlagBerserkHostEnemy) != 0;

	public override void SetDefaults(NPC entity) => ResetSyncState();

	public override void OnSpawn(NPC npc, IEntitySource source) => ResetSyncState();

	private void ResetSyncState()
	{
		_syncedControlFlags = 0;
		_nextBerserkStrikeFrame = 0;
	}

	private static byte ComputeServerControlFlags(NPC npc)
	{
		byte flags = 0;
		if (TerrariaStatusSync.IsPlayerCharmed(npc))
			flags |= FlagPlayerCharmed;
		if (TerrariaStatusSync.IsBerserkHostEnemy(npc))
			flags |= FlagBerserkHostEnemy;
		return flags;
	}

	public override void SendExtraAI(NPC npc, BitWriter bitWriter, BinaryWriter binaryWriter)
	{
		byte flags = Main.netMode == NetmodeID.Server ? ComputeServerControlFlags(npc) : _syncedControlFlags;
		_syncedControlFlags = flags;
		bitWriter.WriteBit((flags & FlagPlayerCharmed) != 0);
		bitWriter.WriteBit((flags & FlagBerserkHostEnemy) != 0);
	}

	public override void ReceiveExtraAI(NPC npc, BitReader bitReader, BinaryReader binaryReader)
	{
		byte flags = 0;
		if (bitReader.ReadBit()) flags |= FlagPlayerCharmed;
		if (bitReader.ReadBit()) flags |= FlagBerserkHostEnemy;
		_syncedControlFlags = flags;
	}

	public override bool CanHitPlayer(NPC npc, Player target, ref int cooldownSlot)
	{
		if (TerrariaStatusSync.IsPlayerCharmed(npc))
			return false;
		return base.CanHitPlayer(npc, target, ref cooldownSlot);
	}

	public override void ModifyHitPlayer(NPC npc, Player target, ref Player.HurtModifiers modifiers)
	{
		if (TerrariaStatusSync.IsBerserkHostEnemy(npc))
			modifiers.SourceDamage *= NpcControlPolicy.BerserkOutgoingDamageMultiplier;
	}

	public override void ModifyIncomingHit(NPC npc, ref NPC.HitModifiers modifiers)
	{
		if (TerrariaStatusSync.IsBerserkHostEnemy(npc))
			modifiers.FinalDamage *= NpcControlPolicy.BerserkVulnerabilityMultiplier;
	}

	public override void PostAI(NPC npc)
	{
		if (Main.netMode == NetmodeID.Server) {
			byte flags = ComputeServerControlFlags(npc);
			if (flags != _syncedControlFlags) {
				_syncedControlFlags = flags;
				npc.netUpdate = true;
			}
		}
		if (!Authority.Write() || _inBerserkFriendlyFire || npc.damage <= 0 ||
			Main.GameUpdateCount < _nextBerserkStrikeFrame || !TerrariaStatusSync.IsBerserkHostEnemy(npc))
			return;

		foreach (NPC other in Main.ActiveNPCs) {
			if (other.whoAmI == npc.whoAmI || other.life <= 0 || TerrariaStatusSync.IsSpecialControlExcluded(other) ||
				!other.CanBeChasedBy() || other.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature { HitboxProtected: true } ||
				!npc.Hitbox.Intersects(other.Hitbox))
				continue;

			_nextBerserkStrikeFrame = Main.GameUpdateCount + BerserkFriendlyFireCooldownTicks;
			int dir = Math.Sign(other.Center.X - npc.Center.X);
			if (dir == 0)
				dir = npc.direction != 0 ? npc.direction : 1;
			int rawDamage = Math.Max(1, (int)MathF.Round(npc.damage * NpcControlPolicy.BerserkOutgoingDamageMultiplier));
			NPC.HitInfo hit = other.CalculateHitInfo(rawDamage, dir, crit: false, knockBack: 2f, damageType: DamageClass.Default, damageVariation: false);
			_inBerserkFriendlyFire = true;
			try {
				int dealt = other.StrikeNPC(hit, noPlayerInteraction: true);
				Damage.SyncStrike(other, in hit, dealt);
			}
			finally {
				_inBerserkFriendlyFire = false;
			}
			break;
		}
	}
}
