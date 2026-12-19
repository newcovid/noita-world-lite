using System;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's airflow on particles (the grid particle update): a particle with an airflow force above 0 has its
/// velocity (px/s) pushed each frame by that force along the angle simplex(x × scale, y × scale, t) × π, at the
/// position it is heading for this frame (x, y in Noita px; t the particle clock in seconds): vx −= sin × force, vy
/// += cos × force. The emitter's airflow_force and airflow_scale go to each particle; airflow_time is not read.
/// </summary>
public static class Airflow
{
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static (float dvx, float dvy) Push(float x, float y, float force, float scale, double seconds)
	{
		if (force <= 0)
			return (0, 0);
		float angle = (float)Simplex.Noise(x * scale, y * scale, seconds) * MathF.PI;
		var (sin, cos) = MathF.SinCos(angle);
		return (-sin * force, cos * force);
	}
}

/// <summary>
/// Stefan Gustavson's 3D simplex noise as Noita has it: Perlin's permutation, the twelve edge gradients, skew 1/3
/// and unskew 1/6, a falloff of 0.6 − d² and the sum × 32, in doubles.
/// </summary>
public static class Simplex
{
	private static readonly short[] P = {
		151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225, 140, 36, 103, 30, 69, 142, 8, 99, 37, 240, 21, 10,
		23, 190, 6, 148, 247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32, 57, 177, 33, 88, 237, 149, 56, 87,
		174, 20, 125, 136, 171, 168, 68, 175, 74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122, 60, 211,
		133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54, 65, 25, 63, 161, 1, 216, 80, 73, 209, 76, 132, 187, 208,
		89, 18, 169, 200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186, 3, 64, 52, 217, 226, 250, 124, 123, 5,
		202, 38, 147, 118, 126, 255, 82, 85, 212, 207, 206, 59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213, 119,
		248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9, 129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232,
		178, 185, 112, 104, 218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162, 241, 81, 51, 145, 235, 249, 14,
		239, 107, 49, 192, 214, 31, 181, 199, 106, 157, 184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93,
		222, 114, 67, 29, 24, 72, 243, 141, 128, 195, 78, 66, 215, 61, 156, 180,
	};

	private static readonly byte[] Perm = new byte[512], Mod12 = new byte[512];

	static Simplex()
	{
		for (int i = 0; i < 512; i++) {
			byte p = (byte)P[i & 255];
			Perm[i] = p;
			Mod12[i] = (byte)(p % 12);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static int Floor(double x)
	{
		int i = (int)x;
		return x < i ? i - 1 : i;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static double Corner(int g, double x, double y, double z)
	{
		double t = 0.6 - x * x - y * y - z * z;
		if (t < 0)
			return 0;
		t *= t;
		double dot = g switch {
			0 => x + y,
			1 => -x + y,
			2 => x - y,
			3 => -x - y,
			4 => x + z,
			5 => -x + z,
			6 => x - z,
			7 => -x - z,
			8 => y + z,
			9 => -y + z,
			10 => y - z,
			_ => -y - z,
		};
		return t * t * dot;
	}

	public static double Noise(double xin, double yin, double zin)
	{
		const double F3 = 1.0 / 3.0, G3 = 1.0 / 6.0;
		double s = (xin + yin + zin) * F3;
		int i = Floor(xin + s), j = Floor(yin + s), k = Floor(zin + s);
		double t = (i + j + k) * G3;
		double x0 = xin - (i - t), y0 = yin - (j - t), z0 = zin - (k - t);
		int i1, j1, k1, i2, j2, k2;
		if (x0 >= y0) {
			if (y0 >= z0) { i1 = 1; j1 = 0; k1 = 0; i2 = 1; j2 = 1; k2 = 0; }
			else if (x0 >= z0) { i1 = 1; j1 = 0; k1 = 0; i2 = 1; j2 = 0; k2 = 1; }
			else { i1 = 0; j1 = 0; k1 = 1; i2 = 1; j2 = 0; k2 = 1; }
		}
		else {
			if (y0 < z0) { i1 = 0; j1 = 0; k1 = 1; i2 = 0; j2 = 1; k2 = 1; }
			else if (x0 < z0) { i1 = 0; j1 = 1; k1 = 0; i2 = 0; j2 = 1; k2 = 1; }
			else { i1 = 0; j1 = 1; k1 = 0; i2 = 1; j2 = 1; k2 = 0; }
		}
		double x1 = x0 - i1 + G3, y1 = y0 - j1 + G3, z1 = z0 - k1 + G3;
		double x2 = x0 - i2 + 2 * G3, y2 = y0 - j2 + 2 * G3, z2 = z0 - k2 + 2 * G3;
		double x3 = x0 - 1 + 3 * G3, y3 = y0 - 1 + 3 * G3, z3 = z0 - 1 + 3 * G3;
		int ii = i & 255, jj = j & 255, kk = k & 255;
		int pkk0 = Perm[kk], pkk1 = Perm[kk + 1];
		int gi0 = Mod12[ii + Perm[jj + pkk0]];
		int gi1 = Mod12[ii + i1 + Perm[jj + j1 + (k1 == 0 ? pkk0 : pkk1)]];
		int gi2 = Mod12[ii + i2 + Perm[jj + j2 + (k2 == 0 ? pkk0 : pkk1)]];
		int gi3 = Mod12[ii + 1 + Perm[jj + 1 + pkk1]];
		return 32.0 * (Corner(gi0, x0, y0, z0) + Corner(gi1, x1, y1, z1) + Corner(gi2, x2, y2, z2) + Corner(gi3, x3, y3, z3));
	}
}
