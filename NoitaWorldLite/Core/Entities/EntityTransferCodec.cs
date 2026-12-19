using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NoitaWorld.Core.Entities;

/// <summary>Counts and lengths are checked before allocation. No compression expands the 4 MiB transfer budget.</summary>
public static class EntityTransferCodec
{
	private const int Magic = 0x4E574547, MaxFields = 4096, MaxText = 256 * 1024;
	public static byte[] Encode(EntityTransferSnapshot graph)
	{
		graph.Validate();
		using var stream = new MemoryStream(); using var w = new BinaryWriter(stream, Encoding.UTF8, true);
		w.Write(Magic); w.Write(EntityTransferSnapshot.Version); w.Write(WorldScale.NoitaPixelsPerTile);
		Guid(w, graph.Owner); w.Write(graph.Frame); w.Write(graph.OriginX); w.Write(graph.OriginY); w.Write(graph.Nodes.Count);
		foreach (var n in graph.Nodes) {
			Guid(w, n.Id); Guid(w, n.Parent); Guid(w, n.Relation); Text(w, n.Name); Text(w, n.File);
			w.Write(n.X); w.Write(n.Y); w.Write(n.Angle); w.Write(n.ScaleX); w.Write(n.ScaleY); w.Write(n.DeathSent); w.Write(n.Wreck); w.Write(n.ParentCarrier);
			Strings(w, n.Tags); Bag(w, n.State); w.Write(n.Components.Count);
			foreach (var c in n.Components) {
				Guid(w, c.Id); Text(w, c.Type); w.Write(c.Enabled); w.Write(c.Initialized); Strings(w, c.Tags);
				Bag(w, c.Fields); Bag(w, c.State); Count(w, c.Objects.Count, MaxFields);
				foreach (var (name, values) in c.Objects) { Text(w, name); Bag(w, values); }
			}
			Budget(w);
		}
		Budget(w); return stream.ToArray();
	}
	public static EntityTransferSnapshot Decode(byte[] data)
	{
		if (data == null || data.Length > EntityTransferSnapshot.MaxBytes) throw new InvalidDataException("transfer byte budget");
		using var s = new MemoryStream(data, false); using var r = new BinaryReader(s, Encoding.UTF8, true);
		if (r.ReadInt32() != Magic || r.ReadInt32() != EntityTransferSnapshot.Version) throw new InvalidDataException("transfer format/version");
		WorldScale.RequireSavedScale(r.ReadInt32());
		var graph = new EntityTransferSnapshot { Owner = Guid(r), Frame = r.ReadInt64(), OriginX = r.ReadSingle(), OriginY = r.ReadSingle() };
		int nodes = Count(r, EntityTransferSnapshot.MaxEntities);
		for (int i = 0; i < nodes; i++) {
			var n = new EntityTransferSnapshot.Node { Id = Guid(r), Parent = Guid(r), Relation = Guid(r), Name = Text(r), File = Text(r),
				X = r.ReadSingle(), Y = r.ReadSingle(), Angle = r.ReadSingle(), ScaleX = r.ReadSingle(), ScaleY = r.ReadSingle(),
				DeathSent = r.ReadBoolean(), Wreck = r.ReadBoolean(), ParentCarrier = r.ReadBoolean(), Tags = Strings(r), State = Bag(r) };
			int components = Count(r, EntityTransferSnapshot.MaxComponents);
			for (int j = 0; j < components; j++) {
				var c = new EntityTransferSnapshot.Component { Id = Guid(r), Type = Text(r), Enabled = r.ReadBoolean(), Initialized = r.ReadBoolean(),
					Tags = Strings(r), Fields = Bag(r), State = Bag(r) };
				int objects = Count(r, MaxFields);
				for (int k = 0; k < objects; k++) if (!c.Objects.TryAdd(Text(r), Bag(r))) throw new InvalidDataException("duplicate transfer object");
				n.Components.Add(c);
			}
			graph.Nodes.Add(n);
		}
		if (s.Position != s.Length) throw new InvalidDataException("transfer trailing bytes");
		graph.Validate(); return graph;
	}
	internal static void Guid(BinaryWriter w, Guid id) => w.Write(id.ToByteArray());
	internal static Guid Guid(BinaryReader r) => new(Bytes(r, 16));
	internal static void Text(BinaryWriter w, string value) { value ??= ""; Count(w, Encoding.UTF8.GetByteCount(value), MaxText); w.Write(Encoding.UTF8.GetBytes(value)); Budget(w); }
	internal static string Text(BinaryReader r) => new UTF8Encoding(false, true).GetString(Bytes(r, Count(r, MaxText)));
	internal static byte[] Bytes(BinaryReader r, int count)
	{
		if (count < 0 || count > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("truncated transfer data");
		byte[] value = r.ReadBytes(count); if (value.Length != count) throw new EndOfStreamException(); return value;
	}
	private static void Strings(BinaryWriter w, string[] values) { Count(w, values.Length, MaxFields); foreach (string s in values) Text(w, s); }
	private static string[] Strings(BinaryReader r) { int n = Count(r, MaxFields); var values = new string[n]; for (int i = 0; i < n; i++) values[i] = Text(r); return values; }
	internal static void Bag(BinaryWriter w, Dictionary<string, object> bag)
	{
		Count(w, bag.Count, MaxFields);
		foreach (var (key, value) in bag) {
			Text(w, key);
			Value(w, value);
			Budget(w);
		}
	}
	internal static Dictionary<string, object> Bag(BinaryReader r)
	{
		int count = Count(r, MaxFields); var bag = new Dictionary<string, object>(StringComparer.Ordinal);
		for (int i = 0; i < count; i++) {
			string key = Text(r);
			object value = Value(r);
			if (!bag.TryAdd(key, value)) throw new InvalidDataException("duplicate transfer field");
		}
		return bag;
	}
	internal static bool CanTransferValue(object value) => value is null or bool or int or uint or long or float or double or string or Vec2 or byte[] or EntityTransferSnapshot.Reference or byte or short;
	internal static void Value(BinaryWriter w, object value)
	{
		switch (value) {
			case null: w.Write((byte)0); break;
			case bool v: w.Write((byte)1); w.Write(v); break;
			case int v: w.Write((byte)2); w.Write(v); break;
			case uint v: w.Write((byte)3); w.Write(v); break;
			case long v: w.Write((byte)4); w.Write(v); break;
			case float v: w.Write((byte)5); w.Write(v); break;
			case double v: w.Write((byte)6); w.Write(v); break;
			case string v: w.Write((byte)7); Text(w, v); break;
			case Vec2 v: w.Write((byte)8); w.Write(v.X); w.Write(v.Y); break;
			case byte[] v: w.Write((byte)9); Count(w, v.Length, EntityTransferSnapshot.MaxBytes); w.Write(v); break;
			case EntityTransferSnapshot.Reference v: w.Write((byte)10); Guid(w, v.Id); w.Write(v.Component); break;
			case byte v: w.Write((byte)11); w.Write(v); break;
			case short v: w.Write((byte)12); w.Write(v); break;
			default: throw new InvalidDataException($"unsupported transfer value: {value.GetType().Name}");
		}
	}
	internal static object Value(BinaryReader r)
	{
		return r.ReadByte() switch {
			0 => null, 1 => r.ReadBoolean(), 2 => r.ReadInt32(), 3 => r.ReadUInt32(), 4 => r.ReadInt64(),
			5 => r.ReadSingle(), 6 => r.ReadDouble(), 7 => Text(r), 8 => new Vec2(r.ReadSingle(), r.ReadSingle()),
			9 => Bytes(r, Count(r, EntityTransferSnapshot.MaxBytes)), 10 => new EntityTransferSnapshot.Reference(Guid(r), r.ReadBoolean()),
			11 => r.ReadByte(), 12 => r.ReadInt16(),
			_ => throw new InvalidDataException("transfer value kind"),
		};
	}
	internal static void Count(BinaryWriter w, int n, int max) { if (n < 0 || n > max) throw new InvalidDataException("transfer count budget"); w.Write(n); }
	internal static int Count(BinaryReader r, int max) { int n = r.ReadInt32(); if (n < 0 || n > max) throw new InvalidDataException("transfer count budget"); return n; }
	private static void Budget(BinaryWriter w) { if (w.BaseStream.Length > EntityTransferSnapshot.MaxBytes) throw new InvalidDataException("transfer byte budget"); }
}

/// <summary>Explicit private state adapter. Implementations restore progress and rebuild only derived host resources.</summary>
public interface IEntityTransferState
{
	Dictionary<string, object> CaptureTransferState();
	void RestoreTransferState(Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context);
}
