using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>How a wand looks: its Noita sprite (png, or a sprite xml's first frame) with grip and tip in sprite pixels.</summary>
public readonly record struct WandLook(Asset<Texture2D> Texture, Rectangle? Source, Vector2 Grip, Vector2 Tip)
{
	public const string DefaultSprite = "data/items_gfx/wands/wand_0000.png";
	internal string ImageFile { get; init; }

	/// <summary>
	/// World px per wand-sprite pixel, in the hand, on the ground and in the UI: Terraria's item pixel, as spell cards use.
	/// In the hand the wand then keeps Noita's proportion to its wielder (a common 23 px wand is about 1.2 of Mina's height;
	/// here 1.1 of the Terraria character's); at the world scale it would be twice the character's height.
	/// </summary>
	public const float ItemScale = WandIconMetrics.ItemScale;

	/// <summary>Nearest-neighbour pre-upscale factor applied to <see cref="Texture"/> so smooth-sampled UI/world/player batches never magnify 1× pixel art.</summary>
	public const int TextureScale = WandIconMetrics.TextureScale;

	public bool Ready => Texture is { IsLoaded: true, Value.IsDisposed: false };
	public Vector2 Size => Source is { } r ? new Vector2(r.Width, r.Height) : Ready ? Texture.Value.Size() / TextureScale : new Vector2(16, 8);

	internal Rectangle? TextureSource {
		get {
			if (Source is not { } r)
				return null;
			var (x, y, w, h) = WandIconMetrics.ScaleSource(r.X, r.Y, r.Width, r.Height, TextureScale);
			return new Rectangle(x, y, w, h);
		}
	}

	public static WandLook For(NoitaWand w)
	{
		string path = !string.IsNullOrEmpty(w.SpritePath) ? w.SpritePath : $"data/items_gfx/wands/wand_{Math.Clamp(w.SpriteId, 0, 999):0000}.png";
		if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
			SpriteDef def = SpriteDef.Load(NoitaRuntime.Vfs, path);
			if (def != null && NoitaRuntime.Image(def.ImageFile) != null) {
				RectAnimation anim = def.Get(def.DefaultAnimation);
				Rectangle? src = null;
				if (anim != null && anim.FrameWidth > 0) {
					var (x, y, fw, fh) = anim.Frame(0);
					src = new Rectangle(x, y, fw, fh);
				}
				// the grip is the wand's sprite offset; a sheet animation with its own offset (has_offset, e.g. the starting bolt
				// wand's handgun.xml) overrides the sheet's, as in Noita. The tip (the shoot_pos hotspot) is relative to the grip.
				bool own = w.GripX != 0 || w.GripY != 0;
				var grip = own ? new Vector2(w.GripX, w.GripY) : anim is { HasOffset: true } ? new Vector2(anim.OffsetX, anim.OffsetY) : new Vector2(def.OffsetX, def.OffsetY);
				Vector2 tip = w.TipX != 0 || w.TipY != 0 ? grip + new Vector2(w.TipX - w.GripX, w.TipY - w.GripY) : grip + new Vector2(12, 0);
				return new WandLook(NoitaRuntime.Texture4x(def.ImageFile), src, grip, tip) { ImageFile = def.ImageFile };
			}
			path = DefaultSprite;
		}
		if (NoitaRuntime.Image(path) == null)
			path = DefaultSprite;
		Asset<Texture2D> tex = NoitaRuntime.Texture4x(path);
		var g = new Vector2(w.GripX, w.GripY);
		var image = NoitaRuntime.Image(path);
		Vector2 size = image != null ? new Vector2(image.Width, image.Height)
			: tex is { IsLoaded: true } ? tex.Value.Size() / TextureScale : new Vector2(16, 6);
		if (g == Vector2.Zero)
			g = new Vector2(2, size.Y / 2);
		Vector2 t = w.TipX != 0 || w.TipY != 0 ? new Vector2(w.TipX, w.TipY) : new Vector2(size.X, size.Y / 2);
		return new WandLook(tex, null, g, t) { ImageFile = path };
	}

	internal Asset<Texture2D> PrepareShotMask()
	{
		string path = ImageFile;
		return path == null ? null : NoitaRuntime.Texture($"wand-shot-{TextureScale}x:" + path, () => {
			if (NoitaRuntime.Image(path) is not { } image)
				return null;
			var mask = new PngImage(image.Width, image.Height);
			for (int x = 0; x < image.Width; x++) {
				// Program 8's gradient uses the full texture's U coordinate, including for XML frames.
				float gain = 0.8f * MathF.Abs((x + 0.5f) / image.Width - 0.15f);
				for (int y = 0; y < image.Height; y++) {
					int i = 4 * (x + y * image.Width);
					mask.Rgba[i] = mask.Rgba[i + 1] = mask.Rgba[i + 2] = 255;
					mask.Rgba[i + 3] = (byte)MathF.Round(image.Rgba[i + 3] * gain);
				}
			}
			return mask.Upscale(TextureScale);
		});
	}

	/// <summary>World position of the wand tip for a grip position and aim angle.</summary>
	public Vector2 TipWorld(Vector2 gripWorld, float angle, int direction)
	{
		Vector2 d = Tip - Grip;
		if (direction < 0)
			d.Y = -d.Y;
		return gripWorld + d.RotatedBy(angle) * ItemScale;
	}

	public void DrawIcon(SpriteBatch sb, Vector2 center, float maxSize, Color color)
	{
		if (!Ready)
			return;
		Vector2 size = Size;
		WandIconMetrics.IconPlacement placed = WandIconMetrics.PlaceIcon(size.X, size.Y, center.X, center.Y, maxSize, TextureScale);
		sb.Draw(Texture.Value, new Vector2(placed.CenterX, placed.CenterY), TextureSource, color, 0f,
			new Vector2(placed.OriginX, placed.OriginY), placed.DrawScale, SpriteEffects.None, 0f);
	}

	internal void DrawSprite(SpriteBatch sb, Vector2 position, Color color, float rotation, Vector2 origin, float scale, SpriteEffects fx = SpriteEffects.None)
	{
		if (!Ready)
			return;
		sb.Draw(Texture.Value, position, TextureSource, color, rotation, origin * TextureScale,
			WandIconMetrics.TextureDrawScale(scale, TextureScale), fx, 0f);
	}
}

/// <summary>Noita-style holding: the wand is always out, pointing at the cursor, arm following it.</summary>
public sealed class HeldWandLayer : PlayerDrawLayer
{
	public override Position GetDefaultPosition() => new AfterParent(PlayerDrawLayers.HeldItem);

	public override bool GetDefaultVisibility(PlayerDrawSet d) =>
		d.shadow == 0f && CanPoseHeldItem(d.drawPlayer) && HasHeldArt(d.drawPlayer);

	internal static bool CanPoseHeldItem(bool dead, bool ghost, bool pulley, bool cced, bool sleeping, bool pettingAnimal) =>
		!dead && !ghost && !pulley && !cced && !sleeping && !pettingAnimal;

	internal static bool CanPoseHeldItem(Player p) =>
		CanPoseHeldItem(p.dead, p.ghost, p.pulley, p.CCed, p.sleeping.isSleeping, p.isPettingAnimal);

	internal static bool CanTurnWithAim(bool dead, bool ghost, bool pulley, bool cced, bool sleeping, bool pettingAnimal, bool sitting) =>
		CanPoseHeldItem(dead, ghost, pulley, cced, sleeping, pettingAnimal) && !sitting;

	internal static bool CanTurnWithAim(Player p) =>
		CanTurnWithAim(p.dead, p.ghost, p.pulley, p.CCed, p.sleeping.isSleeping, p.isPettingAnimal, p.sitting.isSitting);

	private static bool HasHeldArt(Player p) => p.HeldItem?.ModItem is NoitaWand or NoitaThing { IsContainer: true } || ShowsTablet(p);

	internal static bool ShowsTablet(Player p) => p.HeldItem is { IsAir: false, ModItem: NoitaThing { IsTablet: true } } &&
		(!p.ItemAnimationActive || p.altFunctionUse == 2);

	public static float AimAngle(Player p)
	{
		Vector2 target = Runtime.PlayerAim.Of(p);
		Vector2 d = target - p.MountedCenter;
		return d == Vector2.Zero ? (p.direction > 0 ? 0 : MathHelper.Pi) : MathF.Atan2(d.Y, d.X);
	}

	/// <summary>The wand's grip in the world: the costume's hand when worn, or Terraria's front hand.</summary>
	public static Vector2 GripWorld(Player p, float angle) =>
		WitchCostume.HandWorld(p, angle) ?? p.GetFrontHandPosition(Player.CompositeArmStretchAmount.Full, angle - MathHelper.PiOver2);

	internal static Vector2 DrawnGrip(ref PlayerDrawSet d, float angle) =>
		WitchCostume.DrawnHand(ref d, angle) ?? GripWorld(d.drawPlayer, angle) + (d.Position - d.drawPlayer.position);

	protected override void Draw(ref PlayerDrawSet d)
	{
		Player p = d.drawPlayer;
		float angle = AimAngle(p);
		Vector2 grip = DrawnGrip(ref d, angle);
		Color c = Lighting.GetColor((int)(grip.X / 16), (int)(grip.Y / 16));
		if (p.HeldItem.ModItem is NoitaThing { IsContainer: true } bottle) {
			Texture2D image = !string.IsNullOrEmpty(bottle.Info.Sprite) &&
				NoitaRuntime.Texture4x(bottle.Info.Sprite) is { IsLoaded: true, Value: { IsDisposed: false } native }
				? native : null;
			float bottleScale = WandIconMetrics.TextureDrawScale(NoitaScale.Px, WandLook.TextureScale);
			if (image == null && Terraria.GameContent.TextureAssets.Item[bottle.Type] is { IsLoaded: true, Value: { } fallback }) {
				image = fallback;
				bottleScale = NoitaScale.Px / 2f;
			}
			if (image != null) {
				Vector2 bottlePosition = (grip - Main.screenPosition).Floor();
				d.DrawDataCache.Add(new DrawData(image, bottlePosition, null, c, angle + MathHelper.PiOver2,
					image.Size() / 2, bottleScale, SpriteEffects.None));
			}
			return;
		}
		if (p.HeldItem.ModItem is NoitaThing { IsTablet: true } tablet) {
			DrawTablet(ref d, tablet.Info, grip, c);
			return;
		}
		if (p.HeldItem.ModItem is not NoitaWand wand)
			return;
		WandLook look = WandLook.For(wand);
		if (!look.Ready)
			return;
		SpriteEffects fx = Math.Cos(angle) < 0 ? SpriteEffects.FlipVertically : SpriteEffects.None;
		Vector2 origin = look.Grip;
		if (fx != SpriteEffects.None)
			origin.Y = look.Size.Y - origin.Y;
		Vector2 position = (grip - Main.screenPosition).Floor();
		Rectangle? source = look.TextureSource;
		Vector2 textureOrigin = origin * WandLook.TextureScale;
		float drawScale = WandIconMetrics.TextureDrawScale(WandLook.ItemScale, WandLook.TextureScale);
		d.DrawDataCache.Add(new DrawData(look.Texture.Value, position, source, c, angle, textureOrigin, drawScale, fx));
		var held = p.GetModPlayer<HeldWandPlayer>();
		if (held.TryGetShotFlash(wand, out Vector3 shot) && held.ShotMask is { } mask) {
			// The existing premultiplied player batch adds RGB when the vertex tint has zero alpha.
			Color highlight = new Color(c.ToVector3() * shot) { A = 0 };
			d.DrawDataCache.Add(new DrawData(mask, position, source, highlight, angle, textureOrigin, drawScale, fx));
		}
	}

	private static void DrawTablet(ref PlayerDrawSet d, ThingInfo info, Vector2 grip, Color light)
	{
		const int textureScale = WandLook.TextureScale;
		Vector2 origin = info.TabletHandOrigin;
		Texture2D texture = info.TabletHandSprite is { Length: > 0 } hand &&
			NoitaRuntime.Texture4x(hand) is { IsLoaded: true, Value: { IsDisposed: false } handTex } ? handTex : null;
		if (texture == null) {
			if (info.TabletBodySprite is not { Length: > 0 } body ||
				NoitaRuntime.Texture4x(body) is not { IsLoaded: true, Value: { IsDisposed: false } fallback }) return;
			texture = fallback;
			origin = texture.Size() / (2f * textureScale);
		}
		Vector2 nativeSize = texture.Size() / textureScale;
		Player player = d.drawPlayer;
		bool witch = WitchCostume.Showing(player);
		// Keep the authored scale on Mina. The shorter Terraria sprite carries it from its rear edge.
		float scale = NoitaScale.Px * (witch ? 1f : .625f);
		if (!witch) origin.X -= nativeSize.X * .375f;
		SpriteEffects flip = SpriteEffects.None;
		if (player.direction < 0) {
			origin.X = nativeSize.X - origin.X;
			flip |= SpriteEffects.FlipHorizontally;
		}
		if (player.gravDir < 0) {
			origin.Y = nativeSize.Y - origin.Y;
			flip |= SpriteEffects.FlipVertically;
		}
		d.DrawDataCache.Add(new DrawData(texture, (grip - Main.screenPosition).Floor(), null, light, 0,
			origin * textureScale, WandIconMetrics.TextureDrawScale(scale, textureScale), flip));
	}
}

/// <summary>Keeps the wand arm and facing on the cursor while a wand is held.</summary>
public sealed class HeldWandPlayer : ModPlayer
{
	private NoitaWand _preparedWand, _shotWand;
	private Asset<Texture2D> _preparedMask, _shotMask;
	private Vector3 _shotColor;
	private ulong _shotFrame;
	private readonly WandShotFlashPlayback _remoteFlash = new();
	private NetworkPeer _flashPeer;
	private uint _flashActor;

	internal Texture2D ShotMask => _shotMask is { IsLoaded: true } mask ? mask.Value : null;

	private void PrepareShotMask(NoitaWand wand, WandLook? look = null)
	{
		if (_preparedWand == wand)
			return;
		_preparedWand = wand;
		_preparedMask = (look ?? WandLook.For(wand)).PrepareShotMask();
	}

	internal void RecordShot(NoitaWand wand, WandLook? look, Vector3 color, uint rgb)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient && CastEvents.Current is { } key) {
			ObservePeer(NetworkSession.Client);
			_flashActor = key.Cast.ActorSession;
			var pulse = new WandShotFlash((byte)Player.whoAmI, _flashActor, Main.GameUpdateCount, Environment.TickCount64,
				(byte)Player.selectedItem, wand.NetworkId, rgb) { Input = key.Cast.Input };
			_remoteFlash.Predict(pulse, Main.GameUpdateCount);
		}
		_shotColor = color;
		_shotFrame = Main.GameUpdateCount;
		_shotWand = wand;
		PrepareShotMask(wand, look);
		_shotMask = _preparedMask;
	}

	private void ObservePeer(NetworkPeer peer)
	{
		if (!ReferenceEquals(_flashPeer, peer)) {
			_flashPeer = peer;
			_remoteFlash.Reset();
		}
	}
	internal void ApplyRemoteShot(NetworkPeer peer, in WandShotFlash shot, double age)
	{
		ObservePeer(peer);
		NoitaWand wand = Player.active && !Player.dead && !Player.ghost ? Player.HeldItem?.ModItem as NoitaWand : null;
		if (_remoteFlash.TryReceive(shot, Player.whoAmI, shot.Actor, Player.selectedItem, wand?.NetworkId ?? Guid.Empty,
			Main.GameUpdateCount, age)) {
			_flashActor = shot.Actor;
			PrepareShotMask(wand);
		}
	}

	internal bool TryGetShotFlash(NoitaWand wand, out Vector3 color)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			color = Vector3.Zero;
			if (_flashPeer == null || !ReferenceEquals(_flashPeer, NetworkSession.Client) || Player.dead || Player.ghost)
				return false;
			PrepareShotMask(wand);
			if (_preparedMask is not { IsLoaded: true })
				return false;
			uint rgb = _remoteFlash.ColorAt(Player.whoAmI, _flashActor, Player.selectedItem, wand.NetworkId, Main.GameUpdateCount);
			if (rgb == 0)
				return false;
			_shotMask = _preparedMask;
			color = new Vector3((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16)) / 255f;
			return true;
		}
		color = _shotColor;
		ulong frame = Main.GameUpdateCount;
		return _shotWand == wand && color != Vector3.Zero && frame >= _shotFrame && frame - _shotFrame < 2;
	}

	public override void OnEnterWorld()
	{
		_preparedWand = _shotWand = null;
		_preparedMask = _shotMask = null;
		_shotColor = Vector3.Zero;
		_flashPeer = null;
		_remoteFlash.Reset();
	}

	public override void PlayerDisconnect()
	{
		if (Program.IsMainThread) _remoteFlash.Hide();
		else Main.QueueMainThreadAction(_remoteFlash.Hide);
	}
	public override void UpdateDead() => _remoteFlash.Hide();

	public override void PostUpdate()
	{
		if (!HeldWandLayer.CanPoseHeldItem(Player)) {
			_remoteFlash.Hide();
			return;
		}
		if (Player.HeldItem?.ModItem is not NoitaWand wand) {
			_remoteFlash.Hide();
			if (Player.HeldItem?.ModItem is NoitaThing { IsContainer: true } or NoitaThing { IsEvilEye: true }) AimArm();
			else if (HeldWandLayer.ShowsTablet(Player)) AimArm(poseRemote: true);
			return;
		}
		if (!Main.dedServ) {
			PrepareShotMask(wand);
			if (Main.netMode == NetmodeID.MultiplayerClient)
				_remoteFlash.ObserveHeld(Player.whoAmI, _flashActor, Player.selectedItem, wand.NetworkId);
		}
		AimArm();
	}

	private void AimArm(bool poseRemote = false)
	{
		if (!HeldWandLayer.CanPoseHeldItem(Player))
			return;
		bool local = Player.whoAmI == Main.myPlayer;
		if (!local && (!poseRemote || Main.dedServ))
			return;
		float angle = HeldWandLayer.AimAngle(Player);
		if (local && HeldWandLayer.CanTurnWithAim(Player))
			Player.direction = Math.Cos(angle) >= 0 ? 1 : -1;
		Player.SetCompositeArmFront(true, Player.CompositeArmStretchAmount.Full, angle - MathHelper.PiOver2);
	}
}
