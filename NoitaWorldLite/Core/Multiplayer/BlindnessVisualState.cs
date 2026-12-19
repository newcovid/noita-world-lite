using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Owner presentation sampled at an authoritative character update.</summary>
internal readonly record struct BlindnessVisualState(uint Lease, ushort Log)
{
	internal const string Effect = "BLINDNESS";
	private const int FadeFrames = 300;
	internal const int LogFrames = 300;
	private const uint MaxLease = (uint)int.MaxValue + 1;

	// The original draws the holder at zero remaining frames before removing it.
	internal bool Active => Lease != 0;
	internal int Frames => Active ? (int)(Lease - 1) : 0;
	internal int LogAge => Log == 0 ? -1 : Log - 1;
	internal float Opacity => Math.Min(1f, Frames / (float)FadeFrames);
	internal static BlindnessVisualState Sample(uint frame, uint? until, uint? loggedAt)
	{
		int remaining = until is { } end ? unchecked((int)(end - frame)) : -1;
		uint logAge = loggedAt is { } start ? unchecked(frame - start) : uint.MaxValue;
		return new(remaining < 0 ? 0 : (uint)remaining + 1, logAge <= LogFrames ? (ushort)(logAge + 1) : (ushort)0);
	}

	internal BlindnessVisualState After(uint frames) => new(Lease > frames ? Lease - frames : 0,
		Log != 0 && frames <= (uint)(LogFrames + 1 - Log) ? (ushort)(Log + frames) : (ushort)0);

	internal BlindnessVisualState Aged(double milliseconds) => After((uint)Math.Clamp(
		double.IsFinite(milliseconds) ? milliseconds * 60 / 1000 : 0, 0, uint.MaxValue));

	internal void Write(BinaryWriter writer)
	{
		Validate();
		writer.Write(Lease);
		writer.Write(Log);
	}

	internal static BlindnessVisualState Read(BinaryReader reader)
	{
		var value = new BlindnessVisualState(reader.ReadUInt32(), reader.ReadUInt16());
		value.Validate();
		return value;
	}

	private void Validate()
	{
		if (Lease > MaxLease || Log > LogFrames + 1) throw new InvalidDataException("blindness visual state");
	}
}
