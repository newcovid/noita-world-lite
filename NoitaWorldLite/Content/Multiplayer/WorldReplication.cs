using NoitaWorld.Content.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Shared sealed projections of whole matter chunks and their host tiles, in bounded batches. ACKs release the preceding baseline.</summary>
public static partial class WorldReplication
{
	private static readonly Dictionary<ChunkKey, ChunkProjection> Shared = new();
	private static readonly Dictionary<(ChunkProjection, ChunkProjection), (EncodedProjection Matter, EncodedProjection Terrain)> Encoded = new();
	private static readonly Queue<((ChunkProjection, ChunkProjection) Key, int Bytes)> EncodingOrder = new();
	private static readonly Dictionary<ChunkKey, long> Captured = new();
	private static readonly HashSet<ChunkKey> NativeDirty = new();
	private static readonly HashSet<ChunkKey> ForegroundRefresh = new();
	private static readonly HashSet<ChunkKey> LiveTileSquares = new();
	private static bool _readingBatch;
	private static uint _version;
	private static uint _captureSequence;
	private static readonly HashSet<ChunkKey> CaptureRefresh = new();
	private static readonly HashSet<ChunkKey> GroundCaptureRefresh = new();
	private static uint _biomeVersion;
	/// <summary>The scene backgrounds' version sent to peers, and the list version it was taken at.</summary>
	private static uint _backdropVersion;
	private static int _backdropsSeen = -1;
	/// <summary>A client's scene backgrounds while they arrive.</summary>
	private static readonly List<SceneBackdrop> IncomingBackdrops = new();
	private static string[] _biomes = Array.Empty<string>();
	private static int _cursor;
	private static long _encodedBytes;
	private static double _clockOffset;
	private static long _bestRtt = long.MaxValue;
	private static readonly List<(ChunkKey Key, long At)> ReceiveAges = new();
	private static readonly Dictionary<int, uint[]> EmptyVisual = new();
	private static readonly PreparedProjections Prepared = new();
	private static readonly HashSet<ChunkKey> UpdateWanted = new();
	private static readonly List<ChunkKey> ScratchChunkKeys = new();
	private static readonly List<(float Dist, int Order, ChunkKey Key)> SortedChunkKeys = new();
	private static readonly List<(uint GroundRev, float Dist, int Order, ChunkKey Key)> SortedGroundKeys = new();
	private static readonly List<ChunkKey> PublishSelection = new();
	private static readonly HashSet<ChunkKey> PublishReserved = new();
	private static readonly HashSet<ProjectionKey> PublishWantedPreparations = new();
	private static readonly List<(ChunkKey Key, ChunkProjection Chunk, uint Base, long Since, EncodedProjection Matter, EncodedProjection Terrain, bool Tiles)> PublishChanged = new();
	private readonly record struct PendingCandidate(byte Tier0, byte Tier1, byte Tier2, long Tier3, float Dist, int Order, ChunkKey Key, ChunkProjection Value);
	private static readonly List<PendingCandidate> PublishCandidates = new();
	private static readonly Comparison<(float Dist, int Order, ChunkKey Key)> ChunkDistAscOrder = static (a, b) =>
	{
		int cmp = a.Dist.CompareTo(b.Dist);
		return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
	};
	private static readonly Comparison<(float Dist, int Order, ChunkKey Key)> ChunkDistDescOrder = static (a, b) =>
	{
		int cmp = b.Dist.CompareTo(a.Dist);
		return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
	};
	private static readonly Comparison<(uint GroundRev, float Dist, int Order, ChunkKey Key)> GroundKeyOrder = static (a, b) =>
	{
		int cmp = a.GroundRev.CompareTo(b.GroundRev);
		if (cmp != 0) return cmp;
		cmp = a.Dist.CompareTo(b.Dist);
		return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
	};
	private static readonly Comparison<PendingCandidate> PendingCandidateOrder = static (a, b) =>
	{
		int cmp = a.Tier0.CompareTo(b.Tier0);
		if (cmp != 0) return cmp;
		cmp = a.Tier1.CompareTo(b.Tier1);
		if (cmp != 0) return cmp;
		cmp = a.Tier2.CompareTo(b.Tier2);
		if (cmp != 0) return cmp;
		cmp = a.Tier3.CompareTo(b.Tier3);
		if (cmp != 0) return cmp;
		cmp = a.Dist.CompareTo(b.Dist);
		return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
	};
	public static long PreparationPagesReceived, PreparationsReceived;
	public static int PreparedProjectionBytes => Prepared.Bytes;
	private static long _sharedBytes;
	/// <summary>Frames of facts a commit carries at most (two seconds); older ones the copy steps by its own estimate.</summary>
	public const int MaxFacts = 120;
	private static readonly (long Frame, MatterTimeline.FrameFacts Facts)[] Facts = new (long, MatterTimeline.FrameFacts)[MaxFacts];
	public static long CacheBytes {
		get {
			var counted = new HashSet<ChunkProjection>(Shared.Values);
			long bytes = _sharedBytes + _encodedBytes;
			foreach (var peer in NetworkSession.Peers.Values)
				foreach (var capture in peer.Captures.Retained)
					if (counted.Add(capture)) bytes += capture.ByteSize;
			return bytes;
		}
	}

	/// <summary>
	/// Server, after each matter step: what the step went by that clients' display copies cannot see for themselves (the
	/// players' cameras as the server has them and the chunk forced at random), sent with each commit for the frames since
	/// the last.
	/// </summary>
	public static void RecordFacts(long frame, (int X, int Y) pick, IReadOnlyList<(int X, int Y)> cameras, uint factoryAtStep,
		IReadOnlyList<CellWorld.WorkerSeedAssignment> newWorkers, uint? freshPlacementRandom)
	{
		var cams = new (int X, int Y)[Math.Min(cameras.Count, byte.MaxValue - 1)];
		for (int i = 0; i < cams.Length; i++)
			cams[i] = cameras[i];
		Facts[frame % MaxFacts] = (frame, new(pick.X, pick.Y, cams, factoryAtStep, newWorkers.ToArray(), freshPlacementRandom));
		if (MatterSystem.World is { } cells && cells.Frame == frame) RecordDryWorkerPhases(cells, frame);
	}

	private static void WriteFacts(BinaryWriter w, NetworkPeer peer, long last)
	{
		long first = Math.Max(peer.Projection.FactsThrough + 1, last - MaxFacts + 1);
		if (first > last) {
			w.Write(first); w.Write((byte)0);
			return;
		}
		ChunkRect relevant = Interest(peer);
		Span<ushort> workerCounts = stackalloc ushort[MaxFacts];
		// The delayed display needs the most recent complete frames when the commit cannot fit its full backlog.
		int limit = Protocol.MaxPacket - (int)w.BaseStream.Position - sizeof(long) - sizeof(byte);
		int n = 0;
		for (long f = last; f >= first; f--) {
			var (frame, facts) = Facts[f % MaxFacts];
			int workers = 0, size = 1;
			if (frame == f && facts.Cameras != null) {
				foreach (var (x, y, _) in facts.WorkerStarts)
					if (relevant.Contains(new((ushort)x, (ushort)y))) workers++;
				size += 11 + (facts.FreshPlacementRandom.HasValue ? sizeof(uint) : 0) +
					(facts.Cameras.Length + workers) * 8;
			}
			if (size > limit) break;
			limit -= size;
			workerCounts[n++] = checked((ushort)workers);
		}
		first = last - n + 1;
		w.Write(first); w.Write((byte)n);
		for (long f = first; f <= last; f++) {
			var (frame, facts) = Facts[f % MaxFacts];
			// a frame not recorded (the matter did not step): the copy steps it by its own estimate
			if (frame != f || facts.Cameras == null) { w.Write(byte.MaxValue); continue; }
			w.Write((byte)facts.Cameras.Length);
			w.Write((ushort)(facts.PickX < 0 ? ushort.MaxValue : facts.PickX)); w.Write((ushort)(facts.PickY < 0 ? ushort.MaxValue : facts.PickY));
			w.Write(facts.FactoryRandom.GetValueOrDefault());
			w.Write(facts.FreshPlacementRandom.HasValue);
			if (facts.FreshPlacementRandom is uint placementSeed)
				w.Write(placementSeed);
			foreach (var (x, y) in facts.Cameras) { w.Write(x); w.Write(y); }
			ushort workers = workerCounts[(int)(last - f)];
			w.Write(workers);
			if (workers == 0) continue;
			foreach (var (x, y, seed) in facts.WorkerStarts) {
				var key = new ChunkKey((ushort)x, (ushort)y);
				if (!relevant.Contains(key)) continue;
				key.Write(w);
				w.Write(seed);
			}
		}
	}

	private static void ReadFacts(BinaryReader r)
	{
		long first = r.ReadInt64(); int n = r.ReadByte();
		if (first < 0 || n > MaxFacts) throw new InvalidDataException("matter facts");
		for (int i = 0; i < n; i++) {
			int count = r.ReadByte();
			if (count == byte.MaxValue) continue;
			if (count > Main.maxPlayers) throw new InvalidDataException("matter facts");
			int px = r.ReadUInt16(), py = r.ReadUInt16();
			uint factoryAtStep = r.ReadUInt32();
			uint? freshPlacementRandom = r.ReadBoolean() ? r.ReadUInt32() : null;
			var cams = new (int X, int Y)[count];
			for (int k = 0; k < count; k++) cams[k] = (r.ReadInt32(), r.ReadInt32());
			int workerCount = r.ReadUInt16();
			if (workerCount > (r.BaseStream.Length - r.BaseStream.Position) / 8)
				throw new InvalidDataException("matter worker facts");
			var workers = workerCount == 0 ? Array.Empty<CellWorld.WorkerSeedAssignment>() : new CellWorld.WorkerSeedAssignment[workerCount];
			for (int k = 0; k < workers.Length; k++) {
				ChunkKey key = ChunkKey.Read(r, Main.maxTilesX, Main.maxTilesY);
				workers[k] = new(key.X, key.Y, r.ReadUInt32());
			}
			ClientMatter.Facts(first + i, new(px == ushort.MaxValue ? -1 : px, py == ushort.MaxValue ? -1 : py,
				cams, factoryAtStep, workers, freshPlacementRandom));
		}
	}
	internal static long TileReceipts { get; private set; }
	public static void Clear()
	{
		Shared.Clear(); Encoded.Clear(); Captured.Clear(); _version = 0; _cursor = 0; _sharedBytes = 0;
		CastMatterDelivery.Clear();
		CaptureRefresh.Clear(); GroundCaptureRefresh.Clear(); ClearWorkerCursors(); _captureSequence = 0;
		_encodedBytes = 0; EncodingOrder.Clear(); ReceiveAges.Clear();
		NativeDirty.Clear(); ForegroundRefresh.Clear(); LiveTileSquares.Clear(); _readingBatch = false; GroundClears.Clear();
		TileReceipts = 0;
		Prepared.Clear();
		_clockOffset = 0; _bestRtt = long.MaxValue;
		_biomeVersion = 0; _biomes = Array.Empty<string>(); Array.Clear(Facts);
		_backdropVersion = 0; _backdropsSeen = -1; IncomingBackdrops.Clear();
		UpdateWanted.Clear(); ScratchChunkKeys.Clear(); SortedChunkKeys.Clear(); SortedGroundKeys.Clear();
		PublishSelection.Clear(); PublishReserved.Clear(); PublishWantedPreparations.Clear(); PublishChanged.Clear(); PublishCandidates.Clear();
	}
	internal static uint ReserveCaptureRevision() => _version = Protocol.Next(_version);

	internal static void RefreshForeground(ChunkKey key)
	{
		ForegroundRefresh.Add(key);
		NativeDirty.Add(key);
	}

	public static ChunkRect Visible(NetworkPeer peer) => Region(peer, false);
	public static ChunkRect Interest(NetworkPeer peer) => IncludeMatterHalo(peer, NormalInterest(peer));
	private static ChunkRect NormalInterest(NetworkPeer peer)
	{
		// Keep captures through small camera and velocity changes. Material expansion has
		// its own lifetime and cannot make the ordinary viewport permanently larger.
		if (peer.NativeInterest is { } previous && previous.Covers(Visible(peer)) && previous.Covers(Region(peer, true, minimum: true)))
			return previous;
		return Region(peer, true);
	}
	public static bool InteractionReady(NetworkPeer peer)
	{
		var applied = peer.Projection.AppliedChunks;
		return peer.Guard.Ready && NetworkFungalProfiles.ServerReady(peer) && applied != null && Visible(peer).AllIn(applied);
	}
	// A new camera view can need pages while this player already belongs to the live world.
	// The server casts against its own geometry; missing client pages are handled where prediction reads them.
	internal static bool CastReady(NetworkPeer peer) => peer.Projection.InitialReady && NetworkFungalProfiles.ServerReady(peer);

	private static ChunkRect Region(NetworkPeer peer, bool prefetch, bool minimum = false)
	{
		Player p = Main.player[peer.Guard.Sender];
		return TerrainView.Region((int)(p.Center.X / 16), (int)(p.Center.Y / 16), peer.ViewWidth, peer.ViewHeight,
			p.velocity.X, p.velocity.Y, Main.maxTilesX, Main.maxTilesY, prefetch, minimum, Main.buffScanAreaWidth, Main.buffScanAreaHeight);
	}

	public static ChunkProjection Capture(ChunkKey key) => Capture(key, null);
	internal static ChunkProjection Capture(ChunkKey key, ChunkProjection old)
	{
		bool measure = RuntimeTestHooks.Multiplayer;
		long started = measure ? Stopwatch.GetTimestamp() : 0;
		var c = MatterSystem.World?.GetChunk(key.X, key.Y);
		var matter = c is { Population: > 0 } ? old != null && !c.ProjectionDirty && !old.Matter.AgingFire ? old.Matter : MatterProjection.Of(c, MatterSystem.Rules.Table) : MatterProjection.Air;
		if (old != null && !ReferenceEquals(matter, old.Matter) && matter.SameCells(old.Matter)) matter = old.Matter;
		long terrainStarted = measure ? Stopwatch.GetTimestamp() : 0;
		if (measure) ReplicationTraffic.MatterCaptureWork += Stopwatch.GetElapsedTime(started, terrainStarted).TotalMilliseconds;
		// Most captures retain their terrain. Keep its temporary tiles off the managed heap;
		// TerrainProjection copies the span only when this frame actually changed the terrain.
		Span<TileProjection> tiles = stackalloc TileProjection[CellChunk.TileCount];
		Dictionary<int, uint[]> visual = null;
		Dictionary<int, TileFragmentLook[]> fragments = null;
		bool terrainSame = old != null && !ForegroundRefresh.Contains(key);
		bool interactive = old == null || !ReferenceEquals(matter, old.Matter);
		bool groundChanged = old == null;
		// A 16-tile projection lies inside one aligned 64-tile metadata chunk.
		var metadata = NoitaTileData.GetChunk(key.X * CellChunk.TilesPerSide >> NoitaTileData.Bits,
			key.Y * CellChunk.TilesPerSide >> NoitaTileData.Bits);
		for (int n = 0; n < CellChunk.TileCount; n++) {
			int x = key.X * CellChunk.TilesPerSide + (n & CellChunk.TileSideMask), y = key.Y * CellChunk.TilesPerSide + (n >> CellChunk.TileSideBits);
			if (x >= Main.maxTilesX || y >= Main.maxTilesY) { tiles[n] = new(0, WorldScale.FullTileMask, 0, false, 0, ushort.MaxValue, 0, 0, 0, 0, 0, 0); continue; }
			int index = (y & NoitaTileData.ChunkMask) << NoitaTileData.Bits | (x & NoitaTileData.ChunkMask);
			tiles[n] = TileNow(x, y, metadata, index);
			// stains go to clients in the tile's colours; a stain alone is no change to play against
			var rgba = NoitaTileData.ShownAt(metadata, index);
			var source = NoitaTileData.ShownFragmentsAt(metadata, index);
			if (rgba != null) (visual ??= new())[n] = rgba;
			if (source != null) (fragments ??= new())[n] = source;
			if (old != null) {
				bool sameVisual = !(terrainSame || !interactive) || old.Terrain.Visual(n).SequenceEqual(rgba) && old.Terrain.Fragments(n).SequenceEqual(source);
				var prior = old.Terrain[n];
				bool sameTile = (terrainSame || !groundChanged) && tiles[n] == prior;
				if (terrainSame) terrainSame = sameTile && sameVisual;
				if (!groundChanged && !sameTile) groundChanged = !tiles[n].SameGround(prior);
				if (!interactive) interactive = groundChanged || !sameVisual && metadata?.Stain?.ContainsKey(index) != true;
			}
		}
		// With no worker, describe the phase one allocated here would start with; zero is a valid live phase.
		CellRect pending = c?.Pending ?? (CellRect.None with { Count = CellChunk.StartPhase(key.X, key.Y) });
		if (measure) {
			ReplicationTraffic.TerrainCaptureWork += Stopwatch.GetElapsedTime(terrainStarted).TotalMilliseconds;
			ReplicationTraffic.TerrainCaptures++;
		}
		if (terrainSame && ReferenceEquals(matter, old.Matter) && pending == old.Pending) return old;
		uint revision = _version = Protocol.Next(_version);
		return new(matter, terrainSame ? old.Terrain : new(tiles, visual ?? EmptyVisual, fragments), revision, Environment.TickCount64,
			interactive ? revision : old.InteractiveRevision, MatterSystem.World?.Frame ?? 0, pending, groundChanged ? revision : old.GroundRevision);
	}
	/// <summary>Tile (x, y) as a capture now takes it.</summary>
	internal static TileProjection TileNow(int x, int y) => TileNow(x, y,
		NoitaTileData.GetChunk(x >> NoitaTileData.Bits, y >> NoitaTileData.Bits),
		(y & NoitaTileData.ChunkMask) << NoitaTileData.Bits | (x & NoitaTileData.ChunkMask));
	private static TileProjection TileNow(int x, int y, NoitaTileData.Chunk metadata, int index)
	{
		Tile t = Main.tile[x, y];
		var state = t.Get<TileWallWireStateData>();
		var coating = t.Get<TileWallBrightnessInvisibilityData>();
		var liquid = t.Get<LiquidData>();
		ushort tile = state.HasTile ? t.TileType : ushort.MaxValue;
		bool bitten = GroundBites.TryGetBite(x, y, out ulong bite);
		ushort material = metadata?.Mat[index] ?? 0;
		ulong pixels = material == 0 ? WorldScale.FullTileMask :
			t.HasTile && !NoitaTileKinds.IsNoitaTile(tile) ? GroundBites.MaskOf(x, y, t) : metadata.Px[index];
		ulong native = Native(state, coating, tile);
		if (!bitten && NativeTerrainMasks.HasBankFrame(x, y, t))
			native |= TileProjection.NativeWaterBankFrame | (ushort)t.TileFrameX | (ulong)(ushort)t.TileFrameY << 16 |
				(ulong)t.TileFrameNumber << TileProjection.NativeWaterFrameVariationShift;
		return new(material, pixels, metadata?.Biome[index] ?? 0, bitten, bitten ? bite : 0,
			tile, t.WallType, (byte)(state.IsHalfBlock ? 5 : (int)state.Slope), liquid.Amount, (byte)liquid.LiquidType, state.TileColor, state.WallColor,
			native | (bitten ? 0 : NativeTerrainMasks.Open(x, y, t)) << TileProjection.NativeWaterApertureShift);
	}
	internal static void ApplyTerrainTile(Tile tile, TileProjection value, bool foreground)
	{
		ulong native = value.Native;
		if (foreground) {
			tile.HasTile = value.Tile != ushort.MaxValue;
			if (tile.HasTile) tile.TileType = value.Tile;
			tile.IsHalfBlock = value.Shape == 5; tile.Slope = (SlopeType)(value.Shape < 5 ? value.Shape : 0);
			tile.TileColor = value.TilePaint;
			if (tile.HasTile && Main.tileFrameImportant[tile.TileType]) { tile.TileFrameX = (short)native; tile.TileFrameY = (short)(native >> 16); }
			tile.HasActuator = (native & 1UL << 36) != 0; tile.IsActuated = (native & 1UL << 37) != 0;
			tile.IsTileFullbright = (native & 1UL << 38) != 0; tile.IsTileInvisible = (native & 1UL << 40) != 0;
		}
		tile.WallType = value.Wall; tile.WallColor = value.WallPaint;
		tile.LiquidAmount = value.Liquid; tile.LiquidType = value.LiquidKind;
		tile.RedWire = (native & 1UL << 32) != 0; tile.GreenWire = (native & 1UL << 33) != 0;
		tile.BlueWire = (native & 1UL << 34) != 0; tile.YellowWire = (native & 1UL << 35) != 0;
		tile.IsWallFullbright = (native & 1UL << 39) != 0; tile.IsWallInvisible = (native & 1UL << 41) != 0;
	}

	internal static ulong WaterAperture(int x, int y, Tile tile) =>
		TryWaterBankTile(x, y, tile, out var projection) ? projection.NativeWaterAperture : 0UL;

	internal static bool TryWaterBankTile(int x, int y, Tile tile, out TileProjection projected)
	{
		projected = default;
		if (NetworkSession.Replica is not { } replica) return false;
		var key = new ChunkKey((ushort)(x >> CellChunk.TileSideBits), (ushort)(y >> CellChunk.TileSideBits));
		if (replica.Get(key) is not { } chunk || GroundClears.AheadOf(x, y, chunk.Revision)) return false;
		int index = (y & CellChunk.TileSideMask) * CellChunk.TilesPerSide + (x & CellChunk.TileSideMask);
		projected = chunk.Terrain[index];
		return projected.Tile == tile.TileType && projected.Shape == (tile.IsHalfBlock ? PixelMasks.Half : (int)tile.Slope) && !projected.Bitten;
	}

	private static ulong Native(TileWallWireStateData t, TileWallBrightnessInvisibilityData coating, ushort tile)
	{
		ulong value = t.HasTile && Main.tileFrameImportant[tile] ? (ushort)t.TileFrameX | (ulong)(ushort)t.TileFrameY << 16 : 0;
		if (t.RedWire) value |= 1UL << 32; if (t.GreenWire) value |= 1UL << 33;
		if (t.BlueWire) value |= 1UL << 34; if (t.YellowWire) value |= 1UL << 35;
		if (t.HasActuator) value |= 1UL << 36; if (t.IsActuated) value |= 1UL << 37;
		if (coating.IsTileFullbright) value |= 1UL << 38; if (coating.IsWallFullbright) value |= 1UL << 39;
		if (coating.IsTileInvisible) value |= 1UL << 40; if (coating.IsWallInvisible) value |= 1UL << 41;
		return value;
	}
	/// <summary>
	/// Milliseconds a server update spends capturing chunk projections, and of them on the round of chunks without a change
	/// signal (the rest is left to encoding them).
	/// </summary>
	public const double CaptureBudgetMs = .5, RoundBudgetMs = .25;
	/// <summary>
	/// Capture/codec scheduling limit. Reserve the rest of the 2 ms total for the final
	/// indivisible chunk, native tile packets and the commit digest. Ground/new-view
	/// progress guarantees still apply; receive age is checked separately.
	/// </summary>
	public const double EncodeBudgetMs = 1.1;
	public static void Update()
	{
		long now = Environment.TickCount64;
		if (!_biomes.SequenceEqual(NoitaTileData.Biomes)) {
			_biomes = NoitaTileData.Biomes.ToArray(); _biomeVersion = Protocol.Next(_biomeVersion); NoitaZones.Invalidate();
		}
		if (_backdropsSeen != NoitaTileData.SceneBackdropVersion) {
			_backdropsSeen = NoitaTileData.SceneBackdropVersion; _backdropVersion = Protocol.Next(_backdropVersion);
		}
		var wanted = UpdateWanted;
		wanted.Clear();
		foreach (var peer in NetworkSession.Peers.Values) if (Main.player[peer.Guard.Sender].active) Interest(peer).AddKeysTo(wanted);
		CastMatterDelivery.Refresh(wanted, CaptureRefresh);
		CaptureRefresh.RemoveWhere(static k => !UpdateWanted.Contains(k));
		if (GroundCaptureRefresh.Count > 0)
			GroundCaptureRefresh.RemoveWhere(static k => !UpdateWanted.Contains(k) || !AnyPeerNeedsGround(k));
		ForegroundRefresh.RemoveWhere(static k => !UpdateWanted.Contains(k));
		ScratchChunkKeys.Clear();
		foreach (var key in Shared.Keys)
			if (!wanted.Contains(key))
				ScratchChunkKeys.Add(key);
		for (int i = 0; i < ScratchChunkKeys.Count; i++) {
			var key = ScratchChunkKeys[i];
			Shared[key].CaptureGroup?.Retire(); Shared.Remove(key); Captured.Remove(key); NativeDirty.Remove(key);
			WorkerCursors.Remove(key);
		}
		SortedChunkKeys.Clear();
		int wantedOrder = 0;
		foreach (var key in wanted)
			SortedChunkKeys.Add((MinPeerDistance(key), wantedOrder++, key));
		SortedChunkKeys.Sort(ChunkDistAscOrder);
		int keyCount = SortedChunkKeys.Count;
		long start = Stopwatch.GetTimestamp();
		void TakeOne(ChunkKey key, MatterCaptureGroup group = null, ChunkProjection probe = null)
		{
			var captured = probe ?? Capture(key, Shared.GetValueOrDefault(key));
			if (group != null) {
				// Even unchanged halo workers belong to this frame; their phase is part of the same snapshot.
				uint revision = _version = Protocol.Next(_version);
				captured = new(captured.Matter, captured.Terrain, revision, now, captured.InteractiveRevision,
					MatterSystem.World.Frame, MatterSystem.World.GetChunk(key.X, key.Y)?.Pending ??
					(CellRect.None with { Count = CellChunk.StartPhase(key.X, key.Y) }), captured.GroundRevision) { CaptureGroup = group };
			}
			if (Shared.TryGetValue(key, out var replaced) && !ReferenceEquals(replaced, captured)) replaced.CaptureGroup?.Retire();
			Shared[key] = captured; Captured[key] = now; ReplicationTraffic.Captures++;
			if (!ReferenceEquals(replaced, captured)) WorkerCursors.Remove(key);
			CastMatterDelivery.Captured(key, captured);
			NativeDirty.Remove(key);
			ForegroundRefresh.Remove(key);
			CaptureRefresh.Remove(key);
			if (MatterSystem.World?.GetChunk(key.X, key.Y) is { } cells) cells.ProjectionDirty = cells.PhaseDirty = false;
		}
		bool Occupied(ChunkKey key) => MatterSystem.World?.GetChunk(key.X, key.Y) is { Population: > 0 } ||
			Shared.TryGetValue(key, out var previous) && !previous.Matter.Empty;
		void Take(ChunkKey key)
		{
			if (Captured.GetValueOrDefault(key) == now) return;
			var previous = Shared.GetValueOrDefault(key);
			bool hasCursor = WorkerCursors.TryGetValue(key, out var cursor) && cursor.Basis == previous?.Revision;
			if (!Occupied(key) && previous?.CaptureGroup == null && !hasCursor && !CaptureRefresh.Contains(key)) { TakeOne(key); return; }
			var probe = Capture(key, previous);
			if (!CaptureRefresh.Contains(key) && previous != null && ReferenceEquals(probe.Matter, previous.Matter) && ReferenceEquals(probe.Terrain, previous.Terrain)) {
				// Its unchanged cells already belong to a complete capture. A phase-only
				// replacement of one member would retire the whole group before a ready
				// observer can select it, repeatedly forcing expensive full recaptures.
				if (previous.CaptureGroup != null || hasCursor) {
					RecordWorkerPhase(key, previous, MatterSystem.World.Frame, probe.Pending);
					Captured[key] = now;
					NativeDirty.Remove(key);
					if (MatterSystem.World?.GetChunk(key.X, key.Y) is { } unchanged) unchanged.ProjectionDirty = unchanged.PhaseDirty = false;
					return;
				}
				TakeOne(key, probe: probe); return;
			}
			var region = MatterCaptureGroup.Region(key, wanted, Occupied);
			if (region.Any(k => Captured.GetValueOrDefault(k) == now)) return;
			var group = new MatterCaptureGroup(_captureSequence = Protocol.Next(_captureSequence), region);
			foreach (var member in region) TakeOne(member, group, member == key ? probe : null);
			group.Seal(Shared);
		}
		// Reserve one capture for outstanding terrain or the rotating scan before the dirty pass.
		// A coherent group is indivisible: adding this guaranteed capture after an already full
		// dirty pass could start a second large group after the deadline on every update.
		bool recapturedGround = false;
		for (int idx = 0; idx < keyCount; idx++) {
			var key = SortedChunkKeys[idx].Key;
			if (!GroundCaptureRefresh.Contains(key) || !AnyPeerReadyForGround(key)) continue;
			CaptureRefresh.Add(key);
			Take(key);
			recapturedGround = Captured.GetValueOrDefault(key) == now;
			if (recapturedGround) GroundCaptureRefresh.Remove(key);
			break;
		}
		for (int n = 0; !recapturedGround && n < keyCount; n++) {
			if (_cursor >= keyCount) _cursor = 0;
			var key = SortedChunkKeys[_cursor++].Key;
			if (now - Captured.GetValueOrDefault(key) < (NativeDirty.Contains(key) ? 50 : 95)) continue;
			Take(key); break;
		}
		// Then what changed since its capture, nearest first, every 50 ms at most: falling and flowing matter reaches
		// the clients at that rate rather than waiting for a round of every chunk in view. A capture not yet sent to everyone
		// following it waits for that (up to 200 ms): a newer one would only replace it unsent, and the budget went on those.
		// Changed ground goes before matter alone: with lava flowing round both players, matter alone could consume
		// the whole update budget and delay distant crumbling tile updates.
		// Counter-only news follows changed ground and actual cell changes within the same capture budget.
		for (int pass = 0; pass < 3; pass++)
			for (int idx = 0; idx < keyCount; idx++) {
				var key = SortedChunkKeys[idx].Key;
				if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= CaptureBudgetMs) break;
				var cells = MatterSystem.World?.GetChunk(key.X, key.Y);
				bool dirty = pass switch { 0 => NativeDirty.Contains(key) || CaptureRefresh.Contains(key), 1 => cells?.ProjectionDirty == true, _ => cells?.PhaseDirty == true };
				long age = now - Captured.GetValueOrDefault(key);
				if (dirty && age >= 50 && (CaptureRefresh.Contains(key) || age >= 200 || Delivered(key))) Take(key);
			}
		// Ensure at least one never-captured chunk is sent per update so busy matter around one player cannot starve
		// chunks around another arriving player.
		bool first = true;
		for (int idx = 0; idx < keyCount; idx++) {
			var key = SortedChunkKeys[idx].Key;
			if (Shared.ContainsKey(key)) continue;
			if (!first && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= CaptureBudgetMs) break;
			Take(key); first = false;
		}
		// Use spare time for the same rotating scan; its progress was guaranteed before the dirty pass.
		for (int n = 0; n < keyCount && Stopwatch.GetElapsedTime(start).TotalMilliseconds < RoundBudgetMs; n++) {
			if (_cursor >= keyCount) _cursor = 0;
			var key = SortedChunkKeys[_cursor++].Key;
			if (now - Captured.GetValueOrDefault(key) >= (NativeDirty.Contains(key) ? 50 : 95)) Take(key);
		}
		ReplicationTraffic.CaptureMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		ReplicationTraffic.LastEncodeMs += ReplicationTraffic.CaptureMs;
		long sharedBytes = 0;
		foreach (var chunk in Shared.Values)
			sharedBytes += chunk.ByteSize;
		_sharedBytes = sharedBytes;
		if (_sharedBytes > 56 * 1024 * 1024) {
			SortedChunkKeys.Sort(ChunkDistDescOrder);
			for (int idx = 0; idx < keyCount; idx++) {
				var key = SortedChunkKeys[idx].Key;
				if (Shared.Remove(key, out var chunk)) {
					chunk.CaptureGroup?.Retire(); _sharedBytes -= chunk.ByteSize; Captured.Remove(key); NativeDirty.Remove(key); WorkerCursors.Remove(key);
				}
				if (_sharedBytes <= 52 * 1024 * 1024) break;
			}
		}
	}
	/// <summary>Every player with the chunk has been sent its latest capture.</summary>
	private static bool Delivered(ChunkKey key)
	{
		if (!Shared.TryGetValue(key, out var chunk)) return true;
		foreach (var peer in NetworkSession.Peers.Values)
			if (Interest(peer).Contains(key) && (!peer.Projection.Chunks.TryGetValue(key, out var sent) || !ReferenceEquals(sent, chunk))) return false;
		return true;
	}
	/// <summary>Mod-induced native tile and water packets share the latest projection and its send budget.</summary>
	public static void TileChanged(int x, int y, int width = 1, int height = 1)
	{
		if (Main.netMode != NetmodeID.Server) return;
		int x0 = Math.Max(0, x - 1) / CellChunk.TilesPerSide, y0 = Math.Max(0, y - 1) / CellChunk.TilesPerSide;
		int x1 = Math.Min(Main.maxTilesX - 1, x + width) / CellChunk.TilesPerSide, y1 = Math.Min(Main.maxTilesY - 1, y + height) / CellChunk.TilesPerSide;
		for (int j = y0; j <= y1; j++) for (int i = x0; i <= x1; i++) {
			var key = new ChunkKey((ushort)i, (ushort)j);
			if (Shared.ContainsKey(key)) NativeDirty.Add(key);
		}
	}
	private static float MinPeerDistance(ChunkKey key)
	{
		float best = float.PositiveInfinity;
		foreach (var peer in NetworkSession.Peers.Values) {
			float d = Distance(key, peer);
			if (d < best) best = d;
		}
		return best;
	}
	private static bool AnyPeerNeedsGround(ChunkKey key)
	{
		foreach (var peer in NetworkSession.Peers.Values)
			if (NeedsGroundDelivery(peer, key) && Interest(peer).Contains(key))
				return true;
		return false;
	}
	private static bool AnyPeerReadyForGround(ChunkKey key)
	{
		foreach (var peer in NetworkSession.Peers.Values)
			if (!peer.Projection.AwaitingAck && NeedsGroundDelivery(peer, key) && Interest(peer).Contains(key))
				return true;
		return false;
	}
	private static ChunkKey NearestKeyIn(ChunkRect rect, NetworkPeer peer, out float bestDist)
	{
		bestDist = float.PositiveInfinity;
		ChunkKey nearest = new(rect.X0, rect.Y0);
		for (int y = rect.Y0; y <= rect.Y1; y++) {
			for (int x = rect.X0; x <= rect.X1; x++) {
				var key = new ChunkKey((ushort)x, (ushort)y);
				float d = Distance(key, peer);
				if (d < bestDist) {
					bestDist = d;
					nearest = key;
				}
			}
		}
		return nearest;
	}
	private static bool HasGroundDifference(TerrainProjection a, TerrainProjection b)
	{
		for (int n = 0; n < CellChunk.TileCount; n++)
			if (!a[n].SameGround(b[n]))
				return true;
		return false;
	}
	private static float Distance(ChunkKey key, NetworkPeer peer)
	{
		VectorDistance(key, Main.player[peer.Guard.Sender], out float dx, out float dy); return dx * dx + dy * dy;
	}
	private static void VectorDistance(ChunkKey key, Player p, out float dx, out float dy)
	{ dx = key.X * CellChunk.TilesPerSide + CellChunk.TilesPerSide / 2 - p.Center.X / 16; dy = key.Y * CellChunk.TilesPerSide + CellChunk.TilesPerSide / 2 - p.Center.Y / 16; }

	public static void Publish(NetworkPeer peer)
	{
		PublishBatch(peer);
	}

	internal static void RefreshAfterFungal(NetworkPeer peer, long frame)
	{
		peer.FungalRefreshFrame = Math.Max(peer.FungalRefreshFrame, frame);
		peer.Captures.Clear();
		peer.Pending.Clear();
		peer.PendingMatter.Clear();
		var keys = Interest(peer).Keys();
		peer.Projection.RefreshInterest(keys);
		CaptureRefresh.UnionWith(keys);
	}
	private static bool NeedsGroundDelivery(NetworkPeer peer, ChunkKey key) => peer.Projection.InitialReady &&
		Shared.TryGetValue(key, out var snapshot) && snapshot.NeedsGroundUpdate(peer.Projection.Chunks.GetValueOrDefault(key));

	private static void PublishBatch(NetworkPeer peer)
	{
		FlushPreparation(peer);
		long now = Environment.TickCount64;
		if (peer.Biomes != _biomeVersion) SendBiomes(peer);
		if (peer.SceneBackdrops != _backdropVersion) SendSceneBackdrops(peer);
		bool waiting = peer.Projection.AwaitingAck;
		var normal = NormalInterest(peer);
		ChunkRect rect = IncludeMatterHalo(peer, normal);
		rect.Validate(Main.maxTilesX, Main.maxTilesY);
		if (!waiting) peer.NativeInterest = normal;
		if (!waiting && peer.CaptureInterest != rect) {
			if (peer.CaptureInterest is { } previousView) peer.Captures.Advance(previousView, peer.Projection.AppliedChunks);
			peer.CaptureInterest = rect;
			// The client discards incomplete capture groups when its interest changes. Resend
			// only interrupted deliveries, not every grouped chunk already fully published.
			peer.Projection.RefreshInterest(peer.Captures.Keys.Where(rect.Contains));
		}
		if (!waiting) peer.Captures.Advance(rect, peer.Projection.AppliedChunks);
		var visible = Visible(peer);
		if (!InteractionReady(peer)) peer.Guard.Ready = false;
		if (!waiting && !peer.Projection.BaselineStarted) {
			var nearest = NearestKeyIn(visible, peer, out _);
			if (!Shared.TryGetValue(nearest, out var first) || first.CaptureGroup is { Snapshots: null }) {
				CaptureRefresh.Add(nearest);
				return;
			}
		}
		peer.Projection.ForgetForcedOutside(rect);
		ScratchChunkKeys.Clear();
		foreach (var pair in peer.Pending.Items)
			if (!rect.Contains(pair.Key))
				ScratchChunkKeys.Add(pair.Key);
		for (int i = 0; i < ScratchChunkKeys.Count; i++) {
			var key = ScratchChunkKeys[i];
			peer.Pending.Remove(key); peer.PendingMatter.Remove(key);
		}
		// Pick changed foreground before new overlapping flow captures, once the previous batch has cleared.
		// If its capture needs refreshing, let existing holds finish without starting another overlapping hold.
		bool checkGround = !waiting && peer.Projection.InitialReady;
		SortedGroundKeys.Clear();
		SortedChunkKeys.Clear();
		PublishSelection.Clear();
		int rectOrder = 0;
		for (int y = rect.Y0; y <= rect.Y1; y++) {
			for (int x = rect.X0; x <= rect.X1; x++) {
				var key = new ChunkKey((ushort)x, (ushort)y);
				int ord = rectOrder++;
				if (checkGround && NeedsGroundDelivery(peer, key))
					SortedGroundKeys.Add((Shared[key].GroundRevision, Distance(key, peer), ord, key));
				else if (peer.Projection.BaselineStarted)
					PublishSelection.Add(key);
				else
					SortedChunkKeys.Add((Distance(key, peer), ord, key));
			}
		}
		HashSet<ChunkKey> reserved = null;
		if (SortedGroundKeys.Count > 0) {
			SortedGroundKeys.Sort(GroundKeyOrder);
			PublishReserved.Clear();
			reserved = PublishReserved;
			if (peer.Projection.BaselineStarted) {
				// Ground keys go ahead of the row-major remainder we already buffered in PublishSelection.
				ScratchChunkKeys.Clear();
				ScratchChunkKeys.AddRange(PublishSelection);
				PublishSelection.Clear();
				for (int i = 0; i < SortedGroundKeys.Count; i++)
					PublishSelection.Add(SortedGroundKeys[i].Key);
				PublishSelection.AddRange(ScratchChunkKeys);
			}
			else {
				for (int i = 0; i < SortedGroundKeys.Count; i++)
					PublishSelection.Add(SortedGroundKeys[i].Key);
			}
		}
		if (!peer.Projection.BaselineStarted) {
			SortedChunkKeys.Sort(ChunkDistAscOrder);
			for (int i = 0; i < SortedChunkKeys.Count; i++)
				PublishSelection.Add(SortedChunkKeys[i].Key);
		}
		// Pin the nearest group first on joining, before a farther overlapping group can hold it back.
		for (int selIdx = 0; selIdx < PublishSelection.Count; selIdx++) {
			var key = PublishSelection[selIdx];
			if (!peer.Captures.TryGet(key, out var chunk) && !Shared.TryGetValue(key, out chunk)) {
				if (!peer.Projection.Chunks.ContainsKey(key)) peer.Pending.Put(key, null, now);
				continue;
			}
			if (chunk.Frame <= peer.FungalRefreshFrame) {
				CaptureRefresh.Add(key);
				peer.Pending.Remove(key);
				peer.PendingMatter.Remove(key);
				continue;
			}
			if (!peer.Captures.TryGet(key, out _) &&
				(!peer.Projection.Chunks.TryGetValue(key, out var existing) || existing.Revision != chunk.Revision || peer.Projection.ForceFull.Contains(key))) {
				// While an ACK is outstanding the view and held groups still describe that batch.
				if (waiting) continue;
				var candidate = chunk.CaptureGroup;
				bool groundChanged = reserved != null && NeedsGroundDelivery(peer, key);
				if (reserved != null && candidate != null && candidate.Keys.Any(reserved.Contains)) {
					peer.Pending.Remove(key); peer.PendingMatter.Remove(key);
					continue;
				}
				chunk = peer.Captures.Select(key, chunk, peer.Projection.Chunks, out bool refresh, MatterSystem.World?.Frame ?? 0);
				if (chunk == null) {
					peer.Pending.Remove(key); peer.PendingMatter.Remove(key);
					if (refresh) {
						CaptureRefresh.Add(key);
						if (groundChanged) GroundCaptureRefresh.Add(key);
					}
					if (groundChanged && candidate != null) {
						foreach (var gk in candidate.Keys)
							if (rect.Contains(gk))
								reserved.Add(gk);
					}
					continue;
				}
				// A view can acquire another member of a capture it had already completed.
				// Its assembler was cleared, so include the common members in this new delivery.
				if (chunk.CaptureGroup is { } selectedGroup)
					peer.Projection.RefreshInterest(selectedGroup.Keys.Where(k =>
						peer.Captures.TryGet(k, out var selected) && ReferenceEquals(selected.CaptureGroup, selectedGroup) &&
						peer.Projection.Chunks.TryGetValue(k, out var baseline) && baseline.Revision == selected.Revision));
			}
			if (!peer.Projection.Chunks.TryGetValue(key, out var old) || old.Revision != chunk.Revision || peer.Projection.ForceFull.Contains(key)) peer.Pending.Put(key, chunk, now);
			if (!ReferenceEquals(chunk.Matter, old?.Matter)) peer.PendingMatter.Put(key, chunk, chunk.CapturedAt);
		}
		// A group selected later in the scan also owns members visited earlier in this scan.
		for (int y = rect.Y0; y <= rect.Y1; y++) {
			for (int x = rect.X0; x <= rect.X1; x++) {
				var key = new ChunkKey((ushort)x, (ushort)y);
				if (!peer.Captures.TryGet(key, out var held)) continue;
				var old = peer.Projection.Chunks.GetValueOrDefault(key);
				if (old?.Revision != held.Revision || peer.Projection.ForceFull.Contains(key)) peer.Pending.Put(key, held, now);
				else peer.Pending.Remove(key);
				if (!ReferenceEquals(held.Matter, old?.Matter)) peer.PendingMatter.Put(key, held, held.CapturedAt);
			}
		}
		// A retired coherent group may need recapturing. Hold the first baseline until
		// the nearest chunk is ready instead of starting it with a farther available chunk.
		if (!peer.Projection.BaselineStarted) {
			var nearest = NearestKeyIn(visible, peer, out _);
			bool hasNearest = false;
			foreach (var p in peer.Pending.Items)
				if (p.Key == nearest && p.Value.Value != null) { hasNearest = true; break; }
			if (!hasNearest) return;
		}
		var changed = PublishChanged;
		changed.Clear();
		var wanted = PublishWantedPreparations;
		wanted.Clear();
		PublishCandidates.Clear();
		int candOrder = 0;
		bool initialReady = peer.Projection.InitialReady;
		foreach (var pair in peer.Pending.Items) {
			var key = pair.Key;
			var value = pair.Value.Value;
			var baselineChunk = peer.Projection.Chunks.GetValueOrDefault(key);
			if (value != null) {
				uint baseline = peer.Projection.ForceFull.Contains(key) ? 0 : baselineChunk?.Revision ?? 0;
				wanted.Add(new(key, value.Revision, baseline));
				wanted.Add(new(key, value.Revision, baseline, Terrain: true));
			}
			byte tier0 = (byte)(visible.Contains(key) || peer.Captures.TryGet(key, out _) ? 0 : 1);
			byte tier1 = (byte)(initialReady && value?.NeedsGroundUpdate(baselineChunk) == true ? 0 : 1);
			byte tier2 = (byte)(initialReady && value?.NeedsInteractiveUpdate(baselineChunk) == false ? 1 : 0);
			long tier3 = initialReady ? pair.Value.Since : 0;
			PublishCandidates.Add(new(tier0, tier1, tier2, tier3, Distance(key, peer), candOrder++, key, value));
		}
		DiscardUnusedPreparations(peer, wanted);
		PublishCandidates.Sort(PendingCandidateOrder);
		bool encodedNew = false, encodedInteractive = false, encodedHeld = false;
		int allowance = Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096;
		allowance = Math.Min(allowance, 64 * 1024);
		// Every retained member is needed to finish its capture, including the empty
		// prefetch border. Visible-only priority can starve that border behind new
		// visible work and prevent a newer overlapping ground capture from starting.
		for (int candIdx = 0; candIdx < PublishCandidates.Count; candIdx++) {
			var cand = PublishCandidates[candIdx];
			var key = cand.Key; var chunk = cand.Value;
			// not captured yet: the ones behind it that are go on (they waited behind it for minutes)
			if (chunk == null) continue;
			var old = peer.Projection.ForceFull.Contains(key) ? null : peer.Projection.Chunks.GetValueOrDefault(key);
			if (old == null && RuntimeTestHooks.HoldInitialPage is { } hold && !peer.Projection.Chunks.ContainsKey(key) && hold(peer, key)) continue;
			bool interactive = old != null && chunk.NeedsInteractiveUpdate(old);
			bool held = peer.Captures.TryGet(key, out _);
			// An already selected capture needs every member before it can release or display.
			// Throttling its empty prefetch halo as an independent chunk stalls visible ground too.
			if (!held && !visible.Contains(key) && old != null &&
				now - old.CapturedAt < (allowance < 16384 ? 500 : 200)) continue;
			long encodeStart = Stopwatch.GetTimestamp();
			(EncodedProjection Matter, EncodedProjection Terrain) wire;
			if (old != null && ReferenceEquals(chunk.Matter, old.Matter) && ReferenceEquals(chunk.Terrain, old.Terrain)) {
				// A coherent capture also includes unchanged receiving workers. Their phase
				// header still travels, but their payload needs neither encoding nor caching.
				wire = (ProjectionCodec.Unchanged, ProjectionCodec.Unchanged);
			}
			else if (!Encoded.TryGetValue((chunk, old), out wire)) {
				// over the update's encoding time, a chunk new to this player still gets one encoding each update: the
				// other player's changes took that time every update and this one's view never filled
				// Capture itself can consume the shared budget. Guarantee one actual ground change
				// per player; flowing matter also has an interactive revision, but must share the
				// normal budget rather than consuming this collapsed-ground guarantee every update.
				bool groundChanged = interactive && chunk.NeedsGroundUpdate(old) && !ReferenceEquals(chunk.Terrain, old.Terrain) &&
					HasGroundDifference(chunk.Terrain, old.Terrain);
				// Finish at least one retained member per peer and update, so a large
				// shared capture cannot take multiple seconds behind other codec work.
				bool heldProgress = held && !encodedHeld;
				if (ReplicationTraffic.LastEncodeMs >= EncodeBudgetMs && (old != null || encodedNew) &&
					(!groundChanged || encodedInteractive) && !heldProgress) { if (old == null) break; continue; }
				if (old == null) encodedNew = true;
				if (groundChanged) encodedInteractive = true;
				if (held) encodedHeld = true;
				// Hash the immutable capture when its bounded encoding slot is available. A coherent
				// group is captured on one frame, but its full-cell digests need not run on that frame.
				_ = chunk.Hash;
				Encoded[(chunk, old)] = wire = (ProjectionCodec.Matter(chunk.Matter, old?.Matter), ProjectionCodec.Terrain(chunk.Terrain, old?.Terrain));
				ReplicationTraffic.Encodings++;
				int bytes = wire.Matter.WireLength + wire.Terrain.WireLength + chunk.ByteSize + (old?.ByteSize ?? 0);
				EncodingOrder.Enqueue(((chunk, old), bytes)); _encodedBytes += bytes;
				while (_encodedBytes > 8 * 1024 * 1024 || Encoded.Count > 2048) {
					var evicted = EncodingOrder.Dequeue(); Encoded.Remove(evicted.Key); _encodedBytes -= evicted.Bytes;
				}
			}
			double encodeMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;
			ReplicationTraffic.LastEncodeMs += encodeMs; ReplicationTraffic.CodecMs += encodeMs;
			bool preparedMatter = ProjectionPreparation.Required(wire.Matter), preparedTerrain = ProjectionPreparation.Required(wire.Terrain);
			if (preparedMatter || preparedTerrain) {
				long preparationStart = Stopwatch.GetTimestamp();
				var preparation = new ProjectionKey(key, chunk.Revision, old?.Revision ?? 0);
				bool available = (!preparedMatter || peer.ProjectionImages.Request(preparation, wire.Matter)) &&
					(!preparedTerrain || peer.ProjectionImages.Request(preparation with { Terrain = true }, wire.Terrain));
				double preparationMs = Stopwatch.GetElapsedTime(preparationStart).TotalMilliseconds;
				ReplicationTraffic.LastEncodeMs += preparationMs; ReplicationTraffic.CodecMs += preparationMs;
				if (!available) {
					if (!peer.Projection.BaselineStarted) break;
					continue;
				}
			}
			if (waiting) continue;
			bool tiles = !ReferenceEquals(chunk.Terrain, old?.Terrain);
			int cost = (preparedMatter ? 16 : wire.Matter.WireLength) + (preparedTerrain ? 16 : wire.Terrain.WireLength) + 2 +
				2 * (ProjectionPreparation.MetadataBytes + Protocol.Header + NetworkSession.EnvelopeBytes) + (tiles ? 2048 : 0);
			if (cost > allowance) { if (old == null) break; continue; }
			if (old == null && (peer.JoinBudget.Available(now) < cost || ReplicationTraffic.Join.Available(now) < cost)) break;
			if (old == null) { peer.JoinBudget.Spend(cost, now); ReplicationTraffic.Join.Spend(cost, now); }
			changed.Add((key, chunk, old?.Revision ?? 0, peer.PendingMatter.Since(key, chunk.CapturedAt), wire.Matter, wire.Terrain, tiles)); allowance -= cost;
			if (changed.Count >= 48) break;
		}
		if (waiting) return;
		int retainedCount = 0;
		if (changed.Count == 0 && now - peer.Projection.PublishedAt < 200) {
			foreach (var p in peer.Projection.Chunks)
				if (rect.Contains(p.Key))
					retainedCount++;
			if (peer.Projection.Chunks.Count == retainedCount)
				return;
		}
		var next = new Dictionary<ChunkKey, ChunkProjection>(peer.Projection.Chunks.Count + changed.Count);
		foreach (var p in peer.Projection.Chunks)
			if (rect.Contains(p.Key))
				next[p.Key] = p.Value;
		for (int i = 0; i < changed.Count; i++)
			next[changed[i].Key] = changed[i].Chunk;
		if (changed.Count > 0 && peer.Projection.StartBaseline()) {
			NearestKeyIn(visible, peer, out float nearestDist);
			RuntimeDiagnostics.Observer?.Event("join_nearest", new { player = peer.Guard.Sender, stream = peer.Guard.Stream,
				first = Distance(changed[0].Key, peer), nearest = nearestDist });
		}
		long hashStart = Stopwatch.GetTimestamp();
		peer.Projection.BeginBatch(next);
		double hashMs = Stopwatch.GetElapsedTime(hashStart).TotalMilliseconds;
		ReplicationTraffic.LastEncodeMs += hashMs; ReplicationTraffic.HashMs += hashMs;
		NetworkSession.Send(peer, PacketKind.Begin, w => {
			w.Write(peer.Projection.Revision); w.Write(rect.X0); w.Write(rect.Y0); w.Write(rect.X1); w.Write(rect.Y1);
			w.Write((ushort)changed.Count); w.Write((ushort)changed.Count); w.Write(true);
		});
		foreach (var item in changed) {
			var key = item.Key;
			if (item.Tiles) {
				long tileStart = Stopwatch.GetTimestamp();
				using var nativeProjection = ReplicationTraffic.NativeGround();
				NetMessage.SendTileSquare(peer.Guard.Sender, key.X * CellChunk.TilesPerSide, key.Y * CellChunk.TilesPerSide, Math.Min(CellChunk.TilesPerSide, Main.maxTilesX - key.X * CellChunk.TilesPerSide), Math.Min(CellChunk.TilesPerSide, Main.maxTilesY - key.Y * CellChunk.TilesPerSide));
				ReplicationTraffic.LastEncodeMs += Stopwatch.GetElapsedTime(tileStart).TotalMilliseconds;
			}
			void Header(BinaryWriter w)
			{
				w.Write(peer.Projection.Revision); key.Write(w); w.Write(item.Base); w.Write(item.Chunk.Revision); w.Write(item.Chunk.CapturedAt); w.Write(item.Since);
				WriteFrame(w, item.Chunk.Frame, item.Chunk.Pending);
				var group = item.Chunk.CaptureGroup;
				w.Write(group?.Id ?? 0); w.Write((ushort)(group?.Keys.Count(rect.Contains) ?? 1));
			}
			var preparation = new ProjectionKey(key, item.Chunk.Revision, item.Base);
			void SendProjection(PacketKind kind, ProjectionKey identity, EncodedProjection projection)
			{
				bool prepared = ProjectionPreparation.Required(projection);
				NetworkSession.Send(peer, kind, w => {
					Header(w); w.Write((byte)(prepared ? 1 : 0));
					if (prepared) Protocol.WriteGuid(w, peer.ProjectionImages.Id(identity)); else projection.Write(w);
				});
				if (prepared) peer.ProjectionImages.Consume(new[] { identity });
			}
			SendProjection(PacketKind.Matter, preparation, item.Matter);
			SendProjection(PacketKind.Terrain, preparation with { Terrain = true }, item.Terrain);
			ReplicationTraffic.Codec(item.Matter, false, item.Base == 0); ReplicationTraffic.Codec(item.Terrain, true, item.Base == 0);
			if (item.Matter.Changed > 0) ReplicationTraffic.Refresh(peer, key);
			peer.Pending.Remove(key); peer.PendingMatter.Remove(key); peer.Projection.Sent(key);
		}
		bool ready = visible.AllIn(next);
		long matterFrame = MatterSystem.World?.Frame ?? 0;
		NetworkSession.Send(peer, PacketKind.Commit, w => { w.Write(peer.Projection.Revision); w.Write(peer.Projection.Hash); w.Write(ready); w.Write(matterFrame); WriteFacts(w, peer, matterFrame); });
		peer.Projection.Published(next, now, matterFrame, scheduled: true);
	}

	private static void FlushPreparation(NetworkPeer peer)
	{
		long now = Environment.TickCount64; bool baseline = peer.ProjectionImages.PendingBaseline;
		int available = peer.Budget.Available(now), shared = ReplicationTraffic.Server.Available(now);
		if (baseline) { available = Math.Min(available, peer.JoinBudget.Available(now)); shared = Math.Min(shared, ReplicationTraffic.Join.Available(now)); }
		peer.ProjectionImages.TrySendNext(available, shared, 4096, Protocol.Header + NetworkSession.EnvelopeBytes + 1, page => {
			NetworkSession.Send(peer, PacketKind.ProjectionPreparation, writer => { writer.Write((byte)0); page.Write(writer); });
			if (baseline) {
				int cost = Protocol.Header + NetworkSession.EnvelopeBytes + 1 + page.Bytes;
				peer.JoinBudget.Spend(cost, now); ReplicationTraffic.Join.Spend(cost, now);
			}
			return true;
		});
	}

	private static void DiscardUnusedPreparations(NetworkPeer peer, ISet<ProjectionKey> wanted)
	{
		var unused = peer.ProjectionImages.Unused(wanted);
		if (unused.Length == 0) return;
		int bytes = Protocol.Header + NetworkSession.EnvelopeBytes + 3 + 16 * unused.Length;
		long now = Environment.TickCount64;
		if (bytes > Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 2048) return;
		NetworkSession.Send(peer, PacketKind.ProjectionPreparation, writer => {
			writer.Write((byte)1); writer.Write((ushort)unused.Length);
			foreach (var key in unused) Protocol.WriteGuid(writer, peer.ProjectionImages.Id(key));
		});
		peer.ProjectionImages.Consume(unused);
	}

	public static void SendBiomes(NetworkPeer peer)
	{
		for (int first = 0; first < NoitaTileData.Biomes.Count; first += 24) {
			int start = first, count = Math.Min(24, NoitaTileData.Biomes.Count - first);
			NetworkSession.Send(peer, PacketKind.Biomes, w => {
				w.Write((byte)start); w.Write((byte)count);
				for (int i = start; i < start + count; i++) Protocol.Text(w, NoitaTileData.Biomes[i]);
			});
		}
		peer.Biomes = _biomeVersion;
	}
	public static void ReadBiomes(BinaryReader r)
	{
		int start = r.ReadByte(), count = r.ReadByte();
		if (start == 0) { NoitaTileData.Biomes.Clear(); NoitaTileRenderer.InvalidateBiomes(); NoitaZones.Invalidate(); }
		if (start != NoitaTileData.Biomes.Count || count is < 1 or > 24 || start + count > 256) throw new InvalidDataException("biome table");
		for (int i = 0; i < count; i++) NoitaTileData.Biomes.Add(Protocol.Text(r));
	}
	internal const int MaxSceneBackdrops = 4096;
	private const int MaxBackdropFileBytes = 256;

	/// <summary>The whole list, in packets of up to 64 (a scene background: its file and where it shows).</summary>
	public static void SendSceneBackdrops(NetworkPeer peer)
	{
		List<SceneBackdrop> all = NoitaTileData.SceneBackdropList();
		int total = Math.Min(all.Count, MaxSceneBackdrops);
		for (int first = 0; first < Math.Max(1, total); first += 64) {
			int start = first, count = Math.Min(64, total - first);
			NetworkSession.Send(peer, PacketKind.SceneBackdrops, w => {
				w.Write((ushort)total); w.Write((ushort)start); w.Write((byte)count);
				for (int i = start; i < start + count; i++) {
					SceneBackdrop b = all[i];
					Protocol.Text(w, b.File, MaxBackdropFileBytes);
					w.Write(b.X); w.Write(b.Y); w.Write(b.ClipX0); w.Write(b.ClipY0); w.Write(b.ClipX1); w.Write(b.ClipY1);
				}
			});
		}
		peer.SceneBackdrops = _backdropVersion;
	}
	public static void ReadSceneBackdrops(BinaryReader r)
	{
		int total = r.ReadUInt16(), start = r.ReadUInt16(), count = r.ReadByte();
		if (start == 0) IncomingBackdrops.Clear();
		if (total > MaxSceneBackdrops || start != IncomingBackdrops.Count || count > 64 || start + count > total || count == 0 && total != 0) {
			IncomingBackdrops.Clear();
			throw new InvalidDataException("scene backdrops");
		}
		for (int i = 0; i < count; i++)
			IncomingBackdrops.Add(new SceneBackdrop(Protocol.Text(r, MaxBackdropFileBytes), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()));
		if (IncomingBackdrops.Count == total) {
			NoitaTileData.ReplaceSceneBackdrops(IncomingBackdrops);
			IncomingBackdrops.Clear();
		}
	}
	public static void Begin(BinaryReader r)
	{
		ReceiveAges.Clear();
		uint revision = r.ReadUInt32(); var rect = new ChunkRect(r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt16());
		NetworkSession.Replica.Begin(revision, rect, r.ReadUInt16(), r.ReadUInt16(), r.ReadBoolean());
		LiveTileSquares.Clear();
		_readingBatch = true;
		ClientMatter.Interest(rect);
	}
	public static void ReadMatter(BinaryReader r)
	{
		uint revision = r.ReadUInt32(); var key = ChunkKey.Read(r, Main.maxTilesX, Main.maxTilesY);
		uint baseline = r.ReadUInt32(), version = r.ReadUInt32(); long at = r.ReadInt64(), since = r.ReadInt64();
		var (frame, pending) = ReadFrame(r); var (group, members) = ReadGroup(r);
		var wire = ReadProjection(r, out Guid preparation);
		var replica = NetworkSession.Replica;
		RuntimeTestHooks.Fixture?.BeforeMatterBaseline(key, baseline);
		if (replica.Baseline(revision, key, baseline, version, at)) {
			replica.Matter(revision, key, ProjectionCodec.Apply(wire, baseline == 0 ? null : replica.Get(key)?.Matter, MatterSystem.Rules.Table.Count), frame, pending);
			ClientMatter.Matter(key, frame, pending, group, members);
		}
		if (baseline > 0 && wire.Changed > 0 && _bestRtt != long.MaxValue) ReceiveAges.Add((key, Math.Min(at, since)));
		if (preparation != Guid.Empty) Prepared.Consume(new[] { preparation });
	}
	private static EncodedProjection ReadProjection(BinaryReader r, out Guid preparation)
	{
		int storage = r.ReadByte(); preparation = Guid.Empty;
		if (storage == 0) return EncodedProjection.Read(r);
		if (storage != 1) throw new InvalidDataException("projection storage");
		preparation = Protocol.Guid(r);
		if (!Prepared.TryGet(preparation, out var wire)) throw new InvalidDataException("projection not prepared");
		return wire;
	}
	public static void ReadPreparation(BinaryReader r)
	{
		int operation = r.ReadByte();
		if (operation == 0) {
			var page = TransferPages.Page.Read(r); Protocol.End(r); PreparationPagesReceived++;
			if (Prepared.Accept(page, Environment.TickCount64)) PreparationsReceived++;
			return;
		}
		if (operation != 1) throw new InvalidDataException("projection preparation operation");
		int count = r.ReadUInt16();
		if (count is < 1 or > PreparedProjections.MaxEntries) throw new InvalidDataException("projection preparation releases");
		var ids = new HashSet<Guid>();
		for (int i = 0; i < count; i++) {
			var id = Protocol.Guid(r);
			if (id == Guid.Empty || !ids.Add(id)) throw new InvalidDataException("projection preparation release identity");
		}
		Protocol.End(r); Prepared.Consume(ids);
	}
	public static void ReadTerrain(BinaryReader r)
	{
		uint revision = r.ReadUInt32(); var key = ChunkKey.Read(r, Main.maxTilesX, Main.maxTilesY);
		uint baseline = r.ReadUInt32(), version = r.ReadUInt32(); long at = r.ReadInt64(); r.ReadInt64(); var (frame, _) = ReadFrame(r); ReadGroup(r);
		var wire = ReadProjection(r, out Guid preparation);
		var replica = NetworkSession.Replica;
		ClientMatter.Terrain(key, frame);
		if (replica.Baseline(revision, key, baseline, version, at)) replica.Terrain(revision, key, ProjectionCodec.ApplyTerrain(wire, baseline == 0 ? null : replica.Get(key)?.Terrain,
			MatterSystem.Rules.Table.Count, NoitaTileData.Biomes.Count, TileLoader.TileCount, WallLoader.WallCount));
		if (preparation != Guid.Empty) Prepared.Consume(new[] { preparation });
	}
	private static (long Frame, CellRect Pending) ReadFrame(BinaryReader r)
	{
		long frame = r.ReadInt64();
		byte first = r.ReadByte(), minY = r.ReadByte(), maxX = r.ReadByte(), maxY = r.ReadByte(), count = r.ReadByte();
		uint? workerSeed = (count & 0x80) != 0 ? r.ReadUInt32() : null;
		var pending = new CellRect((byte)(first & 0x7f), minY, maxX, maxY, (first & 0x80) != 0, (byte)(count & 0x7f), workerSeed);
		if (frame < 0 || !pending.Valid) throw new InvalidDataException("matter frame");
		return (frame, pending);
	}
	private static void WriteFrame(BinaryWriter w, long frame, CellRect pending)
	{
		w.Write(frame);
		w.Write((byte)(pending.MinX | (pending.Full ? 0x80 : 0)));
		w.Write(pending.MinY); w.Write(pending.MaxX); w.Write(pending.MaxY);
		w.Write((byte)(pending.Count | (pending.WorkerSeed.HasValue ? 0x80 : 0)));
		if (pending.WorkerSeed is { } seed) w.Write(seed);
	}
	private static (uint Group, int Members) ReadGroup(BinaryReader r)
	{
		uint group = r.ReadUInt32(); int members = r.ReadUInt16();
		if (members < 1 || members > MatterCaptureAssembly.MaxMembers || group == 0 && members != 1)
			throw new InvalidDataException("matter capture group");
		return (group, members);
	}
	public static void Commit(BinaryReader r)
	{
		var replica = NetworkSession.Replica;
		uint revision = r.ReadUInt32(); ulong hash = r.ReadUInt64(); bool ready = r.ReadBoolean(); long frame = r.ReadInt64();
		if (frame < 0) throw new InvalidDataException("matter frame");
		ReadFacts(r); Protocol.End(r);
		_readingBatch = false;
		ClientMatter.Clock(frame);
		if (replica.NeedsRecovery) {
			LiveTileSquares.Clear();
			replica.Abort(revision); ClientMatter.Aborted(); NetworkSession.Send(NetworkSession.Client, PacketKind.Recover, w => { w.Write(revision); w.Write(false); }); return;
		}
		try { replica.Commit(revision, hash); }
		catch (InvalidDataException e) when (e.Message == "projection hash") {
			LiveTileSquares.Clear();
			replica.Abort(revision); ClientMatter.Aborted();
			foreach (var key in replica.Chunks.Keys) MatterRenderer.Forget(key);
			replica.DropBaseline();
			ClientMatter.DropProjectionBaseline();
			NetworkSession.Send(NetworkSession.Client, PacketKind.Recover, w => { w.Write(revision); w.Write(true); }); return;
		}
		GroundClears.Reconcile(replica);
		NoitaTileData.ApplyReplica(replica);
		foreach (var key in replica.Forgotten) MatterRenderer.Forget(key);
		foreach (var key in replica.TerrainChanged) {
			var chunk = replica.Get(key);
			// The vanilla square is read from the server at send time. A held matter
			// capture may have older foreground even when its revision follows a clear.
			bool liveForeground = LiveTileSquares.Contains(key);
			for (int n = 0; n < CellChunk.TileCount; n++) {
				int x = key.X * CellChunk.TilesPerSide + (n & CellChunk.TileSideMask), y = key.Y * CellChunk.TilesPerSide + (n >> CellChunk.TileSideBits);
				if (x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
				Tile tile = Main.tile[x, y];
				TileProjection value = chunk.Terrain[n];
				bool cleared = GroundClears.AheadOf(x, y, chunk.Revision);
				ApplyTerrainTile(tile, value, !liveForeground && !cleared);
				if (!cleared && (value.Native & TileProjection.NativeWaterBankFrame) != 0 && tile.HasUnactuatedTile &&
					tile.TileType == value.Tile && NativeTerrainMasks.UsesFrame(value.Tile) &&
					value.Shape == (tile.IsHalfBlock ? PixelMasks.Half : (int)tile.Slope)) {
					tile.TileFrameX = (short)value.Native;
					tile.TileFrameY = (short)(value.Native >> 16);
				tile.TileFrameNumber = value.NativeWaterFrameVariation;
				}
			}
			NoitaTileRenderer.Invalidate(key.X * CellChunk.TilesPerSide, key.Y * CellChunk.TilesPerSide, CellChunk.TilesPerSide, CellChunk.TilesPerSide);
		}
		GroundBites.ApplyReplica(replica);
		// A native square supplies the host tiles, with the bite and material metadata
		// following in the same batch. Reconcile readers against the complete foreground.
		LiveTileSquares.UnionWith(replica.TerrainChanged);
		TerrainPrediction.ObserveReplica(replica, LiveTileSquares);
		LiveTileSquares.Clear();
		ClientMatter.Committed(replica);
		NetworkSession.Client.Guard.Ready = ready;
		var p = Main.LocalPlayer;
		var ages = ReceiveAges.Where(v => Math.Abs(v.Key.X * CellChunk.TilesPerSide + CellChunk.TilesPerSide / 2 - p.Center.X / 16) <= Main.screenWidth / 32 + 8 &&
			Math.Abs(v.Key.Y * CellChunk.TilesPerSide + CellChunk.TilesPerSide / 2 - p.Center.Y / 16) <= Main.screenHeight / 32 + 8)
			.Select(v => Math.Max(0, Environment.TickCount64 + _clockOffset - v.At)).Take(48).ToArray();
		NetworkSession.Send(NetworkSession.Client, PacketKind.Applied, w => {
			w.Write(replica.Revision); w.Write(replica.Hash); w.Write(ready); w.Write((byte)ages.Length); foreach (double age in ages) w.Write(age);
			CastMatterDelivery.WriteApplied(w);
		});
	}
	public static void Applied(NetworkPeer peer, BinaryReader r)
	{
		uint revision = r.ReadUInt32(); ulong hash = r.ReadUInt64();
		peer.Projection.Acknowledge(revision, hash, Environment.TickCount64);
		bool ready = r.ReadBoolean(); int count = r.ReadByte(); if (count > 48) throw new InvalidDataException("projection age count");
		for (int n = 0; n < count; n++) { double age = r.ReadDouble(); if (!double.IsFinite(age) || age < 0) throw new InvalidDataException("projection age"); ReplicationTraffic.Age(age); }
		CastMatterDelivery.ReadApplied(peer, r);
		peer.Guard.Ready = ready;
		peer.Projection.CompleteAcknowledgement();
		foreach (var key in peer.WorkerCursors.Keys)
			if (!peer.Projection.Chunks.ContainsKey(key)) peer.WorkerCursors.Remove(key);
		if (!peer.Projection.InitialReady && peer.Projection.MarkReady(InteractionReady(peer))) {
			RuntimeDiagnostics.Observer?.Event("baseline_ready", new { player = peer.Guard.Sender, stream = peer.Guard.Stream,
				milliseconds = peer.Projection.AckAt - peer.JoinedAt, chunks = peer.Projection.Chunks.Count });
		}
	}
	public static void Recover(NetworkPeer peer, BinaryReader r)
	{
		uint revision = r.ReadUInt32(); bool reset = r.ReadBoolean(); long now = Environment.TickCount64;
		peer.Projection.Recover(revision, reset, now);
		peer.WorkerCursors.Clear();
		RuntimeDiagnostics.Observer?.Event("baseline_recovery", new { player = peer.Guard.Sender, revision, chunks = peer.Projection.ForceFull.Count });
	}
	internal static void InvalidateBaselineForTest(ChunkKey key)
	{
		if (!RuntimeTestHooks.AllowBaselineInvalidation) return;
		NetworkSession.Replica.InvalidateBaseline(key);
	}
	internal static object DeliveryStateForTest(NetworkPeer peer, ChunkKey key, int tileIndex = -1)
	{
		var shared = Shared.GetValueOrDefault(key);
		peer.Captures.TryGet(key, out var held);
		var sent = peer.Projection.Chunks.GetValueOrDefault(key);
		var applied = peer.Projection.AppliedChunks?.GetValueOrDefault(key);
		var pending = tileIndex >= 0 ? peer.Pending.Items.FirstOrDefault(item => item.Key == key).Value.Value : null;
		object State(ChunkProjection c) => c == null ? null : new {
			c.Revision, c.GroundRevision, c.Frame, c.CapturedAt, group = c.CaptureGroup?.Id,
			members = c.CaptureGroup?.Keys.Length,
			tile = tileIndex >= 0 ? c.Terrain[tileIndex].Tile : (ushort?)null,
			retired = c.CaptureGroup != null && c.CaptureGroup.Snapshots == null
		};
		var unseen = tileIndex >= 0 && held?.CaptureGroup is { } group
			? group.Keys.Where(k => peer.Captures.TryGet(k, out var retained) &&
				(peer.Projection.AppliedChunks?.GetValueOrDefault(k)?.Revision ?? 0) < retained.Revision).ToArray()
			: [];
		return new { shared = State(shared), held = State(held), sent = State(sent), applied = State(applied), queued = State(pending), unseen,
			peer.Projection.AwaitingAck, peer.Projection.PublishedAt, peer.Projection.AckAt,
			peer.Captures.Count, pending = peer.Pending.Count, refresh = CaptureRefresh.Contains(key),
			forced = peer.Projection.ForceFull.Contains(key), interest = Interest(peer).Contains(key),
			nativeDirty = NativeDirty.Contains(key), captured = Captured.GetValueOrDefault(key),
			silentFrames = Netplay.Clients[peer.Guard.Sender].TimeOutTimer };
	}
	public static (long Sent, long Server) Clock(BinaryReader r)
	{
		long sent = r.ReadInt64(), server = r.ReadInt64(), now = Environment.TickCount64, rtt = now - sent;
		if (rtt >= 0 && rtt <= _bestRtt) { _bestRtt = rtt; _clockOffset = server - (sent + now) / 2.0; }
		RuntimeDiagnostics.Observer?.Event("rtt", new { milliseconds = rtt, offset = _clockOffset });
		return (sent, server);
	}
	internal static bool HasClockSample => _bestRtt != long.MaxValue;
	internal static double ServerTime(long localTime) => HasClockSample ? localTime + _clockOffset : double.NaN;

	internal static double EstimatedAge(long serverTime) => _bestRtt == long.MaxValue ? 0 :
		Math.Clamp(Environment.TickCount64 + _clockOffset - serverTime, 0, 5000);
	public static void InvalidateTileSquare(byte[] bytes, int start, int length)
	{
		if (length < 8) return;
		using var r = new BinaryReader(new MemoryStream(bytes, start + 1, length - 1));
		int x = r.ReadInt16(), y = r.ReadInt16(), width = r.ReadByte(), height = r.ReadByte();
		TileReceipts++;
		if (width == 0 || height == 0) return;
		const int side = CellChunk.TilesPerSide;
		if (_readingBatch && x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY &&
			x % side == 0 && y % side == 0 && width == Math.Min(side, Main.maxTilesX - x) && height == Math.Min(side, Main.maxTilesY - y))
			LiveTileSquares.Add(new((ushort)(x / side), (ushort)(y / side)));
		else TerrainPrediction.ObserveRegion(x, y, width, height);
		for (int cy = y >> NoitaTileData.Bits; cy <= (y + height - 1) >> NoitaTileData.Bits; cy++)
			for (int cx = x >> NoitaTileData.Bits; cx <= (x + width - 1) >> NoitaTileData.Bits; cx++)
				if (WorldGen.InWorld(cx << NoitaTileData.Bits, cy << NoitaTileData.Bits, 0)) NoitaTileData.Touch(cx << NoitaTileData.Bits, cy << NoitaTileData.Bits);
		NoitaTileRenderer.Invalidate(x, y, width, height);
	}
}
