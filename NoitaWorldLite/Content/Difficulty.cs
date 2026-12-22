using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Creative;
using Terraria.ID;

namespace NoitaWorld.Content;

/// <summary>
/// Native combat modes, stage/biome enemy health calibration, and Terraria's multiplayer, knockback and spawn
/// sliders. Lite retains the ordinary Terraria world and its progression
/// </summary>
public static class Difficulty
{
	private static readonly ConditionalWeakTable<NoitaVfs, NightmareDifficultyCatalog> NightmareCatalogs = new();

	private static NightmareDifficultyCatalog ResolveNightmareCatalog(NoitaVfs vfs) =>
		NightmareCatalogs.GetValue(vfs, static source => {
			if (NightmareDifficultyCatalog.TryLoad(source, out var catalog, out var error))
				return catalog;
			string reason = error == null
				? "optional file not found in the active Noita directory"
				: error.Message;
			NoitaWorldMod.Instance?.Logger.Warn(
				$"Nightmare difficulty initializer '{NightmareDifficultyCatalog.Script}' is unavailable ({reason}); using default Master attack interval.");
			return NightmareDifficultyCatalog.Empty;
		});
	private static float Slider {
		get {
			return Main.GameModeInfo.IsJourneyMode && CreativePowerManager.Instance.GetPower<CreativePowers.DifficultySliderPower>() is { } power && power.GetIsUnlocked()
				? power.StrengthMultiplierToGiveNPCs : 1;
		}
	}
	public static NoitaDifficultyMode Mode {
		get {
			var mode = Main.GameModeInfo;
			var helper = new NPCStrengthHelper(mode, mode.IsJourneyMode && Main.getGoodWorld ? Slider + 1 : Slider, Main.getGoodWorld);
			return helper.IsMasterMode ? NoitaDifficultyMode.Nightmare : helper.IsExpertMode ? NoitaDifficultyMode.NewGamePlus : NoitaDifficultyMode.Normal;
		}
	}
	public static bool NightmareEncounters => NoitaWorldConfig.NightmareEncounters && Mode == NoitaDifficultyMode.Nightmare;
	private static bool HasActiveWorld => !Main.gameMenu || Main.ActiveWorldFileData != null;
	public static float PlayerDamageMultiplier(string type, bool native = true) =>
		native && NoitaWorldConfig.BalanceAdjustment ? NoitaDifficultyRules.Susceptibility(Mode, type, native: true) : 1f;

	internal static int DefaultLifeMax(string file, float rawNoitaHp, bool boss) =>
		NoitaDifficultyRules.DefaultCatalogLifeMax(
			file,
			rawNoitaHp,
			boss,
			inWorld: HasActiveWorld,
			balanceAdjustment: NoitaWorldConfig.BalanceAdjustment,
			mode: HasActiveWorld ? Mode : NoitaDifficultyMode.Normal,
			nativeWorld: false);

	/// <summary>
	/// Resolves the calibrated single-player combat profile for a creature spawning at <paramref name="at"/>.
	/// Moving between biomes or switching difficulty later does not compound or replace an already-spawned creature's stats.
	/// </summary>
	public static CalibratedEnemyProfile CalibrateCreature(
		Vector2 at,
		string file = null,
		double rawNoitaHp = 1.0,
		double activatedNoitaHp = 0.0,
		bool boss = false,
		bool skyApparition = false,
		DamageResistanceProfile? resistance = null)
	{
		double baseHp = activatedNoitaHp > 0.0 && (skyApparition || rawNoitaHp <= 0.0) ? activatedNoitaHp : Math.Max(0.04, rawNoitaHp);
		if (!HasActiveWorld || (!NoitaWorldConfig.BalanceAdjustment && !boss && !skyApparition)) {
			double unscaled = activatedNoitaHp > 0.0 ? activatedNoitaHp : baseHp;
			return new(unscaled, Math.Max(1, (int)Math.Ceiling(unscaled * NoitaDifficultyRules.DisplayUnits)), 0, 1f);
		}
		CombatStage stage = Progression.Stage();
		NoitaDifficultyMode mode = Mode;
		float surfaceY = (float)Main.worldSurface * WorldScale.TileWorldPixels;
		float underworldY = Main.UnderworldLayer * (float)WorldScale.TileWorldPixels;
		float depth = NoitaDifficultyRules.NormalizedDepth(at.Y, surfaceY, underworldY);
		string combatBiome = CombatBiomeAt(at);
		string nativeBiome = NightmareBiomeAt(at);
		NativeEnemyDifficulty nativeNightmare = mode == NoitaDifficultyMode.Nightmare && NoitaRuntime.Vfs is { } vfs
			? ResolveNightmareCatalog(vfs).For(nativeBiome)
			: new NativeEnemyDifficulty(1f, 0.5f);

		GameModeData gm = Main.GameModeInfo;
		EnemyStrength rawStrength = EnemyStrength.For(gm.EnemyMaxLifeMultiplier, gm.EnemyDamageMultiplier, gm.KnockbackToEnemiesMultiplier,
			gm.IsExpertMode, gm.IsMasterMode, gm.IsJourneyMode, Slider, Main.getGoodWorld);
		float extraScale = EnemyStrength.ExtraModeLifeScale(mode, rawStrength.Life);
		string canonicalFile = LiteEnemyRegistry.ForFile(file)?.Entry.File ?? file;
		if (!boss && !skyApparition && resistance == null && !string.IsNullOrEmpty(canonicalFile) &&
			NoitaRuntime.Factory?.Xml.Load(canonicalFile) is { } def) {
			resistance = DamageResistanceProfile.From(def.Components.FirstOrDefault(c => c.Type == "DamageModelComponent"));
		}

		return boss || skyApparition
			? (NoitaWorldConfig.BalanceAdjustment
				? NoitaDifficultyRules.CalibrateBoss(mode, stage, combatBiome, depth, canonicalFile, rawNoitaHp, activatedNoitaHp, skyApparition, nativeNightmare, extraScale)
				: NoitaDifficultyRules.CalibrateClassicBoss(canonicalFile, rawNoitaHp, activatedNoitaHp, skyApparition))
			: NoitaDifficultyRules.CalibrateOrdinary(mode, stage, combatBiome, depth, rawNoitaHp, canonicalFile, nativeNightmare, extraScale, resistance);
	}

	/// <summary>Captured at creature construction; moving between biomes does not compound or replace its strength.</summary>
	public static NativeEnemyDifficulty EnemyProfileAt(Vector2 at, string file = null, double rawNoitaHp = 1.0, bool boss = false)
	{
		if (!NoitaWorldConfig.BalanceAdjustment && !boss) return NativeEnemyDifficulty.Normal;
		if (!HasActiveWorld) {
			CombatStage stage = Progression.Stage();
			float surfaceY = (float)Main.worldSurface * WorldScale.TileWorldPixels;
			float underworldY = Main.UnderworldLayer * (float)WorldScale.TileWorldPixels;
			float depth = NoitaDifficultyRules.NormalizedDepth(at.Y, surfaceY, underworldY);
			string biome = CombatBiomeAt(at);
			return Mode switch {
				NoitaDifficultyMode.NewGamePlus => NoitaDifficultyRules.LiteNewGamePlus(stage, at.Y, surfaceY, underworldY, biome),
				NoitaDifficultyMode.Nightmare when NoitaRuntime.Vfs is { } vfs =>
					NoitaDifficultyRules.LiteNightmare(stage, biome, ResolveNightmareCatalog(vfs).For(NightmareBiomeAt(at)), depth),
				_ => NoitaDifficultyRules.LiteNormal(stage, biome, depth),
			};
		}
		var calibrated = CalibrateCreature(at, file, rawNoitaHp, rawNoitaHp, boss);
		return new(calibrated.HpMultiplier(rawNoitaHp), calibrated.AttackInterval);
	}

	/// <summary>Native Nightmare biome key used by Nightmare spawn additions and native attack-interval lookup.</summary>
	internal static string NightmareBiomeAt(Vector2 at)
	{
		int x = (int)(at.X / 16), y = (int)(at.Y / 16);
		if (!WorldGen.InWorld(x, y)) return null;
		if (at.Y < Main.worldSurface * 16 * .35) return "clouds";
		Tile tile = Main.tile[x, y];
		if (tile.WallType == WallID.LihzahrdBrickUnsafe || tile.HasTile && tile.TileType == TileID.LihzahrdBrick)
			return "pyramid";
		if (NoitaBiomeModifiers.TryRegion(x, y, out BiomeRegion region)) return region switch {
			BiomeRegion.Crypt => "crypt", BiomeRegion.LavaLake => "lavalake", BiomeRegion.Winter => "winter",
			BiomeRegion.WinterCaves => "snowcave", BiomeRegion.FungiCave => "fungicave", BiomeRegion.Rainforest => "rainforest",
			BiomeRegion.Desert => y < Main.worldSurface ? "desert" : "sandcave",
			BiomeRegion.ExcavationSite => "excavationsite", BiomeRegion.CoalMine => "coalmine", _ => "forest",
		};
		return y >= Main.UnderworldLayer ? "lavalake" : y >= Main.rockLayer ? "excavationsite" : y >= Main.worldSurface ? "coalmine" : "forest";
	}

	/// <summary>Full Terraria biome danger key including Corruption, Crimson, Hallow, and Ocean alongside Noita-mapped regions.</summary>
	internal static string CombatBiomeAt(Vector2 at)
	{
		int x = (int)(at.X / 16), y = (int)(at.Y / 16);
		if (!WorldGen.InWorld(x, y)) return "forest";
		if (at.Y < Main.worldSurface * 16 * .35) return "clouds";
		Tile center = Main.tile[x, y];
		if (center.WallType == WallID.LihzahrdBrickUnsafe || center.HasTile && center.TileType == TileID.LihzahrdBrick)
			return "pyramid";
		if (y >= Main.UnderworldLayer) return "lavalake";
		if (y >= Main.worldSurface && Main.wallDungeon[center.WallType]) return "crypt";

		bool surface = y < Main.worldSurface;
		int corrupt = 0, crimson = 0, hallow = 0;
		for (int dx = -16; dx <= 16; dx += 4) {
			for (int dy = -16; dy <= 16; dy += 4) {
				int tx = x + dx, ty = y + dy;
				if (!WorldGen.InWorld(tx, ty) || !Main.tile[tx, ty].HasTile) continue;
				ushort type = Main.tile[tx, ty].TileType;
				if (TileID.Sets.Corrupt[type]) corrupt++;
				if (TileID.Sets.Crimson[type]) crimson++;
				if (TileID.Sets.Hallow[type]) hallow++;
			}
		}
		if (corrupt >= 5) return surface ? "corruption_surface" : "corruption";
		if (crimson >= 5) return surface ? "crimson_surface" : "crimson";
		if (hallow >= 5) return surface ? "hallow_surface" : "hallow";

		bool beachX = x < 380 || x > Main.maxTilesX - 380;
		if (beachX && (surface || y < Main.rockLayer && center.LiquidAmount > 0 && center.LiquidType == LiquidID.Water))
			return "ocean";
		return NightmareBiomeAt(at) ?? "forest";
	}

	internal static int AttackFrames(NoitaEntity source, int nativeFrames) => NoitaDifficultyRules.AttackFrames(nativeFrames, source?.Root.Host switch {
		NoitaCreature creature => creature.CombatAttackInterval,
		PhysicsCreature creature => creature.CombatAttackInterval,
		_ => 1,
	});

	/// <summary>
	/// Calibrated mode/stage/biome life replaces Terraria's flat mode multipliers. Damage-type susceptibility is applied once at
	/// the target; source damage remains one. Terraria retains its knockback and multiplayer boss life factors.
	/// </summary>
	public static EnemyStrength CreatureStrength(bool boss = false, Vector2? at = null, bool nativeLife = true, string file = null, double rawNoitaHp = 1.0)
	{
		if (!HasActiveWorld || (!NoitaWorldConfig.BalanceAdjustment && (!boss || !nativeLife)))
			return EnemyStrength.Classic;
		GameModeData mode = Main.GameModeInfo;
		float slider = Slider;
		EnemyStrength strength = EnemyStrength.For(mode.EnemyMaxLifeMultiplier, mode.EnemyDamageMultiplier, mode.KnockbackToEnemiesMultiplier,
			mode.IsExpertMode, mode.IsMasterMode, mode.IsJourneyMode, slider, Main.getGoodWorld);
		if (!NoitaWorldConfig.BalanceAdjustment)
			return new(nativeLife ? EnemyProfileAt(at ?? Vector2.Zero, file, rawNoitaHp, boss: true).Hp : 1f, 1f, 1f);
		float life = nativeLife ? EnemyProfileAt(at ?? Vector2.Zero, file, rawNoitaHp, boss).Hp : 1;
		return new(life * (boss ? BossPlayerScaling(mode, slider) : 1), 1, strength.Knockback);
	}

	/// <summary>Terraria's multiplayer life scaling of a boss spawning now (1 in single player and below expert strength).</summary>
	public static float BossPlayerScaling(GameModeData mode, float slider)
	{
		var helper = new NPCStrengthHelper(mode, mode.IsJourneyMode && Main.getGoodWorld ? slider + 1 : slider, Main.getGoodWorld);
		if (!helper.IsExpertMode)
			return 1;
		NPC.GetStatScalingFactors(NPC.GetActivePlayerCount(), out float balance, out _);
		return balance * (helper.IsMasterMode ? 0.85f : 1);
	}

	public static bool CreatureSpawnsOff(Vector2 at)
	{
		if (!Main.GameModeInfo.IsJourneyMode)
			return false;
		var power = CreativePowerManager.Instance.GetPower<CreativePowers.SpawnRateSliderPerPlayerPower>();
		if (power == null || !power.GetIsUnlocked())
			return false;
		int nearest = Player.FindClosest(at - Vector2.One, 2, 2);
		return nearest >= 0 && nearest < Main.maxPlayers && Main.player[nearest].active && power.GetShouldDisableSpawnsFor(nearest);
	}
}
