using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Entities;

public enum NoitaDifficultyMode : byte { Normal, NewGamePlus, Nightmare }

public readonly record struct StageCurveRow(
	CombatStage Stage,
	int Tier,
	string Id,
	int ClassicSafeHp,
	int ClassicDangerHp,
	int ExpertSafeHp,
	int ExpertDangerHp,
	int MasterSafeHp,
	int MasterDangerHp,
	int SafeDefense,
	int DangerDefense,
	float ExpertAttackInterval)
{
	public (int Safe, int Danger) AnchorHp(NoitaDifficultyMode mode) => mode switch {
		NoitaDifficultyMode.NewGamePlus => (ExpertSafeHp, ExpertDangerHp),
		NoitaDifficultyMode.Nightmare => (MasterSafeHp, MasterDangerHp),
		_ => (ClassicSafeHp, ClassicDangerHp),
	};
}

public readonly record struct BossCurveRow(
	string Id,
	string File,
	CombatStage DebutStage,
	float DefaultDanger,
	int ClassicHp,
	int ExpertHp,
	int MasterHp,
	int Defense,
	float EffectiveMultiplier,
	float WindowRatio)
{
	public int BaseHp(NoitaDifficultyMode mode) => mode switch {
		NoitaDifficultyMode.NewGamePlus => ExpertHp,
		NoitaDifficultyMode.Nightmare => MasterHp,
		_ => ClassicHp,
	};

	public int EffectiveHp(NoitaDifficultyMode mode) =>
		Math.Max(1, (int)Math.Round(BaseHp(mode) / Math.Max(0.05f, EffectiveMultiplier * WindowRatio)));
}

/// <summary>
/// Calibrated enemy and boss combat curves across Classic (Normal), Expert (NG+1), and Master (Nightmare),
/// spanning all 12 Terraria combat stages, biome danger ranks, enemy weight classes, and all 19 Noita bosses.
/// </summary>
public static class NoitaDifficultyRules
{
	public const double DisplayUnits = 25.0;
	public const string PolypProjectileFile = "data/entities/animals/boss_ghost/boss_ghost_polyp.xml";
	public const string SkyBossFile = "data/entities/animals/boss_sky/boss_sky.xml";
	public const string SkyApparitionFile = "data/entities/animals/apparition/playerghost.xml";
	public const string IslandSpiritFile = "data/entities/animals/boss_spirit/islandspirit.xml";
	public const string KolmiFile = "data/entities/animals/boss_centipede/boss_centipede.xml";
	public const double IslandSpiritBaseNoitaHp = 24.0;

	public static double KolmiOrbNoitaHp(int orbCount) =>
		46.0 + Math.Pow(2.0, Math.Max(0, orbCount) + 1.3) + Math.Max(0, orbCount) * 15.5;

	public static readonly StageCurveRow[] Stages = [
		new(CombatStage.PreBoss,         0, "pre_boss",          30,   50,   60,  100,   90,  150,  4, 10, 0.85f),
		new(CombatStage.PostEye,         1, "post_eye",          38,   62,   76,  124,  114,  186,  6, 12, 0.80f),
		new(CombatStage.PostEvil,        2, "post_evil",         46,   78,   92,  156,  138,  234,  8, 15, 0.75f),
		new(CombatStage.PostSkeletron,   3, "post_skeletron",    56,   96,  112,  192,  168,  288, 10, 18, 0.70f),
		new(CombatStage.LatePreHardmode, 3, "late_pre_hardmode", 68,  118,  136,  236,  204,  354, 12, 20, 0.66f),
		new(CombatStage.EarlyHardmode,   4, "early_hardmode",   155,  265,  310,  530,  465,  795, 20, 30, 0.60f),
		new(CombatStage.PostMechOne,     5, "post_mech_one",    195,  330,  390,  660,  585,  990, 24, 34, 0.55f),
		new(CombatStage.PostMechAll,     5, "post_mech_all",    240,  405,  480,  810,  720, 1215, 26, 38, 0.52f),
		new(CombatStage.PostPlantera,    6, "post_plantera",    300,  510,  600, 1020,  900, 1530, 30, 42, 0.50f),
		new(CombatStage.PostGolem,       7, "post_golem",       380,  640,  760, 1280, 1140, 1920, 34, 46, 0.50f),
		new(CombatStage.PostCultist,     7, "post_cultist",     490,  820,  980, 1640, 1470, 2460, 38, 50, 0.50f),
		new(CombatStage.PostMoonLord,    8, "post_moon_lord",   640, 1080, 1280, 2160, 1920, 3240, 42, 56, 0.50f),
	];

	public static readonly BossCurveRow[] Bosses = [
		new("boss_limbs",         "data/entities/animals/boss_limbs/boss_limbs.xml",                 CombatStage.PostSkeletron, 0.25f,   7500,  11500,  15500, 12, 0.80f, 0.75f),
		new("boss_dragon",        "data/entities/animals/boss_dragon.xml",                           CombatStage.PostMechOne,   0.72f,  36000,  56000,  76000, 28, 1.00f, 1.00f),
		new("boss_pit",           "data/entities/animals/boss_pit/boss_pit.xml",                     CombatStage.PostMechOne,   0.65f,   4800,   7500,  10200, 18, 0.30f, 0.45f),
		new("boss_meat",          "data/entities/animals/boss_meat/boss_meat.xml",                   CombatStage.PostPlantera, 0.65f,   9000,  14000,  19000, 22, 0.40f, 0.50f),
		new("boss_alchemist",     "data/entities/animals/boss_alchemist/boss_alchemist.xml",         CombatStage.PostPlantera, 0.82f,  10500,  16000,  22000, 24, 0.30f, 0.72f),
		new("parallel_alchemist", "data/entities/animals/parallel/alchemist/parallel_alchemist.xml", CombatStage.PostPlantera, 0.82f,  12000,  18500,  25000, 24, 0.30f, 0.72f),
		new("boss_ghost",         "data/entities/animals/boss_ghost/boss_ghost.xml",                 CombatStage.PostPlantera, 0.00f,  12000,  18500,  25000, 20, 0.50f, 0.65f),
		new("parallel_tentacles", "data/entities/animals/parallel/tentacles/parallel_tentacles.xml", CombatStage.PostGolem,    0.65f,   8000,  12400,  16800, 24, 0.30f, 0.45f),
		new("boss_sky",           "data/entities/animals/boss_sky/boss_sky.xml",                     CombatStage.PostGolem,    0.35f,  28000,  44000,  60000, 28, 1.00f, 1.00f),
		new("boss_robot",         "data/entities/animals/boss_robot/boss_robot.xml",                 CombatStage.PostGolem,    0.00f,  14000,  21500,  29000,  0, 0.70f, 0.65f),
		new("islandspirit",       "data/entities/animals/boss_spirit/islandspirit.xml",              CombatStage.PostGolem,    0.35f,  13500,  21000,  28500, 26, 0.30f, 1.00f),
		new("maggot_tiny",        "data/entities/animals/maggot_tiny/maggot_tiny.xml",               CombatStage.PostGolem,    0.72f,  24000,  37000,  50000, 28, 0.50f, 1.00f),
		new("fish_giga",          "data/entities/animals/boss_fish/fish_giga.xml",                   CombatStage.PostGolem,    0.15f,   7500,  11000,  14500,  0, 0.25f, 1.00f),
		new("gate_monster_a",     "data/entities/animals/boss_gate/gate_monster_a.xml",              CombatStage.PostMoonLord, 0.65f,   4500,   6800,   9000, 22, 0.10f, 1.00f),
		new("gate_monster_b",     "data/entities/animals/boss_gate/gate_monster_b.xml",              CombatStage.PostMoonLord, 0.65f,   4500,   6800,   9000, 22, 0.10f, 1.00f),
		new("gate_monster_c",     "data/entities/animals/boss_gate/gate_monster_c.xml",              CombatStage.PostMoonLord, 0.65f,   4500,   6800,   9000, 22, 0.10f, 1.00f),
		new("gate_monster_d",     "data/entities/animals/boss_gate/gate_monster_d.xml",              CombatStage.PostMoonLord, 0.65f,   4500,   6800,   9000, 22, 0.10f, 1.00f),
		new("boss_wizard",        "data/entities/animals/boss_wizard/boss_wizard.xml",              CombatStage.PostMoonLord, 0.82f,  32000,  48000,  64000, 32, 0.40f, 0.65f),
		new("boss_centipede",     "data/entities/animals/boss_centipede/boss_centipede.xml",         CombatStage.PostMoonLord, 0.90f,  48000,  72000,  96000, 36, 0.30f, 0.80f),
	];

	public static readonly BossCurveRow SkyApparitionBoss =
		new("sky_apparition", SkyApparitionFile, CombatStage.PostGolem, 0.35f, 16000, 25000, 34000, 26, 0.50f, 1.00f);

	private static readonly Dictionary<string, BossCurveRow> BossByFile = BuildBossByFile();
	private static readonly Dictionary<string, BossCurveRow> BossById = BuildBossById();

	private static Dictionary<string, BossCurveRow> BuildBossByFile()
	{
		var map = new Dictionary<string, BossCurveRow>(StringComparer.OrdinalIgnoreCase);
		foreach (var boss in Bosses) map[boss.File] = boss;
		map["data/entities/animals/boss_limbs/boss_limbs_physics.xml"] = map["data/entities/animals/boss_limbs/boss_limbs.xml"];
		map["data/entities/misc/magic/heart_fullhp.xml"] = map["data/entities/animals/parallel/tentacles/parallel_tentacles.xml"];
		return map;
	}

	private static Dictionary<string, BossCurveRow> BuildBossById()
	{
		var map = new Dictionary<string, BossCurveRow>(StringComparer.OrdinalIgnoreCase) {
			[SkyApparitionBoss.Id] = SkyApparitionBoss,
		};
		foreach (var boss in Bosses) map[boss.Id] = boss;
		return map;
	}

	public static NoitaDifficultyMode FromStrength(float effectiveStrength) => effectiveStrength >= 3 ? NoitaDifficultyMode.Nightmare
		: effectiveStrength >= 2 ? NoitaDifficultyMode.NewGamePlus : NoitaDifficultyMode.Normal;

	/// <summary>
	/// Graduated player damage susceptibility for native Noita hits across Classic (Normal), Expert (NG+1), and Master (Nightmare).
	/// Non-native Terraria hits always return 1 so Terraria's own difficulty scaling is never multiplied a second time.
	/// </summary>
	public static float Susceptibility(NoitaDifficultyMode mode, string type, bool native = true)
	{
		if (!native || mode == NoitaDifficultyMode.Normal)
			return 1f;
		string kind = NewGamePlusRules.TypeName(type);
		return mode switch {
			NoitaDifficultyMode.NewGamePlus => kind switch {
				"melee" or "poison" => 1.5f,
				"projectile" or "explosion" or "electricity" or "fire" or "drill" or "slice" or "ice" or "radioactive" => 1.25f,
				_ => 1f,
			},
			NoitaDifficultyMode.Nightmare => kind switch {
				"melee" or "poison" => 2f,
				"projectile" or "explosion" or "electricity" or "fire" or "drill" or "slice" or "ice" or "radioactive" => 1.5f,
				_ => 1f,
			},
			_ => 1f,
		};
	}

	public static StageCurveRow StageRow(CombatStage stage) =>
		Stages[Math.Clamp((int)stage, 0, Stages.Length - 1)];

	public static CombatStage StageForTier(int tier) => Math.Clamp(tier, 0, 8) switch {
		0 => CombatStage.PreBoss,
		1 => CombatStage.PostEye,
		2 => CombatStage.PostEvil,
		3 => CombatStage.PostSkeletron,
		4 => CombatStage.EarlyHardmode,
		5 => CombatStage.PostMechOne,
		6 => CombatStage.PostPlantera,
		7 => CombatStage.PostGolem,
		_ => CombatStage.PostMoonLord,
	};

	public static int TierOf(CombatStage stage) => StageRow(stage).Tier;

	public static float BiomeRank(string biome) => biome switch {
		"coalmine" or "coalmine_alt" or "ocean" => 0.15f,
		"desert" => 0.25f,
		"excavationsite" or "snowcave" or "clouds" => 0.35f,
		"corruption_surface" or "crimson_surface" or "hallow_surface" => 0.45f,
		"sandcave" or "fungicave" => 0.55f,
		"corruption" or "crimson" or "hallow" => 0.65f,
		"rainforest" or "rainforest_open" => 0.72f,
		"crypt" => 0.82f,
		"lavalake" => 0.90f,
		"pyramid" => 1.00f,
		_ => 0.00f,
	};

	public static float EffectiveDanger(string biome, float depth = -1f)
	{
		float rank = BiomeRank(biome);
		return depth >= 0f ? Math.Max(rank, Math.Clamp(depth, 0f, 1f) * 0.90f) : rank;
	}

	public static EnemyWeightClass WeightClassOf(double rawNoitaHp) =>
		rawNoitaHp < 1.0 ? EnemyWeightClass.Light : rawNoitaHp <= 8.0 ? EnemyWeightClass.Standard : EnemyWeightClass.Heavy;

	public static double BodyFactor(double rawNoitaHp)
	{
		double h = Math.Max(0.05, double.IsFinite(rawNoitaHp) ? rawNoitaHp : 1.0);
		if (h < 1.0)
			return Math.Max(0.05, Math.Pow(h, 1.15));
		if (h <= 8.0)
			return Math.Pow(h, 0.52);
		return Math.Pow(8.0, 0.52) * Math.Pow(h / 8.0, 0.38);
	}

	public static (double HpScale, float DefenseScale, double PrimaryMultiplier) OrdinaryResistanceFactors(
		DamageResistanceProfile? resistance)
	{
		var r = resistance ?? DamageResistanceProfile.Neutral;
		if (r.AllImmune)
			return (1.0, 0f, 1.0);
		double proj = Math.Max(0.0, r.Projectile);
		double melee = Math.Max(0.0, r.Melee);
		double exp = Math.Max(0.0, r.Explosion);
		double slice = Math.Max(0.0, r.Slice);
		double throughput = 0.55 * proj + 0.25 * melee + 0.12 * exp + 0.08 * slice;
		double hpScale = throughput < 0.95 ? Math.Clamp(Math.Pow(Math.Max(0.05, throughput), 0.65), 0.20, 1.0) : 1.0;
		float defScale = proj <= 0.05 ? (melee < 0.60 ? 0.25f : 0.45f)
			: proj <= 0.35 ? 0.50f
			: proj <= 0.60 ? 0.75f
			: 1.00f;
		double primary = proj > 0.05
			? Math.Max(proj, Math.Max(melee * 0.85, 0.50 * Math.Max(exp, slice)))
			: Math.Max(melee * 0.85, 0.35 * Math.Max(exp, slice));
		return (hpScale, defScale, Math.Max(0.15, primary));
	}

	public static float AttackIntervalFor(NoitaDifficultyMode mode, CombatStage stage, NativeEnemyDifficulty nativeNightmare = default)
	{
		var row = StageRow(stage);
		return mode switch {
			NoitaDifficultyMode.NewGamePlus => row.ExpertAttackInterval,
			NoitaDifficultyMode.Nightmare => MasterAttackInterval(row.Tier, nativeNightmare),
			_ => 1f,
		};
	}

	private static float MasterAttackInterval(int tier, NativeEnemyDifficulty native)
	{
		float targetInterval = native.AttackInterval is > 0f and < 1f ? native.AttackInterval : 0.50f;
		float blend = Math.Clamp((tier + 1f) / 6f, 0f, 1f);
		return 1f - blend * (1f - targetInterval);
	}

	public static CalibratedEnemyProfile CalibrateOrdinary(
		NoitaDifficultyMode mode,
		CombatStage stage,
		string biome,
		float depth,
		double rawNoitaHp,
		string file = null,
		NativeEnemyDifficulty nativeNightmare = default,
		float extraLifeScale = 1f,
		DamageResistanceProfile? resistance = null)
	{
		double safeRaw = Math.Max(0.04, double.IsFinite(rawNoitaHp) ? rawNoitaHp : 1.0);
		float danger = EffectiveDanger(biome, depth);
		var row = StageRow(stage);
		var (safeHp, dangerHp) = row.AnchorHp(mode);
		double anchorDisplayHp = safeHp + danger * (dangerHp - safeHp);
		var (hpScale, defScale, primaryEff) = OrdinaryResistanceFactors(resistance);
		double classMultiplier = BodyFactor(safeRaw) * hpScale;
		double modeFloor = hpScale < 0.50
			? mode switch { NoitaDifficultyMode.NewGamePlus => 1.5, NoitaDifficultyMode.Nightmare => 2.0, _ => 1.0 }
			: mode switch { NoitaDifficultyMode.NewGamePlus => 2.0, NoitaDifficultyMode.Nightmare => 3.0, _ => 1.0 };
		double scale = float.IsFinite(extraLifeScale) && extraLifeScale > 0f ? extraLifeScale : 1.0;
		double nativeFloor = safeRaw * DisplayUnits * modeFloor * Math.Min(1.0, scale);
		double curved = anchorDisplayHp * classMultiplier;
		if (safeRaw < 50.0) {
			// Cap ordinary enemy EHP against primary weapons/spells at 3.8x the stage's danger anchor
			// so heavy-resistance or projectile-immune mobs never inflate into mini-bosses.
			double maxPanelByEhp = dangerHp * 3.8 * primaryEff;
			curved = Math.Min(curved, maxPanelByEhp);
		}
		if (file != null && string.Equals(WakArchive.Normalize(file), PolypProjectileFile, StringComparison.OrdinalIgnoreCase)) {
			curved *= 0.35;
			nativeFloor *= 0.35;
		}
		double targetDisplayHp = Math.Max(nativeFloor, curved * scale);
		int displayLife = Math.Max(1, (int)Math.Ceiling(targetDisplayHp));
		double maxNoitaHp = displayLife / DisplayUnits;

		float baseDef = row.SafeDefense + danger * (row.DangerDefense - row.SafeDefense);
		float defWeight = safeRaw <= 0.25 ? 0.22f
			: safeRaw < 1.0 ? 0.55f
			: safeRaw <= 8.0 ? 1.00f
			: 1.15f;
		int defense = Math.Max(0, (int)Math.Round(baseDef * defWeight * defScale));
		float interval = AttackIntervalFor(mode, stage, nativeNightmare);
		return new(maxNoitaHp, displayLife, defense, interval);
	}

	public static bool TryGetBossCurve(string fileOrId, out BossCurveRow row, bool skyApparition = false)
	{
		if (skyApparition) {
			row = SkyApparitionBoss;
			return true;
		}
		if (!string.IsNullOrEmpty(fileOrId)) {
			string norm = WakArchive.Normalize(fileOrId);
			if (BossByFile.TryGetValue(norm, out row) || BossById.TryGetValue(fileOrId, out row))
				return true;
		}
		row = default;
		return false;
	}

	public static CalibratedEnemyProfile CalibrateBoss(
		NoitaDifficultyMode mode,
		CombatStage stage,
		string biome,
		float depth,
		string fileOrId,
		double rawNoitaHp = 40.0,
		double activatedNoitaHp = 0.0,
		bool skyApparition = false,
		NativeEnemyDifficulty nativeNightmare = default,
		float extraLifeScale = 1f)
	{
		if (!TryGetBossCurve(fileOrId, out var boss, skyApparition)) {
			// Fallback for any custom/unlisted boss entity: 18x the stage's heavy elite profile.
			var elite = CalibrateOrdinary(mode, stage, biome, depth, Math.Max(16.0, rawNoitaHp), fileOrId, nativeNightmare, extraLifeScale);
			int fallbackLife = Math.Max(elite.DisplayLife, (int)Math.Ceiling(elite.DisplayLife * 18.0));
			return new(fallbackLife / DisplayUnits, fallbackLife, elite.HostWeaponDefense + 10, elite.AttackInterval);
		}

		float danger = EffectiveDanger(biome, depth);
		double stageGrowth = 1.0 + 0.10 * Math.Max(0, (int)stage - (int)boss.DebutStage);
		double dangerBonus = 1.0 + 0.10 * Math.Max(0f, danger - boss.DefaultDanger);
		double dynamicFactor = 1.0;

		if (boss.Id == "islandspirit" && activatedNoitaHp > IslandSpiritBaseNoitaHp) {
			dynamicFactor = Math.Clamp(activatedNoitaHp / IslandSpiritBaseNoitaHp, 1.0, 4.0);
		}
		else if (boss.Id == "boss_centipede" && activatedNoitaHp > 0.0) {
			double roundZeroOrbHp = KolmiOrbNoitaHp(mode == NoitaDifficultyMode.NewGamePlus ? 1 : 0);
			if (activatedNoitaHp > roundZeroOrbHp * 1.01)
				dynamicFactor = activatedNoitaHp / roundZeroOrbHp;
		}

		double scale = float.IsFinite(extraLifeScale) && extraLifeScale > 0f ? extraLifeScale : 1.0;
		double targetDisplayHp = boss.BaseHp(mode) * stageGrowth * dangerBonus * dynamicFactor * scale;
		int displayLife = Math.Max(1, (int)Math.Ceiling(targetDisplayHp));
		double maxNoitaHp = displayLife / DisplayUnits;
		int defense = boss.Defense == 0 ? 0 : boss.Defense + Math.Max(0, (int)stage - (int)boss.DebutStage) * 2;
		float interval = AttackIntervalFor(mode, stage, nativeNightmare);
		return new(maxNoitaHp, displayLife, defense, interval);
	}

	/// <summary>
	/// Ordinary-world Classic Terraria boss baseline used when difficulty balance scaling is disabled, keeping bosses at
	/// their debut Terraria HP and host weapon defense (e.g. High Alchemist 10,500 HP) rather than unscaled raw Noita HP.
	/// </summary>
	public static CalibratedEnemyProfile CalibrateClassicBoss(
		string fileOrId,
		double rawNoitaHp = 40.0,
		double activatedNoitaHp = 0.0,
		bool skyApparition = false)
	{
		CombatStage debut = TryGetBossCurve(fileOrId, out var boss, skyApparition) ? boss.DebutStage : CombatStage.PreBoss;
		return CalibrateBoss(NoitaDifficultyMode.Normal, debut, biome: null, depth: -1f, fileOrId, rawNoitaHp, activatedNoitaHp, skyApparition);
	}

	/// <summary>
	/// Resolves <c>NPC.lifeMax</c> during <c>SetDefaults</c> so Bestiary, ContentSamples, helper-mod browsers, and external
	/// <c>OnSpawn</c> hooks observe Terraria-calibrated boss HP immediately rather than raw Noita XML HP.
	/// </summary>
	public static int DefaultCatalogLifeMax(
		string file,
		float rawNoitaHp,
		bool boss,
		bool inWorld,
		bool balanceAdjustment,
		NoitaDifficultyMode mode,
		bool nativeWorld = false)
	{
		int rawLife = Math.Max(1, (int)Math.Min(int.MaxValue, rawNoitaHp * (float)DisplayUnits));
		if (!nativeWorld && boss && TryGetBossCurve(file, out var curve))
			return inWorld && balanceAdjustment ? curve.BaseHp(mode) : curve.ClassicHp;
		return rawLife;
	}

	public static float NormalizedDepth(float worldY, float surfaceY, float underworldY) =>
		Math.Clamp((worldY - surfaceY) / Math.Max(1f, underworldY - surfaceY), 0f, 1f);

	/// <summary>Ordinary-world depth adapter: Terraria's surface to the top of the Underworld maps to native y=500..10500.</summary>
	public static float NativeDepth(float worldY, float surfaceY, float underworldY) =>
		500 + NormalizedDepth(worldY, surfaceY, underworldY) * 10000;

	public static NativeEnemyDifficulty LiteNormal(CombatStage stage, string biome = null, float depth = -1f)
	{
		var row = StageRow(stage);
		float danger = EffectiveDanger(biome, depth);
		float hp = (row.ClassicSafeHp + danger * (row.ClassicDangerHp - row.ClassicSafeHp)) / (float)DisplayUnits;
		return new(hp, 1f);
	}

	public static NativeEnemyDifficulty LiteNewGamePlus(CombatStage stage, float worldY, float surfaceY, float underworldY, string biome = null)
	{
		var row = StageRow(stage);
		float depth = NormalizedDepth(worldY, surfaceY, underworldY);
		float danger = biome == null ? depth : EffectiveDanger(biome, depth);
		float hp = (row.ExpertSafeHp + danger * (row.ExpertDangerHp - row.ExpertSafeHp)) / (float)DisplayUnits;
		return new(hp, row.ExpertAttackInterval);
	}

	public static NativeEnemyDifficulty LiteNewGamePlus(int tier, float worldY, float surfaceY, float underworldY, string biome = null) =>
		LiteNewGamePlus(StageForTier(tier), worldY, surfaceY, underworldY, biome);

	public static NativeEnemyDifficulty LiteNightmare(CombatStage stage, string biome, NativeEnemyDifficulty native, float depth = -1f)
	{
		var row = StageRow(stage);
		float danger = EffectiveDanger(biome, depth);
		float hp = (row.MasterSafeHp + danger * (row.MasterDangerHp - row.MasterSafeHp)) / (float)DisplayUnits;
		return new(hp, MasterAttackInterval(row.Tier, native));
	}

	public static NativeEnemyDifficulty LiteNightmare(int tier, string biome, NativeEnemyDifficulty native, float depth = -1f) =>
		LiteNightmare(StageForTier(tier), biome, native, depth);

	public static float NightmareWandY(float worldY, float surfaceY, float underworldY, int tier)
	{
		float depth = NormalizedDepth(worldY, surfaceY, underworldY);
		float mapped = 4096f + depth * 8192f;
		float cap = Math.Clamp(tier, 0, 8) switch {
			<= 1 => 4096f,
			<= 3 => 6144f,
			<= 5 => 8192f,
			<= 7 => 10240f,
			_ => 12288f,
		};
		return Math.Min(mapped, cap);
	}

	public static int AttackFrames(int nativeFrames, float interval) =>
		nativeFrames <= 0 ? nativeFrames : Math.Max(1, (int)(nativeFrames * Math.Clamp(interval, .001f, 1000)));
}
