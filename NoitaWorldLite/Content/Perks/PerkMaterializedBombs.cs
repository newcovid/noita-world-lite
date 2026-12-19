using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

public sealed class PerkMaterializedBombs : ModPlayer
{
	internal const string Id = "ABILITY_ACTIONS_MATERIALIZED";
	internal readonly record struct ThrowCard(int Uses, int Stack, Vector2 Aim);
	private long _nextThrow;

	internal static bool CanThrow(Player player) => player.selectedItem is >= 0 and < 10 &&
		player.HeldItem.ModItem is SpellItem { UsesRemaining: > 0 } card && card.CardId != Guid.Empty &&
		player.GetModPlayer<LitePerkPlayer>().Has(Id) && PerkThrowControls.Projectiles.ContainsKey(card.Action.Id);

	internal static bool TryPlan(Player player, byte slot, ThrowCard request, out Dictionary<byte, Item> changes)
	{
		changes = null;
		if (player.GetModPlayer<PerkMaterializedBombs>()._nextThrow > NoitaWand.Frame ||
			!player.GetModPlayer<LitePerkPlayer>().Has(Id) || PlayerCessation.IsAbsent(player) ||
			ControlSuppressionPlayer.IsBlocked(player) || player.noItems || slot >= 10 || player.selectedItem != slot ||
			player.inventory[slot].ModItem is not SpellItem spell || spell.UsesRemaining <= 0 ||
			spell.UsesRemaining != request.Uses || spell.Item.stack != request.Stack ||
			!PerkThrowControls.Projectiles.ContainsKey(spell.Action.Id) || TWorld.Instance == null)
			return false;

		var remaining = spell.Item.Clone();
		if (remaining.stack == 1) {
			((SpellItem)remaining.ModItem).UsesRemaining--;
			changes = new() { [slot] = remaining };
			return true;
		}

		int free = Array.FindIndex(player.inventory, 0, 50, item => item.IsAir);
		if (free < 0)
			return false;
		remaining.stack--;
		Item thrown = spell.Item.Clone();
		thrown.stack = 1;
		var used = (SpellItem)thrown.ModItem;
		used.CardId = Guid.NewGuid();
		used.UsesRemaining--;
		changes = new() { [slot] = remaining, [(byte)free] = thrown };
		return true;
	}

	internal void Throw(string action, Vector2 aim)
	{
		_nextThrow = NoitaWand.Frame + 30;
		if (PlayerCessation.IsAbsent(Player) || TWorld.Instance is not { } world ||
			!PerkThrowControls.Projectiles.TryGetValue(action, out string projectile))
			return;

		Vector2 from = InheritTransformBehaviour.NativePlayerPosition(Player);
		from += new Vector2(aim.X < from.X * NoitaScale.Px ? -4.5f : 4.5f, -5f);
		Vector2 direction = PerkThrowControls.Direction(Player, aim - from * NoitaScale.Px);
		var shot = new Shot();
		shot.Projectiles.Add(new() { EntityFile = projectile, ActionId = action, Owner = shot });
		var shooter = world.PlayerEntity(Player);
		Player.GetModPlayer<LitePerkTactics>().Expose();
		ShotSpawner.SpawnShot(shot, shooter, from.X, from.Y,
			MathF.Atan2(direction.Y, direction.X), 1f, 0,
			rootCreated: entity => {
				bool itemThrow = PerkThrowControls.Motion.TryGetValue(action, out var motion);
				Vector2 throwVelocity = direction * (itemThrow ? motion.Speed : 260f);
				if (entity.First<VelocityBehaviour>(true) is { } velocity)
					velocity.Velocity = throwVelocity;
				// The native pass goes through the item throw with its own physical launch input.
				if (itemThrow && entity.First<PhysicsBodyBehaviour>(true) is { } body)
					body.ItemThrowVelocity = throwVelocity;
			});
	}
}

public sealed class PerkThrowControls : ModSystem
{
	internal readonly record struct HandSprite(string File, Vector2 Pivot, float AimRotation);
	internal readonly record struct ThrowMotion(float Speed, string Material);
	internal static readonly Dictionary<string, string> Projectiles = new(StringComparer.Ordinal);
	internal static readonly Dictionary<string, ThrowMotion> Motion = new(StringComparer.Ordinal);
	internal static readonly Dictionary<string, HandSprite> HandSprites = new(StringComparer.Ordinal);

	public override void PostSetupContent()
	{
		// Noita uses the projectile in an equipped card's AbilityComponent rather than the wand action.
		if (NoitaRuntime.Catalog == null) return;
		foreach (var action in NoitaRuntime.Catalog.All) {
			if (string.IsNullOrEmpty(action.CustomXmlFile) || !NoitaRuntime.Vfs.TryReadText(action.CustomXmlFile, out var xml))
				continue;
			var card = EntityXml.ParseXml(xml);
			foreach (XElement ability in card.Elements("AbilityComponent")) {
				if ((string)ability.Attribute("throw_as_item") != "1" ||
					(string)ability.Attribute("entity_file") is not { Length: > 0 } file || !NoitaRuntime.Vfs.Exists(file)) continue;
				Projectiles[action.Id] = file;
				if ((string)ability.Attribute("simulate_throw_as_item") == "1" && NoitaRuntime.Factory.Xml.Load(file) is { } definition &&
					definition.Components.FirstOrDefault(c => c.Type == "PhysicsThrowableComponent") is { } throwable) {
					string material = definition.Components.FirstOrDefault(c => c.Type == "PhysicsImageShapeComponent")?.Attr("material");
					float speed = Math.Min(180f * ReadFloat(throwable.Attr("throw_force_coeff"), 1f), ReadFloat(throwable.Attr("max_throw_speed"), 180f));
					Motion[action.Id] = new(speed, material);
				}
				var sprite = card.Elements("SpriteComponent").FirstOrDefault(e =>
					((string)e.Attribute("_tags"))?.Split(',').Contains("enabled_in_hand") == true);
				if ((string)sprite?.Attribute("image_file") is { Length: > 0 } image && NoitaRuntime.Vfs.Exists(image)) {
					HandSprites[action.Id] = new(image, new(ReadFloat(sprite, "offset_x"), ReadFloat(sprite, "offset_y")),
						ReadFloat(ability, "rotate_hand_amount"));
					if (!Main.dedServ) _ = NoitaRuntime.Texture4x(image);
				}
			}
		}
	}

	private static float ReadFloat(XElement element, string name) => ReadFloat((string)element.Attribute(name), 0);
	private static float ReadFloat(string text, float fallback) =>
		float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) && float.IsFinite(value) ? value : fallback;

	internal static Vector2 Direction(Player player, Vector2 offset) =>
		offset.LengthSquared() < 1f ? new Vector2(player.direction, 0) : Vector2.Normalize(offset);

	internal static bool TryHeld(Player player, out HandSprite sprite)
	{
		sprite = default;
		return player.HeldItem?.ModItem is SpellItem { UsesRemaining: > 0 } card &&
			player.GetModPlayer<LitePerkPlayer>().Has(PerkMaterializedBombs.Id) && HandSprites.TryGetValue(card.Action.Id, out sprite);
	}

	public override void Unload() { Projectiles.Clear(); Motion.Clear(); HandSprites.Clear(); }
}

public sealed class HeldMaterializedCardLayer : PlayerDrawLayer
{
	private const string GuideDot = "data/ui_gfx/1px_white.png";
	public override Position GetDefaultPosition() => new AfterParent(PlayerDrawLayers.HeldItem);
	public override bool GetDefaultVisibility(PlayerDrawSet d) => d.shadow == 0f && !d.drawPlayer.dead &&
		!d.drawPlayer.frozen && !d.drawPlayer.pulley && !d.drawPlayer.sleeping.isSleeping && PerkThrowControls.TryHeld(d.drawPlayer, out _);

	protected override void Draw(ref PlayerDrawSet d)
	{
		const int textureScale = WandLook.TextureScale;
		if (!PerkThrowControls.TryHeld(d.drawPlayer, out var held) ||
			NoitaRuntime.Texture4x(held.File) is not { IsLoaded: true, Value: { IsDisposed: false } texture })
			return;
		float angle = HeldWandLayer.AimAngle(d.drawPlayer);
		Vector2 grip = HeldWandLayer.DrawnGrip(ref d, angle);
		bool left = MathF.Cos(angle) < 0;
		float tilt = left ? MathHelper.WrapAngle(angle - MathHelper.Pi) : angle;
		float nativeWidth = texture.Width / (float)textureScale;
		Vector2 pivot = (left ? new Vector2(nativeWidth - held.Pivot.X, held.Pivot.Y) : held.Pivot) * textureScale;
		Color light = Lighting.GetColor((int)(grip.X / 16), (int)(grip.Y / 16));
		d.DrawDataCache.Add(new DrawData(texture, (grip - Main.screenPosition).Floor(), null, light,
			tilt * held.AimRotation, pivot, WandIconMetrics.TextureDrawScale(NoitaScale.Px, textureScale),
			left ? SpriteEffects.FlipHorizontally : SpriteEffects.None));
		Player player = d.drawPlayer;
		if (player.whoAmI == Main.myPlayer && player.HeldItem.ModItem is SpellItem card &&
			PerkThrowControls.Motion.TryGetValue(card.Action.Id, out var motion) &&
			NoitaRuntime.Texture1x(GuideDot) is { IsLoaded: true, Value: { IsDisposed: false } dot }) {
			Vector2 aim = PerkThrowControls.Direction(player, PlayerAim.Of(player) - grip);
			DrawGuide(ref d, dot, grip / NoitaScale.Px, aim * motion.Speed,
				PhysicsWorld.Gravity * BodyRig.GravityScaleOf(motion.Material));
		}
	}

	private static void DrawGuide(ref PlayerDrawSet draw, Texture2D dot, Vector2 at, Vector2 velocity, float gravity)
	{
		// The native pass projects four simulation frames per step and scrolls the white pixel along it over twenty frames.
		const float step = 4f / NoitaScale.TicksPerSecondF;
		float offset = NoitaWand.Frame % 20 / 20f;
		var cells = MatterSystem.World ?? ClientMatter.World;
		for (int i = 0; i < 100; i++) {
			velocity.Y += gravity * step;
			Vector2 next = at + velocity * step;
			Vector2 side = new(-velocity.Y, velocity.X);
			if (side != Vector2.Zero) side = Vector2.Normalize(side) * 5f;
			if (Solid(next) || Solid(next + side) || Solid(next - side)) break;
			Vector2 point = Vector2.Lerp(at, next, offset).Floor() * NoitaScale.Px - Main.screenPosition;
			draw.DrawDataCache.Add(new DrawData(dot, point, null, Color.White, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None));
			at = next;
		}
		bool Solid(Vector2 point) => TileRay.SolidPixelAt(point * NoitaScale.Px) ||
			cells?.BlocksAt((int)point.X, (int)point.Y) == true;
	}
}
