using System;
using System.Collections.Generic;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Client inventory chooses possession; a known item's runtime stays with its identity.</summary>
public sealed class WandOwnership
{
	private const long ReconnectMilliseconds = 60_000;

	public sealed class Entry(WandState state, uint revision)
	{
		public WandState State = state;
		public uint Revision = revision;
		public long? LastCastAt;
	}
	private readonly Dictionary<Guid, Entry> _items = new();
	public Entry Adopt(Guid id, WandState incoming, uint revision)
	{
		if (id == Guid.Empty) throw new ArgumentException("wand identity");
		if (!_items.TryGetValue(id, out var e)) _items[id] = e = new(incoming, revision);
		return e;
	}
	public void Clear() => _items.Clear();

	/// <summary>A portable character can be older than a recent cast whose reply did not reach it.</summary>
	public void BeginPortableSession(Guid id, WandState incoming, uint revision, long now)
	{
		if (!_items.TryGetValue(id, out var known))
			return;
		if (known.Revision > revision && known.LastCastAt is long castAt && now - castAt is >= 0 and <= ReconnectMilliseconds &&
			CastLayout.Fingerprint(known.State) == CastLayout.Fingerprint(incoming))
			return;
		_items.Remove(id);
	}
}
