using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>An owner proposal keeps its actual writer key and names the originating wand projectile, if any.</summary>
internal readonly record struct CastOwnerGroundProposal(CastGroundReceipt Page, CastEventKey? Root)
{
	internal const int MaxChanges = 4096;
	internal const int MaxParts = (MaxChanges + CastGroundReceipt.PerPage - 1) / CastGroundReceipt.PerPage;

	internal void Write(BinaryWriter writer)
	{
		writer.Write(Root.HasValue);
		if (Root is { } root) {
			writer.Write(root.PathHigh);
			writer.Write(root.PathLow);
		}
		Page.Write(writer);
	}

	internal static CastOwnerGroundProposal Read(BinaryReader reader, int width, int height, int tileTypes)
	{
		bool rooted = reader.ReadBoolean();
		ulong high = rooted ? reader.ReadUInt64() : 0;
		ulong low = rooted ? reader.ReadUInt64() : 0;
		var page = CastGroundReceipt.Read(reader, width, height, tileTypes);
		if (page.Event is not { } key || page.Parts > MaxParts || page.Tiles.Length == 0 || page.CastAge != -1)
			throw new InvalidDataException("cast owner ground page");
		return new(page, rooted ? new CastEventKey(key.Cast, high, low) : null);
	}
}

/// <summary>A reply settles just one proposed part. An installed page can carry its current foreground.</summary>
internal readonly record struct CastOwnerGroundReply(CastEventKey Event, ushort Part, ushort Parts, CastGroundReceipt Foreground = null)
{
	internal void Write(BinaryWriter writer)
	{
		writer.Write(Foreground != null);
		if (Foreground != null) Foreground.Write(writer);
		else {
			Event.Write(writer);
			writer.Write(Part);
			writer.Write(Parts);
		}
	}

	internal static CastOwnerGroundReply Read(BinaryReader reader, int width, int height, int tileTypes)
	{
		if (reader.ReadBoolean()) {
			var page = CastGroundReceipt.Read(reader, width, height, tileTypes);
			if (page.Event is not { } key || page.Parts > CastOwnerGroundProposal.MaxParts || page.Tiles.Length == 0 || page.CastAge != -1)
				throw new InvalidDataException("cast owner ground reply");
			return new(key, page.Part, page.Parts, page);
		}
		var rejected = CastEventKey.Read(reader);
		ushort part = reader.ReadUInt16(), parts = reader.ReadUInt16();
		if (parts == 0 || parts > CastOwnerGroundProposal.MaxParts || part >= parts)
			throw new InvalidDataException("cast owner ground reply part");
		Protocol.End(reader);
		return new(rejected, part, parts);
	}
}
