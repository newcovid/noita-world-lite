using System;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

public static class ControlSuppression
{
	public static void Apply(NoitaEntity target, int frames)
	{
		EffectControls.Apply(target, frames);
		if (target is NpcProxy npc && npc.Npc.ModNPC is not (global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature))
			BodyDamage.Note("disable_movement_npc", "Vanilla NPCs have no input interface: native control suppression retains host buff behavior");
	}
}

/// <summary>Suppress new host inputs. Existing velocity, gravity, collisions and external impulses remain the host's.</summary>
public sealed class ControlSuppressionPlayer : ModPlayer
{
	private uint _received;
	private int _frames;
	public static bool IsBlocked(Player player) => player?.active == true && !player.dead &&
		player.GetModPlayer<ControlSuppressionPlayer>().Blocked;
	private bool Blocked => Main.netMode == NetmodeID.MultiplayerClient
		? _frames > 0 && unchecked(Main.GameUpdateCount - _received) < (uint)_frames
		: EffectControls.Prepare(TWorld.Instance?.PlayerEntityIfAny(Player));
	internal void FromServer(int frames, double age)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		_frames = CharacterEffects.ControlLease(frames, age);
		_received = Main.GameUpdateCount;
	}
	private void Suppress()
	{
		if (!IsBlocked(Player)) return;
		Player.controlLeft = Player.controlRight = Player.controlUp = Player.controlDown = Player.controlJump = false;
		Player.controlUseItem = Player.controlUseTile = Player.controlHook = false;
		Player.noItems = true;
	}
	public override void SetControls() => Suppress();
	public override void PreUpdateMovement() => Suppress();
	public override bool CanUseItem(Item item) => !IsBlocked(Player);
	private void Clear()
	{
		_frames = 0;
		EffectControls.Clear(TWorld.Instance?.PlayerEntityIfAny(Player));
	}
	public override void OnEnterWorld() => Clear();
	public override void PlayerDisconnect() => Clear();
	public override void UpdateDead() => Clear();
	public override void OnRespawn() => Clear();
}
