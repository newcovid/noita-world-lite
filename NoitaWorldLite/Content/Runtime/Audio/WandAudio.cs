using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime.Audio;

internal static class WandAudio
{
	private const string Bank = "data/audio/Desktop/items.bank";
	private const string Root = "magic_wand/";
	internal static void Cast(Player player, CastResult result, bool empty)
	{
		// These are two separate native calls. An unaffordable draw and zero remaining mana can both apply.
		if (result.ActionConsumed)
			PlayCastCue(player, "action_consumed");
		if (result.NotEnoughMana)
			PlayCastCue(player, "out_of_mana");
		if (empty)
			PlayCastCue(player, "casting_empty_wand");
		if (result.ManaAfter <= 0)
			PlayCastCue(player, "out_of_mana");
	}

	private static void PlayCastCue(Player player, string cue)
	{
		if (Main.netMode == NetmodeID.SinglePlayer || Main.netMode == NetmodeID.MultiplayerClient && CastEvents.Current.HasValue)
			Play(player, cue);
		else if (Main.netMode == NetmodeID.Server) {
			Vector2 at = NoitaScale.FromWorld(player.Center);
			NativeSoundReplica.QueueOwnerEvent(player.whoAmI, Bank, Root + cue, at.X, at.Y);
		}
	}

	internal static void Play(Player player, string cue)
	{
		if (Main.dedServ || player.whoAmI != Main.myPlayer)
			return;
		Vector2 at = NoitaScale.FromWorld(player.Center);
		NativeAudioSystem.TryPlay(Bank, Root + cue, at.X, at.Y, null);
	}
}
