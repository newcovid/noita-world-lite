using System.Collections.Generic;
using System.IO;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

public static partial class WorldReplication
{
	private const int CursorsPerPacket = 24;
	private const int CursorCadence = 6;
	private readonly record struct Cursor(uint Basis, long Frame, CellRect Pending);
	private static readonly Dictionary<ChunkKey, Cursor> WorkerCursors = new();

	private static void ClearWorkerCursors() => WorkerCursors.Clear();

	// A dry scan can advance the engine stream without changing a pixel. Keep its
	// exact phase available without waiting for the rotating physical capture.
	private static void RecordDryWorkerPhases(CellWorld world, long frame)
	{
		foreach (var cells in world.Active) {
			if (!cells.PhaseDirty || cells.ProjectionDirty || cells.Population != 0 ||
				cells.HasThawableCarriers || cells.HasHostLiquid()) continue;
			var pending = cells.Pending;
			if (!pending.IsEmpty || pending.WorkerSeed == null) continue;
			var key = new ChunkKey((ushort)cells.CX, (ushort)cells.CY);
			if (NativeDirty.Contains(key) || CaptureRefresh.Contains(key) ||
				!Shared.TryGetValue(key, out var basis) || !basis.Matter.Empty) continue;
			RecordWorkerPhase(key, basis, frame, pending);
		}
	}

	private static void RecordWorkerPhase(ChunkKey key, ChunkProjection basis, long frame, CellRect pending)
	{
		var current = WorkerCursors.TryGetValue(key, out var cursor) && cursor.Basis == basis.Revision
			? cursor.Pending : basis.Pending;
		if (pending != current) WorkerCursors[key] = new(basis.Revision, frame, pending);
	}

	// Keep the previous physical capture group available. A later worker phase can
	// use its bytes once this observer has actually received that group's page.
	internal static void PublishWorkerCursors(NetworkPeer peer)
	{
		if (!peer.Guard.Ready || Main.GameUpdateCount % CursorCadence != (uint)peer.Guard.Sender % CursorCadence) return;
		var interest = Interest(peer);
		foreach (var key in peer.WorkerCursors.Keys)
			if (!interest.Contains(key) || !WorkerCursors.ContainsKey(key)) peer.WorkerCursors.Remove(key);
		if (WorkerCursors.Count == 0 || peer.Projection.AppliedChunks is not { } applied) return;
		List<(ChunkKey Page, Cursor Cursor)> rows = null;
		int start = peer.WorkerCursorOffset % WorkerCursors.Count, index = 0;
		foreach (var (page, cursor) in WorkerCursors) {
			if (index++ < start || !interest.Contains(page) || !applied.TryGetValue(page, out var basis) || basis.Revision != cursor.Basis ||
				peer.WorkerCursors.GetValueOrDefault(page) == cursor.Frame)
				continue;
			(rows ??= new()).Add((page, cursor));
			if (rows.Count == CursorsPerPacket) break;
		}
		peer.WorkerCursorOffset = index % WorkerCursors.Count;
		if (rows == null) return;
		NetworkSession.Send(peer, PacketKind.MatterCursor, w => {
			w.Write((byte)rows.Count);
			foreach (var (page, cursor) in rows) {
				page.Write(w);
				w.Write(cursor.Basis);
				WriteFrame(w, cursor.Frame, cursor.Pending);
			}
		});
		foreach (var (page, cursor) in rows) peer.WorkerCursors[page] = cursor.Frame;
	}

	internal static void ReceiveWorkerCursors(NetworkPeer peer, BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (count is < 1 or > CursorsPerPacket) throw new InvalidDataException("matter cursors");
		var rows = new (ChunkKey Page, Cursor Cursor)[count];
		var distinct = new HashSet<ChunkKey>();
		for (int i = 0; i < count; i++) {
			var page = ChunkKey.Read(reader, Main.maxTilesX, Main.maxTilesY);
			uint basis = reader.ReadUInt32();
			var (frame, pending) = ReadFrame(reader);
			if (basis == 0 || !distinct.Add(page)) throw new InvalidDataException("matter cursor basis");
			rows[i] = (page, new(basis, frame, pending));
		}
		Protocol.End(reader);
		if (peer.Guard.Ready)
			foreach (var (page, cursor) in rows) ClientMatter.WorkerCursor(page, cursor.Basis, cursor.Frame, cursor.Pending);
	}
}
