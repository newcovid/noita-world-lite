using System;
using System.Numerics;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Noita's camera shake state: raw strength is distance-attenuated outside the camera view and latched to the
/// maximum; each tick above 0.01 samples Y then X uniformly in [−s, s] and decays s by 0.9; when applied to the
/// camera center, the raw offset is scaled into Noita world px by (internal_size_w / VIRTUAL_RESOLUTION_X) × 0.2163
/// × 0.5 × screenshake_intensity (defaults 1280 / 427 × 0.2163 × 0.5 × 0.7 ≈ 0.22694 Noita px, negated), then
/// converted to host world px.
/// </summary>
public struct CameraShakeState
{
	public const float Cutoff = 0.01f;
	public const float Decay = 0.9f;
	// Native defaults: width 1280, factor 0.7, VIRTUAL_RESOLUTION_X = 427.
	public const float NativeInternalWidth = 1280f;
	public const float NativeVirtualResolutionX = 427f;
	public const float NativeDisplayFactor = 0.2163f;
	public const float NativeHalfFactor = 0.5f;
	public const float DefaultIntensity = 0.7f;

	public static float NoitaPixelScale(float intensity = DefaultIntensity) =>
		(NativeInternalWidth / NativeVirtualResolutionX) * NativeDisplayFactor * NativeHalfFactor * intensity;

	public static float WorldPixelScale(float intensity = DefaultIntensity) =>
		NoitaPixelScale(intensity) * WorldScale.WorldPixelsPerNoitaPixel;

	public float Strength { get; private set; }
	public bool Active => Strength > Cutoff;
	public Vector2 RawOffset { get; private set; }
	public Vector2 WorldOffset { get; private set; }

	/// <summary>distance-attenuates a shake in host world coordinates and keeps the stronger value.</summary>
	public void Add(Vector2 at, float strength, Vector2 viewTopLeft, Vector2 viewSize)
	{
		if (!float.IsFinite(strength) || strength <= 0f || strength < Strength ||
			!float.IsFinite(at.X) || !float.IsFinite(at.Y))
			return;
		bool outside = at.X < viewTopLeft.X || at.X >= viewTopLeft.X + viewSize.X ||
			at.Y < viewTopLeft.Y || at.Y >= viewTopLeft.Y + viewSize.Y;
		if (outside && viewSize.X > 0f && viewSize.Y > 0f) {
			float w = viewSize.X / WorldScale.WorldPixelsPerNoitaPixel, half = w * 0.5f;
			Vector2 d = (at - (viewTopLeft + viewSize * 0.5f)) / WorldScale.WorldPixelsPerNoitaPixel;
			float span = w * 2f;
			float f = Math.Clamp((d.LengthSquared() - half * half) / (span * span), 0f, 1f);
			strength -= f * f * strength;
		}
		Strength = MathF.Max(Strength, strength);
	}

	/// <summary>The native pass and: consumes Y before X when active, updates offsets, and decays.</summary>
	public void Step(Func<float> nextUnit, float intensity = DefaultIntensity)
	{
		if (!Active) {
			Clear();
			return;
		}
		float y = nextUnit(), x = nextUnit();
		Step(y, x, intensity);
	}

	/// <summary>Allocation-free tick step when the caller already drew Y then X from the active RNG stream.</summary>
	public void Step(float yUnit, float xUnit, float intensity = DefaultIntensity)
	{
		if (!Active) {
			Clear();
			return;
		}
		float range = Strength + Strength;
		float rawX = xUnit * range - Strength;
		float rawY = yUnit * range - Strength;
		RawOffset = new(rawX, rawY);
		float scale = -WorldPixelScale(intensity);
		WorldOffset = new(rawX * scale, rawY * scale);
		Strength *= Decay;
	}

	public void Clear()
	{
		Strength = 0f;
		RawOffset = Vector2.Zero;
		WorldOffset = Vector2.Zero;
	}
}
