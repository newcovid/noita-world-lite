using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace NoitaWorld.Core.Entities;

public sealed class FieldSchema
{
	public string Type { get; init; }
	public string Name { get; init; }
	public string DefaultText { get; init; }
	public string Section { get; init; }
	private object _defaultValue;
	// All converted schema values are immutable. Component field bags remain independently writable.
	internal object DefaultValue => _defaultValue ??= ComponentSchema.Convert(Type, DefaultText);
}

public sealed class ComponentTypeSchema
{
	public string Name { get; init; }
	public Dictionary<string, FieldSchema> Fields { get; } = new(StringComparer.Ordinal);
	/// <summary>Sub-object name → type (config_explosion → ConfigExplosion).</summary>
	public Dictionary<string, string> Objects { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Component field types and defaults, parsed from Noita's tools_modding/component_documentation.txt
/// (read from the player's install at runtime). Lines are fixed-width: 4 spaces, type (24 cols), name (64 cols), default.
/// </summary>
public sealed class ComponentSchema
{
	public const string DocPath = "tools_modding/component_documentation.txt";

	public Dictionary<string, ComponentTypeSchema> Components { get; } = new(StringComparer.Ordinal);

	public static ComponentSchema Load(string installDir) =>
		Parse(File.ReadAllText(Path.Combine(installDir, DocPath)));

	public static ComponentSchema Parse(string text)
	{
		var schema = new ComponentSchema();
		ComponentTypeSchema current = null;
		string section = "";
		foreach (string rawLine in text.Split('\n')) {
			string line = rawLine.TrimEnd('\r');
			if (line.Length == 0)
				continue;
			if (!char.IsWhiteSpace(line[0])) {
				current = new ComponentTypeSchema { Name = line.Trim() };
				schema.Components[current.Name] = current;
				section = "";
				continue;
			}
			if (line.StartsWith(" - ")) {
				section = line.Trim().TrimStart('-').Trim().Split(' ')[0];
				continue;
			}
			if (current == null || !line.StartsWith("    ") || line.Length < 30)
				continue;
			string type, name, rest;
			if (line.Length > 92 && line[27] == ' ' && line[91] == ' ' && line[28] != ' ') {
				type = line.Substring(4, 24).Trim();
				name = line.Substring(28, 64).Trim();
				rest = line[92..];
			}
			else {
				string[] parts = line.Trim().Split((char[])null, 3, StringSplitOptions.RemoveEmptyEntries);
				if (parts.Length < 2)
					continue;
				type = parts[0];
				name = parts[1];
				rest = parts.Length > 2 ? parts[2] : "";
			}
			string def = rest.TrimStart();
			int cut = def.IndexOf(" [", StringComparison.Ordinal);
			int quote = def.IndexOf('"');
			if (cut >= 0 && (quote < 0 || cut < quote))
				def = def[..cut];
			else if (quote >= 0)
				def = def[..quote];
			def = def.Trim();
			if (section == "Objects")
				current.Objects[name] = type;
			else
				current.Fields[name] = new FieldSchema { Type = type, Name = name, DefaultText = def, Section = section };
		}
		return schema;
	}

	public ComponentTypeSchema this[string component] => Components.TryGetValue(component, out var c) ? c : null;

	public static bool IsVec2(string type) => type is "vec2" or "ivec2" or "b2Vec2";
	public static bool IsRange(string type) => type is "ValueRange" or "ValueRangeInt";

	internal static object ConvertXmlAttribute(string type, string text)
	{
		if (type is not ("bool" or "LensValue<bool>")) return Convert(type, text);
		// A present native flag is true if there is no signed decimal integer prefix, or if the prefix is nonzero.
		ReadOnlySpan<char> value = text.AsSpan().TrimStart();
		if (!value.IsEmpty && value[0] is '+' or '-') value = value[1..];
		bool digits = false;
		foreach (char digit in value) {
			if (digit is < '0' or > '9') break;
			if (digit != '0') return true;
			digits = true;
		}
		return !digits;
	}

	/// <summary>Converts schema text ("-1", "brass", "-", "0") into a typed value for the field type.</summary>
	public static object Convert(string type, string text)
	{
		bool none = string.IsNullOrEmpty(text) || text == "-";
		switch (type) {
			case "bool":
			case "LensValue<bool>":
				return !none && (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase));
			case "float":
			case "LensValue<float>":
				return none ? 0f : NoitaComponent.ToFloat(text);
			case "double":
				return none ? 0d : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0d;
			case "int":
			case "int16":
			case "int32":
			case "uint16":
			case "LensValue<int>":
			case "EntityID":
			case "EntityTypeID":
				if (none)
					return 0;
				// material fields are ints in the engine (material ids) but XML gives names: "material", "to_material"...
				if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
					return text;
				return (int)Math.Round(number);
			case "unsigned int":
			case "uint32":
			case "uint32_t":
			case "int64":
			case "uint64":
				return none ? 0L : long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l) ? l : (long)NoitaComponent.ToFloat(text);
			case "vec2":
			case "ivec2":
			case "b2Vec2":
			case "ValueRange":
			case "ValueRangeInt":
				return none ? new Vec2(0, 0) : Lua.NoitaApi.ParseVec2(text);
			default:
				return none ? "" : text;
		}
	}
}
