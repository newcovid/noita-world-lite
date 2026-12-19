using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Data;

/// <summary>
/// One of Noita's bitmap fonts (data/fonts/*.xml): glyph rectangles in a PNG (white letters with their black shadow
/// drawn in), each glyph's advance and the line height. Sizes are in Noita pixels.
/// </summary>
public sealed class PixelFont
{
	public readonly record struct Glyph(int X, int Y, int W, int H, int OffsetX, int OffsetY, int Advance);

	private readonly Dictionary<int, Glyph> _glyphs = new();

	public string Texture { get; private init; } = "";
	public int LineHeight { get; private init; } = 7;
	public int CharSpace { get; private init; }
	public int WordSpace { get; private init; } = 6;
	public int GlyphCount => _glyphs.Count;

	public static PixelFont Parse(string xml)
	{
		XElement root = EntityXml.ParseXml(xml);
		if (root == null)
			return null;
		int Int(string name, int fallback) => int.TryParse(root.Element(name)?.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
		var font = new PixelFont {
			Texture = root.Element("Texture")?.Value.Trim() ?? "",
			LineHeight = Int("LineHeight", 7),
			CharSpace = Int("CharSpace", 0),
			WordSpace = Int("WordSpace", 6),
		};
		foreach (XElement q in root.Elements("QuadChar")) {
			int A(string name) => int.TryParse((string)q.Attribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
			font._glyphs[A("id")] = new Glyph(A("rect_x"), A("rect_y"), A("rect_w"), A("rect_h"), A("offset_x"), A("offset_y"), A("width"));
		}
		return font._glyphs.Count == 0 ? null : font;
	}

	public bool TryGet(int codepoint, out Glyph glyph) => _glyphs.TryGetValue(codepoint, out glyph);

	/// <summary>True when every character has a glyph (spaces and line breaks always do).</summary>
	public bool CanDraw(string text)
	{
		foreach (Rune r in (text ?? "").EnumerateRunes())
			if (r.Value != ' ' && r.Value != '\n' && !_glyphs.ContainsKey(r.Value))
				return false;
		return true;
	}

	/// <summary>A glyph's advance; a space advances by its own glyph's width (Noita's inventory text), else by the word space.</summary>
	private int Advance(int codepoint) =>
		_glyphs.TryGetValue(codepoint, out Glyph g) ? g.Advance + CharSpace : codepoint == ' ' ? WordSpace : 0;

	/// <summary>Width of the widest line.</summary>
	public int Measure(string text)
	{
		int best = 0, x = 0;
		foreach (Rune r in (text ?? "").EnumerateRunes()) {
			if (r.Value == '\n') {
				best = Math.Max(best, x);
				x = 0;
				continue;
			}
			x += Advance(r.Value);
		}
		return Math.Max(best, x);
	}

	/// <summary>Each drawn glyph with its top-left corner relative to the text's origin; lines are <paramref name="lineStep"/> apart.</summary>
	public IEnumerable<(Glyph Glyph, int X, int Y)> Layout(string text, int lineStep)
	{
		int x = 0, y = 0;
		foreach (Rune r in (text ?? "").EnumerateRunes()) {
			if (r.Value == '\n') {
				x = 0;
				y += lineStep;
				continue;
			}
			if (r.Value != ' ' && _glyphs.TryGetValue(r.Value, out Glyph g))
				yield return (g, x + g.OffsetX, y + g.OffsetY);
			x += Advance(r.Value);
		}
	}

	/// <summary>
	/// Breaks text into lines no wider than <paramref name="maxWidth"/> at spaces; a word wider than that on its own
	/// (text without spaces, as Chinese) is broken between its characters.
	/// </summary>
	public static List<string> Wrap(string text, int maxWidth, Func<string, int> measure)
	{
		var lines = new List<string>();
		foreach (string paragraph in (text ?? "").Split('\n')) {
			string line = "";
			foreach (string whole in paragraph.Split(' ')) {
				string word = whole;
				while (word.Length > 1 && measure(word) > maxWidth) {
					if (line.Length > 0) {
						lines.Add(line);
						line = "";
					}
					int n = 1;
					while (n < word.Length - 1 && measure(word[..(n + 1)]) <= maxWidth)
						n++;
					lines.Add(word[..n]);
					word = word[n..];
				}
				string next = line.Length == 0 ? word : line + " " + word;
				if (line.Length > 0 && measure(next) > maxWidth) {
					lines.Add(line);
					line = word;
				}
				else {
					line = next;
				}
			}
			lines.Add(line);
		}
		return lines;
	}

	/// <summary>
	/// The font Noita uses for a language's ordinary text: <c>font_default</c> of data/translations/&lt;language&gt;.xml.
	/// Latin and Cyrillic languages name a pixel font (.xml); Chinese, Japanese and Korean name a generated .bin font.
	/// </summary>
	public static string DefaultFontFile(NoitaVfs vfs, string language, string attribute = "font_default")
	{
		string file = $"data/translations/{language}.xml";
		if (vfs == null || !vfs.Exists(file))
			return null;
		XElement root = EntityXml.ParseXml(vfs.ReadText(file));
		return (string)root?.Attribute(attribute);
	}

	/// <summary>Loads the language's default font when it is a pixel font; null when Noita draws that language with another kind.</summary>
	public static PixelFont ForLanguage(NoitaVfs vfs, string language, string attribute = "font_default")
	{
		string file = DefaultFontFile(vfs, language, attribute) ?? DefaultFontFile(vfs, "en", attribute);
		if (file == null || !file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || !vfs.Exists(file))
			return null;
		PixelFont font = Parse(vfs.ReadText(file));
		return font != null && vfs.Exists(font.Texture) ? font : null;
	}
}
