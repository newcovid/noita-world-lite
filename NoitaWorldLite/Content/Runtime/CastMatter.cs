using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Material workers shared by the owner's casts. Only contacted pages are hydrated. The replicated
/// arrays remain immutable and a change to a host liquid stays inside this world's liquid host.</summary>
internal sealed partial class CastMatter
{
	private sealed record PageBasis(ChunkProjection Sample, MatterProjection Matter, byte[] Levels, CellRect Pending, long Frame, bool Shown);
	private readonly Dictionary<ChunkKey, PageBasis> _pages = new();
	private readonly Dictionary<ChunkKey, HashSet<CastEventKey>> _changes = new();
	private readonly HashSet<uint> _openInputs = new();
	private readonly Dictionary<ChunkKey, long> _lastRead = new();
	private readonly List<ChunkKey> _release = new();
	private readonly List<(int, int, int, int)> _simulationRanges = new();
	private readonly HashSet<ChunkKey> _hintedFrontiers = new();
	private readonly ChunkKey[] _frontierHints = new ChunkKey[WorldReplication.MatterFrontiersPerHint];
	private int _frontierCursor;
	private Dictionary<CastEventKey, PredictionTerrainUnavailableException> _missingMembers;
	private readonly HashSet<CastInputKey> _tracked = new(), _liveInputs = new();
	private readonly Dictionary<(int X, int Y), CellCastSource> _volumes = new();
	private readonly ConcurrentQueue<(ChunkKey Page, bool Forgotten)> _observations = new();
	private readonly ConcurrentDictionary<ChunkKey, WorkerWrites> _workerChanges = new();
	private sealed class WorkerWrites
	{
		internal readonly CellCastCollector Collected = new();
		internal readonly HashSet<CastEventKey> Events = new();
	}
	private readonly OwnerSpellWorld _owner;
	private uint _through;
	private long _clockOffset;
	private CellWorld.WorkerClock _clockSample;
	private bool _clockPending, _advancingCells;
	private CellWorld.WorkerClock _cameraCheckpoint;
	private CellWorld.WorkerCameraSchedule _cameraSchedule;
	private bool HasMaterialWork => _changes.Count != 0 || Cells.Particles.Count != 0 || Cells.Electricity.Count != 0 || Cells.Electricity.RegionCount != 0;
	private bool _hydrating;
	internal readonly CellWorld Cells;
	private readonly DisplayLiquids _liquids;
	private readonly TerrariaLiquids _host = new();

	internal CastMatter(OwnerSpellWorld owner, NoitaMaterials rules, long frame)
	{
		_owner = owner;
		_clockOffset = frame - (long)Main.GameUpdateCount;
		_liquids = new(ReadLiquid, _host.Sealed, _host.WaterPassage, _host.LiquidPassage);
		Cells = new(rules, Main.maxTilesX * WorldScale.NoitaPixelsPerTile, Main.maxTilesY * WorldScale.NoitaPixelsPerTile) {
			Solids = new TileSolids(), Liquids = _liquids, Tiles = new TerrariaTiles(), DropInWalls = true, ExternalTemperatureReact = HostTemperature.React,
			MadeColour = MatterSystem.MadeColour, ModifiersAt = Content.World.NoitaBiomeModifiers.CellRules,
			RecolourSolid = Content.World.NoitaTileData.Recolour, BodyStainable = BodyStains.Stainable, BodyStainableInBox = BodyStains.HasAnyInBox, ScorchBody = BodyStains.Scorch,
			ParticleView = MatterSystem.ServerParticleView, Simulated = AdvancesOwnedPage, DirectBurnExplosion = MatterSystem.Explode,
		};
		Cells.ApplyWorkerEvent = request => {
			try { MatterSystem.Handle(request); }
			catch (PredictionTerrainUnavailableException missing) {
				missing.Phase ??= request.Kind == CellEventKind.SpawnEntity ? "worker spawn" : "worker explosion";
				if ((missing.Causes ?? request.CastSource) is { } causes)
					foreach (var cause in causes) (_missingMembers ??= new()).TryAdd(cause, missing);
			}
		};
		Cells.RollBurningBirth = () => owner.RollEngine15();
		Cells.QueueConnectedFireConversion = (x, y, from, to, worker) => MaterialBodyConversions.QueueIgnition(owner, x, y, from, to, worker);
		Cells.SetFrame(frame);
		Cells.Electricity.EverythingConductive = Content.World.NoitaBiomeModifiers.Conductive;
		Cells.Electricity.BodyAt = (x, y) => Cells.RigidAt(x, y)?.Material ?? ElectricBodies.At(x, y);
		Cells.Electricity.PrivateCharges = new() {
			Baseline = (int x, int y, out int source) => {
				source = 0;
				return ClientMatter.World?.Electricity.StampAt(x, y, out source) ?? Electricity.Never;
			},
			Observed = cause => {
				if (TerrainPrediction.Simulating && (CastEvents.Current ?? CellCastOrigin.Current?.First) is { } reader && reader != cause)
					OwnerCastReconciliation.ReadFrom(cause, reader);
			}
		};
		Cells.FollowEmptyWorker = c => HasPage(c.CX, c.CY) && InSimulationRange(c.CX, c.CY) && EmptyWorker(c);
		Cells.RankRemoteCamera = (cx, cy) => {
			if (cx is < 0 or > ushort.MaxValue || cy is < 0 or > ushort.MaxValue ||
				NetworkSession.Replica?.Get(new((ushort)cx,(ushort)cy)) is not { Revision: > 0 } sample) return false;
			for(int i=0;i<CellChunk.TileCount;i++) if (sample.Terrain[i].Liquid != 0) return false;
			return true;
		};
		Cells.MissingWorkerPage = (c,error) => {
			if (error is not PredictionTerrainUnavailableException missing) return false;
			missing.Phase ??= "cell worker";
			Diagnostics.RuntimeTestHooks.CastWorkerPageMissed?.Invoke(c, missing, Cells.Frame);
			if (missing.Causes is { } known) {
				foreach (var cause in known) (_missingMembers ??= new()).TryAdd(cause, missing);
			}
			else if (_changes.TryGetValue(new((ushort)c.CX, (ushort)c.CY), out var writes)) {
				// A host-level read without a current cell can invalidate this worker's writes.
				foreach (var cause in writes) (_missingMembers ??= new()).TryAdd(cause, missing);
			}
			return true;
		};
		Cells.Particles.CosmeticCount = owner.Particles.CountInPool;
		Cells.Particles.FlightRegion = InSimulationRange;
		Cells.Particles.HandoffMissingPage = (flight, error) => {
			if (error is not PredictionTerrainUnavailableException missing) return false;
			missing.Phase ??= "real particle flight";
			// The walk can cross other, independently ready flights in this same pass. Switch only the
			// missing flight to its formal stream, after the pool has finished iterating.
			if (flight.CastBirth is { } birth) (_missingMembers ??= new()).TryAdd(birth.Key, missing);
			return true;
		};
		Cells.HandoffMissingLanding = (cell, error) => {
			if (error is not PredictionTerrainUnavailableException missing) return false;
			missing.Phase ??= "material landing";
			if (Cells.ActiveSources(cell.CastSource ?? missing.Causes) is { } causes)
				foreach (var cause in causes) (_missingMembers ??= new()).TryAdd(cause, missing);
			return true;
		};
		Cells.LoadPage = Load;
		Cells.MissingWorkerSeed = (x, y) => new PredictionTerrainUnavailableException(x * CellChunk.TilesPerSide, y * CellChunk.TilesPerSide, workerPhase: true);
		Cells.CastPageWrite = WrotePage;
		Cells.SkipInPageCastSwapReports = true;
		Cells.CooperativeGasTransport = CastOwnerGround.IsClient;
		if (Cells.CooperativeGasTransport) Cells.GasNeighbourPending = GasNeighbourPending;
		_liquids.VolumeChanged = (tx, ty) => {
			if (!_hydrating && Cells.ActiveSources(CellCastOrigin.Current) is { } source) {
				_volumes[(tx, ty)] = CellCastSource.Join(_volumes.GetValueOrDefault((tx, ty)), source);
				Change(tx * WorldScale.NoitaPixelsPerTile, ty * WorldScale.NoitaPixelsPerTile, source);
			}
		};
		Cells.Cameras = () => Facts(Cells.Frame, out var f) ? f.Cameras : MatterSystem.Cameras();
		Cells.RandomForcedOn = (long frame, out int cx, out int cy) => {
			bool known = Facts(frame, out var f);
			(cx, cy) = known ? (f.PickX, f.PickY) : (-1, -1);
			return known;
		};
	}

	private static bool Facts(long frame, out MatterTimeline.FrameFacts facts)
	{
		facts = default;
		return ClientMatter.Timeline != null && ClientMatter.Timeline.TryFacts(frame, out facts);
	}

	internal void SampleClock(long frame, System.IO.BinaryReader reader)
	{
		var sample = reader.ReadBoolean() ? CellWorld.ReadWorkerClock(reader) : null;
		if (_clockSample != null && (sample?.Frame ?? -1) < _clockSample.Frame) return;
		_clockSample = sample;
		_clockPending = _clockSample != null;
		if (HasMaterialWork || _owner.UsesMaterialClock) return;
		_clockOffset = frame - (long)Main.GameUpdateCount;
		if (_clockPending) {
			Cells.InstallClock(_clockSample);
			_clockPending = false;
		}
		Cells.AdvanceIdleClock(frame);
	}

	internal void ObserveProbeClock(CellWorld.WorkerClock sample, long target)
	{
		if (sample == null || sample.Frame > target || sample.Frame <= (_clockSample?.Frame ?? -1)) return;
		_clockSample = sample;
		_clockPending = true;
	}

	// Wand input runs under the preceding update number. The first projectile pass reads
	// the completed grid, then PostUpdateTime advances it under the next update number.
	internal bool AlignBeforeInput(long target)
	{
		if (target < 0 || _clockSample == null || HasMaterialWork || _owner.UsesMaterialClock)
			return false;
		if (target < _clockSample.Frame) return false;
		bool restore = _clockPending || target < Cells.Frame;
		long replay = target - (restore ? _clockSample.Frame : Cells.Frame);
		if (replay > CastTimeClaim.MaxAge + CastTimeClaim.MaxLag) return false;
		if (restore) {
			Cells.InstallClock(_clockSample);
			_clockPending = false;
		}
		Cells.AdvanceIdleClock(target);
		TerrainPrediction.EndMaterialPhase(Cells.Frame);
		_clockOffset = target - (long)Main.GameUpdateCount;
		return true;
	}

	internal object ClockObservation() => new {
		clockSample = _clockSample?.Frame, clockPending = _clockPending, liveEntities = _owner.UsesMaterialClock,
		ownedPages = _changes.Count, activePages = Cells.Active.Count,
		pendingPages = _changes.Keys.Count(page => Cells.ResidentChunk(page.X, page.Y)?.HasNext == true),
		flights = Cells.Particles.Count, electricity = Cells.Electricity.Count, electricRegions = Cells.Electricity.RegionCount,
	};

	internal object PageObservation(int x, int y)
	{
		var key = new ChunkKey((ushort)(x >> CellChunk.Bits), (ushort)(y >> CellChunk.Bits));
		var baseline = _pages.GetValueOrDefault(key);
		var committed = NetworkSession.Replica?.Get(key);
		var display = ClientMatter.World;
		int index = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
		return new { grid = Cells.Frame, owned = _changes.ContainsKey(key), baseline = baseline?.Frame, fromDisplay = baseline?.Shown,
			baselineMaterial = baseline?.Matter.Mat[index],
			committed = committed?.Frame,
			committedMaterial = committed?.Matter.Mat[index], display = display?.Frame, displayApplied = ClientMatter.Timeline?.AppliedThrough(key),
			displayMaterial = display?.ResidentChunk(key.X, key.Y)?.ReadMaterial(index) };
	}

	private void WrotePage(int cx, int cy, CellCastSource source)
	{
		if (!_hydrating) {
			_ = CastEvents.Current; // A component that only writes material still owns this callback's outputs.
			Change(new((ushort)cx, (ushort)cy), source);
		}
	}

	internal bool HasPage(int cx, int cy) => cx is >= 0 and <= ushort.MaxValue && cy is >= 0 and <= ushort.MaxValue &&
		_pages.ContainsKey(new((ushort)cx, (ushort)cy));
	internal bool Owns(int cx, int cy) => cx is >= 0 and <= ushort.MaxValue && cy is >= 0 and <= ushort.MaxValue &&
		_changes.ContainsKey(new((ushort)cx, (ushort)cy));

	private bool InSimulationRange(int cx, int cy) => MatterSystem.InRange(_simulationRanges, cx, cy);
	private bool AdvancesOwnedPage(int cx, int cy) => Owns(cx, cy) && InSimulationRange(cx, cy);
	private void Change(int cellX, int cellY, CellCastSource source) =>
		Change(new((ushort)(cellX >> CellChunk.Bits), (ushort)(cellY >> CellChunk.Bits)), source);

	private void Change(ChunkKey page, CellCastSource source)
	{
		if (!Program.IsMainThread) {
			var writes = _workerChanges.GetOrAdd(page, static _ => new());
			lock (writes) writes.Collected.Add(source, writes.Events);
			return;
		}
		if (!_changes.TryGetValue(page, out var events)) _changes.Add(page, events = new());
		var receipts = PageReceipts(page);
		(receipts.Seen ??= new()).Add(source, events, _tracked, receipts.NewWrites);
	}

	// Each entry stands for all writes made by that source in this worker page.
	// No workers are running after CellWorld.Step has returned to the game thread.
	private void FinishWorkerChanges()
	{
		if (_workerChanges.IsEmpty) return;
		foreach (var (page, writes) in _workerChanges) {
			if (!_changes.TryGetValue(page, out var events)) _changes.Add(page, events = new());
			var receipts = PageReceipts(page);
			foreach (var key in writes.Events) if (events.Add(key)) { _tracked.Add(key.Cast); receipts.NewWrites.Add(key); }
		}
		_workerChanges.Clear();
	}

	internal bool Tracking(CastInputKey input) => _tracked.Contains(input);

	internal void Lifetime(uint input, bool open)
	{
		if (open) _openInputs.Add(input);
		else _openInputs.Remove(input);
	}

	internal void Advance(uint through) => _through = Math.Max(_through, through);
	private bool Closed(CastInputKey key) => key.Input <= _through && !_openInputs.Contains(key.Input) &&
		(!CastOwnerGround.HasLocal(key) || OwnerCastReconciliation.Closed(key));

	internal void Reject(CastInputKey key)
	{
		Cells.Particles.Cancel(key);
		Cells.Electricity.Cancel(key);
		var causes = new HashSet<CastEventKey>();
		foreach (var events in _changes.Values) foreach (var cause in events) if (cause.Cast == key) causes.Add(cause);
		foreach (var ledger in _receipts.Values)
			if (ledger.ReleasedWrites?.TryGetValue(key, out var writes) == true) causes.UnionWith(writes);
		RejectEvents(causes);
		foreach (var ledger in _receipts.Values) ledger.Drop(key);
	}

	private static bool OverlapsSet(HashSet<CastEventKey> smallOrLarge, IReadOnlySet<CastEventKey> other)
	{
		if (smallOrLarge.Count == 0 || other.Count == 0) return false;
		if (smallOrLarge.Count <= other.Count) {
			foreach (var k in smallOrLarge)
				if (other.Contains(k)) return true;
			return false;
		}
		foreach (var k in other)
			if (smallOrLarge.Contains(k)) return true;
		return false;
	}

	internal void RejectEvent(CastEventKey key) => RejectEvents(new HashSet<CastEventKey> { key });
	internal void RejectEvents(IReadOnlySet<CastEventKey> rejected)
	{
		if (rejected.Count == 0) return;
		MatterSystem.RejectReactions(Cells, rejected);
		Cells.Particles.Cancel(null, rejected);
		Cells.Electricity.Cancel(null, rejected);
		bool before = _hydrating;
		_hydrating = true;
		CellCastSource selected = null;
		bool selectedBuilt = false;
		try {
			foreach (var (page, causes) in _changes) {
				var ledger = PageReceipts(page);
				if (!OverlapsSet(causes, rejected) && !ledger.HasReleased(rejected)) continue;
				causes.RemoveWhere(key => {
					if (!rejected.Contains(key)) return false;
					if (ledger.Inputs.TryGetValue(key.Cast, out var input)) input.Unproven?.Remove(key);
					return true;
				});
				ledger.RejectReleased(rejected);
				ledger.Seen = null;
				if (causes.Count == 0 || NetworkSession.Replica.Get(page) is not { Revision: > 0 } sample) { Forget(page); continue; }
				if (!selectedBuilt) { selected = Cells.SnapshotSelection(rejected); selectedBuilt = true; }
				var m = sample.Matter;
				Cells.RestoreSnapshot(page.X, page.Y, m.Mat, m.Flags, m.Heat, m.Fall, m.Vx, m.Rest, sample.Pending, selected,
					sample.Frame, m.Stain, m.CellPhase, m.Made, m.Fragments,
					sprites: m.GroundSprites, liquidFallAges: m.LiquidFallAges, verticalSpeeds: m.VerticalSpeeds);
				foreach (var (tile, source) in _volumes) {
					if (tile.X >> CellChunk.TileSideBits != page.X || tile.Y >> CellChunk.TileSideBits != page.Y || !source.Intersects(rejected)) continue;
					var t = sample.Terrain[(tile.Y & CellChunk.TileSideMask) * CellChunk.TilesPerSide + (tile.X & CellChunk.TileSideMask)];
					_liquids.SetLiquid(tile.X, tile.Y, (byte)(t.LiquidKind + 1), t.Liquid); _volumes.Remove(tile);
				}
			}
		}
		finally { _hydrating = before; }
	}

	private void Forget(ChunkKey page)
	{
		_changes.Remove(page); _pages.Remove(page); _lastRead.Remove(page);
		_hintedFrontiers.Remove(page);
		if (_receipts.TryGetValue(page, out var ledger)) ledger.ForgetLocal();
		Cells.Forget(page.X, page.Y); _liquids.Forget(page);
		if (_volumes.Count == 0) return;
		foreach (var tile in _volumes.Keys)
			if (tile.X >> CellChunk.TileSideBits == page.X && tile.Y >> CellChunk.TileSideBits == page.Y) _volumes.Remove(tile);
	}

	// The normal replica carries the actual bytes. A receipt can lead or trail that replica.
	// Keep drawing the current worker until the delayed view has also consumed the proven capture.
	private void Reconcile()
	{
		var replica = NetworkSession.Replica;
		if (replica == null) return;
		while (_observations.TryDequeue(out var notice)) Observe(notice.Page, notice.Forgotten, replica);
		if (_changes.Count == 0 && _tracked.Count == 0) return;
		_liveInputs.Clear();
		try {
			foreach (var (page, ledger) in _receipts) {
				var sample = replica.Get(page);
				var events = _changes.GetValueOrDefault(page);
				long shown = ClientMatter.Timeline?.AppliedThrough(page) ?? -1;
				ReconcilePage(page, ledger, events, sample, shown);
				if (events != null && (events.Count == 0 || sample is not {Revision: > 0})) Forget(page);
				if (ledger.Inputs.Count == 0 && !_changes.ContainsKey(page)) _receipts.Remove(page);
			}
		}
		finally { _closingSources.Clear(); }
		foreach (var key in _tracked) if (Closed(key) && !_liveInputs.Contains(key)) {
			Cells.RetireCast(key);
			foreach (var ledger in _receipts.Values) ledger.ReleasedWrites?.Remove(key);
			CastMatterDelivery.Displayed(key);
			_tracked.Remove(key);
		}
	}

	internal void Observe(ReplicaWorld replica)
	{
		foreach (var page in replica.Forgotten) Publish(page, true);
		foreach (var page in replica.Changed) Publish(page, false);
		void Publish(ChunkKey page, bool forgotten) {
			if (Program.IsMainThread) Observe(page, forgotten, replica);
			else _observations.Enqueue((page, forgotten));
		}
	}

	private void Observe(ChunkKey page, bool forgotten, ReplicaWorld replica)
	{
		if (forgotten || _pages.TryGetValue(page, out var previous) && !_changes.ContainsKey(page) &&
			!ReferenceEquals(previous.Sample, replica.Get(page))) Forget(page);
	}
	internal bool RayWouldBeOpen(Core.Cells.CellWorld.MatterRayRead read)
	{
		var page = new ChunkKey((ushort)(read.X >> CellChunk.Bits), (ushort)(read.Y >> CellChunk.Bits));
		if (!_pages.TryGetValue(page, out var basis)) return false;
		int index = (read.Y & CellChunk.Mask) * CellChunk.Size + (read.X & CellChunk.Mask);
		return !Cells.MayBlockRay(basis.Matter.Mat[index], read.Kind);
	}

	private ChunkProjection Baseline(ChunkKey key)
	{
		if (NetworkSession.Replica?.Get(key) is { Revision: > 0 } sample) return sample;
		int x = key.X * CellChunk.TilesPerSide, y = key.Y * CellChunk.TilesPerSide;
		TerrainPrediction.ReadCollision(x, y, out _);
		throw new PredictionTerrainUnavailableException(x, y);
	}

	private (byte, byte) ReadLiquid(int tx, int ty)
	{
		if (!WorldGen.InWorld(tx, ty)) return default;
		var key = new ChunkKey((ushort)(tx >> CellChunk.TileSideBits), (ushort)(ty >> CellChunk.TileSideBits));
		int index = LiquidIndex(tx, ty);
		if (_pages.TryGetValue(key, out var known)) return (known.Levels[index], known.Levels[index + 1]);
		var tile = Baseline(key).Terrain[index / 2];
		return tile.Liquid == 0 ? default : ((byte)(tile.LiquidKind + 1), tile.Liquid);
	}

	private static int LiquidIndex(int tx, int ty) =>
		2 * ((ty & CellChunk.TileSideMask) * CellChunk.TilesPerSide + (tx & CellChunk.TileSideMask));

	internal bool TryPressPage(ChunkKey key, out MatterTimeline.Snapshot snapshot)
	{
		snapshot = default;
		if (NetworkSession.Replica?.Get(key) is not { Revision: > 0 }) return false;
		var basis = _pages.GetValueOrDefault(key) ?? CaptureBasis(key);
		var chunk = Cells.ResidentChunk(key.X, key.Y);
		if (chunk != null) {
			var matter = chunk.Population > 0 ? MatterProjection.Of(chunk, Cells.M) : MatterProjection.Air;
			snapshot = new(Cells.Frame, key, matter, chunk.Pending, _liquids.Capture(key) ?? basis.Levels);
		} else {
			snapshot = new(basis.Frame, key, basis.Matter, basis.Pending, basis.Levels);
		}
		return true;
	}

	private PageBasis CaptureBasis(ChunkKey key)
	{
		var sample = Baseline(key);
		bool dry = sample.Matter.Empty && Dry(sample.Terrain);
		long formalFrame = sample.Frame;
		var formalPending = sample.Pending;
		if (dry && ClientMatter.TryWorkerPhase(key, sample.Revision, Cells.Frame, out var phase, out long phaseFrame)) {
			formalFrame = phaseFrame;
			formalPending = phase;
		}
		// The display already advances known background matter and host liquid between captures.
		// A local cast forks the page shown to the player, including those completed updates.
		if (ClientMatter.TryCastPage(key, Cells.Frame, out var display, out var levels)) {
			var chunk = display.ResidentChunk(key.X, key.Y);
			var matter = chunk is { Population: > 0 } ? MatterProjection.Of(chunk, display.M) : MatterProjection.Air;
			// One empty pass consumes at most one draw per row. The display may have assigned
			// its own cursor while skipping updates, so its frame alone cannot validate a dry seed.
			if (dry && matter.Empty && formalFrame <= Cells.Frame && levels.AsSpan().IndexOfAnyExcept((byte)0) < 0) {
				bool preferFormal = display.Frame < formalFrame;
				if (!preferFormal && formalPending.WorkerSeed is uint formalSeed) {
					uint maxDraws = (uint)Math.Min(uint.MaxValue, (display.Frame - formalFrame) * CellChunk.Size);
					preferFormal = chunk?.WorkerSeed is not uint displaySeed ||
						!chunk.HasThawableCarriers && !NoitaRandom.EngineContinues(formalSeed, displaySeed, maxDraws);
				}
				if (preferFormal) {
					Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_matter_dry_basis", new { key.X, key.Y, display = display.Frame,
						formal = formalFrame, grid = Cells.Frame, before = chunk?.WorkerSeed, after = formalPending.WorkerSeed });
					return new(sample, matter, levels, formalPending, formalFrame, true);
				}
			}
			return new(sample, matter, levels, chunk?.Pending ?? sample.Pending, display.Frame, true);
		}
		return new(sample, sample.Matter, ClientMatter.Levels(sample.Terrain), formalPending, formalFrame, false);
	}

	private static bool Dry(TerrainProjection terrain)
	{
		for (int i = 0; i < CellChunk.TileCount; i++)
			if (terrain[i].Liquid != 0) return false;
		return true;
	}

	private bool EmptyWorker(CellChunk chunk) => chunk.Population == 0 && !chunk.HasHostLiquid() &&
		!chunk.HasThawableCarriers && (Cells.RigidCells?.Count is not > 0 ||
			Cells.RigidWorkerChunks?.Contains((chunk.CX, chunk.CY)) == false);

	private void AdvanceDryPhase(ChunkKey key, PageBasis basis)
	{
		if (_clockSample is not { Worker: 0 } checkpoint || !basis.Matter.Empty || !basis.Sample.Matter.Empty ||
			!Dry(basis.Sample.Terrain) || Cells.ResidentChunk(key.X, key.Y) is not { } chunk || !EmptyWorker(chunk))
			return;

		// This page has never been advanced by the private world. Start at its most recent
		// formal dry cursor and advance scheduled empty scans before its first real visit.
		long through = Cells.Frame - (_advancingCells ? 1 : 0);
		long frame = basis.Sample.Frame;
		var pending = basis.Sample.Pending;
		if (ClientMatter.TryWorkerPhase(key, basis.Sample.Revision, through, out var phase, out long phaseFrame)) {
			pending = phase;
			frame = phaseFrame;
		}
		// The allocator can retire an idle worker at a cleanup boundary. Its last
		// cursor alone cannot tell us whether it will still own the same stream.
		if (!pending.IsEmpty || pending.WorkerSeed is not uint seed || frame < 0 || through <= frame ||
			frame / CellWorld.EmptyCleanupPeriod != through / CellWorld.EmptyCleanupPeriod)
			return;

		if (!ReferenceEquals(checkpoint, _cameraCheckpoint)) {
			_cameraCheckpoint = checkpoint;
			_cameraSchedule = new(checkpoint);
		}
		IReadOnlyList<(int X, int Y)> local = null;
		int visits = 0, withoutFacts = 0;
		for (long step = frame + 1; step <= through; step++) {
			bool known = Facts(step, out var facts);
			var cameras = known ? facts.Cameras : local ??= MatterSystem.Cameras();
			if (!known && cameras.Count != checkpoint.Cameras.Length) return;
			bool selected = known && facts.PickX == key.X && facts.PickY == key.Y;
			for (int i = 0; !selected && i < cameras.Count; i++) {
				var (x, y) = cameras[i];
				if (!_cameraSchedule.TryPick(i, x, y, step, out var page)) return;
				selected = page == (key.X, key.Y);
			}
			if (!selected) continue;
			visits++;
			if (!known) withoutFacts++;
		}
		if (visits == 0) return;
		uint next = CellUpdater.AdvanceEmptyRows(seed, visits * CellChunk.Size);
		byte count = (byte)((pending.Count + visits) % CellUpdater.FullEvery);
		var before = chunk.WorkerSeed;
		chunk.SetPending(pending with { Count = count, WorkerSeed = next });
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_matter_dry_replay", new { key.X, key.Y, frame, through,
			visits, withoutFacts, before, seed, after = next });
	}

	internal void RefreshBackgroundReads()
	{
		if (ClientMatter.World is not { } display || display.Frame > Cells.Frame) return;
		_release.Clear();
		foreach (var (key, basis) in _pages) {
			if (basis.Frame >= display.Frame || _changes.ContainsKey(key)) continue;
			var chunk = display.ResidentChunk(key.X, key.Y);
			if (!basis.Matter.Empty && (!basis.Pending.IsEmpty || basis.Matter.AgingFire) ||
				chunk is { Population: > 0, HasNext: true } || chunk?.HasHostLiquid() == true)
				_release.Add(key);
		}
		foreach (var key in _release) Forget(key);
	}

	private void Load(int cx, int cy)
	{
		var key = new ChunkKey(checked((ushort)cx), checked((ushort)cy));
		if (_pages.ContainsKey(key)) {
			_lastRead[key] = (long)Main.GameUpdateCount;
			return;
		}
		var basis = CaptureBasis(key);
		_lastRead[key] = (long)Main.GameUpdateCount;
		_pages.Add(key, basis); // ApplySnapshot / FillHost may read this page recursively.
		bool enclosingLoad = _hydrating;
		_hydrating = true;
		try {
			// Filling a cache page consults every host tile. Only the later simulation query owns a spatial dependency.
			using var hydration = new OwnerCastReconciliation.VisualRead();
			_liquids.Lay(key, basis.Levels, Cells);
			var m = basis.Matter;
			Cells.ApplySnapshot(cx, cy, m.Mat, m.Flags, m.Heat, m.Fall, m.Vx, m.Rest, basis.Pending, basis.Frame,
				m.Stain, m.CellPhase, m.Made, m.Fragments, m.LiquidFallAges, m.VerticalSpeeds);
			if (!m.GroundSprites.IsEmpty) Cells.ResidentChunk(cx, cy)?.ApplyGroundSprites(m.GroundSprites);
			AdvanceDryPhase(key, basis);
		}
		catch {
			Forget(key);
			throw;
		}
		finally { _hydrating = enclosingLoad; }
	}

	internal void Step()
	{
		Reconcile();
		long now = (long)Main.GameUpdateCount;
		if (now % 60 == 0) {
			_release.Clear();
			foreach (var (page, readAt) in _lastRead)
				if (now - readAt >= 60 && !_changes.ContainsKey(page)) _release.Add(page);
			foreach (var page in _release) Forget(page);
		}
		if (!HasMaterialWork) {
			Cells.AdvanceIdleClock(now + _clockOffset);
			Cells.CleanRetiredSources();
			TerrainPrediction.EndMaterialPhase(Cells.Frame);
			return;
		}
		PrefetchWorkerNeighbours(now);
		try {
			_liquids.Flush(Cells);
			OwnerBodies.Current?.StampMatter();
			bool hasFacts = Facts(Cells.Frame + 1, out var facts);
			if (hasFacts) {
				if (facts.FactoryRandom is uint random) Cells.FactoryRandom = random;
				Cells.WorkerSeedsForNextStep = facts.WorkerStarts;
			}
			_simulationRanges.Clear();
			foreach (var (x, y) in hasFacts ? facts.Cameras : MatterSystem.Cameras()) {
				const int tile = WorldScale.NoitaPixelsPerTile;
				_simulationRanges.Add(MatterSystem.UpdateRange(x / tile * tile, y / tile * tile));
			}
			_advancingCells = true;
			try {
				Cells.StepWithPlacementRandom(ref _owner.EngineRandomState, finishAppearance: false,
					authoritativeFresh: hasFacts ? facts.FreshPlacementRandom : null);
			}
			finally { _advancingCells = false; }
			MaterialBodyConversions.Flush(_owner, worker: true);
			FinishWorkerChanges();
			MatterSystem.ConsumePrivateReactions();
		}
		catch (PredictionTerrainUnavailableException ex) {
			ex.Phase ??= "material step";
			FinishWorkerChanges();
			var affected = new HashSet<CastEventKey>();
			if (ex.Causes != null) ex.Causes.Collect(affected);
			else {
				// World-level material work can touch a neighbour outside a single cell worker.
				int cx = ex.X >> CellChunk.TileSideBits, cy = ex.Y >> CellChunk.TileSideBits;
				foreach (var (page, causes) in _changes)
					if (Math.Abs(page.X - cx) <= 1 && Math.Abs(page.Y - cy) <= 1) affected.UnionWith(causes);
			}
			OwnerCastReconciliation.Suspend(affected, ex);
		}
		finally {
			OwnerBodies.Current?.UnstampMatter();
			TerrainPrediction.EndMaterialPhase(Cells.Frame);
			if (_missingMembers?.Count > 0) {
				OwnerCastReconciliation.Suspend(_missingMembers);
				_missingMembers.Clear();
			}
		}
	}

	private bool GasNeighbourPending(int cx, int cy)
	{
		int side = CellChunk.TilesPerSide;
		if (cx < 0 || cy < 0 || cx * side >= Main.maxTilesX || cy * side >= Main.maxTilesY) return false;
		var page = new ChunkKey((ushort)cx, (ushort)cy);
		return !_pages.ContainsKey(page) && NetworkSession.Replica?.Get(page) is not { Revision: > 0 };
	}

	// Use the acknowledged edge before the active worker reaches it. Hints still go through
	// the server's bounded, per-peer material interest and capture budget.
	private void PrefetchWorkerNeighbours(long now)
	{
		if (now % WorldReplication.MatterFrontierInterval != 0 || NetworkSession.Client is not { } peer ||
			NetworkSession.Replica is not { } replica || Cells.Active.Count == 0) return;
		int count = 0;
		var active = Cells.Active;
		for (int visited = 0; visited < active.Count && count < _frontierHints.Length; visited++) {
			if (_frontierCursor >= active.Count) _frontierCursor = 0;
			var chunk = active[_frontierCursor++];
			var page = new ChunkKey((ushort)chunk.CX, (ushort)chunk.CY);
			if (chunk.Population == 0 || !_changes.ContainsKey(page)) continue;
			Hint(page);
			if (!Cells.CooperativeGasTransport) continue;
			int side = CellChunk.TilesPerSide;
			for (int y = Math.Max(0, page.Y - 1); y <= page.Y + 1 && y * side < Main.maxTilesY && count < _frontierHints.Length; y++)
				for (int x = Math.Max(0, page.X - 1); x <= page.X + 1 && x * side < Main.maxTilesX && count < _frontierHints.Length; x++)
					Hint(new((ushort)x, (ushort)y));
		}
		if (count != 0) WorldReplication.SendMatterFrontiers(peer, _frontierHints, count);

		void Hint(ChunkKey anchor) {
			if (replica.Get(anchor) is not { Revision: > 0 } || _frontierHints.AsSpan(0, count).Contains(anchor) ||
				!_hintedFrontiers.Contains(anchor) && !NeedsNeighbours(anchor, replica)) return;
			_hintedFrontiers.Add(anchor);
			_frontierHints[count++] = anchor;
		}
	}

	private static bool NeedsNeighbours(ChunkKey page, ReplicaWorld replica)
	{
		int side = CellChunk.TilesPerSide;
		for (int y = Math.Max(0, page.Y - 1); y <= page.Y + 1 && y * side < Main.maxTilesY; y++)
			for (int x = Math.Max(0, page.X - 1); x <= page.X + 1 && x * side < Main.maxTilesX; x++)
				if (replica.Get(new((ushort)x, (ushort)y)) is not { Revision: > 0 }) return true;
		return false;
	}
}
