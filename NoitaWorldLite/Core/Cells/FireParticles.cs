using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's fire pixels: what a particle emitter with custom_style FIRE makes instead of its material's particles
/// (grid particle fire records). A record starts where the cell above its point is empty, with the particle's
/// velocity, its emitter's colour (else the spark material's), a lifetime of RENDER_FIRE_LIFETIME_MIN..MAX frames,
/// 2 px wide one time in three (else 1) and 1..3 px tall. Each frame it rises (RENDER_FIRE_GRAVITY) and flickers
/// along the angle simplex(x × HI_SCALE, y × HI_SCALE, t × HI_TIME) × π (HI_FORCE px/s a frame), and ends outside
/// the update region or local render grid, on a liquid-class or solid cell, or when its lifetime runs out. Both
/// draw passes fade by remaining over initial lifetime. Noita px, px/s, seconds.
/// </summary>
public sealed class FireParticles
{
	// magic_numbers.xml RENDER_FIRE_*
	public const float Gravity = -160, HiForce = 1.5f, HiScale = 0.15f, HiTime = 0.25f, SharpAlpha = 1f, GlowAlpha = 0.04f;
	public const int LifeMin = 12, LifeMax = 30;
	/// <summary>The glow drawn round each record: a square this many Noita px wide, centred on it.</summary>
	public const int GlowSize = 24;
	/// <summary>A spark rises off the fire one record in this many.</summary>
	public const int SparkOneIn = 200;
	public const int Max = 20000;

	public struct Record
	{
		public CastStamp Stamp;
		public float X, Y, VX, VY;
		/// <summary>The colour as its emitter packs it. Draw opacity follows the lifetime independently.</summary>
		public uint Color;
		public sbyte Life, InitialLife;
		public byte Width, Height;

		public readonly float LifeFraction => Life / (float)InitialLife;
		public readonly bool ValidBirth => float.IsFinite(X) && Math.Abs(X) <= 1e7f && float.IsFinite(Y) && Math.Abs(Y) <= 1e7f &&
			float.IsFinite(VX) && Math.Abs(VX) <= 1e4f && float.IsFinite(VY) && Math.Abs(VY) <= 1e4f &&
			Life is >= LifeMin and <= LifeMax && Life == InitialLife && Width is >= 1 and <= 2 && Height is >= 1 and <= 3;
	}

	private readonly List<Record> _records = new();
	private uint _rand = 0x2545F491;

	public int Count => _records.Count;

	public Record this[int i] => _records[i];

	private int RandInt(int lo, int hi) => lo + (int)((uint)NoitaRandom.EngineRoll15(ref _rand) % (uint)(hi - lo + 1));

	/// <summary>A record at (x, y) moving (vx, vy); whether a spark goes up from it this time (one in <see cref="SparkOneIn"/>).</summary>
	public bool Add(float x, float y, float vx, float vy, uint color)
	{
		if (_records.Count >= Max) return RandInt(1, SparkOneIn) == 1;
		Record record = Create(x, y, vx, vy, color, out bool spark);
		Add(record);
		return spark;
	}

	/// <summary>Samples a birth without retaining it, for a server's cosmetic forwarding.</summary>
	public Record Create(float x, float y, float vx, float vy, uint color, out bool spark)
	{
		sbyte life = (sbyte)RandInt(LifeMin, LifeMax);
		var record = new Record {
			X = x, Y = y, VX = vx, VY = vy, Color = color, Life = life, InitialLife = life,
			Width = (byte)(RandInt(0, 2) == 0 ? 2 : 1), Height = (byte)RandInt(1, 3),
		};
		spark = RandInt(1, SparkOneIn) == 1;
		return record;
	}

	/// <summary>Retains the owner's already sampled birth without drawing any more random numbers.</summary>
	public void Add(Record record)
	{
		if (!record.ValidBirth) throw new ArgumentException("fire particle birth");
		if (_records.Count < Max) _records.Add(record);
	}

	/// <summary>
	/// One frame: <paramref name="seconds"/> the game's clock, (x0, y0)–(x1, y1) the update region (Noita px, inclusive),
	/// <paramref name="stops"/> whether the cell at a point is liquid-class or solid. The optional local render
	/// <paramref name="grid"/> bounds the next position, using the native integer truncation relative to its origin.
	/// </summary>
	public void Step(float dt, double seconds, int x0, int y0, int x1, int y1, Func<int, int, bool> stops,
		(int X, int Y, int Width, int Height)? grid = null)
	{
		for (int i = 0; i < _records.Count; i++) {
			Record r = _records[i];
			if (Advance(ref r, dt, seconds, x0, y0, x1, y1, stops, grid)) _records[i] = r;
			else {
				_records[i--] = _records[^1];
				_records.RemoveAt(_records.Count - 1);
			}
		}
	}

	public void AddElapsed(Record record, uint elapsed, double seconds, int x1, int y1, Func<int, int, bool> stops,
		(int X, int Y, int Width, int Height) grid)
	{
		if (!record.ValidBirth || elapsed > record.Life || _records.Count >= Max) return;
		for (uint remaining = elapsed; remaining > 0; remaining--)
			if (!Advance(ref record, 1f / 60, seconds - remaining / 60d, 0, 0, x1, y1, stops, grid)) return;
		_records.Add(record);
	}

	private static bool Advance(ref Record r, float dt, double seconds, int x0, int y0, int x1, int y1, Func<int, int, bool> stops,
		(int X, int Y, int Width, int Height)? grid)
	{
		float vy = r.VY + dt * Gravity;
		float angle = (float)Simplex.Noise(r.X * HiScale, r.Y * HiScale, (float)(seconds * HiTime)) * MathF.PI;
		vy += MathF.Cos(angle) * HiForce;
		float vx = r.VX - MathF.Sin(angle) * HiForce;
		bool gone = (int)r.X < x0 || (int)r.X > x1 || (int)r.Y < y0 || (int)r.Y > y1;
		if (!gone) {
			float nx = r.X + vx * dt, ny = r.Y + vy * dt;
			int cx = (int)MathF.Floor(nx), cy = (int)MathF.Floor(ny);
			if (grid is { } local) {
				int ix = (int)(nx - local.X), iy = (int)(ny - local.Y);
				gone = ix < 0 || ix >= local.Width || iy < 0 || iy >= local.Height;
				cx = local.X + ix;
				cy = local.Y + iy;
			}
			gone = gone || stops(cx, cy) || --r.Life < 0;
			(r.X, r.Y, r.VX, r.VY) = (nx, ny, vx, vy);
		}
		return !gone;
	}

	public void Clear() => _records.Clear();
}
