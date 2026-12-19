using System;
using System.IO;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>One completed gun.lua draw, before this update's mana recharge. Frame is on the server's wand clock.</summary>
internal readonly record struct WandDrawReceipt(long Frame, ulong Deck, ulong Actions, float Mana, float Spent,
	int Wait, WandTimer Delay, WandTimer Reload, int Flash, WandRechargeWindow Charge,
	int BackupBefore = 0, int BackupSpent = 0)
{
	internal float WandSpent => Spent - BackupSpent;

	internal static WandDrawReceipt Capture(WandEngine engine, WandState wand, CastResult result, long frame, WandRechargeWindow charge)
	{
		ulong actions = NoitaHashing.Fnv64OffsetBasis;
		foreach (string name in result.ActionsPlayed) {
			actions = NoitaHashing.Fnv1a64Step(actions, name);
			actions = NoitaHashing.Fnv1a64Step(actions, (byte)0xff);
		}
		uint flags = (result.Reloaded ? 1u : 0) | (result.NotEnoughMana ? 2u : 0) | (result.ActionConsumed ? 4u : 0);
		actions = NoitaHashing.Fnv1a64Step(actions, flags);
		actions = NoitaHashing.Fnv1a64Step(actions, BitConverter.SingleToUInt32Bits(result.Recoil));
		int Remaining(long end) => (int)Math.Clamp(end - frame, 0, WandTimer.MaxFrames);
		return new(frame, engine.DrawFingerprint(wand), actions, wand.Mana, result.ManaBefore - result.ManaAfter,
			Remaining(wand.NextCastFrame), WandTimer.At(wand.CastDelayStartFrame, wand.CastDelayEndFrame, frame),
			WandTimer.At(wand.ReloadStartFrame, wand.ReloadEndFrame, frame), Remaining(wand.ManaFlashEndFrame), charge,
			result.BackupManaBefore, result.BackupManaSpent);
	}

	internal bool SameDraw(WandDrawReceipt other) => Difference(other) == null;
	internal string Difference(WandDrawReceipt other)
	{
		if (Deck != other.Deck) return "deck";
		if (Actions != other.Actions) return "actions";
		if (BackupBefore != other.BackupBefore || BackupSpent != other.BackupSpent) return "backupMana";
		if (!(Math.Abs(Spent - other.Spent) <= Math.Max(.001f, MathF.Abs(Mana + BackupBefore) * 2e-7f))) return "spentMana";
		if (Wait != other.Wait) return "nextCast";
		if (Delay.Duration != other.Delay.Duration) return "delay";
		return Reload.Duration == other.Reload.Duration ? null : "reload";
	}

	internal void ApplyTimers(WandState state, long frame)
	{
		state.NextCastFrame = frame + Wait;
		(state.CastDelayStartFrame, state.CastDelayEndFrame) = Delay.Rebase(frame, 0);
		(state.ReloadStartFrame, state.ReloadEndFrame) = Reload.Rebase(frame, 0);
		state.ManaFlashEndFrame = frame + Flash;
	}
	internal void Write(BinaryWriter writer)
	{
		writer.Write(Frame); writer.Write(Deck); writer.Write(Actions); writer.Write(Mana); writer.Write(Spent); writer.Write(Wait);
		Delay.Write(writer); Reload.Write(writer); writer.Write(Flash); Charge.Write(writer);
		writer.Write(BackupBefore); writer.Write(BackupSpent);
	}
	internal static WandDrawReceipt Read(BinaryReader reader)
	{
		var result = new WandDrawReceipt(reader.ReadInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadSingle(),
			reader.ReadSingle(), reader.ReadInt32(), WandTimer.Read(reader), WandTimer.Read(reader), reader.ReadInt32(), WandRechargeWindow.Read(reader),
			reader.ReadInt32(), reader.ReadInt32());
		if (result.Frame < 0 || !float.IsFinite(result.Mana) || !float.IsFinite(result.Spent) ||
			result.Wait is < 0 or > WandTimer.MaxFrames || result.Flash is < 0 or > WandTimer.MaxFrames ||
			result.BackupBefore is < 0 or > 1_000_000 || result.BackupSpent < 0 || result.BackupSpent > result.BackupBefore)
			throw new InvalidDataException("wand draw receipt");
		return result;
	}
}
