using System;
using NoitaWorld.Content.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

/// <summary>Portable identity for personal rewards. A dedicated server binds it to the current connection.</summary>
public sealed class PerkCharacterIdentity : ModPlayer
{
	internal Guid Id { get; private set; }
	private NetworkPeer _announced;

	public override void Initialize() => Id = Guid.NewGuid();

	public override void SaveData(TagCompound tag) => tag["id"] = Id.ToString("N");

	public override void LoadData(TagCompound tag)
	{
		if (Guid.TryParse(tag.GetString("id"), out Guid id) && id != Guid.Empty) Id = id;
	}

	public override void PostUpdate()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Player.whoAmI != Main.myPlayer ||
			!NetworkSession.Ready || NetworkSession.Client == _announced) return;
		_announced = NetworkSession.Client;
		NetworkPerkActions.SendDiscoveryIdentity(Id);
		Player.GetModPlayer<LitePerkVitality>().Upload();
	}
}
