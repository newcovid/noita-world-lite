using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// A client's matter on screen: a display copy that steps the server's cell rules every update between the server's
/// snapshots (<see cref="MatterTimeline"/>), so falling sand and flowing water move every frame as in single player. The
/// copy changes nothing in the world: no tiles, liquids, items or entities, and its events are dropped. Terraria's liquid
/// it shows is its own (<see cref="DisplayLiquids"/>): each snapshot brings its chunk's levels for the same frame, and in
/// between the copy hands water over and lets pools flow out as the server does, so water landing in a pool is drawn
/// at the frame the server took it; the client's tiles get the server's levels as they arrive. The server's electrified
/// cells are laid over it at their frames (<see cref="ElectricReplica"/>).
/// </summary>
public sealed class ClientMatter : ModSystem
{
	public static MatterTimeline Timeline { get; private set; }
	/// <summary>The display copy once it has a snapshot to show; until then the renderer shows the replica.</summary>
	public static CellWorld World => _replica == NetworkSession.Replica && Timeline is { Started: true } t ? t.World : null;

	private static ReplicaWorld _replica;
	/// <summary>A matter snapshot came in (tests time its journey).</summary>
	internal static System.Action<ChunkKey, long> Arrived = null;
	private static readonly Dictionary<ChunkKey, (long Frame, CellRect Pending, uint Group, int Members)> Received = new();
	private static readonly MatterCaptureAssembly Captures = new();
	private static ChunkRect? _interest;
	/// <summary>Chunks of the batch being received whose tiles changed, with their server frame.</summary>
	private static readonly Dictionary<ChunkKey, long> ReceivedTerrain = new();
	private readonly record struct WorkerPhase(uint Revision, long Frame, CellRect Pending);
	private static readonly ConcurrentDictionary<ChunkKey, WorkerPhase> WorkerCursors = new();
	private static readonly TerrariaLiquids Tiles = new();
	private static bool _noted;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void OnWorldUnload() => Reset();

	private static void Reset()
	{
		Timeline = null;
		_replica = null;
		Received.Clear();
		ReceivedTerrain.Clear();
		WorkerCursors.Clear();
		Captures.Clear(); _interest = null;
	}

	private static MatterTimeline Ensure()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || NetworkFungalProfiles.ClientRules is not { } rules || NetworkSession.Replica is not { } replica)
			return null;
		if (_replica != replica) {
			Reset();
			_replica = replica;
			Timeline = new MatterTimeline(new CellWorld(rules, Main.maxTilesX * WorldScale.NoitaPixelsPerTile, Main.maxTilesY * WorldScale.NoitaPixelsPerTile) {
				Solids = new TileSolids(),
				Simulated = (cx, cy) => MatterSystem.InRange(cx, cy) && Runtime.OwnerCastRuntime.ShownMatter(cx, cy) == null,
				DropInWalls = true,
				// the display copy runs the cell rules as the server does, the biome modifiers' with them
				ModifiersAt = Content.World.NoitaBiomeModifiers.CellRules,
				Cameras = MatterSystem.Cameras,
				MadeColour = MatterSystem.MadeColour,
			}, new DisplayLiquids((tx, ty) => (Tiles.LiquidAt(tx, ty, out byte amount), amount), Tiles.Sealed, Tiles.WaterPassage, Tiles.LiquidPassage));
			Timeline.CurrentWorkerBasis = (key, revision) =>
				ReferenceEquals(replica, NetworkSession.Replica) && replica.Get(key)?.Revision == revision;
			// the server's electrified cells are laid over the copy (ElectricReplica); Terraria's water they run in is the client's tiles'
			Timeline.World.Electricity.HostLiquid = ElectricReplica.HostLiquid;
			// each step has the shown bodies' pixels as walls, as the server's step; its grid particles end where the
			// server's do (the server's view about each player)
			CellWorld copy = Timeline.World;
			copy.ParticleView = MatterSystem.ServerParticleView;
			copy.Particles.CosmeticCount = CosmeticReplica.ClientParticles.CountInPool;
			Timeline.BeforeStep = () => EntityReplica.StampBodies(copy);
			Timeline.AfterStep = EntityReplica.UnstampBodies;
			ElectricReplica.Clear();
			if (!_noted) {
				_noted = true;
				NoitaWorldMod.Instance?.Logger.Warn("ClientMatter [state]: fire appearance age and finite gas remaining moves are authoritative; other cell ages and colour origin " +
					"remain locally estimated.");
			}
		}
		return Timeline;
	}

	internal static bool InstallFungalRules(NoitaMaterials rules, long afterFrame)
	{
		if (_replica != NetworkSession.Replica || Timeline == null) return false;
		if (afterFrame < 0) {
			Timeline.InstallFungalBootstrap(rules);
			return false;
		}
		bool late = Timeline.ScheduleFungalRules(afterFrame, rules);
		if (late) Captures.Clear();
		return late;
	}

	/// <summary>A matter packet of the batch being received: its server frame and pending cells, used when the batch commits.</summary>
	internal static void Matter(ChunkKey key, long frame, CellRect pending, uint group, int members)
	{
		if (Ensure() != null) {
			Received[key] = (frame, pending, group, members);
			Arrived?.Invoke(key, frame);
		}
	}

	internal static void Interest(ChunkRect rect)
	{
		Ensure();
		if (_interest != rect) { Captures.Clear(); _interest = rect; }
	}

	internal static bool CanShow(MatterClearance clearance) => clearance == null ||
		_interest is { } interest && Timeline?.HasApplied(clearance, interest) == true;

	internal static bool HasDisplayedGeometry(int x, int y)
	{
		if (World is not { } world || !world.InBounds(x, y) || _interest is not { } interest)
			return false;
		var key = new ChunkKey((ushort)(x >> CellChunk.Bits), (ushort)(y >> CellChunk.Bits));
		return interest.Contains(key) && _replica.Get(key) is { Revision: > 0 } && Timeline.HasAppliedChunk(key);
	}

	internal static bool TryCastPage(ChunkKey key, long frame, out CellWorld display, out byte[] levels)
	{
		display = World;
		levels = null;
		if (display == null || display.Frame > frame || _interest is not { } interest || !interest.Contains(key) ||
			!Timeline.HasAppliedChunk(key)) return false;
		levels = Timeline.Liquids?.Capture(key);
		return levels != null;
	}

	internal static bool CanRevealFungalCue(long cutover) =>
		World != null && Timeline.HasFungalView(cutover, ClientTerrainView.VisibleRegion(), _replica.Chunks);

	/// <summary>A terrain packet of the batch being received: its chunk's tiles (and their liquid) as of the server frame.</summary>
	internal static void Terrain(ChunkKey key, long frame)
	{
		if (Ensure() != null)
			ReceivedTerrain[key] = frame;
	}

	/// <summary>The host liquid levels of a chunk's tiles as the server captured them (<see cref="DisplayLiquids.ChunkBytes"/>).</summary>
	internal static byte[] Levels(TerrainProjection terrain)
	{
		var levels = new byte[DisplayLiquids.ChunkBytes];
		for (int n = 0; n < CellChunk.TileCount; n++) {
			TileProjection t = terrain[n];
			if (t.Liquid == 0)
				continue;
			levels[n * 2] = (byte)(t.LiquidKind + 1);
			levels[n * 2 + 1] = t.Liquid;
		}
		return levels;
	}

	/// <summary>A batch committed: its chunks' snapshots go to the display copy, forgotten chunks leave it, changed ground refreshes its walls.</summary>
	internal static void Committed(ReplicaWorld replica)
	{
		Runtime.OwnerCastRuntime.World?.Matter.Observe(replica);
		if (Ensure() is not { } timeline) {
			Received.Clear();
			ReceivedTerrain.Clear();
			return;
		}
		foreach (var key in replica.Changed) {
			timeline.ForgetWorkerPhase(key);
			WorkerCursors.TryRemove(key, out _);
		}
		// a chunk's cells and tiles are captured together: its cells' snapshot carries the levels the tiles had then, and
		// tiles sent alone are levels for their frame
		foreach (var (key, (frame, pending, group, members)) in Received)
			if (replica.Get(key) is { } chunk) {
				var snapshot = new MatterTimeline.Snapshot(frame, key, chunk.Matter, pending, Levels(chunk.Terrain));
				if (group == 0) timeline.Receive(frame, key, snapshot.Matter, pending, snapshot.Levels);
				else {
					var complete = Captures.Add(group, members, snapshot);
					if (complete.Count > 0) timeline.ReceiveCapture(complete);
				}
			}
		foreach (var (key, frame) in ReceivedTerrain)
			if (!Received.ContainsKey(key) && replica.Get(key) is { } chunk)
				timeline.Receive(frame, key, null, CellRect.None, Levels(chunk.Terrain));
		Received.Clear();
		ReceivedTerrain.Clear();
		foreach (ChunkKey key in replica.Forgotten) {
			timeline.Forget(key);
			WorkerCursors.TryRemove(key, out _);
		}
		const int pad = BuildingProtection.BorderTiles * WorldScale.NoitaPixelsPerTile;
		foreach (ChunkKey key in replica.TerrainChanged) {
			int x = key.X << CellChunk.Bits, y = key.Y << CellChunk.Bits;
			timeline.World.RefreshSolids(x - pad, y - pad, x + CellChunk.Mask + pad, y + CellChunk.Mask + pad);
		}
	}

	/// <summary>What the server's step went by on a frame (its cameras and random pick), for the copy to step that frame by.</summary>
	internal static void Facts(long frame, MatterTimeline.FrameFacts facts) => Ensure()?.ReceiveFacts(frame, facts);

	internal static void WorkerCursor(ChunkKey key, uint revision, long frame, CellRect pending)
	{
		if (Ensure() is not { } timeline || _interest is not { } interest || !interest.Contains(key) ||
			_replica.Get(key) is not { } basis || basis.Revision != revision || frame <= basis.Frame ||
			WorkerCursors.TryGetValue(key, out var previous) && previous.Revision == revision && frame <= previous.Frame)
			return;
		WorkerCursors[key] = new(revision, frame, pending);
		// A late phase can still be the most recent official seed for a new dry prediction page.
		if (frame >= timeline.World.Frame)
			timeline.ReceiveWorkerPhase(frame, key, revision, basis.Frame, basis.Matter, pending, Levels(basis.Terrain));
	}

	internal static bool TryWorkerPhase(ChunkKey key, uint revision, long through, out CellRect pending, out long frame)
	{
		pending = default; frame = -1;
		if (!WorkerCursors.TryGetValue(key, out var phase) || phase.Revision != revision || phase.Frame > through) return false;
		pending = phase.Pending; frame = phase.Frame;
		return true;
	}

	/// <summary>The server's matter frame as of a batch it sent, changes or none.</summary>
	internal static void Clock(long frame) => Ensure()?.Heartbeat(frame);

	/// <summary>A batch that did not commit: its snapshots are not the client's.</summary>
	internal static void Aborted()
	{
		Received.Clear();
		ReceivedTerrain.Clear();
	}

	internal static void DropProjectionBaseline()
	{
		Captures.Clear();
		WorkerCursors.Clear();
		Timeline?.DropProjectionBaseline();
	}

	/// <summary>
	/// Terraria's liquid in tile (tx, ty) as the client shows it: the display copy's once it has started (the client's tile
	/// otherwise); kind 1 water … 4 shimmer, 0 none.
	/// </summary>
	public static byte ShownLiquid(int tx, int ty, out byte amount)
	{
		if (Runtime.OwnerCastRuntime.ShownMatter(tx >> CellChunk.TileSideBits, ty >> CellChunk.TileSideBits)?.Liquids is { } local)
			return local.LiquidAt(tx, ty, out amount);
		if (_replica == NetworkSession.Replica && Timeline is { Started: true, Liquids: { } shown })
			return shown.LiquidAt(tx, ty, out amount);
		return Tiles.LiquidAt(tx, ty, out amount);
	}

	public override void PostUpdateEverything()
	{
		if (Ensure() is not { } timeline)
			return;
		MatterSystem.Focus();
		CellWorld world = timeline.World;
		// Cosmetic audio follows the same local cells that are presented. Gameplay events from this copy remain ignored.
		bool measureAudio = NativeAudioSystem.Ready;
		world.TrackChemicalSound = world.TrackGrainSound = world.TrackLiquidFlowSound = world.TrackFireSound = measureAudio;
		if (measureAudio)
			NativeAudioSystem.PrepareMatterSounds(world);
		long steps = timeline.Steps;
		timeline.Tick(measureAudio ? static stepped => NativeAudioSystem.SampleMatterSounds(stepped) : null);
		if (timeline.Started) {
			ElectricReplica.Apply(world);
			if (measureAudio) {
				if (timeline.Steps == steps)
					NativeAudioSystem.SampleMatterSounds(world, stepped: false);
				NativeAudioSystem.SendMatterSounds(world);
			}
		}
	}
}
