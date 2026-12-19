using System.Collections.Generic;
using System.ComponentModel;
using System;
using Microsoft.Xna.Framework;
using Newtonsoft.Json;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace NoitaWorld.Content;

public enum FogExplorationMode
{
	Default,
	HeavyClearAtPlayer,
	HeavyClearWithMagic,
	HeavyNoClear,
}

public sealed class NoitaWorldClientConfig : ModConfig
{
	public override ConfigScope Mode => ConfigScope.ClientSide;

	[Header("AudioAndControls")]
	[DefaultValue(false)]
	public bool NativeMusic { get; set; }

	[DefaultValue(true)]
	public bool EnableLevitation { get; set; } = true;

	[DefaultValue(LevitationTiming.NativeReservesFirst)]
	public LevitationTiming LevitationStart { get; set; } = LevitationTiming.NativeReservesFirst;

	[Header("HudAndBanners")]
	[DefaultValue(QuickBarVisibilityMode.Auto)]
	public QuickBarVisibilityMode ClosedQuickBarMode { get; set; } = QuickBarVisibilityMode.Auto;

	[DefaultValue(true)]
	public bool NativeStatusSidebar { get; set; } = true;

	[DefaultValue(true)]
	public bool NativePotionFill { get; set; } = true;

	[DefaultValue(true)]
	public bool FungalShiftBanner { get; set; } = true;

	[DefaultValue(true)]
	public bool ImportantNoticeBanner { get; set; } = true;

	[DefaultValue(true)]
	public bool TerrariaEventBanner { get; set; } = true;

	[DefaultValue(true)]
	public bool BiomeEntryBanner { get; set; } = true;

	[DefaultValue(true)]
	public bool RepeatBiomeEntryBanner { get; set; } = true;

	[DefaultValue(true)]
	public bool ShowProjectileDamageNumbers { get; set; } = true;

	[Header("FeedbackAndEffects")]
	[DefaultValue(false)]
	public bool ScreenShake { get; set; }

	[DefaultValue(false)]
	public bool DamageScreenFlash { get; set; }

	[DefaultValue(true)]
	public bool TeleportScreenFlash { get; set; } = true;

	[DefaultValue(true)]
	public bool SmoothTeleportLight { get; set; } = true;

	[DefaultValue(true)]
	public bool LowHealthVignette { get; set; } = true;

	[DefaultValue(true)]
	public bool StatusDistortion { get; set; } = true;

	[DefaultValue(true)]
	public bool ScriptScreenOverlay { get; set; } = true;

	[Header("LightingAndAtmosphere")]
	[DefaultValue(true)]
	public bool NativeLighting { get; set; } = true;

	[DefaultValue(false)]
	public bool NativeSkylight { get; set; }

	[DefaultValue(true)]
	public bool TemporalGlow { get; set; } = true;

	[DefaultValue(true)]
	public bool ExpandedGlowHistory { get; set; } = true;

	[DefaultValue(true)]
	public bool LiquidRefraction { get; set; } = true;

	[DefaultValue(true)]
	public bool WeatherHaze { get; set; } = true;

	[DefaultValue(0f), Range(0f, 1f)]
	public float AtmosphericDust { get; set; }

	[DefaultValue(false)]
	public bool NativeBiomeAtmosphere { get; set; }

	[Header("WorldVisuals")]
	[DefaultValue(false)]
	public bool NativeSky { get; set; }

	[DefaultValue(false)]
	public bool NativeSkyMountains { get; set; }

	[DefaultValue(false)]
	public bool NativeForestCoat { get; set; }

	[DefaultValue(true)]
	public bool NativeCrystalAppearance { get; set; } = true;

	[DefaultValue(true)]
	public bool NativeRain { get; set; } = true;

	[DefaultValue(true)]
	public bool NativeSnow { get; set; } = true;

	[DefaultValue(true)]
	public bool HostBlizzardVisuals { get; set; } = true;

	[Header("ExplorationFog")]
	[DefaultValue(false)]
	public bool IndependentFog { get; set; }

	[DefaultValue(true)]
	public bool RememberFog { get; set; } = true;

	[DefaultValue(FogExplorationMode.Default)]
	public FogExplorationMode FogMode { get; set; }

	[DefaultValue(false)]
	public bool FogRefill { get; set; }

	[Header("ColorAndSampling")]
	[ColorNoAlpha]
	[DefaultValue(typeof(Color), "255, 255, 255, 255")]
	public Color SceneTint { get; set; } = Color.White;

	[DefaultValue(0f), Range(0f, 1f)]
	public float SceneGrayscale { get; set; }

	[DefaultValue(0f), Range(-0.09f, 0.09f)]
	public float SceneBrightness { get; set; }

	[DefaultValue(1f), Range(0.88f, 1.20f)]
	public float SceneContrast { get; set; } = 1f;

	[DefaultValue(1f), Range(0.68f, 1.695f)]
	public float SceneGamma { get; set; } = 1f;

	[DefaultValue(true)]
	public bool LightingDither { get; set; } = true;

	[DefaultValue(false)]
	public bool SceneLowQuality { get; set; }

	[DefaultValue(false)]
	public bool SceneLowResolution { get; set; }

	[DefaultValue("")]
	public string PostFxImageInit { get; set; } = "";

	public override void OnChanged()
	{
		if (!Terraria.Main.gameMenu)
			Terraria.Main.renderNow = true;
		if (!ScreenShake)
			Runtime.CameraShake.Clear();
		if (!TeleportScreenFlash)
			Runtime.TeleportFlash.Clear();
		if (!SmoothTeleportLight && !Terraria.Main.dedServ)
			ModContent.GetInstance<Rendering.RodTeleportLight>()?.Clear();
	}
}

public enum LevitationTiming
{
	NativeReservesFirst,
	ContinuousHold,
}

public enum QuickBarVisibilityMode
{
	Auto,
	HeldOnly,
	Hidden,
}

public sealed class NoitaWorldServerConfig : ModConfig
{
	public override ConfigScope Mode => ConfigScope.ServerSide;

	[Header("TerrainAndProtection")]
	[DefaultValue(MatterTileMode.ExceptBuildings)]
	[JsonConverter(typeof(TerrainModeConverter))]
	public MatterTileMode TerrainDestruction { get; set; } = MatterTileMode.ExceptBuildings;

	/// <summary>
	/// Which tiles Noita chemistry (acid, fire, melting) may eat. Buildings = tiles in front of player-made walls and their 1-tile outer border.
	/// </summary>
	[DefaultValue(MatterTileMode.ExceptBuildings)]
	public MatterTileMode MatterOnTiles { get; set; } = MatterTileMode.ExceptBuildings;

	[DefaultValue(false)]
	public bool EnemyTerrainDestruction { get; set; } = false;

	/// <summary>
	/// Whether slain Noita enemies leave physical corpses, corpse bleeding, and residual death matter cells.
	/// Off keeps death visuals, drops, and boss triggers while leaving no lingering matter cells.
	/// </summary>
	[DefaultValue(true)]
	public bool EnemyDeathMatter { get; set; } = true;

	/// <summary>
	/// Seconds after which dead corpse ragdolls auto-despawn (0 keeps corpses indefinitely as in Noita).
	/// </summary>
	[DefaultValue(120), Range(0, 600), Increment(15)]
	public int CorpseDespawnSeconds { get; set; } = 120;

	/// <summary>
	/// Seconds after which projectile-embedded ground sprites (sawblades, arrows) spin-fade away (0 keeps them indefinitely).
	/// Natural growing vegetation is never expired by this timer.
	/// </summary>
	[DefaultValue(60), Range(0, 600), Increment(15)]
	public int GroundSpriteDespawnSeconds { get; set; } = 60;

	[DefaultValue(true)]
	public bool ProtectPlatforms { get; set; } = true;

	[DefaultValue(true)]
	public bool ProtectRopes { get; set; } = true;

	[DefaultValue(true)]
	public bool ProtectTorches { get; set; } = true;

	[Header("CombatAndDifficulty")]
	/// <summary>The player's own spells hurt the player, every kind of blow as in Noita; other players follow Terraria's PvP.</summary>
	[DefaultValue(true)]
	public bool SelfDamage { get; set; } = true;

	/// <summary>
	/// Polymorph spells and liquids turn the character into a creature as in Noita (on by default);
	/// when off, the character is never polymorphed.
	/// </summary>
	[DefaultValue(true)]
	public bool PlayerPolymorph { get; set; } = true;

	/// <summary>
	/// Adapts incoming player harm and native enemy life, attack timing and typed susceptibility to the selected mode.
	/// Acquisition, potion contents and Nightmare encounters use their separate mode rules.
	/// </summary>
	[DefaultValue(true)]
	public bool BalanceAdjustment { get; set; } = true;

	[DefaultValue(true)]
	public bool NightmareEncounters { get; set; } = true;

	[DefaultValue(SpellDefenseMode.BalancedTerraria)]
	public SpellDefenseMode SpellDefenseRule { get; set; } = SpellDefenseMode.BalancedTerraria;

	[Header("WorldAndWeather")]
	[DefaultValue(true), ReloadRequired]
	public bool NativeBiomeGameplay { get; set; } = true;

	[DefaultValue(1f), Range(0f, 3f), Increment(0.25f)]
	public float NaturalPropDensity { get; set; } = 1f;

	[DefaultValue(true)]
	public bool PhysicalRain { get; set; } = true;

	[DefaultValue(true)]
	public bool PhysicalSnow { get; set; } = true;

	[DefaultValue(true)]
	public bool PhysicalRareRain { get; set; } = true;

	/// <summary>
	/// "Mod/Tile = noita_material" lines ("= inert" for none): corrects what Cells.TileClassifier guessed for a block.
	/// </summary>
	public List<string> TileMaterials { get; set; } = new();

	public override void OnChanged()
	{
		Cells.MatterSystem.RebuildTileTable();
	}
}

public enum MatterTileMode
{
	Off,
	ExceptBuildings,
	Everywhere,
}

public enum SpellDefenseMode
{
	BalancedTerraria,
	StrictVanilla,
}

/// <summary>Reads defined terrain protection modes by name or integer and writes their enum names.</summary>
public sealed class TerrainModeConverter : JsonConverter<MatterTileMode>
{
	public override MatterTileMode ReadJson(JsonReader reader, Type type, MatterTileMode existing, bool hasExisting, JsonSerializer serializer) => reader.TokenType switch {
		JsonToken.String when Enum.TryParse<MatterTileMode>((string)reader.Value, true, out var mode) && Enum.IsDefined(mode) => mode,
		JsonToken.Integer when Enum.IsDefined(typeof(MatterTileMode), Convert.ToInt32(reader.Value)) => (MatterTileMode)Convert.ToInt32(reader.Value),
		_ => throw new JsonSerializationException("Invalid terrain protection mode."),
	};
	public override void WriteJson(JsonWriter writer, MatterTileMode value, JsonSerializer serializer) => writer.WriteValue(value.ToString());
}

/// <summary>Static access to config values (safe before configs load).</summary>
public static class NoitaWorldConfig
{
	private static NoitaWorldServerConfig C => ModContent.GetInstance<NoitaWorldServerConfig>();
	public static QuickBarVisibilityMode ClosedQuickBarMode => ModContent.GetInstance<NoitaWorldClientConfig>()?.ClosedQuickBarMode ?? QuickBarVisibilityMode.Auto;
	public static bool ScreenShake => ModContent.GetInstance<NoitaWorldClientConfig>()?.ScreenShake ?? false;
	public static MatterTileMode TerrainOnTiles => C?.TerrainDestruction ?? MatterTileMode.ExceptBuildings;
	public static bool EnemyTerrainDestruction => C?.EnemyTerrainDestruction ?? false;
	public static bool EnemyDeathMatter => C?.EnemyDeathMatter ?? true;
	public static int CorpseDespawnSeconds => Core.Entities.AutoDespawnRules.ClampSeconds(C?.CorpseDespawnSeconds ?? Core.Entities.AutoDespawnRules.DefaultCorpseSeconds);
	public static int GroundSpriteDespawnSeconds => Core.Entities.AutoDespawnRules.ClampSeconds(C?.GroundSpriteDespawnSeconds ?? Core.Entities.AutoDespawnRules.DefaultGroundSpriteSeconds);
	public static bool ProtectPlatforms => C?.ProtectPlatforms ?? true;
	public static bool ProtectRopes => C?.ProtectRopes ?? true;
	public static bool ProtectTorches => C?.ProtectTorches ?? true;
	public static bool NightmareEncounters => C?.NightmareEncounters ?? true;
	public static bool TerrainDestruction => TerrainOnTiles != MatterTileMode.Off && Runtime.TerrainProtection.AllowsSource();
	public static bool SelfDamage => C?.SelfDamage ?? true;
	public static bool BalanceAdjustment => C?.BalanceAdjustment ?? true;
	public static SpellDefenseMode SpellDefenseRule => C?.SpellDefenseRule ?? SpellDefenseMode.BalancedTerraria;
	public static bool PlayerPolymorph => C?.PlayerPolymorph ?? true;
	public static MatterTileMode MatterOnTiles => C?.MatterOnTiles ?? MatterTileMode.ExceptBuildings;
	public static bool PhysicalRain => C?.PhysicalRain ?? true;
	public static bool PhysicalSnow => C?.PhysicalSnow ?? true;
	public static bool PhysicalRareRain => C?.PhysicalRareRain ?? true;
	public static float NaturalPropDensity => Math.Clamp(C?.NaturalPropDensity ?? 1f, 0f, 3f);
	public static IReadOnlyList<string> TileMaterials => C?.TileMaterials ?? (IReadOnlyList<string>)System.Array.Empty<string>();
}
