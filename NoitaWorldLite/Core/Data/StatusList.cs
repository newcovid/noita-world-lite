using System;
using System.Collections.Generic;
using MoonSharp.Interpreter;

namespace NoitaWorld.Core.Data;

/// <summary>One of Noita's status effects as <c>GameRegisterStatusEffect</c> registers it.</summary>
public sealed record StatusInfo(string Id, string EffectEntity, bool ProtectsFromFire, bool RemoveCellsWhenActivated,
	float MinThreshold, string Extra, bool Permanent, bool Harmful, string UiName = "", string UiIcon = "", string UiDescription = "",
	float UiTimerOffset = 0);

/// <summary>
/// Noita's status effects (WET, POISONED, BERSERK…), the ids a material's stains and ingestion name. Noita registers
/// them by running <c>data/scripts/status_effects/status_reflect.lua</c>, which passes each entry of
/// <c>status_list.lua</c> to <c>GameRegisterStatusEffect</c>; this runs the same script and keeps what it registers.
/// A status gives its game effect through its effect entity: POISONED is <c>effect_poison.xml</c> (POISON),
/// ALCOHOLIC is <c>effect_drunk.xml</c> (DRUNK).
/// </summary>
public sealed class StatusList
{
	private readonly Dictionary<string, StatusInfo> _byId = new(StringComparer.Ordinal);
	private readonly Dictionary<string, List<StatusInfo>> _tiers = new(StringComparer.Ordinal);
	private StatusInfo[] _ordered = Array.Empty<StatusInfo>();

	public IReadOnlyList<StatusInfo> All => _ordered;

	public StatusInfo ByIndex(int index) => (uint)index < (uint)_ordered.Length ? _ordered[index] : null;

	public StatusInfo this[string id] => id != null && _byId.TryGetValue(id, out StatusInfo s) ? s : null;

	/// <summary>The highest authored threshold reached by the current normalized amount.</summary>
	public StatusInfo AtAmount(string id, float amount)
	{
		if (id == null || !_tiers.TryGetValue(id, out var entries))
			return null;
		StatusInfo selected = null;
		foreach (StatusInfo entry in entries)
			if (entry.MinThreshold <= amount && (selected == null || entry.MinThreshold >= selected.MinThreshold))
				selected = entry;
		return selected;
	}

	/// <summary>TRIP's authored tiers are for consumed dose. Its stain always uses the base entry.</summary>
	internal StatusInfo AtStainAmount(string id, float amount) =>
		AtAmount(id, id == IngestionDose.Trip ? 0 : amount) ?? this[id];

	public static StatusList Load(NoitaVfs vfs)
	{
		var list = new StatusList();
		var lua = new Lua.LuaHost(vfs);
		lua.Register("GameRegisterStatusEffect", (Func<ScriptExecutionContext, CallbackArguments, DynValue>)((_, a) => {
			string id = a.Count > 0 ? a[0].CastToString() : null;
			if (!string.IsNullOrEmpty(id)) {
				var status = new StatusInfo(id, Str(a, 6), Bool(a, 4), Bool(a, 5), (float)Num(a, 7), Str(a, 8), Bool(a, 9),
					Bool(a, 10), Str(a, 1), Str(a, 3), Str(a, 2), (float)Num(a, 11));
				list._byId[id] = status;
				if (!list._tiers.TryGetValue(id, out var entries))
					list._tiers[id] = entries = new List<StatusInfo>();
				entries.Add(status);
			}
			return DynValue.Nil;
		}));
		lua.DoFile("data/scripts/status_effects/status_reflect.lua");
		list._ordered = new List<StatusInfo>(list._byId.Values).ToArray();
		return list;
	}

	private static string Str(CallbackArguments a, int i) => a.Count > i && a[i].Type == DataType.String ? a[i].String : "";
	private static bool Bool(CallbackArguments a, int i) => a.Count > i && a[i].CastToBool();
	private static double Num(CallbackArguments a, int i) => a.Count > i && a[i].Type == DataType.Number ? a[i].Number : 0;
}
