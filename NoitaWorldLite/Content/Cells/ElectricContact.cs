using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Shocks from electrified cells, as Noita's DamageModelComponent checks them: every cell a walker stamped under 5
/// frames ago in the box round a creature deals 0.1 of electricity damage a frame, times its
/// damage_multipliers.electricity; PROTECTION_ELECTRICITY or PROTECTION_ALL keeps it off. A shock stuns
/// (ELECTROCUTION, min(180, damage × 300) frames) unless a roll above the multiplier or STUN_PROTECTION_ELECTRICITY
/// spares a creature not stunned yet; a dry player, once stunned, takes no more until 60 frames after the stun. A
/// creature is checked when it moved a cell, was shocked the frame before, or 21 frames went by. Noita creatures
/// are checked in Noita's box round their entity (x ± 2, y − 12 … y + 4); players and Terraria's NPCs, which have
/// no such origin, in their hitbox.
/// </summary>
public sealed class ElectricContact : ModSystem
{
	/// <summary>Frames between checks of a creature that doesn't move and wasn't just shocked.</summary>
	public const int Recheck = 21;

	private sealed class Check
	{
		public int X = int.MinValue, Y = int.MinValue;
		public long Last = long.MinValue / 2, Shocked = long.MinValue / 2, ResistUntil = long.MinValue / 2;
	}

	private static readonly Dictionary<int, Check> Players = new(), Npcs = new();
	private static readonly Dictionary<int, int> StampSources = new();

	/// <summary>Shocks dealt (Noita damage before multipliers summed; tests read them).</summary>
	public static double ShockToNpcs, ShockToPlayers;
	public static int Shocks;

	public override void OnWorldUnload()
	{
		Players.Clear();
		Npcs.Clear();
	}

	public override void PostUpdateEverything()
	{
		if (MatterSystem.World is not { } world || TWorld.Instance is not { } tw)
			return;
		Electricity e = world.Electricity;
		long now = world.Frame;
		foreach (Player p in Main.ActivePlayers) {
			Check c = Get(Players, p.whoAmI);
			// a dry player stunned by electricity is spared more of it until a second after the stun
			if (p.HasBuff(BuffID.Electrified) && !Wet(p))
				c.ResistUntil = now + 60;
			if (p.dead || e.RegionCount == 0)
				continue;
			var (x0, y0, x1, y1) = Cells(p.Hitbox);
			PlayerProxy source = null;
			int n = Due(c, now, (int)(p.Center.X / NoitaScale.Px), (int)(p.Center.Y / NoitaScale.Px))
				? Shocking(e, tw, x0, y0, x1, y1, p, out source, out _) : 0;
			if (n == 0)
				continue;
			c.Shocked = now;
			if (now <= c.ResistUntil)
				continue;
			Shock(tw.PlayerEntity(p), p, null, n * 0.1f, source, null);
		}
		if (e.RegionCount == 0)
			return;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (npc.life <= 0 || npc.dontTakeDamage || TWorld.IsTargetProxy(npc))
				continue;
			if (tw.NpcEntity(npc) is not { } proxy)
				continue;
			bool noita = npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature;
			int px = (int)(noita ? proxy.X : npc.Center.X / NoitaScale.Px), py = (int)(noita ? proxy.Y : npc.Center.Y / NoitaScale.Px);
			if (!Due(Get(Npcs, npc.whoAmI), now, px, py))
				continue;
			// Noita's box round the entity; a Terraria NPC has no entity origin, its hitbox stands for the body
			var (x0, y0, x1, y1) = noita ? ((int)(proxy.X - 2), (int)(proxy.Y - 12), (int)(proxy.X + 2), (int)(proxy.Y + 4)) : Cells(npc.Hitbox);
			int n = Shocking(e, tw, x0, y0, x1, y1, null, out PlayerProxy source, out Player dpsOwner);
			if (n == 0)
				continue;
			Get(Npcs, npc.whoAmI).Shocked = now;
			Shock(proxy, null, npc, n * 0.1f, source, dpsOwner);
		}
	}

	private static int Shocking(Electricity e, TWorld world, int x0, int y0, int x1, int y1, Player target, out PlayerProxy source, out Player dpsOwner)
	{
		e.CountShocking(x0, y0, x1, y1, StampSources);
		int n = 0, strongest = 0, strongestDps = 0, bestDpsSlot = int.MaxValue;
		source = null;
		dpsOwner = null;
		foreach (var (id, count) in StampSources) {
			if (id < 0) {
				n += count;
				if (count > strongest || count == strongest && 0 < (source?.Id ?? 0)) {
					strongest = count;
					source = null;
				}
				int slot = -(id + 1);
				if ((uint)slot < Main.maxPlayers && Main.player[slot] is { active: true } credited &&
					(count > strongestDps || count == strongestDps && slot < bestDpsSlot)) {
					strongestDps = count;
					bestDpsSlot = slot;
					dpsOwner = credited;
				}
				continue;
			}
			var actor = world.Get(id) as PlayerProxy;
			if (id != 0 && (actor is not { Player.active: true } ||
				target != null && (actor.Player == target ? !NoitaWorldConfig.SelfDamage : !Damage.Rivals(actor.Player, target))))
				continue;
			n += count;
			if (count > strongest || count == strongest && id < (source?.Id ?? 0)) {
				strongest = count;
				source = actor;
			}
		}
		if (source != null)
			dpsOwner = source.Player;
		return n;
	}

	private static Check Get(Dictionary<int, Check> map, int who) => map.TryGetValue(who, out Check c) ? c : map[who] = new Check();

	/// <summary>Noita checks a creature's cells when it moved a cell, was shocked the frame before, or every 21 frames.</summary>
	private static bool Due(Check c, long now, int x, int y)
	{
		if (c.Shocked != now - 1 && now - c.Last < Recheck && x == c.X && y == c.Y)
			return false;
		c.Last = now;
		c.X = x;
		c.Y = y;
		return true;
	}

	private static (int x0, int y0, int x1, int y1) Cells(Rectangle box) =>
		(box.Left / WorldScale.WorldPixelsPerNoitaPixel, box.Top / WorldScale.WorldPixelsPerNoitaPixel,
			(box.Right - 1) / WorldScale.WorldPixelsPerNoitaPixel, (box.Bottom - 1) / WorldScale.WorldPixelsPerNoitaPixel);

	private static bool Wet(Player p) => p.wet || p.HasBuff(BuffID.Wet);

	/// <summary>Noita's TakeDamage for electricity: multiplier, protection, the stun; then the damage in Terraria's units.</summary>
	private static void Shock(NoitaEntity target, Player p, NPC npc, float amount, PlayerProxy source, Player dpsOwner)
	{
		NoitaComponent model = Electric.DamageModelOf(target);
		float multiplier = model?.OF("damage_multipliers", "electricity", 1) ?? 1;
		// the game effects (game effect pass's hook): a protection zeroes it, a player's WEAKNESS takes ten times
		float taken = p != null ? p.GetModPlayer<NoitaEffectsPlayer>().Taken("electricity") *
			p.GetModPlayer<LitePerkPlayer>().DamageTaken("electricity", native: true)
			: npc.GetGlobalNPC<NoitaEffectsNPC>().Taken(target, "electricity");
		if (taken == 0)
			return;
		float dealt = amount * multiplier * taken;
		if (dealt == 0)
			return;
		Shocks++;
		if (npc?.ModNPC is not (global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature))
			Electric.Note("shock", "players and Terraria's NPCs are shocked in their hitbox; the stun is Terraria's Electrified, and a player's invulnerability after a hit holds off the next shocks");
		if (p != null) {
			ShockToPlayers += dealt;
			// at the character's durability, as material damage
			Damage.HitPlayer(p, Progression.ToPlayer(dealt * Balance.NoitaDamageUnit, 1f, "electricity"), source?.Player, Vector2.Zero, healing: dealt < 0,
				death: () => DeathMessages.For(p, "electricity", source?.Player, source), source: source);
		}
		else {
			ShockToNpcs += dealt;
			// creatures at the wands' power, as material damage
			float terraria = Math.Abs(amount) * Balance.NoitaDamageUnit;
			Perks.LitePerkOathKills.Observe(npc, source?.Player);
			using var perkKill = Perks.PerkKillAttribution.Enter(npc, source?.Player, trick: false, summon: false);
			Damage.HitNpc(npc, terraria, source?.Player, Vector2.Zero, crit: false, healing: false, knockback: 0, damageType: "electricity",
				source: source, dpsOwnerOverride: dpsOwner);
		}
		if (dealt <= 0)
			return;
		// the stun: an electrocution under way goes on; a new one takes a roll under the multiplier
		bool stunned = p != null ? p.HasBuff(BuffID.Electrified) : npc.HasBuff(BuffID.Electrified);
		if (!stunned && (Main.rand.NextFloat() >= multiplier || Electric.HasEffect(target, "STUN_PROTECTION_ELECTRICITY")))
			return;
		GameEffects.Apply(target, "ELECTROCUTION", Math.Min(180, (int)(dealt * 300)));
	}
}
