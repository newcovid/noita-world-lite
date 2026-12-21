using System;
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
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Items;

/// <summary>Bind the installed official Unit's ordinary Core operation and its visibility boundary.</summary>
internal sealed class MagicStorageCoreHost : IDisposable
{
	private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
	private readonly List<ILHook> _hooks = [];
	private readonly Type _unit, _tile, _core, _tier, _fullness;
	private readonly FieldInfo _items, _network;
	private readonly MethodInfo _currentTier, _retrieve, _tierFrame, _insert, _fullSync, _getHeart, _reset, _refresh;
	private readonly Func<Player, int, bool> _access;
	private readonly Action<int, Point16> _sendUnit;
	private readonly object _emptyTier;
	private readonly Func<TileEntity, bool> _reserved;
	private readonly Func<int, MagicCoreDisk.Frame?> _frame;
	private delegate short NetworkFrame(ref Tile tile);

	internal MagicStorageCoreHost(Assembly assembly, Func<TileEntity, ModItem, bool> click,
		Func<TileEntity, bool> reserved, Func<int, MagicCoreDisk.Frame?> frame)
	{
		_reserved = reserved;
		_frame = frame;
		_unit = assembly.GetType("MagicStorage.Components.TEStorageUnit", true);
		_tile = assembly.GetType("MagicStorage.Components.StorageUnit", true);
		_core = assembly.GetType("MagicStorage.Items.BaseStorageCore", true);
		_tier = assembly.GetType("MagicStorage.CrossMod.Storage.StorageUnitTier", true);
		_fullness = assembly.GetType("MagicStorage.CrossMod.Storage.StorageUnitFullness", true);
		Type helper = assembly.GetType("MagicStorage.NetHelper", true);
		Type security = assembly.GetType("MagicStorage.Common.Systems.SecuritySystem", true);
		Type heart = assembly.GetType("MagicStorage.Components.TEStorageHeart", true);
		_items = Field(_unit, "items");
		_network = Field(_unit, "assignedNetwork");
		_currentTier = Method(_unit, "GetCurrentTier");
		_retrieve = Method(_core, "RetrieveItems");
		_tierFrame = Method(_tier, "Frame", _fullness, typeof(bool), typeof(int).MakeByRefType(), typeof(int).MakeByRefType());
		_emptyTier = _tier.GetProperty("Empty", Members).GetValue(null);
		_insert = Method(_unit, "InsertCore", _core);
		_fullSync = Method(_unit, "FullySync");
		_getHeart = Method(_unit, "GetHeart");
		_reset = Method(heart, "ResetCompactStage", typeof(int));
		_refresh = Method(helper, "SendRefreshNetworkItems", typeof(Point16), typeof(bool), typeof(IEnumerable<int>));
		_access = Method(security, "CanPlayerAccessImmediately", typeof(Player), typeof(int)).CreateDelegate<Func<Player, int, bool>>();
		_sendUnit = Method(helper, "SendTEUpdate", typeof(int), typeof(Point16)).CreateDelegate<Action<int, Point16>>();
		try {
			_hooks.Add(new ILHook(Method(_tile, "TryCoreInsertion", typeof(int), typeof(int), _unit, _core),
				il => PatchClick(il, click)));
			_hooks.Add(new ILHook(Method(helper, "ReceiveCoreInsertion", typeof(BinaryReader), typeof(int)), PatchStockRequest));
			_hooks.Add(new ILHook(_insert, PatchInsertQueue));
			_hooks.Add(new ILHook(Method(_unit, "NetSend", typeof(BinaryWriter)), PatchSendCapacity));
			_hooks.Add(new ILHook(Method(_unit, "GetItems"), il => EmptyIfReserved(il, items: true)));
			_hooks.Add(new ILHook(Method(_unit, "TryWithdraw", typeof(Item), typeof(bool), typeof(bool)), il => EmptyIfReserved(il, items: false)));
			_hooks.Add(new ILHook(Method(_unit, "WithdrawStack"), il => EmptyIfReserved(il, items: false)));
			_hooks.Add(new ILHook(Method(_unit, "HasItem", typeof(Item), typeof(bool)), il => BlockIfReserved(il, result: false)));
			_hooks.Add(new ILHook(Method(_unit, "HasSpaceInStackFor", typeof(Item)), il => BlockIfReserved(il, result: false)));
			_hooks.Add(new ILHook(Method(_unit, "get_IsEmpty"), il => BlockIfReserved(il, result: true)));
			_hooks.Add(new ILHook(Method(_unit, "get_IsFull"), il => BlockIfReserved(il, result: true)));
			_hooks.Add(new ILHook(Method(_unit, "UpdateTileFrame"), il => BlockIfReserved(il, result: false)));
			_hooks.Add(new ILHook(Method(_unit, "DepositItem", typeof(Item)), BlockWrite));
			_hooks.Add(new ILHook(Method(_unit, "PackItems"), BlockWrite));
			_hooks.Add(new ILHook(Method(typeof(NetMessage), "CompressTileBlock_Inner", typeof(BinaryWriter),
				typeof(int), typeof(int), typeof(int), typeof(int)), PatchTileFrames));
			_hooks.Add(new ILHook(Method(typeof(NetMessage), "SendData", typeof(int), typeof(int), typeof(int), typeof(NetworkText),
				typeof(int), typeof(float), typeof(float), typeof(float), typeof(int), typeof(int), typeof(int)), PatchTileFrames));
		}
		catch {
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		for (int i = _hooks.Count - 1; i >= 0; i--) _hooks[i].Dispose();
		_hooks.Clear();
	}

	internal bool IsUnit(TileEntity unit) => unit != null && _unit.IsInstanceOfType(unit);
	internal bool IsTile(ushort type) => ModContent.GetModTile(type) is { } tile && _tile.IsInstanceOfType(tile);
	internal bool EmptyTier(TileEntity unit) => ReferenceEquals(_currentTier.Invoke(unit, null), _emptyTier);
	internal int EmptyCapacity => (int)_tier.GetProperty("Capacity", Members).GetValue(_emptyTier);
	internal List<Item> Items(TileEntity unit) => (List<Item>)_items.GetValue(unit);
	internal string Contents(TileEntity unit) => MagicCoreDisk.ItemsDigest(Items(unit).Select(ItemIO.Save));

	internal bool Access(Player player, TileEntity unit) => player is { active: true, dead: false } &&
		Math.Abs(player.Center.X - (unit.Position.X * 16 + 16)) <= (Player.tileRangeX + 2) * 16 &&
		Math.Abs(player.Center.Y - (unit.Position.Y * 16 + 16)) <= (Player.tileRangeY + 2) * 16 &&
		_access(player, (int)_network.GetValue(unit));

	internal bool Inspect(Item item, TileEntity unit, out MagicCoreDisk.Frame[] frames, out string contents, out int capacity)
	{
		frames = null;
		contents = null;
		capacity = 0;
		if (item?.ModItem is not { } core || !_core.IsInstanceOfType(core) || item.stack != 1) return false;
		var source = ((IEnumerable<Item>)_retrieve.Invoke(core, null)).ToArray();
		if (source.Any(row => row.IsAir || PotionStorageExchange.IsManaged(row))) return false;
		object tier = _core.GetProperty("Tier", Members).GetValue(core);
		capacity = (int)_tier.GetProperty("Capacity", Members).GetValue(tier);
		int tileType = (int)_tier.GetProperty("StorageUnitTileType", Members).GetValue(tier);
		if (capacity <= 0 || source.Length > capacity || ModContent.GetModTile(tileType) is not { Name: "StorageUnit" } tile ||
			tile.Mod.Name != "MagicStorage") return false;
		bool active = !(bool)_unit.GetProperty("Inactive", Members).GetValue(unit);
		object fullness = Enum.ToObject(_fullness, source.Length == 0 ? 0 : source.Length < capacity ? 1 : 2);
		object[] args = [fullness, active, 0, 0];
		_tierFrame.Invoke(tier, args);
		int x = (int)args[2], y = (int)args[3];
		frames = Enumerable.Range(0, 4).Select(i => new MagicCoreDisk.Frame(tile.Mod.Name, tile.Name,
			checked((short)(x + i % 2 * 18)), checked((short)(y + i / 2 * 18)))).ToArray();
		contents = MagicCoreDisk.ItemsDigest(source.Select(ItemIO.Save));
		return true;
	}

	internal MagicCoreDisk.Frame[] Frames(Point16 point)
	{
		var result = new MagicCoreDisk.Frame[4];
		for (int i = 0; i < result.Length; i++) {
			var tile = Main.tile[point.X + i % 2, point.Y + i / 2];
			if (!tile.HasTile || !IsTile(tile.TileType) || ModContent.GetModTile(tile.TileType) is not { } modTile)
				return null;
			result[i] = new(modTile.Mod.Name, modTile.Name, tile.TileFrameX, tile.TileFrameY);
		}
		return result;
	}

	internal void SetFrames(Point16 point, MagicCoreDisk.Frame[] frames)
	{
		for (int i = 0; i < frames.Length; i++) {
			var tile = Main.tile[point.X + i % 2, point.Y + i / 2];
			tile.TileFrameX = frames[i].X;
			tile.TileFrameY = frames[i].Y;
		}
	}

	internal int Capacity(TileEntity unit) => (int)_unit.GetProperty("Capacity", Members).GetValue(unit);

	internal void Apply(TileEntity unit, MagicStorageCorePlan plan)
	{
		SetFrames(unit.Position, plan.After);
		var item = ItemIO.Load(plan.Item);
		_insert.Invoke(unit, [item.ModItem]);
	}

	internal void Publish(TileEntity unit)
	{
		NetMessage.SendTileSquare(-1, unit.Position.X, unit.Position.Y, 2, 2);
		_fullSync.Invoke(unit, null);
		_sendUnit(unit.ID, unit.Position);
		if (_getHeart.Invoke(unit, null) is TileEntity heart) {
			_reset.Invoke(heart, [0]);
			_refresh.Invoke(null, [heart.Position, true, null]);
		}
	}

	internal static void Success(Point16 point)
	{
		var center = point.ToWorldCoordinates(8, 8);
		SoundEngine.PlaySound(SoundID.MaxMana, center);
		Dust.NewDustPerfect(center, DustID.PureSpray, Microsoft.Xna.Framework.Vector2.Zero, 0,
			Microsoft.Xna.Framework.Color.Green, 2);
		Main.LocalPlayer.tileInteractionHappened = true;
	}

	private static void PatchClick(ILContext il, Func<TileEntity, ModItem, bool> click)
	{
		var cursor = new ILCursor(il);
		var stock = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.Emit(OpCodes.Ldarg_3);
		cursor.EmitDelegate(click);
		cursor.Emit(OpCodes.Brfalse, stock);
		cursor.Emit(OpCodes.Ldc_I4_1);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(stock);
	}

	private static void PatchStockRequest(ILContext il)
	{
		var cursor = new ILCursor(il);
		cursor.Emit(OpCodes.Ret);
	}

	private void PatchInsertQueue(ILContext il)
	{
		Instruction call = il.Body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Callvirt &&
			instruction.Operand is MethodReference { Name: "Enqueue" });
		var cursor = new ILCursor(il);
		cursor.Goto(call.Next, MoveType.Before);
		var done = cursor.MarkLabel();
		cursor.Goto(call, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate(_reserved);
		var stock = cursor.DefineLabel();
		cursor.Emit(OpCodes.Brfalse, stock);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Br, done);
		cursor.MarkLabel(stock);
	}

	private void PatchSendCapacity(ILContext il)
	{
		Instruction read = il.Body.Instructions.Single(instruction => instruction.Operand is MethodReference { Name: "get_Capacity" });
		var cursor = new ILCursor(il);
		cursor.Goto(read, MoveType.After);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate<Func<int, TileEntity, int>>((capacity, unit) => _reserved(unit) ? EmptyCapacity : capacity);
	}

	private void PatchTileFrames(ILContext il)
	{
		var reads = il.Body.Instructions.Where(instruction => instruction.Operand is MethodReference member &&
			member.DeclaringType?.FullName == "Terraria.Tile" && member.Name is "get_frameX" or "get_frameY" or
			"get_TileFrameX" or "get_TileFrameY").ToArray();
		if (reads.Length == 0)
			throw new InvalidDataException("The installed tML network writer has no recognizable tile frame reads.");
		foreach (var read in reads) {
			bool x = ((MethodReference)read.Operand).Name.EndsWith('X');
			if (read.Next.OpCode != OpCodes.Ldind_I2)
				throw new InvalidDataException("The installed tML network frame is not read as a value.");
			var cursor = new ILCursor(il);
			cursor.Goto(read, MoveType.AfterLabel);
			cursor.RemoveRange(2);
			cursor.EmitDelegate<NetworkFrame>(x ? FrameX : FrameY);
		}
	}

	private short FrameX(ref Tile tile) => _frame(tile.GetHashCode())?.X ?? tile.TileFrameX;
	private short FrameY(ref Tile tile) => _frame(tile.GetHashCode())?.Y ?? tile.TileFrameY;

	private void BlockIfReserved(ILContext il, bool result)
	{
		var cursor = Guard(il, out var stock);
		cursor.Emit(result ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(stock);
	}

	private void EmptyIfReserved(ILContext il, bool items)
	{
		var cursor = Guard(il, out var stock);
		if (items) cursor.EmitDelegate<Func<IEnumerable<Item>>>(() => Array.Empty<Item>());
		else cursor.EmitDelegate<Func<Item>>(() => new Item());
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(stock);
	}

	private void BlockWrite(ILContext il)
	{
		var cursor = Guard(il, out var stock);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(stock);
	}

	private ILCursor Guard(ILContext il, out ILLabel stock)
	{
		var cursor = new ILCursor(il);
		stock = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.EmitDelegate(_reserved);
		cursor.Emit(OpCodes.Brfalse, stock);
		return cursor;
	}

	private static FieldInfo Field(Type owner, string name)
	{
		for (var search = owner; search != null; search = search.BaseType)
			if (search.GetField(name, Members | BindingFlags.DeclaredOnly) is { } field)
				return field;
		throw new MissingFieldException(owner.FullName, name);
	}

	private static MethodInfo Method(Type owner, string name, params Type[] arguments) =>
		owner.GetMethod(name, Members, null, arguments, null) ?? throw new MissingMethodException(owner.FullName, name);
}
