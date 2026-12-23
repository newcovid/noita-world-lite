using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>Keep world-owned bottles in their recorded Magic Storage endpoint.</summary>
public sealed partial class MagicStoragePotionCarrierGuards : ModSystem
{
	private const BindingFlags HostMethods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
	private readonly List<ILHook> _hooks = [];
	private MethodInfo _unitItems, _unitWithdraw;
	private Func<TileEntity, bool> _coreReserved;

	internal bool Installed => _hooks.Count != 0;

	internal void BindCoreReservation(Func<TileEntity, bool> isReserved) => _coreReserved = isReserved;

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("MagicStorage", out var storage)) return;
		try {
			if (!MagicStoragePotionSelection.Supported(storage))
				throw new InvalidDataException("Magic Storage loaded assembly is unavailable.");
			Assembly code = storage.Code;
			Type heart = code.GetType("MagicStorage.Components.TEStorageHeart", true);
			Type unit = code.GetType("MagicStorage.Components.TEStorageUnit", true);
			_unitItems = Method(unit, "GetItems", 0);
			_unitWithdraw = Method(unit, "TryWithdraw", 3);
			Attach(heart, "TryDeleteExactItem", 4, PatchExactDeletion);
			Attach(heart, "WithdrawManyAndDestroy", 3, PatchBulkDeletion);
			Attach(unit, "RemoveItemsAndSpawnCore", 0, PatchExtraction);
			Attach(unit, "AttemptItemTransfer", 3, PatchTransfer);
			BindTopology(code, unit, heart);
			Mod.Logger.Info($"Magic Storage ({storage.Version}) potion carrier write guards installed.");
		}
		catch (Exception error) {
			Unload();
			Mod.Logger.Warn("Could not attach Magic Storage potion carrier write guards.", error);
		}
	}

	public override void Unload()
	{
		for (int i = _hooks.Count - 1; i >= 0; i--)
			_hooks[i].Dispose();
		_hooks.Clear();
		UnbindTopology();
		_coreReserved = null;
		_unitItems = _unitWithdraw = null;
	}

	private void Attach(Type owner, string name, int parameterCount, ILContext.Manipulator patch) =>
		_hooks.Add(new ILHook(Method(owner, name, parameterCount), patch));

	private static MethodInfo Method(Type owner, string name, int parameterCount) =>
		owner.GetMethods(HostMethods).Single(method => method.Name == name && method.GetParameters().Length == parameterCount);

	private IEnumerable<Item> Items(TileEntity unit) => (IEnumerable<Item>)_unitItems.Invoke(unit, null);

	private bool Reserved(TileEntity unit) => _coreReserved?.Invoke(unit) == true;

	private void PatchExactDeletion(ILContext il)
	{
		Instruction seqCall = il.Body.Instructions.Single(op => op.OpCode == OpCodes.Call &&
			op.Operand is MethodReference { Name: "SequenceEqual" });
		if (seqCall.Next == null || !seqCall.Next.MatchBrfalse(out ILLabel nextLabel) ||
			nextLabel.Target == null || seqCall.Next.Next == null)
			throw new InvalidDataException("Unexpected Magic Storage exact deletion comparison.");
		Instruction itemRead = il.Body.Instructions.Single(op =>
			op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference { Name: "get_Item" } &&
			op.Previous != null && op.Previous.MatchLdloc(out _) &&
			op.Previous.Previous is { OpCode.Code: Code.Ldfld, Operand: FieldReference { Name: "items" } } &&
			op.Previous.Previous.Previous != null && op.Previous.Previous.Previous.MatchLdloc(out _) &&
			op.Next != null && op.Next.MatchStloc(out _));
		itemRead.Previous.Previous.Previous.MatchLdloc(out int unitLocal);
		itemRead.Next.MatchStloc(out int itemLocal);
		ILLabel next = il.DefineLabel(nextLabel.Target);
		var cursor = new ILCursor(il);
		cursor.Goto(seqCall.Next.Next, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[unitLocal]);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[itemLocal]);
		cursor.EmitDelegate<Func<TileEntity, Item, bool>>((unit, item) => {
			bool denied = Reserved(unit) || PotionStorageExchange.IsManaged(item);
			if (denied) RuntimeDiagnostics.Observer?.Event("magic_storage_carrier_exact_blocked", new { unit.Position });
			return denied;
		});
		cursor.Emit(OpCodes.Brtrue, next);
	}

	private void PatchBulkDeletion(ILContext il)
	{
		Instruction tryWithdraw = il.Body.Instructions.Single(op => op.OpCode == OpCodes.Callvirt &&
			op.Operand is MethodReference { Name: "TryWithdraw", Parameters.Count: 3 });
		Instruction isAir = il.Body.Instructions.SkipWhile(op => op != tryWithdraw).First(op =>
			op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference { Name: "get_IsAir" });
		Instruction unchanged = isAir.Next;
		if (unchanged == null || !unchanged.MatchBrtrue(out ILLabel repeat) || repeat.Target == null)
			throw new InvalidDataException("Unexpected Magic Storage bulk deletion continuation.");
		Instruction moveNext = il.Body.Instructions.Single(op => op.OpCode == OpCodes.Callvirt &&
			op.Operand is MethodReference { Name: "MoveNext" });
		if (moveNext.Previous == null || !moveNext.Previous.MatchLdloc(out _))
			throw new InvalidDataException("Unexpected Magic Storage bulk deletion enumerator.");
		// An actual failed withdrawal must advance to the next Unit.
		unchanged.Operand = il.DefineLabel(moveNext.Previous);
		var cursor = new ILCursor(il);
		cursor.Goto(tryWithdraw, MoveType.AfterLabel);
		cursor.Remove();
		cursor.EmitDelegate<Func<TileEntity, Item, bool, bool, Item>>(WithdrawForDestruction);
	}

	private Item WithdrawForDestruction(TileEntity unit, Item query, bool locked, bool keepOne)
	{
		if (Reserved(unit)) return new Item();
		var actual = Items(unit);
		if (actual.Any(item => item.type == query.type && PotionStorageExchange.IsManaged(item))) {
			// The native bulk query matches type and prefix. Select the next ordinary row
			// in the same reverse Unit order so the native mutation and sync still run.
			Item ordinary = actual.LastOrDefault(item => !item.IsAir && item.type == query.type &&
				item.prefix == query.prefix && !PotionStorageExchange.IsManaged(item));
			if (ordinary == null || !ModContent.GetInstance<MagicStoragePotionSelection>().Installed) return new Item();
			Item exact = ordinary.Clone();
			((NoitaThing)exact.ModItem).StorageSelection = true;
			Item removed = (Item)_unitWithdraw.Invoke(unit, [exact, locked, keepOne]);
			if (!removed.IsAir) query.stack -= removed.stack;
			RuntimeDiagnostics.Observer?.Event("magic_storage_carrier_bulk_candidate", new { unit.Position, removed = removed.stack });
			return removed;
		}
		return (Item)_unitWithdraw.Invoke(unit, [query, locked, keepOne]);
	}

	private void PatchExtraction(ILContext il)
	{
		var cursor = new ILCursor(il);
		ILLabel original = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<TileEntity, bool>>(unit => {
			if (Main.netMode == NetmodeID.MultiplayerClient) return false;
			bool denied = Reserved(unit) || Items(unit).Any(PotionStorageExchange.IsManaged);
			if (denied) RuntimeDiagnostics.Observer?.Event("magic_storage_carrier_extraction_blocked", new { unit.Position });
			return denied;
		});
		cursor.Emit(OpCodes.Brfalse, original);
		cursor.Emit(OpCodes.Ldnull);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(original);
	}

	private bool CanMove(TileEntity destination, TileEntity source, Item item)
	{
		if (!PotionStorageExchange.IsManaged(item)) return true;
		if (CurrentEntity(source) && CurrentEntity(destination) && HeartOf(source) is { } heart &&
			ReferenceEquals(HeartOf(destination), heart) &&
			CurrentEntity(heart))
			return true;
		RuntimeDiagnostics.Observer?.Event("magic_storage_carrier_transfer_blocked", new { source.Position, destination = destination.Position });
		return false;
	}

	private static bool CurrentEntity(TileEntity entity) =>
		TileEntity.ByPosition.TryGetValue(entity.Position, out var current) && ReferenceEquals(entity, current);

	private int NextTransfer(TileEntity destination, TileEntity source)
	{
		var items = (List<Item>)Items(source);
		for (int i = items.Count - 1; i >= 0; i--)
			if (CanMove(destination, source, items[i]))
				return i;
		return -1;
	}

	private void PatchTransfer(ILContext il)
	{
		Instruction initStore = il.Body.Instructions.First(op => op.OpCode == OpCodes.Stind_Ref);
		if (initStore.Next == null)
			throw new InvalidDataException("Unexpected Magic Storage transfer initialization.");
		Instruction canCombine = il.Body.Instructions.Single(op => op.OpCode == OpCodes.Call &&
			op.Operand is MethodReference { Name: "CanCombineItems" });
		if (canCombine.Next == null || !canCombine.Next.MatchBrfalse(out ILLabel nextLabel) || nextLabel.Target == null ||
			canCombine.Previous?.Previous is not { } sourceLoad || !sourceLoad.MatchLdloc(out int sourceItemLocal) ||
			sourceLoad.Previous is not { } destLoad || !destLoad.MatchLdloc(out _))
			throw new InvalidDataException("Unexpected Magic Storage transfer combine check.");
		Instruction isFull = il.Body.Instructions.Single(op => op.OpCode == OpCodes.Callvirt &&
			op.Operand is MethodReference { Name: "get_IsFull" });
		if (isFull.Next == null || !isFull.Next.MatchBrtrue(out ILLabel doneLabel) || doneLabel.Target == null)
			throw new InvalidDataException("Unexpected Magic Storage transfer fullness check.");
		Instruction isEmptyCheck = il.Body.Instructions.SkipWhile(op => op != isFull).First(op =>
			op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference { Name: "get_IsEmpty" });
		if (isEmptyCheck.Next == null || !isEmptyCheck.Next.MatchBrfalse(out ILLabel tailLabel) || tailLabel.Target == null)
			throw new InvalidDataException("Unexpected Magic Storage transfer tail loop.");
		Instruction tail = tailLabel.Target;
		Instruction[] tailInstrs = il.Body.Instructions.SkipWhile(op => op != tail).TakeWhile(op => op != isFull).ToArray();
		Instruction read = tailInstrs.Single(op => op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference { Name: "get_Item" });
		Instruction remove = tailInstrs.Single(op => op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference { Name: "RemoveAt" });
		ILLabel next = il.DefineLabel(nextLabel.Target);
		ILLabel done = il.DefineLabel(doneLabel.Target);

		var index = new VariableDefinition(il.Method.Module.ImportReference(typeof(int)));
		il.Body.Variables.Add(index);
		var cursor = new ILCursor(il);
		cursor.Goto(destLoad, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[sourceItemLocal]);
		cursor.EmitDelegate<Func<TileEntity, TileEntity, Item, bool>>(CanMove);
		cursor.Emit(OpCodes.Brfalse, next);

		cursor.Goto(tail, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<TileEntity, TileEntity, int>>(NextTransfer);
		cursor.Emit(OpCodes.Stloc, index);
		cursor.Emit(OpCodes.Ldloc, index);
		cursor.Emit(OpCodes.Ldc_I4_0);
		cursor.Emit(OpCodes.Blt, done);
		foreach (var call in new[] { read, remove }) {
			cursor.Goto(call, MoveType.AfterLabel);
			cursor.Emit(OpCodes.Pop);
			cursor.Emit(OpCodes.Ldloc, index);
		}

		// The upstream result list is already initialized at the first qualification.
		cursor.Goto(initStore.Next, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<TileEntity, TileEntity, bool>>((destination, source) => Reserved(destination) || Reserved(source));
		var original = cursor.DefineLabel();
		cursor.Emit(OpCodes.Brfalse, original);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(original);
	}
}
