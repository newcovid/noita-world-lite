using System.Collections.Generic;

namespace NoitaWorld.Core.Data;

/// <summary>Lifetime of the original dose-managed modifier and its separately timed copies.</summary>
internal sealed class OpticalIngestionTimeline
{
	internal const uint MaxEncoding = (1u << 25) - 1;
	private const int Bits = 5, MaxCount = (1 << Bits) - 1;

	private readonly record struct Modifier(int Index, uint Born, uint Lifetime, uint CueDelay, uint FoodPoisonFrames)
	{
		internal uint Age(uint tick) => unchecked(tick - Born);
		internal bool Alive(uint tick) => Age(tick) < Lifetime;
		internal bool CueDue(uint tick) => CueDelay != 0 && CueDelay < Lifetime && Age(tick) == CueDelay;
		internal bool UpdatesFoodPoisoning(uint tick) => Age(tick) > 0 && Age(tick) <= FoodPoisonFrames && Alive(tick);
	}

	private Modifier _managed;
	private bool _repeatNextUpdate;
	private List<Modifier> _timed;

	internal static int CountAt(uint profiles, int index) => (int)(profiles >> (index * Bits)) & MaxCount;

	internal uint Profiles(uint tick)
	{
		uint packed = 0;
		if (_managed.Alive(tick)) Add(_managed.Index);
		if (_timed != null)
			foreach (Modifier modifier in _timed)
				if (modifier.Alive(tick)) Add(modifier.Index);
		return packed;

		void Add(int index)
		{
			if (CountAt(packed, index) < MaxCount) packed += 1u << (index * Bits);
		}
	}

	internal int CountVisualCues(uint tick)
	{
		int count = _managed.CueDue(tick) ? 1 : 0;
		if (_timed != null)
			foreach (Modifier modifier in _timed)
				if (modifier.CueDue(tick)) count++;
		return count;
	}

	internal uint TicksUntilVisualCue(uint tick)
	{
		uint earliest = uint.MaxValue;
		Consider(_managed);
		if (_timed != null)
			foreach (Modifier modifier in _timed) Consider(modifier);
		return earliest;

		void Consider(Modifier modifier)
		{
			uint age = modifier.Age(tick);
			if (modifier.CueDelay < modifier.Lifetime && age < modifier.CueDelay)
				earliest = System.Math.Min(earliest, modifier.CueDelay - age);
		}
	}

	internal int FoodPoisoningUpdates(uint tick)
	{
		int count = _managed.UpdatesFoodPoisoning(tick) ? 1 : 0;
		if (_timed != null)
			foreach (Modifier modifier in _timed)
				if (modifier.UpdatesFoodPoisoning(tick)) count++;
		return count;
	}

	internal void Update(int index, uint lifetime, uint tick, uint cueDelay = 0, uint foodPoisonFrames = 0,
		bool allowBirth = true)
	{
		if (_timed != null)
			for (int i = _timed.Count - 1; i >= 0; i--)
				if (!_timed[i].Alive(tick)) _timed.RemoveAt(i);

		bool alive = _managed.Alive(tick);
		if (_repeatNextUpdate && alive && index == _managed.Index && lifetime > 0 && allowBirth) {
			// The retiring status still matched the next scan. Its first replacement now runs on its own clock.
			Keep(_managed);
			_managed = new(index, tick, lifetime, cueDelay, foodPoisonFrames);
			_repeatNextUpdate = false;
			return;
		}
		_repeatNextUpdate = false;
		if (alive && index == _managed.Index && lifetime > 0) return;
		if (alive) {
			uint age = _managed.Age(tick);
			uint remaining = _managed.Lifetime - age;
			Keep(_managed with { Lifetime = age + (remaining < 2 ? remaining : 2) });
			_repeatNextUpdate = remaining >= 2 && lifetime > 0 && allowBirth;
		}
		_managed = allowBirth ? new(index, tick, lifetime, cueDelay, foodPoisonFrames) : default;
	}

	internal void Clear()
	{
		_managed = default;
		_repeatNextUpdate = false;
		_timed?.Clear();
	}

	private void Keep(Modifier modifier) => (_timed ??= new()).Add(modifier);
}
