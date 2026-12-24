using System;
using System.IO;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The installed artwork and pose carried by a plant cell, shared by save and projection.</summary>
internal static class GroundSpriteCodec
{
	private const int FileBytes = 256, AnimationBytes = 128;
	internal const int MaxSlotBytes = 2 + 2 + FileBytes + 2 + AnimationBytes + sizeof(int) + 8 * sizeof(float) + 1;
	internal const int MaxBytes = 2 + CellChunk.Area * MaxSlotBytes;

	internal static void Write(BinaryWriter w, CellGroundSprite sprite)
	{
		Protocol.Text(w, sprite.File, FileBytes);
		Protocol.Text(w, sprite.Animation, AnimationBytes);
		w.Write(sprite.Frame);
		w.Write(sprite.Rotation);
		w.Write(sprite.Scale.X); w.Write(sprite.Scale.Y);
		w.Write(sprite.Anchor.X); w.Write(sprite.Anchor.Y);
		w.Write(sprite.Offset.X); w.Write(sprite.Offset.Y);
		w.Write(sprite.Alpha);
		w.Write((byte)((sprite.Lit ? 1 : 0) | (sprite.Additive ? 2 : 0) | (sprite.Vegetation ? 4 : 0)));
	}

	internal static CellGroundSprite Read(BinaryReader r)
	{
		string file = Protocol.Text(r, FileBytes), animation = Protocol.Text(r, AnimationBytes);
		if (!file.StartsWith("data/", StringComparison.Ordinal) || file.Contains("..", StringComparison.Ordinal) ||
			file.Contains('\\') || file.Contains('\0') || animation.Contains('\0'))
			throw new InvalidDataException("ground sprite asset");
		int frame = r.ReadInt32();
		float rotation = Protocol.Finite(r, 1e4f);
		var scale = new Vec2(Protocol.Finite(r, 1e3f), Protocol.Finite(r, 1e3f));
		var anchor = new Vec2(Protocol.Finite(r, 1e4f), Protocol.Finite(r, 1e4f));
		var offset = new Vec2(Protocol.Finite(r, 1), Protocol.Finite(r, 1));
		float alpha = Protocol.Finite(r, 1);
		byte flags = r.ReadByte();
		if (frame < 0 || alpha < 0 || flags > 7) throw new InvalidDataException("ground sprite pose");
		return new(file, animation, frame, rotation, scale, anchor, alpha, (flags & 1) != 0, (flags & 2) != 0, offset, (flags & 4) != 0);
	}

	internal static void WriteSlots(BinaryWriter w, ReadOnlySpan<GroundSpriteSlot> slots)
	{
		if (slots.Length > CellChunk.Area)
			throw new InvalidDataException("ground sprite count");
		w.Write((ushort)slots.Length);
		foreach (var slot in slots) {
			if ((uint)slot.Index >= CellChunk.Area)
				throw new InvalidDataException("ground sprite cell");
			w.Write((ushort)slot.Index);
			Write(w, slot.Appearance);
		}
	}

	internal static GroundSpriteSlot[] ReadSlots(BinaryReader r, ReadOnlySpan<ushort> materials)
	{
		if (r.BaseStream.Position == r.BaseStream.Length) return null;
		int count = r.ReadUInt16(), previous = -1;
		if (count is < 1 or > CellChunk.Area) throw new InvalidDataException("ground sprite count");
		var slots = new GroundSpriteSlot[count];
		for (int n = 0; n < count; n++) {
			int index = r.ReadUInt16();
			if (index <= previous || index >= materials.Length || materials[index] == 0)
				throw new InvalidDataException("ground sprite cell");
			slots[n] = new(index, Read(r));
			previous = index;
		}
		return slots;
	}

	internal static GroundSpriteSlot[] ReadSavedSlots(BinaryReader r, ReadOnlySpan<ushort> materials, Func<ushort, bool> isPlant, out int discarded)
	{
		discarded = 0;
		if (r.BaseStream.Position == r.BaseStream.Length) return null;
		int count;
		try { count = r.ReadUInt16(); }
		catch (EndOfStreamException) { discarded++; return null; }
		if (count is < 1 or > CellChunk.Area) { discarded++; return null; }
		var slots = new System.Collections.Generic.List<GroundSpriteSlot>(count);
		int previous = -1;
		for (int n = 0; n < count; n++) {
			int index;
			CellGroundSprite sprite;
			try {
				index = r.ReadUInt16();
				sprite = Read(r);
			}
			catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException) {
				discarded += count - n;
				break;
			}
			if (index <= previous || index >= materials.Length || materials[index] == 0 || !isPlant(materials[index])) {
				discarded++;
				continue;
			}
			slots.Add(new(index, sprite));
			previous = index;
		}
		if (r.BaseStream.Position != r.BaseStream.Length) discarded++;
		return slots.Count > 0 ? slots.ToArray() : null;
	}

	internal static byte[] EncodeSlots(ReadOnlySpan<GroundSpriteSlot> slots)
	{
		using var bytes = new MemoryStream();
		using (var w = new BinaryWriter(bytes, Protocol.Utf8, leaveOpen: true)) WriteSlots(w, slots);
		return bytes.ToArray();
	}
}
