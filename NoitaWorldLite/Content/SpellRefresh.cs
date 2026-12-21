using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>
/// Noita refills limited-use spells at every Holy Mountain. Here every dawn (also after sleeping) refills the uses of the
/// spells in the local player's wands and of loose spell cards. The native refresh pickup uses the same refill for
/// its owner. Servers publish the authoritative wand slots and the pickup receipt for the client's loose cards.
/// </summary>
public sealed class SpellRefresh : ModSystem
{
	private bool _wasDay = true;
	private bool _pendingLocal;
	private bool _pendingPickup;

	internal void FollowClock() => _wasDay = Main.dayTime;
	internal void RequestPickup() => _pendingPickup = true;
	internal void ClearPickup() => _pendingPickup = false;
	public override void OnWorldLoad() => FollowClock();
	public override void OnWorldUnload()
	{
		_wasDay = true;
		_pendingLocal = false;
		ClearPickup();
	}

	public override void PostUpdateTime()
	{
		bool day = Main.dayTime;
		if (day && !_wasDay) {
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.NetworkWands.RefreshAll();
			else
				_pendingLocal = true;
		}
		_wasDay = day;
		if ((_pendingLocal || _pendingPickup) && !NetworkSpellMoves.Busy && !NetworkPerkActions.Busy) {
			bool announce = _pendingLocal;
			_pendingLocal = false;
			ClearPickup();
			Refresh(Main.LocalPlayer, announce);
		}
	}

	public static int Refresh(Player p, bool announce)
	{
		if (p == null || !p.active || NoitaRuntime.Catalog == null)
			return 0;
		int refilled = 0;
		var inventory = Main.netMode == NetmodeID.Server ? p.inventory.AsEnumerable()
			: p.inventory.Take(SpellMove.Mouse).Append(Main.mouseItem);
		foreach (Item item in inventory) {
			switch (item?.ModItem) {
				case NoitaWand w when Main.netMode != NetmodeID.MultiplayerClient:
					foreach (WandSlot s in w.State.Slots) {
						int max = s != null ? NoitaRuntime.Catalog[s.ActionId]?.MaxUses ?? -1 : -1;
						if (max > 0 && s.UsesRemaining < max) {
							s.UsesRemaining = max;
							w.State.MarkDirty();
							refilled++;
						}
					}
					break;
				case SpellItem sp when sp.Action.MaxUses > 0 && sp.UsesRemaining < sp.Action.MaxUses:
					sp.UsesRemaining = sp.Action.MaxUses;
					item.NetStateChanged();
					refilled++;
					break;
			}
		}
		if (refilled > 0 && announce && !Main.dedServ)
			Main.NewText(Terraria.Localization.Language.GetTextValue(ModIdentity.LocalizationPrefix + "SpellsRefreshed"), new Color(170, 140, 255));
		return refilled;
	}
}
