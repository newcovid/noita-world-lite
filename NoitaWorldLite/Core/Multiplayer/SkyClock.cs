using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// The main world's sky as the sub-worlds follow it (MP S5): the clock, the moon, blood moon and eclipse, rain, wind,
/// clouds and the sandstorm. <see cref="Turns"/> counts the main world's dawns and dusks, so a following world can make the
/// same turns itself.
/// </summary>
public sealed class SkyState
{
	public const int MaxFields = 64, MaxName = 64;

	public double Time { get; set; }
	public bool Day { get; set; }
	public long Turns { get; set; }
	public Dictionary<string, double> Numbers { get; } = new(StringComparer.Ordinal);
	public Dictionary<string, bool> Flags { get; } = new(StringComparer.Ordinal);

	public void Write(BinaryWriter w)
	{
		if (Numbers.Count + Flags.Count > MaxFields) throw new InvalidDataException("sky fields");
		w.Write(Time); w.Write(Day); w.Write(Turns);
		w.Write((byte)Numbers.Count);
		foreach (var (name, value) in Numbers) { Protocol.Text(w, name, MaxName); w.Write(value); }
		w.Write((byte)Flags.Count);
		foreach (var (name, value) in Flags) { Protocol.Text(w, name, MaxName); w.Write(value); }
	}

	public static SkyState Read(BinaryReader r)
	{
		var s = new SkyState { Time = Finite(r), Day = r.ReadBoolean(), Turns = r.ReadInt64() };
		if (s.Turns < 0) throw new InvalidDataException("sky turns");
		int n = r.ReadByte();
		if (n > MaxFields) throw new InvalidDataException("sky fields");
		for (int i = 0; i < n; i++) s.Numbers[Protocol.Text(r, MaxName)] = Finite(r);
		int f = r.ReadByte();
		if (n + f > MaxFields) throw new InvalidDataException("sky fields");
		for (int i = 0; i < f; i++) s.Flags[Protocol.Text(r, MaxName)] = r.ReadBoolean();
		return s;
	}

	private static double Finite(BinaryReader r)
	{
		double v = r.ReadDouble();
		if (!double.IsFinite(v) || Math.Abs(v) > 1e9) throw new InvalidDataException("sky value");
		return v;
	}
}

/// <summary>How a world that follows the main world's sky keeps its own clock.</summary>
public static class SkyRules
{
	/// <summary>Terraria's day and night lengths (ticks of <c>Main.time</c>).</summary>
	public const double DayLength = 54000, NightLength = 32400;

	/// <summary>The latest time a following world may reach on its own: it turns to day or night only with the main world.</summary>
	public static double Hold(double time, bool day, double rate)
	{
		double limit = (day ? DayLength : NightLength) - 4 * Math.Max(1, Math.Abs(rate)) - 10;
		return Math.Min(time, Math.Max(0, limit));
	}

	/// <summary>The dawns and dusks a following world makes to catch up (none the first time it hears the main world).</summary>
	public static int TurnsBehind(long? local, long main) => local is { } l ? (int)Math.Clamp(main - l, 0, 4) : 0;
}
