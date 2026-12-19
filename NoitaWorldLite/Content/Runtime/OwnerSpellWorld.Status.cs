using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class CastActor
{
	internal readonly Dictionary<CastEventKey, (string Effect, long Until)> LocalStatus = new();
	internal readonly HashSet<CastEventKey> WaitingStatus = new(), StatusReceived = new();
	internal readonly Dictionary<CastEventKey, string> OngoingStatuses = new();
	internal void AwaitOngoingStatus(string effect, CastEventKey? origin)
	{
		if (origin is { } key && World is OwnerSpellWorld owner && owner.MayHit(key)) OngoingStatuses[key] = effect;
	}
	internal bool AwaitsStatusPayment()
	{
		long frame = World.Frame, sampled = LastSample;
		if (frame <= sampled) return false;
		foreach (var effect in OngoingStatuses.Values) {
			if (!Combat.NativeActive(effect)) continue;
			if (effect == "ON_FIRE") return true;
			int interval = effect == "RADIOACTIVE" && Electric.HasEffect(this, "ALLERGY_RADIOACTIVE") ? 45 : 90;
			if ((frame + Id) / interval > (sampled + Id) / interval) return true;
		}
		return false;
	}
	internal bool HasLocalEffect(string effect)
	{
		if (NativeStatuses.Has(this, effect) || Combat?.NativeActive(effect) == true || Combat?.HasEnvironment(effect) == true) return true;
		foreach (var mark in LocalStatus.Values) if (mark.Effect == effect && mark.Until > World.Frame) return true;
		return false;
	}
}

internal sealed partial class OwnerSpellWorld
{
	internal static bool NeedsHostEffect(string effect) => effect.StartsWith("POLYMORPH", StringComparison.Ordinal) ||
		effect is "TELEPORTATION" or "UNSTABLE_TELEPORTATION" || effect == DirectStatusProjection.EnemyTeleportFile;
	internal void ExpectHostEffect(NoitaEntity target, string effect)
	{
		if (target is CastActor actor && CastEvents.Current is { } key && MayHit(key) && !actor.StatusReceived.Contains(key))
			actor.WaitingStatus.Add(key);
	}
	internal void ApplyStatus(CastActor actor, string effect, int frames, bool componentOwned)
	{
		if (frames == 0) return;
		if (NeedsHostEffect(effect)) { ExpectHostEffect(actor, effect); return; }
		if (effect == "ON_FIRE" && actor.Combat.Wards("fire") || effect == "ELECTROCUTION" && actor.Combat.Wards("electricity")) return;
		if (componentOwned || CastEvents.Current is not { } key || !MayHit(key)) return;
		long until = frames < 0 ? long.MaxValue : Frame + Math.Max(1, frames);
		actor.LocalStatus[key] = (effect, until);
	}
	internal void StatusKnown(CastEventKey key, int id, Guid generation, long frame, CastActorPose pose)
	{
		PoseActor(frame, id, generation, pose);
		if (Get(id) is CastActor actor && actor.PersistentId == generation)
		{
			actor.WaitingStatus.Remove(key);
			if (MayHit(key)) actor.StatusReceived.Add(key);
		}
		else Pending(id, generation).Status.Add(key);
	}
	private static void ForgetStatuses(CastActor actor, Predicate<CastEventKey> remove, bool settled = false)
	{
		actor.WaitingStatus.RemoveWhere(remove); actor.StatusReceived.RemoveWhere(remove);
		foreach (var (key, effect) in actor.OngoingStatuses)
			if (!actor.Combat.NativeActive(effect) || !settled && remove(key)) actor.OngoingStatuses.Remove(key);
		foreach (var pair in actor.LocalStatus.ToArray())
			if (pair.Value.Until <= actor.World.Frame || remove(pair.Key) && (!settled || actor.Combat.HostEffect(pair.Value.Effect)))
				actor.LocalStatus.Remove(pair.Key);
	}
}
