using System;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Creatures;

/// <summary>Only Terraria's successful natural spawn hook admits a Nightmare encounter.</summary>
public static class LiteNightmareEncounters
{
	private static bool _notedFailure;
	internal static NightmareEncounter.Result OnNaturalSpawn(NPC npc, int tileX, int tileY)
	{
		if (!Authority.Write() || !npc.active || npc.friendly || !Difficulty.NightmareEncounters || TWorld.Instance is not { } world)
			return default;
		NoitaEntity entity = npc.ModNPC switch {
			NoitaCreature creature => creature.Proxy,
			PhysicsCreature creature => creature.Proxy,
			_ => null,
		};
		var roll = NightmareEncounter.Draw(world.Random.Seed, tileX * Core.WorldScale.NoitaPixelsPerTile, tileY * Core.WorldScale.NoitaPixelsPerTile);
		try {
			var result = NightmareEncounter.Apply(world, NoitaRuntime.Vfs, entity, roll,
				wandNativeY: NoitaDifficultyRules.NightmareWandY(npc.Center.Y, (float)Main.worldSurface * 16,
					Main.UnderworldLayer * 16, Progression.Tier()));
			if (result.Started) {
				if (result.Wand != null) LiteAcquisition.MarkNightmareWand(result.Wand);
				LiteAcquisition.TrackInventory(entity);
				npc.netUpdate = true;
			}
			return result;
		}
		catch (Exception error) when (error is not OutOfMemoryException) {
			if (!_notedFailure) {
				_notedFailure = true;
				NoitaWorldMod.Instance.Logger.Warn("Nightmare encounter initialization needs an adapter: " + error.Message + ".");
			}
			return default;
		}
	}
}
