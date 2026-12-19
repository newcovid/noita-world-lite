using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MoonSharp.Interpreter;

namespace NoitaWorld.Core.Wand;

public enum ActionType
{
	Projectile = 0,
	StaticProjectile = 1,
	Modifier = 2,
	DrawMany = 3,
	Material = 4,
	Other = 5,
	Utility = 6,
	Passive = 7,
}

/// <summary>Static metadata of one Noita spell (an entry of the gun_actions.lua "actions" table).</summary>
public sealed class ActionInfo
{
	public string Id { get; init; }
	public int Index { get; init; }
	public string NameKey { get; init; }
	public string DescriptionKey { get; init; }
	public string Sprite { get; init; }
	public ActionType Type { get; init; }
	/// <summary>Noita spawn levels (0..10) with matching probabilities; empty for spells that never spawn randomly.</summary>
	public int[] SpawnLevels { get; init; } = Array.Empty<int>();
	public float[] SpawnProbabilities { get; init; } = Array.Empty<float>();
	public string SpawnRequiresFlag { get; init; }
	public int Price { get; init; }
	public float Mana { get; init; }
	/// <summary>-1 = unlimited uses.</summary>
	public int MaxUses { get; init; } = -1;
	public bool NeverUnlimited { get; init; }
	public bool CanBeUnlimited => MaxUses > 0 && !NeverUnlimited;
	public bool AiNeverUses { get; init; }
	public bool Recursive { get; init; }
	public bool IsDangerousBlast { get; init; }
	public string CustomXmlFile { get; init; }
	public string[] RelatedProjectiles { get; init; } = Array.Empty<string>();
	public string[] RelatedExtraEntities { get; init; } = Array.Empty<string>();

	public bool SpawnsRandomly => SpawnLevels.Length > 0 && SpawnProbabilities.Any(p => p > 0);

	public override string ToString() => Id;
}

/// <summary>All spells registered by gun_actions.lua, in table order.</summary>
public sealed class ActionCatalog
{
	public static ActionCatalog LoadData(Core.Data.NoitaVfs vfs)
	{
		var lua = new Core.Lua.LuaHost(vfs);
		lua.DoFile("data/scripts/gun/gun_enums.lua");
		lua.DoFile("data/scripts/gun/gun_actions.lua");
		return new ActionCatalog(lua.Script.Globals.Get("actions").Table);
	}

	private readonly Dictionary<string, ActionInfo> _byId = new(StringComparer.Ordinal);

	public IReadOnlyList<ActionInfo> All { get; }

	/// <summary>
	/// GetRandomAction(WithType) as Noita's. Each level has a list: every (spawn_level, spawn_probability) pair of
	/// every spell in the actions' order, a spell with spawn_requires_flag only once that persistent flag is set; a
	/// level past the last uses the last. A state seeded at (x, y) with seed + offset gives r = its next number
	/// (float) × the level's total; the spells are walked subtracting their probabilities and the first with r ≤ its
	/// probability is the one. The typed call totals only its type and, when nothing is picked, walks the list from a
	/// random place to the first of that type. Nothing to pick gives "".
	/// </summary>
	public string Random(double x, double y, int level, int offset, uint seed, ActionType? type = null, Func<string, bool> hasFlag = null)
	{
		int top = 0;
		foreach (ActionInfo a in All)
			foreach (int l in a.SpawnLevels)
				top = Math.Max(top, l);
		level = Math.Clamp(level, 0, top);
		var list = new List<(ActionInfo a, float p)>();
		float total = 0;
		foreach (ActionInfo a in All) {
			if (!string.IsNullOrEmpty(a.SpawnRequiresFlag) && hasFlag?.Invoke(a.SpawnRequiresFlag) == false)
				continue;
			for (int i = 0; i < a.SpawnLevels.Length; i++) {
				if (a.SpawnLevels[i] != level)
					continue;
				float p = i < a.SpawnProbabilities.Length ? a.SpawnProbabilities[i] : 0;
				list.Add((a, p));
				if (type == null || a.Type == type.Value)
					total += p;
			}
		}
		double state = Entities.NoitaRandom.Seeded((float)x, (float)y, unchecked(seed + (uint)offset));
		float r = (float)(Entities.NoitaRandom.Step(ref state) * 4.656612875e-10) * total;
		foreach (var (a, p) in list) {
			if (type != null && a.Type != type.Value)
				continue;
			if (p > 0 && r <= p)
				return a.Id;
			r -= p;
		}
		if (type == null || list.Count == 0)
			return "";
		int start = (int)(Entities.NoitaRandom.Step(ref state) * 4.656612875e-10 * list.Count);
		for (int k = 0; k < list.Count; k++) {
			var (a, p) = list[(int)((uint)(start + k) % (uint)list.Count)];
			if (a.Type == type.Value && p > 0)
				return a.Id;
		}
		return "";
	}

	public ActionCatalog(Table actions)
	{
		var list = new List<ActionInfo>();
		for (int i = 1; i <= actions.Length; i++) {
			if (actions.Get(i).Table is not { } t)
				continue;
			string id = t.Get("id").CastToString();
			if (string.IsNullOrEmpty(id) || _byId.ContainsKey(id))
				continue;
			var info = new ActionInfo {
				Id = id,
				Index = list.Count,
				NameKey = Str(t, "name"),
				DescriptionKey = Str(t, "description"),
				Sprite = Str(t, "sprite"),
				Type = (ActionType)(int)Num(t, "type"),
				SpawnLevels = Ints(Str(t, "spawn_level")),
				SpawnProbabilities = Floats(Str(t, "spawn_probability")),
				SpawnRequiresFlag = Str(t, "spawn_requires_flag"),
				Price = (int)Num(t, "price"),
				Mana = t.Get("mana").IsNil() ? 10 : (float)Num(t, "mana"),
				MaxUses = t.Get("max_uses").IsNil() ? -1 : (int)Num(t, "max_uses"),
				NeverUnlimited = t.Get("never_unlimited").CastToBool(),
				AiNeverUses = t.Get("ai_never_uses").CastToBool(),
				Recursive = t.Get("recursive").CastToBool(),
				IsDangerousBlast = t.Get("is_dangerous_blast").CastToBool(),
				CustomXmlFile = Str(t, "custom_xml_file"),
				RelatedProjectiles = Strings(t.Get("related_projectiles")),
				RelatedExtraEntities = Strings(t.Get("related_extra_entities")),
			};
			list.Add(info);
			_byId[id] = info;
		}
		All = list;
	}

	public ActionInfo this[string id] => _byId.TryGetValue(id, out var a) ? a : null;

	/// <summary>
	/// The spell a projectile belongs to: the card being played when it was added (gun.lua's set_current_action), unless
	/// that card does not list it (a modifier such as Add Trigger adds the next card's projectile), then the first spell
	/// that lists it among its related_projectiles.
	/// </summary>
	public string SpellOf(string entityFile, string playedId)
	{
		if (this[playedId ?? ""] is { } played && Array.IndexOf(played.RelatedProjectiles, entityFile) >= 0)
			return played.Id;
		foreach (ActionInfo a in All)
			if (Array.IndexOf(a.RelatedProjectiles, entityFile) >= 0)
				return a.Id;
		return string.IsNullOrEmpty(playedId) ? null : playedId;
	}
	public bool Contains(string id) => _byId.ContainsKey(id);

	private static string Str(Table t, string key)
	{
		DynValue v = t.Get(key);
		return v.IsNil() ? "" : v.Type == DataType.Number ? v.Number.ToString(CultureInfo.InvariantCulture) : v.CastToString() ?? "";
	}

	private static double Num(Table t, string key)
	{
		DynValue v = t.Get(key);
		return v.Type == DataType.Number ? v.Number : double.TryParse(v.CastToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
	}

	private static int[] Ints(string csv) => csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
		.Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1).Where(v => v >= 0).ToArray();

	private static float[] Floats(string csv) => csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
		.Select(s => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0).ToArray();

	private static string[] Strings(DynValue v)
	{
		if (v.Type == DataType.String)
			return new[] { v.String };
		if (v.Type != DataType.Table)
			return Array.Empty<string>();
		return v.Table.Values.Where(x => x.Type == DataType.String).Select(x => x.String).ToArray();
	}
}
