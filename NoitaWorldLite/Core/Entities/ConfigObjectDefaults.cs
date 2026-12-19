namespace NoitaWorld.Core.Entities;

/// <summary>Constructor values for native sub-object scalars read by shot callbacks; the component docs omit these structs.</summary>
public static class ConfigObjectDefaults
{
	// The native laser object registers these two adjacent boolean fields.
	internal static bool IsLaserAudioSwitch(string component, string group, string field) =>
		component == "LaserEmitterComponent" && group == "laser" && field is "audio_enabled" or "audio_hit_always_enabled";

	// ConfigExplosion: physics_explosion_power is defined on the explosion sub-object.
	public static bool TryFloat(string component, string group, string field, out float value)
	{
		bool explosion = group == "config_explosion" && component is ("ProjectileComponent" or "ExplodeOnDamageComponent" or
			"ExplosionComponent" or "LightningComponent") || group == "attack_melee_finish_config_explosion" && component == "AnimalAIComponent";
		float? number = explosion ? field switch {
			"explosion_radius" => 20,
			"damage" => 5,
			"camera_shake" => 7.5f,
			"material_sparks_count_max" or "sparks_count_max" => 20,
			"crack_count" or "min_radius_for_cracks" => 10,
			"stains_radius" or "physics_explosion_power.min" => 0,
			"ray_energy" => 20000,
			"physics_explosion_power.max" => .2f,
			_ => null,
		} : null;
		value = number ?? 0;
		return number.HasValue;
	}
}
