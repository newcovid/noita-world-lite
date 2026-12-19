namespace NoitaWorld.Core.Lite;

public enum TabletThrowBlock : byte
{
	None,
	Cooldown,
	ActiveLimit,
}

/// <summary>Shared pacing and active-world entity limits for player-thrown Emerald Tablets.</summary>
public static class TabletThrowRules
{
	public const int ThrowCooldownFrames = 45;
	public const int MaxActivePerPlayer = 3;

	public static TabletThrowBlock Evaluate(ulong now, ulong nextAllowedFrame, int activeCount)
	{
		if (now < nextAllowedFrame) return TabletThrowBlock.Cooldown;
		if (activeCount >= MaxActivePerPlayer) return TabletThrowBlock.ActiveLimit;
		return TabletThrowBlock.None;
	}

	public static bool CooldownReady(uint now, uint lastThrowFrame) =>
		unchecked(now - lastThrowFrame) >= ThrowCooldownFrames;

	public static ulong NextAllowedFrame(ulong now) => now + ThrowCooldownFrames;
}
