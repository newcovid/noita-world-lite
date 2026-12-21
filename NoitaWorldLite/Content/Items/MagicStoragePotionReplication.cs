using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;

namespace NoitaWorld.Content.Items;

/// <summary>Hold the exact stock Unit operation and view until the native custody record commits.</summary>
internal sealed class MagicStoragePotionReplication : IDisposable
{
	private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
	private readonly ILHook _deposit, _withdraw, _send;
	private readonly FieldInfo _items, _queue;
	private readonly MethodInfo _enqueue;
	private readonly Action<int, Point16> _sendUpdate;
	private readonly ConcurrentDictionary<TileEntity, Hold> _views = new();
	private readonly Dictionary<Guid, Hold[]> _byAction = [];
	[ThreadStatic] private static Guid _applying;

	private sealed class Hold(TileEntity unit, Guid action, Guid container, Guid epoch, Item previous, int index)
	{
		internal readonly TileEntity Unit = unit;
		internal readonly Guid Action = action, Container = container, Epoch = epoch;
		internal readonly Item Previous = previous;
		internal readonly int Index = index;
		internal object Operation;
	}

	internal MagicStoragePotionReplication(Assembly assembly)
	{
		Type unit = assembly.GetType("MagicStorage.Components.TEStorageUnit", true);
		Type helper = assembly.GetType("MagicStorage.NetHelper", true);
		_items = Field(unit, "items");
		_queue = Field(unit, "netOpQueue");
		_enqueue = Method(_queue.FieldType, "Enqueue", _queue.FieldType.GetGenericArguments()[0]);
		_sendUpdate = Method(helper, "SendTEUpdate", typeof(int), typeof(Point16)).CreateDelegate<Action<int, Point16>>();
		try {
			_deposit = new ILHook(Method(unit, "DepositItem", typeof(Item)), PatchEnqueue);
			_withdraw = new ILHook(Method(unit, "TryWithdraw", typeof(Item), typeof(bool), typeof(bool)), PatchEnqueue);
			_send = new ILHook(Method(unit, "NetSend", typeof(BinaryWriter)), PatchSendView);
		}
		catch {
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		_send?.Dispose();
		_withdraw?.Dispose();
		_deposit?.Dispose();
		Reset();
	}

	internal void Reset()
	{
		_views.Clear();
		_byAction.Clear();
	}

	internal bool Apply(PotionStorageLedger transfer, IReadOnlyList<TileEntity> units, Func<bool> action)
	{
		var exchange = transfer.Exchange;
		var leg = exchange.Store ?? exchange.Receive;
		if (units.Count == 0 || _byAction.ContainsKey(exchange.Action) || units.Any(_views.ContainsKey))
			return false;
		var holds = units.Select(unit => {
			var items = (List<Item>)_items.GetValue(unit);
			Guid epoch = exchange.Store != null ? leg.After : leg.Before;
			int index = items.FindIndex(item => Matches(item, leg.Container, epoch));
			return new Hold(unit, exchange.Action, leg.Container, epoch, index >= 0 ? items[index].Clone() : null, index);
		}).ToArray();
		if (exchange.Store != null ? holds.Any(hold => hold.Previous != null) : holds.Count(hold => hold.Previous != null) != 1)
			return false;
		foreach (var hold in holds) _views.TryAdd(hold.Unit, hold);
		_byAction.Add(exchange.Action, holds);
		Guid previous = _applying;
		try {
			_applying = exchange.Action;
			bool result = action();
			if (!result && holds.All(hold => hold.Operation == null)) Clear(exchange.Action, replay: false);
			return result;
		}
		finally { _applying = previous; }
	}

	internal void Clear(Guid action, bool replay)
	{
		if (!_byAction.Remove(action, out var holds)) return;
		foreach (var hold in holds) _views.TryRemove(hold.Unit, out _);
		if (!replay) return;
		foreach (var hold in holds) {
			if (hold.Operation == null) continue;
			_enqueue.Invoke(_queue.GetValue(hold.Unit), [hold.Operation]);
			_sendUpdate(hold.Unit.ID, hold.Unit.Position);
		}
	}

	private static FieldInfo Field(Type type, string name) =>
		type.GetField(name, Members) ?? throw new MissingFieldException(type.FullName, name);

	private static MethodInfo Method(Type type, string name, params Type[] arguments) =>
		type.GetMethod(name, Members, null, arguments, null) ?? throw new MissingMethodException(type.FullName, name);

	private void PatchEnqueue(ILContext il)
	{
		Instruction call = il.Body.Instructions.Single(instruction =>
			instruction.OpCode == OpCodes.Callvirt && instruction.Operand is MethodReference method && method.Name == "Enqueue" &&
			method.DeclaringType?.FullName?.StartsWith("System.Collections.Generic.Queue", StringComparison.Ordinal) == true);
		var cursor = new ILCursor(il);
		cursor.Goto(call.Next, MoveType.Before);
		var done = cursor.MarkLabel();
		cursor.Goto(call, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Box, il.Method.Module.ImportReference(_queue.FieldType.GetGenericArguments()[0]));
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<object, TileEntity, bool>>(HoldOperation);
		var stock = cursor.DefineLabel();
		cursor.Emit(OpCodes.Brfalse, stock);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Br, done);
		cursor.MarkLabel(stock);
	}

	private bool HoldOperation(object operation, TileEntity unit)
	{
		if (_applying == Guid.Empty || !_views.TryGetValue(unit, out var hold) || hold.Action != _applying ||
			hold.Operation != null)
			return false;
		hold.Operation = operation;
		return true;
	}

	private void PatchSendView(ILContext il)
	{
		var fields = il.Body.Instructions.Where(instruction => instruction.OpCode == OpCodes.Ldfld &&
			instruction.Operand is FieldReference field && field.Name == "items" &&
			field.DeclaringType?.FullName == "MagicStorage.Components.TEStorageUnit").ToArray();
		if (fields.Length != 2) throw new InvalidDataException("Unexpected Magic Storage Unit network view.");
		var items = new VariableDefinition(il.Method.Module.ImportReference(typeof(List<Item>)));
		il.Body.Variables.Add(items);
		var entry = new ILCursor(il);
		entry.Emit(OpCodes.Ldarg_0);
		entry.Emit(OpCodes.Ldfld, (FieldReference)fields[0].Operand);
		entry.Emit(OpCodes.Ldarg_0);
		entry.EmitDelegate<Func<List<Item>, TileEntity, List<Item>>>(BeforeCommit);
		entry.Emit(OpCodes.Stloc, items);
		foreach (var field in fields) {
			var cursor = new ILCursor(il);
			cursor.Goto(field, MoveType.After);
			cursor.Emit(OpCodes.Pop);
			cursor.Emit(OpCodes.Ldloc, items);
		}
	}

	private List<Item> BeforeCommit(List<Item> items, TileEntity unit)
	{
		if (MagicStorageCoreInsertion.IsReserved(unit)) return [];
		if (!_views.TryGetValue(unit, out var hold)) return items;
		var result = items.Where(item => !Matches(item, hold.Container, hold.Epoch)).ToList();
		if (hold.Previous != null) result.Insert(Math.Min(hold.Index, result.Count), hold.Previous);
		return result;
	}

	private static bool Matches(Item item, Guid container, Guid epoch) =>
		item.ModItem is NoitaThing { IsPotion: true } potion && potion.ContainerIdentity == container &&
			potion.OwnershipEpoch == epoch;
}
