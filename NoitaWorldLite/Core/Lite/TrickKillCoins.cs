namespace NoitaWorld.Core.Lite;

/// <summary>Lite's single-copy money perks select the largest applicable reward; physical trick kills start at 2×.</summary>
public static class TrickKillCoins
{
	public static int Factor(bool trick, bool greed, bool trickGreed) =>
		trick ? trickGreed ? 4 : 2 : greed ? 2 : 1;
}
