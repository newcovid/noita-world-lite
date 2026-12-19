using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

public sealed partial class SpriteBehaviour
{
	private bool _frameSoundPending;

	private void PublishFrameSound(int previousFrame)
	{
		bool entered = _frameSoundPending || _frame != previousFrame;
		_frameSoundPending = false;
		bool local = Main.netMode == NetmodeID.SinglePlayer;
		if (!entered || _anim is not { Events.Count: > 0 } || !HasRegisteredOwner || !NativeAudioSystem.CanPublish ||
			(!local && Main.netMode != NetmodeID.Server && !World.IsPrivateCast))
			return;

		float distanceSquared = 0;
		if (local) {
			Vector2 camera = NoitaScale.FromWorld(Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f);
			distanceSquared = Vector2.DistanceSquared(camera, new(Entity.X, Entity.Y));
		}

		bool? visible = null;
		foreach (SpriteFrameEvent frameEvent in _anim.Events) {
			if (frameEvent.Frame != _frame || frameEvent.OnFinished || frameEvent.CheckPhysicsMaterial ||
				(local && !(distanceSquared <= frameEvent.MaxDistance * frameEvent.MaxDistance)))
				continue;

			// Each eligible named listener invokes the whole source's root resolver.
			foreach (NoitaComponent listener in Entity.ComponentsOf("AudioComponent")) {
				bool visibleOnly = listener.B("play_only_if_visible");
				if (local) {
					if (!visibleOnly || (visible ??= ScenePostEffects.IsAudioSourceVisible(NoitaScale.ToWorld(Entity))))
						World.PlayEntitySound(Entity, frameEvent.Name);
				}
				else {
					float radius = MathF.Abs(frameEvent.MaxDistance);
					foreach (var (_, bank, path) in EntityWorld.EntitySoundLayers(Entity, frameEvent.Name))
						NativeSoundReplica.TryQueueEvent(bank, path, Entity.X, Entity.Y, visibleOnly: visibleOnly, cameraRadius: radius);
				}
			}
		}
	}
}
