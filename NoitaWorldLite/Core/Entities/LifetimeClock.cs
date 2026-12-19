using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Lifetime initialization and per-frame lifetime gate.</summary>
public static class LifetimeClock
{
	/// <param name="random15">A uniform integer from 0 through 32767, as used by native initialization.</param>
	public static void Initialize(NoitaComponent component, long frame, int random15)
	{
		component.Set("creation_frame", frame);
		int lifetime = component.I("lifetime", -1);
		if (lifetime < 0) return;
		Vec2 range = component.V("randomize_lifetime");
		float min = Math.Min(range.X, range.Y), max = Math.Max(range.X, range.Y);
		// Truncate toward zero after sampling the inclusive lifetime range.
		int offset = (int)(random15 / NoitaRandom.LcgScale * (max - min) + min);
		component.Set("kill_frame", frame + lifetime + offset);
	}

	/// <summary>Changing lifetime enables/disables expiry without recomputing the initialized deadline.</summary>
	public static bool Expired(NoitaComponent component, long frame) =>
		component.I("lifetime", -1) >= 0 && frame >= (component.Get("kill_frame") is long deadline ? deadline : component.D("kill_frame"));

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public static bool ExpiredFast(long frame, int lifetime, long killFrame) => lifetime >= 0 && frame >= killFrame;

	/// <summary>Noita's normal-body white pulse during the last 179 frames, independent of fade_sprites.</summary>
	public static bool BodyWhite(NoitaComponent component, long frame)
	{
		if (component.I("lifetime", -1) < 0) return false;
		long left = (long)component.D("kill_frame") - frame;
		if (left is < 1 or >= 180) return false;
		int period = left < 15 ? 2 : left < 60 ? 5 : left < 120 ? 8 : 20;
		return left % period == 0;
	}
}
