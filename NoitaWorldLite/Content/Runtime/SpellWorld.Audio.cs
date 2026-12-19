using System;
using System.Collections.Generic;
using System.Globalization;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria.Audio;
using Terraria.ID;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private uint _lightBlinkRandom = unchecked((uint)Main.worldID);
	internal float RollLightBlink() => LightBlinkHistory.Roll(ref _lightBlinkRandom);

	public override void PlaySound(string bankFile, string eventPath, float x, float y)
	{
		if (string.IsNullOrEmpty(eventPath))
			return;
		if (SoundMap.ForProjectile(eventPath) is { } s) {
			SoundStyle fallback = s with { Volume = 0.4f, MaxInstances = 6, SoundLimitBehavior = SoundLimitBehavior.IgnoreNew };
			if (!NativeAudioSystem.TryPlay(bankFile, eventPath, x, y, fallback, NativeSoundFallback.ScriptMapped))
				Cosmetics.Sound(fallback, NoitaScale.ToWorld(x, y));
		}
	}

	public override void PlayEntitySound(NoitaEntity entity, string cue)
	{
		if (NativeAudioSystem.CanPublish)
			base.PlayEntitySound(entity, cue);
		else if (entity != null)
			PlaySound(null, cue, entity.X, entity.Y);
	}

	// The hosted rock publishes this loop after the predicted rock can already have retired.
	private static bool HostedPebbleLoop(AudioLoopComponent component) =>
		component.Entity.FilePath == "data/entities/projectiles/deck/pebble_player_physics.xml" &&
		component.S("event_name") == "animals/pebble/movement_loop";

	internal override void PresentAudioLoop(AudioLoopComponent component)
	{
		if (Main.netMode == NetmodeID.Server)
			NativeLoopReplica.Observe(component);
		else if (IsPrivateCast) {
			if (!HostedPebbleLoop(component))
				NativeLoopReplica.PresentLocal(component);
		}
		else
			NativeAudioSystem.PresentLoop(component);
	}

	internal override void StopAudioLoop(AudioLoopComponent component, long frame)
	{
		if (Main.netMode == NetmodeID.Server)
			NativeLoopReplica.Forget(component, frame);
		else if (IsPrivateCast) {
			if (!HostedPebbleLoop(component)) {
				// The audio worker is serviced on the host clock. Retain the private loop's remaining frames.
				long playbackFrame = TWorld.Instance?.Frame ?? Main.GameUpdateCount;
				NativeLoopReplica.StopLocal(component, playbackFrame + Math.Max(0, frame - Frame));
			}
		}
		else
			NativeAudioSystem.StopLoop(component, frame);
	}

	protected override void PlayComponentSound(NoitaComponent component, string bank, string eventPath) =>
		NativeAudioSystem.TryPlayComponent(component, bank, eventPath);

	private sealed class VoiceStarts
	{
		internal uint Frame;
		internal readonly List<float> Distances = new();
	}

	private readonly Dictionary<Guid, VoiceStarts> _voiceStarts = new();
	private long _bounceSoundFrame = long.MinValue;
	private int _bounceSounds;
	private readonly Dictionary<string, (long Frame, Vector2 Position)> _materialSounds = new(StringComparer.Ordinal);
	private float? _materialSoundCooldown;
	internal uint? AmbienceSkyQuerySeed { get; private set; }

	private protected void PrepareAmbienceSkyQueries() =>
		AmbienceSkyQuerySeed = AmbienceSkyQueries.Capture(ref EngineRandomState);

	internal override void StartAudioLoop(AudioLoopComponent component) =>
		AccountVoiceStart(component.S("event_name"), component.Entity);

	internal void AccountVoiceStart(string path, NoitaEntity source) =>
		AccountVoiceStart(path, new Vector2(source.X, source.Y));

	internal void AccountVoiceStart(string path, Vector2 position)
	{
		if (Main.netMode != NetmodeID.SinglePlayer || Authority.Role() != PeerRole.SinglePlayer ||
			path.Length == 0 || NoitaRuntime.AudioEvents is not { } events)
			return;
		string eventPath = path.StartsWith("event:/", StringComparison.Ordinal) ? path : "event:/" + path;
		if (!events.TryGetVoice(eventPath, out Guid eventId, out bool limitsVoices))
			return;
		if (limitsVoices) {
			if (!_voiceStarts.TryGetValue(eventId, out var starts))
				_voiceStarts.Add(eventId, starts = new VoiceStarts());
			uint frame = Main.GameUpdateCount;
			if (frame != starts.Frame) {
				starts.Frame = frame;
				starts.Distances.Clear();
			}
			Vector2 listener = NoitaScale.FromWorld(Main.LocalPlayer.Center);
			float distance = Vector2.Distance(listener, position);
			foreach (float previous in starts.Distances)
				if (MathF.Abs(previous - distance) < 50f)
					return;
			starts.Distances.Add(distance);
		}
		// The native pass consumes pitch and volume rolls even for an installed event with unity ranges.
		RollEngine15();
		RollEngine15();
	}

	internal void PlayProjectileBounce(NoitaEntity projectile, float intensity)
	{
		// The native projectile update allows ten bounce requests per frame, including unresolved events.
		if (_bounceSoundFrame != Frame) {
			_bounceSoundFrame = Frame;
			_bounceSounds = 0;
		}
		if (_bounceSounds >= 10)
			return;
		_bounceSounds++;
		foreach (NoitaComponent component in projectile.ComponentsOf("AudioComponent")) {
			string bank = component.S("file"), root = component.S("event_root");
			if (bank.Length == 0 || root.Length == 0) continue;
			string cue = root + "/bounce";
			AccountVoiceStart(cue, projectile);
			NativeAudioSystem.TryPlayComponent(component, bank, cue, intensity: intensity);
		}
	}

	internal void PlayProjectileMaterial(Vector2 contact, Vector2 outwardNormal, bool bounced, Body struckBody)
	{
		if (NoitaRuntime.MaterialAudio is not { } relations)
			return;
		MaterialDef wall = ProjectileContactMaterial(contact, outwardNormal, struckBody);
		if (wall == null)
			return;
		string category = wall.S("audio_physics_material_wall");
		if (category.Length == 0)
			category = wall.S("audio_physics_material_solid");
		PlayMaterialCollision(relations, category, NoitaScale.FromWorld(contact), bounced ? .5f : 1f, .1f, accountVoice: true);
	}

	private MaterialDef ProjectileContactMaterial(Vector2 contact, Vector2 outwardNormal, Body struckBody)
	{
		// Noita samples two material pixels into the obstacle. The Terraria ray's normal faces out of it.
		Vector2 inside = contact - outwardNormal * (2 * NoitaScale.Px);
		if (IsPrivateCast && struckBody != null && OwnerBodies.Current is { } bodies && MatterSystem.Rules is { } rules) {
			MaterialDef MaterialAt(Vector2 point)
			{
				ushort material = bodies.KnownMaterialOnBody(struckBody, point);
				return material != 0 ? rules.Defs[material] : AudioMaterialAt(point);
			}
			return MaterialAt(inside) ?? MaterialAt(contact);
		}
		return AudioMaterialAt(inside) ?? AudioMaterialAt(contact);
	}

	private protected void PlayMaterialCollision(MaterialAudioRelations relations, string category, Vector2 pos, float intensity, float size,
		bool accountVoice = false)
	{
		if (relations.Between(category, category) is not { } cue)
			return;
		float cooldown = _materialSoundCooldown ??= ReadMaterialAudioSetting("AUDIO_COLLISION_COOLDOWN_SECONDS", .32f);
		if (_materialSounds.TryGetValue(category, out var previous) && (Frame - previous.Frame) * (double)NoitaScale.Dt < cooldown &&
			Vector2.DistanceSquared(pos, previous.Position) < 64 * 64)
			return;
		_materialSounds[category] = (Frame, pos);
		if (accountVoice) AccountVoiceStart(cue, pos);
		NativeAudioSystem.TryPlayMaterialImpact(cue, pos.X, pos.Y, intensity, size);
	}

	private protected static float ReadMaterialAudioSetting(string key, float fallback) =>
		float.TryParse(NoitaApi.MagicNumber(NoitaRuntime.Vfs, key), NumberStyles.Float, CultureInfo.InvariantCulture,
			out float value) && float.IsFinite(value) && value >= 0 ? value : fallback;

	private protected static MaterialDef AudioMaterialAt(Vector2 world)
	{
		if (MatterSystem.Rules is not { } rules)
			return null;
		int x = (int)MathF.Floor(world.X / NoitaScale.Px), y = (int)MathF.Floor(world.Y / NoitaScale.Px);
		ushort material;
		if ((!TerrainPrediction.Simulating && BodyCells.TryCell(x, y, out _, out material)) || (material = MatterSystem.World?.Get(x, y) ?? 0) != 0)
			return rules.Defs[material];
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx, ty, 2) || !TileRay.SolidPixelAt(world))
			return null;
		if (TerrainPrediction.Simulating && TerrainPrediction.TryRead(tx, ty, out var changed))
			return changed.HasTile && changed.Material < rules.Defs.Count ? rules.Defs[changed.Material] : null;
		ushort tile = Main.tile[tx, ty].TileType;
		if (NoitaTileKinds.IsNoitaTile(tile))
			material = NoitaTileData.MaterialAt(tx, ty);
		else if ((material = CrystallizedAppearance.MaterialOf(tx, ty, tile)) == 0 && MatterSystem.MaterialNameOfType(tile) is { } name)
			material = rules.Id(name);
		return rules.Defs[material];
	}
}
