using NoitaWorld.Content.Diagnostics;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Actual mod envelopes and induced tile packets, with bounded one-second diagnostic windows.</summary>
public sealed partial class ReplicationTraffic : ModSystem
{
	public const int PlayerRate = 768 * 1024, ServerRate = 4 * PlayerRate;
	public static ITrafficBudget Server = new TrafficBudget(ServerRate, ServerRate / 10, Environment.TickCount64);
	public static ITrafficBudget Join = new TrafficBudget(4 * 1024 * 1024, 400 * 1024, Environment.TickCount64);
	private static readonly Dictionary<int, long> Bytes = new();
	private static readonly Dictionary<string, (long Packets, long Wire, long Raw, long Changed, long Body)> Codecs = new();
	private static readonly List<double> Encode = new(), Ticks = new(), Ages = new();
	private static readonly List<double> CaptureSamples = new(), CodecSamples = new(), TailSamples = new();
	private static readonly int[] Changes = new int[6];
	private static readonly int[] Baselines = new int[6];
	private static long _window = Environment.TickCount64;
	private static readonly Dictionary<(int Player, ChunkKey Key), long> LastSent = new();
	private static readonly Dictionary<int, HashSet<(int, ChunkKey)>> BandChunks = new();
	private static readonly Dictionary<int, List<double>> BandIntervals = new();
	private static readonly int[] BandUpdates = new int[3];
	public static double LastEncodeMs;
	public static double CaptureMs, CodecMs, HashMs;
	private static double _capture, _codec, _hash;
	internal static double MatterCaptureWork, TerrainCaptureWork;
	/// <summary>Chunk captures, of them with the tiles read again, and encodings made, in the window.</summary>
	public static int Captures, TerrainCaptures, Encodings;
	private static string _scene = "join";
	public static string Scene {
		get => _scene;
		set {
			if (_scene == value) return;
			_scene = value; Bytes.Clear(); Codecs.Clear(); Encode.Clear(); Ticks.Clear(); Ages.Clear(); Array.Clear(Changes); Array.Clear(Baselines); _window = Environment.TickCount64;
			LastSent.Clear(); BandChunks.Clear(); BandIntervals.Clear(); Array.Clear(BandUpdates); _capture = _codec = _hash = 0;
			MatterCaptureWork = TerrainCaptureWork = 0;
			CaptureSamples.Clear(); CodecSamples.Clear(); TailSamples.Clear();
		}
	}
	public static void Clear()
	{
		ClearWire();
		long now = Environment.TickCount64;
		Server = new TrafficBudget(ServerRate, ServerRate / 10, now); Join = new TrafficBudget(4 * 1024 * 1024, 400 * 1024, now);
		Bytes.Clear(); Codecs.Clear(); Encode.Clear(); Ticks.Clear(); Ages.Clear(); Array.Clear(Changes); Array.Clear(Baselines); _window = now;
		LastSent.Clear(); BandChunks.Clear(); BandIntervals.Clear(); Array.Clear(BandUpdates); KindBytes.Clear();
		MatterCaptureWork = TerrainCaptureWork = 0;
		CaptureSamples.Clear(); CodecSamples.Clear(); TailSamples.Clear();
	}
	/// <summary>Bytes sent to each player by packet kind since the session began (0: induced tile packets); tests take differences.</summary>
	public static readonly ConcurrentDictionary<(int Player, PacketKind Kind), long> KindBytes = new();
	private static void Sent(NetworkPeer peer, int bytes, PacketKind kind, long stamp)
	{
		if (kind == PacketKind.Commit) peer.Projection.Transmitted(Environment.TickCount64);
		Bytes[peer.Guard.Sender] = Bytes.GetValueOrDefault(peer.Guard.Sender) + bytes;
		KindBytes[(peer.Guard.Sender, kind)] = KindBytes.GetValueOrDefault((peer.Guard.Sender, kind)) + bytes;
		PacketMeasured?.Invoke(stamp, peer.Guard.Sender, kind, bytes);
	}
	public static void Codec(EncodedProjection value, bool terrain, bool baseline)
	{
		string key = (terrain ? "terrain/" : "matter/") + value.Codec + (value.Compressed ? "/deflate" : "/raw");
		var old = Codecs.GetValueOrDefault(key);
		Codecs[key] = (old.Packets + 1, old.Wire + value.WireLength + 32 + Protocol.Header + NetworkSession.EnvelopeBytes,
			old.Raw + value.RawLength, old.Changed + value.Changed, old.Body + value.Data.Length);
		if (!terrain) (baseline ? Baselines : Changes)[value.Changed switch { 0 => 0, <= 32 => 1, <= 128 => 2, <= 512 => 3, <= 2048 => 4, _ => 5 }]++;
	}
	public static void Age(double ms) { if (Ages.Count < 32768) Ages.Add(ms); }
	public static void Refresh(NetworkPeer peer, ChunkKey key)
	{
		if (!RuntimeTestHooks.Multiplayer) return;
		var p = Main.player[peer.Guard.Sender];
		float dx = key.X * CellChunk.TilesPerSide + CellChunk.TilesPerSide / 2 - p.Center.X / 16, dy = key.Y * CellChunk.TilesPerSide + CellChunk.TilesPerSide / 2 - p.Center.Y / 16;
		int band = dx * dx + dy * dy <= 32 * 32 ? 0 : WorldReplication.Visible(peer).Contains(key) ? 1 : 2;
		long now = Environment.TickCount64; var id = (peer.Guard.Sender, key);
		if (!BandChunks.TryGetValue(band, out var chunks)) BandChunks[band] = chunks = new();
		chunks.Add(id); BandUpdates[band]++;
		if (LastSent.TryGetValue(id, out long before)) {
			if (!BandIntervals.TryGetValue(band, out var samples)) BandIntervals[band] = samples = new();
			if (samples.Count < 32768) samples.Add(now - before);
		}
		LastSent[id] = now;
		if (LastSent.Count > 8 * 1536) LastSent.Clear();
	}
	public override void Load()
	{
		IL_NetMessage.SendData += PatchNativeWrites;
		if (Main.dedServ) On_Main.DoUpdate += MeasureTick;
	}
	public override void Unload()
	{
		IL_NetMessage.SendData -= PatchNativeWrites;
		if (Main.dedServ) On_Main.DoUpdate -= MeasureTick;
		PacketMeasured = null;
	}
	private static void MeasureTick(On_Main.orig_DoUpdate orig, Main self, ref Microsoft.Xna.Framework.GameTime time)
	{
		LastEncodeMs = CaptureMs = CodecMs = HashMs = 0;
		long start = Stopwatch.GetTimestamp(); orig(self, ref time);
		if (!RuntimeTestHooks.Multiplayer || !Netplay.HasClients) return;
		double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		if (Ticks.Count < 4096) Ticks.Add(elapsed);
		if (Encode.Count < 4096) {
			Encode.Add(LastEncodeMs); CaptureSamples.Add(CaptureMs); CodecSamples.Add(CodecMs);
			TailSamples.Add(LastEncodeMs - CaptureMs - CodecMs);
		}
		if (elapsed > 25 && Scene != "join" && Cells.MatterSystem.World is { } world)
			RuntimeDiagnostics.Observer?.Event("slow_tick", new { scene = Scene, milliseconds = elapsed, encode = LastEncodeMs,
				step = Cells.MatterSystem.LastStepMs, events = Cells.MatterSystem.LastEventsMs, hits = Cells.MatterSystem.LastHitsMs,
				entities = Runtime.EntitySystem.LastTickMs, physics = Cells.PhysicsSystem.LastStepMs,
				flightGrid = Runtime.TWorld.Instance?.LastFlightGridMs ?? 0,
				cells = world.LastCellsMs, exchange = world.LastExchangeMs, settle = world.LastSettleMs, particles = world.LastParticlesMs });
	}
	public override void PostUpdateEverything()
	{
		if (!Main.dedServ || !RuntimeTestHooks.Multiplayer) return;
		_capture += CaptureMs; _codec += CodecMs; _hash += HashMs;
		long now = Environment.TickCount64; if (now - _window < 1000) return;
		if (Runtime.TWorld.Profile) {
			RuntimeDiagnostics.Observer?.Event("component_profile", Runtime.TWorld.ProfileMs.ToDictionary(p => p.Key, p => p.Value));
			Runtime.TWorld.ProfileMs.Clear();
		}
		RuntimeDiagnostics.Observer?.Event("traffic_window", new { scene = Scene, milliseconds = now - _window,
			activeChunks = Cells.MatterSystem.World?.LastActiveChunks ?? 0, cells = Cells.MatterSystem.World?.Chunks.Sum(c => c.Population) ?? 0,
			compactedChunks = Cells.MatterSystem.World?.Chunks.Count(c => c.IsCompacted) ?? 0,
			compressedCellBytes = Cells.MatterSystem.World?.Chunks.Sum(c => (long)c.CompactedBytes) ?? 0,
			managedBytes = GC.GetTotalMemory(false), managedCommittedBytes = GC.GetGCMemoryInfo().TotalCommittedBytes,
			gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2),
			simulationMs = Cells.MatterSystem.LastStepMs,
			bytes = Bytes.ToDictionary(p => p.Key.ToString(), p => p.Value), codecs = Codecs.ToDictionary(p => p.Key,
				p => new { packets = p.Value.Packets, wire = p.Value.Wire, raw = p.Value.Raw, changed = p.Value.Changed, body = p.Value.Body }), changedCells = Changes, baselineCells = Baselines,
			encode = Summary(Encode), tick = Summary(Ticks), age = Summary(Ages),
			encodeSamples = Encode.ToArray(), tickSamples = Ticks.ToArray(), ageSamples = Ages.ToArray(),
			captureSamples = CaptureSamples.ToArray(), codecSamples = CodecSamples.ToArray(), tailSamples = TailSamples.ToArray(),
			captureMs = _capture, codecMs = _codec, hashMs = _hash, captures = Captures, terrainCaptures = TerrainCaptures, encodings = Encodings,
			matterCaptureMs = MatterCaptureWork, terrainCaptureMs = TerrainCaptureWork,
			bands = Enumerable.Range(0, 3).Select(b => new { band = new[] { "near32", "visible", "prefetch" }[b], updates = BandUpdates[b],
				chunks = BandChunks.GetValueOrDefault(b)?.Count ?? 0, intervals = Summary(BandIntervals.GetValueOrDefault(b) ?? new()),
				intervalSamples = (BandIntervals.GetValueOrDefault(b) ?? new()).ToArray() }).ToArray(),
			queues = NetworkSession.Peers.Values.Select(p => new { player = p.Guard.Sender, pending = p.Pending.Count,
				age = p.Pending.Items.Select(q => now - q.Value.Since).DefaultIfEmpty().Max(), inFlight = p.Projection.AwaitingAck,
				chunks = p.Projection.Chunks.Count }).ToArray(), cacheBytes = WorldReplication.CacheBytes });
		Bytes.Clear(); Codecs.Clear(); Encode.Clear(); Ticks.Clear(); Ages.Clear(); Array.Clear(Changes); Array.Clear(Baselines); _window = now;
		_capture = _codec = _hash = 0; Captures = TerrainCaptures = Encodings = 0;
		MatterCaptureWork = TerrainCaptureWork = 0;
		CaptureSamples.Clear(); CodecSamples.Clear(); TailSamples.Clear();
		BandChunks.Clear(); BandIntervals.Clear(); Array.Clear(BandUpdates);
	}
	public static object Summary(IEnumerable<double> samples)
	{
		double[] a = samples.Order().ToArray();
		double P(double p) => a.Length == 0 ? 0 : a[Math.Min(a.Length - 1, (int)Math.Ceiling(p * a.Length) - 1)];
		return new { count = a.Length, p50 = P(.5), p95 = P(.95), p99 = P(.99), max = P(1) };
	}
}
