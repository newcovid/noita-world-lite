using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Registers component behaviours with the entity factory.</summary>
public static class Behaviours
{
	public static void RegisterAll(EntityFactory f)
	{
		f.Register("VelocityComponent", () => new VelocityBehaviour());
		f.Register("SimplePhysicsComponent", () => new SimplePhysicsBehaviour());
		f.Register("SineWaveComponent", () => new SineWaveMotion());
		f.Register("ProjectileComponent", () => new ProjectileBehaviour());
		f.Register("SpriteComponent", () => new SpriteBehaviour());
		f.Register("ParticleEmitterComponent", () => new ParticleEmitterBehaviour());
		f.Register("SpriteParticleEmitterComponent", () => new SpriteParticleEmitterBehaviour());
		f.Register("LightComponent", () => new LightBehaviour());
		f.Register("MagicXRayComponent", () => new MagicXRayBehaviour());
		f.Register("LifetimeComponent", () => new LifetimeBehaviour());
		f.Register("PixelSceneComponent", () => new PixelSceneBehaviour());
		f.Register("InheritTransformComponent", () => new InheritTransformBehaviour());
		f.Register("LoadEntitiesComponent", () => new LoadEntitiesBehaviour());
		f.Register("SetStartVelocityComponent", () => new SetStartVelocityBehaviour());
		f.Register("DieIfSpeedBelowComponent", () => new DieIfSpeedBelowBehaviour());
		f.Register("HomingComponent", () => new HomingBehaviour());
		f.Register("AudioComponent", () => new AudioBehaviour());
		f.Register("AudioLoopComponent", () => new AudioLoopComponent());
		f.Register("PhysicsBodyComponent", () => new PhysicsBodyBehaviour());
		f.Register("PhysicsBody2Component", () => new PhysicsBodyBehaviour("PhysicsBody2Component"));
		f.Register("LuaComponent", () => new LuaScriptComponent());
		f.Register("CellEaterComponent", () => new CellEaterBehaviour());
		f.Register("MaterialSuckerComponent", () => new MaterialSuckerBehaviour());
		f.Register("VerletPhysicsComponent", () => new VerletPhysicsBehaviour());
		f.Register("VerletWeaponComponent", () => new VerletWeaponBehaviour());
		f.Register("MaterialInventoryComponent", () => new MaterialInventoryBehaviour());
		f.Register("BlackHoleComponent", () => new BlackHoleBehaviour());
		f.Register("AreaDamageComponent", () => new AreaDamageBehaviour());
		f.Register("GameAreaEffectComponent", () => new GameAreaEffectBehaviour());
		f.Register("LevitationComponent", () => new LevitationBehaviour());
		f.Register("TeleportProjectileComponent", () => new TeleportProjectileBehaviour());
		f.Register("TeleportComponent", () => new TeleportBehaviour());
		f.Register("LaserEmitterComponent", () => new LaserEmitterBehaviour());
		f.Register("LightningComponent", () => new LightningBehaviour());
		f.Register("ArcComponent", () => new ArcBehaviour());
		f.Register("ElectricityComponent", () => new ElectricityBehaviour());
		f.Register("ElectricitySourceComponent", () => new ElectricitySourceBehaviour());
		f.Register("ElectricChargeComponent", () => new ElectricChargeBehaviour());
		f.Register("ElectricityReceiverComponent", () => new ElectricityReceiverBehaviour());
		f.Register("MaterialSeaSpawnerComponent", () => new MaterialSeaSpawnerBehaviour());
		f.Register("MagicConvertMaterialComponent", () => new MagicConvertMaterialBehaviour());
		f.Register("GameEffectComponent", () => new GameEffectBehaviour());
		f.Register("DrugEffectModifierComponent", () => new NoitaComponent("DrugEffectModifierComponent"));
		f.Register("LiteNecromancyCorpseComponent", () => new NecromancyCorpseBehaviour());
		f.Register("WormAttractorComponent", () => new WormAttractorBehaviour());
		f.Register("EnergyShieldComponent", () => new EnergyShieldBehaviour());
		f.Register("PhysicsImageShapeComponent", () => new PhysicsImageShapeBehaviour());
		f.Register("PixelSpriteComponent", () => new PixelSpriteBehaviour());
		f.Register("DamageModelComponent", () => new MortalBehaviour());
		f.Register("ExplosionComponent", () => new ExplosionBehaviour());
		f.Register("CollisionTriggerComponent", () => new CollisionTriggerBehaviour());
		f.Register("AnimalAIComponent", () => new AnimalAIBehaviour("AnimalAIComponent"));
		f.Register("Inventory2Component", () => new Inventory2Behaviour());
		f.Register("ItemPickUpperComponent", () => new ItemPickUpperBehaviour());
		f.Register("PhysicsAIComponent", () => new PhysicsAIBehaviour());
		f.Register("CameraBoundComponent", () => new CameraBoundBehaviour());
		f.Register("LimbBossComponent", () => new LimbBossBehaviour());
		f.Register("GhostComponent", () => new GhostBehaviour());
		f.Register("DamageNearbyEntitiesComponent", () => new DamageNearbyBehaviour());
		f.Register("PathFindingComponent", () => new PathFindingBehaviour());
		f.Register("IKLimbComponent", () => new IKLimbBehaviour());
		f.Register("IKLimbWalkerComponent", () => new IKLimbWalkerBehaviour());
		f.Register("IKLimbsAnimatorComponent", () => new IKLimbsAnimatorBehaviour());
		f.Register("IKLimbAttackerComponent", () => new EnemyLimbAttackerBehaviour());
		f.Register("BossHealthBarComponent", () => new BossHealthBarBehaviour());
		f.Register("ItemChestComponent", () => new ItemChestBehaviour());
		f.Register("LooseGroundComponent", () => new LooseGroundBehaviour());
	}
}

/// <summary>Owns the per-world <see cref="TWorld"/>, ticks it after vanilla projectiles and places world sprites around the matter grid.</summary>
public sealed class EntitySystem : ModSystem
{
	/// <summary>Local tick / draw submission milliseconds, including rear submissions. Deferred albedo replay belongs to composition timing.</summary>
	public static double LastTickMs, LastDrawMs;
	private static readonly System.Diagnostics.Stopwatch Watch = new();
	private bool _serverHadClients;
	private Effect _spritePixelFilter;
	internal readonly record struct DrawableSubmission(float Depth, int Id, NoitaComponent Component, IEntityDrawable Drawable);
	private readonly List<DrawableSubmission> _drawables = new();
	private ulong _gridRearSerial = ulong.MaxValue;
	private double _gridRearSubmitMs;
	private ulong _frontDrawSerial = ulong.MaxValue;
	private ulong _frontParticleSerial = ulong.MaxValue;
	private static readonly Comparison<DrawableSubmission> DrawOrder = static (a, b) =>
		EntityDrawOrder.Compare(a.Depth, a.Id, b.Depth, b.Id);
	private static bool _hasRearStage, _hasFrontStage, _hasAfterSceneStage, _hasStainHeadStage;
	internal static Effect SharedSpritePixelFilter => ModContent.GetInstance<EntitySystem>()?._spritePixelFilter;
	internal static bool HasGridRearStage => _hasRearStage;
	internal static bool HasAfterSceneStage => _hasAfterSceneStage;
	internal static bool HasStainHeadStage => _hasStainHeadStage;

	public override void Load()
	{
		if (Main.dedServ)
			Main.OnTickForThirdPartySoftwareOnly += RetreatOnEmptyServer;
		else {
			byte[] code = Mod.GetFileBytes("Effects/SpritePixelArt.fxb");
			Main.QueueMainThreadAction(() => {
				try { _spritePixelFilter = new Effect(Main.instance.GraphicsDevice, code); }
				catch (Exception ex) { Mod.Logger.Warn("Lite sprite pixel filtering could not load. Using point sampling.", ex); }
			});
			NativeDamageNumbers.InstallPlayerText();
			On_Main.DrawProjectiles += DrawAfterProjectiles;
			// The stable matter callback and projectile wrappers both own this stage, without a late IL site.
			_hasFrontStage = true;
			IL_Main.DoDraw_WallsTilesNPCs += InsertRearParticles;
			IL_Main.DoDraw += InsertWorldEndParticles;
		}
	}

	public override void PostSetupContent()
	{
		if (!Main.dedServ)
			RenderInterpolation.Install();
	}

	public override void Unload()
	{
		if (Main.dedServ)
			Main.OnTickForThirdPartySoftwareOnly -= RetreatOnEmptyServer;
		else {
			RenderInterpolation.Uninstall();
			NativeDamageNumbers.UninstallPlayerText();
			On_Main.DrawProjectiles -= DrawAfterProjectiles;
			IL_Main.DoDraw_WallsTilesNPCs -= InsertRearParticles;
			IL_Main.DoDraw -= InsertWorldEndParticles;
			_hasRearStage = _hasFrontStage = _hasAfterSceneStage = _hasStainHeadStage = false;
			Main.QueueMainThreadAction(() => {
				_spritePixelFilter?.Dispose();
				_spritePixelFilter = null;
				SpritePixelFilter.ClearCache();
			});
		}
	}

	private void RetreatOnEmptyServer()
	{
		if (Netplay.HasClients) { _serverHadClients = true; return; }
		if (!_serverHadClients) return;
		// The dedicated server stops normal world ticks after the last connection closes.
		foreach (Player player in Main.ActivePlayers) return;
		_serverHadClients = false;
		TWorld.Instance?.RetreatAfterPartyWipe();
	}

	public override void OnWorldLoad()
	{
		if (!NoitaRuntime.Available)
			return;
		TWorld.Create();
		// Nearby peers can receive the eye on its first atlas column without first seeing the private dose.
		_ = NoitaRuntime.Texture1x(TripEyes.ImageFile);
		// The smooth Giga black and white cores are visible on their first draw.
		_ = NoitaRuntime.Texture1x("data/projectiles_gfx/black_hole_giga.png");
		_ = NoitaRuntime.Texture1x("data/projectiles_gfx/white_hole_giga.png");
	}

	public override void OnWorldUnload()
	{
		_serverHadClients = false;
		TWorld.Destroy();
		TeleportBehaviour.ClearWorld();
		WormAttractorBehaviour.ClearWorld();
		MaterialMap.ClearWorld();
		BodyRig.ClearWorld();
		Instruments.Played.Clear();
		NativeStatuses.Clear();
		LevitationBehaviour.ClearWorld();
	}

	public override void PostUpdateProjectiles()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) { OwnerCastRuntime.Tick(); return; }
		if (TWorld.Instance is not { } w)
			return;
		Watch.Restart();
		w.Tick();
		LevitationBehaviour.Tick(w);
		LastTickMs = Watch.Elapsed.TotalMilliseconds;
	}

	// Rear Noita effects are above the backdrop/walls but below world entities and solid tiles.
	private void InsertRearParticles(ILContext il)
	{
		_hasRearStage = false;
		var sites = il.Body.Instructions.Where(i => i.MatchCall<Main>("DoDraw_WallsAndBlacks")).ToArray();
		if (sites.Length != 1) {
			Mod.Logger.Warn("Lite could not locate the wall boundary. Rear entity sprites use the regular entity layer; sprite particles use the regular world layer.");
			return;
		}
		new ILCursor(il).Goto(sites[0], MoveType.After).EmitDelegate<Action>(DrawRearParticles);
		_hasRearStage = true;
	}

	// Head stains follow dust; emissive particles follow the scene filters and precede the HUD.
	private void InsertWorldEndParticles(ILContext il)
	{
		_hasAfterSceneStage = _hasStainHeadStage = false;
		var dust = il.Body.Instructions.Where(i =>
			i.Operand is MethodReference { Name: "DrawDust", DeclaringType.Name: nameof(Main) }).ToArray();
		var afterScene = il.Body.Instructions.Where(i => i.MatchLdcI4(36) &&
			i.Next?.Operand is MethodReference { Name: "DetailedDrawTime" }).ToArray();

		// The dust batch has ended and the host's water and full-screen obstruction still draw above these glyphs.
		if (dust.Length == 1) {
			new ILCursor(il).Goto(dust[0], MoveType.After).EmitDelegate<Action>(StainHeadRenderer.Flush);
			_hasStainHeadStage = true;
		}
		else
			Mod.Logger.Warn("Lite head stains will use sprite rows because the dust draw site changed.");

		if (afterScene.Length == 1) {
			new ILCursor(il).Goto(afterScene[0].Next, MoveType.After).EmitDelegate<Action>(DrawAfterSceneParticles);
			_hasAfterSceneStage = true;
		}
		else
			Mod.Logger.Warn("Lite emissive sprite particles will use the regular world layer because the interface boundary changed.");
	}

	internal static SpriteParticleLayer DrawStage(SpriteParticleLayer layer) => layer switch {
		SpriteParticleLayer.Rear when _hasRearStage => layer,
		SpriteParticleLayer.Front when _hasFrontStage => layer,
		SpriteParticleLayer.AfterScene when _hasAfterSceneStage => layer,
		_ => SpriteParticleLayer.Legacy
	};

	private void DrawRearParticles()
	{
		ScenePostEffects.DrawGridRearAtWallBoundary();
		ProjectileGroundSprites.Draw(Main.spriteBatch);
		// The host's existing world batch can take the point quads before the sprite particle batch switches effects.
		Particles local = DrawWorld?.Particles;
		Particles remote = Main.netMode == NetmodeID.MultiplayerClient ? CosmeticReplica.ClientParticles : null;
		if (local?.HasRear == true)
			local.DrawRear(Main.spriteBatch);
		if (remote?.HasRear == true)
			remote.DrawRear(Main.spriteBatch);
		DrawParticleLayer(SpriteParticleLayer.Rear);
	}
	// Matter has ended its batches, before the ordinary world sprites. The projectile wrappers are a
	// fallback for draws without matter; their nesting order cannot submit the queue a second time.
	internal static void FlushFrontParticles()
	{
		var owner = ModContent.GetInstance<EntitySystem>();
		if (owner._frontParticleSerial == ScenePostEffects.DrawSerial) return;
		owner._frontParticleSerial = ScenePostEffects.DrawSerial;
		owner.DrawParticleLayer(SpriteParticleLayer.Front);
	}
	private void DrawAfterSceneParticles() => LateSceneRenderer.DrawFallback();

	private void DrawParticleLayer(SpriteParticleLayer layer)
	{
		Effects local = DrawWorld?.Effects;
		Effects remote = Main.netMode == NetmodeID.MultiplayerClient ? CosmeticReplica.ClientEffects : null;
		bool drawLocal = local?.HasLayer(layer) == true, drawRemote = remote?.HasLayer(layer) == true;
		if (!drawLocal && !drawRemote)
			return;

		SpriteBatch batch = Main.spriteBatch;
		bool resumeWorldBatch = layer == SpriteParticleLayer.Rear;
		if (resumeWorldBatch)
			batch.End();
		try {
			var transform = resumeWorldBatch ? Main.Transform : Main.GameViewMatrix.TransformationMatrix;
			if (_spritePixelFilter != null)
				SpritePixelFilter.SetTransform(_spritePixelFilter, transform, batch.GraphicsDevice.Viewport);
			var coverage = _spritePixelFilter != null && layer != SpriteParticleLayer.AfterScene
				? ScenePostEffects.RecordSpriteCoverage(layer, _spritePixelFilter, transform) : null;
			bool deferColor = coverage != null && layer == SpriteParticleLayer.Front;
			batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
				DepthStencilState.None, Main.Rasterizer, _spritePixelFilter, transform);
			try {
				if (drawLocal)
					local.DrawLayer(batch, layer, pixelFilter: _spritePixelFilter != null, coverage, deferColor);
				if (drawRemote)
					remote.DrawLayer(batch, layer, pixelFilter: _spritePixelFilter != null, coverage, deferColor);
			}
			finally { batch.End(); }
		}
		finally {
			if (resumeWorldBatch)
				batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, Main.DefaultSamplerState,
					DepthStencilState.None, Main.Rasterizer, null, Main.Transform);
		}
	}

	private void DrawAfterProjectiles(On_Main.orig_DrawProjectiles orig, Main self)
	{
		FlushFrontParticles();
		orig(self);
		if (DrawWorld is not { } w)
			return;
		if (HasGridRearStage && _gridRearSerial != ScenePostEffects.DrawSerial)
			ScenePostEffects.ReportLateGridRear();
		SpriteBatch sb = Main.spriteBatch;
		Watch.Restart();
		var transform = Main.GameViewMatrix.TransformationMatrix;
		if (_spritePixelFilter != null)
			SpritePixelFilter.SetTransform(_spritePixelFilter, transform, sb.GraphicsDevice.Viewport);
		for (int pass = 0; pass < 2; pass++) {
			bool additive = pass == 1;
			if (additive && w.Particles.Fire.Count == 0 && !w.Particles.HasAdditiveWork(HasGridRearStage) && w.Effects.Count == 0)
				continue;
			sb.Begin(SpriteSortMode.Deferred, additive ? SpriteRenderer.ParticleAdditiveBlend : BlendState.AlphaBlend, SamplerState.PointClamp,
				DepthStencilState.None, Main.Rasterizer, additive ? null : _spritePixelFilter, transform);
			try {
				if (!additive && !HasGridRearStage) ProjectileGroundSprites.Draw(sb);
				w.Particles.Draw(sb, additive);
				if (additive) {
					sb.End();
					sb.Begin(SpriteSortMode.Deferred, SpriteRenderer.AdditiveBlend, SamplerState.PointClamp,
						DepthStencilState.None, Main.Rasterizer, _spritePixelFilter, transform);
				}
				w.Effects.Draw(sb, additive);
			}
			finally {
				sb.End();
			}
		}
		if (_frontDrawSerial != ScenePostEffects.DrawSerial) {
			_frontDrawSerial = ScenePostEffects.DrawSerial;
			DrawEntities(w, gridRear: false);
		}
		LastDrawMs = Watch.Elapsed.TotalMilliseconds +
			(_gridRearSerial == ScenePostEffects.DrawSerial ? _gridRearSubmitMs : 0);
	}

	internal void DrawGridRear()
	{
		if (!HasGridRearStage) return;
		if (!ScenePostEffects.IsGridRearStage) {
			ScenePostEffects.ReportLateGridRear();
			return;
		}
		if (_gridRearSerial == ScenePostEffects.DrawSerial) return;
		_gridRearSerial = ScenePostEffects.DrawSerial;
		_gridRearSubmitMs = 0;
		if (DrawWorld is { } world) {
			long started = System.Diagnostics.Stopwatch.GetTimestamp();
			try { DrawEntities(world, gridRear: true); }
			finally { _gridRearSubmitMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
		}
		LastDrawMs = _gridRearSubmitMs;
	}

	private static bool BehindGrid(IEntityDrawable drawable) =>
		HasGridRearStage && drawable is SpriteBehaviour sprite && sprite.Depth > 0 && !sprite.IsFogOfWarHole;

	private const byte RenderMaskComputed = 1;
	private const byte RenderMaskFront = 2;
	private const byte RenderMaskRear = 4;
	private const byte RenderMaskLight = 8;

	private static byte ComputeRenderMask(NoitaEntity entity)
	{
		byte mask = RenderMaskComputed;
		var comps = entity.Components;
		for (int i = 0; i < comps.Count; i++) {
			NoitaComponent component = comps[i];
			if (component is SpriteBehaviour sprite) {
				if (!sprite.VisibleForRenderMask) continue;
				if (sprite.HasDirectFieldBagAccess)
					mask |= RenderMaskFront | RenderMaskRear;
				else if (BehindGrid(sprite))
					mask |= RenderMaskRear;
				else
					mask |= RenderMaskFront;
			}
			else if (component is LightBehaviour light) {
				if (light.HasActiveLightForRenderMask)
					mask |= RenderMaskLight;
			}
			else if (component is IEntityDrawable) {
				mask |= RenderMaskFront;
			}
		}
		entity.RenderMask = mask;
		return mask;
	}

	internal static SpellWorld DrawWorld => (SpellWorld)TWorld.Instance ?? OwnerCastRuntime.World;
	internal static bool HasLocalColour(SpellWorld world, NoitaEntity entity) => entity.Alive &&
		(world is not OwnerSpellWorld owner || !owner.UsesFormalLevitationColour(entity));

	private void DrawEntities(SpellWorld w, bool gridRear)
	{
		if (gridRear && !HasGridRearStage)
			return;
		_drawables.Clear();
		bool capturesLights = ScenePostEffects.CapturesNativeLights;
		byte requiredMask = gridRear ? RenderMaskRear : (capturesLights ? (byte)(RenderMaskFront | RenderMaskLight) : RenderMaskFront);
		bool isOwnerWorld = w is OwnerSpellWorld;
		if (w.Live is List<NoitaEntity> liveList) {
			ReadOnlySpan<NoitaEntity> liveSpan = CollectionsMarshal.AsSpan(liveList);
			for (int i = 0; i < liveSpan.Length; i++) {
				NoitaEntity entity = liveSpan[i];
				if (!entity.Alive) continue;
				byte mask = entity.RenderMask;
				if ((mask & RenderMaskComputed) == 0) mask = ComputeRenderMask(entity);
				if ((mask & requiredMask) != 0)
					CollectEntityDrawables(w, entity, gridRear, isOwnerWorld);
			}
		}
		else {
			foreach (NoitaEntity entity in w.Live) {
				if (!entity.Alive) continue;
				byte mask = entity.RenderMask;
				if ((mask & RenderMaskComputed) == 0) mask = ComputeRenderMask(entity);
				if ((mask & requiredMask) != 0)
					CollectEntityDrawables(w, entity, gridRear, isOwnerWorld);
			}
		}
		if (!gridRear && w is OwnerSpellWorld privateWorld) privateWorld.Bodies.CollectImages(_drawables);
		if (_drawables.Count == 0)
			return;
		SpriteBatch sb = Main.spriteBatch;
		var transform = Main.GameViewMatrix.TransformationMatrix;
		if (_spritePixelFilter != null)
			SpritePixelFilter.SetTransform(_spritePixelFilter, transform, sb.GraphicsDevice.Viewport);
		_drawables.Sort(DrawOrder);
		bool drawing = false, currentAdditive = false;
		try {
			ReadOnlySpan<DrawableSubmission> drawables = CollectionsMarshal.AsSpan(_drawables);
			for (int i = 0; i < drawables.Length; i++) {
				ref readonly DrawableSubmission entry = ref drawables[i];
				bool additive = entry.Drawable.Glow;
				if (!drawing || additive != currentAdditive) {
					if (drawing) sb.End();
					sb.Begin(SpriteSortMode.Deferred, additive ? SpriteRenderer.AdditiveBlend : BlendState.AlphaBlend, SamplerState.PointClamp,
						DepthStencilState.None, Main.Rasterizer, _spritePixelFilter, transform);
					drawing = true;
					currentAdditive = additive;
				}
				entry.Drawable.Draw(ScreenTarget.For(sb, _spritePixelFilter != null, additive: additive, entityAlbedo: true, gridRear: gridRear), 1f);
				if (w.IsPrivateCast) {
					OwnerCastRuntime.Counters.EntityDraws++;
					OwnerCastReconciliation.Drawn(entry.Component.Entity);
				}
			}
		}
		finally {
			if (drawing) sb.End();
			_drawables.Clear();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void CollectEntityDrawables(SpellWorld w, NoitaEntity entity, bool gridRear, bool isOwnerWorld)
	{
		if (isOwnerWorld && !HasLocalColour(w, entity)) return;
		var comps = entity.Components;
		for (int i = 0; i < comps.Count; i++) {
			NoitaComponent component = comps[i];
			if (!component.Enabled || component is not IEntityDrawable drawable) continue;
			if (component is SpriteBehaviour sprite && (!sprite.VisibleCached || sprite.LateColour)) continue;
			if (component is LightBehaviour light && !light.ShinesForScreenDraw) continue;
			if (BehindGrid(drawable) == gridRear &&
				(w is not OwnerSpellWorld local || !local.Bodies.OwnsImage(component)))
				_drawables.Add(new(drawable.Depth, component.Id, component, drawable));
		}
	}
}
