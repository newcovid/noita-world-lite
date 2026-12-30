using System;
using System.Collections.Generic;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

public sealed class LitePerkOath : ModPlayer
{
	internal static bool EditingBlocked(Player player) => player.GetModPlayer<LitePerkPlayer>().Has("NO_WAND_EDITING");
	internal Guid Commitment { get; private set; }

	internal void ResetCommitment() => Commitment = Guid.Empty;

	public override void PostUpdateEquips()
	{
		if (EditingBlocked(Player)) {
			if (Commitment == Guid.Empty) Commitment = Guid.NewGuid();
		}
		else Commitment = Guid.Empty;
	}

	public override void UpdateDead() => Commitment = Guid.Empty;
}

internal sealed class LitePerkOathKills : GlobalNPC
{
	private readonly Dictionary<Guid, Guid> _commitments = new();
	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !Runtime.TWorld.IsTargetProxy(entity);

	internal static void Observe(NPC npc, Player owner)
	{
		if (owner == null || !Authority.Write() || !npc.active || Runtime.TWorld.IsTargetProxy(npc) || !PerkKillAttribution.Eligible(npc) || npc.dontTakeDamage)
			return;
		Guid character = NetworkPerkActions.CharacterId(owner);
		if (character != Guid.Empty)
			npc.GetGlobalNPC<LitePerkOathKills>()._commitments.TryAdd(character, owner.GetModPlayer<LitePerkOath>().Commitment);
	}

	public override void ModifyHitByItem(NPC npc, Player player, Item item, ref NPC.HitModifiers modifiers) => Observe(npc, player);
	public override void ModifyHitByProjectile(NPC npc, Projectile projectile, ref NPC.HitModifiers modifiers)
	{
		if (projectile.friendly && projectile.owner >= 0 && projectile.owner < Main.maxPlayers)
			Observe(npc, Main.player[projectile.owner]);
	}

	public override void OnKill(NPC npc)
	{
		if (!Authority.Write() || Runtime.TWorld.IsTargetProxy(npc) || PerkKillAttribution.Owner(npc) is not { } player || !LitePerkOath.EditingBlocked(player))
			return;
		Guid current = player.GetModPlayer<LitePerkOath>().Commitment;
		if (current == Guid.Empty || !_commitments.TryGetValue(NetworkPerkActions.CharacterId(player), out Guid initial) ||
			initial != current || Main.rand.Next(5) != 0)
			return;
		PerkCoinSystem.DropBloodMoney(player, npc.Center, 1, 15, npc.GetSource_Loot());
	}
}
