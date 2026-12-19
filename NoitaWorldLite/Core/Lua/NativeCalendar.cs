using System;
using MoonSharp.Interpreter;

namespace NoitaWorld.Core.Lua;

internal static class NativeCalendar
{
	// GameGetDateAndTimeLocal indexes the installed calendar tables and clamps outside 2021–2039.
	private static readonly byte[] JuhannusDays = [25, 24, 23, 21, 20, 19, 25, 23, 22, 21, 20, 25, 24, 23, 22, 20, 19, 25, 24];
	private static readonly (byte Month, byte Day)[] MammiDates = [
		(3, 28), (4, 10), (4, 2), (3, 24), (4, 13), (3, 29), (3, 21), (4, 9), (3, 25), (4, 14),
		(4, 6), (3, 21), (4, 10), (4, 2), (3, 18), (4, 6), (3, 29), (4, 18), (4, 3),
	];

	internal static DynValue LocalTime(DateTime date)
	{
		int year = Math.Clamp(date.Year - 2021, 0, JuhannusDays.Length - 1);
		var mammi = MammiDates[year];
		return DynValue.NewTuple(DynValue.NewNumber(date.Year), DynValue.NewNumber(date.Month), DynValue.NewNumber(date.Day),
			DynValue.NewNumber(date.Hour), DynValue.NewNumber(date.Minute), DynValue.NewNumber(date.Second),
			DynValue.NewBoolean(date.Month == 6 && date.Day == JuhannusDays[year]),
			DynValue.NewBoolean(date.Month == mammi.Month && date.Day == mammi.Day));
	}
}
