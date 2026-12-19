using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The point or streak after the native width, alpha and luminous passes are selected.</summary>
public readonly record struct MatterFlightRaster(bool Wide, byte? Alpha, byte Halo)
{
	internal void Write(BinaryWriter writer)
	{
		writer.Write((byte)((Wide ? 1 : 0) | (Alpha.HasValue ? 2 : 0)));
		writer.Write(Alpha.GetValueOrDefault());
		writer.Write(Halo);
	}

	internal static MatterFlightRaster Read(BinaryReader reader)
	{
		byte flags = reader.ReadByte(), alpha = reader.ReadByte(), halo = reader.ReadByte();
		if ((flags & ~3) != 0 || (flags & 2) == 0 && alpha != 0 || flags == 0 && halo == 0)
			throw new InvalidDataException("matter flight raster");
		return new((flags & 1) != 0, (flags & 2) != 0 ? alpha : null, halo);
	}
}

/// <summary>A visual sample of an airborne cell, in Noita pixels. It has no simulation or landing state.</summary>
public readonly record struct MatterFlightPixel(float X, float Y, ushort Material, byte Flags, float DeltaX = 0f, float DeltaY = 0f,
	ushort WeatherTexel = 0, TileFragmentLook Fragment = default, uint BirthColour = 0, MatterFlightRaster Raster = default)
{
	public CastStamp Stamp { get; init; }
	public const byte Long = 1, Grid = 2, MaterialAlpha = 4, WeatherTexture = 8, TileFragment = 16, MaterialBirthColour = 32, Rear = 64, ExtendedRaster = 128;
	public bool DrawRear => (Flags & Rear) != 0;
	public bool DrawLong => (Flags & Long) != 0;
	public bool DrawOnGrid => (Flags & Grid) != 0;
	public bool UseMaterialAlpha => (Flags & MaterialAlpha) != 0;
	public int WireBytes => (DrawLong ? MatterFlightFrame.StreakBytes : MatterFlightFrame.PointBytes) +
		((Flags & WeatherTexture) != 0 ? sizeof(ushort) : 0) + (Fragment.IsPresent ? sizeof(ulong) : 0) +
		((Flags & MaterialBirthColour) != 0 ? sizeof(uint) : 0) + (Raster != default ? 3 : 0);

	public static MatterFlightPixel From(CellParticles.P p)
	{
		float dx = p.DrawLong ? p.X - p.PreviousX : 0f;
		float dy = p.DrawLong ? p.Y - p.PreviousY : 0f;
		// The native pass sets the drawing tail along the actual motion, using the updated speed for its length.
		float stepSquared = dx * dx + dy * dy;
		if (stepSquared > 0f) {
			float scale = MathF.Sqrt((p.VX * p.VX + p.VY * p.VY) / stepSquared);
			dx *= scale;
			dy *= scale;
		}
		bool halfAlpha = p.Wide && !p.DrawLong;
		byte? alpha = p.OverrideAlpha || halfAlpha ? GridParticleGlow.SharpOpacity(halfAlpha ? p.Alpha * .5f : p.Alpha) : null;
		byte halo = GridParticleGlow.HasHalo(p.Appearance) ?
			GridParticleGlow.HaloOpacity(p.Alpha, p.Life, p.Appearance == GridParticleAppearance.Ultrabright, p.DrawLong) : (byte)0;
		var raster = new MatterFlightRaster(p.Wide, alpha, halo);
		return new(p.X, p.Y, p.Material,
			(byte)((p.DrawLong ? Long : 0) | (p.DrawOnGrid ? Grid : 0) | (p.UseMaterialAlpha ? MaterialAlpha : 0) |
				(p.WeatherTexel != 0 ? WeatherTexture : 0) | (p.Fragment.IsPresent ? TileFragment : 0) |
				(p.BirthColour != 0 ? MaterialBirthColour : 0) | (p.Appearance == GridParticleAppearance.Rear ? Rear : 0) |
				(raster != default ? ExtendedRaster : 0)), dx, dy, p.WeatherTexel, p.Fragment, p.BirthColour, raster) { Stamp = p.CastBirth };
	}

	internal bool Valid(int width, int height, int materials) =>
		float.IsFinite(X) && float.IsFinite(Y) && X >= 0f && Y >= 0f && X < width && Y < height &&
		Material > 0 && Material < materials && (Raster != default) == ((Flags & ExtendedRaster) != 0) &&
		Fragment.IsValid && Fragment.IsPresent == ((Flags & TileFragment) != 0) && (WeatherTexel == 0 || !Fragment.IsPresent) &&
		((Flags & WeatherTexture) != 0 ? UseMaterialAlpha && WeatherTexel is > 0 and <= SnowParticle.PaletteSize : WeatherTexel == 0) &&
		((Flags & MaterialBirthColour) != 0 ? UseMaterialAlpha && BirthColour != 0 && WeatherTexel == 0 && !Fragment.IsPresent : BirthColour == 0) &&
		(DrawLong ? float.IsFinite(DeltaX) && float.IsFinite(DeltaY) &&
			Math.Abs(DeltaX) <= MatterFlightFrame.MaxCoordinate && Math.Abs(DeltaY) <= MatterFlightFrame.MaxCoordinate :
			DeltaX == 0f && DeltaY == 0f);
}

/// <summary>The stock attached eye's authoritative draw pose, in Noita pixels.</summary>
public readonly record struct FungalEyePose(float X, float Y, float Rotation, byte AtlasFrame, byte Revision, bool FlipX = false,
	float Depth = 1, int SortKey = 0)
{
	internal const int WireBytes = 4 * sizeof(float) + sizeof(int) + 2;
	internal const int AtlasFrames = 19;

	internal bool Valid(int width, int height, int announcedRevision) =>
		float.IsFinite(X) && float.IsFinite(Y) && X >= 0 && Y >= 0 && X < width && Y < height &&
		float.IsFinite(Rotation) && MathF.Abs(Rotation) <= MatterFlightFrame.MaxCoordinate &&
		float.IsFinite(Depth) && MathF.Abs(Depth) <= DrawPart.MaxDepth &&
		AtlasFrame < AtlasFrames && Revision > 0 && Revision <= announcedRevision;
}

/// <summary>The visible airborne cells and optional attached eye after one authoritative matter frame.</summary>
public readonly record struct MatterFlightFrame(long Frame, MatterFlightPixel[] Pixels, FungalEyePose? Eye = null)
{
	public const int MaxPixels = 64, HeaderBytes = 9, PointBytes = 11, StreakBytes = 19;
	internal const int MaxCoordinate = Protocol.MaxWorldSide * WorldScale.NoitaPixelsPerTile;
	private const byte EyePresent = 0x80, EyeFlipX = 0x80;

	public static void Write(BinaryWriter w, long frame, IReadOnlyList<MatterFlightPixel> pixels, FungalEyePose? eye = null, uint viewer = 0)
	{
		if (frame < 0 || pixels.Count > MaxPixels) throw new InvalidDataException("matter flight frame");
		w.Write(frame);
		w.Write((byte)(pixels.Count | (eye.HasValue ? EyePresent : 0)));
		if (eye is { } pose) {
			if (!pose.Valid(MaxCoordinate, MaxCoordinate, FungalProfileJournal.MaxPairs)) throw new InvalidDataException("fungal eye pose");
			w.Write(pose.X); w.Write(pose.Y); w.Write(pose.Rotation);
			w.Write((byte)(pose.AtlasFrame | (pose.FlipX ? EyeFlipX : 0)));
			w.Write(pose.Revision);
			w.Write(pose.Depth); w.Write(pose.SortKey);
		}
		foreach (var p in pixels) {
			if (!p.Valid(MaxCoordinate, MaxCoordinate, ushort.MaxValue + 1)) throw new InvalidDataException("matter flight pixel");
			w.Write(p.X); w.Write(p.Y); w.Write(p.Material); w.Write(p.Flags);
			if (p.DrawLong) { w.Write(p.DeltaX); w.Write(p.DeltaY); }
			if ((p.Flags & MatterFlightPixel.WeatherTexture) != 0) w.Write(p.WeatherTexel);
			if (p.Fragment.IsPresent) w.Write(p.Fragment.Packed);
			if ((p.Flags & MatterFlightPixel.MaterialBirthColour) != 0) w.Write(p.BirthColour);
			if (p.Raster != default) p.Raster.Write(w);
		}
		var tags = new CastMemberWriter(w,viewer);
		for (int i = 0; i < pixels.Count; i++) tags.Add(i, pixels[i].Stamp);
	}

	public static MatterFlightFrame Read(BinaryReader r, int width, int height, int materials, int announcedRevision = 0)
	{
		long frame = r.ReadInt64();
		byte header = r.ReadByte();
		int count = header & ~EyePresent;
		if (frame < 0 || count > MaxPixels) throw new InvalidDataException("matter flight frame");
		FungalEyePose? eye = null;
		if ((header & EyePresent) != 0) {
			float x = r.ReadSingle(), y = r.ReadSingle(), rotation = r.ReadSingle();
			byte atlas = r.ReadByte(), revision = r.ReadByte();
			float depth = Protocol.Finite(r, DrawPart.MaxDepth);
			int sortKey = r.ReadInt32();
			var pose = new FungalEyePose(x, y, rotation, (byte)(atlas & ~EyeFlipX), revision, (atlas & EyeFlipX) != 0, depth, sortKey);
			if (!pose.Valid(width, height, announcedRevision)) throw new InvalidDataException("fungal eye pose");
			eye = pose;
		}
		var pixels = count == 0 ? Array.Empty<MatterFlightPixel>() : new MatterFlightPixel[count];
		for (int i = 0; i < count; i++) {
			float x = Protocol.Finite(r, MaxCoordinate), y = Protocol.Finite(r, MaxCoordinate);
			ushort material = r.ReadUInt16();
			byte flags = r.ReadByte();
			bool streak = (flags & MatterFlightPixel.Long) != 0;
			var p = new MatterFlightPixel(x, y, material, flags,
				streak ? Protocol.Finite(r, MaxCoordinate) : 0f, streak ? Protocol.Finite(r, MaxCoordinate) : 0f,
				(flags & MatterFlightPixel.WeatherTexture) != 0 ? r.ReadUInt16() : (ushort)0,
				(flags & MatterFlightPixel.TileFragment) != 0 ? new TileFragmentLook(r.ReadUInt64()) : default,
				(flags & MatterFlightPixel.MaterialBirthColour) != 0 ? r.ReadUInt32() : 0,
				(flags & MatterFlightPixel.ExtendedRaster) != 0 ? MatterFlightRaster.Read(r) : default);
			if (!p.Valid(width, height, materials)) throw new InvalidDataException("matter flight pixel");
			pixels[i] = p;
		}
		CastMemberWriter.Read(r, (i, stamp) => {
			if (i >= pixels.Length) throw new InvalidDataException("cast flight member");
			pixels[i] = pixels[i] with { Stamp = stamp };
		});
		return new(frame, pixels, eye);
	}
}

/// <summary>Draw only the matching matter frame. A missing frame can never keep a landed particle on screen.</summary>
public sealed class MatterFlightPlayback
{
	public const int Capacity = MatterTimeline.Window, ExpireMs = 1500;
	private readonly MatterFlightFrame[] _frames = new MatterFlightFrame[Capacity];
	private long _newest = -1, _presentedThrough = -1, _receivedAt;

	public bool Receive(MatterFlightFrame frame, long now)
	{
		lock (_frames) {
			if (frame.Frame <= _newest) return false;
			bool first = _newest < 0;
			_newest = frame.Frame;
			_receivedAt = first ? now : Math.Max(_receivedAt, now);
			_frames[frame.Frame % Capacity] = frame;
			return true;
		}
	}

	public IReadOnlyList<MatterFlightPixel> At(long matterFrame, long now) =>
		FrameAt(matterFrame, now)?.Pixels ?? Array.Empty<MatterFlightPixel>();

	internal MatterFlightFrame? FrameAt(long matterFrame, long now)
	{
		if (matterFrame < 0) return null;
		lock (_frames) {
			if (matterFrame < _presentedThrough) return null;
			_presentedThrough = matterFrame;
			var frame = _frames[matterFrame % Capacity];
			// A loaded client can take real seconds to reach this exact material frame while
			// newer snapshots are still arriving. Expire a silent stream, not its queued frames.
			// Receive runs on the network thread and can advance _receivedAt after now was sampled.
			return frame.Frame == matterFrame && frame.Pixels != null && _newest >= 0 &&
				(now <= _receivedAt || (ulong)(now - _receivedAt) <= ExpireMs) ?
				frame : null;
		}
	}
}

/// <summary>Fair per-chunk flight sampling, boundary-halo spillover, exact cast-tag budgeting, and cast-root grouping.</summary>
internal static class MatterFlightSelection
{
	internal const int CastTagHeaderBytes = 1;
	internal const int CastTagTailBytes = sizeof(ushort) + 2 * sizeof(ulong);

	internal static bool TryBoundaryHalo(ChunkRect visible, ChunkRect interest, out ChunkRect halo)
	{
		int x0 = Math.Max(interest.X0, visible.X0 - 1);
		int y0 = Math.Max(interest.Y0, visible.Y0 - 1);
		int x1 = Math.Min(interest.X1, visible.X1 + 1);
		int y1 = Math.Min(interest.Y1, visible.Y1 + 1);
		if (x0 <= x1 && y0 <= y1) {
			halo = new((ushort)x0, (ushort)y0, (ushort)x1, (ushort)y1);
			return true;
		}
		halo = default;
		return false;
	}

	internal static int AddCost(MatterFlightPixel pixel, uint actor, bool hasTags, HashSet<CastInputKey> roots, out CastInputKey? visibleRoot)
	{
		int cost = pixel.WireBytes;
		if (pixel.Stamp is { } stamp && CastMemberWriter.VisibleTo(stamp.Key, actor)) {
			visibleRoot = stamp.Key.Cast;
			if (!hasTags) cost += CastTagHeaderBytes;
			cost += roots.Contains(visibleRoot.Value) ? CastTagTailBytes : CastMemberWriter.MaxEntryBytes;
		}
		else visibleRoot = null;
		return cost;
	}

	internal static bool TryAdd(MatterFlightPixel pixel, uint actor, long room, ref int bytes, ref bool hasTags,
		HashSet<CastInputKey> roots, List<MatterFlightPixel> output)
	{
		int cost = AddCost(pixel, actor, hasTags, roots, out var visibleRoot);
		if (bytes + cost > room) return false;
		bytes += cost;
		if (visibleRoot is { } root) {
			hasTags = true;
			roots.Add(root);
		}
		output.Add(pixel);
		return true;
	}

	internal static void SelectTier(
		IReadOnlyList<(MatterFlightPixel Pixel, int Next)> captured,
		List<int> primaryHeads,
		List<int> deferredHeads,
		uint actor,
		long room,
		ref int bytes,
		ref bool hasTags,
		HashSet<CastInputKey> roots,
		List<MatterFlightPixel> output,
		Func<CastInputKey, bool> isDelegated = null)
	{
		if (isDelegated == null) {
			Drain(captured, primaryHeads, actor, room, ref bytes, ref hasTags, roots, output, null, false);
			return;
		}
		Drain(captured, primaryHeads, actor, room, ref bytes, ref hasTags, roots, output, isDelegated, false);
		if (output.Count < MatterFlightFrame.MaxPixels && room - bytes >= MatterFlightFrame.PointBytes)
			Drain(captured, deferredHeads, actor, room, ref bytes, ref hasTags, roots, output, isDelegated, true);
	}

	private static void Drain(
		IReadOnlyList<(MatterFlightPixel Pixel, int Next)> captured,
		List<int> heads,
		uint actor,
		long room,
		ref int bytes,
		ref bool hasTags,
		HashSet<CastInputKey> roots,
		List<MatterFlightPixel> output,
		Func<CastInputKey, bool> isDelegated,
		bool takeDeferred)
	{
		bool more = true, addedAny = true;
		while (more && addedAny && output.Count < MatterFlightFrame.MaxPixels) {
			more = false;
			addedAny = false;
			for (int i = 0; i < heads.Count && output.Count < MatterFlightFrame.MaxPixels; i++) {
				int index = heads[i];
				if (isDelegated != null) {
					while (index >= 0 && IsLocallyPredicted(captured[index].Pixel, actor, isDelegated) != takeDeferred)
						index = captured[index].Next;
					heads[i] = index;
				}
				if (index < 0) continue;
				var (pixel, next) = captured[index];
				if (!TryAdd(pixel, actor, room, ref bytes, ref hasTags, roots, output)) {
					if (room - bytes < MatterFlightFrame.PointBytes) {
						more = false;
						addedAny = false;
						break;
					}
					more = true;
					continue;
				}
				addedAny = true;
				heads[i] = next;
				more |= next >= 0;
			}
		}
	}

	private static bool IsLocallyPredicted(MatterFlightPixel pixel, uint actor, Func<CastInputKey, bool> isDelegated) =>
		pixel.Stamp is { } stamp && stamp.Key.Cast.ActorSession == actor && isDelegated(stamp.Key.Cast);

	/// <summary>Stably groups pixels sharing a visible CastInputKey so CastMemberWriter writes each 40-byte root once.</summary>
	internal static void GroupByVisibleCast(List<MatterFlightPixel> pixels, uint actor, List<MatterFlightPixel> scratch)
	{
		int count = pixels.Count;
		if (count <= 2 || count > 64) return;
		scratch.Clear();
		ulong emitted = 0;
		for (int i = 0; i < count; i++) {
			if (pixels[i].Stamp is not { } stamp || !CastMemberWriter.VisibleTo(stamp.Key, actor)) {
				scratch.Add(pixels[i]);
				emitted |= 1UL << i;
			}
		}
		if (scratch.Count == count) return;
		for (int i = 0; i < count; i++) {
			if ((emitted & (1UL << i)) != 0) continue;
			var root = pixels[i].Stamp.Key.Cast;
			for (int j = i; j < count; j++) {
				if ((emitted & (1UL << j)) != 0) continue;
				if (pixels[j].Stamp.Key.Cast != root) continue;
				scratch.Add(pixels[j]);
				emitted |= 1UL << j;
			}
		}
		pixels.Clear();
		pixels.AddRange(scratch);
	}
}

/// <summary>Per-frame grouped flight-end queue with cast-root sorting and exact CastMemberWriter byte pacing.</summary>
internal sealed class CastFlightEndQueue
{
	public const int MaxPerPacket = 256;

	private sealed class FrameBatch(long frame)
	{
		public readonly long Frame = frame;
		public readonly List<CastStamp> Stamps = new();
		public int Offset;
		public bool Sorted;
	}

	private readonly Queue<FrameBatch> _frames = new();
	private FrameBatch _tail;

	public bool Empty => _frames.Count == 0;

	public void Enqueue(long frame, CastStamp birth)
	{
		if (birth == null) return;
		if (_tail == null || _tail.Frame != frame || _tail.Sorted) {
			_tail = new(frame);
			_frames.Enqueue(_tail);
		}
		_tail.Stamps.Add(birth);
	}

	public bool TryTakePacket(int maxBodyBytes, out long frame, List<CastStamp> output, out int bodyBytes)
	{
		frame = -1;
		bodyBytes = 0;
		output.Clear();
		while (_frames.TryPeek(out var head)) {
			if (head.Offset >= head.Stamps.Count) {
				_frames.Dequeue();
				if (ReferenceEquals(_tail, head)) _tail = null;
				continue;
			}
			if (!head.Sorted) {
				if (head.Stamps.Count > 2) head.Stamps.Sort(CompareStamp);
				head.Sorted = true;
			}
			int used = sizeof(long) + MatterFlightSelection.CastTagHeaderBytes;
			CastInputKey previous = default;
			int count = 0;
			int limit = Math.Min(MaxPerPacket, head.Stamps.Count - head.Offset);
			while (count < limit) {
				var root = head.Stamps[head.Offset + count].Key.Cast;
				int cost = count == 0 || root != previous ? CastMemberWriter.MaxEntryBytes : MatterFlightSelection.CastTagTailBytes;
				if (used + cost > maxBodyBytes) break;
				used += cost;
				previous = root;
				count++;
			}
			if (count == 0) return false;
			frame = head.Frame;
			bodyBytes = used;
			for (int i = 0; i < count; i++) output.Add(head.Stamps[head.Offset + i]);
			head.Offset += count;
			if (head.Offset >= head.Stamps.Count) {
				_frames.Dequeue();
				if (ReferenceEquals(_tail, head)) _tail = null;
			}
			return true;
		}
		return false;
	}

	private static int CompareStamp(CastStamp a, CastStamp b)
	{
		var ka = a.Key;
		var kb = b.Key;
		int cmp = ka.Cast.ActorSession.CompareTo(kb.Cast.ActorSession);
		if (cmp != 0) return cmp;
		cmp = ka.Cast.Input.CompareTo(kb.Cast.Input);
		if (cmp != 0) return cmp;
		cmp = ka.Cast.Wand.CompareTo(kb.Cast.Wand);
		if (cmp != 0) return cmp;
		cmp = ka.Cast.WorldSession.CompareTo(kb.Cast.WorldSession);
		if (cmp != 0) return cmp;
		cmp = ka.PathHigh.CompareTo(kb.PathHigh);
		return cmp != 0 ? cmp : ka.PathLow.CompareTo(kb.PathLow);
	}
}
