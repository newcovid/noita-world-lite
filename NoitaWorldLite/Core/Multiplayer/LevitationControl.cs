using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Server-computed target velocity in Terraria world pixels per tick; the capture stays on the server.</summary>
public readonly record struct LevitationControl(int Frames, float VelocityX, float VelocityY)
{
	public const int RefreshFrames = 6, LeaseFrames = 18;
	public bool Active => Frames > 0;
	public bool Valid => Frames >= 0 && float.IsFinite(VelocityX) && float.IsFinite(VelocityY);
	public string Key => Active ? $"True|{VelocityX:R}|{VelocityY:R}" : "False";
	public LevitationControl Lease(double age) => this with { Frames = CastFeedback.Remaining(Math.Min(Frames, LeaseFrames), age) };
	public static int Remaining(long until, long frame) => (int)Math.Clamp(until - frame + 1, 0, int.MaxValue);
	public void Write(BinaryWriter writer)
	{
		if (!Valid) throw new InvalidDataException("levitation control");
		writer.Write(Frames); writer.Write(VelocityX); writer.Write(VelocityY);
	}
	public static LevitationControl Read(BinaryReader reader)
	{
		var value = new LevitationControl(reader.ReadInt32(), Protocol.Finite(reader), Protocol.Finite(reader));
		if (!value.Valid) throw new InvalidDataException("levitation control");
		return value;
	}
}

/// <summary>A short client lease never extends the server's native capture lifetime.</summary>
public sealed class LevitationLease
{
	private LevitationControl _control;
	private uint _received;
	public void Set(LevitationControl control, double age, uint frame)
	{
		_control = control.Valid ? control.Lease(age) : default;
		_received = frame;
	}
	public bool TryGet(uint frame, bool absent, out LevitationControl control)
	{
		control = _control;
		return !absent && control.Active && unchecked(frame - _received) < (uint)control.Frames;
	}
	public void Clear() => _control = default;
}
