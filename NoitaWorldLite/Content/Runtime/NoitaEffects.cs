using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.UI;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// The Noita game effects on a Terraria character and what they do to the damage it takes (game effect pass's
/// damage hook): a protection zeroes its damage type (fire, explosion, melee, electricity, ice, projectile;
/// PROTECTION_ALL and PROTECTION_DURING_TELEPORT everything), WEAKNESS takes ten times. The effects come from the
/// player's runtime entity (effect entities, stones held) and from statuses (stains), which reach the character as
/// game effects for a number of frames. Noita's damage reads them through <see
/// cref="PlayerProxy.Multiplier(string)"/>, with the player's damage_multipliers; Terraria's blows to the character
/// take the same multiplier by their Noita type (an NPC's touch melee, a fall fall, drowning drowning, lava fire,
/// anything else projectile), and its debuffs of a protected kind don't take.
/// </summary>
public sealed class NoitaEffectsPlayer : ModPlayer
{
	/// <summary>Noita's WEAKNESS multiplier on damage taken.</summary>
	public const float WeaknessTaken = 10f;

	private readonly Dictionary<string, uint> _until = new();
	private const string DrinkTransitionPrefix = "~lite:postfx:ingestion_drunk_transition=";
	// A drink can add one modifier per 30 updates, and an independent modifier lives for about 1200 updates.
	private const int MaxDrinkTransitions = 41;
	private readonly Queue<uint> _drinkTransitions = new();
	private int _serverDrinkTransitions;
	private uint? _blindnessUntil, _blindnessLoggedAt;
	private BlindnessVisualState _remoteBlindness;
	private DirectStatusHud[] _remoteDirectStatuses;
	private uint _ownerHudAt, _remoteDirectLag;
	private NetworkPeer _ownerHudPeer;
	private object _ownerHudLife;
	private readonly object _flashLock = new();
	private Random _flashRandom;
	private DamageFlashPulse _flash = new();
	private PlayerDeathReason _flashHurtSource;
	private DamageFlashKind _flashHurtKind;
	private Damage.SelfExplosionFeedback? _explosionFeedback;
	private bool _replacedHurtText;
	private bool _replaceHurtSound;
	private SoundStyle? _replacedHurtSound;
	private bool HasLocalFlash => !Main.dedServ && Player.whoAmI == Main.myPlayer;

	internal float DamageFlash
	{
		get {
			if (!HasLocalFlash)
				return 0f;
			float amplitude;
			lock (_flashLock)
				amplitude = _flash.Amplitude;
			return amplitude * (0.9f + 0.1f * MathF.Sin(Main.GameUpdateCount * NoitaScale.Dt));
		}
	}

	/// <summary>Multiplayer client: the effects on the character as its server has them, and what it takes of each blow type.</summary>
	private readonly HashSet<string> _server = new(StringComparer.Ordinal);
	private float[] _serverTaken;
	private byte? _serverFireHud;

	/// <summary>Multiplayer client: the effects the server last said are on the character.</summary>
	public IReadOnlyCollection<string> ServerEffects => _server;

	internal float? FireHudAmount()
	{
		if (Player.dead || !Has("ON_FIRE"))
			return null;
		return Main.netMode == NetmodeID.MultiplayerClient ? _serverFireHud / 255f :
			NativeStatuses.FireHudAmount(TWorld.Instance?.PlayerEntityIfAny(Player));
	}

	/// <summary>
	/// A game effect on the character for <paramref name="frames"/> frames (from a status or an effect hit), with its
	/// teleportation fields when it is one of the teleportations.
	/// </summary>
	public void Apply(string effect, int frames, EffectTeleport.Rule? teleport = null)
	{
		if (effect == BlindnessVisualState.Effect) {
			if (Player.dead || Player.ghost) return;
			uint frame = Main.GameUpdateCount;
			var before = BlindnessVisualState.Sample(frame, _blindnessUntil, _blindnessLoggedAt);
			if (!before.Active) _blindnessLoggedAt = frame;
			_blindnessUntil = unchecked(frame + (uint)Math.Max(1, frames));
			return;
		}
		uint until = Main.GameUpdateCount + (uint)Math.Max(1, frames);
		if (!_until.TryGetValue(effect, out uint now) || now < until)
			_until[effect] = until;
		if (teleport is { } rule)
			_teleportRules[effect] = rule;
	}

	private readonly Dictionary<string, EffectTeleport.Rule> _teleportRules = new();
	private readonly Dictionary<string, EffectTeleport> _teleports = new();

	/// <summary>
	/// The teleportations (<see cref="EffectTeleport"/>) where the world is run: the character goes to a free spot of its
	/// own biome, toward where it aims under TELEPORTATION, keeping its velocity; a server tells everyone where it went.
	/// The teleport carries <see cref="TeleportFlash.Mark"/>, so the character's own game darkens the screen for a moment
	/// (Noita's flash, black in magic_numbers.xml).
	/// </summary>
	public override void PostUpdate()
	{
		AdvanceDamageFlash(dead: false);
		if (Main.netMode != NetmodeID.MultiplayerClient && !Player.dead)
			EffectTeleports.Tick(_teleports, _teleportRules, HasProjectedTeleport, (effect, rule) => Teleport(effect, rule));
	}

	private bool HasProjectedTeleport(string effect) => HasPublished(effect) ||
		Electric.HasEffect(TWorld.Instance?.PlayerEntityIfAny(Player), effect, includeHolderClocks: false);

	public override void UpdateDead()
	{
		AdvanceDamageFlash(dead: true);
		Clear(clearFlash: false);
		if (Main.netMode != NetmodeID.MultiplayerClient)
			NativeStatuses.ClearDeadPlayer(Player);
	}

	private void AdvanceDamageFlash(bool dead)
	{
		if (!HasLocalFlash)
			return;
		lock (_flashLock)
			_flash.Advance(NoitaScale.Dt, dead);
	}

	public override void OnHurt(Player.HurtInfo info)
	{
		bool scoped = ReferenceEquals(info.DamageSource, _flashHurtSource);
		var kind = scoped ? _flashHurtKind : DamageFlashKind.Ordinary;
		if (scoped && info.Damage > 0 && _explosionFeedback is { } feedback && feedback.Target.World is TWorld world) {
			bool critical = feedback.Critical.Roll(feedback.Target, 0, feedback.Blow) > 1;
			Vector2 origin = feedback.Blow.At;
			if (_replacedHurtSound.HasValue) {
				// The native pass writes a zero or one to the damage message. The native pass selects the light cue below four.
				world.AccountVoiceStart(Damage.PlayerHurtCue("explosion"), origin);
			}
			_replacedHurtText = NativeDamageNumbers.PlayerTextHookInstalled && NativeDamageNumbers.RecordAt(
				feedback.Target, info.Damage / Balance.NoitaDamageUnit, critical, origin);
			ApplyDamageFlash(info.Damage, kind, world.RollEngineUnit());
		} else
			RecordDamageFlash(info.Damage, kind);
		if (HasLocalFlash && info.Damage > 0)
			NativeAudioSystem.ObserveMusicDamage(Player, Damage.OwnerOf(Damage.HurtSource)?.whoAmI ?? info.DamageSource.SourcePlayerIndex);
		TerrariaProjectileBridge.EvaluateMeleeThorns(Player, info, Damage.HurtSource);
	}

	internal bool ReplacesHurtText(Player.HurtInfo info) => _replacedHurtText && ReferenceEquals(info.DamageSource, _flashHurtSource);

	internal double HurtWithFlash(PlayerDeathReason reason, int amount, int direction, float knockback, DamageFlashKind kind,
		string nativeHurtCue = null, Damage.SelfExplosionFeedback? feedback = null)
	{
		var previousSource = _flashHurtSource;
		var previousKind = _flashHurtKind;
		var previousFeedback = _explosionFeedback;
		bool previousText = _replacedHurtText;
		bool previousReplaceSound = _replaceHurtSound;
		SoundStyle? previousFallback = _replacedHurtSound;
		bool publishNative = nativeHurtCue != null && NativeAudioSystem.CanPublish;
		Vector2? swim = NativePlayerDamageAudio.SampleHurtSwim(Player);
		_flashHurtSource = reason;
		_flashHurtKind = kind;
		_explosionFeedback = feedback;
		_replacedHurtText = false;
		_replaceHurtSound = Main.netMode == NetmodeID.SinglePlayer && (publishNative || feedback.HasValue && NativeAudioSystem.CanPublish);
		_replacedHurtSound = null;
		int before = Player.statLife;
		Vector2 at = Player.Center;
		try {
			double dealt = Player.Hurt(reason, amount, direction, dodgeable: true, knockback: knockback);
			if (dealt > 0 && Player.statLife < before) {
				if (publishNative && (feedback == null || _replacedHurtSound.HasValue))
					Damage.PlayPlayerHurt(nativeHurtCue, feedback is { } blast ? blast.Blow.At * NoitaScale.Px : at, _replacedHurtSound);
				if (!Player.dead)
					NativePlayerDamageAudio.PlayHurtSwim(swim);
			}
			return dealt;
		}
		finally {
			_flashHurtSource = previousSource;
			_flashHurtKind = previousKind;
			_explosionFeedback = previousFeedback;
			_replacedHurtText = previousText;
			_replaceHurtSound = previousReplaceSound;
			_replacedHurtSound = previousFallback;
		}
	}

	internal void RecordDamageFlash(int amount, DamageFlashKind kind = DamageFlashKind.Ordinary) =>
		ApplyDamageFlash(amount, kind, null);

	private void ApplyDamageFlash(int amount, DamageFlashKind kind, float? nativeSample)
	{
		if (!HasLocalFlash || amount <= 0)
			return;
		// tML can dispatch a damage outcome on its client network loop.
		lock (_flashLock) {
			float sample = nativeSample ?? (_flashRandom ??= new Random()).Next(32768) / 32767f;
			_flash.Apply(amount / Balance.NoitaDamageUnit, kind, sample);
		}
	}

	internal bool Teleport(string effect, EffectTeleport.Rule rule, Func<Vector2, bool> destinationAllowed = null)
	{
		float px = NoitaScale.Px;
		Vector2 from = Player.Center / px, aim = PlayerAim.Of(Player) - Player.Center;
		float angle = aim == Vector2.Zero ? 0 : MathF.Atan2(aim.Y, aim.X);
		if (Has("CONFUSION"))
			angle += MathF.PI;
		string biome = TWorld.Instance?.BiomeNameAt(from.X, from.Y) ?? "";
		bool holy = biome.Contains("holymountain", StringComparison.Ordinal);
		if (EffectTeleport.Target(from.X, from.Y, rule, angle, EffectTeleport.AimChance(effect), EffectTeleports.U,
			(x, y) => EffectTeleports.Clear(x, y, Player.width, Player.height) && (holy || TWorld.Instance?.BiomeNameAt(x, y) == biome) &&
				(destinationAllowed?.Invoke(new Vector2(x, y) * px) ?? true)) is not var (tx, ty))
			return false;
		int style = effect == "TELEPORTITIS" ? TeleportationStyleID.DebugTeleport : TeleportationStyleID.TeleportationPotion;
		MoveThroughTeleport(from, new Vector2(tx, ty), new Vector2(tx, ty) * px, style, flash: true);
		return true;
	}

	internal void MoveThroughTeleport(Vector2 from, Vector2 to, Vector2 centre, int style, bool flash)
	{
		Vector2 topLeft = centre - Player.Size * .5f;
		Vector2 velocity = Player.velocity;
		if (Main.netMode == NetmodeID.Server)
			RemoteClient.CheckSection(Player.whoAmI, topLeft);
		int cue = flash ? TeleportFlash.Mark : 0;
		Player.Teleport(topLeft, style, cue);
		Player.velocity = velocity;
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, Player.whoAmI, topLeft.X, topLeft.Y, style,
				0, cue);
		EffectTeleports.Marks(from, to);
		NativeAudioSystem.TryPlay("data/audio/Desktop/misc.bank", flash ? "game_effect/teleport/tick" : "misc/teleport_use", to.X, to.Y, null);
		if (flash) NetworkStory.Line(Player, NoitaRuntime.T("$log_teleported"), Color.White);
	}

	/// <summary>
	/// The effect is on the character: from a status, or a GameEffectComponent on its runtime entity; on a multiplayer
	/// client, as the server says (<see cref="FromServer"/>).
	/// </summary>
	public bool Has(string effect) =>
		HasPublished(effect) || TWorld.Instance?.PlayerEntityIfAny(Player) is { } proxy && Electric.HasEffect(proxy, effect) ||
		effect == "PROTECTION_ALL" && Player.GetModPlayer<PlayerShape>().Shape?.Proxy is { Alive: true } shape && Electric.HasEffect(shape, effect);

	internal bool HasPublished(string effect) => effect == BlindnessVisualState.Effect ? Blindness.Active :
		_until.TryGetValue(effect, out uint until) && until > Main.GameUpdateCount || _server.Contains(effect);

	internal BlindnessVisualState Blindness
	{
		get {
			if (!Player.active || Player.dead || Player.ghost) return default;
			uint frame = Main.GameUpdateCount;
			if (Main.netMode != NetmodeID.MultiplayerClient)
				return BlindnessVisualState.Sample(frame, _blindnessUntil, _blindnessLoggedAt);
			return OwnerHudCurrent ? _remoteBlindness.After(unchecked(frame - _ownerHudAt)) : default;
		}
	}

	private bool OwnerHudCurrent => Player == Main.LocalPlayer && NetworkSession.Ready && _ownerHudPeer == NetworkSession.Client &&
		ReferenceEquals(_ownerHudLife, Player.GetModPlayer<MatterContactPlayer>().Life);

	internal int CopyDirectStatuses(Span<DirectStatusHud> rows)
	{
		if (!Player.active || Player.dead || Player.ghost) return 0;
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return DirectStatusProjection.Capture(TWorld.Instance?.PlayerEntityIfAny(Player), rows);
		if (!OwnerHudCurrent || _remoteDirectStatuses == null) return 0;
		uint elapsed = unchecked(Main.GameUpdateCount - _ownerHudAt);
		uint aged = (uint)Math.Min(uint.MaxValue, (ulong)elapsed + _remoteDirectLag);
		int count = 0;
		foreach (var sample in _remoteDirectStatuses) {
			if (count == rows.Length) break;
			var row = sample.After(aged);
			if (row.VisibleFrames > 0) rows[count++] = row;
		}
		return count;
	}

	internal void ReceiveOwnerStatusHud(NetworkPeer peer, object life, CharacterEffects state, double age)
	{
		if (Player != Main.LocalPlayer || !Player.active || Player.dead || Player.ghost || NetworkSession.Client != peer ||
			!NetworkSession.Ready || !ReferenceEquals(Player.GetModPlayer<MatterContactPlayer>().Life, life)) return;
		_ownerHudPeer = peer;
		_ownerHudLife = life;
		_ownerHudAt = Main.GameUpdateCount;
		_remoteBlindness = state.Blindness.Aged(age);
		_remoteDirectStatuses = state.DirectStatuses;
		_remoteDirectLag = (uint)Math.Clamp(Math.Floor(age * 60 / 1000), 0, ushort.MaxValue);
	}

	internal void ForgetEffect(string effect)
	{
		if (effect == BlindnessVisualState.Effect) _blindnessUntil = null;
		else _until.Remove(effect);
	}

	internal int DrinkTransitions
	{
		get {
			if (Main.netMode == NetmodeID.MultiplayerClient) return _serverDrinkTransitions;
			while (_drinkTransitions.TryPeek(out uint until) && unchecked((int)(Main.GameUpdateCount - until)) >= 0)
				_drinkTransitions.Dequeue();
			return _drinkTransitions.Count;
		}
	}

	internal void AddDrinkTransition(uint frames)
	{
		if (DrinkTransitions < MaxDrinkTransitions) _drinkTransitions.Enqueue(Main.GameUpdateCount + frames);
	}

	internal void ClearDrinkTransitions()
	{
		_drinkTransitions.Clear();
		_serverDrinkTransitions = 0;
	}

	public override void NaturalLifeRegen(ref float regen)
	{
		if (!HasPublished("ON_FIRE") && !HasPublished("POISON") && !HasPublished("RADIOACTIVE")) return;
		Player.lifeRegenTime = 0;
		Player.lifeRegenCount = Math.Min(0, Player.lifeRegenCount);
		regen = 0;
	}

	/// <summary>Server: the effects on the character, what it takes of Terraria's blows and its script's max life, for its client.</summary>
	public CharacterEffects State()
	{
		Span<DirectStatusHud> rows = stackalloc DirectStatusHud[DirectStatusHud.MaxRows];
		return State(rows[..CopyDirectStatuses(rows)]);
	}

	internal CharacterEffects State(ReadOnlySpan<DirectStatusHud> direct)
	{
		var effects = new SortedSet<string>(_until.Where(e => e.Value > Main.GameUpdateCount).Select(e => e.Key), StringComparer.Ordinal);
		if (TWorld.Instance?.PlayerEntityIfAny(Player) is { } proxy)
			Collect(proxy, effects);
		var state = new CharacterEffects { MaxLifeDelta = MaxLifeDelta, Blindness = Blindness,
			DirectStatuses = direct.IsEmpty ? null : direct.ToArray() };
		if (DrinkTransitions is > 0 and var transitions)
			state.Effects.Add(DrinkTransitionPrefix + transitions.ToString(System.Globalization.CultureInfo.InvariantCulture));
		state.Effects.AddRange(effects.Where(e => e.Length <= CharacterEffects.MaxName).Take(CharacterEffects.MaxEffects - state.Effects.Count));
		if (FireHudAmount() is { } amount)
			state.FireHud = (byte)MathF.Round(amount * 255);
		var diet = Player.GetModPlayer<LitePerkDiet>();
		state.DrunkHudFrames = diet.DrunkHudFrames;
		state.DrunkHudCause = diet.DrunkCause;
		var ingestion = diet.IngestionHudSamples;
		state.PoisonHud = ingestion.Poison;
		state.FoodPoisonHud = ingestion.Food;
		state.HeatHud = ingestion.Heat;
		state.ColdHud = ingestion.Cold;
		state.NightVisionHud = ingestion.NightVision;
		state.TripHud = ingestion.Trip;
		state.OpticalIngestion = ingestion.Optics;
		state.MaterialIngestion = ingestion.Materials;
		for (int i = 0; i < CharacterEffects.BlowTypes.Length; i++)
			state.Taken[i] = Math.Clamp(TakenOf(CharacterEffects.BlowTypes[i]), 0, 1000);
		return state;
	}

	private static void Collect(NoitaEntity e, ISet<string> into)
	{
		foreach (NoitaComponent c in e.Components)
			if (c.Enabled && c.TypeName == "GameEffectComponent" && c.S("effect") is { Length: > 0 } effect)
				into.Add(effect);
		foreach (NoitaEntity child in e.Children)
			Collect(child, into);
	}

	/// <summary>Multiplayer client: the server's state of the character (its effects, blows, script's max life).</summary>
	public void FromServer(CharacterEffects state)
	{
		_server.Clear();
		_server.UnionWith(state.Effects);
		int transitions = 0;
		foreach (string effect in state.Effects)
			if (effect.StartsWith(DrinkTransitionPrefix, StringComparison.Ordinal) &&
				int.TryParse(effect.AsSpan(DrinkTransitionPrefix.Length), System.Globalization.NumberStyles.None,
					System.Globalization.CultureInfo.InvariantCulture, out int count) && count is > 0 and <= MaxDrinkTransitions)
				transitions = count;
		_serverDrinkTransitions = transitions;
		_serverTaken = state.Taken.ToArray();
		_serverFireHud = state.FireHud;
		MaxLifeDelta = state.MaxLifeDelta;
	}

	/// <summary>The protection that zeroes a Noita damage type (damage_multipliers' name), or null.</summary>
	public static string ProtectionFor(string type) => DamageModelRules.ProtectionFor(type);

	/// <summary>
	/// What the character's effects make of a blow of Noita damage type <paramref name="type"/>: 0 under a protection
	/// from it, × 10 under WEAKNESS, else 1. Healing is not a blow.
	/// </summary>
	public float Taken(string type) => DamageModelRules.EffectMultiplier(type, this, static (status, effect) => status.Has(effect));

	/// <summary>The Noita damage type of a Terraria blow to the character (Terraria's other-death indices 0 fall, 1 drowning, 2 lava).</summary>
	private static string TypeOf(PlayerDeathReason source) =>
		source.SourceNPCIndex >= 0 ? "melee" : source.SourceOtherIndex switch { 0 => "fall", 1 => "drowning", 2 => "fire", _ => "projectile" };

	/// <summary>What the character takes of a Terraria blow: the player's damage multiplier and effects for its Noita type.</summary>
	private float TerrariaTaken(PlayerDeathReason source) => TakenOf(TypeOf(source));

	/// <summary>
	/// What the character takes of a blow of Noita type <paramref name="type"/>: its runtime entity's damage multiplier
	/// with the effects; on a multiplayer client, as the server has it.
	/// </summary>
	public float TakenOf(string type)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient && _serverTaken != null && Array.IndexOf(CharacterEffects.BlowTypes, type) is var k and >= 0)
			return _serverTaken[k];
		return TWorld.Instance?.PlayerEntityIfAny(Player)?.Multiplier(type, native: false)
			?? Taken(type) * Player.GetModPlayer<LitePerkPlayer>().DamageTaken(type, native: false);
	}

	public override bool FreeDodge(Player.HurtInfo info) => !NetworkDamage.ProbingExternalImmunity && !Damage.NoitaBlow && TerrariaTaken(info.DamageSource) == 0;

	public override void ModifyHurt(ref Player.HurtModifiers modifiers)
	{
		if (NetworkDamage.ProbingExternalImmunity)
			return;
		if (!Damage.NoitaBlow) {
			modifiers.FinalDamage *= TerrariaTaken(modifiers.DamageSource);
			return;
		}
		if (_replaceHurtSound && ReferenceEquals(modifiers.DamageSource, _flashHurtSource))
			modifiers.ModifyHurtInfo += ReplaceOrdinaryHurtSound;
		// a Noita blow meets the character's defence as a share of it (Core.Entities.PlayerHarm), not Terraria's flat
		// subtraction, which would leave Noita's many small hits at 1; with balance adjustments the share is against the
		// tier's typical defence, without them it is the defence's own
		modifiers.ScalingArmorPenetration += 1;
		float defense = Player.statDefense, effectiveness = Player.DefenseEffectiveness.Value;
		int tier = Progression.Tier();
		modifiers.FinalDamage *= NoitaWorldConfig.BalanceAdjustment ? Core.Entities.PlayerHarm.DefenseShare(defense, effectiveness, tier)
			: Core.Entities.PlayerHarm.DefenseLeft(defense, effectiveness, tier);
	}

	private void ReplaceOrdinaryHurtSound(ref Player.HurtInfo info)
	{
		// The host has separate sounds for these forms. This replacement owns the default male/female cue.
		if (info.SoundDisabled || Player.stoned || Player.mount.Active && Player.mount.Type == MountID.Wolf ||
			(Player.wereWolf || Player.forceWerewolf) && !Player.hideWolf || Player.frostArmor || Player.boneArmor ||
			Main.dontStarveWorld && !Main.remixWorld)
			return;
		_replacedHurtSound = Player.Male ? SoundID.PlayerHit : SoundID.FemaleHit;
		info.SoundDisabled = true;
	}

	/// <summary>
	/// The movement effects (<see cref="Core.Entities.EffectMotion"/>): Noita multiplies the walking and flying speeds and
	/// their limits, so the character's top running speed (on foot and with wings or boots) takes the factor and its
	/// acceleration stays.
	/// </summary>
	public override void PostUpdateRunSpeeds()
	{
		// FASTER_LEVITATION (Noita's levitation is flight here): flying with wings and holding down, the character sinks
		// up to 1.75 times as fast (its climb, NoitaEffectsWings)
		if (Player.controlDown && Player.wingsLogic > 0 && Player.velocity.Y > 0 && Has("FASTER_LEVITATION")) {
			float cap = (Player.slowFall && !Player.controlUp && !(Player.wingsLogic > 0 && Player.controlJump))
				? Core.Physics.CharacterImpulseChannel.MaxDownwardSpeed * 3f : 95f;
			Player.maxFallSpeed = MathF.Min(cap, Player.maxFallSpeed * Core.Entities.EffectMotion.FasterLevitation);
		}
		var diet = Player.GetModPlayer<LitePerkDiet>();
		float f = Core.Entities.EffectMotion.SpeedFactor(Has) * diet.ThermalSpeed();
		if (diet.OverfullWarnings.Slow != 0)
			f *= Core.Entities.EffectMotion.Slower;
		if (Has("SLIMY") && !Has("NO_SLIME_SLOWDOWN") && !LitePerkMatter.HasSlimeWard(Player)) {
			float stain = Stains.Value(Player, "SLIMY");
			f *= MathHelper.Lerp(0.85f, 0.60f, Math.Clamp(stain, 0f, 1f));
		}
		if (f == 1f)
			return;
		Player.maxRunSpeed *= f;
		Player.accRunSpeed *= f;
	}

	/// <summary>
	/// Terraria's debuffs of a kind the character is protected from don't take (fire, freezing, shocks); BLOODY (as
	/// WET and JARATE in Noita) puts the character's fire out every frame it is on.
	/// </summary>
	public override void PostUpdateBuffs()
	{
		if (!Main.dedServ && Player.whoAmI == Main.myPlayer && Blindness.Frames > 0
			&& !Rendering.ScenePostEffects.CanRenderStatus)
			Player.blind = true;
		if (Main.netMode != NetmodeID.Server) {
			if (Has("POISON") && !NativeStatusSidebar.Shows(Player, "POISONED"))
				Player.AddBuff(ModContent.BuffType<NativeStatusBuff>(), 2, quiet: true);
			if (Has("RADIOACTIVE") && !NativeStatusSidebar.Shows(Player, "RADIOACTIVE"))
				Player.AddBuff(ModContent.BuffType<NativeRadiationStatusBuff>(), 2, quiet: true);
			if (Has("ON_FIRE") && !NativeStatusSidebar.Shows(Player, "ON_FIRE"))
				Player.AddBuff(ModContent.BuffType<NativeFireStatusBuff>(), 2, quiet: true);
		}
		if (Player.GetModPlayer<LitePerkDiet>().HasMaterialIngestionEffect("MANA_REGENERATION")) {
			Player.manaRegenBuff = true;
			if (Player == Main.LocalPlayer && !NativeStatusSidebar.Shows(Player, "MANA_REGENERATION"))
				Player.AddBuff(BuffID.ManaRegeneration, 2, quiet: true);
		}
		if (Has("BLOODY"))
			NoitaEffectsNPC.PutOut(Player.FindBuffIndex, Player.DelBuff);
		if (Has("PROTECTION_ALL") || Has("PROTECTION_FIRE"))
			foreach (int b in new[] { BuffID.OnFire, BuffID.OnFire3, BuffID.Burning })
				Player.buffImmune[b] = true;
		if (Has("PROTECTION_ALL") || Has("PROTECTION_FREEZE"))
			foreach (int b in new[] { BuffID.Frozen, BuffID.Chilled, BuffID.Frostburn })
				Player.buffImmune[b] = true;
		if (Has("PROTECTION_ALL") || Has("PROTECTION_ELECTRICITY"))
			Player.buffImmune[BuffID.Electrified] = true;
	}

	public override void PostUpdateEquips()
	{
		// Terraria reads this flag on its next input update. Equipment has now published Confused immunity.
		if (!Has("CONFUSION") || Player.buffImmune[BuffID.Confused]) return;
		Player.confused = true;
		if (Player == Main.LocalPlayer && !NativeStatusSidebar.Shows(Player, "CONFUSION"))
			Player.AddBuff(BuffID.Confused, 2, quiet: true);
	}

	/// <summary>The effects without a Terraria buff of their own, shown together as one buff.</summary>
	public static readonly string[] Shown = {
		"PROTECTION_ALL", "PROTECTION_FIRE", "PROTECTION_EXPLOSION", "PROTECTION_MELEE", "PROTECTION_ELECTRICITY",
		"PROTECTION_FREEZE", "PROTECTION_PROJECTILE", "PROTECTION_DURING_TELEPORT", "WEAKNESS", "MOVEMENT_FASTER",
		"MOVEMENT_FASTER_2X", "MOVEMENT_SLOWER", "MOVEMENT_SLOWER_2X", "FASTER_LEVITATION", "TELEPORTATION", "UNSTABLE_TELEPORTATION", "WORM_ATTRACTOR",
		"WORM_DETRACTOR", "REGENERATION", "BERSERK", "BLINDNESS",
	};

	// ---- max_hp: a script's write changes the character's max life until death or leaving the world

	/// <summary>Terraria max life added to the character by a Noita script's max_hp (0 none).</summary>
	public int MaxLifeDelta { get; private set; }

	/// <summary>
	/// A script set max_hp to <paramref name="noitaMaxHp"/> (Noita hp; 25 Terraria life each): the character's max life
	/// becomes that, from what it is without the script's change, and life stays within it.
	/// </summary>
	public void SetMaxHp(float noitaMaxHp)
	{
		var vitality = Player.GetModPlayer<Perks.LitePerkVitality>();
		if (vitality.GlassCannonCapActive) {
			int unscriptedBase = vitality.UnscriptedBaseMaxLife(MaxLifeDelta);
			(int appliedMax, MaxLifeDelta) = Core.Perks.PerkVitalityRules.ResolveScriptMaxLifeDeltaWhileGlassCannon(
				noitaMaxHp, unscriptedBase, MaxLifeDelta, Player.statLifeMax2);
			vitality.SyncScriptClampedMax(unscriptedBase, MaxLifeDelta, appliedMax);
			Player.statLifeMax2 = appliedMax;
			if (Player.statLife > appliedMax)
				Player.statLife = appliedMax;
			return;
		}
		int target = Math.Max(1, (int)Math.Round(noitaMaxHp * 25));
		MaxLifeDelta = target - (Player.statLifeMax2 - MaxLifeDelta);
		Player.statLifeMax2 = target;
		if (Player.statLife > target)
			Player.statLife = target;
	}

	public override void ModifyMaxStats(out StatModifier health, out StatModifier mana)
	{
		health = StatModifier.Default;
		mana = StatModifier.Default;
		health.Base += MaxLifeDelta;
	}

	public override void OnRespawn()
	{
		Clear();
		if (Main.netMode != NetmodeID.MultiplayerClient)
			NativeStatuses.ClearDeadPlayer(Player, forceReset: true);
		TWorld.Instance?.InvalidateHostActorRegistration();
	}

	public override void OnEnterWorld() { Clear(); TWorld.Instance?.InvalidateHostActorRegistration(); }

	/// <summary>Drops the effects and the script's max life change (death, entering a world, a test's reset).</summary>
	public void Clear(bool clearFlash = true)
	{
		if (clearFlash) {
			lock (_flashLock)
				_flash = new();
		}
		_until.Clear();
		_teleportRules.Clear();
		_teleports.Clear();
		_server.Clear();
		ClearDrinkTransitions();
		_serverTaken = null;
		_serverFireHud = null;
		_blindnessUntil = _blindnessLoggedAt = null;
		_remoteBlindness = default;
		_remoteDirectStatuses = null;
		_ownerHudPeer = null;
		_ownerHudLife = null;
		MaxLifeDelta = 0;
	}
}

/// <summary>The Noita effects on the character without a Terraria buff of their own (protections, weakness, speed, teleportation, worm lures), listed.</summary>
public sealed class NoitaEffectsBuff : NoitaGift
{
	protected override string NoitaIcon => "data/ui_gfx/status_indicators/protection_all.png";

	internal static void Refresh(Player player)
	{
		if (player.dead) return;
		var effects = player.GetModPlayer<NoitaEffectsPlayer>();
		int type = ModContent.BuffType<NoitaEffectsBuff>();
		bool separate = false;
		foreach (string effect in NoitaEffectsPlayer.Shown) {
			if (!effects.Has(effect)) continue;
			if (SeparateStain(player, effect)) {
				separate = true;
				continue;
			}
			player.AddBuff(type, 2, quiet: true);
			return;
		}
		if (separate && player.FindBuffIndex(type) is >= 0 and var slot)
			player.DelBuff(slot);
	}

	private static bool Shows(NoitaEffectsPlayer effects, string effect) => effects.Has(effect) && !SeparateStain(effects.Player, effect);

	private static bool SeparateStain(Player player, string effect) => effect switch {
		"MOVEMENT_FASTER_2X" => player.HasBuff(ModContent.BuffType<NativeMovementStatusBuff>()),
		"FASTER_LEVITATION" => player.HasBuff(ModContent.BuffType<NativeLevitationStatusBuff>()),
		"REGENERATION" => StainToolbar.ShowsIndependent(player, "HP_REGENERATION"),
		_ => StainToolbar.ShowsIndependent(player, effect),
	};

	public override void ModifyBuffText(ref string buffName, ref string tip, ref int rare)
	{
		var effects = Main.LocalPlayer.GetModPlayer<NoitaEffectsPlayer>();
		var names = new List<string>();
		foreach (string e in NoitaEffectsPlayer.Shown)
			if (Shows(effects, e))
				names.Add(Name(e));
		tip = string.Join("\n", names);
	}

	/// <summary>An effect's name in Noita's text: its status's (PROTECTION_ALL, WEAKNESS), else its perk's (the protections).</summary>
	private static new string Name(string effect)
	{
		if (effect == BlindnessVisualState.Effect) return NoitaRuntime.T("$status_blindness");
		if (NoitaRuntime.Statuses?[effect == "REGENERATION" ? "HP_REGENERATION" : effect] is { UiName.Length: > 0 } s)
			return NoitaRuntime.T(s.UiName);
		string perk = "$perk_" + effect.ToLowerInvariant();
		string name = NoitaRuntime.T(perk);
		return name == perk ? effect : name;
	}
}

/// <summary>
/// The Noita game effects on an NPC that its own movement carries out (<see cref="Core.Entities.EffectMotion"/>): from a
/// status or an effect hit, for a number of frames, and from the effect entities on its runtime entity. A reused NPC slot
/// starts without them.
/// </summary>
public sealed class NoitaEffectsNPC : GlobalNPC
{
	private const int InvisibilityRevealFrames = 60; // GAMEEFFECT_INVISIBILITY_SHOT_COOLDOWN_FRAMES / 5
	private readonly Dictionary<string, uint> _until = new();
	private long _invisibleHolderFrame = -1;
	private long _directRevealFrame = -InvisibilityRevealFrames;
	private bool _directHiddenOnRevealFrame;

	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);

	private readonly Dictionary<string, EffectTeleport.Rule> _teleportRules = new();
	private readonly Dictionary<string, EffectTeleport> _teleports = new();

	public void Apply(string effect, int frames, EffectTeleport.Rule? teleport = null)
	{
		uint frame = Main.GameUpdateCount;
		uint until = frame + (uint)Math.Max(1, frames);
		if (!_until.TryGetValue(effect, out uint now) || now < until) {
			if (effect == "INVISIBILITY" && now <= frame)
				_directRevealFrame = -InvisibilityRevealFrames;
			_until[effect] = until;
		}
		if (teleport is { } rule)
			_teleportRules[effect] = rule;
	}

	internal bool ForgetEffect(string effect)
	{
		if (string.IsNullOrEmpty(effect))
			return false;
		_teleportRules.Remove(effect);
		_teleports.Remove(effect);
		return _until.Remove(effect);
	}

	internal void PublishInvisibleHolder() => _invisibleHolderFrame = Main.GameUpdateCount;

	private bool DirectCanHide(long frame) => frame == _directRevealFrame
		? _directHiddenOnRevealFrame : frame - _directRevealFrame >= InvisibilityRevealFrames;

	internal bool IsSpriteInvisible(NpcProxy proxy)
	{
		long frame = Main.GameUpdateCount;
		return (_invisibleHolderFrame == frame || DirectCanHide(frame) && Has(null, "INVISIBILITY")) &&
			!Cells.Stains.RevealsInvisibleSprite(proxy);
	}

	// Native messages reach existing effect holders on the actual actor's tree, not its projectiles.
	internal static void RevealSprite(NoitaEntity entity)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || entity is not NpcProxy { Alive: true, Dying: false } npc ||
			npc.Npc.ModNPC is not (global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature))
			return;

		var effects = npc.Npc.GetGlobalNPC<NoitaEffectsNPC>();
		if (effects.Has(null, "INVISIBILITY")) {
			long frame = Main.GameUpdateCount;
			effects._directHiddenOnRevealFrame = effects.DirectCanHide(frame);
			effects._directRevealFrame = frame;
		}
		foreach (var effect in Core.Physics.CreatureAllegiance.Effects(npc))
			if (effect is GameEffectBehaviour holder && holder.S("effect") == "INVISIBILITY" && holder.I("frames", -1) != 0)
				holder.InvisibilityCooldown = InvisibilityRevealFrames;
	}

	/// <summary>The effect is on the NPC: from a status or hit, or a GameEffectComponent on <paramref name="proxy"/>.</summary>
	public bool Has(NoitaEntity proxy, string effect) =>
		_until.TryGetValue(effect, out uint until) && until > Main.GameUpdateCount || Electric.HasEffect(proxy, effect);

	/// <summary>What the NPC's walking and flying speeds are multiplied by.</summary>
	public float SpeedFactor(NoitaEntity proxy) => Core.Entities.EffectMotion.SpeedFactor(e => Has(proxy, e));

	public float Taken(NoitaEntity proxy, string type) => DamageModelRules.EffectMultiplier(type, (Status: this, Target: proxy),
		static (owner, effect) => owner.Status.Has(owner.Target, effect)) * EnemyPerkEffects.TakenMultiplier(proxy, type);

	/// <summary>
	/// The effects an NPC keeps here besides the movement ones: BLOODY puts its fire out, the teleportations move it, the
	/// worm attractor and detractor draw and keep off worms (<see cref="Core.Entities.WormLures"/>).
	/// </summary>
	public static bool Kept(string effect) =>
		effect is "BLOODY" or "CHARM" or "BERSERK" or "JARATE" or "ALLERGY_RADIOACTIVE" or "PROTECTION_RADIOACTIVITY" or "WORM_ATTRACTOR" or "WORM_DETRACTOR" || Array.IndexOf(DamageModelRules.Effects, effect) >= 0 || Array.IndexOf(Core.Entities.EffectMotion.Effects, effect) >= 0 ||
		Array.IndexOf(EffectTeleport.Effects, effect) >= 0;

	/// <summary>
	/// The NPC an effect on <paramref name="npc"/> is kept on: a teleportation on a segment of a Terraria worm goes to its
	/// head (the body follows the head), anything else stays.
	/// </summary>
	public static NPC Holder(NPC npc, string effect) =>
		npc.realLife >= 0 && npc.realLife != npc.whoAmI && Main.npc[npc.realLife] is { active: true } head && Array.IndexOf(EffectTeleport.Effects, effect) >= 0
			? head : npc;

	/// <summary>
	/// BLOODY puts the NPC's fire out; the teleportations (<see cref="EffectTeleport"/>) move it, where the world is run,
	/// to a free spot with no character within 100 Noita px, keeping its velocity. A physics creature's position is its
	/// rigid bodies' and is not moved (one-time diagnostic), nor is a polymorphed character's shape, which follows its
	/// character.
	/// </summary>
	public override void PostAI(NPC npc)
	{
		if (_until.Count == 0 || TWorld.IsTargetProxy(npc))
			return;
		if (Has(null, "BLOODY"))
			PutOut(npc.FindBuffIndex, npc.DelBuff);
		if (Main.netMode != NetmodeID.MultiplayerClient && npc.ModNPC is not (global::NoitaWorld.Content.Creatures.PhysicsCreature or
				global::NoitaWorld.Content.Creatures.NoitaCreature { PuppetOf: >= 0 }) &&
			!HostBossClassifier.IsTeleportBlocked(npc, TWorld.Instance?.NpcEntityIfAny(npc)?.HasTag("teleportable_NOT") == true))
			EffectTeleports.Tick(_teleports, _teleportRules, e => Has(null, e), (effect, rule) => Teleport(npc, rule));
	}

	private static bool Teleport(NPC npc, EffectTeleport.Rule rule)
	{
		float px = NoitaScale.Px, near = EffectTeleport.NearPlayer * px;
		Vector2 from = npc.Center / px;
		if (EffectTeleport.Target(from.X, from.Y, rule, null, 0, EffectTeleports.U,
			(x, y) => EffectTeleports.Clear(x, y, npc.width, npc.height) &&
				!Main.player.Any(p => p.active && !p.dead && Vector2.Distance(p.Center, new Vector2(x, y) * px) < near)) is not var (tx, ty))
			return false;
		npc.Center = new Vector2(tx, ty) * px;
		npc.netUpdate = true;
		EffectTeleports.Marks(from, new Vector2(tx, ty));
		NativeAudioSystem.TryPlay("data/audio/Desktop/misc.bank", "game_effect/teleport/tick", tx, ty, null);
		return true;
	}

	/// <summary>Takes away Terraria's burning debuffs (Noita's DamageModel fire frames set to 0).</summary>
	public static void PutOut(Func<int, int> find, Action<int> remove)
	{
		foreach (int b in new[] { BuffID.OnFire, BuffID.OnFire3, BuffID.Burning })
			if (find(b) is var i and >= 0)
				remove(i);
	}
}

/// <summary>What the teleportations of characters and NPCs share (<see cref="EffectTeleport"/>).</summary>
internal static class EffectTeleports
{
	public static int Rand15() => Main.rand.Next(32768);

	public static float U() => Rand15() / 32767f;

	/// <summary>Teleports so far (tests read it).</summary>
	public static int Count;

	/// <summary>
	/// One frame of the teleportations on an entity: each effect on it keeps a counter from the frame it started (with the
	/// fields its GameEffectComponent gave, the game's defaults else) and is dropped when it ends; a due one tries
	/// <paramref name="go"/>.
	/// </summary>
	public static void Tick(Dictionary<string, EffectTeleport> live, Dictionary<string, EffectTeleport.Rule> rules, Func<string, bool> has,
		Func<string, EffectTeleport.Rule, bool> go)
	{
		foreach (string effect in EffectTeleport.Effects) {
			if (!has(effect)) {
				live.Remove(effect);
				rules.Remove(effect);
				continue;
			}
			bool known = rules.TryGetValue(effect, out var rule);
			if (!live.TryGetValue(effect, out EffectTeleport t))
				live[effect] = t = new EffectTeleport(known ? rule : EffectTeleport.Rule.Default);
			else if (known)
				t.Rules = rule;
			if (t.Due(Rand15) && go(effect, t.Rules))
				Record(t);
		}
	}

	internal static void Record(EffectTeleport teleport)
	{
		teleport.Done();
		Count++;
		Noted();
	}

	private static bool _noted;

	/// <summary>Where the teleportations work otherwise than in Noita, said once a session.</summary>
	private static void Noted()
	{
		if (_noted)
			return;
		_noted = true;
		NoitaWorldMod.Instance?.Logger.Info("EffectTeleport: a teleport's spot does not avoid placed pixel scenes, the world stands for Noita's loaded chunks, " +
			"projected effects share a counter by kind, and physics creatures (rigid bodies) are not " +
			"teleported.");
	}

	/// <summary>
	/// A body <paramref name="width"/> x <paramref name="height"/> (world px) centred on Noita point (x, y) stands well inside
	/// the world with its box 2 Noita px larger clear of solid tiles and of Noita's solid ground: solid and powder matter,
	/// rigid bodies (Noita rejects any cell of the solid platform type there).
	/// </summary>
	public static bool Clear(float x, float y, int width, int height)
	{
		float px = NoitaScale.Px, pad = 2 * px;
		var pos = new Vector2(x * px - width / 2f - pad, y * px - height / 2f - pad);
		int w = (int)(width + 2 * pad), h = (int)(height + 2 * pad);
		if (pos.X < 42 * 16 || pos.Y < 42 * 16 || pos.X + w > (Main.maxTilesX - 42) * 16 || pos.Y + h > (Main.maxTilesY - 42) * 16)
			return false;
		if (Collision.SolidCollision(pos, w, h))
			return false;
		if (global::NoitaWorld.Content.Cells.MatterSystem.World is not { } cw)
			return true;
		int x0 = (int)MathF.Floor(pos.X / px), y0 = (int)MathF.Floor(pos.Y / px);
		int x1 = (int)MathF.Ceiling((pos.X + w) / px), y1 = (int)MathF.Ceiling((pos.Y + h) / px);
		for (int cy = y0; cy < y1; cy++)
			for (int cx = x0; cx < x1; cx++)
				if (cw.BlocksAt(cx, cy) || cw.GetChunk(cx >> CellChunk.Bits, cy >> CellChunk.Bits) is { } c && c.IsSolidAt(cx & CellChunk.Mask, cy & CellChunk.Mask))
					return false;
		return true;
	}

	/// <summary>Noita's particles where a teleport left and where it arrived (Noita px).</summary>
	public static void Marks(Vector2 from, Vector2 to)
	{
		if (TWorld.Instance is not { } w)
			return;
		w.Load("data/entities/particles/teleportation_source.xml", from.X, from.Y);
		w.Load("data/entities/particles/teleportation_target.xml", to.X, to.Y);
	}
}

/// <summary>
/// FASTER_LEVITATION on flight (Noita levitation maps to Terraria flight): with wings the character climbs
/// 1.75 times as fast and as high a top speed, as Noita's fly_speed_max_up (<see cref="Core.Entities.EffectMotion.FasterLevitation"/>).
/// </summary>
public sealed class NoitaEffectsWings : GlobalItem
{
	public override bool AppliesToEntity(Item entity, bool lateInstantiation) => entity.wingSlot > 0;

	public override void VerticalWingSpeeds(Item item, Player player, ref float ascentWhenFalling, ref float ascentWhenRising,
		ref float maxCanAscendMultiplier, ref float maxAscentMultiplier, ref float constantAscend)
	{
		if (!player.GetModPlayer<NoitaEffectsPlayer>().Has("FASTER_LEVITATION"))
			return;
		float f = Core.Entities.EffectMotion.FasterLevitation;
		ascentWhenFalling *= f;
		ascentWhenRising *= f;
		constantAscend *= f;
		maxAscentMultiplier *= f;
	}
}
