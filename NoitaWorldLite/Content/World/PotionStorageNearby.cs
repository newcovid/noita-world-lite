using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;

namespace NoitaWorld.Content.World;

/// <summary>Keep a named capsule in its role until a native nearby chest has won a strictly directed move.</summary>
public sealed class PotionStorageNearby : ModSystem
{
	private ILHook _quickStack;
	private static Func<int, bool> _usesChest;
	private static Func<Item, Item, bool> _sameItem;
	private enum Step { Original, Next, Wait }
	private sealed record Continuation(WorldFileData File, Player Player, int Next, Guid Transfer,
		Guid Action = default, ushort Sequence = 0);
	private sealed record SourceLoop(Instruction Initial, Instruction Eligible, Instruction Next, VariableDefinition Slot,
		bool VoidVault, bool Networked);
	private static Continuation _waiting, _resuming;

	public override void Load()
	{
		if (typeof(Player).Module.ModuleVersionId != PotionStorageChestBatch.ReviewedHost) return;
		try {
			const BindingFlags access = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
			_usesChest = typeof(Chest).GetMethod("IsPlayerInChest", access).CreateDelegate<Func<int, bool>>();
			_sameItem = typeof(Item).GetMethod("IsTheSameAs", access).CreateDelegate<Func<Item, Item, bool>>();
			if (!Main.dedServ)
				_quickStack = new(typeof(Player).GetMethod(nameof(Player.QuickStackAllChests), Type.EmptyTypes), BindNearby);
			if (Main.dedServ) On_Chest.ServerPlaceItem += ServerPlace;
		}
		catch (Exception error) {
			Mod.Logger.Warn("The native nearby chest stack entry point could not be bound.", error);
		}
	}

	public override void Unload()
	{
		_quickStack?.Dispose();
		if (Main.dedServ) On_Chest.ServerPlaceItem -= ServerPlace;
		ClearWorld();
	}

	public override void ClearWorld() => _waiting = _resuming = null;

	private static void BindNearby(ILContext il)
	{
		// Magic Storage adds a terminal pass around the original Void branches. Fix the actual host
		// control-flow shape before emitting any changes so its additional instructions keep their paths.
		var start = Find(il, i => i.MatchLdarg(0) && Calls(i.Next, typeof(Player), "GetNearbyContainerProjectilesList"));
		var nativeWorld = Find(il, i => i.MatchLdsfld(typeof(Main), nameof(Main.netMode)) &&
			i.Next.MatchLdcI4(NetmodeID.MultiplayerClient) && i.Next.Next.OpCode.Code is Code.Bne_Un or Code.Bne_Un_S);
		var tail = il.Instrs.Last();
		if (tail.OpCode != OpCodes.Ret) throw new InvalidDataException("Native nearby stack does not end in its expected return.");
		SourceLoop[] loops = [
			FindLoop(il, 16, voidVault: false, networked: true),
			FindLoop(il, 17, voidVault: true, networked: true),
			FindLoop(il, 18, voidVault: false, networked: false),
			FindLoop(il, 20, voidVault: true, networked: false),
		];

		var cursor = new ILCursor(il);
		var worldBranch = il.DefineLabel(nativeWorld);
		var done = il.DefineLabel(tail);
		cursor.Goto(start, MoveType.AfterLabel);
		cursor.EmitDelegate(() => _resuming != null);
		cursor.Emit(OpCodes.Brtrue, worldBranch);
		foreach (var loop in loops) {
			BindStart(il, loop);
			if (loop.Networked) BindDispatched(il, loop);
			BindSlot(il, loop, done);
		}
	}

	private static Instruction Find(ILContext il, Func<Instruction, bool> predicate)
	{
		var matches = il.Instrs.Where(predicate).Take(2).ToArray();
		return matches.Length == 1 ? matches[0] : throw new InvalidDataException("The native nearby stack has an ambiguous original branch.");
	}

	private static bool Calls(Instruction instruction, Type owner, string name) =>
		instruction is { Operand: MethodReference method } && method.DeclaringType?.FullName == owner.FullName && method.Name == name;

	private static SourceLoop FindLoop(ILContext il, int local, bool voidVault, bool networked)
	{
		int first = voidVault ? 0 : 10;
		var initial = Find(il, i => i.Previous != null && i.Previous.MatchLdcI4(first) && i.MatchStloc(local)).Previous;
		var guard = Find(il, i => Calls(i, typeof(Item), "get_IsACoin") && i.Previous.Previous.MatchLdloc(local) &&
			i.Next.OpCode.Code is Code.Brtrue or Code.Brtrue_S).Next;
		var next = guard.Operand switch { ILLabel label => label.Target, Instruction item => item, _ => null };
		var eligible = guard.Next;
		if (next == null || !next.MatchLdloc(local) || !(networked ? eligible.MatchLdcI4(MessageID.SyncEquipment) : eligible.MatchLdarg(0)) ||
			networked && (voidVault ? !next.Previous.MatchStfld(typeof(Player), nameof(Player.disableVoidBag)) :
				next.Previous.OpCode != OpCodes.Stelem_I1))
			throw new InvalidDataException("The native nearby stack changed its source check or stock inventory flag.");
		return new(initial, eligible, next, il.Body.Variables[local], voidVault, networked);
	}

	private static void BindStart(ILContext il, SourceLoop loop)
	{
		var cursor = new ILCursor(il);
		loop.Initial.OpCode = OpCodes.Nop;
		loop.Initial.Operand = null;
		cursor.Goto(loop.Initial, MoveType.After);
		if (loop.Networked && !loop.VoidVault) {
			cursor.Emit(OpCodes.Ldarg_0);
			cursor.EmitDelegate((Player player) => Math.Min(PotionStorageCarrier.InventorySlots,
				NetworkPotionNearby.Start(player, _resuming?.Next ?? 10, _resuming?.Action ?? Guid.Empty, _resuming?.Sequence ?? 0)));
		}
		else cursor.EmitDelegate(() => {
			int source = _resuming?.Next ?? 10;
			if (!loop.VoidVault) return Math.Min(PotionStorageCarrier.InventorySlots, source);
			return loop.Networked && NetworkPotionNearby.SuppressVoid ? Chest.maxItems :
				Math.Max(0, source - PotionStorageCarrier.InventorySlots);
		});
	}

	private static void BindDispatched(ILContext il, SourceLoop loop)
	{
		var cursor = new ILCursor(il);
		// The skip branches keep their original increment. Only native send/flag fall-through is evidence of dispatch.
		cursor.Goto(loop.Next, MoveType.Before);
		cursor.Emit(OpCodes.Ldloc, loop.Slot);
		cursor.EmitDelegate((int slot) => NetworkPotionNearby.Dispatched(loop.VoidVault ? PotionStorageCarrier.Void(slot) : slot));
	}

	private static void BindSlot(ILContext il, SourceLoop loop, ILLabel done)
	{
		var cursor = new ILCursor(il);
		cursor.Goto(loop.Eligible, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldloc, loop.Slot);
		cursor.EmitDelegate<Func<Player, int, Step>>((player, slot) =>
			TryStore(player, loop.VoidVault ? PotionStorageCarrier.Void(slot) : slot, loop.Networked));
		cursor.Emit(OpCodes.Switch, new[] { il.DefineLabel(loop.Eligible), il.DefineLabel(loop.Next), done });
	}

	private static Step TryStore(Player player, int sourceSlot, bool networked)
	{
		var item = PotionStorageCarrier.Read(player, sourceSlot);
		bool managed = PotionStorageExchange.IsManaged(item);
		if (networked) {
			bool hadSegment = NetworkPotionNearby.HasLocalSegment;
			if (NetworkPotionNearby.MayDispatch(player, sourceSlot, managed)) return Step.Original;
			return hadSegment ? Step.Wait : Step.Next;
		}
		if (!managed) return Step.Original;
		if (player.chest != -1 || !ReferenceEquals(player, Main.LocalPlayer) || player.dead) return Step.Next;
		if (_waiting != null || player.GetModPlayer<PotionStorageRole>().Waiting) return Step.Wait;
		if (!TryFindNear(player.Center, item, out var chest, out _, out int destination)) return Step.Next;
		var role = player.GetModPlayer<PotionStorageRole>();
		if (PotionStorageChest.MoveBatchLocal(player, chest, destination, sourceSlot)) {
			var group = role.Pending.Exchange.Action;
			_waiting = new(Main.ActiveWorldFileData, player, sourceSlot + 1, group);
			return Step.Wait;
		}
		if (PotionStorageExchange.IsManaged(chest.item[destination]))
			Chest.VisualizeChestTransfer(player.Center, NativeCenter(chest), item, 1);
		return Step.Next;
	}

	internal static Vector2 NativeCenter(Chest chest) => new(chest.x * 16 + 16, chest.y * 16 + 16);

	internal static bool TryFindNear(Vector2 origin, Item item, out Chest picked, out int chestIndex, out int chestSlot)
	{
		for (int index = 0; index < Main.chest.Length; index++) {
			var candidate = Main.chest[index];
			if (candidate == null || _usesChest(index) || Chest.IsLocked(candidate.x, candidate.y) ||
				Vector2.Distance(origin, NativeCenter(candidate)) >= 600f)
				continue;
			// This item is maxStack 1 and its own stacking hook forbids combining identities.
			if (!Array.Exists(candidate.item, sample => !sample.IsAir && _sameItem(item, sample))) continue;
			int slot = Array.FindIndex(candidate.item, target => target.type == ItemID.None || target.stack == 0);
			if (slot < 0) continue;
			picked = candidate;
			chestIndex = index;
			chestSlot = slot;
			return true;
		}
		picked = null;
		chestIndex = chestSlot = -1;
		return false;
	}

	private static void ServerPlace(On_Chest.orig_ServerPlaceItem original, int player, int nativeSlot)
	{
		if ((uint)player < Main.player.Length && Main.player[player] is { } actor) {
			int ordinal = nativeSlot - PlayerItemSlotID.Bank4_0;
			int inventory = nativeSlot - PlayerItemSlotID.Inventory0;
			if ((uint)ordinal < Chest.maxItems && PotionStorageExchange.IsManaged(actor.bank4.item[ordinal]) ||
				(uint)inventory < PotionStorageCarrier.InventorySlots && PotionStorageExchange.IsManaged(actor.inventory[inventory]))
				return;
		}
		original(player, nativeSlot);
		NetworkPotionNearby.FinishStock(player, nativeSlot);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient && NetworkPotionNearby.Advance() is { } network) {
			Resume(new(Main.ActiveWorldFileData, Main.LocalPlayer, network.Start, Guid.Empty, network.Action, network.Sequence));
			return;
		}
		if (_waiting is not { } state) return;
		var player = state.Player;
		if (Main.gameMenu || player.chest != -1 || player.dead || !ReferenceEquals(player, Main.LocalPlayer) ||
			!ReferenceEquals(state.File, Main.ActiveWorldFileData)) {
			_waiting = null;
			return;
		}
		if (NetworkPotionStorage.WaitingFor(state.Transfer)) return;
		_waiting = null;
		Resume(state);
	}

	private static void Resume(Continuation state)
	{
		try {
			_resuming = state;
			state.Player.QuickStackAllChests();
		}
		finally { _resuming = null; }
	}
}
