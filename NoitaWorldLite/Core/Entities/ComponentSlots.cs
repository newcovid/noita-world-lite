using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Entities;

/// <summary>An engine system visits stable component slots in ascending order. Vacated slots are reused FIFO.</summary>
internal sealed class ComponentSlots : IReadOnlyList<NoitaComponent>
{
	private readonly List<NoitaComponent> _slots = new();
	private readonly Dictionary<NoitaComponent, int> _indices = new();
	private readonly Queue<int> _free = new();
	private const int MaxForecastSlots = 1024;
	private ReuseOrder _forecast;
	internal long ReuseRevision { get; private set; }
	public int Count => _slots.Count;
	public NoitaComponent this[int index] => _slots[index];
	internal ReadOnlySpan<NoitaComponent> AsSpan() => CollectionsMarshal.AsSpan(_slots);
	public List<NoitaComponent>.Enumerator GetEnumerator() => _slots.GetEnumerator();
	IEnumerator<NoitaComponent> IEnumerable<NoitaComponent>.GetEnumerator() => _slots.GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => _slots.GetEnumerator();

	internal void Add(NoitaComponent component)
	{
		if (!_indices.TryAdd(component, _free.TryPeek(out int slot) ? slot : _slots.Count)) return;
		if (_free.TryDequeue(out slot)) {
			_slots[slot] = component;
			ReuseChanged();
		} else _slots.Add(component);
	}

	internal void Remove(NoitaComponent component)
	{
		if (!_indices.Remove(component, out int index)) return;
		_slots[index] = null;
		_free.Enqueue(index);
		ReuseChanged();
	}

	private void ReuseChanged()
	{
		ReuseRevision++;
		_forecast = null;
	}

	internal ReuseOrder Forecast()
	{
		if (_free.Count > MaxForecastSlots) return null;
		if (_forecast != null) return _forecast;
		var released = _free.ToArray();
		var sorted = (int[])released.Clone();
		Array.Sort(sorted);
		var ranks = new ushort[released.Length];
		for (int i = 0; i < released.Length; i++) ranks[i] = (ushort)Array.BinarySearch(sorted, released[i]);
		return _forecast = new(ranks);
	}

	// Occupied formal slots stay in their original world. New slots follow all of the reusable ones.
	internal bool Follow(ReuseOrder order)
	{
		if (order == null || _indices.Count != 0) return false;
		_slots.Clear();
		_free.Clear();
		foreach (int rank in order.Ranks) {
			_slots.Add(null);
			_free.Enqueue(rank);
		}
		ReuseChanged();
		return true;
	}

	internal sealed class ReuseOrder(ushort[] ranks)
	{
		internal ReadOnlySpan<ushort> Ranks => ranks;
		internal static void Write(BinaryWriter writer, ReuseOrder order)
		{
			writer.Write(order == null ? ushort.MaxValue : (ushort)order.Ranks.Length);
			if (order != null) foreach (ushort rank in order.Ranks) writer.Write(rank);
		}

		internal static ReuseOrder Read(BinaryReader reader)
		{
			int count = reader.ReadUInt16();
			if (count == ushort.MaxValue) return null;
			if (count > MaxForecastSlots || count > (reader.BaseStream.Length - reader.BaseStream.Position) / sizeof(ushort))
				throw new InvalidDataException("projectile reuse order size");
			var ranks = new ushort[count];
			Span<bool> found = stackalloc bool[count];
			found.Clear();
			for (int i = 0; i < count; i++) {
				ushort rank = reader.ReadUInt16();
				if (rank >= count || found[rank]) throw new InvalidDataException("projectile reuse order rank");
				found[rank] = true;
				ranks[i] = rank;
			}
			return new(ranks);
		}
	}
}
