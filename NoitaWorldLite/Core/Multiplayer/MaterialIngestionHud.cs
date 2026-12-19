using System;
using System.IO;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Owner-only timed material rows, separate from the bounded list of gameplay effects.</summary>
internal readonly record struct MaterialIngestionHud(byte Kind, IngestionHud Dose)
{
	private static readonly string[] Ids = [
		"BERSERK", "MOVEMENT_FASTER_2X", "FASTER_LEVITATION", "MANA_REGENERATION", "TELEPORTATION", "UNSTABLE_TELEPORTATION",
		"CONFUSION", "WORM_ATTRACTOR", "WEAKNESS", "HP_REGENERATION", "CHARM", "FARTS", "RAINBOW_FARTS",
		IngestionDose.CurseCloud, IngestionDose.PolymorphProtection,
	];
	internal const byte KillRecharge = 128;
	internal const byte Mammi = KillRecharge + (int)PolymorphStainKind.Unstable + 1;
	private const int ExtraRows = 2 + (int)PolymorphStainKind.Unstable;
	internal const string KillRechargeId = "MANA_FROM_KILLS";
	internal static int KindCount => Ids.Length;
	internal static int KindOf(string id) => Array.IndexOf(Ids, id);
	internal static string Id(int kind) => kind == KillRecharge ? KillRechargeId : Ids[kind];
	internal PolymorphStainKind Polymorph => Kind is > KillRecharge and <= KillRecharge + (byte)PolymorphStainKind.Unstable
		? (PolymorphStainKind)(Kind - KillRecharge) : PolymorphStainKind.None;
	internal static bool HasPolymorph(MaterialIngestionHud[] entries) =>
		entries != null && Array.Exists(entries, static entry => entry.Polymorph != PolymorphStainKind.None);
	internal static MaterialIngestionHud PolymorphCue(PolymorphStainKind kind, IngestionDose dose, uint tick) =>
		new((byte)(KillRecharge + (int)kind), new((int)Math.Clamp(Math.Round(dose.At(tick) * 60), 1, int.MaxValue), dose.CauseAt(tick)));

	internal static void Write(BinaryWriter writer, MaterialIngestionHud[] entries)
	{
		if (entries == null || entries.Length == 0) { writer.Write((byte)0); return; }
		if (entries.Length > KindCount + ExtraRows) throw new InvalidDataException("material ingestion count");
		writer.Write((byte)entries.Length);
		int previous = -1;
		foreach (var entry in entries) {
			Validate(entry, previous);
			previous = entry.Kind;
			writer.Write(entry.Kind);
			writer.Write(entry.Dose.Frames);
			writer.Write(entry.Dose.Cause.Material);
			writer.Write(entry.Dose.Cause.Mixed);
		}
	}

	internal static MaterialIngestionHud[] Read(BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (count == 0) return null;
		if (count > KindCount + ExtraRows) throw new InvalidDataException("material ingestion count");
		var entries = new MaterialIngestionHud[count];
		int previous = -1;
		for (int i = 0; i < count; i++) {
			byte kind = reader.ReadByte();
			int frames = reader.ReadInt32();
			ushort material = reader.ReadUInt16();
			byte flags = reader.ReadByte();
			if (flags > 1) throw new InvalidDataException("material ingestion flags");
			var entry = new MaterialIngestionHud(kind, new(frames, new(material, flags == 1)));
			Validate(entry, previous);
			entries[i] = entry;
			previous = kind;
		}
		return entries;
	}

	private static void Validate(MaterialIngestionHud entry, int previous)
	{
		if (entry.Kind >= KindCount && entry.Kind is not (KillRecharge or Mammi) && entry.Polymorph == PolymorphStainKind.None ||
			entry.Kind <= previous || entry.Dose.Frames <= 0 ||
			entry.Dose.Cause is { Material: 0, Mixed: true } ||
			entry.Kind == Mammi && (entry.Dose.Frames != 1 || entry.Dose.Cause is { Material: 0 } or { Mixed: true }) ||
			entry.Kind == KillRecharge && (entry.Dose.Frames > WandRechargeWindow.KillDuration || entry.Dose.Cause != default))
			throw new InvalidDataException("material ingestion entry");
	}

	internal static bool ChangedSince(MaterialIngestionHud[] current, MaterialIngestionHud[] previous, uint elapsed)
	{
		var before = previous.AsSpan();
		var after = current.AsSpan();
		if (before.Length != after.Length) return true;
		for (int i = 0; i < after.Length; i++)
			if (after[i].Kind != before[i].Kind || after[i].Dose.ChangedSince(before[i].Dose, elapsed)) return true;
		return false;
	}
}
