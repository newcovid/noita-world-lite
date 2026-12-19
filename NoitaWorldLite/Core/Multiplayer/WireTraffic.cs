using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Bytes handed to the transport during any one second of the monotonic clock.
/// A four-millisecond bucket expires only when its last possible send is a full second old.</summary>
public sealed class WireTrafficWindow
{
	private const int Slices = 250, Slots = Slices + 1;
	private readonly int _capacity;
	private readonly long _width;
	private readonly int[] _amounts;
	private long _head = -1;
	private int _sum;

	public WireTrafficWindow(int capacity, long frequency)
	{
		if (capacity < 1 || frequency < 1) throw new ArgumentOutOfRangeException();
		_capacity = capacity;
		_width = (frequency + Slices - 1) / Slices;
		_amounts = new int[Slots];
	}

	private void Advance(long timestamp)
	{
		long bin = timestamp / _width;
		if (bin <= _head) return;
		if (bin - _head >= Slots || _head < 0) {
			_sum = 0;
			Array.Clear(_amounts);
		} else {
			for (long i = _head + 1; i <= bin; i++) {
				int slot = (int)(i % Slots);
				_sum -= _amounts[slot];
				_amounts[slot] = 0;
			}
		}
		_head = bin;
	}

	private void Charge(long at, int bytes)
	{
		Advance(at);
		int slot = (int)(_head % Slots);
		_sum += bytes;
		_amounts[slot] += bytes;
	}

	/// <summary>The caller serializes its player queues along with the permission check,
	/// actual transport call, and completed-send timestamp.</summary>
	public bool TrySend<T>(WireTrafficWindow player, int bytes, int playerReserve, int serverReserve,
		Func<long> clock, T packet, Action<T> transmit, out long sentAt)
	{
		if (bytes < 0 || playerReserve < 0 || serverReserve < 0) throw new ArgumentOutOfRangeException();
		sentAt = 0;
		long now = clock();
		player.Advance(now);
		if (bytes > player._capacity - playerReserve - player._sum) return false;
		Advance(now);
		if (bytes > _capacity - serverReserve - _sum) return false;
		transmit(packet);
		sentAt = clock();
		player.Charge(sentAt, bytes);
		Charge(sentAt, bytes);
		return true;
	}
}

/// <summary>Frozen packets retain their FIFO order. The independent owner movement and damage
/// acknowledgements can leave through a small reserved allowance while a world batch is queued.</summary>
public sealed class OrderedWireQueue<T>
{
	public readonly record struct Entry(T Value, int Bytes, long EnqueuedAt, bool Urgent);
	private readonly Queue<Entry> _ordered = new(), _urgent = new();
	public int Count => _ordered.Count + _urgent.Count;
	public long Bytes { get; private set; }
	public bool HasOrdered => _ordered.Count != 0;
	public long Oldest => Count == 0 ? 0 : Math.Min(_ordered.TryPeek(out var a) ? a.EnqueuedAt : long.MaxValue,
		_urgent.TryPeek(out var b) ? b.EnqueuedAt : long.MaxValue);

	public void Put(T value, int bytes, long at, bool urgent)
	{
		(urgent ? _urgent : _ordered).Enqueue(new(value, bytes, at, urgent));
		Bytes += bytes;
	}

	public bool Peek(out Entry entry) => _urgent.TryPeek(out entry) || _ordered.TryPeek(out entry);
	public void Sent(Entry entry) { (entry.Urgent ? _urgent : _ordered).Dequeue(); Bytes -= entry.Bytes; }
	public void Clear() { _ordered.Clear(); _urgent.Clear(); Bytes = 0; }
}
