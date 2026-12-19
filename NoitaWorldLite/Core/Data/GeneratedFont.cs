using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NoitaWorld.Core.Data;

/// <summary>One of Noita's generated Unicode font atlases. Positions are relative to a floating-point baseline.</summary>
internal sealed class GeneratedFont
{
	internal readonly record struct Glyph(int X, int Y, int Width, int Height, float BearingX, float BearingY, float Advance);
	internal const int MaxDimension = 8192;
	private const string Directory = "data/fonts/generated/";
	private const int RecordBytes = 32;
	private readonly Dictionary<int, Glyph> _glyphs = new();
	private int _right, _bottom;
	private float _charSpace;

	internal string Texture { get; private init; }
	internal float Size { get; private init; }
	internal float Baseline { get; private set; }

	internal static string FileForSize(string file, float size)
	{
		if (file == null || !IsFontPath(file) || !file.EndsWith("_48.bin", StringComparison.Ordinal))
			return null;
		return file[..^6] + AtlasSize(size).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin";
	}

	internal static int AtlasSize(float size)
	{
		int atlasSize = 12;
		while (atlasSize < 48 && size > atlasSize + 2)
			atlasSize += 4;
		return atlasSize;
	}

	internal static GeneratedFont Load(NoitaVfs vfs, string file) => Parse(vfs.ReadBytes(file, 4 * 1024 * 1024));

	internal static GeneratedFont Parse(byte[] data)
	{
		int offset = 0;
		int ReadInt()
		{
			if (offset > data.Length - 4) throw new InvalidDataException("Truncated generated font.");
			int value = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
			offset += 4;
			return value;
		}
		float ReadFloat()
		{
			float value = BitConverter.Int32BitsToSingle(ReadInt());
			if (!float.IsFinite(value)) throw new InvalidDataException("Invalid generated font metric.");
			return value;
		}
		int ReadCoordinate()
		{
			float value = ReadFloat();
			if (value < 0 || value > MaxDimension || value != (int)value)
				throw new InvalidDataException("Invalid generated font atlas rectangle.");
			return (int)value;
		}

		if (ReadInt() != 1) throw new InvalidDataException("Unknown generated font format.");
		int pathLength = ReadInt();
		if (pathLength < 1 || pathLength > 256 || pathLength > data.Length - offset)
			throw new InvalidDataException("Invalid generated font atlas path.");
		string texture = Encoding.ASCII.GetString(data, offset, pathLength);
		if (!IsFontPath(texture) || !texture.EndsWith(".png", StringComparison.Ordinal))
			throw new InvalidDataException("Invalid generated font atlas path.");
		offset += pathLength;
		float size = ReadFloat();
		float charSpace = ReadFloat();
		_ = ReadFloat();
		int count = ReadInt();
		if (size is < 1 or > 128 || Math.Abs(charSpace) > 256 || count is < 1 or > 0x10000 || data.Length - offset != count * RecordBytes)
			throw new InvalidDataException("Invalid generated font metrics or glyph count.");

		var font = new GeneratedFont { Texture = texture, Size = size, _charSpace = charSpace };
		for (int i = 0; i < count; i++) {
			int code = ReadInt();
			var glyph = new Glyph(ReadCoordinate(), ReadCoordinate(), ReadCoordinate(), ReadCoordinate(), ReadFloat(), ReadFloat(), ReadFloat());
			int right = glyph.X + glyph.Width, bottom = glyph.Y + glyph.Height;
			if (!Rune.IsValid(code) || right > MaxDimension || bottom > MaxDimension ||
				Math.Abs(glyph.BearingX) > 256 || Math.Abs(glyph.BearingY) > 256 || glyph.Advance is < 0 or > 256 || !font._glyphs.TryAdd(code, glyph))
				throw new InvalidDataException("Invalid generated font glyph.");
			font._right = Math.Max(font._right, right);
			font._bottom = Math.Max(font._bottom, bottom);
			font.Baseline = Math.Max(font.Baseline, -glyph.BearingY);
		}
		return font;
	}

	private static bool IsFontPath(string path) => path.StartsWith(Directory, StringComparison.Ordinal) &&
		path.AsSpan(Directory.Length).IndexOfAny('/', '\\', ':') < 0;

	internal (int Width, int Height, byte[] Coverage) LoadCoverage(NoitaVfs vfs)
	{
		var atlas = PngImage.DecodeGrayscale(vfs.ReadBytes(Texture, 32 * 1024 * 1024), MaxDimension, 32 * 1024 * 1024);
		if (atlas.Width < _right || atlas.Height < _bottom) throw new InvalidDataException("Generated font glyph exceeds its atlas.");
		return atlas;
	}

	internal bool CanDraw(string text)
	{
		foreach (Rune rune in text.EnumerateRunes())
			if (rune.Value is not ('\r' or '\n') && !_glyphs.ContainsKey(rune.Value)) return false;
		return true;
	}

	internal (float Width, float Height) Measure(string text, float lineStep)
	{
		float left = 0, top = 0, right = 0, bottom = 0, x = 0, y = 0;
		foreach (Rune rune in text.EnumerateRunes()) {
			if (rune.Value == '\n') {
				x = 0;
				y += lineStep;
			}
			else if (_glyphs.TryGetValue(rune.Value, out Glyph glyph)) {
				float gx = x + glyph.BearingX, gy = y + Baseline + glyph.BearingY;
				left = Math.Min(left, gx);
				top = Math.Min(top, gy);
				right = Math.Max(right, gx + glyph.Width);
				bottom = Math.Max(bottom, gy + glyph.Height);
				x += glyph.Advance + _charSpace;
			}
		}
		return (right - left, bottom - top);
	}

	internal readonly struct GlyphLayout(GeneratedFont font, string text, float lineStep) : IEnumerable<(Glyph Glyph, float X, float Y)>
	{
		internal struct Enumerator(GeneratedFont font, string text, float lineStep) : IEnumerator<(Glyph Glyph, float X, float Y)>
		{
			private StringRuneEnumerator _runes = (text ?? "").EnumerateRunes();
			private float _x, _y;
			private (Glyph Glyph, float X, float Y) _current;
			public readonly (Glyph Glyph, float X, float Y) Current => _current;
			readonly object IEnumerator.Current => _current;
			public bool MoveNext()
			{
				while (_runes.MoveNext()) {
					Rune rune = _runes.Current;
					if (rune.Value == '\n') {
						_x = 0;
						_y += lineStep;
					}
					else if (font._glyphs.TryGetValue(rune.Value, out Glyph glyph)) {
						_current = (glyph, _x + glyph.BearingX, _y + font.Baseline + glyph.BearingY);
						_x += glyph.Advance + font._charSpace;
						return true;
					}
				}
				_current = default;
				return false;
			}
			public void Reset()
			{
				_runes = (text ?? "").EnumerateRunes();
				_x = _y = 0;
				_current = default;
			}
			public readonly void Dispose() { }
		}

		public Enumerator GetEnumerator() => new(font, text, lineStep);
		IEnumerator<(Glyph Glyph, float X, float Y)> IEnumerable<(Glyph Glyph, float X, float Y)>.GetEnumerator() => GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}

	internal GlyphLayout Layout(string text, float lineStep) => new(this, text, lineStep);
}
