using System;

namespace NoitaWorld.Core.Rendering;

/// <summary>Blend factors mirrored from graphics blend state without taking a host graphics dependency.</summary>
public enum LayeredBlendFactor : byte
{
	Zero,
	One,
	SourceColor,
	InverseSourceColor,
	SourceAlpha,
	InverseSourceAlpha,
	DestinationAlpha,
	InverseDestinationAlpha,
	DestinationColor,
	InverseDestinationColor,
	BlendFactor,
	InverseBlendFactor,
	SourceAlphaSaturation,
	Other,
}

/// <summary>Blend equations mirrored from graphics blend state.</summary>
public enum LayeredBlendFunc : byte
{
	Add,
	Subtract,
	ReverseSubtract,
	Min,
	Max,
	Other,
}

/// <summary>Render-target color write mask bits.</summary>
[Flags]
public enum LayeredWriteChannels : byte
{
	None = 0,
	Red = 1,
	Green = 2,
	Blue = 4,
	Alpha = 8,
	All = Red | Green | Blue | Alpha,
}

/// <summary>Color/alpha blend equations and write channels evaluated for a transparent premultiplied scene layer.</summary>
public readonly record struct LayeredBlendSpec(
	LayeredBlendFunc ColorBlendFunction,
	LayeredBlendFactor ColorSourceBlend,
	LayeredBlendFactor ColorDestinationBlend,
	LayeredBlendFunc AlphaBlendFunction,
	LayeredBlendFactor AlphaSourceBlend,
	LayeredBlendFactor AlphaDestinationBlend,
	LayeredWriteChannels ColorWriteChannels);

/// <summary>
/// Normalizes blend-state alpha equations when host or third-party draws target Lite's transparent
/// layered foreground render targets, keeping Porter-Duff composition over lower layers and sky
/// equivalent to single-target rendering on an opaque screen target.
/// </summary>
public static class LayeredForegroundBlendPolicy
{
	/// <summary>
	/// Returns <c>true</c> and produces <paramref name="normalized"/> when <paramref name="requested"/> would corrupt
	/// destination alpha on a transparent premultiplied layer target; returns <c>false</c> when the blend state
	/// already preserves layer coverage semantics or uses partial channel masks.
	/// </summary>
	public static bool TryNormalizeForTransparentLayer(in LayeredBlendSpec requested, out LayeredBlendSpec normalized)
	{
		// Only full RGBA writes represent ordinary scene draws; never alter alpha-only or color-only masks.
		if ((requested.ColorWriteChannels & LayeredWriteChannels.All) != LayeredWriteChannels.All) {
			normalized = requested;
			return false;
		}

		// Additive and subtractive blends preserve destination RGB with factor 1, so they must leave
		// layer coverage (destination alpha) unchanged: A_out = 0 * A_src + 1 * A_dst = A_dst.
		if (requested.ColorDestinationBlend == LayeredBlendFactor.One &&
			requested.ColorSourceBlend != LayeredBlendFactor.Zero &&
			requested.ColorBlendFunction is LayeredBlendFunc.Add or LayeredBlendFunc.ReverseSubtract) {
			if (requested.AlphaBlendFunction == LayeredBlendFunc.Add &&
				requested.AlphaSourceBlend == LayeredBlendFactor.Zero &&
				requested.AlphaDestinationBlend == LayeredBlendFactor.One) {
				normalized = requested;
				return false;
			}
			normalized = requested with {
				AlphaBlendFunction = LayeredBlendFunc.Add,
				AlphaSourceBlend = LayeredBlendFactor.Zero,
				AlphaDestinationBlend = LayeredBlendFactor.One,
			};
			return true;
		}

		// Straight-alpha ("NonPremultiplied") source-over writes premultiplied RGB: C_src * A_src + C_dst * (1 - A_src).
		// On a transparent layer, its Porter-Duff coverage is A_src + A_dst * (1 - A_src), not A_src^2 + A_dst * (1 - A_src)
		// (default NonPremultiplied) and not A_src (default-constructed unconfigured BlendState).
		if (requested.ColorBlendFunction == LayeredBlendFunc.Add &&
			requested.ColorSourceBlend == LayeredBlendFactor.SourceAlpha &&
			requested.ColorDestinationBlend == LayeredBlendFactor.InverseSourceAlpha &&
			requested.AlphaBlendFunction == LayeredBlendFunc.Add &&
			((requested.AlphaSourceBlend == LayeredBlendFactor.SourceAlpha &&
				requested.AlphaDestinationBlend == LayeredBlendFactor.InverseSourceAlpha) ||
			(requested.AlphaSourceBlend == LayeredBlendFactor.One &&
				requested.AlphaDestinationBlend == LayeredBlendFactor.Zero))) {
			normalized = requested with {
				AlphaBlendFunction = LayeredBlendFunc.Add,
				AlphaSourceBlend = LayeredBlendFactor.One,
				AlphaDestinationBlend = LayeredBlendFactor.InverseSourceAlpha,
			};
			return true;
		}

		normalized = requested;
		return false;
	}
}
