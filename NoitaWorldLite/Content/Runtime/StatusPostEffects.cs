using System;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

internal readonly record struct StatusPostEffectVisual(float Distortion, float TripColor, float Fractals, float FractalsSize,
	float NightVision, float NightColor, float DoubleVision, float Blindness)
{
	public float Color => TripColor + NightColor;
	public bool Any => Distortion != 0 || Color != 0 || Fractals != 0 || NightVision != 0 || DoubleVision != 0 || Blindness != 0;
}

/// <summary>Projects Noita status presentation to the owning player via the existing character effect list.</summary>
internal static class StatusPostEffects
{
	private const string Root = "data/entities/misc/";
	private const string Marker = "~lite:postfx:";
	private const string IngestionDrunk = Marker + "ingestion_drunk";
	private const float StrongDrunkThreshold = .75f;
	private const uint StrongDrunkTransitionFrames = 1200;
	private const int ManagedNight = 4;
	private static readonly Profile[] Trip = { new("effect_trip_03"), new("effect_trip_02"), new("effect_trip_01"), new("effect_trip_00") };
	private static readonly Profile[] Drunk = { new("effect_drunk_01"), new("effect_drunk_00") };
	private static readonly Profile NightVision = new("effect_nightvision");

	private sealed class Profile(string name)
	{
		internal readonly string File = Root + name + ".xml";
		internal readonly string Key = Marker + name;
		private EntityXml _xml;
		private DrugVisualProfile _value;
		private uint _lifetime;
		private uint _cueDelay;
		private uint _foodPoisonFrames;

		internal DrugVisualProfile Read()
		{
			EntityXml xml = NoitaRuntime.Factory?.Xml;
			if (_xml != xml) {
				_xml = xml;
				var definition = xml?.Load(File);
				_value = DrugVisualProfile.Read(definition);
				_lifetime = 0;
				_cueDelay = 0;
				_foodPoisonFrames = 0;
				if (definition != null)
					foreach (var component in definition.Components) {
						if (component.Type == "GameEffectComponent" && int.TryParse(component.Attr("frames"), out int frames) && frames > 0) {
							if (component.Attr("effect") == "CUSTOM") _lifetime = (uint)frames + 1;
							else if (component.Attr("effect") == IngestionDose.FoodPoison) _foodPoisonFrames = (uint)frames;
						}
						else if (component.Type == "LuaComponent" && component.Attr("script_source_file") == TripEyes.ScriptFile)
							uint.TryParse(component.Attr("execute_every_n_frame"), out _cueDelay);
					}
			}
			return _value;
		}

		internal (int Index, uint Lifetime, uint CueDelay, uint FoodPoisonFrames) Managed(int index)
		{
			Read();
			return (index, _lifetime, _cueDelay, _foodPoisonFrames);
		}
	}

	internal static (int Index, uint Lifetime, uint CueDelay, uint FoodPoisonFrames) ManagedProfile(string file)
	{
		if (file == NightVision.File) return NightVision.Managed(ManagedNight);
		for (int i = 0; i < Trip.Length; i++)
			if (Trip[i].File == file) return Trip[i].Managed(i);
		return default;
	}

	internal static void Apply(NoitaEntity target, string file, int frames)
	{
		if (target is not PlayerProxy player || frames <= 0 || !Authority.Write() || PlayerCessation.IsAbsent(target))
			return;
		Profile profile = file == NightVision.File ? NightVision : Find(file, Trip) ?? Find(file, Drunk);
		if (profile != null)
			player.Player.GetModPlayer<NoitaEffectsPlayer>().Apply(profile.Key, frames);
	}

	internal static void ApplyDrink(Player player, IngestionDose dose, uint tick, float previousAmount)
	{
		int frames = dose.FramesAtOrAbove(tick, StrongDrunkThreshold);
		if (frames <= 0 || PlayerCessation.IsAbsent(player) ||
			NoitaRuntime.Statuses?.AtAmount(IngestionDose.Drunk, dose.Normalized(tick))?.EffectEntity != Drunk[0].File)
			return;
		var effects = player.GetModPlayer<NoitaEffectsPlayer>();
		effects.Apply(IngestionDrunk, Math.Min(frames, int.MaxValue - 2) + 2);
		// The threshold-owned child leaves two updates after the raw dose falls. A transition can also add
		// a separately timed child on the next update, even when an older transition is still present.
		if (previousAmount is > 0 and < StrongDrunkThreshold)
			effects.AddDrinkTransition(StrongDrunkTransitionFrames + 1);
	}

	internal static void ClearDrink(Player player)
	{
		var effects = player.GetModPlayer<NoitaEffectsPlayer>();
		effects.ForgetEffect(IngestionDrunk);
		effects.ClearDrinkTransitions();
	}

	private static Profile Find(string file, Profile[] choices)
	{
		foreach (Profile profile in choices)
			if (profile.File == file)
				return profile;
		return null;
	}

	internal static StatusPostEffectVisual Read(Player player)
	{
		if (player == null || !player.active || player.dead)
			return default;
		var effects = player.GetModPlayer<NoitaEffectsPlayer>();
		uint managed = player.GetModPlayer<Perks.LitePerkDiet>().OpticalIngestionProfiles();
		int nightCount = OpticalIngestionTimeline.CountAt(managed, ManagedNight);
		DrugVisualProfile trip = default;
		for (int i = 0; i < Trip.Length; i++) {
			int count = OpticalIngestionTimeline.CountAt(managed, i) + (effects.HasPublished(Trip[i].Key) ? 1 : 0);
			if (count > 0)
				trip += Trip[i].Read().Scale(count);
		}
		DrugVisualProfile drunk = Read(effects, Drunk);
		int doseModifiers = (effects.HasPublished(IngestionDrunk) ? 1 : 0) + effects.DrinkTransitions;
		float doubleVision = drunk.DoubleVision + (doseModifiers > 0 ? doseModifiers * Drunk[0].Read().DoubleVision : 0);
		if (effects.HasPublished(NightVision.Key)) nightCount++;
		DrugVisualProfile night = nightCount > 0 ? NightVision.Read().Scale(nightCount) : default;
		float blindness = effects.Blindness.Opacity;
		return new StatusPostEffectVisual(trip.Distortion, trip.Color, trip.Fractals, trip.FractalsSize,
			night.NightVision, night.Color, doubleVision, blindness);
	}

	private static DrugVisualProfile Read(NoitaEffectsPlayer effects, Profile[] choices)
	{
		foreach (Profile profile in choices)
			if (effects.HasPublished(profile.Key))
				return profile.Read();
		return default;
	}
}
