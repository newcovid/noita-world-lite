using System;
using System.Collections.Generic;
using System.Threading;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// A client's display simulation of the server's matter. Each chunk snapshot carries the server frame it was taken
/// after; the copy steps the same cell rules a short delay behind the server's frame as the client estimates it, and
/// lays each snapshot over its chunk on reaching that frame. Where the copy predicted the server exactly the snapshot
/// changes nothing; what it cannot predict (rigid bodies, entities, explosions) is corrected there. With
/// <see cref="Liquids"/> the copy keeps the host's liquid too: a snapshot carries its chunk's levels, laid at the same
/// frame, and the copy hands liquid over and lets it flow out between them as the server does. A
/// snapshot that comes after its frame has passed is checked against what the copy showed at that frame: the same cells
/// are skipped (the copy had them right), different ones are laid over the copy as they are.
/// The server and the client need not run at the same rate (a busy server runs slower): the copy measures the
/// server's frames per client update from the snapshots and steps at that pace, and the delay follows how late
/// snapshots arrive against it, so they are normally in hand before they are due.
/// </summary>
public sealed class MatterTimeline
{
	/// <summary>
	/// The shortest delay covers how late a fresh change's first snapshot can be with nothing measured yet (a still world
	/// gives no samples): a chunk's capture reaches a client five to six frames after its frame on one machine.
	/// </summary>
	public const int MinDelay = 6, MaxDelay = 45, MaxStepsPerTick = 2, CatchUpFrames = 60, Window = 240, RateTicks = 120, Deadband = 2;

	/// <summary>A chunk as the server had it after a frame: its cells (null: only its liquid levels changed) and its host liquid levels (null: none sent).</summary>
	public readonly record struct Snapshot(long Frame, ChunkKey Key, MatterProjection Matter, CellRect Pending, byte[] Levels = null);

	/// <summary>The copy's own host liquid (<see cref="DisplayLiquids"/>), or null when the copy keeps none.</summary>
	public DisplayLiquids Liquids { get; }
	/// <summary>Liquid levels laid over the copy, and tiles they changed.</summary>
	public long LevelsApplied, LevelsCorrected;

	public CellWorld World { get; }
	/// <summary>Frames the display runs behind the server's frame as estimated.</summary>
	public int Delay { get; private set; } = MinDelay + 6;
	/// <summary>Server frames per client update, measured from the snapshots' frames.</summary>
	public double Rate { get; private set; } = 1;
	public bool Started { get; private set; }
	/// <summary>Snapshots laid over the copy, those that came after their frame had passed, and cells they changed.</summary>
	public long Applied, Late, LateMatched, CorrectedCells, Steps, Jumps;
	/// <summary>Cells the last applied snapshot changed.</summary>
	public int LastCorrection { get; private set; }

	private readonly List<Snapshot> _queue = new();
	private readonly List<WorkerPhase> _workerPhases = new();
	private readonly record struct WorkerPhase(long Frame, ChunkKey Key, uint Revision, long BasisFrame, MatterProjection Matter, CellRect Pending, byte[] Levels);
	internal Func<ChunkKey, uint, bool> CurrentWorkerBasis = null;
	private readonly Dictionary<ChunkKey, long> _appliedFrames = new();
	private readonly Queue<(long Frame, NoitaMaterials Rules)> _fungal = new();
	private readonly HashSet<ChunkKey> _postFungalMatter = new();
	private long _fungalFloor = long.MinValue, _lastFungalSchedule = -1;
	private long _lateSnapshotFloor = long.MinValue;
	private NoitaMaterials _lastFungalRules;
	private readonly Queue<(long Tick, long Newest)> _newest = new();
	private readonly Queue<(long Tick, int Late)> _lateness = new();
	private readonly int[] _sorted = new int[1024];
	private long _tick, _newestFrame = long.MinValue, _newestTick;
	private double _credit;
	// what each chunk of the copy held at recent frames (its digest from each frame it changed), for snapshots that come late
	private readonly Dictionary<ChunkKey, List<(long Frame, ulong Digest, CellRect Pending)>> _shown = new();
	private readonly HashSet<ChunkKey> _agingFire = new();

	/// <summary>
	/// Work around each step of the copy: the host lays the bodies it shows into the grid as walls before and takes them
	/// out after, as the server's step has its bodies' pixels in its grid.
	/// </summary>
	public Action BeforeStep, AfterStep;

	/// <summary>
	/// What the server's step went by on a frame that the copy cannot see for itself: its players' cameras (cells) as the
	/// server had them, which pick the forced chunks of the view and the views grid particles live in, and the chunk it
	/// forced at random (-1: none). Worker starts are assigned before the scans. The fresh placement random
	/// state follows the authority's retries of cells from earlier steps.
	/// </summary>
	public readonly record struct FrameFacts(int PickX, int PickY, (int X, int Y)[] Cameras, uint? FactoryRandom = null,
		CellWorld.WorkerSeedAssignment[] WorkerStarts = null, uint? FreshPlacementRandom = null);

	private readonly Dictionary<long, FrameFacts> _facts = new();
	/// <summary>Frames the copy stepped with the server's facts, and with its own estimate (their word had not come).</summary>
	public long FactSteps, OwnSteps;

	public MatterTimeline(CellWorld world, DisplayLiquids liquids = null)
	{
		World = world;
		world.DisplayOnly = true;
		if (liquids != null) {
			Liquids = liquids;
			world.Liquids = liquids;
			world.Tiles = null;
		}
		// the copy steps a frame by the server's cameras and random pick when they have come, else by what it sees: its own
		// player ahead of the server, the others behind, and only the chunks it follows active
		Func<IReadOnlyList<(int X, int Y)>> own = world.Cameras;
		world.Cameras = () => _facts.TryGetValue(World.Frame, out FrameFacts f) ? f.Cameras : own?.Invoke();
		world.RandomForcedOn = (long frame, out int cx, out int cy) => {
			bool known = _facts.TryGetValue(frame, out FrameFacts f);
			(cx, cy) = known ? (f.PickX, f.PickY) : (-1, -1);
			if (known) FactSteps++; else OwnSteps++;
			return known;
		};
	}

	/// <summary>The server's facts of a frame (they come with its batches, ahead of the frame the copy shows).</summary>
	public void ReceiveFacts(long frame, FrameFacts facts) => _facts[frame] = facts;
	internal bool TryFacts(long frame, out FrameFacts facts) => _facts.TryGetValue(frame, out facts);

	/// <summary>The server's frame now as the client can tell: the newest snapshot frame, advanced at the measured rate since it came.</summary>
	public long ServerFrame => _newestFrame == long.MinValue ? World.Frame : _newestFrame + (long)Math.Floor(Rate * (_tick - _newestTick));

	public int Queued => _queue.Count;

	internal bool HasAppliedChunk(ChunkKey key) => _appliedFrames.ContainsKey(key);
	internal long AppliedThrough(ChunkKey key) => _appliedFrames.GetValueOrDefault(key, -1);
	internal bool HasAppliedChunk(ChunkKey key, long frame) => _appliedFrames.TryGetValue(key, out long applied) && applied >= frame;

	/// <summary>Every source chunk still in view has actually reached the display, including captures delivered late.</summary>
	public bool HasApplied(MatterClearance clearance, ChunkRect interest)
	{
		if (clearance == null) return true;
		if (!Started) return false;
		foreach (var key in clearance.Chunks)
			if (interest.Contains(key) && (!_appliedFrames.TryGetValue(key, out long frame) || frame < clearance.Frame))
				return false;
		return true;
	}

	internal void InstallFungalBootstrap(NoitaMaterials rules)
	{
		if (Started || _queue.Count != 0 || _fungal.Count != 0)
			throw new ArgumentException("fungal bootstrap after the matter baseline");
		World.InstallFungalCellProfiles(rules);
	}

	/// <summary>The server replaces the rules after completing this frame's step, before its snapshot is applied.</summary>
	internal bool ScheduleFungalRules(long afterFrame, NoitaMaterials rules)
	{
		if (afterFrame <= _lastFungalSchedule || (_lastFungalRules ?? World.Rules) is not { } previous ||
			!rules.ExtendsFungalProfiles(previous))
			throw new ArgumentException("fungal matter cutover");
		_lastFungalSchedule = afterFrame;
		_lastFungalRules = rules;
		_fungal.Enqueue((afterFrame, rules));
		Heartbeat(afterFrame);
		if (!Started || World.Frame <= afterFrame) return false;
		// The old table may already have predicted changes beyond the cutover. Accept a fresh authoritative capture.
		Volatile.Write(ref _lateSnapshotFloor, afterFrame);
		_shown.Clear();
		_agingFire.Clear();
		_queue.RemoveAll(snapshot => snapshot.Frame <= afterFrame);
		InstallDueFungalRules();
		return true;
	}

	private void InstallDueFungalRules()
	{
		while (_fungal.TryPeek(out var next) && next.Frame <= World.Frame) {
			World.InstallFungalCellProfiles(next.Rules);
			_fungalFloor = next.Frame;
			_postFungalMatter.Clear();
			_fungal.Dequeue();
		}
	}

	/// <summary>Every chunk in the displayed view has consumed authoritative matter after this live cutover.</summary>
	internal bool HasFungalView(long cutover, ChunkRect visible, IReadOnlyDictionary<ChunkKey, ChunkProjection> committed)
	{
		if (!Started || _fungalFloor != cutover || visible.Count > _postFungalMatter.Count) return false;
		foreach (var key in visible.Keys())
			if (!_postFungalMatter.Contains(key) || !committed.ContainsKey(key)) return false;
		return true;
	}

	internal void DropProjectionBaseline()
	{
		_queue.Clear();
		lock (_workerPhases) _workerPhases.Clear();
		_appliedFrames.Clear();
		_postFungalMatter.Clear();
	}

	/// <summary>Publish a complete, same-frame capture after its transport fragments have been assembled.</summary>
	public void ReceiveCapture(IReadOnlyList<Snapshot> snapshots)
	{
		if (snapshots == null || snapshots.Count == 0 || snapshots.Count > MatterCaptureAssembly.MaxMembers)
			throw new ArgumentException("matter capture size");
		long frame = snapshots[0].Frame;
		var keys = new HashSet<ChunkKey>();
		// Validate the complete capture before changing the queue or clock. A partial enqueue would recreate the
		// cross-worker inconsistency this boundary exists to prevent.
		foreach (var s in snapshots)
			if (s.Frame != frame || frame < 0 || !keys.Add(s.Key) || !s.Pending.Valid ||
				s.Matter == null && s.Levels == null || s.Levels != null && s.Levels.Length != DisplayLiquids.ChunkBytes)
				throw new ArgumentException("matter capture contents");
		foreach (var s in snapshots) Receive(s.Frame, s.Key, s.Matter, s.Pending, s.Levels);
	}

	public void Receive(long frame, ChunkKey key, MatterProjection matter, CellRect pending, byte[] levels = null)
	{
		if (levels != null && levels.Length != DisplayLiquids.ChunkBytes)
			throw new ArgumentException("liquid levels size");
		if (frame <= Volatile.Read(ref _lateSnapshotFloor)) return;
		int at = _queue.Count;
		while (at > 0 && _queue[at - 1].Frame > frame)
			at--;
		var snapshot = new Snapshot(frame, key, matter, pending, Liquids == null ? null : levels);
		if (matter == null && snapshot.Levels == null)
			return;
		_queue.Insert(at, snapshot);
		Heartbeat(frame);
		// how late snapshots that bring news come (cells unlike the copy's last for that chunk): resent chunks that did
		// not change carry old frames and say nothing about when news arrives
		if (News(snapshot))
			_lateness.Enqueue((_tick, (int)Math.Clamp(ServerFrame - frame, 0, MaxDelay)));
		while (_lateness.Count > _sorted.Length || _lateness.Count > 0 && _lateness.Peek().Tick < _tick - Window)
			_lateness.Dequeue();
		int n = 0;
		foreach (var (_, late) in _lateness)
			_sorted[n++] = late;
		Array.Sort(_sorted, 0, n);
		Delay = n == 0 ? MinDelay : Math.Clamp(_sorted[Math.Min(n - 1, n * 95 / 100)] + MinDelay, MinDelay, MaxDelay);
	}

	// This is a phase update for already displayed bytes, not a physical availability receipt.
	internal void ReceiveWorkerPhase(long frame, ChunkKey key, uint revision, long basisFrame, MatterProjection matter, CellRect pending, byte[] levels)
	{
		if (frame < World.Frame || frame <= _lateSnapshotFloor || basisFrame < _fungalFloor) return;
		lock (_workerPhases) {
			int at = _workerPhases.Count;
			while (at > 0 && _workerPhases[at - 1].Frame > frame) at--;
			_workerPhases.Insert(at, new(frame, key, revision, basisFrame, matter, pending, levels));
		}
	}

	internal void ForgetWorkerPhase(ChunkKey key)
	{
		lock (_workerPhases) _workerPhases.RemoveAll(p => p.Key == key);
	}

	/// <summary>The server's frame as of a message from it (a snapshot, or a batch with nothing to change).</summary>
	public void Heartbeat(long frame)
	{
		// the newest frame seen so far and when it came: the server's frame is extrapolated from there
		if (_newestFrame == long.MinValue || frame > _newestFrame) {
			_newestFrame = frame;
			_newestTick = _tick;
			_newest.Enqueue((_tick, frame));
		}
	}

	/// <summary>A chunk the client stopped following: its queued snapshots and its cells go.</summary>
	public void Forget(ChunkKey key)
	{
		_queue.RemoveAll(s => s.Key == key);
		ForgetWorkerPhase(key);
		_shown.Remove(key);
		_agingFire.Remove(key);
		_appliedFrames.Remove(key);
		_postFungalMatter.Remove(key);
		World.Forget(key.X, key.Y);
		Liquids?.Forget(key);
	}

	/// <summary>The server's frames per client update: how fast the newest frame grew over the last couple of seconds.</summary>
	private void MeasureRate()
	{
		while (_newest.Count > 2 && _newest.Peek().Tick < _tick - RateTicks)
			_newest.Dequeue();
		if (_newest.Count < 2)
			return;
		var (oldTick, oldFrame) = _newest.Peek();
		// a first estimate from a third of a second of snapshots, then from the last two seconds
		if (_newestTick - oldTick >= (Steps < RateTicks ? RateTicks / 6 : RateTicks / 2))
			Rate = Math.Clamp((_newestFrame - oldFrame) / (double)(_newestTick - oldTick), 0.25, 2);
	}

	/// <summary>Advance the display and notify presentation after each real cell step. A clock jump alone has no step.</summary>
	public void Tick(Action<CellWorld> presentStep = null)
	{
		_tick++;
		MeasureRate();
		if (!Started) {
			if (_queue.Count == 0)
				return;
			Started = true;
			World.SetFrame(Math.Min(_queue[0].Frame, ServerFrame - Delay));
		}
		long target = Math.Max(ServerFrame - Delay, _fungalFloor);
		if (Math.Abs(target - World.Frame) > CatchUpFrames) {
			// far behind (a stall) or the server's frames went back: carry on from the target with what has arrived
			World.SetFrame(target);
			_credit = 0;
			Jumps++;
		}
		ApplyDue();
		Record();
		if (_facts.Count > 4 * MaxDelay) {
			long old = World.Frame - MaxDelay;
			foreach (long f in new List<long>(_facts.Keys))
				if (f < old)
					_facts.Remove(f);
		}
		// the server's pace, nudged towards the target a tenth of the gap beyond Deadband a tick: the copy moves evenly,
		// never stands still for a delay that grew nor races to one that shrank. The estimate of the server's frame wavers
		// by a frame or two as batches arrive; following that would show one frame twice and skip the next
		long gap = target - World.Frame;
		_credit += Rate + (Math.Abs(gap) <= Deadband ? 0 : 0.1 * (gap - Math.Sign(gap) * Deadband));
		int due = (int)Math.Clamp(Math.Floor(_credit), 0, MaxStepsPerTick);
		_credit = Math.Clamp(_credit - due, -1, 1);
		for (int steps = 0; steps < due; steps++) {
			Liquids?.Flush(World);
			BeforeStep?.Invoke();
			try {
				if (_facts.TryGetValue(World.Frame + 1, out var facts)) {
					if (facts.FactoryRandom is uint state) World.FactoryRandom = state;
					World.WorkerSeedsForNextStep = facts.WorkerStarts;
				}
				if (facts.FreshPlacementRandom is uint seed)
					World.StepWithPlacementRandom(ref seed);
				else
					World.Step();
			}
			finally {
				AfterStep?.Invoke();
			}
			World.Events.Clear();
			Steps++;
			ApplyDue();
			Record();
			presentStep?.Invoke(World);
		}
	}

	/// <summary>The digest of every chunk that changed this frame, kept for <see cref="MaxDelay"/> frames and more.</summary>
	private void Record()
	{
		foreach (CellChunk c in World.Chunks) {
			var key = new ChunkKey((ushort)c.CX, (ushort)c.CY);
			if (!c.ProjectionDirty && !c.PhaseDirty && !_agingFire.Contains(key))
				continue;
			c.ProjectionDirty = c.PhaseDirty = false;
			if (!_shown.TryGetValue(key, out var list))
				_shown[key] = list = new();
			ulong digest = MatterProjection.Digest(c, World.Rules.Table, out bool agingFire);
			if (agingFire) _agingFire.Add(key); else _agingFire.Remove(key);
			list.Add((World.Frame, digest, c.Pending));
			int old = 0;
			while (old < list.Count - 1 && list[old + 1].Frame <= World.Frame - MaxDelay - 8)
				old++;
			if (old > 0)
				list.RemoveRange(0, old);
		}
	}

	/// <summary>Does a snapshot hold cells unlike the copy's last for its chunk (as of its frame, or the newest the copy has)?</summary>
	private bool News(Snapshot s)
	{
		if (s.Matter == null || !_shown.TryGetValue(s.Key, out var list) || list.Count == 0)
			return false;
		int at = list.Count - 1;
		while (at > 0 && list[at].Frame > s.Frame)
			at--;
		return list[at].Digest != s.Matter.Digest() || list[at].Pending != s.Pending;
	}

	/// <summary>Did the copy show these cells for this chunk at that frame?</summary>
	private bool Shown(Snapshot s)
	{
		if (!_shown.TryGetValue(s.Key, out var list) || list.Count == 0 || list[0].Frame > s.Frame)
			return false;
		int at = list.Count - 1;
		while (list[at].Frame > s.Frame)
			at--;
		return list[at].Digest == s.Matter.Digest() && list[at].Pending == s.Pending;
	}

	private void ApplyDue()
	{
		InstallDueFungalRules();
		int n = 0;
		while (n < _queue.Count && _queue[n].Frame <= World.Frame) {
			Snapshot s = _queue[n++];
			if (s.Frame <= _lateSnapshotFloor) continue;
			// the levels first: the cells laid next meet the liquid as it was at the snapshot's frame
			if (s.Levels != null) {
				LevelsApplied++;
				LevelsCorrected += Liquids.Lay(s.Key, s.Levels, World);
			}
			if (s.Matter == null)
				continue;
			Applied++;
			_appliedFrames[s.Key] = Math.Max(_appliedFrames.GetValueOrDefault(s.Key, -1), s.Frame);
			bool late = s.Frame < World.Frame;
			if (late) Late++;
			if (late && Shown(s)) {
				LateMatched++;
				if (_fungalFloor >= 0 && s.Frame > _fungalFloor) _postFungalMatter.Add(s.Key);
				continue;
			}
			MatterProjection m = s.Matter;
			LastCorrection = World.ApplySnapshot(s.Key.X, s.Key.Y, m.Mat, m.Flags, m.Heat, m.Fall, m.Vx, m.Rest, s.Pending, s.Frame,
				m.Stain, m.CellPhase, m.Made, m.Fragments, m.LiquidFallAges, m.VerticalSpeeds);
			World.GetChunk(s.Key.X, s.Key.Y)?.ApplyGroundSprites(m.GroundSprites);
			CorrectedCells += LastCorrection;
			if (_fungalFloor >= 0) {
				if (s.Frame > _fungalFloor) _postFungalMatter.Add(s.Key);
				else _postFungalMatter.Remove(s.Key);
			}
		}
		if (n > 0)
			_queue.RemoveRange(0, n);
		ApplyWorkerPhases();
	}

	private void ApplyWorkerPhases()
	{
		lock (_workerPhases) {
			int n = 0;
			while (n < _workerPhases.Count && _workerPhases[n].Frame <= World.Frame) {
				var phase = _workerPhases[n++];
				if (phase.Frame != World.Frame || phase.Frame <= _lateSnapshotFloor || phase.BasisFrame < _fungalFloor ||
					AppliedThrough(phase.Key) != phase.BasisFrame || CurrentWorkerBasis?.Invoke(phase.Key, phase.Revision) != true)
					continue;
				var chunk = World.ResidentChunk(phase.Key.X, phase.Key.Y);
				ulong present = chunk is { Population: > 0 } ? MatterProjection.Digest(chunk, World.M, out _) : MatterProjection.Air.Digest();
				if (present != phase.Matter.Digest() ||
					Liquids != null && !Liquids.Capture(phase.Key).AsSpan().SequenceEqual(phase.Levels))
					continue;
				chunk ??= World.GetOrCreateWallChunk(phase.Key.X, phase.Key.Y);
				chunk?.SetPending(phase.Pending);
			}
			if (n > 0) _workerPhases.RemoveRange(0, n);
		}
	}
}
