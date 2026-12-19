using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Local view of original tagged encounter sources in the current Terraria world.</summary>
internal static class TerrariaEncounterMusic
{
	internal const string Score = "event:/music/miniboss/00";
	private const string Tag = "miniboss";
	private const float Enter = 400f, Leave = 500f;

	internal readonly record struct Candidate(int Slot, string File, float DistanceSquared)
	{
		internal bool CanEnter => DistanceSquared < Enter * Enter;
		internal bool CanRemain => DistanceSquared <= Leave * Leave;
	}

	internal static Candidate? Sample(Player listener, Vector2 cameraNoita)
	{
		if (Main.gameMenu || Main.dedServ || listener is not { active: true, dead: false, ghost: false } ||
			PlayerCessation.IsAbsent(listener) || PlayerPolymorph.ShapeOf(listener) >= 0 ||
			listener.GetModPlayer<PlayerShape>().Shape != null ||
			!float.IsFinite(cameraNoita.X) || !float.IsFinite(cameraNoita.Y))
			return null;

		Candidate? nearest = null;
		float bestDistance = float.PositiveInfinity;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (npc.life <= 0)
				continue;
			(NpcProxy Proxy, string File) source = npc.ModNPC switch {
				NoitaCreature { PuppetOf: < 0 } creature => (creature.Proxy, creature.File),
				PhysicsCreature creature => (creature.Proxy, creature.File),
				_ => (null, null),
			};
			var (proxy, file) = source;
			if (string.IsNullOrEmpty(file))
				continue;

			Vector2 position;
			if (proxy != null) {
				if (!proxy.Alive || proxy.Dying || !proxy.HasTag(Tag))
					continue;
				position = new(proxy.X, proxy.Y);
			}
			else {
				// Multiplayer viewers have the synchronized NPC and authored definition, without a gameplay proxy.
				if (Main.netMode != NetmodeID.MultiplayerClient)
					continue;
				var definition = NoitaRuntime.Factory?.Xml.Load(file);
				if (definition == null || !definition.Tags.Contains(Tag))
					continue;
				file = definition.File;
				position = NoitaScale.FromWorld(npc.Center);
			}

			float distance = Vector2.DistanceSquared(cameraNoita, position);
			if (distance < bestDistance) {
				bestDistance = distance;
				nearest = new(npc.whoAmI, file, distance);
			}
		}
		return nearest;
	}
}
