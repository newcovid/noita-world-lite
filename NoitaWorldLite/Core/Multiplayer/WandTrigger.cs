using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct WandTriggerMessage(CastIntent Intent, uint Press, bool Held)
{
	public void Write(BinaryWriter w) { Intent.Write(w); w.Write(Press); w.Write(Held); }
	public static WandTriggerMessage Read(BinaryReader r)
	{
		var intent = CastIntent.Read(r); uint press = r.ReadUInt32(); byte held = r.ReadByte();
		if (press == 0 || press > intent.Input || held > 1) throw new InvalidDataException("wand trigger");
		return new(intent, press, held != 0);
	}
}

/// <summary>A held input leases server simulation, never queues missed shots or catches up in a burst.</summary>
public sealed class WandTrigger
{
	public const int LeaseMilliseconds = 500;
	public uint Press { get; private set; }
	public CastIntent Intent { get; private set; }
	public uint Revision { get; set; }
	public bool Held { get; private set; }
	private bool _tap;
	private long _until, _frame = long.MinValue;
	public bool Receive(WandTriggerMessage message, long now)
	{
		if (message.Press < Press) return false;
		if (message.Press > Press) {
			if (!message.Held || message.Press != message.Intent.Input) throw new InvalidDataException("wand trigger start");
			Press = message.Press; Intent = message.Intent; Revision = Intent.Revision;
			Held = _tap = true; _until = now + LeaseMilliseconds;
			return true;
		}
		if (message.Intent.Wand != Intent.Wand || message.Intent.Slot != Intent.Slot) throw new InvalidDataException("wand trigger identity");
		if (now >= _until) Cancel();
		if (!message.Held) Held = false;
		else if (Held) {
			_until = now + LeaseMilliseconds;
			Intent = Intent with { AimX = message.Intent.AimX, AimY = message.Intent.AimY };
		}
		return false;
	}
	public bool Step(long frame, long now)
	{
		if (now >= _until) Cancel();
		if ((!Held && !_tap) || frame == _frame) return false;
		_frame = frame; _tap = false;
		return true;
	}
	public void Cancel() { Held = false; _tap = false; }
}
