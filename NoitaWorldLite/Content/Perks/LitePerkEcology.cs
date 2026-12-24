using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Perks;

internal static class LitePerkEcology
{
	internal const int InfluenceRadius = 300;
	internal static bool Has(Player player, string perk) => player is { active: true, dead: false, ghost: false } &&
		!PlayerCessation.IsAbsent(player) && player.GetModPlayer<LitePerkPlayer>().Has(perk);

	private static bool Near(Player player, NoitaEntity creature) =>
		Vector2.DistanceSquared(player.Center, NoitaScale.ToWorld(creature)) <= InfluenceRadius * InfluenceRadius * NoitaScale.Px * NoitaScale.Px;

	internal static bool DetersDigging(NoitaEntity source)
	{
		if (source?.Root is not { } root) return false;
		root = root.First<ProjectileBehaviour>(true)?.Shooter?.Root ?? root;
		if (!root.HasTag("worm") && !root.HasTag("lukki")) return false;
		foreach (Player p in Main.ActivePlayers)
			if (Has(p, "WORM_SMALLER_HOLES") && Near(p, root)) return true;
		return false;
	}

	internal static bool HasHatredNear(NoitaEntity source)
	{
		if (!Eligible(source)) return false;
		foreach (Player p in Main.ActivePlayers)
			if (Has(p, "GENOME_MORE_HATRED") && Near(p, source)) return true;
		return false;
	}

	private static bool Eligible(NoitaEntity entity) => entity is NpcProxy { Npc: var npc } &&
		npc is { active: true, life: > 0, friendly: false, townNPC: false, realLife: < 0 } &&
		!HostBossClassifier.IsBossOrPart(npc) && !HostBossClassifier.IsCountsAsCritter(npc) &&
		npc.ModNPC is NoitaCreature { PuppetOf: < 0 } or PhysicsCreature;

	// Noita shifts a genome relation by 25. Lite scopes the shift to the pair.
	internal static float RelationDelta(NoitaEntity source, NoitaEntity target)
	{
		if (!Eligible(source) || !Eligible(target) || source == target) return 0;
		bool love = false, hate = false;
		foreach (Player p in Main.ActivePlayers) {
			if (!Near(p, source) || !Near(p, target)) continue;
			love |= Has(p, "GENOME_MORE_LOVE");
			hate |= Has(p, "GENOME_MORE_HATRED");
			if (love && hate) return 0;
		}
		return love ? 25 : hate ? -25 : 0;
	}
}
