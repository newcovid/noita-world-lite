using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Content.Perks;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Players' authored thermal ingestion holders and their separate internal fire damage.</summary>
internal static class IngestionThermal
{
	// GAMEEFFECT_FIRE_MOVEMENT_SPEED_MULTIPLIER is 1.15 in the installed magic numbers.
	internal const float HeatSpeed = 1.15f, ColdSpeed = .75f;

	internal static void Update(TWorld world, NoitaEntity owner, IngestionDose dose, string id, uint tick, ref NoitaEntity holder)
		=> IngestionEffectHolder.Update(world, owner, dose, dose.ActiveStatus(NoitaRuntime.Statuses, id, tick), tick,
			ref holder, thermal: true);

	internal static void ApplyHeat(GameEffectBehaviour effect, PlayerProxy owner, int remaining)
	{
		if (owner.Player.GetModPlayer<LitePerkPlayer>().Has("IRON_STOMACH")) return;
		if (effect.World.Frame % 10 == 0 && effect.Entity.First("ParticleEmitterComponent", tag: "smoke") is { } smoke)
			smoke.Set("is_emitting", Main.rand.Next(32768) % (remaining + 1) < 80);
		var damageModel = Electric.DamageModelOf(owner);
		if ((damageModel?.F("fire_damage_amount", .2f) ?? .2f) == 0) return;
		// The original damage branch tests the holder's player tag, so the stock child uses the doubled rate.
		NativeDamage.Apply(owner, StatusDamageRules.Fire(NativeDamage.MaxHp(owner), player: false, NoitaScale.Dt), "fire");
	}
}

/// <summary>A native status child follows its XML lifetime and is renewed while its dose is active.</summary>
internal static class IngestionEffectHolder
{
	internal static void Update(TWorld world, NoitaEntity owner, IngestionDose dose, StatusInfo status, uint tick,
		ref NoitaEntity holder, bool thermal = false)
	{
		if (holder?.Alive != true) holder = null;
		string file = status?.EffectEntity;
		if (string.IsNullOrEmpty(file)) {
			if (holder?.First<GameEffectBehaviour>() is { } effect && effect.I("frames") > 1)
				effect.Set("frames", 1);
			return;
		}
		if (holder != null || dose.SampledAt == tick || owner?.Alive != true) return;
		holder = Spawn(world, owner, file, "caused_by_ingestion", thermal: thermal);
	}

	internal static void UpdateShared(TWorld world, NoitaEntity owner, StatusInfo status, bool fromIngestion, ref NoitaEntity holder)
	{
		if (holder?.Alive != true) holder = null;
		if (holder != null) {
			if (status == null && holder.First<GameEffectBehaviour>() is { } effect && effect.I("frames", -1) is > 1 or < 0)
				effect.Set("frames", 1);
			return;
		}
		// Healing resistance is rolled on each grant attempt. An existing child keeps its original countdown.
		if (status is { EffectEntity.Length: > 0 } && owner is { Alive: true, Dying: false } &&
			(status.Id != "HP_REGENERATION" || GameEffects.CanGrantRegeneration(owner)))
			holder = Spawn(world, owner, status.EffectEntity,
				fromIngestion ? "caused_by_ingestion" : "caused_by_stains", sharedMaterial: true);
	}

	internal static NoitaEntity Spawn(TWorld world, NoitaEntity owner, string file, string cause, bool thermal = false,
		bool sharedMaterial = false, (float X, float Y)? origin = null) =>
		world.SpawnRestored(file, origin?.X ?? owner.X, origin?.Y ?? owner.Y, entity => {
			owner.AddChild(entity);
			entity.Tags.Add(cause);
			if (entity.First<GameEffectBehaviour>() is { } effect) {
				effect.IngestedThermal = thermal;
				effect.IngestedMaterial = !thermal && cause == "caused_by_ingestion";
				effect.SharedMaterial = sharedMaterial;
				if (sharedMaterial) {
					effect.Set("caused_by_stains", cause == "caused_by_stains");
					effect.Set("caused_by_ingestion_status_effect", cause == "caused_by_ingestion");
				}
			}
		});

	internal static void Stop(ref NoitaEntity holder)
	{
		if (holder?.Alive == true) holder.World.Kill(holder);
		holder = null;
	}

	internal static IngestionDose Hud(IngestionDose dose, NoitaEntity holder, uint tick)
	{
		if (holder?.Alive != true) return default;
		// The original draws the preceding dosage sample, including the holder's one-frame tail.
		double remaining = dose.At(tick);
		if (remaining > 0) return new(remaining + 1.0 / WorldScale.TicksPerSecond, tick, dose.Cause);
		return holder.First<GameEffectBehaviour>()?.I("frames") == 1 ? new(1.0 / WorldScale.TicksPerSecond, tick) : default;
	}
}
