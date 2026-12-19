using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>AudioComponent lifecycle cues and their original bank and event root.</summary>
public sealed class AudioBehaviour() : NoitaComponent("AudioComponent"), IOrdered
{
	// The native automatic loop registration precedes the entity's create cues within activation.
	public int Order => 51;
	protected override bool InitializeWhileDisabled => true;
	private bool _createAccounted;

	internal void AccountCreateBeforeRegistration(SpellWorld world, NoitaEntity owner)
	{
		string root = S("event_root");
		if (!LifecycleAdded && Enabled && CanPlayCue(owner, root, B("play_only_if_visible")))
			AccountCreate(world, owner, root + "/create");
	}

	private void AccountCreate(SpellWorld world, NoitaEntity owner, string path)
	{
		if (_createAccounted) return;
		_createAccounted = true;
		world.AccountVoiceStart(path, owner);
	}

	private static bool CanPlayCue(NoitaEntity owner, string root, bool visibleOnly) =>
		root.Length > 0 && (!visibleOnly || ScenePostEffects.IsAudioSourceVisible(NoitaScale.ToWorld(owner)));

	public override void OnAdded()
	{
		// Lua can load and activate a sound-bearing projectile before it supplies the shot direction.
		if (!Enabled)
			return;
		string root = S("event_root");
		SoundStyle? fallback = null;
		Instruments.Note? instrument = null;
		if (root.StartsWith("player_projectiles/", StringComparison.Ordinal) &&
			Entity.First<ProjectileBehaviour>() is { Initialized: true }) {
			if (Instruments.TryIdentify(root, out Instruments.Note note)) {
				instrument = note;
				if (!Main.dedServ)
					Instruments.Record(note);
			}
			else if (SoundMap.ForProjectile(root) is { } tone)
				fallback = tone with { Volume = 0.45f, MaxInstances = 8, SoundLimitBehavior = SoundLimitBehavior.IgnoreNew };
		}
		PlayAutomatic("create", fallback, instrument, starting: true);
	}

	protected override void OnEnabledChanged(bool enabled) => PlayAutomatic(enabled ? "enable" : "disable");

	public override void OnEntityDeath()
	{
		if (Enabled)
			PlayAutomatic("destroy");
	}

	internal void PlayGameEffectEnd()
	{
		if (!Enabled) return;
		string root = S("event_root");
		if (World is SpellWorld world && CanPlayCue(Entity, root, B("play_only_if_visible")))
			world.AccountVoiceStart(root + "/game_effect_end", Entity);
		PlayAutomatic("game_effect_end");
	}

	internal static void PlayHostLanding(NoitaEntity owner)
	{
		const float cameraRadius = 700f;
		bool local = Main.netMode == NetmodeID.SinglePlayer;
		if (!NativeAudioSystem.CanPublish || (!local && Main.netMode != NetmodeID.Server))
			return;
		if (local) {
			Vector2 camera = NoitaScale.FromWorld(Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f);
			if (Vector2.DistanceSquared(camera, new(owner.X, owner.Y)) >= cameraRadius * cameraRadius)
				return;
		}

		// The landing message reaches each enabled listener, and each listener resolves all of the entity's roots.
		foreach (NoitaComponent _ in owner.ComponentsOf("AudioComponent")) {
			if (local)
				owner.World.PlayEntitySound(owner, "land");
			else
				foreach (var (_, bank, path) in EntityWorld.EntitySoundLayers(owner, "land"))
					NativeSoundReplica.TryQueueEvent(bank, path, owner.X, owner.Y, cameraRadius: cameraRadius);
		}
	}

	private void PlayAutomatic(string name, SoundStyle? fallback = null, Instruments.Note? instrument = null, bool starting = false)
	{
		string root = S("event_root");
		bool visibleOnly = B("play_only_if_visible");
		if (!CanPlayCue(Entity, root, visibleOnly))
			return;
		string path = root + "/" + name;
		if (starting && World is SpellWorld world)
			AccountCreate(world, Entity, path);
		if (NativeAudioSystem.TryPlayComponent(this, S("file"), path, fallback, instrument: instrument,
			networkFallback: fallback.HasValue ? NativeSoundFallback.CastMapped : NativeSoundFallback.None, visibleOnly: visibleOnly))
			return;
		if (instrument is { } note)
			Instruments.PlayFallback(note, NoitaScale.ToWorld(Entity));
		else if (fallback is { } style)
			Cosmetics.Sound(style, NoitaScale.ToWorld(Entity));
	}
}
