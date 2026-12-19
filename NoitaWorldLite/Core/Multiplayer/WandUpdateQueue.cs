using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Each held update offers exactly one input. Reliable delivery can buffer a short burst; a server update consumes at most one.</summary>
public readonly record struct WandUpdate(CastIntent Intent, uint Press, ulong Layout, bool Held)
{
	public CastTimeClaim Clock { get; init; }
	public bool SenderTerrain { get; init; }
	public int BackupMana { get; init; } = -1;
	public uint ManaAckedThrough { get; init; }
	public int UnackedBackupSpent { get; init; }
	internal long? AdmittedClock { get; init; }
	public void Write(BinaryWriter writer)
	{
		Intent.Write(writer);
		writer.Write(Press);
		writer.Write(Layout);
		writer.Write((byte)(Held ? SenderTerrain ? 3 : 1 : 0));
		if (Held) {
			Clock.Write(writer);
			writer.Write(BackupMana);
			writer.Write(ManaAckedThrough);
			writer.Write(UnackedBackupSpent);
		}
	}

	public static WandUpdate Read(BinaryReader reader)
	{
		var intent = CastIntent.Read(reader);
		uint press = reader.ReadUInt32();
		ulong layout = reader.ReadUInt64();
		byte held = reader.ReadByte();
		if (press == 0 || press > intent.Input || held is > 3 or 2) throw new InvalidDataException("wand input edge");
		CastTimeClaim clock = default;
		int backupMana = -1, unackedSpent = 0;
		uint manaAcked = 0;
		if (held != 0) {
			clock = CastTimeClaim.Read(reader);
			backupMana = reader.ReadInt32();
			manaAcked = reader.ReadUInt32();
			unackedSpent = reader.ReadInt32();
			if (backupMana is < -1 or > 1_000_000 || manaAcked >= intent.Input || unackedSpent is < 0 or > 1_000_000)
				throw new InvalidDataException("wand backup mana bounds");
		}
		return new(intent, press, layout, held != 0) {
			Clock = clock,
			SenderTerrain = held == 3,
			BackupMana = backupMana,
			ManaAckedThrough = manaAcked,
			UnackedBackupSpent = unackedSpent,
		};
	}
}

/// <summary>The queue is local to one authenticated connection. An attempt is identified even if a preceding one fails.</summary>
public sealed class WandUpdateQueue
{
	internal enum CastTiming { Ready, Cooldown, WaitForServer }
	private readonly record struct PaidCycle(ulong Layout, uint First, uint Current, long NativeReady, long? InputReady);
	public const int MaxQueued = 64;
	public const int RetainedResults = 256;
	private readonly Queue<(WandUpdate Update, long Expires)> _pending = new();
	private readonly Dictionary<uint, (CastInputKey Key, CastStatus Status)> _results = new();
	private readonly SortedSet<uint> _completed = new();
	private readonly Dictionary<Guid, PaidCycle> _revisions = new();
	private uint _press;
	private uint _lastOffered, _executing, _discardedThrough;
	public uint ResolvedThrough => _executing != 0 ? _executing - 1 :
		_pending.TryPeek(out var head) ? head.Update.Intent.Input - 1 : _lastOffered;
	private Guid _wand;
	private byte _slot;
	private ulong _layout;
	private long _lease, _lastFrame = long.MinValue;
	private long _headCooldown = long.MinValue;
	private bool _held;
	internal int Pending => _pending.Count;

	public CastStatus? Offer(WandUpdate update, long now)
	{
		var intent = update.Intent;
		_lastOffered = intent.Input;
		if (intent.Input == update.Press) {
			if (!update.Held || update.Press <= _press) throw new InvalidDataException("invalid new wand press");
			_press = update.Press;
			_wand = intent.Wand;
			_slot = intent.Slot;
			_layout = update.Layout;
			_held = true;
		}
		else {
			if (_press != update.Press || _wand != intent.Wand || _slot != intent.Slot || _layout != update.Layout)
				throw new InvalidDataException("wand press identity");
			if (!_held || now >= _lease) _held = false;
		}
		if (!update.Held) {
			_held = false;
			return null;
		}
		if (!_held || _pending.Count >= MaxQueued) return CastStatus.NotReady;
		_lease = now + WandTrigger.LeaseMilliseconds;
		_pending.Enqueue((update, _lease));
		return null;
	}

	internal bool Peek(long frame, long hostUpdate, long now, out WandUpdate update, out bool expired)
	{
		update = default;
		expired = false;
		if (_executing != 0 || frame == _lastFrame || !_pending.TryPeek(out var queued)) return false;
		// A step reserved by the authority stays pending through its authorized host update.
		// The wall-clock lease still bounds continued input and updates that have missed their slot.
		long scheduled = queued.Update.AdmittedClock ?? long.MinValue;
		update = queued.Update;
		expired = now >= queued.Expires && hostUpdate > scheduled && frame > _headCooldown;
		return true;
	}

	internal void WaitThroughNativeCooldown(long frame)
	{
		// The head has passed authority checks and is due on its input clock. A previous
		// late payment can make the same wand physically ready later than that input.
		if (_headCooldown == long.MinValue) _headCooldown = frame;
	}

	internal void Start(long frame, bool expired)
	{
		_executing = _pending.Dequeue().Update.Intent.Input;
		_headCooldown = long.MinValue;
		// Expired inputs may be rejected in order without consuming a firing update.
		if (!expired) _lastFrame = frame;
	}

	public bool Take(long frame, long now, out WandUpdate update, out bool expired)
	{
		if (!Peek(frame, frame, now, out update, out expired)) return false;
		Start(frame, expired);
		return true;
	}

	public bool TryResult(CastInputKey key, out CastStatus status)
	{
		if (_results.TryGetValue(key.Input, out var result) && result.Key == key) {
			status = result.Status;
			return true;
		}
		status = default;
		return false;
	}

	public bool Finish(CastInputKey key, CastStatus status)
	{
		if (key.Input == _executing) _executing = 0;
		if (key.Input <= _discardedThrough || !_results.TryAdd(key.Input, (key, status))) return false;
		_completed.Add(key.Input);
		if (_completed.Count > RetainedResults) {
			_discardedThrough = _completed.Min;
			_completed.Remove(_discardedThrough);
			_results.Remove(_discardedThrough);
		}
		return true;
	}

	// An unacknowledged cast may be the sole reason the wand revision is ahead. An intervening
	// inventory mutation, a different owner's cast or a changed layout invalidates the chain.
	public bool AllowsRevision(WandUpdate update, uint current) => update.Intent.Revision == current ||
		(_revisions.TryGetValue(update.Intent.Wand, out var known) && known.Current == current &&
		known.Layout == update.Layout && update.Intent.Revision >= known.First && update.Intent.Revision <= current);

	internal CastTiming Timing(WandUpdate update, uint revision, long frame, long nativeReady, long hostUpdate)
	{
		if (update.AdmittedClock is long clock && InputReady(update, revision, nativeReady) is long due) {
			if (clock < due) return CastTiming.Cooldown;
			if (frame < nativeReady) return CastTiming.WaitForServer;
		}
		if (frame < nativeReady) return CastTiming.Cooldown;
		return update.AdmittedClock > hostUpdate ? CastTiming.WaitForServer : CastTiming.Ready;
	}

	internal static bool ResolveOwnerAttempt(long frame, long nativeReady, long? admittedClock, long? inputReady, out long castFrame)
	{
		if (admittedClock is long clock && inputReady is long due) {
			if (clock < due) {
				castFrame = frame;
				return false;
			}
			// A due continuation input waits on the server until nativeReady and executes at that wand frame.
			castFrame = Math.Max(frame, nativeReady);
			return true;
		}
		castFrame = frame;
		return frame >= nativeReady;
	}

	internal long? InputReady(WandUpdate update, uint revision, long nativeReady) =>
		_revisions.TryGetValue(update.Intent.Wand, out var paid) && paid.Current == revision && paid.Layout == update.Layout &&
		paid.NativeReady == nativeReady && update.Intent.Revision >= paid.First && update.Intent.Revision <= revision ? paid.InputReady : null;

	public void CastApplied(WandUpdate update, uint before, uint after, long frame, long nativeReady)
	{
		uint first = before;
		if (_revisions.TryGetValue(update.Intent.Wand, out var known) && known.Layout == update.Layout && known.Current == before)
			first = known.First;
		if (!_revisions.ContainsKey(update.Intent.Wand) && _revisions.Count >= RetainedResults)
			_revisions.Clear();
		long? inputReady = update.AdmittedClock + Math.Max(0, nativeReady - frame);
		_revisions[update.Intent.Wand] = new(update.Layout, first, after, nativeReady, inputReady);
	}
}
