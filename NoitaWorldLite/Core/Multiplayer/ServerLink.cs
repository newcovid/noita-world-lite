using System;
using System.IO;
using NoitaWorld.Core.WorldGen;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Messages between the main server and its sub-world servers (MP S5).</summary>
public enum LinkKind : byte
{
	/// <summary>Sub → main: the run changes a sub-world asks for. Main → sub: the run's changes.</summary>
	Run = 1,
	/// <summary>Main → sub: the whole run, when a sub-world server comes up.</summary>
	RunReset,
	/// <summary>Terraria's records and hardmode, both ways.</summary>
	Progress,
	/// <summary>Main → sub: the main world's sky.</summary>
	Sky,
	/// <summary>Sub → main: a Sampo asks for New Game+. Main → sub: the countdown, the recall, the new round.</summary>
	NewGamePlus,
	/// <summary>Test harness only.</summary>
	Test,
	/// <summary>Sub → main: the owning fused world's actual parent layout for new vertical servers.</summary>
	Parent,
	EntityCarry,
}

public readonly record struct LinkPacket(LinkKind Kind, int World, byte[] Body);

/// <summary>
/// Framing for the library's pipe between the servers: it hands the mod a reader at the start of the payload and no
/// length, so each message carries its own, with the protocol version (the processes run one build).
/// </summary>
public static class ServerLink
{
	public const byte Magic = 0xA7;
	public const int Header = 10, MaxBody = 32 * 1024;

	/// <summary>Reply routing converts a logical Noita world to the library's registered list index.</summary>
	public static int ReplyDestination(int world, Func<int, int> idOf, int registeredCount)
	{
		int id = idOf(world);
		if (id < 0 || id >= registeredCount) throw new InvalidDataException("unregistered reply world");
		return id;
	}

	public static byte[] Encode(LinkKind kind, int world, Action<BinaryWriter> body)
	{
		using var ms = new MemoryStream();
		using var w = new BinaryWriter(ms);
		w.Write(Magic); w.Write(Protocol.Version); w.Write((byte)kind); w.Write(world); w.Write((ushort)0);
		body(w);
		long length = ms.Length - Header;
		if (length > MaxBody) throw new InvalidDataException("link body");
		ms.Position = Header - 2;
		w.Write((ushort)length);
		return ms.ToArray();
	}

	public static LinkPacket Decode(BinaryReader r)
	{
		if (r.BaseStream.Length - r.BaseStream.Position < Header) throw new InvalidDataException("link header");
		if (r.ReadByte() != Magic) throw new InvalidDataException("link magic");
		if (r.ReadUInt16() != Protocol.Version) throw new InvalidDataException("link version");
		var kind = (LinkKind)r.ReadByte();
		if (!Enum.IsDefined(kind)) throw new InvalidDataException("link kind");
		int world = r.ReadInt32();
		if (world != 0 && SubworldArea.For(world, WorldGenerator.Kind.Normal) == null) throw new InvalidDataException("link world");
		int length = r.ReadUInt16();
		if (length > MaxBody) throw new InvalidDataException("link body");
		return new LinkPacket(kind, world, Protocol.Bytes(r, length));
	}
}

/// <summary>A Sampo asks the coordinator for New Game+ (sub → main): who brought it and the round it starts.</summary>
public readonly record struct NewGamePlusRequest(int Player, string Name, int NextRound)
{
	public void Write(BinaryWriter w) { w.Write((byte)Player); Protocol.Text(w, Name, 64); w.Write(NextRound); }

	public static NewGamePlusRequest Read(BinaryReader r)
	{
		var q = new NewGamePlusRequest(r.ReadByte(), Protocol.Text(r, 64), r.ReadInt32());
		if (q.Player >= 255 || q.NextRound is < 1 or > 10_000) throw new InvalidDataException("NG+ request");
		return q;
	}
}
