using System;
using NoitaWorld.Core;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Queries HighFPSSupport motion interpolation state so independent Noita visuals stay in phase at &gt;60 FPS.</summary>
internal static class RenderInterpolation
{
	private static Func<bool> _isEnabled;
	private static Func<float> _getTps;

	internal static void Install()
	{
		_isEnabled = null;
		_getTps = null;
		if (Main.dedServ)
			return;
		try {
			if (!ModLoader.TryGetMod("HighFPSSupport", out Mod fps))
				return;
			if (fps.Call("GetIsEnabledFunction") is Func<bool> isEnabled)
				_isEnabled = isEnabled;
			if (fps.Call("GetTPSFunction") is Func<float> getTps)
				_getTps = getTps;
		}
		catch {
			_isEnabled = null;
			_getTps = null;
		}
	}

	internal static void Uninstall()
	{
		_isEnabled = null;
		_getTps = null;
	}

	internal static bool Active {
		get {
			if (Main.dedServ || Main.gamePaused || Main.gameMenu || (int)Main.FrameSkipMode != 0 || _isEnabled == null)
				return false;
			try {
				return _isEnabled();
			}
			catch {
				return false;
			}
		}
	}

	internal static float Alpha => IsActiveAndAlpha(out float alpha) ? alpha : 1f;

	internal static bool IsActiveAndAlpha(out float alpha)
	{
		if (!Active) {
			alpha = 1f;
			return false;
		}
		float tps = WorldScale.TicksPerSecondF;
		if (_getTps != null) {
			try {
				float reported = _getTps();
				if (float.IsFinite(reported) && reported > 0f)
					tps = reported;
			}
			catch {
			}
		}
		alpha = Math.Clamp((float)(Main.UpdateTimeAccumulator * tps), 0f, 1f);
		return true;
	}
}
