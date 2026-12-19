using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// The noise Noita warps its wang map with (world generation): no seed, so the same in every world. Simplex noise
/// is Stefan Gustavson's 2D simplex (public domain) on Ken Perlin's reference permutation; gradient and value noise
/// index the permutation table of Sean Barrett's stb_perlin.h (public domain), the corners mixed with a quintic
/// fade, along y and then x. All in float, as Noita computes them.
/// </summary>
public static class WangNoise
{
	private static readonly byte[] Perlin = Twice(new byte[] {
		151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225, 140, 36, 103, 30, 69, 142, 8, 99, 37, 240,
		21, 10, 23, 190, 6, 148, 247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32, 57, 177, 33, 88,
		237, 149, 56, 87, 174, 20, 125, 136, 171, 168, 68, 175, 74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83,
		111, 229, 122, 60, 211, 133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54, 65, 25, 63, 161, 1, 216,
		80, 73, 209, 76, 132, 187, 208, 89, 18, 169, 200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186,
		3, 64, 52, 217, 226, 250, 124, 123, 5, 202, 38, 147, 118, 126, 255, 82, 85, 212, 207, 206, 59, 227, 47, 16, 58,
		17, 182, 189, 28, 42, 223, 183, 170, 213, 119, 248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9,
		129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232, 178, 185, 112, 104, 218, 246, 97, 228, 251, 34, 242, 193,
		238, 210, 144, 12, 191, 179, 162, 241, 81, 51, 145, 235, 249, 14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157,
		184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93, 222, 114, 67, 29, 24, 72, 243, 141, 128,
		195, 78, 66, 215, 61, 156, 180,
	});

	private static readonly byte[] Stb = Twice(new byte[] {
		23, 125, 161, 52, 103, 117, 70, 37, 247, 101, 203, 169, 124, 126, 44, 123, 152, 238, 145, 45, 171, 114, 253,
		10, 192, 136, 4, 157, 249, 30, 35, 72, 175, 63, 77, 90, 181, 16, 96, 111, 133, 104, 75, 162, 93, 56, 66, 240,
		8, 50, 84, 229, 49, 210, 173, 239, 141, 1, 87, 18, 2, 198, 143, 57, 225, 160, 58, 217, 168, 206, 245, 204,
		199, 6, 73, 60, 20, 230, 211, 233, 94, 200, 88, 9, 74, 155, 33, 15, 219, 130, 226, 202, 83, 236, 42, 172,
		165, 218, 55, 222, 46, 107, 98, 154, 109, 67, 196, 178, 127, 158, 13, 243, 65, 79, 166, 248, 25, 224, 115,
		80, 68, 51, 184, 128, 232, 208, 151, 122, 26, 212, 105, 43, 179, 213, 235, 148, 146, 89, 14, 195, 28, 78,
		112, 76, 250, 47, 24, 251, 140, 108, 186, 190, 228, 170, 183, 139, 39, 188, 244, 246, 132, 48, 119, 144, 180,
		138, 134, 193, 82, 182, 120, 121, 86, 220, 209, 3, 91, 241, 149, 85, 205, 150, 113, 216, 31, 100, 41, 164,
		177, 214, 153, 231, 38, 71, 185, 174, 97, 201, 29, 95, 7, 92, 54, 254, 191, 118, 34, 221, 131, 11, 163, 99,
		234, 81, 227, 147, 156, 176, 17, 142, 69, 12, 110, 62, 27, 255, 0, 194, 59, 116, 242, 252, 19, 21, 187, 53,
		207, 129, 64, 135, 61, 40, 167, 237, 102, 223, 106, 159, 197, 189, 215, 137, 36, 32, 22, 5,
	});

	private static byte[] Twice(byte[] p)
	{
		var t = new byte[512];
		p.CopyTo(t, 0);
		p.CopyTo(t, 256);
		return t;
	}

	private static int FastFloor(float x) => x > 0 ? (int)x : (int)x - 1;

	private static float Grad2(int hash, float x, float y)
	{
		int h = hash & 7;
		float u = h < 4 ? x : y, v = h < 4 ? y : x;
		return ((h & 1) != 0 ? -u : u) + ((h & 2) != 0 ? -2f * v : 2f * v);
	}

	/// <summary>2D simplex noise, about [−1, 1].</summary>
	public static float Simplex(float x, float y)
	{
		const float F2 = 0.366025403f, G2 = 0.211324865f;
		float s = (x + y) * F2;
		float xs = x + s, ys = y + s;
		int i = FastFloor(xs), j = FastFloor(ys);
		float t = (i + j) * G2;
		float x0 = x - (i - t), y0 = y - (j - t);
		int i1, j1;
		if (x0 > y0) { i1 = 1; j1 = 0; } else { i1 = 0; j1 = 1; }
		float x1 = x0 - i1 + G2, y1 = y0 - j1 + G2;
		float x2 = x0 - 1f + 2f * G2, y2 = y0 - 1f + 2f * G2;
		int ii = i & 0xff, jj = j & 0xff;
		float n0, n1, n2;
		float t0 = 0.5f - x0 * x0 - y0 * y0;
		if (t0 < 0f) n0 = 0f; else { t0 *= t0; n0 = t0 * t0 * Grad2(Perlin[ii + Perlin[jj]], x0, y0); }
		float t1 = 0.5f - x1 * x1 - y1 * y1;
		if (t1 < 0f) n1 = 0f; else { t1 *= t1; n1 = t1 * t1 * Grad2(Perlin[ii + i1 + Perlin[jj + j1]], x1, y1); }
		float t2 = 0.5f - x2 * x2 - y2 * y2;
		if (t2 < 0f) n2 = 0f; else { t2 *= t2; n2 = t2 * t2 * Grad2(Perlin[ii + 1 + Perlin[jj + 1]], x2, y2); }
		return 40f * (n0 + n1 + n2);
	}

	private static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

	private static float Lerp(float a, float b, float t) => a + (b - a) * t;

	private static int Hash(int i, int j) => Stb[Stb[i & 255] + (j & 255)];

	private static readonly (float x, float y)[] Gradients = { (-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1) };

	private static float Dot(int i, int j, float x, float y)
	{
		var (gx, gy) = Gradients[Hash(i, j) & 7];
		return gx * x + gy * y;
	}

	/// <summary>2D gradient noise on stb's table (no scale).</summary>
	public static float Gradient(float x, float y)
	{
		int i = (int)MathF.Floor(x), j = (int)MathF.Floor(y);
		float fx = x - i, fy = y - j, u = Fade(fx), v = Fade(fy);
		float left = Lerp(Dot(i, j, fx, fy), Dot(i, j + 1, fx, fy - 1f), v);
		float right = Lerp(Dot(i + 1, j, fx - 1f, fy), Dot(i + 1, j + 1, fx - 1f, fy - 1f), v);
		return Lerp(left, right, u);
	}

	/// <summary>2D value noise on stb's table, in [−1, 1].</summary>
	public static float Value(float x, float y)
	{
		int i = (int)MathF.Floor(x), j = (int)MathF.Floor(y);
		float fx = x - i, fy = y - j, u = Fade(fx), v = Fade(fy);
		float left = Lerp(Hash(i, j) / 255f, Hash(i, j + 1) / 255f, v);
		float right = Lerp(Hash(i + 1, j) / 255f, Hash(i + 1, j + 1) / 255f, v);
		return (Lerp(left, right, u) - 0.5f) * 2f;
	}

	// ---- in double: the ground materials' and the biome edges' noise ---------------------------------------------------

	private static readonly (sbyte x, sbyte y)[] Grad3 = { (1, 1), (-1, 1), (1, -1), (-1, -1), (1, 0), (-1, 0), (1, 0), (-1, 0), (0, 1), (0, -1), (0, 1), (0, -1) };

	private static int FastFloor(double x)
	{
		int i = (int)x;
		return x < i ? i - 1 : i;
	}

	/// <summary>Gustavson's 2D simplex noise in double (his SimplexNoise.java: 12 gradients, × 70), on Perlin's permutation.</summary>
	public static double SimplexD(double x, double y)
	{
		double F2 = 0.5 * (Math.Sqrt(3.0) - 1.0), G2 = (3.0 - Math.Sqrt(3.0)) / 6.0;
		double s = (x + y) * F2;
		int i = FastFloor(x + s), j = FastFloor(y + s);
		double t = (i + j) * G2;
		double x0 = x - (i - t), y0 = y - (j - t);
		int i1, j1;
		if (x0 > y0) { i1 = 1; j1 = 0; } else { i1 = 0; j1 = 1; }
		double x1 = x0 - i1 + G2, y1 = y0 - j1 + G2;
		double x2 = x0 - 1.0 + 2.0 * G2, y2 = y0 - 1.0 + 2.0 * G2;
		int ii = i & 255, jj = j & 255;
		double Corner(int g, double cx, double cy)
		{
			double c = 0.5 - cx * cx - cy * cy;
			if (c < 0)
				return 0;
			c *= c;
			var (gx, gy) = Grad3[g % 12];
			return c * c * (gx * cx + gy * cy);
		}
		return 70.0 * (Corner(Perlin[ii + Perlin[jj]], x0, y0) + Corner(Perlin[ii + i1 + Perlin[jj + j1]], x1, y1) + Corner(Perlin[ii + 1 + Perlin[jj + 1]], x2, y2));
	}

	/// <summary>Four octaves of <see cref="SimplexD"/>, the point turned and scaled between them.</summary>
	public static double Fbm(double x, double y)
	{
		const double m0 = 0.84147, m1 = 0.5403, m2 = 0.5403, m3 = -0.84147;
		double f = 0.5 * SimplexD(x, y);
		(x, y) = ((m0 * x + m2 * y) * 2.02, (m1 * x + m3 * y) * 2.02);
		f += 0.25 * SimplexD(x, y);
		(x, y) = ((m0 * x + m2 * y) * 2.33, (m1 * x + m3 * y) * 2.33);
		f += 0.125 * SimplexD(x, y);
		(x, y) = ((m0 * x + m2 * y) * 2.01, (m1 * x + m3 * y) * 2.01);
		f += 0.0625 * SimplexD(x, y);
		return f / 0.9375;
	}

	private static float Fract(float x) => x - MathF.Floor(x);

	/// <summary>
	/// Polka dots (in the manner of Brian Sharpe's cellular noise): in each unit cell, with <paramref name="probability"/>
	/// by the cell's hash, a dot of diameter low + (high − low) × hash; 1 at its middle, 0 at its rim and outside it.
	/// </summary>
	public static float Polka(float x, float y, float low, float high, bool boxed, float probability)
	{
		float cx = MathF.Floor(x), cy = MathF.Floor(y);
		float px = cx - MathF.Floor(cx / 71f) * 71f + 26f, py = cy - MathF.Floor(cy / 71f) * 71f + 161f;
		float q = px * px * py * py;
		if (Fract(q / 986.9733f) >= probability)
			return 0;
		float hx = Fract(q * (1f / 951.13568f)), hy = Fract(q * (1f / 642.949883f)), hr = Fract(q * (1f / 803.202459f));
		float r = low + (high - low) * hr;
		if (r <= 0)
			return 0;
		float k = 2f / r;
		float dx = k * (x - cx) - (k - 1f) + (k - 2f) * hx, dy = k * (y - cy) - (k - 1f) + (k - 2f) * hy;
		float d;
		if (boxed) {
			d = dx * dx * dx * dx + dy * dy * dy * dy;
			if (d > 1)
				return 0;
		}
		else
			d = MathF.Min(dx * dx + dy * dy, 1f);
		float e = 1f - d;
		return e * e * e;
	}
}
