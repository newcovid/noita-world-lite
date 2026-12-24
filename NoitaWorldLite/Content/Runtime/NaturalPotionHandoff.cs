using System;
using System.Globalization;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

internal static class NaturalPotionHandoff
{
	internal static bool OwnsSource(NoitaEntity entity) =>
		entity is { Alive: true, Parent: null, Host: null, DeathSent: false } &&
		(IsRegisteredSource(entity) || PotionThrowWorldEscrow.IsManagedBody(entity)) && NoitaPersistence.IsWorldBorn(entity);

	internal static bool IsRegisteredSource(NoitaEntity entity)
	{
		if (entity?.FilePath != NaturalCavePotions.Bottle) return false;
		foreach (var row in NoitaSpawns.Calls)
			if (row.Identity == entity.PersistentId && row.Done && NoitaSpawns.IsCavePotion(row)) return true;
		return false;
	}

	internal static NaturalPotionClaim Hold(TWorld world, NoitaEntity entity, Guid owner)
	{
		if (!Authority.Write() || Main.netMode == NetmodeID.MultiplayerClient || !Program.IsMainThread ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || file.UniqueId == Guid.Empty ||
			owner == Guid.Empty || !OwnsSource(entity) || entity.World != world || entity.Dying ||
			entity.First<MortalBehaviour>() is not { Dead: false } ||
			entity.First<PhysicsBodyBehaviour>()?.OwnedBody is not { } body || body.GetFixtureList() == null ||
			BodyDamage.HasPendingGridCut(body) || Explosion.HasPending(entity))
			return null;

		Guid returned = PotionThrowWorldEscrow.ContainerOf(entity);
		if (WorldPotionCustody.Paused || WorldPotionCustody.Suppresses(entity.PersistentId) ||
			(returned != Guid.Empty && WorldPotionCustody.IsContainerPaused(returned)))
			return null;
		Guid transaction = Guid.NewGuid();
		bool itemOk = PrepareItem(entity, returned == Guid.Empty ? entity.PersistentId : returned,
			NaturalPotionClaim.DeliveryEpoch(transaction), out var item, out string digest);
		var shape = itemOk ? BodyKeep.Capture(entity, complete: true) : null;
		var prop = itemOk ? NaturalPropState.Capture(entity) : null;
		var inventory = itemOk ? InventoryKeep.Capture(entity) : null;
		if (!itemOk || shape == null || prop == null)
			return null;
		var bottle = new TagCompound {
			["body"] = shape, ["prop"] = prop, ["x"] = entity.X, ["y"] = entity.Y,
		};
		if (inventory != null)
			bottle["inventory"] = inventory;
		if (Cells.Stains.Capture(entity) is { } stains)
			bottle["stains"] = stains;

		var claim = new NaturalPotionClaim(file.UniqueId, entity.PersistentId, owner, transaction, digest,
			NaturalPotionDeliveryStage.Reserved, bottle, item, returned, NaturalPotionClaim.SourceEpoch(entity.PersistentId, returned));
		if (!NaturalPotionClaims.Reserve(claim)) return null;
		if (returned != Guid.Empty && !PotionThrowWorldEscrow.MarkReturned(entity)) {
			NaturalPotionClaims.ReleaseReservation(claim);
			return null;
		}
		world.Unload(entity);
		return claim;
	}

	internal static bool RestoreHeldReservation(NaturalPotionClaim claim)
	{
		if (!Authority.Write() || !Program.IsMainThread || Main.ActiveWorldFileData?.UniqueId != claim.World ||
			!NaturalPotionClaims.ReleaseReservation(claim))
			return false;
		if (claim.Container != Guid.Empty && !PotionThrowWorldEscrow.UndoReturn(claim.Source, claim.Container))
			throw new InvalidDataException("The proved predecessor cannot restore the intended potion body.");
		var saved = claim.Bottle;
		NoitaSpawns.AddStash(NaturalCavePotions.Bottle, (int)saved.GetFloat("x"), (int)saved.GetFloat("y"),
			body: saved.GetCompound("body"), stains: saved.ContainsKey("stains") ? saved.GetCompound("stains") : null,
			inventory: saved.ContainsKey("inventory") ? saved.GetCompound("inventory") : null,
			prop: saved.GetCompound("prop"), identity: claim.Source);
		return true;
	}

	private static bool PrepareItem(NoitaEntity entity, Guid container, Guid epoch, out TagCompound itemTag, out string payload)
	{
		itemTag = null;
		payload = null;
		var item = new Item(NoitaThing.TypeFor(entity.FilePath));
		if (item.ModItem is not NoitaThing { IsPotion: true } potion ||
			entity.First("MaterialInventoryComponent", includeDisabled: true) is not { } inventory)
			return false;
		if (inventory.Objects.TryGetValue("count_per_material_type", out var counts)) {
			foreach (var (material, raw) in counts) {
				if (!float.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
						CultureInfo.InvariantCulture, out float amount) || !float.IsFinite(amount) || amount < 0)
					return false;
				if (amount > 0)
					potion.Contents.Add(material, amount);
			}
		}
		if (container == Guid.Empty || entity.PersistentId == Guid.Empty) return false;
		potion.SetNaturalContainer(container);
		potion.SetOwnershipEpoch(epoch);
		itemTag = ItemIO.Save(item);
		using var encoded = new MemoryStream();
		TagIO.ToStream(itemTag, encoded, compress: false);
		if (encoded.Length > Protocol.MaxBody - 160)
			return false;
		payload = PayloadDigest(item);
		Item decoded = ItemIO.Load(itemTag);
		return payload != null && PayloadDigest(decoded) == payload &&
			decoded.ModItem is NoitaThing loaded && loaded.ContainerIdentity == container && loaded.OwnershipEpoch == epoch;
	}

	internal static string PayloadDigest(Item item)
	{
		if (item is not { stack: 1, ModItem: NoitaThing { IsContainer: true } potion })
			return null;
		return NaturalPotionPayload.Digest(potion.Contents);
	}
}
