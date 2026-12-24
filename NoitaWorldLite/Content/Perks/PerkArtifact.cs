using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed class PerkArtifact : ModSystem
{
	internal const string Id = "MEGA_BEAM_STONE";
	internal const string StoneFile = "data/entities/items/pickup/beamstone.xml";
	internal const string BeamFile = "data/entities/misc/beam_from_sky.xml";
	private static readonly HashSet<Guid> Activated = new();
	internal static int ItemType => ModContent.Find<ModItem>("NoitaWorldLite", "Perk_" + Id).Type;
	internal readonly record struct ThrowPlan(Guid Identity, Vector2 Origin, Vector2 Direction);

	public override void ClearWorld() => Activated.Clear();
	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<PerkArtifact>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => tag["activated"] = Activated.Select(id => id.ToString("N")).ToList());
	}
	public override void LoadWorldData(TagCompound tag)
	{
		Activated.Clear();
		foreach (string entry in tag.GetList<string>("activated"))
			if (Guid.TryParse(entry, out Guid id) && id != Guid.Empty) Activated.Add(id);
	}

	internal static bool Use(Player player, LitePerkItem stone)
	{
		Vector2 aim = PlayerAim.Of(player);
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return NetworkPerkActions.BeginArtifactThrow(player, stone, aim);
		if (!PlanThrow(player, player.selectedItem, aim, out var plan) || plan.Identity != stone.Identity || !SpawnThrown(plan))
			return false;
		Ledger.Retire("beamstone thrown", stone.Type);
		stone.Item.TurnToAir();
		Recipe.FindRecipes(canDelayCheck: true);
		return true;
	}

	internal static bool PlanThrow(Player player, int slot, Vector2 aim, out ThrowPlan plan)
	{
		plan = default;
		if (!Authority.Write() || TWorld.Instance is not { } world || !player.active || player.dead || player.ghost || player.noItems || player.shimmering ||
			slot is < 0 or >= 10 || slot != player.selectedItem ||
			player.inventory[slot] is not { stack: 1, ModItem: LitePerkItem { Route.Id: Id } token } ||
			token.Identity == Guid.Empty || AlreadyPlaced(world, token.Identity) ||
			!float.IsFinite(aim.X) || !float.IsFinite(aim.Y) || aim.X < -1024 || aim.Y < -1024 ||
			aim.X > Main.maxTilesX * 16 + 1024 || aim.Y > Main.maxTilesY * 16 + 1024)
			return false;
		Vector2 at = Pickups.ThrowOrigin(player, aim, out Vector2 direction);
		plan = new(token.Identity, at, direction);
		return true;
	}

	private static bool AlreadyPlaced(TWorld world, Guid id) => Activated.Contains(id) ||
		world.Live.Any(e => e.Alive && e.FilePath == StoneFile && e.PersistentId == id) ||
		NoitaSpawns.Calls.Any(s => !s.Done && s.Identity == id && NoitaSpawns.IsStash(s) && NoitaSpawns.Name(s.Function) == StoneFile);

	private static bool SpawnThrown(ThrowPlan plan)
	{
		if (TWorld.Instance is not { } world || AlreadyPlaced(world, plan.Identity)) return false;
		var stone = world.SpawnRestored(StoneFile, plan.Origin.X, plan.Origin.Y, entity => entity.PersistentId = plan.Identity);
		if (stone == null) return false;
		if (stone.First<PhysicsBodyBehaviour>() == null || stone.First<PhysicsImageShapeBehaviour>() == null) {
			world.Unload(stone);
			return false;
		}
		Pickups.LaunchThrown(stone, plan.Origin, plan.Direction);
		NoitaPersistence.MarkWorldBorn(stone);
		return true;
	}

	internal static void CommitThrow(Player player, Item item, ThrowPlan plan)
	{
		if (SpawnThrown(plan)) Ledger.Retire("beamstone thrown", item.type);
		else if (TWorld.Instance is { } world && !AlreadyPlaced(world, plan.Identity))
			Ledger.Give("beamstone throw returned", player, item, GetItemSettings.PickupItemFromWorld);
	}

	internal static Item Pickup(NoitaEntity stone, Player player)
	{
		if (!Authority.Write() || TWorld.Instance is not { } world || !stone.Alive || Activated.Contains(stone.PersistentId))
			return null;
		var item = new Item(ItemType);
		((LitePerkItem)item.ModItem).RestoreIdentity(stone.PersistentId);
		if (!player.ItemSpace(item).CanTakeItem)
			return null;
		if (!Ledger.Give("beamstone picked up", player, item.Clone(), GetItemSettings.PickupItemFromWorld, dropRest: false).IsAir)
			return null;
		world.Unload(stone);
		return item;
	}

	// Bound to the movement system's validated kick event after all perk groups are assembled.
	internal static void TryKick(Player player, Vector2 origin, Vector2 direction)
	{
		if (!Authority.Write() || player.dead || TWorld.Instance is not { } world) return;
		NoitaEntity closest = null;
		float reach = 20 * NoitaScale.Px;
		foreach (NoitaEntity stone in world.Live) {
			if (!stone.Alive || stone.Parent != null || stone.FilePath != StoneFile ||
				stone.First<PhysicsBodyBehaviour>()?.Body == null || Activated.Contains(stone.PersistentId)) continue;
			Vector2 position = NoitaScale.ToWorld(stone);
			Vector2 delta = position - origin;
			float distance = delta.Length();
			if (distance >= reach || distance > 1 && Vector2.Dot(delta / distance, direction) < 0.5f ||
				!Collision.CanHitLine(origin, 1, 1, position, 1, 1)) continue;
			closest = stone;
			reach = distance;
		}
		if (closest == null) return;
		if (Progression.Tier() < ((LitePerkItem)ModContent.GetModItem(ItemType)).Route.Tier) {
			NetworkStory.Line(player, "Mods.NoitaWorldLite.PerkCraftHints.GroundArtifactLocked", Color.Goldenrod, localized: true);
			return;
		}

		float x = closest.X, y = closest.Y + 10;
		var owner = world.PlayerEntity(player);
		if (world.SpawnRestored(BeamFile, x, y, beam => owner.AddChild(beam)) == null) return;
		Activated.Add(closest.PersistentId);
		world.Unload(closest);
		world.Spawn("data/entities/particles/beamstone_kick.xml", x, y);
	}

	internal static void CutVertical(NoitaEntity source, float x, float fromY, float toY, int durability, float halfWidth)
	{
		if ((!Multiplayer.TerrainPrediction.Simulating && !Authority.Write()) || source?.FilePath != BeamFile || !NoitaWorldConfig.TerrainDestruction ||
			!float.IsFinite(x) || !float.IsFinite(toY) || !float.IsFinite(fromY) || !float.IsFinite(halfWidth) ||
			halfWidth is <= 0 or > 64 || durability is <= 0 or > 64)
			return;

		int size = WorldScale.NoitaPixelsPerTile;
		int x0 = Math.Max(10, (int)Math.Floor((x - halfWidth) / size));
		int x1 = Math.Min(Main.maxTilesX - 11, (int)Math.Floor((x + halfWidth) / size));
		int y0 = (int)Math.Clamp(Math.Floor(fromY / size), 10, Main.maxTilesY - 11);
		int y1 = (int)Math.Clamp(Math.Floor(toY / size), 10, Main.maxTilesY - 11);
		using var permission = TerrainProtection.Enter(source);
		using var operation = SpellTerrain.Begin();
		for (int ty = y0; ty <= y1; ty++)
			for (int tx = x0; tx <= x1; tx++)
				if (TileRay.SolidTile(tx, ty)) CellEaterBehaviour.EatTile(tx, ty, durability);
	}
}
