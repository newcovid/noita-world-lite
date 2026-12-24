using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.GameInput;
using Terraria.ID;

namespace NoitaWorld.Content.Items;

/// <summary>Scene actions after the regular world pickup has had the first chance at right-click.</summary>
internal struct HeldThingInput
{
	private Item _sprayItem;
	private int _sprayFrames;
	private Item _scoopItem;
	private int _scoopFrames;
	private int _scoopCooldown;

	internal void Update(Player player)
	{
		if (Main.gameMenu || Main.playerInventory || Main.blockMouse || player.mouseInterface ||
			PlayerInput.IgnoreMouseInterface || PotionInventoryInput.OverClosedHotbar() || !Main.mouseItem.IsAir ||
			!CanAct(player)) {
			_sprayItem = null;
			_sprayFrames = 0;
			_scoopItem = null;
			_scoopFrames = 0;
			return;
		}

		var item = player.HeldItem.ModItem as NoitaThing;
		bool throwableThing = item is { IsContainer: true } or { IsSunSeed: true } or { IsEvilEye: true };
		bool throwableCard = PerkMaterializedBombs.CanThrow(player);
		if (!throwableThing && !throwableCard) {
			_sprayItem = null;
			_sprayFrames = 0;
			_scoopItem = null;
			_scoopFrames = 0;
			return;
		}

		Vector2 aim = PlayerAim.Of(player);
		if (Main.mouseRight && Main.mouseRightRelease && !player.tileInteractionHappened && !Main.HoveringOverAnNPC && !Main.SmartInteractShowingGenuine) {
			Main.mouseRightRelease = false;
			_sprayFrames = 0;
			_scoopFrames = 0;
			if (throwableCard) NetworkPerkActions.BeginThrow(player, aim);
			else Throw(player, item, aim);
			return;
		}
		if (item is { IsContainer: true }) {
			Spray(player, item, aim);
			Scoop(player, item, aim);
		}
	}

	internal static bool CanAct(Player player) => player.active && !player.dead && !player.ghost && !player.noItems &&
		!player.shimmering && !PlayerCessation.IsAbsent(player) && PlayerPolymorph.ShapeOf(player) < 0 && player.chest < 0;

	private static void Throw(Player player, NoitaThing item, Vector2 aim)
	{
		if (!Pickups.CanThrow(player) || NetworkPerkActions.Busy) return;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (item.IsContainer)
				NetworkStory.RequestThrow(player, aim);
			else if (item.IsEvilEye) {
				if (!NetworkStory.ThrowReady(player, item)) return;
				NetworkStory.NoteThrowAttempt(player);
				NetworkStory.RequestThrow(player, aim);
				Ledger.Retire("evil eye thrown", item.Type);
				item.Item.TurnToAir();
				NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, player.selectedItem);
			}
			else
				NetworkPerkActions.BeginSunSeedThrow(player, aim);
			return;
		}
		if (item.IsPotion && item.ContainerIdentity != Guid.Empty) {
			LocalPotionCustody.Throw(player, item, aim);
			return;
		}
		if (Pickups.Throw(player, item, aim) == null) return;
		Ledger.Retire(item.IsPotion ? "potion thrown" : item.IsPowderStash ? "powder pouch thrown" : item.IsEvilEye ? "evil eye thrown" : "sun seed returned", item.Type);
		item.Item.TurnToAir();
	}

	private void Spray(Player player, NoitaThing item, Vector2 aim)
	{
		if (!ReferenceEquals(_sprayItem, item.Item)) {
			_sprayItem = item.Item;
			_sprayFrames = 0;
		}
		if (player.controlUseItem) {
			_scoopCooldown = 8;
			_scoopFrames = 0;
		}
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (player.controlUseItem && CanMutateBottle(player, item) && Plan(item, 1) is { } spray &&
				PotionSprayWorld.TryGetOrigin(player, aim, out var origin, out var direction)) {
				item.ReplacePotionContents(spray);
				PotionSprayWorld.Emit(player, item.Info, spray, origin, direction);
			}
			return;
		}

		if (Main.netMode != NetmodeID.MultiplayerClient || !NetworkPotionThrow.CanBegin(player))
			return;
		if (player.controlUseItem && _sprayFrames < PotionSpray.NetworkBatch)
			_sprayFrames++;
		if (_sprayFrames == 0 || player.controlUseItem && _sprayFrames < PotionSpray.NetworkBatch)
			return;
		if (CanMutateBottle(player, item))
			NetworkPerkActions.BeginSpray(player, item, (byte)_sprayFrames, aim);
		_sprayFrames = 0;
	}

	private void Scoop(Player player, NoitaThing item, Vector2 aim)
	{
		if (!ReferenceEquals(_scoopItem, item.Item)) {
			_scoopItem = item.Item;
			_scoopFrames = 0;
		}
		if (player.controlUseItem) {
			_scoopFrames = 0;
			return;
		}
		if (_scoopCooldown > 0) {
			_scoopCooldown--;
			_scoopFrames = 0;
			return;
		}
		if (PotionScoop.RemainingCapacity(item.Contents, item.Info.PotionCapacity) <= 0 || !CanMutateBottle(player, item)) {
			_scoopFrames = 0;
			return;
		}
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (PotionScoopWorld.TryScoop(player, item, 1, aim, consume: true) is { } scoop)
				item.ReplacePotionContents(scoop);
			return;
		}
		if (Main.netMode != NetmodeID.MultiplayerClient || !NetworkPotionThrow.CanBegin(player))
			return;
		bool candidate = PotionScoopWorld.HasClientCandidate(player, item, aim);
		if (candidate && _scoopFrames < PotionScoop.NetworkBatch)
			_scoopFrames++;
		if (_scoopFrames == 0 || candidate && _scoopFrames < PotionScoop.NetworkBatch)
			return;
		byte frames = (byte)_scoopFrames;
		_scoopFrames = 0;
		NetworkPerkActions.BeginScoop(player, item, frames, aim);
	}

	internal static bool CanMutateBottle(Player player, NoitaThing bottle) =>
		!NetworkManagedPotionThrow.LocksInventory(player) && !LocalPotionCustody.LocksInventory(player) &&
		!player.GetModPlayer<PotionStorageRole>().Waiting &&
		(bottle.ContainerIdentity == Guid.Empty || PotionOutboundRole.OwnsCurrent(player, bottle));

	internal static PotionSpray Plan(NoitaThing bottle, int frames) =>
		bottle.Info.SpraySpeed > 0 && MatterSystem.Rules is { } rules
			? PotionSpray.Plan(bottle.Contents, rules.Table, frames, bottle.Info.RetainStatic)
			: null;
}

internal static class PotionSprayWorld
{
	internal static bool TryGetOrigin(Player player, Vector2 aim, out Vector2 origin, out Vector2 direction)
	{
		origin = default;
		direction = default;
		if (TWorld.Instance == null || !Matter.Active || !float.IsFinite(aim.X) || !float.IsFinite(aim.Y)) return false;
		Vector2 delta = aim - player.Center;
		if (!float.IsFinite(delta.LengthSquared())) return false;
		float angle = delta.LengthSquared() > 0.001f ? delta.ToRotation() : player.direction < 0 ? MathHelper.Pi : 0;
		direction = angle.ToRotationVector2();
		Vector2 grip = HeldWandLayer.GripWorld(player, angle);
		origin = grip + direction * (2 * NoitaScale.Px);
		if (!Matter.Sprayable(origin)) origin = grip;
		var (x, y) = Matter.Cell(origin);
		return Matter.Sprayable(origin) && MatterSystem.World.InBounds(x, y);
	}

	internal static void Emit(Player player, ThingInfo item, PotionSpray spray, Vector2 origin, Vector2 direction)
	{
		if (TWorld.Instance is not { } world) return;
		var owner = world.PlayerEntity(player);
		using var source = TerrainProtection.Enter(owner);
		float peak = 0;
		foreach (var part in spray.Parts) {
			for (int i = 0; i < part.Cells; i++) {
				float fill = (part.Before - i) / item.PotionCapacity;
				Vector2 velocity = item.VentGas && part.Gas
					? new Vector2(0, -10 * NoitaScale.Px * NoitaScale.Dt)
					: direction.RotatedBy(Main.rand.NextFloat(-0.25f, 0.25f)) *
						(item.SpraySpeed * Math.Max(item.MinimumSprayPressure, fill) * NoitaScale.Px * NoitaScale.Dt)
						+ new Vector2(player.velocity.X, 0);
				Matter.EmitOne(origin, velocity, part.Material, useMaterialAlpha: true, bounces: true, drawLong: true);
				peak = Math.Max(peak, fill);
			}
		}
		if (!NativeAudioSystem.CanPublish || item.SprayAudio == null) return;
		RefreshSound(world, player, item.SprayAudio, origin, Math.Max(0.25f, peak));
	}

	private static void RefreshSound(TWorld world, Player player, ComponentDef definition, Vector2 origin, float fill)
	{
		var pickups = player.GetModPlayer<Pickups>();
		Vector2 at = NoitaScale.FromWorld(origin);
		var emitter = pickups.PotionSprayEmitter;
		if (emitter is not { Alive: true } || emitter.World != world) {
			emitter = world.Register(new NoitaEntity { X = at.X, Y = at.Y });
			var loop = (AudioLoopComponent)world.Factory.CreateComponent(definition);
			loop.Enabled = true;
			world.AddComponent(emitter, loop);
			var life = new LifetimeBehaviour();
			life.Set("lifetime", 14);
			world.AddComponent(emitter, life);
			world.Activate(emitter);
			pickups.PotionSprayEmitter = emitter;
		}
		emitter.X = at.X;
		emitter.Y = at.Y;
		emitter.First<LifetimeBehaviour>().Set("kill_frame", world.Frame + 14);
		emitter.First<AudioLoopComponent>().Drive(fill, null);
	}
}

internal static class PotionScoopWorld
{
	internal static int MaxCells(ThingInfo info, int frames) =>
		Math.Max(1, info.SuckPerFrame > 0 ? info.SuckPerFrame :
			(info.SuckMaterialType == PotionScoop.PowderMaterialType ? PotionScoop.DefaultPowderPerFrame : PotionScoop.DefaultLiquidPerFrame))
		* Math.Clamp(frames, 1, PotionScoop.NetworkBatch);

	internal static bool TryBuildBoxes(Player player, Vector2 aim, out PotionScoop.SampleBox gripBox, out PotionScoop.SampleBox bodyBox)
	{
		gripBox = default;
		bodyBox = default;
		if (!float.IsFinite(aim.X) || !float.IsFinite(aim.Y))
			return false;
		Vector2 delta = aim - player.Center;
		if (!float.IsFinite(delta.LengthSquared()))
			return false;
		float angle = delta.LengthSquared() > 0.001f ? delta.ToRotation() : player.direction < 0 ? MathHelper.Pi : 0f;
		Vector2 grip = HeldWandLayer.GripWorld(player, angle);
		var (gx, gy) = Matter.Cell(grip);
		gripBox = new(gx - 4, gy - 4, gx + 4, gy + 4);
		var box = player.Hitbox;
		var (bx0, by0) = Matter.Cell(new Vector2(box.Left, box.Top + box.Height * 0.4f));
		var (bx1, by1) = Matter.Cell(new Vector2(box.Right, box.Bottom));
		bodyBox = new(bx0 - 1, by0, bx1 + 1, by1 + 1);
		return true;
	}

	internal static bool HasClientCandidate(Player player, NoitaThing item, Vector2 aim)
	{
		if (item is not { IsContainer: true } || item.Info.PotionCapacity <= 0 ||
			MatterSystem.Rules is not { } rules || !TryBuildBoxes(player, aim, out var gripBox, out var bodyBox))
			return false;
		if (MatterSystem.World != null)
			return TryScoop(player, item, 1, aim, consume: false) != null;

		bool allowHost = item.Info.SuckMaterialType == PotionScoop.LiquidMaterialType;
		ushort hostWater = rules.LiquidMaterial.Length > 1 ? rules.LiquidMaterial[1] : (ushort)0;
		ushort hostLava = rules.LiquidMaterial.Length > 2 ? rules.LiquidMaterial[2] : (ushort)0;
		bool canHostWater = allowHost && PotionScoop.CanScoopEffective(rules, hostWater, PotionScoop.LiquidMaterialType);
		bool canHostLava = allowHost && PotionScoop.CanScoopEffective(rules, hostLava, PotionScoop.LiquidMaterialType);
		var replica = NetworkSession.Replica;
		int side = CellChunk.Size;
		Span<PotionScoop.SampleBox> boxes = stackalloc PotionScoop.SampleBox[2];
		boxes[0] = gripBox;
		boxes[1] = bodyBox;
		foreach (var box in boxes) {
			int minX = Math.Min(box.MinX, box.MaxX), maxX = Math.Max(box.MinX, box.MaxX);
			int minY = Math.Min(box.MinY, box.MaxY), maxY = Math.Max(box.MinY, box.MaxY);
			for (int y = maxY; y >= minY; y--) {
				for (int x = minX; x <= maxX; x++) {
					if (x < 0 || y < 0)
						continue;
					int tx = x >> 2, ty = y >> 2;
					if (!WorldGen.InWorld(tx, ty))
						continue;
					if (replica != null) {
						int cx = x / side, cy = y / side;
						var chunk = replica.Get(new ChunkKey((ushort)cx, (ushort)cy));
						if (chunk?.Matter is { } matter && !matter.Mat.IsEmpty) {
							ushort mat = matter.Mat[(y - cy * side) * side + (x - cx * side)];
							if (mat != 0 && PotionScoop.CanScoopEffective(rules, mat, item.Info.SuckMaterialType))
								return true;
						}
					}
					if (canHostWater || canHostLava) {
						Tile tile = Main.tile[tx, ty];
						if (tile.LiquidAmount > 0 &&
							(canHostWater && tile.LiquidType == LiquidID.Water || canHostLava && tile.LiquidType == LiquidID.Lava))
							return true;
					}
				}
			}
		}
		return false;
	}

	internal static PotionScoop TryScoop(Player player, NoitaThing item, int frames, Vector2 aim, bool consume)
	{
		if (item is not { IsContainer: true } || item.Info.PotionCapacity <= 0 ||
			TWorld.Instance == null || !Matter.Active || MatterSystem.World is not { } world ||
			!TryBuildBoxes(player, aim, out var gripBox, out var bodyBox))
			return null;
		Span<PotionScoop.SampleBox> boxes = stackalloc PotionScoop.SampleBox[2];
		boxes[0] = gripBox;
		boxes[1] = bodyBox;
		var scoop = PotionScoop.Collect(world, item.Contents, item.Info.PotionCapacity,
			item.Info.SuckMaterialType, MaxCells(item.Info, frames), boxes, consume);
		if (consume && scoop != null)
			Matter.CellsTouched += scoop.TotalTaken;
		return scoop;
	}

	internal static void Restore(PotionScoop scoop)
	{
		if (scoop == null || !Matter.Active || MatterSystem.World is not { } world)
			return;
		float px = (float)WorldScale.WorldPixelsPerNoitaPixel;
		foreach (var cell in scoop.TakenCells) {
			if (!world.InBounds(cell.X, cell.Y) || world.MaterialAt(cell.X, cell.Y, out bool occupied) != 0 || occupied ||
				!world.Set(cell.X, cell.Y, cell.Material))
				Matter.EmitOne(new Vector2((cell.X + 0.5f) * px, (cell.Y + 0.5f) * px), Vector2.Zero, cell.Material,
					useMaterialAlpha: true, bounces: false, drawLong: false);
		}
	}
}
