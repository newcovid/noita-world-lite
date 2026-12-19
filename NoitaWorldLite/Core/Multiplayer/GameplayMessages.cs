using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct Hello(Guid Nonce, byte[] Fingerprint, ushort ViewWidth, ushort ViewHeight, long SpellMoveNumber = 0)
{
	public void Write(BinaryWriter w) { w.Write(Nonce.ToByteArray()); w.Write(Fingerprint); w.Write(ViewWidth); w.Write(ViewHeight); w.Write(SpellMoveNumber); }
	public static Hello Read(BinaryReader r)
	{
		var h = new Hello(Protocol.Guid(r), Protocol.Bytes(r, 32), r.ReadUInt16(), r.ReadUInt16(), r.ReadInt64());
		if (h.Nonce == Guid.Empty || h.ViewWidth is < 320 or > 4096 || h.ViewHeight is < 200 or > 2160 || h.SpellMoveNumber < 0)
			throw new InvalidDataException("hello bounds");
		return h;
	}
}

public readonly record struct Welcome(Guid Nonce, WorldIdentity World, uint ActorSession, int Width, int Height, uint WorldSeed, byte[] Fingerprint)
{
	public void Write(BinaryWriter w)
	{
		w.Write(Nonce.ToByteArray()); w.Write(World.RunId.ToByteArray()); w.Write(World.Key.MainWorld.ToByteArray());
		w.Write(World.Key.Index); w.Write(World.Key.RunEpoch); w.Write(World.Session.ToByteArray()); w.Write(ActorSession);
		w.Write(Width); w.Write(Height); w.Write(WorldSeed); w.Write(Fingerprint);
	}
	public static Welcome Read(BinaryReader r, Guid nonce, byte[] fingerprint, int width, int height)
	{
		var receivedNonce = Protocol.Guid(r); var run = Protocol.Guid(r); var main = Protocol.Guid(r);
		int index = r.ReadInt32(); uint epoch = r.ReadUInt32(); var session = Protocol.Guid(r); uint actor = r.ReadUInt32();
		int w = r.ReadInt32(), h = r.ReadInt32(); uint seed = r.ReadUInt32(); byte[] fp = Protocol.Bytes(r, 32);
		if (receivedNonce != nonce || nonce == Guid.Empty || run == Guid.Empty || main == Guid.Empty || session == Guid.Empty ||
			actor == 0 || w != width || h != height || w is < Protocol.MinWorldWidth or > Protocol.MaxWorldSide || h is < Protocol.MinWorldHeight or > Protocol.MaxWorldSide || !fp.SequenceEqual(fingerprint))
			throw new InvalidDataException("welcome identity or content mismatch");
		return new(nonce, new(run, new(main, index, epoch), session), actor, w, h, seed, fp);
	}
}

public readonly record struct CastIntent(uint ActorSession, uint Input, byte Slot, Guid Wand, uint Revision, float AimX, float AimY)
{
	public CastInputKey Key(StreamGuard guard) => new(guard.World.Session, guard.ActorSession, Wand, Input);

	public void Write(BinaryWriter w)
	{
		w.Write(ActorSession); w.Write(Input); w.Write(Slot); w.Write(Wand.ToByteArray()); w.Write(Revision); w.Write(AimX); w.Write(AimY);
	}
	public static CastIntent Read(BinaryReader r)
	{
		var c = new CastIntent(r.ReadUInt32(), r.ReadUInt32(), r.ReadByte(), Protocol.Guid(r), r.ReadUInt32(), Protocol.Finite(r), Protocol.Finite(r));
		if (c.ActorSession == 0 || c.Input == 0 || c.Slot > 58 || c.Wand == Guid.Empty) throw new InvalidDataException("cast identity");
		return c;
	}
}

public readonly record struct OwnerCastCommand(CastIntent Intent, ulong Layout)
{
	public void Write(BinaryWriter writer)
	{
		Intent.Write(writer);
		writer.Write(Layout);
	}

	public static OwnerCastCommand Read(BinaryReader reader) => new(CastIntent.Read(reader), reader.ReadUInt64());
}

public enum CastStatus : byte { Accepted, NotReady, Actor, Wand, Revision, Cooldown, Empty, Invalid }
public static class CastRules
{
	public static CastStatus Validate(CastIntent intent, uint actor, byte selected, Guid wand, uint revision, WandState state,
		bool alive, bool ready, long tick, ActionCatalog catalog, bool unlimited = false)
	{
		if (!ready) return CastStatus.NotReady;
		if (!alive || intent.ActorSession != actor) return CastStatus.Actor;
		if (intent.Slot != selected || intent.Wand != wand) return CastStatus.Wand;
		if (intent.Revision != revision) return CastStatus.Revision;
		if (!Valid(state, catalog)) return CastStatus.Invalid;
		if (!state.CanCast(tick)) return CastStatus.Cooldown;
		if (!HasPlayableSlot(state, catalog, unlimited)) return CastStatus.Empty;
		return CastStatus.Accepted;
	}
	public static bool HasPlayableSlot(WandState state, ActionCatalog catalog, bool unlimited) =>
		state.Slots.Any(slot => slot != null &&
			(slot.UsesRemaining != 0 || unlimited && catalog[slot.ActionId]?.CanBeUnlimited == true));

	public static bool Valid(WandState s, ActionCatalog catalog) => s?.Stats != null && s.Slots != null && s.Slots.Length is > 0 and <= 256 &&
		s.Stats.Capacity == s.Slots.Length && s.Stats.ActionsPerRound is > 0 and <= 256 &&
		s.Stats.FireRateWait is >= -10_000_000 and <= 10_000_000 && s.Stats.ReloadTime is >= -10_000_000 and <= 10_000_000 &&
		float.IsFinite(s.Mana) && float.IsFinite(s.Stats.ManaMax) && float.IsFinite(s.Stats.ManaChargeSpeed) &&
		s.Mana >= 0 && s.Mana <= s.Stats.ManaMax && s.Stats.ManaMax is >= 0 and <= 1_000_000 &&
		s.Stats.ManaChargeSpeed is >= 0 and <= 1_000_000 && float.IsFinite(s.Stats.SpreadDegrees) &&
		float.IsFinite(s.Stats.SpeedMultiplier) && s.Stats.SpeedMultiplier is > 0 and <= 1000 &&
		s.Stats.AlwaysCasts.Count <= 256 && s.Stats.AlwaysCasts.All(id => id != null && catalog.Contains(id)) &&
		s.Slots.All(sl => sl == null || sl.Count is >= 1 and <= CardStack.MaxStack && sl.ActionId != null && catalog[sl.ActionId] is { } a &&
			(a.MaxUses < 0 ? sl.UsesRemaining == -1 : sl.Count == 1 && sl.UsesRemaining >= 0 && sl.UsesRemaining <= a.MaxUses));
}

public readonly record struct WandTimer(int Duration, int Remaining)
{
	public const int MaxFrames = 10_000_000;

	public static WandTimer At(long start, long end, long frame)
	{
		int duration = (int)Math.Clamp(end - start, 0, MaxFrames);
		return new(duration, (int)Math.Clamp(end - frame, 0, duration));
	}

	public (long Start, long End) Rebase(long frame, double age)
	{
		long end = frame + CastFeedback.Remaining(Remaining, age);
		return (end - Duration, end);
	}

	public void Write(BinaryWriter w) { w.Write(Duration); w.Write(Remaining); }

	public static WandTimer Read(BinaryReader r)
	{
		int duration = r.ReadInt32(), remaining = r.ReadInt32();
		if (duration is < 0 or > MaxFrames || remaining < 0 || remaining > duration)
			throw new InvalidDataException("wand timer");
		return new(duration, remaining);
	}
}

public sealed record WandSummary(Guid Wand, uint Revision, float Mana, int Wait, WandTimer CastDelay,
	WandTimer Reload, byte ManaFlash, int[] Uses, WandRechargeWindow Recharge = default)
{
	public void Write(BinaryWriter w)
	{
		w.Write(Wand.ToByteArray()); w.Write(Revision); w.Write(Mana); w.Write(Wait);
		CastDelay.Write(w); Reload.Write(w); w.Write(ManaFlash); w.Write((ushort)Uses.Length);
		foreach (int n in Uses) w.Write(n);
		Recharge.Write(w);
	}
	public static WandSummary Read(BinaryReader r)
	{
		Guid id = Protocol.Guid(r); uint rev = r.ReadUInt32(); float mana = Protocol.Finite(r, 1_000_000);
		int wait = r.ReadInt32();
		WandTimer delay = WandTimer.Read(r), reload = WandTimer.Read(r);
		byte flash = r.ReadByte();
		int n = r.ReadUInt16();
		if (id == Guid.Empty || mana < 0 || wait is < 0 or > WandTimer.MaxFrames || flash > WandState.ManaFlashFrames || n is < 1 or > 256)
			throw new InvalidDataException("wand summary");
		var uses = new int[n]; for (int i = 0; i < n; i++) { uses[i] = r.ReadInt32(); if (uses[i] < -1) throw new InvalidDataException("uses"); }
		return new(id, rev, mana, wait, delay, reload, flash, uses, WandRechargeWindow.Read(r));
	}
}

/// <summary>During a server correction, client messages preceding its acknowledgement cannot undo the result.</summary>
public sealed class DamageReceipt
{
	public uint Issued { get; private set; }
	public uint Applied { get; private set; }
	private uint _vitalsIssued;
	public bool Pending => Issued != Applied;
	public bool VitalsPending => Applied < _vitalsIssued;
	public uint Issue(bool affectsRecipient = true)
	{
		Issued = Protocol.Next(Issued);
		if (affectsRecipient) _vitalsIssued = Issued;
		return Issued;
	}
	public bool Apply(uint id)
	{
		if (id <= Applied) return false;
		if (id != Protocol.Next(Applied)) throw new InvalidDataException("damage sequence");
		Applied = id;
		return true;
	}
	public void Acknowledge(uint id)
	{
		if (id > Issued) throw new InvalidDataException("damage acknowledgement");
		Applied = Math.Max(Applied, id);
	}
}
