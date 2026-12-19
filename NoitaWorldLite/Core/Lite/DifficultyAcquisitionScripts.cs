using System;
using System.IO;
using System.Text.RegularExpressions;

namespace NoitaWorld.Core.Lite;

/// <summary>Difficulty's acquisition changes, without touching existing inventories or copied native script bodies.</summary>
public static class DifficultyAcquisitionScripts
{
	public const string MoneyScript = "data/scripts/items/drop_money.lua";
	public const string KolmiScript = "data/entities/animals/boss_centipede/boss_centipede_update.lua";
	private static readonly Regex HealthRead = new("""(?m)^(?<prefix>[ \t]*local[ \t]+health[ \t]*=[ \t]*tonumber[ \t]*\([ \t]*ComponentGetValue2?[ \t]*\([ \t]*comp[ \t]*,[ \t]*["']max_hp["'][ \t]*\)[ \t]*\))(?<nightmare>[ \t]*\*[ \t]*(?:0\.25|\.25))?(?<suffix>[ \t]*(?:--[^\r\n]*)?)(?=\r?$)""", RegexOptions.CultureInvariant);
	private static readonly Regex KolmiRoundRead = new("""(?m)^(?<prefix>[ \t]*local[ \t]+newgame_n[ \t]*=[ \t]*tonumber[ \t]*\([ \t]*SessionNumbersGetValue[ \t]*\([ \t]*["']NEW_GAME_PLUS_COUNT["'][ \t]*\)[ \t]*\))(?<adapted>[ \t]*\+[ \t]*1)?(?<suffix>[ \t]*(?:--[^\r\n]*)?)(?=\r?$)""", RegexOptions.CultureInvariant);

	public static bool CanAcquirePerk(string id, bool nightmare) => !nightmare || id != "INVISIBILITY";
	public static bool CanAcquireFlaskMaterial(string material, bool nightmare) =>
		!nightmare || !string.Equals(material, "magic_liquid_invisibility", StringComparison.Ordinal);

	/// <summary>
	/// The installed Nightmare override computes floor(max_hp × .25), with its existing minimum of one. Patch that
	/// single read in the current base script, retaining its Greed curse, large nuggets and exploding-gold callbacks.
	/// The caller changes the Lua cache variant when the effective difficulty changes.
	/// </summary>
	public static string Transform(string file, string source, bool nightmare)
	{
		if (!nightmare || !string.Equals(file?.Replace('\\', '/').TrimStart('/'), MoneyScript, StringComparison.Ordinal)) return source;
		if (source == null) throw new ArgumentNullException(nameof(source));
		MatchCollection matches = HealthRead.Matches(source);
		if (matches.Count != 1) throw new InvalidDataException("Installed drop_money.lua must have one recognizable max_hp read for Nightmare acquisition.");
		Match match = matches[0];
		if (match.Groups["nightmare"].Success) return source;
		return source[..match.Index] + match.Groups["prefix"].Value + " * 0.25" + match.Groups["suffix"].Value + source[(match.Index + match.Length)..];
	}

	/// <summary>Kolmi's existing initializer uses one combat round in NG+ mode while the actual session stays intact.</summary>
	public static string TransformKolmi(string file, string source, bool ngPlusCombat)
	{
		if (!ngPlusCombat || !string.Equals(file?.Replace('\\', '/').TrimStart('/'), KolmiScript, StringComparison.Ordinal)) return source;
		if (source == null) throw new ArgumentNullException(nameof(source));
		MatchCollection matches = KolmiRoundRead.Matches(source);
		if (matches.Count != 1) throw new InvalidDataException("Installed Kolmi update script needs one recognizable local NG+ count read for its combat adapter.");
		Match match = matches[0];
		if (match.Groups["adapted"].Success) return source;
		return source[..match.Index] + match.Groups["prefix"].Value + " + 1" + match.Groups["suffix"].Value + source[(match.Index + match.Length)..];
	}
}
