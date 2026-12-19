using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// One peer's sent and acknowledged chunk baselines. The host owns capture, encoding, transport and its shared
/// traffic budgets; this object owns the baseline transitions. Times are supplied by the host's monotonic clock.
/// </summary>
public sealed class ProjectionDelivery
{
	private Dictionary<ChunkKey, ChunkProjection> _chunks = new();
	private Dictionary<ChunkKey, ChunkProjection> _previous;
	private IReadOnlyDictionary<ChunkKey, ChunkProjection> _publishing;
	private readonly HashSet<ChunkKey> _forceFull = new();
	public IReadOnlyDictionary<ChunkKey, ChunkProjection> Chunks => _chunks;
	public IReadOnlyDictionary<ChunkKey, ChunkProjection> Previous => _previous;
	public IReadOnlySet<ChunkKey> ForceFull => _forceFull;
	public uint Revision { get; private set; }
	public uint Applied { get; private set; }
	/// <summary>Last revision with a complete, hash-checked client ACK. Recovery can advance Applied without one.</summary>
	public uint LastAcknowledgedRevision { get; private set; }
	public ulong Hash { get; private set; }
	public ulong AckedHash { get; private set; }
	public long AckAt { get; private set; }
	public long AckLag { get; private set; }
	public long PublishedAt { get; private set; }
	private uint _transmitted;
	public bool AwaitingTransport => AwaitingAck && Revision != _transmitted;
	public long FactsThrough { get; private set; }
	public long RecoverAt { get; private set; }
	public int RecoverCount { get; private set; }
	public bool BaselineStarted { get; private set; }
	public bool InitialReady { get; private set; }
	public bool AwaitingAck => Applied != Revision;
	public IReadOnlyDictionary<ChunkKey, ChunkProjection> AppliedChunks => AwaitingAck ? _previous : _chunks;

	public bool StartBaseline()
	{
		if (BaselineStarted) return false;
		BaselineStarted = true;
		return true;
	}

	/// <summary>Called before Begin is sent, at the existing hash-budget accounting point.</summary>
	public void BeginBatch(IReadOnlyDictionary<ChunkKey, ChunkProjection> next)
	{
		if (AwaitingAck || _publishing != null) throw new InvalidOperationException("projection batch already in flight");
		_publishing = next ?? throw new ArgumentNullException(nameof(next));
		Revision = Protocol.Next(Revision);
		Hash = ReplicaWorld.Digest(next);
	}

	/// <summary>Called after Commit is sent. Ownership of next transfers here; the host must not mutate it afterwards.</summary>
	public void Published(Dictionary<ChunkKey, ChunkProjection> next, long now, long matterFrame, bool scheduled = false)
	{
		if (_publishing == null || !ReferenceEquals(_publishing, next)) throw new InvalidOperationException("projection commit without its begin");
		_publishing = null;
		FactsThrough = Math.Max(FactsThrough, matterFrame);
		_previous = _chunks;
		_chunks = next;
		if (!scheduled) Transmitted(now);
		else if (AwaitingTransport) PublishedAt = now;
	}

	/// <summary>The receiver's opportunity to acknowledge begins when its Commit actually leaves.</summary>
	public void Transmitted(long now) { _transmitted = Revision; PublishedAt = now; }

	/// <summary>
	/// Accepts the ACK header before the host reads its readiness and age payload. Previous remains available until
	/// that payload has been validated, matching the protocol's existing partial-read/error boundary.
	/// </summary>
	public void Acknowledge(uint revision, ulong hash, long now)
	{
		if (revision != Revision || hash != Hash) throw new InvalidDataException("projection acknowledgement");
		Applied = revision; AckedHash = hash; AckAt = now; AckLag = now - PublishedAt;
	}

	public bool MarkReady(bool ready)
	{
		if (!ready || InitialReady) return false;
		InitialReady = true;
		return true;
	}

	public void CompleteAcknowledgement()
	{
		LastAcknowledgedRevision = Applied;
		_previous = null;
	}
	public void ForgetForcedOutside(ChunkRect interest) => _forceFull.RemoveWhere(k => !interest.Contains(k));
	public void Sent(ChunkKey key) => _forceFull.Remove(key);
	public void RefreshInterest(IEnumerable<ChunkKey> captureMembers) => _forceFull.UnionWith(captureMembers);

	public void Recover(uint revision, bool reset, long now)
	{
		if (revision != Revision || _previous == null) throw new InvalidDataException("recovery batch");
		if (now - RecoverAt > 5000) { RecoverAt = now; RecoverCount = 0; }
		if (++RecoverCount > 4) throw new InvalidDataException("recovery rate");
		foreach (var pair in _chunks)
			if (_previous.GetValueOrDefault(pair.Key) != pair.Value) _forceFull.Add(pair.Key);
		_chunks = _previous; _previous = null; Applied = revision; Hash = ReplicaWorld.Digest(_chunks);
		// The wire recovery hash describes the rolled-back baseline before a requested reset clears it.
		// FactsThrough and InitialReady retain their stream-wide high-water marks.
		if (reset) _chunks.Clear();
	}
}
