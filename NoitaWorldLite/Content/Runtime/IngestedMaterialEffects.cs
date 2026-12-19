using System;
using System.Collections.Generic;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

internal sealed class IngestedMaterialEffects
{
	private struct Entry
	{
		internal IngestionDose Dose;
		internal IngestionDose PriorDose;
		internal IngestionDose PreviousHud;
		internal NoitaEntity Holder;
	}

	private readonly Entry[] _entries = new Entry[MaterialIngestionHud.KindCount];

	internal static bool SharesStainHolder(string id) => id is
		"TELEPORTATION" or "UNSTABLE_TELEPORTATION" or "CONFUSION" or "WORM_ATTRACTOR" or "WEAKNESS" or
		"HP_REGENERATION" or "CHARM";

	private static bool UsesPreviousDose(string id) => SharesStainHolder(id) || EffectFumes.Handles(id) ||
		id is IngestionDose.CurseCloud or IngestionDose.PolymorphProtection;

	internal IngestionDose Dose(int kind) => _entries[kind].Dose;
	internal IngestionDose Hud(int kind, uint tick) => UsesPreviousDose(MaterialIngestionHud.Id(kind))
		? _entries[kind].PreviousHud : IngestionEffectHolder.Hud(_entries[kind].Dose, _entries[kind].Holder, tick);
	internal bool Active(int kind) => _entries[kind].Holder is { Alive: true } holder &&
		holder.First<GameEffectBehaviour>()?.I("frames") is > 0 or < 0;

	internal (int Frames, int Gap) Recharge(int kind, uint tick)
	{
		ref Entry entry = ref _entries[kind];
		if (entry.Holder is not { Alive: true } holder ||
			holder.First<GameEffectBehaviour>()?.I("frames") is not (>= 0 and var left)) return default;
		int doseFrames = (int)Math.Min(WandTimer.MaxFrames, Math.Ceiling(entry.Dose.At(tick) * 60));
		return WandRechargeWindow.IngestionWindow(doseFrames, left);
	}

	internal void Drink(int kind, uint tick, double cells, float amount, ushort material)
	{
		ref Entry entry = ref _entries[kind];
		if (UsesPreviousDose(MaterialIngestionHud.Id(kind)) && entry.Dose.SampledAt != tick)
			entry.PriorDose = entry.Dose;
		entry.Dose = entry.Dose.Drink(tick, cells, amount, material);
	}

	internal void ClearDose(int kind) => _entries[kind].Dose = _entries[kind].PriorDose = default;

	internal bool Update(TWorld world, PlayerProxy owner, uint tick, bool absent, bool iron)
	{
		bool any = false;
		for (int kind = 0; kind < _entries.Length; kind++) {
			ref Entry entry = ref _entries[kind];
			string id = MaterialIngestionHud.Id(kind);
			bool shared = SharesStainHolder(id);
			float stain = shared ? Stains.Value(owner.Player, id) : 0;
			if (entry.Dose == default && entry.Holder == null && stain < SpriteStains.On) continue;
			if (shared && !absent) UpdateSharedHolder(world, owner, ref entry, id, tick, stain, iron);
			else {
				entry.PreviousHud = default;
				StatusList statuses = NoitaRuntime.Statuses;
				StatusInfo status = entry.Dose.ActiveStatus(statuses, id, tick);
				if (absent || iron && status?.Harmful == true) IngestionEffectHolder.Stop(ref entry.Holder);
				else {
					if (id == IngestionDose.CurseCloud) UpdateCurseCloud(world, owner, status, ref entry.Holder);
					else IngestionEffectHolder.Update(world, owner, entry.Dose, status, tick, ref entry.Holder);
					if (UsesPreviousDose(id) && !(iron && statuses?[id]?.Harmful == true))
						entry.PreviousHud = HudBefore(DoseBefore(entry, tick), tick);
				}
			}
			if (entry.Dose.At(tick) <= 0) entry.Dose = default;
			any |= entry.Dose != default || entry.Holder != null;
		}
		return any;
	}

	private static void UpdateCurseCloud(TWorld world, PlayerProxy owner, StatusInfo status, ref NoitaEntity holder)
	{
		if (holder?.Alive != true) holder = null;
		if (status is not { EffectEntity.Length: > 0 }) {
			if (holder?.First<GameEffectBehaviour>() is { } effect && effect.I("frames") < 0) effect.Set("frames", 1);
			return;
		}
		if (holder?.FilePath == status.EffectEntity && holder.First<GameEffectBehaviour>()?.I("frames") < 0) return;
		(float, float)? at = holder == null ? null : (holder.X, holder.Y);
		IngestionEffectHolder.Stop(ref holder);
		holder = IngestionEffectHolder.Spawn(world, owner, status.EffectEntity, "caused_by_ingestion", origin: at);
	}

	private static void UpdateSharedHolder(TWorld world, PlayerProxy owner, ref Entry entry, string id, uint tick, float stain, bool iron)
	{
		StatusList statuses = NoitaRuntime.Statuses;
		IngestionDose dose = DoseBefore(entry, tick);
		if (iron && statuses?[id]?.Harmful == true) dose = default;
		entry.PreviousHud = HudBefore(dose, tick);
		StatusInfo doseStatus = dose.ActiveStatus(statuses, id, tick);
		StatusInfo desired = doseStatus ?? (stain >= SpriteStains.On ? statuses?.AtStainAmount(id, stain) : null);
		IngestionEffectHolder.UpdateShared(world, owner, desired, doseStatus != null, ref entry.Holder);
	}

	private static IngestionDose DoseBefore(in Entry entry, uint tick) => entry.Dose.SampledAt == tick ? entry.PriorDose : entry.Dose;

	// The HUD reads the previous update's dosage independently of the holder's countdown.
	private static IngestionDose HudBefore(IngestionDose dose, uint tick)
	{
		uint previous = unchecked(tick - 1);
		return new(dose.At(previous), tick, dose.CauseAt(previous));
	}

	internal static MaterialIngestionHud[] Sample(IngestedMaterialEffects effects, uint tick, int killFrames, List<MaterialIngestionHud> polymorph,
		ushort mammi = 0)
	{
		List<MaterialIngestionHud> active = null;
		if (effects != null)
			for (int kind = 0; kind < effects._entries.Length; kind++) {
				IngestionHud hud = IngestionHud.Sample(effects.Hud(kind, tick), tick);
				if (hud.Frames > 0) (active ??= new()).Add(new((byte)kind, hud));
			}
		if (killFrames > 0) (active ??= new()).Add(new(MaterialIngestionHud.KillRecharge, new(killFrames, default)));
		if (polymorph is { Count: > 0 }) (active ??= new()).AddRange(polymorph);
		if (mammi != 0) (active ??= new()).Add(new(MaterialIngestionHud.Mammi, new(1, new(mammi, false))));
		return active?.ToArray();
	}

	internal void Clear()
	{
		foreach (ref Entry entry in _entries.AsSpan()) IngestionEffectHolder.Stop(ref entry.Holder);
	}
}
