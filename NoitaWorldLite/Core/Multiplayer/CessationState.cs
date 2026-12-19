using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Owner-authored absence: all observers use the same anchor and remaining simulation time.</summary>
public readonly record struct CessationState(int Frames, float X, float Y, float VelocityX, float VelocityY, Guid Ticket)
{
	public bool Active => Frames > 0;
	public bool Valid => Frames >= 0 && float.IsFinite(X) && float.IsFinite(Y) &&
		float.IsFinite(VelocityX) && float.IsFinite(VelocityY);
	// The duration ages locally; changes in presence, anchor or credential need an immediate update.
	public string Key => $"{Active}|{X:R}|{Y:R}|{VelocityX:R}|{VelocityY:R}|{Ticket}";
	public CessationState Aged(double milliseconds) => this with { Frames = CastFeedback.Remaining(Frames, milliseconds) };
	public CessationState ForObserver(bool owner) => owner ? this : this with { Ticket = Guid.Empty };
	public void Write(BinaryWriter writer)
	{
		if (!Valid) throw new InvalidDataException("cessation state");
		writer.Write(Frames); writer.Write(X); writer.Write(Y); writer.Write(VelocityX); writer.Write(VelocityY);
		writer.Write(Ticket.ToByteArray());
	}
	public static CessationState Read(BinaryReader reader)
	{
		var state = new CessationState(reader.ReadInt32(), Protocol.Finite(reader), Protocol.Finite(reader),
			Protocol.Finite(reader), Protocol.Finite(reader), Protocol.Guid(reader));
		if (!state.Valid) throw new InvalidDataException("cessation state");
		return state;
	}
}
