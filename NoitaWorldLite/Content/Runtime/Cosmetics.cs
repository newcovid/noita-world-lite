using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Sounds, flashes of light and camera shakes of Noita's entities and explosions (MP S3): the owner plays them where it has
/// a screen, and a server also queues them for the clients around (<see cref="Multiplayer.CosmeticReplica"/>).
/// </summary>
public static class Cosmetics
{
	internal static readonly List<SoundShot> Sounds = new();
	internal static readonly List<LightShot> Lights = new();
	internal static readonly List<ShakeShot> Shakes = new();

	private static bool ValidWorld(Vector2 at) => MathF.Abs(at.X) <= 1e7f && MathF.Abs(at.Y) <= 1e7f;

	public static void Sound(SoundStyle style, Vector2 at)
	{
		if (!ValidWorld(at)) return;
		var stamp = Multiplayer.CastPredictionBridge.Birth(CastEventSite.Audio);
		if (!Main.dedServ && Multiplayer.CastPredictionBridge.Local(stamp))
			SoundEngine.PlaySound(style, at);
		if (Main.netMode == NetmodeID.Server && Sounds.Count < CosmeticBatch.MaxOthers && style.SoundPath?.StartsWith("Terraria/Sounds/", StringComparison.Ordinal) == true) {
			var shot = new SoundShot(style.SoundPath, style.Variants.ToArray(), style.Volume, style.Pitch, style.PitchVariance, (byte)Math.Clamp(style.MaxInstances, 0, 255),
				(byte)style.SoundLimitBehavior, at.X, at.Y) { Stamp = stamp };
			if (shot.Sendable) Sounds.Add(shot);
		}
	}

	public static void Light(Vector2 at, Vector3 color)
	{
		if (!ValidWorld(at) || !float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z)) return;
		var stamp = Multiplayer.CastPredictionBridge.Birth(CastEventSite.Decoration);
		if (Multiplayer.CastPredictionBridge.Local(stamp)) Lighting.AddLight(at, color);
		static uint Hundredths(float v) => (uint)Math.Clamp(MathF.Round(v * 100), 0, 255);
		if (Main.netMode == NetmodeID.Server && Lights.Count < CosmeticBatch.MaxOthers)
			Lights.Add(new(at.X, at.Y, Hundredths(color.X) | Hundredths(color.Y) << 8 | Hundredths(color.Z) << 16) { Stamp = stamp });
	}

	/// <summary>Noita's camera shake from <paramref name="at"/> (world px; Noita strength, see <see cref="CameraShake"/>).</summary>
	public static void Shake(Vector2 at, float strength)
	{
		if (!ValidWorld(at) || !(strength > 0f) || !float.IsFinite(strength))
			return;
		var stamp = Multiplayer.CastPredictionBridge.Birth(CastEventSite.Decoration);
		if (Multiplayer.CastPredictionBridge.Local(stamp)) Punch(at, strength);
		if (Main.netMode == NetmodeID.Server && Shakes.Count < CosmeticBatch.MaxOthers)
			Shakes.Add(new(at.X, at.Y, Math.Min(strength, CosmeticBatch.MaxShake)) { Stamp = stamp });
	}

	internal static void Punch(Vector2 at, float strength) => CameraShake.Add(at, strength);
}
