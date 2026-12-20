using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Owner-only satiety and the independent Food Clock HUD cues.</summary>
internal readonly record struct PerkSatietyState(int Food, int DigestTicks, bool Active, bool Warning, long SampledAt,
	SatietyHints Hints = default)
{
	internal const int Capacity = 60 * 60 * 6;
	internal const int FoodClockStart = Capacity * 3 / 4;
	internal const int NativeFoodCap = Capacity * 9 / 10;
	internal const double TerrariaHoneySatietyMultiplier = 3.0;
	private const int StockCapacity = 7500, SatietyPerCell = 6;
	internal const int DigestDuration = 400;
	internal const int NormalDigestDuration = 600;
	internal const int Choking = Capacity * 150 / 100, Bursting = Capacity * 175 / 100, LastSurvivable = Capacity * 199 / 100;
	internal const int WarningFreshMilliseconds = 250;
	private const byte ActiveFlag = 1, WarningFlag = 2;

	internal bool Visible => Food > 0 || Hints != default;
	internal static int Duration(bool foodClock) => foodClock ? DigestDuration : NormalDigestDuration;
	internal static int Percent(int food) => (int)(((long)food * 100 + Capacity - 1) / Capacity);

	internal static int IconIndex(int food) => food switch {
		>= Bursting => 6,
		>= Choking => 5,
		>= Capacity * 140 / 100 => 4,
		>= Capacity => 3,
		>= Capacity * 9 / 10 => 2,
		>= Capacity / 4 => 1,
		_ => 0,
	};

	// Original FOOD_CLOCK treats the nominal 27% boundary as a warning.
	internal static bool Warns(int food) => food > 0 && (long)food * 100 <= Capacity * 27;
	internal static bool Lethal(int food) => food > LastSurvivable;
	internal static double OvereatingDamage(int food, double consumedCells, double hp, double maximum) => food switch {
		> LastSurvivable => hp,
		> Choking => Math.Min(consumedCells * .002, Math.Max(0, hp - .05 * maximum)),
		_ => 0,
	};

	internal static int LiquidFood(int food, double cells) =>
		cells > 0 ? Math.Max(food, FromStock(ToStock(food) + (long)(cells * SatietyPerCell))) : food;

	internal static int NativeFood(int food, int strength, bool foodClock)
	{
		if (strength <= 0) return food;
		long next = (long)food + (long)Capacity * strength / 4;
		if (!foodClock)
			return food >= NativeFoodCap ? food : (int)Math.Min(NativeFoodCap, next);
		return (int)Math.Min(int.MaxValue, next);
	}

	internal static int Digest(int food, uint frame, uint? fedAt, int delay, bool foodClock)
	{
		if (food <= 0 || frame % (foodClock ? 3u : 5u) != 0 ||
			fedAt is { } start && unchecked(frame - start) <= (uint)delay) return food;
		return Math.Min(food - 1, FromStock(Math.Max(0, ToStock(food) - 1)));
	}

	private static long ToStock(int food) => ((long)food * StockCapacity + Capacity / 2) / Capacity;
	private static int FromStock(long food) => (int)Math.Min(int.MaxValue, (food * Capacity + StockCapacity / 2) / StockCapacity);

	internal int AgedDigest(double milliseconds) => Math.Max(0, DigestTicks - (int)(milliseconds * 60 / 1000));

	internal void Write(BinaryWriter writer)
	{
		writer.Write(Food);
		writer.Write((ushort)DigestTicks);
		writer.Write((byte)((Active ? ActiveFlag : 0) | (Warning ? WarningFlag : 0)));
		writer.Write(SampledAt);
		writer.Write(Hints.Slow);
		writer.Write(Hints.Damage);
		writer.Write(Hints.Burst);
	}

	internal static PerkSatietyState Read(BinaryReader reader)
	{
		int food = reader.ReadInt32(), digest = reader.ReadUInt16();
		byte flags = reader.ReadByte();
		long sampledAt = reader.ReadInt64();
		var hints = new SatietyHints(reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
		Protocol.End(reader);
		bool active = (flags & ActiveFlag) != 0, warning = (flags & WarningFlag) != 0;
		var state = new PerkSatietyState(food, digest, active, warning, sampledAt, hints);
		if (food < 0 || digest > NormalDigestDuration || (flags & ~(ActiveFlag | WarningFlag)) != 0 || sampledAt < 0 || !hints.Valid ||
			(!state.Visible && digest != 0) || (warning && (!active || !Warns(food))))
			throw new InvalidDataException("perk satiety");
		return state;
	}
}

internal readonly record struct SatietySave(int Food, int DigestTicks, bool FoodClockGranted, double MammiDose = 0, byte MatterPotionGifts = 0)
{
	internal static SatietySave Restore(int food, int digestTicks, bool foodClockGranted, double mammiDose = 0, int matterPotionGifts = 0)
	{
		food = Math.Max(0, food);
		return new(food, food > 0 ? Math.Clamp(digestTicks, 0, PerkSatietyState.NormalDigestDuration) : 0,
			foodClockGranted, double.IsFinite(mammiDose) ? Math.Max(0, mammiDose) : 0, (byte)(matterPotionGifts & 3));
	}

	internal SatietySave GrantFoodClock() => FoodClockGranted ? this :
		this with { Food = Math.Max(Food, PerkSatietyState.FoodClockStart), FoodClockGranted = true };
}

internal readonly record struct SatietyHints(byte Slow, byte Damage, byte Burst)
{
	private const byte Lease = 62;
	internal bool Valid => Slow <= Lease + 1 && Damage <= Lease && Burst <= Lease;
	internal bool Has(string id) => id switch {
		"INGESTION_MOVEMENT_SLOWER" => Slow > 1,
		"INGESTION_DAMAGE" => Damage != 0,
		"INGESTION_EXPLODING" => Burst != 0,
		_ => false,
	};
	// The slowdown effect remains for one update after its icon leaves the rail.
	internal SatietyHints Refresh(int food) => new(food >= PerkSatietyState.Capacity ? (byte)(Lease + 1) : Slow,
		food >= PerkSatietyState.Choking ? Lease : Damage, food >= PerkSatietyState.Bursting ? Lease : Burst);
	internal SatietyHints Age(uint elapsed) => new(Left(Slow, elapsed), Left(Damage, elapsed), Left(Burst, elapsed));
	private static byte Left(byte value, uint elapsed) => elapsed >= value ? (byte)0 : (byte)(value - elapsed);
}
