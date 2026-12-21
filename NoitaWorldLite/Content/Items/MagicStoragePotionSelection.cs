using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Diagnostics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>Preserve the single bottle chosen in the supported Magic Storage inventory UI.</summary>
public sealed class MagicStoragePotionSelection : ModSystem
{
	private const string PackageHash = "58B382EC0F9845F5430E5F4746642CB938A482DFACB3B62EAC79B932FB6B959F";
	private const string AssemblyHash = "8857DE121834B6F8E609809E62CDD6C8D3B00FEA8E26C93186A5F56E5C20E9D0";
	private static readonly Guid ModuleId = new("06175f1a-32f6-4ff9-922a-8805e8cd9c60");
	private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
	private readonly List<ILHook> _hooks = [];
	private readonly ConditionalWeakTable<TileEntity, object> _replicaRefresh = new();
	private Action<Point16> _syncUnit;
	private PotionMagicStorageCustody _custody;

	private delegate bool BankDepositFilter(ref Item[] inventory, ref Action<Player, Item[]> netResult);

	internal bool Installed => _hooks.Count == 8;

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("MagicStorage", out var storage)) return;
		try {
			if (!Supported(storage))
				throw new InvalidDataException("Magic Storage package or loaded assembly differs from the reviewed 0.7.0.11 build.");

			Assembly code = storage.Code;
			Type gui = code.GetType("MagicStorage.StorageGUI", true);
			Type page = code.GetType("MagicStorage.UI.States.StorageUIState+StoragePage", true);
			Type slot = code.GetType("MagicStorage.UI.MagicStorageItemSlot", true);
			Type heart = code.GetType("MagicStorage.Components.TEStorageHeart", true);
			Type unit = code.GetType("MagicStorage.Components.TEStorageUnit", true);
			Type net = code.GetType("MagicStorage.NetHelper", true);
			Type actor = code.GetType("MagicStorage.StoragePlayer", true);
			var original = Method(gui, "DoWithdraw", typeof(Item), typeof(bool), typeof(bool))
				.CreateDelegate<Func<Item, bool, bool, Item>>();
			var deposit = Method(gui, "TryDeposit", typeof(Item));
			var nativeDeposit = deposit.CreateDelegate<Func<Item, bool>>();
			var custody = _custody = ModContent.GetInstance<PotionMagicStorageCustody>();
			custody.Bind(code);
			_syncUnit = Method(net, "SyncStorageUnit", typeof(Point16)).CreateDelegate<Action<Point16>>();

			_hooks.Add(new ILHook(Method(unit, "WithdrawFromItemCollection", typeof(List<Item>), typeof(Item),
				typeof(Item).MakeByRefType(), typeof(bool), typeof(bool), typeof(Action<int>), typeof(Action<int, int>)),
				PatchCandidate));
			_hooks.Add(new ILHook(Method(unit, "TryWithdraw", typeof(Item), typeof(bool), typeof(bool)), PatchReplicaMiss));
			_hooks.Add(new ILHook(Method(gui, "SlotFocusLogic"), il => PatchRow(il, 0x00b3, original, custody)));
			_hooks.Add(new ILHook(Method(page, "LeftClickSlot", slot), il => {
				PatchRow(il, 0x027e, original, custody);
				PatchDeposit(il, nativeDeposit, custody);
			}));
			_hooks.Add(new ILHook(Method(actor, "ShiftClickSlot", typeof(Item[]), typeof(int), typeof(int)),
				il => PatchShiftDeposit(il, custody)));
			_hooks.Add(new ILHook(Method(heart, "DepositItem", typeof(Item)),
				il => PatchDirectDeposit(il, custody)));
			_hooks.Add(new ILHook(Method(heart, "TryDeposit", typeof(Item)),
				il => PatchClientDirectTryDeposit(il, custody)));
			_hooks.Add(new ILHook(Method(net, "ClientRequestDepositFromBank", typeof(Item[]), typeof(Point16), typeof(Action<Player, Item[]>)),
				PatchClientBankDeposit));
			Mod.Logger.Info("Magic Storage 0.7.0.11 potion and wand row selection installed.");
		}
		catch (Exception error) {
			Unload();
			Mod.Logger.Warn("Could not attach Magic Storage potion row selection.", error);
		}
	}

	public override void Unload()
	{
		for (int i = _hooks.Count - 1; i >= 0; i--)
			_hooks[i].Dispose();
		_hooks.Clear();
		_custody?.Unbind();
		_custody = null;
		_replicaRefresh.Clear();
		_syncUnit = null;
	}

	internal static bool Supported(Mod storage)
	{
		if (storage.Version != new Version(0, 7, 0, 11) || storage.Code.ManifestModule.ModuleVersionId != ModuleId)
			return false;
		object package = typeof(Mod).GetProperty("File", Methods)?.GetValue(storage);
		string path = package?.GetType().GetField("path", Methods)?.GetValue(package) as string;
		if (path == null || storage.GetFileBytes("MagicStorage.dll") is not { } assembly)
			return false;
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream)) == PackageHash &&
			Convert.ToHexString(SHA256.HashData(assembly)) == AssemblyHash;
	}

	private static MethodInfo Method(Type owner, string name, params Type[] parameters) =>
		owner.GetMethod(name, Methods, null, parameters, null) ?? throw new MissingMethodException(owner.FullName, name);

	private static Instruction At(ILContext il, int offset) =>
		il.Body.Instructions.Single(instruction => instruction.Offset == offset);

	private static bool Calls(Instruction instruction, string owner, string name, int count) =>
		instruction.OpCode == OpCodes.Call && instruction.Operand is MethodReference call &&
		call.DeclaringType?.FullName == owner && call.Name == name && call.Parameters.Count == count;

	private static void PatchDeposit(ILContext il, Func<Item, bool> original, PotionMagicStorageCustody custody)
	{
		Instruction call = il.Body.Instructions.Single(instruction => Calls(instruction,
			"MagicStorage.StorageGUI", "TryDeposit", 1));
		var cursor = new ILCursor(il);
		cursor.Goto(call, MoveType.AfterLabel);
		cursor.Remove();
		cursor.EmitDelegate<Func<Item, bool>>(item => {
			if (!ReferenceEquals(item, Main.mouseItem) || !World.PotionStorageExchange.IsManaged(item))
				return original(item);
			return Main.netMode == NetmodeID.SinglePlayer ? custody.Deposit(item, -1) :
				custody.Submit(item, -1, store: true);
		});
	}

	private static void PatchShiftDeposit(ILContext il, PotionMagicStorageCustody custody)
	{
		Instruction call = il.Body.Instructions.Single(instruction => instruction.OpCode == OpCodes.Callvirt &&
			instruction.Operand is MethodReference method && method.DeclaringType?.FullName == "MagicStorage.Components.TEStorageHeart" &&
			method.Name == "TryDeposit" && method.Parameters.Count == 1);
		var cursor = new ILCursor(il);
		cursor.Goto(call.Next, MoveType.Before);
		ILLabel done = cursor.MarkLabel();
		cursor.Goto(call, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldarg_3);
		cursor.EmitDelegate<Func<Item, Item[], int, bool>>((item, inventory, slot) => {
			if (World.PotionStorageExchange.IsManaged(item) &&
				ReferenceEquals(inventory, Main.LocalPlayer.inventory) && (uint)slot < 50) {
				if (Main.netMode == NetmodeID.SinglePlayer) {
					custody.Deposit(item, slot);
				}
				else custody.Submit(item, slot, store: true);
				return true;
			}
			return false;
		});
		var unhandled = cursor.DefineLabel();
		cursor.Emit(OpCodes.Brfalse, unhandled);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Pop);
		cursor.Emit(OpCodes.Br, done);
		cursor.MarkLabel(unhandled);
	}

	private static void PatchRow(ILContext il, int offset, Func<Item, bool, bool, Item> original,
		PotionMagicStorageCustody custody)
	{
		var call = At(il, offset);
		if (!Calls(call, "MagicStorage.StorageGUI", "DoWithdraw", 3) ||
			!call.Previous.MatchLdcI4(0))
			throw new InvalidDataException("Unexpected Magic Storage potion row call.");
		var cursor = new ILCursor(il);
		cursor.Goto(call, MoveType.AfterLabel);
		cursor.Remove();
		cursor.EmitDelegate<Func<Item, bool, bool, Item>>((item, inventory, keepOne) => {
			if (item.stack != 1)
				return original(item, inventory, keepOne);
			if (item.ModItem is NoitaWand wand) {
				wand.StorageSelection = true;
				try {
					RuntimeDiagnostics.Observer?.Event("magic_storage_wand_row", new {
						right = offset == 0x00b3, inventory, wand.NetworkId,
					});
					return original(item, inventory, keepOne);
				}
				finally { wand.StorageSelection = false; }
			}
			if (item.ModItem is NoitaThing { IsPowderStash: true } pouch) {
				if (Main.netMode != NetmodeID.SinglePlayer)
					return original(item, inventory, keepOne);
				pouch.StorageSelection = true;
				try {
					return original(item, inventory, keepOne);
				}
				finally { pouch.StorageSelection = false; }
			}
			if (item.ModItem is not NoitaThing { IsPotion: true } potion)
				return original(item, inventory, keepOne);
			potion.StorageSelection = true;
			try {
				RuntimeDiagnostics.Observer?.Event("magic_storage_potion_row", new {
					right = offset == 0x00b3, inventory, potion.ContainerIdentity, potion.OwnershipEpoch,
				});
				if (World.PotionStorageExchange.IsManaged(item)) {
					if (Main.netMode == NetmodeID.SinglePlayer)
						return custody.Withdraw(item, inventory, keepOne);
					var player = Main.LocalPlayer;
					int roleSlot = inventory ? World.PotionStorageChest.PickupSlot(player, item) : -1;
					if (roleSlot >= 0 || Main.mouseItem.IsAir)
						custody.Submit(item, roleSlot, store: false, inventory);
					return new Item();
				}
				return original(item, inventory, keepOne);
			}
			finally { potion.StorageSelection = false; }
		});
	}

	private static void PatchCandidate(ILContext il)
	{
		var match = At(il, 0x0044);
		var next = At(il, 0x010d);
		if (!Calls(At(il, 0x0025), "MagicStorage.ItemData", "Matches", 2) ||
			!match.MatchLdloc(2) || !next.MatchLdloc(1))
			throw new InvalidDataException("Unexpected Magic Storage potion candidate loop.");
		var cursor = new ILCursor(il);
		cursor.Goto(next);
		var skip = cursor.MarkLabel();
		cursor.Goto(match, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldloc_2);
		cursor.EmitDelegate<Func<Item, Item, bool>>(AcceptCandidate);
		cursor.Emit(OpCodes.Brfalse, skip);

		// The first withdrawal clones a physical stack and directly assigns its count.
		// Give a partial card withdrawal the same identity split as ItemLoader.TransferWithLimit.
		var clone = il.Body.Instructions.Single(op => op.MatchCallvirt<Item>(nameof(Item.Clone)) || op.MatchCall<Item>(nameof(Item.Clone)));
		var assign = il.Body.Instructions.SkipWhile(op => op != clone).First(op => op.MatchStfld<Item>(nameof(Item.stack)));
		if (!assign.Previous.MatchLdloc(out int count)) throw new InvalidDataException("Unexpected Magic Storage withdrawal amount.");
		cursor.Goto(clone, MoveType.After);
		cursor.Emit(OpCodes.Ldloc_2);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[count]);
		cursor.EmitDelegate<Func<Item, Item, int, Item>>((copy, source, amount) => {
			if (copy.ModItem is SpellItem card) card.SplitStack(source, amount);
			return copy;
		});
	}

	private static void PatchDirectDeposit(ILContext il, PotionMagicStorageCustody custody)
	{
		var cursor = new ILCursor(il);
		var allow = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<Item, bool>>(custody.BlocksDirectDeposit);
		cursor.Emit(OpCodes.Brfalse, allow);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(allow);
	}

	private static void PatchClientDirectTryDeposit(ILContext il, PotionMagicStorageCustody custody)
	{
		var cursor = new ILCursor(il);
		var allow = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<Item, bool>>(custody.BlocksClientDirectTryDeposit);
		cursor.Emit(OpCodes.Brfalse, allow);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(allow);
	}

	private static void PatchClientBankDeposit(ILContext il)
	{
		var cursor = new ILCursor(il);
		var proceed = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarga, il.Method.Parameters[0]);
		cursor.Emit(OpCodes.Ldarga, il.Method.Parameters[2]);
		cursor.EmitDelegate<BankDepositFilter>(FilterClientBankDeposit);
		cursor.Emit(OpCodes.Brfalse, proceed);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(proceed);
	}

	private static bool FilterClientBankDeposit(ref Item[] inventory, ref Action<Player, Item[]> netResult)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || inventory == null)
			return false;
		bool anyManaged = false;
		bool anyEligibleOrdinary = false;
		for (int i = 0; i < inventory.Length; i++) {
			Item item = inventory[i];
			if (item == null || item.IsAir) continue;
			if (World.PotionStorageExchange.IsManaged(item)) anyManaged = true;
			else if (!item.favorited) anyEligibleOrdinary = true;
		}
		if (!anyManaged) return false;
		if (!anyEligibleOrdinary) return true;
		Item[] source = inventory;
		var wire = (Item[])inventory.Clone();
		var skipped = new List<int>();
		for (int i = 0; i < wire.Length; i++) {
			if (World.PotionStorageExchange.IsManaged(wire[i])) {
				skipped.Add(i);
				wire[i] = new Item();
			}
		}
		inventory = wire;
		Action<Player, Item[]> originalAction = netResult;
		netResult = (player, returned) => {
			if (returned != null) {
				for (int k = 0; k < skipped.Count; k++) {
					int idx = skipped[k];
					if ((uint)idx < (uint)returned.Length && (uint)idx < (uint)source.Length)
						returned[idx] = source[idx] ?? new Item();
				}
			}
			originalAction?.Invoke(player, returned);
		};
		return false;
	}

	private static bool AcceptCandidate(Item query, Item candidate)
	{
		if (query.ModItem is SpellItem card) return card.CanStack(candidate);
		if (query.ModItem is NoitaWand { StorageSelection: true } requestedWand) {
			bool wandMatch = query.stack == 1 && candidate.stack == 1 && query.type == candidate.type &&
				query.prefix == candidate.prefix && candidate.ModItem is NoitaWand { StorageSelection: false } actualWand &&
				Core.Lite.MagicStorageWandMatch.Matches(
					requestedWand.NetworkId, requestedWand.Tier, requestedWand.Level, requestedWand.SpriteId, requestedWand.SpritePath,
					requestedWand.WandName, requestedWand.OwnName, requestedWand.PerkUpgrades, requestedWand.Edited, requestedWand.State,
					actualWand.NetworkId, actualWand.Tier, actualWand.Level, actualWand.SpriteId, actualWand.SpritePath,
					actualWand.WandName, actualWand.OwnName, actualWand.PerkUpgrades, actualWand.Edited, actualWand.State);
			RuntimeDiagnostics.Observer?.Event("magic_storage_wand_candidate", new {
				mode = Main.netMode, match = wandMatch, requestedWand.NetworkId,
			});
			return wandMatch;
		}
		if (query.ModItem is NoitaThing { IsPowderStash: true, StorageSelection: true } requestedPouch) {
			return query.stack == 1 && candidate.stack == 1 && query.type == candidate.type &&
				query.prefix == candidate.prefix && candidate.ModItem is NoitaThing { IsPowderStash: true, StorageSelection: false } actualPouch &&
				SamePotionContents(requestedPouch.Contents, actualPouch.Contents);
		}
		if (query.ModItem is not NoitaThing { IsPotion: true, StorageSelection: true } requested)
			return true;
		bool match = query.stack == 1 && candidate.stack == 1 && query.type == candidate.type &&
			query.prefix == candidate.prefix && candidate.ModItem is NoitaThing { IsPotion: true, StorageSelection: false } actual &&
			requested.ContainerIdentity == actual.ContainerIdentity && requested.OwnershipEpoch == actual.OwnershipEpoch &&
			SamePotionContents(requested.Contents, actual.Contents);
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_candidate", new {
			mode = Main.netMode, match, requested.ContainerIdentity, requested.OwnershipEpoch,
		});
		return match;
	}

	private static bool SamePotionContents(Dictionary<string, float> requested, Dictionary<string, float> actual) =>
		requested.Count == actual.Count && requested.All(entry =>
			actual.TryGetValue(entry.Key, out float amount) && entry.Value.Equals(amount));

	private void PatchReplicaMiss(ILContext il)
	{
		var match = il.Body.Instructions.Single(instruction =>
			Calls(instruction, "MagicStorage.Components.TEStorageUnit", "WithdrawFromItemCollection", 7));
		var branch = match.Next;
		var miss = branch.Next;
		if ((branch.OpCode != OpCodes.Brtrue && branch.OpCode != OpCodes.Brtrue_S) ||
			!miss.MatchLdloc(1) || miss.Next.OpCode != OpCodes.Ret)
			throw new InvalidDataException("Unexpected Magic Storage potion withdrawal result.");
		var cursor = new ILCursor(il);
		cursor.Goto(miss, MoveType.AfterLabel);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Action<TileEntity, Item>>(RecoverReplica);
	}

	private void RecoverReplica(TileEntity unit, Item query)
	{
		// The original method already rejects clients outside its NetReceive replay scope.
		bool exactQuery = query.ModItem is NoitaThing { IsPotion: true, StorageSelection: true } or NoitaWand { StorageSelection: true };
		if (Main.netMode != NetmodeID.MultiplayerClient || !exactQuery || !_replicaRefresh.TryAdd(unit, this))
			return;
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_replica_refresh", new { unit.Position.X, unit.Position.Y });
		_syncUnit(unit.Position);
	}
}
