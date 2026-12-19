using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace NoitaWorld.Core.Data;

/// <summary>Finds the player's own Noita installation (Steam app 881100).</summary>
public static class NoitaInstall
{
	public const string SteamAppId = "881100";

	/// <summary>Returns the Noita install directory (the one containing data/data.wak), or null.</summary>
	public static string Locate(string overridePath = null)
	{
		foreach (string dir in Candidates(overridePath)) {
			try {
				if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "data", "data.wak")))
					return Path.GetFullPath(dir);
			}
			catch (Exception) {
				// ignore malformed candidates
			}
		}
		return null;
	}

	private static IEnumerable<string> Candidates(string overridePath)
	{
		if (!string.IsNullOrWhiteSpace(overridePath))
			yield return overridePath.Trim().Trim('"');
		string env = Environment.GetEnvironmentVariable("NOITA_INSTALL_DIR");
		if (!string.IsNullOrWhiteSpace(env))
			yield return env;
		foreach (string steam in SteamRoots().Distinct(StringComparer.OrdinalIgnoreCase))
			foreach (string library in SteamLibraries(steam))
				yield return Path.Combine(library, "steamapps", "common", "Noita");
	}

	private static IEnumerable<string> SteamRoots()
	{
		if (OperatingSystem.IsWindows()) {
			foreach (string key in new[] { @"HKEY_CURRENT_USER\Software\Valve\Steam", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam" }) {
				string value = null;
				try {
					value = (Microsoft.Win32.Registry.GetValue(key, "SteamPath", null) ?? Microsoft.Win32.Registry.GetValue(key, "InstallPath", null)) as string;
				}
				catch (Exception) {
				}
				if (!string.IsNullOrEmpty(value))
					yield return value.Replace('/', Path.DirectorySeparatorChar);
			}
			string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
			if (programFiles.Length == 0)
				programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
			if (programFiles.Length != 0)
				yield return Path.Combine(programFiles, "Steam");
		}
		string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		yield return Path.Combine(home, ".local", "share", "Steam");
		yield return Path.Combine(home, ".steam", "steam");
		yield return Path.Combine(home, "Library", "Application Support", "Steam");
	}

	private static IEnumerable<string> SteamLibraries(string steamRoot)
	{
		var libraries = new List<string> { steamRoot };
		string vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
		try {
			if (File.Exists(vdf)) {
				foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s*\"([^\"]+)\""))
					libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
			}
		}
		catch (Exception) {
		}
		return libraries;
	}

	/// <summary>The Steam workshop id of "Better Chinese" (完全汉化, 伟大之作汉化组), the Chinese translation mod the names follow.</summary>
	public const string BetterChineseWorkshopId = "1999805551";

	internal const int MaxTranslationCsvBytes = 16 * 1024 * 1024;

	internal static string ReadBetterChineseCsv(string installDir, out Exception failure)
	{
		failure = null;
		try {
			string path = BetterChineseCsv(installDir);
			if (path == null)
				return null;
			using var stream = File.OpenRead(path);
			long length = stream.Length;
			if (length > MaxTranslationCsvBytes)
				throw new InvalidDataException("Better Chinese CSV exceeds 16 MB limit.");
			using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
			return reader.ReadToEnd();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
			failure = ex;
			return null;
		}
	}

	/// <summary>
	/// The csv of the Better Chinese translation mod in the player's install, if it is there: subscribed in the Noita
	/// library's workshop folder, or copied into Noita's mods folder.
	/// </summary>
	public static string BetterChineseCsv(string installDir)
	{
		if (string.IsNullOrEmpty(installDir))
			return null;
		foreach (string dir in new[] {
			Path.Combine(installDir, "..", "..", "workshop", "content", SteamAppId, BetterChineseWorkshopId),
			Path.Combine(installDir, "mods", "better_chinese"),
		}) {
			string csv = Path.GetFullPath(Path.Combine(dir, "data", "translations", "common_base.csv"));
			if (File.Exists(csv))
				return csv;
		}
		return null;
	}
}
