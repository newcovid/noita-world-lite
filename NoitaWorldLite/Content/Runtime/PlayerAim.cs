using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Where a player aims, in world pixels: the local mouse or the accepted remote intent. Tests set <see cref="Override"/> to aim without a real mouse,
/// and <see cref="RemoteOverride"/> to show another player's arm where a test knows it aims (a client has no intent of other players).
/// </summary>
public static class PlayerAim
{
	public static Vector2? Override { get; set; }
	public static readonly Dictionary<int, Vector2> RemoteOverride = new();

	public static Vector2 Of(Player p) =>
		p.whoAmI == Main.myPlayer ? Override ?? Main.MouseWorld
		: RemoteOverride.TryGetValue(p.whoAmI, out Vector2 shown) ? shown
		: Multiplayer.NetworkSession.Peers.TryGetValue(p.whoAmI, out var peer) ? peer.Aim : p.Center + new Vector2(p.direction * 100, 0);
}
