using System;
using System.Collections.Generic;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native melee uses can strike world-owned and summoned rigid props on the authority.</summary>
public sealed class NativePropSwords : ModPlayer
{
	private Item _sword;
	private NetworkPeer _peer;
	private readonly HashSet<int> _struckEntityIds = new();

	public override void Load()
	{
		On_Player.ItemCheck_StartActualUse += StartSwing;
		On_Player.ItemCheck_GetMeleeHitbox += ReadLocalSwing;
		On_Player.ItemCheck_ApplyUseStyle += ReadServerSwing;
	}

	public override void Unload()
	{
		On_Player.ItemCheck_StartActualUse -= StartSwing;
		On_Player.ItemCheck_GetMeleeHitbox -= ReadLocalSwing;
		On_Player.ItemCheck_ApplyUseStyle -= ReadServerSwing;
	}

	public override void PreUpdate()
	{
		if (_sword != null && (!ReferenceEquals(_sword, Player.HeldItem) || !CanAct(Player))) {
			_sword = null;
			_struckEntityIds.Clear();
		}
	}

	private static void StartSwing(On_Player.orig_ItemCheck_StartActualUse original, Player player, Item item)
	{
		original(player, item);
		if (Main.netMode == NetmodeID.MultiplayerClient) return;
		var swing = player.GetModPlayer<NativePropSwords>();
		swing._sword = null;
		swing._peer = null;
		swing._struckEntityIds.Clear();
		if (!IsMeleeItem(item) || !CanAct(player) || player.itemAnimation <= 0) return;
		if (Main.netMode == NetmodeID.Server && (!NetworkSession.Peers.TryGetValue(player.whoAmI, out swing._peer) ||
			!WorldReplication.InteractionReady(swing._peer))) return;
		swing._sword = item;
	}

	private static void ReadLocalSwing(On_Player.orig_ItemCheck_GetMeleeHitbox original, Player player, Item item, Rectangle frame,
		out bool dontAttack, out Rectangle box)
	{
		original(player, item, frame, out dontAttack, out box);
		if (Main.netMode != NetmodeID.SinglePlayer || dontAttack || !IsMeleeItem(item)) return;
		var swing = player.GetModPlayer<NativePropSwords>();
		if (swing.Accepts(item)) swing.Strike(box);
	}

	private static void ReadServerSwing(On_Player.orig_ItemCheck_ApplyUseStyle original, Player player, float mountOffset, Item item, Rectangle frame)
	{
		original(player, mountOffset, item, frame);
		if (Main.netMode != NetmodeID.Server || !IsMeleeItem(item)) return;
		var swing = player.GetModPlayer<NativePropSwords>();
		Item held = player.HeldItem;
		if (IsMeleeItem(held) && swing.Accepts(held)) swing.Strike(ServerBox(player, held, mountOffset));
	}

	private static bool IsMeleeItem(Item item) =>
		item != null && item.type > ItemID.None && !item.noMelee && item.damage > 0 && item.useStyle != ItemUseStyleID.None;

	private static bool CanAct(Player player) => player.active && !player.dead && !player.ghost;

	private bool Accepts(Item item) => ReferenceEquals(_sword, item) && ReferenceEquals(item, Player.HeldItem) &&
		IsMeleeItem(item) && Player.itemAnimation > 0 && CanAct(Player) && (Main.netMode != NetmodeID.Server ||
			NetworkSession.Peers.TryGetValue(Player.whoAmI, out var peer) && ReferenceEquals(peer, _peer) && WorldReplication.InteractionReady(peer));

	// The dedicated host skips the visual item pose. Use the item's frame bounds and the same three swing phases.
	private static Rectangle ServerBox(Player player, Item item, float mountOffset)
	{
		int frameSize = Math.Max(32, Math.Max(item.width, item.height));
		int size = (int)(frameSize * player.GetAdjustedItemScale(item));
		if (item.useStyle != ItemUseStyleID.Swing) {
			float reachX = player.Center.X + player.direction * size * 0.5f;
			float reachY = player.Center.Y + mountOffset;
			return new Rectangle((int)(reachX - size * 0.5f), (int)(reachY - size * 0.5f), size, size);
		}
		double phase = (double)player.itemAnimation / player.itemAnimationMax;
		bool early = phase >= .666, late = phase < .333;
		float gripX = player.Center.X + (early ? -10 : 6) * player.direction;
		float gripY = player.position.Y + (late ? 24 : 10) + mountOffset;
		if (ItemID.Sets.UsesBetterMeleeItemLocation[item.type]) {
			var offset = early ? new Vector2(4, -2) : late ? new Vector2(-4, 1) : new Vector2(-6, -4);
			gripX += offset.X * player.direction;
			gripY += offset.Y * player.gravDir;
		}
		if (player.gravDir == -1) gripY = player.Bottom.Y + player.position.Y - gripY;
		var box = new Rectangle((int)gripX - (player.direction == -1 ? size : 0),
			(int)gripY - (player.gravDir == 1 ? size : 0), size, size);
		if (early) {
			if (player.direction == 1) box.X -= (int)(size * 1.2);
			box.Y -= (int)((size * 1.4 - size) * player.gravDir);
			box.Width = size * 2;
			box.Height = (int)(size * 1.4);
		} else if (late) {
			if (player.direction == -1) box.X -= (int)(size * 1.4 - size);
			box.Y += (int)(size * .5 * player.gravDir);
			box.Width = (int)(size * 1.4);
			box.Height = (int)(size * 1.1);
		}
		return box;
	}

	private void Strike(Rectangle box)
	{
		if (box.Width <= 0 || box.Height <= 0 || TWorld.Instance is not { } world || _sword == null)
			return;
		int damage = Player.GetWeaponDamage(_sword);
		if (damage <= 0)
			return;

		float scale = NoitaScale.Px;
		var from = Player.MountedCenter;
		List<(MortalBehaviour Mortal, Vector2 Point)> hits = null;

		if (PhysicsSystem.World is { OwnedBodies.Count: > 0 } physics) {
			foreach (var (body, left, top, right, bottom) in physics.BoxesNear(box.Left / scale, box.Top / scale, box.Right / scale, box.Bottom / scale, includePassThrough: true)) {
				if (!NativePropProjectiles.CanStrikeRigidProp(BodyDamage.OwnerOf(body), world, out var mortal))
					continue;
				if (_struckEntityIds.Contains(mortal.Entity.Id))
					continue;
				var inside = new Vector2((Math.Max(left * scale, box.Left) + Math.Min(right * scale, box.Right)) / 2f,
					(Math.Max(top * scale, box.Top) + Math.Min(bottom * scale, box.Bottom)) / 2f);
				System.Numerics.Vector2 at;
				if (physics.RayCast(ToNoita(from), ToNoita(inside), WorldBody, out var hit, out at, out _, includeStatic: true)) {
					if (!ReferenceEquals(hit, body)) continue;
				}
				else if (ContainsPoint(body, ToNoita(from))) {
					at = ToNoita(inside);
				}
				else continue;
				var contact = NoitaScale.ToWorld(at.X, at.Y);
				if (contact.X < box.Left || contact.X >= box.Right || contact.Y < box.Top || contact.Y >= box.Bottom ||
					TileRay.Cast(from, contact, out _, out _, out _, pixels: true))
					continue;
				_struckEntityIds.Add(mortal.Entity.Id);
				(hits ??= new()).Add((mortal, new Vector2(at.X, at.Y)));
			}
		}

		foreach (var hitbox in world.Hitboxes) {
			if (!hitbox.Enabled || !NativePropProjectiles.CanStrikeRigidProp(hitbox.Entity, world, out var mortal))
				continue;
			if (_struckEntityIds.Contains(mortal.Entity.Id))
				continue;
			TileRay.HitboxBounds(hitbox.Entity, hitbox, out Vector2 min, out Vector2 max);
			float left = min.X * scale, top = min.Y * scale, right = max.X * scale, bottom = max.Y * scale;
			if (right <= box.Left || left >= box.Right || bottom <= box.Top || top >= box.Bottom)
				continue;
			var contact = new Vector2((Math.Max(left, box.Left) + Math.Min(right, box.Right)) / 2f,
				(Math.Max(top, box.Top) + Math.Min(bottom, box.Bottom)) / 2f);
			if (TileRay.Cast(from, contact, out _, out _, out _, pixels: true))
				continue;
			_struckEntityIds.Add(mortal.Entity.Id);
			(hits ??= new()).Add((mortal, NoitaScale.FromWorld(contact)));
		}

		if (hits == null)
			return;
		var playerEntity = world.PlayerEntity(Player);
		float noitaDamage = damage / Balance.NoitaDamageUnit;
		for (int i = 0; i < hits.Count; i++) {
			var (mortal, point) = hits[i];
			if (!mortal.Dead && mortal.Entity.Alive)
				mortal.TakeDamage(noitaDamage, playerEntity, "melee", point, "melee");
		}
	}

	private static bool ContainsPoint(Body body, System.Numerics.Vector2 noitaPoint)
	{
		var meters = noitaPoint / Core.Physics.PhysicsWorld.PxPerMeter;
		for (var f = body.GetFixtureList(); f != null; f = f.GetNext())
			if (f.TestPoint(meters)) return true;
		return false;
	}

	private static bool WorldBody(Body body) => BodyDamage.OwnerOf(body) is { Alive: true, Host: null };
	private static System.Numerics.Vector2 ToNoita(Vector2 p) => new(p.X / NoitaScale.Px, p.Y / NoitaScale.Px);
}
