using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

/// <summary>Native coin loot is captured before its item broadcast only when an owner's perk changes that reward.</summary>
public sealed class PerkCoinSystem : ModSystem
{
	private const int Lifetime = 60 * 90, PersistentBudget = 120, TotalBudget = 180;
	private const string BlastFile = "data/entities/misc/perks/gold_explosion.xml";
	private readonly record struct CoinRules(int Factor, bool Persistent, bool Blood, bool Explosive)
	{
		internal bool ChangesLoot => Factor > 1 || Persistent || Blood || Explosive;
	}

	private sealed class Capture(NPC npc)
	{
		internal readonly NPC Npc = npc;
		internal long Copper;
	}
	[ThreadStatic] private static Capture _capture;

	private sealed class Reward
	{
		internal Guid Source;
		internal long Copper, BaseCopper;
		internal bool Persistent, Explosive, Exploded;
		internal int Heal;
		internal Vector2 At;
		internal int Left = Lifetime;
		internal List<Item> Items;
	}

	private static readonly List<Reward> Rewards = new();

	public override void Load() => On_NPC.NPCLoot_DropMoney += VanillaDrop;
	public override void Unload() => On_NPC.NPCLoot_DropMoney -= VanillaDrop;
	public override void ClearWorld() => Rewards.Clear();

	private static CoinRules Rules(Player owner, bool trick)
	{
		var player = owner.GetModPlayer<LitePerkPlayer>();
		return new(Core.Lite.TrickKillCoins.Factor(trick, player.Has("EXTRA_MONEY"), player.Has("EXTRA_MONEY_TRICK_KILL")),
			player.Has("GOLD_IS_FOREVER"), trick && player.Has("TRICK_BLOOD_MONEY"), player.Has("EXPLODING_GOLD"));
	}

	private static void VanillaDrop(On_NPC.orig_NPCLoot_DropMoney original, NPC npc, Player closest)
	{
		Player owner = PerkKillAttribution.Owner(npc);
		if (owner == null || npc.value <= 0 || !CanHold(owner) || Rules(owner, PerkKillAttribution.IsTrick(npc)) is not { ChangesLoot: true } rules) {
			original(npc, closest);
			return;
		}

		var capture = new Capture(npc);
		Capture prior = _capture;
		long carried = Math.Max(0, npc.extraValue);
		try {
			_capture = capture;
			original(npc, closest);
		}
		finally { _capture = prior; }

		carried = Math.Min(carried, capture.Copper);
		if (carried > 0) Pay(npc.Center, carried, "returned carried coins");
		Enqueue(owner, npc.Center, capture.Copper - carried, rules);
	}

	internal static bool CaptureOrMark(Item item, IEntitySource source)
	{
		if (!Authority.Write() || source is not EntitySource_Loot { Entity: NPC npc } || Value(item.type) == 0)
			return false;
		if (ReferenceEquals(npc, _capture?.Npc)) {
			_capture.Copper += Value(item.type) * item.stack;
			// ItemLoader.OnSpawn runs before vanilla's SyncItem. Only the new personal item is broadcast.
			item.TurnToAir();
			return false;
		}
		return PerkKillAttribution.Eligible(npc) && npc.value > 0;
	}

	internal static bool DropBloodMoney(Player owner, Vector2 center, int copper, int heal, IEntitySource source)
	{
		if (!Authority.Write() || owner == null || !CanHold(owner) || copper <= 0 || heal <= 0) return false;
		Enqueue(owner, center, copper, new(1, false, true, false), heal, source);
		return true;
	}

	private static bool CanHold(Player owner) => Rewards.Count < TotalBudget && NetworkPerkActions.CharacterId(owner) != Guid.Empty;

	private static void Enqueue(Player source, Vector2 at, long copper, CoinRules rules, int heal = 0, IEntitySource entitySource = null)
	{
		if (copper <= 0) return;
		var reward = new Reward {
			Source = NetworkPerkActions.CharacterId(source), At = at, Copper = copper * rules.Factor, BaseCopper = copper,
			Persistent = rules.Persistent && Rewards.Count(x => x.Persistent) < PersistentBudget,
			Heal = rules.Blood ? heal > 0 ? heal : (int)Math.Clamp(5 + copper / 100, 5, 30) : 0,
			Explosive = rules.Explosive,
		};
		if (!Materialize(reward, entitySource))
			Rewards.Add(reward);
	}

	// Native denominations provide the same lighting, physics and animated frames as ordinary Terraria loot.
	// Special effects keep their stacks together until the first player reaches them.
	private static bool Materialize(Reward reward, IEntitySource source = null)
	{
		if (!Ledger.CanPayCoins(reward.Copper)) return false;
		bool track = reward.Persistent || reward.Heal > 0 || reward.Explosive;
		reward.Items = track ? new List<Item>() : null;
		source ??= new EntitySource_Misc("enemy coin loot");
		foreach (Item item in Ledger.CoinStacks(reward.Copper)) {
			if (track)
				item.GetGlobalItem<CombatCoinMarker>().Hold(reward.Heal > 0, reward.Explosive && !reward.Exploded);
			else CombatCoinMarker.Mark(item);
			Vector2 at = track ? reward.At + Vector2.UnitX * (reward.Items.Count * 8) : reward.At;
			if (Ledger.Spawn("enemy coin loot", source, at, item, still: track) is { } placed && track)
				reward.Items.Add(placed);
		}
		return !track || reward.Items.Count == 0;
	}

	public override void PostUpdateWorld()
	{
		if (!Authority.Write() || Rewards.Count == 0) return;
		// A detonation can produce more rewards; process new entries on the next update.
		for (int i = Rewards.Count - 1; i >= 0; i--) {
			var reward = Rewards[i];
			bool expired = !reward.Persistent && --reward.Left <= 0;
			if (reward.Items == null) {
				if (expired || PlayerNear(reward.At) && Materialize(reward)) {
					Rewards.RemoveAt(i);
					continue;
				}
				if (reward.Items == null) continue;
			}
			reward.Items.RemoveAll(item => !Present(item));
			if (reward.Items.Count == 0) {
				Rewards.RemoveAt(i);
				continue;
			}
			reward.At = reward.Items[0].Center;
			reward.Copper = reward.Items.Sum(item => Value(item.type) * item.stack);
			foreach (Item item in reward.Items) item.timeSinceItemSpawned = 0;

			Player collector = Collector(reward);
			if (reward.Explosive && !reward.Exploded && (expired || collector != null ||
				reward.Items.Any(item => TouchesEnemy(item.Hitbox))))
				Detonate(reward);

			if (collector != null) {
				Rewards.RemoveAt(i);
				foreach (Item item in reward.Items) {
					if (!Present(item)) continue;
					item.GetGlobalItem<CombatCoinMarker>().Release();
					Sync(item);
				}
				if (reward.Heal > 0)
					Damage.HitPlayer(collector, reward.Heal, collector, Vector2.Zero, healing: true);
			}
			else if (expired) Retire(i, reward);
			else {
				foreach (Item item in reward.Items) {
					Player attractor = null;
					float nearest = 120 * 120;
					foreach (Player player in Main.ActivePlayers) {
						float d = Vector2.DistanceSquared(player.Center, item.Center);
						if (player.dead || player.ghost || d >= nearest || !player.GetModPlayer<LitePerkPlayer>().Has("ATTRACT_ITEMS") ||
							!Collision.CanHitLine(item.Center, 1, 1, player.Center, 1, 1)) continue;
						attractor = player;
						nearest = d;
					}
					if (attractor != null) Attract(item, attractor);
				}
			}
		}
	}

	private static bool PlayerNear(Vector2 at)
	{
		foreach (Player player in Main.ActivePlayers)
			if (!player.dead && Vector2.DistanceSquared(at, player.Center) < 1200 * 1200) return true;
		return false;
	}

	private static Player Collector(Reward reward)
	{
		foreach (Player player in Main.ActivePlayers) {
			if (player.dead || player.ghost || Main.netMode == NetmodeID.Server &&
				(!Multiplayer.NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !Multiplayer.WorldReplication.InteractionReady(peer))) continue;
			foreach (Item item in reward.Items)
				if (player.Hitbox.Intersects(item.Hitbox) && player.ItemSpace(item).CanTakeItem)
					return player;
		}
		return null;
	}

	private static bool TouchesEnemy(Rectangle box)
	{
		foreach (NPC npc in Main.ActiveNPCs)
			if (!TWorld.IsTargetProxy(npc) && !npc.friendly && npc.lifeMax > 5 && box.Intersects(npc.Hitbox)) return true;
		return false;
	}

	private static void Attract(Item item, Player player)
	{
		Vector2 delta = player.Center - item.Center;
		if (delta.LengthSquared() > 1) {
			item.velocity = Vector2.Lerp(item.velocity, Vector2.Normalize(delta) * 7, 0.35f);
			if (Main.netMode == NetmodeID.Server && Main.GameUpdateCount % 8 == 0)
				NetMessage.SendData(MessageID.SyncItem, number: item.whoAmI);
		}
	}

	private static bool Present(Item item) => item is { active: true } && item.whoAmI >= 0 && item.whoAmI < Main.maxItems &&
		ReferenceEquals(Main.item[item.whoAmI], item);

	private static void Sync(Item item)
	{
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.SyncItem, number: item.whoAmI);
	}

	private static void Retire(int index, Reward reward)
	{
		Rewards.RemoveAt(index);
		foreach (Item item in reward.Items) {
			if (!Present(item)) continue;
			int slot = item.whoAmI;
			Ledger.Retire("enemy coin loot", item.type, item.stack);
			item.TurnToAir();
			item.active = false;
			if (Main.netMode == NetmodeID.Server)
				NetMessage.SendData(MessageID.SyncItem, number: slot);
		}
	}

	private static void Detonate(Reward reward)
	{
		if (TWorld.Instance is not { } world || NoitaRuntime.Factory.Xml.Load(BlastFile)?.Components
			.FirstOrDefault(c => c.Type == "ProjectileComponent") is not { } definition) return;

		reward.Exploded = true;
		foreach (Item item in reward.Items) {
			item.GetGlobalItem<CombatCoinMarker>().SpentExplosion();
			Sync(item);
		}
		var (radius, damage) = Core.Lite.GoldEconomy.Explosion(Core.Lite.GoldEconomy.WholeGold(reward.BaseCopper));
		var config = NoitaRuntime.Factory.CreateComponent(definition, dataOnly: true);
		const string obj = "config_explosion";
		config.SetObjectField(obj, "explosion_radius", radius);
		config.SetObjectField(obj, "damage", damage);
		Vector2 at = reward.At / NoitaScale.Px;
		Player source = Main.player.FirstOrDefault(player => player.active && NetworkPerkActions.CharacterId(player) == reward.Source);
		using var suppression = PerkKillAttribution.Suppress();
		Explosion.Do(world, at.X, at.Y, config, obj, source == null ? null : world.PlayerEntity(source), damageScale: 1, dontDamageShooter: true);
	}

	private static long Value(int type) => type switch {
		ItemID.PlatinumCoin => 1_000_000,
		ItemID.GoldCoin => 10_000,
		ItemID.SilverCoin => 100,
		ItemID.CopperCoin => 1,
		_ => 0,
	};

	private static void Pay(Vector2 center, long copper, string reason)
	{
		foreach (Item item in Ledger.CoinStacks(copper))
			Ledger.Spawn(reason, new EntitySource_Misc(reason), center, item);
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<PerkCoinSystem>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => tag["coins"] = Rewards.Where(r => r.Persistent).Select(r => new TagCompound {
			["owner"] = r.Source.ToString("N"), ["copper"] = r.Copper, ["base"] = r.BaseCopper, ["at"] = r.At,
			["heal"] = r.Heal, ["explosive"] = r.Explosive, ["exploded"] = r.Exploded,
		}).ToList());
	}

	public override void LoadWorldData(TagCompound tag)
	{
		Rewards.Clear();
		foreach (var saved in tag.GetList<TagCompound>("coins").Take(PersistentBudget))
			if (Guid.TryParse(saved.GetString("owner"), out Guid source) &&
				saved.GetLong("copper") is > 0 and <= 10_000_000_000 and var copper && saved.GetLong("base") is > 0 and <= int.MaxValue and var basis &&
				saved.Get<Vector2>("at") is var at && float.IsFinite(at.X) && float.IsFinite(at.Y))
				Rewards.Add(new Reward { Source = source, Copper = copper, BaseCopper = basis, At = at, Persistent = true,
					Heal = Math.Clamp(saved.GetInt("heal"), 0, 1000), Explosive = saved.GetBool("explosive"), Exploded = saved.GetBool("exploded") });
	}
}

public sealed class CombatCoinMarker : GlobalItem
{
	public override bool InstancePerEntity => true;
	// Held stacks keep the reward's effects on the server until any nearby player can take them.
	private const byte Combat = 1, Held = 2, Blood = 4, Explosive = 8;
	private byte _flags;
	private Guid _owner;
	internal static long RetiredUpdatesRefused;
	[ThreadStatic] private static Guid _receivingOwner;
	public override void Load()
	{
		On_Player.GetItem += Take;
		On_MessageBuffer.GetData += Receive;
	}
	public override void Unload()
	{
		On_Player.GetItem -= Take;
		On_MessageBuffer.GetData -= Receive;
	}
	public override bool AppliesToEntity(Item entity, bool lateInstantiation) => entity.type is >= ItemID.CopperCoin and <= ItemID.PlatinumCoin;
	public override void OnSpawn(Item item, IEntitySource source) { if (PerkCoinSystem.CaptureOrMark(item, source)) _flags |= Combat; }
	public override bool CanPickup(Item item, Player player) => (_flags & Held) == 0 && (_owner == Guid.Empty || _owner == NetworkPerkActions.CharacterId(player));
	public override bool CanStackInWorld(Item destination, Item source) =>
		(_flags & Held) == 0 && source.TryGetGlobalItem<CombatCoinMarker>(out var other) && (other._flags & Held) == 0 && other._owner == _owner;
	public override void GrabRange(Item item, Player player, ref int grabRange)
	{
		if ((_flags & Combat) != 0 && player.GetModPlayer<LitePerkPlayer>().Has("ATTRACT_ITEMS")) grabRange = Math.Max(grabRange, 120);
	}
	public override void PostUpdate(Item item)
	{
		if (Main.dedServ) return;
		if ((_flags & Explosive) != 0) Lighting.AddLight(item.Center, 0.85f, 0.30f, 0.10f);
		else if ((_flags & Blood) != 0) Lighting.AddLight(item.Center, 0.48f, 0.05f, 0.07f);
	}
	public override void NetSend(Item item, BinaryWriter writer) { writer.Write(_flags); writer.Write(_owner.ToByteArray()); }
	public override void NetReceive(Item item, BinaryReader reader)
	{
		byte flags = reader.ReadByte(); Guid owner = new(reader.ReadBytes(16));
		_flags = Main.netMode == NetmodeID.Server ? (byte)0 : flags;
		_owner = Main.netMode == NetmodeID.Server ? _receivingOwner : owner;
	}
	public override void SaveData(Item item, TagCompound tag) { if (_owner != Guid.Empty) tag["owner"] = _owner.ToString("N"); }
	public override void LoadData(Item item, TagCompound tag) { _owner = Guid.TryParse(tag.GetString("owner"), out var owner) ? owner : Guid.Empty; }
	internal static Item Reserve(Item item, Player player)
	{
		item.GetGlobalItem<CombatCoinMarker>()._owner = NetworkPerkActions.CharacterId(player);
		return item;
	}
	private static Item Take(On_Player.orig_GetItem original, Player player, int who, Item item, GetItemSettings settings)
	{
		if (!item.TryGetGlobalItem<CombatCoinMarker>(out var marker)) return original(player, who, item, settings);
		Guid owner = marker._owner; byte flags = marker._flags;
		marker._owner = Guid.Empty; marker._flags = 0;
		Item rest = original(player, who, item, settings);
		if (!rest.IsAir && rest.TryGetGlobalItem<CombatCoinMarker>(out var remaining)) { remaining._owner = owner; remaining._flags = flags; }
		return rest;
	}
	private static void Receive(On_MessageBuffer.orig_GetData original, MessageBuffer buffer, int start, int length, out int kind)
	{
		Guid previous = _receivingOwner;
		_receivingOwner = Guid.Empty;
		int receivedSlot = -1;
		try {
			if (Main.netMode == NetmodeID.Server && length >= 3 && buffer.readBuffer[start] is MessageID.SyncItem or MessageID.InstancedItem or MessageID.SyncItemsWithShimmer or MessageID.SyncItemCannotBeTakenByEnemies) {
				int slot = BitConverter.ToInt16(buffer.readBuffer, start + 1);
				if (slot >= 0 && slot < Main.maxItems && Main.item[slot].TryGetGlobalItem<CombatCoinMarker>(out var marker)) {
					if ((marker._flags & Held) != 0 && Main.item[slot].active) {
						kind = buffer.readBuffer[start]; return;
					}
					_receivingOwner = marker._owner;
					receivedSlot = slot;
					if (_receivingOwner != Guid.Empty && (!Main.item[slot].active || _receivingOwner != NetworkPerkActions.CharacterId(Main.player[buffer.whoAmI]))) {
						if (!Main.item[slot].active) RetiredUpdatesRefused++;
						kind = buffer.readBuffer[start]; return;
					}
				}
			}
			original(buffer, start, length, out kind);
			// Vanilla SyncItem resets the server's native reservation to 255 but retains keepTime.
			// A paid remainder must return to FindOwner immediately so its owner can collect it after making room.
			if (_receivingOwner != Guid.Empty && receivedSlot >= 0 && Main.item[receivedSlot] is { active: true, playerIndexTheItemIsReservedFor: 255 } placed)
				placed.keepTime = 0;
		}
		finally { _receivingOwner = previous; }
	}
	internal static Item Mark(Item item) { item.GetGlobalItem<CombatCoinMarker>()._flags |= Combat; return item; }

	internal void Hold(bool blood, bool explosive) =>
		_flags = (byte)(Combat | Held | (blood ? Blood : 0) | (explosive ? Explosive : 0));
	internal void Release() => _flags = Combat;
	internal void SpentExplosion() => _flags &= unchecked((byte)~Explosive);

	internal static bool HeldLoot(Item item) => Has(item, Held);
	internal static bool BloodLoot(Item item) => Has(item, Blood);
	internal static bool ExplosiveLoot(Item item) => Has(item, Explosive);
	private static bool Has(Item item, byte flag) =>
		item != null && item.TryGetGlobalItem<CombatCoinMarker>(out var marker) && (marker._flags & flag) != 0;
}
