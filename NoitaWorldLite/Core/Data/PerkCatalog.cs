using System;
using System.Collections.Generic;
using System.IO;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Data;

public sealed record PerkInfo(string Id, string NameKey, string DescriptionKey, string Icon, bool OneOff, bool OutsideDefaultPool, string UiIcon = "");

/// <summary>Read the original table in a data-only Lua state. The pickup and removal callbacks belong to Noita's host.</summary>
public static class PerkCatalog
{
	public const string Path = "data/scripts/perks/perk_list.lua";

	public static IReadOnlyDictionary<string, PerkInfo> Load(NoitaVfs vfs)
	{
		var lua = new LuaHost(vfs);
		lua.DoFile(Path);
		return Read(lua.Script.Globals.Get("perk_list").Table);
	}

	private static IReadOnlyDictionary<string, PerkInfo> Read(Table perks)
	{
		if (perks == null) throw new InvalidDataException("Noita perk_list.lua did not define perk_list");
		var result = new Dictionary<string, PerkInfo>(StringComparer.Ordinal);
		for (int i = 1; i <= perks.Length; i++) {
			Table perk = perks.Get(i).Table ?? throw new InvalidDataException($"Missing perk at index {i}");
			string id = Text(perk, "id");
			var info = new PerkInfo(id, Text(perk, "ui_name"), Text(perk, "ui_description"), Text(perk, "perk_icon"),
				perk.Get("one_off_effect").CastToBool(), perk.Get("not_in_default_perk_pool").CastToBool(),
				perk.Get("ui_icon") is { Type: DataType.String } uiIcon ? uiIcon.String : "");
			if (!result.TryAdd(id, info))
				throw new InvalidDataException($"Duplicate Noita perk: {id}");
		}
		return result;
	}

	private static string Text(Table perk, string field) => perk.Get(field) is { Type: DataType.String, String.Length: > 0 } value
		? value.String : throw new InvalidDataException($"Noita perk is missing {field}");
}
