using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Lite;

/// <summary>Installed Nightmare item and blood rules, with the current installation's potion-capacity support.</summary>
public sealed class NightmareGameplayScripts
{
	public const string Potion = "data/scripts/items/potion.lua";
	public const string PotionAppend = "mods/nightmare/files/potion_appends.lua";
	public const string MagicNumbers = "mods/nightmare/files/magic_numbers.xml";
	private readonly string _potion;
	private readonly Dictionary<string, string> _magic;
	public int BloodMin { get; }
	public int BloodMax { get; }
	public float CorpseBloodMultiplier { get; }

	public NightmareGameplayScripts(NoitaVfs vfs)
	{
		ArgumentNullException.ThrowIfNull(vfs);
		_potion = PotionSource(vfs.ReadText(Potion), vfs.ReadText(PotionAppend));
		var root = EntityXml.ParseXml(vfs.ReadText(MagicNumbers))
			?? throw new InvalidDataException("Installed Nightmare blood constants XML is invalid.");
		_magic = root.Attributes()
			.Where(a => a.Name.LocalName is "DAMAGE_BLOOD_AMOUNT_MIN" or "DAMAGE_BLOOD_AMOUNT_MAX" or "RAGDOLL_BLOOD_MULTIPLIER")
			.ToDictionary(a => a.Name.LocalName, a => a.Value, StringComparer.Ordinal);
		if (_magic.Count != 3 ||
			!int.TryParse(_magic["DAMAGE_BLOOD_AMOUNT_MIN"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bloodMin) ||
			!int.TryParse(_magic["DAMAGE_BLOOD_AMOUNT_MAX"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int bloodMax) ||
			!float.TryParse(_magic["RAGDOLL_BLOOD_MULTIPLIER"], NumberStyles.Float, CultureInfo.InvariantCulture, out float corpseBloodMultiplier) ||
			bloodMin < 0 || bloodMax < bloodMin || !float.IsFinite(corpseBloodMultiplier) || corpseBloodMultiplier < 0)
			throw new InvalidDataException("Installed Nightmare blood constants are invalid.");
		BloodMin = bloodMin;
		BloodMax = bloodMax;
		CorpseBloodMultiplier = corpseBloodMultiplier;
	}

	/// <summary>
	/// Loads optional loose Nightmare potion and blood rules when present, returning false without throwing when absent or invalid.
	/// <paramref name="error"/> is null when the optional files are simply absent from the installation.
	/// </summary>
	public static bool TryLoad(NoitaVfs vfs, out NightmareGameplayScripts scripts, out Exception error)
	{
		error = null;
		if (vfs == null || !vfs.Exists(Potion) || !vfs.Exists(PotionAppend) || !vfs.Exists(MagicNumbers)) {
			scripts = null;
			return false;
		}
		try {
			scripts = new NightmareGameplayScripts(vfs);
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or FormatException or OverflowException) {
			scripts = null;
			error = ex;
			return false;
		}
	}

	public string MagicNumber(string key) => _magic.GetValueOrDefault(key);
	public string Transform(string file, string source) => file == Potion ? _potion : source;

	public static string PotionSource(string ordinary, string nightmare)
	{
		const string magic = "materials_magic =";
		const string capacity = "local total_capacity =";
		const string variables = "local components = EntityGetComponent";
		const string add = "AddMaterialInventoryMaterial( entity_id, potion_material, 1000 )";
		int pool = ordinary.IndexOf(magic, StringComparison.Ordinal);
		int start = ordinary.IndexOf(capacity, StringComparison.Ordinal);
		int end = ordinary.IndexOf(variables, start < 0 ? 0 : start, StringComparison.Ordinal);
		if (pool < 0 || start < 0 || end <= start || !nightmare.Contains(variables, StringComparison.Ordinal) ||
			!nightmare.Contains(add, StringComparison.Ordinal))
			throw new InvalidDataException("Installed potion callbacks need a Nightmare capacity adapter.");
		// Keep the official Nightmare selection, explicit material overrides and RNG order. The current ordinary
		// capacity block maintains EXTRA_POTION_CAPACITY_LEVEL and barrel size without changing that selection.
		return ordinary[..pool] + nightmare.Replace(variables, ordinary[start..end] + variables, StringComparison.Ordinal)
			.Replace(add, "AddMaterialInventoryMaterial( entity_id, potion_material, total_capacity )", StringComparison.Ordinal);
	}
}
