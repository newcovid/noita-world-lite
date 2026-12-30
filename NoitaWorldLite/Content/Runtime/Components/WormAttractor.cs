using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// WormAttractorComponent: each frame its entity is a worm attractor (direction &gt; 0) or a detractor of its radius
/// (direction &lt; 0; the worm deflectors at holy mountain altars and the boss arena, 512–1024 px), see <see cref="WormLures"/>.
/// </summary>
public sealed class WormAttractorBehaviour() : NoitaComponent("WormAttractorComponent")
{
	private static readonly HashSet<WormAttractorBehaviour> Live = new();
	private long _seen;

	public override void Update()
	{
		_seen = World.Frame;
		lock (Live)
			Live.Add(this);
	}

	/// <summary>
	/// The attractors and detractors of a frame: characters and NPCs carrying WORM_ATTRACTOR or WORM_DETRACTOR, and the
	/// components updated in the last two frames.
	/// </summary>
	internal static void Gather(TWorld world, List<WormLure> attract, List<WormLure> detract)
	{
		attract.Clear();
		detract.Clear();
		float px = NoitaScale.Px;
		foreach (Player p in Main.ActivePlayers) {
			if (p.dead)
				continue;
			var effects = p.GetModPlayer<NoitaEffectsPlayer>();
			int id = world.PlayerEntityIfAny(p)?.Id ?? 0;
			if (effects.Has("WORM_ATTRACTOR"))
				attract.Add(new WormLure(id, p.Center.X / px, p.Center.Y / px, 0));
			else if (Perks.LitePerkEcology.Has(p, "WORM_ATTRACTOR"))
				attract.Add(new WormLure(id, p.Center.X / px, p.Center.Y / px, 0, Perks.LitePerkEcology.InfluenceRadius));
			if (effects.Has("WORM_DETRACTOR") || Perks.LitePerkEcology.Has(p, "WORM_SMALLER_HOLES"))
				detract.Add(new WormLure(id, p.Center.X / px, p.Center.Y / px, WormLures.DetractorEffectRadius));
		}
		foreach (NPC n in Main.ActiveNPCs) {
			if (TWorld.IsTargetProxy(n) || !n.TryGetGlobalNPC(out NoitaEffectsNPC effects))
				continue;
			bool to = effects.Has(null, "WORM_ATTRACTOR"), from = effects.Has(null, "WORM_DETRACTOR");
			if (!to && !from)
				continue;
			int id = world.NpcEntityIfAny(n)?.Id ?? 0;
			if (to)
				attract.Add(new WormLure(id, n.Center.X / px, n.Center.Y / px, 0));
			if (from)
				detract.Add(new WormLure(id, n.Center.X / px, n.Center.Y / px, WormLures.DetractorEffectRadius));
		}
		lock (Live)
			foreach (WormAttractorBehaviour b in Live.ToList()) {
				if (!b.Entity.Alive || b.World != world || b._seen < world.Frame - 2) {
					Live.Remove(b);
					continue;
				}
				float direction = b.F("direction", 1), radius = b.F("radius", 100);
				if (direction > 0)
					attract.Add(new WormLure(b.Entity.Id, b.Entity.X, b.Entity.Y, radius));
				else if (direction < 0)
					detract.Add(new WormLure(b.Entity.Id, b.Entity.X, b.Entity.Y, radius));
			}
	}

	internal static void ClearWorld()
	{
		lock (Live)
			Live.Clear();
	}
}
