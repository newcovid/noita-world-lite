using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NoitaWorld.Core.Wand;

/// <summary>
/// A ConfigGunActionInfo snapshot as passed to RegisterGunAction (the shot state "c" that modifiers edit).
/// Field order is read from Noita's own data/scripts/gun/gunaction_generated.lua at load time.
/// </summary>
public sealed class GunActionConfig
{
	private sealed class FieldLayout(string[] order, Dictionary<string, int> index)
	{
		internal readonly string[] Order = order;
		internal readonly Dictionary<string, int> Index = index;
	}

	private readonly struct FieldEntry
	{
		internal readonly double Num;
		internal readonly string Str;
		internal readonly byte Kind; // 0 = null/unset, 1 = number, 2 = bool, 3 = string

		internal FieldEntry(double num) { Num = num; Str = null; Kind = 1; }
		internal FieldEntry(bool flag) { Num = flag ? 1d : 0d; Str = null; Kind = 2; }
		internal FieldEntry(string str) { Num = 0d; Str = str; Kind = 3; }

		internal object ToBoxed() => Kind switch {
			1 => Num,
			2 => Num != 0d,
			3 => Str,
			_ => null,
		};
	}

	private static readonly object BoxedTrue = true;
	private static readonly object BoxedFalse = false;
	private static volatile FieldLayout _currentLayout = new(Array.Empty<string>(), new Dictionary<string, int>(0, StringComparer.Ordinal));

	public static IReadOnlyList<string> FieldOrder { get; private set; } = Array.Empty<string>();

	private FieldLayout _layout;
	private FieldEntry[] _entries;
	private int _populatedCount;
	private Dictionary<string, object> _values;

	public Dictionary<string, object> Values => _values ??= MaterializeValues();

	private Dictionary<string, object> MaterializeValues()
	{
		if (_entries == null || _layout == null)
			return new Dictionary<string, object>(StringComparer.Ordinal);
		var dict = new Dictionary<string, object>(_populatedCount, StringComparer.Ordinal);
		string[] order = _layout.Order;
		for (int i = 0; i < _populatedCount; i++) {
			ref readonly FieldEntry e = ref _entries[i];
			dict[order[i]] = e.Kind switch {
				1 => e.Num,
				2 => e.Num != 0d ? BoxedTrue : BoxedFalse,
				3 => e.Str,
				_ => null,
			};
		}
		return dict;
	}

	internal int BeginIndexed(int argCount)
	{
		FieldLayout layout = _currentLayout;
		_layout = layout;
		int count = Math.Min(layout.Order.Length, argCount);
		_entries = new FieldEntry[count];
		_populatedCount = count;
		_values = null;
		return count;
	}

	internal void SetIndexedNumber(int index, double value) => _entries[index] = new FieldEntry(value);
	internal void SetIndexedBool(int index, bool value) => _entries[index] = new FieldEntry(value);
	internal void SetIndexedString(int index, string value) => _entries[index] = new FieldEntry(value);

	public static void LoadFieldOrder(string gunactionGeneratedLua)
	{
		Match body = Regex.Match(gunactionGeneratedLua, @"function ConfigGunActionInfo_PassToGame\(\s*value\s*\)(.*?)\bend\b", RegexOptions.Singleline);
		if (!body.Success)
			throw new InvalidOperationException("ConfigGunActionInfo_PassToGame not found in gunaction_generated.lua");
		string[] order = Regex.Matches(body.Groups[1].Value, @"value\.(\w+)").Select(m => m.Groups[1].Value).ToArray();
		var index = new Dictionary<string, int>(order.Length, StringComparer.Ordinal);
		for (int i = 0; i < order.Length; i++)
			index[order[i]] = i;
		FieldOrder = order;
		_currentLayout = new FieldLayout(order, index);
	}

	public object this[string field]
	{
		get {
			if (_values != null)
				return _values.TryGetValue(field, out object v) ? v : null;
			if (_entries != null && _layout.Index.TryGetValue(field, out int idx) && idx < _populatedCount)
				return _entries[idx].ToBoxed();
			return null;
		}
	}

	public float F(string field)
	{
		if (_values == null && _entries != null) {
			if (!_layout.Index.TryGetValue(field, out int idx) || idx >= _populatedCount)
				return 0f;
			ref readonly FieldEntry e = ref _entries[idx];
			return e.Kind switch {
				1 => (float)e.Num,
				2 => e.Num != 0d ? 1f : 0f,
				3 when float.TryParse(e.Str, NumberStyles.Float, CultureInfo.InvariantCulture, out float r) => r,
				_ => 0f,
			};
		}
		return this[field] switch {
			double d => (float)d,
			float f => f,
			bool b => b ? 1 : 0,
			string s when float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float r) => r,
			_ => 0,
		};
	}

	public bool B(string field)
	{
		if (_values == null && _entries != null) {
			if (!_layout.Index.TryGetValue(field, out int idx) || idx >= _populatedCount)
				return false;
			ref readonly FieldEntry e = ref _entries[idx];
			return e.Kind is 1 or 2 && e.Num != 0d;
		}
		return this[field] switch {
			bool b => b,
			double d => d != 0,
			_ => false,
		};
	}

	public string S(string field)
	{
		if (_values == null && _entries != null) {
			if (!_layout.Index.TryGetValue(field, out int idx) || idx >= _populatedCount)
				return "";
			ref readonly FieldEntry e = ref _entries[idx];
			return e.Kind == 3 && e.Str != null ? e.Str : "";
		}
		return this[field] as string ?? "";
	}

	private (string Raw, string[] Parts) _extraEntitiesCache, _gameEffectEntitiesCache;

	/// <summary>Comma-separated entity lists (extra_entities, game_effect_entities) split into file paths.</summary>
	public IEnumerable<string> List(string field)
	{
		string raw = S(field);
		if (raw.Length == 0)
			return Array.Empty<string>();
		if (field == "extra_entities") {
			if (string.Equals(_extraEntitiesCache.Raw, raw, StringComparison.Ordinal))
				return _extraEntitiesCache.Parts;
			string[] parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			_extraEntitiesCache = (raw, parts);
			return parts;
		}
		if (field == "game_effect_entities") {
			if (string.Equals(_gameEffectEntitiesCache.Raw, raw, StringComparison.Ordinal))
				return _gameEffectEntitiesCache.Parts;
			string[] parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			_gameEffectEntitiesCache = (raw, parts);
			return parts;
		}
		return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
	}

	public float FireRateWait => F("fire_rate_wait");
	public float ReloadTime => F("reload_time");
	public float SpeedMultiplier => F("speed_multiplier");
	public float SpreadDegrees => F("spread_degrees");
	public float PatternDegrees => F("pattern_degrees");

	public override string ToString()
	{
		var sb = new StringBuilder();
		if (_values == null && _entries != null) {
			string[] order = _layout.Order;
			for (int i = 0; i < _populatedCount; i++) {
				string key = order[i];
				if (_layout.Index[key] != i)
					continue;
				if (key.StartsWith("action_") || key.StartsWith("state_") || key == "custom_xml_file" || key == "sound_loop_tag")
					continue;
				ref readonly FieldEntry e = ref _entries[i];
				switch (e.Kind) {
					case 1:
						if (e.Num == 0d || (e.Num == 1d && key is "speed_multiplier" or "child_speed_multiplier" or "dampening" or "blood_count_multiplier"))
							continue;
						sb.Append(key).Append('=').Append(e.Num.ToString("0.###", CultureInfo.InvariantCulture)).Append(' ');
						break;
					case 2:
						if (e.Num == 0d)
							continue;
						sb.Append(key).Append('=').Append(true).Append(' ');
						break;
					case 3:
						if (e.Str == null || e.Str.Length == 0)
							continue;
						sb.Append(key).Append('=').Append(e.Str).Append(' ');
						break;
					default:
						sb.Append(key).Append('=').Append(' ');
						break;
				}
			}
			return sb.ToString().TrimEnd();
		}
		foreach (var kv in Values) {
			if (kv.Key.StartsWith("action_") || kv.Key.StartsWith("state_") || kv.Key is "custom_xml_file" or "sound_loop_tag")
				continue;
			bool isDefault = kv.Value switch {
				double d => d == 0 || (d == 1 && kv.Key is "speed_multiplier" or "child_speed_multiplier" or "dampening" or "blood_count_multiplier"),
				bool b => !b,
				string s => s.Length == 0,
				_ => false,
			};
			if (!isDefault)
				sb.Append(kv.Key).Append('=').Append(kv.Value is double dd ? dd.ToString("0.###", CultureInfo.InvariantCulture) : kv.Value).Append(' ');
		}
		return sb.ToString().TrimEnd();
	}
}

public enum TriggerKind
{
	None,
	Timer,
	HitWorld,
	Death,
}

/// <summary>One projectile entity to spawn, optionally carrying a trigger whose payload is another shot.</summary>
public sealed class ShotProjectile
{
	public string EntityFile { get; init; }
	/// <summary>The spell it belongs to (its action id), which names it in death messages.</summary>
	public string ActionId { get; init; }
	public TriggerKind Trigger { get; internal set; }
	public int TriggerDelayFrames { get; internal set; }
	public Shot Payload { get; internal set; }
	public Shot Owner { get; init; }

	public override string ToString() => EntityFile;
}

/// <summary>A draw_shot level: the projectiles added while it was being drawn and the config applied to them.</summary>
public sealed class Shot
{
	public List<ShotProjectile> Projectiles { get; } = new();
	public GunActionConfig Config { get; internal set; }

	public IEnumerable<ShotProjectile> AllProjectiles()
	{
		foreach (ShotProjectile p in Projectiles) {
			yield return p;
			if (p.Payload != null)
				foreach (ShotProjectile q in p.Payload.AllProjectiles())
					yield return q;
		}
	}

	/// <summary>Compact human-readable tree, used by tests and logs.</summary>
	public string Describe(bool withConfig = false)
	{
		var sb = new StringBuilder();
		Describe(sb, 0, withConfig);
		return sb.ToString().TrimEnd();
	}

	private void Describe(StringBuilder sb, int depth, bool withConfig)
	{
		string pad = new(' ', depth * 2);
		if (withConfig && Config != null)
			sb.Append(pad).Append("{ ").Append(Config).AppendLine(" }");
		foreach (ShotProjectile p in Projectiles) {
			string name = p.EntityFile.Replace("data/entities/projectiles/deck/", "").Replace("data/entities/projectiles/", "").Replace(".xml", "");
			sb.Append(pad).Append(name);
			if (p.Trigger != TriggerKind.None) {
				sb.Append(p.Trigger switch { TriggerKind.Timer => $" timer({p.TriggerDelayFrames}) ->", TriggerKind.HitWorld => " trigger ->", _ => " death ->" });
				sb.AppendLine();
				p.Payload.Describe(sb, depth + 1, withConfig);
			}
			else {
				sb.AppendLine();
			}
		}
	}
}

public sealed class CastResult
{
	public Shot Root { get; init; }
	/// <summary>Cast delay of this cast (root shot fire_rate_wait), in frames.</summary>
	public float CastDelay { get; internal set; }
	public bool Reloaded { get; internal set; }
	/// <summary>Recharge time started by this cast (only when <see cref="Reloaded"/>), in frames.</summary>
	public float ReloadTime { get; internal set; }
	/// <summary>Frames until the wand can cast again: max(cast delay, recharge if reloaded), at least 1.</summary>
	public float WaitFrames => Math.Max(1, Reloaded ? Math.Max(CastDelay, ReloadTime) : CastDelay);
	public float ManaBefore { get; internal set; }
	public float ManaAfter { get; internal set; }
	public float WandManaBefore { get; internal set; }
	public float WandManaAfter { get; internal set; }
	public int BackupManaBefore { get; internal set; }
	public int BackupManaAfter { get; internal set; }
	public int BackupManaSpent { get; internal set; }
	public float Recoil { get; internal set; }
	public bool NotEnoughMana { get; internal set; }
	public bool ActionConsumed { get; internal set; }
	public List<string> ActionsPlayed { get; internal set; } = new();
	private Dictionary<int, int> _usesChanged;
	/// <summary>Slot index → new uses_remaining, for limited-use spells consumed by this cast.</summary>
	public Dictionary<int, int> UsesChanged => _usesChanged ??= new();
	internal bool HasUsesChanged => _usesChanged is { Count: > 0 };
}
