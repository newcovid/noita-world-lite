using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The slot can be reused, and the same physical wand can be dropped again.</summary>
public readonly record struct GroundWandKey(ushort Slot, Guid Wand, Guid Drop)
{
	public bool Matches(int slot, Guid wand, Guid drop) => Drop != Guid.Empty && Wand != Guid.Empty &&
		Slot == slot && Wand == wand && Drop == drop;

	public void Write(BinaryWriter writer)
	{
		writer.Write(Slot);
		writer.Write(Wand.ToByteArray());
		writer.Write(Drop.ToByteArray());
	}

	public static GroundWandKey Read(BinaryReader reader)
	{
		var key = new GroundWandKey(reader.ReadUInt16(), Protocol.Guid(reader), Protocol.Guid(reader));
		if (key.Wand == Guid.Empty || key.Drop == Guid.Empty) throw new InvalidDataException("ground wand identity");
		return key;
	}
}

/// <summary>The receipt is immutable once recorded. An unknown role outcome keeps the item in world custody.</summary>
public readonly record struct GroundWandReceipt(int Slot)
{
	public const int AwaitingRole = -2;
	public const int Declined = -1;
	public bool Complete => Slot >= Declined;
	public bool Accepted => Slot >= 0;
	public bool CanRecord(GroundWandReceipt next) => next.Complete && (!Complete || this == next);
}

/// <summary>A confirmed role delivery can release the physical wand once, even when the native slot changes.</summary>
public readonly record struct GroundWandCarry(Guid Wand, Guid Delivery)
{
	public bool Matches(Guid wand, Guid delivery) => Wand != Guid.Empty && Delivery != Guid.Empty && Wand == wand && Delivery == delivery;
}
