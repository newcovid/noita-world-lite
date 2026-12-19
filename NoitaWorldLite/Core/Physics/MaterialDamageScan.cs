using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>DamageModel's per-material totals, delivered in material order.</summary>
internal sealed class MaterialDamageScan
{
	internal readonly record struct ContactProtection(ushort Material, float DamageScale, Action<NoitaComponent> Ignite);
	internal readonly record struct Sample(int Actor, int Frame, ushort Material, int Cells, int Minimum, float Before, float After);
	internal static Action<Sample> Sampled = null;
	internal readonly record struct FireSample(int Actor, int Frame, int Weight, int Draws, bool Tried, double Before, double After);
	internal static Action<FireSample> FireSampled = null;

	private sealed record Profile(int[] Ids, float[] Rates, int[] Slots);
	private static readonly ConditionalWeakTable<NoitaMaterials, Dictionary<(string, string), Profile>> Profiles = new();
	private Profile _profile;
	private NoitaMaterials _rules;
	private string _names, _rates;
	private float[] _pending, _sum;
	private int[] _counts;

	private void Bind(NoitaComponent damage, NoitaMaterials rules)
	{
		string names = damage.S("materials_that_damage", "acid"), rates = damage.S("materials_how_much_damage", "0.1");
		if (ReferenceEquals(_rules, rules) && _names == names && _rates == rates) return;
		_rules = rules; _names = names; _rates = rates;
		var profiles = Profiles.GetOrCreateValue(rules);
		if (!profiles.TryGetValue((names, rates), out var next)) {
			string[] materials = names.Split(',', StringSplitOptions.TrimEntries), values = rates.Split(',', StringSplitOptions.TrimEntries);
			var configured = new Dictionary<int, float>();
			for (int i = 0; i < materials.Length; i++)
				if (rules.Id(materials[i]) is var id and > 0) configured[id] = i < values.Length ? NoitaComponent.ToFloat(values[i], 0) : 0;
			int[] ids = new int[configured.Count], slots = new int[rules.Table.Count];
			float[] amounts = new float[ids.Length]; int slot = 0;
			// The native pass walks the populated DamageModel vector in original material factory order.
			foreach (var (id, rate) in configured.OrderBy(entry => rules.Defs[entry.Key].ThermalResolveOrder).ThenBy(entry => entry.Key)) {
				ids[slot] = id; amounts[slot] = rate; slots[id] = ++slot;
			}
			profiles[(names, rates)] = next = new(ids, amounts, slots);
		}
		var old = _profile; var pending = _pending;
		_profile = next;
		_pending = new float[next.Ids.Length]; _counts = new int[next.Ids.Length]; _sum = new float[next.Ids.Length];
		if (old != null) for (int i = 0; i < next.Ids.Length; i++) {
			int id = next.Ids[i];
			if (id < old.Slots.Length && old.Slots[id] is var was and > 0) _pending[i] = pending[was - 1];
		}
	}

	internal static void Forget(NoitaComponent damage)
	{
		if (damage != null) damage.MaterialScanState = null;
	}

	internal static void Update(NoitaComponent damage, CellWorld world, float x, float y, ushort exempt,
		Action<NoitaComponent, ushort, float> deliver, ushort secondExempt = 0, Action<NoitaComponent> ignite = null,
		bool processMaterials = true, ContactProtection protection = default)
	{
		if (!damage.Enabled) return;
		bool materialDamage = processMaterials && damage.B("materials_damage", true);
		if (!materialDamage && ignite == null) return;
		var state = materialDamage ? (damage.MaterialScanState ??= new MaterialDamageScan()) : null;
		state?.Bind(damage, world.Rules);
		var profile = state?._profile;
		bool hasRates = profile?.Ids.Length > 0;
		int frame = unchecked((int)damage.World.Frame);
		if (DamageModelCellScan.Due(damage)) {
			if (hasRates) { Array.Clear(state._sum); Array.Clear(state._counts); }
			bool eligible = ignite != null && damage.F("fire_probability_of_ignition", .5f) != 0;
			bool contact = false, tried = false, ordinaryIgnition = false;
			int weight = 0, draws = 0;
			double beforeRolls = world.DamageModelRandom;
			for (int row = (int)(y - 12); (eligible || hasRates) && row <= (int)(y + 4); row++)
				for (int col = (int)(x - 2); col <= (int)(x + 2); col++) {
					var rigid = world.RigidAt(col, row);
					ushort m = rigid?.Material ?? world.MaterialAt(col, row);
					if (m == 0) continue;
					m = world.Rules.EffectiveOf(m);
					bool protectedMaterial = m == protection.Material;
					if (protectedMaterial && protection.DamageScale == 0) continue;
					if (eligible) {
						int slots = world.IgnitionWeight(col, row, m, rigid, out int heat);
						weight += slots;
						// The native pass draws on every eligible cell after the threshold, including after a successful roll.
						if (slots != 0 && weight > 4) {
							draws++;
							if (NoitaRandom.Range(ref world.DamageModelRandom, 0, 100) < heat) {
								tried = true;
								ordinaryIgnition |= !protectedMaterial;
							}
						}
					}
					if (!hasRates) continue;
					int k = profile.Slots[m] - 1;
					if (k < 0 || m == exempt || m == secondExempt) continue;
					contact = true;
					state._counts[k]++;
					state._sum[k] += protectedMaterial ? profile.Rates[k] * protection.DamageScale : profile.Rates[k];
				}
			if (ignite != null && tried != damage.B("mFireTriedIgniting")) damage.Set("mFireTriedIgniting", tried);
			if (tried || contact) damage.Set("mLastMaterialDamageFrame", frame);
			if (tried) (ordinaryIgnition ? ignite : protection.Ignite ?? ignite)(damage);
			if (ignite != null) FireSampled?.Invoke(new(damage.Entity.Id, frame, weight, draws, tried, beforeRolls, world.DamageModelRandom));
			if (contact) {
				int minimum = damage.I("material_damage_min_cell_count", 4);
				for (int i = 0; i < state._pending.Length; i++) {
					float before = state._pending[i];
					if (state._counts[i] >= minimum) state._pending[i] += state._sum[i];
					Sampled?.Invoke(new(damage.Entity.Id, frame, (ushort)profile.Ids[i], state._counts[i], minimum, before, state._pending[i]));
				}
			}
		}
		if (!hasRates || unchecked((uint)(frame + damage.Entity.Id)) % 15 != 0) return;
		for (int i = 0; i < state._pending.Length; i++) {
			float amount = state._pending[i];
			if (amount == 0) continue;
			state._pending[i] = 0;
			deliver(damage, (ushort)profile.Ids[i], amount);
		}
	}
}
