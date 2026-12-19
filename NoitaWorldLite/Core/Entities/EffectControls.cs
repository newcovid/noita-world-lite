using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Core.Entities;

/// <summary>game effect pass clears input, including jump intent, without writing character or body velocity.</summary>
public static class EffectControls
{
	private sealed class State
	{
		public long Until;
		public readonly Dictionary<NoitaComponent, bool> Enabled = new();
	}
	private static readonly ConditionalWeakTable<NoitaEntity, State> States = new();
	private static readonly string[] Buttons = { "Fire", "Fire2", "Action", "Left", "Right", "Up", "Down", "Jump",
		"Run", "Fly", "Dig", "ChangeItemR", "ChangeItemL", "Inventory", "Kick", "Eat" };
	// Direct electrical contact uses the installed electricity effect's rule, while XML callers pass its actual flag.
	public static bool DefaultDisables(string effect) => effect is "FROZEN" or "ELECTROCUTION";
	public static void Apply(NoitaEntity target, int frames)
	{
		if (target?.Alive != true || frames == 0) return;
		target = target.Root;
		State state = States.GetOrCreateValue(target);
		state.Until = Math.Max(state.Until, target.World.Frame + (frames < 0 ? int.MaxValue : frames));
	}
	public static int Remaining(NoitaEntity target)
	{
		if (target?.Alive != true) return 0;
		target = target.Root;
		int remaining = States.TryGetValue(target, out var state) ? (int)Math.Clamp(state.Until - target.World.Frame, 0, int.MaxValue) : 0;
		void Visit(NoitaEntity holder) {
			if (!holder.Alive) return;
			foreach (var effect in holder.ComponentsOf("GameEffectComponent"))
				if (effect.B("disable_movement")) remaining = Math.Max(remaining, effect.I("frames", -1) < 0 ? int.MaxValue : effect.I("frames"));
			foreach (var child in holder.Children) Visit(child);
		}
		Visit(target);
		return remaining;
	}
	public static bool Prepare(NoitaEntity target)
	{
		if (target == null) return false;
		target = target.Root;
		bool active = Remaining(target) > 0;
		if (active) {
			State state = States.GetOrCreateValue(target);
			foreach (var controls in target.ComponentsOf("ControlsComponent")) {
				state.Enabled.TryAdd(controls, controls.B("enabled", true));
				ClearButtons(controls);
			}
		}
		else if (States.TryGetValue(target, out var previous)) Restore(previous);
		return active;
	}
	public static void ClearButtons(NoitaComponent controls)
	{
		foreach (string button in Buttons) controls.Set("mButtonDown" + button, false);
		controls.Set("mButtonFrameFire", -1); controls.Set("mFlyingTargetY", 0);
		controls.Set("mJumpVelocity", default(Vec2)); controls.Set("enabled", false);
	}
	private static void Restore(State state)
	{
		foreach (var (controls, enabled) in state.Enabled) controls.Set("enabled", enabled);
		state.Enabled.Clear();
	}
	public static void Clear(NoitaEntity target)
	{
		if (target == null) return;
		target = target.Root;
		if (States.TryGetValue(target, out var state)) Restore(state);
		States.Remove(target);
	}
}
