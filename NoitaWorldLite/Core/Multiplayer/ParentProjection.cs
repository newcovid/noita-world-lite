using System;
using System.IO;
using NoitaWorld.Core.WorldGen;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct ParentMapPiece(string Name, int X, int Y, int Width, int Height, int OffsetX, int OffsetY);

/// <summary>An owning fused server's actual layout, copied through the coordinator before a vertical server starts.</summary>
public sealed record ParentProjection(int World, int Round, ParentMapPiece[] Map, HellZone[] Hell)
{
	public const int MaxPieces = 256, MaxZones = 64, MaxCoordinate = 1 << 24;

	private void Validate()
	{
		if (!SubworldArea.IsFused(World) || Round is < 0 or > 10_000 || Map.Length is < 1 or > MaxPieces || Hell.Length > MaxZones)
			throw new InvalidDataException("parent projection header");
		foreach (var p in Map) {
			if (string.IsNullOrEmpty(p.Name) || p.Width <= 0 || p.Height <= 0) throw new InvalidDataException("parent projection piece");
			foreach (int n in new[] { p.X, p.Y, p.Width, p.Height, p.OffsetX, p.OffsetY })
				if (n < -MaxCoordinate || n > MaxCoordinate) throw new InvalidDataException("parent projection coordinate");
		}
		foreach (var h in Hell) {
			if (h.Width <= 0 || h.Height <= 0) throw new InvalidDataException("parent projection entrance");
			foreach (int n in new[] { h.X, h.Y, h.Width, h.Height, h.MapX, h.MapY })
				if (n < -MaxCoordinate || n > MaxCoordinate) throw new InvalidDataException("parent projection entrance coordinate");
		}
	}

	public void Write(BinaryWriter w)
	{
		Validate();
		w.Write(World); w.Write(Round); w.Write((ushort)Map.Length);
		foreach (var p in Map) {
			Protocol.Text(w, p.Name, 128);
			w.Write(p.X); w.Write(p.Y); w.Write(p.Width); w.Write(p.Height); w.Write(p.OffsetX); w.Write(p.OffsetY);
		}
		w.Write((byte)Hell.Length);
		foreach (var h in Hell) {
			w.Write(h.X); w.Write(h.Y); w.Write(h.Width); w.Write(h.Height); w.Write(h.MapX); w.Write(h.MapY);
		}
	}

	public static ParentProjection Read(BinaryReader r)
	{
		int world = r.ReadInt32(), round = r.ReadInt32(), count = r.ReadUInt16();
		if (count is < 1 or > MaxPieces) throw new InvalidDataException("parent projection count");
		var map = new ParentMapPiece[count];
		for (int i = 0; i < count; i++) map[i] = new(Protocol.Text(r, 128), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
		int zones = r.ReadByte();
		if (zones > MaxZones) throw new InvalidDataException("parent projection zones");
		var hell = new HellZone[zones];
		for (int i = 0; i < zones; i++) hell[i] = new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
		var result = new ParentProjection(world, round, map, hell);
		result.Validate();
		return result;
	}
}
