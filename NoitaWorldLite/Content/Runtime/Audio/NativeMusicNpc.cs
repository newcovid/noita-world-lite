using System;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Live music inputs travel with the NPC; each listener evaluates visibility and distance locally.</summary>
public sealed class NativeMusicNpc : GlobalNPC
{
	internal readonly record struct Affector(float Target, float Range, float Rise, byte FogThreshold, bool Immediate);
	internal readonly record struct SceneSource(Vector2 Offset, Affector[] Energy, bool Pursuit, bool Flying);
	private const int MaxAffectors = 16;
	private sealed record Snapshot(SceneSource Source);
	private volatile Snapshot _snapshot;

	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => lateInstantiation &&
		entity.ModNPC is NoitaCreature or PhysicsCreature;

	public override void SetDefaults(NPC npc) => _snapshot = null;

	internal static SceneSource? Read(NPC npc)
	{
		if (!npc.active || npc.life <= 0 || npc.ModNPC is not (NoitaCreature or PhysicsCreature))
			return null;
		if (!npc.TryGetGlobalNPC(out NativeMusicNpc current))
			return null;
		if (Main.netMode == NetmodeID.SinglePlayer)
			current.Refresh(npc);
		return current._snapshot?.Source;
	}

	private static SceneSource? Capture(NPC npc, Affector[] previous)
	{
		NpcProxy source = npc.ModNPC switch {
			NoitaCreature { PuppetOf: < 0 } creature => creature.Proxy,
			PhysicsCreature creature => creature.Proxy,
			_ => null,
		};
		if (source is not { Alive: true, Dying: false, Retired: false, Wreck: false, DeathSent: false } || npc.life <= 0)
			return null;

		var animal = source.First("AnimalAIComponent");
		bool pursuit = animal != null && source.HasTag("mortal") && TerrariaMusicRegion.QualifiesForCombatMusic(source) &&
			source.World?.Get(animal.I("mGreatestPrey")) is PlayerProxy { Alive: true, Dying: false } prey && prey.HasTag("player_unit");
		Span<Affector> affectors = stackalloc Affector[MaxAffectors];
		int count = 0;
		foreach (var component in source.Components) {
			if (component.TypeName != TerrariaMusicRegion.DangerComponent || !component.Enabled)
				continue;
			float target = component.F("energy_target"), range = component.F("fade_range"), rise = component.F("energy_lerp_up_speed_multiplier");
			if (!float.IsFinite(target) || !float.IsFinite(range) || !float.IsFinite(rise))
				continue;
			affectors[count++] = new(target, range, rise, (byte)Math.Clamp(component.I("fog_of_war_threshold", 200), 0, 255),
				component.B("trigger_danger_music", true));
			if (count == MaxAffectors)
				break;
		}
		if (!pursuit && count == 0)
			return null;

		Vector2 offset = source switch {
			CreatureProxy creature => creature.OriginFromCenter,
			PhysicsCreatureProxy creature => creature.OriginFromCenter,
			_ => Vector2.Zero,
		};
		Affector[] energy = affectors[..count].SequenceEqual(previous) ? previous ?? [] : affectors[..count].ToArray();
		return new(offset, energy, pursuit, pursuit && animal.B("can_fly"));
	}

	public override void PostAI(NPC npc)
	{
		if (Main.netMode == NetmodeID.Server && Refresh(npc))
			npc.netUpdate = true;
	}

	private bool Refresh(NPC npc)
	{
		SceneSource? previous = _snapshot?.Source;
		SceneSource? next = Capture(npc, previous?.Energy);
		if (next == previous)
			return false;
		_snapshot = next is { } source ? new Snapshot(source) : null;
		return true;
	}

	public override void SendExtraAI(NPC npc, BitWriter bits, BinaryWriter writer)
	{
		var snapshot = _snapshot;
		bits.WriteBit(snapshot != null);
		if (snapshot == null)
			return;
		var source = snapshot.Source;
		bits.WriteBit(source.Pursuit);
		bits.WriteBit(source.Flying);
		writer.Write(source.Offset.X);
		writer.Write(source.Offset.Y);
		writer.Write((byte)source.Energy.Length);
		foreach (Affector energy in source.Energy) {
			bits.WriteBit(energy.Immediate);
			writer.Write(energy.Target);
			writer.Write(energy.Range);
			writer.Write(energy.Rise);
			writer.Write(energy.FogThreshold);
		}
	}

	public override void ReceiveExtraAI(NPC npc, BitReader bits, BinaryReader reader)
	{
		if (!bits.ReadBit()) {
			_snapshot = null;
			return;
		}
		bool pursuit = bits.ReadBit(), flying = bits.ReadBit();
		Vector2 offset = new(Protocol.Finite(reader), Protocol.Finite(reader));
		int count = reader.ReadByte();
		if (count > MaxAffectors)
			throw new InvalidDataException("music affector count");
		Affector[] energy = count == 0 ? [] : new Affector[count];
		for (int i = 0; i < count; i++) {
			bool immediate = bits.ReadBit();
			energy[i] = new(Protocol.Finite(reader), Protocol.Finite(reader), Protocol.Finite(reader), reader.ReadByte(), immediate);
		}
		_snapshot = new(new(offset, energy, pursuit, flying));
	}
}
