using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's stains on cells (the liquid cell's stain pass): a moving liquid, powder or static-material cell whose
/// material has liquid_stains recolours one neighbour on a roll, and a converter's clean_stains / stain_frozen
/// reset or frost the colours in its ring. A cell keeps two colours, the one it was made with and the one it shows;
/// stains change only the second. Colours are packed with alpha in the top byte; the other three channels are mixed
/// alike, so their order does not matter.
/// </summary>
public static class CellStains
{
	/// <summary>
	/// The stain pass's rolls from the worker's generator (15-bit draws): it goes on when the first draw's low 7 bits are
	/// 0x5f or more (33 in 128), then picks the neighbour by the second draw % 3: 0 left, 1 right, 2 below.
	/// </summary>
	public static bool Goes(int draw) => (draw & 0x7F) >= 0x5F;

	public static (int dx, int dy) Neighbour(int draw) => (draw % 3) switch { 0 => (-1, 0), 1 => (1, 0), _ => (0, 1) };

	/// <summary>
	/// Noita's colour mix: each channel (int)(a × t) + (int)(b × (1 − t)) in floats, wrapping in a byte, alpha from
	/// <paramref name="b"/> (every caller here keeps it).
	/// </summary>
	public static uint Mix(uint a, uint b, float t)
	{
		if (a == b)
			return a;
		float u = 1f - t;
		uint c = 0;
		for (int s = 0; s < 24; s += 8)
			c |= (uint)(byte)((int)((a >> s & 0xFF) * t) + (int)((b >> s & 0xFF) * u)) << s;
		return c | b & 0xFF000000;
	}

	/// <summary>The three colour channels times <paramref name="k"/>, through Noita's float colour (÷ 255, × k, × 255, truncated).</summary>
	public static uint Scale(uint c, float k)
	{
		uint r = 0;
		for (int s = 0; s < 32; s += 8) {
			float f = (c >> s & 0xFF) / 255f;
			if (s < 24)
				f *= k;
			r |= (uint)((int)(f * 255f) & 0xFF) << s;
		}
		return r;
	}

	/// <summary>
	/// A neighbour's next colour under a liquid with liquid_stains <paramref name="kind"/>, from its colour as made and as
	/// shown; <paramref name="stain"/> is the liquid's liquid_stains_custom_color or else its own shown colour. Bit 1 darkens
	/// it towards 0.7 of its colour as made (a tenth of the way), bit 2 moves it a fifth of the way to the stain, bit 4 a
	/// fifth of the way to halfway between the stain and its colour as made; in that order, each from the last.
	/// </summary>
	public static uint Next(int kind, uint stain, uint made, uint shown)
	{
		if ((kind & 1) != 0) {
			uint dark = Scale(made, 0.7f);
			if (shown != dark)
				shown = Mix(dark, shown, 0.1f);
		}
		if ((kind & 2) != 0)
			shown = Mix(stain, shown, 0.2f);
		if ((kind & 4) != 0) {
			uint half = Mix(stain, made, 0.5f);
			if (shown != half)
				shown = Mix(half, shown, 0.2f);
		}
		return shown;
	}

	/// <summary>
	/// stain_frozen (MagicConvertMaterialComponent): the shown colour moves towards its frosted look by <paramref
	/// name="near"/> (1 − ring radius / radius), every channel and alpha, in Noita's float colour. The frosted look is
	/// <see cref="Frosted"/> of the frost image's pixel at the cell.
	/// </summary>
	public static uint Frost(uint shown, uint frost, float near)
	{
		uint b = Frosted(frost, shown), r = 0;
		for (int s = 0; s < 32; s += 8) {
			float a = (shown >> s & 0xFF) / 255f, f = (b >> s & 0xFF) / 255f;
			r |= (uint)((int)(((f - a) * near + a) * 255f) & 0xFF) << s;
		}
		return r;
	}

	/// <summary>
	/// The frost image's pixel <paramref name="frost"/> over colour <paramref name="shown"/>: each channel a × 0.5 −
	/// (a − c) × (0.5 − f) with a the colour's alpha, alpha a + 0.5 − a × 0.5, each held to [0, 1]; then the first
	/// channel × 0.85 and the second and third 0.15 of the way to 0.5 and 1 (a cold blue).
	/// </summary>
	public static uint Frosted(uint frost, uint shown)
	{
		float a = (shown >> 24) / 255f, half = a * 0.5f;
		float V(int s) => Clamp01(half - (a - (shown >> s & 0xFF) / 255f) * (0.5f - (frost >> s & 0xFF) / 255f));
		float v0 = V(0), v1 = V(8), v2 = V(16), v3 = Clamp01(a + 0.5f - half);
		v0 = (0f - v0) * 0.15f + v0;
		v1 = (0.5f - v1) * 0.15f + v1;
		v2 = (1f - v2) * 0.15f + v2;
		return (uint)((int)(v0 * 255f) & 0xFF) | (uint)((int)(v1 * 255f) & 0xFF) << 8 | (uint)((int)(v2 * 255f) & 0xFF) << 16 |
			(uint)((int)(v3 * 255f) & 0xFF) << 24;
	}

	private static float Clamp01(float v) => v < 1f ? v <= 0f ? 0f : v : 1f;

	/// <summary>
	/// An explosion's scorch on a colour: when its brightest channel is 19 or more, each channel × (1 − <paramref
	/// name="v"/>), truncated and kept at 19 or more; alpha kept. Darker colours stay as they are.
	/// </summary>
	public static uint Scorch(uint c, float v)
	{
		uint r = c & 0xFF, g = c >> 8 & 0xFF, b = c >> 16 & 0xFF;
		if (Math.Max(r, Math.Max(g, b)) < 19)
			return c;
		float k = 1f - v;
		uint Ch(uint x) => Math.Max(19u, (uint)(x * k));
		return Ch(r) | Ch(g) << 8 | Ch(b) << 16 | c & 0xFF000000;
	}

	/// <summary>
	/// The explosions' scorch strength per degree (made once a session from the explosion generator): U(0, 1) × 0.5 +
	/// (sin(i / 90) + 1) × 0.25. Standalone grid calls use this fixed table.
	/// </summary>
	public static readonly float[] ScorchTable = MakeScorchTable(0x5C0C4);

	private static float[] MakeScorchTable(uint seed) => MakeScorchTable(ref seed);

	internal static float[] MakeScorchTable(ref uint state)
	{
		var t = new float[360];
		for (int i = 0; i < t.Length; i++) {
			double sin = Math.Sin((float)i / 90f);
			t[i] = Entities.NoitaRandom.EngineUnit(ref state) * 0.5f + ((float)sin + 1f) * 0.25f;
		}
		return t;
	}

	/// <summary>
	/// How much a cell is scorched (the explosion's hole loop): (U(0, 1) × 0.2 + 0.5) × the table at its sector plus
	/// the blast's offset × f², f = 1 − (d² − its ray's reach²) / (outer² − radius²) held to [0, 1]. <paramref
	/// name="draw"/> is the generator's 15-bit draw.
	/// </summary>
	public static float ScorchAmount(int draw, int sector, int offset, float d2, float reach2, float r2, float outer2, float[] table = null)
	{
		float f = Clamp01(1f - (d2 - reach2) * (1f / (outer2 - r2)));
		int k = sector + offset;
		if (k > 359)
			k -= 360;
		k = Math.Clamp(k, 0, 359);
		float weight = (table ?? ScorchTable)[k] * (f * f);
		return (draw / NoitaRandom.LcgScale * 0.19999999f + 0.5f) * weight;
	}
}
