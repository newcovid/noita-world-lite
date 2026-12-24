using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>
/// The Noita areas keep what is in them, as Noita's streamed world does: what the replay put there (creatures,
/// props, loot lying on the ground) is stashed when no player is near and comes back when one returns, and the
/// world save keeps it too. Live Noita things stay around the players, however much of the world has been explored.
/// Only world-born things are kept: a creature a spell summoned, or an item a player dropped, follows Terraria's
/// own rules. Rigid bodies are kept as they are, as Noita's chunk save keeps them (<see cref="BodyKeep"/>): a
/// blasted prop with the pixels it has left, a wreck and every loose piece (cut off a body, or collapsed ground) as
/// pieces.
/// </summary>
public static class NoitaPersistence
{
	/// <summary>Stash beyond this (tiles from every player): wider than the replay's range, so nothing flickers at the edge.</summary>
	public const int KeepX = NoitaSpawnReplay.RangeX + 50, KeepY = NoitaSpawnReplay.RangeY + 40;

	private static readonly HashSet<int> WorldBorn = new();

	/// <summary>Loot stashed off the ground: where it lay (world pixels) and the item, saved whole (an edited wand stays edited).</summary>
	public static readonly List<(Vector2 at, TagCompound item)> GroundItems = new();

	/// <summary>Loose pieces stashed off the world, or loaded with it (<see cref="BodyKeep.Piece"/>).</summary>
	public static readonly List<BodyKeep.Piece> Pieces = new();

	/// <summary>Counts for the tests. A stashed entity is a stash call, or a wreck (also counted in <see cref="StashedWrecks"/>) kept as its pieces.</summary>
	public static int StashedEntities, StashedWrecks, StashedItems, RestoredItems, RestoredEntities, StashedPieces, RestoredPieces;

	public static void MarkWorldBorn(NoitaEntity e)
	{
		if (e != null)
			WorldBorn.Add(e.Id);
	}

	public static bool IsWorldBorn(NoitaEntity e) => e != null && WorldBorn.Contains(e.Id);

	public static int WorldBornAlive => TWorld.Instance == null ? 0 : WorldBorn.Count(id => TWorld.Instance.Get(id) != null);

	public static void Clear()
	{
		InventoryKeep.ClearRuntime();
		CameraBodies.ResetRuntime();
		WorldBorn.Clear();
		GroundItems.Clear();
		Pieces.Clear();
		StashedEntities = StashedWrecks = StashedItems = RestoredItems = RestoredEntities = StashedPieces = RestoredPieces = 0;
	}

	private static bool Near(Vector2 worldPos, int rangeX, int rangeY)
	{
		foreach (Player p in Main.ActivePlayers)
			if (Math.Abs(worldPos.X - p.Center.X) <= rangeX * 16 && Math.Abs(worldPos.Y - p.Center.Y) <= rangeY * 16)
				return true;
		return false;
	}

	/// <summary>Stashes what no player is near, and puts stashed loot back where a player is (the replay brings entities back).</summary>
	public static void Sweep()
	{
		TWorld w = TWorld.Instance;
		if (w == null)
			return;
		foreach (int id in WorldBorn.ToArray()) {
			NoitaEntity e = w.Get(id);
			if (e == null || e.Parent != null || string.IsNullOrEmpty(e.FilePath)) {
				WorldBorn.Remove(id); // gone, picked up, attached, or not reloadable
				continue;
			}
			if (e.First("StreamingKeepAliveComponent") != null)
				continue;
			if (Explosion.CaptureCrateDeath(e, out _, out _) || NaturalPropState.AwaitingCleanup(e))
				continue; // Keep the dying instance for its next update, which spends the death inventory.
			if (Near(new Vector2(e.X, e.Y) * NoitaScale.Px, KeepX, KeepY))
				continue;
			if (ElectricBoxLive.Owns(e) && !e.DeathSent) {
				if (!ElectricBoxState.TryCapture(e, out var saved)) continue;
				NoitaSpawns.Calls.Add(saved);
				NoitaSpawnReplay.Bucket(NoitaSpawns.Calls.Count - 1);
				w.Unload(e);
				WorldBorn.Remove(id);
				StashedEntities++;
				continue;
			}
			if (ElectricBoxLive.Owns(e)) continue;
			if (BodyDamage.IsWreck(e)) {
				Pieces.AddRange(BodyKeep.WreckPieces(e));
				w.Unload(e);
				WorldBorn.Remove(id);
				StashedEntities++;
				StashedWrecks++;
				continue;
			}
			if (e.DeathSent || e.Dying || e.First<MortalBehaviour>() is { Dead: true })
				continue;
			NoitaSpawns.AddStash(e.FilePath, (int)e.X, (int)e.Y, Carried(e), CaptureBody(e), Cells.Stains.Capture(e), InventoryKeep.Capture(e),
				identity: e.PersistentId, prop: NaturalPropState.Capture(e));
			if (e is NpcProxy cp && cp.Npc.active) {
				cp.Retired = true;
				cp.Npc.active = false;
				if (Main.netMode == NetmodeID.Server)
					NetMessage.SendData(MessageID.SyncNPC, number: cp.Npc.whoAmI);
			}
			w.Unload(e);
			WorldBorn.Remove(id);
			StashedEntities++;
		}
		for (int i = 0; i < Main.maxItems; i++) {
			Item it = Main.item[i];
			if (!it.active || it.IsAir || !it.TryGetGlobalItem(out NoitaLoot loot) || !loot.FromWorld || Near(it.Center, KeepX, KeepY))
				continue;
			GroundItems.Add((it.Center, ItemIO.Save(it)));
			Ledger.Retire("loot stash", it.type, it.stack); // out of the world until a player comes near: in again below
			if (Main.netMode == NetmodeID.Server) {
				// The server's cooldown rejects in-flight SyncItem and reserves the slot during normal allocation.
				// Unlike NPC.DropItemInstanced, stashing must also remove the clients' copies: release ownership,
				// then send the air SyncItem below. The cooldown alone does not retire a client world item.
				it.playerIndexTheItemIsReservedFor = 255;
				NetMessage.SendData(MessageID.ItemOwner, number: i);
				Main.timeItemSlotCannotBeReusedFor[i] = 54000;
			}
			it.TurnToAir();
			it.active = false;
			if (Main.netMode == NetmodeID.Server)
				NetMessage.SendData(MessageID.SyncItem, -1, -1, null, i);
			StashedItems++;
		}
		foreach (NoitaEntity e in w.Live.ToArray())
			if (e.Alive && e.Parent == null && e.First<FallingGround>() is { } piece && !Near(new Vector2(e.X, e.Y) * NoitaScale.Px, KeepX, KeepY)) {
				Pieces.Add(BodyKeep.Of(e, piece));
				w.Unload(e);
				StashedPieces++;
			}
		for (int k = Pieces.Count - 1; k >= 0; k--) {
			if (!Near(new Vector2(Pieces[k].X, Pieces[k].Y) * NoitaScale.Px, NoitaSpawnReplay.RangeX, NoitaSpawnReplay.RangeY))
				continue;
			BodyKeep.Restore(w, Pieces[k]);
			Pieces.RemoveAt(k);
			RestoredPieces++;
		}
		for (int k = GroundItems.Count - 1; k >= 0; k--) {
			var (at, tag) = GroundItems[k];
			if (!Near(at, NoitaSpawnReplay.RangeX, NoitaSpawnReplay.RangeY))
				continue;
			if (tag.GetCompound("data").ContainsKey("groundDrop") && !Ledger.HasRoomForDrops(1)) continue;
			GroundItems.RemoveAt(k);
			Item it = ItemIO.Load(tag);
			if (it.IsAir)
				continue;
			MarkLoot(it);
			Progression.Drop(new EntitySource_WorldGen(), at, it, "loot stash", still: true);
			RestoredItems++;
		}
	}

	/// <summary>
	/// The coins (copper) a creature carries: in Expert and Master, Terraria's enemies take coins they touch off the ground
	/// (NPC.extraValue) and drop them when they die. The stash keeps them with the creature.
	/// </summary>
	public static int Carried(NoitaEntity e) => e is NpcProxy { Npc.active: true } np ? Math.Max(0, np.Npc.extraValue) : 0;

	/// <summary>A stashed creature back in the world: the coins it carried go back to it.</summary>
	public static void GiveBack(NoitaEntity e, int money)
	{
		if (money > 0 && e is NpcProxy { Npc.active: true } np) {
			np.Npc.extraValue += money;
			np.Npc.netUpdate = true;
		}
	}

	/// <summary>Loot the world put on the ground: kept by the stash until a player picks it up.</summary>
	public static Item MarkLoot(Item item)
	{
		if (item != null && item.TryGetGlobalItem(out NoitaLoot loot))
			loot.FromWorld = true;
		return item;
	}

	/// <summary>For the world save: what is live near the players now goes in as stash calls, ground items and pieces.</summary>
	public static (List<NoitaSpawns.Stored> calls, List<TagCompound> items, List<TagCompound> pieces, List<TagCompound> naturalSpills) Snapshot()
	{
		var calls = new List<NoitaSpawns.Stored>();
		var pieces = Pieces.Select(BodyKeep.Save).ToList();
		var naturalSpills = new List<TagCompound>();
		TWorld w = TWorld.Instance;
		if (w != null) {
			foreach (int id in WorldBorn) {
				NoitaEntity e = w.Get(id);
				if (e == null || e.Parent != null || string.IsNullOrEmpty(e.FilePath))
					continue;
				if (Explosion.CaptureCrateDeath(e, out byte origin, out bool environment)) {
					if (BodyKeep.DetachedCrate(e, origin, environment) is { } root)
						pieces.Add(BodyKeep.Save(root));
				}
				else if (BodyDamage.IsWreck(e))
					pieces.AddRange(BodyKeep.WreckPieces(e).Select(BodyKeep.Save));
				else if (ElectricBoxLive.Owns(e)) {
					// A completed or in-progress death stays consumed. Its remaining EOD is part of the current process only.
					if (e.DeathSent || e.Dying || e.First<MortalBehaviour>() is { Dead: true }) continue;
					if (!ElectricBoxState.TryCapture(e, out var saved)) {
						NoitaWorldMod.Instance?.Logger.Warn($"Skipping uncapturable natural electric box during world save ({e.PersistentId}, pos=({e.X:0.#},{e.Y:0.#})).");
						continue;
					}
					calls.Add(saved);
				}
				else if (!NaturalPropState.AwaitingCleanup(e)) {
					if (e.DeathSent || e.Dying || e.First<MortalBehaviour>() is { Dead: true }) continue;
					calls.Add(NoitaSpawns.StashCall(e.FilePath, (int)e.X, (int)e.Y, Carried(e), CaptureBody(e), Cells.Stains.Capture(e), InventoryKeep.Capture(e),
						identity: e.PersistentId, prop: NaturalPropState.Capture(e)));
				}
			}
			foreach (NoitaEntity e in w.Live) {
				if (!e.Alive || e.Parent != null) continue;
				if (e.First<FallingGround>() is { } piece)
					pieces.Add(BodyKeep.Save(BodyKeep.Of(e, piece)));
				else if ((NaturalPropState.AwaitingCleanup(e) || e.DeathSent || e.Dying || e.First<MortalBehaviour>() is { Dead: true }) &&
					!BodyDamage.IsWreck(e) && NaturalPropState.CaptureDeathSpill(e) is { } spill)
					naturalSpills.Add(spill);
			}
		}
		var items = GroundItems.Select(g => ItemTag(g.at, g.item)).ToList();
		foreach (Item it in Main.ActiveItems)
			if (!it.IsAir && it.TryGetGlobalItem(out NoitaLoot loot) && loot.FromWorld)
				items.Add(ItemTag(it.Center, ItemIO.Save(it)));
		return (calls, items, pieces, naturalSpills);
	}

	private static TagCompound ItemTag(Vector2 at, TagCompound item) => new() { ["x"] = at.X, ["y"] = at.Y, ["item"] = item };

	private static TagCompound CaptureBody(NoitaEntity entity) => BodyKeep.Capture(entity,
		complete: NaturalPotionHandoff.IsRegisteredSource(entity) || PotionThrowWorldEscrow.IsManagedBody(entity));

	public static void LoadPieces(IList<TagCompound> pieces)
	{
		Pieces.Clear();
		int discarded = 0;
		foreach (TagCompound t in pieces) {
			try {
				Pieces.Add(BodyKeep.Load(t));
			}
			catch (Exception ex) when (ex is System.IO.InvalidDataException or System.IO.EndOfStreamException or System.IO.IOException or OverflowException or FormatException or ArgumentException) {
				discarded++;
			}
		}
		if (discarded > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"NoitaPersistence: discarded {discarded} unreadable saved rigid-body pieces.");
		BodyKeep.KeysSeen(Pieces);
	}

	public static void LoadItems(IList<TagCompound> items)
	{
		GroundItems.Clear();
		int discarded = 0;
		foreach (TagCompound t in items) {
			float x = t.GetFloat("x"), y = t.GetFloat("y");
			if (!float.IsFinite(x) || !float.IsFinite(y) || !t.ContainsKey("item")) {
				discarded++;
				continue;
			}
			GroundItems.Add((new Vector2(x, y), t.GetCompound("item")));
		}
		if (discarded > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"NoitaPersistence: discarded {discarded} invalid saved ground items.");
	}
}

/// <summary>Marks loot the world put on the ground (<see cref="NoitaPersistence"/>); a player picking it up makes it an ordinary item.</summary>
public sealed class NoitaLoot : GlobalItem
{
	public bool FromWorld;
	[ThreadStatic] internal static bool ReceivingWorldItem;

	public override void Load() => On_Player.GetItem += TakeItem;
	public override void Unload() => On_Player.GetItem -= TakeItem;

	private static Item TakeItem(On_Player.orig_GetItem orig, Player self, int plr, Item item, GetItemSettings settings)
	{
		bool world = IsWorldLoot(item);
		NoitaWand discovery = plr == Main.myPlayer && item.ModItem is NoitaWand { GroundPickupNoticePending: true } wand &&
			(uint)item.whoAmI < Main.item.Length && ReferenceEquals(Main.item[item.whoAmI], item) ? wand : null;
		if (world)
			item.GetGlobalItem<NoitaLoot>().FromWorld = false;
		Guid drop = item.ModItem is NoitaWand projected ? projected.GroundDropId : Guid.Empty;
		if (drop != Guid.Empty && Main.netMode == NetmodeID.SinglePlayer) {
			var picked = (NoitaWand)item.ModItem;
			picked.GroundDropId = Guid.Empty;
			picked.GroundCarryId = drop;
		}
		if (discovery != null)
			discovery.GroundPickupNoticePending = false;
		// GetItem clones into empty slots (including the void vault). Only its returned remainder belongs to the
		// ground; restore it before PickupItem puts it in Main.item and sends SyncItem.
		Item remainder = orig(self, plr, item, settings);
		if (world && !remainder.IsAir)
			NoitaPersistence.MarkLoot(remainder);
		if (drop != Guid.Empty && Main.netMode == NetmodeID.SinglePlayer && remainder.ModItem is NoitaWand stillGround) {
			stillGround.GroundDropId = drop;
			stillGround.GroundCarryId = Guid.Empty;
		}
		if (discovery != null) {
			if (remainder.IsAir) {
				WandPickupVisuals.Play(self);
				NetworkNotices.ShowLocal("$itemtitle_wand_pickup", "");
			} else if (remainder.ModItem is NoitaWand remaining)
				remaining.GroundPickupNoticePending = true;
		}
		return remainder;
	}

	/// <summary>Tests: nobody picks anything up (so loot can be counted).</summary>
	public static bool HoldPickups;

	public override bool InstancePerEntity => true;

	public override bool CanPickup(Item item, Player player) => !HoldPickups;

	/// <summary>
	/// World loot stacks on the ground only with world loot. Terraria's merge of two stacks lying close keeps the
	/// lower slot's item and its mark: world loot merged into an ordinary stack would leave the stash and the save,
	/// and an ordinary stack merged into world loot would join them.
	/// </summary>
	public override bool CanStackInWorld(Item destination, Item source) => IsWorldLoot(destination) == IsWorldLoot(source);

	public static bool IsWorldLoot(Item item) => item != null && !item.IsAir && item.TryGetGlobalItem(out NoitaLoot g) && g.FromWorld;

	// in multiplayer the client an item lying on the ground belongs to moves it and merges it with others (Terraria's
	// item owner): it keeps the mark too, so the merge rule holds there
	public override void NetSend(Item item, System.IO.BinaryWriter writer) => writer.Write(FromWorld);

	public override void NetReceive(Item item, System.IO.BinaryReader reader)
	{
		bool sent = reader.ReadBoolean();
		FromWorld = Main.netMode == NetmodeID.Server ? ReceivingWorldItem : sent;
	}
}
