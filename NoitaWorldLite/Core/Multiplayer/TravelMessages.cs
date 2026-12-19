using System;
using System.IO;
using NoitaWorld.Core.WorldGen;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// Server → client: go to another world (MP S5). The world the player is in decides the trip (its edge, its sky, its hell
/// entrance, a portal); the client asks the library to move it, and tells the next world the trip on arriving so that
/// world's server puts it where the trip lands. <see cref="Zone"/> is the hell entrance it went down by (-1: none).
/// </summary>
public readonly record struct TravelOrder(int Destination, ArrivalKind Arrival, float X, float Y, float VelocityX, float VelocityY, short Zone, float Gravity = 1)
{
	public WorldJourney Trip => new(Destination, Arrival, X, Y);

	public void Write(BinaryWriter w)
	{
		w.Write(Destination); w.Write((byte)Arrival); w.Write(X); w.Write(Y); w.Write(VelocityX); w.Write(VelocityY); w.Write(Zone); w.Write(Gravity);
	}

	public static TravelOrder Read(BinaryReader r)
	{
		int destination = r.ReadInt32();
		var arrival = (ArrivalKind)r.ReadByte();
		var order = new TravelOrder(destination, arrival, Protocol.Finite(r, 1e7f), Protocol.Finite(r, 1e7f), Protocol.Finite(r, 1e4f), Protocol.Finite(r, 1e4f), r.ReadInt16(), ReadGravity(r));
		if (!Valid(destination) || !Enum.IsDefined(arrival) || order.Zone < -1 || order.Zone > 64) throw new InvalidDataException("travel order");
		return order;
	}

	public static float ReadGravity(BinaryReader r)
	{
		float value = Protocol.Finite(r, 1);
		if (value != -1 && value != 1) throw new InvalidDataException("travel gravity");
		return value;
	}

	/// <summary>The main world or one of the registered sub-worlds.</summary>
	public static bool Valid(int world) => world == 0 || SubworldArea.For(world, WorldGenerator.Kind.Normal) != null;
}

/// <summary>Client → server: the trip that brought the player into this world.</summary>
public readonly record struct TravelArrival(TravelOrder Order)
{
	public void Write(BinaryWriter w) => Order.Write(w);
	public static TravelArrival Read(BinaryReader r) => new(TravelOrder.Read(r));
}

public enum TravelState : byte { Queued = 1, Starting, Generating, Prepared }

/// <summary>
/// Server → client in the loading screen: why its world is not there yet. Sent by the main server to a player whose
/// sub-world server is queued or still starting; <see cref="Progress"/> is that server's own loading line.
/// </summary>
public readonly record struct TravelStatus(int World, TravelState State, SubserverWait Reason, byte Ahead, ushort Seconds, string Progress)
{
	public void Write(BinaryWriter w)
	{
		w.Write(World); w.Write((byte)State); w.Write((byte)Reason); w.Write(Ahead); w.Write(Seconds); Protocol.Text(w, Progress, 256);
	}

	public static TravelStatus Read(BinaryReader r)
	{
		var s = new TravelStatus(r.ReadInt32(), (TravelState)r.ReadByte(), (SubserverWait)r.ReadByte(), r.ReadByte(), r.ReadUInt16(), Protocol.Text(r, 256));
		if (!TravelOrder.Valid(s.World) || s.World == 0 || !Enum.IsDefined(s.State) || !Enum.IsDefined(s.Reason)) throw new InvalidDataException("travel status");
		return s;
	}
}

public enum RunNoticeKind : byte
{
	/// <summary>New Game+ starts in <see cref="RunNotice.Seconds"/>.</summary>
	Countdown = 1,
	/// <summary>Everyone is coming back to the main world.</summary>
	Recall,
	/// <summary>The new round (<see cref="RunNotice.Value"/>) has begun.</summary>
	Applied,
	/// <summary>The run's epoch changed: the client starts its session with the server again.</summary>
	Renew,
	/// <summary>The server of the sub-world <see cref="RunNotice.Value"/> stopped while the player was there.</summary>
	Stopped,
}

/// <summary>Server → client (and main → sub-world servers, which pass it on): the run's New Game+ as it happens, a stopped sub-world.</summary>
public readonly record struct RunNotice(RunNoticeKind Kind, byte Seconds, int Value)
{
	public void Write(BinaryWriter w) { w.Write((byte)Kind); w.Write(Seconds); w.Write(Value); }

	public static RunNotice Read(BinaryReader r)
	{
		var n = new RunNotice((RunNoticeKind)r.ReadByte(), r.ReadByte(), r.ReadInt32());
		bool value = n.Kind == RunNoticeKind.Stopped ? TravelOrder.Valid(n.Value) && n.Value != 0 : n.Value is >= 0 and <= 10_000;
		if (!Enum.IsDefined(n.Kind) || n.Seconds > NewGamePlusFlow.Seconds || !value) throw new InvalidDataException("run notice");
		return n;
	}
}
