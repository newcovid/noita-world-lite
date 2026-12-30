using NoitaWorld.Content.Diagnostics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.World;

/// <summary>Hostile NPC deaths in this run, including Noita hosts and deaths caused by the world.</summary>
public sealed class RunKills : GlobalNPC
{
	public override bool InstancePerEntity => true;
	private bool _recorded;
	public override void OnSpawn(NPC npc, IEntitySource source) => _recorded = false;
	public override void OnKill(NPC npc) => Record(npc);
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !Runtime.TWorld.IsTargetProxy(entity);

	public void Record(NPC npc)
	{
		if (_recorded || Main.netMode == NetmodeID.MultiplayerClient || Runtime.TWorld.IsTargetProxy(npc) ||
			npc.friendly || npc.townNPC || npc.CountsAsACritter || npc.lifeMax <= 1 || RuntimeTestHooks.IsDummy(npc)) return;
		_recorded = true;
		SubworldRun.EnemiesKilled++;
	}
}
