using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// CESSATION's PlatformShooterPlayer request temporarily removes the character's interactions. The native target
/// nibbana.xml has no collision, damage model, drawing or controls; the Terraria player remains at its saved position.
/// </summary>
public sealed class PlayerCessation : ModPlayer
{
	public const string Effect = "POLYMORPH_CESSATION";
	private static readonly string[] AbsentTags = { "mortal", "hittable", "prey", "teleportable", "player_unit" };
	private readonly HashSet<string> _removedTags = new();
	private Vector2 _position, _velocity;
	private bool _wasActive;
	private bool _endAtPlayerStep;
	private uint _until;
	private int _savedFrames;
	private readonly PolymorphEntry _entry = new();
	private bool _awaitingResume;
	private bool Owns => Main.netMode != NetmodeID.Server && Player.whoAmI == Main.myPlayer;
	public static bool IsAbsent(Player player) => player?.active == true && !player.dead && player.GetModPlayer<PlayerCessation>().FramesLeft > 0;
	public static bool IsAbsent(NoitaEntity entity) => entity is PlayerProxy p && IsAbsent(p.Player);
	public int FramesLeft => _until > Main.GameUpdateCount ? (int)Math.Min(int.MaxValue, _until - Main.GameUpdateCount) : 0;
	private Guid _ticket;
	internal CessationState State(bool includeTicket) => new CessationState(Player.dead ? 0 : FramesLeft, _position.X, _position.Y,
		_velocity.X, _velocity.Y, _ticket).ForObserver(includeTicket);

	internal void FromServer(CessationState state, double age)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		state = state.Aged(age);
		_until = Main.GameUpdateCount + (uint)state.Frames;
		if (state.Active) {
			_position = new(state.X, state.Y);
			_velocity = new(state.VelocityX, state.VelocityY);
		}
		if (state.Active || !_awaitingResume) { _ticket = state.Ticket; _savedFrames = 0; }
		if (state.Active) _awaitingResume = false;
		UpdatePresence();
	}

	internal CessationRecovery PrepareResumeUpload()
	{
		if (_savedFrames <= 0) return default;
		if (_ticket == Guid.Empty) { _savedFrames = 0; return default; }
		_awaitingResume = true;
		return new(_ticket, _savedFrames);
	}

	internal bool ReceiveResume(CessationRecovery request, bool eligible)
	{
		if (!_entry.TryConsume() || !eligible || !Player.active || Player.dead || FramesLeft > 0) return false;
		int frames = CessationWorldState.Balances.Claim(Player.name, request);
		if (frames <= 0) return false;
		Begin(frames, request.Ticket);
		UpdatePresence();
		return true;
	}

	internal void ResumeResult(bool accepted)
	{
		_awaitingResume = false;
		if (accepted) return; // Keep the saved receipt until the restored owner snapshot is observed.
		_savedFrames = 0;
		if (FramesLeft == 0) _ticket = Guid.Empty;
	}

	internal void CloseResumeEntry() => _entry.Close();
	internal void RefreshGrant()
	{
		if (Main.netMode == NetmodeID.Server) CessationWorldState.Balances.Update(_ticket, Player.dead ? 0 : FramesLeft);
	}

	private void Begin(int frames, Guid recoveredTicket = default, bool onCastFrame = false)
	{
		_entry.Close();
		if (!IsAbsent(Player)) { _position = Player.position; _velocity = Player.velocity; }
		_endAtPlayerStep = onCastFrame;
		if (onCastFrame && frames < int.MaxValue) frames++;
		_until = Main.GameUpdateCount + (uint)frames;
		if (Main.netMode == NetmodeID.Server) {
			if (recoveredTicket != Guid.Empty) _ticket = recoveredTicket;
			else {
				CessationWorldState.Balances.Revoke(_ticket);
				_ticket = CessationWorldState.Balances.Issue(Player.name, frames);
			}
		}
		else _ticket = Guid.Empty;
		Player.GetModPlayer<NoitaEffectsPlayer>().Apply(Effect, frames);
	}

	internal void CompleteWandCast(PlayerProxy caster)
	{
		// PlatformShooterPlayer handles the gun's request before the cast frame is drawn.
		if (BeginPending(caster, onCastFrame: true))
			UpdatePresence();
	}

	private bool BeginPending(PlayerProxy caster, int restoredFrames = 0, bool onCastFrame = false)
	{
		int requested = CessationRequest.Consume(caster?.First("PlatformShooterPlayerComponent", true));
		int frames = Math.Max(requested, restoredFrames);
		if (frames <= 0) return false;
		Begin(frames, onCastFrame: onCastFrame);
		return true;
	}

	public override void PreUpdate()
	{
		if (Main.netMode == NetmodeID.Server) _entry.Advance();
		if (Main.netMode != NetmodeID.MultiplayerClient && !Player.dead) {
			// The player phase uses the preceding clock count. Expire before movement on the scheduled entity update.
			if (_endAtPlayerStep && _wasActive && _until == unchecked(Main.GameUpdateCount + 1))
				_until = Main.GameUpdateCount;
			int restored = Main.netMode == NetmodeID.SinglePlayer ? _savedFrames : 0;
			if (restored > 0) _savedFrames = 0;
			BeginPending(TWorld.Instance?.PlayerEntityIfAny(Player), restored);
		}
		RefreshGrant();
		if (FramesLeft == 0 && _wasActive && !_awaitingResume) _ticket = Guid.Empty;
		UpdatePresence();
	}

	private void UpdatePresence()
	{
		bool active = IsAbsent(Player);
		TWorld world = TWorld.Instance;
		PlayerProxy proxy = world?.PlayerEntityIfAny(Player);
		if (proxy != null) {
			if (active) {
				foreach (string tag in AbsentTags) if (proxy.Tags.Remove(tag)) _removedTags.Add(tag);
			}
			else {
				foreach (string tag in _removedTags) proxy.Tags.Add(tag);
				_removedTags.Clear();
			}
		}
		if (!active && _wasActive && !Player.dead) {
			Player.velocity = _velocity;
			if (_until != 0 && Player.active && Authority.Write() && proxy != null)
				PlayerPolymorph.ProtectIncoming(world, proxy);
		}
		_wasActive = active;
		if (active) Freeze();
	}

	private void Freeze()
	{
		Player.position = _position;
		Player.velocity = Vector2.Zero;
		Player.noItems = true;
		Player.immune = true;
		Player.immuneNoBlink = true;
		Player.immuneTime = Math.Max(Player.immuneTime, 2);
		Player.fallStart = (int)(Player.position.Y / 16);
		Player.controlLeft = Player.controlRight = Player.controlUp = Player.controlDown = Player.controlJump = false;
		Player.controlUseItem = Player.controlUseTile = Player.controlHook = false;
	}

	public override void PostUpdate() => UpdatePresence();
	public override bool CanUseItem(Item item) => !IsAbsent(Player);
	public override bool FreeDodge(Player.HurtInfo info) => IsAbsent(Player);
	public override void HideDrawLayers(PlayerDrawSet drawInfo)
	{
		if (IsAbsent(Player)) foreach (PlayerDrawLayer layer in PlayerDrawLayerLoader.Layers) layer.Hide();
	}

	public override void SaveData(TagCompound tag)
	{
		if (!Owns || Player.dead) return;
		int frames = FramesLeft > 0 ? FramesLeft : _savedFrames;
		if (frames <= 0) return;
		tag["cessationFrames"] = frames;
		if (_ticket != Guid.Empty) tag["cessationTicket"] = _ticket.ToString();
	}
	public override void LoadData(TagCompound tag)
	{
		_savedFrames = Math.Max(0, tag.GetInt("cessationFrames"));
		Guid.TryParse(tag.GetString("cessationTicket"), out _ticket);
	}
	internal void LeaveWorld()
	{
		if (!Owns) return;
		_savedFrames = Player.dead ? 0 : FramesLeft > 0 ? FramesLeft : _savedFrames;
		_until = 0;
		_wasActive = false;
	}
	public override void OnEnterWorld()
	{
		_wasActive = false;
		_until = 0;
		_awaitingResume = false;
		_removedTags.Clear();
	}
	public override void PlayerDisconnect()
	{
		if (Main.netMode == NetmodeID.Server) CessationWorldState.Balances.Release(_ticket, Player.dead ? 0 : FramesLeft);
		_entry.Close();
		_until = 0; _ticket = Guid.Empty; _savedFrames = 0; _awaitingResume = false;
		UpdatePresence();
	}
	public override void OnRespawn() => UpdateDead();
	public override void UpdateDead()
	{
		_entry.Close();
		if (Main.netMode == NetmodeID.Server) CessationWorldState.Balances.Revoke(_ticket);
		_until = 0;
		_savedFrames = 0;
		_ticket = Guid.Empty;
		_awaitingResume = false;
		Player.GetModPlayer<NoitaEffectsPlayer>().ForgetEffect(Effect);
		UpdatePresence();
	}
}

/// <summary>Optional world tag for server-issued character receipts; follows ordinary tML world save checkpoints.</summary>
public sealed class CessationWorldState : ModSystem
{
	internal static readonly CessationBalances Balances = new();
	public override void ClearWorld() => Balances.Clear();
	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<CessationWorldState>(tag)) return;
		if (Main.netMode == NetmodeID.MultiplayerClient) return;
		// Player updates publish their remaining balances; save threads only snapshot the locked core table.
		if (Balances.Count > 0) tag["cessationGrants"] = Balances.Save();
	}
	public override void LoadWorldData(TagCompound tag)
	{
		Balances.Clear();
		if (!tag.ContainsKey("cessationGrants")) return;
		try { Balances.Load(tag.GetByteArray("cessationGrants")); }
		catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) {
			Balances.Clear();
			NoitaWorldMod.Instance?.Logger.Warn("Discarded invalid cessation recovery balances: " + ex.Message);
		}
	}
	public override void OnWorldUnload()
	{
		if (Main.netMode != NetmodeID.Server) Main.LocalPlayer.GetModPlayer<PlayerCessation>().LeaveWorld();
		Balances.Clear();
	}
}
