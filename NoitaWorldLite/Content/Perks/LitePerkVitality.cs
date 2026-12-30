using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Perks;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed class LitePerkVitality : ModPlayer
{
	private const int LifeBonus = 40;
	private const int GraceFrames = 60 * 60;
	internal const int GlassCannonLife = PerkVitalityRules.GlassCannonLife;
	internal const string HealEffect = "data/entities/particles/heal_effect.xml";

	internal static void HealWithNativeEffect(Player player, int life)
	{
		if (TWorld.Instance is not { } world) return;
		var owner = world.PlayerEntity(player);
		NativeDamage.RestoreHealth(owner, life / (double)Balance.NoitaDamageUnit);
		Vector2 at = InheritTransformBehaviour.NativePlayerPosition(owner);
		world.SpawnRestored(HealEffect, at.X, at.Y, owner.AddChild);
	}

	internal bool ExtraHp { get; private set; }
	internal bool GlassCannonActivated { get; private set; }
	internal Guid Charge { get; private set; }
	private Guid _lastSpent;
	internal ushort SpentLives { get; private set; }
	private int _grace, _lifeBeforeHit;
	private int? _observedVanillaGrowth;
	private bool _clampedThisTick, _equipsEvaluatedThisAliveTick;
	private int _unclampedObservedMax, _lastClampedMax;

	internal void AttachHost(VitalityState state)
	{
		ExtraHp |= state.ExtraHp;
		GlassCannonActivated |= state.GlassCannonActivated;
		if (state.Consumed.Contains(Charge)) {
			_lastSpent = Charge;
			Charge = Guid.Empty;
		}
		if (Charge == _lastSpent)
			Charge = Guid.Empty;
		if (_lastSpent == Guid.Empty)
			foreach (Guid spent in state.Consumed) { _lastSpent = spent; break; }
		SpentLives = Math.Max(SpentLives, state.SpentLives);
		if (state.Charge != Guid.Empty && Charge == Guid.Empty && !state.Consumed.Contains(state.Charge))
			Charge = state.Charge;
		_grace = Math.Max(_grace, state.Grace);
		StoreHost();
	}

	private void StoreHost()
	{
		if (Main.netMode != NetmodeID.Server)
			return;
		Guid id = NetworkPerkActions.CharacterId(Player);
		if (id == Guid.Empty)
			return;
		VitalityState state = LitePerkVitalitySystem.For(id);
		state.ExtraHp = ExtraHp;
		state.GlassCannonActivated = GlassCannonActivated;
		state.Charge = Charge;
		state.Grace = _grace;
		state.SpentLives = SpentLives;
		if (_lastSpent != Guid.Empty)
			state.Consumed.Add(_lastSpent);
	}

	internal bool GlassCannonCapActive =>
		_equipsEvaluatedThisAliveTick &&
		Player.active &&
		!Player.dead &&
		Player.GetModPlayer<LitePerkPlayer>().Has("GLASS_CANNON") &&
		Player.GetModPlayer<PlayerShape>().Shape == null;

	internal int UnscriptedBaseMaxLife(int maxLifeDelta) =>
		Math.Max(1, (_clampedThisTick ? _unclampedObservedMax : Player.statLifeMax2) - maxLifeDelta);

	internal void SyncScriptClampedMax(int unscriptedBaseMax, int nextMaxLifeDelta, int appliedMax)
	{
		_clampedThisTick = true;
		_unclampedObservedMax = Math.Max(1, unscriptedBaseMax + nextMaxLifeDelta);
		_lastClampedMax = appliedMax;
	}

	public override void ResetEffects()
	{
		_clampedThisTick = false;
	}

	public override void UpdateDead()
	{
		_clampedThisTick = false;
		_equipsEvaluatedThisAliveTick = false;
	}

	internal void ApplyGlassCannon()
	{
		bool polymorphed = Player.GetModPlayer<PlayerShape>().Shape != null;
		if (polymorphed || !Player.GetModPlayer<LitePerkPlayer>().Has("GLASS_CANNON"))
			return;
		if (!_clampedThisTick) {
			_unclampedObservedMax = Player.statLifeMax2;
			_clampedThisTick = true;
		}
		else if (Player.statLifeMax2 > _lastClampedMax) {
			_unclampedObservedMax += Player.statLifeMax2 - _lastClampedMax;
		}
		int maxLifeDelta = Player.GetModPlayer<NoitaEffectsPlayer>().MaxLifeDelta;
		int unscriptedBase = Math.Max(1, _unclampedObservedMax - maxLifeDelta);
		bool canCommit = Authority.Write() &&
			(Main.netMode != NetmodeID.Server ||
			 NetworkSession.Peers.TryGetValue(Player.whoAmI, out var peer) &&
			 peer.PerkVitalityUploaded && WorldReplication.InteractionReady(peer));
		int before = Player.statLife;
		var outcome = PerkVitalityRules.ApplyGlassCannon(
			Player.statLifeMax2, before, Player.dead, polymorphed: false,
			GlassCannonActivated, canCommit, unscriptedBase, maxLifeDelta);
		Player.statLifeMax2 = outcome.MaxLife;
		_lastClampedMax = outcome.MaxLife;
		Player.statLife = outcome.Life;
		if (!outcome.FirstActivationTriggered)
			return;
		GlassCannonActivated = true;
		StoreHost();
		SendOwner();
		if (Main.netMode == NetmodeID.Server && Player.statLife != before)
			NetworkDamage.Correct(Player, outcome.SyncBeforeLife);
	}

	internal void EnforceGlassCannonCap()
	{
		if (GlassCannonCapActive)
			ApplyGlassCannon();
	}

	internal Action GrantHp()
	{
		bool previous = ExtraHp;
		int life = Player.statLife, max = Player.statLifeMax2;
		if (!ExtraHp) {
			ExtraHp = true;
			if (!GlassCannonCapActive) {
				Player.statLifeMax2 += LifeBonus;
				Player.statLife = Math.Min(Player.statLifeMax2, Player.statLife + LifeBonus);
			}
			else {
				EnforceGlassCannonCap();
			}
		}
		StoreHost();
		return () => { ExtraHp = previous; Player.statLife = life; Player.statLifeMax2 = max; StoreHost(); };
	}

	internal Action GrantLife(Guid token)
	{
		Guid previous = Charge;
		if (token != _lastSpent)
			Charge = token;
		StoreHost();
		return () => { Charge = previous; StoreHost(); };
	}

	public override void ModifyMaxStats(out StatModifier health, out StatModifier mana)
	{
		base.ModifyMaxStats(out health, out mana);
		if (ExtraHp)
			health.Base += LifeBonus;
	}

	public override void PostUpdateEquips()
	{
		_equipsEvaluatedThisAliveTick = !Player.dead;
		int vanillaGrowth = Player.ConsumedLifeCrystals * 20 + Player.ConsumedLifeFruit * 5;
		int previousGrowth = _observedVanillaGrowth ?? vanillaGrowth;
		_observedVanillaGrowth = vanillaGrowth;
		if (Player.GetModPlayer<LitePerkPlayer>().Has("HEARTS_MORE_EXTRA_HP")) {
			Player.statLifeMax2 += vanillaGrowth / 5;
			if (vanillaGrowth <= previousGrowth || !Authority.Write() || Player.dead || TWorld.Instance is not { } world)
				return;
			if (Main.netMode == NetmodeID.Server && (!NetworkSession.Peers.TryGetValue(Player.whoAmI, out var peer) ||
				!WorldReplication.InteractionReady(peer))) return;
			Vector2 at = InheritTransformBehaviour.NativePlayerPosition(Player);
			world.Spawn(NoitaHearts.GainParticles, at.X, at.Y - 12);
			world.Spawn(NoitaHearts.GainHeart, at.X, at.Y - 8);
		}
	}

	public override void PreUpdate()
	{
		_lifeBeforeHit = Player.statLife;
		if (_grace > 0) _grace--;
	}

	public override void ModifyHurt(ref Player.HurtModifiers modifiers) => _lifeBeforeHit = Player.statLife;
	internal void RecordNativeDeathStart(int life) => _lifeBeforeHit = life;

	public override bool PreKill(double damage, int hitDirection, bool pvp, ref bool playSound, ref bool genGore, ref PlayerDeathReason damageSource)
	{
		if (NetworkDamage.SuppressVitalityPreKill)
			return true;
		bool fromClient = Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI == Main.myPlayer && NetworkSession.Ready;
		if ((!Authority.IsOwner && !fromClient) || NetworkDamage.IsDeathReplica || Player.dead || Player.ghost)
			return true;
		bool grace = _lifeBeforeHit > 1 && _grace == 0 && Player.GetModPlayer<LitePerkPlayer>().Has("SAVING_GRACE");
		if (!grace && Charge == Guid.Empty)
			return true;
		Guid consumed = grace ? Guid.Empty : Charge;
		Prevent(grace);
		if (fromClient)
			NetworkSession.Send(NetworkSession.Client, PacketKind.PerkVitalityTrigger, writer => {
				writer.Write(grace); writer.Write(consumed.ToByteArray());
			});
		else
			SendOwner();
		playSound = genGore = false;
		return false;
	}

	private void Prevent(bool grace)
	{
		if (grace) {
			_grace = GraceFrames;
			Player.statLife = 1;
		}
		else {
			_lastSpent = Charge;
			Charge = Guid.Empty;
			if (SpentLives < ushort.MaxValue) SpentLives++;
			Player.statLife = Math.Max(1, Math.Min(Player.statLifeMax2, 100));
		}
		int protection = grace ? EnemyPerkRules.GraceFrames : 30;
		Player.immune = true;
		Player.immuneTime = Math.Max(Player.immuneTime, protection + 1);
		if (Authority.Write() && TWorld.Instance is { } world) {
			var target = world.PlayerEntity(Player);
			NativeDamage.Forget(target);
			// The native effect is present on the triggering frame and through the following protected updates.
			GameEffects.Apply(target, "PROTECTION_ALL", protection + 1);
		}
		StoreHost();
		if (Authority.IsOwner) {
			if (grace) NetworkStory.Line(Player, "$log_gamefx_savinggrace", Color.White);
			else NetworkNotices.Publish(Player, "$log_gamefx_respawn", "$logdesc_gamefx_respawn");
		}
	}

	public override void SaveData(TagCompound tag)
	{
		if (ExtraHp) tag["extraHp"] = true;
		if (GlassCannonActivated) tag["glassCannonActivated"] = true;
		if (Charge != Guid.Empty) tag["charge"] = Charge.ToString("N");
		if (_lastSpent != Guid.Empty) tag["spent"] = _lastSpent.ToString("N");
		if (SpentLives > 0) tag["spentLives"] = (int)SpentLives;
		if (_grace > 0) tag["grace"] = _grace;
	}

	public override void LoadData(TagCompound tag)
	{
		ExtraHp = tag.GetBool("extraHp");
		GlassCannonActivated = tag.GetBool("glassCannonActivated");
		Charge = Guid.TryParse(tag.GetString("charge"), out Guid grant) ? grant : Guid.Empty;
		_lastSpent = Guid.TryParse(tag.GetString("spent"), out Guid spent) ? spent : Guid.Empty;
		SpentLives = (ushort)Math.Clamp(tag.GetInt("spentLives"), 0, ushort.MaxValue);
		_grace = Math.Clamp(tag.GetInt("grace"), 0, GraceFrames);
	}

	private void Write(BinaryWriter writer)
	{
		writer.Write(ExtraHp);
		writer.Write(GlassCannonActivated);
		writer.Write(Charge.ToByteArray());
		writer.Write(_lastSpent.ToByteArray());
		writer.Write(SpentLives);
		writer.Write(_grace);
	}

	private void Read(BinaryReader reader)
	{
		ExtraHp = reader.ReadBoolean();
		GlassCannonActivated = reader.ReadBoolean();
		Charge = Protocol.Guid(reader);
		_lastSpent = Protocol.Guid(reader);
		SpentLives = reader.ReadUInt16();
		_grace = reader.ReadInt32();
		if (_grace is < 0 or > GraceFrames || Charge != Guid.Empty && Charge == _lastSpent ||
			(SpentLives > 0) != (_lastSpent != Guid.Empty))
			throw new InvalidDataException("perk vitality state");
		Protocol.End(reader);
	}

	internal void Upload() => NetworkSession.Send(NetworkSession.Client, PacketKind.PerkVitalityUpload, Write);

	private void SendOwner()
	{
		if (Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(Player.whoAmI, out var peer))
			NetworkSession.Send(peer, PacketKind.PerkVitalitySync, Write);
	}

	internal static void ReceiveUpload(NetworkPeer peer, BinaryReader reader)
	{
		if (peer.PerkCharacter == Guid.Empty || peer.PerkVitalityUploaded)
			throw new InvalidDataException("perk vitality upload");
		var vitality = Main.player[peer.Guard.Sender].GetModPlayer<LitePerkVitality>();
		vitality.Read(reader);
		vitality.AttachHost(LitePerkVitalitySystem.For(peer.PerkCharacter));
		peer.PerkVitalityUploaded = true;
		vitality.SendOwner();
	}

	internal static void ReceiveSync(BinaryReader reader) => Main.LocalPlayer.GetModPlayer<LitePerkVitality>().Read(reader);

	internal static void ReceiveTrigger(NetworkPeer peer, BinaryReader reader)
	{
		bool grace = reader.ReadBoolean();
		Guid charge = Protocol.Guid(reader);
		Protocol.End(reader);
		Player player = Main.player[peer.Guard.Sender];
		var state = player.GetModPlayer<LitePerkVitality>();
		if (!peer.PerkVitalityUploaded || !WorldReplication.InteractionReady(peer) || !player.active || player.dead ||
			(grace ? charge != Guid.Empty || state._grace > 0 || !player.GetModPlayer<LitePerkPlayer>().Has("SAVING_GRACE")
				: charge == Guid.Empty || charge != state.Charge)) {
			state.SendOwner();
			return;
		}
		state.Prevent(grace);
		state.SendOwner();
		NetworkDamage.Correct(player, player.statLife);
	}

	internal void UpdateHost()
	{
		if (Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(Player.whoAmI, out var peer) && peer.PerkVitalityUploaded)
			StoreHost();
	}
}

internal sealed class VitalityState
{
	internal bool ExtraHp;
	internal bool GlassCannonActivated;
	internal Guid Charge;
	internal int Grace;
	internal ushort SpentLives;
	internal readonly HashSet<Guid> Consumed = new();
}

public sealed class LitePerkVitalitySystem : ModSystem
{
	private static readonly Dictionary<Guid, VitalityState> Players = new();

	internal static VitalityState For(Guid player)
	{
		if (!Players.TryGetValue(player, out VitalityState state))
			Players.Add(player, state = new());
		return state;
	}

	public override void Load()
	{
		LitePerkUse.RegisterPersonal("EXTRA_HP", p => !p.GetModPlayer<LitePerkVitality>().ExtraHp,
			(p, token) => p.GetModPlayer<LitePerkVitality>().GrantHp());
		LitePerkUse.RegisterPersonal("RESPAWN", p => p.GetModPlayer<LitePerkVitality>().Charge == Guid.Empty,
			(p, token) => p.GetModPlayer<LitePerkVitality>().GrantLife(token));
		On_Player.UpdateLifeRegen += EnforceGlassCannonAroundLifeRegen;
		On_Player.Update += EnforceGlassCannonAfterPlayerUpdate;
	}

	public override void Unload()
	{
		On_Player.UpdateLifeRegen -= EnforceGlassCannonAroundLifeRegen;
		On_Player.Update -= EnforceGlassCannonAfterPlayerUpdate;
		LitePerkUse.UnregisterPersonal("EXTRA_HP");
		LitePerkUse.UnregisterPersonal("RESPAWN");
		Players.Clear();
	}

	private static void EnforceGlassCannonAroundLifeRegen(On_Player.orig_UpdateLifeRegen orig, Player self)
	{
		if (self is { active: true })
			self.GetModPlayer<LitePerkVitality>().EnforceGlassCannonCap();
		orig(self);
		if (self is { active: true })
			self.GetModPlayer<LitePerkVitality>().EnforceGlassCannonCap();
	}

	private static void EnforceGlassCannonAfterPlayerUpdate(On_Player.orig_Update orig, Player self, int i)
	{
		bool wasDead = self is { dead: true };
		orig(self, i);
		if (!wasDead && self is { active: true })
			self.GetModPlayer<LitePerkVitality>().EnforceGlassCannonCap();
	}

	public override void PostUpdatePlayers()
	{
		foreach (Player player in Main.ActivePlayers)
			player.GetModPlayer<LitePerkVitality>().EnforceGlassCannonCap();
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode == NetmodeID.Server)
			foreach (Player player in Main.ActivePlayers)
				player.GetModPlayer<LitePerkVitality>().UpdateHost();
	}

	public override void OnWorldUnload() => Players.Clear();

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<LitePerkVitalitySystem>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => {
			var rows = new List<TagCompound>(Players.Count);
			foreach (var (player, state) in Players) {
				var spent = new List<string>(state.Consumed.Count);
				foreach (Guid id in state.Consumed) spent.Add(id.ToString("N"));
				rows.Add(new() { ["character"] = player.ToString("N"), ["bonus"] = state.ExtraHp, ["glassCannonActivated"] = state.GlassCannonActivated,
					["charge"] = state.Charge.ToString("N"), ["spent"] = spent, ["spentLives"] = (int)state.SpentLives, ["grace"] = state.Grace });
			}
			tag["vitality"] = rows;
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		Players.Clear();
		foreach (TagCompound row in tag.GetList<TagCompound>("vitality")) {
			if (!Guid.TryParse(row.GetString("character"), out Guid character) || character == Guid.Empty)
				continue;
			VitalityState state = For(character);
			state.ExtraHp = row.GetBool("bonus");
			state.GlassCannonActivated = row.GetBool("glassCannonActivated");
			state.Charge = Guid.TryParse(row.GetString("charge"), out Guid charge) ? charge : Guid.Empty;
			state.Grace = Math.Clamp(row.GetInt("grace"), 0, 60 * 60);
			foreach (string value in row.GetList<string>("spent"))
				if (Guid.TryParse(value, out Guid id) && id != Guid.Empty)
					state.Consumed.Add(id);
			state.SpentLives = (ushort)Math.Clamp(row.GetInt("spentLives"), 0, ushort.MaxValue);
		}
	}
}
