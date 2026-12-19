using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's input while damage paths are not being followed.</summary>
public static class AnimalPanicInput
{
	public static int Direction(IEnumerable<NoitaComponent> controls)
	{
		int direction = 0;
		foreach (var c in controls) direction += (c.B("mButtonDownRight") ? 1 : 0) - (c.B("mButtonDownLeft") ? 1 : 0);
		return direction;
	}
	public static void Walk(IEnumerable<NoitaComponent> controls, int direction, bool up, long frame)
	{
		foreach (var c in controls) {
			c.Set("mButtonDownLeft", direction < 0); c.Set("mButtonDownRight", direction > 0); c.Set("mButtonDownUp", up);
			if (up) c.Set("mButtonFrameUp", frame);
		}
	}
	public static void Run(IEnumerable<NoitaComponent> controls, bool run)
	{
		foreach (var c in controls) c.Set("mButtonDownRun", run);
	}
	public static void Burning(NoitaComponent animal, AnimalTaskStack tasks, IReadOnlyList<NoitaComponent> controls, Func<int> random15)
	{
		long frame = animal.World.Frame;
		if (random15() % 2001 == 0) tasks.Push(animal, 0, random15() % 151 + 30);
		else if (Direction(controls) == 0) Walk(controls, (random15() & 1) == 0 ? 1 : -1, false, frame);
		Run(controls, true);
		if (random15() % 2001 < 100) Walk(controls, -Direction(controls), true, frame);
	}
	public static void EscapeWithoutPath(IReadOnlyList<NoitaComponent> controls, long frame, float awayX, Func<int> random15)
	{
		if (frame % 10 != 0 || (random15() & 3) != 0) return;
		Walk(controls, awayX < 0 ? -1 : 1, false, frame); Run(controls, true);
	}
}
