using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Pickaxes and drills dig loose matter and eligible rigid-body pixels. A swing at a tile without an unactuated
/// solid non-platform block clears diggable powder, solid, and rigid-body cells there—one tile per swing at the
/// pickaxe's speed—while keeping any overlapping platform, torch, rope, track, furniture, plant, or actuated tile
/// intact. Crystal-mapped matter Terraria gives without limit counts toward that block's item (<see
/// cref="GroundBites.CreditLoose"/>: 16 cells per item); all other diggable solids/powders (including static
/// liquids and conjurable metals, ores, and gems) and rigid-body pixels clear to <see cref="LooseDig.Gone"/>
/// without minting items; liquids, host-bound liquids, gases, burning cells, and <c>[indestructible]</c> matter
/// stay. Hardness gates follow <see cref="NoitaTileKinds.PickFor"/>. The world's owner digs; a client reads its
/// predicted/display matter view, sends the tile, and plays the swing.
/// </summary>
public sealed class LooseDigging : ModPlayer
{
	/// <summary>Tests: the tile swings go to instead of the mouse's.</summary>
	internal static Point? TestTarget = null;
	public static long CellsDug, ItemsGiven, Rejected;
	private int _cooldown;
	private uint _lastDig;
	private uint _lastBlastWandUse;
	private bool _protectNonSolidHold;
	private int _heldItemType;

	internal bool IsProtectingNonSolidHold => _protectNonSolidHold;

	/// <summary>Frames between two swings at loose matter: a pickaxe's tool time (Terraria: use time × pick speed).</summary>
	private static int Swing(Player p, Item item) => Math.Max(1, (int)(item.useTime * p.pickSpeed));

	internal static CellWorld ActiveWorld =>
		LooseFootingContacts.World ?? (Main.netMode == NetmodeID.MultiplayerClient ? OwnerCastRuntime.World?.Cells : null);

	internal static Func<int, int, CellWorld> ActiveViewAt =>
		Main.netMode == NetmodeID.MultiplayerClient ? ClientCellWorld : null;

	private static CellWorld ClientCellWorld(int px, int py) =>
		TerrainPrediction.PlayerCellWorld(px, py) ?? OwnerCastRuntime.ShownMatter(px >> CellChunk.Bits, py >> CellChunk.Bits);

	internal static bool HasAnyMatterOrBodies(CellWorld world) =>
		(world?.ChunkCount ?? 0) > 0 ||
		(Main.netMode == NetmodeID.MultiplayerClient && (TerrainPrediction.PlayerMatterAt != null || (OwnerCastRuntime.World?.Cells.ChunkCount ?? 0) > 0)) ||
		HasAnyRigidBodies;

	/// <summary>
	/// Whether a host tile allows digging overlapping Noita matter instead of requiring foreground solid-block mining:
	/// true for empty air, platforms (<c>tileSolidTop</c>), torches, ropes, tracks, furniture, plants, and actuated blocks.
	/// </summary>
	internal static bool AllowsForegroundOverlap(Tile t) =>
		!t.HasUnactuatedTile || !Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType];

	/// <summary>
	/// Whether the held-click protection latch should keep suppressing vanilla mining on <paramref name="t"/> after its
	/// overlapping Noita matter has been cleared. Exempts non-solid pickaxe shinies (Life Crystals, Crystal Shards,
	/// Exposed Gems, Plantera's Bulb), trees when holding an axe-capable tool, and hammer targets when holding a
	/// hammer-capable tool so continuous Smart Cursor mining never soft-locks on them.
	/// </summary>
	internal static bool HoldProtectionApplies(Tile t, Item item) =>
		t.HasTile && AllowsForegroundOverlap(t) &&
		TileID.Sets.SmartCursorPickaxePriorityOverride[t.TileType] <= 0 &&
		!(item is { axe: > 0 } && Main.tileAxe[t.TileType]) &&
		!(item is { hammer: > 0 } && Main.tileHammer[t.TileType]);

	internal void RefreshOverlapLatch(Item item)
	{
		int type = item?.type ?? 0;
		if (!Player.controlUseItem || Player.releaseUseItem || item == null || item.pick <= 0 || _heldItemType != type)
			_protectNonSolidHold = false;
		_heldItemType = type;
	}

	public override void Load()
	{
		On_Player.ItemCheck_UseMiningTools += BeforeUseMiningTools;
		On_Player.PickTile += BeforePickTile;
	}

	public override void Unload()
	{
		On_Player.ItemCheck_UseMiningTools -= BeforeUseMiningTools;
		On_Player.PickTile -= BeforePickTile;
	}

	private static void BeforeUseMiningTools(On_Player.orig_ItemCheck_UseMiningTools orig, Player self, Item sItem)
	{
		if (self.whoAmI == Main.myPlayer) {
			LooseDigging digging = self.GetModPlayer<LooseDigging>();
			digging.RefreshOverlapLatch(sItem);
			if (sItem != null && sItem.pick > 0 && TestTarget == null) {
				int tx = Player.tileTargetX, ty = Player.tileTargetY;
				if (WorldGen.InWorld(tx, ty, 1)) {
					Tile t = Main.tile[tx, ty];
					if (t.HasTile && AllowsForegroundOverlap(t)) {
						CellWorld world = ActiveWorld;
						Func<int, int, CellWorld> viewAt = ActiveViewAt;
						bool hasMatterTarget = !self.noBuilding && (world != null || viewAt != null || HasAnyRigidBodies) &&
							CanDigAt(world, self, sItem, tx, ty, viewAt);
						bool protectHold = digging._protectNonSolidHold && HoldProtectionApplies(t, sItem);
						if (hasMatterTarget || protectHold) {
							if (hasMatterTarget)
								digging._protectNonSolidHold = true;
							if (!self.noBuilding && self.IsTargetTileInItemRange(sItem)) {
								if (!Main.GamepadDisableCursorItemIcon) {
									self.cursorItemIconEnabled = true;
									Main.ItemIconCacheUpdate(sItem.type);
								}
								if (hasMatterTarget && self.toolTime == 0 && self.itemAnimation > 0 && self.controlUseItem) {
									self.poundRelease = false;
									if (!self.channel)
										self.ApplyItemTime(sItem, self.pickSpeed);
								}
							}
							return;
						}
					}
				}
			}
		}
		orig(self, sItem);
	}

	private static void BeforePickTile(On_Player.orig_PickTile orig, Player self, int x, int y, int pickPower)
	{
		if (self.whoAmI == Main.myPlayer && WorldGen.InWorld(x, y, 1)) {
			Tile t = Main.tile[x, y];
			if (t.HasTile && AllowsForegroundOverlap(t)) {
				LooseDigging digging = self.GetModPlayer<LooseDigging>();
				digging.RefreshOverlapLatch(self.HeldItem);
				CellWorld world = ActiveWorld;
				Func<int, int, CellWorld> viewAt = ActiveViewAt;
				bool hasMatterTarget = (world != null || viewAt != null || HasAnyRigidBodies) && HasTarget(world, x, y, pickPower, viewAt);
				if (hasMatterTarget || (digging._protectNonSolidHold && HoldProtectionApplies(t, self.HeldItem)))
					return;
			}
		}
		orig(self, x, y, pickPower);
	}

	public override void PostItemCheck()
	{
		if (_cooldown > 0)
			_cooldown--;
		Item item = Player.HeldItem;
		if (Player.whoAmI == Main.myPlayer)
			RefreshOverlapLatch(item);
		// a client looks at the matter it shows (including local cast prediction before its display copy); the server digs its own
		CellWorld w = ActiveWorld;
		Func<int, int, CellWorld> viewAt = ActiveViewAt;
		if (Player.whoAmI != Main.myPlayer || _cooldown > 0 || item.pick <= 0 || Player.itemAnimation <= 0 || !Player.controlUseItem || Player.noBuilding
			|| (w == null && viewAt == null && !HasAnyRigidBodies))
			return;
		Point at = TestTarget ?? new Point(Player.tileTargetX, Player.tileTargetY);
		if (!CanDigAt(w, Player, item, at.X, at.Y, viewAt))
			return;
		if (WorldGen.InWorld(at.X, at.Y, 1) && Main.tile[at.X, at.Y].HasTile)
			_protectNonSolidHold = true;
		_cooldown = Swing(Player, item);
		Dust(w, at, item.pick, viewAt);
		SoundEngine.PlaySound(SoundID.Dig, at.ToWorldCoordinates());
		if (Main.netMode != NetmodeID.MultiplayerClient)
			Dig(Player, at.X, at.Y, item.pick);
		else if (NetworkSession.Ready)
			NetworkSession.Send(NetworkSession.Client, PacketKind.Dig, bw => { bw.Write((ushort)at.X); bw.Write((ushort)at.Y); });
	}

	/// <summary>Terraria's reach for a tool (Player.IsTargetTileInItemRange), plus <paramref name="slack"/> tiles (the server allows for lag).</summary>
	public static bool InReach(Player p, Item item, int i, int j, int slack)
	{
		int rx = Player.tileRangeX + item.tileBoost + p.blockRange + slack, ry = Player.tileRangeY + item.tileBoost + p.blockRange + slack;
		return p.position.X / WorldScale.TileWorldPixels - rx <= i && (p.position.X + p.width) / WorldScale.TileWorldPixels + rx - 1f >= i
			&& p.position.Y / WorldScale.TileWorldPixels - ry <= j && (p.position.Y + p.height) / WorldScale.TileWorldPixels + ry - 2f >= j;
	}

	internal static bool CanDigAt(CellWorld world, Player player, Item item, int x, int y, Func<int, int, CellWorld> viewAt = null) =>
		InReach(player, item, x, y, 0) && HasTarget(world, x, y, item.pick, viewAt);

	internal static bool HasAnyRigidBodies =>
		Main.netMode == NetmodeID.MultiplayerClient ? EntityReplica.Visible > 0 : BodyCells.HasCells;

	internal static bool HasTarget(CellWorld world, int x, int y, int pick, Func<int, int, CellWorld> viewAt = null) =>
		WorldGen.InWorld(x, y, 1) && AllowsForegroundOverlap(Main.tile[x, y]) &&
		((world != null || viewAt != null) && LooseDig.Any(world, x * WorldScale.NoitaPixelsPerTile, y * WorldScale.NoitaPixelsPerTile,
			(m, burning) => Outcome(m, burning, pick), viewAt)
		|| HasRigidTarget(world, x, y, pick));

	internal static (int DiggableCells, bool PassageBlocking) InspectTileTarget(
		CellWorld world,
		int x,
		int y,
		int pick,
		Func<int, int, CellWorld> viewAt = null)
	{
		if (!WorldGen.InWorld(x, y, 1) || !AllowsForegroundOverlap(Main.tile[x, y]))
			return (0, false);
		var (matterCells, matterBlocking) = LooseSmartCursor.InspectMatterTile(
			world, x, y, (m, burning) => Outcome(m, burning, pick), viewAt);
		var (rigidCells, rigidBlocking) = InspectRigidTarget(world, x, y, pick);
		return (Math.Min(WorldScale.TileArea, matterCells + rigidCells), matterBlocking > 0 || rigidBlocking);
	}

	private static bool HasRigidTarget(CellWorld world, int x, int y, int pick)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return EntityReplica.HasBodyInTile(x, y, pick);
		if (world == null || !BodyCells.HasCells || BodyCells.TileCoverage(x, y).Mask == 0)
			return false;
		int x0 = x * WorldScale.NoitaPixelsPerTile, y0 = y * WorldScale.NoitaPixelsPerTile;
		for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++)
			for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
				int px = x0 + dx, py = y0 + dy;
				if (RigidOutcomeAt(world, px, py, pick, out _) != LooseDig.Stays)
					return true;
			}
		return false;
	}

	private static (int DiggableCells, bool AnyBlocking) InspectRigidTarget(CellWorld world, int x, int y, int pick)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			var (_, anyBlocking, cells) = EntityReplica.InspectBodyInTile(x, y, pick);
			return (cells, anyBlocking);
		}
		if (world == null || !BodyCells.HasCells || BodyCells.TileCoverage(x, y).Mask == 0)
			return (0, false);
		int x0 = x * WorldScale.NoitaPixelsPerTile, y0 = y * WorldScale.NoitaPixelsPerTile;
		int count = 0;
		bool blocking = false;
		for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++)
			for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
				int px = x0 + dx, py = y0 + dy;
				if (RigidOutcomeAt(world, px, py, pick, out bool carries) != LooseDig.Stays) {
					count++;
					if (carries)
						blocking = true;
				}
			}
		return (count, blocking);
	}

	internal static RigidPickTier ReplicaPickTierOf(NoitaComponent component)
	{
		NoitaMaterials rules = MatterSystem.Rules;
		if (component is FallingGround { Body: { } fgBody, Mask: { } fgMask } fg) {
			if (!RigidBodyInteractionRules.CanPickaxeBody(BodyDamage.Describe(fgBody)))
				return RigidPickTier.None;
			if (fg.PixelMaterials == null && fg.PixelHardness == null && !fg.FirePixels.HasBurning) {
				ushort m = Matter.Id(fg.Material);
				if (m == 0 || rules?.HasTag(m, "[indestructible]") == true)
					return RigidPickTier.None;
				int need = RigidBodyInteractionRules.EffectivePickPower(
					NoitaTileKinds.PickFor(m), fg.Hardness, NoitaHardTile.Pick, NoitaSacredTile.Pick);
				return DrawPart.PickTierForPower(need);
			}
			int w = fgMask.GetLength(0), h = fgMask.GetLength(1);
			int minNeed = int.MaxValue;
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++) {
					if (!fgMask[x, y])
						continue;
					int idx = y * w + x;
					if (fg.FirePixels.IsBurning(idx))
						continue;
					ushort m = fg.MaterialAt(x, y);
					if (m == 0 || rules?.HasTag(m, "[indestructible]") == true)
						continue;
					int explicitDurability = fg.PixelHardness != null && (uint)idx < (uint)fg.PixelHardness.Length
						? fg.PixelHardness[idx]
						: fg.Hardness;
					int need = RigidBodyInteractionRules.EffectivePickPower(
						NoitaTileKinds.PickFor(m), explicitDurability, NoitaHardTile.Pick, NoitaSacredTile.Pick);
					if (need >= 0 && need < minNeed) {
						minNeed = need;
						if (minNeed == 0)
							return RigidPickTier.Any;
					}
				}
			return minNeed == int.MaxValue ? RigidPickTier.None : DrawPart.PickTierForPower(minNeed);
		}

		if (component is PhysicsImageShapeBehaviour sh) {
			Body shBody = ResolveShapeBody(sh);
			if (shBody == null || !RigidBodyInteractionRules.CanPickaxeBody(BodyDamage.Describe(shBody)))
				return RigidPickTier.None;
			if (sh.PixelMaterials == null && !sh.FirePixels.HasBurning) {
				ushort m = Matter.Id(sh.S("material"));
				if (m == 0 || rules?.HasTag(m, "[indestructible]") == true)
					return RigidPickTier.None;
				return DrawPart.PickTierForPower(NoitaTileKinds.PickFor(m));
			}
			if (sh.Mask is not { } shMask)
				return RigidPickTier.None;
			int w = shMask.GetLength(0), h = shMask.GetLength(1);
			int minNeed = int.MaxValue;
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++) {
					if (!shMask[x, y])
						continue;
					int idx = y * w + x;
					if (sh.FirePixels.IsBurning(idx))
						continue;
					ushort m = sh.MaterialAt(x, y);
					if (m == 0 || rules?.HasTag(m, "[indestructible]") == true)
						continue;
					int need = NoitaTileKinds.PickFor(m);
					if (need >= 0 && need < minNeed) {
						minNeed = need;
						if (minNeed == 0)
							return RigidPickTier.Any;
					}
				}
			return minNeed == int.MaxValue ? RigidPickTier.None : DrawPart.PickTierForPower(minNeed);
		}

		return RigidPickTier.None;
	}

	private static Body ResolveShapeBody(PhysicsImageShapeBehaviour sh)
	{
		if (sh.Body != null)
			return sh.Body;
		if (sh.Entity == null)
			return null;
		PhysicsBodyBehaviour owner = null;
		bool hasOwner = false;
		foreach (NoitaComponent component in sh.Entity.Components)
			if (component is PhysicsBodyBehaviour candidate) {
				hasOwner = true;
				if (candidate.ImageShape == sh && (candidate.Body != null || candidate.Stamped)) {
					owner = candidate;
					break;
				}
			}
		if (PhysicsSystem.World != null && hasOwner && owner == null)
			return null;
		owner ??= sh.Entity.First<PhysicsBodyBehaviour>();
		return owner?.Body;
	}

	private static int RigidOutcomeAt(CellWorld world, int px, int py, int pick, out bool carriesCharacter)
	{
		carriesCharacter = false;
		if (!BodyCells.TryImagePixel(px, py, out Body body, out NoitaComponent source, out var local, out ushort m) || m == 0)
			return LooseDig.Stays;
		RigidBodyDescriptor desc = BodyDamage.Describe(body);
		if (!RigidBodyInteractionRules.CanPickaxeBody(desc))
			return LooseDig.Stays;
		int basePick = NoitaTileKinds.PickFor(m);
		int explicitDurability = -1;
		if (source is FallingGround { Mask: not null } loose) {
			int w = loose.Mask.GetLength(0);
			int idx = local.Y * w + local.X;
			explicitDurability = loose.PixelHardness != null && (uint)idx < (uint)loose.PixelHardness.Length
				? loose.PixelHardness[idx]
				: loose.Hardness;
		}
		int need = RigidBodyInteractionRules.EffectivePickPower(basePick, explicitDurability, NoitaHardTile.Pick, NoitaSacredTile.Pick);
		bool indestructible = world.Rules?.HasTag(m, "[indestructible]") == true;
		bool burning = source switch {
			FallingGround fg when fg.Mask != null => fg.FirePixels.IsBurning(local.Y * fg.Mask.GetLength(0) + local.X),
			PhysicsImageShapeBehaviour sh when sh.Mask != null => sh.FirePixels.IsBurning(local.Y * sh.Mask.GetLength(0) + local.X),
			_ => false,
		} || world.IsBurning(px, py);
		int outcome = RigidBodyInteractionRules.PickaxePixelOutcome(desc, need, burning, indestructible, pick);
		if (outcome != LooseDig.Stays)
			carriesCharacter = world.Rules == null || m >= world.Rules.Defs.Count || BodyPlatform.CarriesCharacters(world.Rules.Defs[m]);
		return outcome;
	}

	private static int DigRigidTile(CellWorld world, int i, int j, int pick)
	{
		if (!BodyCells.HasCells || BodyCells.TileCoverage(i, j).Mask == 0)
			return 0;
		int x0 = i * WorldScale.NoitaPixelsPerTile, y0 = j * WorldScale.NoitaPixelsPerTile;
		int dug = 0;
		for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++)
			for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
				int px = x0 + dx, py = y0 + dy;
				if (RigidOutcomeAt(world, px, py, pick, out _) == LooseDig.Stays)
					continue;
				if (BodyDamage.ConsumeGridCell(px, py, out _))
					dug++;
			}
		if (dug > 0)
			world.WakeAround(x0 + WorldScale.NoitaPixelsPerTile / 2, y0 + WorldScale.NoitaPixelsPerTile / 2, WorldScale.NoitaPixelsPerTile);
		return dug;
	}

	internal bool AcceptBlastWandUse()
	{
		uint now = Main.GameUpdateCount;
		if (_lastBlastWandUse != 0 && now - _lastBlastWandUse < Math.Max(1, Player.HeldItem.useTime * Player.pickSpeed / 2f)) return false;
		_lastBlastWandUse = now;
		return true;
	}

	internal static int Outcome(ushort m, bool burning, int pick)
	{
		int need = NoitaTileKinds.PickFor(m);
		if (burning || need < 0 || pick < need)
			return LooseDig.Stays;
		// LooseDig reserves zero for matter that gives no item; Terraria's Dirt tile itself is zero.
		return MatterSystem.TryCrystalTile(m, out ushort tile) && FusionMap.ItemOfCrystal(tile) != 0 ? tile + 1 : LooseDig.Gone;
	}

	/// <summary>One swing at tile (i, j), by the world's owner: clears the cells and drops the whole items they make up. Cells dug.</summary>
	public static int Dig(Player p, int i, int j, int pick)
	{
		if (!Authority.IsOwner || MatterSystem.World is not { } w || !HasTarget(w, i, j, pick))
			return 0;
		var counted = new Dictionary<int, int>();
		int n = LooseDig.Dig(w, i * WorldScale.NoitaPixelsPerTile, j * WorldScale.NoitaPixelsPerTile, (m, burning) => Outcome(m, burning, pick), counted);
		// Rigid-body pixels dig to Gone (no item drops, preventing item minting from collapsed/summoned bodies).
		n += DigRigidTile(w, i, j, pick);
		CellsDug += n;
		if (n > 0)
			MatterSystem.NotifyMatterSupportChanged(i, j);
		foreach (var (outcome, cells) in counted) {
			ushort tile = (ushort)(outcome - 1);
			int items = GroundBites.CreditLoose(tile, cells);
			if (items <= 0)
				continue;
			ItemsGiven += items;
			Ledger.Spawn("loose dig", new EntitySource_TileBreak(i, j), new Point(i, j).ToWorldCoordinates(), new Item(FusionMap.ItemOfCrystal(tile), items));
		}
		return n;
	}

	/// <summary>Server: a client's swing. The player must hold a pickaxe, be alive, reach the tile and keep to the tool's pace.</summary>
	public static void Receive(NetworkPeer peer, BinaryReader r)
	{
		int i = r.ReadUInt16(), j = r.ReadUInt16();
		Protocol.End(r);
		Player p = Main.player[peer.Guard.Sender];
		Item item = p.HeldItem;
		LooseDigging self = p.GetModPlayer<LooseDigging>();
		if (!p.active || p.dead || p.noBuilding || item.pick <= 0 || !WorldReplication.InteractionReady(peer) || !InReach(p, item, i, j, 3)
			|| Main.GameUpdateCount - self._lastDig < (uint)Swing(p, item) / 2) {
			Rejected++;
			return;
		}
		self._lastDig = Main.GameUpdateCount;
		Dig(p, i, j, item.pick);
	}

	private static void Dust(CellWorld w, Point at, int pick, Func<int, int, CellWorld> viewAt = null)
	{
		if (Main.dedServ)
			return;
		int x0 = at.X * WorldScale.NoitaPixelsPerTile, y0 = at.Y * WorldScale.NoitaPixelsPerTile;
		bool spawned = false;
		for (int k = 0; k < WorldScale.TileArea; k += 3) {
			int px = x0 + (k & WorldScale.TileMask), py = y0 + (k >> WorldScale.TileBits);
			CellWorld view = viewAt?.Invoke(px, py) ?? w;
			ushort m = view?.Get(px, py) ?? 0;
			if (m == 0 && Main.netMode != NetmodeID.MultiplayerClient)
				BodyCells.TryCell(px, py, out _, out m);
			if (m == 0)
				continue;
			Color c = new() { PackedValue = MatterRenderer.AverageColor(m) | 0xFF000000 };
			Terraria.Dust.NewDust(new Vector2(at.X * 16, at.Y * 16), 16, 16, DustID.TintableDust, 0, 0, 0, c, 1f);
			spawned = true;
		}
		if (!spawned && Main.netMode == NetmodeID.MultiplayerClient && EntityReplica.HasBodyInTile(at.X, at.Y, pick))
			Terraria.Dust.NewDust(new Vector2(at.X * 16, at.Y * 16), 16, 16, DustID.Stone);
	}
}

public sealed class LooseDiggingCursor : ModSystem
{
	private const BindingFlags InstanceMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

	private delegate void ClearProtectedFocusDelegate(Player player, Item item, ref int focusedX, ref int focusedY);
	private delegate bool SelectMineSolidsDelegate(
		Player player,
		Item item,
		Vector2 rawMouse,
		int reachableStartX,
		int reachableStartY,
		int reachableEndX,
		int reachableEndY,
		List<Tuple<int, int>> grappleTargets,
		ref int focusedX,
		ref int focusedY);

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;
	public override void Load() => IL_SmartCursorHelper.Step_Pickaxe_MineSolids += IncludeMatter;
	public override void Unload() => IL_SmartCursorHelper.Step_Pickaxe_MineSolids -= IncludeMatter;

	private static void IncludeMatter(ILContext il)
	{
		Type usageType = typeof(SmartCursorHelper).GetNestedType("SmartCursorUsageInfo", BindingFlags.NonPublic)
			?? throw new MissingMemberException(nameof(SmartCursorHelper), "SmartCursorUsageInfo");
		FieldInfo itemField = usageType.GetField("item", InstanceMembers)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "item");
		FieldInfo mouseField = usageType.GetField("mouse", InstanceMembers)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "mouse");
		FieldInfo startXField = usageType.GetField("reachableStartX", InstanceMembers)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "reachableStartX");
		FieldInfo startYField = usageType.GetField("reachableStartY", InstanceMembers)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "reachableStartY");
		FieldInfo endXField = usageType.GetField("reachableEndX", InstanceMembers)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "reachableEndX");
		FieldInfo endYField = usageType.GetField("reachableEndY", InstanceMembers)
			?? throw new MissingFieldException("SmartCursorUsageInfo", "reachableEndY");

		var cursor = new ILCursor(il);

		// At method entry: if the player is holding left-click after clearing Noita matter off a non-solid/platform tile,
		// do not let Step_ForceCursorToAnyMinableThing keep Smart Cursor stuck on the now-clean protected platform/torch.
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldfld, itemField);
		cursor.Emit(OpCodes.Ldarg_3);
		cursor.Emit(OpCodes.Ldarg_S, (byte)4);
		cursor.EmitDelegate<ClearProtectedFocusDelegate>(ClearProtectedNonSolidFocus);

		// Right after the gamepad neutral-stick fallback and right before vanilla's 3:1 axis snap mutates providedInfo.mouse:
		cursor.GotoNext(
			MoveType.Before,
			i => i.MatchLdarg(1),
			i => i.MatchLdfld(mouseField),
			i => i.MatchLdloc(3),
			i => i.MatchCall<Vector2>("op_Subtraction"));
		cursor.MoveAfterLabels();

		ILLabel continueVanilla = cursor.DefineLabel();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1); cursor.Emit(OpCodes.Ldfld, itemField);
		cursor.Emit(OpCodes.Ldarg_1); cursor.Emit(OpCodes.Ldfld, mouseField);
		cursor.Emit(OpCodes.Ldarg_1); cursor.Emit(OpCodes.Ldfld, startXField);
		cursor.Emit(OpCodes.Ldarg_1); cursor.Emit(OpCodes.Ldfld, startYField);
		cursor.Emit(OpCodes.Ldarg_1); cursor.Emit(OpCodes.Ldfld, endXField);
		cursor.Emit(OpCodes.Ldarg_1); cursor.Emit(OpCodes.Ldfld, endYField);
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.Emit(OpCodes.Ldarg_3);
		cursor.Emit(OpCodes.Ldarg_S, (byte)4);
		cursor.EmitDelegate<SelectMineSolidsDelegate>(TrySelectMineSolids);
		cursor.Emit(OpCodes.Brfalse_S, continueVanilla);
		cursor.Emit(OpCodes.Ret);
		cursor.MarkLabel(continueVanilla);
	}

	private static void ClearProtectedNonSolidFocus(Player player, Item item, ref int focusedX, ref int focusedY)
	{
		if (focusedX == -1 || focusedY == -1 || item == null || item.pick <= 0)
			return;
		LooseDigging digging = player.GetModPlayer<LooseDigging>();
		digging.RefreshOverlapLatch(item);
		if (!digging.IsProtectingNonSolidHold || !WorldGen.InWorld(focusedX, focusedY, 1))
			return;
		Tile t = Main.tile[focusedX, focusedY];
		if (!LooseDigging.HoldProtectionApplies(t, item))
			return;
		CellWorld world = LooseDigging.ActiveWorld;
		Func<int, int, CellWorld> viewAt = LooseDigging.ActiveViewAt;
		if (!LooseDigging.CanDigAt(world, player, item, focusedX, focusedY, viewAt)) {
			focusedX = -1;
			focusedY = -1;
		}
	}

	private static bool TrySelectMineSolids(
		Player player,
		Item item,
		Vector2 rawMouse,
		int reachableStartX,
		int reachableStartY,
		int reachableEndX,
		int reachableEndY,
		List<Tuple<int, int>> grappleTargets,
		ref int focusedX,
		ref int focusedY)
	{
		CellWorld world = LooseDigging.ActiveWorld;
		if (!LooseDigging.HasAnyMatterOrBodies(world))
			return false;

		Func<int, int, CellWorld> viewAt = LooseDigging.ActiveViewAt;
		Vector2 pickOrigin = ComputePickOrigin(player);
		var query = new LooseSmartCursorQuery(
			PlayerX: player.position.X,
			PlayerY: player.position.Y,
			PlayerWidth: player.width,
			PlayerHeight: player.height,
			GravDir: player.gravDir,
			MouseX: rawMouse.X,
			MouseY: rawMouse.Y,
			PickOriginX: pickOrigin.X,
			PickOriginY: pickOrigin.Y,
			ReachableStartX: reachableStartX,
			ReachableStartY: reachableStartY,
			ReachableEndX: reachableEndX,
			ReachableEndY: reachableEndY,
			MaxTilesX: Main.maxTilesX,
			MaxTilesY: Main.maxTilesY);

		LooseCursorTile ClassifyTile(int tx, int ty)
		{
			if (Main.tile[tx, ty] == null)
				return default;
			Tile t = Main.tile[tx, ty];
			bool solidBarrier = t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
			bool inTileBounds = Collision.InTileBounds(tx, ty, reachableStartX, reachableStartY, reachableEndX, reachableEndY);
			if (solidBarrier) {
				bool killable = inTileBounds && WorldGen.CanKillTile(tx, ty);
				return new LooseCursorTile(
					IsValid: true,
					IsSolidBarrier: true,
					InReach: inTileBounds,
					Kind: killable ? LooseCursorTargetKind.PassageBlocking : LooseCursorTargetKind.None,
					DiggableCells: killable ? (byte)WorldScale.TileArea : (byte)0);
			}

			bool inReach = inTileBounds && LooseDigging.InReach(player, item, tx, ty, 0);
			var (diggableCells, passageBlocking) = LooseDigging.InspectTileTarget(world, tx, ty, item.pick, viewAt);
			if (diggableCells <= 0)
				return new LooseCursorTile(IsValid: true, IsSolidBarrier: false, InReach: inReach, Kind: LooseCursorTargetKind.None);

			return new LooseCursorTile(
				IsValid: true,
				IsSolidBarrier: false,
				InReach: inReach,
				Kind: passageBlocking ? LooseCursorTargetKind.PassageBlocking : LooseCursorTargetKind.NonBlockingMatter,
				DiggableCells: (byte)diggableCells);
		}

		bool IsIgnored(int tx, int ty)
		{
			if (grappleTargets == null)
				return false;
			for (int i = 0; i < grappleTargets.Count; i++)
				if (grappleTargets[i].Item1 == tx && grappleTargets[i].Item2 == ty)
					return true;
			return false;
		}

		if (LooseSmartCursor.SelectTarget(in query, ClassifyTile, IsIgnored, out var selected)) {
			focusedX = selected.X;
			focusedY = selected.Y;
		}
		return true;
	}

	private static Vector2 ComputePickOrigin(Player player)
	{
		Vector2 origin = player.Center;
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return origin;
		int whoAmI = player.whoAmI;
		int closeBefore = 0, rowBefore = 0, closeAfter = 0;
		for (int i = 0; i < whoAmI; i++) {
			Player other = Main.player[i];
			if (other.active && !other.dead && other.HeldItem.pick > 0 && other.itemAnimation > 0) {
				if (player.Distance(other.Center) <= 8f)
					closeBefore++;
				if (player.Distance(other.Center) <= 80f && Math.Abs(other.Center.Y - origin.Y) <= 12f)
					rowBefore++;
			}
		}
		for (int i = whoAmI + 1; i < Main.maxPlayers; i++) {
			Player other = Main.player[i];
			if (other.active && !other.dead && other.HeldItem.pick > 0 && other.itemAnimation > 0 && player.Distance(other.Center) <= 8f)
				closeAfter++;
		}
		if (closeBefore > 0) {
			origin.X += closeBefore % 2 == 1 ? 12f : -12f;
			if (rowBefore % 2 == 1)
				origin.Y -= 12f;
		}
		else if (closeAfter > 0)
			origin.X += closeAfter % 2 == 1 ? -12f : 12f;
		return origin;
	}
}
