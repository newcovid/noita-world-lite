using System;
using System.Buffers.Binary;
using System.IO;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Multiplayer;

internal readonly record struct FungalProfileStamp(byte Revision, ulong Digest)
{
	internal void Write(BinaryWriter writer)
	{
		writer.Write(Revision);
		writer.Write(Digest);
	}

	internal static FungalProfileStamp Read(BinaryReader reader) => new(reader.ReadByte(), reader.ReadUInt64());
}

internal readonly record struct FungalShiftCue(byte Revision, long Frame, Guid Character, FungalShiftBanner Banner)
{
	internal const string BannerTexture = "data/ui_gfx/decorations/3piece_fungal_shift.png";
	internal const int Lifetime = 300;
	private const int MaxBannerText = 128;

	internal long VisibleAge(long shownFrame) => shownFrame < Frame ? -1 : shownFrame - Frame;

	internal void Write(BinaryWriter writer)
	{
		writer.Write(Revision);
		writer.Write(Frame);
		writer.Write(Character.ToByteArray());
		Protocol.Text(writer, Banner.Title, MaxBannerText);
		Protocol.Text(writer, Banner.Description, MaxBannerText);
		Protocol.Text(writer, Banner.MaterialLabel, MaxBannerText);
		Protocol.Text(writer, Banner.Texture, MaxBannerText);
		Protocol.Text(writer, Banner.Log, MaxBannerText);
	}

	internal static FungalShiftCue Read(BinaryReader reader)
	{
		byte revision = reader.ReadByte();
		long frame = reader.ReadInt64();
		Guid character = Protocol.Guid(reader);
		var banner = new FungalShiftBanner(Protocol.Text(reader, MaxBannerText), Protocol.Text(reader, MaxBannerText), Protocol.Text(reader, MaxBannerText),
			Protocol.Text(reader, MaxBannerText), Protocol.Text(reader, MaxBannerText));
		Protocol.End(reader);
		if (revision is < 1 or > FungalProfileJournal.MaxPairs || frame < 0 || character == Guid.Empty ||
			banner.Texture != BannerTexture)
			throw new InvalidDataException("fungal cue");
		return new(revision, frame, character, banner);
	}
}

/// <summary>The ordered native slot pairs shared by all peers of a shifted world.</summary>
internal sealed class FungalProfileJournal
{
	internal const int MaxPairs = 120;
	private readonly FungalMaterialPair[] _pairs;
	internal FungalProfileStamp Stamp { get; }

	private FungalProfileJournal(FungalMaterialPair[] pairs)
	{
		_pairs = pairs;
		Span<byte> bytes = stackalloc byte[1 + pairs.Length * 4];
		bytes[0] = (byte)pairs.Length;
		for (int i = 0; i < pairs.Length; i++) {
			BinaryPrimitives.WriteUInt16LittleEndian(bytes[(1 + i * 4)..], pairs[i].Source);
			BinaryPrimitives.WriteUInt16LittleEndian(bytes[(3 + i * 4)..], pairs[i].Target);
		}
		Stamp = new(bytes[0], Protocol.Hash(bytes));
	}

	internal static FungalProfileJournal From(FungalMaterialProfiles profiles)
	{
		if (profiles.AliasCount is < 1 or > MaxPairs) throw new ArgumentException("fungal profile count", nameof(profiles));
		var pairs = new FungalMaterialPair[profiles.AliasCount];
		for (int i = 0; i < pairs.Length; i++) {
			var alias = profiles.Alias(i);
			pairs[i] = new(alias.Source, profiles.SourceOf(alias.CopiedSlot));
		}
		return new(pairs);
	}

	internal void Write(BinaryWriter writer)
	{
		writer.Write(Stamp.Revision);
		foreach (var pair in _pairs) {
			writer.Write(pair.Source);
			writer.Write(pair.Target);
		}
	}

	internal static FungalProfileJournal Read(BinaryReader reader, int nativeCount)
	{
		int count = reader.ReadByte();
		if (count is < 1 or > MaxPairs) throw new InvalidDataException("fungal profile count");
		var pairs = new FungalMaterialPair[count];
		for (int i = 0; i < count; i++) {
			ushort source = reader.ReadUInt16(), target = reader.ReadUInt16();
			if (source == 0 || target == 0 || source == target || source >= nativeCount || target >= nativeCount)
				throw new InvalidDataException("fungal profile material");
			pairs[i] = new(source, target);
		}
		Protocol.End(reader);
		return new(pairs);
	}

	internal NoitaMaterials Compile(NoitaMaterials baseline)
	{
		var profiles = new FungalMaterialProfiles(baseline.Table.Count);
		profiles.Apply(_pairs);
		return baseline.WithFungalProfiles(profiles);
	}

	internal bool Extends(FungalProfileJournal previous) => previous == null ||
		_pairs.Length > previous._pairs.Length && _pairs.AsSpan(0, previous._pairs.Length).SequenceEqual(previous._pairs);
}
