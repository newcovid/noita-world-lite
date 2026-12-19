using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Wand;

/// <summary>One literal sprite entry from Noita's data/scripts/gun/procedural/wands.lua.</summary>
public readonly record struct WandSpriteSpec(
	string Name,
	string File,
	float GripX,
	float GripY,
	float TipX,
	float TipY,
	float FireRateWait,
	float ActionsPerRound,
	float ShuffleDeckWhenEmpty,
	float DeckCapacity,
	float SpreadDegrees,
	float ReloadTime)
{
	public static readonly WandSpriteSpec Fallback = new(
		"Spread staff", "data/items_gfx/wands/wand_0000.png", 2f, 5f, 21f, 5f, 4f, 1f, 0f, 5f, 1f, 1f);

	internal static readonly IReadOnlyList<WandSpriteSpec> FallbackList = [Fallback];
}

/// <summary>
/// Pure-C# wand builder matching Noita's gun_procedural.lua / gun_procedural_better.lua stat distributions and GetWand
/// sprite selection without running gameplay Lua (safe on singleplayer, server, multiplayer client ItemLoot/shops, and crafts).
/// </summary>
public static class ProceduralWandBuilder
{
	private readonly record struct IntProb(double Prob, int Min, int Max, int Mean, float Sharpness, byte Extra = 0);
	private readonly record struct FloatProb(double Prob, float Min, float Max, float Mean, float Sharpness);

	private static readonly IntProb[] NormalCapacityProbs = [
		new(1.00, 3, 10, 6, 2f),
		new(0.10, 2, 7, 4, 4f, 1),
		new(0.05, 1, 5, 3, 4f, 1),
		new(0.15, 5, 11, 8, 2f),
		new(0.12, 2, 20, 8, 4f),
		new(0.15, 3, 12, 6, 6f, 2),
		new(1.00, 1, 20, 6, 0f),
	];
	private static readonly IntProb[] BetterCapacityProbs = [new(1.00, 5, 13, 8, 2f)];

	private static readonly IntProb[] NormalReloadProbs = [
		new(1.00, 5, 60, 30, 2f),
		new(0.50, 1, 100, 40, 2f),
		new(0.02, 1, 100, 40, 0f),
		new(0.35, 1, 240, 40, 0f, 3),
	];
	private static readonly IntProb[] BetterReloadProbs = [new(1.00, 5, 40, 20, 2f)];

	private static readonly IntProb[] NormalDelayProbs = [
		new(1.00, 1, 30, 5, 2f),
		new(0.10, 1, 50, 15, 3f),
		new(0.10, -15, 15, 0, 3f),
		new(0.45, 0, 35, 12, 0f),
	];
	private static readonly IntProb[] BetterDelayProbs = [new(1.00, 1, 35, 5, 2f)];

	private static readonly IntProb[] NormalSpreadProbs = [
		new(1.00, -5, 10, 0, 3f),
		new(0.10, -35, 35, 0, 0f),
	];
	private static readonly IntProb[] BetterSpreadProbs = [new(1.00, -1, 2, 0, 3f)];

	private static readonly FloatProb[] NormalSpeedProbs = [
		new(1.00, 0.8f, 1.2f, 1.0f, 6f),
		new(0.05, 1.0f, 2.0f, 1.1f, 3f),
		new(0.05, 0.5f, 1.0f, 0.9f, 3f),
		new(1.00, 0.8f, 1.2f, 1.0f, 0f),
		new(0.001, 1.0f, 10.0f, 5.0f, 2f),
	];
	private static readonly FloatProb[] BetterSpeedProbs = [new(1.00, 0.8f, 1.2f, 1.0f, 6f)];

	private static readonly IntProb[] ActionsPerRoundProbs = [new(1.00, 1, 3, 1, 3f)];

	private sealed class GunData
	{
		public double Cost;
		public int DeckCapacity;
		public int ActionsPerRound;
		public int ReloadTime;
		public int ShuffleDeckWhenEmpty = 1;
		public int FireRateWait;
		public float SpreadDegrees;
		public float SpeedMultiplier = 1f;
		public double ProbUnshuffle = 0.1;
		public double ProbDrawMany = 0.15;
		public float ManaChargeSpeed;
		public float ManaMax;
		public int ForceUnshuffle;
		public int IsRare;
	}

	public static (int Cost, int ScriptLevel, bool Better) ParametersFor(int level, bool better)
	{
		if (level >= 10) return (200, 11, false);
		int clamped = Math.Clamp(level, 1, 6);
		int cost = clamped switch {
			1 => 30,
			2 => 40,
			3 => 60,
			4 => 80,
			5 => 100,
			_ => 120,
		};
		return (cost, clamped, better);
	}

	/// <summary>Builds a deterministic authored wand (for tiered wand crafting recipes) with matching Noita sprite and anchors.</summary>
	public static GeneratedWand Authored(IReadOnlyList<WandSpriteSpec> sprites, WandStats stats, int level, IReadOnlyList<string> spells)
	{
		WandSpriteSpec sprite = SelectBestSprite(sprites, stats, rng: null);
		var copy = stats.Clone();
		var cards = new List<string>(spells.Count);
		for (int i = 0; i < spells.Count && i < copy.Capacity; i++)
			if (!string.IsNullOrEmpty(spells[i])) cards.Add(spells[i]);
		return new GeneratedWand {
			Stats = copy,
			Spells = cards,
			Sprite = sprite.File,
			Name = "",
			Level = level,
			GripX = sprite.GripX,
			GripY = sprite.GripY,
			TipX = sprite.TipX,
			TipY = sprite.TipY,
		};
	}

	/// <summary>Generates a Noita wand from level and (x, y) seed with zero Lua execution.</summary>
	public static GeneratedWand Generate(IReadOnlyList<WandSpriteSpec> sprites, ActionCatalog catalog, uint worldSeed,
		int level, bool better, double x, double y, int newGamePlus = 0, bool forceUnshuffle = false, bool populateCards = true)
	{
		if (catalog == null) return null;
		var (cost, scriptLevel, useBetter) = ParametersFor(level, better);
		var rng = new NoitaRandom(() => newGamePlus) { WorldSeed = worldSeed };
		rng.SetSeed(x, y);

		GunData gun = BuildGunData(rng, cost, scriptLevel, useBetter, forceUnshuffle);
		var stats = new WandStats {
			ActionsPerRound = Math.Max(1, gun.ActionsPerRound),
			Shuffle = gun.ShuffleDeckWhenEmpty != 0,
			ReloadTime = gun.ReloadTime,
			Capacity = Math.Max(1, gun.DeckCapacity),
			FireRateWait = gun.FireRateWait,
			SpreadDegrees = gun.SpreadDegrees,
			SpeedMultiplier = gun.SpeedMultiplier > 0f ? gun.SpeedMultiplier : 1f,
			ManaMax = gun.ManaMax,
			ManaChargeSpeed = gun.ManaChargeSpeed,
		};

		WandSpriteSpec sprite;
		var spells = new List<string>();
		if (!populateCards) {
			sprite = SelectBestSprite(sprites, stats, rng);
		}
		else if (useBetter) {
			AddRandomCards(rng, catalog, x, y, scriptLevel, useBetter: true, gun, stats, spells);
			sprite = SelectBestSprite(sprites, stats, rng);
		}
		else {
			sprite = SelectBestSprite(sprites, stats, rng);
			AddRandomCards(rng, catalog, x, y, scriptLevel, useBetter: false, gun, stats, spells);
		}

		return new GeneratedWand {
			Stats = stats,
			Spells = spells,
			Sprite = sprite.File,
			Name = "",
			Level = scriptLevel,
			GripX = sprite.GripX,
			GripY = sprite.GripY,
			TipX = sprite.TipX,
			TipY = sprite.TipY,
		};
	}

	public static WandSpriteSpec SelectBestSprite(IReadOnlyList<WandSpriteSpec> sprites, WandStats stats, NoitaRandom rng = null)
	{
		if (sprites == null || sprites.Count == 0)
			return WandSpriteSpec.Fallback;

		float fireRate = Clamp(((stats.FireRateWait + 5f) / 7f) - 1f, 0f, 4f);
		float perRound = Clamp(stats.ActionsPerRound - 1f, 0f, 2f);
		float shuffle = stats.Shuffle ? 1f : 0f;
		float capacity = Clamp((stats.Capacity - 3f) / 3f, 0f, 7f);
		float spread = Clamp(((stats.SpreadDegrees + 5f) / 5f) - 1f, 0f, 2f);
		float reload = Clamp(((stats.ReloadTime + 5f) / 25f) - 1f, 0f, 2f);

		WandSpriteSpec best = sprites[0];
		float bestScore = 1000f;
		for (int i = 0; i < sprites.Count; i++) {
			WandSpriteSpec candidate = sprites[i];
			float score =
				MathF.Abs(fireRate - candidate.FireRateWait) * 2f +
				MathF.Abs(perRound - candidate.ActionsPerRound) * 20f +
				MathF.Abs(shuffle - candidate.ShuffleDeckWhenEmpty) * 30f +
				MathF.Abs(capacity - candidate.DeckCapacity) * 5f +
				MathF.Abs(spread - candidate.SpreadDegrees) +
				MathF.Abs(reload - candidate.ReloadTime);
			if (score <= bestScore) {
				best = candidate;
				bestScore = score;
				if (score == 0f && rng != null && rng.Next(0, 100) < 33)
					return best;
			}
		}
		return best;
	}

	private static GunData BuildGunData(NoitaRandom rng, double cost, int level, bool better, bool forceUnshuffle)
	{
		var gun = new GunData();
		if (level == 1 && rng.Next(0, 100) < 50)
			cost += 5;
		cost += rng.Next(-3, 3);
		gun.Cost = cost;
		gun.ManaChargeSpeed = 50 * level + rng.Next(-5, 5 * level);
		gun.ManaMax = 50 + 150 * level + rng.Next(-5, 5) * 10;

		if (rng.Next(0, 100) < 20) {
			gun.ManaChargeSpeed = (50f * level + rng.Next(-5, 5 * level)) / 5f;
			gun.ManaMax = (50f + 150f * level + rng.Next(-5, 5) * 10f) * 3f;
		}
		if (rng.Next(0, 100) < 15) {
			gun.ManaChargeSpeed = (50f * level + rng.Next(-5, 5 * level)) * 5f;
			gun.ManaMax = (50f + 150f * level + rng.Next(-5, 5) * 10f) / 3f;
		}
		if (gun.ManaMax < 50f) gun.ManaMax = 50f;
		if (gun.ManaChargeSpeed < 10f) gun.ManaChargeSpeed = 10f;

		if (rng.Next(0, 100) < 15 + level * 6)
			gun.ForceUnshuffle = 1;
		if (rng.Next(0, 100) < 5) {
			gun.IsRare = 1;
			gun.Cost += 65;
		}

		string[] vars1 = ["reload_time", "fire_rate_wait", "spread_degrees", "speed_multiplier"];
		string[] vars3 = ["shuffle_deck_when_empty", "actions_per_round"];
		Shuffle(rng, vars1);
		if (gun.ForceUnshuffle != 1) Shuffle(rng, vars3);

		foreach (string v in vars1) ApplyVariable(rng, gun, v, better);
		ApplyVariable(rng, gun, "deck_capacity", better);
		foreach (string v in vars3) ApplyVariable(rng, gun, v, better);

		if (gun.Cost > 5 && rng.Next(0, 1000) < 995) {
			double divisor = gun.ShuffleDeckWhenEmpty == 1 ? 5.0 : 10.0;
			gun.DeckCapacity += (int)Math.Round(gun.Cost / divisor);
			gun.Cost = 0;
		}

		if (forceUnshuffle)
			gun.ShuffleDeckWhenEmpty = 0;
		if (rng.Next(0, 10000) <= 9999)
			gun.DeckCapacity = Math.Clamp(gun.DeckCapacity, 2, 26);
		if (gun.DeckCapacity <= 1)
			gun.DeckCapacity = 2;

		if (gun.ReloadTime >= 60) {
			void AddActions()
			{
				gun.ActionsPerRound++;
				if (rng.Next(0, 100) < 70) AddActions();
			}
			AddActions();
			if (rng.Next(0, 100) < 50) {
				int nextPerRound = gun.DeckCapacity;
				for (int i = 0; i < 6; i++) {
					int temp = rng.Next(Math.Min(gun.ActionsPerRound, gun.DeckCapacity), Math.Max(gun.ActionsPerRound, gun.DeckCapacity));
					if (temp < nextPerRound) nextPerRound = temp;
				}
				gun.ActionsPerRound = nextPerRound;
			}
		}

		gun.ActionsPerRound = Math.Clamp(gun.ActionsPerRound, 1, gun.DeckCapacity);
		return gun;
	}

	private static void ApplyVariable(NoitaRandom rng, GunData gun, string variable, bool better)
	{
		double cost = gun.Cost;
		switch (variable) {
			case "reload_time": {
				IntProb p = Pick(rng, better ? BetterReloadProbs : NormalReloadProbs, gun);
				int min = (int)Math.Round(Clamp((float)(60.0 - cost * 5.0), 1f, 240f));
				gun.ReloadTime = Math.Clamp(rng.Distribution(p.Min, p.Max, p.Mean, p.Sharpness), min, 1024);
				gun.Cost -= (60.0 - gun.ReloadTime) / 5.0;
				return;
			}
			case "fire_rate_wait": {
				IntProb p = Pick(rng, better ? BetterDelayProbs : NormalDelayProbs, gun);
				int min = (int)Math.Round(Clamp((float)(16.0 - cost), -50f, 50f));
				gun.FireRateWait = Math.Clamp(rng.Distribution(p.Min, p.Max, p.Mean, p.Sharpness), min, 50);
				gun.Cost -= 16.0 - gun.FireRateWait;
				return;
			}
			case "spread_degrees": {
				IntProb p = Pick(rng, better ? BetterSpreadProbs : NormalSpreadProbs, gun);
				float min = Clamp((float)(cost / -1.5), -35f, 35f);
				gun.SpreadDegrees = Clamp(rng.Distribution(p.Min, p.Max, p.Mean, p.Sharpness), min, 35f);
				gun.Cost -= 16.0 - gun.SpreadDegrees;
				return;
			}
			case "speed_multiplier": {
				FloatProb p = Pick(rng, better ? BetterSpeedProbs : NormalSpeedProbs);
				gun.SpeedMultiplier = rng.Distribution(p.Min, p.Max, p.Mean, p.Sharpness);
				return;
			}
			case "deck_capacity": {
				IntProb p = Pick(rng, better ? BetterCapacityProbs : NormalCapacityProbs, gun);
				double max = Clamp((float)(cost / 5.0 + 6.0), 1f, 20f);
				if (gun.ForceUnshuffle == 1) {
					max = (cost - 15.0) / 5.0;
					if (max > 6.0)
						max = 6.0 + (cost - 45.0) / 10.0;
				}
				int maxCap = (int)Math.Round(Clamp((float)max, 1f, 20f));
				gun.DeckCapacity = Math.Clamp(rng.Distribution(p.Min, p.Max, p.Mean, p.Sharpness), 1, Math.Max(1, maxCap));
				gun.Cost -= (gun.DeckCapacity - 6) * 5.0;
				return;
			}
			case "shuffle_deck_when_empty": {
				int roll = gun.ForceUnshuffle == 1 ? 1 : rng.Next(0, 1);
				double needed = 15.0 + gun.DeckCapacity * 5.0;
				if (roll == 1 && cost >= needed && gun.DeckCapacity <= 9) {
					gun.ShuffleDeckWhenEmpty = 0;
					gun.Cost -= needed;
				}
				return;
			}
			case "actions_per_round": {
				IntProb p = Pick(rng, ActionsPerRoundProbs, gun);
				int cap = gun.DeckCapacity;
				Span<double> actionCosts = [0, 5 + cap * 2, 15 + cap * 3.5, 35 + cap * 5, 45 + cap * cap];
				int max = 1;
				for (int i = 0; i < actionCosts.Length; i++)
					if (actionCosts[i] <= cost) max = i + 1;
				max = Math.Clamp(max, 1, Math.Max(1, cap));
				gun.ActionsPerRound = Math.Clamp(rng.Distribution(p.Min, p.Max, p.Mean, p.Sharpness), 1, max);
				gun.Cost -= actionCosts[Math.Clamp(gun.ActionsPerRound, 1, actionCosts.Length) - 1];
				return;
			}
		}
	}

	private static void AddRandomCards(NoitaRandom rng, ActionCatalog catalog, double x, double y, int origLevel, bool useBetter,
		GunData gun, WandStats stats, List<string> spells)
	{
		string PickAction(int lvl, ActionType type, int offset) =>
			catalog.Random(x, y, lvl, offset, rng.Seed, type, PersistentFlagRules.AlwaysUnlocked) is { Length: > 0 } id ? id : "LIGHT_BULLET";

		int goodCards = 5;
		if (rng.Next(0, 100) < 7) goodCards = rng.Next(20, 50);
		if (gun.IsRare == 1) goodCards *= 2;

		int level = origLevel - 1;
		int deckCapacity = gun.DeckCapacity;
		int cardCount = rng.Next(1, 3);
		string bulletCard = PickAction(level, ActionType.Projectile, 0);
		int randomBullets = 0;
		int goodCardCount = 0;

		if (rng.Next(0, 100) < 50 && cardCount < 3) cardCount++;
		if (rng.Next(0, 100) < 10 || gun.IsRare == 1) cardCount += rng.Next(1, 2);

		goodCards = rng.Next(5, 45);
		int low = Math.Max(1, (int)Math.Round(0.51 * deckCapacity));
		cardCount = rng.Next(Math.Min(low, deckCapacity), Math.Max(low, deckCapacity));
		cardCount = Math.Clamp(cardCount, 1, Math.Max(1, deckCapacity - 1));

		if (rng.Next(0, 100) < origLevel * 10 - 5)
			randomBullets = 1;

		if (rng.Next(0, 100) < 4 || gun.IsRare == 1) {
			int p = rng.Next(0, 100);
			ActionType alwaysType = p < 85 ? ActionType.Modifier : p < 93 ? ActionType.StaticProjectile : ActionType.Projectile;
			if (p is >= 77 and < 85) goodCardCount++;
			string permanent = PickAction(level + 1, alwaysType, 666);
			if (permanent.Length > 0)
				stats.AlwaysCasts.Add(permanent);
		}

		bool structured = useBetter || rng.Next(0, 100) < 50;
		if (structured) {
			if (!useBetter) {
				int extraLevel = level;
				while (rng.Next(1, 10) == 10) {
					extraLevel++;
					bulletCard = PickAction(extraLevel, ActionType.Projectile, 0);
				}
			}
			if (cardCount < 3) {
				if (cardCount > 1 && rng.Next(0, 100) < 20) {
					spells.Add(PickAction(level, ActionType.Modifier, 2));
					cardCount--;
				}
				for (int i = 0; i < cardCount; i++)
					spells.Add(bulletCard);
			}
			else {
				if (rng.Next(0, 100) < 40) {
					spells.Add(PickAction(level, ActionType.DrawMany, 1));
					cardCount--;
				}
				if (cardCount > 3 && rng.Next(0, 100) < 40) {
					spells.Add(PickAction(level, ActionType.DrawMany, 1));
					cardCount--;
				}
				if (rng.Next(0, 100) < 80) {
					spells.Add(PickAction(level, ActionType.Modifier, 2));
					cardCount--;
				}
				for (int i = 0; i < cardCount; i++)
					spells.Add(bulletCard);
			}
		}
		else {
			for (int i = 1; i <= cardCount; i++) {
				if (rng.Next(0, 100) < goodCards && cardCount > 2) {
					ActionType kind;
					if (goodCardCount == 0 && gun.ActionsPerRound == 1) {
						kind = ActionType.DrawMany;
						goodCardCount++;
					}
					else {
						kind = rng.Next(0, 100) < 83 ? ActionType.Modifier : ActionType.DrawMany;
					}
					spells.Add(PickAction(level, kind, i));
				}
				else {
					spells.Add(bulletCard);
					if (randomBullets == 1)
						bulletCard = PickAction(level, ActionType.Projectile, i);
				}
			}
		}
	}

	private static IntProb Pick(NoitaRandom rng, IntProb[] table, GunData gun)
	{
		double total = 0;
		for (int i = 0; i < table.Length; i++) total += table[i].Prob;
		double r = rng.Next() * total;
		for (int i = 0; i < table.Length; i++) {
			if (r <= table[i].Prob || i == table.Length - 1) {
				switch (table[i].Extra) {
					case 1: gun.ProbUnshuffle += 0.8; break;
					case 2: gun.ProbDrawMany += 0.8; break;
					case 3: gun.ProbUnshuffle += 0.5; break;
				}
				return table[i];
			}
			r -= table[i].Prob;
		}
		return table[^1];
	}

	private static FloatProb Pick(NoitaRandom rng, FloatProb[] table)
	{
		double total = 0;
		for (int i = 0; i < table.Length; i++) total += table[i].Prob;
		double r = rng.Next() * total;
		for (int i = 0; i < table.Length; i++) {
			if (r <= table[i].Prob || i == table.Length - 1)
				return table[i];
			r -= table[i].Prob;
		}
		return table[^1];
	}

	private static void Shuffle<T>(NoitaRandom rng, T[] items)
	{
		for (int i = items.Length - 1; i >= 1; i--) {
			int j = rng.Next(1, i + 1) - 1;
			(items[i], items[j]) = (items[j], items[i]);
		}
	}

	private static float Clamp(float value, float lower, float upper)
	{
		if (lower > upper) (lower, upper) = (upper, lower);
		return MathF.Max(lower, MathF.Min(upper, value));
	}
}
