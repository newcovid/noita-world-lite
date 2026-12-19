using System;
using System.Collections.Generic;
using System.Text;

namespace NoitaWorld.Core.Data;

/// <summary>Noita's data/translations/common.csv: key, en, ru, pt-br, es-es, de, fr-fr, it, pl, zh-cn, jp, ko, ...</summary>
public sealed class Translations
{
	public const string Path = "data/translations/common.csv";

	private readonly Dictionary<string, string[]> _rows = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> _columns = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>A translation mod's text by language and key, taking the place of the game's own (<see cref="Overlay"/>).</summary>
	private readonly Dictionary<string, Dictionary<string, string>> _overlay = new(StringComparer.OrdinalIgnoreCase);

	public int Count => _rows.Count;

	public IEnumerable<string> Keys => _rows.Keys;

	public Translations(string csv)
	{
		bool header = true;
		foreach (List<string> fields in ParseCsv(csv)) {
			if (fields.Count == 0)
				continue;
			if (header) {
				for (int i = 1; i < fields.Count; i++)
					if (fields[i].Length > 0 && !_columns.ContainsKey(fields[i]))
						_columns[fields[i]] = i;
				header = false;
				continue;
			}
			if (fields[0].Length > 0)
				_rows[fields[0]] = fields.ToArray();
		}
	}

	/// <summary>Maps a .NET/Terraria culture name (zh-Hans, en-US, ru-RU, ...) to a Noita language column.</summary>
	public static string NoitaLanguageFor(string culture)
	{
		culture ??= "en";
		if (culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
			return "zh-cn";
		if (culture.StartsWith("pt", StringComparison.OrdinalIgnoreCase))
			return "pt-br";
		if (culture.StartsWith("es", StringComparison.OrdinalIgnoreCase))
			return "es-es";
		if (culture.StartsWith("fr", StringComparison.OrdinalIgnoreCase))
			return "fr-fr";
		if (culture.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
			return "jp";
		int dash = culture.IndexOf('-');
		return (dash > 0 ? culture[..dash] : culture).ToLowerInvariant();
	}

	/// <summary>Looks up "$key" or "key"; falls back to English, then to the key itself. Replaces Noita's "\n" escapes.</summary>
	public string Get(string key, string language)
	{
		if (string.IsNullOrEmpty(key))
			return "";
		string k = key.StartsWith('$') ? key[1..] : key;
		if (Overlaid(k, language, out string own))
			return own.Replace("\\n", "\n");
		if (!_rows.TryGetValue(k, out string[] row))
			return key.StartsWith('$') ? k : key;
		string value = Column(row, language);
		if (string.IsNullOrEmpty(value))
			value = Column(row, "en");
		return string.IsNullOrEmpty(value) ? k : value.Replace("\\n", "\n");
	}

	public bool Has(string key) => _rows.ContainsKey(key.StartsWith('$') ? key[1..] : key);

	/// <summary>
	/// Lays a translation mod's csv (the same columns as common.csv) over one language: its non-empty texts in that
	/// column take the place of the game's for their keys, as the mod's rows appended to common.csv do in Noita.
	/// Returns how many texts it gives.
	/// </summary>
	public int Overlay(string csv, string language)
	{
		var texts = new Dictionary<string, string>(StringComparer.Ordinal);
		int column = -1;
		foreach (List<string> fields in ParseCsv(csv)) {
			if (fields.Count == 0)
				continue;
			if (column < 0) {
				column = fields.FindIndex(f => string.Equals(f, language, StringComparison.OrdinalIgnoreCase));
				if (column < 1)
					return 0;
				continue;
			}
			if (fields[0].Length > 0 && column < fields.Count && fields[column].Length > 0)
				texts[fields[0]] = fields[column];
		}
		if (!_overlay.TryGetValue(language, out var own))
			_overlay[language] = own = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var (key, text) in texts)
			own[key] = text;
		return texts.Count;
	}

	/// <summary>A translation mod gives this key's text in this language ("$key" or "key").</summary>
	public bool Overlaid(string key, string language, out string text)
	{
		text = null;
		return key != null && _overlay.TryGetValue(language ?? "", out var own) && own.TryGetValue(key.StartsWith('$') ? key[1..] : key, out text);
	}

	private string Column(string[] row, string language) =>
		_columns.TryGetValue(language, out int i) && i < row.Length ? row[i] : null;

	private static IEnumerable<List<string>> ParseCsv(string text)
	{
		var fields = new List<string>();
		var sb = new StringBuilder();
		bool quoted = false;
		for (int i = 0; i < text.Length; i++) {
			char c = text[i];
			if (quoted) {
				if (c == '"') {
					if (i + 1 < text.Length && text[i + 1] == '"') {
						sb.Append('"');
						i++;
					}
					else {
						quoted = false;
					}
				}
				else {
					sb.Append(c);
				}
				continue;
			}
			switch (c) {
				case '"':
					quoted = true;
					break;
				case ',':
					fields.Add(sb.ToString());
					sb.Clear();
					break;
				case '\r':
					break;
				case '\n':
					fields.Add(sb.ToString());
					sb.Clear();
					yield return fields;
					fields = new List<string>();
					break;
				default:
					sb.Append(c);
					break;
			}
		}
		if (sb.Length > 0 || fields.Count > 0) {
			fields.Add(sb.ToString());
			yield return fields;
		}
	}
}
