using NoitaWorld.Content.Diagnostics;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Noita hits use native hurt/dodge once on the owner, followed by a sequenced vitals correction.</summary>
public sealed class NetworkDamage : ModSystem
{
	[ThreadStatic] private static Player _actor;
	[ThreadStatic] private static bool _deathReplica;
	internal static bool IsDeathReplica => _deathReplica;
	[ThreadStatic] internal static bool ProbingExternalImmunity;
	[ThreadStatic] internal static bool SuppressVitalityPreKill;
	[ThreadStatic] private static Player _controlsActor;
	[ThreadStatic] private static Vector2 _position, _velocity;
	private static bool _deathSound = true, _deathGore = true;
	private readonly List<ILHook> _hooks = new();
	public static long Outcomes, Corrections, BlockedUploads, PreservedControls;
	public static int LocalGates;
	private delegate bool PreKillOrig(Player player, double damage, int direction, bool pvp, ref bool sound, ref bool gore, ref PlayerDeathReason source);
	private delegate bool PreKillHook(PreKillOrig orig, Player player, double damage, int direction, bool pvp, ref bool sound, ref bool gore, ref PlayerDeathReason source);
	private delegate void KillOrig(Player player, double damage, int direction, bool pvp, PlayerDeathReason source);
	private delegate void KillHook(KillOrig orig, Player player, double damage, int direction, bool pvp, PlayerDeathReason source);
	public override void Load()
	{
		var methods = typeof(Player).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
		foreach (var method in methods.Where(m => m.Name is "Hurt" or "OnHurt_Part1" or "OnHurt_Part2" or "OnHurt_Part3" or "ShadowDodge" or "BrainOfConfusionDodge" or "NinjaDodge")) {
			_hooks.Add(new ILHook(method, il => {
				var cursor = new ILCursor(il);
				while (cursor.TryGotoNext(MoveType.After, i => i.MatchLdsfld(typeof(Main), nameof(Main.myPlayer)))) {
					cursor.EmitDelegate((int local) => Main.netMode == NetmodeID.Server && _actor != null ? _actor.whoAmI : local);
					LocalGates++;
				}
			}));
		}
		if (LocalGates < 5) throw new InvalidOperationException("native hurt/dodge gates unavailable");
		MonoModHooks.Add(typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.PreKill)), (PreKillHook)PreKill);
		MonoModHooks.Add(typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.Kill)), (KillHook)((orig, p, damage, direction, pvp, source) => {
			if (!_deathReplica) orig(p, damage, direction, pvp, source);
		}));
		On_NetMessage.SendData += SendVanilla;
	}
	public override void Unload()
	{
		On_NetMessage.SendData -= SendVanilla;
		foreach (var hook in _hooks) hook.Dispose(); _hooks.Clear(); LocalGates = 0;
	}
	private static bool PreKill(PreKillOrig orig, Player player, double damage, int direction, bool pvp, ref bool sound, ref bool gore, ref PlayerDeathReason source)
	{
		if (_deathReplica) {
			sound = _deathSound; gore = _deathGore;
			player.GetModPlayer<WitchPlayer>().DrawDeathCorpse = gore;
			return true;
		}
		bool result = orig(player, damage, direction, pvp, ref sound, ref gore, ref source);
		if (_actor == player) {
			if (EdibleRagdolls.ConvertsPlayerCorpse(player) && WitchCostume.Sprite != null) gore = false;
			player.GetModPlayer<WitchPlayer>().DrawDeathCorpse = gore;
			_deathSound = sound; _deathGore = gore;
		}
		return result;
	}
	private static void SendVanilla(On_NetMessage.orig_SendData orig, int type, int remote, int ignore, NetworkText text, int number,
		float n2, float n3, float n4, int n5, int n6, int n7)
	{
		if (Main.netMode == NetmodeID.Server && _actor != null && type == MessageID.Dodge) return;
		if (type == MessageID.PlayerControls && _controlsActor?.whoAmI == number) RestoreMotion();
		orig(type, remote, ignore, text, number, n2, n3, n4, n5, n6, n7);
	}
	public static double Apply(Player player, PlayerDeathReason reason, int amount, int direction, bool healing, float knockback = 2f,
		DamageFlashKind flashKind = DamageFlashKind.Ordinary, string nativeHurtCue = null)
	{
		Authority.RequireOwner();
		int before = player.statLife; double dealt = 0;
		Vector2 position = player.position, velocity = player.velocity;
		int[] had = (int[])player.buffType.Clone();
		Player previous = _actor; _actor = player; _deathSound = _deathGore = true;
		try {
			if (healing) player.Heal(amount);
			else dealt = player.GetModPlayer<NoitaEffectsPlayer>().HurtWithFlash(reason, amount, direction, knockback, flashKind, nativeHurtCue);
		}
		finally { _actor = previous; }
		bool changed = position != player.position || velocity != player.velocity;
		if (RuntimeDiagnostics.Observer is { } observer && Main.netMode == NetmodeID.Server)
			observer.Event("cast_chain_coop_hurt_motion", new { slot = player.whoAmI, direction, knockback, player.noKnockback, changed,
				before = new CastPlayerPose(position.X, position.Y, velocity.X, velocity.Y), after = CooperativeMovement.Pose(player), dealt });
		Correct(player, before, player.dead && !healing ? reason : null, had, flashKind, changed);
		return dealt;
	}
	internal static bool CanApplyOverTimeDamage(Player player, int amount, PlayerDeathReason reason, out int resolvedAmount)
	{
		if (amount <= 0) {
			resolvedAmount = amount;
			return true;
		}
		if (player == null || !player.active || player.dead || player.creativeGodMode || PlayerCessation.IsAbsent(player)) {
			resolvedAmount = 0;
			return false;
		}
		PlayerDeathReason probeReason = reason ?? Reason(player);
		bool previousProbe = ProbingExternalImmunity;
		ProbingExternalImmunity = true;
		try {
			if (PlayerLoader.ImmuneTo(player, probeReason, -1, dodgeable: false)) {
				resolvedAmount = 0;
				return false;
			}
			var modifiers = new Player.HurtModifiers {
				DamageSource = probeReason,
				PvP = false,
				CooldownCounter = -1,
				Dodgeable = false,
				HitDirection = 0,
			};
			modifiers.ScalingArmorPenetration += 1f;
			PlayerLoader.ModifyHurt(player, ref modifiers);
			Player.HurtInfo info = modifiers.ToHurtInfo(amount, 0, 0f, 0f, knockbackImmune: true);
			if (info.Cancelled || info.Damage <= 0 ||
				modifiers.FinalDamage.ApplyTo(MathF.Max(1f, amount)) <= 0f ||
				modifiers.IncomingDamageMultiplier.Value <= 0f ||
				modifiers.SourceDamage.ApplyTo(MathF.Max(1f, amount)) <= 0f) {
				resolvedAmount = 0;
				return false;
			}
			resolvedAmount = Math.Max(1, Math.Min(amount, info.Damage));
			return true;
		}
		finally {
			ProbingExternalImmunity = previousProbe;
		}
	}

	internal static bool IsDamageBlockedByHost(Player player, PlayerDeathReason reason = null) =>
		player == null || !CanApplyOverTimeDamage(player, 1, reason ?? Reason(player), out _);

	/// <summary>Native damage-over-time changes HP without hit immunity, knockback or random variation; death and vitals remain authoritative.</summary>
	public static bool ApplyOverTime(Player player, int amount, PlayerDeathReason reason, DamageFlashKind flashKind = DamageFlashKind.Ordinary,
		string nativeHurtCue = null)
	{
		Authority.RequireOwner();
		int resolvedAmount = amount;
		if (amount > 0 && !CanApplyOverTimeDamage(player, amount, reason, out resolvedAmount))
			return false;
		int before = player.statLife;
		Vector2 at = player.Center;
		Player previous = _actor;
		_actor = player; _deathSound = _deathGore = true;
		try {
			if (resolvedAmount > 0) {
				player.lifeRegenTime = 0;
				player.lifeRegenCount = Math.Min(0, player.lifeRegenCount);
			}
			player.statLife = (int)Math.Clamp((long)player.statLife - resolvedAmount, int.MinValue + 1L, player.statLifeMax2);
			if (player.statLife <= 0) {
				int lethalDamage = Math.Max(1, resolvedAmount);
				PlayerDeathReason effectiveReason = reason ?? Reason(player);
				bool preKillSound = true, preKillGore = true;
				PlayerDeathReason preKillReason = effectiveReason;
				bool allowKill;
				bool previousSuppress = SuppressVitalityPreKill;
				SuppressVitalityPreKill = true;
				try {
					allowKill = PlayerLoader.PreKill(player, lethalDamage, 0, false, ref preKillSound, ref preKillGore, ref preKillReason);
				}
				finally {
					SuppressVitalityPreKill = previousSuppress;
				}
				if (!allowKill) {
					player.statLife = Math.Max(1, before);
				}
				else {
					player.GetModPlayer<Perks.LitePerkVitality>().RecordNativeDeathStart(before);
					player.KillMe(effectiveReason, lethalDamage, 0);
					if (!player.dead && player.statLife <= 0)
						player.statLife = Math.Max(1, before);
				}
			}
		}
		finally { _actor = previous; }
		if (player.statLife < before) {
			if (Main.netMode == NetmodeID.SinglePlayer)
				player.GetModPlayer<NoitaEffectsPlayer>().RecordDamageFlash((int)Math.Min(int.MaxValue, (long)before - player.statLife), flashKind);
			Damage.PlayPlayerHurt(nativeHurtCue, at);
		}
		Correct(player, before, player.dead ? reason : null, flashKind: flashKind);
		return true;
	}
	/// <summary>
	/// Sends each peer the player's vitals after a blow; a killing blow carries its death reason for the death message. The
	/// buffs are the ones the blow gave (types not among <paramref name="had"/>): the rest are the character's client's.
	/// </summary>
	public static void Correct(Player player, int before, PlayerDeathReason reason = null, int[] had = null,
		DamageFlashKind flashKind = DamageFlashKind.Ordinary, bool changedMotion = false, CastInputKey? recoil = null, Vector2 impulse = default,
		bool ownerOnly = false)
	{
		Authority.RequireOwner();
		if (!NetworkSession.Peers.TryGetValue(player.whoAmI, out var victim)) return;
		byte[] death = Serialize(reason);
		int[] buffs = new int[player.buffType.Length], times = new int[player.buffType.Length];
		for (int i = 0; i < buffs.Length; i++)
			if (had != null && player.buffType[i] > 0 && player.buffTime[i] > 0 && Array.IndexOf(had, player.buffType[i]) < 0)
				(buffs[i], times[i]) = (player.buffType[i], player.buffTime[i]);
		int delta = player.statLife - before;
		uint anticipatedRecoil = recoil.HasValue && CastRecoil.CanTrack(victim) ? recoil.Value.Input : 0;
		var officialMotion = changedMotion || recoil.HasValue || player.dead ? CooperativeMovement.Seal(player.whoAmI, anticipatedRecoil) : null;
		foreach (var peer in NetworkSession.Peers.Values) {
			if (ownerOnly && peer != victim) continue;
			bool correlated = recoil.HasValue && (peer != victim || CastRecoil.CanTrack(victim));
			var result = new DamageOutcome(peer.Damage.Issue(peer == victim), (byte)player.whoAmI, victim.Guard.ActorSession, Math.Max(0, player.statLife), delta,
				player.dead, player.immune, Math.Max(0, player.immuneTime), player.velocity.X, player.velocity.Y, Math.Max(0, player.shadowDodgeTimer),
				Math.Max(0, player.brainOfConfusionDodgeAnimationCounter), Math.Max(0, player.respawnTimer), player.hurtCooldowns.Select(n => Math.Max(0, n)).ToArray(),
				buffs, times, _deathSound, _deathGore, player.lifeRegenTime, player.lifeRegenCount, death,
				peer == victim && delta < 0 ? flashKind : DamageFlashKind.Ordinary) {
					Motion = correlated ? DamageMotion.WandRecoil : changedMotion || recoil.HasValue || player.dead ? DamageMotion.Correct : DamageMotion.None,
					PositionX = player.position.X, PositionY = player.position.Y,
					RecoilCast = recoil.GetValueOrDefault(), ImpulseX = impulse.X, ImpulseY = impulse.Y
				};
			if (peer == victim && result.Motion != DamageMotion.None)
				CastRecoil.Issued(peer, result);
			NetworkSession.Send(peer, PacketKind.Damage, result.Write);
			RuntimeDiagnostics.Observer?.Event("damage_sent", new { ev = result.Event, recipient = Main.player[peer.Guard.Sender].name, player = result.Player,
				life = result.Life, delta = result.Delta, dead = result.Dead, immunity = result.Immunity, shadow = result.ShadowCooldown,
				velocityX = result.VelocityX, velocityY = result.VelocityY, regenTime = result.RegenTime, regenCount = result.RegenCount });
		}
		CooperativeMovement.PublishEpoch(officialMotion);
		Outcomes++;
	}
	public static bool Intercept(MessageBuffer buffer, int start, int length)
	{
		if (length < 1 || !NetworkSession.Peers.TryGetValue(buffer.whoAmI, out var peer) || !peer.Damage.VitalsPending) return false;
		byte type = buffer.readBuffer[start];
		if (type is not (MessageID.PlayerLifeMana or MessageID.PlayerDeathV2)) return false;
		RuntimeDiagnostics.Observer?.Event("vitals_blocked", new { player = buffer.whoAmI, type, issued = peer.Damage.Issued, applied = peer.Damage.Applied,
			life = Main.player[buffer.whoAmI].statLife, dead = Main.player[buffer.whoAmI].dead });
		BlockedUploads++; return true;
	}
	public static bool ReadControls(On_MessageBuffer.orig_GetData orig, MessageBuffer buffer, int start, int length, out int messageType)
	{
		messageType = 0;
		if (length < 1 || buffer.readBuffer[start] != MessageID.PlayerControls ||
			!NetworkSession.Peers.TryGetValue(buffer.whoAmI, out var peer) || !CooperativeMovement.Owns(peer)) return false;
		var previous = (_controlsActor, _position, _velocity);
		_controlsActor = Main.player[buffer.whoAmI]; _position = _controlsActor.position; _velocity = _controlsActor.velocity;
		try { orig(buffer, start, length, out messageType); }
		finally {
			RestoreMotion();
			RuntimeDiagnostics.Observer?.Event("controls_preserved", new { player = _controlsActor.whoAmI, selected = _controlsActor.selectedItem,
				motion = _controlsActor.position == _position && _controlsActor.velocity == _velocity });
			(_controlsActor, _position, _velocity) = previous;
		}
		BlockedUploads++;
		PreservedControls++;
		return true;
	}
	private static void RestoreMotion()
	{
		_controlsActor.position = _position; _controlsActor.velocity = _velocity;
	}
	public static void Receive(BinaryReader r)
	{
		var result = DamageOutcome.Read(r, Player.MaxBuffs, BuffLoader.BuffCount); Protocol.End(r);
		if (result.Player == Main.myPlayer && result.Actor != NetworkSession.Client.Guard.ActorSession) throw new InvalidDataException("damage actor");
		if (result.Motion == DamageMotion.WandRecoil && result.RecoilCast.WorldSession != NetworkSession.Client.Guard.World.Session)
			throw new InvalidDataException("damage recoil world");
		if (!NetworkSession.Client.Damage.Apply(result.Event)) {
			SendAck(result.Event, false);
			return;
		}
		Player player = Main.player[result.Player];
		bool owner = result.Player == Main.myPlayer;
		bool ownerRecoil = owner && result.Motion == DamageMotion.WandRecoil;
		bool ownerWasAlive = ownerRecoil && player.active && !player.dead && !player.ghost;
		var beforeMotion = ownerWasAlive ? CooperativeMovement.Pose(player) : default;
		player.statLife = result.Life;
		if (result.Dead && !player.dead) {
			_deathReplica = true; _deathSound = result.DeathSound; _deathGore = result.DeathGore;
			try { player.KillMe(Deserialize(result.DeathReason) ?? Reason(player), Math.Max(1, -result.Delta), Math.Sign(result.VelocityX)); }
			finally { _deathReplica = false; }
		}
		player.dead = result.Dead; player.immune = result.Immune; player.immuneTime = result.Immunity;
		bool matched = ownerRecoil && CastRecoil.Confirm(result);
		player.shadowDodgeTimer = result.ShadowCooldown;
		player.brainOfConfusionDodgeAnimationCounter = result.BrainAnimation; player.respawnTimer = result.Respawn;
		player.lifeRegenTime = result.RegenTime; player.lifeRegenCount = result.RegenCount;
		Array.Copy(result.Cooldowns, player.hurtCooldowns, 5);
		for (int i = 0; i < result.Buffs.Length; i++)
			if (result.Buffs[i] > 0 && result.BuffTimes[i] > 0)
				player.AddBuff(result.Buffs[i], result.BuffTimes[i], quiet: true);
		if (result.Delta > 0) player.HealEffect(result.Delta, broadcast: false);
		else if (result.Delta < 0) {
			CombatText.NewText(player.Hitbox, CombatText.DamagedFriendly, -result.Delta);
			// The authority already ran Hurt; project the local visual from the sequenced result.
			if (result.Player == Main.myPlayer)
				player.GetModPlayer<NoitaEffectsPlayer>().RecordDamageFlash(-result.Delta, result.FlashKind);
		}
		Corrections++;
		if (player.statLife != result.Life) throw new InvalidDataException("native death changed confirmed life");
		SendAck(result.Event, matched);
		if (result.Motion == DamageMotion.Correct) {
			if (result.Player != Main.myPlayer)
				CastMovementReplica.NativeIdentityChanged(result.Player);
			player.position = new(result.PositionX, result.PositionY);
			player.velocity = new(result.VelocityX, result.VelocityY);
			NoitaImpulsePlayer.SyncHostVelocity(player);
		}
		if (result.Dead) NoitaImpulsePlayer.Reset(player);
		if (owner && (result.Motion != DamageMotion.None || result.Dead))
			CooperativeMovement.ExpectRecoilEpoch(matched && ownerWasAlive && !result.Dead && result.Delta == 0 &&
				CooperativeMovement.Pose(player) == beforeMotion ? result.RecoilCast : null);
		if (result.Motion == DamageMotion.Correct || result.Dead) CooperativeMovement.SupersedeHookPull(player);
		RuntimeDiagnostics.Observer?.Event("damage_applied", new { ev = result.Event, player = result.Player, life = player.statLife, dead = player.dead,
			delta = result.Delta, immunity = player.immuneTime, shadow = player.shadowDodgeTimer, velocityX = player.velocity.X, velocityY = player.velocity.Y,
			regenTime = player.lifeRegenTime, regenCount = player.lifeRegenCount });
	}
	private static void SendAck(uint id, bool matched) =>
		NetworkSession.Send(NetworkSession.Client, PacketKind.DamageAck, w => { w.Write(id); w.Write(matched); });

	internal static void Acknowledge(NetworkPeer peer, BinaryReader reader)
	{
		uint id = reader.ReadUInt32(); byte matched = reader.ReadByte(); Protocol.End(reader);
		if (matched > 1) throw new InvalidDataException("shooter recoil acknowledgement");
		if (id <= peer.Damage.Applied) return;
		if (id != Protocol.Next(peer.Damage.Applied)) throw new InvalidDataException("damage acknowledgement order");
		peer.Damage.Acknowledge(id);
		CastRecoil.Acknowledge(peer, id, matched == 1);
	}
	private static byte[] Serialize(PlayerDeathReason reason)
	{
		if (reason == null) return Array.Empty<byte>();
		using var stream = new MemoryStream(); using (var w = new BinaryWriter(stream)) reason.WriteSelfTo(w);
		// the writer closed the stream; its bytes stay readable through ToArray
		byte[] bytes = stream.ToArray();
		return bytes.Length <= DamageOutcome.MaxDeathReason ? bytes : Array.Empty<byte>();
	}
	private static PlayerDeathReason Deserialize(byte[] bytes)
	{
		if (bytes is not { Length: > 0 }) return null;
		using var r = new BinaryReader(new MemoryStream(bytes));
		return PlayerDeathReason.FromReader(r);
	}
	public static PlayerDeathReason Reason(Player player) => PlayerDeathReason.ByCustomReason(NetworkText.FromLiteral(Language.GetTextValue(ModIdentity.LocalizationPrefix + "Death.OwnSpell", player.name)));
}
