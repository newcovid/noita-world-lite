using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

internal readonly record struct FungalMaterialPair(ushort Source, ushort Target);
internal readonly record struct FungalMaterialAlias(ushort Source, ushort CopiedSlot, ushort Effective);

/// <summary>Effective definitions for original material slots, replayed in the order the shifts happened.</summary>
internal sealed class FungalMaterialProfiles
{
	private readonly ushort[] _slots;
	private readonly List<FungalMaterialAlias> _aliases;

	internal FungalMaterialProfiles(int count) : this(new ushort[count], new()) { }
	private FungalMaterialProfiles(ushort[] slots, List<FungalMaterialAlias> aliases) => (_slots, _aliases) = (slots, aliases);

	internal int Count => _slots.Length;
	internal int AliasCount => _aliases.Count;
	internal FungalMaterialAlias Alias(int index) => _aliases[index];
	internal ushort Slot(ushort source) => _slots[source] is > 0 and var slot ? slot : source;
	internal ushort SourceOf(ushort slot) => slot < Count ? slot : _aliases[slot - Count].Source;
	internal ushort EffectiveOf(ushort slot) => slot < Count ? slot : _aliases[slot - Count].Effective;
	internal ushort Effective(ushort source) => EffectiveOf(Slot(source));
	internal bool Shifted(ushort source) => _slots[source] != 0;
	internal FungalMaterialProfiles Copy() => new((ushort[])_slots.Clone(), new(_aliases));

	internal bool Extends(FungalMaterialProfiles previous)
	{
		if (Count != previous.Count || AliasCount < previous.AliasCount) return false;
		for (int index = 0; index < previous.AliasCount; index++)
			if (Alias(index) != previous.Alias(index)) return false;
		return true;
	}

	internal void Apply(IReadOnlyList<FungalMaterialPair> pairs)
	{
		if (pairs.Count > ushort.MaxValue - Count - AliasCount)
			throw new ArgumentException("Too many fungal material aliases", nameof(pairs));
		foreach (var pair in pairs)
			if (pair.Source == 0 || pair.Target == 0 || pair.Source >= Count || pair.Target >= Count || pair.Source == pair.Target)
				throw new ArgumentException("Invalid fungal material pair", nameof(pairs));
		foreach (var pair in pairs) {
			// The target's current profile is copied once. Later shifts of its slot cannot change this copy.
			ushort target = Slot(pair.Target);
			_slots[pair.Source] = (ushort)(Count + AliasCount);
			_aliases.Add(new(pair.Source, target, EffectiveOf(target)));
		}
	}
}
