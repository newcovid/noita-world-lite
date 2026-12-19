using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Reconciles physical projectile ages. Network receipt, ordinary colour and simulation may each run on a different tick.</summary>
internal sealed class OwnerCastReconciliation : ModSystem
{
	private sealed class Trace(ProjectileBehaviour shot, CastEventKey key)
	{
		internal readonly ProjectileBehaviour Shot = shot;
		internal readonly CastEventKey Key = key;
		internal CastContact Flags;
		internal int TileX, TileY;
		internal ulong Targets, Blasts;
		internal CastTrajectory? LastSample;
		internal int LastX, LastY;
		internal uint ReadVersion;
		internal ushort LastRays;
		internal bool ReadWhole;
		internal bool ReadPresence;
		internal bool Read;
	}
	private static readonly ConditionalWeakTable<ProjectileBehaviour, Trace> Steps = new();
	private static CastBranchGraph _graph = new();
	private static readonly Dictionary<CastEventKey, CastTrajectoryHistory> Histories = new();
	private static readonly List<CastEventKey> DraftFlights = new();
	private static readonly HashSet<CastEventKey> Pending = new(), Unconfirmed = new();
	private static readonly Dictionary<CastEventKey,long> PendingFrom = new();
	internal static void BeginScope() { if (TerrainPrediction.Simulating) _graph.NextOrder(); }
	private static readonly HashSet<CastEventKey> Dependencies = new();
	private sealed class WatchedGround(PredictedTerrainTile native)
	{
		internal PredictedTerrainTile Native = native;
		internal readonly Dictionary<CastEventKey, CastGroundReads> Readers = new();
		private CastGroundReads.TileState _observed;

		internal CastGroundReads.TileState Observe(PredictedTerrainTile raw, PredictedTerrainTile expected)
		{
			if (_observed is { } state && state.Raw == raw && state.Expected == expected) return state;
			return _observed = new(raw, expected);
		}
	}
	private static readonly Dictionary<(int X, int Y), WatchedGround> Reading = new();
	private static readonly HashSet<uint> OpenInputs = new();
	private static readonly HashSet<CastInputKey> Tracked = new();
	private static readonly HashSet<CastInputKey> Closing = new();
	private static readonly HashSet<CastEventKey> Bound = new();
	private static uint _through;
	private static readonly Dictionary<CastInputKey, HashSet<(int X, int Y)>> ReadTiles = new();
	private static readonly Dictionary<CastEventKey, List<(int X, int Y)>> EffectTiles = new();
	private static readonly Dictionary<CastInputKey, CastTrajectoryBatch> Outgoing = new();
	private static readonly Stack<CastTrajectoryBatch> Batches = new();
	private sealed class ServerHandover(NetworkPeer peer)
	{
		internal readonly NetworkPeer Peer = peer;
		internal readonly HashSet<CastEventKey> Keys = new();
		internal bool Whole;
	}
	private static readonly Dictionary<CastInputKey, ServerHandover> Delegated = new();
	private static readonly Dictionary<NetworkPeer, int> BytesLeft = new();
	private static readonly Dictionary<CastEventKey, Vector2> CorrectFrom = new();
	private static readonly Dictionary<int, (Vector2 Offset, ulong Frame)> Fades = new();
	[ThreadStatic] private static Trace _current;
	[ThreadStatic] private static CastEventKey? _effect;
	[ThreadStatic] private static long _effectOrder;
	internal readonly struct EffectReads : IDisposable
	{
		private readonly CastEventKey? _prior;
		private readonly long _priorOrder;
		internal EffectReads(CastEventKey? effect, long order = 0)
		{
			_prior = _effect; _priorOrder = _effectOrder; _effect = effect; _effectOrder = order;
		}
		public void Dispose() { _effect = _prior; _effectOrder = _priorOrder; }
	}
	internal static EffectReads MotionReads(NoitaEntity entity) =>
		TerrainPrediction.Simulating && CastPredictionBridge.TryKey(entity, out var key)
			? new EffectReads(key, _graph.NextOrder()) : new EffectReads(null);
	internal readonly struct VisualRead : IDisposable
	{
		private readonly Trace _prior;
		private readonly CastEventKey? _priorEffect;
		public VisualRead() { _prior = _current; _priorEffect = _effect; _current = null; _effect = null; }
		public void Dispose() { _current = _prior; _effect = _priorEffect; }
	}
	private const int PerPacket = CastTrajectoryBatch.PerPacket;
	private const int HandoverBit = 0x8000;
	internal static bool ReadingTerrain => _effect.HasValue || _current?.Shot.World.IsPrivateCast == true;
	internal static CastEventKey? BodyReader => _effect ?? _current?.Key ?? CastEvents.Current;
	internal static bool Watching => Reading.Count != 0;
	public override void Load() => CastPredictionBridge.Resetting += Reset;
	public override void Unload() { CastPredictionBridge.Resetting -= Reset; Reset(); }
	public override void OnWorldUnload() => Reset();
	private static void Reset()
	{
		_graph = new(); Histories.Clear(); Pending.Clear(); Unconfirmed.Clear(); PendingFrom.Clear(); Dependencies.Clear(); Reading.Clear(); ReadTiles.Clear(); EffectTiles.Clear();
		DraftFlights.Clear(); Outgoing.Clear(); Batches.Clear(); Delegated.Clear(); BytesLeft.Clear();
		CorrectFrom.Clear(); Fades.Clear(); OpenInputs.Clear(); Tracked.Clear(); Closing.Clear(); Bound.Clear(); _through = 0; _current = null; _effect = null;
		TerrainPrediction.OrderGroundReads(false);
	}
	internal static void Track(CastInputKey input) { Tracked.Add(input); TerrainPrediction.OrderGroundReads(true); }
	internal static bool TracksGround(CastEventKey key) => (Tracked.Contains(key.Cast) || Closing.Contains(key.Cast)) &&
		!Abandoned(key) && OwnerCastRuntime.World?.Waiting(key.Cast) != true;
	internal static long? PendingGroundUpdate(CastEventKey key, CastGroundReceipt page)
	{
		var world = OwnerCastRuntime.World;
		if (key.IsSettlement) {
			if (!TracksMaterialPhases || world?.Cells is not { } cells) return null;
			long frame = cells.Frame;
			long due = frame + unchecked((int)(key.MatterFrame - (uint)frame));
			return due > frame ? due : null;
		}
		int elapsed = world?.CastElapsedUpdates(key.Cast) ?? -1;
		return TracksGround(key) ? page.OwnerDue(elapsed, (long)Main.GameUpdateCount) : null;
	}
	internal static bool TracksMaterialPhases => Tracked.Count != 0 || Closing.Count != 0;
	internal static long ReadOrder() => _graph.NextOrder();
	internal static void ChangedCursor(CastEventKey callback, CastEventKey? entity, long order)
	{
		QueueFrom(callback, order);
		if (entity.HasValue) QueueFrom(entity.Value, order);
	}
	internal static void RequestCorrection(CastEventKey key)
	{
		if (QueueFrom(key, 0)) Diagnostics.RuntimeTestHooks.CastCorrection?.Invoke(key, "script", -1);
	}
	internal static void Born(CastEventKey key) { if (Tracked.Contains(key.Cast)) Bound.Add(key); }
	internal static void Suspend(HashSet<CastEventKey> affected, Exception error)
	{
		if (affected.Count == 0) return;
		int count = 0;
		foreach (var key in affected) if (QueueSuspension(key, error, material: true)) count++;
		FlushLocal();
		if (count > 0) Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_matter_wait", new { branches = count, reason = error.Message });
	}
	internal static void Suspend(CastEventKey key, Exception error)
	{
		QueueSuspension(key, error, material: false);
		FlushLocal();
	}
	internal static void Suspend(Dictionary<CastEventKey, PredictionTerrainUnavailableException> interrupted)
	{
		// One unfinished worker or set of flights can report many causes in the same step.
		// Apply their combined withdrawal once before the next gameplay phase.
		foreach (var (key, error) in interrupted) QueueSuspension(key, error, material: false);
		FlushLocal();
	}
	private static bool QueueSuspension(CastEventKey key, Exception error, bool material)
	{
		long after = Histories.TryGetValue(key, out var history) ? history.AfterVerified : 0;
		if (!QueueFrom(key, after)) return false;
		OwnerCastRuntime.Counters.Suspended++;
		if (Diagnostics.RuntimeTestHooks.CastCorrection is { } correction) {
			string phase = (error as PredictionTerrainUnavailableException)?.Phase;
			correction(key, (material ? "matter/" : "wait/") + (phase == null ? error.Message : $"{phase}: {error.Message}"), -1);
		}
		if (!material) Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_prediction_wait", new {
			input = key.Cast.Input, high = key.PathHigh, low = key.PathLow, reason = error.Message });
		return true;
	}
	internal static bool Closed(CastInputKey input) => input.Input <= _through && !OpenInputs.Contains(input.Input) &&
		(!CastOwnerGround.HasLocal(input) || !CastOwnerGround.Pending(input) &&
			(OwnerCastRuntime.World is not { } runtime || !runtime.HasLive(input) && !Explosion.HasScheduled(runtime, input)));
	internal static void AdvanceOwnerGround() => Advance(_through);
	internal static void Lifetime(uint input, bool open)
	{
		if (open) OpenInputs.Add(input);
		else OpenInputs.Remove(input);
	}
	internal static void Advance(uint through)
	{
		_through = Math.Max(through, _through);
		Tracked.RemoveWhere(input => {
			if (!Closed(input)) return false;
			Unconfirmed.Clear();
			if (!CastOwnerGround.HasLocal(input)) OwnerCastRuntime.World?.ScriptState.Unconfirmed(input, Unconfirmed);
			foreach (var key in Unconfirmed) QueueFrom(key, 0);
			Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_lifetime_closed", new { input, through, pending = Pending.Where(k => k.Cast == input).ToArray() });
			Closing.Add(input);
			return true;
		});
		Complete();
	}
	internal static void Complete()
	{
		if (Closing.Count == 0 || OwnerCastRuntime.World is not { } world) return;
		Unconfirmed.Clear();
		foreach (var input in Closing)
			if (!CastOwnerGround.HasLocal(input)) world.Unbound(input, Bound, Unconfirmed);
		foreach (var key in Unconfirmed) QueueFrom(key, 0);
		FlushLocal();
		Closing.RemoveWhere(input => {
			if (world.Matter.Tracking(input) || world.HasLive(input) || Explosion.HasScheduled(world, input) ||
				Content.Cells.MaterialBodyConversions.HasScheduled(world, input)) return false;
			TerrainPrediction.CloseGround(input);
			Unconfirmed.Clear();
			TerrainPrediction.Unconfirmed(input, Unconfirmed);
			foreach (var key in Unconfirmed) QueueFrom(key, 0);
			FlushLocal();
			Forget(input);
			return true;
		});
	}
	internal static CastEventKey Link(CastEventKey parent, CastEventKey child)
	{
		CastOwnerGround.InheritRoot(parent, child);
		if (TerrainPrediction.Simulating && parent != child) {
			_graph.Link(parent, child);
			if (_graph.Retired(parent)) QueueFrom(child, 0, parent);
		}
		return child;
	}
	internal static void Terminal(CastEventKey parent, CastEventKey child, uint site, uint ordinal)
	{
		if (TerrainPrediction.Simulating && _graph.Terminal(parent, site, ordinal)) QueueFrom(child, 0, parent);
	}
	internal static CastEventKey Member(CastEventKey owner, CastEventKey component)
	{
		CastOwnerGround.InheritRoot(owner, component);
		if (TerrainPrediction.Simulating) {
			_graph.Member(owner, component);
			if (_graph.Retired(owner)) QueueFrom(component, 0, owner);
		}
		return component;
	}
	internal static CastEventKey ReadFrom(CastEventKey source, CastEventKey dependent, [CallerMemberName] string reader = "")
	{
		if (TerrainPrediction.Simulating && source != dependent) {
			_graph.Read(source, dependent);
			if (_graph.Retired(source)) QueueFrom(dependent, _graph.Order, source, reader);
		}
		return dependent;
	}
	private static bool QueueFrom(CastEventKey key, long order, CastEventKey? related = null, [CallerMemberName] string reason = "")
	{
		if (!_graph.CanCorrect(key, order)) return false;
		bool added = Pending.Add(key);
		if (added) Diagnostics.RuntimeTestHooks.CastCorrectionQueued?.Invoke(key, order, reason, related);
		if (order == 0) PendingFrom.Remove(key);
		else if (added || PendingFrom.TryGetValue(key, out long previous) && order < previous) PendingFrom[key] = order;
		return added;
	}
	internal static void ObserveRead(int x, int y, ushort rays = 0, bool presence = false)
	{
		if (!ReadingTerrain || !WorldGen.InWorld(x, y)) return;
		var key = _effect ?? _current.Key;
		if (_effect == null) {
			bool same = _current.Read && _current.LastX == x && _current.LastY == y && _current.ReadVersion == TerrainPrediction.ReadVersion;
			if (same && (_current.ReadWhole || (presence ? _current.ReadPresence : rays != 0 && (_current.LastRays & rays) == rays))) return;
			_current.ReadWhole = rays == 0 && !presence || same && _current.ReadWhole;
			_current.ReadPresence = presence || same && _current.ReadPresence;
			_current.LastRays = same ? (ushort)(_current.LastRays | rays) : rays;
			_current.Read = true; _current.LastX = x; _current.LastY = y; _current.ReadVersion = TerrainPrediction.ReadVersion;
		}
		Dependencies.Clear();
		if (rays == 0 && !presence) TerrainPrediction.ReadDependencies(x, y, Dependencies);
		else TerrainPrediction.ReadRayDependencies(x, y, rays, Dependencies, presence);
		// A cooperative cast consumes each shared tile as it arrives. Only an unsettled local
		// edit can invalidate a completed read. The stricter server-trajectory mode keeps all reads.
		if (CastOwnerGround.HasLocal(key.Cast) &&
			(Dependencies.Count == 0 || Dependencies.Count == 1 && Dependencies.Contains(key))) return;
		var raw = TerrainPrediction.ReadNative(x, y);
		if (!Reading.TryGetValue((x, y), out var ground)) Reading[(x, y)] = ground = new(raw);
		ref var reads = ref CollectionsMarshal.GetValueRefOrAddDefault(ground.Readers, key, out bool exists);
		if (!exists) {
			if (!ReadTiles.TryGetValue(key.Cast, out var tiles)) ReadTiles[key.Cast] = tiles = new();
			tiles.Add((x, y));
			if (_effect.HasValue) {
				if (!EffectTiles.TryGetValue(key, out var owned)) EffectTiles[key] = owned = new();
				owned.Add((x, y));
			}
		}
		var state = ground.Observe(raw, TerrainPrediction.TryLocalChange(x, y, out var expected) ? expected : raw);
		reads.Observe(new(_effect.HasValue ? 0 : _current.Shot.Age, state,
			rays, rays == 0 && !presence, presence, _effect.HasValue ? _effectOrder : 0), SealedAge(key));
		foreach (var dependency in Dependencies) if (dependency != key) ReadFrom(dependency, key);
	}
	private static int SealedAge(CastEventKey key) => Histories.TryGetValue(key, out var history) ? history.SealedThrough :
		TerrainPrediction.EventSettled(key) ? int.MaxValue : -1;
	internal static void ChangedByOther(int x, int y, PredictedTerrainTile official, ushort cut)
	{
		if (!Reading.TryGetValue((x, y), out var ground)) return;
		foreach (var (key, reads) in ground.Readers)
			if (reads.Changed(official, true, SealedAge(key), out var read, cut)) ChangedRead(x, y, key, read, official, "external tile receipt");
	}
	internal static void ChangedAtGroundCommit(int x, int y, PredictedTerrainTile before, PredictedTerrainTile after)
	{
		if (before.SameForeground(after) || !Reading.TryGetValue((x, y), out var ground)) return;
		foreach (var (key, reads) in ground.Readers)
			if (reads.Changed(after, true, SealedAge(key), out var read, overlayBeforeReceipt: before))
				ChangedRead(x, y, key, read, after, "local foreground commit");
	}
	internal static bool Watches(int x, int y) => Reading.ContainsKey((x, y));
	internal static void MatterRead(Core.Cells.CellCastSource source)
	{
		if (!TerrainPrediction.Simulating || !ReadingTerrain || source == null) return;
		var dependent = _effect ?? _current.Key;
		if (_graph.ReadMaterial(source, dependent) is { } withdrawn)
			QueueFrom(dependent, _graph.Order, withdrawn);
	}
	internal static void MatterRayRead(Core.Cells.CellWorld.MatterRayRead read)
	{
		// Gas motion or a same-open vacancy may carry cast provenance. A ray only consumes the
		// part of that state that can change whether it passes this specific cell.
		bool sameOpen = !read.Blocked && OwnerCastRuntime.World?.Matter.RayWouldBeOpen(read) == true;
		if (Diagnostics.RuntimeTestHooks.CastRayProvenance is { } observe && _current is { Shot.World.IsPrivateCast: true } flight)
			observe(flight.Key, read, sameOpen);
		if (!sameOpen) MatterRead(read.Source);
	}
	internal static void RegionChanged(int x0, int y0, int width, int height)
	{
		if (Reading.Count == 0 || width <= 0 || height <= 0) return;
		if ((long)width * height < Reading.Count) {
			for (int y = y0; y < y0 + height; y++)
				for (int x = x0; x < x0 + width; x++)
					if (Reading.TryGetValue((x, y), out var readers)) Check(x, y, readers);
		}
		else foreach (var (at, readers) in Reading)
			if (at.X >= x0 && at.X < x0 + width && at.Y >= y0 && at.Y < y0 + height) Check(at.X, at.Y, readers);
		void Check(int x, int y, WatchedGround ground)
		{
			var raw = TerrainPrediction.ReadNative(x, y);
			if (ground.Native.SameForeground(raw)) return;
			// The raw tile may be repeated in a later viewport square after its matching
			// cast overlay has already been removed. Compare only a new host transition.
			ground.Native = raw;
			if (TerrainPrediction.ExpectedGround(x, y, raw)) return;
			if (TerrainPrediction.TryLocalChange(x, y, out var current) && current.SameForeground(raw)) return;
			foreach (var (key, reads) in ground.Readers)
				if (reads.Changed(raw, false, SealedAge(key), out var read)) ChangedRead(x, y, key, read, raw, "changed native region");
		}
	}
	private static void ChangedRead(int x, int y, CastEventKey key, CastGroundReads.Sample read, PredictedTerrainTile actual, string reason)
	{
		if (!QueueFrom(key, Histories.TryGetValue(key,out var history) ? history.BeforeRead(read.Age) : read.Order)) return;
		Diagnostics.RuntimeTestHooks.CastCorrection?.Invoke(key, "ground/" + reason, read.Age);
		Diagnostics.RuntimeTestHooks.CastGroundDifference?.Invoke(key, x, y, read, actual, reason);
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_ground_difference", new { key, x, y, read.Age, reason,
				before = read.Raw.Pixels, prediction = read.Expected.Pixels, actual = actual.Pixels, read.Rays, read.Whole, read.Presence });
	}
	internal static bool OwnsCompleted(CastEventKey key) => Histories.TryGetValue(key, out var history) && history.OwnsFinishedColour;
	internal static void FinishEffect(CastEventKey key)
	{
		if (!EffectTiles.Remove(key, out var tiles)) return;
		foreach (var at in tiles)
			if (Reading.TryGetValue(at, out var ground) && ground.Readers.Remove(key) && ground.Readers.Count == 0) Reading.Remove(at);
	}
	internal static bool HasTerminalSample(CastEventKey key) => Histories.TryGetValue(key, out var history) && history.FormalDeath;
	internal static bool Abandoned(CastEventKey key) => _graph.Retired(key);
	internal static bool Abandoned(CastStamp stamp) => stamp != null &&
		(_graph.Retired(stamp.Key) || stamp.HasTerminalParent &&
			_graph.RetiredTerminal(stamp.Key.Cast, stamp.TerminalParentHigh, stamp.TerminalParentLow, stamp.TerminalSite, stamp.TerminalOrdinal));
	internal static bool AbandonedForFormal(CastEventKey key) => _graph.RetiredOrUnborn(key);
	internal static void Drawn(NoitaEntity entity)
	{
		if (CastPredictionBridge.TryKey(entity, out var key) && entity.First<ProjectileBehaviour>() != null) History(key).Drawn = true;
	}
	internal static void RejectConsumers(CastInputKey input, OwnerSpellWorld world)
	{
		var consumers = _graph.WithdrawForeignConsumers(input);
		if (consumers.Count != 0) world.Withdraw(consumers);
	}
	internal static void Forget(CastInputKey input)
	{
		CastOwnerGround.Forget(input);
		TerrainPrediction.CloseGround(input);
		OwnerCastRuntime.World?.ForgetScriptTime(input);
		OwnerCastRuntime.World?.ScriptState.Forget(input);
		OwnerCastRuntime.World?.ForgetLuaDraws(input);
		OwnerCastRuntime.World?.ForgetLevitationColour(input);
		_graph.Forget(input);
		foreach (var key in EffectTiles.Keys) if (key.Cast == input) EffectTiles.Remove(key);
		Tracked.Remove(input); Bound.RemoveWhere(key => key.Cast == input);
		if (Tracked.Count == 0 && !Closing.Any(key => key != input)) TerrainPrediction.OrderGroundReads(false);
		foreach (var key in Histories.Keys) if (key.Cast == input) Histories.Remove(key);
		foreach (var key in CorrectFrom.Keys) if (key.Cast == input) CorrectFrom.Remove(key);
		if (!ReadTiles.Remove(input, out var tiles)) return;
		foreach (var tile in tiles) {
			if (!Reading.TryGetValue(tile, out var ground)) continue;
			foreach (var key in ground.Readers.Keys) if (key.Cast == input) ground.Readers.Remove(key);
			if (ground.Readers.Count == 0) Reading.Remove(tile);
		}
	}
	internal readonly struct Step : IDisposable
	{
		private readonly bool _active;
		private readonly Trace _previous;
		private readonly CastEventKey? _previousEffect;
		internal Step(ProjectileBehaviour shot)
		{
			_previous = _current; _previousEffect = _effect; _effect = null;
			CastEventKey key = default;
			_active = Main.netMode != NetmodeID.SinglePlayer && CastPredictionBridge.TryKey(shot.Entity, out key);
			if (!_active) { _current = null; return; }
			if (!Steps.TryGetValue(shot, out _current)) Steps.Add(shot, _current = new(shot, key));
			_current.Flags = 0; _current.Targets = _current.Blasts = 0; _current.TileX = _current.TileY = 0; _current.Read = false;
		}
		public void Dispose()
		{
			var done = _current; _current = _previous; _effect = _previousEffect;
			if (_active) Capture(done);
		}
	}
	private static void Capture(Trace trace)
	{
		var shot = trace.Shot;
		var sample = new CastTrajectory(shot.Age, shot.Entity.X, shot.Entity.Y,
			trace.Flags | (shot.Entity.Alive ? 0 : CastContact.Death), trace.TileX, trace.TileY, trace.Targets, trace.Blasts);
		if (trace.LastSample is { } previous && sample.Flags == CastContact.Death && previous.Age == sample.Age)
			sample = previous with { Flags = previous.Flags | CastContact.Death, X = sample.X, Y = sample.Y };
		trace.LastSample = sample;
		Diagnostics.RuntimeTestHooks.CastFlightStep?.Invoke(shot.Entity, trace.Key, sample);
		if (shot.World.IsPrivateCast) {
			if (CastOwnerGround.HasLocal(trace.Key.Cast)) return;
			var history = History(trace.Key);
			if (!history.Drafting) DraftFlights.Add(trace.Key);
			if (history.StageLocal(sample, _graph.NextOrder())) ChangedFlight(trace.Key, history);
			return;
		}
		if (!sample.Publish || CastOwnerGround.Delegated(trace.Key.Cast)) return;
		if (Delegated.TryGetValue(trace.Key.Cast, out var remote) && (remote.Whole || remote.Keys.Contains(trace.Key))) return;
		if (!Outgoing.TryGetValue(trace.Key.Cast, out var batch))
			Outgoing[trace.Key.Cast] = batch = Batches.TryPop(out var recycled) ? recycled : new();
		batch.Add(trace.Key, sample);
	}
	internal static void FinishOwnerFlights()
	{
		foreach (var key in DraftFlights)
			if (Histories.TryGetValue(key, out var history) && history.FinishLocal()) ChangedFlight(key, history);
		DraftFlights.Clear();
		FlushLocal();
	}
	private static CastTrajectoryHistory History(CastEventKey key)
	{
		if (!Histories.TryGetValue(key, out var history)) Histories[key] = history = new();
		return history;
	}
	internal static void WorldHit(Vector2 position, Point? tile, bool bounced)
	{
		if (_current is not { } trace) return;
		trace.Flags |= CastContact.World | (bounced ? CastContact.Bounce : 0);
		trace.TileX = tile?.X ?? (int)MathF.Floor(position.X / WorldScale.TileWorldPixels);
		trace.TileY = tile?.Y ?? (int)MathF.Floor(position.Y / WorldScale.TileWorldPixels);
	}
	internal static void Hit(NoitaEntity target, NoitaComponent box, bool deflected = false)
	{
		if (_current is not { } trace) return;
		trace.Flags |= CastContact.Target;
		if (deflected) trace.Flags |= CastContact.Bounce;
		if (CastPredictionBridge.TryKey(target, out var key)) {
			// Spell-created targets can have different local entity ids.
			trace.Targets = unchecked(trace.Targets * NoitaHashing.Fnv64Prime ^ key.PathHigh ^ key.PathLow);
		}
		else trace.Targets = CastTrajectory.TargetDigest(trace.Targets, target.PersistentId, target.Id);
		trace.Targets = unchecked(trace.Targets * NoitaHashing.Fnv64Prime ^ CastEvents.ComponentIdentity(box));
	}
	internal static void Trigger() { if (_current != null) _current.Flags |= CastContact.Trigger; }
	internal static void AdmittedBlast(CastEventKey? key)
	{
		if (_current is not { } trace || key is not { } blast) return;
		trace.Flags |= CastContact.Explosion;
		trace.Blasts = CastTrajectory.Digest(trace.Blasts, blast);
		Diagnostics.RuntimeTestHooks.CastProjectileBlast?.Invoke(trace.Shot.Entity,blast);
	}
	internal static void Died(ProjectileBehaviour shot)
	{
		if (_current?.Shot == shot) { _current.Flags |= CastContact.Death; return; }
		if (Main.netMode == NetmodeID.SinglePlayer || !CastPredictionBridge.TryKey(shot.Entity, out var key)) return;
		if (!Steps.TryGetValue(shot, out var trace)) Steps.Add(shot, trace = new(shot, key));
		trace.Flags = CastContact.Death;
		trace.Targets = trace.Blasts = 0;
		Capture(trace);
	}

	internal static void HandOverReflectedShot(NoitaEntity entity)
	{
		if (Main.netMode != NetmodeID.Server || CastPredictionBridge.Registration(entity) is not { WandProjectileRoot: true } root ||
			CastOwner(root.Key.Cast) is not { } owner) return;
		var key = root.Key;
		CastOwnerGround.RetireWandRoot(owner, key);
		if (!Delegated.TryGetValue(key.Cast, out var remote)) Delegated[key.Cast] = remote = new(owner);
		if (!remote.Whole && remote.Keys.Add(key)) SendHandover(owner, key.Cast, [key]);
	}

	private static NetworkPeer CastOwner(CastInputKey input) => NetworkSession.Peers.Values.FirstOrDefault(peer =>
		peer.Guard.Ready && peer.Guard.ActorSession == input.ActorSession && peer.Guard.World.Session == input.WorldSession);

	internal static void FlushServer()
	{
		foreach (var (input, handover) in Delegated)
			if (!NetworkSession.Peers.TryGetValue(handover.Peer.Guard.Sender, out var peer) || peer != handover.Peer ||
				CastPredictionBridge.Finished(peer, input)) Delegated.Remove(input);
		BytesLeft.Clear();
		foreach (var (cast, batch) in Outgoing) {
			var owner = CastOwner(cast);
			if (owner != null) SendTrajectory(owner, cast, batch);
			batch.Clear();
			if (Batches.Count < 32) Batches.Push(batch);
		}
		Outgoing.Clear();
	}

	private static void SendHandover(NetworkPeer owner, CastInputKey cast, IReadOnlyCollection<CastEventKey> keys) =>
		NetworkSession.Send(owner, PacketKind.CastTrajectorySample, writer => {
			cast.Write(writer);
			writer.Write((ushort)(HandoverBit | keys.Count));
			foreach (var key in keys) { writer.Write(key.PathHigh); writer.Write(key.PathLow); }
		});

	private static void SendTrajectory(NetworkPeer owner, CastInputKey cast, CastTrajectoryBatch batch)
	{
		if (!BytesLeft.TryGetValue(owner, out int balance)) {
			long now = Environment.TickCount64;
			// Protect the owner's collision receipts while reserving most of the ordinary replication allowance for
			// terrain, actors and material handoff, even when a build creates hundreds of projectiles at once.
			int available = Math.Min(owner.Budget.Available(now), ReplicationTraffic.Server.Available(now));
			balance = Math.Clamp(available, 1024, ReplicationTraffic.PlayerRate / 60);
		}
		const int envelope = Protocol.Header + 5 + 40 + 2;
		batch.Select(Math.Max(0, balance - envelope * 2));
		if (batch.WholeInput || batch.Handovers.Count != 0) {
			if (!Delegated.TryGetValue(cast, out var remote)) Delegated[cast] = remote = new(owner);
			remote.Whole |= batch.WholeInput;
			remote.Keys.UnionWith(batch.Handovers);
			SendHandover(owner, cast, batch.Handovers);
			balance -= envelope + 16 * batch.Handovers.Count;
		}
		var selected = batch.Selected;
		for (int i = 0; i < selected.Count; i += PerPacket) {
			int count = Math.Min(PerPacket, selected.Count - i);
			NetworkSession.Send(owner, PacketKind.CastTrajectorySample, writer => {
				cast.Write(writer); writer.Write((ushort)count);
				for (int k = i; k < i + count; k++) {
					var row = selected[k];
					writer.Write(row.Key.PathHigh); writer.Write(row.Key.PathLow); row.Point.Write(writer);
					balance -= 16 + row.Point.WireBytes;
				}
			});
			balance -= envelope;
		}
		BytesLeft[owner] = balance;
	}
	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var input = CastInputKey.Read(reader);
		int header = reader.ReadUInt16(), count = header & ~HandoverBit;
		bool handover = (header & HandoverBit) != 0;
		if (!input.IsValid || input.WorldSession != peer.Guard.World.Session || input.ActorSession != peer.Guard.ActorSession ||
			count > PerPacket || !handover && count == 0) throw new InvalidDataException("cast trajectory owner");
		if (handover) {
			var keys = new CastEventKey[count];
			for (int i = 0; i < count; i++) keys[i] = new(input, reader.ReadUInt64(), reader.ReadUInt64());
			Protocol.End(reader);
			if (!Tracked.Contains(input) || OwnerCastRuntime.World is not { } world) return;
			if (count == 0) world.Defer(input, new InvalidOperationException("cast trajectory exceeded its delivery budget"));
			else {
				foreach (var key in keys)
					if (QueueFrom(key, 0)) Diagnostics.RuntimeTestHooks.CastCorrection?.Invoke(key, "budget/trajectory", -1);
				FlushLocal();
			}
			return;
		}
		var rows = new (CastEventKey Key, CastTrajectory Point)[count];
		for (int i = 0; i < count; i++)
			rows[i] = (new(input, reader.ReadUInt64(), reader.ReadUInt64()), CastTrajectory.Read(reader));
		Protocol.End(reader);
		if (OwnerCastRuntime.World == null || !Tracked.Contains(input)) return;
		foreach (var row in rows) {
			if (Abandoned(row.Key)) continue;
			var history = History(row.Key);
			if (history.Formal(row.Point)) ChangedFlight(row.Key, history);
		}
		FlushLocal();
	}
	private static void ChangedFlight(CastEventKey key, CastTrajectoryHistory history)
	{
		if (!QueueFrom(key, history.AfterSeal)) return;
		Diagnostics.RuntimeTestHooks.CastFlightDifference?.Invoke(key, history.FirstDifference);
		Diagnostics.RuntimeTestHooks.CastCorrection?.Invoke(key, "flight/" + history.FirstDifference.Reason,
			history.FirstDifference.Local?.Age ?? history.FirstDifference.Formal?.Age ?? -1);
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_trajectory_difference", new { key, history.FirstDifference, history.SealedThrough });
	}
	internal static void FlushLocal()
	{
		if (Pending.Count == 0 || OwnerCastRuntime.World is not { } world) return;
		var affected = _graph.WithdrawAffected(Pending, PendingFrom, world.AttachedReaders);
		var causes = Diagnostics.RuntimeTestHooks.CastFlightRetired != null ? Pending.ToArray() : null;
		if (affected.LogicalCount != 0) Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_withdraw", new { roots = Pending.ToArray(), branches = affected.LogicalCount });
		Pending.Clear(); PendingFrom.Clear();
		if (affected.Count == 0) return;
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_trajectory_withdraw", new { branches = affected.LogicalCount, frame = Main.GameUpdateCount });
		world.Withdraw(affected, causes);
		if (affected.Count > Histories.Count) {
			foreach (var (key, h) in Histories)
				if (affected.Contains(key)) h.Diverged = true;
		}
		else {
			foreach (var key in affected)
				if (Histories.TryGetValue(key, out var h)) h.Diverged = true;
		}
	}
	internal static void Handoff(CastEventKey key, Vector2 position)
	{
		CorrectFrom[key] = position;
		if (CastPredictionBridge.TryFormalColour(key, out int id, out var at)) FormalColour(key, id, at);
	}
	internal static void FormalColour(CastEventKey key, int id, Vector2 position)
	{
		if (CorrectFrom.Remove(key, out var old)) Fades[id] = (old - position, Main.GameUpdateCount);
	}
	internal static Vector2 DisplayOffset(int id)
	{
		if (!Fades.TryGetValue(id, out var fade)) return Vector2.Zero;
		ulong frames = Main.GameUpdateCount - fade.Frame;
		if (frames >= 4) { Fades.Remove(id); return Vector2.Zero; }
		return fade.Offset * ((4 - frames) / 4f);
	}
}
