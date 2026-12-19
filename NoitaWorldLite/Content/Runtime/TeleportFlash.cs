using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// The local Noita teleport overlay uses TELEPORT_FLASH_COLOR_R/G/B at min(flash², 1) opacity. Status teleports
/// carry <see cref="Mark"/> and start at 1 with 5 × dt decay. The summoned portal starts at 1.5 with 3 × dt decay
/// and retains Terraria's portal extra info.
/// </summary>
public sealed class TeleportFlash : ModSystem
{
	/// <summary>The extra info of a teleport by a Noita effect ("NWTP").</summary>
	public const int Mark = 0x4E575450;

	private static float _flash, _decay;
	private static uint? _decayedAt;

	private static bool Enabled => ModContent.GetInstance<NoitaWorldClientConfig>()?.TeleportScreenFlash == true;

	internal static Vector4 Overlay => _flash > 0f && Enabled
		? new Vector4(Magic("TELEPORT_FLASH_COLOR_R"), Magic("TELEPORT_FLASH_COLOR_G"),
			Magic("TELEPORT_FLASH_COLOR_B"), Math.Min(_flash * _flash, 1f))
		: Vector4.Zero;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load() => On_Player.Teleport += Teleported;

	public override void Unload()
	{
		On_Player.Teleport -= Teleported;
		Clear();
	}

	private static void Teleported(On_Player.orig_Teleport orig, Player self, Vector2 newPos, int style, int extraInfo)
	{
		bool local = self.whoAmI == Main.myPlayer;
		bool portal = local && NetworkSession.ConsumePortalFlash(newPos, style, extraInfo);
		int previousFade = Main.BlackFadeIn;
		orig(self, newPos, style, extraInfo);
		if (local && (portal || extraInfo == Mark))
			Complete(previousFade, portal);
	}

	internal static void ThroughPortal(Player player, Vector2 destination)
	{
		int previousFade = Main.BlackFadeIn;
		player.Teleport(destination, TeleportationStyleID.Portal);
		if (player.whoAmI == Main.myPlayer)
			Complete(previousFade, portal: true);
	}

	private static void Complete(int previousFade, bool portal)
	{
		// Preserve an existing host transition. The matched Noita teleport supplies its own overlay.
		Main.BlackFadeIn = previousFade;
		if (Enabled)
			Start(portal ? 1.5f : 1f, portal ? 3f : 5f, decayOnUse: portal);
	}

	private static void Start(float strength, float decay, bool decayOnUse)
	{
		_decay = decay;
		// The native portal writes its first decayed value as part of the successful teleport.
		_decayedAt = decayOnUse ? Main.GameUpdateCount : null;
		_flash = decayOnUse ? strength - decay * NoitaScale.Dt : strength;
	}

	public override void PostUpdateEverything()
	{
		if (_flash > 0f && _decayedAt != Main.GameUpdateCount)
			_flash = Math.Max(0f, _flash - _decay * NoitaScale.Dt);
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		layers.Insert(0, new LegacyGameInterfaceLayer("NoitaWorld: Teleport Flash", () => {
			if (!ScenePostEffects.CompositedTeleportFlash && Overlay is { W: > 0f } overlay) {
				var tint = new Color(overlay.X, overlay.Y, overlay.Z);
				Main.spriteBatch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(0, 0, Main.screenWidth, Main.screenHeight), tint * overlay.W);
			}
			return true;
		}, InterfaceScaleType.None));
	}

	private static float Magic(string key) =>
		NoitaRuntime.Vfs is { } vfs && float.TryParse(Core.Lua.NoitaApi.MagicNumber(vfs, key), System.Globalization.NumberStyles.Float,
			System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : 0f;

	internal static void Clear()
	{
		_flash = 0f;
		_decayedAt = null;
	}

	public override void OnWorldUnload() => Clear();
}
