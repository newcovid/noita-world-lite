using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Lite;

/// <summary>Installed Nightmare item and blood rules, with the current installation's potion-capacity support.</summary>
public sealed class NightmareGameplayScripts
{
	public const string Potion = "data/scripts/items/potion.lua";
	private readonly string _potion;
	private readonly Dictionary<string, string> _magic;
	public int BloodMin => int.Parse(_magic["DAMAGE_BLOOD_AMOUNT_MIN"], CultureInfo.InvariantCulture);
	public int BloodMax => int.Parse(_magic["DAMAGE_BLOOD_AMOUNT_MAX"], CultureInfo.InvariantCulture);
	public float CorpseBloodMultiplier => float.Parse(_magic["RAGDOLL_BLOOD_MULTIPLIER"], CultureInfo.InvariantCulture);

	public NightmareGameplayScripts(NoitaVfs vfs)
	{
		_potion = PotionSource(vfs.ReadText(Potion), vfs.ReadText("mods/nightmare/files/potion_appends.lua"));
		_magic = EntityXml.ParseXml(vfs.ReadText("mods/nightmare/files/magic_numbers.xml")).Attributes()
			.Where(a => a.Name.LocalName is "DAMAGE_BLOOD_AMOUNT_MIN" or "DAMAGE_BLOOD_AMOUNT_MAX" or "RAGDOLL_BLOOD_MULTIPLIER")
			.ToDictionary(a => a.Name.LocalName, a => a.Value, StringComparer.Ordinal);
		if (_magic.Count != 3 || BloodMin < 0 || BloodMax < BloodMin || !float.IsFinite(CorpseBloodMultiplier) || CorpseBloodMultiplier < 0)
			throw new InvalidDataException("Installed Nightmare blood constants are invalid.");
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
