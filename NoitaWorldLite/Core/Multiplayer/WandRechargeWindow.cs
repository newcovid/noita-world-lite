using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The two recharge sources remaining at a wand's authoritative mana sample.</summary>
public readonly record struct WandRechargeWindow(int IngestionFrames, int KillFrames, int NextIngestionGap, bool BeforeCharge)
{
	internal const int ExtraSteps = 3, KillDuration = 150, IngestionCycle = 151;
	public int BoostFrames => Math.Max(IngestionFrames, KillFrames);
	internal int ExtraThisStep => ExtraSteps *
		((IngestionFrames > 0 && NextIngestionGap != 1 ? 1 : 0) + (KillFrames > 0 ? 1 : 0));

	internal long RebaseFrame(long frame, double age)
	{
		int elapsed = (int)Math.Clamp(double.IsFinite(age) ? age * 60 / 1000 : 0, 0, WandTimer.MaxFrames);
		return frame - elapsed - (BeforeCharge ? 1 : 0);
	}

	internal static (int Frames, int Gap) IngestionWindow(int positiveDoseFrames, int holderFrames)
	{
		if (positiveDoseFrames == 0) return (Math.Min(holderFrames, 2), 0);
		int gap = holderFrames + 1;
		int lastPhase = (positiveDoseFrames + IngestionCycle - gap) % IngestionCycle;
		// A zero-dose tail requires a live positive-count holder after the last dose step.
		int tail = lastPhase is 0 or IngestionCycle - 1 ? 0 : 1;
		int frames = Math.Min(WandTimer.MaxFrames, positiveDoseFrames + tail);
		return (frames, gap <= frames ? gap : 0);
	}

	internal void Write(BinaryWriter writer)
	{
		Validate();
		writer.Write((uint)IngestionFrames << 1 | (BeforeCharge ? 1u : 0u));
		writer.Write((byte)KillFrames);
		writer.Write((byte)NextIngestionGap);
	}

	internal static WandRechargeWindow Read(BinaryReader reader)
	{
		uint packed = reader.ReadUInt32();
		var window = new WandRechargeWindow((int)(packed >> 1), reader.ReadByte(), reader.ReadByte(), (packed & 1) != 0);
		window.Validate();
		return window;
	}

	private void Validate()
	{
		if (IngestionFrames is < 0 or > WandTimer.MaxFrames || KillFrames is < 0 or > KillDuration ||
			NextIngestionGap is < 0 or > IngestionCycle || NextIngestionGap > IngestionFrames)
			throw new InvalidDataException("wand recharge duration");
	}

	internal WandRechargeWindow Advance(long elapsed)
	{
		elapsed = Math.Max(0, elapsed);
		int ingestion = (int)Math.Max(0, IngestionFrames - elapsed);
		int kill = (int)Math.Max(0, KillFrames - elapsed);
		int gap = NextIngestionGap == 0 ? 0 : (int)((NextIngestionGap - 1 - elapsed % IngestionCycle + IngestionCycle) % IngestionCycle) + 1;
		return new(ingestion, kill, gap <= ingestion ? gap : 0, BeforeCharge: false);
	}

	internal float Project(float mana, float maximum, float chargePerSecond, long elapsed)
	{
		elapsed = Math.Max(0, elapsed);
		long ingestion = Math.Min(elapsed, IngestionFrames), kill = Math.Min(elapsed, KillFrames);
		if (NextIngestionGap != 0 && ingestion >= NextIngestionGap)
			ingestion -= 1 + (ingestion - NextIngestionGap) / IngestionCycle;
		return Math.Min(maximum, mana + chargePerSecond / WorldScale.TicksPerSecondF * (elapsed + ExtraSteps * (ingestion + kill)));
	}
}
