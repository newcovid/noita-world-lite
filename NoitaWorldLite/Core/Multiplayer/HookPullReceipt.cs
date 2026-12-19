using System;
using System.IO;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The anchor and the absolute velocity written by the installed hook's removal script, in Noita units.</summary>
internal readonly record struct HookPullMotion(CastEventKey Event, Vec2 Contact, Vec2 Velocity)
{
	private const float Speed = 800f;
	internal const float ContactTolerance = 2f;
	private const float VelocityTolerance = Speed * .05f;

	internal bool Valid {
		get {
			float speedSquared = Velocity.X * Velocity.X + Velocity.Y * Velocity.Y;
			return Event.Cast.IsValid && float.IsFinite(Contact.X) && float.IsFinite(Contact.Y) &&
				speedSquared >= (Speed - 1f) * (Speed - 1f) && speedSquared <= (Speed + 1f) * (Speed + 1f);
		}
	}

	internal bool Matches(HookPullMotion other) => SameAnchor(other) &&
		DistanceSquared(Velocity, other.Velocity) <= VelocityTolerance * VelocityTolerance;
	internal bool SameAnchor(HookPullMotion other) => Event == other.Event &&
		DistanceSquared(Contact, other.Contact) <= ContactTolerance * ContactTolerance;

	private static float DistanceSquared(Vec2 a, Vec2 b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
}

/// <summary>The locally accepted owner's actual floating-point collision box in Noita pixels.</summary>
internal readonly record struct HookPullBody(Vec2 Min, Vec2 Max)
{
	internal bool Reaches(Vec2 anchor)
	{
		if (!float.IsFinite(Min.X) || !float.IsFinite(Min.Y) || !float.IsFinite(Max.X) || !float.IsFinite(Max.Y) ||
			!(Min.X < Max.X && Min.Y < Max.Y)) return false;
		float dx = anchor.X - Math.Clamp(anchor.X, Min.X, Max.X);
		float dy = anchor.Y - Math.Clamp(anchor.Y, Min.Y, Max.Y);
		return dx * dx + dy * dy <= HookPullMotion.ContactTolerance * HookPullMotion.ContactTolerance;
	}
}

internal readonly record struct HookPullReceipt(uint Epoch, HookPullMotion Motion)
{
	internal bool Advances(uint currentEpoch) => Epoch > currentEpoch;
	internal void Write(BinaryWriter writer)
	{
		Validate();
		Motion.Event.Write(writer);
		writer.Write(Epoch);
		writer.Write(Motion.Contact.X);
		writer.Write(Motion.Contact.Y);
		writer.Write(Motion.Velocity.X);
		writer.Write(Motion.Velocity.Y);
	}

	internal static HookPullReceipt Read(BinaryReader reader)
	{
		var key = CastEventKey.Read(reader);
		var result = new HookPullReceipt(reader.ReadUInt32(), new(key,
			new(reader.ReadSingle(), reader.ReadSingle()), new(reader.ReadSingle(), reader.ReadSingle())));
		Protocol.End(reader);
		result.Validate();
		return result;
	}

	private void Validate()
	{
		if (Epoch == 0 || !Motion.Valid) throw new InvalidDataException("hook pull receipt");
	}
}
