using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>The native player's meat-region child and its ordinary-world biome callback.</summary>
public sealed class MeatBiomeRules : ModSystem
{
	internal const string EffectFile = "data/entities/misc/effect_no_heal_in_meat_biome.xml";
	private const string CapPrefix = "~lite:meat_no_heal_cap:";
	private sealed record Holder(Player Player, NoitaEntity Entity, Guid Character);
	private readonly Dictionary<int, Holder> _holders = new();

	public override void OnWorldUnload() => _holders.Clear();

	public override void PostUpdatePlayers()
	{
		if (!Authority.IsOwner || TWorld.Instance is not { } world) return;
		foreach (var (slot, holder) in _holders.ToArray())
			if (!holder.Player.active || Main.player[slot] != holder.Player || holder.Player.dead) {
				if (holder.Player.dead && holder.Character != Guid.Empty)
					world.WriteGlobal(CapPrefix + holder.Character.ToString("N"), null);
				if (holder.Entity.Alive) world.Unload(holder.Entity);
				_holders.Remove(slot);
			}
		foreach (Player player in Main.ActivePlayers) {
			if (player.dead || player.ghost) continue;
			if (!_holders.TryGetValue(player.whoAmI, out var holder) || !holder.Entity.Alive) {
				var owner = world.PlayerEntity(player);
				var entity = world.SpawnRestored(EffectFile, owner.X, owner.Y, child => {
					owner.AddChild(child);
					// This callback uses the host's region mapping at the player's update boundary.
					child.First("BiomeTrackerComponent", includeDisabled: true).Enabled = false;
				});
				if (entity == null) continue;
				_holders[player.whoAmI] = holder = new(player, entity, Guid.Empty);
			}
			Guid character = NetworkPerkActions.CharacterId(player);
			if (character == Guid.Empty || Main.netMode == NetmodeID.Server &&
				(!NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !WorldReplication.InteractionReady(peer))) continue;
			if (holder.Character != character) {
				if (world.ReadGlobal(CapPrefix + character.ToString("N")) is { } raw &&
					double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double cap) && double.IsFinite(cap) && cap >= 0)
					holder.Entity.First("GameEffectComponent", includeDisabled: true).Set("no_heal_max_hp_cap", cap);
				_holders[player.whoAmI] = holder = holder with { Character = character };
			}
			var tracker = holder.Entity.First("BiomeTrackerComponent", includeDisabled: true);
			string previous = tracker.S("current_biome_name");
			bool gameplay = !Main.remixWorld && ModContent.GetInstance<NoitaWorldServerConfig>().NativeBiomeGameplay;
			int depth = (int)(player.Center.Y / 16);
			string biome = gameplay && NPC.downedPlantBoss && depth > Main.worldSurface && depth <= Main.UnderworldLayer &&
				world.BiomeNameAt(player.Center.X / NoitaScale.Px, player.Center.Y / NoitaScale.Px) == "$biome_meat"
				? "$biome_meat" : "";
			if (biome == previous) continue;
			tracker.Set("current_biome_name", biome);
			foreach (var script in holder.Entity.Components.OfType<LuaScriptComponent>())
				if (script.S("script_biome_entered") is { Length: > 0 } file)
					world.Scripts.Call(script, file, "biome_entered", biome, previous);
		}
	}

	internal static void RememberCap(NoitaComponent effect, double cap)
	{
		if (effect.Entity.FilePath != EffectFile || effect.Entity.Root is not PlayerProxy owner) return;
		Guid character = NetworkPerkActions.CharacterId(owner.Player);
		if (character != Guid.Empty)
			effect.World.WriteGlobal(CapPrefix + character.ToString("N"), cap.ToString("R", CultureInfo.InvariantCulture));
	}

	internal static void ClearDeadPlayer(Player player)
	{
		if (player == null || !Authority.IsOwner || TWorld.Instance is not { } world) return;
		Guid character = NetworkPerkActions.CharacterId(player);
		if (character != Guid.Empty)
			world.WriteGlobal(CapPrefix + character.ToString("N"), null);
		var system = ModContent.GetInstance<MeatBiomeRules>();
		if (system != null && system._holders.Remove(player.whoAmI, out var holder)) {
			if (holder.Character != Guid.Empty && holder.Character != character)
				world.WriteGlobal(CapPrefix + holder.Character.ToString("N"), null);
			if (holder.Entity.Alive) world.Unload(holder.Entity);
		}
	}
}
