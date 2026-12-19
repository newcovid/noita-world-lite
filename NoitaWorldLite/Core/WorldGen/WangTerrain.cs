using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// How Noita turns its world wang image into terrain (world generation). Each image pixel is a solidness (1 for a
/// material's wang colour and white, 0 for black and spawn colours, else (G + 2B)/765), a material and whether it
/// spawns. A world pixel (x, y) reads the image at u = (x + offx + 0.5)/10, v = (y + offy + 0.5)/10: the material
/// at the nearest pixel gives the warp strength (wang_noise_percent, default 1), the threshold (wang_curvature,
/// 0.5) and the sampler (wang_noise_type, 0); the point is warped by unseeded noise; below the threshold the pixel
/// is air, else the material at the warped point's nearest pixel, or the biome's ground where it has none (<see
/// cref="BiomeMaterials"/>).
/// </summary>
public sealed class WangTerrain
{
	public enum Kind : byte { Air, Ground, Material }

	/// <summary>A material's sampling: warp strength, threshold and sampler.</summary>
	public readonly record struct Params(float Amount, float Threshold, int Sampler);

	private readonly WangWorld _world;
	private readonly float[] _solid;
	private readonly ushort[] _material;
	private readonly Params[] _params;
	private readonly int _w, _h;
	private const double C = 0.1111111119389534;


	/// <param name="materialOf">The material (id, 0 none) whose wang colour a packed pixel is; air's colour gives
	/// <paramref name="air"/>.</param>
	/// <param name="spawns">Whether a packed pixel is a spawn colour of a biome (its script's and wang_scripts.csv's).</param>
	/// <param name="paramsOf">A material's sampling.</param>
	public WangTerrain(WangWorld world, Func<uint, ushort> materialOf, ushort air, Func<string, uint, bool> spawns, Func<ushort, Params> paramsOf,
		int materialCount)
	{
		_world = world;
		_w = world.Width;
		_h = world.Height;
		_solid = new float[_w * _h];
		_material = new ushort[_w * _h];
		_params = new Params[materialCount];
		for (int m = 0; m < materialCount; m++)
			_params[m] = paramsOf((ushort)m);
		const uint White = 0xFFFFFFFF;
		for (int cy = 0; cy < world.MapHeight; cy++)
			for (int cx = 0; cx < world.MapWidth; cx++) {
				if (world.At(cx, cy) is not { } r)
					continue;
				for (int y = cy * 512 / 10; y < (cy + 1) * 512 / 10 && y < _h; y++)
					for (int x = cx * 512 / 10; x < (cx + 1) * 512 / 10 && x < _w; x++) {
						int i = y * _w + x;
						uint p = world.Image[i];
						if (p >> 24 == 0 || (p & 0xFFFFFF) == 0)
							continue;
						ushort m = p == White ? (ushort)0 : materialOf(p);
						if (m == air && m != 0)
							_solid[i] = -1f;
						else if (m != 0) {
							_material[i] = m;
							_solid[i] = 1f;
						}
						else if (p != White && spawns(r.Biome, p))
							_solid[i] = 0f;
						else
							_solid[i] = ((p >> 8 & 0xFF) / 255f + 2f * (p >> 16 & 0xFF) / 255f) / 3f;
					}
			}
	}

	private int Index(int x, int y)
	{
		if ((uint)x >= (uint)_w)
			x = (x % _w + _w) % _w;
		if ((uint)y >= (uint)_h)
			y = (y % _h + _h) % _h;
		return y * _w + x;
	}

	private float S(int x, int y) => _solid[Index(x, y)];

	private ushort M(int x, int y) => _material[Index(x, y)];

	/// <summary>The material at the pixel nearest (u, v) (0 none).</summary>
	private ushort Nearest(float u, float v)
	{
		float fu = MathF.Floor(u), fv = MathF.Floor(v);
		int ix = (int)fu + (Smooth(u - fu) >= 0.5f ? 1 : 0), iy = (int)fv + (Smooth(v - fv) >= 0.5f ? 1 : 0);
		return M(ix, iy);
	}

	private static float Smooth(float f) => (3f - 2f * f) * f * f;

	/// <summary>The terrain at a Noita world pixel, and its material when <see cref="Kind.Material"/>.</summary>
	public Kind At(int x, int y, out ushort material) => At(x, y, out material, out _);

	/// <summary>As above, with the solidness the sampler gave (what the ground's material is chosen by, <see cref="BiomeMaterials.Depth"/>).</summary>
	public Kind At(int x, int y, out ushort material, out float solidness)
	{
		double X = x + _world.OffX, Y = y + _world.OffY;
		float u0 = (float)((X + 0.5) * 0.1), v0 = (float)((Y + 0.5) * 0.1);
		ushort m = Nearest(u0, v0);
		Params p = m != 0 && m < _params.Length ? _params[m] : new Params(1f, 0.5f, 0);
		float u = u0, v = v0;
		if (p.Amount > 0) {
			float iu = MathF.Floor(u0), iv = MathF.Floor(v0);
			float t = WangNoise.Simplex((float)(X * 0.13715), (float)(Y * 0.13717)) * 0.45f + 0.1f;
			v = iv + (WangNoise.Gradient((float)(Y * C), (float)(X * C)) * (((1f - t) * 0.33f + 0.111f) * p.Amount) + (v0 - iv));
			u = WangNoise.Value((float)(X * C), (float)(Y * C)) * (t * p.Amount) + (u0 - iu) + iu;
		}
		float s = p.Sampler switch { 1 => Diagonal(u, v), 2 => SameMaterial(u, v), _ => Bilinear(u, v) };
		solidness = s;
		material = 0;
		if (s < p.Threshold)
			return Kind.Air;
		material = Nearest(u, v);
		return material != 0 ? Kind.Material : Kind.Ground;
	}

	private float Bilinear(float u, float v)
	{
		float fu = MathF.Floor(u), fv = MathF.Floor(v);
		int ix = (int)fu, iy = (int)fv;
		float sx = Smooth(u - fu), sy = Smooth(v - fv);
		float s00 = S(ix, iy), s10 = S(ix + 1, iy), s01 = S(ix, iy + 1), s11 = S(ix + 1, iy + 1);
		float top = s00 + (s10 - s00) * sx;
		float bottom = s01 + (s11 - s01) * sx;
		return top + (bottom - top) * sy;
	}

	/// <summary>wang_noise_type 1: a pixel is solid where it is, or where its neighbours on the side the point is near are.</summary>
	private float Diagonal(float u, float v)
	{
		u += 0.5f;
		v += 0.5f;
		float fu = MathF.Floor(u), fv = MathF.Floor(v);
		int ix = (int)fu, iy = (int)fv;
		float fx = u - fu, fy = v - fv;
		if (S(ix, iy) > 0.5f)
			return 1;
		var (nx, ny) = fx >= fy ? (1 - fx > fy ? (ix, iy - 1) : (ix + 1, iy)) : (1 - fx > fy ? (ix - 1, iy) : (ix, iy + 1));
		if (S(nx, ny) >= 0.5f)
			return 1;
		int dx = fx >= 0.5f ? 1 : -1, dy = fy >= 0.5f ? 1 : -1;
		if (S(ix + dx, iy + dy) < 0.5f)
			return 0;
		if (S(ix + dx, iy) >= 0.5f)
			return 1;
		return S(ix, iy + dy) < 0.5f ? 0 : 1;
	}

	/// <summary>wang_noise_type 2: solid where it is, or across a corner whose two side neighbours are solid in one material.</summary>
	private float SameMaterial(float u, float v)
	{
		u += 0.5f;
		v += 0.5f;
		float fu = MathF.Floor(u), fv = MathF.Floor(v);
		int ix = (int)fu, iy = (int)fv;
		float fx = u - fu, fy = v - fv;
		if (S(ix, iy) > 0.5f)
			return 1;
		var (a, b) = fx >= fy ? (1, -1) : (-1, 1);
		if (S(ix + a, iy) >= 0.5f && S(ix, iy + b) >= 0.5f && M(ix + a, iy) == M(ix, iy + b))
			return 1;
		int c = 1 - fx >= fy ? -1 : 1;
		if (S(ix + c, iy) >= 0.5f && S(ix, iy + c) >= 0.5f && M(ix + c, iy) == M(ix, iy + c))
			return 1;
		return 0;
	}

	/// <summary>The world pixel Noita spawns a wang pixel's call at: (10X − 5 − offx, 10Y − 5 − offy).</summary>
	public (int x, int y) SpawnPoint(int px, int py) => ((int)(10.0 * px - 5 - _world.OffX), (int)(10.0 * py - 5 - _world.OffY));
}
