using System;
using System.IO;

namespace NoitaWorld.Core;

/// <summary>A physical wand use is bound to its connection, world and input update before the server decides its outcome.</summary>
public readonly record struct CastInputKey(Guid WorldSession, uint ActorSession, Guid Wand, uint Input)
{
	public bool IsValid => WorldSession != Guid.Empty && ActorSession != 0 && Wand != Guid.Empty && Input != 0;

	public void Write(BinaryWriter writer)
	{
		if (!IsValid) throw new InvalidDataException("cast input identity");
		Span<byte> bytes = stackalloc byte[16];
		WorldSession.TryWriteBytes(bytes);
		writer.Write(bytes);
		writer.Write(ActorSession);
		Wand.TryWriteBytes(bytes);
		writer.Write(bytes);
		writer.Write(Input);
	}

	private static Guid ReadGuid(BinaryReader reader)
	{
		Span<byte> bytes = stackalloc byte[16];
		return reader.Read(bytes) == 16 ? new Guid(bytes) : throw new InvalidDataException("truncated cast identity");
	}

	public static CastInputKey Read(BinaryReader reader)
	{
		var key = new CastInputKey(ReadGuid(reader), reader.ReadUInt32(), ReadGuid(reader), reader.ReadUInt32());
		return key.IsValid ? key : throw new InvalidDataException("cast input identity");
	}
}

/// <summary>The parent, callback site and invocation/member inside that callback keep simultaneous births distinct.</summary>
public readonly record struct CastEventKey(CastInputKey Cast, ulong PathHigh, ulong PathLow)
{
	private const ulong MatterTag = 0xf05ec70000000000UL, MatterChildTag = 0xf05ec80000000000UL, TagMask = 0xffffff0000000000UL;
	internal bool IsSettlement => (PathHigh & TagMask) == MatterTag;
	internal bool IsSettlementChild => (PathHigh & TagMask) == MatterChildTag;
	internal bool IsPhysicalEffect => (PathHigh & 0xfffffe0000000000UL) == 0xf05ec60000000000UL
		? IsSettlement || IsSettlementChild : false;
	internal uint MatterFrame => (uint)PathHigh;
	internal ulong RandomOwner => IsSettlement || IsSettlementChild ? 0 : ((ulong)Cast.ActorSession << 32) | Cast.Input;
	internal CastEventKey MatterEffectIdentity => IsSettlement || IsSettlementChild
		? this with { Cast = new(Cast.WorldSession, 0, Guid.Empty, 0) } : this;
	internal bool TryPhysicalEffectIdentity(out CastEventKey result)
	{
		if (IsSettlement || IsSettlementChild) {
			result = this with { Cast = new(Cast.WorldSession, 0, Guid.Empty, 0) };
			return true;
		}
		result = default;
		return false;
	}
	// A material callback at this address has one foreground result even when two wands helped produce its input.
	// The wire still carries the actual wand that makes the recipient eligible for that operation.
	internal CastEventKey ForegroundIdentity => IsSettlement ? this with { Cast = Cast with { Wand = Guid.Empty, Input = 0 } } : this;
	internal static CastEventKey Settlement(CastInputKey cast, uint frame, byte kind, int x, int y, uint occurrence) =>
		new(cast, MatterTag | ((ulong)kind << 32) | frame, Mix(Mix(((ulong)(uint)x << 32) | (uint)y) + occurrence));

	public uint RandomSeed(uint channel) => (uint)Mix(PathHigh ^ PathLow ^ RandomOwner ^ ((ulong)channel << 40));
	public static CastEventKey Root(CastInputKey cast) => new(cast, 0x243f6a8885a308d3ul, 0x13198a2e03707344ul);

	public CastEventKey Child(uint site, uint occurrence, uint member, int targetId = 0, uint targetGeneration = 0)
	{
		ulong siteAndOccurrence = ((ulong)site << 32) | occurrence;
		ulong memberAndTarget = ((ulong)member << 32) | unchecked((uint)targetId);
		ulong high = Mix(PathHigh ^ siteAndOccurrence);
		ulong low = Mix(PathLow ^ memberAndTarget);
		ulong childHigh = Mix(high + low + targetGeneration);
		// A physical reaction and its children generate one set of random draws across all contributing owners.
		// Generic children and the material phase address domains are disjoint.
		childHigh = IsSettlement || IsSettlementChild ? (childHigh & ~TagMask) | MatterChildTag
			: (childHigh & TagMask) is MatterTag or MatterChildTag ? childHigh ^ (1UL << 63) : childHigh;
		return new(Cast, childHigh,
			Mix(low + (high >> 1) + ((ulong)targetGeneration << 32)));
	}

	// A fixed, process-independent integer mixer. The full root identity is retained in every key.
	private static ulong Mix(ulong value)
	{
		value = unchecked((value ^ (value >> 30)) * 0xbf58476d1ce4e5b9ul);
		value = unchecked((value ^ (value >> 27)) * 0x94d049bb133111ebul);
		return value ^ (value >> 31);
	}

	public void Write(BinaryWriter writer)
	{
		Cast.Write(writer);
		writer.Write(PathHigh);
		writer.Write(PathLow);
	}

	public static CastEventKey Read(BinaryReader reader) =>
		new(CastInputKey.Read(reader), reader.ReadUInt64(), reader.ReadUInt64());
}

/// <summary>Optional presentation metadata. Ordinary births keep a null reference and their original wire size.</summary>
public sealed class CastStamp(CastEventKey key)
{
	public CastEventKey Key { get; } = key;
	public bool Hidden { get; internal set; }
	public bool OwnerOnly { get; init; }
	internal bool HasTerminalParent { get; init; }
	internal ulong TerminalParentHigh { get; init; }
	internal ulong TerminalParentLow { get; init; }
	internal uint TerminalSite { get; init; }
	internal uint TerminalOrdinal { get; init; }
}
