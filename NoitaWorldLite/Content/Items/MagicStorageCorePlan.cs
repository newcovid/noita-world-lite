using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using Terraria.DataStructures;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Items;

internal sealed record MagicStorageCorePlan(Guid Action, Guid World, Guid Owner, Guid Generation, Point16 Where, int Slot,
	Guid Carrier, TagCompound Item, MagicCoreDisk.Frame[] Before, MagicCoreDisk.Frame[] After, string Contents, int Capacity)
{
	internal static readonly string EmptyContents = MagicCoreDisk.ItemsDigest([]);
	internal Guid ReturnCarrier => new(SHA256.HashData(Action.ToByteArray()).AsSpan(0, 16));
	internal string Payload => PotionStorageLedger.Digest(Save());

	internal TagCompound Save() => new() {
		["action"] = Action.ToString("N"), ["world"] = World.ToString("N"), ["owner"] = Owner.ToString("N"),
		["generation"] = Generation.ToString("N"), ["x"] = Where.X, ["y"] = Where.Y, ["slot"] = Slot,
		["carrier"] = Carrier.ToString("N"), ["item"] = Item,
		["before"] = SaveFrames(Before), ["after"] = SaveFrames(After), ["contents"] = Contents, ["capacity"] = Capacity,
	};

	internal static MagicStorageCorePlan Read(TagCompound tag)
	{
		var plan = new MagicStorageCorePlan(Id(tag, "action"), Id(tag, "world"), Id(tag, "owner"), Id(tag, "generation"),
			new Point16(tag.GetShort("x"), tag.GetShort("y")), tag.GetInt("slot"), Id(tag, "carrier"), tag.GetCompound("item"),
			ReadFrames(tag, "before"), ReadFrames(tag, "after"), tag.GetString("contents"), tag.GetInt("capacity"));
		if (plan.Where.X < 0 || plan.Where.Y < 0 || plan.Slot is < -1 or >= 50 ||
			plan.Capacity <= 0 || plan.Contents.Length != 64 || plan.Contents.Any(c => !Uri.IsHexDigit(c)) ||
			!MagicStorageCoreMark.Raw(plan.Item, plan.Owner, plan.Carrier))
			throw new InvalidDataException("The Core transaction lacks the exact held item, frame or slot.");
		return plan;
	}

	internal static MagicStorageCorePlan Read(Journal.Entry entry)
	{
		var plan = Read(entry.Active?.GetCompound("plan") ?? throw new InvalidDataException("Missing Core transaction."));
		if (!Journal.SameTransaction(entry, plan.Record(entry.Stage, entry.Active.GetCompound("proof"))))
			throw new InvalidDataException("The independent Core transaction disagrees with its frozen plan.");
		return plan;
	}

	internal Journal.Entry Record(Journal.Stage stage, TagCompound proof)
	{
		var details = new TagCompound { ["proof"] = proof };
		if (stage is Journal.Stage.WorldCorePrepared or Journal.Stage.RoleCorePrepared)
			details["plan"] = Save();
		return new(Action, World, Owner, Carrier, Generation, ReturnCarrier, stage, Payload, details);
	}

	internal bool Matches(Journal.Entry entry) => entry != null &&
		Journal.SameTransaction(entry, Record(entry.Stage, entry.Active.GetCompound("proof")));

	internal bool Same(MagicStorageCorePlan other) => other != null && Action == other.Action && Payload == other.Payload;
	internal bool IsBefore(MagicCoreDisk.Receipt disk) => disk.Generation == Generation &&
		disk.Frames.SequenceEqual(Before) && disk.Items == EmptyContents;
	internal bool IsAfter(MagicCoreDisk.Receipt disk) => disk.Generation == Generation &&
		disk.Frames.SequenceEqual(After) && disk.Items == Contents;

	internal static Guid Id(TagCompound tag, string key) =>
		Guid.TryParseExact(tag.GetString(key), "N", out Guid result) && result != Guid.Empty ? result :
			throw new InvalidDataException($"The Core action is missing {key}.");

	private static TagCompound[] SaveFrames(MagicCoreDisk.Frame[] frames) => frames.Select(frame => new TagCompound {
		["mod"] = frame.Mod, ["tile"] = frame.Tile, ["x"] = frame.X, ["y"] = frame.Y
	}).ToArray();

	private static MagicCoreDisk.Frame[] ReadFrames(TagCompound tag, string key)
	{
		var frames = tag.GetList<TagCompound>(key)
			.Select(row => new MagicCoreDisk.Frame(row.GetString("mod"), row.GetString("tile"), row.GetShort("x"), row.GetShort("y"))).ToArray();
		if (frames.Length != 4 || frames.Any(frame => frame.Mod != "MagicStorage" || frame.Tile != "StorageUnit") ||
			frames[1].X != frames[0].X + 18 || frames[2].X != frames[0].X || frames[3].X != frames[1].X ||
			frames[2].Y != frames[0].Y + 18 || frames[1].Y != frames[0].Y || frames[3].Y != frames[2].Y)
			throw new InvalidDataException("The Core action has an invalid Unit footprint.");
		return frames;
	}
}
