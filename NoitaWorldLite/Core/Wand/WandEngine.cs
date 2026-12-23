using System;
using System.Collections.Generic;
using System.Globalization;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Wand;

/// <summary>
/// Runs Noita's own data/scripts/gun/gun.lua and plays the C++ side of the gun: it builds the projectile tree from
/// BeginProjectile/Begin*Trigger callbacks, captures the shot configs, recharge and mana, and swaps each wand's
/// deck/discard/hand in and out of the shared Lua state.
/// </summary>
public sealed partial class WandEngine
{
	public LuaHost Lua { get; }
	public ActionCatalog Catalog { get; }
	private readonly EntityWorld _predictionWorld;
	private EntityWorld _world;
	public EntityWorld World {
		get => _world;
		set {
			if ((value?.IsPrivateCast == true || _predictionWorld != null) && value != _predictionWorld)
				throw new InvalidOperationException("wand engine cannot change its cast world");
			_world = value;
		}
	}

	private readonly Stack<Shot> _shots = new();
	private readonly Stack<ShotProjectile> _projectiles = new();
	private GunActionConfig _lastRegistered;
	private CastResult _result;
	private WandState _casting;
	private Func<NoitaEntity, bool> _canPayMoneyMagic;
	private bool _castImpure;
	private double _castMaxSpentMana;
	private float _castEffectiveManaBefore;
	private float _castMaxManaExclusive;

	private const int MaxPureCacheEntries = 2048;
	private readonly Dictionary<ulong, PureCacheEntry> _pureCache = new();
	private int _pureCacheCount;
	internal long PureCacheHits { get; private set; }
	internal long PureCacheMisses { get; private set; }
	private readonly Dictionary<ulong, InternedDeck> _internedDecks = new();
	private int _nextDeckStateId = 1;

	private sealed class InternedDeck(VmDeck deck, InternedDeck next)
	{
		internal readonly VmDeck Deck = deck;
		internal readonly InternedDeck Next = next;
	}

	private sealed class PureCacheEntry
	{
		internal int PreStateId;
		internal int ActionsPerRound, ReloadTimeStat, FireRateWaitStat, Capacity;
		internal float SpreadDegrees, SpeedMultiplier;
		internal bool Unlimited;
		internal string[] AlwaysCasts;
		internal string[] ExtraModifiers;
		internal (string ActionId, int Uses)[] Slots;
		internal Shot Root;
		internal List<string> ActionsPlayed;
		internal float CastDelay, ReloadTimeResult, Recoil, ManaDelta, MinManaRequired, MaxManaExclusive;
		internal double CardsDrawnDelta;
		internal bool Reloaded, NotEnoughMana;
		internal VmDeck NextDeck;
		internal PureCacheEntry Next;
	}

	// Reflection mode (tooltips): projectiles registered while reflecting.
	private List<string> _reflected;

	private static readonly string[] DeckGlobals = {
		"deck", "discarded", "hand", "first_shot", "current_reload_time", "start_reload", "reloading",
		"state_shuffled", "state_cards_drawn", "state_discarded_action", "state_destroyed_action", "use_game_log",
	};
	private readonly DynValue[] _initialDeckGlobals;
	private readonly DynValue _fnSetupGun;
	private readonly DynValue _fnStartShot;
	private readonly DynValue _fnAddExtraModifier;
	private readonly DynValue _fnPlayPermanentCard;
	private readonly DynValue _fnDrawActionsForShot;
	private readonly DynValue _fnHandleReload;
	private readonly DynValue _fnClearDeck;
	private readonly DynValue _fnAddCardToDeck;
	private readonly DynValue _fnChangeActionUses;
	private readonly DynValue[] _args1 = new DynValue[1];
	private readonly DynValue[] _args2 = new DynValue[2];
	private readonly DynValue[] _args4 = new DynValue[4];
	private readonly DynValue[] _args7 = new DynValue[7];

	private static readonly string[] ReflectionGlobals = {
		"deck", "discarded", "hand", "current_action", "current_reload_time", "mana", "c", "shot_effects",
		"reflecting", "dont_draw_actions", "force_stop_draws", "shot_structure", "playing_permanent_card",
		"state_shuffled", "state_cards_drawn", "state_discarded_action", "state_destroyed_action",
	};

	public WandEngine(NoitaVfs vfs, EntityWorld world = null) : this(vfs, world, null) { }

	internal static WandEngine ForPrediction(NoitaVfs vfs, EntityWorld world) =>
		world is { IsPrivateCast: true } ? new WandEngine(vfs, world, world) : throw new ArgumentException("expected a private cast world", nameof(world));

	private WandEngine(NoitaVfs vfs, EntityWorld world, EntityWorld predictionWorld)
	{
		if (predictionWorld == null) Authority.RequireOwner();
		_predictionWorld = predictionWorld;
		World = world ?? new EntityWorld();
		Lua = new LuaHost(vfs, false, predictionWorld);
		NoitaApi.Register(Lua, () => World);
		RegisterGunCallbacks();
		GunActionConfig.LoadFieldOrder(vfs.ReadText("data/scripts/gun/gunaction_generated.lua"));
		Lua.DoFile("data/scripts/gun/gun.lua");
		InstallMoneyMagicPaymentCheck();
		_fnSetupGun = Lua.DoString("""
			return function(actions_per_round, shuffle, reload_time, capacity, fire_rate_wait, spread_degrees, speed_multiplier)
				ConfigGun_ReadToLua(actions_per_round, shuffle, reload_time, capacity)
				_set_gun()
				__globaldata = {}
				ConfigGunActionInfo_Init(__globaldata)
				__globaldata.fire_rate_wait = fire_rate_wait
				__globaldata.spread_degrees = spread_degrees
				__globaldata.speed_multiplier = speed_multiplier
				_set_gun2()
			end
			""", "wand_setup");
		Table globals = Lua.Script.Globals;
		_fnStartShot = RequireLuaGlobal(globals, "_start_shot");
		_fnAddExtraModifier = RequireLuaGlobal(globals, "_add_extra_modifier_to_shot");
		_fnPlayPermanentCard = RequireLuaGlobal(globals, "_play_permanent_card");
		_fnDrawActionsForShot = RequireLuaGlobal(globals, "_draw_actions_for_shot");
		_fnHandleReload = RequireLuaGlobal(globals, "_handle_reload");
		_fnClearDeck = RequireLuaGlobal(globals, "_clear_deck");
		_fnAddCardToDeck = RequireLuaGlobal(globals, "_add_card_to_deck");
		_fnChangeActionUses = RequireLuaGlobal(globals, "_change_action_uses_remaining");
		_initialDeckGlobals = new DynValue[DeckGlobals.Length];
		for (int i = 0; i < DeckGlobals.Length; i++) _initialDeckGlobals[i] = globals.Get(DeckGlobals[i]);
		Catalog = new ActionCatalog(globals.Get("actions").Table);
		Lua.Phase = LuaPhase.Gameplay;
	}

	private static DynValue RequireLuaGlobal(Table globals, string name)
	{
		DynValue fn = globals.Get(name);
		if (fn.Type != DataType.Function)
			throw new InvalidOperationException("Lua function not found: " + name);
		return fn;
	}

	private void CallLua(DynValue fn)
	{
		Authority.Lua(Lua.Phase, _predictionWorld);
		Lua.Script.Call(fn, Array.Empty<DynValue>());
	}

	private void CallLua(DynValue fn, DynValue arg0)
	{
		Authority.Lua(Lua.Phase, _predictionWorld);
		_args1[0] = arg0;
		Lua.Script.Call(fn, _args1);
	}

	private void CallLua(DynValue fn, DynValue arg0, DynValue arg1)
	{
		Authority.Lua(Lua.Phase, _predictionWorld);
		_args2[0] = arg0;
		_args2[1] = arg1;
		Lua.Script.Call(fn, _args2);
	}

	private void CallLua(DynValue fn, DynValue arg0, DynValue arg1, DynValue arg2, DynValue arg3)
	{
		Authority.Lua(Lua.Phase, _predictionWorld);
		_args4[0] = arg0;
		_args4[1] = arg1;
		_args4[2] = arg2;
		_args4[3] = arg3;
		Lua.Script.Call(fn, _args4);
	}

	private void CallLuaSetupGun(WandStats st)
	{
		Authority.Lua(Lua.Phase, _predictionWorld);
		_args7[0] = DynValue.NewNumber(st.ActionsPerRound);
		_args7[1] = DynValue.NewBoolean(st.Shuffle);
		_args7[2] = DynValue.NewNumber(st.ReloadTime);
		_args7[3] = DynValue.NewNumber(st.Capacity);
		_args7[4] = DynValue.NewNumber(st.FireRateWait);
		_args7[5] = DynValue.NewNumber(st.SpreadDegrees);
		_args7[6] = DynValue.NewNumber(st.SpeedMultiplier);
		Lua.Script.Call(_fnSetupGun, _args7);
	}

	private void InstallMoneyMagicPaymentCheck()
	{
		// Keep the installed MONEY_MAGIC deduction, sparks, and draw behavior intact while applying the
		// Terraria-calibrated gold-to-damage conversion rate from GoldEconomy.MoneyMagicDamageAdd (1/25 of native).
		var install = Lua.DoString("""
			return function(can_pay, damage_add)
				for _, action in ipairs(actions) do
					if action.id == 'MONEY_MAGIC' then
						action.action = function()
							if can_pay() then
								local entity_id = GetUpdatedEntityID()
								local dcomp = EntityGetFirstComponent(entity_id, "WalletComponent")
								if dcomp ~= nil then
									local money = ComponentGetValue2(dcomp, "money")
									local moneyspent = ComponentGetValue2(dcomp, "money_spent")
									local damage = math.min(math.floor(money * 0.05), 24000)
									if damage > 1 and money >= 10 then
										damage = math.max(damage, 10)
										c.extra_entities = c.extra_entities .. "data/entities/particles/gold_sparks.xml,"
										money = money - damage
										moneyspent = moneyspent + damage
										ComponentSetValue2(dcomp, "money", money)
										ComponentSetValue2(dcomp, "money_spent", moneyspent)
										c.damage_projectile_add = c.damage_projectile_add + damage_add(damage)
									end
								end
							end
							return draw_actions(1, true)
						end
						return
					end
				end
			end
			""", "money_magic_payment");
		Lua.Script.Call(install,
			DynValue.NewCallback((_, _) => {
				_castImpure = true;
				// A sampled WalletComponent carries no proof that the server prepaid this cast.
				if (_predictionWorld != null)
					throw new InvalidOperationException("Money Magic awaits the server wallet decision");
				return _canPayMoneyMagic?.Invoke(World.UpdatedEntity) == false ? DynValue.False : DynValue.True;
			}),
			DynValue.NewCallback((_, args) => DynValue.NewNumber(GoldEconomy.MoneyMagicDamageAdd((long)args[0].Number))));
	}

	private void RegisterGunCallbacks()
	{
		Lua.Register("BeginProjectile", (ctx, a) => {
			string file = a[0].CastToString();
			var p = new ShotProjectile { EntityFile = file, Owner = _shots.Peek(), ActionId = Catalog?.SpellOf(file, PlayedAction()) };
			_shots.Peek().Projectiles.Add(p);
			_projectiles.Push(p);
			return DynValue.Nil;
		});
		Lua.Register("EndProjectile", (ctx, a) => {
			if (_projectiles.Count > 0)
				_projectiles.Pop();
			return DynValue.Nil;
		});
		Lua.Register("BeginTriggerTimer", (ctx, a) => BeginTrigger(TriggerKind.Timer, (int)NoitaApi.Num(a[0])));
		Lua.Register("BeginTriggerHitWorld", (ctx, a) => BeginTrigger(TriggerKind.HitWorld, 0));
		Lua.Register("BeginTriggerDeath", (ctx, a) => BeginTrigger(TriggerKind.Death, 0));
		Lua.Register("EndTrigger", (ctx, a) => {
			if (_shots.Count > 1)
				_shots.Pop();
			return DynValue.Nil;
		});
		Lua.Register("RegisterGunAction", (ctx, a) => {
			var cfg = new GunActionConfig();
			int count = cfg.BeginIndexed(a.Count);
			for (int i = 0; i < count; i++) {
				DynValue v = a[i];
				switch (v.Type) {
					case DataType.Number:
						cfg.SetIndexedNumber(i, v.Number);
						break;
					case DataType.Boolean:
						cfg.SetIndexedBool(i, v.Boolean);
						break;
					case DataType.String:
						cfg.SetIndexedString(i, v.String);
						break;
				}
			}
			_lastRegistered = cfg;
			return DynValue.Nil;
		});
		Lua.Register("SetProjectileConfigs", (ctx, a) => {
			if (_shots.Count > 0)
				_shots.Peek().Config = _lastRegistered;
			return DynValue.Nil;
		});
		Lua.Register("RegisterGunShotEffects", (ctx, a) => {
			if (_result != null)
				_result.Recoil = (float)NoitaApi.Num(a[0]);
			return DynValue.Nil;
		});
		Lua.Register("StartReload", (ctx, a) => {
			if (_result != null) {
				_result.Reloaded = true;
				_result.ReloadTime = (float)NoitaApi.Num(a[0]);
			}
			return DynValue.Nil;
		});
		Lua.Register("OnActionPlayed", (ctx, a) => {
			string id = a[0].CastToString();
			_result?.ActionsPlayed.Add(id);
			if (!_castImpure && Catalog != null) {
				if (id is "DAMAGE_FOREVER" or "MU" or "PHI" or "SIGMA") {
					_castImpure = true;
				}
				else {
					double curLuaMana = NoitaApi.Num(Lua.Script.Globals.Get("mana"));
					double spentNow = _castEffectiveManaBefore - curLuaMana;
					if (Catalog[id] is { Mana: < 0f } negInfo) {
						double spentBeforeAdd = _castEffectiveManaBefore - (curLuaMana + negInfo.Mana);
						if (spentBeforeAdd > _castMaxSpentMana)
							_castMaxSpentMana = spentBeforeAdd;
					}
					if (spentNow > _castMaxSpentMana)
						_castMaxSpentMana = spentNow;
				}
			}
			return DynValue.Nil;
		});
		Lua.Register("OnNotEnoughManaForAction", (ctx, a) => {
			if (_result != null)
				_result.NotEnoughMana = true;
			if (!_castImpure && _casting != null) {
				double curLuaMana = NoitaApi.Num(Lua.Script.Globals.Get("mana"));
				double minCostAbove = SmallestSlotCostAbove(_casting, curLuaMana);
				if (double.IsPositiveInfinity(minCostAbove)) {
					_castImpure = true;
				}
				else {
					double spentSoFar = _castEffectiveManaBefore - curLuaMana;
					double threshold = spentSoFar + minCostAbove;
					float upper = (float)threshold;
					if ((double)upper >= threshold)
						upper = MathF.BitDecrement(upper);
					if (upper < _castMaxManaExclusive)
						_castMaxManaExclusive = upper;
				}
			}
			return DynValue.Nil;
		});
		Lua.Register("ActionUsesRemainingChanged", (ctx, a) => {
			_castImpure = true;
			int slot = (int)NoitaApi.Num(a[0]) - 1;
			int uses = (int)NoitaApi.Num(a[1]);
			if (_result != null && _casting != null && slot >= 0 && slot < _casting.Slots.Length) {
				_result.UsesChanged[slot] = uses;
				_result.ActionConsumed |= uses == 0;
				if (_casting.Slots[slot] != null)
					_casting.Slots[slot].UsesRemaining = uses;
			}
			return DynValue.True;
		});
		Lua.Register("ActionUsed", (ctx, a) => DynValue.Nil);
		Lua.Register("LogAction", (ctx, a) => DynValue.Nil);
		Lua.Register("BaabInstruction", (ctx, a) => DynValue.Nil);
		Lua.Register("Reflection_RegisterProjectile", (ctx, a) => {
			_reflected?.Add(a[0].CastToString());
			return DynValue.Nil;
		});
	}

	/// <summary>The card being played: set_current_action copied its id into the shot state c.</summary>
	private string PlayedAction() => Lua.Script.Globals.Get("c") is { Type: DataType.Table } c && c.Table.Get("action_id") is { Type: DataType.String } id ? id.String : null;

	private DynValue BeginTrigger(TriggerKind kind, int delay)
	{
		if (_projectiles.Count == 0)
			return DynValue.Nil;
		ShotProjectile p = _projectiles.Peek();
		p.Trigger = kind;
		p.TriggerDelayFrames = delay;
		p.Payload = new Shot();
		_shots.Push(p.Payload);
		return DynValue.Nil;
	}

	/// <summary>
	/// Casts the wand once. The caller checks <see cref="WandState.CanCast"/> first and applies the returned timings.
	/// <paramref name="shooter"/> becomes GetUpdatedEntityID() for spells that inspect the caster (blood magic, requirements...).
	/// <paramref name="canPayMoneyMagic"/> can decline the paid effect when the installed action is actually drawn.
	/// </summary>
	public CastResult Cast(WandState wand, NoitaEntity shooter = null,
		IReadOnlyList<string> extraModifiers = null, bool unlimited = false, Func<NoitaEntity, bool> canPayMoneyMagic = null,
		WandManaPool backupMana = default)
	{
		if (_predictionWorld == null) Authority.RequireOwner();
		if (wand.PredictionOwner != _predictionWorld || _predictionWorld != null && shooter != null && shooter.World != _predictionWorld)
			throw new InvalidOperationException("wand or caster belongs to another cast world");
		Script s = Lua.Script;
		Table g = s.Globals;
		World.UpdatedEntity = shooter;

		bool dirtyOrNull = wand.DeckDirty || wand.LuaDeck == null;
		VmDeck prevDeck = wand.LuaDeck as VmDeck;
		if (!dirtyOrNull && prevDeck.Owner != this)
			throw new InvalidOperationException("deck belongs to another gun VM");

		WandStats st = wand.Stats;
		float wandManaBefore = Math.Max(0f, float.IsFinite(wand.Mana) ? wand.Mana : 0f);
		float effectiveManaBefore = backupMana.EffectiveMana(wandManaBefore);

		bool canCache = !st.Shuffle && !HasPositiveFiniteUses(wand, unlimited) && (dirtyOrNull || wand.LuaUnlimited == unlimited);
		int preStateId = dirtyOrNull ? 0 : prevDeck.StateId;
		double preCardsDrawn = dirtyOrNull ? 0d : wand.LuaCardsDrawn;
		ulong cacheHash = 0;
		if (canCache && (dirtyOrNull || preStateId > 0)) {
			cacheHash = ComputePureCacheHash(preStateId, st, unlimited, extraModifiers, dirtyOrNull ? wand : null);
			if (_pureCache.TryGetValue(cacheHash, out PureCacheEntry bucket)) {
				for (PureCacheEntry entry = bucket; entry != null; entry = entry.Next) {
					if (effectiveManaBefore >= entry.MinManaRequired &&
						effectiveManaBefore < entry.MaxManaExclusive &&
						MatchesPureCacheEntry(entry, preStateId, st, unlimited, extraModifiers, dirtyOrNull ? wand : null)) {
						WandManaSettlement hitSettled = backupMana.Settle(wandManaBefore, st.ManaMax, effectiveManaBefore, effectiveManaBefore - entry.ManaDelta);
						wand.Mana = hitSettled.WandManaAfter;
						wand.LuaDeck = entry.NextDeck;
						wand.LuaCardsDrawn = preCardsDrawn + entry.CardsDrawnDelta;
						wand.LuaUnlimited = unlimited;
						wand.DeckDirty = false;
						PureCacheHits++;
						return new CastResult {
							Root = entry.Root,
							CastDelay = entry.CastDelay,
							Reloaded = entry.Reloaded,
							ReloadTime = entry.ReloadTimeResult,
							ManaBefore = effectiveManaBefore,
							WandManaBefore = wandManaBefore,
							BackupManaBefore = backupMana.AvailableBackup,
							ManaAfter = hitSettled.EffectiveManaAfter,
							WandManaAfter = hitSettled.WandManaAfter,
							BackupManaAfter = hitSettled.BackupManaAfter,
							BackupManaSpent = hitSettled.BackupManaSpent,
							Recoil = entry.Recoil,
							NotEnoughMana = entry.NotEnoughMana,
							ActionsPlayed = entry.ActionsPlayed,
						};
					}
				}
			}
		}

		PureCacheMisses++;
		if (dirtyOrNull)
			RebuildDeck(wand, unlimited);
		else {
			RestoreDeck(wand);
			if (wand.LuaUnlimited != unlimited)
				ChangePerkUses(wand, unlimited);
		}
		wand.LuaUnlimited = unlimited;

		CallLuaSetupGun(st);

		var root = new Shot();
		_shots.Clear();
		_projectiles.Clear();
		_shots.Push(root);
		_lastRegistered = null;
		_casting = wand;
		_castImpure = !canCache;
		_castMaxSpentMana = 0.0;
		_castEffectiveManaBefore = effectiveManaBefore;
		_castMaxManaExclusive = float.PositiveInfinity;
		Lua.ImpureAccess = false;
		Lua.TrackPurity = canCache;
		_result = new CastResult {
			Root = root,
			ManaBefore = effectiveManaBefore,
			WandManaBefore = wandManaBefore,
			BackupManaBefore = backupMana.AvailableBackup,
		};
		_canPayMoneyMagic = canPayMoneyMagic;
		try {
			CallLua(_fnStartShot, DynValue.NewNumber(effectiveManaBefore));
			if (extraModifiers != null)
				foreach (string modifier in extraModifiers)
					CallLua(_fnAddExtraModifier, DynValue.NewString(modifier));
			foreach (string id in st.AlwaysCasts)
				CallLua(_fnPlayPermanentCard, DynValue.NewString(id));
			CallLua(_fnDrawActionsForShot, DynValue.True);
			// Noita's engine runs the reload check once more after the shot (a cast that ran out of cards mid-draw
			// recharges right away); wand_eval_tree reproduces the same behaviour.
			CallLua(_fnHandleReload);

			CastResult r = _result;
			double rawManaAfterD = NoitaApi.Num(g.Get("mana"));
			float rawManaAfter = (float)rawManaAfterD;
			WandManaSettlement settled = backupMana.Settle(wandManaBefore, st.ManaMax, effectiveManaBefore, rawManaAfter);
			r.ManaAfter = settled.EffectiveManaAfter;
			r.WandManaAfter = settled.WandManaAfter;
			r.BackupManaAfter = settled.BackupManaAfter;
			r.BackupManaSpent = settled.BackupManaSpent;
			r.CastDelay = root.Config?.FireRateWait ?? st.FireRateWait;
			wand.Mana = settled.WandManaAfter;
			CaptureDeck(wand);

			if (!_castImpure && !Lua.ImpureAccess && !r.ActionConsumed && (dirtyOrNull || preStateId > 0)) {
				float manaDelta = effectiveManaBefore - rawManaAfter;
				double finalSpent = _castEffectiveManaBefore - rawManaAfterD;
				double maxSpent = Math.Max(0.0, Math.Max(_castMaxSpentMana, finalSpent));
				float minManaRequired = (float)maxSpent;
				if ((double)minManaRequired < maxSpent)
					minManaRequired = MathF.BitIncrement(minManaRequired);
				if (minManaRequired < _castMaxManaExclusive) {
					VmDeck cachedNext = InternDeckSnapshot((VmDeck)wand.LuaDeck);
					wand.LuaDeck = cachedNext;
					double cardsDrawnDelta = wand.LuaCardsDrawn - preCardsDrawn;
					StorePureCacheEntry(cacheHash, preStateId, st, unlimited, extraModifiers, dirtyOrNull ? wand : null,
						r, manaDelta, minManaRequired, _castMaxManaExclusive, cardsDrawnDelta, cachedNext);
				}
			}
			return r;
		}
		finally {
			Lua.TrackPurity = false;
			if (g.Get("active_extra_modifiers") is { Type: DataType.Table } activeExtra)
				activeExtra.Table.Clear();
			else
				g["active_extra_modifiers"] = new Table(s);
			_result = null;
			_casting = null;
			_canPayMoneyMagic = null;
		}
	}

	/// <summary>Applies a cast's timings to the wand (cast delay / recharge), given the current frame.</summary>
	public static void ApplyTimings(WandState wand, CastResult r, long frame)
	{
		wand.NextCastFrame = frame + (long)Math.Ceiling(r.WaitFrames);
		wand.CastDelayStartFrame = frame;
		wand.CastDelayEndFrame = frame + (long)Math.Ceiling(Math.Max(0, r.CastDelay));
		if (r.NotEnoughMana)
			wand.ManaFlashEndFrame = frame + WandState.ManaFlashFrames;
		if (r.Reloaded) {
			wand.ReloadStartFrame = frame;
			wand.ReloadEndFrame = frame + (long)Math.Ceiling(r.ReloadTime);
		}
	}

	private void RebuildDeck(WandState wand, bool unlimited)
	{
		// Start a rebuilt deck with the installed Lua defaults. The clear function replaces the piles
		// and can leave counters from the previously active wand.
		var globals = Lua.Script.Globals;
		for (int i = 0; i < DeckGlobals.Length; i++) globals.Set(DeckGlobals[i], _initialDeckGlobals[i]);
		CallLua(_fnClearDeck, DynValue.False);
		for (int i = 0; i < wand.Slots.Length; i++) {
			WandSlot slot = wand.Slots[i];
			if (slot == null || !Catalog.Contains(slot.ActionId))
				continue;
			CallLua(_fnAddCardToDeck, DynValue.NewString(slot.ActionId), DynValue.NewNumber(i + 1),
				DynValue.NewNumber(unlimited && AcceptsUnlimited(slot) ? -1 : slot.UsesRemaining), DynValue.True);
		}
		wand.DeckDirty = false;
		wand.LuaCardsDrawn = _initialDeckGlobals[8].Type == DataType.Number ? _initialDeckGlobals[8].Number : 0d;
	}

	// Change the native cards in place so equipping a perk does not reset draw order, discard or recharge.
	private void ChangePerkUses(WandState wand, bool unlimited)
	{
		for (int i = 0; i < wand.Slots.Length; i++)
			if (wand.Slots[i] is { } slot && AcceptsUnlimited(slot))
				CallLua(_fnChangeActionUses, DynValue.NewNumber(i + 1), DynValue.NewNumber(unlimited ? -1 : slot.UsesRemaining));
	}

	private bool AcceptsUnlimited(WandSlot slot) => Catalog[slot.ActionId]?.CanBeUnlimited == true;

	private void RestoreDeck(WandState wand)
	{
		var saved = (VmDeck)wand.LuaDeck;
		if (saved.Owner != this) throw new InvalidOperationException("deck belongs to another gun VM");
		if (saved.IsSharedCached) {
			wand.LuaDeck = saved = CloneVmDeck(saved, sharedCached: false, stateId: 0);
			saved.Values[8] = DynValue.NewNumber(wand.LuaCardsDrawn);
		}
		Table globals = Lua.Script.Globals;
		DynValue[] values = saved.Values;
		for (int i = 0; i < DeckGlobals.Length; i++)
			globals.Set(DeckGlobals[i], values[i]);
	}

	private void CaptureDeck(WandState wand)
	{
		var saved = wand.LuaDeck as VmDeck;
		if (saved?.Owner != this || saved.IsSharedCached) wand.LuaDeck = saved = new VmDeck(this);
		Table globals = Lua.Script.Globals;
		DynValue[] values = saved.Values;
		for (int i = 0; i < DeckGlobals.Length; i++)
			values[i] = globals.Get(DeckGlobals[i]);
		wand.LuaCardsDrawn = values[8] != null && values[8].Type == DataType.Number ? values[8].Number : 0d;
	}

	private bool HasPositiveFiniteUses(WandState wand, bool unlimited)
	{
		WandSlot[] slots = wand.Slots;
		for (int i = 0; i < slots.Length; i++) {
			WandSlot slot = slots[i];
			if (slot != null && slot.UsesRemaining > 0 && Catalog.Contains(slot.ActionId) && !(unlimited && AcceptsUnlimited(slot)))
				return true;
		}
		return false;
	}

	private double SmallestSlotCostAbove(WandState wand, double mana)
	{
		double best = double.PositiveInfinity;
		WandSlot[] slots = wand.Slots;
		for (int i = 0; i < slots.Length; i++) {
			if (slots[i] is { } slot && Catalog[slot.ActionId] is { } info && info.Mana > mana && info.Mana < best)
				best = info.Mana;
		}
		List<string> ac = wand.Stats.AlwaysCasts;
		for (int i = 0; i < ac.Count; i++) {
			if (Catalog[ac[i]] is { } info && info.Mana > mana && info.Mana < best)
				best = info.Mana;
		}
		return best;
	}

	private ulong ComputePureCacheHash(int preStateId, WandStats st, bool unlimited, IReadOnlyList<string> extraModifiers, WandState initialWand)
	{
		ulong h = NoitaHashing.Fnv64OffsetBasis;
		h = NoitaHashing.Fnv1a64Step(h, (uint)preStateId);
		h = NoitaHashing.Fnv1a64Step(h, (uint)st.ActionsPerRound);
		h = NoitaHashing.Fnv1a64Step(h, (uint)st.ReloadTime);
		h = NoitaHashing.Fnv1a64Step(h, (uint)st.FireRateWait);
		h = NoitaHashing.Fnv1a64Step(h, (uint)st.Capacity);
		h = NoitaHashing.Fnv1a64Step(h, BitConverter.SingleToUInt32Bits(st.SpreadDegrees));
		h = NoitaHashing.Fnv1a64Step(h, BitConverter.SingleToUInt32Bits(st.SpeedMultiplier));
		h = NoitaHashing.Fnv1a64Step(h, (uint)((st.Shuffle ? 1 : 0) | (unlimited ? 2 : 0)));
		List<string> ac = st.AlwaysCasts;
		h = NoitaHashing.Fnv1a64Step(h, (uint)ac.Count);
		for (int i = 0; i < ac.Count; i++) {
			h = NoitaHashing.Fnv1a64Step(h, ac[i]);
			h = NoitaHashing.Fnv1a64Step(h, (byte)0xff);
		}
		int emCount = extraModifiers?.Count ?? 0;
		h = NoitaHashing.Fnv1a64Step(h, (uint)emCount);
		for (int i = 0; i < emCount; i++) {
			h = NoitaHashing.Fnv1a64Step(h, extraModifiers[i]);
			h = NoitaHashing.Fnv1a64Step(h, (byte)0xfe);
		}
		if (initialWand != null) {
			WandSlot[] slots = initialWand.Slots;
			h = NoitaHashing.Fnv1a64Step(h, (uint)slots.Length);
			for (int i = 0; i < slots.Length; i++) {
				WandSlot slot = slots[i];
				if (slot == null || !Catalog.Contains(slot.ActionId)) {
					h = NoitaHashing.Fnv1a64Step(h, 0u);
					continue;
				}
				h = NoitaHashing.Fnv1a64Step(h, slot.ActionId);
				h = NoitaHashing.Fnv1a64Step(h, (uint)(unlimited && AcceptsUnlimited(slot) ? -1 : slot.UsesRemaining));
			}
		}
		return h;
	}

	private bool MatchesPureCacheEntry(PureCacheEntry e, int preStateId, WandStats st, bool unlimited, IReadOnlyList<string> extraModifiers, WandState initialWand)
	{
		if (e.PreStateId != preStateId || e.Unlimited != unlimited ||
			e.ActionsPerRound != st.ActionsPerRound || e.ReloadTimeStat != st.ReloadTime ||
			e.FireRateWaitStat != st.FireRateWait || e.Capacity != st.Capacity ||
			e.SpreadDegrees != st.SpreadDegrees || e.SpeedMultiplier != st.SpeedMultiplier)
			return false;
		List<string> ac = st.AlwaysCasts;
		if (e.AlwaysCasts.Length != ac.Count) return false;
		for (int i = 0; i < ac.Count; i++)
			if (!string.Equals(e.AlwaysCasts[i], ac[i], StringComparison.Ordinal)) return false;
		int emCount = extraModifiers?.Count ?? 0;
		if (e.ExtraModifiers.Length != emCount) return false;
		for (int i = 0; i < emCount; i++)
			if (!string.Equals(e.ExtraModifiers[i], extraModifiers[i], StringComparison.Ordinal)) return false;
		if (preStateId == 0) {
			WandSlot[] slots = initialWand.Slots;
			if (e.Slots == null || e.Slots.Length != slots.Length) return false;
			for (int i = 0; i < slots.Length; i++) {
				WandSlot slot = slots[i];
				(string id, int uses) = slot != null && Catalog.Contains(slot.ActionId)
					? (slot.ActionId, unlimited && AcceptsUnlimited(slot) ? -1 : slot.UsesRemaining)
					: (null, 0);
				if (e.Slots[i].Uses != uses || !string.Equals(e.Slots[i].ActionId, id, StringComparison.Ordinal))
					return false;
			}
		}
		return true;
	}

	private void StorePureCacheEntry(ulong hash, int preStateId, WandStats st, bool unlimited, IReadOnlyList<string> extraModifiers,
		WandState initialWand, CastResult r, float manaDelta, float minManaRequired, float maxManaExclusive, double cardsDrawnDelta, VmDeck nextDeck)
	{
		if (_pureCacheCount >= MaxPureCacheEntries) {
			_pureCache.Clear();
			_pureCacheCount = 0;
		}
		(string ActionId, int Uses)[] slotsCopy = null;
		if (preStateId == 0) {
			WandSlot[] slots = initialWand.Slots;
			slotsCopy = new (string, int)[slots.Length];
			for (int i = 0; i < slots.Length; i++) {
				WandSlot slot = slots[i];
				slotsCopy[i] = slot != null && Catalog.Contains(slot.ActionId)
					? (slot.ActionId, unlimited && AcceptsUnlimited(slot) ? -1 : slot.UsesRemaining)
					: (null, 0);
			}
		}
		string[] acCopy = st.AlwaysCasts.Count > 0 ? st.AlwaysCasts.ToArray() : Array.Empty<string>();
		string[] emCopy;
		if (extraModifiers is { Count: > 0 } em) {
			emCopy = new string[em.Count];
			for (int i = 0; i < em.Count; i++)
				emCopy[i] = em[i];
		}
		else {
			emCopy = Array.Empty<string>();
		}
		_pureCache.TryGetValue(hash, out PureCacheEntry existing);
		_pureCache[hash] = new PureCacheEntry {
			PreStateId = preStateId,
			ActionsPerRound = st.ActionsPerRound,
			ReloadTimeStat = st.ReloadTime,
			FireRateWaitStat = st.FireRateWait,
			Capacity = st.Capacity,
			SpreadDegrees = st.SpreadDegrees,
			SpeedMultiplier = st.SpeedMultiplier,
			Unlimited = unlimited,
			AlwaysCasts = acCopy,
			ExtraModifiers = emCopy,
			Slots = slotsCopy,
			Root = r.Root,
			ActionsPlayed = r.ActionsPlayed,
			CastDelay = r.CastDelay,
			Reloaded = r.Reloaded,
			ReloadTimeResult = r.ReloadTime,
			NotEnoughMana = r.NotEnoughMana,
			Recoil = r.Recoil,
			ManaDelta = manaDelta,
			MinManaRequired = minManaRequired,
			MaxManaExclusive = maxManaExclusive,
			CardsDrawnDelta = cardsDrawnDelta,
			NextDeck = nextDeck,
			Next = existing,
		};
		_pureCacheCount++;
	}

	private VmDeck InternDeckSnapshot(VmDeck live)
	{
		ulong digest = ComputeDeckDigest(live);
		if (_internedDecks.TryGetValue(digest, out InternedDeck node)) {
			for (InternedDeck cur = node; cur != null; cur = cur.Next)
				if (VmDeckEquals(cur.Deck, live))
					return cur.Deck;
		}
		if (_internedDecks.Count >= MaxPureCacheEntries) {
			_internedDecks.Clear();
			_pureCache.Clear();
			_pureCacheCount = 0;
		}
		VmDeck copy = CloneVmDeck(live, sharedCached: true, stateId: _nextDeckStateId++);
		_internedDecks.TryGetValue(digest, out InternedDeck head);
		_internedDecks[digest] = new InternedDeck(copy, head);
		return copy;
	}

	private VmDeck CloneVmDeck(VmDeck source, bool sharedCached, int stateId)
	{
		var copy = new VmDeck(this) { IsSharedCached = sharedCached, StateId = stateId };
		Script s = Lua.Script;
		for (int i = 0; i < 3; i++) {
			DynValue val = source.Values[i];
			if (val == null || val.Type != DataType.Table) {
				copy.Values[i] = val;
				continue;
			}
			Table srcPile = val.Table;
			var dstPile = new Table(s);
			int len = srcPile.Length;
			for (int k = 1; k <= len; k++) {
				DynValue rowVal = srcPile.Get(k);
				if (rowVal.Type != DataType.Table) {
					dstPile.Set(k, rowVal);
					continue;
				}
				var dstRow = new Table(s);
				foreach (TablePair pair in rowVal.Table.Pairs)
					dstRow.Set(pair.Key, pair.Value);
				dstPile.Set(k, DynValue.NewTable(dstRow));
			}
			copy.Values[i] = DynValue.NewTable(dstPile);
		}
		for (int i = 3; i < DeckGlobals.Length; i++)
			copy.Values[i] = source.Values[i];
		return copy;
	}

	private static ulong ComputeDeckDigest(VmDeck deck)
	{
		ulong h = NoitaHashing.Fnv64OffsetBasis;
		for (int i = 3; i < DeckGlobals.Length; i++) {
			if (i == 8) continue;
			DynValue v = deck.Values[i] ?? DynValue.Nil;
			h = NoitaHashing.Fnv1a64Step(h, (byte)v.Type);
			if (v.Type == DataType.Boolean)
				h = NoitaHashing.Fnv1a64Step(h, v.Boolean ? 1u : 0u);
			else if (v.Type == DataType.Number)
				h = NoitaHashing.Fnv1a64Step(h, (ulong)BitConverter.DoubleToInt64Bits(v.Number));
		}
		for (int p = 0; p < 3; p++) {
			DynValue pv = deck.Values[p];
			Table pile = pv != null && pv.Type == DataType.Table ? pv.Table : null;
			int len = pile?.Length ?? 0;
			h = NoitaHashing.Fnv1a64Step(h, (uint)len);
			for (int i = 1; i <= len; i++) {
				Table row = pile.Get(i).Table;
				if (row == null) {
					h = NoitaHashing.Fnv1a64Step(h, 0u);
					continue;
				}
				h = NoitaHashing.Fnv1a64Step(h, row.Get("id").String ?? "");
				h = NoitaHashing.Fnv1a64Step(h, (uint)row.Get("inventoryitem_id").Number);
				h = NoitaHashing.Fnv1a64Step(h, (uint)row.Get("deck_index").Number);
				h = NoitaHashing.Fnv1a64Step(h, (uint)row.Get("uses_remaining").Number);
				h = NoitaHashing.Fnv1a64Step(h, (uint)((row.Get("is_identified").Boolean ? 1 : 0) | (row.Get("permanently_attached").Boolean ? 2 : 0)));
			}
		}
		return h;
	}

	private static bool VmDeckEquals(VmDeck a, VmDeck b)
	{
		for (int i = 3; i < DeckGlobals.Length; i++) {
			if (i == 8) continue;
			DynValue av = a.Values[i] ?? DynValue.Nil;
			DynValue bv = b.Values[i] ?? DynValue.Nil;
			if (av.Type != bv.Type) return false;
			if (av.Type == DataType.Boolean && av.Boolean != bv.Boolean) return false;
			if (av.Type == DataType.Number && av.Number != bv.Number) return false;
		}
		for (int p = 0; p < 3; p++) {
			DynValue apv = a.Values[p], bpv = b.Values[p];
			Table ap = apv != null && apv.Type == DataType.Table ? apv.Table : null;
			Table bp = bpv != null && bpv.Type == DataType.Table ? bpv.Table : null;
			int len = ap?.Length ?? 0;
			if (len != (bp?.Length ?? 0)) return false;
			for (int i = 1; i <= len; i++) {
				Table ar = ap.Get(i).Table, br = bp.Get(i).Table;
				if (ReferenceEquals(ar, br)) continue;
				if (ar == null || br == null) return false;
				if (!string.Equals(ar.Get("id").String, br.Get("id").String, StringComparison.Ordinal)) return false;
				if (ar.Get("inventoryitem_id").Number != br.Get("inventoryitem_id").Number) return false;
				if (ar.Get("deck_index").Number != br.Get("deck_index").Number) return false;
				if (ar.Get("uses_remaining").Number != br.Get("uses_remaining").Number) return false;
				if (ar.Get("is_identified").Boolean != br.Get("is_identified").Boolean) return false;
				if (ar.Get("permanently_attached").Boolean != br.Get("permanently_attached").Boolean) return false;
			}
		}
		return true;
	}

	/// <summary>Read-only peek at the wand's upcoming playable Lua deck order without mutating VM state.</summary>
	internal List<string> PeekUpcomingDeck(WandState wand, bool unlimited)
	{
		if (wand == null || wand.DeckDirty || wand.LuaDeck is not VmDeck saved || saved.Owner != this)
			return null;
		DynValue deckVal = saved.Values[0];
		if (deckVal == null || deckVal.Type != DataType.Table || deckVal.Table.Length == 0)
			return null;
		Table deck = deckVal.Table;
		var ids = new List<string>(deck.Length);
		for (int i = 1; i <= deck.Length; i++) {
			if (deck.Get(i).Table is not { } row) continue;
			string id = row.Get("id").String;
			if (string.IsNullOrEmpty(id)) continue;
			int uses = row.Get("uses_remaining").Type == DataType.Number ? (int)row.Get("uses_remaining").Number : -1;
			if (uses == 0 && !(unlimited && Catalog[id]?.CanBeUnlimited == true)) continue;
			ids.Add(id);
		}
		return ids.Count > 0 ? ids : null;
	}

	private sealed class VmDeck(WandEngine owner)
	{
		internal readonly WandEngine Owner = owner;
		internal readonly DynValue[] Values = new DynValue[DeckGlobals.Length];
		internal bool IsSharedCached;
		internal int StateId;

		internal DynValue GetGlobal(string name)
		{
			int idx = Array.IndexOf(DeckGlobals, name);
			return idx >= 0 ? Values[idx] ?? DynValue.Nil : DynValue.Nil;
		}

		internal void SetGlobal(string name, DynValue value)
		{
			int idx = Array.IndexOf(DeckGlobals, name);
			if (idx >= 0) Values[idx] = value;
		}
	}

	/// <summary>
	/// Noita's "reflection": runs one action with reflecting = true to read what it does to the shot state and which
	/// projectiles it would add, without drawing further cards. Used for tooltips and the stats a server sends.
	/// The action sees the world Noita reflects in (gun_collect_metadata.lua runs at start-up, before any player exists):
	/// no entities, and its changes to the world go nowhere, so reflecting ALL_SPELLS loads no sequence at the players
	/// and an action that hurts its shooter hurts no one.
	/// </summary>
	public (GunActionConfig Delta, List<string> Projectiles, float ReloadDelta) Reflect(string actionId)
	{
		Authority.RequireOwner();
		var saved = new Dictionary<string, DynValue>();
		foreach (string name in ReflectionGlobals)
			saved[name] = Lua.Script.Globals.Get(name);
		EntityWorld liveWorld = World;
		// Reflection is the startup metadata pass: copied/conditional actions see no live deck or caster.
		// A separate world also keeps its RNG and globals out of the ongoing simulation.
		World = new EntityWorld { Actions = Catalog };
		foreach (string name in new[] { "deck", "discarded", "hand", "shot_structure" })
			Lua.Script.Globals[name] = new Table(Lua.Script);
		_reflected = new List<string>();
		try {
			DynValue result = Lua.DoString($@"
local id = '{actionId}'
for i,a in ipairs(actions) do
	if a.id == id then
		reflecting = true
		current_reload_time = 0
		c = {{}}
		reset_modifiers(c)
		-- as gun_collect_metadata.lua: actions also add to the shot effects (recoil), which exist only once a shot started
		shot_effects = {{}}
		ConfigGunShotEffects_Init(shot_effects)
		set_current_action(a)
		local ok, err = pcall(a.action)
		local out = c
		if not ok then print_error(err) end
		return out, current_reload_time
	end
end
return nil, 0", "reflect");
			GunActionConfig cfg = ToConfig(result.Tuple?[0].Table);
			float reload = result.Tuple?.Length > 1 ? (float)NoitaApi.Num(result.Tuple[1]) : 0;
			return (cfg, _reflected, reload);
		}
		finally {
			_reflected = null;
			World = liveWorld;
			foreach (var pair in saved)
				Lua.Script.Globals[pair.Key] = pair.Value;
		}
	}

	/// <summary>Fields of the shot state an action changes (vs. freshly reset modifiers), plus reload and projectiles. Empty = no stat effect.</summary>
	public List<string> ReflectChanges(string actionId)
	{
		var (delta, projectiles, reload) = Reflect(actionId);
		_baseline ??= ToConfig(Lua.DoString("local b = {} reset_modifiers(b) return b", "baseline").Table);
		var changed = new List<string>();
		foreach (var kv in delta.Values) {
			// set_current_action copies the card's metadata into the state; that is not an effect
			if (kv.Key.StartsWith("action_", StringComparison.Ordinal) || kv.Key is "custom_xml_file" or "sound_loop_tag")
				continue;
			_baseline.Values.TryGetValue(kv.Key, out object b);
			if (!Equals(kv.Value, b))
				changed.Add(kv.Key);
		}
		if (reload != 0)
			changed.Add("reload_time");
		if (projectiles.Count > 0)
			changed.Add("projectiles");
		return changed;
	}

	private GunActionConfig _baseline;

	private static GunActionConfig ToConfig(Table t)
	{
		var cfg = new GunActionConfig();
		if (t != null)
			foreach (TablePair pair in t.Pairs)
				cfg.Values[pair.Key.CastToString()] = pair.Value.Type switch {
					DataType.Number => pair.Value.Number,
					DataType.Boolean => pair.Value.Boolean,
					DataType.String => pair.Value.String,
					_ => null,
				};
		return cfg;
	}
}
