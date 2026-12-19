using System;
using System.IO;
using System.Security.Cryptography;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>The exact before and after items of one shared-inventory action.</summary>
internal sealed record PotionStorageExchange
{
	internal enum Direction : byte { Store = 1, Receive }

	internal sealed record Leg(Guid Action, Direction Direction, Guid Container, Guid Before, Guid After,
		string Materials, TagCompound PreviousItem, TagCompound CommittedItem);

	internal Guid Action { get; }
	internal Guid World { get; }
	internal Guid Role { get; }
	internal TagCompound ChestBefore { get; }
	internal TagCompound RoleBefore { get; }
	internal Leg Store { get; }
	internal Leg Receive { get; }
	internal TagCompound ChestAfter => Store?.CommittedItem ?? RoleBefore;
	internal TagCompound RoleAfter => Receive?.CommittedItem ?? ChestBefore;
	internal bool IsPureStore => PotionStorageClassification.IsPureStore(Store != null, Receive != null, ChestBefore != null);
	internal bool HasOrdinaryCompanion => PotionStorageClassification.HasOrdinaryCompanion(Store != null, Receive != null, ChestBefore != null, RoleBefore != null);

	private PotionStorageExchange(Guid action, Guid world, Guid role, TagCompound chestBefore,
		TagCompound roleBefore, Leg store, Leg receive)
	{
		(Action, World, Role, ChestBefore, RoleBefore, Store, Receive) =
			(action, world, role, chestBefore, roleBefore, store, receive);
	}

	internal static bool IsManaged(Item item) =>
		item is { IsAir: false, ModItem: NoitaThing { IsPotion: true } potion } && potion.ContainerIdentity != Guid.Empty;

	internal static PotionStorageExchange Plan(Guid action, Guid world, Guid role, Item chest, Item held)
	{
		if (action == Guid.Empty || world == Guid.Empty || role == Guid.Empty)
			throw new ArgumentException("A shared potion action requires its world and current actor.");
		bool store = IsManaged(held), receive = IsManaged(chest);
		if (!store && !receive) return null;
		var chestBefore = Snapshot(chest);
		var roleBefore = Snapshot(held);
		var put = store ? MakeLeg(action, held, roleBefore, Direction.Store) : null;
		var take = receive ? MakeLeg(action, chest, chestBefore, Direction.Receive) : null;
		if (put != null && take?.Container == put.Container)
			throw new InvalidDataException("A shared exchange cannot move two copies of the same potion container.");
		return new(action, world, role, chestBefore, roleBefore, put, take);
	}

	internal TagCompound ReturnedRoleItem()
	{
		if (Store is not { } original) return RoleBefore;
		var item = ItemIO.Load(original.PreviousItem);
		((NoitaThing)item.ModItem).SetOwnershipEpoch(ReturnEpoch(original));
		return ItemIO.Save(item);
	}

	internal Guid ReturnEpoch(Leg leg)
	{
		if (leg?.Direction != Direction.Store)
			throw new InvalidDataException("Only the original role's staged outgoing item can return.");
		return Derive(Action, leg.Container, leg.Direction, purpose: 3);
	}

	internal TagCompound Save()
	{
		var tag = new TagCompound {
			["action"] = Action.ToString("N"), ["world"] = World.ToString("N"), ["role"] = Role.ToString("N"),
		};
		if (ChestBefore != null) tag["chestBefore"] = ChestBefore;
		if (RoleBefore != null) tag["roleBefore"] = RoleBefore;
		if (Store != null) tag["stored"] = Store.CommittedItem;
		if (Receive != null) tag["received"] = Receive.CommittedItem;
		return tag;
	}

	internal static PotionStorageExchange Read(TagCompound tag)
	{
		Guid action = Parse(tag, "action"), world = Parse(tag, "world"), role = Parse(tag, "role");
		var chest = OptionalItem(tag, "chestBefore");
		var carrier = OptionalItem(tag, "roleBefore");
		var stored = OptionalItem(tag, "stored");
		var received = OptionalItem(tag, "received");
		var put = ReadLeg(action, carrier, stored, Direction.Store);
		var take = ReadLeg(action, chest, received, Direction.Receive);
		if (put == null && take == null || put != null && take?.Container == put.Container)
			throw new InvalidDataException("A shared exchange must have one or two distinct managed containers.");
		return new(action, world, role, chest, carrier, put, take);
	}

	private static Leg ReadLeg(Guid action, TagCompound previous, TagCompound current, Direction direction)
	{
		TagCompound data = previous?.GetCompound("data");
		if (previous == null || previous.GetString("mod") != NaturalPotionPayload.ModName ||
			previous.GetString("name") != "Thing_pickup_potion" || !data.ContainsKey("containerIdentity")) {
			if (current == null) return null;
			throw new InvalidDataException("An ordinary shared-inventory companion has no new ownership epoch.");
		}
		if (current == null)
			throw new InvalidDataException("A managed shared item requires both original and committed save data.");
		Guid id = Parse(data, "containerIdentity"), before = Parse(data, "ownershipEpoch");
		TagCompound nextData = current.GetCompound("data");
		Guid after = Parse(nextData, "ownershipEpoch"), expected = Derive(action, id, direction, purpose: 2);
		string materials = NaturalPotionPayload.ItemDigest(previous);
		if (Parse(nextData, "containerIdentity") != id || after != expected || after == before ||
			NaturalPotionPayload.ItemDigest(current) != materials)
			throw new InvalidDataException("The shared item's committed identity, epoch or materials changed.");
		return new(Derive(action, id, direction, purpose: 1), direction, id, before, after, materials, previous, current);
	}

	private static TagCompound OptionalItem(TagCompound tag, string key) =>
		!tag.ContainsKey(key) ? null : tag.TryGet(key, out TagCompound item) ? item :
			throw new InvalidDataException($"The shared inventory record has invalid {key} item data.");

	private static Guid Parse(TagCompound tag, string key) =>
		Guid.TryParseExact(tag.GetString(key), "N", out var id) && id != Guid.Empty ? id :
			throw new InvalidDataException($"The shared inventory record has no valid {key}.");

	internal static TagCompound Snapshot(Item item) => item == null || item.IsAir ? null : ItemIO.Save(item);

	private static Leg MakeLeg(Guid action, Item item, TagCompound previous, Direction direction)
	{
		var potion = (NoitaThing)item.ModItem;
		if (item.stack != 1 || potion.OwnershipEpoch == Guid.Empty)
			throw new InvalidDataException("Only one verified, intact potion item can move.");
		Guid container = potion.ContainerIdentity;
		Guid legAction = Derive(action, container, direction, purpose: 1);
		Guid epoch = Derive(action, container, direction, purpose: 2);
		var committed = item.Clone();
		((NoitaThing)committed.ModItem).SetOwnershipEpoch(epoch);
		return new(legAction, direction, container, potion.OwnershipEpoch, epoch,
			NaturalPotionPayload.ItemDigest(previous), previous, ItemIO.Save(committed));
	}

	private static Guid Derive(Guid action, Guid container, Direction direction, byte purpose)
	{
		Span<byte> input = stackalloc byte[34];
		action.TryWriteBytes(input);
		container.TryWriteBytes(input[16..]);
		input[32] = (byte)direction;
		input[33] = purpose;
		Span<byte> hash = stackalloc byte[32];
		SHA256.HashData(input, hash);
		return new Guid(hash[..16]);
	}
}
