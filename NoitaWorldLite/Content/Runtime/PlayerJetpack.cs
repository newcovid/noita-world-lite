using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using Terraria.Utilities;

namespace NoitaWorld.Content.Runtime;

/// <summary>The installed player's cosmetic material emitter follows authoritative Noita levitation.</summary>
internal sealed class PlayerJetpack
{
	private const string PlayerFile = "data/entities/player_base.xml";
	private const string RainbowGas = "rainbow_gas";
	private static bool _reportedMissing;
	private readonly PlayerProxy _owner;
	private readonly ParticleEmitterBehaviour _emitter;
	private readonly string _baseMaterial;
	private readonly UnifiedRandom _random = new(Random.Shared.Next());
	private readonly ParticleEmission _run = new();
	private JetpackExhaust _exhaust;
	private string _material;
	private PngImage _texture;

	internal PlayerJetpack(PlayerProxy owner, EntityFactory factory)
	{
		_owner = owner;
		var authored = factory.Xml.Load(PlayerFile)?.Components.FirstOrDefault(c => c.Type == "ParticleEmitterComponent" &&
			c.Attr("_tags", "").Split(',', StringSplitOptions.TrimEntries).Contains("jetpack", StringComparer.Ordinal));
		if (authored != null && factory.CreateComponent(authored) is ParticleEmitterBehaviour emitter &&
			emitter.B("emit_cosmetic_particles") && !emitter.B("create_real_particles") && !emitter.B("emit_real_particles") &&
			emitter.S("emitted_material_name") is { Length: > 0 } material) {
			_emitter = emitter;
			_emitter.Entity = owner;
			_baseMaterial = material;
		}
		else if (!_reportedMissing) {
			_reportedMissing = true;
			NoitaWorldMod.Instance?.Logger.Warn($"Missing cosmetic jetpack emitter in {PlayerFile}.");
		}
	}

	internal void RefreshRainbow(long frame) => _exhaust.RefreshRainbow(frame);

	internal void Update(TWorld world, LitePerkMovement movement, bool flying)
	{
		var (rainbow, divisor) = _exhaust.Update(world.Frame, flying, movement.FlightFuel, movement.FlightMaximum);
		if (!flying || _emitter == null) return;
		string material = rainbow ? RainbowGas : _baseMaterial;
		if (_material != material) {
			_material = material;
			_emitter.Set("emitted_material_name", material);
			_texture = _emitter.U("color") == 0 && NoitaRuntime.Materials?[material]?.Attrs.GetValueOrDefault("@texture_file") is { Length: > 0 } file
				? NoitaRuntime.Image(file) : null;
		}
		var player = _owner.Player;
		var mirror = new Vector2(player.direction, player.gravDir);
		var origin = InheritTransformBehaviour.NativePlayerPosition(_owner) * NoitaScale.Px;
		var spec = _emitter.Spec(mirror, divisor);
		_run.Update(spec, origin, 0, (p, vel, life) => {
			uint? color = _texture == null ? null : JetpackExhaust.TextureColor(_texture, p.X / NoitaScale.Px, p.Y / NoitaScale.Px);
			if (color is uint sampled && _emitter.F("custom_alpha", -1) >= 0)
				color = (sampled & 0x00ffffff) | (spec.Color & 0xff000000);
			ParticleEmission.Cosmetic(world.Particles, spec, p, vel * mirror, life, packedColor: color, continuous: true);
		}, random: _random);
	}
}
