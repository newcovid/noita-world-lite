using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// An explosion's rays (Noita's config_explosion, its hole part): 360 of them from the centre to the radius, cast
/// by <see cref="CellWorld.CastBlast"/> on the matter, tiles and host liquid as they are before the blast. Each ray
/// carries <see cref="RayEnergy"/>; only sand-like cells (powders and static ground, which Noita encodes as
/// liquid_sand) and rigid-body cells take part: liquids, gas, fire and air let it through. On such a cell the ray
/// spends min(energy left, the cell's hp), remembers the most it spent on one cell (<see cref="Strength"/>), and
/// stops there when the cell is harder than <see cref="MaxDurability"/> or its energy is gone (<see
/// cref="Reach2"/>).
/// </summary>
public sealed class Blast
{
	public const int Rays = 360;
	/// <summary>ConfigExplosion's ray_energy when a config doesn't name one.</summary>
	public const int DefaultRayEnergy = 20000;
	/// <summary>Above this radius the reach of each ray is randomly shortened a little (Noita: RANDOMIZE_LARGE_EXPLOSION_RAYS).</summary>
	public const float RaggedRadius = 60;

	public float X, Y, Radius;
	public int MaxDurability, RayEnergy;
	public int GoreParticleCount = 1, GoreProbability = 60, GoreHoleProbability = 30;
	internal int FallingDirtProbability;
	internal ushort CachedGoreMaterial;
	/// <summary>Per ray: the squared distance from the centre where it stopped, or where it ended.</summary>
	public readonly float[] Reach2 = new float[Rays];
	/// <summary>Per ray: the most it spent on a single cell; 0 when it met no sand or solid.</summary>
	public readonly int[] Strength = new int[Rays];
	/// <summary>State of Noita's engine LCG while the blast owns the ray or scan stage.</summary>
	internal uint Seed;
	internal float[] ScorchTable;
	internal SpriteBlast Sprites;
	/// <summary>Phase of the ragged edge for blasts over <see cref="RaggedRadius"/> (degrees).</summary>
	internal float RagPhase;
	internal int ScorchOffset;
	internal uint PixelImpulseSeed;

	// The native pass draws the three components of an impulse for every position in the scanned square. Retain their
	// starting state; only a thrown pixel needs the normalized direction and velocity.
	internal void BeginPixel()
	{
		PixelImpulseSeed = Seed;
		Seed = Advance(Advance(Advance(Seed)));
	}

	internal void SkipPixels(int count)
	{
		if (count <= 0) return;
		if (count == 1) { BeginPixel(); return; }
		uint last = NoitaRandom.EngineAdvanceSteps(Seed, (uint)(count - 1) * 3u);
		PixelImpulseSeed = last;
		Seed = Advance(Advance(Advance(last)));
	}

	internal void SkipPixelsWithExtraDraw(int count)
	{
		if (count <= 0) return;
		uint last = count == 1 ? Seed : NoitaRandom.EngineAdvanceSteps(Seed, (uint)(count - 1) * 4u);
		PixelImpulseSeed = last;
		Seed = Advance(Advance(Advance(Advance(last))));
	}

	internal static uint Advance(uint state) => NoitaRandom.EngineAdvance(state);
	/// <summary>
	/// Where its scorch reaches (Noita's stains_enabled, radius + stains_radius; 0 none): sands and static ground beyond what
	/// it breaks, out to here, darken (<see cref="CellStains.Scorch"/>).
	/// </summary>
	public float ScorchRadius;
	internal float StainMargin = 0;
	internal float MaterialScanRadius => ScorchRadius > 0 ? ScorchRadius : Radius + (StainMargin != 0 ? StainMargin : Radius * .4f);

	/// <summary>Its material sparks (ConfigExplosion's material_sparks_*), or null when material_sparks_enabled is off.</summary>
	public CellWorld.SparkSpec Sparks;

	internal int Rand()
	{
		Seed = Advance(Seed);
		return (int)(Seed >> 16 & NoitaRandom.LcgMask);
	}

	internal float Rand01() => Rand() / NoitaRandom.LcgScale;

	/// <summary>
	/// The ray a cell at (dx, dy) from the centre's cell belongs to: its angle rounded to a degree, numbered as Noita numbers
	/// it (ray s points at s + 180 degrees, the cell's sector at its angle + 179: Noita's own one-degree offset).
	/// </summary>
	public static int Sector(int dx, int dy)
	{
		int x = dx + SectorCache.Radius, y = dy + SectorCache.Radius;
		if ((uint)x < SectorCache.Side && (uint)y < SectorCache.Side)
			return SectorCache.Angles[y * SectorCache.Side + x];
		int lx = dx + LargeScanCache.Radius, ly = dy + LargeScanCache.Radius;
		if ((uint)lx < LargeScanCache.Side && (uint)ly < LargeScanCache.Side)
			return LargeScanCache.Sectors[ly * LargeScanCache.Side + lx];
		if (GiantScanCache.IsInitialized) {
			int gx = dx + GiantScanCache.Radius, gy = dy + GiantScanCache.Radius;
			if ((uint)gx < GiantScanCache.Side && (uint)gy < GiantScanCache.Side)
				return GiantScanCache.Sectors[gy * GiantScanCache.Side + gx];
		}
		return Sector((float)dx, dy);
	}

	private static class SectorCache
	{
		// The common blast radius and its default 40% stain margin fit in this immutable angle table.
		internal const int Radius = (int)(RaggedRadius * 1.4f), Side = Radius * 2 + 1;
		internal static readonly ushort[] Angles = Build();

		private static ushort[] Build()
		{
			var angles = new ushort[Side * Side];
			for (int y = 0; y < Side; y++)
				for (int x = 0; x < Side; x++)
					angles[y * Side + x] = (ushort)Sector((float)(x - Radius), y - Radius);
			return angles;
		}
	}

	/// <summary>The same native angle numbering for an entity's fractional origin relative to the blast.</summary>
	public static int Sector(float dx, float dy)
	{
		double deg = dx == 0 && dy == 0 ? 0 : Math.Atan2(dy, dx) * (180 / Math.PI);
		double v = deg + 179;
		v = v >= 0 ? v + 0.5 : v - 0.5;
		return Math.Clamp((int)Math.Floor(v), 0, Rays - 1);
	}

	/// <summary>
	/// Does the blast break cell (x, y) of this hp, as Noita's hole loop decides for any cell: inside the radius, reached by
	/// its ray, and no hp left once the ray's strength is taken off (the durability check is the caller's)?
	/// </summary>
	public bool Breaks(int x, int y, int hp) => Reaches(x, y, out int strength) && hp <= strength;

	/// <summary>The hole reaches a cell with this ray strength, including hits which leave positive HP.</summary>
	public bool Reaches(int x, int y, out int strength)
	{
		strength = 0;
		int dx = x - (int)MathF.Floor(X), dy = y - (int)MathF.Floor(Y), d2 = dx * dx + dy * dy;
		if (d2 >= Radius * Radius) return false;
		int sector = Sector(dx, dy);
		if (d2 > ReachAt(dx, dy, sector)) return false;
		strength = Strength[sector];
		return true;
	}

	/// <summary>The squared reach of ray <paramref name="s"/> (the sector of a cell at (dx, dy)), ragged for large blasts.</summary>
	public float ReachAt(int dx, int dy, int s) => RaggedReach(dx, dy, Reach2[s]);

	// The scan repeats the same integer directions across large explosions. Only the phase and ray reach vary.
	internal float ScanReachAt(int dx, int dy, out int sector)
	{
		if (Radius > SectorCache.Radius) {
			int x = dx + LargeScanCache.Radius, y = dy + LargeScanCache.Radius;
			if ((uint)x < LargeScanCache.Side && (uint)y < LargeScanCache.Side) {
				int index = y * LargeScanCache.Side + x;
				sector = LargeScanCache.Sectors[index];
				return RaggedReach(LargeScanCache.Phases[index], Reach2[sector]);
			}
			if (MaterialScanRadius > LargeScanCache.Radius) {
				GiantScanCache.EnsureInitialized();
				int gx = dx + GiantScanCache.Radius, gy = dy + GiantScanCache.Radius;
				if ((uint)gx < GiantScanCache.Side && (uint)gy < GiantScanCache.Side) {
					int index = gy * GiantScanCache.Side + gx;
					sector = GiantScanCache.Sectors[index];
					return RaggedReach(GiantScanCache.Phases[index], Reach2[sector]);
				}
			}
		}
		sector = Sector(dx, dy);
		return ReachAt(dx, dy, sector);
	}

	private static class GiantScanCache
	{
		// On-demand table covering NUKE_GIGA (radius 500 + 40% stain margin = 700, up to 768).
		internal const int Radius = 768, Side = Radius * 2 + 1;
		internal static volatile bool IsInitialized;
		internal static ushort[] Sectors;
		internal static float[] Phases;
		private static readonly object Gate = new();

		internal static void EnsureInitialized()
		{
			if (IsInitialized) return;
			lock (Gate) {
				if (IsInitialized) return;
				var sectors = new ushort[Side * Side];
				var phases = new float[sectors.Length];
				System.Threading.Tasks.Parallel.For(0, Side, y => {
					int dy = y - Radius, row = y * Side;
					for (int x = 0; x < Side; x++) {
						int dx = x - Radius, i = row + x;
						sectors[i] = (ushort)Sector((float)dx, dy);
						phases[i] = RaggedAngle(dx, dy);
					}
				});
				Sectors = sectors;
				Phases = phases;
				IsInitialized = true;
			}
		}
	}

	private static class LargeScanCache
	{
		// Radius 250 and its default 40% outer scan margin. Larger offsets use the ordinary calculation.
		internal const int Radius = 350, Side = Radius * 2 + 1;
		internal static readonly ushort[] Sectors;
		internal static readonly float[] Phases;

		static LargeScanCache()
		{
			Sectors = new ushort[Side * Side];
			Phases = new float[Sectors.Length];
			for (int y = 0; y < Side; y++) {
				for (int x = 0; x < Side; x++) {
					int dx = x - Radius, dy = y - Radius, i = y * Side + x;
					Sectors[i] = (ushort)Sector((float)dx, dy);
					Phases[i] = RaggedAngle(dx, dy);
				}
			}
		}
	}

	private static float RaggedAngle(int dx, int dy) =>
		(dx == 0 && dy == 0 ? 0 : MathF.Atan2(dy, dx)) * 57.29578f * 360f;

	internal float RaggedReach(int dx, int dy, float r2) =>
		Radius > RaggedRadius ? RaggedReach(RaggedAngle(dx, dy), r2) : r2;

	private float RaggedReach(float phase, float r2)
	{
		float w = MathF.Sin(phase + RagPhase);
		return r2 - w * w * MathF.Min(r2 * 0.35f, 100f);
	}
}

/// <summary>A rigid body's cell over grid cell (x, y), for a blast's rays: its hp and durability; false when none is there.</summary>
public delegate bool BodyCellAt(int x, int y, out int hp, out int durability);

public sealed partial class CellWorld
{
	/// <summary>
	/// The cells the last blast broke, for the host to show (Noita throws a particle of each broken cell's material and
	/// colour that flies off and is gone: measured, nothing of it lands). Position and velocity in cells and cells per
	/// frame. <see cref="Explode"/> empties it first.
	/// </summary>
	public readonly List<Shard> Shards = new();
	private readonly int[] _pendingShards = new int[3];
	private int _nextShard;

	internal int PendingShards(GridParticleAppearance appearance) => _pendingShards[GridParticleGlow.PoolIndex(appearance)];

	internal bool TakeShard(out Shard shard)
	{
		if (_nextShard >= Shards.Count) {
			shard = default;
			return false;
		}
		shard = Shards[_nextShard++];
		if (shard.LifeSeconds > 0)
			_pendingShards[GridParticleGlow.PoolIndex(Particles.AppearanceOf(shard.Material, true))]--;
		return true;
	}

	/// <summary>A piece a blast threw: <paramref name="Colour"/> a pixel sprite's colour (packed RGBA), 0 for its material's.</summary>
	public readonly record struct Shard(float X, float Y, float VX, float VY, ushort Material, uint Colour = 0,
		float LifeSeconds = 0, bool DrawOnGrid = false, TileFragmentLook Fragment = default, bool DrawLong = false);

	// The native pass emits the destroyed pixel using its current displayed colour before selecting the hole's material.
	internal void AddBrokenPixel(int x, int y, ushort material, (float vx, float vy) velocity, uint colour,
		TileFragmentLook fragment = default, bool drawLong = false)
	{
		var pool = Particles.AppearanceOf(material, true);
		if (material == 0 || !Particles.InLocalView(x, y) || !Particles.HasCapacity(pool)) return;
		var appearance = Physics.BodyImpactSplash.RollAppearance(ref MaterialParticleRandom);
		if (colour == 0) colour = MadeColourOf(material, (uint)(ushort)x | (uint)(ushort)y << 16);
		_pendingShards[GridParticleGlow.PoolIndex(pool)]++;
		Shards.Add(new(x + .5f, y + .5f, velocity.vx, velocity.vy, material, colour,
			appearance.Life, appearance.DrawOnGrid, fragment, drawLong));
	}

	/// <summary>
	/// ConfigExplosion's material sparks: hard cells the blast reaches throw chips of themselves. Defaults are Noita's
	/// (min hp 10000, probability 5, count 7..20).
	/// </summary>
	public sealed record SparkSpec(int MinHp = 10000, int Probability = 5, int CountMin = 7, int CountMax = 20, bool Real = false,
		bool ScaleWithHp = false);

	/// <summary>Real material sparks shown as pieces: a real one would land as matter the blast never broke out (see the coverage).</summary>
	public int RealSparksShown { get; private set; }

	/// <summary>
	/// A reached cell inside the blast throws its material sparks, before its hp is tested (Noita: also cells too hard to
	/// break): when its hp is at least <see cref="SparkSpec.MinHp"/> and rand % 101 ≤ the probability, a count of
	/// CountMin + rand % (CountMax − CountMin + 1) (with ScaleWithHp: (CountMax − CountMin) × (hp / 20 × MinHp)² + CountMin
	/// + rand % 3 − 1, within the two). Each flies off at 4 × its offset from the centre (px/s) turned by rand/32767 − 0.5
	/// radians, a piece of its material; a real one goes back at −4 × the offset from a pixel nearer the centre.
	/// </summary>
	private void Spark(Blast b, int x, int y, int dx, int dy, ushort material, int hp)
	{
		SparkSpec sp = b.Sparks;
		if (hp < sp.MinHp || b.Rand() % 101 > sp.Probability)
			return;
		int n;
		if (!sp.ScaleWithHp)
			n = sp.CountMin + b.Rand() % (sp.CountMax - sp.CountMin + 1);
		else {
			float f = hp / 20f * sp.MinHp;
			n = Math.Max(sp.CountMin, Math.Min(sp.CountMax, b.Rand() % 3 - 1 + (int)((sp.CountMax - sp.CountMin) * (f * f) + sp.CountMin)));
		}
		for (; n > 0; n--) {
			if (sp.Real) {
				float d = MathF.Sqrt(dx * dx + dy * dy), ux = d > 0 ? dx / d : 0, uy = d > 0 ? dy / d : 0;
				Shards.Add(new Shard(x - ux + 0.5f, y - uy + 0.5f, -4f * dx / WorldScale.TicksPerSecondF, -4f * dy / WorldScale.TicksPerSecondF, material));
				RealSparksShown++;
				continue;
			}
			float a = b.Rand01() - 0.5f, cos = MathF.Cos(a), sin = MathF.Sin(a), vx = 4f * dx, vy = 4f * dy;
			AddBrokenPixel(x, y, material, ((cos * vx - sin * vy) / WorldScale.TicksPerSecondF, (sin * vx + cos * vy) / WorldScale.TicksPerSecondF), 0, drawLong: true);
		}
	}

	/// <summary>
	/// Casts a blast's 360 rays from (x, y) (cells, fractions allowed) over the matter, the host's tiles (their materials:
	/// an inert tile is a wall no ray passes), the host's liquid (liquid to a ray) and the host's rigid bodies
	/// (<paramref name="bodyAt"/>: the hp and durability of a body's cell over a grid cell; Noita's body cells are in the grid
	/// and spend the rays as ground does) as they are now. Call before the host takes its tiles out of the same blast, so its ground
	/// spends the rays as Noita's ground would.
	/// </summary>
	public Blast CastBlast(float x, float y, float radius, int maxDurability, int rayEnergy = Blast.DefaultRayEnergy,
		BodyCellAt bodyAt = null, bool prepareChunks = true, uint? engineState = null)
	{
		uint state = engineState ?? (Hash((int)MathF.Floor(x), (int)MathF.Floor(y), (int)Frame) | 1);
		int offset = Entities.NoitaRandom.EngineRoll15(ref state) % 181;
		Blast b = CastBlastFromEngine(x, y, radius, maxDurability, rayEnergy, bodyAt, prepareChunks, state, offset, null);
		if (radius * radius + 0.5f >= 1f) b.RagPhase = b.Rand01() * 360f;
		return b;
	}

	// The native pass starts the rays after the explosion's entry effects and leaves the next engine draw to the mortal loop.
	internal Blast CastBlastFromEngine(float x, float y, float radius, int maxDurability, int rayEnergy, BodyCellAt bodyAt,
		bool prepareChunks, uint state, int scorchOffset, float[] scorchTable)
	{
		var b = new Blast { X = x, Y = y, Radius = radius, MaxDurability = maxDurability, RayEnergy = rayEnergy,
			Seed = state, ScorchOffset = scorchOffset, ScorchTable = scorchTable };
		if ((int)Math.Min(radius * radius + 0.5f, 0x400000) <= 0)
			return b;
		if (prepareChunks)
			ChunksAround((int)MathF.Floor(x), (int)MathF.Floor(y), (int)MathF.Ceiling(radius) + 2);
		int cachedCX = int.MinValue, cachedCY = int.MinValue;
		CellChunk cachedChunk = null;
		ISolidDurabilityProvider durabilityProvider = Solids as ISolidDurabilityProvider;
		int cachedDurTx = int.MinValue, cachedDurTy = int.MinValue;
		int? cachedHostDurability = null;
		for (int i = 0; i < Blast.Rays; i++) {
			var (dx, dy, rayLimit) = BlastRay(x, y, radius, i);
			float px = x, py = y, d2 = 0;
			int lastX = (int)x, lastY = (int)y, energy = rayEnergy, strength = 0;
			for (int step = 1; d2 < rayLimit && step <= 2048; step++) {
				px += dx;
				py += dy;
				// The native pass converts the new and previous ray positions toward zero.
				int cx = (int)px, cy = (int)py;
				if (cx != lastX || cy != lastY) {
					lastX = cx;
					lastY = cy;
					if (RayCell(cx, cy, bodyAt, durabilityProvider, ref cachedCX, ref cachedCY, ref cachedChunk,
						ref cachedDurTx, ref cachedDurTy, ref cachedHostDurability, out int hp, out int durability)) {
						int take = Math.Min(energy, hp);
						strength = Math.Max(strength, take);
						energy -= take;
						if (durability > maxDurability || energy <= 0) {
							d2 = (px - x) * (px - x) + (py - y) * (py - y) + (b.Rand() % 2 == 0 ? 1 : 0);
							break;
						}
					}
				}
				d2 = (px - x) * (px - x) + (py - y) * (py - y);
			}
			b.Reach2[i] = d2;
			b.Strength[i] = strength;
		}
		return b;
	}

	// The native pass rounds each world endpoint before either native tracer normalizes the delta.
	internal static (float Dx, float Dy, int Limit) BlastRay(float x, float y, float radius, int ray)
	{
		float angle = ray / 360f * MathF.Tau;
		float ex = x - radius * (float)Math.Cos(angle), ey = y - radius * (float)Math.Sin(angle);
		float dx = ex - x, dy = ey - y, length2 = dx * dx + dy * dy;
		int limit = (int)Math.Min(length2 + 0.5f, 0x400000);
		float length = MathF.Sqrt(length2);
		return length > 0 ? (dx / length, dy / length, limit) : (0, 0, limit);
	}

	/// <summary>Does cell (x, y) take part in a blast's rays (sand-like, rigid-body, a tile, a body's pixel), and its hp and durability?</summary>
	private bool RayCell(int x, int y, BodyCellAt bodyAt, ISolidDurabilityProvider durabilityProvider,
		ref int cachedCX, ref int cachedCY, ref CellChunk cachedChunk,
		ref int cachedDurTx, ref int cachedDurTy, ref int? cachedHostDurability,
		out int hp, out int durability)
	{
		hp = 0;
		durability = 0;
		if (!InBounds(x, y))
			return false;
		int chunkX = x >> CellChunk.Bits, chunkY = y >> CellChunk.Bits;
		CellChunk c;
		if (chunkX == cachedCX && chunkY == cachedCY)
			c = cachedChunk;
		else {
			cachedCX = chunkX;
			cachedCY = chunkY;
			c = cachedChunk = GetChunk(chunkX, chunkY);
		}
		if (c == null) {
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
			if (Solids?.SolidCells(tx, ty) is not { } solid || (solid >> bit & 1) == 0)
				return bodyAt != null && bodyAt(x, y, out hp, out durability);
			ushort material = Solids.SolidMaterial(tx, ty);
			hp = material == 0 ? int.MaxValue : HpOf(material);
			durability = material == 0 ? int.MaxValue : Rules?.Durability[material] ?? 0;
			if (durabilityProvider != null && durability < int.MaxValue &&
				HostSolidDurability(durabilityProvider, tx, ty, ref cachedDurTx, ref cachedDurTy, ref cachedHostDurability) is int hostDurability &&
				hostDurability > durability)
				durability = hostDurability;
			return true;
		}
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		ushort loose = c.ReadMaterial(i), m = loose;
		if (m == 0 && c.IsSolidAt(lx, ly)) {
			m = c.SolidMatAt(i);
			if (m == 0) {
				// a tile no Noita material stands for: a wall the ray spends itself on
				hp = int.MaxValue;
				durability = int.MaxValue;
				return true;
			}
		}
		else if (m == 0 || !SandLike(m)) // air, the host's liquid, liquids, gas, fire: the ray goes through, unless a body lies over the cell
			return bodyAt != null && bodyAt(x, y, out hp, out durability);
		hp = loose == 0 ? HpOf(m) : CellHp(c, i);
		durability = Rules != null ? Rules.Durability[m] : 0;
		if (loose == 0 && durabilityProvider != null &&
			HostSolidDurability(durabilityProvider, x >> WorldScale.TileBits, y >> WorldScale.TileBits,
				ref cachedDurTx, ref cachedDurTy, ref cachedHostDurability) is int tileDurability &&
			tileDurability > durability)
			durability = tileDurability;
		return true;
	}

	private static int? HostSolidDurability(ISolidDurabilityProvider provider, int tx, int ty,
		ref int cachedTx, ref int cachedTy, ref int? cached)
	{
		if (tx == cachedTx && ty == cachedTy)
			return cached;
		cachedTx = tx;
		cachedTy = ty;
		return cached = provider.SolidDurability(tx, ty);
	}

	/// <summary>
	/// Makes the chunks over a blast's square (as <see cref="MaterialAt(int, int)"/> does where none is): the rays and the
	/// hole see the host's tiles and liquid there as they are now.
	/// </summary>
	private void ChunksAround(int cx, int cy, int r)
	{
		for (int y = (cy - r) >> CellChunk.Bits; y <= (cy + r) >> CellChunk.Bits; y++)
			for (int x = (cx - r) >> CellChunk.Bits; x <= (cx + r) >> CellChunk.Bits; x++)
				GetOrCreateWallChunk(x, y);
	}

	/// <summary>Noita's sand and solid cells (liquid_sand: powders and static ground; rigid-body materials): what a ray spends itself on.</summary>
	private bool SandLike(ushort m) => Rules != null ? Rules.Sand[m] || Rules.IsBox2D[m] : M.Kind[m] is CellKind.Powder or CellKind.Solid;

	/// <summary>A liquid that isn't a sand (water, oil, lava; static liquids too): what a blast throws instead of breaking.</summary>
	private bool PlainLiquid(ushort m) => Rules != null ? Rules.LiquidCell[m] && !Rules.Sand[m] : M.Kind[m] == CellKind.Liquid;

	/// <summary>A new cell starts with its material definition's HP. Both the ray and its hole pass read the live cell.</summary>
	private int HpOf(ushort m) => Rules != null ? Rules.Hp[m] : 100;

	internal int CellHp(CellChunk c, int i)
	{
		int hp = HpOf(c.Mat[i]) - c.DamageAt(i);
		return (c.Flags[i] & CellChunk.Spent) != 0 ? Math.Min(0, hp) : hp;
	}

	internal int DamageCell(CellChunk c, int i, int amount)
	{
		int hp = CellHp(c, i);
		if (amount <= 0) return hp;
		long left = (long)hp - amount;
		c.SetDamage(i, (int)Math.Min(int.MaxValue, HpOf(c.Mat[i]) - left));
		if (left <= 0) c.Flags[i] |= CellChunk.Spent;
		return CellHp(c, i);
	}

	/// <summary>The native pass cracks a loose grid cell in place. Only an image body detaches its cracked members.</summary>
	public bool CrackCell(int x, int y)
	{
		if (GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } c) return false;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		ushort material = c.ReadMaterial(i);
		if (material == 0 || Rules == null || !Rules.Crackable[material]) return false;
		DamageCell(c, i, 1);
		uint current = c.ColourStainAt(i) is var stain and not 0 ? stain : MadeColourAt(c, i);
		c.SetStain(i, Physics.BodyPixels.CrackColour(current));
		return true;
	}

	/// <summary>Marks the cell at (x, y) <see cref="CellChunk.Spent"/> (a thrown liquid landed there).</summary>
	public void MarkSpent(int x, int y)
	{
		if (GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } c)
			c.Flags[(y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)] |= CellChunk.Spent;
	}

	/// <summary>
	/// An explosion on the matter layer, as Noita's config_explosion makes its hole, from rays cast with <see
	/// cref="CastBlast"/>. A cell inside the radius whose ray got to it, and no harder than the blast's
	/// max_durability_to_destroy, loses the ray's strength from its hp; while hp is left it stays. At no hp left: a
	/// liquid that isn't a sand is made <paramref name="createMaterial"/> with <paramref name="createPercent"/>%, else
	/// thrown upwards and out as a real particle that lands again (a static liquid stays); anything else (powders,
	/// static ground, rigid-body cells, gas, fire; a liquid too with <paramref name="holeDestroyLiquid"/>) is
	/// destroyed: the cell becomes air, or with <paramref name="createPercent"/>% <paramref name="createMaterial"/>,
	/// and its piece goes to <see cref="Shards"/> for the host to show. A ray that met no sand or solid has no
	/// strength, so open water keeps every cell. With <paramref name="createInAir"/>, free cells the rays reached take
	/// <paramref name="createMaterial"/> with <paramref name="createPercent"/>% too. The host's liquid is liquid to
	/// the blast: cells of it that the rules affect are removed a whole cell's worth at a time, subject to <paramref
	/// name="allowHostLiquid"/> for the tile. The rest stays the host's. Cells <paramref name="debris"/> names (ground
	/// this blast broke out of the host's tiles, placed as loose matter) are thrown up and out whatever their ray, as
	/// matter that lands. Tiles are the host's. Returns the cells changed.
	/// </summary>
	public int Explode(Blast b, ushort createMaterial = 0, int createPercent = 0, bool holeDestroyLiquid = false, Func<int, int, bool> debris = null,
		bool createInAir = true, Func<int, int, bool> allowHostLiquid = null, Func<int, int, bool> bodyPixel = null)
	{
		Shards.Clear();
		_nextShard = 0;
		Array.Clear(_pendingShards);
		b.CachedGoreMaterial = 0;
		int icx = (int)MathF.Floor(b.X), icy = (int)MathF.Floor(b.Y), changed = 0;
		float r2 = b.Radius * b.Radius;
		// ConfigExplosion also scans the stain margin when staining is disabled. An empty cell outside the ray reach
		// still consumes the creation roll before the stored reach is tested.
		float outer = b.MaterialScanRadius;
		float outer2 = outer * outer;
		int extent = (int)outer;
		if (extent > Blast.RaggedRadius * 1.4f && b.MaterialScanRadius > 350f)
			Blast.Sector(extent, 0); // warm or check caches; ScanReachAt will lazily init GiantScanCache on first hit
		bool create = createMaterial != 0;
		bool createAir = create && createInAir;
		bool stain = Rules != null && b.ScorchRadius > b.Radius && b.Radius > .01f;
		bool hasStainableBody = stain && BodyStainable != null &&
			(BodyStainableInBox == null || BodyStainableInBox(icx - extent, icy - extent, icx + extent, icy + extent));
		float hostAmount = 0;
		Func<uint, uint, uint> scorch = stain ? (_, shown) => CellStains.Scorch(shown, hostAmount) : null;
		ChunksAround(icx, icy, (int)MathF.Ceiling(b.Radius) + 2);
		Particles.RefreshViews();
		List<HostTake> host = null;
		b.Rand(); // before visiting the square.
		int rowPixels = 2 * extent + 1;
		int worldW = Width, worldH = Height;
		for (int dy = -extent; dy <= extent; dy++) {
			int dy2 = dy * dy;
			float rem2 = outer2 - dy2;
			if (rem2 < 0f) {
				b.SkipPixels(rowPixels);
				continue;
			}
			int maxDx = Math.Min(extent, (int)MathF.Sqrt(rem2) + 1);
			while (maxDx >= 0 && (float)(maxDx * maxDx + dy2) > outer2)
				maxDx--;
			if (maxDx < 0) {
				b.SkipPixels(rowPixels);
				continue;
			}
			int wingSkip = extent - maxDx;
			if (wingSkip > 0)
				b.SkipPixels(wingSkip);
			int y = icy + dy;
			if (worldH > 0 && (uint)y >= (uint)worldH) {
				int chordLen = 2 * maxDx + 1;
				if (createAir) b.SkipPixelsWithExtraDraw(chordLen);
				else b.SkipPixels(chordLen);
				if (wingSkip > 0) b.SkipPixels(wingSkip);
				continue;
			}
			int cyChunk = y >> CellChunk.Bits, ly = y & CellChunk.Mask, rowBase = ly << CellChunk.Bits;
			for (int dx = -maxDx; dx <= maxDx; ) {
				int xStart = icx + dx;
				if (worldW > 0 && xStart < 0) {
					int oobEnd = Math.Min(maxDx, -1 - icx);
					int oobLen = oobEnd - dx + 1;
					if (createAir) b.SkipPixelsWithExtraDraw(oobLen);
					else b.SkipPixels(oobLen);
					dx = oobEnd + 1;
					continue;
				}
				if (worldW > 0 && xStart >= worldW) {
					int oobLen = maxDx - dx + 1;
					if (createAir) b.SkipPixelsWithExtraDraw(oobLen);
					else b.SkipPixels(oobLen);
					break;
				}
				int cxChunk = xStart >> CellChunk.Bits;
				int chunkMaxX = (cxChunk << CellChunk.Bits) + CellChunk.Mask;
				if (worldW > 0 && chunkMaxX >= worldW)
					chunkMaxX = worldW - 1;
				int segEndDx = Math.Min(maxDx, chunkMaxX - icx);
				int segLen = segEndDx - dx + 1;
				CellChunk c = GetChunk(cxChunk, cyChunk);
				if (!hasStainableBody && bodyPixel == null && b.Sprites == null &&
					(c == null || (c.Population == 0 && c.Solid[ly] == 0UL && !c.HasHostLiquidOnRow(ly)))) {
					if (!createAir) {
						b.SkipPixels(segLen);
						dx = segEndDx + 1;
						continue;
					}
					if (createPercent <= 0) {
						b.SkipPixelsWithExtraDraw(segLen);
						dx = segEndDx + 1;
						continue;
					}
					for (; dx <= segEndDx; dx++) {
						b.BeginPixel();
						if (b.Rand() % 101 < createPercent) {
							int px = icx + dx, d2 = dx * dx + dy2;
							float reach2 = b.ScanReachAt(dx, dy, out _);
							if (d2 <= reach2 && MakeBlastCell(b, px, y, createMaterial)) {
								changed++;
								c ??= GetChunk(cxChunk, cyChunk);
							}
						}
					}
					continue;
				}
				for (; dx <= segEndDx; dx++) {
					b.BeginPixel();
					int x = icx + dx, d2 = dx * dx + dy2;
					int lx = x & CellChunk.Mask, i = rowBase | lx;
					ushort m = c?.ReadMaterial(i) ?? 0;
					float reach2 = b.ScanReachAt(dx, dy, out int sector);
					int strength = b.Strength[sector];
					bool reached = d2 <= reach2, inside = d2 < r2;
					if (stain && (!reached || !inside))
						ScorchPixel(b, c, x, y, i, m, sector, d2, reach2, r2, outer2, hasStainableBody, ref hostAmount, scorch);
					if (bodyPixel != null && bodyPixel(x, y)) continue;
					if (c == null) {
						if (createAir && b.Rand() % 101 < createPercent && reached && MakeBlastCell(b, x, y, createMaterial)) {
							changed++;
							c = GetChunk(cxChunk, cyChunk);
						}
						if (b.Sprites != null)
							BlastSpritePixels(b, x, y, dx, dy, d2, sector, reach2, r2, outer2);
						continue;
					}
					byte cellFlags = m == 0 ? (byte)0 : c.Flags[i];
					using var origin = (cellFlags & ~CellOrigin.Flags) != 0
						? CellOrigin.Enter((byte)(CellOrigin.Flags | cellFlags)) : default;
					if (m == 0) {
						if (c.IsSolidAt(lx, ly)) {
							// a tile: the host's (it took its ground out before); its pixel sparks as its material
							if (b.Sparks != null && inside && reached && c.SolidMatAt(i) is var sm and not 0)
								Spark(b, x, y, dx, dy, sm, HpOf(sm));
							continue;
						}
						ushort hm = c.HostAt(lx, ly);
						if (hm != 0 && b.Sparks != null && inside && reached)
							Spark(b, x, y, dx, dy, hm, HpOf(hm));
						if (hm != 0) {
							if (!inside || !reached || Rules != null && Rules.Durability[hm] > b.MaxDurability || HpOf(hm) - strength > 0 || DisplayOnly)
								continue;
							bool protectedLiquid = Rules != null && Rules.IsProtectedLiquid(hm);
							if (protectedLiquid && holeDestroyLiquid)
								continue;
							var (vx, vy) = ShardVelocity(b, PixelForce(b, dx, dy), !holeDestroyLiquid);
							byte what = holeDestroyLiquid ? HostTake.Break
								: !protectedLiquid && create && b.Rand() % 101 < createPercent ? HostTake.Make
								: HostTake.Throw;
							if (what == HostTake.Throw && !Particles.InLocalView(x, y))
								continue;
							CellBirth birth = default;
							if (what == HostTake.Make && (Rules == null || Rules.TextureAllowsCreation(createMaterial, x, y))) {
								birth = RollCellBirth(createMaterial, ref FactoryRandom);
								AdvanceBlastAfterBirth(b, createMaterial);
							}
							(host ??= new()).Add(new HostTake(x, y, hm, what, vx, vy, birth));
						}
						else {
							if (createAir && b.Rand() % 101 < createPercent && reached && MakeBlastCell(b, x, y, createMaterial))
								changed++;
							if (b.Sprites != null)
								BlastSpritePixels(b, x, y, dx, dy, d2, sector, reach2, r2, outer2);
						}
						continue;
					}
					if (b.Sparks != null && inside && reached)
						Spark(b, x, y, dx, dy, m, CellHp(c, i));
					bool broke = debris != null && inside && debris(x, y);
					if (broke) {
						// the host's own broken ground: thrown up and out as the matter it is (a piece's speed, upwards as a thrown
						// liquid goes), to land again
						var (gx, gy) = ShardVelocity(b, PixelForce(b, dx, dy), false);
						if (c.HasNaturalBoxHeat(i)) {
							NoteNaturalHeatBoundary();
							Set(x, y, 0);
							continue;
						}
						byte sourceFlags = (byte)(cellFlags & CellChunk.PerkPowder);
						var fragment = c.FragmentAt(i);
						Set(x, y, 0);
						Particles.Add(x + 0.5f, y + 0.5f, gx, -MathF.Abs(gy), m, sourceFlags: sourceFlags, fragment: fragment);
						changed++;
						continue;
					}
					if (!inside || !reached || Rules != null && Rules.Durability[m] > b.MaxDurability) continue;
					if (CellHp(c, i) > strength) {
						DamageCell(c, i, strength);
						continue;
					}
					bool protectedCell = Rules != null && Rules.IsProtectedLiquid(m);
					if (protectedCell && holeDestroyLiquid)
						continue;
					if (!holeDestroyLiquid && PlainLiquid(m)) {
						if (!protectedCell && create && b.Rand() % 101 < createPercent) {
							if (MakeBlastCell(b, x, y, createMaterial))
								changed++;
							continue;
						}
						DamageCell(c, i, strength);
						if (M.Kind[m] == CellKind.Solid) continue;
						var (vx, vy) = ShardVelocity(b, PixelForce(b, dx, dy), true);
						// The native pass refuses extraction before clearing the grid slot.
						if (!Particles.InLocalView(x, y)) continue;
						var source = LiftedCell.Of(c, i, x, y);
						Set(x, y, 0);
						Particles.Splash(x, y, vx, vy, m, source, drawLong: false);
						changed++;
						continue;
					}
					var force = PixelForce(b, dx, dy);
					var velocity = ShardVelocity(b, force, false);
					uint colour = c.ColourStainAt(i) is var shown and not 0 ? shown : MadeColourAt(c, i);
					AddBrokenPixel(x, y, m, velocity, colour, c.FragmentAt(i));
					var (effect, gore) = GoreEffect(b, m, Rules?.CollisionMaterial[m] ?? 0);
					if (effect == BlastGore.Stain) {
						DamageCell(c, i, strength);
						c.Flags[i] |= CellChunk.Spent;
						c.SetStain(i, M.Color[gore]);
						c.ProjectionDirty = true;
					}
					else {
						Set(x, y, 0);
						if (effect == BlastGore.Ordinary) {
							if (create && b.Rand() % 101 < createPercent)
								MakeBlastCell(b, x, y, createMaterial);
							// The native pass still draws for liquid_sand at the stock falling-dirt probability of zero.
							else if (M.Sand[m] && b.Rand() % 101 < b.FallingDirtProbability) {
								ushort dirt = M.Id("explosion_dirt");
								if (dirt != 0 && MakeBlastCell(b, x, y, dirt))
									c.SetStain(i, colour);
							}
						}
					}
					if (effect != BlastGore.Ordinary) EmitBlastGore(b, x, y, gore, force);
					changed++;
				}
			}
			if (wingSkip > 0)
				b.SkipPixels(wingSkip);
		}
		if (host != null)
			changed += TakeFromHost(host, createMaterial, allowHostLiquid);
		WakeAround(icx, icy, (int)MathF.Ceiling(b.Radius) + 3);
		return changed;
	}

	// The native pass runs in the same y/x traversal as hole creation and shares its RNG.
	private void ScorchPixel(Blast b, CellChunk c, int x, int y, int i, ushort material, int sector, int d2,
		float reach2, float r2, float outer2, bool checkBody, ref float hostAmount, Func<uint, uint, uint> scorch)
	{
		bool solid = c != null && c.IsSolidAt(x & CellChunk.Mask, y & CellChunk.Mask);
		ushort m = solid ? c.SolidMatAt(i) : material;
		bool body = !solid && m == 0 && checkBody && BodyStainable(x, y);
		if (!body && (m == 0 || !Rules.Stainable[m] || !solid && !Rules.Sand[m])) return;
		float amount = CellStains.ScorchAmount(b.Rand(), sector, b.ScorchOffset, d2, reach2, r2, outer2, b.ScorchTable);
		if (amount <= 0) return;
		if (body || solid) {
			if (body && ScorchBody != null) {
				ScorchBody(x, y, amount);
				return;
			}
			hostAmount = amount;
			(body ? RecolourBody : RecolourSolid)?.Invoke(x, y, scorch);
			return;
		}
		uint made = MadeColourAt(c, i);
		uint shown = c.ColourStainAt(i) is var tint and not 0 ? tint : made;
		uint next = CellStains.Scorch(shown, amount);
		if (next == shown) return;
		c.SetStain(i, next == made ? 0 : next);
		c.RenderDirty = true;
	}

	/// <summary>Explodes with rays cast here and now; (cx, cy) is the centre cell.</summary>
	public int Explode(int cx, int cy, float radius, int maxDurability, ushort createMaterial = 0, int createPercent = 0,
		int rayEnergy = Blast.DefaultRayEnergy, bool holeDestroyLiquid = false) =>
		Explode(CastBlast(cx + 0.5f, cy + 0.5f, radius, maxDurability, rayEnergy), createMaterial, createPercent, holeDestroyLiquid);

	internal static (float x, float y) PixelForce(Blast b, int dx, int dy)
	{
		uint first = Blast.Advance(b.PixelImpulseSeed), second = Blast.Advance(first), third = Blast.Advance(second);
		static float Unit(uint state) => ((state >> 16) & (uint)NoitaRandom.LcgMask) / NoitaRandom.LcgScale;
		float d = MathF.Sqrt(dx * dx + dy * dy);
		float ux = d > 0 ? dx / d : 0, uy = d > 0 ? dy / d : 0;
		float ex = Unit(first) * 0.2f - 0.1f, ey = Unit(second) * 0.2f - 0.1f;
		float k = Unit(third) * 100f + 100f;
		return (k * (ex + ux), k * (ey + uy));
	}

	internal static (float vx, float vy) ShardVelocity(Blast b, (float bx, float by) force, bool liquid)
	{
		var (bx, by) = force;
		float jy = 1 + b.Rand01() * 0.7f - 0.35f, jx = 1 + b.Rand01() * 0.7f - 0.35f;
		if (liquid)
			return (0.5f * bx * jx / WorldScale.TicksPerSecondF, -0.5f * MathF.Abs(by) * jy / WorldScale.TicksPerSecondF);
		return (bx * jx / WorldScale.TicksPerSecondF, by * jy / WorldScale.TicksPerSecondF);
	}

	internal bool MakeBlastCell(Blast b, int x, int y, ushort material)
	{
		if (!Set(x, y, material)) return false;
		AdvanceBlastAfterBirth(b, material);
		return true;
	}

	private void AdvanceBlastAfterBirth(Blast b, ushort material)
	{
		// Burnable-cell initialization reads the global stream only for a naturally burning definition. Birth age and gas
		// direction use the creating world's stream.
		if (Rules?.OnFireByDefault[material] ?? M.Kind[material] == CellKind.Fire)
			b.Rand();
	}

	private readonly record struct HostTake(int X, int Y, ushort Material, byte What, float VX, float VY, CellBirth Birth)
	{
		public const byte Throw = 0, Break = 1, Make = 2;
	}

	[ThreadStatic] private static Dictionary<long, List<HostTake>> t_hostTakesByTile;
	[ThreadStatic] private static Stack<List<HostTake>> t_hostTakeListPool;

	/// <summary>
	/// Host liquid cells a blast took: per tile, a whole cell's worth each, as far as the tile holds whole cells (the rest
	/// stays the host's). Thrown ones fly as liquid and land, destroyed ones (hole_destroy_liquid) are gone as pieces in
	/// <see cref="Shards"/>, made ones become the blast's material.
	/// </summary>
	private int TakeFromHost(List<HostTake> takes, ushort createMaterial, Func<int, int, bool> allowHostLiquid)
	{
		if (Liquids == null || Rules == null || takes.Count == 0)
			return 0;
		int changed = 0;
		Dictionary<long, List<HostTake>> byTile = t_hostTakesByTile;
		t_hostTakesByTile = null;
		byTile ??= new Dictionary<long, List<HostTake>>();
		Stack<List<HostTake>> pool = t_hostTakeListPool ??= new Stack<List<HostTake>>();
		try {
			foreach (HostTake t in takes) {
				long key = (long)(t.Y >> WorldScale.TileBits) << 32 | (uint)(t.X >> WorldScale.TileBits);
				if (!byTile.TryGetValue(key, out List<HostTake> l)) {
					l = pool.Count > 0 ? pool.Pop() : new List<HostTake>();
					byTile[key] = l;
				}
				l.Add(t);
			}
			foreach (var (key, list) in byTile) {
				int tx = (int)(uint)key, ty = (int)(key >> 32);
				if (allowHostLiquid != null && !allowHostLiquid(tx, ty))
					continue;
				byte kind = Liquids.LiquidAt(tx, ty, out byte amount);
				bool protectedKind = Rules.IsProtectedHostLiquidKind(kind);
				int takeCount = 0;
				if (protectedKind) {
					for (int k = 0; k < list.Count; k++)
						if (list[k].What == HostTake.Throw)
							list[takeCount++] = list[k];
				}
				else {
					takeCount = list.Count;
				}
				int n = Math.Min(takeCount, amount / WorldScale.LiquidPerPixel);
				if (kind == 0 || n <= 0)
					continue;
				SetHostLiquid(tx, ty, amount - n * WorldScale.LiquidPerPixel > 0 ? kind : (byte)0, (byte)(amount - n * WorldScale.LiquidPerPixel));
				for (int k = 0; k < n; k++) {
					HostTake t = list[k];
					if (t.What == HostTake.Make)
						SetFromFactory(t.X, t.Y, createMaterial, ref FactoryRandom, prepared: t.Birth);
					else if (t.What == HostTake.Throw)
						Particles.Add(t.X + 0.5f, t.Y + 0.5f, t.VX, t.VY, t.Material, thrown: true, spent: true, bounded: true);
					else
						Shards.Add(new Shard(t.X + 0.5f, t.Y + 0.5f, t.VX, t.VY, t.Material));
					changed++;
				}
			}
			return changed;
		}
		finally {
			foreach (List<HostTake> list in byTile.Values) {
				list.Clear();
				if (pool.Count < 64)
					pool.Push(list);
			}
			byTile.Clear();
			t_hostTakesByTile ??= byTile;
		}
	}
}
