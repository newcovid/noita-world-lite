using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>AnimalAI's interrupted jobs and their remaining timers.</summary>
public sealed class AnimalTaskStack
{
	private readonly Stack<(int State, int Remaining)> _saved = new();
	public int Count => _saved.Count;
	public bool Contains(int state)
	{
		foreach (var task in _saved) if (task.State == state) return true;
		return false;
	}
	// The native lifecycle callback receives 1 before a push and 0 after a pop.
	public Action<int, bool> Lifecycle { get; set; }

	public bool Push(NoitaComponent animal, int state, int duration)
	{
		if (animal.I("ai_state") == state) return false;
		int frame = unchecked((int)animal.World.Frame);
		Lifecycle?.Invoke(state, true);
		_saved.Push((animal.I("ai_state"), unchecked(animal.I("ai_state_timer") - frame)));
		animal.Set("ai_state", state);
		animal.Set("mAiStateLastSwitchFrame", frame);
		animal.Set("ai_state_timer", duration == 0 ? 0 : unchecked(frame + duration));
		return true;
	}

	public void Pop(NoitaComponent animal)
	{
		int state = animal.I("ai_state"), frame = unchecked((int)animal.World.Frame);
		animal.Set("mAiStatePrev", state);
		if (!_saved.TryPop(out var previous)) {
			animal.Set("ai_state", 0);
			animal.Set("ai_state_timer", 0);
			return;
		}
		animal.Set("mAiStateLastSwitchFrame", frame);
		animal.Set("ai_state", previous.State);
		animal.Set("ai_state_timer", unchecked(frame + previous.Remaining));
		Lifecycle?.Invoke(state, false);
	}

	/// <summary>At most one job expires before this frame's perception and dispatch; equality stays alive.</summary>
	public bool Expire(NoitaComponent animal)
	{
		int timer = animal.I("ai_state_timer");
		if (timer <= 0 || timer >= animal.World.Frame) return false;
		Pop(animal);
		return true;
	}
}
