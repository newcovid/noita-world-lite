using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.WorldGen;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>World storage for living environmental props and inventories awaiting death cleanup.</summary>
internal static class NaturalPropState
{
	internal const string TankPath = NaturalPropCatalog.PropaneTankFile;
	internal const string CratePath = NaturalPropCatalog.BoxHarmlessFile;
	private const string Amounts = "count_per_material_type";

	private static bool HpOnly(string file) => NaturalPropCatalog.IsHpOnlyStateFile(file);

	private static bool IsSupported(string file) => NaturalPropCatalog.IsNaturalPropFile(file);

	internal static bool IsExplosiveCrate(NoitaEntity entity) =>
		entity is { FilePath: BodyDamage.ExplosiveCrateFile, Parent: null, Host: null, World: TWorld world } &&
		NoitaPersistence.IsWorldBorn(entity) && !world.HasBossOwner(entity) &&
		NoitaSpawns.HasCompletedExplosiveCrate(entity.PersistentId);

	internal static bool IsWorldOwned(NoitaEntity entity) =>
		entity?.FilePath == WarmBarrelSites.File ? NaturalWaterBarrel.IsOwned(entity) :
		entity?.FilePath == BodyDamage.ExplosiveCrateFile ? IsExplosiveCrate(entity) :
		entity is { Parent: null, Host: null, World: TWorld world } &&
		(IsSupported(entity.FilePath) || NaturalPotionHandoff.IsRegisteredSource(entity)) &&
		NoitaPersistence.IsWorldBorn(entity) && !world.HasBossOwner(entity);

	internal static bool AwaitingCleanup(NoitaEntity entity) => (IsWorldOwned(entity) || PotionThrowWorldEscrow.IsManagedBody(entity)) &&
		entity.First<MortalBehaviour>() is { Exploding: true };

	internal static TagCompound CaptureDeathSpill(NoitaEntity entity)
	{
		if ((!IsWorldOwned(entity) && !PotionThrowWorldEscrow.IsManagedBody(entity)) ||
			entity.First<MaterialInventoryBehaviour>() is not { } inventory || !inventory.B("on_death_spill"))
			return null;
		var amounts = CaptureAmounts(inventory);
		if (!PotionThrowWorldEscrow.IsManagedBody(entity) && !amounts.Any(pair => NoitaComponent.ToFloat(pair.Value, 0) >= 1)) return null;
		return new TagCompound {
			["id"] = entity.PersistentId.ToString(), ["x"] = entity.X, ["y"] = entity.Y,
			["throw"] = inventory.F("death_throw_particle_velocity_coeff", 1), ["amounts"] = amounts,
			["origin"] = (byte)((entity.First<MortalBehaviour>()?.DeathOrigin ?? 0) | (TerrainProtection.FromEnemy(entity) ? CellChunk.EnemyMatter : 0)),
		};
	}

	internal static void RestoreDeathSpill(TagCompound saved)
	{
		using var origin = CellOrigin.Enter(saved.GetByte("origin"));
		var at = NoitaScale.ToWorld(saved.GetFloat("x"), saved.GetFloat("y"));
		MaterialInventoryBehaviour.Spill(at, saved.GetFloat("throw"), saved.GetCompound("amounts"));
	}

	internal static TagCompound Capture(NoitaEntity entity)
	{
		if ((!IsWorldOwned(entity) && !PotionThrowWorldEscrow.IsManagedBody(entity)) ||
			entity.First<MortalBehaviour>() is not { Dead: false } mortal)
			return null;
		var inventory = entity.First<MaterialInventoryBehaviour>();
		if (inventory == null && !HpOnly(entity.FilePath))
			return null;

		var state = new TagCompound {
			["frame"] = entity.World.Frame,
			["age"] = mortal.LivingAge,
			["hp"] = mortal.PreciseHp,
			["enemy"] = TerrainProtection.FromEnemy(entity),
		};
		if (entity.FilePath == WarmBarrelSites.File && entity.First<PhysicsBodyBehaviour>() is {
			TypeName: "PhysicsBody2Component", Body: { } body }) {
			var position = body.GetPositionPrecise();
			state["body2Pose"] = new TagCompound {
				["metresX"] = position.X, ["metresY"] = position.Y, ["angle"] = body.GetAngle(),
			};
			NaturalBarrelGround.Capture(state, body);
		}
		if (inventory != null) {
			state["depletionOrigin"] = inventory.DepletionOrigin;
			state["amounts"] = CaptureAmounts(inventory);
			state["punctures"] = entity.Components.OfType<ParticleEmitterBehaviour>()
				.Where(emitter => emitter.B("use_material_inventory"))
				.Select(CapturePuncture).ToList();
		}
		return state;
	}

	private static TagCompound CaptureAmounts(MaterialInventoryBehaviour inventory)
	{
		var amounts = new TagCompound();
		if (inventory.Objects.TryGetValue(Amounts, out var bag))
			foreach (var (name, amount) in bag)
				amounts[name] = NoitaComponent.ToFloat(amount, 0);
		return amounts;
	}

	internal static void Restore(NoitaEntity entity, TagCompound saved)
	{
		if (saved == null || entity == null || !(IsSupported(entity.FilePath) || NaturalPotionHandoff.IsRegisteredSource(entity) || PotionThrowWorldEscrow.IsManagedBody(entity)) ||
			entity.First<MortalBehaviour>() is not { } mortal)
			return;
		var inventory = entity.First<MaterialInventoryBehaviour>();
		if (inventory == null && !HpOnly(entity.FilePath))
			return;

		mortal.RestoreLivingState(saved.GetDouble("hp"), saved.GetLong("age"));
		if (saved.GetBool("enemy")) {
			using var intrinsicOrigin = CellOrigin.Enter(CellChunk.EnemyMatter);
			TerrainProtection.Inherit(entity, null);
		}
		if (inventory == null)
			return;
		inventory.DepletionOrigin = saved.GetByte("depletionOrigin");
		inventory.Objects[Amounts] = saved.GetCompound("amounts")
			.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

		var context = new EntityTransferSnapshot.RestoreContext(entity.World.Frame - saved.GetLong("frame"), 0, 0);
		foreach (var puncture in saved.GetList<TagCompound>("punctures"))
			RestorePuncture(entity, puncture, context);
	}

	private static TagCompound CapturePuncture(ParticleEmitterBehaviour emitter)
	{
		var tag = InventoryKeep.SaveComponent(emitter);
		tag["origin"] = emitter.InventoryOrigin;
		var state = emitter.CaptureTransferState();
		var position = (Vec2)state["last"];
		tag["clock"] = (long)(uint)state["clock"];
		tag["delay"] = (int)state["delay"];
		tag["firstPulse"] = (long)state["firstPulse"];
		tag["timer"] = (int)state["timer"];
		tag["lastX"] = position.X;
		tag["lastY"] = position.Y;
		tag["hasLast"] = (bool)state["hasLast"];
		tag["imageLoaded"] = (bool)state["imageLoaded"];
		tag["imageTime"] = (float)state["imageTime"];
		if (state.TryGetValue("occlusion", out object packed) && packed is byte[] occlusion) tag["occlusion"] = occlusion;
		if (state["fed"] is string feed) tag["fed"] = feed;
		return tag;
	}

	private static void RestorePuncture(NoitaEntity entity, TagCompound tag, EntityTransferSnapshot.RestoreContext context)
	{
		var emitter = (ParticleEmitterBehaviour)entity.World.Factory.CreateComponent("ParticleEmitterComponent", null);
		emitter.InventoryOrigin = tag.GetByte("origin");
		emitter.Enabled = tag.GetBool("enabled");
		emitter.Tags.UnionWith(tag.GetList<string>("tags"));
		foreach (var field in tag.GetList<TagCompound>("fields"))
			if (InventoryKeep.Value(field) is { } value)
				emitter.Set(field.GetString("name"), value);
		foreach (var obj in tag.GetList<TagCompound>("objects"))
			foreach (var field in obj.GetList<TagCompound>("fields"))
				if (InventoryKeep.Value(field) is { } value)
					emitter.SetObjectField(obj.GetString("name"), field.GetString("name"), value);

		entity.World.AddComponent(entity, emitter);
		// The transfer state includes the timer and trail initialization that OnAdded sets.
		emitter.LifecycleAdded = tag.GetBool("initialized");
		emitter.RestoreTransferState(new Dictionary<string, object> {
			["clock"] = (uint)tag.GetLong("clock"),
			["delay"] = tag.GetInt("delay"),
			["firstPulse"] = tag.GetLong("firstPulse"),
			["timer"] = tag.GetInt("timer"),
			["last"] = new Vec2(tag.GetFloat("lastX"), tag.GetFloat("lastY")),
			["hasLast"] = tag.GetBool("hasLast"),
			["imageLoaded"] = tag.GetBool("imageLoaded"),
			["imageTime"] = tag.GetFloat("imageTime"),
			["occlusion"] = tag.ContainsKey("occlusion") ? tag.GetByteArray("occlusion") : null,
			["fed"] = tag.ContainsKey("fed") ? tag.GetString("fed") : null,
		}, context);
	}
}
