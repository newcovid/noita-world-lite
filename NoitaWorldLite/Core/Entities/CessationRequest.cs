using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Consumes the request written by gun_actions.lua after the action has finished writing its lifetime.</summary>
public static class CessationRequest
{
	public static int Consume(NoitaComponent platform)
	{
		if (platform?.B("mCessationDo") != true) return 0;
		platform.Set("mCessationDo", false);
		double lifetime = platform.D("mCessationLifetime", 20);
		return double.IsFinite(lifetime) ? (int)Math.Clamp(Math.Truncate(lifetime), 1, int.MaxValue) : 20;
	}
}
