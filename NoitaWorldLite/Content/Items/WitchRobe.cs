using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.Graphics;
using Terraria.Graphics.Renderers;
using Terraria.Graphics.Shaders;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;

namespace NoitaWorld.Content.Items;

/// <summary>
/// A vanity accessory: while its look is shown (a vanity accessory slot, or an accessory slot whose visual is not
/// hidden) the character is drawn as Noita's player character, from the player's own install (<see
/// cref="WitchCostume"/>). No stats. Woven at a loom from silk and an amethyst. The repo's icon is our own
/// placeholder; the item shows Noita's first standing frame once the install is read.
/// </summary>
public sealed class WitchRobe : ModItem
{
	public const int ResearchCount = 1;
	public override string Texture => $"{Mod.Name}/Content/Items/WitchRobe";

	public override void SetStaticDefaults()
	{
		// researchable like Terraria's vanity items
		Item.ResearchUnlockCount = ResearchCount;
		if (!Main.dedServ && WitchCostume.Icon() is { } icon)
			TextureAssets.Item[Type] = icon;
		WitchCostume.RequestTextures();
	}

	public override void SetDefaults()
	{
		Item.width = 24;
		Item.height = 32;
		Item.accessory = true;
		Item.vanity = true;
		Item.rare = ItemRarityID.Blue;
		Item.value = Item.sellPrice(silver: 20);
	}

	// called for every visible accessory slot, those other mods add included
	public override void UpdateVisibleAccessory(Player player, bool hideVisual)
	{
		if (!hideVisual)
			player.GetModPlayer<WitchPlayer>().VisibleTick = Main.GameUpdateCount;
	}

	public override void OnCreated(ItemCreationContext context)
	{
		if (context is RecipeItemCreationContext)
			Ledger.Note("crafted witch robe", Item);
		else if (context is JourneyDuplicationItemCreationContext)
			Ledger.Note("researched witch robe", Item);
	}

	public override void Unload() => WitchCostume.Unload();
}

/// <summary>
/// Drawing a character as Noita's player (<see cref="WitchSprite"/>): the body animation at 3 world pixels per Noita pixel
/// (<see cref="WitchSprite.Scale"/>: as tall as a Terraria character with its hair), the sprite's hotspot placed as Noita
/// places it above the feet, facing the player's direction, lit like the body armour (immunity blink and afterimage fade
/// included) and coloured by the dye of the robe's slot. Every state of a Terraria character has its pose
/// (<see cref="WitchAnimator"/>, <see cref="WitchRules"/>): riding a mount or a minecart crouched at the rider's place on
/// it, sitting on chairs and seat mounts, lying in a bed, the ragdoll thrown apart when dead, the player ghost for a
/// ghost, a stone-grey witch when turned to stone. With a Noita wand in hand the holding arm turns to the aim and the
/// wand's grip sits in its hand; with a Terraria item in use or held the same arm reaches for it and the item sits in its
/// hand; otherwise the arm hangs.
/// </summary>
public static class WitchCostume
{
	/// <summary>World pixels per Noita pixel of the body, its arms and their hotspots (the wand in hand keeps <see cref="WandLook.ItemScale"/>).</summary>
	public const float Scale = WitchSprite.Scale;
	/// <summary>
	/// World pixels from the feet line up to a seat: where Terraria's sitting character rests on a chair or a seat mount
	/// (its legs bent forward at the knee).
	/// </summary>
	public const float SeatHeight = 12;
	/// <summary>World pixels from a rider's feet line up to where the crouched witch rests on the mount's back.</summary>
	public const float RideLift = 4;
	/// <summary>World pixels below the bed's turning point (the middle of the character's box) where the lying witch's lowest row rests.</summary>
	public const float LieDepth = 9;
	/// <summary>The farthest Terraria's item is moved to rest in the costume's hand (further off it stays where Terraria holds it).</summary>
	public const float HandSnap = 28;

	/// <summary>
	/// One drawing of the costume (in-game tests read it): the tick, animation, frame, hotspot, arms drawn, the hand, the
	/// dye shader, how it was drawn (<see cref="Modes"/>) and the pose it showed.
	/// </summary>
	public readonly record struct Drawn(uint Tick, string Animation, int Frame, Vector2 Hotspot, bool HoldingArm, bool HangingArm, Vector2 Hand, int Shader,
		string Mode = "body", WitchSeat Seat = WitchSeat.Free, WitchAct Act = WitchAct.None, WitchArm Arm = WitchArm.None);

	/// <summary>How a drawing was made: the body frame, lying in a bed, the ragdoll, a stone statue, the player ghost.</summary>
	public static class Modes
	{
		public const string Body = "body", Lying = "lying", Ragdoll = "ragdoll", Stone = "stone", Ghost = "ghost";
	}

	/// <summary>The latest full-size drawing per player, and the latest tick its Terraria body layers were hidden (and how many).</summary>
	public static readonly Drawn[] Last = new Drawn[Main.maxPlayers + 1];
	public static readonly (uint Tick, int Count)[] Hidden = new (uint, int)[Main.maxPlayers + 1];

	private static WitchSprite _sprite;
	private static bool _loaded;

	/// <summary>Noita's player sprite from the install, or null without Noita data (the robe then looks like nothing special).</summary>
	public static WitchSprite Sprite {
		get {
			if (!_loaded) {
				_loaded = true;
				try {
					_sprite = NoitaRuntime.Available ? WitchSprite.Load(NoitaRuntime.Vfs) : null;
				}
				catch (Exception e) {
					_sprite = null;
					NoitaWorldMod.Instance?.Logger.Warn("Witch costume: Noita's player sprite could not be read: " + e.Message);
				}
			}
			return _sprite;
		}
	}

	public static void Unload()
	{
		_sprite = null;
		_loaded = false;
		_covered = null;
	}

	private static PlayerDrawLayer[] _covered;

	/// <summary>Terraria's body layers the costume stands in for (and what would poke out round it).</summary>
	public static PlayerDrawLayer[] Covered => _covered ??= new[] {
		PlayerDrawLayers.JimsCloak, PlayerDrawLayers.LeinforsHairShampoo, PlayerDrawLayers.Backpacks, PlayerDrawLayers.Tails,
		PlayerDrawLayers.Wings, PlayerDrawLayers.HairBack, PlayerDrawLayers.BackAcc, PlayerDrawLayers.HeadBack, PlayerDrawLayers.BalloonAcc,
		PlayerDrawLayers.Skin, PlayerDrawLayers.Leggings, PlayerDrawLayers.Shoes, PlayerDrawLayers.Robe, PlayerDrawLayers.SkinLongCoat,
		PlayerDrawLayers.ArmorLongCoat, PlayerDrawLayers.Torso, PlayerDrawLayers.OffhandAcc, PlayerDrawLayers.WaistAcc, PlayerDrawLayers.NeckAcc,
		PlayerDrawLayers.Head, PlayerDrawLayers.FinchNest, PlayerDrawLayers.Magiluminescence, PlayerDrawLayers.FaceAcc,
		PlayerDrawLayers.JimsDroneRadio, PlayerDrawLayers.FrontAccBack, PlayerDrawLayers.Shield, PlayerDrawLayers.ArmOverItem,
		PlayerDrawLayers.HandOnAcc, PlayerDrawLayers.BladedGlove, PlayerDrawLayers.FrontAccFront,
	};

	/// <summary>
	/// The robe is in a slot that shows it: a vanity accessory slot, or an accessory slot without "hide visual", Terraria's
	/// or a <see cref="ModAccessorySlot"/> another mod adds (tModLoader syncs those slots, their dyes and visibility like
	/// Terraria's own). Slots kept some other way report through <see cref="WitchRobe.UpdateVisibleAccessory"/>, undyed.
	/// Equipment syncs, so every peer agrees. <paramref name="dye"/> is the item type of the dye in that slot's row.
	/// </summary>
	public static bool Worn(Player p, out int dye)
	{
		dye = 0;
		if (p == null)
			return false;
		int type = ModContent.ItemType<WitchRobe>();
		for (int i = 13; i < 20; i++)
			if (p.armor[i].type == type && p.IsItemSlotUnlockedAndUsable(i)) {
				dye = p.dye[i - 10].type;
				return true;
			}
		if (WornInModdedSlot(p, type, vanity: true, out dye))
			return true;
		for (int i = 3; i < 10; i++)
			if (p.armor[i].type == type && !p.hideVisibleAccessory[i] && p.IsItemSlotUnlockedAndUsable(i)) {
				dye = p.dye[i].type;
				return true;
			}
		if (WornInModdedSlot(p, type, vanity: false, out dye))
			return true;
		uint seen = p.GetModPlayer<WitchPlayer>().VisibleTick;
		return seen != 0 && Main.GameUpdateCount - seen <= 1;
	}

	public static bool Worn(Player p) => Worn(p, out _);

	// a vanity or a shown functional row of the slots other mods add; tModLoader's slot accessors read Main.CurrentPlayer
	static bool WornInModdedSlot(Player p, int type, bool vanity, out int dye)
	{
		dye = 0;
		var loader = LoaderManager.Get<AccessorySlotLoader>();
		int count = p.GetModPlayer<ModAccessorySlotPlayer>().SlotCount;
		using var _ = new Main.CurrentPlayerOverride(p);
		for (int i = 0; i < count; i++) {
			ModAccessorySlot slot = loader.Get(i, p);
			Item item = vanity ? slot.VanityItem : slot.FunctionalItem;
			if (item.type == type && (vanity || !slot.HideVisuals) && loader.ModdedIsSpecificItemSlotUnlockedAndUsable(i, p, vanity)) {
				dye = slot.DyeItem.type;
				return true;
			}
		}
		return false;
	}

	/// <summary>Worn and drawable: Noita's sprite read and its image ready (until then Terraria's look stays).</summary>
	public static bool Showing(Player p) => Worn(p) && Sprite is { } w && Tex(w.Body.ImageFile) != null;

	/// <summary>
	/// Texture pixels per Noita pixel: the costume's images are Noita's upscaled 3 times (nearest) and drawn at 1, so they stay
	/// crisp where Terraria samples a character smoothly (a mount turned on a slope, the witch's broom).
	/// </summary>
	private const int Up = (int)WitchSprite.Scale;

	private static Asset<Texture2D> Request(string path) =>
		string.IsNullOrEmpty(path) ? null : NoitaRuntime.Texture("3x:" + path, () => NoitaRuntime.Image(path)?.Upscale(Up));

	private static Texture2D Tex(string path) => Request(path) is { IsLoaded: true } a ? a.Value : null;

	/// <summary>The body's image in stone grey (its own pixels by brightness): the statue Terraria's petrified character becomes.</summary>
	private static Asset<Texture2D> RequestStone(WitchSprite w) =>
		NoitaRuntime.Texture("3x:witch:stone", () => WitchSprite.Stone(w.BodyImage).Upscale(Up));

	private static Texture2D StoneTex(WitchSprite w) => RequestStone(w) is { IsLoaded: true } a ? a.Value : null;

	/// <summary>A drawing of a costume image given in Noita pixels (source, origin) at <see cref="Scale"/>.</summary>
	private static DrawData Data(Texture2D tex, Vector2 at, (int X, int Y, int W, int H)? src, Color c, float rotation, Vector2 origin, SpriteEffects fx) =>
		new(tex, at, src is { } r ? new Rectangle(r.X * Up, r.Y * Up, r.W * Up, r.H * Up) : null, c, rotation, origin * Up, Scale / Up, fx);

	/// <summary>Starts loading the costume's images (they load asynchronously).</summary>
	public static void RequestTextures()
	{
		if (Main.dedServ || Sprite is not { } w)
			return;
		Request(w.Body.ImageFile);
		Request(w.Arm?.ImageFile);
		Request(w.HangingArm?.ImageFile);
		Request(w.Ghost?.ImageFile);
		foreach (RagdollPart part in w.Ragdoll)
			Request(part.File);
		// ready before a character is first turned to stone (an image made on the spot would load a few frames late)
		RequestStone(w);
	}

	/// <summary>The item icon: Noita's first standing frame at the item scale.</summary>
	public static Asset<Texture2D> Icon() => Sprite is { } w ? NoitaRuntime.Texture("witch:icon", () => w.IconImage().Upscale(2)) : null;

	/// <summary>Where the costume's sprite hotspot goes for a character whose draw position (top left) is <paramref name="topLeft"/>.</summary>
	public static Vector2 HotspotWorld(WitchSprite w, Player p, Vector2 topLeft)
	{
		float feet = w.FeetBelowHotspot * Scale, x = topLeft.X + p.width / 2f;
		return p.gravDir < 0 ? new Vector2(x, topLeft.Y + feet) : new Vector2(x, topLeft.Y + p.height - feet);
	}

	/// <summary>
	/// The hotspot for a seat and a frame: on the feet, a frame with its own hotspot (the intro's) resting on its lowest
	/// row, raised to the seat when sitting and onto the mount's back when riding.
	/// </summary>
	public static Vector2 Placed(WitchSprite w, Player p, Vector2 topLeft, WitchSeat seat, RectAnimation a, int frame)
	{
		Vector2 hotspot = HotspotWorld(w, p, topLeft);
		float lift = w.GroundLift(a, frame) * Scale + seat switch {
			WitchSeat.Sit => SeatHeight,
			WitchSeat.Ride => RideLift,
			_ => 0,
		};
		hotspot.Y -= lift * Math.Sign(p.gravDir);
		return hotspot;
	}

	/// <summary>
	/// The draw position's offsets from the character's position that Terraria applies (PlayerDrawSet.BoringSetup): a mount's
	/// rider offset and height, the step stool, a seat's and a bed's offsets.
	/// </summary>
	public static Vector2 SeatOffset(Player p)
	{
		var o = new Vector2(p.MountXOffset * p.direction, -p.HeightOffsetVisual);
		if (p.sitting.isSitting) {
			p.sitting.GetSittingOffsetInfo(p, out Vector2 seat, out _);
			o += seat;
		}
		if (p.sleeping.isSleeping) {
			p.sleeping.GetSleepingOffsetInfo(p, out Vector2 bed);
			o += bed;
		}
		return o;
	}

	/// <summary>The centre of a body frame's shoulder pixel ("right_arm_start"), in the world.</summary>
	public static Vector2 ShoulderWorld(WitchSprite w, RectAnimation a, int frame, Vector2 hotspot, int direction, float gravDir)
	{
		var (sx, sy) = w.ShoulderAt(a?.Name ?? WitchSprite.Stand, frame);
		var (ox, oy) = w.Origin(a);
		return hotspot + new Vector2((sx + 0.5f - ox) * direction, (sy + 0.5f - oy) * Math.Sign(gravDir)) * Scale;
	}

	/// <summary>The holding arm turned to <paramref name="angle"/>: the hand's centre (the arm is flipped when aiming left).</summary>
	public static Vector2 HandFrom(WitchSprite w, Vector2 shoulder, float angle)
	{
		var (hx, hy) = w.HandFromRoot;
		if (MathF.Cos(angle) < 0)
			hy = -hy;
		return shoulder + new Vector2(hx, hy).RotatedBy(angle) * Scale;
	}

	/// <summary>The seat's resting animation and frame (the first, or the sitting frame), where the arm is attached for gameplay.</summary>
	private static (RectAnimation Animation, int Frame) Rest(WitchSprite w, WitchSeat seat) => seat switch {
		WitchSeat.Ride when w.Body.Animations.ContainsKey(WitchAnimator.Ride) => (w.Body.Get(WitchAnimator.Ride), 0),
		WitchSeat.Sit when w.Body.Animations.ContainsKey(WitchAnimator.GetUp) => (w.Body.Get(WitchAnimator.GetUp), WitchAnimator.SitFrame(w.Body)),
		_ => (w.Body.Get(WitchSprite.Stand), 0),
	};

	/// <summary>A mount's final draw pose can be set by another mod after the animation update (ModifyDrawInfo).</summary>
	private static (RectAnimation Animation, int Frame) DrawingFrame(WitchSprite w, Player p, WitchSeat seat)
	{
		if (seat == WitchSeat.Free && KickPoseDraw.TryFrame(w, p, out RectAnimation kick, out int kickFrame))
			return (kick, kickFrame);
		WitchAnimator anim = p.GetModPlayer<WitchPlayer>().Animator;
		RectAnimation a = w.Body.Get(anim.Animation);
		if (p.mount.Active && seat is WitchSeat.Sit or WitchSeat.RideStanding) {
			var rest = Rest(w, seat);
			if (seat == WitchSeat.Sit || a.Name != rest.Animation.Name)
				return rest;
		}
		return (a, Math.Clamp(anim.Frame, 0, a.FrameCount - 1));
	}

	internal static Vec2 BodyHand(WitchSprite sprite, Player player)
	{
		var (animation, frame) = DrawingFrame(sprite, player, Seat(player));
		return sprite.BodyHand(animation, frame);
	}

	internal static DeathMaterialStencil CaptureDeathMaterial(Player player)
	{
		if (Sprite is not { } witch) return null;
		WitchSeat seat = Seat(player);
		var (animation, frame) = DrawingFrame(witch, player, seat);
		Vector2 hotspot = Placed(witch, player, player.position + SeatOffset(player), seat, animation, frame);
		var (ox, oy) = witch.Origin(animation);
		var pivot = new Vector2(ox, oy);
		int direction = player.direction < 0 ? -1 : 1;
		Vector2 scale = new(direction, player.gravDir < 0 ? -1f : 1f);
		var stencil = new DeathMaterialStencil();
		stencil.Add(witch.Body, animation, frame, NoitaScale.FromWorld(hotspot), pivot, scale, 0f);
		if (HoldsWand(player) && witch.Arm is { } arm) {
			float angle = HeldWandLayer.AimAngle(player);
			bool left = MathF.Cos(angle) < 0f;
			Vector2 shoulder = ShoulderWorld(witch, animation, frame, hotspot, direction, player.gravDir);
			stencil.Add(arm, arm.Get(arm.DefaultAnimation), 0, NoitaScale.FromWorld(shoulder),
				new(arm.OffsetX + .5f, arm.OffsetY + .5f), new(1f, left ? -1f : 1f), angle);
			if (player.HeldItem.ModItem is NoitaWand wand && WandLook.For(wand) is { ImageFile: { } file } look &&
				NoitaRuntime.Image(file) is { } image) {
				if (look.Source is { } frameRect)
					image = image.Crop(frameRect.X, frameRect.Y, frameRect.Width, frameRect.Height);
				float size = WandLook.ItemScale / NoitaScale.Px;
				stencil.Add(image, null, 0, NoitaScale.FromWorld(HandFrom(witch, shoulder, angle)),
					look.Grip, new(size, left ? -size : size), angle);
			}
		}
		else if (witch.HangingArm is { } hanging && hanging.Animations.TryGetValue(animation.Name, out RectAnimation hangingFrame))
			stencil.Add(hanging, hangingFrame, Math.Min(frame, hangingFrame.FrameCount - 1),
				NoitaScale.FromWorld(hotspot), pivot, scale, 0f);
		return stencil.Empty ? null : stencil;
	}

	/// <summary>
	/// Where a costumed character's wand grip is for gameplay (the shots leave from the wand's tip): the hand of the arm
	/// attached at the shoulder of the seat's resting frame (standing, riding or sitting), so every peer works it out the
	/// same from synced state. Null when the costume is not worn or Noita's sprite is missing (Terraria's hand then holds
	/// the wand).
	/// </summary>
	public static Vector2? HandWorld(Player p, float angle)
	{
		if (!Worn(p) || Sprite is not { Arm: not null } w)
			return null;
		WitchSeat seat = Seat(p);
		var (a, frame) = Rest(w, seat);
		Vector2 hotspot = Placed(w, p, p.position + SeatOffset(p), seat, a, frame);
		return HandFrom(w, ShoulderWorld(w, a, frame, hotspot, p.direction, p.gravDir), angle);
	}

	/// <summary>The wand hand as drawn this frame (the arm follows the body frame's shoulder); null without the costume's arm.</summary>
	public static Vector2? DrawnHand(ref PlayerDrawSet d, float angle)
	{
		Player p = d.drawPlayer;
		if (!Showing(p) || Sprite is not { Arm: not null } w || Tex(w.Arm.ImageFile) == null)
			return null;
		WitchSeat seat = Seat(p, d.isSitting);
		var (a, frame) = DrawingFrame(w, p, seat);
		Vector2 hotspot = Placed(w, p, d.Position, seat, a, frame);
		return HandFrom(w, ShoulderWorld(w, a, frame, hotspot, p.direction, p.gravDir), angle);
	}

	/// <summary>The wand arm is out in the same conditions as <see cref="HeldWandLayer"/>.</summary>
	public static bool HoldsWand(Player p) => p.HeldItem?.ModItem is NoitaWand && HeldWandLayer.CanPoseHeldItem(p);

	/// <summary>The character is a stone statue (Terraria draws it as a stone; the costume as the witch in stone).</summary>
	internal static bool DrawingStone;

	public static void DrawBody(ref PlayerDrawSet d)
	{
		Player p = d.drawPlayer;
		WitchSprite w = Sprite;
		Texture2D body = w == null ? null : Tex(w.Body.ImageFile);
		if (body == null || d.hideEntirePlayer)
			return;
		Worn(p, out int dyeType);
		int shader = dyeType > 0 ? GameShaders.Armor.GetShaderIdFromItemId(dyeType) : 0;
		Color c = d.colorArmorBody;
		// (the grey image not loaded yet: the witch as she is, recorded as such)
		Texture2D stoneTex = DrawingStone && p.stoned ? StoneTex(w) : null;
		bool stone = stoneTex != null;
		if (stone) {
			// a statue: the frame it was turned in, in grey, undyed, lit like the stone Terraria draws
			body = stoneTex;
			shader = 0;
			c = Lighting.GetColor((int)(p.Center.X / 16), (int)(p.Center.Y / 16), Color.White);
		}
		var (pose, arm) = Read(p, d.isSitting);
		// put on between two updates (the inventory takes its clicks while drawing): the pose is chosen now, not shown standing
		WitchPlayer witch = p.GetModPlayer<WitchPlayer>();
		WitchAnimator fresh = witch.Animator;
		if (fresh.Fresh)
			fresh.Step(w.Body, pose, 0f);
		var (a, frame) = DrawingFrame(w, p, pose.Seat);
		int dir = p.direction < 0 ? -1 : 1;
		if (pose.Seat == WitchSeat.Dead && w.Ragdoll.Count > 0 && !stone) {
			if (witch.DrawDeathCorpse)
				DrawRagdoll(ref d, w, c, shader, dir);
			return;
		}
		var (fx0, fy0, fw, fh) = a.Frame(frame);
		var (ox, oy) = w.Origin(a);
		var fx = (dir < 0 ? SpriteEffects.FlipHorizontally : SpriteEffects.None) | (p.gravDir < 0 ? SpriteEffects.FlipVertically : SpriteEffects.None);
		var origin = new Vector2(dir < 0 ? fw - ox : ox, p.gravDir < 0 ? fh - oy : oy);
		bool lying = pose.Seat == WitchSeat.Sleep;
		Vector2 hotspot = lying ? LyingHotspot(w, a, ref d, dir) : Placed(w, p, d.Position, pose.Seat, a, frame);
		Vector2 at = (hotspot - Main.screenPosition).Floor();
		// lying: drawn flat in the bed (Terraria turns its own body there a quarter turn; the witch's frame lies already)
		var (invisible, pixels, version) = stone || p.dead ? default : witch.SpriteAppearance;
		var source = (X: fx0, Y: fy0, W: fw, H: fh);
		Color armColor = invisible ? c * 0.125f : c;
		Color bodyColor = armColor;
		if (pixels != null && SpriteStainRenderer.MinaFrame(witch, p, w, new Rectangle(fx0, fy0, fw, fh), pixels, version, invisible) is { } stained) {
			body = stained;
			source = (0, 0, fw, fh);
			bodyColor = c;
		}
		d.DrawDataCache.Add(Data(body, at, source, bodyColor, 0f, origin, fx) with { shader = shader, ignorePlayerRotation = lying });

		bool holding = false, hanging = false;
		Vector2 hand = default;
		Texture2D armTex = w.Arm == null ? null : Tex(w.Arm.ImageFile);
		if (!stone && armTex != null && HeldWandLayer.CanPoseHeldItem(p) &&
			(p.HeldItem?.ModItem is NoitaWand || HeldWandLayer.ShowsTablet(p) || p.HeldItem?.ModItem is NoitaThing { IsEvilEye: true })) {
			// Noita's arm_r: attached at the frame's right_arm_start, turned to the aim, flipped upright when aiming left
			float angle = HeldWandLayer.AimAngle(p);
			hand = DrawArm(ref d, w, armTex, ShoulderWorld(w, a, frame, hotspot, dir, p.gravDir), angle, armColor, shader);
			holding = true;
		}
		else if (!stone && arm != WitchArm.None && armTex != null) {
			// a Terraria item: the same arm reaches for it, and the item rests in its hand
			Vector2 shoulder = ShoulderWorld(w, a, frame, hotspot, dir, p.gravDir);
			float angle = arm switch {
				WitchArm.Aim => p.itemRotation + (p.direction < 0 ? MathF.PI : 0f),
				WitchArm.ToHook => ToItem(shoulder, Hooks(p) ?? shoulder, dir),
				_ => ToItem(shoulder, d.ItemLocation, dir),
			};
			hand = DrawArm(ref d, w, armTex, shoulder, angle, armColor, shader);
			holding = true;
			if (arm == WitchArm.ToItem && Vector2.Distance(hand, d.ItemLocation) <= HandSnap)
				d.ItemLocation = hand;
		}
		else if (w.HangingArm != null && w.HangingArm.Animations.TryGetValue(a.Name, out RectAnimation hangingArm) && Tex(w.HangingArm.ImageFile) is { } hangTex &&
			!stone && !lying) {
			// the empty hand's arm is drawn frame for frame over the body
			var (hx0, hy0, hw, hh) = hangingArm.Frame(Math.Clamp(frame, 0, hangingArm.FrameCount - 1));
			d.DrawDataCache.Add(Data(hangTex, at, (hx0, hy0, hw, hh), armColor, 0f, origin, fx) with { shader = shader });
			hanging = true;
		}
		Record(d, new Drawn(Main.GameUpdateCount, a.Name, frame, hotspot, holding, hanging, hand, shader,
			stone ? Modes.Stone : lying ? Modes.Lying : Modes.Body, pose.Seat, pose.Act, arm));
	}

	private static void Record(in PlayerDrawSet d, in Drawn drawn)
	{
		if (d.shadow == 0f && d.drawPlayer.whoAmI is >= 0 and <= Main.maxPlayers)
			Last[d.drawPlayer.whoAmI] = drawn;
	}

	/// <summary>The middle of the grappling hooks the character hangs from, as Terraria's PlayerFrame averages them.</summary>
	private static Vector2? Hooks(Player p)
	{
		Vector2 sum = Vector2.Zero;
		int n = 0;
		for (int i = 0; i < p.grapCount && i < p.grappling.Length; i++)
			if (p.grappling[i] >= 0 && p.grappling[i] < Main.maxProjectiles && Main.projectile[p.grappling[i]].active) {
				sum += Main.projectile[p.grappling[i]].Center;
				n++;
			}
		return n == 0 ? null : sum / n;
	}

	/// <summary>The angle from the shoulder to where Terraria holds the item (forward and down when it is at the shoulder).</summary>
	private static float ToItem(Vector2 shoulder, Vector2 item, int dir)
	{
		Vector2 to = item - shoulder;
		return to.LengthSquared() < 16f ? (dir > 0 ? 0.7f : MathF.PI - 0.7f) : MathF.Atan2(to.Y, to.X);
	}

	/// <summary>Noita's holding arm from a shoulder at an angle (flipped upright when pointing left); returns its hand.</summary>
	private static Vector2 DrawArm(ref PlayerDrawSet d, WitchSprite w, Texture2D armTex, Vector2 shoulder, float angle, Color c, int shader)
	{
		RectAnimation held = w.Arm.Get(w.Arm.DefaultAnimation);
		var (ax, ay, aw, ah) = held.Frame(0);
		bool left = MathF.Cos(angle) < 0;
		var armOrigin = new Vector2(w.Arm.OffsetX + 0.5f, left ? ah - (w.Arm.OffsetY + 0.5f) : w.Arm.OffsetY + 0.5f);
		d.DrawDataCache.Add(Data(armTex, (shoulder - Main.screenPosition).Floor(), (ax, ay, aw, ah), c, angle, armOrigin,
			left ? SpriteEffects.FlipVertically : SpriteEffects.None) with { shader = shader });
		return HandFrom(w, shoulder, angle);
	}

	/// <summary>
	/// The lying witch's hotspot in a bed: its opaque pixels (first frame, so the breathing does not move it) centred on the
	/// point Terraria turns its sleeping character round, their lowest row <see cref="LieDepth"/> below it.
	/// </summary>
	private static Vector2 LyingHotspot(WitchSprite w, RectAnimation a, ref PlayerDrawSet d, int dir)
	{
		Vector2 pivot = d.Position + d.rotationOrigin;
		var v = w.Visible(a.Name, 0);
		var (ox, oy) = w.Origin(a);
		float x = pivot.X - dir * (v.X + v.W / 2f - ox) * Scale;
		float y = pivot.Y + LieDepth - (v.Y + v.H - oy) * Scale;
		return new Vector2(x, y);
	}

	/// <summary>
	/// The dead: Noita's ragdoll (head, body, legs) moved and turned as Terraria moves and turns a dead character's head,
	/// body and legs (Player.headPosition / headRotation and the rest), fading with it.
	/// </summary>
	private static void DrawRagdoll(ref PlayerDrawSet d, WitchSprite w, Color c, int shader, int dir)
	{
		Player p = d.drawPlayer;
		RectAnimation stand = w.Body.Get(WitchSprite.Stand);
		var (ox, oy) = w.Origin(stand);
		Vector2 hotspot = HotspotWorld(w, p, d.Position);
		float g = Math.Sign(p.gravDir) == 0 ? 1 : Math.Sign(p.gravDir);
		int drawn = 0;
		foreach (RagdollPart part in w.Ragdoll) {
			if (Tex(part.File) is not { } tex)
				continue;
			var (cx, cy) = part.Center;
			(Vector2 moved, float turned) = part.Part switch {
				WitchPart.Head => (p.headPosition, p.headRotation),
				WitchPart.Legs => (p.legPosition, p.legRotation),
				_ => (p.bodyPosition, p.bodyRotation),
			};
			Vector2 centre = hotspot + new Vector2((cx - ox) * dir, (cy + w.RagdollShift - oy) * g) * Scale + moved;
			var origin = new Vector2(dir < 0 ? part.Width - cx : cx, g < 0 ? part.Height - cy : cy);
			var fx = (dir < 0 ? SpriteEffects.FlipHorizontally : SpriteEffects.None) | (g < 0 ? SpriteEffects.FlipVertically : SpriteEffects.None);
			d.DrawDataCache.Add(Data(tex, (centre - Main.screenPosition).Floor(), null, c, turned, origin, fx) with { shader = shader });
			drawn++;
		}
		Record(d, new Drawn(Main.GameUpdateCount, WitchAnimator.Lie, drawn, hotspot, false, false, default, shader, Modes.Ragdoll, WitchSeat.Dead));
	}

	/// <summary>
	/// A ghost (a hardcore character's after death): Noita's player ghost in place of Terraria's, standing still or flying
	/// about, see-through like Terraria's.
	/// </summary>
	public static bool DrawGhost(Camera camera, Player p, Vector2 position, float shadow)
	{
		if (!Worn(p) || Sprite is not { Ghost: not null } w || Tex(w.Ghost.ImageFile) is not { } tex)
			return false;
		bool moving = p.velocity.LengthSquared() > 0.5f;
		RectAnimation a = w.Ghost.Get(moving && w.Ghost.Animations.ContainsKey("fly_move") ? "fly_move" : w.Ghost.DefaultAnimation);
		int frame = (int)(Main.GameUpdateCount / NoitaScale.TicksPerSecondF / Math.Max(0.001f, a.FrameWait)) % Math.Max(1, a.FrameCount);
		var (fx0, fy0, fw, fh) = a.Frame(frame);
		var (ox, oy) = a.HasOffset ? (a.OffsetX, a.OffsetY) : (w.Ghost.OffsetX, w.Ghost.OffsetY);
		bool left = p.direction < 0;
		Vector2 centre = position + p.Size / 2f;
		Color light = Lighting.GetColor((int)(p.Center.X / WorldScale.TileWorldPixels), (int)(p.Center.Y / WorldScale.TileWorldPixels), Color.White);
		Color c = p.GetImmuneAlpha(Color.Lerp(light, Color.White, 0.35f), shadow) * (0.75f * (1f - Math.Max(0.5f, shadow - 0.5f)) * 2f);
		camera.SpriteBatch.Draw(tex, (centre - camera.UnscaledPosition).Floor(), new Rectangle(fx0 * Up, fy0 * Up, fw * Up, fh * Up), c, 0f,
			new Vector2(left ? fw - ox : ox, oy) * Up, Scale / Up, left ? SpriteEffects.FlipHorizontally : SpriteEffects.None, 0f);
		if (shadow == 0f && p.whoAmI is >= 0 and <= Main.maxPlayers)
			Last[p.whoAmI] = new Drawn(Main.GameUpdateCount, a.Name, frame, centre, false, false, default, 0, Modes.Ghost, WitchSeat.Dead);
		return true;
	}

	/// <summary>The head icon (map, player lists): the hood of the first standing frame where Terraria draws the head.</summary>
	public static void DrawHead(ref PlayerDrawSet d)
	{
		Player p = d.drawPlayer;
		WitchSprite w = Sprite;
		Texture2D body = w == null ? null : Tex(w.Body.ImageFile);
		if (body == null)
			return;
		RectAnimation a = w.Body.Get(WitchSprite.Stand);
		var (fx0, fy0, fw, _) = a.Frame(0);
		int rows = Math.Max(1, w.ShoulderAt(a.Name, 0).Y + 1); // the hood and face, down to the shoulder
		var (ox, _) = w.Origin(a);
		bool left = p.direction < 0;
		var origin = new Vector2(left ? fw - ox : ox, rows / 2f);
		Vector2 at = d.Position + new Vector2(p.width / 2f, 4f) - Main.screenPosition;
		d.DrawDataCache.Add(Data(body, at.Floor(), (fx0, fy0, fw, rows), d.colorArmorHead, 0f, origin,
			left ? SpriteEffects.FlipHorizontally : SpriteEffects.None));
	}

	/// <summary>Where the character is: dead, in a bed, on a seat, riding (as <see cref="WitchRules.ForMount"/> rides the mount), or on its feet.</summary>
	public static WitchSeat Seat(Player p, bool? sitting = null) =>
		p.dead ? WitchSeat.Dead
		: p.tongued ? WitchSeat.Free
		: p.sleeping.isSleeping ? WitchSeat.Sleep
		: p.sitting.isSitting ? WitchSeat.Sit
		: p.mount.Active ? WitchRules.ForMount(p.legFrame.Y / Math.Max(1, p.legFrame.Height),
			sitting ?? p.mount.Type is MountID.GolfCartSomebodySaveMe or MountID.WitchBroom or MountID.SpookyWood)
		: WitchSeat.Free;

	/// <summary>The wearer's state for the animation, read from Terraria's character.</summary>
	public static WitchPose Pose(Player p) => Read(p).Pose;

	/// <summary>The wearer's state for the animation and the holding arm, read from Terraria's character (every peer reads it alike).</summary>
	public static (WitchPose Pose, WitchArm Arm) Read(Player p, bool? sitting = null)
	{
		bool ground = p.velocity.Y == 0f;
		bool swimming = p.wet && !ground && !p.mount.Active;
		bool flying = !ground && !swimming && (p.wingsLogic > 0 && p.controlJump && p.jump == 0 || p.rocketFrame || p.carpetFrame >= 0 ||
			p.slowFall && p.velocity.Y * p.gravDir > 0 && !p.controlDown || p.sandStorm);
		bool moving = Math.Abs(p.velocity.X) > 0.3f;
		WitchSeat seat = Seat(p, sitting);
		WitchAct act = WitchAct.None;
		WitchArm arm = WitchArm.None;
		float progress = 0;
		Item item = p.HeldItem;
		bool shown = false;
		if (item != null && item.type > ItemID.None && !p.dead) {
			if (p.itemAnimation > 0) {
				// a Noita thing (a flask, a tablet) is thrown as in Noita; so are Terraria's thrown weapons
				bool thrown = item.useStyle == ItemUseStyleID.Swing && (item.ModItem is NoitaThing && p.altFunctionUse != 2 || item.noUseGraphic && item.shoot > ProjectileID.None);
				(act, arm) = WitchRules.ForUse(item.useStyle, thrown);
				progress = 1f - p.itemAnimation / (float)Math.Max(1, p.itemAnimationMax);
				shown = !item.noUseGraphic && item.useStyle != ItemUseStyleID.HiddenAnimation;
			}
			else if (item.holdStyle != ItemHoldStyleID.None && !p.pulley && p.CanVisuallyHoldItem(item) && (!p.wet || !item.noWet)) {
				(act, arm) = WitchRules.ForHold(item.holdStyle);
				shown = !item.noUseGraphic;
			}
		}
		// the body's own doings outrank an item only held
		if (act == WitchAct.None || p.itemAnimation == 0) {
			WitchAct body = p.pulley ? WitchAct.HoldUp
				: p.isPettingAnimal ? WitchAct.Pet
				: p.shieldRaised ? WitchAct.Brace
				: p.sliding ? WitchAct.Cling
				: p.tongued ? WitchAct.Dragged
				: p.dashDelay < 0 || p.eocDash > 0 ? WitchAct.Dash
				: ground && moving && (p.slippy || p.slippy2 || p.windPushed) && !p.controlLeft && !p.controlRight ? WitchAct.Slip
				: WitchAct.None;
			if (body != WitchAct.None)
				act = body;
		}
		if (p.mount.Active && act is WitchAct.Dash or WitchAct.Slip or WitchAct.Cling)
			act = WitchAct.None;
		// the tongue moves the character itself, even during an unfinished item use or while still mounted
		if (p.tongued && !p.dead) {
			act = WitchAct.Dragged;
			arm = WitchArm.None;
		}
		arm = WitchRules.ArmFor(seat, act, arm, shown);
		// hanging from grappling hooks with the hands free: the arm reaches for them
		if (arm == WitchArm.None && seat == WitchSeat.Free && !WitchRules.BodyShowsArm(act) && p.grapCount > 0 && p.grappling[0] >= 0)
			arm = WitchArm.ToHook;
		bool held = p.frozen || p.webbed || p.stoned;
		bool burning = p.onFire || p.onFire2 || p.onFire3 || p.burned || p.onFrostBurn || p.onFrostBurn2 || p.lavaWet ||
			p.GetModPlayer<Content.Runtime.NoitaEffectsPlayer>().Has("ON_FIRE");
		bool ailing = p.poisoned || p.venom || p.suffocating || p.stinky;
		return (new WitchPose(ground, flying, swimming, moving, moving && Math.Abs(p.velocity.X) > p.maxRunSpeed + 0.5f,
			moving && Math.Sign(p.velocity.X) != (p.direction < 0 ? -1 : 1), p.velocity.Y * p.gravDir < 0,
			seat, act, progress, held, burning, ailing), arm);
	}
}

/// <summary>The costume's animation for each character (every peer animates every character it draws) and the hidden layers.</summary>
public sealed class WitchPlayer : ModPlayer
{
	public readonly WitchAnimator Animator = new();
	internal bool DrawDeathCorpse { get; set; } = true;
	/// <summary>The last tick an accessory slot showed the robe (<see cref="WitchRobe.UpdateVisibleAccessory"/>).</summary>
	internal uint VisibleTick;
	private const int InvisibilityRevealFrames = 300;
	private bool _wasDead;
	private uint? _revealedAt;
	private bool _hiddenOnRevealFrame;
	private bool _wasFalling;
	private const int VomitPoseFrames = 15;
	private uint _vomitTick;
	private VomitPoseCue _vomitCue;
	private object _vomitLife;
	private long _seenVomit;
	internal VomitPoseCue LiveVomit => Player.active && !Player.dead && !Player.ghost &&
		ReferenceEquals(_vomitLife, Player.GetModPlayer<Cells.MatterContactPlayer>().Life) &&
		unchecked(Main.GameUpdateCount - _vomitTick) < VomitPoseFrames ? _vomitCue : default;

	internal void BeginVomit()
	{
		if (!WitchCostume.Worn(Player)) return;
		object life = Player.GetModPlayer<Cells.MatterContactPlayer>().Life;
		uint tick = Main.GameUpdateCount;
		if (_vomitCue.Active && _vomitTick == tick && ReferenceEquals(life, _vomitLife)) return;
		_vomitTick = tick;
		_vomitLife = life;
		_vomitCue = new(Environment.TickCount64, WitchCostume.Pose(Player).Swimming);
		if (LocalSinglePlayer) Animator.Vomit(_vomitCue.Swimming, 0);
	}

	internal void ReceiveVomit(VomitPoseCue cue, double age)
	{
		if (cue.At <= _seenVomit || Player.dead || Player.ghost || PlayerCessation.IsAbsent(Player) || age >= 240) return;
		_seenVomit = cue.At;
		Animator.Vomit(cue.Swimming, (float)(age / 1000));
	}

	internal bool AuthoritativeNativeInvisibility => !Player.dead && (Main.netMode == NetmodeID.Server || LocalSinglePlayer) &&
		(Player.GetModPlayer<NoitaEffectsPlayer>().Has("INVISIBILITY") || Player.GetModPlayer<LitePerkPlayer>().Has("INVISIBILITY"));

	internal bool AuthoritativeSpriteInvisible => CanHide(Main.GameUpdateCount) &&
		!Cells.Stains.RevealsInvisibleSprite(Player);

	private bool LocalSinglePlayer => Main.netMode == NetmodeID.SinglePlayer && Player.whoAmI == Main.myPlayer;
	internal bool NativeInvisibility => Main.netMode == NetmodeID.MultiplayerClient
		? NetworkSession.Client?.MinaAppearance.Visual(Player).NativeInvisibility == true : AuthoritativeNativeInvisibility;
	internal bool SpriteInvisible => SpriteAppearance.Invisible;
	internal (bool Invisible, SpriteStains Pixels, uint Version) SpriteAppearance {
		get {
			if (Main.netMode == NetmodeID.MultiplayerClient && NetworkSession.Client is { } peer) {
				var sample = peer.MinaAppearance.Visual(Player);
				return (sample.Invisible, sample.Pixels, sample.Tick);
			}
			if (!LocalSinglePlayer) return default;
			var (pixels, version) = Cells.Stains.RenderStains(Player);
			return (AuthoritativeNativeInvisibility && AuthoritativeSpriteInvisible, pixels, version);
		}
	}

	private bool CanHide(uint frame) => _revealedAt is not { } revealed ||
		(frame == revealed ? _hiddenOnRevealFrame : frame - revealed >= InvisibilityRevealFrames);

	internal void RevealSprite()
	{
		uint frame = Main.GameUpdateCount;
		if (!AuthoritativeNativeInvisibility || frame == _revealedAt)
			return;
		_hiddenOnRevealFrame = CanHide(frame);
		_revealedAt = frame;
	}

	public override void PostUpdate()
	{
		if (!Player.dead) DrawDeathCorpse = true;
		if (_revealedAt != null && !AuthoritativeNativeInvisibility)
			_revealedAt = null;
		Step();
	}

	public override void OnEnterWorld()
	{
		DrawDeathCorpse = true;
		_revealedAt = null;
		_seenVomit = 0;
		_vomitCue = default;
		_vomitLife = null;
	}

	// the dead are not updated past UpdateDead: their pose still has to turn to the ragdoll, and back on respawning
	public override void UpdateDead()
	{
		_revealedAt = null;
		Step();
	}

	private void Step()
	{
		if (WitchCostume.Sprite is not { } w) {
			Animator.Reset();
			_wasDead = Player.dead;
			_wasFalling = false;
			return;
		}
		if (_wasDead && !Player.dead)
			Animator.Respawned();
		_wasDead = Player.dead;
		WitchPose pose = WitchCostume.Pose(Player);
		(string name, int frame) = (Animator.Animation, Animator.Frame);
		Animator.Step(w.Body, pose, NoitaScale.Dt);
		if (!Main.dedServ && WitchCostume.Worn(Player))
			NativeWitchMovementAudio.Update(Player, w.Body, pose, Animator, name != Animator.Animation || frame != Animator.Frame, _wasFalling);
		_wasFalling = pose.Seat == WitchSeat.Free && !pose.Swimming && Player.velocity.Y * Player.gravDir > 0;
	}

	public override void OnHurt(Player.HurtInfo info)
	{
		Animator.Hurt();
		if (info.Damage > 0)
			RevealSprite();
	}

	public override void HideDrawLayers(PlayerDrawSet drawInfo)
	{
		if (!WitchCostume.Showing(Player))
			return;
		PlayerDrawLayer[] covered = WitchCostume.Covered;
		foreach (PlayerDrawLayer layer in covered)
			// a raised shield stays in front of the body, as Terraria draws it (an item held, not a part of the body)
			// Mod mounts can draw themselves through the front-accessory entry point. Leave that layer available
			// while riding one, including its ordinary front accessory; never undo another mod's Hide().
			if ((layer != PlayerDrawLayers.Shield || !Player.shieldRaised) &&
				(layer != PlayerDrawLayers.FrontAccFront || !Player.mount.Active || Player.mount.Type < MountID.Count))
				layer.Hide();
		if (WitchCostume.DrawingStone && Player.stoned)
			// a statue: nothing but the stone witch, as Terraria draws nothing but its stone
			foreach (PlayerDrawLayer layer in PlayerDrawLayerLoader.Layers)
				if (layer is not WitchCostumeLayer)
					layer.Hide();
		if (!drawInfo.headOnlyRender && drawInfo.shadow == 0f && Player.whoAmI is >= 0 and <= Main.maxPlayers)
			WitchCostume.Hidden[Player.whoAmI] = (Main.GameUpdateCount, covered.Length);
	}
}

/// <summary>Draws the costume in place of the body (and, for the map and player lists, the hood in place of the head).</summary>
public sealed class WitchCostumeLayer : PlayerDrawLayer
{
	public override bool IsHeadLayer => true;

	public override Position GetDefaultPosition() => new Between(PlayerDrawLayers.Torso, PlayerDrawLayers.OffhandAcc);

	public override bool GetDefaultVisibility(PlayerDrawSet drawInfo) => WitchCostume.Showing(drawInfo.drawPlayer);

	protected override void Draw(ref PlayerDrawSet drawInfo)
	{
		if (drawInfo.headOnlyRender)
			WitchCostume.DrawHead(ref drawInfo);
		else
			WitchCostume.DrawBody(ref drawInfo);
	}
}

/// <summary>
/// Routes the world costume through Terraria's player renderer, including Noita's own visibility, stone and ghost visuals.
/// </summary>
public sealed class WitchCostumeRenderer : ModSystem
{
	public override void Load()
	{
		if (Main.dedServ)
			return;
		On_LegacyPlayerRenderer.DrawPlayerFull += DrawFull;
		On_LegacyPlayerRenderer.DrawPlayerStoned += DrawStoned;
		On_LegacyPlayerRenderer.DrawGhost += DrawGhost;
	}

	public override void Unload()
	{
		On_LegacyPlayerRenderer.DrawPlayerFull -= DrawFull;
		On_LegacyPlayerRenderer.DrawPlayerStoned -= DrawStoned;
		On_LegacyPlayerRenderer.DrawGhost -= DrawGhost;
	}

	private static void DrawFull(On_LegacyPlayerRenderer.orig_DrawPlayerFull orig, LegacyPlayerRenderer self, Camera camera, Player p)
	{
		const int hideWhileIdle = -750;
		if (!p.invis || p.aggro > hideWhileIdle || p.dead || p.ghost || p.stoned ||
			!p.GetModPlayer<WitchPlayer>().NativeInvisibility || !WitchCostume.Showing(p) || p.GetModPlayer<PlayerShape>().Shape != null) {
			orig(self, camera, p);
			return;
		}
		// Ask Terraria for the ordinary world layers so the costume can draw its native coverage.
		int aggro = p.aggro;
		p.aggro = hideWhileIdle + 1;
		try { orig(self, camera, p); }
		finally { p.aggro = aggro; }
	}

	private static void DrawStoned(On_LegacyPlayerRenderer.orig_DrawPlayerStoned orig, LegacyPlayerRenderer self, Camera camera, Player p, Vector2 position)
	{
		if (p.dead || !WitchCostume.Showing(p)) {
			orig(self, camera, p, position);
			return;
		}
		WitchCostume.DrawingStone = true;
		try {
			self.DrawPlayer(camera, p, position, p.fullRotation, p.fullRotationOrigin);
		}
		finally {
			WitchCostume.DrawingStone = false;
		}
	}

	private static void DrawGhost(On_LegacyPlayerRenderer.orig_DrawGhost orig, LegacyPlayerRenderer self, Camera camera, Player p, Vector2 position, float shadow)
	{
		if (!WitchCostume.DrawGhost(camera, p, position, shadow))
			orig(self, camera, p, position, shadow);
	}
}
