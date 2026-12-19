using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerCastRuntime : ModSystem
{
	private sealed class HeldGun
	{
		internal Guid Id;
		internal uint Revision, Applied, RequireThrough, LastDraw, LatestAccepted;
		internal ulong Layout, Deck;
		internal int ActiveIndex;
		internal WandState State;
		internal WandState[] Carried;
		internal string[] Modifiers;
		internal bool Unlimited, Ready;
		internal long ClockOffset, ChargedThrough;
		internal WandRechargeWindow Charge;
		internal long? InputReady;
		internal ulong InputReadyLayout;
		internal long InputReadyNative;

		internal long? ActiveInputReady(ulong layout, long nativeReady) =>
			InputReady.HasValue && InputReadyLayout == layout && InputReadyNative == nativeReady ? InputReady : null;

		internal void SetInputReady(ulong layout, long nativeReady, long? inputReady)
		{
			InputReady = inputReady;
			InputReadyLayout = layout;
			InputReadyNative = nativeReady;
		}
	}
	private static HeldGun _gun;
	private static long _checkpointOrder;
	internal static OwnerSpellWorld World { get; private set; }
	internal sealed class WorkCounts { internal long Roots, Children, Explosions, Suspended, EntityDraws; }
	internal static WorkCounts Counters { get; private set; } = new();

	public override void Load()
	{
		CastPredictionBridge.WriteCheckpoint = Write;
		CastPredictionBridge.ReadCheckpoint = Read;
		CastPredictionBridge.Resetting += Reset;
		CastPredictionBridge.PrivateMatter = () => World?.Cells;
		CastPredictionBridge.OwnsColour = key => World?.OwnsColour(key) == true;
		CastPredictionBridge.ColourReady += ColourReady;
		CastPredictionBridge.Ended += Ended;
	}
	public override void Unload()
	{
		CastPredictionBridge.WriteCheckpoint = null; CastPredictionBridge.ReadCheckpoint = null;
		CastPredictionBridge.Resetting -= Reset;
		CastPredictionBridge.ColourReady -= ColourReady; CastPredictionBridge.Ended -= Ended;
		CastPredictionBridge.OwnsColour = null; CastPredictionBridge.PrivateMatter = null;
		Reset();
	}
	internal readonly record struct BackupManaSample(int BackupMana, uint ManaAckedThrough, int UnackedBackupSpent);
	private static readonly Dictionary<uint, int> _unackedBackupByInput = new();
	private static uint _manaAckedThrough;
	private static int UnackedPredictedBackupSpent()
	{
		int total = 0;
		foreach (int spent in _unackedBackupByInput.Values) total += spent;
		return total;
	}
	private static BackupManaSample SampleBackupMana(Player player) =>
		new(TerrariaBackupMana.PoolOf(player).AvailableBackup, _manaAckedThrough, UnackedPredictedBackupSpent());

	private static void Reset()
	{
		CastActorSamples.Reset();
		CastViewports.Reset();
		TerrainPrediction.PlayerMatterAt = null;
		TerrainPrediction.PlayerBodiesAt = null;
		World?.Close(); World = null; _gun = null; _checkpointOrder = 0; Predicted.Clear(); InputOrder.Clear(); _discardedThrough = 0;
		_unackedBackupByInput.Clear(); _manaAckedThrough = 0; Counters = new();
	}

	private static void Write(NetworkPeer peer, NoitaWand held, BinaryWriter w)
	{
		var player = Main.player[peer.Guard.Sender];
		var world = TWorld.Instance;
		long frame = NoitaWand.Frame;
		w.Write(checked(++peer.CastCheckpointOrder));
		w.Write(Environment.TickCount64); w.Write(frame); w.Write(world.Frame); w.Write(MatterSystem.World?.Frame ?? 0);
		w.Write(world.LocalCalendar.Ticks); w.Write(world.Random.WorldSeed); w.Write(world.RandomNewGamePlusCount); w.Write(world.Random.Cursor);
		var wearer = player.GetModPlayer<WandPlayer>();
		w.Write(wearer.PredictionChargeFrame);
		wearer.RechargeSample(held, frame).Write(w);
		var perks = player.GetModPlayer<LitePerkPlayer>();
		var modifiers = perks.ShotModifiers();
		w.Write(perks.Unlimited); w.Write(checked((ushort)modifiers.Count));
		foreach (string id in modifiers) Protocol.Text(w, id);
		CastActorSnapshot.Write(w, world.PlayerEntity(player), world.Factory.Schema);
		CastActorSamples.WriteRoster(peer, world.PlayerEntity(player), w);
		CastScriptDelivery.WriteBaseline(peer, world, w);
		var carried = player.inventory.Take(50).Select(item => item.ModItem).OfType<NoitaWand>().ToArray();
		// The host can select the cursor slot while the wand is picked up from the backpack.
		if (!carried.Any(wand => wand.NetworkId == held.NetworkId))
			carried = [.. carried, held];
		w.Write(checked((byte)carried.Length));
		foreach (var other in carried) {
			w.Write(other.NetworkId.ToByteArray());
			NoitaRuntime.Engine.CaptureCheckpoint(other.State).Write(w);
		}
		w.Write(MatterSystem.World != null);
		MatterSystem.World?.WriteClock(w, Protocol.MaxPacket);
	}

	private static void Read(Guid id, uint revision, uint applied, BinaryReader r)
	{
		if (NoitaRuntime.Factory == null || MatterSystem.Rules == null) {
			r.BaseStream.Position = r.BaseStream.Length;
			return;
		}
		long sourceOrder = r.ReadInt64();
		if (sourceOrder <= 0) throw new InvalidDataException("invalid wand checkpoint order");
		if (sourceOrder <= _checkpointOrder || _gun?.Id == id && (_gun.Revision > revision || _gun.Applied > applied)) {
			r.BaseStream.Position = r.BaseStream.Length; return;
		}
		if (applied < _discardedThrough || _gun?.Id == id && applied < _gun.RequireThrough) {
			r.BaseStream.Position = r.BaseStream.Length;
			CastPredictionBridge.RequestCheckpoint(id);
			return;
		}
		long sent = r.ReadInt64(), frame = r.ReadInt64(), worldFrame = r.ReadInt64(), matterFrame = r.ReadInt64();
		var calendar = new DateTime(r.ReadInt64());
		long seed = r.ReadInt64(); int plus = r.ReadInt32(); double cursor = r.ReadDouble();
		var gun = new HeldGun { Id = id, Revision = revision, Applied = applied, ChargedThrough = r.ReadInt64(),
			Charge = WandRechargeWindow.Read(r), Unlimited = r.ReadBoolean(), Ready = true };
		gun.Modifiers = new string[r.ReadUInt16()];
		for (int i = 0; i < gun.Modifiers.Length; i++) gun.Modifiers[i] = Protocol.Text(r);
		var caster = CastActorSnapshot.Read(r);
		bool fullRoster = r.ReadBoolean();
		int count = r.ReadUInt16();
		var actors = new List<CastActor>(count);
		for (int i = 0; i < count; i++) actors.Add(CastActorSnapshot.Read(r));
		World ??= new(MatterSystem.Rules, matterFrame);
		TerrainPrediction.PlayerMatterAt = PlayerMatter;
		TerrainPrediction.PlayerBodiesAt = World.Bodies.Boxes;
		long age = (long)Math.Clamp(WorldReplication.EstimatedAge(sent) * 60 / 1000, 0, WandTimer.MaxFrames);
		World.Sample(worldFrame, calendar, seed, plus, cursor, caster, actors, fullRoster, age, sourceOrder);
		CastScriptDelivery.ReadBaseline(World, r);
		gun.Carried = new WandState[r.ReadByte()];
		for (int i = 0; i < gun.Carried.Length; i++) {
			Guid physical = Protocol.Guid(r);
			var state = World.Gun.RestoreCheckpoint(WandCastCheckpoint.Read(r));
			if (physical == id) { gun.ActiveIndex = i; gun.State = state; }
			gun.Carried[i] = state;
		}
		if (gun.State == null) throw new InvalidDataException("missing active cast wand");
		gun.Layout = CastLayout.Fingerprint(gun.State);
		gun.Deck = World.Gun.DrawFingerprint(gun.State);
		World.Matter.SampleClock(matterFrame + age, r);
		gun.ClockOffset = frame + age - NoitaWand.Frame;
		_checkpointOrder = sourceOrder;
		AdoptGun(gun);
		RuntimeDiagnostics.Observer?.Event("cast_chain_gun_checkpoint", new { wand = id, sourceOrder, revision, applied,
			gun.Ready, gun.Layout, gun.RequireThrough });
	}

	private static void ChargeTo(HeldGun gun, long frame)
	{
		long elapsed = frame - gun.ChargedThrough;
		if (elapsed <= 0) return;
		foreach (var state in gun.Carried) {
			var window = state == gun.State ? gun.Charge : default;
			state.Mana = window.Project(state.Mana, state.Stats.ManaMax, state.Stats.ManaChargeSpeed, elapsed);
		}
		gun.Charge = gun.Charge.Advance(elapsed); gun.ChargedThrough = frame;
	}
	internal static bool PresentsBody(int entity) => World?.Bodies.Claims(entity) == true;
	internal static Core.Cells.CellWorld ShownMatter(int cx, int cy) => World?.Matter.Owns(cx, cy) == true ? World.Cells : null;
	private static Core.Cells.CellWorld PlayerMatter(int x, int y) => ShownMatter(x >> Core.Cells.CellChunk.TileSideBits, y >> Core.Cells.CellChunk.TileSideBits);
	// Advance the private grid before held input, in the same phase as the authority.
	public override void PreUpdatePlayers()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || World == null) return;
		using var simulation = TerrainPrediction.BeginSimulation(World.Cells);
		World.Matter.Step();
	}
	public override void PostUpdateEverything()
	{
		if (World == null) return;
		OwnerCastReconciliation.FinishOwnerFlights();
		World.Cells.FinishAppearance();
		TerrainPrediction.EndOwnerGroundPhase((long)Main.GameUpdateCount);
		CastOwnerGround.FlushClient();
		OwnerCastReconciliation.AdvanceOwnerGround();
	}
	private static bool HasSelectedCheckpoint(Guid wand) => _gun is { Ready: true } gun && gun.Id == wand;
	internal static bool DrewLocally(CastInputKey input) => Predicted.TryGetValue(input, out var attempt) &&
		attempt.Status == CastStatus.Accepted && attempt.After != null;
	internal static bool HasCurrentCheckpoint(NoitaWand wand) =>
		HasSelectedCheckpoint(wand.NetworkId) && _gun.Layout == CastLayout.Fingerprint(wand.State);

	internal static void AfterHeldInput(Player player)
	{
		if (player.whoAmI != Main.myPlayer) return;
		if (player.HeldItem.ModItem is NoitaWand held && !HasSelectedCheckpoint(held.NetworkId))
			CastPredictionBridge.RequestCheckpoint(held.NetworkId);
		if (_gun is { } gun) ChargeTo(gun, NoitaWand.Frame + gun.ClockOffset);
	}

	internal static BackupManaSample TryCast(Player player, NoitaWand wand, Vector2 aim, CastInputKey key, long scriptFrame, long gridFrame)
	{
		if (!HasCurrentCheckpoint(wand)) {
			CastPredictionBridge.RequestCheckpoint(key.Wand);
			RuntimeDiagnostics.Observer?.Event("cast_chain_checkpoint_wait", new { input = key.Input, wand = key.Wand,
				current = _gun?.Id, ready = _gun?.Ready, layout = _gun?.Layout, heldLayout = CastLayout.Fingerprint(wand.State),
				applied = _gun?.Applied, through = _gun?.RequireThrough });
			long now = NoitaWand.Frame;
			if (wand.State.CanCast(now))
				TerrariaBackupMana.PrepareBeforeCast(player, wand.Item, wand.State, null, NoitaRuntime.Catalog,
					player.GetModPlayer<LitePerkPlayer>().Unlimited, out _, wand.ProjectedMana(now).Mana);
			return SampleBackupMana(player);
		}
		if (Predicted.ContainsKey(key)) return SampleBackupMana(player);
		long? admittedClock = scriptFrame >= 0 ? scriptFrame : null;
		var attempt = new Attempt(key, NoitaWand.Frame, admittedClock, _gun);
		long nativeReady = _gun.State.NextCastFrame;
		long? inputReady = _gun.ActiveInputReady(_gun.Layout, nativeReady);
		uint revision = _gun.Revision;
		long frame = attempt.LocalFrame + _gun.ClockOffset;
		bool canCast = WandUpdateQueue.ResolveOwnerAttempt(frame, nativeReady, admittedClock, inputReady, out long castFrame);
		ChargeTo(_gun, frame - 1);
		World.FrameCounter = World.LocalEntityFrame;
		World.Caster.FollowLocalPlayer(player);
		CastStatus status = CastStatus.Accepted;
		BackupManaSample backupSample = SampleBackupMana(player);
		if (!player.active || player.dead || player.noItems || player.CCed || player.GetModPlayer<PlayerShape>().Shape != null ||
			PlayerCessation.IsAbsent(player) || ControlSuppressionPlayer.IsBlocked(player)) status = CastStatus.Actor;
		else if (!canCast) status = CastStatus.Cooldown;
		else if (!CastRules.HasPlayableSlot(_gun.State, NoitaRuntime.Catalog, _gun.Unlimited)) status = CastStatus.Empty;
		else {
			if (castFrame > frame) ChargeTo(_gun, castFrame - 1);
			WandManaPool backupMana = TerrariaBackupMana.PrepareBeforeCast(player, wand.Item, _gun.State, World.Gun,
				NoitaRuntime.Catalog, _gun.Unlimited, out bool autoPotionTriggered);
			backupSample = new(backupMana.AvailableBackup, _manaAckedThrough, UnackedPredictedBackupSpent());
			using var simulation = TerrainPrediction.BeginSimulation(World.Cells);
			long beforeGrid = World.Cells.Frame;
			World.Matter.ObserveProbeClock(NetworkSession.LatestCastWorkerClock, gridFrame);
			bool anchored = World.Matter.AlignBeforeInput(gridFrame);
			RuntimeDiagnostics.Observer?.Event("cast_chain_grid_anchor", new { input = key.Input, scriptFrame, beforeGrid,
				grid = World.Cells.Frame, plannedGrid = gridFrame, anchored,
				unanchored = anchored ? null : World.Matter.ClockObservation() });
			World.Matter.RefreshBackgroundReads();
			var slotOrder = NetworkSession.LatestProjectileOrder;
			bool adoptedSlots = World.AlignProjectileOrder(slotOrder, key.Input, scriptFrame);
			RuntimeDiagnostics.Observer?.Event("cast_chain_projectile_order", new { domain = "owner", key.Input,
				scriptFrame, observed = slotOrder?.Frame, through = slotOrder?.ResolvedInput, adoptedSlots,
				ranks = World.ProjectileSlots.Forecast()?.Ranks.ToArray() });
			// Register projectile roots during launch. The completed local draw grants terrain afterwards.
			CastOwnerGround.PrepareLocal(key);
			using var action = new CastEvents.Scope(CastEventKey.Root(key));
			using var time = World.BeginScriptTime(key, scriptFrame>=0 ? scriptFrame : World.Frame);
			CastPredictionBridge.Predicting(key);
			OwnerCastReconciliation.Track(key);
			World.InLaunch = true;
			try {
				using var inventory = new CasterInventory(World, World.Caster, _gun.State, _gun.Carried, castFrame, backupMana);
				var result = WandCaster.Draw(inventory, World.Gun, _gun.State, World.Caster, castFrame, _gun.Modifiers, _gun.Unlimited, backupMana: backupMana);
				var roots = new List<NoitaEntity>();
				WandCaster.Launch(player, _gun.State, wand.Tier, aim, WandLook.For(wand), null, World.Caster, result, roots, out var direction);
				WandAudio.Cast(player, result, false);
				if (TerrainPrediction.Missing is { } missing) throw new PredictionTerrainUnavailableException(missing.X, missing.Y);
				if (roots.Count > 0) CameraShake.Kick(direction);
				TerrariaBackupMana.ApplyCastSpend(player, wand.Item, result, autoPotionTriggered);
				if (result.BackupManaSpent > 0) _unackedBackupByInput[key.Input] = result.BackupManaSpent;
				attempt.Local = WandDrawReceipt.Capture(World.Gun, _gun.State, result, castFrame, _gun.Charge);
				attempt.After = World.Gun.CaptureCheckpoint(_gun.State);
				_gun.Deck = attempt.Local.Deck;
				_gun.LatestAccepted = key.Input;
				_gun.SetInputReady(_gun.Layout, _gun.State.NextCastFrame, admittedClock + attempt.Local.Wait);
				CastRecoil.Apply(player, key, WandCaster.RecoilImpulse(direction, result.Recoil));
			}
			catch (Exception ex) {
				World.Cancel(key); World.WaitFor(key, ex.Message);
				RequireCheckpoint(_gun, key.Input);
				NoitaWorldMod.Instance.Logger.Debug("Deferred local wand input", ex);
				status = CastStatus.NotReady;
			}
			finally { World.InLaunch = false; }
		}
		attempt.Status = status;
		RuntimeTestHooks.CastWandDecision?.Invoke(new(false, key.Input, (long)Main.GameUpdateCount, castFrame,
			admittedClock, inputReady, nativeReady, revision, 0, false, status));
		Remember(attempt);
		RuntimeDiagnostics.Observer?.Event("cast_prediction_input", new { input = key.Input, frame, status = status.ToString() });
		return backupSample;
	}
	private static void ColourReady(CastEventKey key, int id, Vector2 at)
	{
		OwnerCastReconciliation.FormalColour(key, id, at);
		RuntimeDiagnostics.Observer?.Event("cast_chain_adopt", new { mode = "owner", cast = key.Cast.Input, entity = id,
			parent = key.PathHigh, eventId = key.PathLow, x = at.X, y = at.Y, kept = World?.OwnsColour(key) == true });
	}
	private static void Ended(CastEventKey key) => World?.Retire(key);
	internal static void Tick()
	{
		if (World == null) return;
		try {
			World.Tick(World.LocalEntityFrame);
		}
		catch (PredictionTerrainUnavailableException missing) {
			// Leave the rest of Terraria's update, local reconciliation and replica cosmetics running.
			RuntimeDiagnostics.Observer?.Event("cast_prediction_tick_deferred", new { missing.X, missing.Y, missing.Phase });
		}
		OwnerCastReconciliation.FlushLocal();
	}
}
