using System;
using System.Collections;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>Resource children in registration order, with identities that last for this registry instance.</summary>
public sealed class LateSpriteChildren<T> : IReadOnlyList<LateSpriteChildren<T>.Child>
{
	public readonly record struct Child(ulong ChildId, T Payload);

	private readonly List<Child> _children = new();
	private ulong _lastChildId;

	public int Count => _children.Count;
	public Child this[int index] => _children[index];

	public ulong Append(T payload) => Insert(_children.Count, payload);

	/// <summary>Insert at 0..Count; any other integer position appends the new resource.</summary>
	public ulong Insert(int index, T payload)
	{
		ulong childId = checked(_lastChildId + 1);
		if (index < 0 || index > _children.Count) index = _children.Count;
		_children.Insert(index, new Child(childId, payload));
		_lastChildId = childId;
		return childId;
	}

	/// <summary>Remove the selected resource and preserve the relative order of its siblings.</summary>
	public bool Remove(ulong childId)
	{
		for (int i = 0; i < _children.Count; i++) {
			if (_children[i].ChildId != childId) continue;
			_children.RemoveAt(i);
			return true;
		}
		return false;
	}

	/// <summary>Clear membership while continuing this instance's identity sequence.</summary>
	public void Clear() => _children.Clear();

	public List<Child>.Enumerator GetEnumerator() => _children.GetEnumerator();
	IEnumerator<Child> IEnumerable<Child>.GetEnumerator() => GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
