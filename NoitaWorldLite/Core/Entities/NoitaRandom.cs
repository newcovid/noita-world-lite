using System;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Noita's own random numbers (verified Noita behavior): a Park–Miller generator (× 16807 mod 2³¹ − 1, Schrage's
/// split in 32-bit integers) whose state is a double. SetRandomSeed(x, y) mixes x, y and the seed (world seed +
/// NEW_GAME_PLUS_COUNT) into a state; Random and Randomf draw from it; the procedural calls seed a fresh state the
/// same way each time. Results that Noita rounds to float are rounded here too.
/// </summary>
public sealed class NoitaRandom
{
	private const double Unit = 4.656612875e-10; // 1 / (2³¹ − 1) as Noita stores it
	public const uint EngineMultiplier = 0x343fdu, EngineIncrement = 0x269ec3u;
	public const int LcgMask = 0x7fff;
	public const float LcgScale = 32767f;

	private static readonly ulong[] AdvanceMulAdd256 = BuildAdvanceTable();

	private static ulong[] BuildAdvanceTable()
	{
		var table = new ulong[256];
		unchecked {
			uint mul = 1u, add = 0u;
			for (int i = 0; i < 256; i++) {
				table[i] = ((ulong)add << 32) | mul;
				mul *= EngineMultiplier;
				add = add * EngineMultiplier + EngineIncrement;
			}
		}
		return table;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static uint EngineAdvance(uint state) => unchecked(state * EngineMultiplier + EngineIncrement);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static uint EngineAdvanceSteps(uint state, uint steps)
	{
		if (steps < 256u) {
			ulong packed = AdvanceMulAdd256[steps];
			return unchecked(state * (uint)packed + (uint)(packed >> 32));
		}
		unchecked {
			uint curMul = EngineMultiplier, curAdd = EngineIncrement;
			uint accMul = 1u, accAdd = 0u;
			while (steps != 0) {
				if ((steps & 1u) != 0) {
					accMul *= curMul;
					accAdd = accAdd * curMul + curAdd;
				}
				curAdd *= curMul + 1u;
				curMul *= curMul;
				steps >>= 1;
			}
			return state * accMul + accAdd;
		}
	}

	private double _state = 1;
	private readonly Func<int> _newGamePlus;

	/// <param name="newGamePlus">SessionNumbers NEW_GAME_PLUS_COUNT, which SetRandomSeed and the procedural calls add to the world seed.</param>
	public NoitaRandom(Func<int> newGamePlus = null) => _newGamePlus = newGamePlus;

	/// <summary>The world's seed (Noita's is 32 bits: the low 32 bits are used).</summary>
	public long WorldSeed { get; set; }

	/// <summary>Exact cursor after the preceding gameplay draw. Kept with the frame of a cast checkpoint.</summary>
	internal double Cursor {
		get => _state;
		set {
			if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
			_state = value;
		}
	}

	/// <summary>One 15-bit draw from the native engine LCG stream. Lua uses its own state.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int EngineRoll15(ref uint state)
	{
		state = EngineAdvance(state);
		return (int)((state >> 16) & (uint)LcgMask);
	}

	/// <summary>Whether the native engine cursor reaches a state within a bounded number of draws.</summary>
	internal static bool EngineContinues(uint from, uint to, uint limit)
	{
		unchecked {
			uint multiplier = EngineMultiplier, increment = EngineIncrement, draws = 0;
			// Jump by powers of two. A jump changes the corresponding low bit and preserves the lower bits.
			for (uint bit = 1; from != to && bit != 0 && bit <= limit; bit <<= 1) {
				if (((from ^ to) & bit) != 0) {
					from = from * multiplier + increment;
					draws |= bit;
				}
				increment *= multiplier + 1;
				multiplier *= multiplier;
			}
			return from == to && draws <= limit;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static float EngineUnit(ref uint state) => EngineRoll15(ref state) / LcgScale;

	/// <summary>The native pass draws an integer from the inclusive bounds, or returns a fixed bound without advancing.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int EngineRange(ref uint state, int first, int second)
	{
		if (first == second) return first;
		int min = Math.Min(first, second);
		long count = (long)Math.Max(first, second) - min + 1;
		return min + (int)(EngineRoll15(ref state) % count);
	}

	/// <summary>What SetRandomSeed and ProceduralRandom seed with: world seed + NEW_GAME_PLUS_COUNT.</summary>
	public uint Seed => unchecked((uint)WorldSeed + (uint)(_newGamePlus?.Invoke() ?? 0));

	public void SetSeed(double x, double y) => _state = Seeded(x, y, Seed);

	/// <summary>Random(): the next number in [0, 1), rounded to float as Noita returns it.</summary>
	public double Next() => (float)(Step(ref _state) * Unit);

	/// <summary>Random(a, b): an integer in [a, b].</summary>
	public int Next(int a, int b) => Range(ref _state, a, b);

	/// <summary>Randomf(a, b): a + (b − a) × the next number, in float.</summary>
	public float NextRange(float a, float b) => RangeF(ref _state, a, b);

	/// <summary>ProceduralRandom(x, y): the first number of a state seeded by (x, y), at double precision.</summary>
	public static double Procedural(double x, double y, uint seed)
	{
		double s = Seeded(x, y, seed);
		return Step(ref s) * Unit;
	}

	/// <summary>ProceduralRandomi and ProceduralRandom with an integer upper bound: an integer in [a, b].</summary>
	public static int ProceduralInt(double x, double y, uint seed, int a, int b)
	{
		double s = Seeded(x, y, seed);
		return Range(ref s, a, b);
	}

	/// <summary>ProceduralRandomf(x, y, a, b) (and ProceduralRandom with four arguments): a float in [a, b).</summary>
	public static float ProceduralRange(double x, double y, uint seed, float a, float b)
	{
		double s = Seeded(x, y, seed);
		return RangeF(ref s, a, b);
	}

	/// <summary>A state seeded as Noita's SetRandomSeed: GetRandomAction seeds one with world seed + its offset.</summary>
	public static double Seeded(double x, double y, uint seed)
	{
		unchecked {
			uint a = seed ^ 0x93262e6f;
			double xs = (a & 0xfff) + x, ys = (a >> 12 & 0xfff) + y;
			uint e = Truncate(xs * 134217727.0);
			double r = Math.Abs(ys) < 102400.0 && Math.Abs(xs) > 1.0 ? (ys * 3483.328 + e) * ys : ys * 134217727.0;
			uint f = Truncate(r);
			double s = Mix(e, f, seed) / 4294967295.0 * 2147483639.0 + 1.0;
			if (s >= 2147483647.0)
				s *= 0.5;
			Step(ref s);
			for (uint k = seed & 3; k != 0; k--)
				Step(ref s);
			return s;
		}
	}

	/// <summary>One step of the generator: the new state as an integer in [1, 2³¹ − 1).</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int Step(ref double state)
	{
		unchecked {
			int i = (int)state;
			int n = i * 16807 + i / 127773 * -0x7fffffff;
			if (n < 1)
				n += 0x7fffffff;
			state = n;
			return n;
		}
	}

	/// <summary>Random(a, b) on a state: a − (int)((b − a + 1) × next × −1 / (2³¹ − 1)), in 32-bit integers as Noita.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int Range(ref double state, int a, int b)
	{
		unchecked {
			int n = Step(ref state);
			return a - ToInt((double)(b - a + 1) * n * -Unit);
		}
	}

	/// <summary>Randomf(a, b) on a state: (float)(next) × (b − a) + a, all in float.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static float RangeF(ref double state, float a, float b)
	{
		int n = Step(ref state);
		return (float)(n * Unit) * (b - a) + a;
	}

	/// <summary>
	/// RandomDistribution's sampler (on <paramref name="state"/>): up to 100 tries of a candidate x and a roll b, both
	/// floats of the next number; x is taken when b &lt; (1 − |x − mean|) × baseline, or, within 0.5 of the mean, when b ≤
	/// sin((0.5 − mean + x) × 3.1415925)^sharpness. After 100 misses, the next number.
	/// </summary>
	public static float Distribution(ref double state, float mean, float sharpness, float baseline)
	{
		float pi = BitConverter.Int32BitsToSingle(0x40490e56); // Noita's 3.1415925
		for (int k = 0; k < 100; k++) {
			double t = state;
			int n1 = Step(ref t);
			float x = (float)(n1 * Unit) + 0f;
			double u = n1;
			int n2 = Step(ref u);
			state = n2;
			float b = (float)(n2 * Unit) + 0f;
			float d = (float)Math.Abs((double)(x - mean));
			if ((1f - d) * baseline > b)
				return x;
			if (d < 0.5f) {
				float v = (float)Math.Pow((float)Math.Sin((0.5f - mean + x) * pi), sharpness);
				if (v >= b)
					return x;
			}
		}
		return (float)(Step(ref state) * Unit) + 0f;
	}

	/// <summary>RandomDistribution(min, max, mean, sharpness, baseline) on this generator: an integer in [min, max].</summary>
	public int Distribution(int min, int max, int mean, float sharpness = 1f, float baseline = 0.005f)
	{
		if (sharpness == 0f)
			return Next(min, max);
		unchecked {
			int span = max - min;
			float m = (float)(mean - min) / span;
			float x = Distribution(ref _state, m, sharpness, baseline);
			return (int)MathF.Round(x * span, MidpointRounding.AwayFromZero) + min;
		}
	}

	/// <summary>RandomDistributionf(min, max, mean, sharpness, baseline): a float in [min, max].</summary>
	public float Distribution(float min, float max, float mean, float sharpness = 1f, float baseline = 0.005f)
	{
		if (sharpness == 0f)
			return NextRange(min, max);
		float span = max - min;
		return Distribution(ref _state, (mean - min) / span, sharpness, baseline) * span + min;
	}

	/// <summary>Noita's double → integer conversion: truncation to 64 bits with the low 32 kept; 0 when out of range.</summary>
	private static uint Truncate(double v) =>
		double.IsNaN(v) || v >= 9.223372036854776e18 || v < -9.223372036854776e18 ? 0u : unchecked((uint)(long)v);

	/// <summary>Double → 32-bit signed integer truncation, returning int.MinValue when out of range.</summary>
	private static int ToInt(double v) => double.IsNaN(v) || v >= 2147483648.0 || v <= -2147483649.0 ? int.MinValue : (int)v;

	/// <summary>The seed mix (Bob Jenkins' 96-bit mix) of the two halves of the position and the seed.</summary>
	private static uint Mix(uint a, uint b, uint c)
	{
		unchecked {
			a = a - b - c ^ c >> 13;
			b = b - a - c ^ a << 8;
			c = c - a - b ^ b >> 13;
			a = a - b - c ^ c >> 12;
			b = b - a - c ^ a << 16;
			c = c - a - b ^ b >> 5;
			a = a - b - c ^ c >> 3;
			b = b - a - c ^ a << 10;
			return c - a - b ^ b >> 15;
		}
	}
}
