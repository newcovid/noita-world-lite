using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Perk requests name inventory positions. Only the connected owner can prepare or acknowledge them.</summary>
internal static class NetworkPerkActions
{
	internal enum BottleAction : byte { Drink = 0, Spray = 1, Scoop = 2 }

	internal readonly record struct BottleUse(int Type, int Prefix, Guid Contents, Guid Container, Guid Epoch,
		byte Frames = 0, Vector2 Aim = default, BottleAction Action = BottleAction.Drink)
	{
		internal bool MatchesItem(Item item) => item.type == Type && item.prefix == Prefix && item.stack == 1 &&
			item.ModItem is NoitaThing bottle &&
			(Action == BottleAction.Drink ? bottle is { IsPotion: true, Info.Drinkable: true } : bottle.IsContainer) &&
			bottle.ContainerIdentity == Container && bottle.OwnershipEpoch == Epoch;
		internal bool Matches(Item item) => MatchesItem(item) && PotionDrink.Fingerprint(((NoitaThing)item.ModItem).Contents) == Contents;
	}

	internal readonly record struct Intent(long Number, byte TokenSlot, Guid Token, byte WandSlot, Guid Wand, uint Revision,
		PerkMaterializedBombs.ThrowCard? Throw = null, BottleUse? Bottle = null, Vector2? ArtifactAim = null, bool SunSeed = false)
	{
		internal void Write(BinaryWriter writer)
		{
			writer.Write(Number);
			writer.Write(TokenSlot);
			writer.Write(Token.ToByteArray());
			writer.Write(WandSlot);
			writer.Write(Wand.ToByteArray());
			writer.Write(Revision);
			writer.Write((byte)(SunSeed ? 6
				: Bottle is { Action: BottleAction.Scoop } ? 7
				: Bottle is { Action: BottleAction.Spray } ? 5
				: ArtifactAim.HasValue ? 4
				: Bottle.HasValue ? 3
				: Throw.HasValue ? 1 : 0));
			if (Throw is { } card) {
				writer.Write(card.Uses); writer.Write(card.Stack); writer.Write(card.Aim.X); writer.Write(card.Aim.Y);
			}
			if (Bottle is { } bottle) {
				writer.Write(bottle.Type); writer.Write(bottle.Prefix); writer.Write(bottle.Contents.ToByteArray());
				writer.Write(bottle.Container.ToByteArray()); writer.Write(bottle.Epoch.ToByteArray());
				if (bottle.Action is BottleAction.Spray or BottleAction.Scoop) {
					writer.Write(bottle.Frames);
					writer.Write(bottle.Aim.X);
					writer.Write(bottle.Aim.Y);
				}
			}
			if (ArtifactAim is { } aim) {
				writer.Write(aim.X); writer.Write(aim.Y);
			}
		}

		internal static Intent Read(BinaryReader reader)
		{
			var value = new Intent(reader.ReadInt64(), reader.ReadByte(), Protocol.Guid(reader), reader.ReadByte(), Protocol.Guid(reader), reader.ReadUInt32());
			byte kind = reader.ReadByte();
			value = kind switch {
				0 => value,
				1 => value with { Throw = new(reader.ReadInt32(), reader.ReadInt32(), new(Protocol.Finite(reader), Protocol.Finite(reader))) },
				3 or 5 or 7 => value with { Bottle = ReadBottle(reader, kind == 7 ? BottleAction.Scoop : kind == 5 ? BottleAction.Spray : BottleAction.Drink) },
				4 or 6 => value with { ArtifactAim = new(Protocol.Finite(reader), Protocol.Finite(reader)), SunSeed = kind == 6 },
				_ => throw new InvalidDataException("perk use kind"),
			};
			if (value.Number <= 0 || value.TokenSlot >= PotionStorageCarrier.InventorySlots || (value.Bottle.HasValue || value.SunSeed) != (value.Token == Guid.Empty) || value.WandSlot == value.TokenSlot ||
				(value.WandSlot == byte.MaxValue ? value.Wand != Guid.Empty || value.Revision != 0 : value.WandSlot >= 50 || value.Wand == Guid.Empty) ||
				value.Throw is { } card && (value.WandSlot != byte.MaxValue || value.TokenSlot >= 10 ||
					card.Uses <= 0 || card.Stack is < 1 or > CardStack.MaxStack ||
					card.Aim.X < -1024 || card.Aim.Y < -1024 || card.Aim.X > Main.maxTilesX * 16 + 1024 || card.Aim.Y > Main.maxTilesY * 16 + 1024) ||
				value.Bottle is { } bottle && (value.WandSlot != byte.MaxValue || bottle.Type <= 0 || bottle.Prefix < 0 ||
					bottle.Contents == Guid.Empty || (bottle.Container == Guid.Empty) != (bottle.Epoch == Guid.Empty) ||
					kind == 5 && (value.TokenSlot >= 10 || bottle.Frames is 0 or > PotionSpray.NetworkBatch) ||
					kind == 7 && (value.TokenSlot >= 10 || bottle.Frames is 0 or > PotionScoop.NetworkBatch)) ||
				value.ArtifactAim.HasValue && (value.WandSlot != byte.MaxValue || value.TokenSlot >= 10))
				throw new InvalidDataException("perk inventory positions");
			return value;
		}

		private static BottleUse ReadBottle(BinaryReader reader, BottleAction action)
		{
			var bottle = new BottleUse(reader.ReadInt32(), reader.ReadInt32(), Protocol.Guid(reader),
				Protocol.Guid(reader), Protocol.Guid(reader), Action: action);
			return action is BottleAction.Spray or BottleAction.Scoop ? bottle with {
				Frames = reader.ReadByte(),
				Aim = new(Protocol.Finite(reader), Protocol.Finite(reader)),
			} : bottle;
		}
	}

	internal sealed record SprayEmission(PotionSpray Plan, Vector2 Origin, Vector2 Direction);
	internal sealed record Prepared(Intent Request, Dictionary<byte, Item> Items, byte[] Reply,
		PotionDrink Drink = null, Item OriginalBottle = null, object Life = null, PerkArtifact.ThrowPlan? Artifact = null,
		SprayEmission Spray = null, PotionScoop Scoop = null);
	private static Intent? _pending;
	private static bool? _saved;
	private static long _issued, _sentAt;
	internal static bool Busy => _pending.HasValue;
	internal static bool BottleBusy => _pending?.Bottle != null;
	internal static Action<Player, byte, Vector2> MovementReceived { get; set; }
	internal static Action<Player, Guid> DiscoveryIdentityReceived { get; set; }
	internal static Action<ushort> FlightReceived { get; set; }

	internal static Guid CharacterId(Player player) => Main.netMode == NetmodeID.Server
		? NetworkSession.Peers.GetValueOrDefault(player.whoAmI)?.PerkCharacter ?? Guid.Empty
		: player.GetModPlayer<PerkCharacterIdentity>().Id;

	internal static void SendDiscoveryIdentity(Guid id)
	{
		if (NetworkSession.Ready && id != Guid.Empty)
			NetworkSession.Send(NetworkSession.Client, PacketKind.PerkCharacter, writer => writer.Write(id.ToByteArray()));
	}

	internal static void ReceiveCharacter(NetworkPeer peer, BinaryReader reader)
	{
		Guid id = Protocol.Guid(reader);
		Protocol.End(reader);
		if (id == Guid.Empty || peer.PerkCharacter != Guid.Empty && peer.PerkCharacter != id ||
			NetworkSession.Peers.Values.Any(other => other != peer && other.PerkCharacter == id))
			throw new InvalidDataException("perk character identity");
		if (peer.PerkCharacter == id) return;
		peer.PerkCharacter = id;
		DiscoveryIdentityReceived?.Invoke(Main.player[peer.Guard.Sender], id);
	}

	internal static void SendFlight(Player player, ushort amount)
	{
		if (Main.netMode == NetmodeID.SinglePlayer) FlightReceived?.Invoke(amount);
		else if (Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer))
			NetworkSession.Send(peer, PacketKind.PerkFlight, writer => writer.Write(amount));
	}

	internal static void ReceiveFlight(BinaryReader reader)
	{
		ushort amount = reader.ReadUInt16();
		Protocol.End(reader);
		FlightReceived?.Invoke(amount);
	}

	internal static void Clear()
	{
		_pending = null;
		_saved = null;
		_issued = 0;
		NoitaWorld.Content.UI.WandCraftInput.Clear();
	}

	internal static void SendMovement(byte action, Vector2 aim)
	{
		if (Main.netMode == NetmodeID.SinglePlayer) {
			MovementReceived?.Invoke(Main.LocalPlayer, action, aim);
			return;
		}
		if (!NetworkSession.Ready || Main.netMode != NetmodeID.MultiplayerClient) return;
		NetworkSession.Send(NetworkSession.Client, PacketKind.PerkMotion, writer => {
			writer.Write(action); writer.Write(aim.X); writer.Write(aim.Y);
		});
	}

	internal static void ReceiveMovement(NetworkPeer peer, BinaryReader reader)
	{
		byte action = reader.ReadByte();
		var aim = new Vector2(reader.ReadSingle(), reader.ReadSingle());
		Protocol.End(reader);
		if (action is not (LitePerkMovement.KickAction or LitePerkMovement.HoverHeld or LitePerkMovement.HoverReleased
				or LitePerkMovement.EatHeld or LitePerkMovement.EatReleased) ||
			!float.IsFinite(aim.X) || !float.IsFinite(aim.Y) ||
			aim.X < -1024 || aim.Y < -1024 || aim.X > Main.maxTilesX * 16 + 1024 || aim.Y > Main.maxTilesY * 16 + 1024)
			throw new InvalidDataException("perk motion");
		Player player = Main.player[peer.Guard.Sender];
		if (player.active && !player.dead &&
			(action is LitePerkMovement.HoverReleased or LitePerkMovement.EatReleased || WorldReplication.InteractionReady(peer)))
			MovementReceived?.Invoke(player, action, aim);
	}

	internal static void SendKickPose(Player player, byte pose)
	{
		if (Main.netMode != NetmodeID.Server) return;
		foreach (var peer in NetworkSession.Peers.Values) {
			if (!peer.Guard.Ready) continue;
			NetworkSession.Send(peer, PacketKind.KickPose, writer => {
				writer.Write((byte)player.whoAmI);
				writer.Write(pose);
			});
		}
	}

	internal static void ReceiveKickPose(BinaryReader reader)
	{
		int slot = reader.ReadByte();
		byte pose = reader.ReadByte();
		Protocol.End(reader);
		if (slot >= Main.maxPlayers || pose > 7) throw new InvalidDataException("kick pose");
		if (Main.player[slot] is { active: true, dead: false } player)
			player.GetModPlayer<LitePerkMovement>().ShowKick(pose);
	}

	internal static bool Begin(Player player, int tokenSlot, int wandSlot = byte.MaxValue)
	{
		if (tokenSlot is < 0 or >= 50 || wandSlot != byte.MaxValue && (wandSlot is < 0 or >= 50 || wandSlot == tokenSlot) ||
			player.inventory[tokenSlot].ModItem is not LitePerkItem token)
			return false;
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (!LitePerkUse.TryPlan(player, (byte)tokenSlot, (byte)wandSlot, out var plan)) return false;
			var local = new Intent(0, (byte)tokenSlot, token.Identity, (byte)wandSlot, Guid.Empty, 0);
			Apply(player, local, plan);
			LitePerkUse.Complete(player, token.Route.Id, token.Type, local.WandSlot, plan);
			Recipe.FindRecipes(canDelayCheck: true);
			return true;
		}
		if (!NetworkSession.Ready || Busy || NetworkSpellMoves.Busy || Main.gameMenu || player.dead ||
			!SpellMoveCheckpoint.Available(player)) return false;
		var wand = wandSlot < 50 ? player.inventory[wandSlot].ModItem as NoitaWand : null;
		if (wandSlot < 50 && wand == null) return false;
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		_pending = new(_issued, (byte)tokenSlot, token.Identity, (byte)wandSlot, wand?.NetworkId ?? Guid.Empty, wand?.NetworkRevision ?? 0);
		NetworkSpellMoves.SyncBackpack(player);
		Send();
		return true;
	}

	internal static bool BeginThrow(Player player, Vector2 aim)
	{
		int slot = player.selectedItem;
		if (!PerkMaterializedBombs.CanThrow(player)) return false;
		var spell = (SpellItem)player.inventory[slot].ModItem;
		var card = new PerkMaterializedBombs.ThrowCard(spell.UsesRemaining, spell.Item.stack, aim);
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (!PerkMaterializedBombs.TryPlan(player, (byte)slot, card, out var changes)) return false;
			foreach (var (position, item) in changes) player.inventory[position] = item;
			player.GetModPlayer<PerkMaterializedBombs>().Throw(spell.Action.Id, aim);
			Recipe.FindRecipes(canDelayCheck: true);
			return true;
		}
		if (!NetworkSession.Ready || Busy || NetworkSpellMoves.Busy || Main.gameMenu || player.dead ||
			!SpellMoveCheckpoint.Available(player)) return false;
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		_pending = new(_issued, (byte)slot, spell.CardId, byte.MaxValue, Guid.Empty, 0, card);
		NetworkSpellMoves.SyncBackpack(player);
		Send();
		return true;
	}

	internal static bool BeginArtifactThrow(Player player, LitePerkItem stone, Vector2 aim)
	{
		int slot = player.selectedItem;
		if (slot is < 0 or >= 10 || stone.Identity == Guid.Empty || !NetworkSession.Ready || Busy ||
			NetworkSpellMoves.Busy || Main.gameMenu || player.dead ||
			!SpellMoveCheckpoint.Available(player)) return false;
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		_pending = new(_issued, (byte)slot, stone.Identity, byte.MaxValue, Guid.Empty, 0, ArtifactAim: aim);
		NetMessage.SendData(MessageID.PlayerControls, number: player.whoAmI);
		NetworkSpellMoves.SyncBackpack(player);
		Send();
		return true;
	}

	internal static void BeginSunSeedThrow(Player player, Vector2 aim)
	{
		if (!NetworkPotionThrow.CanBegin(player) || !SpellMoveCheckpoint.Available(player) ||
			!float.IsFinite(aim.X) || !float.IsFinite(aim.Y))
			return;
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		_pending = new(_issued, (byte)player.selectedItem, Guid.Empty, byte.MaxValue, Guid.Empty, 0, ArtifactAim: aim, SunSeed: true);
		NetMessage.SendData(MessageID.PlayerControls, number: player.whoAmI);
		NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: player.selectedItem);
		Send();
	}

	internal static void BeginBottle(Player player, int slot, NoitaThing bottle)
	{
		if (!NetworkSession.Ready || Busy || NetworkPotionThrow.Busy || NetworkSpellMoves.Busy || Main.gameMenu ||
			!player.GetModPlayer<LitePerkDiet>().CanDrinkBottle(slot, bottle) || !SpellMoveCheckpoint.Available(player)) return;
		if (PotionDrink.Plan(bottle.Contents, Matter.Id) == null) {
			LitePerkDiet.PlayEmptyBottle(player, bottle);
			return;
		}
		BeginBottleTransaction(player, slot, bottle);
	}

	internal static void BeginSpray(Player player, NoitaThing bottle, byte frames, Vector2 aim)
	{
		if (!NetworkPotionThrow.CanBegin(player) || !SpellMoveCheckpoint.Available(player) ||
			HeldThingInput.Plan(bottle, frames) == null || !float.IsFinite(aim.X) || !float.IsFinite(aim.Y))
			return;
		NetMessage.SendData(MessageID.PlayerControls, number: player.whoAmI);
		BeginBottleTransaction(player, player.selectedItem, bottle, frames, aim, BottleAction.Spray);
	}

	internal static void BeginScoop(Player player, NoitaThing bottle, byte frames, Vector2 aim)
	{
		if (!NetworkPotionThrow.CanBegin(player) || !SpellMoveCheckpoint.Available(player) ||
			frames is 0 or > PotionScoop.NetworkBatch ||
			PotionScoop.RemainingCapacity(bottle.Contents, bottle.Info.PotionCapacity) <= 0 ||
			!float.IsFinite(aim.X) || !float.IsFinite(aim.Y))
			return;
		NetMessage.SendData(MessageID.PlayerControls, number: player.whoAmI);
		BeginBottleTransaction(player, player.selectedItem, bottle, frames, aim, BottleAction.Scoop);
	}

	private static void BeginBottleTransaction(Player player, int slot, NoitaThing bottle, byte frames = 0, Vector2 aim = default, BottleAction action = BottleAction.Drink)
	{
		_issued = checked(Math.Max(_issued, player.GetModPlayer<CharacterFormat>().SpellMoveNumber) + 1);
		_pending = new(_issued, (byte)slot, Guid.Empty, byte.MaxValue, Guid.Empty, 0,
			Bottle: new(bottle.Type, bottle.Item.prefix, PotionDrink.Fingerprint(bottle.Contents), bottle.ContainerIdentity,
				bottle.OwnershipEpoch, frames, aim, action));
		if (action is BottleAction.Spray or BottleAction.Scoop)
			NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: slot);
		else
			NetworkSpellMoves.SyncBackpack(player);
		Send();
	}

	private static void Send()
	{
		if (_pending is not { } request) return;
		_sentAt = Environment.TickCount64;
		if (_saved is bool saved)
			NetworkSession.Send(NetworkSession.Client, PacketKind.PerkUseFinish, writer => { writer.Write(request.Number); writer.Write(saved); });
		else NetworkSession.Send(NetworkSession.Client, PacketKind.PerkUse, request.Write);
	}

	internal static void Update()
	{
		if (Busy && NetworkSession.Ready && !Main.gameMenu && Environment.TickCount64 - _sentAt >= 1500) Send();
	}

	private static bool Matches(Player player, Intent request, Dictionary<byte, Item> changes = null) =>
		(request.SunSeed ? player.inventory[request.TokenSlot] is { stack: 1, ModItem: NoitaThing { IsSunSeed: true } } :
			request.Bottle is { } bottle ? bottle.Matches(player.inventory[request.TokenSlot]) :
		request.Throw is { } card
			? player.inventory[request.TokenSlot].ModItem is SpellItem spell && spell.CardId == request.Token &&
				spell.UsesRemaining == card.Uses && spell.Item.stack == card.Stack
			: player.inventory[request.TokenSlot].ModItem is LitePerkItem token && token.Identity == request.Token && token.Item.stack == 1) &&
		(request.WandSlot == byte.MaxValue || player.inventory[request.WandSlot].ModItem is NoitaWand wand &&
			wand.NetworkId == request.Wand && wand.NetworkRevision == request.Revision) &&
		(changes == null || changes.Keys.All(slot => slot == request.TokenSlot || slot == request.WandSlot || player.inventory[slot].IsAir));

	internal static void Prepare(NetworkPeer peer, BinaryReader reader)
	{
		var request = Intent.Read(reader);
		Protocol.End(reader);
		void Apply()
		{
			if (request.Bottle.HasValue || request.ArtifactAim.HasValue) {
				lock (Main.player[peer.Guard.Sender]) Prepare(peer, request);
			}
			else Prepare(peer, request);
		}
		if ((request.Bottle.HasValue || request.ArtifactAim.HasValue) && !Program.IsMainThread)
			NetworkSession.QueuePeerAction(peer, Apply);
		else Apply();
	}

	private static void Prepare(NetworkPeer peer, Intent request)
	{
		if (peer.PerkUsePrepared is { } pending && pending.Request == request) {
			NetworkSession.Send(peer, PacketKind.PerkUseResult, writer => writer.Write(pending.Reply));
			return;
		}
		if (request.Number <= peer.PerkUseSeen || peer.PerkUsePrepared != null || peer.SpellMovePrepared.HasValue) {
			Reply(peer, request.Number, null);
			return;
		}
		peer.PerkUseSeen = request.Number;
		Player player = Main.player[peer.Guard.Sender];
		NetworkWands.Reconcile(player);
		bool unique = request.Bottle.HasValue || request.SunSeed || NetworkSession.Peers.Keys.SelectMany(id => Main.player[id].inventory)
			.Count(item => request.Throw.HasValue
				? item.ModItem is SpellItem spell && spell.CardId == request.Token
				: item.ModItem is LitePerkItem token && token.Identity == request.Token) == 1 &&
			(request.Wand == Guid.Empty || NetworkSession.Peers.Keys.SelectMany(id => Main.player[id].inventory)
				.Count(item => item.ModItem is NoitaWand wand && wand.NetworkId == request.Wand) == 1);
		if (!player.active || player.dead || player.shimmering || !WorldReplication.InteractionReady(peer) ||
			NetworkPotionThrow.Locked(player.whoAmI, request.TokenSlot) ||
			request.Bottle.HasValue && NetworkManagedPotionThrow.LocksServerSlot(player, request.TokenSlot) ||
			!Matches(player, request) || !unique ||
			!TryPlan(player, request, out var changes, out var drink, out var artifact, out var spray, out var scoop)) {
			Reply(peer, request.Number, null);
			return;
		}
		byte[] reply = EncodeReply(request.Number, changes);
		if (reply.Length > Protocol.MaxBody) {
			PotionScoopWorld.Restore(scoop);
			Reply(peer, request.Number, null);
			return;
		}
		peer.PerkUsePrepared = new(request, changes, reply, drink, request.Bottle.HasValue ? player.inventory[request.TokenSlot] : null,
			drink == null ? null : player.GetModPlayer<MatterContactPlayer>().Life, artifact, spray, scoop);
		NetworkSession.Send(peer, PacketKind.PerkUseResult, writer => writer.Write(reply));
	}

	private static bool TryPlan(Player player, Intent request, out Dictionary<byte, Item> changes, out PotionDrink drink,
		out PerkArtifact.ThrowPlan? artifact, out SprayEmission spray, out PotionScoop scoop)
	{
		drink = null;
		artifact = null;
		spray = null;
		scoop = null;
		if (request.ArtifactAim is { } aim) {
			changes = null;
			if (request.SunSeed) {
				if (player.selectedItem != request.TokenSlot || !HeldThingInput.CanAct(player) || TWorld.Instance == null ||
					!float.IsFinite(Vector2.DistanceSquared(player.Center, aim)))
					return false;
			}
			else {
				if (!PerkArtifact.PlanThrow(player, request.TokenSlot, aim, out var plan)) return false;
				artifact = plan;
			}
			changes = new() { [request.TokenSlot] = new Item() };
			return true;
		}
		if (request.Bottle is { } bottle) {
			changes = null;
			Item original = player.inventory[request.TokenSlot];
			if (bottle.Action == BottleAction.Scoop) {
				if (request.TokenSlot != player.selectedItem || !HeldThingInput.CanAct(player) ||
					original.ModItem is not NoitaThing thing || !thing.IsContainer ||
					PotionScoopWorld.TryScoop(player, thing, bottle.Frames, bottle.Aim, consume: true) is not { } scooped)
					return false;
				Item filled = original.Clone();
				((NoitaThing)filled.ModItem).ReplacePotionContents(scooped);
				scoop = scooped;
				changes = new() { [request.TokenSlot] = filled };
				return true;
			}
			if (bottle.Action == BottleAction.Spray) {
				if (request.TokenSlot != player.selectedItem || !HeldThingInput.CanAct(player) ||
					original.ModItem is not NoitaThing thing || HeldThingInput.Plan(thing, bottle.Frames) is not { } plan ||
					!PotionSprayWorld.TryGetOrigin(player, bottle.Aim, out var origin, out var direction))
					return false;
				Item remainder = original.Clone();
				((NoitaThing)remainder.ModItem).ReplacePotionContents(plan);
				spray = new(plan, origin, direction);
				changes = new() { [request.TokenSlot] = remainder };
				return true;
			}
			if (!player.GetModPlayer<LitePerkDiet>().TryPlanBottle(request.TokenSlot, out drink)) return false;
			Item drinkRemainder = original.Clone();
			((NoitaThing)drinkRemainder.ModItem).ReplacePotionContents(drink);
			changes = new() { [request.TokenSlot] = drinkRemainder };
			return true;
		}
		return request.Throw is { } card
			? PerkMaterializedBombs.TryPlan(player, request.TokenSlot, card, out changes)
			: LitePerkUse.TryPlan(player, request.TokenSlot, request.WandSlot, out changes);
	}

	private static void Reply(NetworkPeer peer, long number, Dictionary<byte, Item> changes) =>
		NetworkSession.Send(peer, PacketKind.PerkUseResult, writer => writer.Write(EncodeReply(number, changes)));

	private static byte[] EncodeReply(long number, Dictionary<byte, Item> changes)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(number);
		writer.Write((byte)(changes?.Count ?? 0));
		if (changes != null)
			foreach (var (slot, item) in changes) {
				writer.Write(slot);
				TagIO.Write(ItemIO.Save(item), writer);
			}
		return stream.ToArray();
	}

	internal static void Result(NetworkPeer peer, BinaryReader reader)
	{
		long number = reader.ReadInt64();
		int count = reader.ReadByte();
		if (count > 50) throw new InvalidDataException("perk change limit");
		Dictionary<byte, Item> changes = new();
		for (int i = 0; i < count; i++) {
			byte slot = reader.ReadByte();
			if (slot >= 50 || !changes.TryAdd(slot, ItemIO.Load(TagIO.Read(reader))))
				throw new InvalidDataException("perk change slot");
		}
		Protocol.End(reader);
		if ((BottleBusy || _pending?.ArtifactAim != null) && !Program.IsMainThread)
			NetworkSession.QueueClientAction(peer, () => ApplyResult(number, changes));
		else ApplyResult(number, changes);
	}

	private static void ApplyResult(long number, Dictionary<byte, Item> changes)
	{
		int count = changes.Count;
		if (_pending is not { } request || request.Number != number || _saved.HasValue) return;
		if (count == 0) { _pending = null; return; }
		if (!changes.ContainsKey(request.TokenSlot) || request.WandSlot < 50 &&
			(!changes.TryGetValue(request.WandSlot, out var changed) || changed.ModItem is not NoitaWand wand ||
			wand.NetworkId != request.Wand || wand.NetworkRevision != Protocol.Next(request.Revision)) ||
			request.Bottle is { } bottle && (count != 1 || !bottle.MatchesItem(changes[request.TokenSlot])) ||
			request.ArtifactAim.HasValue && (count != 1 || !changes[request.TokenSlot].IsAir))
			throw new InvalidDataException("perk change identity");
		Player player = Main.LocalPlayer;
		lock (player)
			_saved = !Main.gameMenu && !player.dead && SpellMoveCheckpoint.Available(player) &&
				Matches(player, request, changes) && MatchesBottleRemainder(player, request, changes) && Save(player, request, changes);
		Send();
		if (_saved == true) Recipe.FindRecipes(canDelayCheck: true);
	}

	private static bool MatchesBottleRemainder(Player player, Intent request, Dictionary<byte, Item> changes)
	{
		if (request.Bottle is not { } bottle) return true;
		if (changes.Count != 1 || !changes.TryGetValue(request.TokenSlot, out var remainder) || !bottle.MatchesItem(remainder)) return false;
		var before = (NoitaThing)player.inventory[request.TokenSlot].ModItem;
		var after = (NoitaThing)remainder.ModItem;
		if (bottle.Action == BottleAction.Scoop) {
			return MatterSystem.Rules is { } rules &&
				PotionScoop.IsValidClientDelta(before.Contents, after.Contents, before.Info.PotionCapacity,
					PotionScoopWorld.MaxCells(before.Info, bottle.Frames), rules.Table, before.Info.SuckMaterialType);
		}
		var expected = bottle.Action == BottleAction.Spray ? HeldThingInput.Plan(before, bottle.Frames)?.Remaining :
			PotionDrink.Plan(before.Contents, Matter.Id)?.Remaining;
		return expected != null && PotionDrink.Fingerprint(after.Contents) == PotionDrink.Fingerprint(expected);
	}

	private static bool Save(Player player, Intent request, Dictionary<byte, Item> changes)
	{
		var character = player.GetModPlayer<CharacterFormat>();
		long before = character.SpellMoveNumber;
		var inventory = changes.Keys.ToDictionary(slot => slot, slot => player.inventory[slot].Clone());
		Action undo = Apply(player, request, changes);
		if (request.Bottle is { Action: BottleAction.Drink }) ((NoitaThing)player.inventory[request.TokenSlot].ModItem).PendingPotionDrink = request.Number;
		character.SpellMoveNumber = request.Number;
		if (SpellMoveCheckpoint.Save()) return true;
		undo?.Invoke();
		foreach (var (slot, item) in inventory) player.inventory[slot] = item;
		character.SpellMoveNumber = before;
		return false;
	}

	private static Action Apply(Player player, Intent request, Dictionary<byte, Item> changes)
	{
		if (request.Throw.HasValue || request.Bottle.HasValue || request.ArtifactAim.HasValue) {
			foreach (var (slot, after) in changes) player.inventory[slot] = after.Clone();
			return null;
		}
		string id = ((LitePerkItem)player.inventory[request.TokenSlot].ModItem).Route.Id;
		foreach (var (slot, after) in changes) {
			if (slot == request.WandSlot && player.inventory[slot].ModItem is NoitaWand current && after.ModItem is NoitaWand crafted) {
				// Keep the authority's runtime instance and elapsed timers with the old wand identity.
				current.State.Stats = crafted.State.Stats.Clone();
				current.State.Slots = NoitaWand.CloneState(crafted.State).Slots;
				current.State.Mana = Math.Min(current.State.Mana, current.State.Stats.ManaMax);
				current.PerkUpgrades = crafted.PerkUpgrades;
				current.Edited = crafted.Edited;
				current.NetworkRevision = crafted.NetworkRevision;
				current.State.MarkDirty();
			}
			else player.inventory[slot] = after.Clone();
		}
		return LitePerkUse.ApplyPersonal(player, id, request.Token);
	}

	internal static bool Locked(int sender, int slot) => slot is >= 0 and < 50 &&
		NetworkSession.Peers.TryGetValue(sender, out var peer) && peer.PerkUsePrepared?.Items.ContainsKey((byte)slot) == true;

	internal static void Finish(NetworkPeer peer, BinaryReader reader)
	{
		long number = reader.ReadInt64();
		bool saved = reader.ReadBoolean();
		Protocol.End(reader);
		bool locked = peer.PerkUsePrepared?.Request is { } pending && (pending.Bottle.HasValue || pending.ArtifactAim.HasValue);
		void Apply()
		{
			if (locked) {
				lock (Main.player[peer.Guard.Sender]) Finish(peer, number, saved);
			}
			else Finish(peer, number, saved);
		}
		if (peer.PerkUsePrepared?.Request is { } request &&
			(request.Bottle.HasValue || request.ArtifactAim.HasValue) && !Program.IsMainThread)
			NetworkSession.QueuePeerAction(peer, Apply);
		else Apply();
	}

	internal static void Disconnected(NetworkPeer peer)
	{
		if (peer?.PerkUsePrepared?.Scoop is { } scoop) {
			peer.PerkUsePrepared = null;
			PotionScoopWorld.Restore(scoop);
		}
	}

	private static void Finish(NetworkPeer peer, long number, bool saved)
	{
		if (peer.PerkUsePrepared is not { } pending || pending.Request.Number != number) {
			if (peer.PerkUseFinished == number && number > 0) SendFinished(peer, number);
			return;
		}
		bool bottle = pending.Request.Bottle.HasValue;
		if (!bottle) peer.PerkUsePrepared = null;
		Player player = Main.player[peer.Guard.Sender];
		bool drank = false;
		if (saved) {
			if (!Matches(player, pending.Request, pending.Items)) {
				peer.PerkUsePrepared = null;
				PotionScoopWorld.Restore(pending.Scoop);
				throw new InvalidDataException("perk changed while reserved");
			}
			Item consumed = player.inventory[pending.Request.TokenSlot];
			if (bottle && !ReferenceEquals(consumed, pending.OriginalBottle)) {
				peer.PerkUsePrepared = null;
				PotionScoopWorld.Restore(pending.Scoop);
				throw new InvalidDataException("potion changed while reserved");
			}
			Apply(player, pending.Request, pending.Items);
			if (pending.Scoop != null) {
				drank = true;
			}
			else if (pending.Spray is { } spray) {
				PotionSprayWorld.Emit(player, ((NoitaThing)consumed.ModItem).Info, spray.Plan, spray.Origin, spray.Direction);
				drank = true;
			}
			else if (bottle) {
				if (player.active && !player.dead && !player.ghost && ReferenceEquals(player.GetModPlayer<MatterContactPlayer>().Life, pending.Life))
					drank = player.GetModPlayer<LitePerkDiet>().CommitBottle(pending.Drink);
			}
			else if (pending.Request.Throw is { } card)
				player.GetModPlayer<PerkMaterializedBombs>().Throw(((SpellItem)consumed.ModItem).Action.Id, card.Aim);
			else if (pending.Request.SunSeed && pending.Request.ArtifactAim is { } aim &&
				Pickups.ThrowCommittedSunSeed(player, (NoitaThing)consumed.ModItem, aim))
				Ledger.Retire("sun seed returned", consumed.type);
			else if (pending.Artifact is { } artifact)
				PerkArtifact.CommitThrow(player, consumed, artifact);
			else if (consumed.ModItem is LitePerkItem token)
				LitePerkUse.Complete(player, token.Route.Id, token.Type, pending.Request.WandSlot, pending.Items);
			if (pending.Request.WandSlot < 50 && player.inventory[pending.Request.WandSlot].ModItem is NoitaWand wand)
				NetworkWands.UpdateRevision(wand);
			foreach (byte slot in pending.Items.Keys)
				NetMessage.SendData(MessageID.SyncEquipment, -1, player.whoAmI, null, player.whoAmI, slot);
		}
		else if (pending.Scoop != null) {
			peer.PerkUsePrepared = null;
			PotionScoopWorld.Restore(pending.Scoop);
		}
		peer.PerkUseFinished = number;
		peer.PerkUseBottleCommitted = bottle ? drank : null;
		if (bottle) peer.PerkUsePrepared = null;
		SendFinished(peer, number);
		NetworkWands.ApplyDeferredRefresh(peer);
	}

	private static void SendFinished(NetworkPeer peer, long number) =>
		NetworkSession.Send(peer, PacketKind.PerkUseFinished, writer => {
			writer.Write(number);
			if (peer.PerkUseBottleCommitted is { } committed) writer.Write(committed);
		});

	internal static void Finished(NetworkPeer peer, BinaryReader reader)
	{
		long number = reader.ReadInt64();
		bool? drank = reader.BaseStream.Position < reader.BaseStream.Length ? reader.ReadBoolean() : null;
		Protocol.End(reader);
		if (drank.HasValue && !Program.IsMainThread)
			NetworkSession.QueueClientAction(peer, () => ApplyFinished(number, drank));
		else ApplyFinished(number, drank);
	}

	private static void ApplyFinished(long number, bool? drank)
	{
		if (_pending is not { } request || request.Number != number || !_saved.HasValue) return;
		if (request.Bottle.HasValue != drank.HasValue) throw new InvalidDataException("potion drink receipt");
		if (request.Bottle is { Action: BottleAction.Drink }) {
			var bottle = Main.LocalPlayer.inventory.Select(static item => item.ModItem).Append(Main.mouseItem.ModItem)
				.OfType<NoitaThing>().FirstOrDefault(item => item.PendingPotionDrink == number);
			if (bottle != null) {
				bottle.PendingPotionDrink = 0;
				if (drank == true && _saved == true) bottle.MarkPotionDrunk(unchecked(Main.GameUpdateCount + 1));
			}
		}
		_pending = null;
		_saved = null;
	}
}
