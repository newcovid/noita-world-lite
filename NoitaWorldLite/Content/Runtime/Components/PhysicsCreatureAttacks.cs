using System;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

public sealed partial class PhysicsAIBehaviour
{
	private static bool _platformInputNoted;
	private long _projectileKnockbackFrame = -1;
	private long _characterTriggerFrame = long.MinValue;
	internal bool CharacterTriggerPrepared => _characterTriggerFrame == World.Frame;
	private long _characterVelocityFrame = long.MinValue;
	private bool CharacterVelocityPrepared => _characterVelocityFrame == World.Frame;

	private void PrepareCharacterVelocity(bool trackHostLanding = false)
	{
		if (!Enabled || CharacterVelocityPrepared) return;
		EffectControls.Prepare(Entity);
		AdvanceCharacterVelocity(NoitaScale.EntityDelta, trackHostLanding);
		_characterVelocityFrame = World.Frame;
	}

	internal void PrepareHostCharacterMotion(CreatureProxy proxy)
	{
		if (!Enabled || CharacterVelocityPrepared) return;
		PrepareCharacterVelocity(trackHostLanding: true);
		if (Entity.First("CharacterPlatformingComponent") == null || Entity.First("CharacterDataComponent") is not { } character ||
			character.I("platforming_type") != 0) return;

		NVector start = new(proxy.X, proxy.Y);
		var next = CharacterBoxMotion.Advance<Body>(character, start, null, CharacterTriggerCell, NoitaScale.EntityDelta);
		// Terraria still takes its normal NPC step, including one-way platforms and liquids.
		// Apply only the part of the native displacement that this step will not supply.
		proxy.Npc.position += NoitaScale.ToWorld(next.X - start.X, next.Y - start.Y) - proxy.Npc.velocity;
	}

	internal bool PrepareCharacterTrigger()
	{
		if (!Enabled || !TryCharacterBody(out var character, out var body)) return false;

		if (CameraBodies.LuaTransform(Entity) is { } loaded)
			(Entity.X, Entity.Y) = (loaded.X, loaded.Y);
		PrepareCharacterVelocity();
		var next = CharacterBoxMotion.Advance(character, new(Entity.X, Entity.Y), body, CharacterTriggerCell, NoitaScale.EntityDelta);
		(Entity.X, Entity.Y) = (next.X, next.Y);
		_characterTriggerFrame = World.Frame;
		return true;
	}

	internal NVector ProjectPathStart(NVector start)
	{
		if (!Enabled || TypeName != "PhysicsAIComponent" || CharacterTriggerPrepared ||
			Entity.First("CharacterCollisionComponent") == null || !TryCharacterBody(out var character, out var body))
			return start;
		return CharacterBoxMotion.ProjectPosition(character, start, body, CharacterTriggerCell, NoitaScale.EntityDelta);
	}

	private bool TryCharacterBody(out NoitaComponent character, out Body body)
	{
		character = Entity.First("CharacterDataComponent");
		body = null;
		if (character == null || character.I("platforming_type") != 0 || Entity.First("CharacterPlatformingComponent") == null ||
			Entity.First<PhysicsBodyBehaviour>() is not { TypeName: "PhysicsBodyComponent", OwnedBody: { } candidate } ||
			candidate.Type() != BodyType.Dynamic)
			return false;
		body = candidate;
		return true;
	}

	internal static CharacterBoxMotion.Cell CharacterTriggerCell(Body ownBody, int x, int y)
	{
		var grid = Cells.MatterSystem.World;
		if (Cells.BodyCells.TryCell(x, y, out var body, out ushort material)) {
			var def = grid?.Rules?.Defs[material];
			if (body != ownBody && BodyPlatform.CarriesCharacters(def)) return new(true, def.B("slippery"));
		}
		if (grid?.BlocksProjectile(x, y, endpointOnly: true) == true) {
			var def = grid.Rules?.Defs[grid.Get(x, y)];
			return new(true, def?.B("slippery") == true);
		}
		return new(TileRay.SolidPixelAt(NoitaScale.ToWorld(x, y)), false);
	}

	internal void PublishProjectileKnockback(Vec2 command)
	{
		Entity.First("ControlsComponent")?.Set("mJumpVelocity", command);
		_projectileKnockbackFrame = World.Frame;
		if (Entity is NpcProxy npc) npc.Npc.netUpdate = true;
	}
	private SpriteBehaviour AttackSprite => Entity.Components.OfType<SpriteBehaviour>().FirstOrDefault(c => c.Enabled &&
		c.Tags.Contains(Entity.First("SpriteAnimatorComponent")?.S("target_sprite_comp_name", "character") ?? "character"));
	private void PlayAttackAnimation(string name, int priority = 3)
	{
		if (Entity.First("SpriteAnimatorComponent") != null) AttackSprite?.PlayAnimation(name, priority);
	}

	private void TaskLifecycle(int state, bool pushing)
	{
		if (pushing) return;
		if (state is 5 or 9 or 10 or 13 or 14 or 15 or 16) Entity.First("ControlsComponent")?.Set("mButtonDownRun", false);
		if (state == 5) LaunchJump();
		if (state == 3 && Entity.First("AnimalAIComponent") is { } animal) {
			AttackSprite?.StopAnimation("eat"); AttackSprite?.StopAnimation("lower_head");
			_defaultJob.Tasks.Push(animal, 4, 30);
		}
		if (state == 13) Entity.First("AnimalAIComponent")?.Set("mMeleeAttacking", false);
		if (state == 14) AttackSprite?.StopAnimation("attack_dash");
		if (state is 15 or 16) AttackSprite?.StopAnimation(RangedComponent(Entity.First("AnimalAIComponent"), state)?.S("animation_name", "attack_ranged") ?? "attack_ranged");
	}

	private void UpdateAttackTask(NoitaComponent animal, NoitaEntity target, int dispatch)
	{
		if (dispatch == 0 && animal.I("ai_state") == 0 && animal.I("ai_state_timer") > 0) {
			StopAttackMovement();
			if (World.Random.Next(0, 32767) % 121 == 0) PlayAttackAnimation("wag_tail", 1);
			if (World.Random.Next(0, 32767) % 1001 == 0) PlayAttackAnimation("look_around", 1);
			return;
		}
		if (dispatch is 3 or 4) { UpdateFood(animal, dispatch); return; }
		if (dispatch == 10) {
			StopAttackMovement(clearRun: true);
			if (Entity.First("ControlsComponent") is { } controls) {
				if (!controls.B("mButtonDownFly")) controls.Set("mButtonFrameFly", World.Frame);
				controls.Set("mButtonDownFly", false); controls.Set("mFlyingTargetY", 0);
			}
			return;
		}
		if (dispatch == 5) {
			if (target?.Alive == true && (_defaultJob.Tasks.Contains(15) || _defaultJob.Tasks.Contains(16))) UpdateRanged(animal, target, 15);
			StopAttackMovement(clearRun: true); PlayAttackAnimation("jump_prepare"); return;
		}
		if (dispatch is 0 or 18 && animal.I("ai_state") == 18 && CreaturePerception.HuntingAllowed(animal)) {
			SelectAttack(animal, target);
			return;
		}
		if (target?.Alive != true || target.Dying) return;
		if (dispatch == 13) UpdateMelee(animal, target);
		else if (dispatch == 14) UpdateDash(animal, target);
		else if (dispatch is 15 or 16) UpdateRanged(animal, target, dispatch);
	}

	private void SelectAttack(NoitaComponent animal, NoitaEntity target, bool allowBasicRanged = true)
	{
		if (EffectControls.Prepare(Entity) || target?.Alive != true || target.Dying || _defaultJob.NoticePlayer(animal, target.HasTag("player_unit"))) return;
		int Random15() => World.Random.Next(0, 32767);
		NVector origin = AnimalAimPoints.RandomPoint(Entity, Random15), point = AnimalAimPoints.Target(target, Random15);
		int attack = AnimalAttackSelection.Select(animal, target, () =>
			PathGridRay.Trace(origin, point, ((SpellWorld)World).FlightGrid.Solid, p => p.X >= 0 && p.Y >= 0 &&
				p.X < Terraria.Main.maxTilesX * Core.WorldScale.NoitaPixelsPerTile && p.Y < Terraria.Main.maxTilesY * Core.WorldScale.NoitaPixelsPerTile).Clear,
			Random15, origin, point, () => !AnimalSurfaceRay.Blocked(origin, point,
				Entity.First("PhysicsImageShapeComponent") is { } image ? Cells.Matter.Id(image.S("material")) : -1, AttackRayCell),
			() => LandingVisible(origin, point), allowBasicRanged);
		if (attack != 0) {
			if (!animal.B("is_static_turret")) Entity.ScaleX = MathF.Abs(Entity.ScaleX) * (target.X < Entity.X ? -1 : 1);
			StopAttackMovement();
			if (attack is 13 or 14) Entity.First("ControlsComponent")?.Set("mButtonDownRun", true);
			if (attack == 10) {
				if (animal.I("mSelectedMultiAttack", -1) >= 0) _defaultJob.Tasks.Push(animal,16,RangedComponent(animal,16)?.I("state_duration_frames",45) ?? 45);
				else if (!Entity.ComponentsOf("AIAttackComponent").Any()) _defaultJob.Tasks.Push(animal,15,60);
			}
			_defaultJob.Tasks.Push(animal, attack, attack == 15 ? 60 : attack == 16 ? RangedComponent(animal, attack)?.I("state_duration_frames", 45) ?? 45 : 30);
		}
	}

	private bool LandingVisible(NVector origin, NVector target)
	{
		var grid = ((SpellWorld)World).FlightGrid;
		NVector at = new(Entity.X,Entity.Y);
		var down = PathGridRay.Trace(at,at+new NVector(0,50),grid.Solid);
		if (down.Clear || down.Hit is not { } hit) return false;
		NVector offset=origin-at;
		return PathGridRay.Trace(new(hit.X+(int)offset.X,hit.Y+(int)offset.Y),target,grid.Solid).Clear &&
			!AnimalSurfaceRay.Blocked(origin,target,-1,AttackRayCell);
	}

	internal static AnimalSurfaceRay.Cell AttackRayCell(int x, int y)
	{
		if (Cells.MatterSystem.World is not { Rules: { } rules } cells || !cells.InBounds(x,y)) return new(0,-1);
		if (Cells.BodyCells.TryCell(x,y,out _,out ushort body)) return new(body,BodyPlatform.Type(rules.Defs[body]),true);
		return TerrainRayCell(cells, x, y);
	}

	internal static AnimalSurfaceRay.Cell TerrainRayCell(Core.Cells.CellWorld cells, int x, int y) =>
		AnimalSurfaceRay.TerrainCell(cells, x, y);

	private void UpdateMelee(NoitaComponent animal, NoitaEntity target)
	{
		if (!animal.B("attack_melee_enabled", true)) return;
		int reach = animal.I("attack_melee_max_distance", 20);
		if (!animal.B("mMeleeAttacking")) {
			if (HitboxGapSquared(Entity, target) > reach * reach || target.First("DamageModelComponent") == null) return;
			animal.Set("mMeleeAttacking", true);
			float min = animal.F("attack_melee_damage_min", .4f), max = animal.F("attack_melee_damage_max", .6f);
			animal.Set("mNextMeleeAttackDamage", min + (max - min) * (World.Random.Next(0, 32767) / 32767f));
			animal.Set("mLastFrameAttackWasDone", World.Frame);
			bool finish = animal.B("attack_melee_finish_enabled") && target.First("DamageModelComponent").D("hp") <= animal.F("mNextMeleeAttackDamage") &&
				AttackSprite?.HasAnimation("attack_finish") == true;
			PlayAttackAnimation(finish ? "attack_finish" : "attack");
			NoitaEffectsNPC.RevealSprite(Entity);
		}
		if (World.Frame < animal.I("mMeleeAttackNextFrame") || AttackSprite is not { } sprite) return;
		if (sprite.AnimationName == "attack" && sprite.AnimationFrame >= animal.I("attack_melee_action_frame", 2) ||
			sprite.AnimationName == "attack_finish" && sprite.AnimationFrame >= animal.I("attack_melee_finish_action_frame", 2)) {
			MeleeDamage(animal, target, animal.F("mNextMeleeAttackDamage"));
			animal.Set("mMeleeAttacking", false);
		}
	}

	private void UpdateDash(NoitaComponent animal, NoitaEntity target)
	{
		var platform = Entity.First("CharacterPlatformingComponent");
		// Noita's no-platform/active-dash branch also applies to the flying pebble fixture.
		if (Entity.First("ControlsComponent") == null || platform == null || platform.B("mIsPrecisionJumping") ||
			World.Frame < animal.I("mMeleeAttackDashNextFrame")) {
			if (NVector.Distance(new(Entity.X, Entity.Y), new(target.X, target.Y)) < animal.I("attack_melee_max_distance", 20)) {
				AttackSprite?.StopAnimation("attack_dash");
				MeleeDamage(animal, target, animal.F("attack_dash_damage", .25f));
				_defaultJob.Tasks.Pop(animal);
			}
			return;
		}
		if (Entity.First("CharacterDataComponent") is not { } character) return;
		var path = Entity.First("PathFindingComponent");
		if (character.B("is_on_ground")) {
			if (World.Frame - animal.I("mLastFrameJumped", -1) > 20 && path != null) {
				SetJumpTarget(animal, path, target);
				animal.Set("mNextJumpHasVelocity", false);
				_defaultJob.Tasks.Push(animal, 5, 20);
			}
			animal.Set("mNextJumpLob", animal.F("attack_dash_lob", .9f));
			animal.Set("mMeleeAttackDashNextFrame", World.Frame + Difficulty.AttackFrames(Entity, animal.I("attack_dash_frames_between", 120)) + 20);
			animal.Set("mLastFrameAttackWasDone", World.Frame);
			// The grounded dash resolves the direct cue as it commits, before its jump preparation ends.
			World.PlayEntitySound(Entity, "attack_dash");
			NoitaEffectsNPC.RevealSprite(Entity);
		}
		else if (animal.B("can_fly") && World.Frame - animal.I("mLastFrameJumped", -1) > 20 && path != null) {
			SetJumpTarget(animal, path, target);
			animal.Set("mLastFrameAttackWasDone", World.Frame);
			LaunchJump();
			World.PlayEntitySound(Entity, "attack_dash");
			NoitaEffectsNPC.RevealSprite(Entity);
		}
	}

	private void SetJumpTarget(NoitaComponent animal, NoitaComponent path, NoitaEntity target)
	{
		animal.Set("mNextJumpLob", path.F("initial_jump_lob", 1));
		animal.Set("mNextJumpTarget", new Vec2(target.X, target.Y));
		animal.Set("mLastFrameJumped", World.Frame);
	}
	private bool DispatchPathJump(NoitaComponent animal,PathFindingBehaviour path)
	{
		if(path==null || path.I("read_state")!=2 || path.JumpDispatched || path.CurrentJumpVelocity==NVector.Zero ||
			Entity.First("ControlsComponent")==null || Entity.First("CharacterPlatformingComponent")==null ||
			Entity.First("CharacterDataComponent")?.B("is_on_ground")!=true || World.Frame-animal.I("mLastFrameJumped",-1)<=20)return false;
		NVector velocity=path.CurrentJumpVelocity;
		animal.Set("mNextJumpTarget",new Vec2(velocity.X,velocity.Y));animal.Set("mNextJumpHasVelocity",true);
		animal.Set("mLastFrameJumped",World.Frame);
		_defaultJob.Tasks.Push(animal,5,20);path.JumpDispatched=true;
		return true;
	}
	private void LaunchJump()
	{
		AttackSprite?.StopAnimation("jump_prepare");
		if (EffectControls.Prepare(Entity)) return;
		if (Entity.First("AnimalAIComponent") is not { } animal || Entity.First("PathFindingComponent") is not { } path ||
			Entity.First("CharacterPlatformingComponent") is not { } platform || Entity.First("ControlsComponent") is not { } controls) return;
		Vec2 target = animal.V("mNextJumpTarget");
		NVector velocity = AnimalJumpVelocity.Solve(new(Entity.X, Entity.Y), new(target.X, target.Y), path.F("jump_speed", 200),
			animal.F("mNextJumpLob", 1), platform.F("pixel_gravity", 600), animal.B("mNextJumpHasVelocity"));
		controls.Set("mJumpVelocity", new Vec2(velocity.X, velocity.Y));
		PlayAttackAnimation("jump_up", 0);
	}

	private void MeleeDamage(NoitaComponent animal, NoitaEntity target, float amount)
	{
		NVector delta = new(target.X - Entity.X, target.Y - Entity.Y);
		if (delta.Length() > animal.I("attack_melee_max_distance", 20)) return;
		animal.Set("mMeleeAttackNextFrame", World.Frame + Difficulty.AttackFrames(Entity, animal.I("attack_melee_frames_between", 10)));
		NVector direction = delta.LengthSquared() > 0 ? NVector.Normalize(delta) : NVector.Zero;
		float impulse = animal.F("attack_melee_impulse_multiplier");
		direction.X += animal.F("attack_melee_impulse_vector_x") * impulse * (Entity.ScaleX < 0 ? -1 : 1);
		direction.Y += animal.F("attack_melee_impulse_vector_y") * impulse;
		direction.X *= .7f + .6f * (World.Random.Next(0, 32767) / 32767f);
		direction.Y *= .7f + .6f * (World.Random.Next(0, 32767) / 32767f);
		Damage.Apply(target, amount * Balance.NoitaDamageUnit, Entity, new(direction.X, direction.Y), false, false,
			knockback: .1f, scaled: true, damageType: "melee", blow: new(new(direction.X, direction.Y), 1, 1, new(target.X, target.Y)));
	}

	private NoitaComponent RangedComponent(NoitaComponent animal, int state) => state != 16 ? animal :
		Entity.ComponentsOf("AIAttackComponent").ElementAtOrDefault(animal?.I("mSelectedMultiAttack", -1) ?? -1);

	private void UpdateRanged(NoitaComponent animal, NoitaEntity target, int state)
	{
		StopAttackMovement();
		var attack = RangedComponent(animal, state);
		if (attack == null) return;
		NVector aimTarget = AnimalAimPoints.Target(target, () => World.Random.Next(0, 32767));
		var aim = AnimalRangedAim.Place(Entity, animal, attack, aimTarget);
		if (Entity is CreatureProxy {
			FilePath: "data/entities/animals/boss_alchemist/boss_alchemist.xml",
			Alive: true, Retired: false, Dying: false, DeathSent: false, ScaleX: < 0 or > 0,
			Npc: { active: true, life: > 0, ModNPC: NoitaCreature { PuppetOf: < 0, Charmed: false } host }
		} proxy && host.Proxy == proxy && !Polymorph.IsMorphed(proxy.Npc) &&
			!attack.B("attack_ranged_aim_rotation_enabled") && !animal.B("is_static_turret"))
			host.SetHeldItemFacing(MathF.Sign(Entity.ScaleX)); // The placed muzzle still uses the previous facing.
		if (!aim.FacingAllowed || World.Frame < animal.I("mRangedAttackNextFrame") ||
			state == 16 && World.Frame < attack.I("mNextFrameUsable")) return;
		animal.Set("mLastFrameAttackWasDone", World.Frame);
		// The native pass selects the first enabled SpriteComponent for the fire gate. Animation requests still go to the
		// animator's configured target sprite.
		var sprite = Entity.Components.OfType<SpriteBehaviour>().FirstOrDefault(c => c.Enabled);
		string animation = state == 16 ? attack.S("animation_name", "attack_ranged") : "attack_ranged";
		PlayAttackAnimation(animation);
		EmitLaserSight(animal, attack, aim);
		bool aligned = AnimalRangedAim.Turn(animal, attack, aim.Target - aim.Muzzle);
		if (sprite == null || !aligned || sprite.HasAnimation(animation) &&
			(sprite.AnimationName != animation || sprite.AnimationFrame != attack.I("attack_ranged_action_frame", 2))) return;
		if (state == 16) attack.Set("mNextFrameUsable", World.Frame + Difficulty.AttackFrames(Entity, attack.I("frames_between", 180)));
		int interval = Difficulty.AttackFrames(Entity, state == 16 ? attack.I("frames_between_global", 30) : animal.I("attack_ranged_frames_between", 60));
		animal.Set("mRangedAttackNextFrame", World.Frame + interval);
		if (attack.B("attack_ranged_use_message")) { ((SpellWorld)World).UseItemMessage(Entity, aim.Muzzle, aim.Target); return; }
		var world = (SpellWorld)World; string file = attack.S("attack_ranged_entity_file", "data/entities/projectiles/spear.xml");
		int a = attack.I("attack_ranged_entity_count_min", 1), b = attack.I("attack_ranged_entity_count_max", 1);
		int min = Math.Min(a, b), max = Math.Max(a, b);
		int count = min == max ? min : min + World.Random.Next(0, 32767) % (max - min + 1);
		for (int i = 0; i < count; i++)
			if (file.Length > 0 && world.Spawn(file, aim.Muzzle.X, aim.Muzzle.Y) is { } shot) {
				Microsoft.Xna.Framework.Vector2? predicted = attack.B("attack_ranged_predict") && target.First("VelocityComponent") is { } moving ?
					new(moving.V("mVelocity").X, moving.V("mVelocity").Y) : null;
				world.ShootAt(Entity, aim.Muzzle.X, aim.Muzzle.Y, aim.Target.X, aim.Target.Y, shot, i, targetVelocity: predicted);
			}
	}

	internal long LastLaserSightFrame { get; private set; } = -1;
	internal AnimalRangedAim.SightRay LastLaserSight { get; private set; }
	internal string LastLaserSightMaterial { get; private set; }
	private static bool _sightParticlesNoted;
	private void EmitLaserSight(NoitaComponent animal, NoitaComponent attack, AnimalRangedAim.Result aim)
	{
		if (!attack.B("attack_ranged_use_laser_sight") || !Entity.Components.OfType<SpriteBehaviour>()
			.Any(c => c.Enabled && c.Tags.Contains("laser_sight") && c.Def != null)) return;
		var ray = AnimalRangedAim.LaserSight(aim.Muzzle, aim.Target);
		LastLaserSight = ray; LastLaserSightFrame = World.Frame;
		LastLaserSightMaterial = animal.I("attack_ranged_laser_sight_beam_kind") == 0 ? "spark_red_bright" : "spark_blue";
		if (ray.Length <= 0 || ray.Direction == NVector.Zero) return;
		if (!_sightParticlesNoted) {
			_sightParticlesNoted = true;
			NoitaWorldMod.Instance?.Logger.Warn("PhysicsAI [laser_sight_particles]: native cell chance, fade-in and lifetime bounds; cosmetic seeds and particle update phase follow the host, and multiplayer particle lifetimes use integer ticks.");
		}
		var terrain = new TerrainCut();
		var end = ray.End;
		terrain.Near(ray.Start.X, ray.Start.Y, end.X, end.Y);
		var (colour, _) = Particles.MaterialLook(LastLaserSightMaterial);
		uint seed = (uint)Terraria.Main.rand.Next();
		int Rand15() => NoitaRandom.EngineRoll15(ref seed);
		AnimalLaserSight.Trace(ray, terrain, Rand15, () => (float)Terraria.Main.rand.NextDouble(), (position, lifetime) =>
			((SpellWorld)World).Particles.Emit(new Microsoft.Xna.Framework.Vector2(position.X, position.Y) * NoitaScale.Px,
				Microsoft.Xna.Framework.Vector2.Zero, colour, lifetime, glow: true, collide: false, noitaAlpha: true));
		terrain.Finish();
	}

	private void StopAttackMovement(bool clearRun = false)
	{
		if (Entity.First("ControlsComponent") is not { } controls) return;
		controls.Set("mButtonDownLeft", false); controls.Set("mButtonDownRight", false); controls.Set("mButtonDownUp", false);
		if (clearRun) controls.Set("mButtonDownRun", false);
	}
	private void AdvanceCharacterVelocity(float dt = NoitaScale.Dt, bool trackHostLanding = false)
	{
		if (Entity.First("CharacterPlatformingComponent") is not { } platform || Entity.First("CharacterDataComponent") is not { } character ||
			Entity.First("ControlsComponent") is not { } controls) return;
		// CharacterPlatforming precedes projectile hits in the original update. Scripts can read the command on the hit frame.
		bool acceptJumpCommand = World.Frame != _projectileKnockbackFrame;
		if (platform.B("fly_model_player")) {
			if (controls.V("mJumpVelocity") != default || platform.B("mIsPrecisionJumping")) {
				var previous = character.V("mVelocity");
				float gravity = platform.F("pixel_gravity", 600) * dt;
				var velocity = CharacterPrecisionJump.Advance(platform, controls, character, new(previous.X, previous.Y + gravity),
					gravity, confused: HasAiEffect(Entity, "CONFUSION"), acceptCommand: acceptJumpCommand);
				character.Set("mVelocity", new Vec2(velocity.X, velocity.Y));
			}
			if (!_platformInputNoted) {
				_platformInputNoted = true;
				NoitaWorldMod.Instance?.Logger.Warn("PhysicsAI [player_flight_model]: CharacterPlatforming's player flight model remains incomplete on a physics creature.");
			}
			return;
		}
		if (trackHostLanding && character.I("platforming_type") == 0)
			UpdateHostLanding(platform, character);

		bool swimming=false;
		if (Cells.MatterSystem.World is { Rules: { } rules } cells) {
			int x=(int)Entity.X,y=(int)Entity.Y+character.I("buoyancy_check_offset_y",-6);
			ushort material=cells.MaterialAt(x,y);
			swimming=!Cells.BodyCells.TryCell(x,y,out _,out _) && material!=0 && rules.LiquidCell[material]&&!rules.Sand[material];
		}
		if (character.B("is_on_ground") && HasAiEffect(Entity,"OILED")) character.Set("is_on_slippery_ground",true);
		bool FootOccupied(string bound) {
			var cell=AttackRayCell((int)(Entity.X+character.F(bound)),(int)(Entity.Y+character.F("collision_aabb_max_y")+1));
			return cell.Material!=0 || cell.Platform==1;
		}
		// CPP writes CharacterData; PhysicsAI's Box2D force remains a separate update.
		using var movement = EnemyPerkEffects.Movement(Entity);
		CharacterAiVelocity.Advance(platform,controls,character,World.Frame,Entity.Y,swimming,
			HasAiEffect(Entity,"CONFUSION"),FootOccupied("collision_aabb_min_x"),FootOccupied("collision_aabb_max_x"),
			dt: dt, acceptJumpCommand: acceptJumpCommand);
	}

	private void UpdateHostLanding(NoitaComponent platform, NoitaComponent character)
	{
		// Platforming consumes the previous collision result before preparing the next move.
		const string counter = "mFramesInAirCounter";
		int airborne = platform.I(counter);
		bool grounded = character.B("is_on_ground");
		int next = grounded ? 0 : airborne + 1;
		if (next != airborne)
			platform.Set(counter, next);
		if (grounded && airborne >= 8 && character.B("effect_hit_ground"))
			AudioBehaviour.PlayHostLanding(Entity);
	}

	private static float HitboxGapSquared(NoitaEntity a, NoitaEntity b)
	{
		if (a.First("HitboxComponent") is not { } ah || b.First("HitboxComponent") is not { } bh) return float.PositiveInfinity;
		float Gap(float at, float bt, float offsetA, float offsetB, string min, string max) => MathF.Max(0,
			MathF.Max(at + ah.F(min, -5) + offsetA, bt + bh.F(min, -5) + offsetB) -
			MathF.Min(at + ah.F(max, 5) + offsetA, bt + bh.F(max, 5) + offsetB));
		Vec2 ao = ah.V("offset"), bo = bh.V("offset");
		float x = Gap(a.X, b.X, ao.X * a.ScaleX, bo.X * b.ScaleX, "aabb_min_x", "aabb_max_x");
		float y = Gap(a.Y, b.Y, ao.Y * a.ScaleY, bo.Y * b.ScaleY, "aabb_min_y", "aabb_max_y");
		return x * x + y * y;
	}
}
