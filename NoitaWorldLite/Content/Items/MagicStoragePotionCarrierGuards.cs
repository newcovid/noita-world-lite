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
				throw new InvalidDataException("Magic Storage package differs from the reviewed 0.7.0.11 build.");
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
			Mod.Logger.Info("Magic Storage 0.7.0.11 potion carrier write guards installed.");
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

	private static Instruction At(ILContext il, int offset) =>
		il.Body.Instructions.Single(instruction => instruction.Offset == offset);

	private static void ExpectCall(ILContext il, int offset, string method, OpCode opcode)
	{
		var instruction = At(il, offset);
		if (instruction.OpCode != opcode || instruction.Operand is not MethodReference called || called.Name != method)
			throw new InvalidDataException($"Unexpected Magic Storage instruction in {il.Method.Name}: {offset:x4}.");
	}

	private static ILLabel Label(ILContext il, int offset)
	{
		var cursor = new ILCursor(il);
		cursor.Goto(At(il, offset), MoveType.Before);
		return cursor.MarkLabel();
	}

	private IEnumerable<Item> Items(TileEntity unit) => (IEnumerable<Item>)_unitItems.Invoke(unit, null);

	private bool Reserved(TileEntity unit) => _coreReserved?.Invoke(unit) == true;

	private void PatchExactDeletion(ILContext il)
	{
		ExpectCall(il, 0x00fb, "SequenceEqual", OpCodes.Call);
		ILLabel next = Label(il, 0x017f);
		var cursor = new ILCursor(il);
		cursor.Goto(At(il, 0x0102), MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldloc_3);
		cursor.Emit(OpCodes.Ldloc_S, il.Body.Variables[5]);
		cursor.EmitDelegate<Func<TileEntity, Item, bool>>((unit, item) => {
			bool denied = Reserved(unit) || PotionStorageExchange.IsManaged(item);
			if (denied) RuntimeDiagnostics.Observer?.Event("magic_storage_carrier_exact_blocked", new { unit.Position });
			return denied;
		});
		cursor.Emit(OpCodes.Brtrue, next);
	}

	private void PatchBulkDeletion(ILContext il)
	{
		ExpectCall(il, 0x0085, "TryWithdraw", OpCodes.Callvirt);
		var unchanged = At(il, 0x0093);
		if (!unchanged.MatchBrtrue(out ILLabel repeat) || repeat.Target != At(il, 0x00c2))
			throw new InvalidDataException("Unexpected Magic Storage bulk deletion continuation.");
		// An actual failed withdrawal must advance to the next Unit.
		unchanged.Operand = Label(il, 0x00cd);
		var cursor = new ILCursor(il);
		cursor.Goto(At(il, 0x0085), MoveType.AfterLabel);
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
		ExpectCall(il, 0x0075, "CanCombineItems", OpCodes.Call);
		ExpectCall(il, 0x0155, "get_Item", OpCodes.Callvirt);
		ExpectCall(il, 0x016f, "RemoveAt", OpCodes.Callvirt);
		ILLabel next = Label(il, 0x011e), done = Label(il, 0x019e);
		var tail = At(il, 0x0147);
		var read = At(il, 0x0155);
		var remove = At(il, 0x016f);
		var index = new VariableDefinition(il.Method.Module.ImportReference(typeof(int)));
		il.Body.Variables.Add(index);
		var cursor = new ILCursor(il);
		cursor.Goto(At(il, 0x0071), MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldloc_S, il.Body.Variables[4]);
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
		cursor.Goto(At(il, 0x0007), MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<TileEntity, TileEntity, bool>>((destination, source) => Reserved(destination) || Reserved(source));
		var original = cursor.DefineLabel();
		cursor.Emit(OpCodes.Brfalse, original);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(original);
	}
}
