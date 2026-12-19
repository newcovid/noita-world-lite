using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Replays one short, stationary aperture without a client entity or an exploration write.</summary>
internal static class FogApertureReplica
{
	private const int MaxApertures = 64;
	private readonly record struct Pending(string File, string Animation, Vector2 Position, float Rotation,
		Vector2 Scale, float Alpha, uint Tick, ushort Lifetime);
	private readonly record struct Active(SpriteDef Sprite, RectAnimation Animation, byte[] Frames, Vector2 Position,
		float Rotation, Vector2 Scale, float Alpha, uint Tick, int Age)
	{
		internal long AgeNow => Age + (long)unchecked(Main.GameUpdateCount - Tick);
	}
	private static readonly List<Pending> Queued = new();
	private static readonly List<Active> Live = new();

	internal static void Record(SpriteDef sprite, RectAnimation animation, Vector2 position, float rotation, Vector2 scale, float alpha)
	{
		if (Main.netMode != NetmodeID.Server || Queued.Count >= MaxApertures || sprite == null ||
			Math.Abs(position.X) is not (<= 1e7f) || Math.Abs(position.Y) is not (<= 1e7f) ||
			Math.Abs(rotation) is not (<= 1e4f) ||
			Math.Abs(scale.X) is not (> 0f and <= SpriteShot.MaxFogApertureScale) ||
			Math.Abs(scale.Y) is not (> 0f and <= SpriteShot.MaxFogApertureScale) || alpha is not (> 0f and <= 1f) ||
			Timeline(animation) is not { } frames)
			return;
		Queued.Add(new(sprite.File, animation.Name, position, rotation, scale, alpha, Main.GameUpdateCount, (ushort)frames.Length));
	}

	internal static void Collect(CosmeticBatch batch)
	{
		if (Queued.Count == 0)
			return;
		long sentAt = Environment.TickCount64;
		foreach (Pending aperture in Queued) {
			uint age = unchecked(batch.Tick - aperture.Tick);
			if (age < aperture.Lifetime)
				batch.Sprites.Add(SpriteShot.FogAperture(aperture.File, aperture.Animation, aperture.Position.X, aperture.Position.Y,
					aperture.Rotation, aperture.Scale.X, aperture.Scale.Y, aperture.Alpha, (ushort)age, aperture.Lifetime, sentAt));
		}
		Queued.Clear();
	}

	internal static void Receive(SpriteShot shot, long sentAt)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Live.Count >= MaxApertures)
			return;
		int age = shot.FogApertureAge(WorldReplication.EstimatedAge(sentAt));
		if (age >= shot.Lifetime || SpriteDef.Load(NoitaRuntime.Vfs, shot.Sprite) is not { } sprite ||
			!sprite.Animations.TryGetValue(shot.Animation, out var animation) ||
			Timeline(animation) is not { } frames || frames.Length != shot.Lifetime)
			return;
		_ = NoitaRuntime.Texture1x(sprite.ImageFile);
		Live.Add(new(sprite, animation, frames, new(shot.X, shot.Y), shot.Rotation, new(shot.ScaleX, shot.ScaleY),
			shot.Rgba[3], Main.GameUpdateCount, age));
	}

	internal static void Update() => Live.RemoveAll(static a => a.AgeNow >= a.Frames.Length);

	internal static void Draw()
	{
		if (!ScenePostEffects.CapturesFog)
			return;
		foreach (Active aperture in Live) {
			long age = aperture.AgeNow;
			if (age >= aperture.Frames.Length)
				continue;
			Vector2 scale = aperture.Scale;
			float rotation = aperture.Rotation;
			bool flip = scale.Y < 0f;
			if (flip) {
				scale.Y = -scale.Y;
				rotation += MathF.PI;
			}
			NoitaLocalLights.SubmitFogAperture(aperture.Sprite, aperture.Animation, aperture.Frames[(int)age],
				aperture.Position, rotation, scale, Color.White * aperture.Alpha, flip, float.NaN, float.NaN, aperture.Alpha);
		}
	}

	internal static void Clear()
	{
		Queued.Clear();
		Live.Clear();
	}

	// Match SpriteBehaviour's fractional frame accumulator, including repeated early frames and its exact finish tick.
	private static byte[] Timeline(RectAnimation animation)
	{
		if (animation == null || animation.Loop || animation.NextAnimation.Length != 0 || !float.IsFinite(animation.FrameWait) ||
			animation.FrameCount is < 1 or > SpriteShot.MaxFogApertureFrames ||
			animation.FrameWidth <= 0 || animation.FrameHeight <= 0)
			return null;
		Span<byte> frames = stackalloc byte[SpriteShot.MaxFogApertureFrames];
		float wait = Math.Max(NoitaScale.Dt, animation.FrameWait), timer = 0f;
		int frame = 0;
		for (int i = 0; i < frames.Length; i++) {
			frames[i] = (byte)frame;
			timer += NoitaScale.Dt;
			while (timer >= wait) {
				timer -= wait;
				if (++frame >= animation.FrameCount)
					return frames[..(i + 1)].ToArray();
			}
		}
		return null;
	}
}
