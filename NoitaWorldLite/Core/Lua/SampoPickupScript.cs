using System.Text.RegularExpressions;

namespace NoitaWorld.Core.Lua;

/// <summary>The fusion keeps the native zero-kill branch instead of the installed script's unconditional fight override.</summary>
public static class SampoPickupScript
{
	public const string File = "data/entities/animals/boss_centipede/sampo_pickup.lua";
	private static readonly Regex Override = new(@"(?m)^[\t ]*fight_player[\t ]*=[\t ]*true[\t ]*\r?$", RegexOptions.CultureInvariant);
	private static bool _logged;
	public static string Adapt(string file, string source)
	{
		if (file != File || !source.Contains("StatsGetValue(\"enemies_killed\")") || !source.Contains("fight_player = false")) return source;
		if (Override.Matches(source).Count != 1) return source;
		if (!_logged) {
			_logged = true;
			LuaHost.Log("Sampo pickup: preserving the zero-kill branch in the installed script.");
		}
		return Override.Replace(source, "");
	}
}
