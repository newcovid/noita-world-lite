using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using ReLogic.Content;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.Utilities;

namespace NoitaWorld.Content.Runtime;

/// <summary>SpriteComponent: Noita sprite (PNG or animated sprite XML) drawn at the entity transform.</summary>
public sealed partial class SpriteBehaviour() : NoitaComponent("SpriteComponent"), IOrdered, IEntityDrawable, IRefreshableSprite
{
	private const string ExplosionFogAperturePath = "data/entities/particles/particle_explosion/explosion_flare_fog_of_war_hole";
	private const string ExplosionFogAperture = ExplosionFogAperturePath + ".xml";
	private const string MediumExplosionFogAperture = ExplosionFogAperturePath + "_medium.xml";
	private const string SmallExplosionFogAperture = ExplosionFogAperturePath + "_small.xml";
	private const string SmallExplosionFlare = "data/entities/particles/particle_explosion/explosion_flare_small.xml";
	private const string MediumExplosionFlare = "data/entities/particles/particle_explosion/explosion_flare_medium.xml";
	private const string LargeExplosionFlare = "data/entities/particles/particle_explosion/explosion_flare.xml";
	internal const string LightFogSprite = "data/particles/fog_of_war_hole_128.xml";
	private const string WraithFogSprite = "data/particles/fog_of_war_hole.xml";
	private const string SunSeedFogSprite = "data/particles/explosion_flare.xml";
	public int Order => 70;
	public override bool UsesTerrainScope => false;
	public SpriteDef Def { get; private set; }
	private RectAnimation _anim;
	private string _animName;
	private int _frame;
	private float _timer;
	private bool _finished;
	private string _image;
	private int _animationPriority;
	private bool _restartAnimation;
	private bool _consumeQueuedDragonAnimation;
	private System.Numerics.Vector3 _frozenTint = System.Numerics.Vector3.One;
	private long _frozenTintFrame = long.MinValue;
	private Asset<Texture2D> _damageFlashMask;
	private bool _damageFlashSource;
	private Vector2 _authoredBlastScale = Vector2.One;
	internal SpriteResourceState ResourceState { get; } = new();
	private LateSpriteResources _lateResources;
	internal ulong LateChildId { get; private set; }
	internal bool HasLateColourOwnership { get; private set; }
	internal RectAnimation ResourceAnimation => _anim;
	private uint _fogFieldVersion = uint.MaxValue;
	private bool _cachedFogOfWarHole;
	internal bool IsFogOfWarHole
	{
		get {
			if (!HasDirectFieldBagAccess && _fogFieldVersion == FieldVersion)
				return _cachedFogOfWarHole;
			bool v = B("fog_of_war_hole");
			if (!HasDirectFieldBagAccess) {
				if (v != _cachedFogOfWarHole && Entity != null)
					Entity.RenderMask = 0;
				_cachedFogOfWarHole = v;
				_fogFieldVersion = FieldVersion;
			}
			return v;
		}
	}

	public override void Set(string field, object value)
	{
		base.Set(field, value);
		if (Entity != null && field is "fog_of_war_hole" or "z_index" or "visible" or "alpha" or "emissive" or "image_file")
			Entity.RenderMask = 0;
	}
	protected override void OnEnabledChanged(bool enabled)
	{
		if (Entity != null)
			Entity.RenderMask = 0;
	}
	internal LateSpriteFlashMode AuthorityFlashMode => HasRegisteredOwner && _damageFlashSource &&
		!Tags.Contains("ui") && !IsFogOfWarHole && NoitaRuntime.Image(Def.ImageFile) != null
		? LateSpriteFlashMode.SourceAlphaMask : LateSpriteFlashMode.None;
	protected override bool InitializeWhileDisabled => true;
	public float Depth { get; private set; } = 1f;
	internal bool LateColour => ResourceState.AfterScene && EntitySystem.HasAfterSceneStage && !IsFogOfWarHole;
	private uint _visFieldVersion = uint.MaxValue;
	private bool _cachedVisibleField = true;
	private float _cachedAlphaField = 1f;
	private void EnsureVisibilityFields()
	{
		if (!HasDirectFieldBagAccess && _visFieldVersion == FieldVersion)
			return;
		_cachedVisibleField = B("visible", true);
		_cachedAlphaField = F("alpha", 1f);
		if (!HasDirectFieldBagAccess)
			_visFieldVersion = FieldVersion;
	}
	internal bool CanDrawLateColour {
		get {
			if (!LateColour || !CanDrawResource)
				return false;
			EnsureVisibilityFields();
			return _cachedAlphaField > 0f && !Tags.Contains("ui");
		}
	}
	internal bool VisibleForRenderMask {
		get {
			if (!Enabled || Def == null)
				return false;
			if (HasDirectFieldBagAccess || _muzzleStamp != null)
				return true;
			EnsureVisibilityFields();
			return _cachedVisibleField && _cachedAlphaField > 0f && ResourceState.Initialized &&
				ResourceState.Ready && ResourceState.Visible && !LateColour;
		}
	}
	internal bool VisibleCached {
		get {
			if (!Enabled || Def == null || _muzzleStamp?.Hidden == true)
				return false;
			EnsureVisibilityFields();
			if (!_cachedVisibleField || _cachedAlphaField <= 0f)
				return false;
			if (!ResourceState.CanDraw(Enabled, World?.Frame ?? 0))
				return false;
			if (Entity is NpcProxy { Npc.active: false })
				return false;
			return !Tags.Contains("ui") && HasRegisteredOwner;
		}
	}
	private bool HasRegisteredOwner => ReferenceEquals(World?.GetComponent(Id), this);
	// Terraria deactivates a killed NPC before the next proxy cleanup.
	private bool CanDrawResource => _muzzleStamp?.Hidden != true && HasRegisteredOwner && Entity is not NpcProxy { Npc.active: false } &&
		Def != null && ResourceState.CanDraw(Enabled, World?.Frame ?? 0);
	public string AnimationName => _animName;
	public int AnimationFrame => _frame;
	internal void AdvanceMotionFrame(bool forward)
	{
		if (_anim is { FrameCount: > 1 } animation)
			_frame = (_frame + (forward ? 1 : animation.FrameCount - 1)) % animation.FrameCount;
	}

	internal int MotionWidth => _anim is { FrameWidth: > 0 } ? _anim.FrameWidth :
		Def?.ImageFile is { Length: > 0 } image ? Math.Max(1, NoitaRuntime.Image(image)?.Width ?? 1) : 1;
	public bool HasAnimation(string name) => Def?.Animations.ContainsKey(name) == true;
	private static readonly ConditionalWeakTable<SpriteDef, Dictionary<(RectAnimation Animation, int Frame, uint Color),
		(int X, int Y)?>> HotspotPixels = new();

	internal bool TryAnimatedHotspot(string name, out Vec2 offset)
	{
		offset = default;
		if (_anim is not { FrameWidth: > 0, FrameHeight: > 0 } animation ||
			Def?.HotspotsFile is not { Length: > 0 } file || !Def.Hotspots.TryGetValue(name, out uint color) ||
			(uint)_frame >= (uint)animation.FrameCount)
			return false;
		var pixels = HotspotPixels.GetOrCreateValue(Def);
		(int X, int Y)? point;
		lock (pixels) {
			var key = (animation, _frame, color);
			if (!pixels.TryGetValue(key, out point)) {
				point = NoitaRuntime.Image(file) is { } image ? WitchSprite.Find(image, animation.Frame(_frame), color) : null;
				pixels.Add(key, point);
			}
		}
		if (point is not { } pixel) return false;
		var origin = StainAnchor(animation);
		offset = new Vec2(pixel.X - origin.X, pixel.Y - origin.Y);
		return true;
	}

	private bool _presentMuzzleBirth;
	private CastStamp _muzzleStamp;
	private bool _muzzleSubmitted;
	private long? _muzzleLastPulseFrame;
	internal bool MuzzleBirthForwarded { get; private set; }
	internal void PresentMuzzleBirth()
	{
		if (_anim is { FrameCount: > 1 }) return;
		PrepareBirthImage();
		string image = S("image_file");
		if (World is SpellWorld world && B("kill_entity_after_finished") &&
			CosmeticReplica.IsMuzzle(image) && image.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
			_muzzleLastPulseFrame = (world.HeldShotFrame ?? world.Frame) + 4;
		else
			_presentMuzzleBirth = true;
		if ((!World.IsPrivateCast && Main.netMode != NetmodeID.Server) || !CanDrawResource || B("fog_of_war_hole") || Tags.Contains("ui")) return;
		var (position, scale, rotation) = SpritePose();
		if (scale.X <= 0 || scale.Y <= 0) return;
		if (!CosmeticReplica.IsMuzzle(Def.File)) return;
		_muzzleStamp = CastPredictionBridge.Birth(CastEventSite.Decoration);
		if (World.IsPrivateCast) return;
		Vector2 defaultAnchor = _anim is { HasOffset: true } ? new(_anim.OffsetX, _anim.OffsetY) : new(Def.OffsetX, Def.OffsetY);
		position += ((defaultAnchor - StainAnchor(_anim)) * scale * NoitaScale.Px).RotatedBy(rotation);
		var layer = ResourceState.AfterScene ? SpriteParticleLayer.AfterScene : SpriteParticleLayer.Legacy;
		MuzzleBirthForwarded = CosmeticReplica.RecordMuzzleBirth(Def.File, _anim?.Name, position, rotation, scale,
			Color.White * F("alpha", 1), IsAdditive, layer, _muzzleStamp);
		if (MuzzleBirthForwarded) ReleaseLateResource();
	}
	public bool PlayAnimation(string name, int priority = 3)
	{
		if (!HasAnimation(name) || !_finished && _animationPriority > priority) return false;
		if (_animName == name && !_finished) return true;
		_animationPriority = priority;
		Set("rect_animation", name); _restartAnimation = true;
		return true;
	}
	public void StopAnimation(string name)
	{
		if (_animName != name) return;
		_animationPriority = 0;
	}

	public override void OnAdded()
	{
		Reload();
		// A powder reaction can load its first visible child from the wrapper's initialization script.
		if (Entity.First<ProjectileBehaviour>() != null || Cells.MatterSystem.SpawningReactionEntity && CanDrawResource)
			PrepareBirthImage();
		bool explosionFlare = Entity.FilePath is SmallExplosionFlare or MediumExplosionFlare or LargeExplosionFlare;
		// Detached explosion masks and additive flares keep the authored display scale.
		if (Entity.Parent == null &&
			(explosionFlare || B("fog_of_war_hole") &&
				Entity.FilePath is (ExplosionFogAperture or MediumExplosionFogAperture or SmallExplosionFogAperture)) &&
			NoitaRuntime.Factory?.Xml.Load(Entity.FilePath) is { } aperture)
			_authoredBlastScale = new(aperture.ScaleX, aperture.ScaleY);
		if (explosionFlare) PrepareBirthImage();
		// A detached effect that ends with its first animation can replay from its creation pose.
		if (Main.netMode == NetmodeID.Server && Enabled && B("visible", true) && !Tags.Contains("ui") &&
			B("fog_of_war_hole") && B("kill_entity_after_finished") && S("next_rect_animation").Length == 0 &&
			F("offset_x") == 0f && F("offset_y") == 0f && Entity.Parent == null &&
			Entity.First<VelocityBehaviour>() == null && Entity.First<ProjectileBehaviour>() == null &&
			Entity.First<LifetimeBehaviour>() == null) {
			var (position, scale, rotation) = SpritePose();
			FogApertureReplica.Record(Def, _anim, position, rotation, scale, F("alpha", 1f));
		}
	}

	private void PrepareBirthImage()
	{
		// Birth sprites must be ready for the current draw. Repeated births use the same loaded asset.
		if (!Main.dedServ && Def?.ImageFile is { Length: > 0 } image &&
			NoitaRuntime.Texture1x(image) is { IsLoaded: false } loading)
			loading.Wait?.Invoke();
	}

	public void RefreshSprite()
	{
		Reload(explicitRefresh: true);
	}

	internal void ReleaseLateResource()
	{
		_lateResources?.Remove(LateChildId);
		LateChildId = 0;
		_lateResources = null;
	}

	private void Reload(bool explicitRefresh = false)
	{
		ReleaseLateResource();
		// Removed components can remain in this update's snapshot. Registry identity owns resource admission;
		// a live Refresh only releases its current node and keeps that identity.
		if (!HasRegisteredOwner) return;
		_image = S("image_file");
		Def = SpriteDef.Load(NoitaRuntime.Vfs, _image);
		if (!Main.dedServ && B("fog_of_war_hole") && Def?.ImageFile is { Length: > 0 } mask)
			_ = NoitaRuntime.Texture1x(mask);
		_damageFlashSource = !B("fog_of_war_hole") && Def?.ImageFile is { Length: > 0 } &&
			Entity.First("DamageModelComponent", includeDisabled: true) != null;
		_damageFlashMask = Main.netMode == NetmodeID.SinglePlayer && _damageFlashSource
			? SpriteDamageFlash.PrepareMask(Def.ImageFile) : null;
		SetAnim(S("rect_animation"));
		float nextDepth = EntityDrawOrder.Depth(F("z_index", 1f));
		if (nextDepth != Depth) {
			Depth = nextDepth;
			if (Entity != null) Entity.RenderMask = 0;
		}
		if (!ResourceState.Initialized)
			ResourceState.Create(Enabled, B("visible", true), B("emissive"));
		else
			ResourceState.Rebuild(B("emissive"), World?.Frame ?? 0, explicitRefresh);
		HasLateColourOwnership |= ResourceState.AfterScene && !B("fog_of_war_hole") && !Tags.Contains("ui");
		// A missing picture has no successful render resource. Publish only after preparation has completed.
		if (Def != null && ResourceState.AfterScene && World is SpellWorld world) {
			_lateResources = world.LateSprites;
			LateChildId = _lateResources.Insert(this, Depth);
		}
		if (Entity != null)
			Entity.RenderMask = 0;
	}

	private void SetAnim(string name)
	{
		_animName = name;
		_anim = Def?.Get(name);
		_frame = 0;
		_timer = 0;
		_finished = false;
		_frameSoundPending = true;
	}

	internal void SetDragonMouthAnimation(string name)
	{
		_consumeQueuedDragonAnimation = true;
		Set("rect_animation", name);
	}

	/// <summary>Authority colour sampling is independent of renderer availability; fog keeps its dedicated consumer.</summary>
	internal bool TryCaptureColour(PartRecorder recorder)
	{
		if (MuzzleBirthForwarded || !HasLateColourOwnership || !HasRegisteredOwner || Entity is not { Alive: true }) return false;
		recorder.Parts.Clear();
		recorder.StainParts.Clear();
		recorder.Glow = IsAdditive;
		if (!B("fog_of_war_hole") && !Tags.Contains("ui")) Draw(recorder, 1f, authorityCapture: true);
		return true;
	}

	internal (Vector2 Position, Rectangle Source, Vector2 Origin, Vector2 Scale) AuthorityGeometry()
	{
		var (position, scale, _) = SpritePose();
		if (scale.Y < 0) scale.Y = -scale.Y;
		float ox = F("offset_x"), oy = F("offset_y");
		bool own = ox != 0 || oy != 0;
		if (!ColourGeometry(scale, false, own ? ox : float.NaN, own ? oy : float.NaN,
			out var source, out var origin, out var worldScale, out _))
			throw new System.IO.InvalidDataException("late sprite missing colour geometry");
		return (position, source, origin, worldScale);
	}

	// The same remote geometry as SpriteRenderer, without requesting a GPU asset on a listen server or in a capture.
	private bool RecordColour(PartRecorder recorder, Vector2 position, float rotation, Vector2 scale,
		Color tint, bool lit, bool flip, float offsetX, float offsetY, bool smooth)
	{
		if (!ColourGeometry(scale, flip, offsetX, offsetY, out var source, out var origin, out var worldScale, out var effects)) return false;
		if (smooth) recorder.SmoothSprite(Def.ImageFile, null, source, position, rotation, origin, worldScale, effects, tint, lit);
		else recorder.DefaultSprite(Def.ImageFile, null, source, position, rotation, origin, worldScale, effects, tint, lit);
		return true;
	}

	private bool ColourGeometry(Vector2 scale, bool flip, float offsetX, float offsetY,
		out Rectangle source, out Vector2 origin, out Vector2 worldScale, out SpriteEffects effects)
	{
		source = default; origin = worldScale = default; effects = default;
		float ox = float.IsNaN(offsetX) ? Def.OffsetX : offsetX, oy = float.IsNaN(offsetY) ? Def.OffsetY : offsetY;
		if (_anim is { FrameWidth: > 0, FrameHeight: > 0 }) {
			var (x, y, w, h) = _anim.Frame(Math.Clamp(_frame, 0, _anim.FrameCount - 1));
			source = new(x, y, w, h);
			if (_anim.HasOffset) { ox = _anim.OffsetX; oy = _anim.OffsetY; }
		}
		else if (NoitaRuntime.Image(Def.ImageFile) is { } image)
			source = new(0, 0, image.Width, image.Height);
		else return false;
		effects = flip ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
		if (scale.X < 0) { scale.X = -scale.X; effects ^= SpriteEffects.FlipHorizontally; ox = source.Width - ox; }
		origin = new(ox, oy); worldScale = scale * NoitaScale.Px;
		return true;
	}

	public override void Update()
	{
		int previousFrame = _frame;
		UpdateSprite();
		PublishFrameSound(previousFrame);
		bool wasReady = ResourceState.Ready;
		bool wasVisible = ResourceState.Visible;
		EnsureVisibilityFields();
		ResourceState.Updated(_cachedVisibleField);
		if (Entity != null && (!wasReady || wasVisible != _cachedVisibleField))
			Entity.RenderMask = 0;
	}

	private uint _spriteControlFieldVersion = uint.MaxValue;
	private string _cachedFieldImageFile = "";
	private string _cachedFieldRectAnim = "";
	private bool _cachedKillAfterFinished;
	private void EnsureSpriteControlFields()
	{
		if (!HasDirectFieldBagAccess && _spriteControlFieldVersion == FieldVersion)
			return;
		_cachedFieldImageFile = S("image_file");
		_cachedFieldRectAnim = S("rect_animation");
		_cachedKillAfterFinished = B("kill_entity_after_finished");
		if (!HasDirectFieldBagAccess)
			_spriteControlFieldVersion = FieldVersion;
	}

	private void UpdateSprite()
	{
		EnsureSpriteControlFields();
		if (_cachedFieldImageFile != _image) {
			Reload();
			EnsureSpriteControlFields();
		}
		string rectAnim = _cachedFieldRectAnim;
		if ((_restartAnimation || rectAnim != _animName) && rectAnim.Length > 0) {
			// The native pass publishes the new animation with a zero-step update. Its clock advances next frame.
			SetAnim(rectAnim);
			_restartAnimation = false;
			return;
		}
		if (_finished)
			return;
		bool creatureAction = _animationPriority > 0 && Entity.First("SpriteAnimatorComponent") != null;
		if (_anim == null || _anim.FrameCount <= 1 && (_anim.Loop || !creatureAction)) {
			if (_cachedKillAfterFinished) {
				if (_muzzleLastPulseFrame is { } finalPulse && World is SpellWorld world) {
					// The static muzzle is marked for removal on its fifth update, before its emitter slots finish the frame.
					if (world.Frame >= finalPulse) world.RequestLuaRemoval(Entity);
					return;
				}
				// Item use can spawn a muzzle before the world update. Let its birth reach the draw and replica capture.
				if (_presentMuzzleBirth) {
					_presentMuzzleBirth = false;
					return;
				}
				_timer += NoitaScale.Dt;
				if (_timer >= Math.Max(NoitaScale.Dt, _anim?.FrameWait ?? 0)) {
					_finished = true;
					_animationPriority = 0;
					World.Kill(Entity);
				}
			}
			return;
		}
		_timer += NoitaScale.EntityDelta;
		float wait = Math.Max(NoitaScale.EntityDelta, _anim.FrameWait);
		// The stock treble eye draws its boundary sample before advancing its atlas column.
		bool strictFrameWait = Entity.FilePath == TripEyes.EntityFile;
		while (_timer > wait || !strictFrameWait && _timer == wait) {
			_timer -= wait;
			_frame++;
			if (_frame >= _anim.FrameCount) {
				if (_anim.Loop) {
					_frame = 0;
				}
				else {
					_frame = _anim.FrameCount - 1;
					_finished = true;
					_animationPriority = 0;
					bool queued = _anim.NextAnimation.Length == 0;
					string next = queued ? S("next_rect_animation") : _anim.NextAnimation;
					bool consumeQueued = _consumeQueuedDragonAnimation && queued && next.Length > 0;
					// The creature animator releases a finished action before its next request.
					if (next.Length == 0 && creatureAction && !B("kill_entity_after_finished")) next = Def.DefaultAnimation;
					if (next.Length > 0 && next != _animName && Def.Animations.ContainsKey(next)) {
						Set("rect_animation", next);
						SetAnim(next);
						if (consumeQueued)
							Set("next_rect_animation", string.Empty);
					}
					else if (B("kill_entity_after_finished"))
						World.Kill(Entity);
					break;
				}
			}
		}
	}

	public bool IsAdditive => B("additive") || (Def?.Additive ?? false);
	public bool Glow => IsAdditive;

	/// <summary>Where a host places this sprite instead of at the entity (worm segments), in world pixels.</summary>
	public Vector2? DrawAt { get; set; }

	public float? DrawRotation { get; set; }
	public Vector2 DrawScale { get; set; } = Vector2.One;
	/// <summary>An IK sprite matrix already measures its segment in world pixels.</summary>
	public Vector2? AbsoluteDrawScale { get; set; }
	public ulong LastDrawFrame { get; private set; } = ulong.MaxValue;
	public Color LastDrawColor { get; private set; }

	private (Vector2 Position, Vector2 Scale, float Rotation) SpritePose(bool interpolate = false, float alpha = 1f)
	{
		Vector2 pos;
		if (DrawAt is { } drawAt)
			pos = drawAt;
		else if (interpolate)
			pos = NoitaScale.ToWorld(MathHelper.Lerp(Entity.PrevX, Entity.X, alpha), MathHelper.Lerp(Entity.PrevY, Entity.Y, alpha));
		else
			pos = NoitaScale.ToWorld(Entity);
		float sx = (AbsoluteDrawScale?.X ?? Entity.ScaleX * DrawScale.X) * _authoredBlastScale.X;
		float sy = (AbsoluteDrawScale?.Y ?? Entity.ScaleY * DrawScale.Y) * _authoredBlastScale.Y;
		if (B("has_special_scale")) {
			sx *= F("special_scale_x", 1);
			sy *= F("special_scale_y", 1);
		}
		float rot;
		if (DrawRotation is { } drawRot)
			rot = drawRot;
		else if (B("update_transform_rotation", true))
			rot = interpolate ? Entity.PrevRotation + MathHelper.WrapAngle(Entity.Rotation - Entity.PrevRotation) * alpha : Entity.Rotation;
		else
			rot = 0f;
		if (Entity.First<ProjectileBehaviour>() is { } pb && pb.B("velocity_sets_y_flip") && MathF.Cos(rot) < 0)
			sy = -sy;
		return (pos, new Vector2(sx, sy), rot);
	}

	internal Vector2 StainAnchor(RectAnimation animation)
	{
		if (animation is { HasOffset: true })
			return new(animation.OffsetX, animation.OffsetY);
		Vector2 offset = new(F("offset_x"), F("offset_y"));
		return offset != Vector2.Zero ? offset : new(Def.OffsetX, Def.OffsetY);
	}

	internal (Vector2 Position, Vector2 Scale, float Rotation, Vector2 Anchor) StainContactPose()
	{
		var (position, scale, rotation) = SpritePose();
		return (position / NoitaScale.Px, scale, rotation, StainAnchor(_anim));
	}

	internal CellGroundSprite GroundAppearance()
	{
		if (!Enabled || !HasRegisteredOwner || Def == null || !ResourceState.Initialized || Tags.Contains("ui") || B("fog_of_war_hole"))
			return null;
		Def.Animations.TryGetValue("on_ground", out var resting);
		var animation = resting ?? _anim;
		Vector2 anchor = StainAnchor(animation);
		float alpha = B("visible", true) ? Math.Clamp(F("alpha", 1), 0, 1) : 0;
		return new(Def.File, animation?.Name ?? "", resting != null ? 0 : _frame,
			Entity.Rotation, new(Entity.ScaleX, Entity.ScaleY), new(anchor.X, anchor.Y), alpha,
			!(ResourceState.AfterScene || Def.Emissive || IsAdditive), IsAdditive,
			new(Entity.X - (int)Entity.X, Entity.Y - (int)Entity.Y));
	}

	/// <summary>Read artwork and the actual limb pose without rendering damage flashes, light or screen effects into meat.</summary>
	internal bool TryRagdoll(out Core.Physics.SpriteRagdoll.Pixels pixels, out Vector2 position, out float rotation)
	{
		pixels = default; position = default; rotation = 0;
		if (!Enabled || Def == null || !B("visible", true) || F("alpha", 1) <= 0 || B("never_ragdollify_on_death") ||
			IsAdditive || B("emissive") || Def.Emissive) return false;
		var pose = StainContactPose();
		if (!Core.Physics.SpriteRagdoll.TryMake(NoitaRuntime.Image(Def.ImageFile), _anim, _frame,
			new(pose.Anchor.X, pose.Anchor.Y), new(pose.Scale.X, pose.Scale.Y), out pixels)) return false;
		position = pose.Position; rotation = pose.Rotation;
		return true;
	}

	public void Draw(IDrawTarget target, float intensity) => Draw(target, intensity, authorityCapture: false);

	internal void UpdateFrozenTint(bool ending)
	{
		long frame = World.Frame;
		if (_frozenTintFrame < frame - 1) _frozenTint = System.Numerics.Vector3.One;
		_frozenTint = FrozenSpriteTint.Advance(_frozenTint, ending);
		_frozenTintFrame = frame;
	}

	// SpriteRenderer reflects the active wand's grip together with the image.
	private bool IsHeldCreatureWand() => Entity.Parent != null && Entity.Root is CreatureProxy owner &&
		owner.First("Inventory2Component")?.I("mActualActiveItem") == Entity.Id &&
		Entity.First("AbilityComponent", includeDisabled: true)?.B("use_gun_script") == true;

	private void Draw(IDrawTarget target, float intensity, bool authorityCapture)
	{
		if (!CanDrawResource)
			return;
		EnsureVisibilityFields();
		float alpha = _cachedAlphaField;
		if (alpha <= 0 || Tags.Contains("ui"))
			return;
		bool fog = B("fog_of_war_hole");
		float interpAlpha = 1f;
		bool interpolate = DrawAt == null && !authorityCapture && target is not PartRecorder &&
			Entity is not (PlayerProxy or NpcProxy or ProjectileProxy) && Entity.HasPrevPose &&
			Rendering.RenderInterpolation.IsActiveAndAlpha(out interpAlpha);
		var (pos, scale, rot) = interpolate ? SpritePose(interpolate: true, interpAlpha) : SpritePose();
		PlayerProxy torchHolder = fog && PassivePlayer.IsTorchAperture(Entity.FilePath, _image) ? Entity.Root as PlayerProxy : null;
		if (torchHolder != null) {
			// The card's inherited offset is from the held wand transform in Noita.
			float aim = HeldWandLayer.AimAngle(torchHolder.Player);
			var inherited = Entity.First<InheritTransformBehaviour>();
			Vector2 offset = new(inherited?.OF("Transform", "position.x") ?? 0f, inherited?.OF("Transform", "position.y") ?? 0f);
			pos = HeldWandLayer.GripWorld(torchHolder.Player, aim) + (offset * NoitaScale.Px).RotatedBy(aim);
			rot = aim;
			if (MathF.Cos(aim) < 0f) {
				// Reverse the sprite around the grip while keeping its asymmetric anchor.
				scale.X = -scale.X;
				rot += MathF.PI;
			}
		}
		bool emissive = ResourceState.AfterScene || Def.Emissive || IsAdditive;
		Color tint = _frozenTintFrame == World.Frame ? new Color(_frozenTint.X, _frozenTint.Y, _frozenTint.Z) : Color.White;
		Color c = tint * alpha * intensity;
		Color baseTint = c;
		float ox = F("offset_x"), oy = F("offset_y");
		bool useOwnOffset = ox != 0 || oy != 0;
		bool flip = false;
		if (scale.Y < 0 && (fog || emissive || HasLateColourOwnership ||
			!IsHeldCreatureWand() && !AdvancedFishBehaviour.IsMainSprite(this))) {
			scale.Y = -scale.Y;
			rot += MathF.PI;
			flip = true;
		}
		float offsetX = useOwnOffset ? ox : float.NaN, offsetY = useOwnOffset ? oy : float.NaN;
		if (fog) {
			bool projectileFog = _image == LightFogSprite && Entity.Parent == null && Entity.First<ProjectileBehaviour>() != null;
			bool groundSunSeed = _image == SunSeedFogSprite && Entity.Parent == null &&
				Entity.FilePath == "data/entities/items/pickup/sun/sunseed.xml" && Entity.First<ProjectileBehaviour>() != null;
			bool projectileLook = projectileFog || groundSunSeed;
			// Held torches and the ground Sun Seed keep their original first atlas frame.
			int frame = torchHolder != null || groundSunSeed ? 0 : _frame;
			if (!target.Remote)
				Rendering.NoitaLocalLights.SubmitFogAperture(Def, _anim, frame, pos, rot, scale, c, flip, offsetX, offsetY, alpha * intensity);
			else if (target is PartRecorder fogRecorder && (projectileLook || torchHolder != null || IsWraithFogAperture))
				fogRecorder.FogAperture(projectileLook ? EntityLook.Projectile : EntityLook.Thing,
					Def, _anim, frame, pos, rot, scale, c, flip, offsetX, offsetY);
			return;
		}
		Texture2D flashTexture = null;
		SpriteBehaviour stainSource = null;
		bool invisible = false;
		bool lit = !emissive;
		if (!target.Remote && _damageFlashMask is { IsLoaded: true } flashMask && SpriteDamageFlash.TryGet(Entity, out Color flashColor)) {
			flashTexture = flashMask.Value;
			c = flashColor;
			lit = false;
		}
		else if (!IsAdditive && Entity is NpcProxy proxy && (target.Remote
			? Main.netMode == NetmodeID.Server && proxy.Npc.ModNPC is (global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature)
			: Main.netMode == NetmodeID.SinglePlayer)) {
			invisible = proxy.Npc.GetGlobalNPC<NoitaEffectsNPC>().IsSpriteInvisible(proxy);
			bool segmented = EntitySpriteStain.WormEntity(proxy.FilePath) != WormStainFamily.None;
			if (!emissive && proxy is CreatureProxy && (segmented || !DrawAt.HasValue && !DrawRotation.HasValue) && !B("has_special_scale"))
				stainSource = this;
			if (invisible && (target.Remote || (segmented ? !Cells.Stains.RenderSegmentStains(this).Visible : !Cells.Stains.HasStainedPixels(proxy)))) {
				// The clean part of sprite_invisible leaves one eighth of the sprite's original coverage.
				c = InvisibleTint(c);
			}
		}
		var recorder = target as PartRecorder;
		int index = recorder?.Parts.Count ?? 0;
		bool smooth = B("smooth_filtering") && flashTexture == null && stainSource == null && !invisible;
		bool muzzle = !target.Remote && _muzzleStamp != null && !_muzzleSubmitted && World.IsPrivateCast;
		Texture2D texture = flashTexture;
		if (muzzle) {
			// This still image can expire after one draw. Only claim its receipt once the texture can be submitted.
			if (texture == null && NoitaRuntime.Texture1x(Def.ImageFile) is { IsLoaded: true } asset) texture = asset.Value;
			if (texture == null || !CastPredictionBridge.Local(_muzzleStamp)) return;
		}
		if (authorityCapture && recorder != null ? RecordColour(recorder, pos, rot, scale, c, lit, flip, offsetX, offsetY, smooth) :
			SpriteRenderer.DrawSprite(target, Def, _anim, _frame, pos, rot, scale, c, lit, flip, offsetX, offsetY, texture,
			pixelFilter: !smooth, stainSource, invisible, smoothFilter: smooth,
			nativeCoverage: !ResourceState.AfterScene && Entity.FilePath == TripEyes.EntityFile && IsAdditive)) {
			if (!target.Remote) {
				_muzzleSubmitted |= muzzle;
				LastDrawFrame = Main.GameUpdateCount;
				LastDrawColor = ScreenTarget.Light(c, pos, lit);
			}
			else if (recorder != null && recorder.Parts.Count == index + 1 && recorder.Parts[index].CanShowStains &&
				stainSource != null && Entity is CreatureProxy creature)
				RecordStainPart(recorder, index, creature, baseTint.PackedValue, invisible);
		}
	}

	private void RecordStainPart(PartRecorder recorder, int index, CreatureProxy creature, uint tint, bool invisible)
	{
		if (EntitySpriteStain.WormEntity(creature.FilePath) != WormStainFamily.None) {
			var (pixels, layout, visible) = Cells.Stains.RenderSegmentStains(this);
			if (visible && recorder.StainParts.Count < EntitySpriteStain.MaxBindings && EntitySpriteStain.WormCrop(recorder.Parts[index]))
				recorder.StainParts.Add((index, tint, invisible, layout, pixels));
		}
		else if (Cells.Stains.RenderStains(creature).Pixels is { } pixels && EntitySpriteStain.Supports(pixels) &&
			SpriteStainRenderer.TryLayout(this, creature, out SpriteStainLayout layout) && layout.IsSendable)
			recorder.StainParts.Add((index, tint, invisible, layout, pixels));
	}

	private bool IsWraithFogAperture => _image == WraithFogSprite && Entity is CreatureProxy {
		Parent: null,
		FilePath: "data/entities/animals/wraith_glowing.xml" or "data/entities/animals/wraith_storm.xml"
	};

	internal static Color InvisibleTint(Color tint) =>
		new((tint.R + 4) / 8, (tint.G + 4) / 8, (tint.B + 4) / 8, (tint.A + 4) / 8);

}

/// <summary>
/// ParticleEmitterComponent: material particles (trails, sparks, clouds). With image_animation_file the particles
/// come from the image instead of one point: a pixel's green value is the animation time (0–255) it emits at, its
/// red value the chance (red / 255), and a black pixel never emits; pixels sit at their offset from the image
/// centre. The animation advances image_animation_speed time units per scheduled emission from
/// image_animation_phase, once or looping at the last keyframe, and every emitting pixel gives one particle with
/// the component's velocity and lifetime. Read from Noita's own images (circle_reverse_128 runs inwards,
/// clear_materials_image outwards, its dim copy has red 14 where the bright one has 160) The emission runs from the
/// component's numbers (<see cref="EmitterSpec"/>); a continuing cosmetic emitter is run by remote clients from the
/// same numbers (<see cref="ParticleEmission"/>).
/// </summary>
public sealed partial class ParticleEmitterBehaviour() : NoitaComponent("ParticleEmitterComponent"), IOrdered
{
	/// <summary>Emission positions observed by in-game diagnostics.</summary>
	internal static Action<ParticleEmitterBehaviour, Vector2> Emitted { get; set; }
	internal PlayerProxy VomitOwner;
	internal int VomitPowderBudget;
	public int Order => 75;
	public override bool RunsInEntityBatch => false;
	private int _delay;
	private long _firstPulseAt;
	private ParticleEmission.State _run;
	private long _skipFastStepFrame = long.MinValue;
	[ThreadStatic]
	private static float[] _scratch;
	[ThreadStatic]
	private static EmitterSpec[] _sharedSpecs;
	private EmitterSpec _spec;
	private bool _specDirty = true;
	private Vector2? _specMirror;
	private bool _specReverse;
	private int _specCountDivisor;
	private NoitaMaterials _specMaterialRules;
	private uint _clock;
	private uint _controlFieldVersion = uint.MaxValue;
	private uint _materialFieldVersion = uint.MaxValue;
	private uint _kindFieldVersion = uint.MaxValue;
	private uint _cachedMaterialIdVersion = uint.MaxValue;
	private ushort _cachedMaterialId;
	private NoitaMaterials _cachedMaterialIdRules;
	private bool _kindMatterActive, _kindEnemyDeathMatter;
	private Emission _cachedKind;
	private bool _isEmitting = true, _useMaterialInventory, _materialBlank = true, _fire;
	private bool _createRealParticles, _emitRealParticles, _emitCosmeticParticles;
	private bool _collideWithGasAndFire = true, _noIgnition, _magicCreation;
	private bool _emitOnlyIfSpace, _renderBack = true;
	private float _attractorForce, _directionRandomDeg, _areaCircleSectorDeg = 360f, _b2Force;
	private int _emitterLifetimeFrames = -1, _createCountMin = 1, _createCountMax = 3;
	private CellParticles.EmitterAppearance _cachedRealAppearance;
	private string _emittedMaterialName = "";
	internal float DirectionRandomDeg { get { EnsureControlFields(); return _directionRandomDeg; } }
	internal float AreaCircleSectorDeg { get { EnsureControlFields(); return _areaCircleSectorDeg; } }
	internal bool CollideWithGasAndFire { get { EnsureControlFields(); return _collideWithGasAndFire; } }
	internal bool NoIgnition { get { EnsureControlFields(); return _noIgnition; } }
	internal bool MagicCreation { get { EnsureControlFields(); return _magicCreation; } }
	internal int CreateCountMin { get { EnsureMaterialFields(); return _createCountMin; } }
	internal int CreateCountMax { get { EnsureMaterialFields(); return _createCountMax; } }
	internal bool ForwardParticles { get; set; }
	internal bool IsMuzzleFlash => Entity.FilePath?.StartsWith("data/entities/particles/muzzle_flashes/", StringComparison.Ordinal) == true;
	internal byte InventoryOrigin { get; set; }

	private void EnsureControlFields()
	{
		if (!HasDirectFieldBagAccess && _controlFieldVersion == FieldVersion)
			return;
		_isEmitting = B("is_emitting", true);
		_attractorForce = F("attractor_force");
		_useMaterialInventory = B("use_material_inventory");
		_emittedMaterialName = S("emitted_material_name");
		_materialBlank = string.IsNullOrWhiteSpace(_emittedMaterialName);
		_fire = S("custom_style") == "FIRE";
		_createRealParticles = B("create_real_particles");
		_emitRealParticles = B("emit_real_particles");
		_emitCosmeticParticles = B("emit_cosmetic_particles");
		_directionRandomDeg = F("direction_random_deg");
		_areaCircleSectorDeg = F("area_circle_sector_degrees", 360);
		_collideWithGasAndFire = B("collide_with_gas_and_fire", true);
		_noIgnition = B("fire_cells_dont_ignite_damagemodel");
		_magicCreation = B("set_magic_creation");
		_emitterLifetimeFrames = I("emitter_lifetime_frames", -1);
		if (!HasDirectFieldBagAccess)
			_controlFieldVersion = FieldVersion;
	}

	private void EnsureMaterialFields()
	{
		if (!HasDirectFieldBagAccess && _materialFieldVersion == FieldVersion)
			return;
		EnsureControlFields();
		_emitOnlyIfSpace = B("emit_only_if_there_is_space");
		_renderBack = B("render_back", true);
		_b2Force = F("b2_force");
		_createCountMin = I("count_min", 1);
		_createCountMax = I("count_max", 3);
		bool thrown = _emitRealParticles;
		_cachedRealAppearance = new(
			thrown ? 0u : Core.WorldGen.BiomeDef.ArgbToPixel(U("color")),
			B("color_is_based_on_pos"),
			B("particle_single_width", true),
			B("render_ultrabright"),
			F("custom_alpha", -1),
			B("fade_based_on_lifetime"),
			ExpiresIfUnplaced: thrown && _emitOnlyIfSpace);
		if (!HasDirectFieldBagAccess)
			_materialFieldVersion = FieldVersion;
	}

	private ushort ResolveEmittedMaterialId()
	{
		var rules = Cells.MatterSystem.Rules;
		if (!HasDirectFieldBagAccess && _cachedMaterialIdVersion == _controlFieldVersion && _cachedMaterialIdRules == rules)
			return _cachedMaterialId;
		ushort id = Cells.Matter.Id(_emittedMaterialName);
		if (!HasDirectFieldBagAccess) {
			_cachedMaterialId = id;
			_cachedMaterialIdVersion = _controlFieldVersion;
			_cachedMaterialIdRules = rules;
		}
		return id;
	}

	internal void EmitCosmeticBurst()
	{
		if (World is not SpellWorld world || Kind() != Emission.Cosmetic) return;
		_run.UpdateCosmeticParticlesDirect(world.Particles, Spec(), NoitaScale.ToWorld(Entity), Entity.Rotation,
			-1, DirectionRandomDeg, Entity.ScaleX, Entity.ScaleY, emitter: this);
	}
	// its attractor slot in the matter layer's particles (Noita allocates it once, when attractor_force is above 0)
	private Core.Cells.CellParticles _pullIn;
	private short _pull = -1;

	public override void OnAdded()
	{
		_delay = I("delay_frames");
		// Particle emitter pass sets the first deadline as the component is registered.
		if (World is SpellWorld world)
			_firstPulseAt = (world.HeldShotFrame ?? world.Frame) +
				world.RollEngineRange(I("emission_interval_min_frames", 5), I("emission_interval_max_frames", 10)) - 1;
		if (B("is_trail") && !_run.HasTrailStart)
			_run.StartTrail(NoitaScale.ToWorld(Entity));
	}

	public override void Set(string field, object value)
	{
		if (field is not ("mExPosition" or "emitter_lifetime_frames") && !Equals(Get(field), value)) _specDirty = true;
		base.Set(field, value);
		// Native scatter scripts explicitly reset the trail after changing the effect's transform.
		if (field == "mExPosition" && value is Vec2 origin)
			_run.StartTrail(NoitaScale.ToWorld(origin.X, origin.Y));
	}

	/// <summary>The current emission parameters. Script writes and changes to the mirroring inputs invalidate the snapshot.</summary>
	internal EmitterSpec Spec(Vector2? mirror = null, int countDivisor = 1)
	{
		// The native pass mirrors the authored offset with the character transform, keeping the random spread in place.
		if (mirror == null && Entity?.Parent is PlayerProxy player && Tags.Contains("fart"))
			mirror = new Vector2(player.Player.direction, player.Player.gravDir);
		bool reverse = VomitOwner != null && Entity.ScaleX < 0;
		var rules = Cells.MatterSystem.Rules;
		if (!_specDirty && _spec.Clock == _clock && _specMirror == mirror && _specReverse == reverse &&
			_specCountDivisor == countDivisor && _specMaterialRules == rules) return _spec;

		EnsureControlFields();
		float[] v = _scratch ??= new float[EmitterSpec.P.Count];
		Vec2 off = V("offset"), grav = V("gravity"), area = V("area_circle_radius");
		string mat = _emittedMaterialName;
		if (mirror is { } scale)
			off = new(off.X * scale.X, off.Y * scale.Y);
		v[EmitterSpec.P.OffsetX] = off.X;
		v[EmitterSpec.P.OffsetY] = off.Y;
		v[EmitterSpec.P.IntervalMin] = I("emission_interval_min_frames", 5);
		v[EmitterSpec.P.IntervalMax] = I("emission_interval_max_frames", 10);
		v[EmitterSpec.P.Chance] = F("emission_chance", 100);
		v[EmitterSpec.P.Gravity] = NoitaScale.GravityToTick(grav.Y);
		v[EmitterSpec.P.LifeMin] = F("lifetime_min", 5);
		v[EmitterSpec.P.LifeMax] = Math.Max(v[EmitterSpec.P.LifeMin], F("lifetime_max", 10));
		v[EmitterSpec.P.AreaMin] = area.X;
		v[EmitterSpec.P.AreaMax] = area.Y;
		v[EmitterSpec.P.Away] = F("velocity_always_away_from_center");
		v[EmitterSpec.P.VelXMin] = F("x_vel_min");
		v[EmitterSpec.P.VelXMax] = F("x_vel_max");
		v[EmitterSpec.P.VelYMin] = F("y_vel_min");
		v[EmitterSpec.P.VelYMax] = F("y_vel_max");
		if (reverse) {
			(v[EmitterSpec.P.VelXMin], v[EmitterSpec.P.VelXMax]) =
				(-v[EmitterSpec.P.VelXMax], -v[EmitterSpec.P.VelXMin]);
		}
		v[EmitterSpec.P.CountMin] = I("count_min", 5) / countDivisor;
		v[EmitterSpec.P.CountMax] = I("count_max", 10) / countDivisor;
		v[EmitterSpec.P.TrailGap] = F("trail_gap");
		v[EmitterSpec.P.PosXMin] = F("x_pos_offset_min");
		v[EmitterSpec.P.PosXMax] = F("x_pos_offset_max");
		v[EmitterSpec.P.PosYMin] = F("y_pos_offset_min");
		v[EmitterSpec.P.PosYMax] = F("y_pos_offset_max");
		v[EmitterSpec.P.Phase] = F("image_animation_phase");
		v[EmitterSpec.P.Speed] = F("image_animation_speed", 1);
		v[EmitterSpec.P.Probability] = F("image_animation_emission_probability", 1);
		v[EmitterSpec.P.Drag] = F("friction") / NoitaScale.TicksPerSecondF; // Noita's friction is per second, on the velocity
		v[EmitterSpec.P.AirForce] = F("airflow_force");
		v[EmitterSpec.P.AirScale] = F("airflow_scale", 1);
		v[EmitterSpec.P.Attractor] = _attractorForce;
		// a FIRE emitter's pixels take its colour, else the spark material's
		bool fire = _fire;
		var (color, glow, authoredGlow) = Particles.GridMaterialLook(fire ? "spark" : mat);
		// a colour set on the emitter (the potion pickup's ring: potion_effect.lua sets GameGetPotionColorUint) is the
		// particles' instead of the material's: 0xAABBGGRR, red in the low byte as Noita keeps its colours
		uint own = U("color");
		if (own != 0)
			color = new Color((byte)own, (byte)(own >> 8), (byte)(own >> 16), (byte)(own >> 24));
		float alpha = F("custom_alpha", -1);
		if (alpha >= 0)
			color.A = (byte)Math.Clamp(alpha * 255, 0, 255);
		byte flags = (byte)((glow ? EmitterSpec.P.Glow : 0) | (B("fade_based_on_lifetime") ? EmitterSpec.P.Fade : 0) | (B("is_trail") ? EmitterSpec.P.Trail : 0) |
			(B("image_animation_loop", true) ? EmitterSpec.P.Loop : 0) | (B("image_animation_raytrace_from_center") ? EmitterSpec.P.Raytrace : 0) |
			(B("image_animation_use_entity_rotation") ? EmitterSpec.P.UseRotation : 0) | (B("collide_with_grid", true) ? 0 : EmitterSpec.P.NoCollide) |
			(B("cosmetic_force_create", true) ? 0 : EmitterSpec.P.OnlyInEmpty));
		string file = S("image_animation_file");
		bool authoredCosmetic = !fire && _emitCosmeticParticles &&
			!_createRealParticles && !_emitRealParticles;
		ushort textureMaterial = authoredCosmetic && file.Length == 0 && mat == "gold" && own == 0 && alpha < 0
			? Cells.Matter.Id(mat) : (ushort)0;
		float degrees = _areaCircleSectorDeg;
		float? sector = authoredCosmetic && area.Y > 0 && degrees is >= 0 and <= 360 ? degrees : null;
		var appearance = authoredCosmetic
			? GridParticleGlow.Classify(authoredGlow, B("render_back", true), B("render_ultrabright"))
			: GridParticleAppearance.Front;
		byte raster = fire ? (byte)0 : (byte)((B("draw_as_long") ? ParticleShot.DrawLong : 0) |
			(B("render_on_grid") ? ParticleShot.DrawOnGrid : 0) | (byte)appearance);
		byte cellType = fire ? (byte)0 : Particles.MaterialCellType(mat);
		ushort glowWeight = Particles.MaterialGlowWeight(fire ? "spark" : mat);
		EmitterSpec s = InternSpec(ref _spec, fire ? EmitterSpec.Fire : EmitterSpec.Particle, file, color.PackedValue,
			flags, raster, cellType, _clock, sector, textureMaterial, v, glowWeight);
		_specDirty = false;
		_specMirror = mirror;
		_specReverse = reverse;
		_specCountDivisor = countDivisor;
		_specMaterialRules = rules;
		_fastSpecClock = s.Clock;
		_fastOnlyInEmpty = (s.Flags & EmitterSpec.P.OnlyInEmpty) != 0;
		return s;
	}

	private static int ComputeSpecHash(byte kind, string file, uint color, byte flags, byte raster, byte cellType,
		uint clock, float? sectorDegrees, ushort textureMaterial, ReadOnlySpan<float> values)
	{
		var hc = new HashCode();
		hc.Add(kind);
		hc.Add(file, StringComparer.Ordinal);
		hc.Add(color);
		hc.Add(flags);
		hc.Add(raster);
		hc.Add(cellType);
		hc.Add(clock);
		hc.Add(sectorDegrees);
		hc.Add(textureMaterial);
		for (int i = 0; i < values.Length; i++)
			hc.Add(values[i]);
		return hc.ToHashCode();
	}

	internal static EmitterSpec InternSpec(ref EmitterSpec current, byte kind, string file, uint color, byte flags,
		byte raster, byte cellType, uint clock, float? sectorDegrees, ushort textureMaterial, float[] values, ushort glowWeight = 255)
	{
		EmitterSpec s = current;
		if (s != null && s.Kind == kind && s.File == file && s.Color == color && s.Flags == flags &&
			s.Raster == raster && s.CellType == cellType && s.Clock == clock && s.SectorDegrees == sectorDegrees &&
			s.TextureMaterial == textureMaterial && Particles.GetSpecGlowWeight(s) == glowWeight && s.Values.AsSpan().SequenceEqual(values))
			return s;
		var table = _sharedSpecs ??= new EmitterSpec[1024];
		int slot = ComputeSpecHash(kind, file, color, flags, raster, cellType, clock, sectorDegrees, textureMaterial, values) & 1023;
		EmitterSpec cached = table[slot];
		if (cached != null && cached.Kind == kind && cached.File == file && cached.Color == color && cached.Flags == flags &&
			cached.Raster == raster && cached.CellType == cellType && cached.Clock == clock && cached.SectorDegrees == sectorDegrees &&
			cached.TextureMaterial == textureMaterial && Particles.GetSpecGlowWeight(cached) == glowWeight && cached.Values.AsSpan().SequenceEqual(values)) {
			current = cached;
			return cached;
		}
		s = new EmitterSpec {
			Kind = kind, File = file, Color = color, Flags = flags, Raster = raster, CellType = cellType,
			Clock = clock, SectorDegrees = sectorDegrees, TextureMaterial = textureMaterial, Values = (float[])values.Clone()
		};
		Particles.TagSpecGlowWeight(s, glowWeight);
		table[slot] = s;
		current = s;
		return s;
	}

	/// <summary>
	/// What remote clients run while it emits continuing cosmetic particles. Real matter uses the matter layer.
	/// </summary>
	public EmitterSpec Remote {
		get {
			if (!Enabled || _delay > 0 || !_run.Started) return null;
			EnsureControlFields();
			return _isEmitting && Kind() == Emission.Cosmetic && !_run.Done && ReplaysRemotely(_spec) ? _spec : null;
		}
	}

	// A finite ordinary image can finish before its entity frame is sent. Batch its particles.
	// FIRE pixels are view-local and still need the emitter on each client.
	private bool ReplaysRemotely(EmitterSpec spec) => !ForwardParticles && !IsMuzzleFlash && EmitterSpec.Sendable(spec) &&
		(spec.Kind == EmitterSpec.Fire || spec.File.Length == 0 || (spec.Flags & EmitterSpec.P.Loop) != 0);

	private enum Emission { Create, Real, Cosmetic }

	/// <summary>custom_style FIRE: every particle it emits is a fire pixel instead, whatever its flags.</summary>
	private bool Fire { get { EnsureControlFields(); return _fire; } }

	/// <summary>Noita's FROZEN game effect: on creatures and players it is Terraria's Frozen debuff (<see cref="GameEffects"/>).</summary>
	private static bool Frozen(NoitaEntity root) => root switch {
		NpcProxy np => np.Npc.HasBuff(BuffID.Frozen),
		PlayerProxy pp => pp.Player.HasBuff(BuffID.Frozen),
		_ => false,
	};

	private static bool IsRootFrozen(NoitaEntity entity) => entity.Parent == null
		? entity is NpcProxy or PlayerProxy && Frozen(entity)
		: Frozen(entity.Root);

	/// <summary>
	/// What its particles are, as Noita's particle emitter pass picks it: create_real_particles makes the cell in the
	/// grid where the particle starts; emit_real_particles, or none of the three, sends a real particle that flies as
	/// Noita's grid particles do and lands as a cell (with none of them Noita keeps it inside the simulated area);
	/// emit_cosmetic_particles alone makes visual ones. Without a matter layer every kind is shown as cosmetic. Real
	/// particles of either kind end where their frame's target leaves the view (<see
	/// cref="Core.Cells.CellParticles"/>).
	/// </summary>
	private Emission Kind()
	{
		EnsureControlFields();
		bool matterActive = Cells.Matter.Active;
		if (!matterActive || _fire)
			return Emission.Cosmetic;
		if (!_createRealParticles && !_emitRealParticles && _emitCosmeticParticles)
			return Emission.Cosmetic;
		bool enemyDeathMatter = NoitaWorldConfig.EnemyDeathMatter;
		if (!HasDirectFieldBagAccess && _kindFieldVersion == _controlFieldVersion &&
			_kindMatterActive == matterActive && _kindEnemyDeathMatter == enemyDeathMatter)
			return _cachedKind;
		Emission kind = !EnemyDeathMatterRules.AllowsDeathEffectMatter(enemyDeathMatter, TWorld.IsEnemyDeathEffect(Entity))
			? Emission.Cosmetic
			: _createRealParticles ? Emission.Create : Emission.Real;
		if (!HasDirectFieldBagAccess) {
			_kindFieldVersion = _controlFieldVersion;
			_kindMatterActive = matterActive;
			_kindEnemyDeathMatter = enemyDeathMatter;
			_cachedKind = kind;
		}
		return kind;
	}

	private uint _fastCosmeticFieldVersion = uint.MaxValue;
	private uint _fastSpecClock;
	private bool _fastCosmeticMatterActive, _fastCosmeticEnemyDeathMatter, _fastCosmeticEligible, _fastOnlyInEmpty;
	private bool _fastSaturatedInline, _fastTrail, _fastRememberCell, _fastRequiresViewCheck, _fastRadial;
	private int _fastIntervalMin, _fastIntervalMax, _fastCountMin, _fastCountMax, _fastPoolIndex, _fastChance;
	private float _fastTrailGap, _fastOffsetLen, _fastEmitStaticPad;

	private void RefreshFastCosmeticCache(bool matterActive, bool enemyDeathMatter, NoitaMaterials rules)
	{
		EnsureControlFields();
		bool eligible = _isEmitting && _attractorForce <= 0f && _emitterLifetimeFrames <= 0 &&
			!_useMaterialInventory && !_materialBlank && Kind() == Emission.Cosmetic;
		if (eligible) {
			EmitterSpec spec = Spec();
			eligible = spec.Kind == EmitterSpec.Particle && spec.File.Length == 0 &&
				spec.SectorDegrees == null &&
				Entity.First<PhysicsAIBehaviour>() == null &&
				(!matterActive || (_emitCosmeticParticles && !_createRealParticles && !_emitRealParticles));
			if (eligible) {
				_run.EnsureImageNull();
				float[] v = spec.Values;
				_fastSaturatedInline = true;
				_fastChance = (int)v[EmitterSpec.P.Chance];
				_fastRadial = v[EmitterSpec.P.AreaMax] > 0f;
				_fastIntervalMin = (int)v[EmitterSpec.P.IntervalMin];
				_fastIntervalMax = (int)v[EmitterSpec.P.IntervalMax];
				_fastCountMin = (int)v[EmitterSpec.P.CountMin];
				_fastCountMax = (int)v[EmitterSpec.P.CountMax];
				_fastTrail = (spec.Flags & EmitterSpec.P.Trail) != 0;
				_fastTrailGap = v[EmitterSpec.P.TrailGap];
				_fastRememberCell = _fastTrail && _fastTrailGap >= 1f && (spec.Raster & ParticleShot.DrawOnGrid) != 0;
				_fastRequiresViewCheck = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
				ParticleEmission.ComputeEmitPad(spec, out _fastOffsetLen, out _fastEmitStaticPad);
				_fastPoolIndex = GridParticleGlow.PoolIndex(spec.ParticleAppearance);
			}
			else {
				_fastSaturatedInline = false;
			}
		}
		else {
			_fastSaturatedInline = false;
		}
		_fastCosmeticEligible = eligible;
		_fastCosmeticMatterActive = matterActive;
		_fastCosmeticEnemyDeathMatter = enemyDeathMatter;
		_fastCosmeticFieldVersion = FieldVersion;
	}

	private const int ParallelChunkSize = 1024;
	private const int ParallelPoolLease = 256;
	private static List<int>[] _parallelSerialChunkLists;
	private static List<Particles.P>[] _parallelChunkBuffers;
	// Cache-line padded (16 ints = 64 bytes per slot) so pool 0/1/2 leases never false-share across worker cores.
	private static readonly int[] _parallelSharedRem = new int[48];

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static int ClaimPoolLease(ref int sharedRem, int want)
	{
		int cur = Volatile.Read(ref sharedRem);
		while (cur > 0) {
			int take = cur < want ? cur : want;
			int prev = Interlocked.CompareExchange(ref sharedRem, cur - take, cur);
			if (prev == cur)
				return take;
			cur = prev;
		}
		return 0;
	}

	internal static void UpdateParticleEmitterSlotsParallel(SpellWorld world, ComponentSlots slots, int count,
		Action<NoitaComponent, NoitaEntity> serialFallback, out long serialFallbackTicks, bool measureSerialFallback = false)
	{
		serialFallbackTicks = 0;
		if (count <= 0)
			return;
		bool spLive = !Main.dedServ && Main.netMode == NetmodeID.SinglePlayer;
		bool allowFast = (spLive || (Main.dedServ && Main.netMode == NetmodeID.Server)) &&
			world is not OwnerSpellWorld && !world.IsPrivateCast &&
			world.Particles.Forward == null && Emitted == null && !CastEvents.Current.HasValue;
		bool matterActive = Cells.Matter.Active;
		bool enemyDeathMatter = NoitaWorldConfig.EnemyDeathMatter;
		CellWorld cells = Cells.MatterSystem.World;
		NoitaMaterials rules = Cells.MatterSystem.Rules;
		if (!allowFast || !spLive || count < 128 || cells == null) {
			byte fbMask = allowFast ? world.Particles.GetAuthoredSaturatedPoolMask(cells) : (byte)0;
			for (int i = 0; i < count; i++) {
				if (slots[i] is not { } c || !c.Enabled)
					continue;
				if (c is ParticleEmitterBehaviour pe) {
					NoitaEntity entity = pe.Entity;
					if (entity is not { Alive: true } || entity is PlayerProxy or CastSampleNode)
						continue;
					if (pe.LifecycleAdded && pe.TryFastCosmeticSaturatedStep(world, allowFast, fbMask, matterActive, enemyDeathMatter, cells, rules))
						continue;
					long s0 = measureSerialFallback ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
					serialFallback(pe, entity);
					if (measureSerialFallback)
						serialFallbackTicks += System.Diagnostics.Stopwatch.GetTimestamp() - s0;
					if (allowFast)
						fbMask = world.Particles.GetAuthoredSaturatedPoolMask(cells);
				}
				else if (c.Entity is { Alive: true } nonPe && nonPe is not PlayerProxy and not CastSampleNode) {
					long s0 = measureSerialFallback ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
					serialFallback(c, nonPe);
					if (measureSerialFallback)
						serialFallbackTicks += System.Diagnostics.Stopwatch.GetTimestamp() - s0;
				}
			}
			return;
		}

		Particles particles = world.Particles;
		particles.GetPoolRemainingCapacities(cells, out int rem0, out int rem1, out int rem2);
		_parallelSharedRem[0] = rem0;
		_parallelSharedRem[16] = rem1;
		_parallelSharedRem[32] = rem2;
		byte satMask = (byte)((rem0 <= 0 ? 1 : 0) | (rem1 <= 0 ? 2 : 0) | (rem2 <= 0 ? 4 : 0));
		Rectangle emissionView = particles.CurrentEmissionView();
		bool keepBirthFrame = particles.CurrentKeepBirthFrame(Main.GameUpdateCount);
		long preLuaEpoch = world.PreLuaOriginEpoch;
		uint baseEffectRng = world.MaterialEffectRandom;
		double baseParticleRng = cells.MaterialParticleRandom;
		long worldFrame = world.Frame;
		uint gameFrame = Main.GameUpdateCount;
		int chunkCount = (count + ParallelChunkSize - 1) / ParallelChunkSize;
		int leaseDivisor = Math.Max(chunkCount * 2, 1);
		int lease0 = rem0 <= 0 ? 0 : Math.Clamp(rem0 / leaseDivisor, 1, ParallelPoolLease);
		int lease1 = rem1 <= 0 ? 0 : Math.Clamp(rem1 / leaseDivisor, 1, ParallelPoolLease);
		int lease2 = rem2 <= 0 ? 0 : Math.Clamp(rem2 / leaseDivisor, 1, ParallelPoolLease);

		if (_parallelSerialChunkLists == null || _parallelSerialChunkLists.Length < chunkCount)
			Array.Resize(ref _parallelSerialChunkLists, Math.Max(chunkCount, 64));
		List<int>[] serialChunkLists = _parallelSerialChunkLists;

		if (_parallelChunkBuffers == null || _parallelChunkBuffers.Length < chunkCount)
			Array.Resize(ref _parallelChunkBuffers, Math.Max(chunkCount, 64));
		List<Particles.P>[] chunkBuffers = _parallelChunkBuffers;
		for (int c = 0; c < chunkCount; c++) {
			chunkBuffers[c] ??= new List<Particles.P>(64);
			serialChunkLists[c] ??= new List<int>(8);
		}
		int[] sharedRem = _parallelSharedRem;

		Parallel.For(0, chunkCount, ParallelismPolicy.ForClient(), chunkIdx => {
			int start = chunkIdx * ParallelChunkSize;
			int end = Math.Min(count, start + ParallelChunkSize);
			List<Particles.P> staging = chunkBuffers[chunkIdx];
			staging.Clear();
			List<int> serialList = serialChunkLists[chunkIdx];
			serialList.Clear();
			ReadOnlySpan<NoitaComponent> span = slots.AsSpan();
			int localRem0 = 0, localRem1 = 0, localRem2 = 0;
			for (int i = start; i < end; i++) {
				NoitaComponent comp = span[i];
				if (comp == null)
					continue;
				if (comp is not ParticleEmitterBehaviour pe) {
					if (comp.Enabled && comp.Entity is { Alive: true } nonPe && nonPe is not PlayerProxy and not CastSampleNode)
						serialList.Add(i);
					continue;
				}
				if (!pe.Enabled)
					continue;
				NoitaEntity entity = pe.Entity;
				if (entity is not { Alive: true } || entity is PlayerProxy or CastSampleNode)
					continue;
				if (!pe.LifecycleAdded || entity is NpcProxy || entity.Parent != null ||
					pe.HasDirectFieldBagAccess || pe._delay > 0) {
					serialList.Add(i);
					continue;
				}
				bool wasStarted = pe._run.Started;
				if (!wasStarted) {
					if (worldFrame < pe._firstPulseAt)
						continue;
					pe._clock = gameFrame;
				}
				if (pe._fastCosmeticFieldVersion != pe.FieldVersion ||
					pe._fastCosmeticMatterActive != matterActive ||
					pe._fastCosmeticEnemyDeathMatter != enemyDeathMatter ||
					(pe._fastCosmeticEligible && (pe._spec == null || pe._specDirty || pe._fastSpecClock != pe._clock || pe._specMaterialRules != rules))) {
					pe.RefreshFastCosmeticCache(matterActive, enemyDeathMatter, rules);
				}
				if (!pe._isEmitting)
					continue;
				if (!pe._fastCosmeticEligible || pe._fastOnlyInEmpty) {
					serialList.Add(i);
					continue;
				}
				if (wasStarted && pe._run.WaitForNextPulse(stopAfterImage: true))
					continue;

				uint rng = 0u;
				bool rngInit = false;
				int interval;
				if (pe._fastIntervalMin == pe._fastIntervalMax) {
					interval = pe._fastIntervalMin;
				}
				else {
					rng = NoitaRandom.EngineAdvanceSteps(unchecked(baseEffectRng ^ ((uint)(i + 1) * 0x9E3779B9u)), 1u);
					rngInit = true;
					interval = NoitaRandom.EngineRange(ref rng, pe._fastIntervalMin, pe._fastIntervalMax);
				}
				pe._run.SetTimer(interval - 1);

				int poolIdx = pe._fastPoolIndex;
				int sharedSlot = poolIdx << 4;
				ref int localRem = ref (poolIdx == 0 ? ref localRem0 : ref (poolIdx == 1 ? ref localRem1 : ref localRem2));
				bool poolHasRoom = localRem > 0 || ((satMask & (1 << poolIdx)) == 0 && Volatile.Read(ref sharedRem[sharedSlot]) > 0);
				if (!poolHasRoom) {
					if (!pe._fastRememberCell && !pe._fastTrail)
						continue;
					if (!pe._fastRememberCell && pe._fastTrail && pe._fastTrailGap <= 0f && pe._fastCountMin >= 1 && pe._fastCountMax >= 1) {
						float oxSat = entity.PreLuaOriginFrame == preLuaEpoch ? entity.PreLuaOriginX : entity.X;
						float oySat = entity.PreLuaOriginFrame == preLuaEpoch ? entity.PreLuaOriginY : entity.Y;
						pe._run.StartTrail(new Vector2(oxSat * NoitaScale.Px, oySat * NoitaScale.Px));
						continue;
					}
					if (pe._fastRememberCell && pe._fastTrail && pe._fastTrailGap > 0f && pe._fastCountMin >= 1 && pe._fastCountMax >= 1 && pe._run.HasTrailStart) {
						float oxSat = entity.PreLuaOriginFrame == preLuaEpoch ? entity.PreLuaOriginX : entity.X;
						float oySat = entity.PreLuaOriginFrame == preLuaEpoch ? entity.PreLuaOriginY : entity.Y;
						if (!rngInit)
							rng = NoitaRandom.EngineAdvanceSteps(unchecked(baseEffectRng ^ ((uint)(i + 1) * 0x9E3779B9u)), 1u);
						pe._run.StepSaturatedRememberedCell(pe._spec, oxSat, oySat, 1, ref rng,
							entity.Rotation, entity.ScaleX, entity.ScaleY, pe._areaCircleSectorDeg, advanceRng: false);
						continue;
					}
				}

				int rolled;
				if (pe._fastCountMin == pe._fastCountMax) {
					rolled = pe._fastCountMin;
				}
				else {
					if (!rngInit) {
						rng = NoitaRandom.EngineAdvanceSteps(unchecked(baseEffectRng ^ ((uint)(i + 1) * 0x9E3779B9u)), 1u);
						rngInit = true;
					}
					rolled = NoitaRandom.EngineRange(ref rng, pe._fastCountMin, pe._fastCountMax);
				}
				if (rolled < 1)
					continue;

				float ox = entity.PreLuaOriginFrame == preLuaEpoch ? entity.PreLuaOriginX : entity.X;
				float oy = entity.PreLuaOriginFrame == preLuaEpoch ? entity.PreLuaOriginY : entity.Y;
				bool offscreen = false;
				if (poolHasRoom && pe._fastRequiresViewCheck) {
					float pad = pe._fastOffsetLen * MathF.Max(MathF.Abs(entity.ScaleX), MathF.Abs(entity.ScaleY)) + pe._fastEmitStaticPad;
					Vector2 trailLast = pe._run.TrailLast;
					offscreen = ParticleEmission.IsOffscreenNoita(emissionView, ox, oy,
						pe._fastTrail && pe._run.HasTrailStart, trailLast.X / NoitaScale.Px, trailLast.Y / NoitaScale.Px, pad);
				}

				if (poolHasRoom && !offscreen) {
					int need;
					if (pe._fastTrail && pe._fastTrailGap > 0f && pe._run.HasTrailStart) {
						Vector2 last = pe._run.TrailLast;
						float dx = ox - last.X * (1f / NoitaScale.Px), dy = oy - last.Y * (1f / NoitaScale.Px);
						need = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / pe._fastTrailGap));
						if (need <= 0)
							continue;
					}
					else {
						need = Math.Min(rolled, EmitterCount.MaxParticles);
					}
					if (localRem < need && (satMask & (1 << poolIdx)) == 0 && Volatile.Read(ref sharedRem[sharedSlot]) > 0) {
						int leaseFloor = poolIdx == 0 ? lease0 : poolIdx == 1 ? lease1 : lease2;
						int want = Math.Max(leaseFloor, need - localRem);
						localRem += ClaimPoolLease(ref sharedRem[sharedSlot], want);
					}
					poolHasRoom = localRem > 0;
				}

				if (!poolHasRoom || offscreen) {
					if (pe._fastRememberCell) {
						if (!rngInit)
							rng = NoitaRandom.EngineAdvanceSteps(unchecked(baseEffectRng ^ ((uint)(i + 1) * 0x9E3779B9u)), 1u);
						pe._run.StepSaturatedRememberedCell(pe._spec, ox, oy, rolled, ref rng,
							entity.Rotation, entity.ScaleX, entity.ScaleY, pe._areaCircleSectorDeg, advanceRng: false);
					}
					else if (pe._fastTrail) {
						int trailCount;
						if (pe._fastTrailGap > 0f && pe._run.HasTrailStart) {
							Vector2 last = pe._run.TrailLast;
							float dx = ox - last.X * (1f / NoitaScale.Px), dy = oy - last.Y * (1f / NoitaScale.Px);
							trailCount = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / pe._fastTrailGap));
						}
						else {
							trailCount = Math.Min(rolled, EmitterCount.MaxParticles);
						}
						if (trailCount > 0)
							pe._run.StartTrail(new Vector2(ox * NoitaScale.Px, oy * NoitaScale.Px));
					}
					continue;
				}

				if (!rngInit)
					rng = NoitaRandom.EngineAdvanceSteps(unchecked(baseEffectRng ^ ((uint)(i + 1) * 0x9E3779B9u)), 1u);

				double particleRng = (double)(((uint)baseParticleRng ^ ((uint)(i + 1) * 0x9E3779B9u)) % 2147483646u + 1u);
				pe._run.EmitAuthoredToStaging(pe._spec, ox, oy, entity.Rotation, entity.ScaleX, entity.ScaleY,
					pe._directionRandomDeg, pe._areaCircleSectorDeg, rolled, pe._fastRememberCell,
					pe._fastRequiresViewCheck, emissionView, keepBirthFrame, localRem, staging,
					ref rng, ref particleRng, out int added);
				localRem -= added;
			}
			if (localRem0 > 0) Interlocked.Add(ref sharedRem[0], localRem0);
			if (localRem1 > 0) Interlocked.Add(ref sharedRem[16], localRem1);
			if (localRem2 > 0) Interlocked.Add(ref sharedRem[32], localRem2);
		});

		world.MaterialEffectRandom = NoitaRandom.EngineAdvanceSteps(baseEffectRng, 2u + (uint)count);
		int admitted = particles.AppendStagedParticles(cells, chunkBuffers, chunkCount);
		if (admitted > 0)
			NoitaRandom.Step(ref cells.MaterialParticleRandom);

		long fb0 = measureSerialFallback ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		for (int c = 0; c < chunkCount; c++) {
			List<int> serial = serialChunkLists[c];
			for (int k = 0; k < serial.Count; k++) {
				if (slots[serial[k]] is { Entity: { } ent } comp)
					serialFallback(comp, ent);
			}
		}
		if (measureSerialFallback)
			serialFallbackTicks = System.Diagnostics.Stopwatch.GetTimestamp() - fb0;
	}

	internal bool TryFastCosmeticSaturatedStep(SpellWorld w)
	{
		if (HasDirectFieldBagAccess || !_run.Started ||
			(Main.netMode != NetmodeID.SinglePlayer && !(Main.netMode == NetmodeID.Server && Main.dedServ)) ||
			CastEvents.Current.HasValue ||
			w.IsPrivateCast || w.Particles.Forward != null || Emitted != null ||
			_delay > 0 || _fastCosmeticFieldVersion != FieldVersion || !_fastCosmeticEligible)
			return false;
		CellWorld cells = Cells.MatterSystem.World;
		byte satMask = w.Particles.GetAuthoredSaturatedPoolMask(cells);
		return TryFastCosmeticSaturatedStepCore(w, allowFast: true, satMask, Cells.Matter.Active,
			NoitaWorldConfig.EnemyDeathMatter, cells, Cells.MatterSystem.Rules);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool TryFastCosmeticSaturatedStep(SpellWorld w, bool allowFast, byte satMask,
		bool matterActive, bool enemyDeathMatter, CellWorld cells, NoitaMaterials rules)
	{
		if (TryFastCosmeticSaturatedStepCore(w, allowFast, satMask, matterActive, enemyDeathMatter, cells, rules))
			return true;
		_skipFastStepFrame = w.Frame;
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryFastCosmeticSaturatedStepCore(SpellWorld w, bool allowFast, byte satMask,
		bool matterActive, bool enemyDeathMatter, CellWorld cells, NoitaMaterials rules)
	{
		if (!allowFast || HasDirectFieldBagAccess || !_run.Started || _delay > 0 ||
			_fastCosmeticFieldVersion != FieldVersion || !_fastCosmeticEligible ||
			_fastCosmeticMatterActive != matterActive ||
			_fastCosmeticEnemyDeathMatter != enemyDeathMatter ||
			_spec == null || _specDirty || _spec.Clock != _clock ||
			_specMaterialRules != rules)
			return false;
		if ((Entity.Parent != null || Entity is NpcProxy or PlayerProxy) && IsRootFrozen(Entity))
			return true;
		if (_run.WaitForNextPulse(stopAfterImage: true))
			return true;
		return TryFastCosmeticPulseStep(w, satMask, matterActive, cells);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private bool TryFastCosmeticPulseStep(SpellWorld w, byte satMask, bool matterActive, CellWorld cells)
	{
		bool poolSaturated = (satMask & (1 << _fastPoolIndex)) != 0;
		if (!poolSaturated && cells == null && w.Particles.IsAuthoredCosmeticPoolSaturated(null, _spec.ParticleAppearance))
			poolSaturated = true;
		if (_fastSaturatedInline && poolSaturated) {
			bool preserveEffectRandom = Main.netMode == NetmodeID.Server && cells == null && !matterActive;
			uint scratchRandom = preserveEffectRandom ? w.MaterialEffectRandom : 0u;
			ref uint rng = ref (preserveEffectRandom ? ref scratchRandom : ref w.MaterialEffectRandom);
			int interval = _fastIntervalMin == _fastIntervalMax
				? _fastIntervalMin
				: NoitaRandom.EngineRange(ref rng, _fastIntervalMin, _fastIntervalMax);
			_run.SetTimer(interval - 1);
			if (preserveEffectRandom && !_fastTrail && !_fastRememberCell && _fastCountMin >= 1)
				return true;
			int rolled = _fastCountMin == _fastCountMax
				? _fastCountMin
				: NoitaRandom.EngineRange(ref rng, _fastCountMin, _fastCountMax);
			if (rolled < 1)
				return true;
			if (_fastRememberCell) {
				long epoch = w.PreLuaOriginEpoch;
				float ox = Entity.PreLuaOriginFrame == epoch ? Entity.PreLuaOriginX : Entity.X;
				float oy = Entity.PreLuaOriginFrame == epoch ? Entity.PreLuaOriginY : Entity.Y;
				_run.StepSaturatedRememberedCell(_spec, ox, oy, rolled, ref rng,
					Entity.Rotation, Entity.ScaleX, Entity.ScaleY, _areaCircleSectorDeg, advanceRng: !preserveEffectRandom);
				return true;
			}
			int count;
			if (_fastTrail) {
				long epoch = w.PreLuaOriginEpoch;
				float ox = Entity.PreLuaOriginFrame == epoch ? Entity.PreLuaOriginX : Entity.X;
				float oy = Entity.PreLuaOriginFrame == epoch ? Entity.PreLuaOriginY : Entity.Y;
				if (_fastTrailGap > 0f && _run.HasTrailStart) {
					Vector2 last = _run.TrailLast;
					float dx = ox - last.X * (1f / NoitaScale.Px), dy = oy - last.Y * (1f / NoitaScale.Px);
					count = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / _fastTrailGap));
				}
				else {
					count = Math.Min(rolled, EmitterCount.MaxParticles);
				}
				if (count <= 0)
					return true;
				_run.StartTrail(new Vector2(ox * NoitaScale.Px, oy * NoitaScale.Px));
			}
			else {
				count = Math.Min(rolled, EmitterCount.MaxParticles);
			}
			if (!preserveEffectRandom)
				ParticleEmission.AdvanceAuthoredPulseRng(ref rng, count, _fastChance, _fastRadial, preambleSteps: 2u);
			return true;
		}
		if (!Main.dedServ && _fastRequiresViewCheck) {
			float ox, oy;
			if (cells != null) {
				long epoch = w.PreLuaOriginEpoch;
				ox = Entity.PreLuaOriginFrame == epoch ? Entity.PreLuaOriginX : Entity.X;
				oy = Entity.PreLuaOriginFrame == epoch ? Entity.PreLuaOriginY : Entity.Y;
			}
			else {
				ox = Entity.X;
				oy = Entity.Y;
			}
			float pad = _fastOffsetLen * MathF.Max(MathF.Abs(Entity.ScaleX), MathF.Abs(Entity.ScaleY)) + _fastEmitStaticPad;
			Vector2 trailLast = _run.TrailLast;
			if (ParticleEmission.IsOffscreenNoita(w.Particles.CurrentEmissionView(), ox, oy,
				_fastTrail && _run.HasTrailStart, trailLast.X / NoitaScale.Px, trailLast.Y / NoitaScale.Px, pad)) {
				if (cells != null) {
					int interval = _fastIntervalMin == _fastIntervalMax
						? _fastIntervalMin
						: w.RollEngineRange(_fastIntervalMin, _fastIntervalMax);
					_run.SetTimer(interval - 1);
					int rolled = _fastCountMin == _fastCountMax
						? _fastCountMin
						: w.RollEngineRange(_fastCountMin, _fastCountMax);
					if (rolled < 1)
						return true;
					if (_fastRememberCell) {
						_run.StepSaturatedRememberedCell(_spec, ox, oy, rolled, ref w.MaterialEffectRandom,
							Entity.Rotation, Entity.ScaleX, Entity.ScaleY, _areaCircleSectorDeg);
						return true;
					}
					int count;
					if (_fastTrail) {
						if (_fastTrailGap > 0f && _run.HasTrailStart) {
							float dx = ox - trailLast.X / NoitaScale.Px, dy = oy - trailLast.Y / NoitaScale.Px;
							count = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / _fastTrailGap));
						}
						else {
							count = Math.Min(rolled, EmitterCount.MaxParticles);
						}
						if (count <= 0)
							return true;
						_run.StartTrail(new Vector2(ox * NoitaScale.Px, oy * NoitaScale.Px));
					}
					else {
						count = Math.Min(rolled, EmitterCount.MaxParticles);
					}
					ParticleEmission.AdvanceAuthoredPulseRng(ref w.MaterialEffectRandom, count,
						_fastChance, _fastRadial, preambleSteps: 2u);
					return true;
				}
				_run.StepOffscreenDirectCosmetic(ox, oy, _fastIntervalMin, _fastIntervalMax,
					_fastCountMin, _fastCountMax, _spec.Values[EmitterSpec.P.Chance], _fastTrail, _fastTrailGap);
				return true;
			}
		}
		if (cells == null) {
			_run.EmitFastDirectCosmetic(w.Particles, _spec, NoitaScale.ToWorld(Entity), Entity.Rotation,
				_directionRandomDeg, Entity.ScaleX, Entity.ScaleY);
			return true;
		}
		_run.UpdateAuthoredCosmeticParticles(w, this, _spec, cells, -1, pulseAlreadyChecked: true);
		return true;
	}

	public override void Update()
	{
		if (World is not SpellWorld w)
			return;
		if (_skipFastStepFrame == w.Frame)
			_skipFastStepFrame = long.MinValue;
		else if (TryFastCosmeticSaturatedStep(w))
			return;
		EnsureControlFields();
		if (!_isEmitting)
			return;
		// the attractor follows the entity every frame it emits, its delay included
		float force = _attractorForce;
		short cosmeticPull = -1;
		short pull = -1;
		if (force > 0f) {
			cosmeticPull = _run.Attractor(w.Particles, NoitaScale.ToWorld(Entity), force);
			if (Cells.Matter.Active) {
				Core.Cells.CellParticles cells = Cells.MatterSystem.World.Particles;
				if (_pullIn != cells) {
					_pullIn = cells;
					_pull = cells.NewAttractor();
				}
				cells.SetAttractor(_pull, Entity.X, Entity.Y, force);
				pull = _pull;
			}
		}
		if (_delay > 0) {
			_delay--;
			return;
		}
		if (_emitterLifetimeFrames > 0) {
			int remaining = _emitterLifetimeFrames - 1;
			Set("emitter_lifetime_frames", remaining);
			_emitterLifetimeFrames = remaining;
			if (!HasDirectFieldBagAccess)
				_controlFieldVersion = FieldVersion;
			if (remaining == 0) {
				w.RemoveComponent(this);
				return;
			}
		}
		// Noita emits nothing without a material (its id below 1), nor from a frozen entity; one fed from the material
		// inventory takes its material from there at each emission
		bool fromInventory = _useMaterialInventory;
		if ((!fromInventory && _materialBlank) ||
			((Entity.Parent != null || Entity is NpcProxy or PlayerProxy) && IsRootFrozen(Entity)))
			return;
		if (!_run.Started) {
			if (w.Frame < _firstPulseAt) return;
			_clock = World.IsPrivateCast ? (uint)World.Frame : (uint)Main.GameUpdateCount;
		}
		Emission kind = Kind();
		ushort real = kind == Emission.Cosmetic || fromInventory ? (ushort)0 : ResolveEmittedMaterialId();
		if (kind != Emission.Cosmetic && real == 0 && !fromInventory)
			return;
		if (_run.Started && _run.WaitForNextPulse(stopAfterImage: kind != Emission.Create || fromInventory)) {
			// A joining client can see a script's edits to the emitter between two pulses.
			if (Main.netMode == NetmodeID.Server) Spec();
			return;
		}
		EmitterSpec spec = Spec();
		bool matterActive = Cells.Matter.Active;
		bool rememberCell = (spec.Flags & EmitterSpec.P.Trail) != 0 &&
			spec.Values[EmitterSpec.P.TrailGap] >= 1f &&
			(spec.Raster & ParticleShot.DrawOnGrid) != 0;
		bool cacheFast = !HasDirectFieldBagAccess && Entity.Parent is not PlayerProxy && VomitOwner == null;
		bool fastRan = false;
		if ((Main.netMode == NetmodeID.SinglePlayer || (Main.netMode == NetmodeID.Server && Main.dedServ)) &&
			!CastEvents.Current.HasValue && kind == Emission.Cosmetic && !fromInventory &&
			!w.IsPrivateCast && w.Particles.Forward == null && Emitted == null &&
			spec.Kind == EmitterSpec.Particle && spec.File.Length == 0) {
			if (Cells.MatterSystem.World is { } authoredCells && _emitCosmeticParticles && !_createRealParticles && !_emitRealParticles) {
				_run.UpdateAuthoredCosmeticParticles(w, this, spec, authoredCells, cosmeticPull, pulseAlreadyChecked: true);
				fastRan = true;
			}
			else if (!matterActive && w.Particles.IsAuthoredCosmeticPoolSaturated(null, spec.ParticleAppearance)) {
				_run.UpdateAuthoredCosmeticParticles(w, this, spec, null, cosmeticPull, pulseAlreadyChecked: true);
				fastRan = true;
			}
		}
		if (!fastRan)
			EmitFrame(w, spec, kind, fromInventory, real, pull, cosmeticPull);
		if (cacheFast && _run.Started) {
			float[] v = spec.Values;
			bool eligible = _attractorForce <= 0f && _emitterLifetimeFrames <= 0 &&
				!_useMaterialInventory && !_materialBlank && kind == Emission.Cosmetic &&
				spec.Kind == EmitterSpec.Particle && spec.File.Length == 0 &&
				spec.SectorDegrees == null &&
				Entity.First<PhysicsAIBehaviour>() == null &&
				(!matterActive || (_emitCosmeticParticles && !_createRealParticles && !_emitRealParticles));
			_fastCosmeticEligible = eligible;
			if (eligible) {
				_fastSaturatedInline = true;
				_fastChance = (int)v[EmitterSpec.P.Chance];
				_fastRadial = v[EmitterSpec.P.AreaMax] > 0f;
				_fastIntervalMin = (int)v[EmitterSpec.P.IntervalMin];
				_fastIntervalMax = (int)v[EmitterSpec.P.IntervalMax];
				_fastCountMin = (int)v[EmitterSpec.P.CountMin];
				_fastCountMax = (int)v[EmitterSpec.P.CountMax];
				_fastTrail = (spec.Flags & EmitterSpec.P.Trail) != 0;
				_fastTrailGap = v[EmitterSpec.P.TrailGap];
				_fastRememberCell = rememberCell;
				_fastRequiresViewCheck = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
				ParticleEmission.ComputeEmitPad(spec, out _fastOffsetLen, out _fastEmitStaticPad);
				_fastPoolIndex = GridParticleGlow.PoolIndex(spec.ParticleAppearance);
			}
			else {
				_fastSaturatedInline = false;
			}
			_fastCosmeticMatterActive = matterActive;
			_fastCosmeticEnemyDeathMatter = NoitaWorldConfig.EnemyDeathMatter;
			_fastCosmeticFieldVersion = FieldVersion;
		}
	}

	private void EmitFrame(SpellWorld w, EmitterSpec s, Emission kind, bool fromInventory, ushort real, short pull, short cosmeticPull)
	{
		bool initialTrail = !_run.Started && _run.HasTrailStart && s.Kind == EmitterSpec.Particle && s.File.Length == 0 &&
			(s.Flags & EmitterSpec.P.Trail) != 0;
		// a server's remote clients run the cosmetic ones themselves (EntityReplica): their particles are not sent
		var forward = w.Particles.Forward;
		bool forwardFire = w.Particles.ForwardFire;
		bool clearForward = !initialTrail && kind == Emission.Cosmetic && Main.netMode == NetmodeID.Server &&
			Multiplayer.EntityReplica.ClientEmitters && ReplaysRemotely(s);
		if (clearForward) {
			w.Particles.Forward = null;
			w.Particles.ForwardFire = false;
		}
		byte originFlags = InventoryOrigin;
		if (originFlags == 0 && !clearForward) {
			EmitFrameBody(w, s, kind, fromInventory, real, pull, cosmeticPull);
			return;
		}
		using var inventoryOrigin = originFlags != 0
			? Core.Cells.CellOrigin.Enter((byte)(Core.Cells.CellOrigin.Flags | originFlags))
			: default;
		try {
			EmitFrameBody(w, s, kind, fromInventory, real, pull, cosmeticPull);
		}
		finally {
			if (clearForward) {
				w.Particles.Forward = forward;
				w.Particles.ForwardFire = forwardFire;
			}
		}
	}

	private void EmitFrameBody(SpellWorld w, EmitterSpec s, Emission kind, bool fromInventory, ushort real, short pull, short cosmeticPull)
	{
		if (kind == Emission.Cosmetic && !fromInventory && s.Kind == EmitterSpec.Particle && s.File.Length == 0 &&
			_emitCosmeticParticles && !_createRealParticles && !_emitRealParticles &&
			Cells.MatterSystem.World is { } cells)
			_run.UpdateAuthoredCosmeticParticles(w, this, s, cells, cosmeticPull);
		else if (kind == Emission.Cosmetic && !fromInventory)
			_run.UpdateCosmeticParticlesDirect(w.Particles, s, NoitaScale.ToWorld(Entity), Entity.Rotation,
				cosmeticPull, DirectionRandomDeg, Entity.ScaleX, Entity.ScaleY, emitter: this);
		else
			EmitMaterialPulse(w, s, kind, fromInventory, real, pull, cosmeticPull);
	}

	private struct MaterialPulseState
	{
		internal SpellWorld World;
		internal EmitterSpec Spec;
		internal Emission Kind;
		internal bool FromInventory, OverGasAndFire, OnlyWithRoom, DrawLong, DrawOnGrid, RenderBack, Thrown;
		internal ushort Real;
		internal short Pull, CosmeticPull;
		internal CellParticles.EmitterAppearance? Appearance;
		internal float Drag, FeedScale;
		internal CellParticles SprayParticles;
		internal int Emitted, Requested, Created;
	}

	private MaterialPulseState _pulse;

	private void EmitMaterialPulse(SpellWorld w, EmitterSpec s, Emission kind, bool fromInventory, ushort real, short pull, short cosmeticPull)
	{
		if (kind == Emission.Create && !fromInventory) {
			_run.UpdateCreatedCells(w, this, s, real);
			return;
		}
		EnsureMaterialFields();
		bool overGasAndFire = !CollideWithGasAndFire, onlyWithRoom = _emitOnlyIfSpace;
		bool drawLong = (s.Raster & ParticleShot.DrawLong) != 0;
		bool drawOnGrid = (s.Raster & ParticleShot.DrawOnGrid) != 0;
		bool renderBack = _renderBack;
		bool thrown = _emitRealParticles;
		bool trail = (s.Flags & EmitterSpec.P.Trail) != 0;
		if (kind == Emission.Real && thrown && trail && !fromInventory && Main.netMode == NetmodeID.Server &&
			(!_run.Started || w.Frame % 6 == 0) && Entity.First<ProjectileBehaviour>() != null &&
			Entity.First<VelocityBehaviour>() is { } carrier)
			Multiplayer.WorldReplication.PrefetchMaterialTrail(Entity, carrier.Velocity);
		if (kind == Emission.Real && thrown && !fromInventory && !onlyWithRoom && trail &&
			string.IsNullOrEmpty(s.File) && Emitted == null && VomitPowderBudget <= 0) {
			_run.UpdateRealTrailParticles(w, this, s, real, pull, renderBack, _cachedRealAppearance);
			return;
		}
		// Only the space-checked throw sets the placement deadline. The native pass supplies ARGB to the carried cell.
		CellParticles.EmitterAppearance? appearance = kind == Emission.Real ? _cachedRealAppearance : null;
		float drag = s.Values[EmitterSpec.P.Drag];
		var sprayLoop = fromInventory && kind == Emission.Real && NativeAudioSystem.CanPublish
			? Entity.First("AudioLoopComponent", tag: "sound_spray") as AudioLoopComponent : null;
		CellParticles sprayParticles = sprayLoop == null ? null : Cells.MatterSystem.World?.Particles;
		Func<ParticleEmitterBehaviour, int, float> feed = fromInventory
			? (sprayParticles == null ? static (self, c) => self.Feed(c) : static (self, c) => self.SamplePulseFeed(c))
			: null;
		// The native pass prices an inventory pulse, then calls the same sampler as a thrown trail.
		bool bottleLeak = fromInventory && !trail && _b2Force == 0f &&
			Entity.First("PotionComponent", includeDisabled: true) != null;

		var previousPulse = _pulse;
		_pulse = new MaterialPulseState {
			World = w, Spec = s, Kind = kind, FromInventory = fromInventory,
			OverGasAndFire = overGasAndFire, OnlyWithRoom = onlyWithRoom,
			DrawLong = drawLong, DrawOnGrid = drawOnGrid, RenderBack = renderBack, Thrown = thrown,
			Real = real, Pull = pull, CosmeticPull = cosmeticPull, Appearance = appearance,
			Drag = drag, SprayParticles = sprayParticles
		};
		int emitted, requested, created;
		float feedScale;
		try {
			if (kind == Emission.Real && thrown && string.IsNullOrEmpty(s.File) &&
				(bottleLeak || (!fromInventory && !onlyWithRoom && trail)))
				_run.UpdateCellParticles(w, this, s, this, static (self, position, velocity) => self.EmitMaterialPoint(position, velocity, 0f), feed);
			else
				_run.Update(s, NoitaScale.ToWorld(Entity), Entity.Rotation, this,
					static (self, p, vel, life) => self.EmitMaterialPoint(p, vel, life),
					prepareState: feed, directionRandomDeg: DirectionRandomDeg, scaleX: Entity.ScaleX, scaleY: Entity.ScaleY);
			emitted = _pulse.Emitted;
			requested = _pulse.Requested;
			created = _pulse.Created;
			feedScale = _pulse.FeedScale;
		}
		finally {
			_pulse = previousPulse;
		}

		if (fromInventory && emitted > 0)
			Entity.First<MaterialInventoryBehaviour>()?.Drain(_fedName, emitted);

		// The native pass uses actual real births and the feed's fill and density before the debit.
		if (created > 0 && requested > 0 && feedScale > 0 && float.IsFinite(feedScale))
			sprayLoop.Drive((float)created / requested * feedScale, 0);
	}

	private float SamplePulseFeed(int count)
	{
		_pulse.Requested = count;
		_pulse.FeedScale = Feed(count);
		return _pulse.FeedScale;
	}

	private void EmitMaterialPoint(Vector2 p, Vector2 vel, float life)
	{
		ref var ps = ref _pulse;
		Emitted?.Invoke(this, p);
		ushort m = ps.FromInventory ? _fed : ps.Real;
		if (ps.Kind == Emission.Create) {
			Cells.Matter.CreateAt(p, m, ps.OverGasAndFire);
			ps.Emitted++;
		}
		else if (ps.Kind == Emission.Real) {
			if (!ps.Thrown || !ps.OnlyWithRoom || Cells.Matter.Roomy(p)) {
				bool barrelWater = ps.FromInventory && global::NoitaWorld.Content.World.NaturalWaterBarrel.IsOwned(Entity) && m == Cells.Matter.Id("water");
				int landingOwner = VomitPowderBudget > 0 ? VomitOwner?.Id ?? 0 : 0;
				int before = ps.SprayParticles?.Count ?? 0;
				bool accepted = Cells.Matter.EmitOne(p + new Vector2(NoitaScale.Px / 2f), NoitaScale.VelToWorld(vel), m,
					useMaterialAlpha: false, drag: ps.Drag,
					airForce: ps.Spec.Values[EmitterSpec.P.AirForce], airScale: ps.Spec.Values[EmitterSpec.P.AirScale], bounces: true,
					pull: ps.Pull, drawLong: ps.DrawLong, drawOnGrid: ps.DrawOnGrid, thrown: ps.Thrown, bounded: !ps.Thrown,
					barrelWater: barrelWater, landingOwner: landingOwner, renderBack: ps.RenderBack, emitter: ps.Appearance);
				if (landingOwner != 0 && accepted)
					VomitPowderBudget--;
				if (ps.SprayParticles?.Count > before)
					ps.Created++;
				if (!barrelWater || accepted) ps.Emitted++;
			}
		}
		else {
			ParticleEmission.Cosmetic(ps.World.Particles, ps.Spec, p, vel, life, ps.CosmeticPull,
				cellType: ps.FromInventory ? Particles.MaterialCellType(_fedName) : ps.Spec.CellType);
			ps.Emitted++;
		}
	}

	// the material an inventory emitter sprays now, kept while the inventory has enough of it
	private string _fedName;
	private ushort _fed;

	/// <summary>
	/// An emission of an emitter fed from the entity's MaterialInventoryComponent (use_material_inventory): the
	/// material it sprays stays while the inventory holds at least <paramref name="count"/> of it, else the lightest
	/// (lowest density) of those that do; how full the inventory still is against mMaterialInventoryMax (the count
	/// when the leak opened) scales b2_force's push on the entity's bodies and, with 4 / the material's density, the
	/// particles' speed. Below 0: nothing to spray.
	/// </summary>
	private float Feed(int count)
	{
		var inv = Entity.First<MaterialInventoryBehaviour>();
		double left = 0;
		if (inv != null)
			(_fedName, left) = inv.Pick(_fedName, count);
		else
			_fedName = null;
		_fed = _fedName == null ? (ushort)0 : Cells.Matter.Id(_fedName);
		int max = I("mMaterialInventoryMax");
		float full = max > 0 ? (float)(left / max) : 1f;
		if (F("b2_force") is var push and not 0)
			Push(push * full);
		if (_fed == 0)
			return -1;
		float density = Cells.MatterSystem.Rules is { } rules && _fed < rules.Table.Density.Length ? rules.Table.Density[_fed] : 0;
		return density != 0 ? (4f / density) * full : full;
	}

	/// <summary>
	/// b2_force: every emission pushes each of the entity's Box2D bodies against a velocity drawn from the emitter's
	/// ranges, at a point drawn from its offsets, both turned by the entity's rotation (Box2D ApplyForce).
	/// </summary>
	private void Push(float scale)
	{
		float cos = MathF.Cos(Entity.Rotation), sin = MathF.Sin(Entity.Rotation);
		Vec2 off = V("offset");
		foreach (string type in BodyTypes) {
			if (Entity.First(type) is not PhysicsBodyBehaviour body)
				continue;
			float vx = R.Float(F("x_vel_min"), F("x_vel_max")) * Entity.ScaleX, vy = R.Float(F("y_vel_min"), F("y_vel_max")) * Entity.ScaleY;
			float lx = R.Float(F("x_pos_offset_min"), F("x_pos_offset_max")) + off.X * Entity.ScaleX;
			float ly = R.Float(F("y_pos_offset_min"), F("y_pos_offset_max")) + off.Y * Entity.ScaleY;
			var at = new Vector2(Entity.X + lx * cos - ly * sin, Entity.Y + lx * sin + ly * cos);
			body.ApplyForceAt(-scale * (vx * cos - vy * sin), -scale * (vx * sin + vy * cos), at);
		}
	}

	private static readonly string[] BodyTypes = { "PhysicsBodyComponent", "PhysicsBody2Component" };
}

/// <summary>
/// The emission of a particle emitter from its numbers (<see cref="EmitterSpec"/>): its interval, chance, count, trail,
/// area and offsets, or its image animation. The owner's component and a remote client's copy of it run this same code.
/// </summary>
public sealed partial class ParticleEmission
{
	internal partial struct State
	{
		internal UnifiedRandom CastRandom;
		internal ImageAnimation Image;
		internal ImageEmitterOcclusion Occlusion;
		internal Particles PullIn;
		internal Core.Cells.GridEmitterTrailCell LastGridTrailCell;
		internal Vector2 Last;
		internal int Timer;
		internal float Time;
		private short _pullPlusOne;
		internal bool HasLast;
		internal bool ImageLoaded;

		public readonly bool Done => Time < 0;
		public readonly bool Started => ImageLoaded;
		internal readonly bool HasTrailStart => HasLast;
		internal readonly Vector2 TrailLast => Last;
		internal readonly bool TimerZeroReady => !Done && Timer <= 0;
		internal void SetTimer(int timer) => Timer = timer;
		internal void ResetTimerZero() => Timer = 0;

		internal void EnsureImageNull()
		{
			if (!ImageLoaded) {
				ImageLoaded = true;
				Image = null;
			}
		}

		internal void StartTrail(Vector2 position) => (Last, HasLast) = (position, true);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal bool WaitForNextPulse(bool stopAfterImage = true)
		{
			if (stopAfterImage && Time < 0) return true;
			if (Timer <= 0) return false;
			Timer--;
			return true;
		}

		public short Attractor(Particles particles, Vector2 at, float force)
		{
			if (force <= 0 || particles == null)
				return -1;
			if (!ReferenceEquals(PullIn, particles)) {
				PullIn = particles;
				_pullPlusOne = (short)(particles.NewAttractor() + 1);
			}
			short pull = (short)(_pullPlusOne - 1);
			particles.SetAttractor(pull, at, force);
			return pull;
		}

		public void Join(EmitterSpec s, long ticks)
		{
			if (ImageLoaded || string.IsNullOrEmpty(s.File))
				return;
			ImageLoaded = true;
			Image = ImageAnimation.Load(s.File);
			if (Image == null)
				return;
			float[] v = s.Values;
			float interval = Math.Max(1, (v[EmitterSpec.P.IntervalMin] + v[EmitterSpec.P.IntervalMax]) * 0.5f);
			long pulses = ticks <= 0 ? 0 : 1 + (long)((ticks - 1) / (double)interval);
			Time = EmitterImageClock.Seek(v[EmitterSpec.P.Phase] * Image.LastFrame, v[EmitterSpec.P.Speed],
				Image.LastFrame, (s.Flags & EmitterSpec.P.Loop) != 0, pulses);
		}

		public void Update(EmitterSpec s, Vector2 origin, float rotation, Action<Vector2, Vector2, float> emit,
			Func<int, float> prepare = null, float directionRandomDeg = 0f, float scaleX = 1f, float scaleY = 1f, UnifiedRandom random = null) =>
			Update(s, origin, rotation, emit, null, prepare, directionRandomDeg, scaleX, scaleY, random);

		internal void Update(EmitterSpec s, Vector2 origin, float rotation, Action<Vector2, Vector2, float> emit,
			Func<Vector2, Vector2, bool> imageClear, Func<int, float> prepare = null, float directionRandomDeg = 0f,
			float scaleX = 1f, float scaleY = 1f, UnifiedRandom random = null) =>
			Update(s, origin, rotation, emit, static (callback, position, velocity, life) => callback(position, velocity, life),
				imageClear, prepare, directionRandomDeg, scaleX, scaleY, random);

		internal void StepOffscreenDirectCosmetic(float originX, float originY, int imin, int imax,
			int cmin, int cmax, float chance, bool trail, float trailGap)
		{
			EnsureImageNull();
			UnifiedRandom random = (Main.netMode != NetmodeID.SinglePlayer ? CastEvents.Current : null) is { } cause
				? CastRandom ??= new UnifiedRandom(unchecked((int)cause.RandomSeed(0)))
				: Main.rand;
			Timer = (imin >= imax ? imin : random.Next(imin, imax + 1)) - 1;
			if (chance < 100 && random.NextFloat(100) > chance)
				return;
			int rolled = cmin >= cmax ? cmin : random.Next(cmin, cmax + 1);
			if (rolled < 1)
				return;
			if (trail) {
				int count;
				if (!HasLast || trailGap <= 0f)
					count = Math.Min(rolled, EmitterCount.MaxParticles);
				else {
					float dx = originX - Last.X / NoitaScale.Px, dy = originY - Last.Y / NoitaScale.Px;
					count = (int)Math.Min(EmitterCount.MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / trailGap));
				}
				if (count > 0)
					StartTrail(NoitaScale.ToWorld(originX, originY));
			}
		}

		internal void EmitFastDirectCosmetic(Particles particles, EmitterSpec s, Vector2 origin, float rotation,
			float directionRandomDeg, float scaleX, float scaleY)
		{
			UnifiedRandom random = Main.rand;
			float[] v = s.Values;
			int imin = (int)v[EmitterSpec.P.IntervalMin], imax = (int)v[EmitterSpec.P.IntervalMax];
			Timer = random.Next(imin, Math.Max(imin, imax) + 1) - 1;
			float chance = v[EmitterSpec.P.Chance];
			if (chance < 100 && random.NextFloat(100) > chance)
				return;
			int cmin = (int)v[EmitterSpec.P.CountMin];
			int rolled = random.Next(cmin, Math.Max(cmin, (int)v[EmitterSpec.P.CountMax]) + 1);
			Vector2 last = Last / NoitaScale.Px, now = origin / NoitaScale.Px;
			var (count, x0, y0, sx, sy) = EmitterCount.Plan(rolled, (s.Flags & EmitterSpec.P.Trail) != 0 && HasLast,
				last.X, last.Y, now.X, now.Y, v[EmitterSpec.P.TrailGap]);
			if (count > 0)
				StartTrail(origin);
			if (count <= 0)
				return;
			(float sin, float cos) = MathF.SinCos(rotation);
			float jitter = float.IsFinite(directionRandomDeg) ? MathHelper.ToRadians(MathF.Abs(directionRandomDeg)) : 0f;
			Vector2 offset = Turn(new Vector2(v[EmitterSpec.P.OffsetX], v[EmitterSpec.P.OffsetY]), cos, sin) * NoitaScale.Px;
			Vector2 at = new Vector2(x0, y0) * NoitaScale.Px + offset, step = new Vector2(sx, sy) * NoitaScale.Px;
			float posXMin = v[EmitterSpec.P.PosXMin], posXMax = v[EmitterSpec.P.PosXMax] + 1e-6f;
			float posYMin = v[EmitterSpec.P.PosYMin], posYMax = v[EmitterSpec.P.PosYMax] + 1e-6f;
			float velXMin = v[EmitterSpec.P.VelXMin], velXMax = v[EmitterSpec.P.VelXMax];
			float velYMin = v[EmitterSpec.P.VelYMin], velYMax = v[EmitterSpec.P.VelYMax];
			float lifeMin = v[EmitterSpec.P.LifeMin], lifeMax = v[EmitterSpec.P.LifeMax];
			float areaMin = v[EmitterSpec.P.AreaMin], areaMax = v[EmitterSpec.P.AreaMax];
			float away = v[EmitterSpec.P.Away];
			var batch = particles.BeginDirectCosmeticBatch(s);
			for (int i = 0; i < count; i++, at += step) {
				Vector2 p = at + Turn(new Vector2(random.NextFloat(posXMin, posXMax), random.NextFloat(posYMin, posYMax)), cos, sin) * NoitaScale.Px;
				Vector2 vel;
				if (jitter > 0f) {
					float y = InclusiveRange(random, velYMin, velYMax) * scaleY;
					float x = InclusiveRange(random, velXMin, velXMax) * scaleX;
					var (turnSin, turnCos) = MathF.SinCos(rotation + InclusiveRange(random, -jitter, jitter));
					vel = new Vector2(x * turnCos - y * turnSin, x * turnSin + y * turnCos);
				}
				else {
					vel = Turn(new Vector2(random.NextFloat(velXMin, velXMax + 1e-6f),
						random.NextFloat(velYMin, velYMax + 1e-6f)), cos, sin);
				}
				if (areaMax > 0f) {
					float ang = random.NextFloat(MathHelper.TwoPi);
					float rad = random.NextFloat(areaMin, areaMax);
					Vector2 off = new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * rad;
					p += off * NoitaScale.Px;
					if (jitter == 0f && away != 0f && off != Vector2.Zero)
						vel += Vector2.Normalize(off) * away;
				}
				if (jitter > 0f && away != 0f && p != origin)
					vel += Vector2.Normalize(p - origin) * away;
				float life = NoitaScale.SecondsToTicks(random.NextFloat(lifeMin, lifeMax));
				batch.Emit(p, vel, life);
			}
		}

		internal void UpdateCosmeticParticlesDirect(Particles particles, EmitterSpec s, Vector2 origin, float rotation,
			short pull, float directionRandomDeg = 0f, float scaleX = 1f, float scaleY = 1f, ParticleEmitterBehaviour emitter = null)
		{
			if (!Main.dedServ && ParticleEmitterBehaviour.Emitted == null && s.Kind == EmitterSpec.Particle &&
				s.File.Length == 0 && (s.Flags & EmitterSpec.P.NoCollide) == 0) {
				ComputeEmitPad(s, out float offLen, out float staticPad);
				float pad = offLen * MathF.Max(MathF.Abs(scaleX), MathF.Abs(scaleY)) + staticPad;
				float originX = origin.X / NoitaScale.Px, originY = origin.Y / NoitaScale.Px;
				if (IsOffscreenNoita(particles.CurrentEmissionView(), originX, originY,
					(s.Flags & EmitterSpec.P.Trail) != 0 && HasLast, Last.X / NoitaScale.Px, Last.Y / NoitaScale.Px, pad)) {
					PrepareImage(s);
					if (WaitForNextPulse())
						return;
					float[] v = s.Values;
					StepOffscreenDirectCosmetic(originX, originY,
						(int)v[EmitterSpec.P.IntervalMin], (int)v[EmitterSpec.P.IntervalMax],
						(int)v[EmitterSpec.P.CountMin], (int)v[EmitterSpec.P.CountMax],
						v[EmitterSpec.P.Chance], (s.Flags & EmitterSpec.P.Trail) != 0, v[EmitterSpec.P.TrailGap]);
					return;
				}
			}
			Update(s, origin, rotation, new DirectCosmeticContext(particles, s, pull, emitter), EmitDirectCosmeticCallback,
				directionRandomDeg: directionRandomDeg, scaleX: scaleX, scaleY: scaleY);
		}

		internal void Update<T>(EmitterSpec s, Vector2 origin, float rotation, T context, Action<T, Vector2, Vector2, float> emit,
			Func<Vector2, Vector2, bool> imageClear = null, Func<int, float> prepare = null, float directionRandomDeg = 0f,
			float scaleX = 1f, float scaleY = 1f, UnifiedRandom random = null, Func<T, int, float> prepareState = null)
		{
			random ??= (Main.netMode != NetmodeID.SinglePlayer ? CastEvents.Current : null) is { } cause
				? CastRandom ??= new UnifiedRandom(unchecked((int)cause.RandomSeed(0)))
				: Main.rand;
			float[] v = s.Values;
			float cos = MathF.Cos(rotation), sin = MathF.Sin(rotation);
			float jitter = float.IsFinite(directionRandomDeg) ? MathHelper.ToRadians(MathF.Abs(directionRandomDeg)) : 0f;
			Vector2 offset = Turn(new Vector2(v[EmitterSpec.P.OffsetX], v[EmitterSpec.P.OffsetY]), cos, sin) * NoitaScale.Px;
			Vector2 pos = origin + offset;
			PrepareImage(s);
			if (WaitForNextPulse())
				return;
			int imin = (int)v[EmitterSpec.P.IntervalMin], imax = (int)v[EmitterSpec.P.IntervalMax];
			Timer = random.Next(imin, Math.Max(imin, imax) + 1) - 1;
			float chance = v[EmitterSpec.P.Chance];
			if (Image == null && chance < 100 && random.NextFloat(100) > chance)
				return;
			float speed = 1f;
			var ctx = new EmitContext<T> {
				Random = random, Values = v, Spec = s, Origin = origin, Rotation = rotation, Cos = cos, Sin = sin,
				Jitter = jitter, ScaleX = scaleX, ScaleY = scaleY, Speed = speed, Chance = chance,
				LifeMin = v[EmitterSpec.P.LifeMin], LifeMax = v[EmitterSpec.P.LifeMax],
				AreaMin = v[EmitterSpec.P.AreaMin], AreaMax = v[EmitterSpec.P.AreaMax], Away = v[EmitterSpec.P.Away],
				Context = context, Emit = emit, ImageClear = imageClear,
			};

			if (Image != null) {
				if ((prepare == null && prepareState == null) || (speed = prepareState != null ? prepareState(context, 1) : prepare(1)) >= 0) {
					ctx.Speed = speed;
					var (first, last) = EmitterImageClock.Advance(ref Time, v[EmitterSpec.P.Speed], Image.LastFrame,
						(s.Flags & EmitterSpec.P.Loop) != 0);
					if (first <= last) {
						Vector2 jitterOffset = new(InclusiveRange(random, v[EmitterSpec.P.PosXMin], v[EmitterSpec.P.PosXMax]),
							InclusiveRange(random, v[EmitterSpec.P.PosYMin], v[EmitterSpec.P.PosYMax]));
						EmitImage(ref ctx, Image, pos + Turn(jitterOffset, cos, sin) * NoitaScale.Px, first, last);
					}
				}
			}
			else {
				int cmin = (int)v[EmitterSpec.P.CountMin];
				int rolled = random.Next(cmin, Math.Max(cmin, (int)v[EmitterSpec.P.CountMax]) + 1);
				if ((prepare == null && prepareState == null) || (speed = prepareState != null ? prepareState(context, rolled) : prepare(rolled)) >= 0) {
					ctx.Speed = speed;
					// The native trail interpolates raw entity positions, then rotates its current offset at each sample.
					Vector2 last = Last / NoitaScale.Px, now = origin / NoitaScale.Px;
					var (count, x0, y0, sx, sy) = EmitterCount.Plan(rolled, (s.Flags & EmitterSpec.P.Trail) != 0 && HasLast, last.X, last.Y, now.X, now.Y,
						v[EmitterSpec.P.TrailGap]);
					if (count > 0)
						StartTrail(origin);
					Vector2 at = new Vector2(x0, y0) * NoitaScale.Px + offset, step = new Vector2(sx, sy) * NoitaScale.Px;
					for (int i = 0; i < count; i++, at += step)
						EmitParticle(ref ctx, at + Turn(new Vector2(random.NextFloat(v[EmitterSpec.P.PosXMin], v[EmitterSpec.P.PosXMax] + 1e-6f),
							random.NextFloat(v[EmitterSpec.P.PosYMin], v[EmitterSpec.P.PosYMax] + 1e-6f)), cos, sin) * NoitaScale.Px);
				}
			}
		}
	}

	internal State _state;

	private int _timer { get => _state.Timer; set => _state.Timer = value; }
	private Vector2 _last { get => _state.Last; set => _state.Last = value; }
	private bool _hasLast { get => _state.HasLast; set => _state.HasLast = value; }
	private ImageAnimation _image { get => _state.Image; set => _state.Image = value; }
	private bool _imageLoaded { get => _state.ImageLoaded; set => _state.ImageLoaded = value; }
	private float _time { get => _state.Time; set => _state.Time = value; }
	private Core.Cells.ImageEmitterOcclusion _occlusion { get => _state.Occlusion; set => _state.Occlusion = value; }

	/// <summary>Its image animation played once and does not loop.</summary>
	public bool Done => _state.Done;

	/// <summary>It has run at least one update.</summary>
	public bool Started => _state.Started;

	internal bool HasTrailStart => _state.HasTrailStart;
	internal Vector2 TrailLast => _state.TrailLast;
	internal bool TimerZeroReady => _state.TimerZeroReady;
	internal void SetTimer(int timer) => _state.SetTimer(timer);
	internal void ResetTimerZero() => _state.ResetTimerZero();
	internal void EnsureImageNull() => _state.EnsureImageNull();
	internal void StartTrail(Vector2 position) => _state.StartTrail(position);
	internal bool WaitForNextPulse(bool stopAfterImage = true) => _state.WaitForNextPulse(stopAfterImage);

	/// <summary>An emitter image's emitting pixels, ordered by emission time.</summary>
	internal sealed class ImageAnimation
	{
		public ImageEmitterPoint[] Points;
		public int LastFrame;
		/// <summary>The pixels emitting at time t are First[t] .. First[t + 1] - 1.</summary>
		public int[] First;

		private static readonly Dictionary<string, ImageAnimation> Cache = new();

		public static ImageAnimation Load(string file)
		{
			lock (Cache) {
				if (Cache.TryGetValue(file, out ImageAnimation known))
					return known;
				ImageAnimation animation = null;
				if (NoitaRuntime.Image(file) is { Width: > 0 } img) {
					var source = new List<ImageEmitterPoint>();
					for (int y = 0; y < img.Height; y++)
						for (int x = 0; x < img.Width; x++) {
							int i = (y * img.Width + x) * 4;
							byte red = img.Rgba[i];
							if (red != 0)
								source.Add(new(x - img.Width * 0.5f, y - img.Height * 0.5f, red, img.Rgba[i + 1]));
						}
					var points = source.ToArray();
					ImageEmitterOrder.Sort(points);
					int lastFrame = points.Length == 0 ? 0 : points[^1].Frame;
					var first = new int[lastFrame + 2];
					int k = 0;
					for (int t = 0; t <= lastFrame; t++) {
						first[t] = k;
						while (k < points.Length && points[k].Frame == t) k++;
					}
					first[lastFrame + 1] = k;
					animation = new ImageAnimation { Points = points, LastFrame = lastFrame, First = first };
				}
				return Cache[file] = animation;
			}
		}
	}

	/// <summary>A cosmetic particle of the emitter into a particle system (velocity in Noita px/s, life in ticks).</summary>
	/// <summary>
	/// A cosmetic particle: with cosmetic_force_create 0 only where its start cell is empty; with collide_with_grid it
	/// stops at the ground.
	/// </summary>
	/// <param name="pull">Its attractor slot in <paramref name="particles"/> (<see cref="Attractor"/>), −1 for none.</param>
	public static void Cosmetic(Particles particles, EmitterSpec s, Vector2 p, Vector2 vel, float life, short pull = -1,
		uint? packedColor = null, bool continuous = false, byte? cellType = null)
	{
		if (s.Kind == EmitterSpec.Fire) {
			particles.EmitFire(p, vel, new Color { PackedValue = s.Color });
			return;
		}
		if ((s.Flags & EmitterSpec.P.OnlyInEmpty) != 0 && !Cells.Matter.Empty(p))
			return;
		particles.Emit(p, NoitaScale.VelToWorld(vel), new Color { PackedValue = packedColor ?? s.Color }, life, s.Values[EmitterSpec.P.Gravity],
			(s.Flags & EmitterSpec.P.Glow) != 0, (s.Flags & EmitterSpec.P.Fade) != 0, drag: s.Values[EmitterSpec.P.Drag],
			collide: (s.Flags & EmitterSpec.P.NoCollide) == 0, airForce: s.Values[EmitterSpec.P.AirForce], airScale: s.Values[EmitterSpec.P.AirScale],
			pull: pull, noitaAlpha: true, drawLong: (s.Raster & ParticleShot.DrawLong) != 0, drawOnGrid: (s.Raster & ParticleShot.DrawOnGrid) != 0,
			appearance: s.ParticleAppearance, continuous: continuous, cellType: cellType ?? s.CellType);
	}

	/// <summary>
	/// The attractor its cosmetic particles in <paramref name="particles"/> carry (a slot taken the first time), set to
	/// <paramref name="at"/> (world px; the entity's position) and <paramref name="force"/>; −1 when the force is not above 0.
	/// </summary>
	public short Attractor(Particles particles, Vector2 at, float force) => _state.Attractor(particles, at, force);

	/// <summary>
	/// Start a remote image at its estimated pulse age, without emitting the times it missed.
	/// </summary>
	public void Join(EmitterSpec s, long ticks) => _state.Join(s, ticks);

	/// <summary>
	/// One frame of the emitter at <paramref name="origin"/> (its entity's position, world px); <paramref
	/// name="emit"/> gets each particle's position (world px), velocity (Noita px/s) and life (ticks). As in Noita,
	/// the entity's rotation turns the emitter's offset, each particle's random position offset and its velocity.
	/// <paramref name="prepare"/> runs on an emitting frame with the rolled count, before any particle: it gives the
	/// velocity's multiplier, or below 0 to emit nothing this time (an emitter fed from a material inventory).
	/// </summary>
	public void Update(EmitterSpec s, Vector2 origin, float rotation, Action<Vector2, Vector2, float> emit,
		Func<int, float> prepare = null, float directionRandomDeg = 0f, float scaleX = 1f, float scaleY = 1f, UnifiedRandom random = null) =>
		_state.Update(s, origin, rotation, emit, prepare, directionRandomDeg, scaleX, scaleY, random);

	internal void Update(EmitterSpec s, Vector2 origin, float rotation, Action<Vector2, Vector2, float> emit,
		Func<Vector2, Vector2, bool> imageClear, Func<int, float> prepare = null, float directionRandomDeg = 0f,
		float scaleX = 1f, float scaleY = 1f, UnifiedRandom random = null) =>
		_state.Update(s, origin, rotation, emit, imageClear, prepare, directionRandomDeg, scaleX, scaleY, random);

	private readonly record struct DirectCosmeticContext(Particles Particles, EmitterSpec Spec, short Pull, ParticleEmitterBehaviour Emitter);
	private static readonly Action<DirectCosmeticContext, Vector2, Vector2, float> EmitDirectCosmeticCallback = static (ctx, position, velocity, life) => {
		ParticleEmitterBehaviour.Emitted?.Invoke(ctx.Emitter, position);
		Cosmetic(ctx.Particles, ctx.Spec, position, velocity, life, ctx.Pull, cellType: ctx.Spec.CellType);
	};

	internal void StepOffscreenDirectCosmetic(float originX, float originY, int imin, int imax,
		int cmin, int cmax, float chance, bool trail, float trailGap) =>
		_state.StepOffscreenDirectCosmetic(originX, originY, imin, imax, cmin, cmax, chance, trail, trailGap);

	internal void UpdateCosmeticParticlesDirect(Particles particles, EmitterSpec s, Vector2 origin, float rotation,
		short pull, float directionRandomDeg = 0f, float scaleX = 1f, float scaleY = 1f, ParticleEmitterBehaviour emitter = null) =>
		_state.UpdateCosmeticParticlesDirect(particles, s, origin, rotation, pull, directionRandomDeg, scaleX, scaleY, emitter);

	private ref struct EmitContext<T>
	{
		public UnifiedRandom Random;
		public float[] Values;
		public EmitterSpec Spec;
		public Vector2 Origin;
		public float Rotation, Cos, Sin, Jitter, ScaleX, ScaleY, Speed, Chance;
		public float LifeMin, LifeMax, AreaMin, AreaMax, Away;
		public T Context;
		public Action<T, Vector2, Vector2, float> Emit;
		public Func<Vector2, Vector2, bool> ImageClear;
	}

	private static Vector2 Turn(Vector2 a, float cos, float sin) => new(a.X * cos - a.Y * sin, a.X * sin + a.Y * cos);

	private static float InclusiveRange(UnifiedRandom random, float a, float b)
	{
		float min = MathF.Min(a, b), max = MathF.Max(a, b);
		return min + (max - min) * (random.Next(32768) / 32767f);
	}

	private static void EmitParticle<T>(ref EmitContext<T> ctx, Vector2 p)
	{
		float[] v = ctx.Values;
		UnifiedRandom random = ctx.Random;
		Vector2 vel;
		if (ctx.Jitter > 0f) {
			// sample Y then X, scale along the entity axes, then turn by entity rotation plus jitter.
			float y = InclusiveRange(random, v[EmitterSpec.P.VelYMin], v[EmitterSpec.P.VelYMax]) * ctx.ScaleY;
			float x = InclusiveRange(random, v[EmitterSpec.P.VelXMin], v[EmitterSpec.P.VelXMax]) * ctx.ScaleX;
			var (turnSin, turnCos) = MathF.SinCos(ctx.Rotation + InclusiveRange(random, -ctx.Jitter, ctx.Jitter));
			vel = new Vector2(x * turnCos - y * turnSin, x * turnSin + y * turnCos) * ctx.Speed;
		}
		else {
			vel = Turn(new Vector2(random.NextFloat(v[EmitterSpec.P.VelXMin], v[EmitterSpec.P.VelXMax] + 1e-6f),
				random.NextFloat(v[EmitterSpec.P.VelYMin], v[EmitterSpec.P.VelYMax] + 1e-6f)), ctx.Cos, ctx.Sin) * ctx.Speed;
		}
		if (ctx.AreaMax > 0) {
			float ang, rad;
			if (ctx.Spec.SectorDegrees is float sector) {
				// The native radial draw samples radius before angle, with sqrt of the inclusive roll.
				rad = ctx.AreaMin + (ctx.AreaMax - ctx.AreaMin) * MathF.Sqrt(InclusiveRange(random, 0, 1));
				float half = MathHelper.ToRadians(sector) * 0.5f;
				ang = ctx.Rotation + InclusiveRange(random, -half, half);
			}
			else {
				ang = random.NextFloat(MathHelper.TwoPi);
				rad = random.NextFloat(ctx.AreaMin, ctx.AreaMax);
			}
			Vector2 off = new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * rad;
			p += off * NoitaScale.Px;
			if (ctx.Jitter == 0f && ctx.Away != 0 && off != Vector2.Zero)
				vel += Vector2.Normalize(off) * ctx.Away;
		}
		if (ctx.Jitter > 0f && ctx.Away != 0f && p != ctx.Origin)
			vel += Vector2.Normalize(p - ctx.Origin) * ctx.Away;
		float life = NoitaScale.SecondsToTicks(random.NextFloat(ctx.LifeMin, ctx.LifeMax));
		ctx.Emit(ctx.Context, p, vel, life);
	}

	private static void EmitImage<T>(ref EmitContext<T> ctx, ImageAnimation image, Vector2 centre, int first, int last)
	{
		float[] v = ctx.Values;
		UnifiedRandom random = ctx.Random;
		float probability = v[EmitterSpec.P.Probability];
		bool raytrace = (ctx.Spec.Flags & EmitterSpec.P.Raytrace) != 0;
		float rot = (ctx.Spec.Flags & EmitterSpec.P.UseRotation) != 0 ? ctx.Rotation : 0f;
		float imageCos = MathF.Cos(rot), imageSin = MathF.Sin(rot);
		for (int k = image.First[first]; k < image.First[last + 1]; k++) {
			if (ctx.Chance < 100 && random.Next(1, 101) > ctx.Chance)
				continue;
			var point = image.Points[k];
			if (random.Next(32768) / 32767f * 255f >= point.Chance * probability)
				continue;
			Vector2 p = centre + new Vector2(point.X * imageCos - point.Y * imageSin,
				point.X * imageSin + point.Y * imageCos) * NoitaScale.Px;
			if (raytrace && !(ctx.ImageClear?.Invoke(centre, p) ?? Collision.CanHitLine(centre, 1, 1, p, 1, 1)))
				continue;
			EmitParticle(ref ctx, p);
		}
	}

	internal void Update<T>(EmitterSpec s, Vector2 origin, float rotation, T context, Action<T, Vector2, Vector2, float> emit,
		Func<Vector2, Vector2, bool> imageClear = null, Func<int, float> prepare = null, float directionRandomDeg = 0f,
		float scaleX = 1f, float scaleY = 1f, UnifiedRandom random = null, Func<T, int, float> prepareState = null) =>
		_state.Update(s, origin, rotation, context, emit, imageClear, prepare, directionRandomDeg, scaleX, scaleY, random, prepareState);
}

/// <summary>
/// SpriteParticleEmitterComponent: small animated sprites (sparkles, smoke puffs). Its emission runs from its
/// numbers (<see cref="EmitterSpec"/>); remote clients run it themselves (<see cref="SpriteEmission"/>), so a
/// server does not send the sprites it makes. While it emits, the random position box grows by
/// expand_randomize_position × dt every frame; when it emits, entity_velocity_multiplier sets its velocity from the
/// entity's VelocityComponent and entity_file loads at the entity once for each particle.
/// </summary>
public sealed partial class SpriteParticleEmitterBehaviour() : NoitaComponent("SpriteParticleEmitterComponent"), IOrdered
{
	public int Order => 76;
	public override bool RunsInEntityBatch => false;
	[ThreadStatic]
	private static float[] _spriteScratch;
	private EmitterSpec _spec;
	private uint _staticSpecVersion = uint.MaxValue;
	private uint _specStaticVersion = uint.MaxValue;
	private float _authoredRotation;
	private bool _useEntityRot, _useVelRot, _isEmitting = true, _cameraBound = true, _insideHitbox;
	private float _cameraDistance = 75f;
	private float _posXMin, _posXMax, _posYMin, _posYMax;
	private Vec2 _expandRandomizePos;
	private double _nextEmitFrame;
	private string _cachedSpriteFile = "";
	private SpriteParticleLayer _cachedSpriteLayer;
	private byte _cachedBaseFlags;
	private List<SpriteEmissionHitbox> _hitboxes;
	private bool _forwardHitbox;
	private bool? _forwardShortProjectile;
	internal bool ForwardParticles { get; set; }
	private bool ForwardOnly => ForwardParticles || _forwardHitbox || _forwardShortProjectile == true;

	/// <summary>Entities its entity_file loaded so far (tests).</summary>
	public static int EntitiesLoaded;

	private void EnsureStaticFields()
	{
		if (!HasDirectFieldBagAccess && _staticSpecVersion == FieldVersion)
			return;
		_authoredRotation = F("rotation");
		_useEntityRot = B("use_rotation_from_entity");
		_useVelRot = B("use_rotation_from_velocity_component");
		_cameraDistance = F("camera_distance", 75);
		bool emissive = B("emissive");
		_cameraBound = B("camera_bound", true);
		_cachedSpriteLayer = emissive ? SpriteParticleLayer.AfterScene :
			B("render_back") ? SpriteParticleLayer.Rear : SpriteParticleLayer.Front;
		_cachedBaseFlags = (byte)((B("additive") ? EmitterSpec.S.Additive : 0) | (emissive ? EmitterSpec.S.Emissive : 0) |
			(B("sprite_centered") ? EmitterSpec.S.Centered : 0) | (B("sprite_random_rotation") ? EmitterSpec.S.RandomRotation : 0) |
			(B("use_velocity_as_rotation") ? EmitterSpec.S.VelocityRotation : 0) | (_cameraBound ? EmitterSpec.S.CameraBound : 0) |
			(B("velocity_always_away_from_center") ? EmitterSpec.S.AwayFromCentre : 0));
		_cachedSpriteFile = S("sprite_file");
		_isEmitting = B("is_emitting", true);
		_expandRandomizePos = V("expand_randomize_position");
		_nextEmitFrame = D("mNextEmitFrame");
		_insideHitbox = B("randomize_position_inside_hitbox");
		_posXMin = F("randomize_position.min_x");
		_posXMax = F("randomize_position.max_x");
		_posYMin = F("randomize_position.min_y");
		_posYMax = F("randomize_position.max_y");
		if (!HasDirectFieldBagAccess)
			_staticSpecVersion = FieldVersion;
	}

	internal EmitterSpec Spec()
	{
		EnsureStaticFields();
		float[] v = _spriteScratch ??= new float[EmitterSpec.S.Count];
		if (!HasDirectFieldBagAccess && _spec != null && _specStaticVersion == FieldVersion) {
			Array.Copy(_spec.Values, v, EmitterSpec.S.Count);
		}
		else {
			Vec2 vel = V("velocity"), grav = V("gravity");
			Vec2 scale = Get("scale") is Vec2 authoredScale ? authoredScale : new(1, 1);
			v[EmitterSpec.S.IntervalMin] = I("emission_interval_min_frames", 5);
			v[EmitterSpec.S.IntervalMax] = I("emission_interval_max_frames", 10);
			v[EmitterSpec.S.CountMin] = I("count_min", 1);
			v[EmitterSpec.S.CountMax] = I("count_max", 1);
			v[EmitterSpec.S.VelX] = vel.X;
			v[EmitterSpec.S.VelY] = vel.Y;
			v[EmitterSpec.S.GravityY] = grav.Y;
			Vec2 scaleVel = V("scale_velocity");
			v[EmitterSpec.S.Scale] = scale.X;
			v[EmitterSpec.S.ScaleY] = scale.Y;
			v[EmitterSpec.S.ScaleVel] = scaleVel.X;
			v[EmitterSpec.S.ScaleVelY] = scaleVel.Y;
			v[EmitterSpec.S.ScaleXMin] = F("randomize_scale.min_x");
			v[EmitterSpec.S.ScaleXMax] = F("randomize_scale.max_x");
			v[EmitterSpec.S.ScaleYMin] = F("randomize_scale.min_y");
			v[EmitterSpec.S.ScaleYMax] = F("randomize_scale.max_y");
			v[EmitterSpec.S.Slowdown] = F("velocity_slowdown");
			v[EmitterSpec.S.Lifetime] = F("lifetime", 0);
			Vec2 lifeRange = V("randomize_lifetime");
			v[EmitterSpec.S.LifeMin] = lifeRange.X;
			v[EmitterSpec.S.LifeMax] = lifeRange.Y;
			v[EmitterSpec.S.R] = F("color.r", 1);
			v[EmitterSpec.S.G] = F("color.g", 1);
			v[EmitterSpec.S.B] = F("color.b", 1);
			v[EmitterSpec.S.A] = F("color.a", 1);
			v[EmitterSpec.S.DR] = F("color_change.r");
			v[EmitterSpec.S.DG] = F("color_change.g");
			v[EmitterSpec.S.DB] = F("color_change.b");
			v[EmitterSpec.S.DA] = F("color_change.a");
			v[EmitterSpec.S.PosXMin] = _posXMin;
			v[EmitterSpec.S.PosXMax] = _posXMax;
			v[EmitterSpec.S.PosYMin] = _posYMin;
			v[EmitterSpec.S.PosYMax] = _posYMax;
			v[EmitterSpec.S.VelXMin] = F("randomize_velocity.min_x");
			v[EmitterSpec.S.VelXMax] = F("randomize_velocity.max_x");
			v[EmitterSpec.S.VelYMin] = F("randomize_velocity.min_y");
			v[EmitterSpec.S.VelYMax] = F("randomize_velocity.max_y");
			Vec2 rotationRange = V("randomize_rotation");
			v[EmitterSpec.S.RotMin] = F("randomize_rotation.min", rotationRange.X);
			v[EmitterSpec.S.RotMax] = F("randomize_rotation.max", rotationRange.Y);
			v[EmitterSpec.S.AngularVel] = F("angular_velocity");
			Vec2 angularRange = V("randomize_angular_velocity"), alphaRange = V("randomize_alpha"), animationRange = V("randomize_animation_speed_coeff");
			v[EmitterSpec.S.AngularMin] = angularRange.X;
			v[EmitterSpec.S.AngularMax] = angularRange.Y;
			v[EmitterSpec.S.AlphaMin] = alphaRange.X;
			v[EmitterSpec.S.AlphaMax] = alphaRange.Y;
			v[EmitterSpec.S.AnimMin] = animationRange.X;
			v[EmitterSpec.S.AnimMax] = animationRange.Y;
			v[EmitterSpec.S.Delay] = F("delay");
			v[EmitterSpec.S.CameraDistance] = _cameraDistance;
			if (!HasDirectFieldBagAccess)
				_specStaticVersion = FieldVersion;
		}
		// the starting turn: its rotation, the entity's, then its VelocityComponent's direction (0 at rest)
		float rotation = _authoredRotation;
		if (_useEntityRot)
			rotation = Entity?.Rotation ?? 0;
		if (_useVelRot && Entity?.First<VelocityBehaviour>() is { } moving)
			rotation = moving.Velocity == Vector2.Zero ? 0 : MathF.Atan2(moving.Velocity.Y, moving.Velocity.X);
		v[EmitterSpec.S.Rotation] = rotation;
		// the random box scales with the root entity
		v[EmitterSpec.S.BoxScaleX] = Entity?.Root.ScaleX ?? 1;
		v[EmitterSpec.S.BoxScaleY] = Entity?.Root.ScaleY ?? 1;
		// The compact replica can express one enabled slot. The owner samples all slots for local and forwarded sprites.
		SpriteEmissionHitbox box = _hitboxes is { Count: 1 } ? _hitboxes[0] : default;
		v[EmitterSpec.S.HitMinX] = box.MinX;
		v[EmitterSpec.S.HitMaxX] = box.MaxX;
		v[EmitterSpec.S.HitMinY] = box.MinY;
		v[EmitterSpec.S.HitMaxY] = box.MaxY;
		SpriteParticleLayer layer = _cachedSpriteLayer;
		byte flags = (byte)(_cachedBaseFlags | (box.Enabled ? EmitterSpec.S.InsideHitbox : 0));
		string file = _cachedSpriteFile;
		return ParticleEmitterBehaviour.InternSpec(ref _spec, EmitterSpec.Sprite, file, (uint)layer, flags, 0, 0, 0, null, 0, v);
	}

	private void RefreshHitboxes(SpellWorld w, Vector2 pos, out Vector2 pivot, out float angle)
	{
		pivot = pos;
		angle = Entity.Rotation;
		_forwardHitbox = false;
		if (_insideHitbox) {
			NoitaEntity root = Entity.Root;
			bool nativePlayer = (root is PlayerProxy or CastActor { PlayerActor: true }) && InheritTransformBehaviour.UsesNativePlayerAnchor(Entity.FilePath);
			_hitboxes ??= new();
			// These status particles use the same stock body coordinates as their attachment point.
			if (nativePlayer && _hitboxes.Count == 0 && w.Factory.Xml.Load(WitchSprite.EntityFile) is { } definition)
				SpriteEmissionHitboxes.ReadAuthored(definition, _hitboxes);
			if (!nativePlayer || _hitboxes.Count == 0) SpriteEmissionHitboxes.Read(root, _hitboxes);
			pivot = nativePlayer ? pos : NoitaScale.ToWorld(root);
			angle = root.Rotation;
			// A spec has only the emitter transform and one enabled hitbox. In the other cases send the actual sprites.
			_forwardHitbox = _hitboxes.Count > 1 || _hitboxes.Count == 1 && !_hitboxes[0].Enabled ||
				angle != Entity.Rotation || angle != 0f && pivot != pos;
		}
		else
			_hitboxes?.Clear();
	}

	/// <summary>What remote clients run of it: its numbers while it emits (none while it is switched off).</summary>
	public EmitterSpec Remote {
		get {
			if (!Enabled) return null;
			EnsureStaticFields();
			if (!_isEmitting) return null;
			if (Entity != null && World is SpellWorld w) {
				if (Main.netMode == NetmodeID.Server && _forwardShortProjectile == null) {
					var projectile = Entity.First<ProjectileBehaviour>() ?? Entity.Root.First<ProjectileBehaviour>();
					_forwardShortProjectile = projectile?.I("lifetime", -1) is >= 0 and <= 2;
				}
				Vector2 pos = CameraBodies.LuaTransform(Entity) is { } loading && NativeGold.IsNugget(Entity)
					? new Vector2(loading.X, loading.Y) * NoitaScale.Px : NoitaScale.ToWorld(Entity);
				RefreshHitboxes(w, pos, out _, out _);
				Spec();
			}
			return !ForwardOnly && _spec?.SpriteLayer != SpriteParticleLayer.AfterScene && EmitterSpec.Sendable(_spec) ? _spec : null;
		}
	}

	public override void Update()
	{
		EnsureStaticFields();
		if (!_isEmitting || World is not SpellWorld w)
			return;
		// the random position box grows by expand × dt every frame (written into the component, as Noita's)
		Vec2 grow = _expandRandomizePos;
		if (grow.X != 0 || grow.Y != 0) {
			Set("randomize_position.min_x", _posXMin - grow.X / NoitaScale.TicksPerSecondF);
			Set("randomize_position.max_x", _posXMax + grow.X / NoitaScale.TicksPerSecondF);
			Set("randomize_position.min_y", _posYMin - grow.Y / NoitaScale.TicksPerSecondF);
			Set("randomize_position.max_y", _posYMax + grow.Y / NoitaScale.TicksPerSecondF);
			EnsureStaticFields();
		}
		if (Main.netMode == NetmodeID.Server && _forwardShortProjectile == null) {
			// Entity looks are sent every other tick. A very short projectile can die before
			// the next look, so forward its actual particles from the first emission.
			var projectile = Entity.First<ProjectileBehaviour>() ?? Entity.Root.First<ProjectileBehaviour>();
			_forwardShortProjectile = projectile?.I("lifetime", -1) is >= 0 and <= 2;
		}
		// A newly created Body1 still exposes its loading transform to native sprite emitters.
		Vector2 pos = CameraBodies.LuaTransform(Entity) is { } loading && NativeGold.IsNugget(Entity)
			? new Vector2(loading.X, loading.Y) * NoitaScale.Px : NoitaScale.ToWorld(Entity);
		bool due = w.Frame >= _nextEmitFrame &&
			(!_cameraBound || (w.IsPrivateCast ? CastViewports.NearSprite(pos, _cameraDistance) :
				SpriteEmission.NearCamera(pos, _cameraDistance)));
		if (!due) return;
		RefreshHitboxes(w, pos, out Vector2 pivot, out float angle);
		EmitterSpec s = Spec();
		// The native pass advances the deadline from the world frame only when this emitter runs.
		Set("mNextEmitFrame", w.Frame + w.RollEngineRange((int)s.Values[EmitterSpec.S.IntervalMin], (int)s.Values[EmitterSpec.S.IntervalMax]));
		int count = w.RollEngineRange((int)s.Values[EmitterSpec.S.CountMin], (int)s.Values[EmitterSpec.S.CountMax]);
		if (count <= 0) return;
		if (SetEmissionVelocity()) s = Spec();
		var forward = w.Effects.Forward;
		if (Main.netMode == NetmodeID.Server && Multiplayer.EntityReplica.ClientEmitters && !ForwardOnly && EmitterSpec.Sendable(s))
			w.Effects.Forward = null;
		try {
			SpriteEmission.Emit(s, pos, angle, w.Effects, count, w.EngineDraw, 0, authoredLifetime: true,
				System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_hitboxes), pivot, this);
		}
		finally {
			w.Effects.Forward = forward;
		}
	}

	private bool SetEmissionVelocity()
	{
		float m = F("entity_velocity_multiplier");
		if (m == 0 || Entity.First<VelocityBehaviour>() is not { Enabled: true } velocity) return false;
		Vector2 v = velocity.Velocity * m;
		var value = new Vec2(v.X, v.Y);
		if (value == V("velocity")) return false;
		Set("velocity", value);
		return true;
	}

	internal void LoadParticleEntity(string file)
	{
		if (World.Load(file, Entity.X, Entity.Y) != null) EntitiesLoaded++;
	}
}

/// <summary>The emission of a sprite emitter from its numbers: the owner's component and a remote client's copy run this same code.</summary>
public sealed partial class SpriteEmission
{
	private int _timer;
	private readonly UnifiedRandom _random;
	private readonly Func<int> _rand15;
	private UnifiedRandom _castRandom;
	private uint _lcg;
	private readonly bool _authoredLifetime;
	private readonly int _initialAge;

	public SpriteEmission() { _rand15 = Native15; }
	private int Native15()
	{
		if (_castRandom == null) return Main.rand.Next(32768);
		_lcg = unchecked(_lcg * 0x343FDu + 0x269EC3u);
		return (int)(_lcg >> 16) & 0x7fff;
	}

	internal SpriteEmission(UnifiedRandom random, bool authoredLifetime, int initialAge = 0)
	{
		_random = random;
		_rand15 = () => random.Next(32768);
		_authoredLifetime = authoredLifetime;
		_initialAge = initialAge;
	}

	/// <summary>
	/// Whether a camera_bound emitter at <paramref name="pos"/> (world px) emits: within camera_distance (Noita px) of
	/// the screen, or on a dedicated server of any client's reported viewport (Noita: camera rectangle).
	/// </summary>
	public static bool NearCamera(Vector2 pos, float distanceNoitaPx)
	{
		if (!Main.dedServ)
			return WithinViewport(pos, distanceNoitaPx, Main.screenPosition, new Vector2(Main.screenWidth, Main.screenHeight));
		foreach (NetworkPeer peer in NetworkSession.Peers.Values) {
			Player player = Main.player[peer.Guard.Sender];
			if (!player.active || peer.ViewWidth <= 0 || peer.ViewHeight <= 0)
				continue;
			Vector2 view = new(peer.ViewWidth, peer.ViewHeight);
			if (WithinViewport(pos, distanceNoitaPx, player.Center - view * .5f, view))
				return true;
		}
		return false;
	}

	internal static bool WithinViewport(Vector2 pos, float distanceNoitaPx, Vector2 topLeft, Vector2 size)
	{
		float d = distanceNoitaPx * NoitaScale.Px;
		float dx = pos.X - Math.Clamp(pos.X, topLeft.X, topLeft.X + size.X);
		float dy = pos.Y - Math.Clamp(pos.Y, topLeft.Y, topLeft.Y + size.Y);
		return dx * dx + dy * dy < d * d;
	}

	public void Update(EmitterSpec s, Vector2 pos, float angle, Effects effects)
	{
		if ((s.Flags & EmitterSpec.S.CameraBound) != 0 && !NearCamera(pos, s.Values[EmitterSpec.S.CameraDistance]))
			return;
		if (_timer-- > 0)
			return;
		if (_random == null && _castRandom == null && CastEvents.Current is { } cause) {
			_castRandom = new UnifiedRandom(unchecked((int)cause.RandomSeed(1)));
			_lcg = cause.RandomSeed(2);
		}
		UnifiedRandom random = _random ?? _castRandom ?? Main.rand;
		float[] v = s.Values;
		int imin = (int)v[EmitterSpec.S.IntervalMin];
		_timer = random.Next(imin, Math.Max(imin, (int)v[EmitterSpec.S.IntervalMax]) + 1) - 1;
		int cmin = (int)v[EmitterSpec.S.CountMin];
		int count = random.Next(cmin, Math.Max(cmin, (int)v[EmitterSpec.S.CountMax]) + 1);
		Emit(s, pos, angle, effects, count, _rand15, _initialAge, _authoredLifetime, default, pos, null);
	}

	internal static void Emit(EmitterSpec s, Vector2 pos, float angle, Effects effects, int count, Func<int> draw,
		int initialAge, bool authoredLifetime, ReadOnlySpan<SpriteEmissionHitbox> hitboxes, Vector2 pivot,
		SpriteParticleEmitterBehaviour owner)
	{
		float[] v = s.Values;
		bool varied = s.File?.Contains("$[", StringComparison.Ordinal) == true;
		SpriteDef fixedSprite = varied ? null : SpriteDef.Load(NoitaRuntime.Vfs, s.File);
		string entityFile = owner?.S("entity_file");
		bool loadsEntity = !string.IsNullOrEmpty(entityFile);
		if (!varied && fixedSprite == null && !loadsEntity)
			return;
		float lifetime = v[EmitterSpec.S.Lifetime];
		RectAnimation fixedLifetime = lifetime == 0f ? fixedSprite?.Get(fixedSprite.DefaultAnimation) : null;
		// color_change is per second (a portal's whirls fade out as they grow)
		float delta = authoredLifetime ? NoitaScale.EntityDelta : NoitaScale.Dt;
		var rgbaVel = new Vector4(v[EmitterSpec.S.DR], v[EmitterSpec.S.DG], v[EmitterSpec.S.DB], v[EmitterSpec.S.DA]) * delta;
		int delay = authoredLifetime ? SpriteParticleLifetime.DelayTicks(v[EmitterSpec.S.Delay]) : (int)NoitaScale.SecondsToTicks(v[EmitterSpec.S.Delay]);
		bool additive = (s.Flags & EmitterSpec.S.Additive) != 0;
		float Range(float a, float b) => Math.Min(a, b) + (Math.Max(a, b) - Math.Min(a, b)) * (draw() / 32767f);
		// SpriteParticleEmitterComponent (component documentation): randomize_* is added to scale, rotation, angular
		// velocity and alpha; sprite_random_rotation turns it by a random multiple of 90°; scale_velocity and color_change
		// are per second, velocity_slowdown the share of the velocity lost × dt
		// the random box scaled by the root entity's scale; with a hitbox a point inside it is added
		var boxScale = new Vector2(v[EmitterSpec.S.BoxScaleX], v[EmitterSpec.S.BoxScaleY]);
		Span<SpriteEmissionHitbox> replica = stackalloc SpriteEmissionHitbox[1];
		if (hitboxes.IsEmpty && (s.Flags & EmitterSpec.S.InsideHitbox) != 0)
			replica[0] = new(v[EmitterSpec.S.HitMinX], v[EmitterSpec.S.HitMaxX], v[EmitterSpec.S.HitMinY], v[EmitterSpec.S.HitMaxY]);
		else
			replica = replica[..0];
		Vector2 baseCentre = boxScale * new Vector2(v[EmitterSpec.S.PosXMin] + v[EmitterSpec.S.PosXMax], v[EmitterSpec.S.PosYMin] + v[EmitterSpec.S.PosYMax]) / 2;
		for (int i = 0; i < count; i++) {
			// The native pass loads the entity before checking for a sprite and taking this particle's samples.
			if (loadsEntity) owner.LoadParticleEntity(entityFile);
			SpriteDef sprite = fixedSprite ?? SpriteDef.Load(NoitaRuntime.Vfs, s.File);
			if (sprite == null) continue;
			// The native samples include equal endpoints and take Y before X for the position and scale.
			float alpha = Math.Clamp(v[EmitterSpec.S.A] + Range(v[EmitterSpec.S.AlphaMin], v[EmitterSpec.S.AlphaMax]), 0, 1);
			float rotation = v[EmitterSpec.S.Rotation] + Range(v[EmitterSpec.S.RotMin], v[EmitterSpec.S.RotMax]);
			float offsetY = Range(boxScale.Y * v[EmitterSpec.S.PosYMin], boxScale.Y * v[EmitterSpec.S.PosYMax]);
			float offsetX = Range(boxScale.X * v[EmitterSpec.S.PosXMin], boxScale.X * v[EmitterSpec.S.PosXMax]);
			float scaleY = v[EmitterSpec.S.ScaleY] + Range(v[EmitterSpec.S.ScaleYMin], v[EmitterSpec.S.ScaleYMax]);
			float scaleX = v[EmitterSpec.S.Scale] + Range(v[EmitterSpec.S.ScaleXMin], v[EmitterSpec.S.ScaleXMax]);
			float animationSpeed = v[EmitterSpec.S.AnimMin] != 0 || v[EmitterSpec.S.AnimMax] != 0
				? Range(v[EmitterSpec.S.AnimMin], v[EmitterSpec.S.AnimMax]) : 1f;
			if ((s.Flags & EmitterSpec.S.RandomRotation) != 0) {
				if (draw() % 101 < 50) scaleX = -scaleX;
				if (draw() % 101 < 50) scaleY = -scaleY;
				rotation = (draw() & 3) * MathHelper.PiOver2;
			}
			Vector2 offset = new(offsetX, offsetY);
			var (at, box) = SpriteEmissionHitboxes.Sample(hitboxes.IsEmpty ? replica : hitboxes, draw);
			offset += new Vector2(at.X, at.Y);
			if (angle != 0) {
				Vector2 pivotOffset = (pos - pivot) / NoitaScale.Px;
				offset = Vector2.Transform(offset + pivotOffset, Matrix.CreateRotationZ(angle)) - pivotOffset;
			}
			Vector2 p = pos + offset * NoitaScale.Px;
			int lifetimeDraw = draw();
			float vy = v[EmitterSpec.S.VelY] + Range(v[EmitterSpec.S.VelYMin], v[EmitterSpec.S.VelYMax]);
			Vector2 vel = new(v[EmitterSpec.S.VelX] + Range(v[EmitterSpec.S.VelXMin], v[EmitterSpec.S.VelXMax]), vy);
			float angular = v[EmitterSpec.S.AngularVel] + Range(v[EmitterSpec.S.AngularMin], v[EmitterSpec.S.AngularMax]);
			if ((s.Flags & EmitterSpec.S.AwayFromCentre) != 0) {
				// velocity_always_away_from_center: its speed, pointed from the box's centre to where it starts (none at the
				// centre) supplies the selected box's minima to both bounds used for the velocity centre.
				Vector2 centre = baseCentre + boxScale * new Vector2(box.MinX, box.MinY);
				Vector2 away = p - (pos + centre * NoitaScale.Px);
				float d = away.Length();
				vel = d > 0 ? away / d * vel.Length() : Vector2.Zero;
			}
			int life;
			if (lifetime == 0f)
				life = SpriteParticleLifetime.AutomaticTicks(varied ? sprite.Get(sprite.DefaultAnimation) : fixedLifetime,
					v[EmitterSpec.S.LifeMin], v[EmitterSpec.S.LifeMax], lifetimeDraw);
			else {
				float lo = Math.Min(v[EmitterSpec.S.LifeMin], v[EmitterSpec.S.LifeMax]);
				float hi = Math.Max(v[EmitterSpec.S.LifeMin], v[EmitterSpec.S.LifeMax]);
				float seconds = lifetime + ((hi - lo) * (lifetimeDraw / 32767f) + lo);
				life = authoredLifetime ? SpriteParticleLifetime.AuthoredTicks(seconds) : Math.Max(2, (int)NoitaScale.SecondsToTicks(seconds));
			}
			if (life == 0)
				continue;
			Effects.Fx fx = effects.Add(sprite, p, life, rotation, additive: additive,
				emissive: (s.Flags & EmitterSpec.S.Emissive) != 0, layer: s.SpriteLayer);
			if (fx == null)
				continue;
			fx.Age = authoredLifetime ? Math.Max(1, initialAge) : initialAge;
			fx.PendingBirthStep = authoredLifetime && initialAge == 0;
			var rgba = Vector4.Clamp(new Vector4(v[EmitterSpec.S.R], v[EmitterSpec.S.G], v[EmitterSpec.S.B], alpha), Vector4.Zero, Vector4.One);
			fx.Vel = vel * (NoitaScale.Px * delta);
			fx.Gravity = v[EmitterSpec.S.GravityY] * NoitaScale.Px * delta * delta;
			fx.Slowdown = Math.Clamp(v[EmitterSpec.S.Slowdown] * delta, 0, 1);
			fx.Scale = new Vector2(scaleX, scaleY);
			fx.ScaleVel = new Vector2(v[EmitterSpec.S.ScaleVel], v[EmitterSpec.S.ScaleVelY]) * delta;
			fx.AngularVel = angular * delta;
			fx.Color = new Color(rgba.X * rgba.W, rgba.Y * rgba.W, rgba.Z * rgba.W, rgba.W);
			fx.Rgba = rgba;
			fx.RgbaVel = rgbaVel;
			fx.Centered = (s.Flags & EmitterSpec.S.Centered) != 0;
			fx.VelocityRotation = (s.Flags & EmitterSpec.S.VelocityRotation) != 0;
			// randomize_animation_speed_coeff: the animation's speed × U(min, max) when either is set
			fx.AnimSpeed = animationSpeed;
			// delay: the particle waits hidden before it lives
			fx.Delay = delay;
		}
	}
}

/// <summary>LightComponent → Terraria tile lighting (remote clients get it with the entity's look).</summary>
public sealed class LightBehaviour() : NoitaComponent("LightComponent"), IOrdered, IEntityDrawable
{
	private const string FlashFile = "data/entities/misc/light.xml";
	public int Order => 77;
	public override bool UsesTerrainScope => false;
	public bool Glow => false;
	private LightBlinkHistory _blink;
	private long _blinkUpdatedAtBirth = long.MinValue;

	/// <summary>Terraria's light loses this much per tile through air (LightMap.LightDecayThroughAir).</summary>
	private const float AirDecay = 0.91f;

	private static float _halfMask = -1;

	// The native pass configures the light created at a launch or explosion and retires it into the fade pass.
	internal static void CreateFlash(SpellWorld world, Vector2 at, float radius, int r, int g, int b, float seconds)
	{
		var light = world.Spawn(FlashFile, at.X, at.Y, holder => {
			if (holder.First<LightBehaviour>() is not { } component) return;
			component.Set("radius", radius);
			component.Set("r", (int)unchecked((byte)r));
			component.Set("g", (int)unchecked((byte)g));
			component.Set("b", (int)unchecked((byte)b));
			component.Set("fade_out_time", seconds);
		});
		if (seconds > 0f && light?.First<LightBehaviour>() != null) world.RequestLuaRemoval(light);
	}

	/// <summary>
	/// Noita's light mask (data/temp/light_mask_inv_pow22_smoothed_center.png, drawn radius world px wide, so reaching
	/// radius / 2) halfway out from its centre: 0.203 of white.
	/// </summary>
	private static float HalfMask
	{
		get {
			if (_halfMask < 0)
				_halfMask = NoitaRuntime.Image("data/temp/light_mask_inv_pow22_smoothed_center.png") is { Width: > 0 } img
					? img.Rgba[(img.Height / 2 * img.Width + img.Width * 3 / 4) * 4] / 255f : 0.203f;
			return _halfMask;
		}
	}

	/// <summary>
	/// Noita turns the sum of its lights into brightness as (0.8 × Σ mask × colour)^1.5, then ^(1/2.2)
	/// (data/shaders/post_final.frag): a channel's share c of white shows as c^(1.5/2.2).
	/// </summary>
	private const float Response = 1.5f / 2.2f;

	/// <summary>
	/// Terraria compatibility: a Noita light of radius r (Noita px) reaches r / 2 (r / 8 tiles here) and is brightest at its
	/// middle, Terraria's light falls off by <see cref="AirDecay"/> a tile from its source. The light gets the intensity
	/// that has Noita's brightness of white halfway out, (0.8 × mask)^(1.5/2.2) (0.29), kept between 0.2 (small lights
	/// still show) and 1.5 (large ones do not wash out the screen).
	/// </summary>
	public static float Intensity(float radius) =>
		Math.Clamp(MathF.Pow(0.8f * HalfMask, Response) / MathF.Pow(AirDecay, radius * NoitaScale.Px / 64f), 0.2f, 1.5f);

	private uint _lightFieldVersion = uint.MaxValue;
	private float _cachedRadius, _cachedMAlpha = 1f, _cachedOffsetX, _cachedOffsetY, _cachedBlinkingFreq = 1f;
	private Vector3 _cachedRgb, _cachedHostRgb, _cachedModulatedHostRgb;

	public override void Set(string field, object value)
	{
		base.Set(field, value);
		if (Entity != null && field is "radius" or "mAlpha")
			Entity.RenderMask = 0;
	}

	protected override void OnEnabledChanged(bool enabled)
	{
		if (Entity != null)
			Entity.RenderMask = 0;
	}

	private void EnsureLightFields()
	{
		if (!HasDirectFieldBagAccess && _lightFieldVersion == FieldVersion)
			return;
		_cachedRadius = F("radius");
		_cachedMAlpha = F("mAlpha", 1);
		_cachedOffsetX = F("offset_x");
		_cachedOffsetY = F("offset_y");
		_cachedBlinkingFreq = F("blinking_freq", 1);
		_cachedRgb = Vector3.Clamp(new Vector3(F("r", 255), F("g", 178), F("b", 118)) / 255f, Vector3.Zero, Vector3.One);
		if (_cachedRadius > 0f) {
			float clampedAlpha = Math.Clamp(_cachedMAlpha, 0f, 1f);
			_cachedHostRgb = new Vector3(MathF.Pow(_cachedRgb.X, Response), MathF.Pow(_cachedRgb.Y, Response), MathF.Pow(_cachedRgb.Z, Response)) * Intensity(_cachedRadius);
			_cachedModulatedHostRgb = clampedAlpha == 1f ? _cachedHostRgb : HostColor(_cachedRadius, _cachedRgb * clampedAlpha);
		}
		else
			_cachedHostRgb = _cachedModulatedHostRgb = Vector3.Zero;
		if (!HasDirectFieldBagAccess)
			_lightFieldVersion = FieldVersion;
	}

	internal bool HasActiveLightForRenderMask
	{
		get {
			if (!Enabled)
				return false;
			if (HasDirectFieldBagAccess)
				return true;
			EnsureLightFields();
			return _cachedRadius > 0f && _cachedMAlpha > 0f;
		}
	}

	internal bool ShinesForScreenDraw
	{
		get {
			if (!Rendering.ScenePostEffects.CapturesNativeLights)
				return false;
			EnsureLightFields();
			return _cachedRadius > 0f && _cachedMAlpha > 0f;
		}
	}

	private bool Shines(out Vector2 pos, out float radius, out Vector3 color, out Vector3 hostColor, bool unmodulated = false)
	{
		EnsureLightFields();
		radius = _cachedRadius;
		if (radius <= 0f) {
			pos = default;
			color = default;
			hostColor = default;
			return false;
		}
		float alpha = unmodulated ? 1f : Math.Clamp(_cachedMAlpha, 0f, 1f);
		pos = NoitaScale.ToWorld(Entity.X + _cachedOffsetX, Entity.Y + _cachedOffsetY);
		color = _cachedRgb * alpha;
		hostColor = unmodulated ? _cachedHostRgb : _cachedModulatedHostRgb;
		return true;
	}

	private static Vector3 HostColor(float radius, Vector3 color) =>
		new Vector3(MathF.Pow(color.X, Response), MathF.Pow(color.Y, Response), MathF.Pow(color.Z, Response)) * Intensity(radius);

	/// <summary>blinking_freq under 1: each frame, when it is below a random number, the light goes off or back on.</summary>
	private uint? _castBlink;
	private void Blink()
	{
		EnsureLightFields();
		float f = _cachedBlinkingFreq;
		if (!(f < 1) || World is not SpellWorld world) { _blink = default; return; }
		float alpha = _cachedMAlpha;
		float sample;
		if (CastEvents.Current is { } cause) {
			uint state = _castBlink ?? cause.RandomSeed(3);
			sample = LightBlinkHistory.Roll(ref state);
			_castBlink = state;
		}
		else sample = world.RollLightBlink();
		if (f < sample) {
			alpha = alpha == 0f ? 1f : 0f;
			Set("mAlpha", alpha);
		}
		if (alpha is 0f or 1f) _blink.Sample((uint)World.Frame, alpha == 1f);
		else _blink = default;
	}

	public override void OnAdded()
	{
		if (Entity != null) Entity.RenderMask = 0;
		if (!Enabled) return;
		Blink();
		// The stock portal's first visible frame has both the creation and light pass rolls.
		if (Entity.FilePath == LiteSpellAdaptations.PortalCharge && F("blinking_freq", 1) < 1) {
			Blink();
			_blinkUpdatedAtBirth = World.Frame;
		}
	}

	public override void Update()
	{
		EnsureLightFields();
		if (_blinkUpdatedAtBirth != World.Frame) {
			if (_cachedBlinkingFreq < 1f) Blink();
			else _blink = default;
		}
		if (!Main.dedServ && _cachedRadius > 0f && _cachedMAlpha > 0f && Shines(out Vector2 pos, out _, out _, out Vector3 hostColor))
			Lighting.AddLight(pos, hostColor);
	}

	/// <summary>fade_out_time over 0: the dead entity's light stays where it was and fades out over that many seconds.</summary>
	public override void OnEntityDeath()
	{
		float seconds = F("fade_out_time");
		if (!(seconds > 0)) return;
		// Removal can follow a light pass update in the same tick, after the last rendered state.
		LightBlinkHistory tail = Enabled ? _blink.EndingAt(unchecked((uint)World.Frame - 1)) : default;
		if (Shines(out Vector2 pos, out float radius, out Vector3 color, out Vector3 hostColor, unmodulated: tail.Count != 0))
			FadingLights.Add(Entity, pos, hostColor, color, radius * NoitaScale.Px, seconds, Enabled, tail,
				nativeClock: Entity.FilePath == FlashFile && tail.Count == 0);
	}

	public void Draw(IDrawTarget target, float intensity)
	{
		if (!target.Remote && !Rendering.ScenePostEffects.CapturesNativeLights)
			return;
		bool recordBlink = target.Remote && _blink.Count != 0 && _blink.Tick == (uint)World.Frame;
		if (!Shines(out Vector2 pos, out float radius, out Vector3 color, out Vector3 hostColor, unmodulated: recordBlink))
			return;
		float width = radius * NoitaScale.Px;
		if (recordBlink)
			target.BlinkingLight(pos, hostColor, width, color * intensity, _blink);
		else if (target.Remote)
			target.NativeLight(pos, hostColor, width, color * intensity);
		else
			Rendering.NoitaLocalLights.Submit(pos, width, color * intensity);
	}
}

/// <summary>
/// The lights of dead entities with a fade_out_time: Noita takes the light's sprite off the entity and tweens its
/// alpha to 0 over that time, then removes it. Here the light's colour falls linearly to 0. Blinking lights carry
/// their terminal history and full fade duration together, so the host and native masks share the same phase. Other
/// host flashes still go through <see cref="Cosmetics.Light"/>.
/// </summary>
public sealed class FadingLights : Terraria.ModLoader.ModSystem
{
	private const int MaxRemoteLights = 256;
	private readonly record struct Fade(int Id, Vector2 Center, Vector2 At, Vector3 Host, Vector3 Color, float Width, int Frames, int Left,
		bool Remote, LightBlinkHistory Blink, float NativeSeconds, float Elapsed = 0)
	{
		internal float Fraction => NativeSeconds > 0 ? MathF.Max(0f, 1f - Elapsed / NativeSeconds) : Left / (float)Frames;
		internal bool Lit => Blink.Count == 0 || Blink.Lit;
	}
	private static readonly List<Fade> _lights = new();

	internal static void Add(NoitaEntity entity, Vector2 at, Vector3 host, Vector3 color, float width, float seconds, bool visible,
		LightBlinkHistory blink, bool nativeClock)
	{
		float requestedFrames = nativeClock ? MathF.Ceiling(seconds / WorldScale.NoitaEntityDelta) : MathF.Round(seconds * 60);
		int frames = Math.Max(1, (int)requestedFrames);
		Vector2 center = NoitaScale.ToWorld(entity);
		if (blink.Count != 0 && (!(requestedFrames <= LightBlinkHistory.MaxFadeTicks) || entity.Id <= 0 ||
			!(MathF.Abs(at.X) <= 1e7f && MathF.Abs(at.Y) <= 1e7f && float.IsFinite(center.X) && float.IsFinite(center.Y)) ||
			!(width is > 0f and <= DrawPart.MaxNativeLightWidth) ||
			!(color.X is >= 0f and <= 1f && color.Y is >= 0f and <= 1f && color.Z is >= 0f and <= 1f))) {
			if (!blink.Lit) host = color = Vector3.Zero;
			blink = default;
		}
		_lights.Add(new(entity.Id, center, at, host, color, width, frames, frames, visible && Main.netMode == NetmodeID.Server,
			blink, nativeClock ? seconds : 0f));
	}

	internal static int Count => _lights.Count;

	public override void PostUpdateEverything()
	{
		for (int i = _lights.Count - 1; i >= 0; i--) {
			Fade light = _lights[i];
			Fade next = light with { Left = light.Left - 1, Elapsed = light.Elapsed + WorldScale.NoitaEntityDelta };
			if (light.Blink.Count == 0)
				Cosmetics.Light(light.At, light.Host * (light.NativeSeconds > 0f ? next.Fraction : light.Fraction));
			else if (light.Lit && !Main.dedServ)
				Lighting.AddLight(light.At, light.Host * light.Fraction);
			if (light.Left <= 1 || light.NativeSeconds > 0f && next.Fraction == 0f)
				_lights.RemoveAt(i);
			else
				_lights[i] = next;
		}
	}

	internal static void DrawNativeLights()
	{
		foreach (Fade light in _lights)
			if (light.Lit)
				Rendering.NoitaLocalLights.Submit(light.At, light.Width, light.Color * light.Fraction);
	}

	internal static bool IsRemoteLook(in EntityLook look) =>
		look.Parts is { Length: > 0 } && look.Parts[0].IsDetachedLight;

	internal static bool RemoteSampleActive(in DrawPart part, long ageMs) => ageMs * 60d < part.Width * 1000d;

	internal static void AppendRemoteLooks(TWorld world, List<(Vector2 At, int Id, EntityLook Look)> looks)
	{
		if (Main.netMode != NetmodeID.Server || _lights.Count == 0)
			return;
		var byEntity = new Dictionary<int, (Vector2 Center, List<DrawPart> Parts)>();
		int count = 0;
		// Ordinary native RGB stays at the entity frame cadence (30 Hz). A terminal part retains its full RGB and start tick.
		foreach (Fade light in _lights) {
			if (!light.Remote || light.Id <= 0 || world.Get(light.Id) != null || !float.IsFinite(light.At.X) || !float.IsFinite(light.At.Y))
				continue;
			DrawPart part;
			if (light.Blink.Count != 0) {
				static uint Hundredths(float value) => (uint)Math.Clamp(MathF.Round(value * 100), 0, 255);
				uint tint = 0xFF000000u | Hundredths(light.Host.X) | Hundredths(light.Host.Y) << 8 | Hundredths(light.Host.Z) << 16;
				part = new(null, (short)(light.Blink.Tick & LightBlinkHistory.TickMask), light.Blink.Bits, (ushort)light.Blink.Count,
					(ushort)light.Frames, light.At.X, light.At.Y, 0f, light.Color.X, light.Color.Y, light.Width, light.Color.Z,
					DrawPart.TerminalBlinkEffect, tint, DrawPart.Light, Picture: DrawPictureKind.BlinkingLight);
				if (!part.ValidBlinkingLight((uint)world.Frame))
					continue;
			}
			else {
				Vector3 color = light.Color * light.Fraction;
				part = new(null, 0, 0, (ushort)Math.Min(light.Left, LightBlinkHistory.MaxFadeTicks), 1, light.At.X, light.At.Y,
					0f, color.X, color.Y, light.Width, color.Z, DrawPart.RemoteFadeEffect, 0xFF000000u, DrawPart.Light);
				if (color == Vector3.Zero || !part.HasNativeLight)
					continue;
			}
			if (!byEntity.TryGetValue(light.Id, out var look))
				byEntity.Add(light.Id, look = (light.Center, new List<DrawPart>()));
			if (look.Parts.Count == DrawPart.MaxParts)
				continue;
			look.Parts.Add(part);
			if (++count == MaxRemoteLights)
				break;
		}
		foreach (var (id, look) in byEntity)
			looks.Add((look.Center, id, new(EntityLook.Thing, look.Parts.ToArray())));
	}

	public override void OnWorldUnload() => _lights.Clear();
}

public static class SoundMap
{
	public static SoundStyle? ForProjectile(string eventRoot)
	{
		string e = eventRoot.ToLowerInvariant();
		if (e.Contains("bomb") || e.Contains("grenade") || e.Contains("dynamite"))
			return SoundID.Item1;
		if (e.Contains("laser") || e.Contains("beam"))
			return SoundID.Item12;
		if (e.Contains("electr") || e.Contains("lightning") || e.Contains("thunder"))
			return SoundID.Item93;
		if (e.Contains("fire") || e.Contains("flame"))
			return SoundID.Item20;
		if (e.Contains("bubble") || e.Contains("water"))
			return SoundID.Item85;
		if (e.Contains("ice") || e.Contains("freez"))
			return SoundID.Item28;
		if (e.Contains("black_hole") || e.Contains("blackhole") || e.Contains("void"))
			return SoundID.Item117;
		if (e.Contains("tentacle") || e.Contains("slime") || e.Contains("acid"))
			return SoundID.Item95;
		if (e.Contains("arrow") || e.Contains("disc") || e.Contains("saw") || e.Contains("chainsaw"))
			return SoundID.Item5;
		if (e.Contains("rocket") || e.Contains("missile") || e.Contains("nuke"))
			return SoundID.Item61;
		if (e.Contains("heal"))
			return SoundID.Item4;
		if (e.Contains("teleport"))
			return SoundID.Item8;
		return SoundID.Item9;
	}
}
