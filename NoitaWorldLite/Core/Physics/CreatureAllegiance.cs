using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Effective herd reads the charm LensValue without overwriting the script-visible base value.</summary>
public static class CreatureAllegiance
{
	private sealed class FrameEffects
	{
		public long CharmFrame = -1, BerserkFrame = -1;
		public string Herd;
	}
	private static readonly ConditionalWeakTable<NoitaEntity, FrameEffects> Current = new();
	/// <summary>The native per-frame LensValue remains valid through the effect holder's removal on this frame.</summary>
	public static void ApplyFrame(NoitaComponent effect)
	{
		if (effect.Entity?.Root is not { } root) return;
		string name = effect.S("effect");
		if (name is not ("CHARM" or "BERSERK")) return;
		var state = Current.GetOrCreateValue(root);
		if (name == "CHARM") { state.CharmFrame = root.World.Frame; state.Herd = effect.S("mCasterHerdId", "0"); }
		else state.BerserkFrame = root.World.Frame;
	}
	public static IEnumerable<NoitaComponent> Effects(NoitaEntity entity)
	{
		if (entity?.Alive != true || entity.Dying) yield break;
		foreach (var c in entity.Components)
			if (c.Enabled && c.TypeName == "GameEffectComponent") yield return c;
		foreach (var child in entity.Children)
			foreach (var c in Effects(child)) yield return c;
	}
	public static bool HasEffect(NoitaEntity entity, string effect)
	{
		foreach (var c in Effects(entity)) if (c.S("effect") == effect) return true;
		return entity != null && Current.TryGetValue(entity, out var state) &&
			(effect == "CHARM" && state.CharmFrame == entity.World.Frame || effect == "BERSERK" && state.BerserkFrame == entity.World.Frame);
	}
	public static string Herd(NoitaEntity entity, bool charmed = false)
	{
		string value = entity?.First("GenomeDataComponent")?.S("herd_id", "-1") ?? "-1";
		bool component = false;
		foreach (var c in Effects(entity)) {
			if (c.S("effect") != "CHARM") continue;
			value = c.S("mCasterHerdId", "0"); component = true;
		}
		if (entity != null && Current.TryGetValue(entity, out var state) && state.CharmFrame == entity.World.Frame) {
			value = state.Herd; component = true;
		}
		if (charmed && !component) value = "player";
		return entity?.World.HerdRelations?.Resolve(value) ?? value;
	}
}
