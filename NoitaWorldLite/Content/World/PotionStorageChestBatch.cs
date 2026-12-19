using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.UI;
using CandidateCursor = System.Collections.Generic.Dictionary<int, int>.Enumerator;
using OpenBatch = NoitaWorld.Content.Multiplayer.PotionStorageWire.OpenBatch;

namespace NoitaWorld.Content.World;

/// <summary>Continue the native chest button at the first source the original loop has not processed.</summary>
public sealed class PotionStorageChestBatch : ModSystem
{
	internal static readonly Guid ReviewedHost = new("7b8a9f2a-b51f-4957-bcbc-cf6609b474c8");
	private enum Step { Original, Next, Wait, NextEmpty }

	private sealed record Continuation(WorldFileData File, NetworkPeer Peer, Player Player, Chest Chest, OpenBatch Kind, int Next,
		ContainerTransferContext Context, Guid Group, QuickContinuation Quick = null);

	private sealed record QuickContinuation(List<int> EmptySlots, Dictionary<int, int> Candidates, bool[] Changed,
		int EmptyIndex, int Slot, CandidateCursor CandidatesAfterSource);
	private static Continuation _waiting, _resuming;
	private ILHook _loot, _deposit, _quick;

	public override void Load()
	{
		if (Main.dedServ || typeof(ChestUI).Module.ModuleVersionId != ReviewedHost) return;
		_loot = Bind(nameof(ChestUI.LootAll), Type.EmptyTypes, BindLoot);
		_deposit = Bind(nameof(ChestUI.DepositAll), [typeof(ContainerTransferContext)], BindDeposit);
		_quick = Bind(nameof(ChestUI.QuickStack), [typeof(ContainerTransferContext), typeof(bool)], BindQuick);
	}

	private ILHook Bind(string name, Type[] arguments, ILContext.Manipulator attach)
	{
		try {
			var method = typeof(ChestUI).GetMethod(name, arguments) ?? throw new MissingMethodException(typeof(ChestUI).FullName, name);
			return new(method, attach);
		}
		catch (Exception error) {
			Mod.Logger.Warn($"The native chest {name} function could not be bound to its reviewed loop.", error);
			return null;
		}
	}

	public override void Unload()
	{
		_quick?.Dispose();
		_deposit?.Dispose();
		_loot?.Dispose();
		ClearWorld();
	}

	public override void ClearWorld() => _waiting = _resuming = null;

	internal static Instruction At(ILContext il, int offset, OpCode expected)
	{
		var instruction = il.Instrs.SingleOrDefault(i => i.Offset == offset);
		if (instruction == null || instruction.OpCode != expected)
			throw new InvalidDataException($"The original {il.Method.Name} no longer has its reviewed instruction at {offset:X4}.");
		return instruction;
	}

	private static void BindLoot(ILContext il)
	{
		var cursor = new ILCursor(il);
		var initial = At(il, 0x0031, OpCodes.Ldc_I4_0);
		var firstWrite = At(il, 0x0047, OpCodes.Ldloc_3);
		var next = il.DefineLabel(At(il, 0x00A1, OpCodes.Ldloc_S));
		var done = il.DefineLabel(At(il, 0x00AD, OpCodes.Ret));

		initial.OpCode = OpCodes.Nop;
		initial.Operand = null;
		cursor.Goto(initial, MoveType.After);
		cursor.EmitDelegate(() => LootStart());
		cursor.Goto(firstWrite, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc_1);
		cursor.Emit(OpCodes.Ldloc_3);
		cursor.Emit(OpCodes.Ldloc_S, il.Body.Variables[4]);
		cursor.EmitDelegate<Func<Player, Chest, int, Step>>(Take);
		cursor.Emit(OpCodes.Switch, new[] { il.DefineLabel(firstWrite), next, done });
	}

	private static void BindDeposit(ILContext il)
	{
		var cursor = new ILCursor(il);
		var beforeCoins = At(il, 0x0015, OpCodes.Ldloc_0);
		var initial = At(il, 0x00BC, OpCodes.Ldc_I4_S);
		var sound = At(il, 0x0642, OpCodes.Ldc_I4_7);
		var next = il.DefineLabel(At(il, 0x088D, OpCodes.Ldloc_1));
		var done = il.DefineLabel(At(il, 0x0899, OpCodes.Ret));
		var loop = il.DefineLabel(initial);

		initial.OpCode = OpCodes.Nop;
		initial.Operand = null;
		cursor.Goto(initial, MoveType.After);
		cursor.EmitDelegate(() => DepositStart());
		cursor.Goto(beforeCoins, MoveType.AfterLabel);
		cursor.EmitDelegate(() => _resuming is { Kind: OpenBatch.Deposit });
		cursor.Emit(OpCodes.Brtrue, loop);

		cursor.Goto(sound, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc_0);
		cursor.Emit(OpCodes.Ldloc_1);
		cursor.Emit(OpCodes.Ldloc_S, il.Body.Variables[5]);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<Player, int, int, ContainerTransferContext, Step>>(Store);
		cursor.Emit(OpCodes.Switch, new[] { il.DefineLabel(sound), next, done });
	}

	private static void BindQuick(ILContext il)
	{
		var cursor = new ILCursor(il);
		var begin = At(il, 0x0039, OpCodes.Ldarg_1);
		var inspectEmpty = At(il, 0x0432, OpCodes.Ldc_I4_1);
		var getEnumerator = At(il, 0x0452, OpCodes.Callvirt);
		var sound = At(il, 0x049F, OpCodes.Ldc_I4_7);
		var sync = At(il, 0x05D0, OpCodes.Ldc_I4_S);
		var loop = il.DefineLabel(At(il, 0x05AC, OpCodes.Ldloc_S));
		var nextEmpty = il.DefineLabel(At(il, 0x05A6, OpCodes.Ldloc_S));
		var nextSource = il.DefineLabel(At(il, 0x058A, OpCodes.Ldloca_S));
		var afterSync = il.DefineLabel(At(il, 0x05F0, OpCodes.Ldloc_S));
		var done = il.DefineLabel(At(il, 0x0621, OpCodes.Ret));
		var original = cursor.DefineLabel();
		var pause = cursor.DefineLabel();
		var filled = cursor.DefineLabel();
		var variables = il.Body.Variables;

		// The original setup has already acquired its player, role inventory and visual context.
		// Restore only the locals the stock empty-slot loop needs after a durable handover.
		cursor.Goto(begin, MoveType.AfterLabel);
		cursor.EmitDelegate(() => _resuming?.Quick != null);
		cursor.Emit(OpCodes.Brfalse, original);
		cursor.EmitDelegate(() => _resuming.Chest.item);
		cursor.Emit(OpCodes.Stloc, variables[5]);
		cursor.EmitDelegate(() => _resuming.Quick.EmptySlots);
		cursor.Emit(OpCodes.Stloc, variables[8]);
		cursor.EmitDelegate(() => _resuming.Quick.Candidates);
		cursor.Emit(OpCodes.Stloc, variables[9]);
		cursor.EmitDelegate(() => _resuming.Quick.Changed);
		cursor.Emit(OpCodes.Stloc, variables[11]);
		cursor.EmitDelegate(() => _resuming.Next);
		cursor.Emit(OpCodes.Stloc, variables[30]);
		cursor.Emit(OpCodes.Br, loop);
		cursor.MarkLabel(original);

		cursor.Goto(inspectEmpty, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc_S, variables[31]);
		cursor.EmitDelegate((int slot) => _resuming?.Quick != null && _resuming.Chest.item[slot].stack > 0);
		cursor.Emit(OpCodes.Brtrue, nextEmpty);

		cursor.Goto(getEnumerator, MoveType.AfterLabel);
		cursor.Remove();
		cursor.Emit(OpCodes.Ldloc_S, variables[30]);
		cursor.EmitDelegate<Func<Dictionary<int, int>, int, CandidateCursor>>(QuickCandidates);

		cursor.Goto(sound, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc_0);
		cursor.Emit(OpCodes.Ldloc_1);
		cursor.Emit(OpCodes.Ldloc_S, variables[31]);
		cursor.Emit(OpCodes.Ldloc_S, variables[32]);
		cursor.Emit(OpCodes.Ldloc_S, variables[34]);
		cursor.Emit(OpCodes.Ldloc_S, variables[8]);
		cursor.Emit(OpCodes.Ldloc_S, variables[9]);
		cursor.Emit(OpCodes.Ldloc_S, variables[11]);
		cursor.Emit(OpCodes.Ldloc_S, variables[30]);
		cursor.Emit(OpCodes.Ldloc_S, variables[23]);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<Player, Item[], int, bool, KeyValuePair<int, int>, List<int>, Dictionary<int, int>,
			bool[], int, CandidateCursor, ContainerTransferContext, Step>>(QuickStore);
		cursor.Emit(OpCodes.Switch, new[] { il.DefineLabel(sound), nextSource, pause, filled });
		cursor.Emit(OpCodes.Br, nextSource);
		cursor.MarkLabel(pause);
		cursor.Emit(OpCodes.Leave, done);
		cursor.MarkLabel(filled);
		cursor.Emit(OpCodes.Leave, nextEmpty);

		// Preserve the stock broadcasts for ordinary rows and let the authority publish its own identity rows.
		cursor.Goto(sync, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc_S, variables[37]);
		cursor.EmitDelegate<Func<int, bool>>(SkipQuickSync);
		cursor.Emit(OpCodes.Brtrue, afterSync);
	}

	private static CandidateCursor QuickCandidates(Dictionary<int, int> candidates, int emptyIndex)
	{
		var current = _resuming?.Quick;
		return current != null && current.EmptyIndex == emptyIndex ? current.CandidatesAfterSource : candidates.GetEnumerator();
	}

	private static bool SkipQuickSync(int slot)
	{
		int index = Main.LocalPlayer.chest;
		return (uint)index < Main.chest.Length && Main.chest[index] is { } chest &&
			(PotionStorageExchange.IsManaged(chest.item[slot]) || NetworkPotionStorage.LockNativeSlot(chest.x, chest.y, slot));
	}

	private static Step QuickStore(Player player, Item[] inventory, int slot, bool empty, KeyValuePair<int, int> candidate,
		List<int> emptySlots, Dictionary<int, int> candidates, bool[] changed, int emptyIndex,
		CandidateCursor candidateCursor, ContainerTransferContext context)
	{
		if (!ReferenceEquals(player.inventory, inventory) || (uint)player.chest >= Main.chest.Length ||
			!PotionStorageExchange.IsManaged(inventory[candidate.Key])) return Step.Original;
		var chest = Main.chest[player.chest];
		if (!empty || !AuthorizeLocal(player, chest, slot, candidate.Key, OpenBatch.QuickStack)) return Step.Next;
		var quick = new QuickContinuation(emptySlots, candidates, changed, emptyIndex, slot, candidateCursor);
		var step = Transfer(player, chest, slot, candidate.Key, OpenBatch.QuickStack, emptyIndex, context, quick);
		return step == Step.Next && !chest.item[slot].IsAir ? Step.NextEmpty : step;
	}

	private static void SyncOrdinaryQuickPrefix(Player player, bool[] changed)
	{
		for (int slot = 0; slot < changed.Length; slot++) {
			if (changed[slot] && !SkipQuickSync(slot))
				NetMessage.SendData(MessageID.SyncChestItem, -1, -1, null, player.chest, slot);
		}
		Array.Clear(changed);
	}

	private static int LootStart() => _resuming is { Kind: OpenBatch.Loot } state ? state.Next : 0;
	private static int DepositStart() => _resuming is { Kind: OpenBatch.Deposit } state ? state.Next : 49;

	private static Step Take(Player player, Chest chest, int index)
	{
		Item item = chest.item[index];
		if (!PotionStorageExchange.IsManaged(item)) return Step.Original;
		int roleSlot = PotionStorageChest.PickupSlot(player, item, allowVoid: true);
		return roleSlot < 0 ? Step.Next : Transfer(player, chest, index, roleSlot, OpenBatch.Loot, index + 1, default);
	}

	private static Step Store(Player player, int source, int target, ContainerTransferContext context)
	{
		if (!PotionStorageExchange.IsManaged(player.inventory[source])) return Step.Original;
		var chest = Main.chest[player.chest];
		return Transfer(player, chest, target, source, OpenBatch.Deposit, source - 1, context);
	}

	internal static bool AuthorizeLocal(Player player, Chest chest, int slot, int carrier, OpenBatch batch)
	{
		var source = PotionStorageCarrier.Read(player, carrier);
		return AuthorizeWorld(chest, slot, source, carrier, batch) &&
			(batch != OpenBatch.Loot || PotionStorageChest.PickupSlot(player, chest.item[slot], allowVoid: true) == carrier);
	}

	internal static bool AuthorizeWorld(Chest chest, int slot, Item source, int carrier, OpenBatch batch)
	{
		if (batch == OpenBatch.Loot)
			return source.IsAir && PotionStorageExchange.IsManaged(chest.item[slot]);
		if (carrier is < 10 or >= PotionStorageCarrier.InventorySlots || source.favorited ||
			!PotionStorageExchange.IsManaged(source) || chest.item[slot].stack != 0)
			return false;
		if (batch == OpenBatch.Deposit)
			return Array.FindIndex(chest.item, item => item.stack == 0) == slot;
		return chest.item.Any(item => !item.IsAir && item.netID == source.netID);
	}

	private static Step Transfer(Player player, Chest chest, int target, int carrier, OpenBatch kind, int next,
		ContainerTransferContext context, QuickContinuation quick = null)
	{
		if (_waiting != null) return Step.Wait;
		if (!ReferenceEquals(player, Main.LocalPlayer) || Main.gameMenu || player.dead ||
			!player.IsInInteractionRangeToMultiTileHitbox(chest.x, chest.y))
			return Step.Next;

		var role = player.GetModPlayer<PotionStorageRole>();
		if (role.Waiting) return Step.Wait;
		NetworkPeer peer = null;
		Guid group;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			peer = NetworkSession.Client;
			if (quick != null) SyncOrdinaryQuickPrefix(player, quick.Changed);
			group = NetworkPotionStorage.SubmitSlot(player, chest, target, carrier, kind);
		}
		else {
			if (!PotionStorageChest.MoveBatchLocal(player, chest, target, carrier)) return Step.Next;
			group = role.Pending?.Exchange.Action ?? Guid.Empty;
		}
		if (group == Guid.Empty) return Step.Next;
		_waiting = new(Main.ActiveWorldFileData, peer, player, chest, kind, next, context, group, quick);
		return Step.Wait;
	}

	public override void PostUpdateEverything()
	{
		if (_waiting is not { } state) return;
		Player player = state.Player;
		if (Main.gameMenu || player.dead || !ReferenceEquals(Main.LocalPlayer, player) ||
			!ReferenceEquals(Main.ActiveWorldFileData, state.File) ||
			(state.Peer != null && (!NetworkSession.Ready || !ReferenceEquals(state.Peer, NetworkSession.Client))) ||
			(uint)player.chest >= Main.chest.Length ||
			!ReferenceEquals(state.Chest, Main.chest[player.chest]) ||
			!player.IsInInteractionRangeToMultiTileHitbox(state.Chest.x, state.Chest.y)) {
			_waiting = null;
			return;
		}
		if (NetworkPotionStorage.WaitingFor(state.Group)) return;
		_waiting = null;
		try {
			if (state.Quick is { } quick && state.Chest.item[quick.Slot].stack > 0)
				state = state with { Next = quick.EmptyIndex + 1 };
			_resuming = state;
			switch (state.Kind) {
				case OpenBatch.Loot: ChestUI.LootAll(); break;
				case OpenBatch.Deposit: ChestUI.DepositAll(state.Context); break;
				case OpenBatch.QuickStack: ChestUI.QuickStack(state.Context); break;
			}
		}
		finally { _resuming = null; }
	}
}
