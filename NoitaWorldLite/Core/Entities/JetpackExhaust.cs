using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Entities;

internal struct JetpackExhaust
{
	private bool _enabled;
	private long _rainbowUntil;
	private long _reducedCountUntil;
	private int _countDivisor;

	internal void RefreshRainbow(long frame)
	{
		// game effect pass sees the emitter's enabled state before the platforming transition.
		if (_enabled) _rainbowUntil = frame + 2;
	}

	internal (bool Rainbow, int CountDivisor) Update(long frame, bool flying, double remaining, int maximum)
	{
		// Platforming stamps the count on the previously enabled emitter before changing its enabled state.
		if (_enabled && remaining < maximum * .25) {
			_countDivisor = remaining < maximum * .10 ? 4 : 3;
			_reducedCountUntil = frame + 2;
		}
		_enabled = flying;
		return (flying && frame < _rainbowUntil, frame < _reducedCountUntil ? _countDivisor : 1);
	}

	internal static uint TextureColor(PngImage texture, float x, float y)
	{
		// The native pass samples the uncentered birth position by truncation. The native pass wraps signed coordinates.
		int ix = (int)x % texture.Width, iy = (int)y % texture.Height;
		return texture.GetPixel(ix < 0 ? ix + texture.Width : ix, iy < 0 ? iy + texture.Height : iy);
	}
}
