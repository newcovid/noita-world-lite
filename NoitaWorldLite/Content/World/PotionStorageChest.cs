using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.UI;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;
using Reconciler = NoitaWorld.Core.Lite.PotionStorageReconciler;

namespace NoitaWorld.Content.World;

/// <summary>Bind a shared potion to a live native chest using journal-authoritative async custody (keeping async disk proof for ordinary-companion swaps).</summary>
public sealed class PotionStorageChest : ModSystem
{
	internal const string Generations = "potionChestGenerations";
	internal delegate void MagicCollectLive(List<Reconciler.LiveItem> liveItems, Dictionary<int, Action> purgers,
		List<Reconciler.ContainerState> containers, ref int nextToken);
	internal sealed record MagicStorageBridge(MagicCollectLive CollectLive, Action<int, int, Guid> AdoptGeneration,
		Func<int, int, TagCompound, bool> Materialize, Func<Guid, Guid, bool> IsServerBusy);
	internal sealed record PendingRecoveryEntry(PotionStorageLedger Transfer, PotionStorageExchange.Leg Leg);

	private static readonly Dictionary<(int X, int Y), Guid> Endpoints = new();
	private static readonly List<PendingRecoveryEntry> PendingRecoveries = [];
	private static readonly Dictionary<Guid, (int Failures, long RetryAfter)> PendingDispatchBackoff = new();
	private static readonly LeafTaskTracker Leaves = new();
	private static MagicStorageBridge _magicBridge;
	private readonly record struct WorldReadResult(Journal.Binding Binding, Journal.Result Log, Exception Error);
	private sealed record SortRequest(WorldFileData File, Player Player, Chest Chest);
	private sealed class LocalMove(WorldFileData file, TWorld live, Chest chest, PotionStorageLedger transfer,
		bool virtualRecovery, bool visualizeNearby)
	{
		internal readonly WorldFileData File = file;
		internal readonly TWorld Live = live;
		internal readonly Chest Chest = chest;
		internal readonly PotionStorageLedger Transfer = transfer;
		internal readonly bool VirtualRecovery = virtualRecovery;
		internal readonly bool VisualizeNearby = visualizeNearby;
		internal PotionChestDisk.Receipt Before;
		internal bool WaitingForSaveEnd;
	}

	private static SortRequest _afterCommitSort;
	private static TWorld _reconciled;
	[ThreadStatic] private static Player _sortingActor;
	private static Action<Item[], int[]> _nativeSort;
	private ILHook _sortActorHook, _priorityActorHook;
	private static LocalMove _localMove;
	private static bool _recoveryBusy;
	private const uint RecoveryBaseFrames = 60;
	private const uint MaxRecoveryRetryFrames = 1800;
	private static Guid _recoveryAction;
	private static int _recoveryFailures;
	private static uint _nextRecoveryCheck;
	private static string _lastRecoveryWarning;

	internal static void BindMagicStorage(MagicStorageBridge bridge) => _magicBridge = bridge;

	internal static IReadOnlyList<PendingRecoveryEntry> ActivePendingRecoveries => PendingRecoveries;

	internal static void RemovePendingRecovery(Guid container, Guid beforeEpoch)
	{
		PendingRecoveries.RemoveAll(entry => entry.Leg.Container == container && entry.Leg.After == beforeEpoch);
		PendingDispatchBackoff.Remove(container);
	}

	internal static void InvalidateReconciled() => _reconciled = null;

	internal static bool CanInspectContainerKind(PotionStorageLedger.StorageKind kind) =>
		kind == PotionStorageLedger.StorageKind.NativeChest || _magicBridge != null;

	public override void Load()
	{
		if (!Main.dedServ) {
			IL_ItemSlot.LeftClick_ItemArray_int_int += BindOrdinarySlot;
			On_ItemSorting.SortChest += SortChest;
		}
		On_Chest.DestroyChest += DestroyChest;
		On_Chest.CreateChest += CreateChest;
		if (Main.dedServ) BindDedicatedSort();
	}

	public override void Unload()
	{
		if (!Main.dedServ) {
			IL_ItemSlot.LeftClick_ItemArray_int_int -= BindOrdinarySlot;
			On_ItemSorting.SortChest -= SortChest;
		}
		On_Chest.DestroyChest -= DestroyChest;
		On_Chest.CreateChest -= CreateChest;
		_sortActorHook?.Dispose();
		_priorityActorHook?.Dispose();
		_nativeSort = null;
		Leaves.AdvanceSession();
		Leaves.Drain(TimeSpan.FromSeconds(5));
		ClearWorld();
	}

	public override void OnWorldLoad()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient)
			WorldPotionCustody.EnsureLoaded(Main.ActiveWorldFileData);
	}

	private static void BindOrdinarySlot(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.AfterLabel, step => step.MatchLdarg(0), step => step.MatchLdarg(2),
			step => step.OpCode == OpCodes.Ldelema && step.Operand is TypeReference type && type.FullName == typeof(Item).FullName,
			step => step.MatchLdsflda(typeof(Main), nameof(Main.mouseItem)),
			step => step.OpCode == OpCodes.Call && step.Operand is GenericInstanceMethod method &&
				method.Name == nameof(Utils.Swap) && method.DeclaringType?.FullName == typeof(Utils).FullName)) {
			NoitaWorldMod.Instance.Logger.Warn("Could not bind the original native chest slot swap.");
			return;
		}
		var original = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.EmitDelegate<Func<Item[], int, int, bool>>(Click);
		cursor.Emit(OpCodes.Brfalse, original);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(original);
	}

	private static void SortChest(On_ItemSorting.orig_SortChest original)
	{
		var player = Main.LocalPlayer;
		if (player.chest >= 0 && player.chest < Main.chest.Length && Main.chest[player.chest] is { } chest) {
			if (Main.netMode == NetmodeID.MultiplayerClient && NetworkPotionStorage.RequestSort(player, chest))
				return;
			if (Main.netMode == NetmodeID.SinglePlayer && IsWaiting(chest.x, chest.y)) {
				_afterCommitSort = new(Main.ActiveWorldFileData, player, chest);
				return;
			}
		}
		original();
	}

	private void BindDedicatedSort()
	{
		try {
			var owner = typeof(ItemSorting);
			const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
			var sort = owner.GetMethod("Sort", privateStatic, null, [typeof(Item[]), typeof(int[])], null) ??
				throw new MissingMethodException(owner.FullName, "Sort");
			var priorities = owner.GetMethod("SetupSortingPriorities", privateStatic) ??
				throw new MissingMethodException(owner.FullName, "SetupSortingPriorities");
			_sortActorHook = new(sort, BindSortingActor);
			_priorityActorHook = new(priorities, BindSortingActor);
			_nativeSort = sort.CreateDelegate<Action<Item[], int[]>>();
		}
		catch (Exception error) {
			_priorityActorHook?.Dispose();
			_sortActorHook?.Dispose();
			_priorityActorHook = _sortActorHook = null;
			NoitaWorldMod.Instance.Logger.Warn("The actual dedicated chest sorting routine could not be bound.", error);
		}
	}

	private static void BindSortingActor(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After,
			op => op.MatchLdsfld(typeof(Main), nameof(Main.player)),
			op => op.MatchLdsfld(typeof(Main), nameof(Main.myPlayer)), op => op.MatchLdelemRef()))
			throw new InvalidDataException("The actual Terraria sort no longer reads its actor in the reviewed way.");
		cursor.EmitDelegate<Func<Player, Player>>(player => _sortingActor ?? player);
	}

	internal static bool ApplyServerSort(PotionChestOpening.Open open)
	{
		if (_nativeSort == null || !Program.IsMainThread || !Current(open.File, open.World, open.Chest) ||
			NativeGoldSaving.Active || IsWaiting(open.X, open.Y))
			return false;
		var previous = _sortingActor;
		try {
			_sortingActor = open.Player;
			_nativeSort(open.Chest.item, []);
		}
		finally { _sortingActor = previous; }
		for (int slot = 0; slot < Chest.maxItems; slot++)
			NetMessage.SendData(MessageID.SyncChestItem, open.Peer.Guard.Sender, -1, null, open.Index, slot);
		return true;
	}

	private static bool DestroyChest(On_Chest.orig_DestroyChest original, int x, int y)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient && IsWaiting(x, y)) return false;
		bool destroyed = original(x, y);
		if (destroyed && Main.netMode != NetmodeID.MultiplayerClient && Chest.FindChest(x, y) < 0)
			Endpoints.Remove((x, y));
		return destroyed;
	}

	private static int CreateChest(On_Chest.orig_CreateChest original, int x, int y, int id)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient && IsWaiting(x, y)) return -1;
		int created = original(x, y, id);
		if (created >= 0 && Main.netMode != NetmodeID.MultiplayerClient)
			Endpoints.Remove((x, y));
		return created;
	}

	internal static bool RejectVanillaWrite(MessageBuffer buffer, int start, int length)
	{
		if (Main.netMode != NetmodeID.Server || length < 5 || buffer.readBuffer[start] != MessageID.SyncChestItem)
			return false;
		int chestIndex = BinaryPrimitives.ReadInt16LittleEndian(buffer.readBuffer.AsSpan(start + 1, 2));
		int slot = buffer.readBuffer[start + 3];
		if ((uint)chestIndex >= Main.chest.Length || (uint)slot >= Chest.maxItems)
			return true;
		if (Main.chest[chestIndex] is { } chest &&
			(PotionStorageExchange.IsManaged(chest.item[slot]) || IsWaiting(chest.x, chest.y, slot)))
			return true;
		int potion = NoitaThing.TypeFor(NaturalCavePotions.Bottle);
		if (potion <= 0) return false;
		using var bytes = new MemoryStream(buffer.readBuffer, start + 4, length - 4, writable: false);
		using var input = new BinaryReader(bytes);
		try {
			if (input.Read7BitEncodedInt() != potion) return false;
			bytes.Position = 0;
			return PotionStorageExchange.IsManaged(ItemIO.Receive(input, readStack: true)) || bytes.Position != bytes.Length;
		}
		catch (Exception error) when (error is IOException or FormatException or ArgumentException) {
			return true;
		}
	}

	private static bool IsWaiting(int x, int y, int? slot = null)
	{
		if (NetworkPotionStorage.LockNativeSlot(x, y, slot))
			return true;
		if (_localMove is { VirtualRecovery: false, Transfer: var active } &&
			active.Kind == PotionStorageLedger.StorageKind.NativeChest &&
			active.X == x && active.Y == y && (slot == null || active.Slot == slot))
			return true;
		if (!Endpoints.TryGetValue((x, y), out var generation))
			return false;
		if (Main.netMode == NetmodeID.SinglePlayer &&
			Main.LocalPlayer.GetModPlayer<PotionStorageRole>().Pending is { } pending &&
			pending.Kind == PotionStorageLedger.StorageKind.NativeChest &&
			pending.X == x && pending.Y == y && pending.Endpoint == generation && (slot == null || pending.Slot == slot))
			return true;
		if (!WorldPotionCustody.TryRead(out _, out var log))
			return slot == null;
		var pendingRows = log.Snapshot.Entries.Where(row => row.Stage == Journal.Stage.WorldStoragePrepared);
		return pendingRows.Any(row => PotionStorageLedger.Read(row, out _) is var transfer &&
			transfer.Kind == PotionStorageLedger.StorageKind.NativeChest && transfer.X == x && transfer.Y == y &&
			transfer.Endpoint == generation && (slot == null || transfer.Slot == slot));
	}

	public override void ClearWorld()
	{
		Leaves.AdvanceSession();
		Endpoints.Clear();
		PendingRecoveries.Clear();
		PendingDispatchBackoff.Clear();
		_afterCommitSort = null;
		_reconciled = null;
		_localMove = null;
		_recoveryBusy = false;
		ResetRecoveryRetry();
	}

	public override void OnWorldUnload()
	{
		Leaves.AdvanceSession();
		Leaves.Drain(TimeSpan.FromSeconds(5));
		PotionStorageRole.DrainInFlight(TimeSpan.FromSeconds(5));
		ClearWorld();
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<PotionStorageChest>(tag)) return;
		NativeGoldSaving.Capture(() => {
			if (Endpoints.Count != 0) {
				tag[Generations] = Endpoints.OrderBy(row => row.Key.Y).ThenBy(row => row.Key.X).Select(row =>
					new TagCompound { ["x"] = row.Key.X, ["y"] = row.Key.Y, ["id"] = row.Value.ToString("N") }).ToList();
			}
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		Endpoints.Clear();
		foreach (var row in tag.GetList<TagCompound>(Generations))
			if (Guid.TryParseExact(row.GetString("id"), "N", out var id) && id != Guid.Empty)
				Endpoints.TryAdd((row.GetInt("x"), row.GetInt("y")), id);
	}

	internal static bool HasLiveContainerAnywhere(Guid container) => CountLiveCopiesAnywhere(container) > 0;

	internal static int CountLiveCopiesAnywhere(Guid container)
	{
		if (container == Guid.Empty) return 0;
		int count = 0;
		for (int i = 0; i < Main.chest.Length; i++) {
			if (Main.chest[i] is not { } chest) continue;
			for (int slot = 0; slot < chest.item.Length; slot++) {
				if (chest.item[slot]?.ModItem is NoitaThing { IsPotion: true } p && p.ContainerIdentity == container)
					count++;
			}
		}
		if (_magicBridge != null) {
			var live = new List<Reconciler.LiveItem>();
			var purgers = new Dictionary<int, Action>();
			var containers = new List<Reconciler.ContainerState>();
			int token = 0;
			_magicBridge.CollectLive(live, purgers, containers, ref token);
			for (int i = 0; i < live.Count; i++)
				if (live[i].Container == container)
					count++;
		}
		return count;
	}

	/// <summary>Unified eager two-pass world storage reconciliation across all vanilla chests and Magic Storage units.</summary>
	internal static bool EnsureReconciled(TWorld live)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) return true;
		if (live == null) return false;
		if (ReferenceEquals(_reconciled, live)) return true;
		if (NativeGoldSaving.Active) return false;

		WorldPotionCustody.EnsureLoaded(Main.ActiveWorldFileData);
		if (WorldPotionCustody.Paused) return false;

		if (!WorldPotionCustody.TryRead(out _, out var log)) {
			// Fresh world with no custody journal yet: nothing to reconcile.
			if (!WorldPotionCustody.Required && Endpoints.Count == 0) {
				_reconciled = live;
				return true;
			}
			return false;
		}

		var records = new List<Reconciler.JournalRecord>();
		var byAction = new Dictionary<Guid, (PotionStorageLedger Transfer, PotionStorageExchange.Leg Leg)>();
		foreach (var row in log.Snapshot.Entries) {
			if (row.Stage is not (Journal.Stage.WorldStorageCommitted or Journal.Stage.WorldStoragePrepared))
				continue;
			bool committed = row.Stage == Journal.Stage.WorldStorageCommitted;
			if (row.Active == null) {
				// Compacted same-owner historical entry still contributes its consumed BeforeEpoch for Pass 1.
				records.Add(new(row.Action, row.Owner, row.Container, row.BeforeEpoch, row.AfterEpoch,
					IsCommitted: committed, IsPrepared: !committed, IsStore: false, IsReceive: false,
					Reconciler.ContainerKind.NativeChest, 0, 0, -1, Guid.Empty, HasPayload: false));
				continue;
			}
			try {
				var transfer = PotionStorageLedger.Read(row, out var leg);
				var kind = transfer.Kind == PotionStorageLedger.StorageKind.MagicStorage
					? Reconciler.ContainerKind.MagicStorage : Reconciler.ContainerKind.NativeChest;
				records.Add(new(row.Action, row.Owner, row.Container, row.BeforeEpoch, row.AfterEpoch,
					IsCommitted: committed, IsPrepared: !committed,
					IsStore: leg.Direction == PotionStorageExchange.Direction.Store,
					IsReceive: leg.Direction == PotionStorageExchange.Direction.Receive,
					kind, transfer.X, transfer.Y, transfer.Slot, transfer.Endpoint,
					HasPayload: leg.CommittedItem != null));
				byAction[row.Action] = (transfer, leg);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("A world storage custody record could not be decoded during load reconciliation.", error);
				WorldPotionCustody.PauseContainer(row.Container);
			}
		}

		var liveItems = new List<Reconciler.LiveItem>();
		var purgers = new Dictionary<int, Action>();
		var containers = new List<Reconciler.ContainerState>();
		int nextToken = 1;

		for (int i = 0; i < Main.chest.Length; i++) {
			if (Main.chest[i] is not { } chest) continue;
			var occupied = new bool[chest.item.Length];
			for (int slot = 0; slot < chest.item.Length; slot++) {
				Item item = chest.item[slot];
				occupied[slot] = item != null && !item.IsAir;
				if (item?.ModItem is NoitaThing { IsPotion: true } potion && potion.ContainerIdentity != Guid.Empty) {
					int token = nextToken++;
					Chest capturedChest = chest;
					int capturedSlot = slot;
					Guid cId = potion.ContainerIdentity;
					Guid ep = potion.OwnershipEpoch;
					liveItems.Add(new(token, cId, ep, Reconciler.ContainerKind.NativeChest, chest.x, chest.y, slot));
					purgers[token] = () => {
						if (capturedChest.item[capturedSlot]?.ModItem is NoitaThing p &&
							p.ContainerIdentity == cId && p.OwnershipEpoch == ep)
							capturedChest.item[capturedSlot].TurnToAir();
					};
				}
			}
			containers.Add(new(
				Reconciler.ContainerKind.NativeChest,
				chest.x,
				chest.y,
				Exists: true,
				SavedEndpoint: Endpoints.GetValueOrDefault((chest.x, chest.y)),
				ChestSlotCount: chest.item.Length,
				ChestSlotOccupied: occupied,
				MagicFreeSlots: 0));
		}

		_magicBridge?.CollectLive(liveItems, purgers, containers, ref nextToken);

		var plan = Reconciler.Plan(records, liveItems, containers);
		foreach (Guid paused in plan.PausedContainers)
			WorldPotionCustody.PauseContainer(paused);

		// PASS 1: Purge stale consumed copies and exact duplicates globally BEFORE materializing.
		foreach (var purge in plan.Purges)
			if (purgers.TryGetValue(purge.Item.Token, out var action))
				action();

		// Adopt missing endpoint generations for live containers whose first deposit preceded the last .wld/.twld save.
		foreach (var adopt in plan.AdoptedGenerations) {
			if (adopt.Kind == Reconciler.ContainerKind.NativeChest)
				Endpoints.TryAdd((adopt.X, adopt.Y), adopt.Endpoint);
			else
				_magicBridge?.AdoptGeneration(adopt.X, adopt.Y, adopt.Endpoint);
		}

		// PASS 2: Idempotently materialize unmaterialized active stored potions; route missing/full targets to PendingRecoveries.
		PendingRecoveries.Clear();
		foreach (var mat in plan.Materializations) {
			if (!byAction.TryGetValue(mat.Record.Action, out var entry)) continue;
			bool placed = false;
			if (mat.Record.Kind == Reconciler.ContainerKind.NativeChest) {
				int idx = Chest.FindChest(mat.Record.X, mat.Record.Y);
				if (idx >= 0 && Main.chest[idx] is { } chest && (uint)mat.TargetSlot < (uint)chest.item.Length &&
					chest.item[mat.TargetSlot].IsAir) {
					Ledger.SetCustodySlot(chest, mat.TargetSlot, ItemIO.Load(entry.Leg.CommittedItem));
					placed = true;
				}
			}
			else if (_magicBridge != null) {
				placed = _magicBridge.Materialize(mat.Record.X, mat.Record.Y, entry.Leg.CommittedItem);
			}
			if (!placed) PendingRecoveries.Add(new(entry.Transfer, entry.Leg));
		}

		foreach (var rec in plan.PendingRecoveries)
			if (byAction.TryGetValue(rec.Action, out var entry))
				PendingRecoveries.Add(new(entry.Transfer, entry.Leg));

		_reconciled = live;
		return true;
	}

	internal static bool Click(Item[] inventory, int context, int slot)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) return NetworkPotionStorage.Click(inventory, context, slot);
		if (Main.gameMenu || Main.netMode != NetmodeID.SinglePlayer) return false;
		var player = Main.LocalPlayer;
		if (_localMove != null || _recoveryBusy || player.GetModPlayer<PotionStorageRole>().Waiting) return true;
		if (context != ItemSlot.Context.ChestItem || (uint)slot >= inventory.Length ||
			!PotionStorageExchange.IsManaged(inventory[slot]) && !PotionStorageExchange.IsManaged(Main.mouseItem))
			return false;
		if (player.chest is < 0 || player.chest >= Main.chest.Length || Main.chest[player.chest] is not { } chest ||
			!ReferenceEquals(chest.item, inventory) || !player.IsInInteractionRangeToMultiTileHitbox(chest.x, chest.y) ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } world || TWorld.Instance is not { } live)
			return true;

		StartLocalMove(player, world, live, chest, slot, -1, visualizeNearby: false);
		return true;
	}

	internal static bool ShiftClick(Player player, Item[] inventory, int context, int slot)
	{
		if (!ReferenceEquals(player, Main.LocalPlayer) || Main.gameMenu || (uint)slot >= inventory.Length ||
			!PotionStorageExchange.IsManaged(inventory[slot]) || player.chest < 0 || player.chest >= Main.chest.Length ||
			Main.chest[player.chest] is not { } chest)
			return false;
		int chestSlot, roleSlot;
		if (context == ItemSlot.Context.ChestItem && Main.cursorOverride == 8 && ReferenceEquals(inventory, chest.item)) {
			chestSlot = slot;
			roleSlot = PickupSlot(player, inventory[slot]);
		}
		else if (context == ItemSlot.Context.InventoryItem && Main.cursorOverride == 9 &&
			ReferenceEquals(player.inventory, inventory) && !Main.CreativeMenu.IsShowingResearchMenu() &&
			!Main.InReforgeMenu && !Main.InGuideCraftMenu && slot < 50 &&
			ChestUI.TryPlacingInChest(inventory[slot], justCheck: true, context)) {
			chestSlot = Array.FindIndex(chest.item, item => item.stack == 0);
			roleSlot = slot;
		}
		else return false;
		if (roleSlot < 0 || chestSlot < 0 || player.GetModPlayer<PotionStorageRole>().Waiting) return true;
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return NetworkPotionStorage.Submit(player, chest, chestSlot, roleSlot);
		if (Main.netMode != NetmodeID.SinglePlayer || _localMove != null || _recoveryBusy ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } world || TWorld.Instance is not { } live)
			return true;

		StartLocalMove(player, world, live, chest, chestSlot, roleSlot, visualizeNearby: false);
		return true;
	}

	internal static bool MoveBatchLocal(Player player, Chest chest, int chestSlot, int roleSlot)
	{
		var role = player.GetModPlayer<PotionStorageRole>();
		if (role.Waiting) return true;
		if (Main.netMode != NetmodeID.SinglePlayer || _localMove != null || _recoveryBusy ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } world || TWorld.Instance is not { } live)
			return false;
		bool visualizeNearby = player.chest < 0;
		StartLocalMove(player, world, live, chest, chestSlot, roleSlot, visualizeNearby);
		return role.Waiting;
	}

	internal static int PickupSlot(Player player, Item item, bool allowVoid = false)
	{
		if (item.noGrabDelay > 0 || item.uniqueStack && player.HasItem(item.type)) return -1;
		if (item.useStyle != ItemUseStyleID.None) {
			for (int index = 0; index < 10; index++)
				if (player.inventory[index].type == ItemID.None) return index;
		}
		for (int offset = 0; offset < 50; offset++) {
			int index = item.favorited ? offset : 49 - offset;
			if (player.inventory[index].type == ItemID.None) return index;
		}
		if (allowVoid && GetItemSettings.LootAllSettingsRegularChest.CanGoIntoVoidVault &&
			player.ItemSpaceForCofveve(item)) {
			int index = Array.FindIndex(player.bank4.item, item => item.type == ItemID.None);
			if (index >= 0) return PotionStorageCarrier.Void(index);
		}
		return -1;
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient && TWorld.Instance is { } current)
			EnsureReconciled(current);

		if (Main.netMode == NetmodeID.Server) {
			if (Main.GameUpdateCount % 60 == 0 && PendingRecoveries.Count > 0 && !NativeGoldSaving.Active)
				TryDispatchServerPendingRecoveries();
			return;
		}

		if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu ||
			Main.ActiveWorldFileData is not { } world || TWorld.Instance is not { } live)
			return;

		if (_localMove is { WaitingForSaveEnd: true } deferred && !NativeGoldSaving.Active) {
			deferred.WaitingForSaveEnd = false;
			TryApplyLocalMove(deferred, Leaves.Generation);
			return;
		}

		if (_afterCommitSort is { } sort) {
			if (!ReferenceEquals(sort.File, world) || !ReferenceEquals(sort.Player, Main.LocalPlayer) ||
				sort.Player.chest < 0 || sort.Player.chest >= Main.chest.Length ||
				!ReferenceEquals(Main.chest[sort.Player.chest], sort.Chest))
				_afterCommitSort = null;
			else if (!IsWaiting(sort.Chest.x, sort.Chest.y)) {
				_afterCommitSort = null;
				ItemSorting.SortChest();
			}
		}

		if (_localMove != null || _recoveryBusy || Main.GameUpdateCount % 60 != 0)
			return;

		var player = Main.LocalPlayer;
		var role = player.GetModPlayer<PotionStorageRole>();
		if (role.InFlight) return;

		if (role.Pending is { } pending) {
			bool handleHere = pending.Kind == PotionStorageLedger.StorageKind.NativeChest ||
				pending.Kind == PotionStorageLedger.StorageKind.MagicStorage && _magicBridge == null;
			if (!handleHere || pending.Exchange.World != world.UniqueId)
				return;
			if (pending.Exchange.Action == _recoveryAction && Main.GameUpdateCount < _nextRecoveryCheck) return;
			if (!EnsureReconciled(live)) return;
			BeginLocalRecovery(world, live, pending, role);
			return;
		}

		if (PendingRecoveries.Count > 0 && !NativeGoldSaving.Active && !player.dead && EnsureReconciled(live))
			TryStartLocalPendingRecovery(player, world, live, role);
	}

	private static void TryStartLocalPendingRecovery(Player player, WorldFileData world, TWorld live, PotionStorageRole role)
	{
		if (role.Waiting || _localMove != null || _recoveryBusy) return;
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (owner == Guid.Empty) return;

		for (int i = 0; i < PendingRecoveries.Count; i++) {
			var entry = PendingRecoveries[i];
			if (entry.Transfer.Exchange.Role != owner || WorldPotionCustody.IsContainerPaused(entry.Leg.Container))
				continue;
			Item bottle = ItemIO.Load(entry.Leg.CommittedItem);
			int freeSlot = PickupSlot(player, bottle, allowVoid: false);
			if (freeSlot < 0) continue;

			var exchange = PotionStorageExchange.Plan(Guid.NewGuid(), world.UniqueId, owner, bottle, new Item());
			if (exchange == null) continue;
			var transfer = new PotionStorageLedger(exchange, entry.Transfer.X, entry.Transfer.Y, entry.Transfer.Slot,
				entry.Transfer.Endpoint, freeSlot, entry.Transfer.Kind);
			var move = new LocalMove(world, live, chest: null, transfer, virtualRecovery: true, visualizeNearby: false);
			_localMove = move;
			long session = Leaves.Generation;
			role.PrepareAsync(transfer, receipt => {
				if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
				if (receipt == null) { _localMove = null; return; }
				CommitLocalWorldPrepared(move, role, session);
			});
			return;
		}
	}

	private static void TryDispatchServerPendingRecoveries()
	{
		if (Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } live)
			return;
		long now = Environment.TickCount64;
		for (int i = 0; i < PendingRecoveries.Count; i++) {
			var entry = PendingRecoveries[i];
			Guid container = entry.Leg.Container;
			if (WorldPotionCustody.IsContainerPaused(container)) continue;
			if (PendingDispatchBackoff.TryGetValue(container, out var backoff) && now < backoff.RetryAfter)
				continue;
			var peer = NetworkSession.Peers.Values.FirstOrDefault(p =>
				p.Guard.Ready && p.PerkCharacter == entry.Transfer.Exchange.Role);
			if (peer == null) continue;
			int sender = peer.Guard.Sender;
			if ((uint)sender >= Main.player.Length || Main.player[sender] is not { active: true, dead: false } player)
				continue;
			if (NetworkPotionStorage.IsPeerOrContainerBusy(peer.PerkCharacter, container) ||
				_magicBridge?.IsServerBusy(peer.PerkCharacter, container) == true)
				continue;
			int freeSlot = Array.FindIndex(player.inventory, 0, PotionStorageCarrier.InventorySlots, item => item.IsAir);
			if (freeSlot < 0) {
				int failures = backoff.Failures + 1;
				long delay = Math.Min(5_000L * failures, 15_000L);
				PendingDispatchBackoff[container] = (failures, now + delay);
				continue;
			}

			Item bottle = ItemIO.Load(entry.Leg.CommittedItem);
			var exchange = PotionStorageExchange.Plan(Guid.NewGuid(), file.UniqueId, peer.PerkCharacter, bottle, new Item());
			if (exchange == null) continue;
			var transfer = new PotionStorageLedger(exchange, entry.Transfer.X, entry.Transfer.Y, entry.Transfer.Slot,
				entry.Transfer.Endpoint, freeSlot, entry.Transfer.Kind);
			PendingDispatchBackoff[container] = (backoff.Failures + 1, now + 15_000L);
			NetworkPotionStorage.OfferVirtualRecovery(peer, file, live, transfer);
		}
	}

	private static void StartLocalMove(Player player, WorldFileData world, TWorld live, Chest chest, int slot, int roleSlot,
		bool visualizeNearby)
	{
		if (!EnsureReconciled(live)) return;
		var role = player.GetModPlayer<PotionStorageRole>();
		var owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (role.Waiting || owner == Guid.Empty || NativeGoldSaving.Active ||
			!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(world))
			return;

		Item carrier = PotionStorageCarrier.Read(player, roleSlot);
		var exchange = PotionStorageExchange.Plan(Guid.NewGuid(), world.UniqueId, owner, chest.item[slot], carrier);
		if (exchange == null) return;
		if (exchange.Store is { } s && WorldPotionCustody.IsContainerPaused(s.Container) ||
			exchange.Receive is { } r && WorldPotionCustody.IsContainerPaused(r.Container))
			return;

		bool previous = Endpoints.TryGetValue((chest.x, chest.y), out Guid epoch);
		if (exchange.Receive != null && !previous)
			return;
		if (!previous) Endpoints.Add((chest.x, chest.y), epoch = Guid.NewGuid());
		var transfer = new PotionStorageLedger(exchange, chest.x, chest.y, slot, epoch, roleSlot);
		PotionStorageWire.Encode(new PotionStorageWire.Prepare(transfer.Save()));

		if (!Current(world, live, chest) || !WorldPotionCustody.TryRead(out _, out var log))
			return;
		if (exchange.Receive is { } incoming &&
			!PotionStorageLedger.IsStoredAt(log.Snapshot, incoming.Container, incoming.Before, chest.x, chest.y, epoch))
			return;

		var move = new LocalMove(world, live, chest, transfer, virtualRecovery: false, visualizeNearby);
		_localMove = move;
		long session = Leaves.Generation;

		if (exchange.HasOrdinaryCompanion) {
			// Mixed ordinary-item swap runs WorldFile.SaveWorld() on an untracked Task.Run (never inside Leaves) to avoid OnWorldUnload AB-BA deadlocks.
			Task.Run(() => {
				lock (WorldPotionCustody.NativeSaveGate) {
					try { return Prove(world, transfer, exchange.ChestBefore, saveIfChanged: true); }
					catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
						NoitaWorldMod.Instance.Logger.Warn("The shared chest swap could not verify its baseline save.", error);
						return null;
					}
				}
			}).ContinueWith(task => Main.QueueMainThreadAction(() => {
				if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
				if (!task.IsCompletedSuccessfully || task.Result is not { } before || !Current(world, live, chest)) {
					_localMove = null;
					return;
				}
				move.Before = before;
				role.PrepareAsync(transfer, receipt => {
					if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
					if (receipt == null) { _localMove = null; return; }
					CommitLocalWorldPrepared(move, role, session);
				});
			}), TaskScheduler.Default);
			return;
		}

		role.PrepareAsync(transfer, receipt => {
			if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (receipt == null) { _localMove = null; return; }
			CommitLocalWorldPrepared(move, role, session);
		});
	}

	private static void CommitLocalWorldPrepared(LocalMove move, PotionStorageRole role, long session)
	{
		Leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
				var evidence = move.Before != null
					? new PotionStorageLedger.Evidence(move.Before.NativeHash, move.Before.SidecarHash)
					: PotionStorageLedger.JournalEvidence(log.Sha256);
				var res = Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStoragePrepared, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared chest could not prepare its world custody record.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				CancelLocalMove(move, role, session);
				return;
			}
			TryApplyLocalMove(move, session);
		}), TaskScheduler.Default);
	}

	private static void TryApplyLocalMove(LocalMove move, long session)
	{
		if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
		var role = Main.LocalPlayer.GetModPlayer<PotionStorageRole>();
		if (NativeGoldSaving.Active) {
			move.WaitingForSaveEnd = true;
			return;
		}

		var exchange = move.Transfer.Exchange;
		if (!move.VirtualRecovery) {
			if (!Current(move.File, move.Live, move.Chest)) {
				CancelLocalMove(move, role, session);
				return;
			}
			int slot = move.Transfer.Slot;
			string current = PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(move.Chest.item[slot]));
			string after = PotionStorageLedger.Digest(exchange.ChestAfter);
			if (current != after) {
				if (current != PotionStorageLedger.Digest(exchange.ChestBefore)) {
					CancelLocalMove(move, role, session);
					return;
				}
				Ledger.SetCustodySlot(move.Chest, slot, exchange.ChestAfter != null ? ItemIO.Load(exchange.ChestAfter) : new Item());
			}
		}

		// Commit WorldStorageCommitted: untracked Task.Run when WorldFile.SaveWorld is needed (HasOrdinaryCompanion); tracked pure-I/O leaf otherwise.
		bool needsWorldSave = !move.VirtualRecovery && exchange.HasOrdinaryCompanion;
		Task<bool> commitTask = needsWorldSave
			? Task.Run(() => {
				try {
					PotionChestDisk.Receipt afterProof;
					lock (WorldPotionCustody.NativeSaveGate) {
						afterProof = Prove(move.File, move.Transfer, exchange.ChestAfter, saveIfChanged: true);
						if (afterProof == null) return false;
					}
					if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
					var evidence = move.Before != null
						? new PotionStorageLedger.Evidence(move.Before.NativeHash, move.Before.SidecarHash, afterProof.NativeHash, afterProof.SidecarHash)
						: PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
					var committed = Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence));
					return committed.State == Journal.ReadState.Valid;
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
					NoitaWorldMod.Instance.Logger.Warn("The shared chest could not commit its world custody record.", error);
					return false;
				}
			})
			: Leaves.RunLeaf(() => {
				try {
					if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
					var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
					var committed = Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence));
					return committed.State == Journal.ReadState.Valid;
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
					NoitaWorldMod.Instance.Logger.Warn("The shared chest could not commit its world custody record.", error);
					return false;
				}
			});
		commitTask.ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_localMove = null;
				return;
			}
			if (move.VirtualRecovery && exchange.Receive is { } rec)
				RemovePendingRecovery(rec.Container, rec.Before);
			role.PublishAsync(move.Transfer, receipt => {
				if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
				_localMove = null;
				if (receipt != null) {
					if (move.VisualizeNearby && move.Chest != null && exchange.Store is { } put)
						Chest.VisualizeChestTransfer(Main.LocalPlayer.Center, PotionStorageNearby.NativeCenter(move.Chest),
							ItemIO.Load(put.CommittedItem), 1);
					Recipe.FindRecipes();
				}
			});
		}), TaskScheduler.Default);
	}

	private static void CancelLocalMove(LocalMove move, PotionStorageRole role, long session)
	{
		// Always commit WorldStorageCanceled before canceling the role so an ambiguous prepared write never orphans WorldStoragePrepared.
		Leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
				var evidence = move.Before != null
					? new PotionStorageLedger.Evidence(move.Before.NativeHash, move.Before.SidecarHash, move.Before.NativeHash, move.Before.SidecarHash)
					: PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				return Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence))
					.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (task.IsCompletedSuccessfully && task.Result) {
				InvalidateReconciled();
				role.CancelAsync(move.Transfer, _ => {
					if (Leaves.IsCurrent(session) && ReferenceEquals(_localMove, move))
						_localMove = null;
				});
			}
			else _localMove = null;
		}), TaskScheduler.Default);
	}

	private static void BeginLocalRecovery(WorldFileData world, TWorld live, PotionStorageLedger pending, PotionStorageRole role)
	{
		_recoveryBusy = true;
		long session = Leaves.Generation;
		// Always read .world journal FIRST without requiring live Chest or Endpoints (prevents soft-lock when a new Chest rolled back).
		Leaves.RunLeaf<WorldReadResult>(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log, bypassCache: true))
					return default;
				return new(binding, log, null);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				return new(null, null, error);
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || task.Result.Binding == null || task.Result.Log == null) {
				_recoveryBusy = false;
				if (task.IsCompletedSuccessfully && task.Result.Error is { } error)
					LogRecoveryWarning(pending.Exchange.Action, error);
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			var binding = task.Result.Binding;
			var log = task.Result.Log;
			var expected = pending.WorldRecords(Journal.Stage.WorldStoragePrepared, new("", ""));
			var records = expected.Select(entry => log.Snapshot.Find(entry.Action)).ToArray();

			if (records.All(entry => entry == null)) {
				if (pending.Exchange.HasOrdinaryCompanion) {
					RecoverOrdinaryCompanionNull(world, binding, log, pending, role, session);
					return;
				}
				CommitLocalRecoveryCancel(binding, log, pending, role, session);
				return;
			}
			if (records.Any(entry => entry == null)) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			if (records.All(entry => entry.Stage == Journal.Stage.WorldStorageCanceled)) {
				FinishLocalRecoveryRole(pending, role, publish: false, session);
				return;
			}
			if (records.All(entry => entry.Stage == Journal.Stage.WorldStorageCommitted)) {
				FinishLocalRecoveryRole(pending, role, publish: true, session);
				return;
			}
			if (!records.All(entry => entry.Stage == Journal.Stage.WorldStoragePrepared &&
				PotionStorageLedger.Read(entry, out _).Same(pending))) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}

			if (!CanInspectContainerKind(pending.Kind)) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}

			int idx = Chest.FindChest(pending.X, pending.Y);
			Chest chest = idx >= 0 ? Main.chest[idx] : null;
			bool generationOk = chest != null && (!Endpoints.TryGetValue((pending.X, pending.Y), out Guid gen) || gen == pending.Endpoint);

			if (chest != null && generationOk && Current(world, live, chest)) {
				if (!Endpoints.ContainsKey((pending.X, pending.Y))) Endpoints[(pending.X, pending.Y)] = pending.Endpoint;
				string cur = PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(chest.item[pending.Slot]));
				string after = PotionStorageLedger.Digest(pending.Exchange.ChestAfter);
				string before = PotionStorageLedger.Digest(pending.Exchange.ChestBefore);
				if (cur == after || cur == before) {
					if (cur != after) {
						if (NativeGoldSaving.Active) { _recoveryBusy = false; return; }
						Ledger.SetCustodySlot(chest, pending.Slot, pending.Exchange.ChestAfter != null ? ItemIO.Load(pending.Exchange.ChestAfter) : new Item());
					}
					CommitLocalRecoveryWorld(world, binding, log, pending, role, records[0].Active, session);
					return;
				}
				// Full-chest virtual PendingRecovery crash at WorldStoragePrepared: slot holds an unrelated item while bottle is absent from world.
				if (pending.Exchange.Store == null && pending.Exchange.Receive is { } virtualRec &&
					!pending.Exchange.HasOrdinaryCompanion && !HasLiveContainerAnywhere(virtualRec.Container)) {
					CommitLocalRecoveryWorld(world, binding, log, pending, role, records[0].Active, session);
					return;
				}
				CommitLocalRecoveryCancel(binding, log, pending, role, session);
				return;
			}

			// Chest missing or generation mismatched after rollback:
			// Pure Receive with no live copy commits & delivers; Store/Swap cancels & returns flask.
			if (pending.Exchange.Store == null && pending.Exchange.Receive is { } rec &&
				!pending.Exchange.HasOrdinaryCompanion && !HasLiveContainerAnywhere(rec.Container))
				CommitLocalRecoveryWorld(world, binding, log, pending, role, records[0].Active, session);
			else
				CommitLocalRecoveryCancel(binding, log, pending, role, session);
		}), TaskScheduler.Default);
	}

	private static void RecoverOrdinaryCompanionNull(WorldFileData world, Journal.Binding binding, Journal.Result log,
		PotionStorageLedger pending, PotionStorageRole role, long session)
	{
		Task.Run(() => {
			lock (WorldPotionCustody.NativeSaveGate) {
				try {
					var verified = Prove(world, pending, pending.Exchange.ChestBefore, saveIfChanged: false);
					if (verified == null) return false;
					var known = new PotionStorageLedger.Evidence(verified.NativeHash, verified.SidecarHash, verified.NativeHash, verified.SidecarHash);
					return Journal.CommitBatch(binding, log, pending.WorldRecords(Journal.Stage.WorldStorageCanceled, known))
						.State == Journal.ReadState.Valid;
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			if (task.IsCompletedSuccessfully && task.Result) {
				InvalidateReconciled();
				FinishLocalRecoveryRole(pending, role, publish: false, session);
			}
			else {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
			}
		}), TaskScheduler.Default);
	}

	private static void CommitLocalRecoveryWorld(WorldFileData world, Journal.Binding binding, Journal.Result log,
		PotionStorageLedger pending, PotionStorageRole role, TagCompound prepActive, long session)
	{
		Task<bool> commitTask = pending.Exchange.HasOrdinaryCompanion
			? Task.Run(() => {
				try {
					PotionStorageLedger.Evidence evidence;
					lock (WorldPotionCustody.NativeSaveGate) {
						var recorded = Prove(world, pending, pending.Exchange.ChestAfter, saveIfChanged: true);
						if (recorded == null) return false;
						evidence = new(prepActive?.GetString("nativeBefore") ?? "", prepActive?.GetString("sidecarBefore") ?? "",
							recorded.NativeHash, recorded.SidecarHash);
					}
					return Journal.CommitBatch(binding, log, pending.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence))
						.State == Journal.ReadState.Valid;
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
			})
			: Leaves.RunLeaf(() => {
				try {
					var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
					return Journal.CommitBatch(binding, log, pending.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence))
						.State == Journal.ReadState.Valid;
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
			});
		commitTask.ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			if (pending.Exchange.Receive is { } rec)
				RemovePendingRecovery(rec.Container, rec.Before);
			FinishLocalRecoveryRole(pending, role, publish: true, session);
		}), TaskScheduler.Default);
	}

	private static void CommitLocalRecoveryCancel(Journal.Binding binding, Journal.Result log, PotionStorageLedger pending,
		PotionStorageRole role, long session)
	{
		Leaves.RunLeaf(() => {
			try {
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				return Journal.CommitBatch(binding, log, pending.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence))
					.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			InvalidateReconciled();
			FinishLocalRecoveryRole(pending, role, publish: false, session);
		}), TaskScheduler.Default);
	}

	private static void FinishLocalRecoveryRole(PotionStorageLedger pending, PotionStorageRole role, bool publish, long session)
	{
		Action<PotionStorageRole.Receipt> done = receipt => {
			if (!Leaves.IsCurrent(session)) return;
			_recoveryBusy = false;
			if (receipt != null && !ReferenceEquals(role.Pending, pending)) {
				ResetRecoveryRetry();
				if (publish) Recipe.FindRecipes();
			}
			else RecordRecoveryFailure(pending.Exchange.Action);
		};
		if (publish) role.PublishAsync(pending, done);
		else role.CancelAsync(pending, done);
	}

	private static void LogRecoveryWarning(Guid action, Exception error)
	{
		string warning = $"{action}:{error.GetType().Name}:{error.Message}";
		if (_lastRecoveryWarning != warning) {
			_lastRecoveryWarning = warning;
			NoitaWorldMod.Instance.Logger.Warn("The shared chest could not yet verify its recovery checkpoint.", error);
		}
	}

	private static void ResetRecoveryRetry()
	{
		_recoveryAction = Guid.Empty;
		_recoveryFailures = 0;
		_nextRecoveryCheck = 0;
		_lastRecoveryWarning = null;
	}

	private static void RecordRecoveryFailure(Guid action)
	{
		bool same = _recoveryAction == action;
		_recoveryFailures = same ? _recoveryFailures + 1 : 1;
		_recoveryAction = action;
		uint delay = Math.Min(RecoveryBaseFrames << Math.Min(_recoveryFailures - 1, 5), MaxRecoveryRetryFrames);
		_nextRecoveryCheck = Main.GameUpdateCount + delay;
	}

	internal sealed record Recovery(PotionChestOpening.Open Open, PotionStorageLedger Transfer, Journal.Stage State,
		PotionChestDisk.Receipt Before);

	internal static Recovery FindRecoverable(NetworkPeer peer, Guid group)
	{
		// Read .world journal FIRST without requiring live Chest or Endpoints (prevents soft-lock when a new Chest rolled back).
		if (peer.PerkCharacter == Guid.Empty || Main.ActiveWorldFileData is not { } world ||
			TWorld.Instance is not { } live || !WorldPotionCustody.TryRead(out _, out var log, bypassCache: true))
			return null;
		string action = group.ToString("N");
		var rows = log.Snapshot.Entries.Where(row => row.Owner == peer.PerkCharacter &&
			row.Stage is Journal.Stage.WorldStoragePrepared or Journal.Stage.WorldStorageCommitted or Journal.Stage.WorldStorageCanceled &&
			row.Active?.GetCompound("transaction").GetCompound("exchange").GetString("action") == action).Take(3).ToArray();
		if (rows.Length is < 1 or > 2) return null;
		var transfer = PotionStorageLedger.Read(rows[0], out _);
		var proof = rows[0].Active;
		var provisional = new PotionStorageLedger.Evidence(proof.GetString("nativeBefore"), proof.GetString("sidecarBefore"));
		var expected = transfer.WorldRecords(rows[0].Stage, provisional);
		if (transfer.Exchange.World != world.UniqueId || transfer.Exchange.Action != group || expected.Length != rows.Length ||
			rows.Any(row => row.Stage != rows[0].Stage || !expected.Any(match => Journal.SameTransaction(row, match)) ||
				!PotionStorageLedger.Read(row, out _).Same(transfer)))
			return null;

		PotionChestOpening.Open open = null;
		if (transfer.Kind == PotionStorageLedger.StorageKind.NativeChest &&
			(!Endpoints.TryGetValue((transfer.X, transfer.Y), out var endpoint) || endpoint == transfer.Endpoint)) {
			int index = Chest.FindChest(transfer.X, transfer.Y);
			if (index >= 0 && Main.chest[index] is { } chest && Main.tile[transfer.X, transfer.Y] is { HasTile: true } tile) {
				if (!Endpoints.ContainsKey((transfer.X, transfer.Y))) Endpoints[(transfer.X, transfer.Y)] = transfer.Endpoint;
				open = new PotionChestOpening.Open(peer, Main.player[peer.Guard.Sender], world, live, chest, index,
					transfer.X, transfer.Y, tile.TileType, tile.TileFrameX, tile.TileFrameY, Guid.Empty);
			}
		}
		return new(open, transfer, rows[0].Stage,
			new(world.UniqueId, transfer.X, transfer.Y, transfer.Slot, null, transfer.Endpoint, provisional.NativeBefore, provisional.SidecarBefore));
	}

	internal static bool ContinuePreparedServer(PotionChestOpening.Open open, PotionStorageLedger transfer)
	{
		if (NativeGoldSaving.Active) return false;
		if (ActualSlot(open, transfer, after: true)) return true;
		if (!ActualSlot(open, transfer, after: false)) return false;
		var item = transfer.Exchange.ChestAfter;
		Ledger.SetCustodySlot(open.Chest, transfer.Slot, item != null ? ItemIO.Load(item) : new Item());
		return true;
	}

	internal static bool CancelServer(PotionChestOpening.Open open, PotionStorageLedger transfer,
		PotionChestDisk.Receipt initial)
	{
		if (NativeGoldSaving.Active || !WorldPotionCustody.TryRead(out var binding, out var log)) return false;
		PotionStorageLedger.Evidence evidence;
		if (transfer.Exchange.HasOrdinaryCompanion) {
			if (open == null || initial == null || !ActualSlot(open, transfer, after: false)) return false;
			var current = Prove(open.File, transfer, transfer.Exchange.ChestBefore, saveIfChanged: false);
			if (current == null || initial.Endpoint != current.Endpoint || !ActualSlot(open, transfer, after: false)) return false;
			evidence = new(initial.NativeHash, initial.SidecarHash, current.NativeHash, current.SidecarHash);
		}
		else {
			evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
		}
		var canceled = transfer.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence);
		if (canceled.Any(row => log.Snapshot.Find(row.Action) is { Stage: not Journal.Stage.WorldStorageCanceled }))
			return false;
		bool ok = Journal.CommitBatch(binding, log, canceled).State == Journal.ReadState.Valid;
		if (ok) InvalidateReconciled();
		return ok;
	}

	internal static PotionStorageLedger PlanServer(PotionChestOpening.Open open, Guid action, int slot, Item cursor, int roleSlot)
	{
		if (Main.netMode != NetmodeID.Server || !Program.IsMainThread || (uint)slot >= Chest.maxItems ||
			open.Peer.PerkCharacter == Guid.Empty || !EnsureReconciled(open.World) || !Current(open.File, open.World, open.Chest) ||
			!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(open.File) ||
			!WorldPotionCustody.TryRead(out _, out var log))
			return null;
		var exchange = PotionStorageExchange.Plan(action, open.File.UniqueId, open.Peer.PerkCharacter, open.Chest.item[slot], cursor);
		if (exchange == null) return null;
		if (exchange.Store is { } s && WorldPotionCustody.IsContainerPaused(s.Container) ||
			exchange.Receive is { } r && WorldPotionCustody.IsContainerPaused(r.Container))
			return null;
		bool exists = Endpoints.TryGetValue((open.X, open.Y), out Guid endpoint);
		if (exchange.Receive is { } take && (!exists ||
			!PotionStorageLedger.IsStoredAt(log.Snapshot, take.Container, take.Before, open.X, open.Y, endpoint)))
			return null;
		if (!exists) Endpoints.Add((open.X, open.Y), endpoint = Guid.NewGuid());
		return new(exchange, open.X, open.Y, slot, endpoint, roleSlot);
	}

	internal static Task<PotionChestDisk.Receipt> CheckServerSlot(PotionChestOpening.Open open,
		PotionStorageLedger transfer, bool after) => Task.Run(() => {
			lock (WorldPotionCustody.NativeSaveGate) {
				try {
					if (!ReferenceEquals(Main.ActiveWorldFileData, open.File) || !ReferenceEquals(TWorld.Instance, open.World))
						return null;
					return Prove(open.File, transfer, after ? transfer.Exchange.ChestAfter : transfer.Exchange.ChestBefore, saveIfChanged: true);
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
					NoitaWorldMod.Instance.Logger.Warn("The shared chest could not verify the dedicated native save.", error);
					return null;
				}
			}
		});

	internal static bool PrepareServer(PotionChestOpening.Open open, PotionStorageLedger transfer, PotionChestDisk.Receipt previous)
	{
		if (!Current(open.File, open.World, open.Chest) || previous.Endpoint != transfer.Endpoint ||
			!WorldPotionCustody.TryRead(out var binding, out var log) || NativeGoldSaving.Active ||
			!SameItem(previous.Item, transfer.Exchange.ChestBefore) ||
			!ActualSlot(open, transfer, after: false))
			return false;
		var evidence = new PotionStorageLedger.Evidence(previous.NativeHash, previous.SidecarHash);
		var entries = transfer.WorldRecords(Journal.Stage.WorldStoragePrepared, evidence);
		if (Journal.CommitBatch(binding, log, entries).State != Journal.ReadState.Valid)
			return false;
		var item = transfer.Exchange.ChestAfter;
		Ledger.SetCustodySlot(open.Chest, transfer.Slot, item != null ? ItemIO.Load(item) : new Item());
		return true;
	}

	internal static bool CommitServer(PotionChestOpening.Open open, PotionStorageLedger transfer,
		PotionChestDisk.Receipt before, PotionChestDisk.Receipt after)
	{
		if (!Current(open.File, open.World, open.Chest) || after.Endpoint != transfer.Endpoint ||
			!SameItem(after.Item, transfer.Exchange.ChestAfter) || !ActualSlot(open, transfer, after: true) ||
			!WorldPotionCustody.TryRead(out var binding, out var log))
			return false;
		var evidence = new PotionStorageLedger.Evidence(before.NativeHash, before.SidecarHash, after.NativeHash, after.SidecarHash);
		var entries = transfer.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence);
		return Journal.CommitBatch(binding, log, entries).State == Journal.ReadState.Valid;
	}

	internal static bool ActualSlot(PotionChestOpening.Open open, PotionStorageLedger transfer, bool after) =>
		open != null && Current(open.File, open.World, open.Chest) &&
		PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(open.Chest.item[transfer.Slot])) ==
			PotionStorageLedger.Digest(after ? transfer.Exchange.ChestAfter : transfer.Exchange.ChestBefore);

	private static PotionChestDisk.Receipt Prove(WorldFileData world, PotionStorageLedger transfer, TagCompound expected, bool saveIfChanged)
	{
		PotionChestDisk.Receipt Inspect()
		{
			var proof = PotionChestDisk.Read(world.Path, world.UniqueId, transfer.X, transfer.Y, transfer.Slot);
			return proof.Endpoint == transfer.Endpoint && SameItem(proof.Item, expected) ? proof : null;
		}
		try {
			if (Inspect() is { } existing) return existing;
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error) && saveIfChanged) { }
		if (!saveIfChanged || NativeGoldSaving.Active || !ReferenceEquals(Main.ActiveWorldFileData, world)) return null;
		WorldFile.SaveWorld();
		return Inspect();
	}

	private static bool SameItem(PotionChestDisk.Slot current, TagCompound expected)
	{
		if (current.ItemData is { } overlay)
			return PotionStorageLedger.ItemDigest(overlay) == PotionStorageLedger.Digest(expected);
		if (expected == null)
			return current.Stack == 0;
		return expected.GetString("mod") == "Terraria" && !expected.ContainsKey("modPrefixMod") &&
			expected.GetList<TagCompound>("globalData").Count == 0 && !expected.GetBool("fav") &&
			current.Type == expected.GetInt("id") && current.Prefix == expected.GetByte("prefix") &&
			current.Stack == (expected.TryGet("stack", out int stack) ? stack : 1);
	}

	private static bool Current(WorldFileData world, TWorld live, Chest chest)
	{
		int found = Chest.FindChest(chest.x, chest.y);
		return ReferenceEquals(Main.ActiveWorldFileData, world) && ReferenceEquals(TWorld.Instance, live) &&
			found >= 0 && ReferenceEquals(Main.chest[found], chest);
	}
}
