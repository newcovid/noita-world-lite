using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.UI;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed class LitePerkDiet : ModPlayer
{
	private const string FoodClockBottle = "data/entities/items/pickup/potion_porridge.xml";
	private const string MoldBottle = "data/entities/items/pickup/potion_slime.xml";
	private const string VomitRatsBottle = "data/entities/items/pickup/potion_vomit.xml";
	private const string Potion = "data/entities/items/pickup/potion.xml";
	private const string PotionGiftPoof = "data/entities/particles/poof_white_appear.xml";
	internal const string FoodClockGiftSource = "noita food clock gift";
	internal const string MoldGiftSource = "noita mold gift", VomitRatsGiftSource = "noita vomit rats gift";
	private static readonly HashSet<string> MissingGiftRecipes = new(StringComparer.Ordinal);
	private const byte MoldPotion = 1, VomitRatsPotion = 2;
	internal const int Capacity = PerkSatietyState.Capacity;
	private const uint WarningWindow = 8;
	private int _food, _remoteFood, _next;
	private int? _groundScanSamples;
	private bool _foodClockGranted, _sentSatietyVisible;
	private byte _matterPotionGifts;
	private uint? _foodClockStart;
	private int _loadedDigest, _remoteDigestTicks;
	private uint _remoteDigestAt;
	private Guid _worldIdentity;
	private NetworkPeer _foodClockPeer;
	private object _foodClockLife;
	private bool _satietyClock;
	private bool _satietyResetPending;
	private bool _deadResetDone;
	private bool _alignFoodOnAlive;
	private uint? _digestStarted;
	private int _digestDuration;
	private bool _stomachWasReplaced;
	private SatietyHints _satietyHints;
	private uint _satietyHintsAt;
	private uint _warningStarted;
	private int _warningDraws;
	private IngestionDose _drunk, _poison, _foodPoison, _heat, _cold;
	private double _mammi;
	private ushort _remoteMammi;
	private NoitaEntity _heatHolder, _coldHolder;
	private IngestionOpticalStatus _nightVision, _trip;
	private IngestedMaterialEffects _materials;
	private IngestionDose[] _polymorphDoses;
	private List<MaterialIngestionHud> _polymorphCues;
	private uint _polymorphCueAt;
	private bool _polymorphCueDrawn;
	private uint? _coldPolymorphSipAt;
	private uint? _foodPoisonActiveAt;
	private IngestionDrunkBubbles _drunkBubbles;
	private IngestionDose _remoteDrunk, _remotePoison, _remoteFoodPoison, _remoteHeat, _remoteCold;
	private IngestionDose _remoteNightVision, _remoteTrip;
	private IngestionDose[] _remoteMaterials;
	private IngestionDose _remoteKillRecharge;
	private uint _remoteOptics;
	private const int EatLease = 30;
	private ulong _eatUntil, _nextEatIntent;
	private bool _localEat;
	private NetworkPeer _drunkPeer;
	private object _drunkLife;

	private bool Has(string id) => Player.GetModPlayer<LitePerkPlayer>().Has(id);
	private bool PoisonAllowed => !Has("IRON_STOMACH") && !Player.GetModPlayer<LitePerkPlayer>().PreventsStatus("POISON");
	private bool FoodPoisonProtected => Has("VAMPIRISM") ||
		Player.GetModPlayer<NoitaEffectsPlayer>().Has("PROTECTION_FOOD_POISONING");
	private bool FoodPoisonAllowed => !Has("IRON_STOMACH") && !FoodPoisonProtected;
	internal int Satiety => Main.netMode == NetmodeID.MultiplayerClient
		? SatietyReplicaReady ? _remoteFood : 0
		: _food;
	internal int SatietyPercent => PerkSatietyState.Percent(Satiety);
	private SatietyHints CurrentHints => _satietyHints.Age(unchecked(Main.GameUpdateCount - _satietyHintsAt));
	private bool SatietyReplicaReady => Player == Main.LocalPlayer && NetworkSession.Ready && _foodClockPeer == NetworkSession.Client &&
		ReferenceEquals(Player.GetModPlayer<MatterContactPlayer>().Life, _foodClockLife);
	internal SatietyHints OverfullWarnings
	{
		get {
			SatietyHints hints = CurrentHints;
			return hints != default && Player.active && !Player.dead && !Player.ghost && !Has("IRON_STOMACH") &&
				(Main.netMode != NetmodeID.MultiplayerClient || SatietyReplicaReady) ? hints : default;
		}
	}

	public override void PostUpdateEquips()
	{
		if (Has("VAMPIRISM")) {
			Player.statLifeMax2 = Math.Max(1, (Player.statLifeMax2 * 3 + 3) / 4);
			Player.statLife = Math.Min(Player.statLife, Player.statLifeMax2);
		}
		bool foodClock = Has("FOOD_CLOCK"), mold = Has("MOLD"), vomitRats = Has("VOMIT_RATS");
		if (!foodClock && !mold && !vomitRats) return;
		if (Authority.Write()) {
			LoadHost();
			if (foodClock && !_foodClockGranted && DropPerkPotion(FoodClockBottle, FoodClockGiftSource)) {
				SatietySave granted = CurrentSave.GrantFoodClock();
				_food = granted.Food;
				_foodClockGranted = granted.FoodClockGranted;
				StoreHost();
			}
			if (mold) GrantMatterPotion(MoldPotion, MoldBottle, MoldGiftSource);
			if (vomitRats) GrantMatterPotion(VomitRatsPotion, VomitRatsBottle, VomitRatsGiftSource);
		}
		if (foodClock) Player.GetDamage(DamageClass.Generic) += Math.Max(0f, Math.Min(Satiety, Capacity) / (float)Capacity - 0.6f);
	}

	private void GrantMatterPotion(byte gift, string file, string source)
	{
		if ((_matterPotionGifts & gift) != 0 || !DropPerkPotion(file, source)) return;
		_matterPotionGifts |= gift;
		StoreHost();
	}

	private bool DropPerkPotion(string file, string source)
	{
		if (Main.netMode == NetmodeID.Server && _worldIdentity == Guid.Empty || !Ledger.HasRoomForDrops(1)) return false;
		int type = NoitaThing.TypeFor(Potion);
		string material = NoitaRuntime.Factory?.Xml.Load(file)?.Components.FirstOrDefault(component =>
			component.Type == "VariableStorageComponent" && component.Attr("name") == "potion_material")?.Attr("value_string");
		if (type == 0 || string.IsNullOrEmpty(material) || NoitaRuntime.Materials?[material] == null ||
			new Item(type) is not { ModItem: NoitaThing { Info.PotionCapacity: > 0 } bottle } gift) {
			if (MissingGiftRecipes.Add(file)) NoitaWorldMod.Instance.Logger.Warn($"Cannot resolve the original perk potion gift from {file}.");
			return false;
		}

		bottle.Contents[material] = bottle.Info.PotionCapacity;
		Ledger.Spawn(source, new EntitySource_Misc(source), Player.Bottom,
			NoitaPersistence.MarkLoot(gift), Player.whoAmI, still: true);
		if (TWorld.Instance is { } world) {
			Vector2 pos = NoitaScale.FromWorld(Player.Bottom);
			world.Spawn(PotionGiftPoof, pos.X, pos.Y);
		}
		return true;
	}

	public override void PostUpdate()
	{
		if (_warningDraws > 0 && !Main.dedServ && !StainToolbar.TryLayout(Player, out _, out _) && !NativeStatusSidebar.CanDraw(Player))
			_warningDraws = 0;
		if (Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI == Main.myPlayer)
			SyncEatRequest(Player.active && !Player.dead && !Player.ghost && LocalEatRequested());
		if (!Authority.Write()) return;
		if (Player.dead) {
			ClearFoodClock();
			return;
		}
		bool ingestion = _drunkBubbles != null || _poison != default || _foodPoison != default || _trip != null;
		LoadHost();
		int previousFood = _food;
		if (ingestion && (Main.netMode != NetmodeID.Server || NetworkPerkActions.CharacterId(Player) != Guid.Empty) &&
			TWorld.Instance is { } world) {
			if (_drunkBubbles != null && !_drunkBubbles.Update(world, Player, _drunk, Main.GameUpdateCount))
				_drunkBubbles = null;
			UpdatePoison(world, Main.GameUpdateCount);
		}
		bool foodClock = Has("FOOD_CLOCK");
		if (_alignFoodOnAlive) {
			_deadResetDone = false;
			_alignFoodOnAlive = false;
			int expectedFood = foodClock ? PerkSatietyState.FoodClockStart : 0;
			if (_food != expectedFood) {
				_food = expectedFood;
				_satietyResetPending = Main.netMode == NetmodeID.Server;
			}
		}
		if (_next > 0) _next--;
		uint tick = Main.GameUpdateCount;
		bool replaced = PlayerPolymorph.ShapeOf(Player) >= 0;
		bool restored = _stomachWasReplaced && !replaced;
		_stomachWasReplaced = replaced;
		// The original stomach stays with the dormant player while the replacement actor is active.
		if (replaced) {
			if (_digestStarted is { } paused) _digestStarted = unchecked(paused + 1);
		}
		else {
			_food = PerkSatietyState.Digest(_food, tick, _digestStarted, _digestDuration, foodClock);
			if (_digestStarted is { } started && unchecked(tick - started) > (uint)_digestDuration) StartDigest(0);
		}
		RefreshSatietyHints();
		bool periodic = tick % 60 == 0;
		if (foodClock) _foodClockStart ??= tick;
		else _foodClockStart = null;
		bool foodPulse = _foodClockStart is { } startedFood && unchecked(tick - startedFood) is > 0 and var age && age % 60 == 0;
		bool warning = foodPulse && PerkSatietyState.Warns(_food);
		if (foodPulse) {
			if (_food < Capacity / 4 && TWorld.Instance is { } runtime) {
				var wearer = runtime.PlayerEntity(Player);
				double hunger = NativeDamage.MaxHp(wearer) / 140;
				if (NativeDamage.Hp(wearer) > hunger) NativeDamage.ApplyHunger(wearer, hunger);
			}
			if (warning && Main.netMode == NetmodeID.SinglePlayer) StartWarning();
		}
		bool visible = _food > 0 || _satietyHints != default;
		NetworkPeer peer = FoodClockPeer();
		bool tierChanged = PerkSatietyState.IconIndex(previousFood) != PerkSatietyState.IconIndex(_food);
		if (peer != null && !_coldPolymorphSipAt.HasValue && (peer != _foodClockPeer || visible != _sentSatietyVisible || _satietyResetPending ||
			visible && (periodic || foodPulse || restored || foodClock != _satietyClock || tierChanged))) {
			SyncSatiety(peer, foodClock, warning);
			_satietyResetPending = false;
		}
		if (previousFood != _food || _digestStarted.HasValue) StoreHost();
		if (!replaced && Player.active && !Player.ghost && !PlayerCessation.IsAbsent(Player) && TWorld.Instance is { } host)
			AdvanceGroundScan(host);
		EatAtFeet();
	}

	private void AdvanceGroundScan(TWorld world)
	{
		// The native pass samples the installed player's eating rectangle before checking for swallowing. Keep the shared
		// random phase even when the player stands still or the room is dry.
		int samples = _groundScanSamples ??= GroundScanSamples(world);
		for (int i = 0; i < samples; i++)
			world.RollEngine15();
	}

	private static int GroundScanSamples(TWorld world)
	{
		var scan = world.Factory.Xml.Load("data/entities/player_base.xml")?.Components.Find(c => c.Type == "PlatformShooterPlayerComponent");
		if (scan == null) return 0;

		int width = Edge("max.x") - Edge("min.x") + 1;
		int height = Edge("max.y") - Edge("min.y") + 1;
		return width > 0 && height > 0 ? checked(width * height) : 0;

		int Edge(string axis) => int.TryParse(scan.Attr("eating_area_" + axis), out int bound) ? bound : 0;
	}

	internal double DrunkDose => _drunk.At(Main.GameUpdateCount);
	internal int DrunkHudFrames => (int)Math.Min(int.MaxValue, Math.Ceiling(DrunkDose * 60));
	internal IngestionCause DrunkCause => _drunk.CauseAt(Main.GameUpdateCount);
	internal double PoisonDose => _poison.At(Main.GameUpdateCount);
	internal double FoodPoisonDose => _foodPoison.At(Main.GameUpdateCount);
	internal double HeatDose => _heat.At(Main.GameUpdateCount);
	internal double ColdDose => _cold.At(Main.GameUpdateCount);
	internal double MammiDose => _mammi;
	internal ushort HudMammi => Main.netMode == NetmodeID.SinglePlayer
		? MammiMaterial : HudReplicaReady ? _remoteMammi : (ushort)0;
	private ushort MammiMaterial => _mammi > 0 && (Main.netMode != NetmodeID.Server ||
		_worldIdentity != Guid.Empty && _worldIdentity == NetworkPerkActions.CharacterId(Player)) ? Matter.Id("mammi") : (ushort)0;
	internal IngestionHud PoisonHud => PoisonAllowed ? IngestionHud.Sample(_poison, Main.GameUpdateCount) : default;
	internal IngestionHud FoodPoisonHud => FoodPoisonVisible(Main.GameUpdateCount) ? IngestionHud.Sample(_foodPoison, Main.GameUpdateCount) : default;
	internal IngestionHudSet IngestionHudSamples
	{
		get {
			uint tick = Main.GameUpdateCount;
			return new(PoisonHud, FoodPoisonHud, IngestionHud.Sample(ThermalHud(_heat, _heatHolder, tick), tick),
				IngestionHud.Sample(ThermalHud(_cold, _coldHolder, tick), tick),
				IngestionHud.Sample(_nightVision?.Hud ?? default, tick), IngestionHud.Sample(_trip?.Hud ?? default, tick),
				LocalOptics(tick), IngestedMaterialEffects.Sample(_materials, tick, Player.GetModPlayer<LitePerkWandRecovery>().ManaRecoveryFrames,
					_polymorphCueAt == tick ? _polymorphCues : null, MammiMaterial));
		}
	}

	internal double HudDrunkDose() => HudDrunkState().At(Main.GameUpdateCount);
	internal IngestionCause HudDrunkCause() => HudDrunkState().CauseAt(Main.GameUpdateCount);
	internal double HudPoisonDose() => HudPoisonState().At(Main.GameUpdateCount);
	internal IngestionCause HudPoisonCause() => HudPoisonState().CauseAt(Main.GameUpdateCount);
	internal double HudFoodPoisonDose() => HudFoodPoisonState().At(Main.GameUpdateCount);
	internal IngestionCause HudFoodPoisonCause() => HudFoodPoisonState().CauseAt(Main.GameUpdateCount);
	internal double HudHeatDose() => HudThermal(_heat, _heatHolder, _remoteHeat).At(Main.GameUpdateCount);
	internal double HudColdDose() => HudThermal(_cold, _coldHolder, _remoteCold).At(Main.GameUpdateCount);
	internal IngestionCause HudHeatCause() => HudThermal(_heat, _heatHolder, _remoteHeat).CauseAt(Main.GameUpdateCount);
	internal IngestionCause HudColdCause() => HudThermal(_cold, _coldHolder, _remoteCold).CauseAt(Main.GameUpdateCount);
	internal double NightVisionDose => _nightVision?.Dose(Main.GameUpdateCount) ?? 0;
	internal double TripDose => _trip?.Dose(Main.GameUpdateCount) ?? 0;
	internal double HudNightVisionDose() => HudOptics(_nightVision, _remoteNightVision).At(Main.GameUpdateCount);
	internal double HudTripDose() => HudOptics(_trip, _remoteTrip).At(Main.GameUpdateCount);
	internal IngestionCause HudNightVisionCause() => HudOptics(_nightVision, _remoteNightVision).CauseAt(Main.GameUpdateCount);
	internal IngestionCause HudTripCause() => HudOptics(_trip, _remoteTrip).CauseAt(Main.GameUpdateCount);

	private IngestionDose HudOptics(IngestionOpticalStatus local, IngestionDose remote) =>
		HudDose(local?.Hud ?? default, remote);

	private uint LocalOptics(uint tick) => (_nightVision?.Profiles(tick) ?? 0) | (_trip?.Profiles(tick) ?? 0);

	internal uint OpticalIngestionProfiles() => Main.netMode == NetmodeID.SinglePlayer ? LocalOptics(Main.GameUpdateCount)
		: HudReplicaReady ? _remoteOptics : 0;

	internal void TrackOpticalStain(string status) => OpticalStatus(status);
	internal void TrackSharedMaterialStain() => _materials ??= new();

	private IngestionOpticalStatus OpticalStatus(string status) => status == IngestionDose.NightVision
		? _nightVision ??= new(status) : _trip ??= new(status);

	private IngestionDose HudThermal(IngestionDose local, NoitaEntity holder, IngestionDose remote) =>
		Has("IRON_STOMACH") ? default : HudDose(ThermalHud(local, holder, Main.GameUpdateCount), remote);

	private IngestionDose ThermalHud(IngestionDose dose, NoitaEntity holder, uint tick)
		=> Has("IRON_STOMACH") ? default : IngestionEffectHolder.Hud(dose, holder, tick);

	internal double MaterialIngestionDose(string id) => MaterialIngestionHud.KindOf(id) is >= 0 and var kind
		? _materials?.Dose(kind).At(Main.GameUpdateCount) ?? 0 : 0;

	internal IngestionDose HudMaterialIngestion(string id) => MaterialIngestionHud.KindOf(id) is >= 0 and var kind
		? HudDose(_materials?.Hud(kind, Main.GameUpdateCount) ?? default, _remoteMaterials?[kind] ?? default) : default;

	internal IReadOnlyList<MaterialIngestionHud> HudPolymorphCues => Player == Main.LocalPlayer && !_polymorphCueDrawn &&
		(Main.netMode == NetmodeID.SinglePlayer || HudReplicaReady) && unchecked(Main.GameUpdateCount - _polymorphCueAt) <= 1 ? _polymorphCues : null;
	internal bool ColdPolymorphStomachWaiting => _coldPolymorphSipAt == Main.GameUpdateCount;

	internal void DrawnPolymorphCue() => _polymorphCueDrawn = true;

	private void AddPolymorphCue(MaterialIngestionHud cue, uint tick)
	{
		_polymorphCues ??= new((int)PolymorphStainKind.Unstable);
		if (_polymorphCueAt != tick) _polymorphCues.Clear();
		int existing = _polymorphCues.FindIndex(row => row.Kind == cue.Kind);
		if (existing >= 0) _polymorphCues[existing] = cue;
		else _polymorphCues.Add(cue);
		_polymorphCueAt = tick;
		_polymorphCueDrawn = false;
	}

	internal bool HasMaterialIngestionEffect(string id) => MaterialIngestionHud.KindOf(id) is >= 0 and var kind &&
		(Authority.IsOwner ? _materials?.Active(kind) == true :
			HudReplicaReady && (_remoteMaterials?[kind].At(Main.GameUpdateCount) ?? 0) > 0);

	internal (int Frames, int Gap) ManaIngestionRecharge() =>
		_materials?.Recharge(MaterialIngestionHud.KindOf("MANA_REGENERATION"), Main.GameUpdateCount) ?? default;

	internal double HudKillRecharge()
	{
		uint tick = Main.GameUpdateCount;
		return HudDose(new(Player.GetModPlayer<LitePerkWandRecovery>().ManaRecoveryFrames / 60.0, tick), _remoteKillRecharge).At(tick);
	}

	internal float ThermalSpeed()
	{
		if (Has("IRON_STOMACH")) return 1;
		bool authoritative = Authority.Write();
		bool heat = authoritative ? _heatHolder?.Alive == true : HudHeatDose() > 0;
		bool cold = authoritative ? _coldHolder?.Alive == true : HudColdDose() > 0;
		return (heat ? IngestionThermal.HeatSpeed : 1) * (cold ? IngestionThermal.ColdSpeed : 1);
	}

	private IngestionDose HudDrunkState() => HudDose(_drunk, _remoteDrunk);
	private IngestionDose HudPoisonState() => HudDose(PoisonAllowed ? _poison : default, _remotePoison);
	private IngestionDose HudFoodPoisonState()
	{
		uint tick = Main.GameUpdateCount;
		IngestionDose remote = _remoteFoodPoison;
		if (NoitaRuntime.Statuses?[IngestionDose.FoodPoison] is { } status && remote.At(tick) < status.MinThreshold * 60 - 2 / 60.0)
			remote = default;
		return HudDose(FoodPoisonVisible(tick) ? _foodPoison : default, remote);
	}

	private bool FoodPoisonVisible(uint tick) => FoodPoisonAllowed && _foodPoisonActiveAt is { } last && unchecked(tick - last) <= 2;

	private bool HudReplicaReady => Player == Main.LocalPlayer && NetworkSession.Ready && _drunkPeer == NetworkSession.Client &&
		ReferenceEquals(Player.GetModPlayer<MatterContactPlayer>().Life, _drunkLife);

	private IngestionDose HudDose(IngestionDose local, IngestionDose remote)
	{
		if (Player.dead || Player.ghost || Player != Main.LocalPlayer) return default;
		if (Main.netMode == NetmodeID.SinglePlayer) return local;
		return HudReplicaReady ? remote : default;
	}

	internal void ReceiveIngestionHud(NetworkPeer peer, object life, CharacterEffects state, double age)
	{
		if (!Player.active || Player.dead || Player.ghost || Player != Main.LocalPlayer || NetworkSession.Client != peer ||
			!NetworkSession.Ready || !ReferenceEquals(Player.GetModPlayer<MatterContactPlayer>().Life, life)) return;
		_drunkPeer = peer;
		_drunkLife = life;
		uint tick = Main.GameUpdateCount;
		_remoteDrunk = new IngestionHud(state.DrunkHudFrames, state.DrunkHudCause).At(tick, age);
		_remotePoison = state.PoisonHud.At(tick, age);
		_remoteFoodPoison = state.FoodPoisonHud.At(tick, age);
		_remoteHeat = state.HeatHud.At(tick, age);
		_remoteCold = state.ColdHud.At(tick, age);
		_remoteNightVision = state.NightVisionHud.At(tick, age);
		_remoteTrip = state.TripHud.At(tick, age);
		if (state.PolymorphSatiety is { } satiety) ApplySatiety(peer, life, satiety, age);
		if (_remoteMaterials != null) Array.Clear(_remoteMaterials);
		_remoteKillRecharge = default;
		_remoteMammi = 0;
		if (state.MaterialIngestion is { } materialRows) {
			_remoteMaterials ??= new IngestionDose[MaterialIngestionHud.KindCount];
			foreach (var row in materialRows)
				if (row.Kind == MaterialIngestionHud.KillRecharge) _remoteKillRecharge = row.Dose.At(tick, age);
				else if (row.Kind == MaterialIngestionHud.Mammi) _remoteMammi = row.Dose.Cause.Material;
				else if (row.Polymorph != PolymorphStainKind.None) AddPolymorphCue(row, tick);
				else _remoteMaterials[row.Kind] = row.Dose.At(tick, age);
		}
		_remoteOptics = state.OpticalIngestion;
	}

	public override void UpdateDead() => HandleDeadReset();

	public override void OnRespawn() => HandleDeadReset();

	private void HandleDeadReset()
	{
		bool hadDigest = _digestStarted.HasValue;
		ClearDietDisplay();
		if (!Authority.Write()) return;
		if (!_deadResetDone) {
			LoadHost();
			int resetFood = Has("FOOD_CLOCK") ? PerkSatietyState.FoodClockStart : 0;
			bool changed = _food != resetFood || hadDigest;
			if (_food != resetFood) {
				_food = resetFood;
				_satietyResetPending = Main.netMode == NetmodeID.Server;
			}
			_deadResetDone = true;
			_alignFoodOnAlive = true;
			if (changed) StoreHost();
		}
	}

	public override void OnEnterWorld()
	{
		_deadResetDone = false;
		_alignFoodOnAlive = false;
		ClearDietDisplay();
		if (Main.netMode == NetmodeID.SinglePlayer) {
			StartDigest(_loadedDigest);
			_loadedDigest = 0;
		}
	}

	private void ClearDietDisplay()
	{
		ClearFoodClock();
		_remoteDrunk = default;
		_remotePoison = _remoteFoodPoison = default;
		_poison = _foodPoison = default;
		_remoteHeat = _remoteCold = _heat = _cold = default;
		_remoteNightVision = _remoteTrip = default;
		_nightVision = _trip = null;
		_materials?.Clear();
		_materials = null;
		_polymorphDoses = null;
		_polymorphCues?.Clear();
		_coldPolymorphSipAt = null;
		_remoteMaterials = null;
		_remoteMammi = 0;
		_remoteKillRecharge = default;
		_remoteOptics = 0;
		IngestionEffectHolder.Stop(ref _heatHolder);
		IngestionEffectHolder.Stop(ref _coldHolder);
		_foodPoisonActiveAt = null;
		if (_localEat && Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI == Main.myPlayer)
			NetworkPerkActions.SendMovement(LitePerkMovement.EatReleased, Player.Center);
		_localEat = false;
		_eatUntil = _nextEatIntent = 0;
		_drunkPeer = null;
		_drunkLife = null;
		_drunkBubbles = null;
		if (_drunk != default) {
			_drunk = default;
			StatusPostEffects.ClearDrink(Player);
		}
	}

	internal void DrinkClickedBottle(int slot, NoitaThing bottle)
	{
		if (!CanDrinkBottle(slot, bottle) || !HeldThingInput.CanMutateBottle(Player, bottle))
			return;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			NetworkPerkActions.BeginBottle(Player, slot, bottle);
			return;
		}
		if (Main.netMode != NetmodeID.SinglePlayer || TWorld.Instance == null || MatterSystem.World == null) return;
		if (PotionDrink.Plan(bottle.Contents, Matter.Id) is not { } drink) {
			PlayEmptyBottle(Player, bottle);
			return;
		}
		var before = bottle.Contents;
		bottle.ReplacePotionContents(drink);
		if (CommitBottle(drink))
			bottle.MarkPotionDrunk(unchecked(Main.GameUpdateCount + 1), before);
	}

	private NetworkPeer FoodClockPeer() => Main.netMode == NetmodeID.Server && _worldIdentity != Guid.Empty &&
		NetworkSession.Peers.GetValueOrDefault(Player.whoAmI) is { Guard.Ready: true } peer &&
		peer.PerkCharacter == _worldIdentity ? peer : null;

	private int DigestTicks => _digestStarted is { } started
		? _digestDuration - (int)Math.Min((uint)_digestDuration, unchecked(Main.GameUpdateCount - started)) : 0;

	private void StartDigest(int frames)
	{
		_digestStarted = frames > 0 ? Main.GameUpdateCount : null;
		_digestDuration = frames;
	}

	private SatietySave CurrentSave => new(_food, DigestTicks, _foodClockGranted, _mammi, _matterPotionGifts);

	private void RefreshSatietyHints()
	{
		_satietyHints = CurrentHints.Refresh(_food);
		_satietyHintsAt = Main.GameUpdateCount;
	}

	private void StartWarning()
	{
		_warningStarted = Main.GameUpdateCount;
		_warningDraws = 2;
	}

	private void ClearFoodClock()
	{
		_foodClockStart = null;
		_foodClockPeer = null;
		_foodClockLife = null;
		_remoteFood = _remoteDigestTicks = 0;
		_satietyClock = _sentSatietyVisible = false;
		_satietyHints = default;
		_digestStarted = null;
		_digestDuration = 0;
		_stomachWasReplaced = false;
		_warningDraws = 0;
	}

	private void SyncSatiety(NetworkPeer peer, bool foodClock, bool warning = false)
	{
		var state = SampleSatiety(foodClock, warning, Environment.TickCount64);
		NoteSentSatiety(peer, state);
		NetworkSession.Send(peer, PacketKind.PerkSatiety, state.Write);
	}

	private PerkSatietyState SampleSatiety(bool foodClock, bool warning, long sampledAt) =>
		new(_food, _food > 0 ? DigestTicks : 0, foodClock, warning, sampledAt, CurrentHints);

	private void NoteSentSatiety(NetworkPeer peer, PerkSatietyState state)
	{
		_foodClockPeer = peer;
		_satietyClock = state.Active;
		_sentSatietyVisible = state.Visible;
	}

	internal PerkSatietyState? SamplePolymorphSatiety(long sampledAt) =>
		_coldPolymorphSipAt.HasValue && _food > 0 && _polymorphCueAt == Main.GameUpdateCount
			? SampleSatiety(Has("FOOD_CLOCK"), false, sampledAt) : null;

	internal void SentPolymorphSatiety(NetworkPeer peer, PerkSatietyState state)
	{
		NoteSentSatiety(peer, state);
		_coldPolymorphSipAt = null;
	}

	internal static void ReceiveSatiety(NetworkPeer peer, BinaryReader reader)
	{
		PerkSatietyState state = PerkSatietyState.Read(reader);
		Player player = Main.LocalPlayer;
		object life = player.GetModPlayer<MatterContactPlayer>().Life;
		long received = Environment.TickCount64;
		void Apply()
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || !peer.Guard.Ready ||
				NetworkSession.Client != peer || NetworkSession.Identity != peer.Guard.World || !player.active || Main.LocalPlayer != player)
				return;
			if ((player.dead && state.Visible) || !ReferenceEquals(player.GetModPlayer<MatterContactPlayer>().Life, life)) return;
			double age = Math.Max(Environment.TickCount64 - received, WorldReplication.EstimatedAge(state.SampledAt));
			player.GetModPlayer<LitePerkDiet>().ApplySatiety(peer, life, state, age);
		}
		if (Program.IsMainThread) Apply();
		else Main.QueueMainThreadAction(Apply);
	}

	private void ApplySatiety(NetworkPeer peer, object life, PerkSatietyState state, double age)
	{
		_remoteFood = state.Food;
		_remoteDigestAt = Main.GameUpdateCount;
		_remoteDigestTicks = state.AgedDigest(age);
		_satietyHints = state.Hints.Age((uint)Math.Clamp(age * 60 / 1000, 0, uint.MaxValue));
		_satietyHintsAt = Main.GameUpdateCount;
		_satietyClock = state.Active;
		_foodClockPeer = peer;
		_foodClockLife = life;
		if (state.Warning && age < PerkSatietyState.WarningFreshMilliseconds) StartWarning();
	}

	internal bool TryFoodClockHud(bool includeOrdinary, out int food, out float fill, out bool warning)
	{
		food = Satiety;
		fill = 0f;
		warning = false;
		bool foodClock = Has("FOOD_CLOCK");
		if (food <= 0 || !Player.active || Player.dead || Player.ghost || Player != Main.LocalPlayer ||
			(!includeOrdinary && !foodClock && food < Capacity && CurrentHints == default) ||
			(Main.netMode == NetmodeID.MultiplayerClient && !SatietyReplicaReady)) return false;
		bool remote = Main.netMode == NetmodeID.MultiplayerClient;
		// The local draw follows the completed player update. Use that update's digestion sample.
		int remaining = remote ? _remoteDigestTicks - (int)Math.Min((uint)_remoteDigestTicks,
			unchecked(Main.GameUpdateCount - _remoteDigestAt)) : Math.Min(_digestDuration, DigestTicks + 1);
		fill = Math.Min(1, remaining / (float)PerkSatietyState.Duration(remote ? _satietyClock : foodClock));
		warning = foodClock && _warningDraws > 0 && Main.GameUpdateCount - _warningStarted < WarningWindow;
		return true;
	}

	internal void DrawnFoodClockWarning() => _warningDraws--;

	// Search nearest cells first, with the same radius as one sip.
	private static readonly (int X, int Y)[] FootSearch = [
		(0, 0), (0, 1), (-1, 0), (1, 0), (0, -1),
		(-1, 1), (1, 1), (-1, -1), (1, -1),
		(0, 2), (-2, 0), (2, 0), (0, -2),
		(-1, 2), (1, 2), (-2, 1), (2, 1), (-2, -1), (2, -1), (-1, -2), (1, -2)
	];

	internal void ReceiveRemoteEat(bool held) => _eatUntil = held ? Main.GameUpdateCount + EatLease : 0;

	private bool LocalEatRequested() =>
		!Main.dedServ && Player.whoAmI == Main.myPlayer &&
		!Main.mapFullscreen && !Main.playerInventory && !Main.drawingPlayerChat && !Main.editSign && !Main.editChest &&
		!ControlSuppressionPlayer.IsBlocked(Player) &&
		PerkDietControls.Eat?.Current == true;

	private void SyncEatRequest(bool held)
	{
		ulong now = Main.GameUpdateCount;
		if (held != _localEat || held && now >= _nextEatIntent) {
			NetworkPerkActions.SendMovement(held ? LitePerkMovement.EatHeld : LitePerkMovement.EatReleased, Player.Center);
			_nextEatIntent = now + 12;
		}
		_localEat = held;
	}

	private void EatAtFeet()
	{
		bool eatRequested = Main.netMode == NetmodeID.Server ? _eatUntil > Main.GameUpdateCount : LocalEatRequested();
		if (!eatRequested || _next > 0 || !Player.active || Player.dead || Player.ghost ||
			Player.noItems || Player.pulley || PlayerCessation.IsAbsent(Player) || PlayerPolymorph.ShapeOf(Player) >= 0 ||
			TWorld.Instance is not { } world || MatterSystem.World is not { } cells)
			return;
		if (Main.netMode == NetmodeID.Server &&
			(FoodClockPeer() is not { } peer || !WorldReplication.InteractionReady(peer)))
			return;

		var (x, y) = Matter.Cell(Player.gravDir < 0 ? Player.Top : Player.Bottom);
		foreach (var (dx, dy) in FootSearch) {
			if (!Sip(world, cells, x + dx, y + dy)) continue;
			_next = 30;
			StoreHost();
			break;
		}
	}

	internal bool CanDrinkBottle(int slot, NoitaThing bottle) =>
		Player.active && !Player.dead && !Player.ghost && !Player.noItems && !Player.shimmering && Player.itemAnimation <= 0 &&
		!PlayerCessation.IsAbsent(Player) && PlayerPolymorph.ShapeOf(Player) < 0 && slot is >= 0 and < PotionStorageCarrier.InventorySlots &&
		Player.inventory[slot].stack == 1 && ReferenceEquals(Player.inventory[slot].ModItem, bottle) &&
		bottle is { IsPotion: true, Info.Drinkable: true };

	internal bool TryPlanBottle(int slot, out PotionDrink drink)
	{
		drink = null;
		if (slot is < 0 or >= PotionStorageCarrier.InventorySlots || Player.inventory[slot].ModItem is not NoitaThing bottle ||
			!CanDrinkBottle(slot, bottle) || TWorld.Instance == null || MatterSystem.World == null)
			return false;
		drink = PotionDrink.Plan(bottle.Contents, Matter.Id);
		return drink != null;
	}

	internal static void PlayEmptyBottle(Player player, NoitaThing bottle)
	{
		// Positive material with an unknown ID has no ingestion plan, but is still present in the bottle.
		foreach (float amount in bottle.Contents.Values)
			if (!float.IsFinite(amount) || amount > 0)
				return;
		Vector2 at = NoitaScale.FromWorld(player.Center);
		NativeAudioSystem.TryPlay("data/audio/Desktop/misc.bank", "misc/potion_drink_empty", at.X, at.Y, fallback: null);
	}

	internal bool CommitBottle(PotionDrink drink)
	{
		if (TWorld.Instance is not { } world || MatterSystem.World is not { } cells) return false;
		LoadHost();
		int beforeFood = _food;
		var rules = cells.Rules;
		if (beforeFood == 0 && !Has("IRON_STOMACH") && Array.Exists(drink.Doses,
			part => HasPolymorphDose(rules.Defs[rules.EffectiveOf(part.Material)])))
			_coldPolymorphSipAt = Main.GameUpdateCount;
		var owner = world.PlayerEntity(Player);
		using var origin = TerrainProtection.Enter(owner);
		foreach (var part in drink.Doses) {
			if (Player.dead) break;
			ushort id = rules.EffectiveOf(part.Material);
			ApplyIngestion(owner, rules.Defs[id], id, part.Amount, publishFood: false);
		}
		if (_food != beforeFood && !_coldPolymorphSipAt.HasValue && !_satietyResetPending && FoodClockPeer() is { } peer)
			SyncSatiety(peer, Has("FOOD_CLOCK"));
		StoreHost();
		NativeAudioSystem.TryPlay("data/audio/Desktop/misc.bank", "misc/potion_drink", owner.X, owner.Y, fallback: null);
		return true;
	}

	private bool Sip(TWorld world, Core.Cells.CellWorld cells, int x, int y)
	{
		if (BodyCells.TryCell(x, y, out var body, out ushort bodyMaterial)) {
			ushort effectiveBody = cells.Rules.EffectiveOf(bodyMaterial);
			MaterialDef bodyDef = cells.Rules.Defs[effectiveBody];
			if (!IngestibleMaterial.Solid(bodyDef)) return false;
			if (BodyCells.TryCorpsePixel(x, y, out var corpse, out _, out _)) {
				var eater = world.PlayerEntity(Player);
				using var bite = TerrainProtection.Enter(eater);
				int eaten = BodyDamage.ConsumeCorpse(world, corpse, x, y);
				if (eaten <= 0) return false;
				ApplyIngestion(eater, bodyDef, effectiveBody, eaten);
				return true;
			}
			var desc = BodyDamage.Describe(body);
			if (!desc.IsAliveRoot || desc.IsActorOrMinion || desc.IsItem) return false;
			var propEater = world.PlayerEntity(Player);
			using var propBite = TerrainProtection.Enter(propEater);
			int propEaten = 0;
			for (int j = -2; j <= 2; j++)
				for (int i = -2; i <= 2; i++)
					if (i * i + j * j <= 5 &&
						BodyCells.TryCell(x + i, y + j, out var cellBody, out ushort cellMat) &&
						ReferenceEquals(cellBody, body) &&
						cells.Rules.EffectiveOf(cellMat) == effectiveBody &&
						BodyDamage.ConsumeGridCell(x + i, y + j, out _))
						propEaten++;
			if (propEaten <= 0) return false;
			ApplyIngestion(propEater, bodyDef, effectiveBody, propEaten);
			return true;
		}
		ushort loose = cells.Get(x, y);
		ushort material = loose != 0 ? loose : cells.MaterialAt(x, y);
		if (material == 0 || !IngestibleMaterial.CanSip(cells.Rules, material, loose != 0, out bool canTakeHost))
			return false;
		ushort effective = cells.Rules.EffectiveOf(material);
		var def = cells.Rules.Defs[effective];
		var owner = world.PlayerEntity(Player);
		using var origin = TerrainProtection.Enter(owner);
		int drank = 0;
		using (cells.BatchHostLiquid()) {
			for (int j = -2; j <= 2; j++)
				for (int i = -2; i <= 2; i++)
					if (i * i + j * j <= 5 && TakeSipCell(cells, x + i, y + j, material, canTakeHost))
						drank++;
		}
		if (drank <= 0) return false;
		ApplyIngestion(owner, def, effective, drank);
		return true;
	}

	private static bool HasPolymorphDose(MaterialDef def) => def.Ingestion.Exists(static dose =>
		dose.Amount > 0 && PolymorphStain.FromStatus(dose.Status) != PolymorphStainKind.None);

	private void ApplyIngestion(NoitaEntity owner, MaterialDef def, ushort material, double drank, bool publishFood = true)
	{
		// The native pass consumes ordinary or fading blood before satiation and other ingestion effects.
		if (def.Name is "blood" or "blood_fading" && Has("VAMPIRISM")) {
			float speed = owner.First("IngestionComponent")?.F("blood_healing_speed", .0024f) ?? .0024f;
			NativeDamage.RestoreHealth(owner, (float)drank * speed, vampiric: true);
			return;
		}
		bool terrariaHoney = def.Name == FusionMap.Honey;
		if (!Has("FOOD_CLOCK") || IngestibleMaterial.CountsAsFood(def)) {
			double satietyCells = terrariaHoney ? drank * PerkSatietyState.TerrariaHoneySatietyMultiplier : drank;
			int gain = PerkSatietyState.LiquidFood(_food, satietyCells) - _food;
			// An empty stomach first appears with the following update's polymorph cue.
			if (_food == 0 && gain > 0 && !Has("IRON_STOMACH") && HasPolymorphDose(def))
				_coldPolymorphSipAt = Main.GameUpdateCount;
			Feed(gain, drank, publishFood);
		}
		if (Player.dead) return;
		if (terrariaHoney && drank > 0) {
			const int honeyRegenFrames = 300;
			if (Main.netMode == NetmodeID.Server)
				NetMessage.SendData(MessageID.AddPlayerBuff, Player.whoAmI, -1, null, Player.whoAmI, BuffID.Honey, honeyRegenFrames);
			else
				Player.AddBuff(BuffID.Honey, honeyRegenFrames);
		}
		foreach (var (status, amount) in def.Ingestion) {
			if (status == IngestionDose.Mammi) {
				_mammi += Math.Max(0, (double)drank * amount);
				continue;
			}
			if (status == IngestionDose.Poison) {
				_poison = _poison.Drink(Main.GameUpdateCount, drank, amount, material);
				continue;
			}
			if (status == IngestionDose.FoodPoison) {
				_foodPoison = _foodPoison.Drink(Main.GameUpdateCount, drank, amount, material);
				continue;
			}
			if (status == IngestionDose.Heat || status == IngestionDose.Cold) {
				ref IngestionDose dose = ref (status == IngestionDose.Heat ? ref _heat : ref _cold);
				dose = dose.Drink(Main.GameUpdateCount, drank, amount, material);
				continue;
			}
			if (IngestionOpticalStatus.Supports(status)) {
				OpticalStatus(status).Drink(Main.GameUpdateCount, drank, amount, material);
				continue;
			}
			if (MaterialIngestionHud.KindOf(status) is >= 0 and var kind) {
				(_materials ??= new()).Drink(kind, Main.GameUpdateCount, drank, amount, material);
				continue;
			}
			if (PolymorphStain.FromStatus(status) is not PolymorphStainKind.None and var polymorph) {
				ref IngestionDose dose = ref (_polymorphDoses ??= new IngestionDose[(int)PolymorphStainKind.Unstable])[(int)polymorph - 1];
				dose = dose.Drink(Main.GameUpdateCount, drank, amount, material);
				continue;
			}
			bool foodPoisoning = status == "VOMITING";
			bool harmful = foodPoisoning || status is "POISONED" or "POISON" or "RADIOACTIVE" or "ON_FIRE" or "INGESTION_DRUNK";
			if (Has("IRON_STOMACH") && harmful || Has("VAMPIRISM") && foodPoisoning)
				continue;
			if (foodPoisoning)
				LitePerkMatter.EmitVomit(Player, (int)drank);
			else {
				if (status == IngestionDose.Drunk) {
					uint tick = Main.GameUpdateCount;
					float before = _drunk.Normalized(tick);
					_drunk = _drunk.Drink(tick, drank, amount, material);
					if (_drunk.At(tick) > 0) _drunkBubbles ??= new();
					StatusPostEffects.ApplyDrink(Player, _drunk, tick, before);
				}
				GameEffects.ApplyStatus(owner, status, 180);
			}
		}
	}

	private static bool TakeSipCell(Core.Cells.CellWorld cells, int x, int y, ushort material, bool canTakeHost)
	{
		ushort loose = cells.Get(x, y);
		return loose != 0 ? loose == material && cells.Set(x, y, 0)
			: canTakeHost && cells.MaterialAt(x, y) == material && cells.TakeHostCell(x, y);
	}

	internal void UpdatePolymorphIngestion(uint tick)
	{
		// A canceled or unpublished cue releases the ordinary satiety projection on a later update.
		if (_coldPolymorphSipAt is { } sip && unchecked(tick - sip) > 1) _coldPolymorphSipAt = null;
		if (_polymorphDoses == null) return;
		if (!Player.active || Player.dead || Player.ghost || PlayerCessation.IsAbsent(Player) || PlayerPolymorph.ShapeOf(Player) >= 0 ||
			Main.netMode == NetmodeID.Server && NetworkPerkActions.CharacterId(Player) == Guid.Empty) {
			_polymorphDoses = null;
			return;
		}
		bool iron = Has("IRON_STOMACH"), pending = false;
		for (int i = 0; i < _polymorphDoses.Length; i++) {
			ref IngestionDose dose = ref _polymorphDoses[i];
			if (dose.At(tick) <= 0) { dose = default; continue; }
			if (iron || dose.SampledAt == tick) { pending = true; continue; }
			var kind = (PolymorphStainKind)(i + 1);
			AddPolymorphCue(MaterialIngestionHud.PolymorphCue(kind, dose, unchecked(tick - 1)), tick);
			dose = default;
			if (!PlayerPolymorph.ApplyMaterial(Player, kind)) continue;
			_polymorphDoses = null;
			return;
		}
		if (!pending) _polymorphDoses = null;
	}

	internal void UpdateIngestion(TWorld world, PlayerProxy owner, uint tick)
	{
		bool thermal = _heat != default || _cold != default || _heatHolder != null || _coldHolder != null;
		if (!thermal && _nightVision == null && _trip == null && _materials == null) return;
		bool absent = Player.dead || Player.ghost || PlayerCessation.IsAbsent(Player) ||
			Main.netMode == NetmodeID.Server && NetworkPerkActions.CharacterId(Player) == Guid.Empty;
		bool iron = Has("IRON_STOMACH");
		if (_materials != null && !_materials.Update(world, owner, tick, absent, iron)) _materials = null;
		if (absent) {
			_nightVision?.Suspend();
			_trip?.Suspend();
		}
		else {
			if (_nightVision != null && !_nightVision.Update(world, owner, tick)) _nightVision = null;
			if (_trip != null && !_trip.Update(world, owner, tick, FoodPoisonProtected)) _trip = null;
		}
		if (!thermal) return;
		if (_heat.At(tick) <= 0) _heat = default;
		if (_cold.At(tick) <= 0) _cold = default;
		if (absent || iron) {
			IngestionEffectHolder.Stop(ref _heatHolder);
			IngestionEffectHolder.Stop(ref _coldHolder);
			return;
		}
		IngestionThermal.Update(world, owner, _heat, IngestionDose.Heat, tick, ref _heatHolder);
		IngestionThermal.Update(world, owner, _cold, IngestionDose.Cold, tick, ref _coldHolder);
	}

	private void UpdatePoison(TWorld world, uint tick)
	{
		if (_poison.At(tick) <= 0) _poison = default;
		if (_foodPoison.At(tick) <= 0) _foodPoison = default;
		if (_poison == default && _foodPoison == default && _trip == null || Player.ghost || PlayerCessation.IsAbsent(Player)) return;

		var statuses = NoitaRuntime.Statuses;
		if (!FoodPoisonAllowed) _foodPoisonActiveAt = null;
		else if (_foodPoison.SampledAt != tick && _foodPoison.ActiveStatus(statuses, IngestionDose.FoodPoison, tick) != null)
			_foodPoisonActiveAt = tick;
		if (tick % 120 == 0) {
			// Terraria advances the clock between Player.PostUpdate and the upcoming GameEffect phase.
			int updates = CompoundFoodPoisoningUpdates(unchecked(tick + 1));
			if (FoodPoisonVisible(tick)) updates++;
			for (int i = 0; i < updates; i++) {
				if (Main.rand.Next(32768) % 100 < 40)
					Vomit(world, world.PlayerEntity(Player), statuses, tick);
			}
		}
		if (PoisonAllowed && _poison.SampledAt != tick && _poison.ActiveStatus(statuses, IngestionDose.Poison, tick) != null)
			NativeStatuses.Apply(world.PlayerEntity(Player), "POISON", 2);
	}

	internal int CompoundFoodPoisoningUpdates(uint effectTick) => _trip?.FoodPoisoningUpdates(effectTick) ?? 0;

	private void Vomit(TWorld world, PlayerProxy owner, StatusList statuses, uint tick)
	{
		_food = Math.Max(0, _food - Capacity / 10);
		ClearVomitedDose(statuses, tick);
		Player.GetModPlayer<WitchPlayer>().BeginVomit();
		LitePerkMatter.SpawnIngestionVomit(world, owner);
	}

	private void ClearVomitedDose(StatusList statuses, uint tick)
	{
		if (statuses == null) return;
		Span<int> candidates = stackalloc int[8 + MaterialIngestionHud.KindCount];
		int count = 0;
		bool iron = Has("IRON_STOMACH");
		for (int i = 0; i < statuses.All.Count; i++) {
			string id = statuses.All[i].Id;
			StatusInfo active = id switch {
				IngestionDose.Poison => _poison.ActiveStatus(statuses, id, tick),
				IngestionDose.Drunk => _drunk.ActiveStatus(statuses, id, tick),
				IngestionDose.Trip => _trip?.ActiveDoseStatus(statuses, tick),
				IngestionDose.NightVision => _nightVision?.ActiveDoseStatus(statuses, tick),
				IngestionDose.FoodPoison when !FoodPoisonProtected => _foodPoison.ActiveStatus(statuses, id, tick),
				IngestionDose.Cold => _cold.ActiveStatus(statuses, id, tick),
				IngestionDose.Heat => _heat.ActiveStatus(statuses, id, tick),
				IngestionDose.Mammi => _mammi > 0 ? statuses[id] : null,
				_ => MaterialIngestionHud.KindOf(id) is >= 0 and var kind
					? _materials?.Dose(kind).ActiveStatus(statuses, id, tick) : null,
			};
			if (active != null && !(iron && active.Harmful)) candidates[count++] = i;
		}
		if (count == 0) return;
		// FOOD_POISONING, INGESTION_DRUNK and TRIP occupy draw slots without losing their doses.
		string selected = statuses.All[candidates[Main.rand.Next(32768) % count]].Id;
		switch (selected) {
			case IngestionDose.Poison: _poison = default; break;
			case IngestionDose.NightVision: _nightVision.ClearDose(); break;
			case IngestionDose.Cold: _cold = default; break;
			case IngestionDose.Heat: _heat = default; break;
			case IngestionDose.Mammi: _mammi = 0; StoreHost(); break;
			default:
				if (MaterialIngestionHud.KindOf(selected) is >= 0 and var kind)
					_materials?.ClearDose(kind);
				break;
		}
	}

	private void Feed(int amount, double acceptedCells = 0, bool publish = true)
	{
		_food = (int)Math.Min(int.MaxValue, (long)_food + amount);
		bool foodClock = Has("FOOD_CLOCK");
		if (amount > 0) StartDigest(PerkSatietyState.Duration(foodClock));
		RefreshSatietyHints();
		if (_food > PerkSatietyState.Choking && !Has("IRON_STOMACH") && TWorld.Instance is { } world) {
			var eater = world.PlayerEntity(Player);
			// Terraria food has no consumed pixels. Scale its existing satiety grant to the stock six points per cell.
			double cells = acceptedCells > 0 ? acceptedCells : amount * (7500.0 / (6 * Capacity));
			double damage = PerkSatietyState.OvereatingDamage(_food, cells, NativeDamage.Hp(eater), NativeDamage.MaxHp(eater));
			bool lethal = PerkSatietyState.Lethal(_food);
			Vector2 at = NoitaScale.FromWorld(Player.Center);
			if (NativeDamage.ApplyOvereating(eater, damage, lethal) && lethal) {
				using var source = TerrainProtection.Enter(eater);
				world.SpawnRestored("data/entities/misc/overeating_explosion.xml", at.X, at.Y, entity => {
					if (entity.First<ProjectileBehaviour>() is { } blast) blast.Shooter = eater;
				});
				// Terraria respawns the same character after the stock lethal branch.
				_food = foodClock ? PerkSatietyState.FoodClockStart : 0;
				ClearFoodClock();
				_satietyResetPending = Main.netMode == NetmodeID.Server;
				return;
			}
		}
		if (publish && amount > 0 && !_coldPolymorphSipAt.HasValue && FoodClockPeer() is { } peer) SyncSatiety(peer, foodClock);
	}

	internal static int FoodStrength(Item item)
	{
		if (item == null || !item.consumable || item.type <= ItemID.None)
			return 0;
		if (item.type == ItemID.Honeyfin)
			return 2;
		return item.buffType switch {
			BuffID.WellFed => 1,
			BuffID.WellFed2 => 2,
			BuffID.WellFed3 => 3,
			BuffID.Honey when IsEdibleConsumableShape(item) => 1,
			_ => IsExtraEdibleFood(item.type) ? 1 : 0,
		};
	}

	private static bool IsEdibleConsumableShape(Item item) =>
		item.buffTime > 0 && !item.accessory && item.damage <= 0 && item.makeNPC <= 0 &&
		item.createTile == -1 && item.createWall <= WallID.None && item.shoot <= ProjectileID.None &&
		item.useStyle is ItemUseStyleID.EatFood or ItemUseStyleID.DrinkLiquid or ItemUseStyleID.DrinkOld;

	internal static bool IsExtraEdibleFood(int itemType) =>
		itemType is ItemID.BottledHoney or ItemID.Honeyfin or ItemID.Mushroom or ItemID.GlowingMushroom
			or ItemID.VileMushroom or ItemID.ViciousMushroom or ItemID.TealMushroom or ItemID.GreenMushroom or ItemID.Eggnog ||
		(itemType > ItemID.None && itemType < ItemID.Sets.IsFood.Length && ItemID.Sets.IsFood[itemType]);

	internal void RecordNativeFood(int type, int strength)
	{
		if (!Authority.Write()) return;
		LoadHost();
		Ledger.Retire("perk meal", type);
		int gain = PerkSatietyState.NativeFood(_food, strength, Has("FOOD_CLOCK")) - _food;
		if (gain > 0) {
			Feed(gain);
			StoreHost();
		}
	}

	private void LoadHost()
	{
		if (Main.netMode != NetmodeID.Server)
			return;
		Guid id = NetworkPerkActions.CharacterId(Player);
		if (id == Guid.Empty || id == _worldIdentity)
			return;
		ClearDietDisplay();
		_satietyResetPending = false;
		_worldIdentity = id;
		SatietySave save = PerkDietControls.WorldFood.GetValueOrDefault(id);
		_food = save.Food;
		_foodClockGranted = save.FoodClockGranted;
		_matterPotionGifts = save.MatterPotionGifts;
		_mammi = save.MammiDose;
		StartDigest(save.DigestTicks);
	}

	private void StoreHost()
	{
		if (_worldIdentity != Guid.Empty)
			PerkDietControls.WorldFood[_worldIdentity] = CurrentSave;
	}

	public override void SaveData(TagCompound tag) => PerkDietControls.WriteSatiety(tag,
		CurrentSave with { DigestTicks = _loadedDigest > 0 ? _loadedDigest : DigestTicks }, "satiety");

	public override void LoadData(TagCompound tag)
	{
		SatietySave save = PerkDietControls.ReadSatiety(tag, "satiety");
		_food = save.Food;
		_foodClockGranted = save.FoodClockGranted;
		_matterPotionGifts = save.MatterPotionGifts;
		_mammi = save.MammiDose;
		_loadedDigest = save.DigestTicks;
	}
}

public sealed class PerkDietControls : ModSystem
{
	internal static ModKeybind Eat;
	internal static readonly Dictionary<Guid, SatietySave> WorldFood = new();

	public override void Load()
	{
		if (Main.dedServ) return;
		Eat = LitePerkBindings.Register(Mod, "NoitaEat", "G");
	}

	public override void Unload()
	{
		Eat = null;
		WorldFood.Clear();
	}

	public override void OnWorldUnload() => WorldFood.Clear();

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<PerkDietControls>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => {
			var rows = new List<TagCompound>(WorldFood.Count);
			foreach (var (character, satiety) in WorldFood) {
				var row = new TagCompound { ["id"] = character.ToString("N") };
				WriteSatiety(row, satiety, "food");
				rows.Add(row);
			}
			tag["food"] = rows;
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		WorldFood.Clear();
		foreach (TagCompound row in tag.GetList<TagCompound>("food"))
			if (Guid.TryParse(row.GetString("id"), out Guid character) && character != Guid.Empty)
				WorldFood[character] = ReadSatiety(row, "food");
	}

	internal static void WriteSatiety(TagCompound tag, SatietySave save, string foodKey)
	{
		tag[foodKey] = save.Food;
		tag["foodClockGranted"] = save.FoodClockGranted;
		if (save.DigestTicks > 0) tag["satietyDigest"] = save.DigestTicks;
		if (save.MammiDose > 0) tag["mammiDose"] = save.MammiDose;
		if (save.MatterPotionGifts != 0) tag["matterPotionGifts"] = (int)save.MatterPotionGifts;
	}

	internal static SatietySave ReadSatiety(TagCompound tag, string foodKey) => tag.ContainsKey(foodKey)
		? SatietySave.Restore(tag.GetInt(foodKey), tag.GetInt("satietyDigest"),
			tag.GetBool("foodClockGranted"), tag.GetDouble("mammiDose"), tag.GetInt("matterPotionGifts"))
		: default;
}
