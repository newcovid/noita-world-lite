using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Audio-only counterpart of the equipped Noita wand entity.</summary>
internal sealed class HeldWandLoops
{
	private NoitaEntity _emitter;
	private Guid _wand;

	internal void Refresh(Player player, NoitaWand wand, CastResult cast)
	{
		if (!NativeAudioSystem.CanPublish || TWorld.Instance is not { } world ||
			player.HeldItem?.ModItem is not NoitaWand held || held.NetworkId != wand.NetworkId ||
			cast.Root.Projectiles.Count == 0 || cast.Root.Config?.S("sound_loop_tag") is not { Length: > 0 } tag)
			return;
		Update(player);
		if (_emitter == null) {
			var definition = world.Factory.Xml.Load("data/entities/base_wand.xml");
			if (definition == null)
				return;
			var loops = definition.Components.Where(c => c.Type == "AudioLoopComponent")
				.Select(c => world.Factory.CreateComponent(c)).OfType<AudioLoopComponent>().ToArray();
			foreach (AudioLoopComponent loop in loops)
				if (loop.Tags.Contains("enabled_in_hand"))
					loop.Enabled = true;
			if (!loops.Any(loop => loop.Enabled && loop.Tags.Contains(tag)))
				return;
			Vector2 at = Position(player);
			_emitter = world.Register(new NoitaEntity { X = at.X, Y = at.Y });
			_wand = held.NetworkId;
			foreach (AudioLoopComponent loop in loops)
				world.AddComponent(_emitter, loop);
			world.Activate(_emitter);
		}
		// All immediate records in this cast share Noita's last selected tag and the first matching component.
		foreach (ShotProjectile _ in cast.Root.Projectiles)
			world.PlayEntitySoundLoop(_emitter, tag, 1, 0);
	}

	internal void Update(Player player)
	{
		if (_emitter == null)
			return;
		if (player.dead || TWorld.Instance != _emitter.World || !_emitter.Alive ||
			player.HeldItem?.ModItem is not NoitaWand held || held.NetworkId != _wand) {
			Stop();
			return;
		}
		Vector2 at = Position(player);
		_emitter.X = at.X;
		_emitter.Y = at.Y;
	}

	internal void Stop()
	{
		if (_emitter is { Alive: true } emitter && emitter.World == TWorld.Instance) {
			foreach (NoitaComponent loop in emitter.Components)
				loop.Enabled = false;
			emitter.World.Kill(emitter);
		}
		_emitter = null;
		_wand = Guid.Empty;
	}

	private static Vector2 Position(Player player) =>
		NoitaScale.FromWorld(HeldWandLayer.GripWorld(player, HeldWandLayer.AimAngle(player)));
}
