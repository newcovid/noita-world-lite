using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Utilities;

namespace NoitaWorld.Content.Runtime;

/// <summary>The visual part of the stock ingestion effect children, advanced by the authority.</summary>
internal sealed class IngestionDrunkBubbles
{
	private sealed class Emitter(DrunkBubbleProfile profile, uint firstTick, uint? until)
	{
		internal readonly DrunkBubbleProfile Profile = profile;
		internal readonly uint FirstTick = firstTick;
		internal readonly SpriteEmission Clock = DrunkBubbleProfile.NewClock();
		internal uint? Until = until;
	}

	private readonly List<Emitter> _emitters = new();
	private DrunkBubbleProfile _selected;
	private Emitter _threshold;

	internal bool Update(TWorld world, Player player, IngestionDose dose, uint tick)
	{
		double seconds = dose.At(tick);
		// An accepted sip is visible to the status system on the next update. Natural decay is evaluated each update.
		if (dose.SampledAt != tick) {
			string file = seconds > 0 && NoitaRuntime.Statuses?.AtAmount(IngestionDose.Drunk, dose.Normalized(tick)) is
				{ EffectEntity.Length: > 0 } status ? status.EffectEntity : null;
			if (_selected.File != file) ChangeStatus(file, tick);
		}
		if (_threshold?.Until is { } expires && Reached(tick, expires))
			_threshold = Start(tick);

		bool visible = player.active && !player.dead && !player.ghost && !PlayerCessation.IsAbsent(player);
		Vector2 origin = player.Center;
		for (int i = 0; i < _emitters.Count;) {
			Emitter emitter = _emitters[i];
			if (emitter.Until is { } until && Reached(tick, until)) {
				_emitters.RemoveAt(i);
				continue;
			}
			if (visible && Reached(tick, emitter.FirstTick))
				emitter.Clock.Update(emitter.Profile.Spec, origin, 0, world.Effects);
			i++;
		}
		return seconds > 0 || _emitters.Count > 0;
	}

	private void ChangeStatus(string file, uint tick)
	{
		// Keep the old threshold child through the first two updates of the replacement.
		if (_threshold != null && (_threshold.Until is not { } until || Reached(until, tick + 2)))
			_threshold.Until = tick + 2;
		bool changedTier = _selected.File != null;
		_selected = file == null ? default : DrunkBubbleProfile.Read(file);
		_threshold = null;
		if (_selected.Spec == null) return;

		// A tier change creates the independent child first. The status binds a second one the next update.
		if (changedTier && _selected.TransitionFrames > 0) {
			Start(tick);
			tick++;
		}
		_threshold = Start(tick);
	}

	private Emitter Start(uint tick)
	{
		uint? until = _selected.TransitionFrames > 0 ? tick + (uint)_selected.TransitionFrames + 1 : null;
		var emitter = new Emitter(_selected, tick, until);
		_emitters.Add(emitter);
		return emitter;
	}

	private static bool Reached(uint tick, uint deadline) => unchecked((int)(tick - deadline)) >= 0;
}

/// <summary>The body stain owns one ordinary DRUNK emitter, independent of the ingestion children.</summary>
internal sealed class BodyDrunkBubbles(string file)
{
	private readonly DrunkBubbleProfile _profile = DrunkBubbleProfile.Read(file);
	private SpriteEmission _clock;
	private uint _started, _lastActive;

	internal bool Update(TWorld world, Vector2 origin, bool stained, uint tick)
	{
		if (stained) _lastActive = tick;
		else if (unchecked(tick - _lastActive) > 2) return false;
		if (_profile.Spec == null) return stained;
		if (_clock == null || _profile.TransitionFrames > 0 && unchecked(tick - _started) > _profile.TransitionFrames) {
			if (!stained) return false;
			// Stains run after the particle update. Age 1 draws the stock birth frame at its original pose.
			_clock = DrunkBubbleProfile.NewClock(initialAge: 1);
			_started = tick;
		}
		_clock.Update(_profile.Spec, origin, 0, world.Effects);
		return true;
	}
}

internal readonly record struct DrunkBubbleProfile(string File, EmitterSpec Spec, int TransitionFrames)
{
	private static EntityFactory _factory;
	private static readonly Dictionary<string, DrunkBubbleProfile> Profiles = new(StringComparer.Ordinal);

	internal static SpriteEmission NewClock(int initialAge = 0) => new(new UnifiedRandom(Random.Shared.Next()), authoredLifetime: true, initialAge);

	internal static DrunkBubbleProfile Read(string file)
	{
		EntityFactory factory = NoitaRuntime.Factory;
		if (factory != _factory) {
			_factory = factory;
			Profiles.Clear();
		}
		if (Profiles.TryGetValue(file, out DrunkBubbleProfile profile)) return profile;

		EmitterSpec spec = null;
		int transitionFrames = 0;
		if (factory?.Xml.Load(file) is { } def) {
			foreach (ComponentDef component in def.Components) {
				if (component.Type == "SpriteParticleEmitterComponent" &&
					factory.CreateComponent(component) is SpriteParticleEmitterBehaviour emitter && emitter.Enabled)
					spec = emitter.Spec();
				if (component.Type == "GameEffectComponent" && component.Attr("effect", "") == "DRUNK")
					int.TryParse(component.Attr("frames", ""), out transitionFrames);
			}
		}
		// The resolved emitter supplies only visual data. Its GameEffectComponents are never attached to the player.
		if (spec == null || string.IsNullOrEmpty(spec.File))
			NoitaWorldMod.Instance?.Logger.Warn($"Missing drunk bubble emitter in {file}.");
		return Profiles[file] = new(file, string.IsNullOrEmpty(spec?.File) ? null : spec, transitionFrames);
	}
}
