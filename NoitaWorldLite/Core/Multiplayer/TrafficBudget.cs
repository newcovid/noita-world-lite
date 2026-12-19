using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

public interface ITrafficBudget
{
	int Available(long now);
	bool Spend(int bytes, long now);
	void Charge(int bytes, long now);
}

/// <summary>
/// A short token bucket bounds bursts as well as sustained traffic. Time is monotonic milliseconds; a time before the last
/// one seen counts as no time passed (callers read the clock at different points of one update, and a send in between
/// charges at its own reading).
/// </summary>
public sealed class TrafficBudget : ITrafficBudget
{
	private readonly int _bytesPerSecond, _burst;
	private double _tokens;
	private long _last;

	public TrafficBudget(int bytesPerSecond, int burst, long now)
	{
		if (bytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
		if (burst <= 0) throw new ArgumentOutOfRangeException(nameof(burst));
		_bytesPerSecond = bytesPerSecond;
		_burst = burst;
		_tokens = burst;
		_last = now;
	}

	public int Available(long now)
	{
		if (now <= _last)
			return (int)Math.Max(0, _tokens);
		_tokens = Math.Min(_burst, _tokens + (now - _last) * _bytesPerSecond / 1000.0); _last = now;
		return (int)Math.Max(0, _tokens);
	}
	public bool Spend(int bytes, long now)
	{
		if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
		if (Available(now) < bytes) return false;
		_tokens -= bytes; return true;
	}
	public void Charge(int bytes, long now) { if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes)); Available(now); _tokens -= bytes; }
}

/// <summary>Only the latest pending version of a key occupies the queue; age starts with its first unsent change.</summary>
public sealed class LatestQueue<TKey, TValue>(int capacity) where TKey : notnull
{
	private readonly Dictionary<TKey, (TValue Value, long Since)> _items = new();
	public int Count => _items.Count;
	public IEnumerable<KeyValuePair<TKey, (TValue Value, long Since)>> Items => _items;
	public long Since(TKey key, long fallback) => _items.TryGetValue(key, out var value) ? value.Since : fallback;
	public bool Put(TKey key, TValue value, long now)
	{
		if (_items.TryGetValue(key, out var old)) { _items[key] = (value, old.Since); return true; }
		if (_items.Count >= capacity) return false;
		_items[key] = (value, now); return true;
	}
	public void Remove(TKey key) => _items.Remove(key);
	public void Clear() => _items.Clear();
}
