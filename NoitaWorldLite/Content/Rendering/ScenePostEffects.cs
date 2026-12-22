using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Composes Lite's optical layers into Terraria's world capture before its scene filters and interface.</summary>
public sealed partial class ScenePostEffects : ModSystem
{
	internal static HostTileAlbedo TerrainGeometry => ModContent.GetInstance<ScenePostEffects>()?._tiles;
	private const string PerlinNoisePath = "data/shaders/noise_perlin.png";
	private const int MaxAudibleFogOpacity = 240, SkyLightCellSpan = 32 * CellChunk.Size;
	private const float LowResolutionWidth = 426f, LowResolutionHeight = 240f;
	private const float GlowAllocationPadX = 4f, SkyLightOffsetY = 55f, FogGridSpan = 64f, FogOffsetY = 90f;
	private const float WavePhaseCycles = 50f, WaveOffsetScale = 0.002f;
	private const double WaveSpeedRadPerSec = 10.0, TerrariaTwilightTicks = 3600.0;
	private const float DrugStepPerSecond = 0.05f, GradeStepPerSecond = 0.015f, BiomeDustStep = 0.05f, LowHealthThreshold = 1.3333f * 25f;
	private static readonly Vector2 ReferenceView = new(CellWorld.ViewWidth, CellWorld.ViewHeight);
	// The stock low-resolution foreground and background are fixed-size even when the output aspect changes.
	private static readonly Vector4 LowResolutionGrid = new(LowResolutionWidth, LowResolutionHeight, 1f / LowResolutionWidth, 1f / LowResolutionHeight);
	private static readonly Action<SpriteBatch> MatterGlowSource = DrawMatterGlow;
	private static readonly Action<SpriteBatch> ParticleGlowSource = DrawParticleGlow;
	private static readonly Vector4 NeutralGrade = new(1f, 1f, 1f, 0f);
	private static readonly Vector3 NeutralExposure = new(0f, 1f, 1f);
	private static bool _capturing, _scriptLightsActive, _scriptSkyLightActive, _scriptGlowActive;
	internal static bool PreparesLiquid { get; private set; }
	private bool _enabledForDraw, _failed, _scriptFogActive;
	private bool _hostCompositionWarmAttempted, _spriteMaskWarmAttempted, _additiveSpriteWarmAttempted;
	private Texture2D _sceneNoise;
	private Texture2D _dither;
	private PostFxTexture _luaNoise = new(), _luaPerlin = new(), _luaBackground = new();
	private PostFxTexture _luaForeground = new(), _luaUnfilteredGlow = new(), _luaLights = new(), _luaSkyLight = new();
	private PostFxTexture _luaGlow = new(), _luaFog = new();
	private bool HasScriptLayers => _luaBackground.Texture != null || _luaForeground.Texture != null ||
		_scriptLightsActive || _scriptSkyLightActive || _scriptGlowActive || _scriptFogActive;
	private float _dust, _manualDust, _weather, _biomeDust;
	private BiomeDustGrid _biomeDustGrid;
	private bool _spatialDust;
	private IReadOnlyDictionary<string, BiomeAppearance> _biomeAppearance;
	private Vector4 _drugA;
	private Vector2 _drugB;
	private float _drugColor, _nightColor;
	private Vector3 _statusOverlay;
	private ulong _appearanceFrame = ulong.MaxValue;
	private Effect _composition;
	private CompositionHandles _comp;
	private static readonly RenderTargetBinding[] SingleTargetBinding = new RenderTargetBinding[1];

	private static bool TryGetSingleTarget(GraphicsDevice graphics, out RenderTarget2D target)
	{
		if (graphics.GetRenderTargetsNoAllocEXT(null) != 1) {
			target = null;
			return false;
		}
		graphics.GetRenderTargetsNoAllocEXT(SingleTargetBinding);
		target = SingleTargetBinding[0].RenderTarget as RenderTarget2D;
		SingleTargetBinding[0] = default;
		return target != null;
	}

	private static bool IsSingleTargetBound(GraphicsDevice graphics, RenderTarget2D expected) =>
		TryGetSingleTarget(graphics, out var actual) && actual == expected;

	private sealed class CompositionHandles
	{
		internal readonly EffectParameter DustGridUv, WallUv, TileCaptureUv, TilePixelSize, Layered, LiquidOwnership;
		internal readonly EffectParameter ScriptBackgroundEnabled, BackgroundBorder, ForegroundBorder;
		internal readonly EffectParameter ScriptLightsEnabled, ScriptLightsBorder, ScriptSkyLightEnabled, ScriptSkyLightHighQuality, ScriptSkyLightUv, ScriptSkyLightBorder;
		internal readonly EffectParameter ScriptFogEnabled, ScriptFogDustEnabled, ParticleCoverageEnabled, PackedFrontAlbedo, GridRearLayerEnabled, GasOwnerEnabled;
		internal readonly EffectParameter SceneMaskScale, SceneMaskSize, SmoothGlow, GlowUv, RestingLavaAtlasInset;
		internal readonly EffectParameter ScriptGlowEnabled, ScriptGlowBorder, ScriptGlowUv, SceneSourceGrid, Relight;
		internal readonly EffectParameter SkyUv, StockSkyLighting, BackgroundGrainEnabled, SkyGrainUv, SkyTextureSize, HostUv, Grade;
		internal readonly EffectParameter ScriptFogUv, ScriptFogGridStep, ScriptFogBorder, ScriptFogHighQuality;
		internal readonly EffectParameter ScriptUnfilteredGlowUv, ScriptUnfilteredGlowBorder, ScriptUnfilteredGlowEnabled, WavePhase, WaveStep, WaveTime;
		internal readonly EffectParameter FogUv, FogEnabled, SkyFogDepth, WeatherSettings, SkyColor, DustUv, DustSettings, ManualDust;
		internal readonly EffectParameter DrugA, DrugB, StatusOverlay, TeleportOverlay, ScriptOverlay, ScriptBlindness, Exposure;
		internal readonly EffectParameter NoiseBorder, PerlinBorder, DitherSettings, StatusOrigin, StatusTime, GasSkinBoundary;
		internal readonly EffectTechnique GasCoverageErase, ProjectScriptFog, PackHostTiles, ProjectScriptRefractionMask;
		internal readonly EffectTechnique[] HostTechniques;
		internal readonly Dictionary<string, EffectTechnique> TechniquesByName = new(StringComparer.Ordinal);

		internal CompositionHandles(Effect e)
		{
			var p = e.Parameters;
			DustGridUv = p["DustGridUv"]; WallUv = p["WallUv"]; TileCaptureUv = p["TileCaptureUv"]; TilePixelSize = p["TilePixelSize"];
			Layered = p["Layered"]; LiquidOwnership = p["LiquidOwnership"];
			ScriptBackgroundEnabled = p["ScriptBackgroundEnabled"]; BackgroundBorder = p["BackgroundBorder"]; ForegroundBorder = p["ForegroundBorder"];
			ScriptLightsEnabled = p["ScriptLightsEnabled"]; ScriptLightsBorder = p["ScriptLightsBorder"];
			ScriptSkyLightEnabled = p["ScriptSkyLightEnabled"]; ScriptSkyLightHighQuality = p["ScriptSkyLightHighQuality"];
			ScriptSkyLightUv = p["ScriptSkyLightUv"]; ScriptSkyLightBorder = p["ScriptSkyLightBorder"];
			ScriptFogEnabled = p["ScriptFogEnabled"]; ScriptFogDustEnabled = p["ScriptFogDustEnabled"];
			ParticleCoverageEnabled = p["ParticleCoverageEnabled"]; PackedFrontAlbedo = p["PackedFrontAlbedo"];
			GridRearLayerEnabled = p["GridRearLayerEnabled"]; GasOwnerEnabled = p["GasOwnerEnabled"];
			SceneMaskScale = p["SceneMaskScale"]; SceneMaskSize = p["SceneMaskSize"];
			SmoothGlow = p["SmoothGlow"]; GlowUv = p["GlowUv"]; RestingLavaAtlasInset = p["RestingLavaAtlasInset"];
			ScriptGlowEnabled = p["ScriptGlowEnabled"]; ScriptGlowBorder = p["ScriptGlowBorder"]; ScriptGlowUv = p["ScriptGlowUv"];
			SceneSourceGrid = p["SceneSourceGrid"]; Relight = p["Relight"];
			SkyUv = p["SkyUv"]; StockSkyLighting = p["StockSkyLighting"]; BackgroundGrainEnabled = p["BackgroundGrainEnabled"];
			SkyGrainUv = p["SkyGrainUv"]; SkyTextureSize = p["SkyTextureSize"]; HostUv = p["HostUv"]; Grade = p["Grade"];
			ScriptFogUv = p["ScriptFogUv"]; ScriptFogGridStep = p["ScriptFogGridStep"];
			ScriptFogBorder = p["ScriptFogBorder"]; ScriptFogHighQuality = p["ScriptFogHighQuality"];
			ScriptUnfilteredGlowUv = p["ScriptUnfilteredGlowUv"]; ScriptUnfilteredGlowBorder = p["ScriptUnfilteredGlowBorder"];
			ScriptUnfilteredGlowEnabled = p["ScriptUnfilteredGlowEnabled"];
			WavePhase = p["WavePhase"]; WaveStep = p["WaveStep"]; WaveTime = p["WaveTime"];
			FogUv = p["FogUv"]; FogEnabled = p["FogEnabled"]; SkyFogDepth = p["SkyFogDepth"]; WeatherSettings = p["WeatherSettings"];
			SkyColor = p["SkyColor"]; DustUv = p["DustUv"]; DustSettings = p["DustSettings"]; ManualDust = p["ManualDust"];
			DrugA = p["DrugA"]; DrugB = p["DrugB"]; StatusOverlay = p["StatusOverlay"]; TeleportOverlay = p["TeleportOverlay"];
			ScriptOverlay = p["ScriptOverlay"]; ScriptBlindness = p["ScriptBlindness"]; Exposure = p["Exposure"];
			NoiseBorder = p["NoiseBorder"]; PerlinBorder = p["PerlinBorder"]; DitherSettings = p["DitherSettings"];
			StatusOrigin = p["StatusOrigin"]; StatusTime = p["StatusTime"]; GasSkinBoundary = p["GasSkinBoundary"];

			foreach (EffectTechnique t in e.Techniques)
				TechniquesByName[t.Name] = t;
			GasCoverageErase = TechniquesByName["GasCoverageErase"];
			ProjectScriptFog = TechniquesByName["ProjectScriptFog"];
			PackHostTiles = TechniquesByName["PackHostTiles"];
			ProjectScriptRefractionMask = TechniquesByName["ProjectScriptRefractionMask"];
			HostTechniques = new EffectTechnique[HostCompositionTechniques.Length];
			for (int i = 0; i < HostCompositionTechniques.Length; i++)
				HostTechniques[i] = TechniquesByName[HostCompositionTechniques[i]];
		}
	}
	private TemporalGlow _glow, _restingLavaGlow;
	private RenderTarget2D _glowAtlas;
	private bool _restingLavaDrawn, _restingLavaUnavailable;
	private NoitaFog _fog;

	internal static bool IsAudioSourceVisible(Vector2 world)
	{
		if (Main.dedServ)
			return true;
		Vector2 screen = Vector2.Transform(world - Main.screenPosition, Main.GameViewMatrix.TransformationMatrix);
		if (screen.X < 0 || screen.Y < 0 || screen.X > Main.screenWidth || screen.Y > Main.screenHeight)
			return false;
		return AudioFogOpacity(world) < MaxAudibleFogOpacity;
	}

	internal static int AudioFogOpacity(Vector2 world) =>
		ModContent.GetInstance<ScenePostEffects>()?._fog?.SampleAudioOpacity(world) ?? -1;
	internal static byte? ExplorationVisibility(Vector2 world) =>
		ModContent.GetInstance<ScenePostEffects>()?._fog?.ReadExploration(world).Raw;
	private NoitaSkylight _sky;
	private NoitaLocalLights _lights;
	private RenderTarget2D _composed, _liquid, _frontMaskAtlas, _foreground, _background, _scriptFogProjection;
	private readonly SpriteParticleCoverage _spriteCoverage = new();
	private HostForegroundCoverage _hostSprites;
	private bool _spriteCoverageUnavailable;
	private RenderTarget2D _material, _afterMaterial, _afterWalls, _afterGridRear;
	private HostWallAlbedo _walls;
	private HostTileAlbedo _tiles;
	private RenderTarget2D _afterTiles, _tileAtlas;
	private Texture2D _tileSource;
	private Vector4 _wallUv;
	private bool _wallsDrawn, _wallLayerUnavailable;
	private bool _tilesDrawn, _tileLayerUnavailable;
	private Vector4 _tileUv;
	private RenderTarget2D CurrentForeground => _tilesDrawn ? _afterTiles : _gridRearDrawn ? _afterGridRear : _wallsDrawn ? _afterWalls : _foreground;
	private bool _gridRearDrawn, _gridRearUnavailable, _lateGridRearReported;
	private Point _gridRearFailureSize;
	private bool _materialDrawn, _materialUnavailable;
	private Viewport _materialViewport;
	private Rectangle _materialScissor;
	private Texture2D _blank;
	private Vector4 _grade = NeutralGrade;
	private Vector4 RenderGrade => TWorld.Instance?.LuaColorGrade ?? _grade;
	private Vector3 _exposure = NeutralExposure;
	private Vector3 RenderExposure => TWorld.Instance?.LuaPostFx(LuaPostFxValue.Exposure) is { } fx ? new(fx.X, fx.Y, fx.Z) : _exposure;
	private Vector4 _teleportOverlay, _scriptOverlay;
	private Vector4? _scriptBlindness;
	private bool _luaAdditiveOverride;

	private static NoitaWorldClientConfig Config => ModContent.GetInstance<NoitaWorldClientConfig>();
	internal static bool CapturesFire => _capturing && Config.TemporalGlow && Particles.FireGlowTexture != null;
	private static bool RelightsWorld => Config.NativeLighting || _scriptLightsActive || _scriptSkyLightActive || _scriptGlowActive;
	internal static bool CapturesFog => _capturing && Config.IndependentFog && !_scriptLightsActive;
	internal static bool CapturesNativeLights => _capturing && Config.NativeLighting && !_scriptLightsActive;
	internal static bool CapturesForegroundCoverage => _capturing && RelightsWorld;
	internal static bool CapturesLiquidCoverage => _capturing &&
		ModContent.GetInstance<ScenePostEffects>() is { _background: not null } owner && owner._luaForeground.Texture == null;
	internal static ulong DrawSerial { get; private set; }
	internal static bool IsGridRearStage { get; private set; }

	internal static bool RecordGridRearAlbedo(SpriteParticleCoverage.Submission sprite, Effect shader)
	{
		if (!IsGridRearStage) {
			ReportLateGridRear();
			return true;
		}
		if (BeginGridRearAlbedo(shader) is not { } coverage) return false;
		coverage.AddGridRear(sprite);
		return true;
	}

	internal static SpriteParticleCoverage BeginGridRearAlbedo(Effect shader) =>
		IsGridRearStage && shader != null && CoverageOwner() is { _gridRearUnavailable: false } owner
			? owner._spriteCoverage.BeginGridRear(shader, Main.GameViewMatrix.TransformationMatrix, Main.instance.GraphicsDevice) : null;

	internal static void ReportLateGridRear()
	{
		var owner = ModContent.GetInstance<ScenePostEffects>();
		if (owner._lateGridRearReported) return;
		owner._lateGridRearReported = true;
		owner.Mod.Logger.Warn("Lite rear sprites missed their wall boundary. They will resume at the next valid wall boundary.");
	}

	internal static void FlushGridRearHostLit()
	{
		var owner = ModContent.GetInstance<ScenePostEffects>();
		if (IsGridRearStage) owner._spriteCoverage.DrawGridRearHostLit(Main.spriteBatch);
		else if (!owner._gridRearDrawn && owner._spriteCoverage.HasPendingGridRear) ReportLateGridRear();
	}

	// The host world batch is active immediately after walls and their overlays, before either tile layer.
	internal static void DrawGridRearAtWallBoundary()
	{
		var owner = ModContent.GetInstance<ScenePostEffects>();
		var graphics = Main.instance.GraphicsDevice;
		var size = new Point(graphics.Viewport.Width, graphics.Viewport.Height);
		if (owner._gridRearUnavailable && owner._gridRearFailureSize != size) owner._gridRearUnavailable = false;
		SpriteBatch batch = Main.spriteBatch;
		batch.End();
		IsGridRearStage = true;
		try {
			ModContent.GetInstance<EntitySystem>().DrawGridRear();
			EntityReplica.DrawGridRear();
			MatterRenderer.DrawParticles(rearPass: true);
			if (owner._spriteCoverage.HasPendingGridRear && !owner.SplitAfterGridRear(graphics))
				owner._spriteCoverage.DrawGridRearHostLit(batch);
		}
		finally {
			IsGridRearStage = false;
			BeginWorldBatch(batch);
		}
	}

	private bool SplitAfterGridRear(GraphicsDevice graphics)
	{
		// CoverageOwner verifies the single binding and full viewport; before material this is CurrentForeground.
		if (_materialDrawn || CoverageOwner() != this) return false;
		long start = Stopwatch.GetTimestamp();
		RenderTarget2D previousRear = _afterGridRear, previousAtlas = _frontMaskAtlas;
		try {
			int width = _foreground.Width, height = _foreground.Height;
			try {
				EnsureTarget(graphics, ref _afterGridRear, width, height);
				// Reserve both extra quadrants before deferring any host output to the new layer.
				EnsureTarget(graphics, ref _frontMaskAtlas, checked(width * 2), checked(height * MaskAtlasRows(width, height)));
			}
			catch (Exception error) {
				_gridRearUnavailable = true;
				_gridRearFailureSize = new(width, height);
				Mod.Logger.Warn("Lite could not allocate rear sprite layers. Using host lighting at the wall boundary.", error);
				return false;
			}
			Viewport viewport = graphics.Viewport;
			Rectangle scissor = graphics.ScissorRectangle;
			graphics.SetRenderTarget(_afterGridRear);
			graphics.Clear(Color.Transparent);
			graphics.Viewport = viewport;
			graphics.ScissorRectangle = scissor;
			_gridRearDrawn = true;
			LayeredForegroundBlendGuard.RegisterAfterGridRear(_afterGridRear);
			return true;
		}
		finally {
			LastSceneMaskAllocated |= previousRear != _afterGridRear || previousAtlas != _frontMaskAtlas;
			double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
			LastSceneMaskTargetMs += elapsed;
			LastSceneMaskMs += elapsed;
		}
	}
	internal static List<SpriteParticleCoverage.Submission> RecordSpriteCoverage(SpriteParticleLayer layer, Effect shader, Matrix transform) =>
		CoverageOwner() is { } owner ? owner._spriteCoverage.Begin(layer, shader, transform, Main.instance.GraphicsDevice) : null;

	internal static List<SpriteParticleCoverage.Submission> RecordStainHeadCoverage(Effect shader, Matrix transform) =>
		CoverageOwner() is { } owner ? owner._spriteCoverage.BeginHead(shader, transform, Main.instance.GraphicsDevice) : null;

	internal static void RecordEntityCoverage(SpriteParticleCoverage.Submission sprite, Effect shader) =>
		CoverageOwner()?._spriteCoverage.AddEntityCoverage(sprite, shader, Main.GameViewMatrix.TransformationMatrix, Main.instance.GraphicsDevice);

	internal static bool RecordNormalBodyAlbedo(SpriteParticleCoverage.Submission sprite, Effect shader)
		=> RecordForegroundAlbedo(sprite, shader);

	internal static bool RecordForegroundAlbedo(SpriteParticleCoverage.Submission sprite, Effect shader)
	{
		if (BeginForegroundAlbedo(shader) is not { } coverage) return false;
		coverage.AddNormalBody(sprite);
		return true;
	}

	internal static SpriteParticleCoverage BeginForegroundAlbedo(Effect shader)
	{
		if (shader == null || CoverageOwner() is not { } owner) return null;
		owner._spriteCoverage.BeginNormalBodies(shader, Main.GameViewMatrix.TransformationMatrix, Main.instance.GraphicsDevice);
		return owner._spriteCoverage;
	}

	internal static void RecordNormalBodyOccluder(SpriteParticleCoverage.Submission sprite)
	{
		if (CoverageOwner() is { } owner && owner._spriteCoverage.HasFront && EntitySystem.SharedSpritePixelFilter is { } shader)
			owner._spriteCoverage.AddBodyOccluder(sprite, shader, Main.GameViewMatrix.TransformationMatrix, Main.instance.GraphicsDevice);
	}

	internal static void RecordHostSpriteCoverage(HostForegroundCoverage.Kind kind, SpriteParticleCoverage.Submission sprite,
		Matrix transform, RasterizerState rasterizer, SamplerState sampler, GraphicsDevice graphics)
	{
		if (ModContent.GetInstance<ScenePostEffects>() is not { _background: not null, _spriteCoverageUnavailable: false } owner ||
			owner._luaForeground.Texture != null || EntitySystem.SharedSpritePixelFilter is not { } shader)
			return;
		var target = owner._materialDrawn ? owner._afterMaterial : owner.CurrentForeground;
		if (HostForegroundCoverage.HasTarget(graphics, target))
			owner._spriteCoverage.AddHost(kind, sprite, shader, transform, rasterizer, sampler, graphics);
	}

	internal static void RecordHostCacheCoverage(HostCacheLayer layer, SpriteBatch batch, Texture2D coverage, Vector2 position)
	{
		if (!CapturesForegroundCoverage || !HostForegroundCoverage.CompatibleCacheDraws() ||
			!HostForegroundCoverage.TryGetWorldBatch(batch, out Matrix transform, out RasterizerState rasterizer, out SamplerState sampler) ||
			ModContent.GetInstance<ScenePostEffects>() is not { _background: not null, _spriteCoverageUnavailable: false } owner ||
			owner._luaForeground.Texture != null)
			return;
		GraphicsDevice graphics = batch.GraphicsDevice;
		if (HostForegroundCoverage.HasTarget(graphics, owner.CurrentForeground))
			owner._spriteCoverage.SetCache(layer, coverage, position, transform, graphics.ScissorRectangle, rasterizer, sampler);
	}

	private static ScenePostEffects CoverageOwner()
	{
		if (!CapturesForegroundCoverage || ModContent.GetInstance<ScenePostEffects>() is not
			{ _background: not null, _spriteCoverageUnavailable: false } owner || owner._luaForeground.Texture != null)
			return null;
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		var target = owner._materialDrawn ? owner._afterMaterial : owner.CurrentForeground;
		return HostForegroundCoverage.HasTarget(graphics, target) ? owner : null;
	}

	internal static bool CanRenderStatus => Lighting.NotRetro && !Main.drawToScreen && NoitaRuntime.Available
		&& ModContent.GetInstance<ScenePostEffects>() is { _blank: not null, _failed: false };
	internal static double LastCompositeMs { get; private set; }
	internal static double LastSceneMaskMs { get; private set; }
	internal static double LastSceneMaskTargetMs { get; private set; }
	internal static double LastSceneMaskLiquidMs { get; private set; }
	internal static double LastSceneMaskSpritesMs { get; private set; }
	internal static double LastSceneMaskSpriteSubmitMs { get; private set; }
	internal static bool LastSceneMaskAllocated { get; private set; }
	internal static int LastHostSpriteCoverageCount { get; private set; }
	internal static int LastHostRainCoverageCount { get; private set; }
	internal static int LastHostGoreCoverageCount { get; private set; }
	internal static int LastHostDustCoverageCount { get; private set; }
	internal static bool LastHostWallCoverage { get; private set; }
	internal static bool LastHostSolidTileCoverage { get; private set; }
	internal static bool LastHostNonSolidTileCoverage { get; private set; }
	internal static (bool Completed, double LiquidMs, double SpriteMs) SpriteMaskWarmup { get; private set; }
	internal static (bool Completed, double SubmitMs) AdditiveSpriteWarmup { get; private set; }
	internal static int CompositeFrames { get; private set; }
	internal static bool CompositedTeleportFlash { get; private set; }

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		byte[] composition = Mod.GetFileBytes("Effects/SceneComposition.fxb");
		byte[] glow = Mod.GetFileBytes("Effects/TemporalGlow.fxb");
		byte[] glowQuads = Mod.GetFileBytes("Effects/TemporalGlowQuads.fxb");
		uint[] ditherPixels = SceneDither.CreatePixels();
		Main.QueueMainThreadAction(() => {
			GraphicsDevice graphics = Main.instance.GraphicsDevice;
			try {
				_composition = new Effect(graphics, composition);
				_comp = new CompositionHandles(_composition);
				_hostCompositionWarmAttempted = _spriteMaskWarmAttempted = _additiveSpriteWarmAttempted = false;
				SpriteMaskWarmup = default;
				AdditiveSpriteWarmup = default;
				_glow = new TemporalGlow(graphics, glow, glowQuads);
				_restingLavaGlow = new TemporalGlow(graphics, glow);
				_fog = new NoitaFog(graphics);
				_sky = new NoitaSkylight(graphics);
				_lights = new NoitaLocalLights(graphics);
				_blank = new Texture2D(graphics, 1, 1);
				_blank.SetData(new[] { Color.Transparent });
				_dither = new Texture2D(graphics, SceneDither.Size, SceneDither.Size);
				_dither.SetData(ditherPixels);
			}
			catch (Exception ex) { ReportFailure(ex); }
		});
		_walls = new HostWallAlbedo(Mod, UsesHostAlbedo, SplitAfterWalls);
		_tiles = new HostTileAlbedo(Mod, () => UsesHostAlbedo() && !_tileLayerUnavailable, SplitAfterTiles, UsesHostAlbedo);
		_hostSprites = new HostForegroundCoverage(Mod);
		HostCacheCoverage.Install(Mod);
		Main.OnRenderTargetsReleased += ResetTileTargets;
		On_Main.DoDraw += Draw;
		On_Main.DoDraw_WallsTilesNPCs += SplitLayers;
		On_Lighting.LightTiles += ObserveLightTiles;
		On_FilterManager.BeginCapture += BeginCapture;
		On_FilterManager.EndCapture += EndCapture;
		LayeredForegroundBlendGuard.Install(Mod);
		LateSceneRenderer.Install(Mod);
	}

	private static void ObserveLightTiles(On_Lighting.orig_LightTiles orig, int firstX, int lastX, int firstY, int lastY)
	{
		orig(firstX, lastX, firstY, lastY);
		NoitaLocalLights.NotifyLightTiles();
	}

	public override void Unload()
	{
		_walls?.Unhook();
		_tiles?.Unhook();
		HostCacheCoverage.Uninstall();
		_hostSprites?.Dispose();
		Main.OnRenderTargetsReleased -= ResetTileTargets;
		On_Main.DoDraw -= Draw;
		On_Main.DoDraw_WallsTilesNPCs -= SplitLayers;
		On_Lighting.LightTiles -= ObserveLightTiles;
		On_FilterManager.BeginCapture -= BeginCapture;
		On_FilterManager.EndCapture -= EndCapture;
		LayeredForegroundBlendGuard.Uninstall();
		LateSceneRenderer.Uninstall();
		_capturing = _scriptLightsActive = _scriptSkyLightActive = _scriptGlowActive = _scriptFogActive = false;
		Main.QueueMainThreadAction(() => {
			_composition?.Dispose();
			_comp = null;
			_spriteCoverage.Dispose();
			_glow?.Dispose();
			_restingLavaGlow?.Dispose();
			_glowAtlas?.Dispose();
			_fog?.Dispose();
			_biomeDustGrid?.Dispose();
			_sky?.Dispose();
			_lights?.Dispose();
			_blank?.Dispose();
			_dither?.Dispose();
			_luaNoise.Dispose();
			_luaPerlin.Dispose();
			_luaBackground.Dispose();
			_luaForeground.Dispose();
			_luaUnfilteredGlow.Dispose();
			_luaLights.Dispose();
			_luaSkyLight.Dispose();
			_luaGlow.Dispose();
			_luaFog.Dispose();
			_composed?.Dispose();
			_liquid?.Dispose();
			_frontMaskAtlas?.Dispose();
			_scriptFogProjection?.Dispose();
			_foreground?.Dispose();
			_material?.Dispose();
			_afterMaterial?.Dispose();
			_afterWalls?.Dispose();
			_afterGridRear?.Dispose();
			_walls?.Reset();
			_tiles?.Reset();
			ResetTileTargets();
		});
	}

	public override void OnWorldLoad()
	{
		NoitaLocalLights.WarmFogMasks();
	}

	public override void OnWorldUnload()
	{
		// TCP disconnect runs world unload while the graphics thread may still be composing a frame.
		if (Program.IsMainThread)
			ResetWorldPresentation();
		else
			Main.QueueMainThreadAction(ResetWorldPresentation);
	}

	private void ResetWorldPresentation()
	{
		LayeredForegroundBlendGuard.EndLayeredForeground();
		_spriteCoverage.Reset();
		_glow?.Reset();
		_restingLavaGlow?.Reset();
		_fog?.Reset();
		_sky?.Reset();
		_walls?.Reset();
		_tiles?.Reset();
		ResetTileTargets();
		_afterGridRear?.Dispose();
		_afterGridRear = null;
		_gridRearUnavailable = false;
		_restingLavaUnavailable = false;
		_biomeDustGrid?.Dispose();
		_biomeDustGrid = null;
		_luaNoise.Dispose();
		_luaPerlin.Dispose();
		_luaBackground.Dispose();
		_luaForeground.Dispose();
		_luaUnfilteredGlow.Dispose();
		_luaLights.Dispose();
		_luaSkyLight.Dispose();
		_luaGlow.Dispose();
		_luaFog.Dispose();
		_scriptFogProjection?.Dispose();
		_scriptFogProjection = null;
		_sceneNoise = null;
		_spatialDust = false;
		_grade = NeutralGrade;
		_exposure = NeutralExposure;
		_weather = 0f;
		_biomeDust = 0f;
		_biomeAppearance = null;
		_drugA = Vector4.Zero;
		_drugB = Vector2.Zero;
		_drugColor = _nightColor = 0f;
		_statusOverlay = Vector3.Zero;
		_teleportOverlay = _scriptOverlay = Vector4.Zero;
		_scriptBlindness = null;
		_luaAdditiveOverride = false;
		CompositedTeleportFlash = false;
		_appearanceFrame = ulong.MaxValue;
		LastCompositeMs = 0;
		ResetSceneMaskTiming();
		CompositeFrames = 0;
	}

	// FilterManager captures even with no active filter when a post-draw subscriber is present.
	private static void RequestCapture() { }

	private void Draw(On_Main.orig_DoDraw original, Main self, GameTime time)
	{
		DrawSerial++;
		LateSceneRenderer.BeginDraw();
		CompositedTeleportFlash = false;
		NoitaWorldClientConfig settings = Config;
		TryWarmComposition(self.GraphicsDevice, settings);
		var appearance = NoitaBiomeModifiers.Profile.Values;
		if (!ReferenceEquals(appearance, _biomeAppearance)) {
			_biomeAppearance = appearance;
			_biomeDustGrid?.Dispose();
			_biomeDustGrid = null;
		}
		TWorld scriptWorld = Main.gameMenu ? null : TWorld.Instance;
		Vector4? additive = settings?.ScriptScreenOverlay == true ? scriptWorld?.LuaPostFx(LuaPostFxValue.PreExposureOverlay) : null;
		Vector4 teleport = Main.gameMenu ? Vector4.Zero : TeleportFlash.Overlay;
		_luaAdditiveOverride = additive.HasValue && teleport.W > 0f;
		_teleportOverlay = additive ?? teleport;
		_scriptOverlay = settings?.ScriptScreenOverlay == true ? scriptWorld?.LuaPostFx(LuaPostFxValue.Overlay) ?? Vector4.Zero : Vector4.Zero;
		_scriptBlindness = settings?.ScriptScreenOverlay == true ? scriptWorld?.LuaPostFx(LuaPostFxValue.BlindnessOverlay) : null;
		if (settings != null && !Main.gameMenu && _appearanceFrame != Main.GameUpdateCount) {
			_appearanceFrame = Main.GameUpdateCount;
			AdvanceGrade(settings);
			AdvanceStatus(settings);
			_exposure = new Vector3(Math.Clamp(settings.SceneBrightness, -0.09f, 0.09f),
				Math.Clamp(settings.SceneContrast, 0.88f, 1.20f), Math.Clamp(settings.SceneGamma, 0.68f, 1.695f));
		}
		_weather = !Main.gameMenu && settings?.WeatherHaze == true ? Math.Clamp(Main.cloudAlpha, 0f, 1f) : 0f;
		_manualDust = Math.Clamp(settings?.AtmosphericDust ?? 0f, 0f, 1f);
		bool canCompose = settings != null && !_failed && _blank != null && NoitaRuntime.Available && !Main.gameMenu
			&& !Main.mapFullscreen && Lighting.NotRetro;
		GraphicsDevice graphics = self.GraphicsDevice;
		if (canCompose) {
			_luaBackground.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Background), Mod);
			_luaForeground.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Foreground), Mod);
			_luaUnfilteredGlow.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.UnfilteredGlow), Mod);
			_luaLights.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Lights), Mod);
			_luaSkyLight.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.SkyLight), Mod);
			_luaGlow.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Glow), Mod);
			_luaFog.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Fog), Mod);
		}
		_scriptLightsActive = canCompose && _luaLights.Texture != null;
		_scriptSkyLightActive = canCompose && _luaSkyLight.Texture != null;
		_scriptGlowActive = canCompose && settings.TemporalGlow && _luaGlow.Texture != null;
		_scriptFogActive = canCompose && (settings.IndependentFog || settings.NativeBiomeAtmosphere) && _luaFog.Texture != null;
		bool scriptDust = _scriptFogActive && settings.NativeBiomeAtmosphere;
		bool scriptLayers = canCompose && HasScriptLayers;
		bool scriptRefraction = canCompose && settings.LiquidRefraction && _luaUnfilteredGlow.Texture != null;
		bool useSpatialDust = settings?.NativeBiomeAtmosphere == true && _biomeAppearance is { Count: > 0 };
		if (!useSpatialDust && _biomeDustGrid != null) {
			_biomeDustGrid.Dispose();
			_biomeDustGrid = null;
		}
		bool spatialReady = false;
		if (useSpatialDust && canCompose && !Main.drawToScreen && !scriptDust) {
			_biomeDustGrid ??= new BiomeDustGrid(_biomeAppearance);
			spatialReady = _biomeDustGrid.Prepare(Main.screenWidth, Main.screenHeight, WorldToScreen());
		}
		bool spatialDensity = spatialReady && _biomeDustGrid.HasDensity;
		float dust = spatialReady || scriptDust ? _manualDust : Math.Max(_manualDust, _biomeDust);
		bool graded = RenderGrade != NeutralGrade || RenderExposure != NeutralExposure;
		bool status = HasScreenEffects;
		_enabledForDraw = canCompose && (scriptLayers || settings.TemporalGlow || settings.LiquidRefraction || settings.IndependentFog || settings.NativeLighting
			|| spatialDensity || dust > 0f || _weather > 0f || graded || status);
		if (_enabledForDraw) {
			_luaNoise.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Noise), Mod);
			_luaPerlin.Update(graphics, scriptWorld?.LuaPostFx(LuaPostFxSampler.Perlin), Mod);
		}
		_sceneNoise = _enabledForDraw && (scriptDust || spatialDensity || dust > 0f || _weather > 0f || _drugA.X > 0f || _drugA.Z > 0f)
			? _luaPerlin.Texture ?? (NoitaRuntime.Texture1x(PerlinNoisePath) is { IsLoaded: true } noise ? noise.Value : null) : null;
		_dust = _sceneNoise != null ? Math.Clamp(dust, 0f, 1f) : 0f;
		_spatialDust = _sceneNoise != null && spatialDensity;
		PreparesLiquid = _enabledForDraw && settings.LiquidRefraction && !scriptRefraction;
		LastCompositeMs = 0;
		ResetSceneMaskTiming();
		bool request = _enabledForDraw && (scriptLayers || scriptRefraction || settings.NativeLighting || HasAtmosphere || graded || status || settings.IndependentFog || PreparesLiquid && MatterRenderer.HasPostFxLiquid
			|| settings.TemporalGlow && (MatterRenderer.HasPostFxGlow || NormalBodyGlow.HasSource || _glow.HasHistory || ParticleGlowOnScreen()));
		request |= LateSceneRenderer.RequestsCapture;
		if (request)
			Filters.Scene.OnPostDraw += RequestCapture;
		try {
			original(self, time);
		}
		finally {
			try {
				if (request)
					Filters.Scene.OnPostDraw -= RequestCapture;
				LateSceneRenderer.EndDraw();
			}
			finally {
				LayeredForegroundBlendGuard.EndLayeredForeground();
				_enabledForDraw = _capturing = _scriptLightsActive = _scriptSkyLightActive = _scriptGlowActive = _scriptFogActive = PreparesLiquid = false;
				_spriteCoverage.Clear();
				_background = null;
				_tileSource = null;
				_materialDrawn = _wallsDrawn = _tilesDrawn = _gridRearDrawn = IsGridRearStage = false;
				_gasOwnersReady = false;
				_sceneNoise = null;
				if (settings?.TemporalGlow != true || Main.mapFullscreen || Main.drawToScreen || !Lighting.NotRetro)
					_glow?.Reset();
				if (!_restingLavaDrawn)
					_restingLavaGlow?.Reset();
				_restingLavaDrawn = false;
				if (settings?.IndependentFog != true)
					_fog?.Reset();
			}
		}
	}

	private void TryWarmComposition(GraphicsDevice graphics, NoitaWorldClientConfig settings)
	{
		if (!Main.gameMenu || !NoitaRuntime.Available || Main.spriteBatch is not { IsDisposed: false } batch)
			return;
		bool layered = settings?.NativeLighting == true && Lighting.NotRetro && !_failed &&
			_composition is { IsDisposed: false } && _blank is { IsDisposed: false };
		bool warmHost = layered && !_hostCompositionWarmAttempted;
		bool wantMask = layered && !_spriteMaskWarmAttempted && !RuntimeTestHooks.SkipSpriteMaskWarmup;
		bool wantAdditive = !_additiveSpriteWarmAttempted && !RuntimeTestHooks.SkipAdditiveSpriteWarmup;
		Effect sprite = wantMask || wantAdditive ? EntitySystem.SharedSpritePixelFilter : null;
		bool hasSprite = sprite is { IsDisposed: false };
		bool warmMask = wantMask && hasSprite;
		Texture2D eye = wantAdditive && hasSprite && NoitaRuntime.Texture1x(TripEyes.ImageFile) is { IsLoaded: true } atlas
			? atlas.Value : null;
		bool warmAdditive = eye is { IsDisposed: false };
		if ((!warmHost && !warmMask && !warmAdditive) || graphics.GetRenderTargetsNoAllocEXT(null) != 0) return;

		_hostCompositionWarmAttempted |= warmHost;
		_spriteMaskWarmAttempted |= warmMask;
		_additiveSpriteWarmAttempted |= warmAdditive;
		try {
			Viewport previousViewport = graphics.Viewport;
			Rectangle previousScissor = graphics.ScissorRectangle;
			BlendState previousBlend = graphics.BlendState;
			DepthStencilState previousDepth = graphics.DepthStencilState;
			RasterizerState previousRaster = graphics.RasterizerState;
			Color previousBlendFactor = graphics.BlendFactor;
			int previousSampleMask = graphics.MultiSampleMask;
			int previousStencil = graphics.ReferenceStencil;
			IndexBuffer previousIndices = graphics.Indices;
			VertexBufferBinding[] previousVertices = graphics.GetVertexBuffers();
			var textures = new Texture[16];
			var samplers = new SamplerState[16];
			for (int i = 0; i < textures.Length; i++) {
				textures[i] = graphics.Textures[i];
				samplers[i] = graphics.SamplerStates[i];
			}

			using var target = new RenderTarget2D(graphics, 1, 1, false, SurfaceFormat.Color, DepthFormat.None);
			try {
				graphics.SetRenderTarget(target);
				if (warmHost) WarmHostComposition(graphics, batch, _composition, _blank);
				if (warmMask) {
					var (liquidMs, spriteMs) = SpriteParticleCoverage.Warm(batch, sprite, _blank);
					SpriteMaskWarmup = (true, liquidMs, spriteMs);
					Mod.Logger.Debug(FormattableString.Invariant($"Scene mask main-menu warmup submitted liquid in {liquidMs:F3} ms and sprites in {spriteMs:F3} ms."));
				}
				if (warmAdditive) WarmAdditiveSprite(batch, sprite, eye);
			}
			finally {
				graphics.SetRenderTarget(null);
				graphics.Viewport = previousViewport;
				graphics.ScissorRectangle = previousScissor;
				graphics.BlendState = previousBlend;
				graphics.DepthStencilState = previousDepth;
				graphics.RasterizerState = previousRaster;
				graphics.BlendFactor = previousBlendFactor;
				graphics.MultiSampleMask = previousSampleMask;
				graphics.ReferenceStencil = previousStencil;
				graphics.SetVertexBuffers(previousVertices);
				graphics.Indices = previousIndices;
				for (int i = 0; i < textures.Length; i++) {
					graphics.Textures[i] = textures[i];
					graphics.SamplerStates[i] = samplers[i];
				}
			}
		}
		catch (Exception ex) {
			Mod.Logger.Debug("Scene compositor main-menu warmup failed.", ex);
		}
	}

	private void WarmAdditiveSprite(SpriteBatch batch, Effect shader, Texture2D texture)
	{
		if (SpriteDef.Load(NoitaRuntime.Vfs, TripEyes.SpriteFile) is not { } eye) return;
		EffectTechnique previousTechnique = shader.CurrentTechnique;
		EffectParameter transform = shader.Parameters["MatrixTransform"];
		Matrix previousTransform = transform.GetValueMatrix();
		try {
			shader.CurrentTechnique = shader.Techniques["SpritePixelArt"];
			SpritePixelFilter.SetTransform(shader, Matrix.Identity, batch.GraphicsDevice.Viewport);
			batch.Begin(SpriteSortMode.Deferred, SpriteRenderer.AdditiveBlend, SamplerState.PointClamp,
				DepthStencilState.None, Main.Rasterizer, shader);
			bool queued;
			double submitMs;
			try {
				queued = SpriteRenderer.DrawSprite(ScreenTarget.For(batch, pixelFilter: true), eye, eye.Get(null), 0,
					Main.screenPosition + new Vector2(0.5f), 0f, Vector2.One, Color.White * 0.55f,
					lit: false, flipX: false, offsetX: float.NaN, offsetY: float.NaN, textureOverride: texture, pixelFilter: true);
			}
			finally {
				long start = Stopwatch.GetTimestamp();
				batch.End();
				submitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
			}
			if (queued) {
				AdditiveSpriteWarmup = (true, submitMs);
				Mod.Logger.Debug(FormattableString.Invariant($"Additive sprite main-menu warmup submitted in {submitMs:F3} ms."));
			}
		}
		finally {
			shader.CurrentTechnique = previousTechnique;
			transform.SetValue(previousTransform);
		}
	}

	private static readonly string[] HostCompositionTechniques = [
		"WorldComposition", "WorldCompositionTiles", "WorldCompositionWalls", "WorldCompositionWallsTiles",
		"WorldMaterial", "WorldMaterialTiles", "WorldMaterialWalls", "WorldMaterialWallsTiles"
	];

	private void WarmHostComposition(GraphicsDevice graphics, SpriteBatch batch, Effect effect, Texture2D blank)
	{
		EffectTechnique previousTechnique = effect.CurrentTechnique;
		EffectParameter tilePixelSize = effect.Parameters["TilePixelSize"];
		Vector2 previousTilePixelSize = tilePixelSize.GetValueVector2();
		try {
			for (int i = 1; i < 16; i++) {
				graphics.Textures[i] = blank;
				graphics.SamplerStates[i] = i is 1 or 6 or 13 or 15 ? SamplerState.PointClamp : SamplerState.LinearClamp;
			}
			graphics.SamplerStates[8] = SamplerState.LinearWrap;
			graphics.SamplerStates[9] = SamplerState.PointWrap;
			tilePixelSize.SetValue(Vector2.One);
			// The first blast can add a material layer. Submit the ordinary host layer combinations before play.
			foreach (string technique in HostCompositionTechniques) {
				effect.CurrentTechnique = effect.Techniques[technique];
				batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp,
					DepthStencilState.None, RasterizerState.CullNone, effect);
				try { batch.Draw(blank, new Rectangle(0, 0, 1, 1), Color.White); }
				finally {
					long start = Stopwatch.GetTimestamp();
					batch.End();
					double submitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
					Mod.Logger.Debug(FormattableString.Invariant($"Scene compositor main-menu warmup {technique} submitted in {submitMs:F3} ms."));
				}
			}
		}
		finally {
			tilePixelSize.SetValue(previousTilePixelSize);
			effect.CurrentTechnique = previousTechnique;
		}
	}

	private bool HasAtmosphere => _dust > 0f || _spatialDust || _weather > 0f;
	private bool UsesHostAlbedo() => _enabledForDraw && RelightsWorld && _luaForeground.Texture == null;

	private static Matrix WorldToScreen() => Matrix.CreateTranslation(-Main.screenPosition.X, -Main.screenPosition.Y, 0f)
		* Main.GameViewMatrix.TransformationMatrix;

	private void BeginCapture(On_FilterManager.orig_BeginCapture original, FilterManager self, RenderTarget2D source, Color clear)
	{
		original(self, source, clear);
		if (self == Filters.Scene) {
			_capturing = _enabledForDraw;
			_spriteCoverage.Clear();
			HostForegroundCoverage.BeginFrame();
			NoitaLocalLights.BeginFrame();
		}
	}

	// The world batch is active here. Flush parallax, then keep world walls, tiles, matter and entities in a premultiplied layer.
	private void SplitLayers(On_Main.orig_DoDraw_WallsTilesNPCs original, Main self)
	{
		if (_capturing && (Config.NativeLighting || HasAtmosphere || HasScriptLayers)) {
			GraphicsDevice graphics = self.GraphicsDevice;
			if (TryGetSingleTarget(graphics, out RenderTarget2D background) && background == Main.screenTarget) {
				try { EnsureTarget(graphics, ref _foreground, background.Width, background.Height); }
				catch (Exception ex) { ReportFailure(ex); }
				if (!_failed) {
					SpriteBatch batch = Main.spriteBatch;
					batch.End();
					graphics.SetRenderTarget(_foreground);
					graphics.Clear(Color.Transparent);
					BeginWorldBatch(batch);
					_background = background;
					LayeredForegroundBlendGuard.BeginLayeredForeground(_foreground);
				}
			}
		}
		original(self);
	}

	private static void BeginWorldBatch(SpriteBatch batch) => batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend,
		Main.DefaultSamplerState, DepthStencilState.None, Main.Rasterizer, null, Main.Transform);

	// The stock wall and black mask have been submitted. Wall overlays and foreground tiles follow.
	private void SplitAfterWalls(Vector4 uv)
	{
		if (!_capturing || _background == null || _wallsDrawn || _wallLayerUnavailable ||
			_foreground.Width != Main.screenWidth || _foreground.Height != Main.screenHeight)
			return;
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		if (!IsSingleTargetBound(graphics, _foreground))
			return;
		try { EnsureTarget(graphics, ref _afterWalls, _foreground.Width, _foreground.Height); }
		catch (Exception ex) {
			_wallLayerUnavailable = true;
			Mod.Logger.Warn("Lite could not allocate its layer above the walls. Using host-lit walls.", ex);
			return;
		}

		SpriteBatch batch = Main.spriteBatch;
		Viewport viewport = graphics.Viewport;
		Rectangle scissor = graphics.ScissorRectangle;
		batch.End();
		graphics.SetRenderTarget(_afterWalls);
		graphics.Clear(Color.Transparent);
		graphics.Viewport = viewport;
		graphics.ScissorRectangle = scissor;
		BeginWorldBatch(batch);
		_wallUv = uv;
		_wallsDrawn = true;
		LayeredForegroundBlendGuard.RegisterAfterWalls(_afterWalls);
	}

	// The host has flushed the cached solid tiles. Tile entities and fresh crack animations follow.
	private void SplitAfterTiles(Texture2D source, Vector4 uv)
	{
		if (!_capturing || _background == null || _tilesDrawn || _tileLayerUnavailable ||
			_foreground.Width != Main.screenWidth || _foreground.Height != Main.screenHeight)
			return;
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		if (!IsSingleTargetBound(graphics, CurrentForeground))
			return;
		try {
			EnsureTarget(graphics, ref _afterTiles, _foreground.Width, _foreground.Height);
		}
		catch (Exception error) {
			ResetTileTargets();
			_tileLayerUnavailable = true;
			Mod.Logger.Warn("Lite could not allocate its solid tile layers. Using host-lit terrain.", error);
			return;
		}

		Viewport viewport = graphics.Viewport;
		Rectangle scissor = graphics.ScissorRectangle;
		graphics.SetRenderTarget(_afterTiles);
		graphics.Clear(Color.Transparent);
		graphics.Viewport = viewport;
		graphics.ScissorRectangle = scissor;
		_tileSource = source;
		_tileUv = uv;
		_tilesDrawn = true;
		LayeredForegroundBlendGuard.RegisterAfterTiles(_afterTiles);
	}

	private void ResetTileTargets()
	{
		LayeredForegroundBlendGuard.RegisterAfterTiles(null);
		ResetGasOwners();
		_tileSource = null;
		_afterTiles?.Dispose();
		_tileAtlas?.Dispose();
		_afterTiles = _tileAtlas = null;
		_tileLayerUnavailable = false;
		_spriteCoverageUnavailable = false;
	}

	// PostDrawTiles runs between host batches. A one-way split keeps the layers in their original depth order.
	internal static ScenePostEffects BeginMaterial()
	{
		if (!CapturesForegroundCoverage || ModContent.GetInstance<ScenePostEffects>() is not
			{ _background: not null, _materialDrawn: false, _materialUnavailable: false } owner || owner._luaForeground.Texture != null)
			return null;
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		if (!IsSingleTargetBound(graphics, owner.CurrentForeground))
			return null;
		try {
			EnsureTarget(graphics, ref owner._material, owner._foreground.Width, owner._foreground.Height);
			EnsureTarget(graphics, ref owner._afterMaterial, owner._foreground.Width, owner._foreground.Height);
		}
		catch (Exception ex) {
			owner._material?.Dispose();
			owner._afterMaterial?.Dispose();
			owner._materialUnavailable = true;
			owner.Mod.Logger.Warn("Lite material capture could not allocate its layers. Using host-lit matter.", ex);
			return null;
		}
		owner._materialViewport = graphics.Viewport;
		owner._materialScissor = graphics.ScissorRectangle;
		owner.PrepareGasOwnerTargets(graphics);
		owner.StartMaterialTarget(graphics, owner._material);
		return owner;
	}

	internal void EndMaterial()
	{
		StartMaterialTarget(Main.instance.GraphicsDevice, _afterMaterial);
		_materialDrawn = true;
		LayeredForegroundBlendGuard.RegisterAfterMaterial(_afterMaterial);
	}

	private void StartMaterialTarget(GraphicsDevice graphics, RenderTarget2D target)
	{
		graphics.SetRenderTarget(target);
		graphics.Clear(Color.Transparent);
		graphics.Viewport = _materialViewport;
		graphics.ScissorRectangle = _materialScissor;
	}

	private void EndCapture(On_FilterManager.orig_EndCapture original, FilterManager self, RenderTarget2D final,
		RenderTarget2D source, RenderTarget2D swap, Color clear)
	{
		if (self == Filters.Scene)
			LayeredForegroundBlendGuard.EndLayeredForeground();
		RenderTarget2D scene = source;
		if (self == Filters.Scene && _capturing && !Main.gameMenu && source != null) {
			long start = Stopwatch.GetTimestamp();
			try {
				scene = Compose(source) ?? source;
				if (scene != source)
					CompositeFrames++;
			}
			catch (Exception ex) {
				ReportFailure(ex);
				if (_background != null)
					scene = MergeLayers();
			}
			finally {
				LayeredForegroundBlendGuard.EndLayeredForeground();
				_capturing = false;
				LastCompositeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
			}
		}
		original(self, final, scene, swap, clear);
	}

	private RenderTarget2D Compose(RenderTarget2D source)
	{
		LayeredForegroundBlendGuard.EndLayeredForeground();
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		int width = source.Width, height = source.Height;
		Matrix worldToScreen = WorldToScreen();
		Texture2D scriptMask = Config.LiquidRefraction ? _luaUnfilteredGlow.Texture : null;
		bool wet = scriptMask != null || PreparesLiquid && MatterRenderer.HasPostFxLiquid;
		bool glowingMatter = Config.TemporalGlow && (MatterRenderer.HasPostFxGlow || NormalBodyGlow.HasSource);
		bool glowingParticles = Config.TemporalGlow && ParticleGlowOnScreen();
		bool fogEnabled = Config.IndependentFog;
		bool reduced = Config.SceneLowQuality;
		bool layered = _background != null;
		bool relight = layered && RelightsWorld;
		bool needsLayerLighting = relight || layered && (HasAtmosphere || _scriptFogActive);
		Texture2D scriptBackground = layered ? _luaBackground.Texture : null;
		Texture2D scriptForeground = layered ? _luaForeground.Texture : null;
		Texture2D scriptLights = _scriptLightsActive ? _luaLights.Texture : null;
		Texture2D scriptSkyLight = layered && _scriptSkyLightActive ? _luaSkyLight.Texture : null;
		Texture2D scriptGlow = _scriptGlowActive ? _luaGlow.Texture : null;
		Texture2D scriptFog = _scriptFogActive ? _luaFog.Texture : null;
		bool scriptFogDust = scriptFog != null && Config.NativeBiomeAtmosphere && _sceneNoise != null;
		bool hostForeground = scriptForeground == null;
		bool frontAlbedo = layered && hostForeground && _spriteCoverage.HasFront;
		bool gridRear = layered && hostForeground && _gridRearDrawn;
		bool graded = RenderGrade != NeutralGrade || RenderExposure != NeutralExposure;
		if (!layered && !HasScreenEffects && !graded && !wet && !glowingMatter && !glowingParticles && !fogEnabled &&
			scriptGlow == null && !(Config.TemporalGlow && _glow.HasHistory))
			return null;

		Matrix screenToWorld = Matrix.Invert(worldToScreen);
		Vector2 view = new(width, height);
		// Never rebind the original world target before the host consumes it. It may discard its contents on bind.
		graphics.SetRenderTarget(null);
		Vector4 glowUv = TemporalGlow.IdentityUv;
		Texture2D history = Config.TemporalGlow ? _glow.Render(Main.spriteBatch, width, height, worldToScreen,
			Main.screenPosition + new Vector2(width, height) * 0.5f,
			glowingMatter ? MatterGlowSource : null, glowingParticles ? ParticleGlowSource : null, Config.ExpandedGlowHistory, out glowUv,
			Main.GameUpdateCount) : null;
		Texture2D emission = scriptGlow ?? history;
		float restingLavaAtlasInset = 0f;
		Vector4 fogUv = default;
		Vector4 skyUv = default, skyGrainUv = default, hostUv = default;
		Texture2D sky = scriptSkyLight ?? (needsLayerLighting && (Config.NativeSkylight || HasAtmosphere)
			? _sky.Render(width, height, worldToScreen, out skyUv, out skyGrainUv, reduced, _sceneNoise != null && (HasAtmosphere || scriptFogDust))
			: null);
		bool stockSkyLighting = Config.NativeSkylight && sky != null && scriptSkyLight == null;
		bool skyGrain = sky != null && skyGrainUv != Vector4.Zero;
		Texture2D host = needsLayerLighting && hostForeground ? _lights.SampleHost(width, height, worldToScreen, out hostUv) : null;
		if ((_materialDrawn || _wallsDrawn || _tilesDrawn || frontAlbedo || gridRear) && host == null)
			return MergeLayers();
		// The host light map provides the exposure of opaque foreground for the resting lava effect.
		// Only a real material capture can distinguish a lava surface from that foreground.
		if (Config.TemporalGlow && Config.NativeLighting && relight && _materialDrawn && hostForeground && scriptGlow == null && !_restingLavaUnavailable) {
			try {
				Texture2D lava = _restingLavaGlow.Render(Main.spriteBatch, width, height, worldToScreen,
					Main.screenPosition + view * 0.5f, MatterRenderer.HasPostFxRestingLava ? MatterRenderer.DrawRestingLavaGlow : null,
					null, Config.ExpandedGlowHistory, out Vector4 lavaUv, Main.GameUpdateCount, matterCoverage: true);
				if (lava != null) {
					emission = PackGlowAtlas(graphics, history, lava);
					glowUv = lavaUv;
					restingLavaAtlasInset = 0.5f / lava.Width;
					_restingLavaDrawn = true;
				}
			}
			catch (Exception error) {
				_restingLavaUnavailable = true;
				Mod.Logger.Warn("Lite could not render the resting lava glow. Using host lighting for resting lava.", error);
			}
		}
		if (layered && CapturesNativeLights)
			FadingLights.DrawNativeLights();
		if (CapturesFog)
			HeldSunSeed.SubmitApertures(width, height, worldToScreen);
		bool needsLightTarget = layered && CapturesNativeLights || fogEnabled && NoitaLocalLights.HasFogMasks;
		Texture2D local = scriptLights ?? (needsLightTarget ? _lights.RenderLocal(Main.spriteBatch, width, height, worldToScreen) : null);
		Texture2D visibility = fogEnabled
			? _fog.Render(width, height, worldToScreen, out fogUv, hostSkyRelief: !stockSkyLighting && scriptSkyLight == null, Config.FogMode, Config.FogRefill, Config.RememberFog,
				reduced, includeLocalApertures: scriptLights == null)
			: null;
		if (!layered && !HasScreenEffects && !graded && !wet && emission == null && visibility == null && scriptFog == null)
			return null;
		Vector4 dustGridUv = default;
		Texture2D dustGrid = null;
		if (layered && !scriptFogDust && _sceneNoise != null && _biomeDustGrid != null) {
			if (_biomeDustGrid.Prepare(width, height, worldToScreen)) {
				_dust = _manualDust;
				if (_biomeDustGrid.HasDensity)
					dustGrid = _biomeDustGrid.Texture(graphics, out dustGridUv, reduced);
			}
			else
				_dust = Math.Max(_manualDust, _biomeDust);
		}

		bool packedTiles = _tilesDrawn && dustGrid != null;
		if (packedTiles) {
			try { EnsureTarget(graphics, ref _tileAtlas, width, checked(height * 2)); }
			catch (Exception error) {
				_tileLayerUnavailable = true;
				Mod.Logger.Warn("Lite could not allocate its packed solid tile layers. Using host-lit terrain.", error);
				return MergeLayers();
			}
		}

		SetRefractionParameters(worldToScreen, screenToWorld, view, wet, scriptMask != null);
		try {
			RenderTarget2D sceneMask = null;
			bool spriteCoverage = layered && hostForeground && _spriteCoverage.Active;
			bool gasOwners = layered && hostForeground && _materialDrawn && _gasOwnersReady;
			bool liquidOwnership = host != null && MatterRenderer.HasPostFxLiquid;
			if (spriteCoverage || gasOwners || liquidOwnership) {
				try {
					if (gasOwners) DrawGasOwnerAlbedo(graphics, width, height, worldToScreen);
					sceneMask = DrawSceneMask(graphics, width, height, worldToScreen, wet, scriptMask, spriteCoverage, frontAlbedo, gridRear, gasOwners, liquidOwnership);
				}
				catch (Exception error) {
					spriteCoverage = false;
					_spriteCoverageUnavailable = true;
					Mod.Logger.Warn("Lite sprite coverage could not render. Using host foreground coverage.", error);
					if (frontAlbedo || gridRear || gasOwners) return MergeLayers();
				}
			}
			if (wet && sceneMask == null)
				sceneMask = DrawSceneMask(graphics, width, height, worldToScreen, wet, scriptMask, spriteCoverage: false);
			if (packedTiles)
				PackTileAtlas(graphics);
			if (scriptFog != null)
				ProjectScriptFog(graphics, scriptFog, width, height, screenToWorld, reduced);
			EnsureTarget(graphics, ref _composed, width, height);
			graphics.SetRenderTarget(_composed);
			graphics.Textures[1] = sceneMask ?? _blank;
			graphics.Textures[2] = emission ?? _blank;
			graphics.Textures[3] = scriptFog != null ? _scriptFogProjection : visibility ?? _blank;
			graphics.Textures[4] = scriptBackground ?? _background ?? _blank;
			graphics.Textures[5] = local ?? _blank;
			graphics.Textures[6] = sky ?? _blank;
			graphics.Textures[7] = host ?? _blank;
			graphics.Textures[8] = _sceneNoise ?? _blank;
			graphics.Textures[9] = _luaNoise.Texture ?? _dither ?? _blank;
			if (dustGrid != null) {
				graphics.Textures[10] = dustGrid;
				graphics.SamplerStates[10] = SamplerState.LinearClamp;
				_comp.DustGridUv.SetValue(dustGridUv);
			}
			if (_materialDrawn) {
				graphics.Textures[11] = _material;
				graphics.Textures[12] = _afterMaterial;
				graphics.SamplerStates[11] = SamplerState.LinearClamp;
				graphics.SamplerStates[12] = SamplerState.LinearClamp;
			}
			if (_wallsDrawn) {
				graphics.Textures[13] = _walls.Texture;
				graphics.Textures[14] = _afterWalls;
				graphics.SamplerStates[13] = SamplerState.PointClamp;
				graphics.SamplerStates[14] = SamplerState.LinearClamp;
				_comp.WallUv.SetValue(_wallUv);
			}
			if (_tilesDrawn) {
				// Non-dust techniques can reuse s10 for the later foreground and sample the raw cache directly.
				if (!packedTiles) {
					graphics.Textures[10] = _afterTiles;
					graphics.SamplerStates[10] = SamplerState.LinearClamp;
					_comp.TileCaptureUv.SetValue(_tileUv);
				}
				graphics.Textures[15] = packedTiles ? _tileAtlas : _tileSource;
				graphics.SamplerStates[15] = packedTiles ? SamplerState.LinearClamp : SamplerState.PointClamp;
				_comp.TilePixelSize.SetValue(new Vector2(1f / _afterTiles.Width, 1f / _afterTiles.Height));
			}
			graphics.SamplerStates[1] = spriteCoverage ? SamplerState.LinearClamp : SamplerState.PointClamp;
			graphics.SamplerStates[2] = scriptGlow != null ? _luaGlow.Sampler : SamplerState.LinearClamp;
			graphics.SamplerStates[3] = scriptFog != null ? SamplerState.PointClamp : SamplerState.LinearClamp;
			graphics.SamplerStates[4] = scriptBackground != null ? _luaBackground.Sampler : SamplerState.LinearClamp;
			graphics.SamplerStates[5] = scriptLights != null ? _luaLights.Sampler : SamplerState.LinearClamp;
			graphics.SamplerStates[6] = scriptSkyLight != null ? _luaSkyLight.Sampler : SamplerState.LinearClamp;
			graphics.SamplerStates[7] = SamplerState.LinearClamp;
			graphics.SamplerStates[8] = _sceneNoise == _luaPerlin.Texture && _sceneNoise != null ? _luaPerlin.Sampler : SamplerState.LinearWrap;
			graphics.SamplerStates[9] = _luaNoise.Texture != null ? _luaNoise.Sampler : SamplerState.PointWrap;
			SetParameters(screenToWorld, width, height, fogEnabled && (scriptFog != null || visibility != null), fogUv, dustGrid != null, scriptFogDust);
			_comp.Layered.SetValue(layered ? 1f : 0f);
			_comp.LiquidOwnership.SetValue(liquidOwnership && sceneMask != null);
			_comp.ScriptBackgroundEnabled.SetValue(scriptBackground != null);
			_comp.BackgroundBorder.SetValue(scriptBackground != null ? _luaBackground.Border : Vector4.Zero);
			_comp.ForegroundBorder.SetValue(hostForeground ? Vector4.Zero : _luaForeground.Border);
			_comp.ScriptLightsEnabled.SetValue(scriptLights != null);
			_comp.ScriptLightsBorder.SetValue(scriptLights != null ? _luaLights.Border : Vector4.Zero);
			_comp.ScriptSkyLightEnabled.SetValue(scriptSkyLight != null);
			_comp.ScriptSkyLightHighQuality.SetValue(scriptSkyLight != null && !reduced);
			if (scriptSkyLight != null)
				_comp.ScriptSkyLightUv.SetValue(ScriptSkyLightProjection(view, screenToWorld));
			if (scriptSkyLight != null)
				_comp.ScriptSkyLightBorder.SetValue(_luaSkyLight.Border);
			_comp.ScriptFogEnabled.SetValue(scriptFog != null);
			_comp.ScriptFogDustEnabled.SetValue(scriptFogDust);
			_comp.ParticleCoverageEnabled.SetValue(spriteCoverage);
			_comp.PackedFrontAlbedo.SetValue(frontAlbedo);
			_comp.GridRearLayerEnabled.SetValue(gridRear);
			_comp.GasOwnerEnabled.SetValue(gasOwners);
			_comp.SceneMaskScale.SetValue(sceneMask != null
				? new Vector2(width / (float)sceneMask.Width, height / (float)sceneMask.Height) : Vector2.One);
			if (spriteCoverage || gasOwners || liquidOwnership)
				_comp.SceneMaskSize.SetValue(new Vector4(width, height, 1f / width, 1f / height));
			_comp.SmoothGlow.SetValue(!reduced && emission != null);
			_comp.GlowUv.SetValue(glowUv);
			_comp.RestingLavaAtlasInset.SetValue(restingLavaAtlasInset);
			_comp.ScriptGlowEnabled.SetValue(scriptGlow != null);
			_comp.ScriptGlowBorder.SetValue(scriptGlow != null ? _luaGlow.Border : Vector4.Zero);
			if (scriptGlow != null) {
				var (viewport, center) = NativeViewport(view, screenToWorld);
				Vector2 allocation = NativeGlowAllocation(viewport.X);
				_comp.ScriptGlowUv.SetValue(ScriptGlowProjection(viewport, allocation, center - allocation * 0.5f));
			}
			_comp.SceneSourceGrid.SetValue(Config.SceneLowResolution ? LowResolutionGrid : Vector4.Zero);
			_comp.Relight.SetValue(relight && (!hostForeground || host != null) ? 1f : 0f);
			_comp.SkyUv.SetValue(skyUv);
			_comp.StockSkyLighting.SetValue(stockSkyLighting);
			_comp.BackgroundGrainEnabled.SetValue(skyGrain || scriptSkyLight != null || scriptFogDust);
			_comp.SkyGrainUv.SetValue(skyGrainUv);
			_comp.SkyTextureSize.SetValue(skyGrain
				? new Vector4(sky.Width, sky.Height, 1f / sky.Width, 1f / sky.Height) : Vector4.Zero);
			_comp.HostUv.SetValue(hostUv);
			_comp.Grade.SetValue(RenderGrade);
			bool optical = _drugB.Y > 0f || (_sceneNoise != null && (_drugA.X > 0f || _drugA.Z > 0f));
			bool dust = dustGrid != null;
			EffectTechnique selectedTechnique;
			if (!hostForeground) {
				string technique = optical ? (dust ? "OpticalScriptForegroundDust" : "OpticalScriptForeground") : (dust ? "ScriptForegroundDust" : "ScriptForeground");
				selectedTechnique = _comp.TechniquesByName[technique];
			}
			else if (!optical && !dust) {
				int layers = (_materialDrawn ? 4 : 0) | (_wallsDrawn ? 2 : 0) | (_tilesDrawn ? 1 : 0);
				selectedTechnique = _comp.HostTechniques[layers];
			}
			else {
				string technique = (_wallsDrawn, _materialDrawn) switch {
					(true, true) => dust ? (optical ? "OpticalMaterialDustWalls" : "WorldMaterialDustWalls") : "OpticalMaterialWalls",
					(true, false) => dust ? (optical ? "OpticalStatusDustWalls" : "WorldCompositionDustWalls") : "OpticalStatusWalls",
					(false, true) => dust ? (optical ? "OpticalMaterialDust" : "WorldMaterialDust") : "OpticalMaterial",
					_ => dust ? (optical ? "OpticalStatusDust" : "WorldCompositionDust") : "OpticalStatus",
				};
				if (_tilesDrawn) technique += "Tiles";
				selectedTechnique = _comp.TechniquesByName[technique];
			}
			_composition.CurrentTechnique = selectedTechnique;
			SpriteBatch batch = Main.spriteBatch;
			batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, hostForeground ? SamplerState.LinearClamp : _luaForeground.Sampler,
				DepthStencilState.None, RasterizerState.CullNone, _composition);
			try {
				if (hostForeground) batch.Draw(layered ? _foreground : source, Vector2.Zero, Color.White);
				else batch.Draw(scriptForeground, new Rectangle(0, 0, width, height), Color.White);
			}
			finally { batch.End(); }
			CompositedTeleportFlash = _teleportOverlay.W > 0f || _luaAdditiveOverride;
			return _composed;
		}
		finally {
			for (int i = 0; i <= 9; i++) graphics.Textures[i] = null;
			if (scriptGlow != null) graphics.SamplerStates[2] = SamplerState.LinearClamp;
			if (scriptFog != null) graphics.SamplerStates[3] = SamplerState.LinearClamp;
			if (scriptBackground != null) graphics.SamplerStates[4] = SamplerState.LinearClamp;
			if (scriptLights != null) graphics.SamplerStates[5] = SamplerState.LinearClamp;
			if (scriptSkyLight != null) graphics.SamplerStates[6] = SamplerState.PointClamp;
			if (_luaPerlin.Sampler != null) graphics.SamplerStates[8] = SamplerState.LinearWrap;
			if (_luaNoise.Sampler != null) graphics.SamplerStates[9] = SamplerState.PointWrap;
			if (dustGrid != null || _tilesDrawn)
				graphics.Textures[10] = null;
			if (_materialDrawn)
				graphics.Textures[11] = graphics.Textures[12] = null;
			if (_wallsDrawn)
				graphics.Textures[13] = graphics.Textures[14] = null;
			if (_tilesDrawn)
				graphics.Textures[15] = null;
			graphics.SetRenderTarget(null);
		}
	}

	private void ProjectScriptFog(GraphicsDevice graphics, Texture2D texture, int width, int height, Matrix screenToWorld, bool reduced)
	{
		EnsureTarget(graphics, ref _scriptFogProjection, width, height, SurfaceFormat.HalfVector2);
		var (projection, step) = ScriptFogProjection(new Vector2(width, height), screenToWorld);
		_comp.ScriptFogUv.SetValue(projection);
		_comp.ScriptFogGridStep.SetValue(step);
		_comp.ScriptFogBorder.SetValue(_luaFog.Border);
		_comp.ScriptFogHighQuality.SetValue(!reduced);
		// Keep the authored nine-tap filter out of the host-only composition techniques.
		graphics.SetRenderTarget(_scriptFogProjection);
		_composition.CurrentTechnique = _comp.ProjectScriptFog;
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, _luaFog.Sampler, DepthStencilState.None, RasterizerState.CullNone, _composition);
		try { batch.Draw(texture, new Rectangle(0, 0, width, height), Color.White); }
		finally { batch.End(); }
	}

	private void PackTileAtlas(GraphicsDevice graphics)
	{
		graphics.SetRenderTarget(_tileAtlas);
		graphics.Textures[1] = _tileSource;
		graphics.SamplerStates[1] = SamplerState.PointClamp;
		_comp.TileCaptureUv.SetValue(_tileUv);
		_composition.CurrentTechnique = _comp.PackHostTiles;
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
			DepthStencilState.None, RasterizerState.CullNone, _composition);
		try { batch.Draw(_afterTiles, new Rectangle(0, 0, _tileAtlas.Width, _tileAtlas.Height), Color.White); }
		finally {
			batch.End();
			graphics.Textures[1] = null;
		}
	}

	private RenderTarget2D MergeLayers()
	{
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		SpriteBatch batch = Main.spriteBatch;
		try {
			bool front = _spriteCoverage.HasFront;
			if (front) {
				// Prepare before binding the discard-only final target. Later host sprites erase this layer,
				// rather than erasing the host scene or being covered by a late deferred replay.
				// Merge is terminal for this Compose; no subsequent scene shader consumes the liquid mask.
				graphics.Textures[1] = null;
				EnsureTarget(graphics, ref _liquid, _background.Width, _background.Height);
				graphics.SetRenderTarget(_liquid);
				graphics.Clear(Color.Transparent);
				_spriteCoverage.DrawFrontHostLit(batch);
			}
			EnsureTarget(graphics, ref _composed, _background.Width, _background.Height);
			graphics.SetRenderTarget(_composed);
			graphics.Clear(Color.Transparent);
			batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
			try {
				batch.Draw(_background, Vector2.Zero, Color.White);
				batch.Draw(_foreground, Vector2.Zero, Color.White);
				if (_wallsDrawn)
					batch.Draw(_afterWalls, Vector2.Zero, Color.White);
			}
			finally { batch.End(); }
			if (_gridRearDrawn) {
				_spriteCoverage.ReplayGridRearHostLit(batch);
				batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
				try { batch.Draw(_afterGridRear, Vector2.Zero, Color.White); }
				finally { batch.End(); }
			}
			if (_tilesDrawn) {
				batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
				try { batch.Draw(_afterTiles, Vector2.Zero, Color.White); }
				finally { batch.End(); }
			}
			if (_materialDrawn) {
				ModContent.GetInstance<MatterRenderer>().DrawPreparedChunks(unlit: false);
				ModContent.GetInstance<MatterRenderer>().ReplayCapturedGasSkins();
				batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
				try { batch.Draw(_afterMaterial, Vector2.Zero, Color.White); }
				finally { batch.End(); }
			}
			if (front) {
				batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
				try { batch.Draw(_liquid, Vector2.Zero, Color.White); }
				finally { batch.End(); }
			}
		}
		finally { graphics.SetRenderTarget(null); }
		return _composed;
	}

	private static readonly BlendState LiquidRedBlue = new() { ColorWriteChannels = ColorWriteChannels.Red | ColorWriteChannels.Blue };
	private static readonly BlendState LiquidBlue = new() { ColorWriteChannels = ColorWriteChannels.Blue };

	private RenderTarget2D DrawSceneMask(GraphicsDevice graphics, int width, int height, Matrix worldToScreen, bool wet, Texture2D scriptMask, bool spriteCoverage,
		bool frontAlbedo = false, bool gridRear = false, bool gasOwners = false, bool liquidOwnership = false)
	{
		long start = Stopwatch.GetTimestamp();
		// The allocated layout remains stable on frames where the rear queue is empty.
		bool quadrants = gridRear || gasOwners || spriteCoverage && _frontMaskAtlas is { IsDisposed: false } atlas &&
			atlas.Width == checked(width * 2) && (atlas.Height == checked(height * 2) || atlas.Height == checked(height * 3));
		bool packed = frontAlbedo || quadrants;
		ref RenderTarget2D target = ref (packed ? ref _frontMaskAtlas : ref _liquid);
		var previous = target;
		EnsureTarget(graphics, ref target, quadrants ? checked(width * 2) : width,
			packed ? checked(height * (quadrants ? MaskAtlasRows(width, height, gasOwners) : 2)) : height);
		LastSceneMaskAllocated |= previous != target;
		graphics.SetRenderTarget(target);
		graphics.Clear(Color.Transparent);
		if (packed) {
			graphics.Viewport = new Viewport(0, 0, width, height);
			graphics.ScissorRectangle = new Rectangle(0, 0, width, height);
		}
		long targetReady = Stopwatch.GetTimestamp();
		SpriteBatch batch = Main.spriteBatch;
		if (liquidOwnership || wet && scriptMask == null) {
			batch.Begin(SpriteSortMode.Deferred, wet && scriptMask == null ? LiquidRedBlue : LiquidBlue,
				SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, null, worldToScreen);
			try { MatterRenderer.DrawPostFxLayer(batch, liquid: true, Color.White); }
			finally { batch.End(); }
		}
		if (scriptMask != null) {
			// Store eligibility in the liquid channel. Sprite coverage and the albedo band keep their own channels.
			_composition.CurrentTechnique = _comp.ProjectScriptRefractionMask;
			batch.Begin(SpriteSortMode.Deferred, SpriteParticleCoverage.LiquidRed, _luaUnfilteredGlow.Sampler,
				DepthStencilState.None, RasterizerState.CullNone, _composition);
			try { batch.Draw(scriptMask, new Rectangle(0, 0, width, height), Color.White); }
			finally { batch.End(); }
		}
		long liquidReady = Stopwatch.GetTimestamp();
		if (spriteCoverage)
			LastSceneMaskSpriteSubmitMs += gasOwners ? _spriteCoverage.Draw(batch,
				() => EraseGasOwnerCoverage(graphics, worldToScreen, width, height, false),
				() => EraseGasOwnerCoverage(graphics, worldToScreen, width, height, true)) : _spriteCoverage.Draw(batch);
		if (gasOwners) PackGasOwners(graphics, width, height, worldToScreen);
		if (frontAlbedo)
			_spriteCoverage.DrawFrontAlbedo(batch, quadrants ? 0 : height, quadrants ? width : 0);
		if (gridRear) {
			_spriteCoverage.DrawGridRearAlbedo(batch, 0, height);
			graphics.Viewport = new Viewport(0, 0, target.Width, target.Height);
			graphics.ScissorRectangle = target.Bounds;
			batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
			try { batch.Draw(_afterGridRear, new Rectangle(width, height, width, height), Color.White); }
			finally { batch.End(); }
		}
		if (spriteCoverage) {
			LastHostSpriteCoverageCount = _spriteCoverage.HostCount;
			LastHostRainCoverageCount = _spriteCoverage.RainCount;
			LastHostGoreCoverageCount = _spriteCoverage.GoreCount;
			LastHostDustCoverageCount = _spriteCoverage.DustCount;
			LastHostWallCoverage = _spriteCoverage.HasCache(HostCacheLayer.Wall);
			LastHostSolidTileCoverage = _spriteCoverage.HasCache(HostCacheLayer.SolidTile);
			LastHostNonSolidTileCoverage = _spriteCoverage.HasCache(HostCacheLayer.NonSolidTile);
		}
		long finished = Stopwatch.GetTimestamp();
		LastSceneMaskTargetMs += Stopwatch.GetElapsedTime(start, targetReady).TotalMilliseconds;
		LastSceneMaskLiquidMs += Stopwatch.GetElapsedTime(targetReady, liquidReady).TotalMilliseconds;
		LastSceneMaskSpritesMs += Stopwatch.GetElapsedTime(liquidReady, finished).TotalMilliseconds;
		LastSceneMaskMs += Stopwatch.GetElapsedTime(start, finished).TotalMilliseconds;
		return target;
	}

	private static void ResetSceneMaskTiming()
	{
		LastSceneMaskMs = LastSceneMaskTargetMs = LastSceneMaskLiquidMs = LastSceneMaskSpritesMs = LastSceneMaskSpriteSubmitMs = 0;
		LastSceneMaskAllocated = false;
		LastHostSpriteCoverageCount = LastHostRainCoverageCount = LastHostGoreCoverageCount = LastHostDustCoverageCount = 0;
		LastHostWallCoverage = LastHostSolidTileCoverage = LastHostNonSolidTileCoverage = false;
	}

	private static (Vector2 Viewport, Vector2 Center) NativeViewport(Vector2 view, Matrix screenToWorld)
	{
		const int scale = WorldScale.WorldPixelsPerNoitaPixel;
		float width = MathF.Max(1f, MathF.Round(view.X * screenToWorld.M11 / scale));
		return (new Vector2(width, width * view.Y / view.X), Vector2.Transform(view * 0.5f, screenToWorld) / scale);
	}

	private static Vector2 NativeGlowAllocation(float width) =>
		new(width + GlowAllocationPadX, MathF.Max(1f, MathF.Round(ReferenceView.Y * width / ReferenceView.X)));

	private static Vector2 NativeSubpixel(Vector2 origin) =>
		new Vector2(1f) + origin - new Vector2(MathF.Truncate(origin.X), MathF.Truncate(origin.Y));

	private static Vector4 ScriptGlowProjection(Vector2 viewport, Vector2 allocation, Vector2 origin)
	{
		Vector2 bias = Config.SceneLowResolution ? Vector2.Zero : NativeSubpixel(origin) / allocation;
		return new Vector4(viewport.X / allocation.X, 2f - allocation.Y / viewport.Y,
			(allocation.X - viewport.X) * 0.5f / allocation.X + bias.X, bias.Y);
	}

	private static Vector4 ScriptSkyLightProjection(Vector2 view, Matrix screenToWorld)
	{
		const int cell = CellChunk.Size, span = SkyLightCellSpan;
		var (viewport, center) = NativeViewport(view, screenToWorld);
		Vector2 cells = center / cell;
		Vector2 phase = center - new Vector2(MathF.Floor(cells.X), MathF.Floor(cells.Y)) * cell;
		float margin = 1f + (span - viewport.X) * 0.5f;
		return new Vector4(viewport.X, viewport.Y, margin + phase.X, margin + SkyLightOffsetY + phase.Y) / span;
	}

	private static (Vector4 Projection, float GridStep) ScriptFogProjection(Vector2 view, Matrix screenToWorld)
	{
		const float cell = CameraFog.CellSize;
		var (viewport, center) = NativeViewport(view, screenToWorld);
		float zoom = viewport.X / ReferenceView.X;
		float grid = FogGridSpan * zoom;
		float span = grid * cell;
		// The native shader uses the fractional grid size. Its stock texture allocation truncates it.
		float allocatedSpan = Math.Max(1f, MathF.Truncate(grid)) * cell;
		Vector2 cells = center / cell;
		Vector2 phase = center - new Vector2(MathF.Floor(cells.X), MathF.Floor(cells.Y)) * cell;
		Vector2 camera = center - NativeGlowAllocation(viewport.X) * 0.5f;
		Vector2 subpixel = NativeSubpixel(camera);
		float margin = (span - viewport.X) * 0.5f;
		Vector2 bias = (new Vector2(margin, margin + FogOffsetY * zoom) + phase + subpixel) / span;
		bias -= (subpixel - Vector2.One) / allocatedSpan;
		float rangeY = MathF.CopySign(viewport.Y, screenToWorld.M22);
		if (rangeY < 0f)
			bias.Y += viewport.Y / span;
		return (new Vector4(viewport.X / span, rangeY / span, bias.X, bias.Y), 1f / grid);
	}

	private void SetRefractionParameters(Matrix worldToScreen, Matrix screenToWorld, Vector2 view, bool wet, bool scripted)
	{
		Vector2 phaseOrigin, phaseRange, offset;
		if (scripted) {
			var (viewport, center) = NativeViewport(view, screenToWorld);
			// Scale the native virtual resolution to the host view, then add the stock horizontal padding.
			Vector2 allocation = NativeGlowAllocation(viewport.X);
			Vector2 origin = center - allocation * 0.5f;
			_comp.ScriptUnfilteredGlowUv.SetValue(ScriptGlowProjection(viewport, allocation, origin));
			_comp.ScriptUnfilteredGlowBorder.SetValue(_luaUnfilteredGlow.Border);
			phaseOrigin = origin * WavePhaseCycles / viewport;
			phaseRange = new Vector2(WavePhaseCycles);
			offset = new Vector2(WaveOffsetScale * ReferenceView.X / viewport.X);
		}
		else {
			Vector2 reference = ReferenceView * WorldScale.WorldPixelsPerNoitaPixel;
			phaseOrigin = Vector2.Transform(Vector2.Zero, screenToWorld) * WavePhaseCycles / reference;
			phaseRange = view * new Vector2(screenToWorld.M11, screenToWorld.M22) * WavePhaseCycles / reference;
			offset = wet ? reference * new Vector2(worldToScreen.M11, worldToScreen.M22) * WaveOffsetScale / view : Vector2.Zero;
		}
		_comp.ScriptUnfilteredGlowEnabled.SetValue(scripted);
		_comp.WavePhase.SetValue(new Vector4(phaseRange.X, phaseRange.Y, phaseOrigin.X % MathF.Tau, phaseOrigin.Y % MathF.Tau));
		_comp.WaveStep.SetValue(offset);
		_comp.WaveTime.SetValue((float)(Main.GameUpdateCount * (WaveSpeedRadPerSec / WorldScale.TicksPerSecond) % Math.Tau));
	}

	private void SetParameters(Matrix screenToWorld, int width, int height, bool fog, Vector4 fogUv, bool spatialDust, bool scriptFogDust)
	{
		Vector2 view = new(width, height);
		_comp.FogUv.SetValue(fogUv);
		_comp.FogEnabled.SetValue(fog ? 1f : 0f);
		float surface = (float)Main.worldSurface * WorldScale.TileWorldPixels;
		float band = 100f * WorldScale.WorldPixelsPerNoitaPixel;
		float depthScale = height * screenToWorld.M22 / band;
		float depthBias = (screenToWorld.Translation.Y - surface) / band;
		_comp.SkyFogDepth.SetValue(new Vector2(depthScale, depthBias - 2.5f));
		_comp.WeatherSettings.SetValue(new Vector4(_weather, WeatherNight(), depthScale, depthBias));
		Vector3 skyColor = Main.tileColor.ToVector3();
		Vector3 renderSky = TWorld.Instance?.LuaPostFx(LuaPostFxValue.SkyColor) is { } fx ? new(fx.X, fx.Y, fx.Z) :
			Config.NativeSky ? ModContent.GetInstance<NativeSky>().LightColor(skyColor) : skyColor;
		_comp.SkyColor.SetValue(renderSky);
		Vector2 dustSettings = Vector2.Zero;
		if (_dust > 0f || spatialDust || scriptFogDust || _sceneNoise != null && _weather > 0f) {
			_comp.DustUv.SetValue(DustProjection(view, screenToWorld));
			dustSettings = new Vector2(_dust, 1f - Vector3.Dot(skyColor, new Vector3(0.299f, 0.587f, 0.114f)));
		}
		_comp.DustSettings.SetValue(dustSettings);
		// The effective dust scalar is zero until the scene has a usable noise texture.
		_comp.ManualDust.SetValue(Math.Min(_manualDust, _dust));
		Vector4 drug = _drugA;
		drug.W = DrugVisualProfile.FractalSizeUniform(drug.W);
		if (_sceneNoise == null)
			drug.X = drug.Z = 0f;
		_comp.DrugA.SetValue(drug);
		_comp.DrugB.SetValue(_drugB);
		Vector3 statusOverlay = _statusOverlay;
		if (_scriptBlindness.HasValue)
			statusOverlay.X = 0f;
		_comp.StatusOverlay.SetValue(statusOverlay);
		_comp.TeleportOverlay.SetValue(_teleportOverlay);
		_comp.ScriptOverlay.SetValue(_scriptOverlay);
		_comp.ScriptBlindness.SetValue(_scriptBlindness ?? Vector4.Zero);
		_comp.Exposure.SetValue(RenderExposure);
		_comp.NoiseBorder.SetValue(_luaNoise.Texture != null ? _luaNoise.Border : Vector4.Zero);
		_comp.PerlinBorder.SetValue(_sceneNoise != null && _sceneNoise == _luaPerlin.Texture ? _luaPerlin.Border : Vector4.Zero);
		float ditherPhase = (float)(Main.GameUpdateCount / 6.0 % 1.0);
		_comp.DitherSettings.SetValue(new Vector4(view.X / SceneDither.Size, view.Y / SceneDither.Size,
			Config.LightingDither && (_luaNoise.Texture != null || _dither != null) ? 1f : 0f, ditherPhase));
		if (HasStatus) {
			const float scale = WorldScale.WorldPixelsPerNoitaPixel;
			// Native seed Y subtracts a bottom-up UV, which equals adding the top-down UV minus one.
			Vector2 origin = new(screenToWorld.M41 / (WorldScale.VirtualWidth * scale), screenToWorld.M42 / (WorldScale.VirtualHeight * scale) - 1f);
			_comp.StatusOrigin.SetValue(origin);
			_comp.StatusTime.SetValue((float)(Main.GameUpdateCount / (double)WorldScale.TicksPerSecond));
		}
	}

	private Vector4 DustProjection(Vector2 view, Matrix screenToWorld)
	{
		const float noiseScale = 0.0004f;
		var (viewport, center) = NativeViewport(view, screenToWorld);
		Vector2 camera = center - NativeGlowAllocation(viewport.X) * 0.5f;
		Vector2 noiseOrigin = (camera + NativeSubpixel(camera)) * noiseScale;
		noiseOrigin.Y += (float)(Main.GameUpdateCount / (double)WorldScale.TicksPerSecond % 1000.0) * 0.005f;
		float rangeY = MathF.CopySign(viewport.Y * noiseScale, screenToWorld.M22);
		noiseOrigin.Y -= Math.Min(0f, rangeY);
		var address = _sceneNoise != null && _sceneNoise == _luaPerlin.Texture ? _luaPerlin.Sampler.AddressU : TextureAddressMode.Wrap;
		float period = address == TextureAddressMode.Wrap ? 1f : address == TextureAddressMode.Mirror ? 2f : 0f;
		if (period > 0f)
			noiseOrigin = new Vector2(noiseOrigin.X % period, noiseOrigin.Y % period);
		return new Vector4(viewport.X * noiseScale, rangeY, noiseOrigin.X, noiseOrigin.Y);
	}

	private static float WeatherNight()
	{
		// Terraria's hour is 3600 clock units. Dusk and dawn share the midpoint between full day and night.
		double duration = Main.dayTime ? Main.dayLength : Main.nightLength;
		double fromTwilight = Math.Min(Main.time, duration - Main.time);
		float interior = MathHelper.SmoothStep(0f, 0.5f, (float)Math.Clamp(fromTwilight / TerrariaTwilightTicks, 0.0, 1.0));
		return Main.dayTime ? 0.5f - interior : 0.5f + interior;
	}

	private bool HasScreenEffects => HasStatus || _teleportOverlay.W > 0f || _scriptOverlay.W > 0f ||
		_scriptBlindness is { W: > 0f } || _luaAdditiveOverride;
	private bool HasStatus => _drugA != Vector4.Zero || _drugB != Vector2.Zero || _statusOverlay != Vector3.Zero;

	private void AdvanceStatus(NoitaWorldClientConfig settings)
	{
		Player player = Main.LocalPlayer;
		StatusPostEffectVisual target = StatusPostEffects.Read(player);
		const float drugStep = DrugStepPerSecond * NoitaScale.Dt;
		_nightColor = Move(_nightColor, target.NightColor, drugStep);
		_drugColor = settings.StatusDistortion ? Move(_drugColor, target.Color, drugStep) : _nightColor;
		_drugA = settings.StatusDistortion
			? new Vector4(Move(_drugA.X, target.Distortion, drugStep), _drugColor,
				Move(_drugA.Z, target.Fractals, drugStep), Move(_drugA.W, target.FractalsSize, drugStep))
			: new Vector4(0f, _nightColor, 0f, 0f);
		_drugB = new(Move(_drugB.X, target.NightVision, drugStep),
			settings.StatusDistortion ? Move(_drugB.Y, target.DoubleVision, drugStep) : 0f);
		float time = Main.GameUpdateCount * NoitaScale.Dt;
		_statusOverlay.X = target.Blindness * (1f - MathF.Max(0f, (MathF.Sin(time * 1.5f) - 0.95f) * 10f));
		// Stock UI_LOW_HP_THRESHOLD uses native HP. The host character has 25 displayed HP per native unit.
		float missing = settings.LowHealthVignette && player is { active: true, dead: false }
			? Math.Clamp(1f - player.statLife / LowHealthThreshold, 0f, 1f) : 0f;
		float pulse = 0.5f + 0.5f * MathF.Sin(time * 8f);
		_statusOverlay.Y = MathF.Sqrt(MathF.Sqrt(missing)) * pulse;
		_statusOverlay.Z = settings.DamageScreenFlash && player is { active: true }
			? player.GetModPlayer<NoitaEffectsPlayer>().DamageFlash : 0f;
	}

	private static float Move(float current, float value, float step) => current + Math.Clamp(value - current, -step, step);

	private void AdvanceGrade(NoitaWorldClientConfig settings)
	{
		BiomeAppearance biome = settings.NativeBiomeAtmosphere ? CurrentBiomeAppearance() : BiomeAppearance.Neutral;
		Vector3 tint = settings.SceneTint.ToVector3() * new Vector3(biome.Red, biome.Green, biome.Blue);
		float grey = MathHelper.Lerp(biome.Grayscale, 1f, Math.Clamp(settings.SceneGrayscale, 0f, 1f));
		Vector4 target = new(tint, grey);
		const float step = GradeStepPerSecond / NoitaScale.TicksPerSecondF;
		_grade = new(Move(_grade.X, target.X, step), Move(_grade.Y, target.Y, step), Move(_grade.Z, target.Z, step), Move(_grade.W, target.W, step));
		_biomeDust = Move(_biomeDust, biome.Dust, BiomeDustStep);
	}

	private BiomeAppearance CurrentBiomeAppearance()
	{
		if (Main.LocalPlayer is not { active: true } player) return BiomeAppearance.Neutral;
		BiomeRegion region = NoitaBiomeModifiers.TryRegion(player.Center, out var sampled) ? sampled : BiomeRegionScan.FromPlayer(player);
		return NoitaBiomeModifiers.Profile.At(region);
	}

	internal static bool BiomeModifierEnabled(NoitaWorldClientConfig config, BiomeAppearance appearance) =>
		appearance.Gameplay.HasValue || (config.NativeBiomeAtmosphere && appearance.HasVisuals) ||
		(config.IndependentFog && appearance.FogDelta != 0);

	internal bool TryBiomeModifier(Player player, out int bit, out BiomeAppearance appearance)
	{
		bit = 0;
		appearance = BiomeAppearance.Neutral;
		BiomeAtmosphereProfile profile = NoitaBiomeModifiers.Profile;
		var config = Config;
		bool canCompose = !_failed && Lighting.NotRetro;
		if (profile.Values.Count == 0 ||
			!profile.HasGameplay && !(canCompose && (config.NativeBiomeAtmosphere || config.IndependentFog && profile.HasFogDelta)))
			return false;
		bool sampled = NoitaBiomeModifiers.TryRegion(player.Center, out var region);
		if (!sampled) region = BiomeRegionScan.FromPlayer(player);
		appearance = profile.At(region);
		if (!sampled && (appearance.Gameplay.HasValue || appearance.FogDelta != 0)) return false;
		if (!appearance.Banner.HasValue || !BiomeModifierEnabled(config, appearance) || !canCompose && !appearance.Gameplay.HasValue)
			return false;
		bit = BiomeAtmosphereProfile.ZoneBit(region);
		return bit != 0;
	}

	private static void EnsureTarget(GraphicsDevice graphics, ref RenderTarget2D target, int width, int height, SurfaceFormat format = SurfaceFormat.Color)
	{
		if (target != null && !target.IsDisposed && target.Width == width && target.Height == height && target.Format == format)
			return;
		target?.Dispose();
		target = new RenderTarget2D(graphics, width, height, false, format, DepthFormat.None);
	}

	private Texture2D PackGlowAtlas(GraphicsDevice graphics, Texture2D history, Texture2D lava)
	{
		// Combine both histories into the existing glow sampler. Keep their filtering domains disjoint.
		EnsureTarget(graphics, ref _glowAtlas, lava.Width * 2, lava.Height);
		graphics.Textures[2] = null;
		graphics.SetRenderTarget(_glowAtlas);
		graphics.Clear(Color.Transparent);
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
			DepthStencilState.None, RasterizerState.CullNone);
		try {
			if (history != null)
				batch.Draw(history, Vector2.Zero, Color.White);
			batch.Draw(lava, new Vector2(lava.Width, 0), Color.White);
		}
		finally {
			try { batch.End(); }
			finally { graphics.SetRenderTarget(null); }
		}
		return _glowAtlas;
	}

	private static Particles SceneParticles => Main.netMode == NetmodeID.MultiplayerClient ? CosmeticReplica.ClientParticles : TWorld.Instance?.Particles;
	private static bool ParticleGlowOnScreen() => (SceneParticles?.HasTemporalGlow == true || MatterRenderer.HasFlightGlow) && Particles.FireGlowTexture != null;

	private static void DrawMatterGlow(SpriteBatch batch)
	{
		MatterRenderer.DrawPostFxLayer(batch, liquid: false, Color.White);
		NormalBodyGlow.Draw(batch);
	}

	private static void DrawParticleGlow(SpriteBatch batch)
	{
		var view = ModContent.GetInstance<ScenePostEffects>()._glow.ParticleWorldBounds;
		SceneParticles?.DrawTemporalGlow(batch, view);
		MatterRenderer.DrawFlightGlow(batch, view);
	}

	private void ReportFailure(Exception ex)
	{
		if (_failed)
			return;
		_failed = true;
		Mod.Logger.Warn("Lite scene post-effects could not run on this graphics device. Using Terraria's normal scene draw.", ex);
	}
}
