using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>Host state uses the same bounded scalar encoding as the core, with explicit bounded compounds/arrays.
/// Ordinary world TagIO permits larger allocations; a carried graph must validate each length before allocation.</summary>
internal static class TransferTagCodec
{
	internal static byte[] Encode(TagCompound tag)
	{
		if (tag == null) return Array.Empty<byte>();
		using var stream = new MemoryStream(); using var w = new BinaryWriter(stream, Encoding.UTF8, true);
		Write(w, tag, 0); return stream.ToArray();
	}
	internal static TagCompound Decode(byte[] data)
	{
		if (data.Length == 0) return null;
		if (data.Length > EntityTransferSnapshot.MaxBytes) throw new InvalidDataException("host transfer size");
		using var stream = new MemoryStream(data, false); using var r = new BinaryReader(stream, Encoding.UTF8, true);
		var tag = Read(r, 0);
		if (stream.Position != stream.Length) throw new InvalidDataException("host transfer trailing bytes");
		return tag;
	}
	private static void Write(BinaryWriter w, TagCompound tag, int depth)
	{
		if (depth > 16) throw new InvalidDataException("host transfer depth");
		EntityTransferCodec.Count(w, tag.Count, 4096);
		foreach (var (key, value) in tag) {
			EntityTransferCodec.Text(w, key);
			switch (value) {
				case TagCompound t: w.Write((byte)1); Write(w, t, depth + 1); break;
				case int[] ints:
					w.Write((byte)2); EntityTransferCodec.Count(w, ints.Length, 262144); foreach (int n in ints) w.Write(n); break;
				case IList<TagCompound> compounds:
					w.Write((byte)3); EntityTransferCodec.Count(w, compounds.Count, 1024); foreach (var t in compounds) Write(w, t, depth + 1); break;
				default: w.Write((byte)0); EntityTransferCodec.Bag(w, new() { ["v"] = value }); break;
			}
			if (w.BaseStream.Length > EntityTransferSnapshot.MaxBytes) throw new InvalidDataException("host transfer size");
		}
	}
	private static TagCompound Read(BinaryReader r, int depth)
	{
		if (depth > 16) throw new InvalidDataException("host transfer depth");
		int count = EntityTransferCodec.Count(r, 4096); var tag = new TagCompound();
		for (int i = 0; i < count; i++) {
			string key = EntityTransferCodec.Text(r);
			object value;
			switch (r.ReadByte()) {
				case 0: value = EntityTransferCodec.Bag(r)["v"]; break;
				case 1: value = Read(r, depth + 1); break;
				case 2:
					int length = EntityTransferCodec.Count(r, 262144);
					if (length * 4L > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("host transfer integer array");
					var ints = new int[length]; for (int k = 0; k < length; k++) ints[k] = r.ReadInt32(); value = ints; break;
				case 3:
					int n = EntityTransferCodec.Count(r, 1024); var list = new List<TagCompound>(); for (int k = 0; k < n; k++) list.Add(Read(r, depth + 1)); value = list; break;
				default: throw new InvalidDataException("host transfer kind");
			}
			if (tag.ContainsKey(key)) throw new InvalidDataException("host transfer duplicate key");
			tag[key] = value;
		}
		return tag;
	}
}
