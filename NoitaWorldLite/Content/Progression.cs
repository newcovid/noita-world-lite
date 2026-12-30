using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>
/// World progress → wand tier (damage multiplier) and Noita level (what gun_procedural / GetRandomAction generate).
/// Noita has levels 1-6 per biome depth and 10 for the end; Terraria progress maps onto them by boss kills, plus a
/// bonus for depth like Noita's deeper biomes.
/// </summary>
public static class Progression
{
	public static int Tier()
	{
		if (NPC.downedMoonlord)
			return 8;
		if (NPC.downedGolemBoss)
			return 7;
		if (NPC.downedPlantBoss)
			return 6;
		if (NPC.downedMechBossAny)
			return 5;
		if (Main.hardMode)
			return 4;
		if (NPC.downedBoss3)
			return 3;
		if (NPC.downedBoss2)
			return 2;
		if (NPC.downedBoss1)
			return 1;
		return 0;
	}

	/// <summary>
	/// Twelve fine-grained Terraria combat milestones used by enemy and boss health calibration,
	/// keeping acquisition gates (<see cref="Tier"/> 0..8) unchanged.
	/// </summary>
	public static Core.Entities.CombatStage Stage()
	{
		if (NPC.downedMoonlord)
			return Core.Entities.CombatStage.PostMoonLord;
		if (NPC.downedAncientCultist)
			return Core.Entities.CombatStage.PostCultist;
		if (NPC.downedGolemBoss)
			return Core.Entities.CombatStage.PostGolem;
		if (NPC.downedPlantBoss)
			return Core.Entities.CombatStage.PostPlantera;
		if (NPC.downedMechBoss1 && NPC.downedMechBoss2 && NPC.downedMechBoss3)
			return Core.Entities.CombatStage.PostMechAll;
		if (NPC.downedMechBossAny)
			return Core.Entities.CombatStage.PostMechOne;
		if (Main.hardMode)
			return Core.Entities.CombatStage.EarlyHardmode;
		if (NPC.downedBoss3 && (NPC.downedQueenBee || NPC.downedDeerclops || HasLatePreHardmodePlayer()))
			return Core.Entities.CombatStage.LatePreHardmode;
		if (NPC.downedBoss3)
			return Core.Entities.CombatStage.PostSkeletron;
		if (NPC.downedBoss2)
			return Core.Entities.CombatStage.PostEvil;
		if (NPC.downedBoss1)
			return Core.Entities.CombatStage.PostEye;
		return Core.Entities.CombatStage.PreBoss;
	}

	private static bool HasLatePreHardmodePlayer()
	{
		for (int i = 0; i < Main.maxPlayers; i++) {
			if (Main.player[i] is { active: true, statLifeMax: >= 400 })
				return true;
		}
		return false;
	}

	/// <summary>
	/// What Noita's damage to a player is multiplied by at a tier, before the character's defence: the tier's typical
	/// character against Noita's player at the depth the tier meets, so that both die to as many blows (<see
	/// cref="Core.Entities.PlayerHarm"/>). Wands and creatures keep Noita's own numbers on both sides; it is the
	/// character's body that is Terraria's.
	/// </summary>
	public static float HarmMultiplier(int tier) => !NoitaWorldConfig.BalanceAdjustment ? 1f : Core.Entities.PlayerHarm.LifeShare(tier);

	/// <summary>Noita's damage to a player now: × this (the character's durability, this tier).</summary>
	public static float Harm => HarmMultiplier(Tier());

	/// <summary>
	/// Noita damage that carries a multiplier (a projectile's DamageScale; 1 for every shot now), as a player takes it: that
	/// multiplier out, the character's durability now in, then the NG+ round's susceptibility.
	/// </summary>
	public static float ToPlayer(float damage, float scale, string damageType = "projectile", Core.Entities.NoitaComponent projectile = null, bool scaled = true) =>
		Core.Entities.PlayerHarm.Scale(damage, scale, Harm, scaled) * (projectile == null
			? Core.Entities.NewGamePlusRules.Susceptibility(World.SubworldRun.NewGamePlusCount, damageType)
			: Core.Entities.NewGamePlusRules.ProjectileSusceptibility(World.SubworldRun.NewGamePlusCount, projectile));

	/// <summary>
	/// Noita level of what a boss of a tier drops (and of a shop's stock): tier 0 → 1 ... tier 6-7 → 6, after Moon Lord → 10.
	/// A boss is as dangerous as its stage.
	/// </summary>
	public static int BossLevel(int tier) => Core.Lite.WandProgressionRules.BossLevel(tier);

	/// <summary>
	/// A boss's own stage: the tier its kill reaches in Terraria's order (the Eye 1 ... the Moon Lord 8), the same for an
	/// early boss fought again late; a boss of no stage of its own (another mod's) belongs to the stage after the world's.
	/// </summary>
	public static int BossTier(int npcType) => npcType switch {
		NPCID.KingSlime or NPCID.EyeofCthulhu => 1,
		NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail or NPCID.BrainofCthulhu or NPCID.QueenBee or NPCID.Deerclops => 2,
		NPCID.SkeletronHead => 3,
		NPCID.WallofFlesh => 4,
		NPCID.QueenSlimeBoss or NPCID.TheDestroyer or NPCID.Retinazer or NPCID.Spazmatism or NPCID.SkeletronPrime => 5,
		NPCID.Plantera or NPCID.HallowBoss or NPCID.DukeFishron or NPCID.MourningWood or NPCID.Pumpking or NPCID.Everscream or NPCID.SantaNK1 or NPCID.IceQueen => 6,
		NPCID.Golem or NPCID.CultistBoss or NPCID.MartianSaucerCore or NPCID.DD2Betsy => 7,
		NPCID.MoonLordCore => 8,
		_ => Math.Min(8, Tier() + 1),
	};

	/// <summary>
	/// Noita level of what drops at a place: as dangerous as the place, as in Noita, where the deeper biomes hold the
	/// better wands and spells. Surface 1, underground 2, caverns 3, the dungeon and the underworld 4, the jungle
	/// temple 6; hardmode makes every place one more, Plantera one more again (at most 6).
	/// </summary>
	public static int NoitaLevel(int tier, Vector2 worldPos)
	{
		int i = Math.Clamp((int)(worldPos.X / 16), 0, Main.maxTilesX - 1), j = Math.Clamp((int)(worldPos.Y / 16), 0, Main.maxTilesY - 1);
		ushort wall = Main.tile[i, j].WallType;
		int lvl = wall == WallID.LihzahrdBrickUnsafe ? 6
			: j > Main.UnderworldLayer || Main.wallDungeon[wall] ? 4
			: j > Main.rockLayer ? 3
			: j > Main.worldSurface ? 2
			: 1;
		return Core.Lite.WandProgressionRules.OrdinaryLevel(lvl, tier);
	}

	private static int _salt;

	/// <summary>Noita seeds generation by position; vary it per drop so two drops on one spot differ.</summary>
	private static (float x, float y) Seed(Vector2 pos)
	{
		_salt = (_salt + 7919) % 100_000;
		return (MathF.Floor(pos.X / NoitaScale.Px) + _salt, MathF.Floor(pos.Y / NoitaScale.Px) + Main.rand.Next(10_000));
	}

	/// <param name="exactSeed">Use pos as the seed as is (same wand every time, e.g. a shop's daily stock).</param>
	public static Item RandomWand(Vector2 pos, int? level = null, bool better = false, bool exactSeed = false, string sourceId = null, int? rewardTier = null)
	{
		if (NoitaRuntime.Generator == null || !Core.Multiplayer.Authority.IsOwner)
			return null;
		int tier = rewardTier ?? Tier();
		int lvl = level ?? NoitaLevel(tier, pos);
		var (sx, sy) = exactSeed ? (pos.X, pos.Y) : Seed(pos);
		GeneratedWand g = NoitaRuntime.Generator.Generate(WandGenerator.FileFor(lvl, better), sx, sy,
			Difficulty.Mode == Core.Entities.NoitaDifficultyMode.NewGamePlus ? 1 : 0);
		return g == null ? null : BuildSourceWand(g, tier, sourceId, unchecked((int)sx * 397 ^ (int)sy));
	}

	/// <summary>
	/// Client-safe pure-C# procedural wand builder for local ItemLoot containers (Boss bags and fishing crates);
	/// executes zero gameplay Lua while matching Noita's sprite catalog, stat curves, and source spell pools.
	/// </summary>
	internal static Item ProceduralWand(double sx, double sy, int level, bool better, string sourceId, int tier, uint? worldSeed = null)
	{
		if (!NoitaRuntime.Available || NoitaRuntime.Catalog == null)
			return null;
		uint seed = worldSeed ?? unchecked((uint)Main.worldID);
		int ngPlus = Difficulty.Mode == Core.Entities.NoitaDifficultyMode.NewGamePlus ? 1 : 0;
		GeneratedWand g = ProceduralWandBuilder.Generate(
			Core.Lua.WandSpriteScript.Specs(NoitaRuntime.Vfs), NoitaRuntime.Catalog, seed, level, better, sx, sy, ngPlus);
		return g == null ? null : BuildSourceWand(g, tier, sourceId, unchecked((int)sx * 397 ^ (int)sy));
	}

	internal static Item BuildSourceWand(GeneratedWand g, int tier, string sourceId, int replacementSeed)
	{
		Item item = NoitaWand.Create(g, tier, id => sourceId == null
			? LiteAcquisition.NativeAllowed(id) : LiteAcquisition.Rules.CanAcquireFrom(id, sourceId, tier));
		if (sourceId != null && item.ModItem is NoitaWand wand) {
			wand.LiteSource = sourceId;
			var random = new Terraria.Utilities.UnifiedRandom(replacementSeed);
			for (int i = 0; i < g.Spells.Count && i < wand.State.Slots.Length; i++) {
				if (wand.State.Slots[i] != null) continue;
				ActionType? originalType = NoitaRuntime.Catalog[g.Spells[i]]?.Type;
				string replacement = LiteAcquisition.Rules.Select(sourceId, tier, random.NextDouble(),
					id => NoitaRuntime.Catalog[id].Type == originalType);
				if (replacement.Length > 0) wand.State.Slots[i] = new WandSlot(replacement, NoitaRuntime.Catalog[replacement].MaxUses);
			}
			if (LiteAcquisition.Rules.Sources.TryGetValue(sourceId, out var source) && source.WandStarter.Length > 0 &&
				!wand.State.Slots.Any(slot => slot != null &&
					NoitaRuntime.Catalog[slot.ActionId] is { Type: ActionType.Projectile, MaxUses: < 0 })) {
				int index = Array.FindIndex(wand.State.Slots, slot => slot == null);
				if (index < 0) index = Array.FindIndex(wand.State.Slots, slot =>
					NoitaRuntime.Catalog[slot.ActionId] is { Type: ActionType.Projectile, MaxUses: >= 0 });
				if (index < 0) index = wand.State.Slots.Length - 1;
				if (index >= 0 && NoitaRuntime.Catalog[source.WandStarter] is { } starter)
					wand.State.Slots[index] = new WandSlot(source.WandStarter, starter.MaxUses);
			}
		}
		return item;
	}

	public static Item RandomSpell(Vector2 pos, int? level = null)
	{
		if (NoitaRuntime.Catalog == null || !Core.Multiplayer.Authority.IsOwner)
			return null;
		return LiteAcquisition.Card(LiteAcquisition.Match("enemy", pos), Main.rand);
	}

	public static Item SpellItemFor(string actionId, int uses = int.MinValue, Guid cardId = default)
	{
		if (!ModContent.TryFind(NoitaWorldMod.Instance.Name, "Spell_" + actionId, out ModItem mi))
			return null;
		var item = new Item(mi.Type);
		if (item.ModItem is SpellItem s) {
			if (uses != int.MinValue) s.UsesRemaining = uses;
			if (cardId != Guid.Empty) s.CardId = cardId;
		}
		return item;
	}

	/// <summary>
	/// Drops an item instance (keeps its per-item data) into the world, noted in the <see cref="Ledger"/> under
	/// <paramref name="why"/>; <paramref name="still"/> = put down where it is, without Terraria's toss.
	/// </summary>
	public static Item Drop(IEntitySource source, Vector2 center, Item item, string why = null, bool still = false) =>
		Ledger.Spawn(why ?? (source is EntitySource_Misc m ? m.Context : source?.GetType().Name.Replace("EntitySource_", "") ?? "drop"), source, center, item, still: still);
}

/// <summary>One chat tip per character on first entering a world: how wands are edited.</summary>
public sealed class FirstTipPlayer : ModPlayer
{
	private bool _shown;

	public override void OnEnterWorld()
	{
		if (_shown || Main.dedServ || !NoitaRuntime.Available)
			return;
		_shown = true;
		Main.NewText(Terraria.Localization.Language.GetTextValue("Mods.NoitaWorldLite.FirstTip"), new Color(170, 140, 255));
	}

	public override void SaveData(Terraria.ModLoader.IO.TagCompound tag) => tag["tipShown"] = _shown;

	public override void LoadData(Terraria.ModLoader.IO.TagCompound tag) => _shown = tag.GetBool("tipShown");
}

/// <summary>Enemies drop spells and wands; a completed boss drops a wand, with expert spell rewards in its bag.</summary>
public sealed class NoitaDropsNPC : GlobalNPC
{
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);

	public override void OnKill(NPC npc)
	{
		if (TWorld.IsTargetProxy(npc)) return;
		bool bagReward = LiteContainerLoot.TakeBagDrop(npc);
		if (!Core.Multiplayer.Authority.IsOwner || !NoitaRuntime.Available || !LiteAcquisition.IsEligibleEnemyDrop(npc))
			return;
		IEntitySource src = npc.GetSource_Loot();
		bool eater = npc.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail;
		if (eater && Main.npc.Any(other => other.active && other.whoAmI != npc.whoAmI &&
			other.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail)) return;
		if (npc.type is NPCID.Retinazer or NPCID.Spazmatism && Main.npc.Any(other =>
			other.active && other.whoAmI != npc.whoAmI && other.type is NPCID.Retinazer or NPCID.Spazmatism)) return;
		bool boss = npc.boss || eater;
		if (boss && npc.ModNPC is Creatures.NoitaCreature or Creatures.PhysicsCreature) {
			if (!LiteAcquisition.TryResolveNoitaBossCompletion(npc, out string encounterKey, out string canonicalFile)) return;
			Vector2 center = npc.Center;
			int stage = Progression.Tier();
			var noitaSource = LiteAcquisition.Match("boss", center, npc: npc, tier: stage, noitaEntityFile: canonicalFile);
			if (noitaSource == null) return;
			LiteAcquisition.QueueNativeBossReward(() => {
				var (nativeCards, nativeWand) = LiteAcquisition.TakeNativeBossDelivery(encounterKey);
				foreach (Item item in LiteAcquisition.Rewards(noitaSource, center, Main.rand,
					cards: !bagReward && !nativeCards, wand: !bagReward && !nativeWand, tier: stage))
					Progression.Drop(src, center, item, noitaSource.Id);
			});
			return;
		}
		var source = LiteAcquisition.Match(boss ? "boss" : "enemy", npc.Center, npc: npc);
		foreach (Item item in LiteAcquisition.Rewards(source, npc.Center, Main.rand,
			cards: !boss || !bagReward, wand: !boss || !bagReward))
			Progression.Drop(src, npc.Center, item, source.Id);
	}

	/// <summary>Native ItemChest enemy rewards use the location's fallback pool when there is no Terraria NPC identity.</summary>
	public static void DropEnemy(IEntitySource source, Vector2 at, int? level = null)
	{
		if (!Core.Multiplayer.Authority.IsOwner || !NoitaRuntime.Available) return;
		var match = LiteAcquisition.Match("enemy", at);
		foreach (Item item in LiteAcquisition.Rewards(match, at, Main.rand))
			Progression.Drop(source, at, item, match.Id);
	}
}
