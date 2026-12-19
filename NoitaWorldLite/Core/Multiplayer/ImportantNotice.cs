using System;
using System.IO;
using System.Text;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Multiplayer;

internal readonly record struct ImportantNotice(string Title, string Description, string Decoration)
{
	private const int MaxTitle = 512, MaxDescription = 2048, MaxDecoration = 256;

	internal static bool TryCreate(string title, string description, string decoration, out ImportantNotice notice)
	{
		notice = default;
		description ??= "";
		if (string.IsNullOrWhiteSpace(title) || !Fits(title, MaxTitle) || !Fits(description, MaxDescription))
			return false;
		notice = new(title, description, LuaPostFxImages.VirtualPath(decoration, ".png") && Fits(decoration, MaxDecoration) ? decoration : "");
		return true;
	}

	private static bool Fits(string text, int max)
	{
		if (text.Length > max) return false;
		try { return Protocol.Utf8.GetByteCount(text) <= max; }
		catch (EncoderFallbackException) { return false; }
	}

	internal void Write(BinaryWriter writer)
	{
		Protocol.Text(writer, Title, MaxTitle);
		Protocol.Text(writer, Description, MaxDescription);
		Protocol.Text(writer, Decoration, MaxDecoration);
	}

	internal static ImportantNotice Read(BinaryReader reader)
	{
		string title = Protocol.Text(reader, MaxTitle);
		string description = Protocol.Text(reader, MaxDescription);
		string decoration = Protocol.Text(reader, MaxDecoration);
		if (!TryCreate(title, description, decoration, out var notice) || notice.Decoration != decoration)
			throw new InvalidDataException("invalid important notice");
		return notice;
	}
}
