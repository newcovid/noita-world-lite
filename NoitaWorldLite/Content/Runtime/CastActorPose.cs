using System;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Host geometry and vitals sampled independently of the owner's gun. Registration and generation
/// are carried by the enclosing actor message so a reused Terraria slot cannot receive an old pose.</summary>
internal readonly record struct CastActorPose(Rectangle Bounds, Vector2 Centre, Vector2 Velocity, float Rotation,
	float ScaleX, float ScaleY, double Hp, double MaxHp, bool Friendly, bool Critter, bool Invulnerable,
	BerserkShots.PlayerModifiers Perks, int MagicCrit, CastCombatProfile Combat)
{
	internal static CastActorPose Of(NoitaEntity entity)
	{
		var player = (entity as PlayerProxy)?.Player;
		var npc = (entity as NpcProxy)?.Npc;
		var box = player?.Hitbox ?? npc?.Hitbox ?? Rectangle.Empty;
		var mortal = entity.First<MortalBehaviour>();
		if (mortal != null && npc == null && player == null) {
			float radius = mortal.WorldRadius;
			var at = mortal.WorldCenter;
			box = new((int)(at.X - radius), (int)(at.Y - radius), (int)(2 * radius), (int)(2 * radius));
		}
		var velocity = entity.First("CharacterDataComponent")?.V("mVelocity") ?? entity.First("VelocityComponent")?.V("mVelocity") ?? default;
		return new(box, new(entity.X, entity.Y), new(velocity.X, velocity.Y), entity.Rotation, entity.ScaleX, entity.ScaleY,
			NativeDamage.Hp(entity), NativeDamage.MaxHp(entity), npc?.friendly == true, npc?.CountsAsACritter == true,
			npc != null && (npc.dontTakeDamage || npc.life <= 0) || player != null && (player.dead || player.ghost) || mortal?.Dead == true,
			BerserkShots.PlayerModifiers.Of(player), player == null ? 0 : (int)player.GetTotalCritChance(Terraria.ModLoader.DamageClass.Magic), CastCombatProfile.Of(entity));
	}

	internal void Write(BinaryWriter w, bool includeCombat = true)
	{
		w.Write(Bounds.X); w.Write(Bounds.Y); w.Write(Bounds.Width); w.Write(Bounds.Height);
		w.Write(Centre.X); w.Write(Centre.Y); w.Write(Velocity.X); w.Write(Velocity.Y); w.Write(Rotation); w.Write(ScaleX); w.Write(ScaleY);
		w.Write(Hp); w.Write(MaxHp); w.Write(Friendly); w.Write(Critter); w.Write(Invulnerable);
		w.Write(Perks.Bits); w.Write(MagicCrit); w.Write(includeCombat); if (includeCombat) Combat.Write(w);
	}

	internal static CastActorPose Read(BinaryReader r)
	{
		var pose = new CastActorPose(new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), new(r.ReadSingle(), r.ReadSingle()),
			new(r.ReadSingle(), r.ReadSingle()), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadDouble(), r.ReadDouble(),
			r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean(), BerserkShots.PlayerModifiers.From(r.ReadByte()), r.ReadInt32(),r.ReadBoolean() ? CastCombatProfile.Read(r) : null);
		if (pose.Bounds.Width < 0 || pose.Bounds.Height < 0 || !float.IsFinite(pose.Centre.X) || !float.IsFinite(pose.Centre.Y) ||
			!float.IsFinite(pose.Velocity.X) || !float.IsFinite(pose.Velocity.Y) || !float.IsFinite(pose.Rotation) ||
			!float.IsFinite(pose.ScaleX) || !float.IsFinite(pose.ScaleY) || !double.IsFinite(pose.Hp) || !double.IsFinite(pose.MaxHp))
			throw new InvalidDataException("cast actor pose");
		return pose;
	}

	internal void Apply(CastActor actor)
	{
		actor.X = Centre.X; actor.Y = Centre.Y; actor.Bounds = Bounds; actor.Rotation = Rotation; actor.ScaleX = ScaleX; actor.ScaleY = ScaleY;
		actor.Friendly = Friendly; actor.Critter = Critter; actor.Invulnerable = Invulnerable;
		actor.Authoritative = this with { Combat = actor.Combat };
		actor.SetVelocity(Velocity);
		actor.Health.Observe(actor.LastSample, Hp, MaxHp);
		actor.ApplyHealth();
	}
}
