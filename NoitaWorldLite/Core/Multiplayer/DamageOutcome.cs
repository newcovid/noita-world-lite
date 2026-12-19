using System;
using System.IO;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

public enum DamageMotion : byte { None, Correct, WandRecoil }

public sealed record DamageOutcome(uint Event, byte Player, uint Actor, int Life, int Delta, bool Dead, bool Immune, int Immunity,
	float VelocityX, float VelocityY, int ShadowCooldown, int BrainAnimation, int Respawn, int[] Cooldowns, int[] Buffs, int[] BuffTimes,
	bool DeathSound, bool DeathGore, float RegenTime = 0, int RegenCount = 0, byte[] DeathReason = null, DamageFlashKind FlashKind = DamageFlashKind.Ordinary)
{
	public DamageMotion Motion { get; init; }
	public float PositionX { get; init; }
	public float PositionY { get; init; }
	public CastInputKey RecoilCast { get; init; }
	public float ImpulseX { get; init; }
	public float ImpulseY { get; init; }
	/// <summary>The longest death reason (the host's serialized PlayerDeathReason) an outcome carries.</summary>
	public const int MaxDeathReason = 2048;
	private const int MaxSpeed = 10_000, MaxHealth = 1_000_000, MaxCounter = 100_000_000, CooldownCount = 5, MaxBuffSlots = 256;

	public void Write(BinaryWriter w)
	{
		w.Write(Event); w.Write(Player); w.Write(Actor); w.Write(Life); w.Write(Delta); w.Write(Dead); w.Write(Immune); w.Write(Immunity);
		w.Write(VelocityX); w.Write(VelocityY); w.Write(ShadowCooldown); w.Write(BrainAnimation); w.Write(Respawn);
		foreach (int value in Cooldowns) w.Write(value);
		w.Write((ushort)Buffs.Length);
		for (int i = 0; i < Buffs.Length; i++) { w.Write(Buffs[i]); w.Write(BuffTimes[i]); }
		w.Write(DeathSound); w.Write(DeathGore);
		w.Write(RegenTime); w.Write(RegenCount);
		byte[] reason = DeathReason ?? Array.Empty<byte>();
		w.Write((ushort)reason.Length); w.Write(reason);
		w.Write((byte)FlashKind);
		w.Write((byte)Motion);
		if (Motion != DamageMotion.None) { w.Write(PositionX); w.Write(PositionY); }
		if (Motion == DamageMotion.WandRecoil) { RecoilCast.Write(w); w.Write(ImpulseX); w.Write(ImpulseY); }
	}
	public static DamageOutcome Read(BinaryReader r, int maxBuffs, int buffTypes)
	{
		uint ev = r.ReadUInt32(); byte player = r.ReadByte(); uint actor = r.ReadUInt32(); int life = r.ReadInt32(), delta = r.ReadInt32();
		byte dead = r.ReadByte(), immune = r.ReadByte(); int immunity = Counter(r);
		float vx = Protocol.Finite(r, MaxSpeed), vy = Protocol.Finite(r, MaxSpeed);
		int shadow = Counter(r), brain = Counter(r), respawn = Counter(r);
		var cooldowns = new int[CooldownCount]; for (int i = 0; i < CooldownCount; i++) cooldowns[i] = Counter(r);
		int count = r.ReadUInt16();
		if (ev == 0 || player >= 255 || actor == 0 || life is < 0 or > MaxHealth || delta is < -MaxHealth or > MaxHealth ||
			dead > 1 || immune > 1 || count != maxBuffs || count > MaxBuffSlots) throw new InvalidDataException("damage outcome");
		var buffs = new int[count]; var times = new int[count];
		for (int i = 0; i < count; i++) {
			buffs[i] = r.ReadInt32(); times[i] = Counter(r);
			if (buffs[i] < 0 || buffs[i] >= buffTypes) throw new InvalidDataException("buff type");
		}
		byte sound = r.ReadByte(), gore = r.ReadByte(); if (sound > 1 || gore > 1) throw new InvalidDataException("death presentation");
		float regenTime = Protocol.Finite(r, MaxCounter); int regenCount = r.ReadInt32();
		if (regenTime < 0 || regenCount is < -MaxCounter or > MaxCounter) throw new InvalidDataException("regeneration counter");
		int reasonLength = r.ReadUInt16(); if (reasonLength > MaxDeathReason) throw new InvalidDataException("death reason");
		byte[] reason = r.ReadBytes(reasonLength); if (reason.Length != reasonLength) throw new EndOfStreamException("death reason");
		var flashKind = (DamageFlashKind)r.ReadByte();
		if ((byte)flashKind > (byte)DamageFlashKind.Radioactive || delta >= 0 && flashKind != DamageFlashKind.Ordinary)
			throw new InvalidDataException("damage flash kind");
		var motion = (DamageMotion)r.ReadByte();
		if (motion > DamageMotion.WandRecoil) throw new InvalidDataException("damage motion kind");
		float x = 0, y = 0, dx = 0, dy = 0;
		CastInputKey key = default;
		if (motion != DamageMotion.None) { x = Protocol.Finite(r); y = Protocol.Finite(r); }
		if (motion == DamageMotion.WandRecoil) {
			key = CastInputKey.Read(r); dx = Protocol.Finite(r, MaxSpeed); dy = Protocol.Finite(r, MaxSpeed);
			// A zero impulse can cancel the local recoil of a cast that applied no formal impulse.
			if (key.ActorSession != actor || dead != 0 || dx == 0 && dy == 0 && delta != 0)
				throw new InvalidDataException("damage recoil cause");
		}
		return new(ev, player, actor, life, delta, dead == 1, immune == 1, immunity, vx, vy, shadow, brain, respawn, cooldowns, buffs, times, sound == 1, gore == 1, regenTime, regenCount,
			reason, flashKind) { Motion = motion, PositionX = x, PositionY = y, RecoilCast = key, ImpulseX = dx, ImpulseY = dy };
	}
	private static int Counter(BinaryReader r)
	{
		int n = r.ReadInt32(); if (n is < 0 or > 100_000_000) throw new InvalidDataException("vitals timer"); return n;
	}
}
