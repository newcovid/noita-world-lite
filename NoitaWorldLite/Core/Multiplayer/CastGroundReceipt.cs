using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The exact foreground after one successful server write. The serial is assigned at the mutation,
/// including writes from nested events. Pages may finish in a different order.</summary>
public readonly record struct CastGroundChange(ushort X, ushort Y, ulong Serial, PredictedTerrainTile Tile, uint CaptureRevision = 0,
	CastGroundStains Stains = null, ushort CutPixels = 0, PredictedTerrainTile? Before = null)
{
	public bool DetailedBreak { get; init; }
}

public sealed record CastGroundReceipt(CastEventKey? Event, ushort Part, ushort Parts, CastGroundChange[] Tiles)
{
	public const int PerPage = 192;
	private const byte ExtraBit = 128, LowMask = 127;
	public int CastAge { get; init; } = -1;
	internal long? OwnerDue(int elapsed, long update) => elapsed >= 0 && elapsed <= CastAge ? update + CastAge - elapsed : null;
	public void Write(BinaryWriter w)
	{
		w.Write(Event.HasValue);
		if (Event is { } key) { key.Write(w); if (!key.IsSettlement) w.Write(CastAge); }
		w.Write(Part); w.Write(Parts); w.Write((ushort)Tiles.Length);
		foreach (var change in Tiles) {
			w.Write(change.X); w.Write(change.Y); w.Write(change.Serial); w.Write(change.CaptureRevision);
			w.Write((byte)((change.Before.HasValue ? 1 : 0) | (change.DetailedBreak ? 2 : 0)));
			if (change.Before is { } before) {
				w.Write(before.Type);
				if (before.HasTile) {
					w.Write((ushort)before.Pixels); w.Write((byte)before.Shape); w.Write(before.Material); w.Write((byte)before.Flags);
					w.Write(before.Paint); w.Write(before.FrameX); w.Write(before.FrameY);
				}
			}
			var tile = change.Tile;
			w.Write(tile.Type);
			if (!tile.HasTile) continue;
			w.Write((ushort)tile.Pixels); w.Write((byte)(tile.Shape | (change.CutPixels == 0 ? 0 : ExtraBit))); w.Write(tile.Material);
			w.Write((byte)((byte)tile.Flags | (change.Stains != null ? ExtraBit : 0))); w.Write(tile.Paint); w.Write(tile.FrameX); w.Write(tile.FrameY);
			if (change.CutPixels != 0) w.Write(change.CutPixels);
			if (change.Stains is { } stains) {
				w.Write(stains.Mask);
				for (int i = 0; i < WorldScale.TileArea; i++) if ((stains.Mask & 1 << i) != 0) w.Write(stains.Values[i]);
			}
		}
	}

	public static CastGroundReceipt Read(BinaryReader r, int width, int height, int tileTypes)
	{
		CastEventKey? key = r.ReadBoolean() ? CastEventKey.Read(r) : null;
		int age = key is { IsSettlement: false } ? r.ReadInt32() : -1;
		if (age < -1) throw new InvalidDataException("cast terrain age");
		ushort part = r.ReadUInt16(), parts = r.ReadUInt16(), count = r.ReadUInt16();
		if (parts == 0 || part >= parts || count > PerPage || (key == null && (parts != 1 || count != 1)) ||
			(parts > 1 && count == 0)) throw new InvalidDataException("cast terrain page");
		var changes = new CastGroundChange[count];
		for (int i = 0; i < count; i++) {
			ushort x = r.ReadUInt16(), y = r.ReadUInt16();
			ulong serial = r.ReadUInt64();
			uint capture = r.ReadUInt32();
			PredictedTerrainTile? before = null;
			byte edit = r.ReadByte();
			if (edit is not (0 or 1 or 3)) throw new InvalidDataException("cast ground edit");
			if ((edit & 1) != 0) {
				ushort priorType = r.ReadUInt16();
				if (priorType == ushort.MaxValue) before = PredictedTerrainTile.Empty;
				else {
					ushort mask = r.ReadUInt16(); int shape = r.ReadByte(); ushort material = r.ReadUInt16(); byte flags = r.ReadByte();
					if (priorType >= tileTypes || shape > PixelMasks.Half || flags > LowMask) throw new InvalidDataException("cast terrain before");
					before = new(priorType, mask, shape, material, (PredictedTileFlags)flags, r.ReadByte(), r.ReadInt16(), r.ReadInt16());
				}
			}
			ushort type = r.ReadUInt16();
			if (x >= width || y >= height || serial == 0 || (type != ushort.MaxValue && type >= tileTypes))
				throw new InvalidDataException("cast terrain tile");
			var tile = PredictedTerrainTile.Empty;
			CastGroundStains stains = null;
			ushort cutPixels = 0;
			if (type != ushort.MaxValue) {
				ulong mask = r.ReadUInt16();
				int encodedShape = r.ReadByte(), shape = encodedShape & LowMask;
				ushort material = r.ReadUInt16();
				byte bits = r.ReadByte();
				var flags = (PredictedTileFlags)(bits & LowMask);
				byte paint = r.ReadByte();
				short fx = r.ReadInt16(), fy = r.ReadInt16();
				if (shape > PixelMasks.Half || (mask & ~PixelMasks.Full) != 0)
					throw new InvalidDataException("cast terrain shape");
				tile = new(type, mask, shape, material, flags, paint, fx, fy);
				if ((encodedShape & ExtraBit) != 0) {
					cutPixels = r.ReadUInt16();
					if (cutPixels == 0 || (mask & cutPixels) != 0) throw new InvalidDataException("cast terrain cut pixels");
				}
				if ((bits & ExtraBit) != 0) {
					ushort affected = r.ReadUInt16();
					if (affected == 0) throw new InvalidDataException("cast terrain stain mask");
					var values = new uint[WorldScale.TileArea];
					for (int b = 0; b < values.Length; b++) if ((affected & 1 << b) != 0) values[b] = r.ReadUInt32();
					stains = new(affected, values);
				}
			}
			bool detailedBreak = (edit & 2) != 0;
			if (detailedBreak && (before is not { HasTile: true } || tile.HasTile))
				throw new InvalidDataException("detailed ground break");
			changes[i] = new(x, y, serial, tile, capture, stains, cutPixels, before) { DetailedBreak = detailedBreak };
		}
		Protocol.End(r);
		return new(key, part, parts, changes) { CastAge = age };
	}
}

/// <summary>A watermark is retained for the receive/replay window even when the native tile has caught up.</summary>
public sealed class CastGroundOrder(int capacity)
{
	private readonly Queue<(int X, int Y, ulong Serial)> _order = new();
	private readonly Dictionary<(int, int), ulong> _latest = new();
	public bool Newer(int x, int y, ulong serial) => serial > _latest.GetValueOrDefault((x, y));
	public bool Advance(int x, int y, ulong serial)
	{
		if (serial <= _latest.GetValueOrDefault((x, y))) return false;
		_latest[(x, y)] = serial;
		_order.Enqueue((x, y, serial));
		if (_order.Count > capacity) {
			var old = _order.Dequeue();
			if (_latest.GetValueOrDefault((old.X, old.Y)) == old.Serial) _latest.Remove((old.X, old.Y));
		}
		return true;
	}
	public void Clear() { _order.Clear(); _latest.Clear(); }
}
