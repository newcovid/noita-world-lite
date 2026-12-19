using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Stationary audio requests owned by the server and played on the receiving client's native worker.</summary>
internal static class NativeSoundReplica
{
	private static readonly List<(NativeSoundShot Sound, NetworkPeer Owner)> Pending = new();
	// Indexes in the current cosmetic batch. Recipient identity stays on the server.
	private static readonly Dictionary<int, NetworkPeer> CollectedOwners = new();
	private static bool Route => Main.netMode == NetmodeID.Server ||
		Main.netMode == NetmodeID.MultiplayerClient && CastEvents.Current.HasValue;

	internal static bool TryQueueEvent(string bankFile, string eventPath, float x, float y,
		NativeSoundFallback fallback = NativeSoundFallback.None, bool visibleOnly = false, float? intensity = null,
		float? cameraRadius = null, SoundStyle? localFallback = null, bool authoritativeOnly = false) =>
		Route && TryQueue(new(NativeSoundKind.Event, NativeSoundShot.BankName(bankFile), NativeSoundShot.NormalizeEvent(eventPath),
			x, y, Fallback: fallback, VisibleOnly: visibleOnly, Intensity: intensity, CameraRadius: cameraRadius),
			localFallback: localFallback, authoritativeOnly: authoritativeOnly);

	internal static bool TryQueueExplosion(string eventPath, float x, float y, float radius, float liquid) =>
		Route && TryQueue(new(NativeSoundKind.Explosion, "", NativeSoundShot.NormalizeEvent(eventPath), x, y, radius, liquid));

	internal static bool TryQueueMaterialImpact(string eventPath, float x, float y, float intensity, float size) =>
		Route && TryQueue(new(NativeSoundKind.Material, "", NativeSoundShot.NormalizeEvent(eventPath), x, y, intensity, size));

	internal static void QueueOwnerEvent(int player, string bankFile, string eventPath, float x, float y)
	{
		if (Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(player, out var peer) && peer.Guard.Ready)
			TryQueue(new(NativeSoundKind.Event, NativeSoundShot.BankName(bankFile),
				NativeSoundShot.NormalizeEvent(eventPath), x, y), peer);
	}

	private static bool TryQueue(NativeSoundShot sound, NetworkPeer owner = null, SoundStyle? localFallback = null,
		bool authoritativeOnly = false)
	{
		if (!sound.Valid)
			return false;
		sound = sound with { Stamp = CastPredictionBridge.Birth(CastEventSite.Audio) };
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (CastPredictionBridge.Local(sound.Stamp)) {
				using var playback = new CastEvents.Scope(null);
				Play(sound, localFallback);
			}
			return true;
		}
		// Server-only cues keep the cast's audio sequence position and reach every eligible listener directly.
		if (authoritativeOnly)
			sound = sound with { Stamp = null };
		lock (Pending) {
			if (Pending.Count < CosmeticBatch.MaxOthers)
				Pending.Add((sound, owner));
		}
		// A valid native cue owns this transient lane even if the tick's cosmetic capacity is exhausted.
		return true;
	}

	internal static void Clear()
	{
		lock (Pending) {
			Pending.Clear();
			CollectedOwners.Clear();
		}
	}

	internal static void Collect(CosmeticBatch batch)
	{
		lock (Pending) {
			CollectedOwners.Clear();
			foreach (var (sound, owner) in Pending) {
				if (owner != null)
					CollectedOwners.Add(batch.NativeSounds.Count, owner);
				batch.NativeSounds.Add(sound);
			}
			Pending.Clear();
		}
	}

	internal static int CopyForPeer(NetworkPeer peer, CosmeticBatch source, CosmeticBatch destination, Vector2 listener) =>
		source.CopyNativeSoundsNear(destination, listener.X, listener.Y, CollectedOwners.Count == 0 ? null :
			index => !CollectedOwners.TryGetValue(index, out NetworkPeer owner) || ReferenceEquals(owner, peer));

	internal static void Receive(NetworkPeer peer, List<NativeSoundShot> sounds)
	{
		if (sounds.Count == 0)
			return;
		void Apply() {
			if (Main.netMode == NetmodeID.MultiplayerClient)
				foreach (NativeSoundShot shot in sounds)
					if (CastPredictionBridge.Formal(shot.Stamp)) Play(shot);
		}
		if (Program.IsMainThread) Apply();
		else NetworkSession.QueueClientAction(peer, Apply);
	}

	private static void Play(NativeSoundShot shot, SoundStyle? localFallback = null)
	{
		if (shot.CameraRadius.HasValue) {
			Vector2 camera = NoitaScale.FromWorld(Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f);
			if (!shot.InCameraRange(camera.X, camera.Y))
				return;
		}
		Vector2 position = NoitaScale.ToWorld(shot.X, shot.Y);
		if (shot.VisibleOnly && !ScenePostEffects.IsAudioSourceVisible(position))
			return;

		SoundStyle? fallback = null;
		bool handled;
		switch (shot.Kind) {
			case NativeSoundKind.Explosion:
				fallback = ExplosionFallback(shot.First);
				handled = NativeAudioSystem.TryPlayExplosion(shot.EventPath, shot.X, shot.Y, shot.First, shot.Second, fallback);
				break;
			case NativeSoundKind.Material:
				handled = NativeAudioSystem.TryPlayMaterialImpact(shot.EventPath, shot.X, shot.Y, shot.First, shot.Second);
				break;
			default:
				string bankFile = NativeSoundShot.BankDirectory + shot.Bank;
				if (shot.Fallback == NativeSoundFallback.Instrument) {
					NativeAudioSystem.PlayReplicatedInstrument(bankFile, shot.EventPath, shot.X, shot.Y);
					return;
				}
				fallback = localFallback ?? MappedFallback(shot.EventPath, shot.Fallback);
				handled = shot.Intensity is { } intensity
					? NativeAudioSystem.TryPlayAtIntensity(bankFile, shot.EventPath, shot.X, shot.Y, intensity, fallback)
					: NativeAudioSystem.TryPlay(bankFile, shot.EventPath, shot.X, shot.Y, fallback);
				break;
		}
		if (!handled && fallback is { } style)
			Cosmetics.Sound(style, position);
	}

	internal static SoundStyle? MappedFallback(string path, NativeSoundFallback mode) =>
		SoundMap.ForProjectile(path) is { } style ? mode switch {
			NativeSoundFallback.ScriptMapped => style with { Volume = 0.4f, MaxInstances = 6, SoundLimitBehavior = SoundLimitBehavior.IgnoreNew },
			NativeSoundFallback.CastMapped => style with { Volume = 0.45f, MaxInstances = 8, SoundLimitBehavior = SoundLimitBehavior.IgnoreNew },
			NativeSoundFallback.None when path == "event:/player/kick" => LitePerkMovement.KickFallback,
			_ => null,
		} : null;

	internal static SoundStyle? ExplosionFallback(float radius) => radius >= 6
		? (radius > 40 ? SoundID.Item14 : SoundID.Item62) with { Volume = Math.Clamp(radius / 60f, 0.25f, 1f), MaxInstances = 6 }
		: null;
}
