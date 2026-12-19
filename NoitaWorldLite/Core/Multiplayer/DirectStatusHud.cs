using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

internal enum DirectStatusKind : byte { EnemyTeleport = 1, Weakness, Berserk, Slimy, Confusion, HungryGhost }

/// <summary>An attached HUD icon. Its label and its entity can expire at different updates.</summary>
internal readonly record struct DirectStatusHud(DirectStatusKind Kind, int HolderId, ushort DisplayFrames, ushort VisibleFrames)
{
	internal const int MaxRows = 16;

	internal DirectStatusHud After(uint frames) => frames >= VisibleFrames ? default : this with {
		DisplayFrames = frames >= DisplayFrames ? (ushort)0 : (ushort)(DisplayFrames - frames),
		VisibleFrames = (ushort)(VisibleFrames - frames),
	};

	internal static bool ChangedSince(ReadOnlySpan<DirectStatusHud> current, ReadOnlySpan<DirectStatusHud> previous, uint elapsed)
	{
		if (current.Length != previous.Length) return true;
		for (int i = 0; i < current.Length; i++)
			if (current[i] != previous[i].After(elapsed)) return true;
		return false;
	}

	internal static void Write(BinaryWriter writer, ReadOnlySpan<DirectStatusHud> rows)
	{
		if (rows.Length > MaxRows) throw new InvalidDataException("direct status count");
		writer.Write((byte)rows.Length);
		for (int i = 0; i < rows.Length; i++) {
			DirectStatusHud row = rows[i];
			Validate(row, rows[..i]);
			writer.Write((byte)row.Kind);
			writer.Write(row.HolderId);
			writer.Write(row.DisplayFrames);
			writer.Write(row.VisibleFrames);
		}
	}

	internal static DirectStatusHud[] Read(BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (count > MaxRows) throw new InvalidDataException("direct status count");
		if (count == 0) return Array.Empty<DirectStatusHud>();
		var rows = new DirectStatusHud[count];
		for (int i = 0; i < rows.Length; i++) {
			var row = new DirectStatusHud((DirectStatusKind)reader.ReadByte(), reader.ReadInt32(), reader.ReadUInt16(), reader.ReadUInt16());
			Validate(row, rows.AsSpan(0, i));
			rows[i] = row;
		}
		return rows;
	}

	private static void Validate(DirectStatusHud row, ReadOnlySpan<DirectStatusHud> preceding)
	{
		if (row.Kind is < DirectStatusKind.EnemyTeleport or > DirectStatusKind.HungryGhost || row.HolderId <= 0 ||
			row.VisibleFrames == 0 || row.VisibleFrames > row.DisplayFrames + 1)
			throw new InvalidDataException("direct status entry");
		foreach (var earlier in preceding)
			if (earlier.HolderId == row.HolderId)
				throw new InvalidDataException("direct status identity");
	}
}
