using System;
using System.Collections;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>Entity tag membership. Changes on a registered entity also update its world's query order.</summary>
public readonly struct EntityTags : IReadOnlyCollection<string>
{
	private readonly NoitaEntity _owner;

	internal EntityTags(NoitaEntity owner) => _owner = owner;

	public int Count => _owner.TagCount;
	public bool Contains(string tag) => _owner.ContainsEntityTag(tag);
	public bool Add(string tag) => _owner.AddEntityTag(tag);
	public bool Remove(string tag) => _owner.RemoveEntityTag(tag);
	public void Clear() => _owner.ClearEntityTags();

	public void UnionWith(IEnumerable<string> tags)
	{
		if (tags == null) return;
		foreach (string tag in tags) _owner.AddEntityTag(tag);
	}

	public Enumerator GetEnumerator() => _owner.EnumerateEntityTags();
	IEnumerator<string> IEnumerable<string>.GetEnumerator() => GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

	public struct Enumerator : IEnumerator<string>
	{
		private readonly string[] _authored;
		private readonly string _t0, _t1, _t2;
		private readonly byte _inlineCount;
		private HashSet<string>.Enumerator _setEnum;
		private int _authoredIndex;
		private int _index;
		private readonly bool _useSet;
		private string _current;

		internal Enumerator(string[] authored, string t0, string t1, string t2, byte inlineCount, HashSet<string> set)
		{
			_authored = authored;
			_t0 = t0;
			_t1 = t1;
			_t2 = t2;
			_inlineCount = inlineCount;
			_authoredIndex = 0;
			_index = -1;
			_current = null;
			if (set != null) {
				_useSet = true;
				_setEnum = set.GetEnumerator();
			}
			else {
				_useSet = false;
				_setEnum = default;
			}
		}

		public string Current => _current;
		object IEnumerator.Current => _current;

		public bool MoveNext()
		{
			if (_useSet) {
				if (_setEnum.MoveNext()) {
					_current = _setEnum.Current;
					return true;
				}
				return false;
			}
			if (_authored != null && _authoredIndex < _authored.Length) {
				_current = _authored[_authoredIndex++];
				return true;
			}
			int next = _index + 1;
			if (next < _inlineCount) {
				_index = next;
				_current = next switch { 0 => _t0, 1 => _t1, _ => _t2 };
				return true;
			}
			return false;
		}

		public void Reset() => throw new NotSupportedException();

		public void Dispose()
		{
			if (_useSet)
				_setEnum.Dispose();
		}
	}
}
