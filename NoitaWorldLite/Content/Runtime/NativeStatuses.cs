using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native GameEffect poison/radiation and DamageModel burning; ordinary Terraria debuffs keep their own rules.</summary>
public static class NativeStatuses
{
	internal sealed class Store : Dictionary<NoitaEntity, Dictionary<string, State>>
	{
		internal readonly List<KeyValuePair<NoitaEntity, Dictionary<string, State>>> Targets = new();
		internal readonly List<KeyValuePair<string, State>> Active = new();
	}
	internal readonly record struct Contribution(long Began, long Until, NoitaEntity Source, bool Material);
	internal sealed class State
	{
		internal long Until, NextFire, IndependentUntil;
		internal StatusSourceLifetime RadiationSources, IndependentRadiation;
		internal bool RadiationOrigins;
		internal int FireFrames, FireHealth = 100;
		internal double FireDamage;
		internal NoitaEntity Source, IndependentSource;
		internal Dictionary<CastEventKey, Contribution> Contributions;
		internal object[] ConfirmedFire, DisplayedFire;

		internal void Extend(CastEventKey? key, long frame, long until, NoitaEntity source, bool material)
		{
			if (key is not { } eventKey) {
				IndependentUntil = Math.Max(IndependentUntil, until);
				IndependentSource ??= source;
				IndependentRadiation = IndependentRadiation.Add(until, material);
				return;
			}
			var leases = Contributions ??= new();
			if (leases.TryGetValue(eventKey, out var old)) {
				leases[eventKey] = old with { Until = Math.Max(old.Until, until) };
				return;
			}
			leases.Add(eventKey, new(frame, until, source, material));
			Multiplayer.CastPredictionBridge.RetainFuture(eventKey);
		}

		internal CastEventKey? TickKey(long frame, string effect, int period, bool due)
		{
			if (Contributions == null) return null;
			bool delayed = effect == "ON_FIRE" && (Until >= frame || FireDamage > 0);
			CastEventKey? selected = null;
			foreach (var (key, lease) in Contributions) {
				if (lease.Until <= frame && !(delayed && selected == null && IndependentUntil < frame)) {
					Contributions.Remove(key);
					Multiplayer.CastPredictionBridge.ReleaseFuture(key);
					continue;
				}
				if (!due || selected.HasValue || IndependentUntil > frame) continue;
				uint age = (uint)Math.Max(0, frame - lease.Began);
				uint kind = effect == "ON_FIRE" ? 1u : effect == "POISON" ? 2u : 3u;
				selected = OwnerCastReconciliation.Link(key, key.Child((uint)CastEventSite.Status, age / (uint)period, kind));
			}
			return selected;
		}
		internal bool Drop(Predicate<CastEventKey> reject)
		{
			if (Contributions == null) return false;
			bool removed = false;
			foreach (var key in Contributions.Keys) if (reject(key)) {
				Contributions.Remove(key); Multiplayer.CastPredictionBridge.ReleaseFuture(key); removed = true;
			}
			return removed;
		}
		internal void Close() => Drop(static _ => true);
	}
	private static readonly Store Official = new();
	private static Store Of(NoitaEntity target) => target?.World is OwnerSpellWorld owner ? owner.StatusTable : Official;

	internal static void Reject(OwnerSpellWorld owner, Predicate<CastEventKey> reject)
	{
		foreach (var (target, effects) in owner.StatusTable) {
			foreach (var (effect, state) in effects) {
				if (!state.Drop(reject)) continue;
				state.Until = state.IndependentUntil;
				state.Source = state.IndependentSource;
				var remaining = state.IndependentRadiation;
				foreach (var lease in state.Contributions.Values) {
					state.Until = Math.Max(state.Until, lease.Until);
					state.Source ??= lease.Source;
					remaining = remaining.Add(lease.Until, lease.Material);
				}
				if (state.RadiationOrigins) state.RadiationSources = remaining;
				if (state.Until <= owner.Frame) {
					effects.Remove(effect);
					if (effect == "ON_FIRE") {
						if (state.ConfirmedFire != null) WriteFire(Electric.DamageModelOf(target), state.ConfirmedFire);
						else ClearIgnition(target, discardBuffer: true);
					}
				}
			}
			if (effects.Count == 0) owner.StatusTable.Remove(target);
		}
	}

	internal static Terraria.ModLoader.IO.TagCompound CaptureTransfer(NoitaEntity entity, NoitaEntity carrier)
	{
		if (!Of(entity).TryGetValue(entity, out var states)) return null;
		var list = new List<Terraria.ModLoader.IO.TagCompound>();
		foreach (var (effect, s) in states) {
			if (s.Source != null && s.Source != carrier && s.Source.Root != entity.Root)
				throw new System.IO.InvalidDataException("native status has an external damage source");
			list.Add(new() { ["effect"] = effect, ["until"] = s.Until, ["next"] = s.NextFire, ["frames"] = s.FireFrames,
				["health"] = s.FireHealth, ["damage"] = s.FireDamage,
				["radiationOrigins"] = s.RadiationOrigins, ["materialUntil"] = s.RadiationSources.Material, ["explicitUntil"] = s.RadiationSources.Explicit,
				["source"] = s.Source == null ? "" : s.Source == carrier ? "carrier" : s.Source.PersistentId.ToString() });
		}
		return new() { ["states"] = list };
	}
	internal static void RestoreTransfer(NoitaEntity entity, NoitaEntity carrier, Terraria.ModLoader.IO.TagCompound tag, long delta)
	{
		if (tag == null) return;
		var states = new Dictionary<string, State>();
		foreach (var t in tag.GetList<Terraria.ModLoader.IO.TagCompound>("states")) {
			string source = t.GetString("source");
			var who = source == "" ? null : source == "carrier" ? carrier : entity.World.Entities.Single(e => e.PersistentId.ToString() == source);
			long until = t.GetLong("until") == long.MaxValue ? long.MaxValue : t.GetLong("until") + delta;
			var radiation = new StatusSourceLifetime(t.ContainsKey("materialUntil") ? t.GetLong("materialUntil") : 0,
				t.ContainsKey("explicitUntil") ? t.GetLong("explicitUntil") : 0).Shift(delta);
			states.Add(t.GetString("effect"), new() { Until = until, IndependentUntil = until, IndependentSource = who,
				NextFire = t.GetLong("next") + delta, FireFrames = t.GetInt("frames"), FireHealth = t.GetInt("health"), FireDamage = t.GetDouble("damage"), Source = who,
				RadiationOrigins = t.ContainsKey("radiationOrigins") && t.GetBool("radiationOrigins"),
				RadiationSources = radiation, IndependentRadiation = radiation });
		}
		Of(entity).Add(entity, states);
		if (states.TryGetValue("ON_FIRE", out var fire))
			Electric.DamageModelOf(entity)?.Set("mFireDamageBufferedNextDeliveryFrame", unchecked((int)fire.NextFire));
	}
	internal static void ClearMaterialRadioactivity(NoitaEntity target)
	{
		if (target == null || !Of(target).TryGetValue(target, out var states) || !states.TryGetValue("RADIOACTIVE", out var state) || !state.RadiationOrigins) return;
		state.IndependentRadiation = state.IndependentRadiation.ClearMaterial();
		state.IndependentUntil = state.IndependentRadiation.Until;
		if (state.Contributions != null) {
			foreach (var (key, lease) in state.Contributions) if (lease.Material) {
				state.Contributions.Remove(key); Multiplayer.CastPredictionBridge.ReleaseFuture(key);
			}
		}
		state.RadiationSources = state.RadiationSources.ClearMaterial(); state.Until = state.RadiationSources.Until;
		if (state.Until <= target.World.Frame) {
			state.Close(); states.Remove("RADIOACTIVE");
			if (target.World is TWorld) CastCombatProfile.Invalidate(target);
			if (target is PlayerProxy player) player.Player.GetModPlayer<NoitaEffectsPlayer>().ForgetEffect("RADIOACTIVE");
		}
	}
	public static bool Handles(string effect) => effect is "ON_FIRE" or "POISON" or "RADIOACTIVE";
	public static bool Has(NoitaEntity target, string effect) => target != null && Of(target).TryGetValue(target, out var states) &&
		states.TryGetValue(effect, out State s) && s.Until > (target.World?.Frame ?? 0);
	public static void Clear()
	{
		foreach (var set in Official.Values) foreach (var status in set.Values) status.Close();
		Official.Clear(); Official.Targets.Clear(); Official.Active.Clear();
		NativeDamage.Clear();
	}
	public static void Forget(NoitaEntity target)
	{
		if (target != null) Forget(Of(target), target);
	}
	private static void Forget(Store table, NoitaEntity target)
	{
		if (table.Remove(target, out var states)) foreach (var state in states.Values) state.Close();
		if (table == Official) {
			NativeDamage.Forget(target);
			if (target is PlayerProxy or NpcProxy) {
				ClearIgnition(target, discardBuffer: true);
				StopFireEffectHolders(target);
			}
		}
	}

	private static void StopFireEffectHolders(NoitaEntity e)
	{
		if (e == null) return;
		foreach (NoitaComponent c in e.ComponentsOf("GameEffectComponent"))
			if (c.S("effect") == "ON_FIRE") c.Set("frames", 0);
		foreach (NoitaEntity child in e.Children)
			StopFireEffectHolders(child);
	}

	internal static bool IsHostOnlyNpc(NoitaEntity target) => target switch {
		NpcProxy { Npc.ModNPC: not (global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature) } => true,
		CastActor actor => actor.Combat.Has(CastCombatProfile.Traits.Npc) &&
			!actor.Combat.Has(CastCombatProfile.Traits.NativeNpc | CastCombatProfile.Traits.NativeMortal),
		_ => false,
	};

	private static bool HostPoisonImmune(NoitaEntity target) => target switch {
		NpcProxy hostNpc when IsHostOnlyNpc(hostNpc) => hostNpc.Npc.buffImmune[BuffID.Poisoned],
		CastActor actor => actor.Combat.Has(CastCombatProfile.Traits.HostPoisonImmune),
		_ => false,
	};

	internal static bool HostFireImmune(NoitaEntity target) => target switch {
		NpcProxy hostNpc when IsHostOnlyNpc(hostNpc) => hostNpc.Npc.buffImmune[BuffID.OnFire] && hostNpc.Npc.buffImmune[BuffID.OnFire3],
		CastActor actor => actor.Combat.Has(CastCombatProfile.Traits.HostFireImmune),
		_ => false,
	};

	internal static bool IsTransientPlayerStatusChild(NoitaEntity child)
	{
		if (child == null) return false;
		if (child.First("GameEffectComponent", includeDisabled: true) != null ||
			child.First<ElectrocutionAudio>(includeDisabled: true) != null)
			return true;
		string path = child.FilePath ?? "";
		return path.StartsWith("data/entities/misc/hitfx_", StringComparison.Ordinal) ||
			path.StartsWith("data/entities/misc/effect_", StringComparison.Ordinal) ||
			path.StartsWith("data/entities/misc/curse", StringComparison.Ordinal) ||
			path is "data/entities/misc/fireball_ray_enemy.xml" or
				"data/entities/misc/gravity_field_enemy.xml" or
				"data/entities/misc/gravity_field_enemy_short.xml" or
				"data/entities/misc/lightning_ray_enemy.xml" or
				"data/entities/misc/tentacle_ray_enemy.xml" or
				"data/entities/misc/neutralized.xml" or
				"data/entities/misc/sentry_target.xml" or
				"data/entities/misc/shieldshot_shield.xml";
	}

	private static bool HasTransientPlayerStatusChild(NoitaEntity proxy)
	{
		for (int i = 0; i < proxy.Children.Count; i++)
			if (IsTransientPlayerStatusChild(proxy.Children[i]))
				return true;
		return false;
	}

	internal static void ClearDeadPlayer(Player player, bool forceReset = false)
	{
		if (player == null) return;
		var effects = player.GetModPlayer<NoitaEffectsPlayer>();
		effects.ForgetEffect("ON_FIRE");
		effects.ForgetEffect("POISON");
		effects.ForgetEffect("RADIOACTIVE");
		var stainPlayer = player.GetModPlayer<StainPlayer>();
		stainPlayer.UpdateHeadEffects(default);
		stainPlayer.Clear();
		Stains.ForgetPlayer(player);
		ReadOnlySpan<int> clearBuffs = [
			BuffID.OnFire, BuffID.OnFire3, BuffID.Burning,
			ModContent.BuffType<NativeFireStatusBuff>(),
			ModContent.BuffType<NativeStatusBuff>(),
			ModContent.BuffType<NativeRadiationStatusBuff>(),
		];
		foreach (int b in clearBuffs) {
			if (b > 0 && player.FindBuffIndex(b) is >= 0 and var idx)
				player.DelBuff(idx);
		}
		if (TWorld.Instance?.PlayerEntityIfAny(player) is not { } proxy) {
			MeatBiomeRules.ClearDeadPlayer(player);
			return;
		}
		bool dirty = forceReset || !proxy.DeadCleaned || Official.ContainsKey(proxy) ||
			proxy.Tags.Contains("effect_CURSE") || HasTransientPlayerStatusChild(proxy);
		if (!dirty)
			return;
		MeatBiomeRules.ClearDeadPlayer(player);
		Forget(Official, proxy);
		ClearIgnition(proxy, discardBuffer: true);
		proxy.Tags.Remove("effect_CURSE");
		var dm = Electric.DamageModelOf(proxy);
		dm?.Set("mFireDurationFrames", 0);
		dm?.Set("mFireProbability", 100);
		dm?.Set("mFireTriedIgniting", false);
		dm?.Set("invincibility_frames", 0);
		if (proxy.World is TWorld tw) {
			if (proxy.Children.Count > 0) {
				for (int i = proxy.Children.Count - 1; i >= 0; i--) {
					NoitaEntity child = proxy.Children[i];
					if (IsTransientPlayerStatusChild(child))
						tw.Unload(child);
				}
			}
			for (int i = proxy.Components.Count - 1; i >= 0; i--) {
				NoitaComponent comp = proxy.Components[i];
				if (comp is { TypeName: "VariableStorageComponent" } && comp.S("name") == "projectile_who_shot")
					tw.RemoveComponent(comp);
			}
		}
		PlayerProxy.ResetDamageMultipliers(dm);
		proxy.DeadCleaned = true;
		CastCombatProfile.Invalidate(proxy);
	}
	private static readonly string[] FireFields = ["is_on_fire", "mIsOnFire", "mFireFramesLeft", "mFireDurationFrames",
		"mFireProbability", "mFireDamageBuffered", "mFireDamageBufferedNextDeliveryFrame"];
	private static void ReadFire(NoitaComponent component, object[] values)
	{
		for (int i = 0; i < FireFields.Length; i++) values[i] = component?.PeekRawField(FireFields[i]);
	}
	private static void WriteFire(NoitaComponent component, object[] values)
	{
		if (component == null) return;
		for (int i = 0; i < FireFields.Length; i++) {
			if (values[i] is { } value) component.Fields[FireFields[i]] = value;
			else component.Fields.Remove(FireFields[i]);
		}
	}
	private static void RememberFire(NoitaEntity target, State state)
	{
		if (target is not CastActor) return;
		state.ConfirmedFire = new object[FireFields.Length];
		ReadFire(Electric.DamageModelOf(target), state.ConfirmedFire);
	}
	internal readonly struct FireSample : IDisposable
	{
		private readonly NoitaComponent _component;
		private readonly object[] _displayed;
		internal FireSample(NoitaEntity target, NoitaComponent live, NoitaComponent incoming, bool geometry)
		{
			if (!geometry || target is not CastActor || live == incoming || live.TypeName != "DamageModelComponent" ||
				!Of(target).TryGetValue(target, out var states) || !states.TryGetValue("ON_FIRE", out var state) || state.ConfirmedFire == null) return;
			_component = live; _displayed = state.DisplayedFire ??= new object[FireFields.Length];
			ReadFire(live, _displayed);
			ReadFire(incoming, state.ConfirmedFire);
		}
		public void Dispose() { if (_component != null) WriteFire(_component, _displayed); }
	}
	internal static bool CanWatchFire(NoitaEntity target)
	{
		if (target?.World is not SpellWorld world || !world.IsPrivateCast && !Authority.Write() || !target.Alive || target.Dying ||
			HostFireImmune(target)) return false;
		if (target is not CastActor actor || !actor.Combat.NativeActive("ON_FIRE") ||
			Of(target).TryGetValue(target, out var effects) && effects.ContainsKey("ON_FIRE")) return true;
		actor.AwaitOngoingStatus("ON_FIRE", CastEvents.Current);
		return false;
	}

	internal static void WatchFire(NoitaEntity target, int? refreshed = null, NoitaEntity source = null)
	{
		if (!CanWatchFire(target)) return;
		var table = Of(target);
		if (!table.TryGetValue(target, out var effects)) table.Add(target, effects = new());
		bool exists = effects.TryGetValue("ON_FIRE", out var state);
		if (exists && !refreshed.HasValue) return;
		if (!exists) {
			effects.Add("ON_FIRE", state = new());
			RememberFire(target, state);
			if (target.World is TWorld) CastCombatProfile.Invalidate(target);
		}
		var key = CastEvents.Current;
		if (key == null && Multiplayer.CastPredictionBridge.TryKey(target, out var birth)) key = birth;
		var holder = target.World.UpdatedComponent as GameEffectBehaviour;
		if (!refreshed.HasValue && holder != null && holder.Entity.Root == target &&
			Multiplayer.CastPredictionBridge.TryKey(holder.Entity, out var holderBirth)) key = holderBirth;
		var dm = Electric.DamageModelOf(target);
		int frames = refreshed ?? (holder?.Entity.Root == target ? holder.I("frames", -1) : dm?.I("mFireFramesLeft") ?? 0);
		long frame = target.World.Frame, until = frames < 0 ? long.MaxValue : frame + Math.Max(1, frames);
		state.Extend(key, frame, until, source, false);
		state.Until = Math.Max(state.Until, until);
		state.Source ??= source;
	}

	private static void ClearIgnition(NoitaEntity target, bool discardBuffer = false)
	{
		var dm = Electric.DamageModelOf(target);
		dm?.Set("is_on_fire", false);
		dm?.Set("mIsOnFire", false);
		dm?.Set("mFireFramesLeft", 0);
		if (discardBuffer) dm?.Set("mFireDamageBuffered", 0f);
	}

	public static void PutOut(NoitaEntity target)
	{
		if (target != null && Of(target).TryGetValue(target, out var states) && states.TryGetValue("ON_FIRE", out State s)) {
			s.Until = target.World.Frame; s.FireFrames = 0;
			if (target.World is TWorld) CastCombatProfile.Invalidate(target);
			ClearIgnition(target);
		}
		if (target is PlayerProxy p) p.Player.GetModPlayer<NoitaEffectsPlayer>().ForgetEffect("ON_FIRE");
		StopFireEffectHolders(target);
	}
	private static bool Effect(NoitaEntity e, string effect) => e switch {
		PlayerProxy p => p.Player.GetModPlayer<NoitaEffectsPlayer>().Has(effect),
		NpcProxy n => n.Npc.GetGlobalNPC<NoitaEffectsNPC>().Has(e, effect),
		_ => Electric.HasEffect(e, effect),
	};

	internal static float? FireHudAmount(NoitaEntity target)
	{
		NoitaComponent dm = Electric.DamageModelOf(target);
		if (dm?.B("mIsOnFire") != true || dm.I("mFireDurationFrames") is not (> 0 and var duration))
			return null;
		return Math.Clamp(dm.I("mFireFramesLeft") / (float)duration, 0f, 1f);
	}

	public static bool Apply(NoitaEntity target, string effect, int frames, NoitaEntity source = null, int? fireFrames = null, bool materialIgnition = false, bool materialStatus = false)
	{
		if (!Handles(effect)) return false;
		if (target?.World is not SpellWorld world || !world.IsPrivateCast && !Authority.Write() || !target.Alive ||
			PlayerCessation.IsAbsent(target) || frames==0) return true;
		if (target is CastActor actor && (actor.Combat.Has(CastCombatProfile.Traits.Dead|CastCombatProfile.Traits.Absent) ||
			effect=="ON_FIRE" && actor.Combat.Wards("fire") || materialStatus && effect=="RADIOACTIVE" && actor.Combat.Has(CastCombatProfile.Traits.RadiationWard))) return true;
		if (effect == "POISON" && HostPoisonImmune(target) || effect == "ON_FIRE" && HostFireImmune(target)) return true;
		if (target is PlayerProxy protectedPlayer) {
			var perks = protectedPlayer.Player.GetModPlayer<LitePerkPlayer>();
			if (perks.PreventsStatus(effect) || materialStatus && effect == "RADIOACTIVE" && perks.RadioactiveMaterialWard) return true;
		}
		var origin = CastEvents.Current;
		if (world.UpdatedComponent is GameEffectBehaviour holder && holder.Entity.Root == target.Root && holder.S("effect") == effect &&
			Multiplayer.CastPredictionBridge.TryKey(holder.Entity, out var birth)) origin = birth;
		var table = Of(target);
		if (!table.TryGetValue(target, out var states) || !states.TryGetValue(effect, out var s)) {
			if (target is CastActor sampled && sampled.Combat.NativeActive(effect)) {
				// Its source, accrued fire debt or material/explicit radiation may belong to another player.
				// Existing payments remain owned by that sampled state. Only its dependent HP reads wait.
				sampled.AwaitOngoingStatus(effect, origin);
				return true;
			}
			if (states == null) table.Add(target, states = new());
			states.Add(effect, s = new());
			if (effect == "ON_FIRE") RememberFire(target, s);
			if (!world.IsPrivateCast) CastCombatProfile.Invalidate(target);
		}
		long until = frames < 0 ? long.MaxValue : target.World.Frame + frames;
		s.Extend(origin, world.Frame, until, source, materialStatus);
		if ((target is NpcProxy or PlayerProxy || target is CastActor { HostSlot:>=0 }) && effect == "RADIOACTIVE") {
			if (!s.RadiationOrigins) { s.RadiationOrigins = true; s.RadiationSources = new(0, s.Until); }
			s.RadiationSources = s.RadiationSources.Add(until, materialStatus);
			s.Until = s.RadiationSources.Until;
		}
		else s.Until = Math.Max(s.Until, until);
		s.Source ??= source;
		if (effect == "ON_FIRE") {
			var dm = Electric.DamageModelOf(target);
			int requested = fireFrames ?? frames;
			s.FireFrames = Math.Max(dm?.I("mFireFramesLeft") ?? 0, requested < 0 ? int.MaxValue : requested);
			dm?.Set("is_on_fire", true);
			dm?.Set("mFireFramesLeft", s.FireFrames);
			if (materialIgnition) dm?.Set("mFireDurationFrames", s.FireFrames);
		}
		if (target is PlayerProxy p) p.Player.GetModPlayer<NoitaEffectsPlayer>().Apply(effect, frames);
		return true;
	}

	internal static void Tick(OwnerSpellWorld owner = null)
	{
		if (owner == null && !Authority.Write()) return;
		var table = owner?.StatusTable ?? Official;
		if (table.Count == 0) return;
		// A payment can call Lua, kill a holder or add a different status. Snapshot the iteration order
		// once per batch without allocating a per-actor array on every simulation tick.
		table.Targets.Clear(); table.Targets.AddRange(table);
		foreach (var (target, effects) in table.Targets) {
			if (!table.TryGetValue(target, out var current) || current != effects) continue;
			bool dead = !target.Alive || target is CastActor a && a.Combat.Has(CastCombatProfile.Traits.Dead) ||
				target is PlayerProxy p && (p.Player.dead || !p.Player.active) || target is NpcProxy n && (!n.Npc.active || n.Npc.life <= 0);
			if (dead) { Forget(table, target); continue; }
			if (target is PlayerProxy wearer && wearer.Player.GetModPlayer<LitePerkPlayer>().RadioactiveMaterialWard ||
				target is CastActor wearerSample && wearerSample.Combat.Has(CastCombatProfile.Traits.RadiationWard))
				ClearMaterialRadioactivity(target);
			long frame = target.World.Frame;
			table.Active.Clear(); table.Active.AddRange(effects);
			foreach (var (effect, state) in table.Active) {
				if (!effects.TryGetValue(effect, out var live) || live != state) continue;
				bool allergy = effect == "RADIOACTIVE" && Effect(target, "ALLERGY_RADIOACTIVE");
				int period = effect == "ON_FIRE" ? 1 : allergy ? 45 : 90;
				bool due = effect == "ON_FIRE" || (frame + target.Id) % period == 0;
				var tickKey = state.TickKey(frame, effect, period, due);
				using var phase = new CastEvents.Scope(tickKey);
				try {
					if (target is PlayerProxy protectedPlayer && protectedPlayer.Player.GetModPlayer<LitePerkPlayer>().PreventsStatus(effect) ||
						target is CastActor protectedActor && effect == "ON_FIRE" && protectedActor.Combat.Wards("fire") ||
						effect == "POISON" && HostPoisonImmune(target) ||
						effect == "ON_FIRE" && HostFireImmune(target)) {
						if (effect == "ON_FIRE") PutOut(target);
						if (target is PlayerProxy player) player.Player.GetModPlayer<NoitaEffectsPlayer>().ForgetEffect(effect);
						state.Close(); effects.Remove(effect);
						if (target.World is TWorld) CastCombatProfile.Invalidate(target);
						continue;
					}
					if (effect == "ON_FIRE") {
						if (!TickFire(target, state, frame)) {
							state.Close(); effects.Remove(effect);
							if (target.World is TWorld) CastCombatProfile.Invalidate(target);
						}
						continue;
					}
					if (state.Until <= frame) {
						state.Close(); effects.Remove(effect);
						if (target.World is TWorld) CastCombatProfile.Invalidate(target);
						if (target is PlayerProxy expired) expired.Player.GetModPlayer<NoitaEffectsPlayer>().ForgetEffect(effect);
						continue;
					}
					if (target is PlayerProxy kept) kept.Player.GetModPlayer<NoitaEffectsPlayer>().Apply(effect, 2);
					if (due) {
						NativeDamage.RequireSettledHealth(target);
						double amount = StatusDamageRules.Poison(frame, target.Id, NativeDamage.Hp(target), NativeDamage.MaxHp(target), allergy,
							clampHostNpcMaxHp: IsHostOnlyNpc(target));
						// The native pass sends poison's periodic damage message with an empty responsible entity and plays game_effect/poison/tick.
						if (effect == "POISON") {
							NativeDamage.ApplyPoisonTick(target, amount, state.Source);
							if (amount > 0 && target.World is TWorld world && Main.netMode != NetmodeID.MultiplayerClient &&
								target.Alive && !target.Dying && Audio.NativeAudioSystem.CanPublish) {
								const string cue = "game_effect/poison/tick";
								world.AccountVoiceStart(cue, target);
								using var presentation = new CastEvents.Scope(null);
								Audio.NativeAudioSystem.TryPlay("data/audio/Desktop/misc.bank", cue, target.X, target.Y, null);
							}
						}
						else NativeDamage.Apply(target, amount, "radioactive", state.Source, cause: "$damage_radioactive");
					}
				}
				catch (Exception ex) when (owner != null && tickKey.HasValue) { OwnerCastReconciliation.Suspend(tickKey.Value, ex); }
			}
			if (effects.Count == 0) table.Remove(target);
		}
		table.Targets.Clear(); table.Active.Clear();
	}

	private static bool TickFire(NoitaEntity target, State state, long frame)
	{
		NoitaComponent dm = Electric.DamageModelOf(target);
		if (dm == null) return false;
		if (!dm.Enabled) return true;
		NoitaComponent holder = StatusDamageRules.FireHolder(target);
		// The native pass reads is_on_fire, then publishes mIsOnFire before reducing the lifetime.
		bool burning = NoitaComponent.ToBool(dm.PeekRawField("is_on_fire"));
		state.FireFrames = dm.I("mFireFramesLeft");
		state.FireHealth = dm.I("mFireProbability", 100);
		state.FireDamage = dm.F("mFireDamageBuffered", (float)state.FireDamage);
		state.NextFire = dm.I("mFireDamageBufferedNextDeliveryFrame");
		if (!burning && holder != null) {
			state.FireFrames = holder.I("frames", -1);
			burning = true;
		}
		if (burning && state.FireFrames != 0 && HostWetExtinguishes(target)) {
			PutOut(target);
			burning = false;
		}
		bool published = burning;
		if (NoitaComponent.ToBool(dm.PeekRawField("mIsOnFire")) != burning) state.FireHealth = 50;
		dm.Set("mIsOnFire", published);
		if (burning) {
			holder ??= StatusDamageRules.LoadFire(target);
			holder?.Set("frames", state.FireFrames);
			Burn(target, state, dm);
			burning = state.FireFrames > 0 && state.FireHealth > 0;
			if (!burning) {
				state.FireFrames = state.FireHealth = 0;
				holder?.Set("frames", 0);
			}
		}
		state.Until = burning ? long.MaxValue : frame;
		if (state.FireDamage > 0 && frame >= state.NextFire) {
			DeliverFire(target, state);
			if (target is not (PlayerProxy or CastActor { PlayerActor: true }))
				state.NextFire = frame + 9 + (((SpellWorld)target.World).RollEngine15() & 3);
		}
		dm.Set("is_on_fire", burning);
		dm.Set("mFireFramesLeft", state.FireFrames);
		dm.Set("mFireProbability", state.FireHealth);
		dm.Set("mFireDamageBuffered", (float)state.FireDamage);
		dm.Set("mFireDamageBufferedNextDeliveryFrame", unchecked((int)state.NextFire));
		if (target is PlayerProxy player) {
			var effects = player.Player.GetModPlayer<NoitaEffectsPlayer>();
			if (burning) effects.Apply("ON_FIRE", 2);
			else effects.ForgetEffect("ON_FIRE");
		}
		return published || state.FireDamage > 0;
	}

	private static bool HostWetExtinguishes(NoitaEntity target)
	{
		bool Published(string effect) => target is CastActor actor ? actor.Combat.HasEnvironment(effect) : Effect(target, effect);
		bool OnlyOnHost(string effect, bool extra = false) =>
			(extra || Published(effect)) && !Core.Physics.CreatureAllegiance.HasEffect(target, effect);
		bool wet = target switch {
			PlayerProxy player => player.Player.HasBuff(BuffID.Wet),
			NpcProxy npc => npc.Npc.HasBuff(BuffID.Wet),
			_ => false,
		};
		return target is PlayerProxy or NpcProxy or CastActor { HostSlot: >= 0 } &&
			(OnlyOnHost("WET", wet) || OnlyOnHost("BLOODY") || OnlyOnHost("JARATE"));
	}

	private static void Burn(NoitaEntity target, State s, NoitaComponent dm)
	{
		int count = Math.Max(0, dm.I("fire_how_much_fire_generates", 4)), liquid = 0;
		bool fire = false;
		var cells = target.World is OwnerSpellWorld owner ? Multiplayer.TerrainPrediction.SimulationMatter ?? owner.Cells : Electric.CellsFor(target.World);
		if (target.World is SpellWorld world && cells?.Rules is { } rules) {
			var (x0, y0, x1, y1) = StatusDamageRules.FireSampleBounds(target);
			for (int i = 0; i < count; i++) {
				float ry = world.RollEngineUnit(), rx = world.RollEngineUnit();
				int y = (int)(target.Y + (ry * (y1 - y0) + y0)), x = (int)(target.X + (rx * (x1 - x0) + x0));
				ushort m = cells.MaterialAt(x, y, out bool occupied);
				if (!occupied) { m = rules.Id("spark"); if (m > 0) cells.Set(x, y, m); }
				if (m > 0 && cells.SampleBurningCell(x, y)) fire = true;
				else if (m > 0 && rules.LiquidCell[m]) liquid++;
			}
		}
		s.FireHealth = StatusDamageRules.FireHealth(s.FireHealth, count, fire, liquid);
		var (protects, oiled) = target is CastActor sampled
			? (sampled.Combat.Has(CastCombatProfile.Traits.FireStain), sampled.Combat.Has(CastCombatProfile.Traits.OilStain))
			: Cells.Stains.FireLayers(target);
		if (fire && dm.F("fire_damage_amount", .2f) != 0) {
			// The damage model pass samples its own single-precision step delta. Non-native Terraria host NPCs cap ON_FIRE's
			// max-HP basis so high-HP host bosses cannot be AFK-burned by % max HP.
			float rawMaxHp = (float)NativeDamage.MaxHp(target);
			float effectiveMaxHp = IsHostOnlyNpc(target) ? Math.Min(StatusDamageRules.HostNpcStatusMaxHpCap, rawMaxHp) : rawMaxHp;
			float tickDamage = Math.Max(.8f, effectiveMaxHp) * .02f * NoitaScale.EntityDelta * NpcControlPolicy.FireDamageMultiplier(oiled);
			s.FireDamage = (float)s.FireDamage + (target is PlayerProxy or CastActor { PlayerActor: true } ? tickDamage : tickDamage * 2);
		}
		s.FireFrames -= NpcControlPolicy.FireFramesDecay(protects, oiled);
	}

	private static void DeliverFire(NoitaEntity target, State state)
	{
		// The native pass creates a fresh damage message at the burning target with an empty shooter and projectile.
		NativeDamage.ApplyAttributed(target, state.FireDamage, "fire", cause: "$damage_fire", dpsSource: state.Source);
		state.FireDamage = 0;
	}
}

public abstract class NativeStatusIcon : NoitaGift
{
	protected abstract string Status { get; }
	protected virtual string NativeName => Status.ToLowerInvariant();
	protected override string NoitaIcon => $"data/ui_gfx/status_indicators/{NativeName}.png";

	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		Main.debuff[Type] = true;
	}

	internal virtual float? Amount(Player player) => Stains.HudFill(Stains.HudValues(player, Status));

	public override bool PreDraw(SpriteBatch spriteBatch, int buffIndex, ref BuffDrawParams drawParams) =>
		!UI.NativeStatusSidebar.Shows(Main.LocalPlayer, Status) && base.PreDraw(spriteBatch, buffIndex, ref drawParams);

	protected override (Texture2D Texture, float Amount)? HudFill(Player player, Texture2D icon) =>
		Amount(player) is { } amount ? (icon, amount) : null;

	public override void ModifyBuffText(ref string name, ref string tip, ref int rare)
	{
		if (NoitaRuntime.Statuses?[Status]?.UiName is { Length: > 0 } key) {
			name = NoitaRuntime.T(key);
			tip = NoitaRuntime.T("$statusdesc_" + NativeName);
		}
	}
}

public sealed class NativeStatusBuff : NativeStatusIcon
{
	protected override string Status => "POISONED";
}

public sealed class NativeRadiationStatusBuff : NativeStatusIcon
{
	protected override string Status => "RADIOACTIVE";
}

public sealed class NativeFireStatusBuff : NativeStatusIcon
{
	protected override string Status => "ON_FIRE";
	internal override float? Amount(Player player) => player.GetModPlayer<NoitaEffectsPlayer>().FireHudAmount();
}
