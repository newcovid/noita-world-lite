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
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>Read authenticated custody intents at the installed Magic Storage Heart's normal dequeue point.</summary>
internal sealed class MagicStoragePotionQueue : IDisposable
{
	private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
	private readonly ILHook _dequeue, _batchDeposit;
	private readonly PropertyInfo _type, _item, _items, _sender, _actor, _keep;
	private readonly FieldInfo _network;
	private readonly FieldInfo _viewing;
	private readonly Func<Player, int, bool> _canAccess;
	private readonly PotionMagicStorageCustody _custody;
	private readonly FieldInfo _clientQueue;
	private readonly MethodInfo _enqueue;
	private readonly Dictionary<TileEntity, Batch> _batches = [];

	private sealed class Batch(object operation)
	{
		internal readonly object Operation = operation;
		internal readonly Queue<object> Later = new();
		internal Item Selected;
		internal List<Item> Tail;
		internal Guid Waiting;
		internal bool Resuming;
	}

	internal MagicStoragePotionQueue(Assembly assembly, PotionMagicStorageCustody custody)
	{
		_custody = custody;
		Type heart = assembly.GetType("MagicStorage.Components.TEStorageHeart", true);
		Type operation = heart.GetNestedType("NetOperation", Members) ?? throw new MissingMemberException(heart.FullName, "NetOperation");
		Type security = assembly.GetType("MagicStorage.Common.Systems.SecuritySystem", true);
		_type = RequireProperty(operation, "type");
		_item = RequireProperty(operation, "item");
		_items = RequireProperty(operation, "items");
		_sender = RequireProperty(operation, "client");
		_actor = RequireProperty(operation, "AccessingPlayer");
		_keep = RequireProperty(operation, "keepOneInFavorite");
		_viewing = heart.GetField("clientUsingHeart", Members) ?? throw new MissingFieldException(heart.FullName, "clientUsingHeart");
		_clientQueue = heart.GetField("clientOpQ", Members) ?? throw new MissingFieldException(heart.FullName, "clientOpQ");
		_enqueue = Method(_clientQueue.FieldType, "Enqueue", operation);
		for (Type type = heart; type != null && _network == null; type = type.BaseType)
			_network = type.GetField("assignedNetwork", Members | BindingFlags.DeclaredOnly);
		if (_network == null) throw new MissingFieldException(heart.FullName, "assignedNetwork");
		_canAccess = Method(security, "CanPlayerAccessImmediately", typeof(Player), typeof(int))
			.CreateDelegate<Func<Player, int, bool>>();
		try {
			_dequeue = new ILHook(Method(heart, "processClientOperations", typeof(bool).MakeByRefType(),
				typeof(HashSet<int>).MakeByRefType()), PatchDequeue);
			_batchDeposit = new ILHook(Method(heart, "TryDeposit", typeof(List<Item>)), PatchClientBatch);
		}
		catch {
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		_batchDeposit?.Dispose();
		_dequeue?.Dispose();
		Reset();
	}

	internal void Reset() => _batches.Clear();

	private static PropertyInfo RequireProperty(Type type, string name) =>
		type.GetProperty(name, Members) ?? throw new MissingMemberException(type.FullName, name);

	private static MethodInfo Method(Type type, string name, params Type[] arguments) =>
		type.GetMethod(name, Members, null, arguments, null) ?? throw new MissingMethodException(type.FullName, name);

	private void PatchDequeue(ILContext il)
	{
		var call = il.Body.Instructions.Single(instruction => instruction.Operand is MethodReference method &&
			method.Name == "TryDequeue" && method.DeclaringType?.FullName?.StartsWith(
				"System.Collections.Concurrent.ConcurrentQueue", StringComparison.Ordinal) == true);
		Instruction branch = call.Next;
		Instruction next = branch.Operand is ILLabel label ? label.Target : branch.Operand as Instruction;
		if ((branch.OpCode != OpCodes.Brfalse && branch.OpCode != OpCodes.Brfalse_S) || next == null ||
			!call.Previous.MatchLdloca(3) || !next.MatchLdloc(2))
			throw new InvalidDataException($"Unexpected Magic Storage Heart dequeue at {call.Offset:X4}: {branch.OpCode}, {next?.OpCode}.");
		var cursor = new ILCursor(il);
		cursor.Goto(next, MoveType.Before);
		var onward = cursor.MarkLabel();
		cursor.Goto(branch.Next, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldloc_3);
		cursor.EmitDelegate<Func<TileEntity, object, bool>>(OnDequeued);
		cursor.Emit(OpCodes.Brtrue, onward);
		cursor.Goto(next, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldloc_3);
		cursor.EmitDelegate<Action<TileEntity, object>>(AfterDequeued);
	}

	private void PatchClientBatch(ILContext il)
	{
		var nativeDeposit = il.Body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Call &&
			instruction.Operand is MethodReference method && method.DeclaringType?.FullName == "MagicStorage.Components.TEStorageHeart" &&
			method.Name == "DepositItem" && method.Parameters.Count == 1);
		var originalListLoads = il.Body.Instructions.Where(instruction => instruction.MatchLdarg(1)).ToArray();
		if (originalListLoads.Length == 0) throw new InvalidDataException("The native deposit list has no argument loads.");
		var rows = new VariableDefinition(il.Method.Module.ImportReference(typeof(List<Item>)));
		il.Body.Variables.Add(rows);
		var cursor = new ILCursor(il);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<TileEntity, List<Item>, List<Item>>>(_custody.PlanClientBatch);
		cursor.Emit(OpCodes.Stloc, rows);
		foreach (var load in originalListLoads) {
			load.OpCode = OpCodes.Ldloc;
			load.Operand = rows;
		}

		cursor.Goto(nativeDeposit.Next, MoveType.Before);
		var done = cursor.MarkLabel();
		cursor.Goto(nativeDeposit, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<Item, TileEntity, bool>>((item, heart) => _custody.StoreLocalBatchRow(heart, item));
		var stock = cursor.DefineLabel();
		cursor.Emit(OpCodes.Brfalse, stock);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Br, done);
		cursor.MarkLabel(stock);
	}

	internal bool Access(TileEntity heart, NetworkPeer peer, out int network, bool requireOpen = true)
	{
		network = (int)_network.GetValue(heart);
		int sender = peer.Guard.Sender;
		return (uint)sender < Main.maxPlayers &&
			NetworkSession.Peers.TryGetValue(sender, out var current) && ReferenceEquals(current, peer) &&
			peer.Guard.Ready && peer.PerkCharacter != Guid.Empty && Main.player[sender].active &&
			(!requireOpen || ((bool[])_viewing.GetValue(heart))[sender]) && _canAccess(Main.player[sender], network);
	}

	private bool OnDequeued(TileEntity heart, object operation)
	{
		int kind = Convert.ToInt32(_type.GetValue(operation));
		if (_batches.TryGetValue(heart, out var current) &&
			(!current.Resuming || !ReferenceEquals(operation, current.Operation))) {
			current.Later.Enqueue(operation);
			return true;
		}
		if (kind == 3 && _items.GetValue(operation) is List<Item> batch)
			return SelectBatchRow(heart, operation, batch, current);
		if (_item.GetValue(operation) is not Item item || !PotionStorageExchange.IsManaged(item)) return false;
		if (kind is not (0 or 1 or 2))
			return _custody.IsVerifiedStorageItem(heart, item);

		var potion = (NoitaThing)item.ModItem;
		if (potion.StorageAction == Guid.Empty)
			return kind == 2 || _custody.IsVerifiedStorageItem(heart, item);
		StartSelected(heart, operation, item, potion, kind);
		return true;
	}

	private bool SelectBatchRow(TileEntity heart, object operation, List<Item> rows, Batch current)
	{
		int index = rows.FindIndex(PotionStorageExchange.IsManaged);
		if (index < 0) {
			if (current != null) EndBatch(heart, current);
			return false;
		}
		if (current == null) _batches.Add(heart, current = new(operation));
		current.Resuming = false;
		current.Selected = rows[index];
		current.Tail = rows.GetRange(index + 1, rows.Count - index - 1);
		rows.RemoveRange(index, rows.Count - index);
		// Let the original code send all ordinary results before starting the first intercepted row.
		return rows.Count == 0;
	}

	private void AfterDequeued(TileEntity heart, object operation)
	{
		if (!_batches.TryGetValue(heart, out var batch) || !ReferenceEquals(batch.Operation, operation) ||
			batch.Selected is not { ModItem: NoitaThing potion } selected)
			return;
		batch.Selected = null;
		batch.Waiting = potion.StorageAction;
		if (batch.Waiting == Guid.Empty) ResumeBatch(heart, batch.Waiting);
		else StartSelected(heart, operation, selected, potion, kind: 2);
	}

	internal void ResumeBatch(TileEntity heart, Guid action)
	{
		if (!_batches.TryGetValue(heart, out var batch) || batch.Waiting != action || batch.Resuming) return;
		var rows = (List<Item>)_items.GetValue(batch.Operation);
		rows.Clear();
		rows.AddRange(batch.Tail);
		batch.Tail = null;
		batch.Waiting = Guid.Empty;
		if (rows.Count == 0) EndBatch(heart, batch);
		else {
			batch.Resuming = true;
			_enqueue.Invoke(_clientQueue.GetValue(heart), [batch.Operation]);
		}
	}

	private void EndBatch(TileEntity heart, Batch batch)
	{
		_batches.Remove(heart);
		object native = _clientQueue.GetValue(heart);
		while (batch.Later.TryDequeue(out var row)) _enqueue.Invoke(native, [row]);
	}

	private void StartSelected(TileEntity heart, object operation, Item item, NoitaThing potion, int kind)
	{
		Guid action = potion.StorageAction;
		int roleSlot = potion.StorageRoleSlot;
		int sender = (int)_sender.GetValue(operation);
		int? selectedActor = (int?)_actor.GetValue(operation);
		potion.StorageAction = Guid.Empty;
		potion.StorageRoleSlot = -1;
		int network = int.MinValue;
		bool allowed = NetworkSession.Peers.TryGetValue(sender, out var peer) && Access(heart, peer, out network);
		bool keep = (bool)_keep.GetValue(operation);
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_dequeue_input", new {
			action, kind, roleSlot, sender, selectedActor, network, allowed, keep, heart.Position.X, heart.Position.Y,
		});
		if (!allowed || selectedActor != sender || kind == 0 && roleSlot != -1 || keep) {
			if (peer != null) NetworkPotionStorage.Send(peer, new PotionStorageWire.Decline(action));
			ResumeBatch(heart, action);
			return;
		}

		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_dequeued", new { action, kind, roleSlot, sender, network,
			heart.Position.X, heart.Position.Y, potion.ContainerIdentity, potion.OwnershipEpoch });
		_custody.BeginServer(heart, peer, action, roleSlot, network, item, store: kind == 2);
	}
}
