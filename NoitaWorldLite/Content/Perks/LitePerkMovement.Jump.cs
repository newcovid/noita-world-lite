using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkMovement
{
	private ulong _nativeLiftFrame = ulong.MaxValue;
	private bool RemoteHoverRequested => _hoverUntil > Main.GameUpdateCount;

	private bool CanLevitate() => ControlsAvailable() && Player.grapCount == 0 && Player.grappling[0] == -1 && !Player.pulley &&
		!Player.tongued && !Player.shimmering && !Player.shimmerWet;

	internal static void TrackJump(On_Player.orig_JumpMovement original, Player player)
	{
		bool continuing = player.controlJump && player.jump > 0;
		original(player);
		// The last powered jump tick can leave jump at zero.
		if (continuing || player.jump > 0)
			player.GetModPlayer<LitePerkMovement>()._nativeLiftFrame = Main.GameUpdateCount;
	}

	internal static void TrackWings(On_Player.orig_WingMovement original, Player player)
	{
		original(player);
		player.GetModPlayer<LitePerkMovement>()._nativeLiftFrame = Main.GameUpdateCount;
	}

	private bool NativeLiftActive() =>
		_nativeLiftFrame == Main.GameUpdateCount || Player.rocketFrame || Player.carpetFrame >= 0;

	private bool LocalHoverRequested()
	{
		var config = ModContent.GetInstance<NoitaWorldClientConfig>();
		return Player.controlJump && config.EnableLevitation && !Main.drawingPlayerChat && !Main.editSign && !Main.editChest &&
			(config.LevitationStart == LevitationTiming.ContinuousHold || !Player.AnyExtraJumpUsable());
	}

	private void SyncHoverRequest(bool held)
	{
		ulong now = Main.GameUpdateCount;
		if (held != _localHover || held && now >= _nextHoverIntent) {
			NetworkPerkActions.SendMovement(held ? HoverHeld : HoverReleased, PlayerAim.Of(Player));
			_nextHoverIntent = now + 12;
		}
		_localHover = held;
	}
}
