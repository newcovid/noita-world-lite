using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using NumVector2 = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Per-player runtime adapter for <see cref="CharacterImpulseChannel"/>. Tracks velocity injected by Noita wand
/// recoil, hooks, black holes, force scripts, and direct <c>CharacterDataComponent.mVelocity</c> writes
/// independently from Terraria movement so per-tick damping and saturation caps apply only to Noita external
/// impulses.
/// </summary>
public sealed class NoitaImpulsePlayer : ModPlayer
{
	private NumVector2 _tracked;

	internal bool HasActiveHorizontalImpulse => _tracked.X != 0f;

	internal static bool HasHorizontalImpulse(Player player) =>
		player != null && player.TryGetModPlayer(out NoitaImpulsePlayer channel) && channel.HasActiveHorizontalImpulse;

	internal static Vector2 ApplyImpulse(Player player, Vector2 worldDelta)
	{
		if (player == null) return Vector2.Zero;
		var host = ToNumeric(player.velocity);
		var delta = ToNumeric(worldDelta);
		NumVector2 applied;
		if (player.TryGetModPlayer(out NoitaImpulsePlayer channel)) {
			applied = CharacterImpulseChannel.ApplyImpulse(ref channel._tracked, ref host, delta, player.gravDir);
		}
		else {
			NumVector2 scratch = NumVector2.Zero;
			applied = CharacterImpulseChannel.ApplyImpulse(ref scratch, ref host, delta, player.gravDir);
		}
		player.velocity = ToXna(host);
		return ToXna(applied);
	}

	internal static Vector2 SetVelocity(Player player, Vector2 worldTarget)
	{
		if (player == null) return Vector2.Zero;
		var host = ToNumeric(player.velocity);
		var target = ToNumeric(worldTarget);
		NumVector2 applied;
		if (player.TryGetModPlayer(out NoitaImpulsePlayer channel)) {
			applied = CharacterImpulseChannel.SetAbsoluteVelocity(ref channel._tracked, ref host, target);
		}
		else {
			NumVector2 scratch = NumVector2.Zero;
			applied = CharacterImpulseChannel.SetAbsoluteVelocity(ref scratch, ref host, target);
		}
		player.velocity = ToXna(host);
		return ToXna(applied);
	}

	internal static void SyncHostVelocity(Player player)
	{
		if (player != null && player.TryGetModPlayer(out NoitaImpulsePlayer channel))
			CharacterImpulseChannel.Reconcile(ref channel._tracked, ToNumeric(player.velocity));
	}

	internal static void Reset(Player player)
	{
		if (player != null && player.TryGetModPlayer(out NoitaImpulsePlayer channel))
			channel._tracked = NumVector2.Zero;
	}

	internal static void ClampNpcVelocity(NPC npc, Vector2 worldTarget)
	{
		if (npc == null) return;
		npc.velocity = ToXna(CharacterImpulseChannel.ClampNpcVelocity(ToNumeric(npc.velocity), ToNumeric(worldTarget)));
	}

	internal static void AddNpcImpulse(NPC npc, Vector2 worldDelta)
	{
		if (npc == null) return;
		npc.velocity = ToXna(CharacterImpulseChannel.AddNpcImpulse(ToNumeric(npc.velocity), ToNumeric(worldDelta)));
	}

	internal static void AddItemImpulse(Item item, Vector2 worldDelta)
	{
		if (item == null) return;
		item.velocity = ToXna(CharacterImpulseChannel.AddItemImpulse(ToNumeric(item.velocity), ToNumeric(worldDelta)));
	}

	public override void PreUpdateMovement()
	{
		if (!Player.active || Player.dead || Player.ghost) {
			_tracked = NumVector2.Zero;
			return;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI != Main.myPlayer)
			return;
		if (CooperativeMovement.IsOwnedRemote(Player.whoAmI) || PlayerCessation.IsAbsent(Player))
			return;
		if (_tracked == NumVector2.Zero)
			return;

		bool perkFlying = Player.TryGetModPlayer(out LitePerkMovement movement) && movement.Flying;
		bool onGround = Player.velocity.Y == 0f && !perkFlying;
		bool wingFlying = Player.controlJump &&
			(Player.wingsLogic > 0 && (Player.wingTime > 0f || Player.empressBrooch) || Player.rocketTime > 0);
		bool airborneFlying = !Player.wet && !onGround && (perkFlying || wingFlying);

		var host = ToNumeric(Player.velocity);
		CharacterImpulseChannel.StepDecay(ref _tracked, ref host, airborneFlying);
		Player.velocity = ToXna(host);
	}

	public override void PostUpdateRunSpeeds()
	{
		if (!Player.active || Player.dead || Player.ghost) {
			_tracked = NumVector2.Zero;
			return;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI != Main.myPlayer)
			return;
		if (CooperativeMovement.IsOwnedRemote(Player.whoAmI) || PlayerCessation.IsAbsent(Player))
			return;
		if (_tracked.Y == 0f)
			return;

		bool passiveSlowFallActive = Player.slowFall && !Player.controlUp && !(Player.wingsLogic > 0 && Player.controlJump);
		Player.maxFallSpeed = CharacterImpulseChannel.ResolveMaxFallSpeed(
			Player.maxFallSpeed, _tracked.Y, Player.gravDir, passiveSlowFallActive);
	}

	public override void OnEnterWorld() => _tracked = NumVector2.Zero;
	public override void OnRespawn() => _tracked = NumVector2.Zero;
	public override void UpdateDead() => _tracked = NumVector2.Zero;
	public override void PlayerDisconnect() => _tracked = NumVector2.Zero;

	internal static NumVector2 ToNumeric(Vector2 v) => new(v.X, v.Y);
	internal static Vector2 ToXna(NumVector2 v) => new(v.X, v.Y);
}
