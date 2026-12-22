using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

public sealed class LimbBossBehaviour() : NoitaComponent("LimbBossComponent"), IOrdered
{
	public int Order => 24;
	private NVector _nest;
	public override void OnAdded()
	{
		_nest = new(Entity.X, Entity.Y);
	}
	public override void Update()
	{
		if (Entity.First<PhysicsAIBehaviour>() is not { } ai) return;
		int state = I("state");
		int prevState = I("mStatePrev", -1);
		NoitaEntity target = ai.TargetEntity();
		NVector at = new(Entity.X, Entity.Y);
		NVector goal = CreatureSteering.LimbTarget(this, at, _nest, target == null ? at : new(target.X, target.Y));
		if (state == 2 && target != null) {
			NVector away = at - new NVector(target.X, target.Y);
			float length = away.Length();
			goal = at + (length > 1e-3f ? away / length : NVector.UnitX) * 120f;
		}
		bool hold = state == 3
			|| state is 1 or 2 or 5 && target == null
			|| state is 0 or 4 && NVector.DistanceSquared(at, goal) <= BossNavigationRules.ArrivalTolerance * BossNavigationRules.ArrivalTolerance;
		if (state is 3 or 5 && prevState != state)
			Entity.First<PathFindingBehaviour>()?.ClearBossRoute();
		ai.Goal = goal;
		ai.Direct = state is 3 or 5 || hold;
		ai.HoldPosition = hold;
		Set("mStatePrev", state);
	}
}

public sealed class PathFindingBehaviour() : NoitaComponent("PathFindingComponent")
{
	private long _next;
	private IPathSearch _flightSearch;
	private readonly PathCursor _flightCursor = new();
	private readonly PathDirectionBlocks _directionBlocks = new();
	private long _clearBlocksAfter;
	public int BlockedEntryNodes => _directionBlocks.Count;
	private bool _roamingSelected, _activeRoaming;
	private bool _hasPreyFallback, _usingPreyFallback;
	internal bool ActiveRoaming => _activeRoaming;
	private bool _flightLogicActive;
	private NVector? _activeFlightGoal;
	private byte _dangerMask;
	private int _activeDamageTask;
	private NVector _bossAnchor;
	private bool _bossAnchorSet;
	private NVector _bossPlannedGoal;
	private bool _bossHasPlannedGoal;
	private NVector? _bossUnreachableClosest;
	private NVector? _bossRoamGoal;
	private long _bossRoamUntil;
	public int ActiveDamageTask => _activeDamageTask;
	public NVector InputTarget { get; private set; }
	public float InputRadius { get; private set; }
	public int LastSearchIterations { get; private set; }
	public System.Collections.Generic.IReadOnlyList<FlyingPathSearch.Point> LastSearchPath { get; private set; } = System.Array.Empty<FlyingPathSearch.Point>();
	public override void OnAdded()
	{
		_dangerMask = PathDanger.FromDamageModel(Entity.First("DamageModelComponent"));
		_bossAnchor = new(Entity.X, Entity.Y);
		_bossAnchorSet = true;
	}
	public bool HasCurrentNode => _flightCursor.Current.HasValue;
	public bool HasRemainingNodes => _flightCursor.HasRemaining;
	public NVector? CurrentNode => _flightCursor.Current;
	public NVector CurrentJumpVelocity => _flightCursor.JumpVelocity;
	internal NVector? PreviousNode => _flightCursor.LastReached is { } p ? new(p.X, p.Y) : null;
	internal bool ApproachesJump => _flightCursor.ApproachesJump;
	internal bool ApproachesDown => _flightCursor.ApproachesDown;
	public void ClearRouteForFire()
	{
		_flightCursor.ClearRoute(); _next = World.Frame; Set("next_search_frame", _next);
	}
	internal void ClearBossRoute()
	{
		_flightSearch = null;
		_flightCursor.Receive(Array.Empty<FlyingPathSearch.Point>());
		_bossHasPlannedGoal = false;
		_bossUnreachableClosest = null;
		_bossRoamGoal = null;
		Set("waiting_for", false);
	}
	internal NVector NextBossFlight(NVector goal, float clearanceRadius, bool allowDirectFallback, bool stopAtReach, out bool holdPosition)
	{
		holdPosition = false;
		NVector at = new(Entity.X, Entity.Y);
		var world = (SpellWorld)World;
		var grid = world.FlightGrid;
		world.AdvanceFlightPaths();

		float halfWidth = Math.Clamp(clearanceRadius * 0.6f, 6f, 12f);
		BossNavigationRules.ComputePlayableBounds(Main.maxTilesX, Main.maxTilesY, clearanceRadius,
			out float minX, out float minY, out float maxX, out float maxY);
		goal = new NVector(Math.Clamp(goal.X, minX, maxX), Math.Clamp(goal.Y, minY, maxY));
		var rawAt = FlyingPathSearch.Point.FromPixel((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y));
		if (!grid.Available(rawAt) || at.X < minX || at.X > maxX || at.Y < minY || at.Y > maxY) {
			_flightSearch = null;
			_bossHasPlannedGoal = false;
			_bossUnreachableClosest = null;
			_flightCursor.ClearRoute();
			Set("waiting_for", false);
			Set("path_is_stuck", false);
			NVector inward = goal - at;
			Set("path_next_node_vector_to", new Vec2(inward.X, inward.Y));
			Set("path_next_node_distance_to", inward.Length());
			Set("read_state", 2);
			return goal;
		}
		NVector aim = BossNavigationRules.LiftAboveFloor(goal, halfWidth, grid.Solid, grid.Available);
		if (BossNavigationRules.HasClearCorridor(at, aim, halfWidth, grid.Solid, grid.Available)) {
			_flightSearch = null;
			_bossHasPlannedGoal = false;
			_bossUnreachableClosest = null;
			_flightCursor.ReceiveDirect(at, aim);
			Set("waiting_for", false);
			Set("path_is_stuck", false);
			NVector delta = aim - at;
			Set("path_next_node_vector_to", new Vec2(delta.X, delta.Y));
			Set("path_next_node_distance_to", delta.Length());
			bool reached = stopAtReach &&
				MathF.Abs(delta.X) <= I("distance_to_reach_node_x", 20) &&
				MathF.Abs(delta.Y) <= I("distance_to_reach_node_y", 20);
			Set("read_state", reached ? 3 : 2);
			Set("path_frames_stuck", 0);
			if (reached || NVector.DistanceSquared(at, aim) <= 1f) holdPosition = true;
			return aim;
		}

		if (_flightSearch != null && _flightSearch.Finished) {
			LastSearchIterations = _flightSearch.NativeIterations;
			LastSearchPath = _flightSearch.Path;
			var finished = _flightSearch;
			_flightSearch = null;
			Set("waiting_for", false);
			_flightCursor.Receive(finished.Path, finished.JumpVelocities);
			bool found = finished.Path.Count > 0;
			if (!found && _directionBlocks.ClearOnFailedSearch(I("mTimesStuck"), World.Frame, _clearBlocksAfter))
				Set("mTimesStuck", 0);
			if (found) {
				_clearBlocksAfter = World.Frame + 240;
				_bossUnreachableClosest = null;
			}
			else if (finished is BossFlightSearch bossSearch)
				_bossUnreachableClosest = new NVector(bossSearch.ClosestPoint.X, bossSearch.ClosestPoint.Y);
			_next = World.Frame + Math.Clamp(I("frames_between_searches", 20), 10, 30);
			Set("next_search_frame", _next);
		}

		if (_flightSearch == null && _flightCursor.HasRemaining && _bossHasPlannedGoal &&
			BossNavigationRules.ShouldReplan(_bossPlannedGoal, aim, World.Frame, _next))
			_flightCursor.ClearRoute();

		if (_flightSearch == null && _flightCursor.HasRemaining) {
			Set("path_is_stuck", false);
			int state = _flightCursor.Advance(at, I("distance_to_reach_node_x", 20), I("distance_to_reach_node_y", 20),
				I("frames_to_get_stuck", 120), F("mNodeProximityCheckCorrectionY"), 0f);
			Set("path_next_node_vector_to", new Vec2(_flightCursor.VectorTo.X, _flightCursor.VectorTo.Y));
			Set("path_next_node_distance_to", _flightCursor.VectorTo.Length());
			Set("read_state", state);
			Set("path_frames_stuck", _flightCursor.FramesStuck);
			if (state == 0) {
				if (_flightCursor.LastReached is { } previous && _flightCursor.Current is { } failed)
					_directionBlocks.Block(previous, new((int)failed.X, (int)failed.Y));
				Set("path_is_stuck", true);
				Set("mTimesStuck", I("mTimesStuck") + 1);
			}
			return _flightCursor.Current ?? at;
		}

		if (_flightSearch == null && !_flightCursor.HasRemaining) {
			Set("read_state", 1);
			if (World.Frame >= _next) {
				var rawStart = FlyingPathSearch.Point.FromPixel((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y));
				var rawEnd = FlyingPathSearch.Point.FromPixel((int)MathF.Floor(aim.X), (int)MathF.Floor(aim.Y));
				var start = BossNavigationRules.ProjectOpenNode(rawStart, grid.Solid, grid.Available);
				var end = BossNavigationRules.ProjectOpenNode(rawEnd, grid.Solid, grid.Available);
				if (!grid.Available(end) || grid.Solid(end)) {
					_next = World.Frame + Math.Clamp(I("frames_between_searches", 20), 10, 30);
					Set("next_search_frame", _next);
				}
				else {
					bool dive = B("can_dive");
					bool surface = B("can_swim_on_surface");
					PathDanger danger = PathDanger.AtStart(_dangerMask, grid.Flags(start));
					float LiquidCost(FlyingPathSearch.Point point) => PathGridMask.LiquidSurcharge(grid.Flags(point),
						grid.Flags(new(point.X, point.Y - 4)), dive, surface);
					_bossPlannedGoal = aim;
					_bossHasPlannedGoal = true;
					_flightSearch = new BossFlightSearch(start, end,
						(previous, next) => grid.Available(next) && !grid.Solid(next) &&
							_directionBlocks.Allows(previous, next) && danger.Allows(grid.Flags(next)),
						point => grid.BossFlightCost(point, danger.Avoid),
						point => !float.IsPositiveInfinity(LiquidCost(point)),
						LiquidCost);
					world.FlightPaths.Submit(_flightSearch, World.Frame, () => Entity?.Alive == true && Entity.Components.Contains(this));
					Set("waiting_for", true);
				}
			}
		}

		if (_flightSearch == null && !_flightCursor.HasRemaining) {
			if (allowDirectFallback) return goal;
			if (_bossUnreachableClosest is { } closest && NVector.DistanceSquared(at, closest) > 64f)
				return closest;
		}
		if (_flightCursor.Current is { } retained && NVector.DistanceSquared(at, retained) > 64f)
			return retained;
		holdPosition = true;
		return at;
	}
	internal NVector NextBossRoam(float clearanceRadius, bool flying, out bool holdPosition)
	{
		holdPosition = false;
		NVector at = new(Entity.X, Entity.Y);
		if (!_bossAnchorSet) { _bossAnchor = at; _bossAnchorSet = true; }
		var world = (SpellWorld)World;
		var grid = world.FlightGrid;
		if (!_bossRoamGoal.HasValue || World.Frame >= _bossRoamUntil ||
			NVector.DistanceSquared(at, _bossRoamGoal.Value) <= 16f * 16f) {
			_bossRoamGoal = BossNavigationRules.PickRoamGoal(_bossAnchor, at, 24f, 96f,
				world.RollEngineUnit, grid.Solid, grid.Available);
			_bossRoamUntil = World.Frame + 180;
		}
		NVector target = _bossRoamGoal.Value;
		if (NVector.DistanceSquared(at, target) <= BossNavigationRules.ArrivalTolerance * BossNavigationRules.ArrivalTolerance) {
			holdPosition = true;
			return at;
		}
		return flying
			? NextBossFlight(target, clearanceRadius, allowDirectFallback: false, stopAtReach: true, out holdPosition)
			: Next(target, clearanceRadius);
	}
	public bool JumpDispatched { get => _flightCursor.JumpDispatched; set => _flightCursor.JumpDispatched=value; }
	// The native pass keeps the active search logic when the task selects None. It switches to the new selection only
	// after consuming a result, then preserves its handle.
	public NVector SuspendSelection() => _flightLogicActive ? NextFlight(_activeFlightGoal, true, _activeDamageTask) :
		_flightCursor.Current ?? new NVector(Entity.X, Entity.Y);
	public NVector Roam() => NextFlight(null, roaming: true);
	public NVector NextDefault() => NextFlight(null);
	public NVector Next(NVector goal, float radius) => NextFlight(goal);
	public void SetEscapeTarget(NVector target, float radius) { InputTarget = target; InputRadius = radius; }
	internal void SetGroundPrey(NoitaEntity prey)
	{
		if (B("can_fly", true)) return;
		InputTarget = new(prey.X, prey.Y);
		_hasPreyFallback = true;
	}
	public NVector NextDamage(int task) => NextFlight(null, damageTask: task);

	private NVector NextFlight(NVector? goal, bool selectingNone = false, int damageTask = 0, bool roaming = false)
	{
		if (!selectingNone) {
			if (!_flightLogicActive) { _activeDamageTask = damageTask; _activeRoaming = roaming; }
			_roamingSelected = roaming;
			_flightLogicActive = true; _activeFlightGoal = goal;
		}
		NVector at = new(Entity.X, Entity.Y);
		var queue = ((SpellWorld)World).FlightPaths;
		((SpellWorld)World).AdvanceFlightPaths();
		if (_flightSearch != null) {
			if (_flightSearch.Finished) {
				LastSearchIterations = _flightSearch.NativeIterations; LastSearchPath = _flightSearch.Path;
				_flightCursor.Receive(_flightSearch.Path,_flightSearch.JumpVelocities);
				bool found = _flightSearch.Path.Count > 0;
				_flightSearch = null;
				if (selectingNone) _flightLogicActive = false;
				bool clearedBlocks = !found && _directionBlocks.ClearOnFailedSearch(I("mTimesStuck"), World.Frame, _clearBlocksAfter);
				if (clearedBlocks) Set("mTimesStuck", 0);
				bool sameSelection = !selectingNone && _activeDamageTask == damageTask && _activeRoaming == _roamingSelected;
				var result = AnimalPathResult.Read(found, clearedBlocks, _hasPreyFallback && !goal.HasValue,
					sameSelection, _usingPreyFallback);
				if (result.DelayNextSearch)
					_next = World.Frame + I("frames_between_searches", 30) + (World.Random.Next(0, 32767) & 15) - 15;
				if (found) _clearBlocksAfter = World.Frame + 240;
				_usingPreyFallback = result.UseNearTarget;
				if (!selectingNone) { _activeDamageTask = damageTask; _activeRoaming = _roamingSelected; }
				Set("next_search_frame", _next); Set("waiting_for", false);
			}
		}
		if (_flightSearch == null && _flightCursor.HasRemaining) {
			Set("path_is_stuck", false);
			NVector current = _flightCursor.Current.Value;
			var below = new FlyingPathSearch.Point((int)current.X, (int)current.Y + 4);
			var grid = ((SpellWorld)World).FlightGrid;
			float walkingY = !grid.Solid(below) && (!grid.Solid(new(below.X - 4, below.Y)) || !grid.Solid(new(below.X + 4, below.Y))) ? F("y_walking_compensation") : 0;
			int state = _flightCursor.Advance(at, I("distance_to_reach_node_x", 2), I("distance_to_reach_node_y", 6),
				I("frames_to_get_stuck", 60), F("mNodeProximityCheckCorrectionY"), walkingY);
			Set("path_next_node_vector_to", new Vec2(_flightCursor.VectorTo.X, _flightCursor.VectorTo.Y));
			Set("path_next_node_distance_to", _flightCursor.VectorTo.Length());
			Set("read_state", state); Set("path_frames_stuck", _flightCursor.FramesStuck);
			if (state == 0) {
				if (_flightCursor.LastReached is { } previous && _flightCursor.Current is { } failed)
					_directionBlocks.Block(previous, new((int)failed.X, (int)failed.Y));
				Set("path_is_stuck", true); Set("mTimesStuck", I("mTimesStuck") + 1);
			}
		}
		else if (_flightSearch == null && !_flightCursor.HasRemaining) {
			if (!_flightLogicActive) return _flightCursor.Current ?? at;
			Set("read_state", 1);
			if (World.Frame < _next) return _flightCursor.Current ?? at;
			var grid = ((SpellWorld)World).FlightGrid;
			bool nearPrey = _usingPreyFallback && !goal.HasValue;
			bool damage = !nearPrey && (_activeDamageTask is 11 or 12);
			FlyingPathSearch.Point? end = !damage && goal is { } target ? FlyingPathSearch.Point.FromPixel((int)target.X, (int)target.Y) : null;
			if (end is { } endpoint) end = PathEndpointProjection.Goal(endpoint, grid.Solid);
			if (!damage && goal is { } destination && (grid.FullSolid(end.Value) || NVector.Distance(at, destination) > I("iterations_max_with_goal", 1500))) {
				_flightCursor.Receive(System.Array.Empty<FlyingPathSearch.Point>());
				_next = World.Frame + I("frames_between_searches", 30);
				return at;
			}
			// Native CharacterCollision supplies the request origin before PhysicsAI publishes the body centre.
			NVector searchAt = Entity.First<PhysicsAIBehaviour>()?.ProjectPathStart(at) ?? at;
			var start = PathEndpointProjection.Start(FlyingPathSearch.Point.FromPixel((int)searchAt.X, (int)searchAt.Y),
				B("can_fly", true), grid.Solid);
			int clearance = System.Math.Min((int)(F("space_required") * .25f), grid.Clearance(start));
			bool requestRoaming = !nearPrey && !damage && !goal.HasValue && _activeRoaming;
			int distance = World.Random.Next(0, 32767) % 191 + 10;
			var input = new FlyingPathSearch.Point((int)at.X, (int)at.Y);
			var animal = Entity.First("AnimalAIComponent");
			int herd = grid.HerdOf(Entity);
			float aggression = animal?.F("mAggression") ?? 0;
			bool considerSight = animal?.B("attack_ranged_enabled") == true && !B("never_consider_line_of_sight");
			float homeRadius = animal?.F("max_distance_to_move_from_home") ?? 0;
			Vec2 home = animal?.V("mHomePosition") ?? default;
			bool hasGoal = end.HasValue, burning = animal?.I("ai_state") == 11;
			bool dive = B("can_dive") || burning, surface = B("can_swim_on_surface") || burning;
			// The native pass resets PathFindingInput then restores target X/Y, not its radius. Animal's200px hide radius
			// therefore becomes0 in the submitted native request.
			InputRadius = 0;
			int requestDamageTask = nearPrey ? 0 : _activeDamageTask;
			NVector pathInputTarget = InputTarget;
			float jumpRange = F("max_jump_distance_from_camera",400);
			bool nearCamera;
			if (World.IsPrivateCast || Main.netMode == Terraria.ID.NetmodeID.Server)
				nearCamera = ((SpellWorld)World).PathCameras().Any(view =>
					NVector.DistanceSquared(at,new(view.camera.X,view.camera.Y)) < jumpRange*jumpRange);
			else {
				var (cx,cy,cw,ch) = World.CameraBounds();
				nearCamera = NVector.DistanceSquared(at,new(cx+cw*.5f,cy+ch*.5f)) < jumpRange*jumpRange;
			}
			PathDanger danger = PathDanger.AtStart(_dangerMask, grid.Flags(start));
			float LiquidCost(FlyingPathSearch.Point point) => PathGridMask.LiquidSurcharge(grid.Flags(point),
				grid.Flags(new(point.X, point.Y - 4)), dive, surface);
			FlyingPathSearch Search(bool fly,bool jump=false) => new(start, end, hasGoal ? I("search_depth_max_with_goal", 2500) : I("search_depth_max_no_goal", 20),
				(previous, next) => (!hasGoal || !grid.FullSolid(next)) && _directionBlocks.Allows(previous, next) && danger.Allows(grid.Flags(next)) &&
					grid.Clearance(next) >= clearance && (!(requestRoaming || requestDamageTask == 12) || !grid.HerdMarked(next)),
				point => (fly ? danger.Escaped(grid.Flags(point), grid.Flags(new(point.X, point.Y + 4))) :
					danger.Escape != 0 && (grid.Flags(point) & danger.Escape) == 0 && PathGroundRules.CanStand(point,grid.Solid)) ||
					(nearPrey ? PathTargetField.NearTarget(point, pathInputTarget, new(home.X, home.Y), homeRadius) :
					requestDamageTask == 11 ? PathDamageTargets.Burning(point, danger.Avoid, new(home.X, home.Y), homeRadius, grid.Flags, grid.LiquidPixels) :
					requestDamageTask == 12 ? PathDamageTargets.Escaping(point, grid.HerdAt(point), pathInputTarget, 0, new(home.X, home.Y), homeRadius) :
					requestRoaming ? !grid.Liquid(point) && point.Manhattan(input) > distance && (homeRadius <= 0 ||
					NVector.DistanceSquared(new(point.X, point.Y), new(home.X, home.Y)) <= homeRadius * homeRadius) :
					grid.DefaultTarget(point,herd,aggression,considerSight,new(home.X,home.Y),homeRadius)),
				point => grid.Cost(point, F("cost_of_flying", 20), danger.Avoid),
				point => (hasGoal || !grid.Solid(point)) && !float.IsPositiveInfinity(LiquidCost(point)), LiquidCost,
				(previous,next) => fly || PathGroundRules.Traverse(previous,next,grid.Solid,grid.Liquid(next),!requestRoaming),
				jump?new PathJumpPlanner(this,Entity.First("CharacterPlatformingComponent")?.F("pixel_gravity",600)??600,danger.Avoid,grid.Flags):null);
			var modes=new System.Collections.Generic.List<Func<FlyingPathSearch>>();
			if(B("can_walk",true)||dive||surface)modes.Add(()=>Search(false));
			if(B("can_fly",true))modes.Add(()=>Search(true));
			if(B("can_jump")&&nearCamera)modes.Add(()=>Search(false,true));
			_flightSearch=new PathSearchModes(!B("can_walk",true) && (dive || surface), modes.ToArray());
			queue.Submit(_flightSearch, World.Frame, () => Entity?.Alive == true && Entity.Components.Contains(this));
			Set("read_state", 1); Set("waiting_for", true);
		}
		return _flightCursor.Current ?? at;
	}
}

public sealed partial class PhysicsAIBehaviour(string componentType = "PhysicsAIComponent") : NoitaComponent(componentType), IOrdered
{
	private static bool _scopeNoted;
	public override void OnAdded()
	{
		InitializeFoodContacts();
		var world = (SpellWorld)World;
		if (!Entity.HasTag("player_unit") && Entity.First("CharacterPlatformingComponent") is { } platforming) {
			// The native pass perturbs the authored fly_velocity_x before a non-player actor's first move.
			float speed = platforming.F("fly_velocity_x", 30f);
			float variation = speed * .1f;
			platforming.Set("fly_velocity_x", world.RollEngineUnit() * (variation + variation) - variation + speed);
		}
		if (Entity.First("AnimalAIComponent") is { } animal) {
			float a = animal.F("aggressiveness_min", 80), b = animal.F("aggressiveness_max", 100);
			// The AnimalAI registration uses the same engine stream as the flying speed and the throw.
			animal.Set("mAggression", MathF.Min(a, b) + MathF.Abs(b - a) * world.RollEngineUnit());
		}
		_defaultJob.Tasks.Lifecycle = TaskLifecycle;
		if (_scopeNoted || TypeName != "PhysicsAIComponent") return;
		_scopeNoted = true;
		NoitaWorldMod.Instance?.Logger.Warn("PhysicsAI [control_scope]: force, torque and boundary braking follow native controls; full task dispatch and path jumps remain incomplete.");
	}

	public int Order => 37;
	public NVector? Goal;
	public bool Direct;
	public bool HoldPosition;
	private bool _roaming;
	private readonly DefaultPhysicsJob _defaultJob = new();
	private bool _suspendPath;
	private bool IsActiveBoss => TWorld.IsBoss(Entity);
	private bool IsFlyingBoss => IsActiveBoss &&
		Entity.First<PathFindingBehaviour>() is { } path && path.B("can_fly", true) &&
		(Entity.First("AnimalAIComponent") is not { } animal || animal.B("can_fly")) &&
		(TypeName != "PhysicsAIComponent" || B("levitate", true));
	private bool HasActiveCellEater => Entity.First("CellEaterComponent") is { Enabled: true } eater &&
		eater.F("eat_probability") >= 50f && eater.F("radius") > 0f;
	private float BossClearanceRadius =>
		Entity.First("PhysicsShapeComponent")?.F("radius_x", 0f) is > 0f and var radius ? radius :
		Entity.First("CharacterDataComponent") is { } character ?
			MathF.Max(MathF.Abs(character.F("collision_aabb_min_x", -8f)), MathF.Abs(character.F("collision_aabb_max_x", 8f))) : 12f;

	public NoitaEntity TargetEntity()
	{
		string herd = CreatureAllegiance.Herd(Entity, HasAiEffect(Entity, "CHARM"));
		bool friendly = herd == "player";
		string tag = friendly ? "enemy" : "player_unit";
		var candidates = World.WithTag(tag).Where(e => e != Entity && e.Root != Entity.Root && e.First("DamageModelComponent")?.F("hp", 1) > 0);
		if (Entity.First("AnimalAIComponent") is { } animal) {
			var selection = World.HerdRelations == null ? null : new CreatureHerdSelection(
				Entity.First("GenomeDataComponent"), animal.F("mAggression"), World.HerdRelations.Between, animal, HasAiEffect,
				Perks.LitePerkEcology.RelationDelta);
			NoitaEntity found = CreaturePerception.Refresh(animal, selection == null ? candidates : World.WithTag("mortal").OrderBy(e => e.Id), e =>
				(e is not PlayerProxy player || !Perks.LitePerkCompanions.RatPacified(Entity, player.Player)) &&
				(e is not CastActor sampled || !sampled.Combat.Has(CastCombatProfile.Traits.RatPeace) || !Entity.Root.HasTag("rat")) &&
				!((SpellWorld)World).RaytraceTerrain(Entity.X + animal.F("eye_offset_x"), Entity.Y + animal.F("eye_offset_y"), e.X, e.Y, 0).hit, selection);
			if (found == null && !friendly && IsActiveBoss && CreaturePerception.CanScanState(animal.I("ai_state"))) {
				const float rangeSq = BossNavigationRules.EngagementRange * BossNavigationRules.EngagementRange;
				NoitaEntity nearest = candidates
					.Select(e => (Entity: e, DistSq: (e.X - Entity.X) * (e.X - Entity.X) + (e.Y - Entity.Y) * (e.Y - Entity.Y)))
					.Where(pair => pair.DistSq <= rangeSq)
					.OrderBy(pair => pair.DistSq)
					.Select(pair => pair.Entity)
					.FirstOrDefault();
				if (nearest != null) {
					nearest.HasAnimalReference = true;
					animal.Set("mGreatestPrey", nearest.Id);
					animal.Set("mHasStartedAttacking", true);
					return nearest;
				}
			}
			return found;
		}
		// LimbBoss obtains its explicit player target independently of AnimalAI perception.
		return candidates.OrderBy(e => (e.X - Entity.X) * (e.X - Entity.X) + (e.Y - Entity.Y) * (e.Y - Entity.Y)).FirstOrDefault();
	}

	private bool SeesPlayerProjectile(NoitaComponent animal)
	{
		// The native pass can enter Alert through a visible player projectile before it has found a prey.
		if (animal.B("mHasFoundPrey") || animal.B("mHasNoticedPlayer")) return false;
		const float range = 128f;
		var world = (SpellWorld)World;
		int x = (int)Entity.X, y = (int)Entity.Y;
		return world.WithTag("player_projectile").Any(shot => shot.Alive &&
			MathF.Abs(shot.X - Entity.X) <= range && MathF.Abs(shot.Y - Entity.Y) <= range &&
			!world.RaytraceTerrain(x, y, (int)shot.X, (int)shot.Y, 0).hit);
	}

	private static bool HasAiEffect(NoitaEntity entity, string effect) => CreatureAllegiance.HasEffect(entity, effect) || entity switch {
		CastActor a => a.Combat.HostEffect(effect),
		NpcProxy p => p.Npc.GetGlobalNPC<NoitaEffectsNPC>().Has(entity, effect),
		PlayerProxy p => p.Player.GetModPlayer<NoitaEffectsPlayer>().Has(effect),
		_ => false,
	};

	public void Damaged(string damageType = "projectile", NoitaEntity responsible = null, NoitaComponent projectile = null)
	{
		var world = (SpellWorld)World;
		uint kinds = Damage.ImpactFor(Entity) != null ? AnimalDamageReaction.Kind(damageType) : AnimalDamageReaction.Kinds(damageType, projectile);
		if (projectile is ProjectileBehaviour { Shooter: { } shooter }) responsible = shooter;
		// The native pass dispatches the damage message to the installed AnimalAI even when its update is disabled.
		if (Entity.First("AnimalAIComponent", includeDisabled: true) is { } animal) {
			if ((kinds & AnimalDamageReaction.Fire) != 0 && animal.I("ai_state") != 11)
				Entity.First<PathFindingBehaviour>()?.ClearRouteForFire();
			bool sameHerd = responsible?.Alive == true &&
				CreatureAllegiance.Herd(Entity, HasAiEffect(Entity, "CHARM")) == CreatureAllegiance.Herd(responsible, HasAiEffect(responsible, "CHARM"));
			if (AnimalDamageReaction.Receive(animal, _defaultJob.Tasks, kinds, responsible?.Id ?? 0,
				responsible?.Alive == true && !responsible.Dying, responsible?.HasTag("player_unit") == true,
				sameHerd, world.RollEngine15)) SelectAttack(animal, responsible);
		}
		// The native pass excludes exactly fire, material and healing, then rolls native rand%101.
		if (TypeName != "PhysicsAIComponent" || kinds is 0x10 or 0x20 or 0x2000 ||
			world.RollEngine15() % 101 >= I("damage_deactivation_probability", 80)) return;
		int min = I("damage_deactivation_time_min", 30), max = I("damage_deactivation_time_max", 60);
		Set("mNextFrameActive", World.Frame + min + world.RollEngine15() % (Math.Max(min, max) - min + 1));
		// The native damage handler obtains the first enabled Body1, independently of its normal AI body selection.
		if (Entity.First("PhysicsBodyComponent") is PhysicsBodyBehaviour { OwnedBody: { } body })
			body.ApplyTorque(F("torque_damaged_max", 100), true);
	}

	public override void Update()
	{
		bool blocked = EffectControls.Prepare(Entity);
		// PhysicsCreature keeps AnimalAI as data: its task dispatch must run in the physics owner.
		if (Entity.First("AnimalAIComponent") is { } foodController) PublishFoodContacts(foodController);
		if (!CharacterVelocityPrepared) AdvanceCharacterVelocity();
		var controller = Entity.First("AnimalAIComponent");
		bool isBoss = IsActiveBoss;
		bool flyingBoss = IsFlyingBoss;
		if (controller != null) {
			if (isBoss && !controller.B("mHasStartedAttacking")) controller.Set("mHasStartedAttacking", true);
			_defaultJob.Tasks.Expire(controller);
		}
		NoitaEntity target = TargetEntity();
		int pathTask = 0;
		if (controller != null) {
			var component = Entity.First<PathFindingBehaviour>();
			int dispatch = controller.I("ai_state");
			pathTask = dispatch;
			_suspendPath = dispatch is 5 or 9 or 10 or 13 or 14 or 15 or 16 || dispatch == 0 && controller.I("ai_state_timer") > 0;
			bool defaultJob = dispatch == 18 || dispatch == 0 && controller.I("ai_state_timer") == 0 && controller.S("preferred_job") == "JobDefault";
			bool seesProjectile = defaultJob && SeesPlayerProjectile(controller);
			bool food = !seesProjectile && defaultJob && CreaturePerception.HuntingAllowed(controller) && TryEnterFood(controller, target, component);
			bool held = !seesProjectile && !blocked && !food && defaultJob && CreaturePerception.HuntingAllowed(controller) && UseHeldItem(controller, target);
			_roaming = !food && !held && _defaultJob.Update(controller, target != null || seesProjectile, component?.HasCurrentNode == true,
				seesProjectile || target?.HasTag("player_unit") == true, advanceTimers: false);
			if (!food && !held && _defaultJob.EnteredAlert) {
				StopAttackMovement(clearRun: true);
				foreach (var sprite in Entity.Components.OfType<SpriteBehaviour>())
					if (sprite.Def?.Animations.ContainsKey("alert") == true) sprite.Set("rect_animation", "alert");
			}
			component?.Set("search_depth_max_no_goal", controller.I(controller.B("mHasFoundPrey") ?
				"pathfinding_max_depth_has_target" : "pathfinding_max_depth_no_target", controller.B("mHasFoundPrey") ? 120 : 50));
			if (!blocked && !food && !held) UpdateAttackTask(controller, target, dispatch);
			if (dispatch is 11 or 12) UpdateDamageTask(controller, component, dispatch);
			// AnimalAI reads the previous path handle before PathFinding advances it this frame.
			// PhysicsAI can jump on the newly selected node one frame before PreparingJump is entered.
			if (!_suspendPath) {
				bool ordinary = dispatch is 0 or 18 && !food && !held;
				bool following = dispatch is 1 or 11 || ordinary ||
					dispatch == 12 && World.Get(controller.I("mGreatestPrey")) is { Alive: true, Dying: false };
				// The native pass allows following more than 15 frames after the last AI state switch.
				if (ordinary && target != null) {
					following = controller.I("ai_state") is 0 or 18 && World.Frame - controller.I("mAiStateLastSwitchFrame") > 15;
					if (following) AnimalPanicInput.Run(Entity.ComponentsOf("ControlsComponent"), true);
				}
				if (following && component != null) {
					if (ordinary && target != null && World.Get(controller.I("mGreatestPrey")) is { Alive: true, Dying: false } prey)
						component.SetGroundPrey(prey);
					// Target-free Default calls the node callback directly, including a completed retained handle.
					if (ordinary && target == null && component.HasCurrentNode || component.I("read_state") == 2 && component.HasRemainingNodes)
						FollowPathInput(controller, component);
					else if (ordinary && target != null || dispatch == 11 && component.I("read_state") == 2)
						AnimalPanicInput.Walk(Entity.ComponentsOf("ControlsComponent"), 0, false, World.Frame);
				}
			}
		}
		// Native PathFinding is an independent component. Its result/handle updates continue
		// while PhysicsAI is paused or has no eligible Body1.
		var path = Entity.First<PathFindingBehaviour>();
		Vec2 last = V("mLastPositionWhenHadPath");
		bool hunting = controller == null || CreaturePerception.HuntingAllowed(controller);
		// The dispatch that notices the player still selects Default. Alert suspends selection on its next dispatch.
		bool hasTargetPath = path != null && controller != null && hunting && target != null && !_suspendPath;
		bool holdPosition = HoldPosition;
		NVector goal = Goal ?? (hasTargetPath ? new(target.X, target.Y) : B("mHasLastPosition") ? new(last.X, last.Y) : new(Entity.X, Entity.Y));
		if (_suspendPath && !Goal.HasValue && path != null) goal = path.SuspendSelection();
		else if (!Direct && path != null) {
			if (pathTask is 11 or 12) goal = path.NextDamage(pathTask);
			else if (flyingBoss && (hasTargetPath || Goal.HasValue)) {
				goal = path.NextBossFlight(goal, BossClearanceRadius, HasActiveCellEater, stopAtReach: controller != null, out bool waitHold);
				holdPosition |= waitHold;
			}
			else if (isBoss && _roaming && _defaultJob.SelectsRoamingPath && !Goal.HasValue) {
				goal = path.NextBossRoam(BossClearanceRadius, flyingBoss, out bool roamHold);
				holdPosition |= roamHold;
			}
			else if (hasTargetPath || Goal.HasValue || _roaming || controller != null && pathTask is 0 or 18 && hunting)
				goal = Goal.HasValue ? path.Next(goal, Entity.First("PhysicsShapeComponent")?.F("radius_x", 8) ?? 8) :
					_roaming && _defaultJob.SelectsRoamingPath ? path.Roam() : path.NextDefault();
		}
		if (path?.HasCurrentNode == true) {
			Set("mLastPositionWhenHadPath", new Vec2(Entity.X, Entity.Y)); Set("mHasLastPosition", true);
		}
		Box2D.NetStandard.Dynamics.Bodies.Body body = null;
		float mass = 0;
		bool initialized = false;
		// The native pass sums enabled Body1 masses and selects the body's persistent uid marker.
		foreach (var component in Entity.ComponentsOf("PhysicsBodyComponent").OfType<PhysicsBodyBehaviour>()) {
			if (component.OwnedBody is not { } candidate) continue;
			if (candidate.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Static) {
				if (!B("free_if_static")) return;
				component.FreeFromAi();
				// The native pass returns immediately after freeing a static body.
				return;
			}
			mass += candidate.GetMass();
			if (!B("v0_body_id_logic", true)) {
				if (!initialized) { body = candidate; initialized = true; Set("mMainBodyFound", true); }
			}
			else {
				if (!B("mMainBodyFound")) {
					component.Set("uid", -99999); Set("mMainBodyFound", true); initialized = true;
				}
				if (component.I("uid") == -99999) body = candidate;
			}
		}
		if (initialized) Set("mStartingMass", mass);
		float startingMass = F("mStartingMass", 1);
		if (mass > 0 && startingMass > 0 && mass / startingMass < F("die_on_remaining_mass_percentage", 0.3f)) {
			World.SendDeath(Entity);
			World.Kill(Entity);
			return;
		}
		EffectControls.Prepare(Entity); // AI producers may have written new buttons; discard them before movement consumption.
		if (body == null) return;
		NVector centre = PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
		Entity.X = centre.X; Entity.Y = centre.Y;
		if (blocked || World.Frame < F("mNextFrameActive")) return;
		// The native pass uses the last path position or the just-published body COM without a valid node.
		if (!Goal.HasValue && path?.HasCurrentNode != true)
			goal = B("mHasLastPosition") ? new(last.X, last.Y) : centre;
		// The native pass is CharacterData; is_on_ground is read via native field accessor.
		var character = Entity.First("CharacterDataComponent");
		bool grounded = B("v0_jump_logic", true) && (character == null || character.B("is_on_ground"));
		if (!B("v0_jump_logic", true) && character != null && Cells.MatterSystem.World is { Rules: { } groundRules } groundCells) {
			// The native pass calls floor after adding +0.5 or -0.5; negative coordinates are deliberately biased.
			int x = (int)MathF.Floor(centre.X + (centre.X < 0 ? -.5f : .5f));
			int y = (int)MathF.Floor(centre.Y + (centre.Y < 0 ? -.5f : .5f));
			int bottom = y + (int)character.F("collision_aabb_max_y") + 4;
			bool Platform(int cx, int cy) {
				if (Cells.BodyCells.TryCell(cx, cy, out var owner, out ushort bodyMaterial))
					return owner != body && BodyPlatform.CarriesCharacters(groundRules.Defs[bodyMaterial]);
				ushort material = groundCells.MaterialAt(cx, cy, out bool occupied);
				if (material == 0) return occupied;
				int platform = BodyPlatform.Type(groundRules.Defs[material]);
				if (!groundRules.LiquidCell[material])
					return platform >= 0 ? platform == 1 : groundCells.M.Kind[material] == Core.Cells.CellKind.Solid;
				if (!groundRules.Sand[material] || platform == 0) return false;
				if (groundCells.M.Kind[material] == Core.Cells.CellKind.Solid) return true;
				var chunk = groundCells.GetChunk(cx >> Core.Cells.CellChunk.Bits, cy >> Core.Cells.CellChunk.Bits);
				return chunk != null && Cells.PhysicsSystem.World?.TerrainValue(chunk, cx & Core.Cells.CellChunk.Mask, cy & Core.Cells.CellChunk.Mask) > 0;
			}
			for (int cy = y; cy <= bottom && !grounded; cy++)
				grounded = Platform(x, cy) || Platform(x - 3, cy) || Platform(x + 3, cy);
		}
		bool swimming = false;
		if (!B("v0_swim_logic", true) && path != null && (path.B("can_dive") || path.B("can_swim_on_surface")) &&
			Cells.MatterSystem.World is { Rules: { } rules } cells) {
			// liquid-cell class, excluding liquid_sand. Integer conversion precedes offsets.
			bool Liquid(int x, int y) {
				ushort material = cells.MaterialAt(x, y);
				return material != 0 && rules.LiquidCell[material] && !rules.Sand[material];
			}
			int x = (int)Entity.X, y = (int)Entity.Y, sideX = I("swim_check_side_x", 4), sideY = I("swim_check_side_y", -2);
			swimming = (Liquid(x, y + I("swim_check_y_min", -2)) || Liquid(x, y + I("swim_check_y_max", 2))) &&
				(Liquid(x - sideX, y + sideY) || Liquid(x + sideX, y + sideY));
		}
		// Authority owns the full Terraria tile map; active bosses stay inside the playable border so they cannot stall in the 40-tile unplayable rim.
		float bossMinX = 0f, bossMinY = 0f, bossMaxX = Main.maxTilesX * WorldScale.NoitaPixelsPerTile, bossMaxY = Main.maxTilesY * WorldScale.NoitaPixelsPerTile;
		if (isBoss) {
			BossNavigationRules.ComputePlayableBounds(Main.maxTilesX, Main.maxTilesY, BossClearanceRadius,
				out bossMinX, out bossMinY, out bossMaxX, out bossMaxY);
			goal = new NVector(Math.Clamp(goal.X, bossMinX, bossMaxX), Math.Clamp(goal.Y, bossMinY, bossMaxY));
		}
		bool Available(int x, int y) => isBoss
			? x >= bossMinX && y >= bossMinY && x <= bossMaxX && y <= bossMaxY
			: x >= 0 && y >= 0 && x < Main.maxTilesX * WorldScale.NoitaPixelsPerTile && y < Main.maxTilesY * WorldScale.NoitaPixelsPerTile;
		if(path?.HasCurrentNode==true && path.CurrentJumpVelocity!=NVector.Zero &&
			(B("v0_jump_logic",true)||grounded||swimming)) {
			if(B("v0_jump_logic",true))body.ApplyForceToCenter(PhysicsPathJump.LegacyForce(centre,goal,mass),true);
			else body.SetLinearVelocity(PhysicsPathJump.Velocity(centre,goal,path.F("jump_speed",200),PhysicsWorld.Gravity*body.GetGravityScale(),swimming));
			float torque=F("torque_jump_random",1);
			body.ApplyTorque(-torque+2*torque*(World.Random.Next(0,32767)/32767f),true);
			Set("mNextFrameActive",World.Frame+20);
			return;
		}
		if (isBoss && !holdPosition && (!Direct && path?.HasCurrentNode != true && !Goal.HasValue && goal == centre ||
			NVector.DistanceSquared(centre, goal) <= 1f))
			holdPosition = true;
		CreatureSteering.Apply(body, this, goal, grounded: grounded, swimming: swimming, totalMass: mass, available: Available, holdPosition: holdPosition);
	}

	private void UpdateDamageTask(NoitaComponent animal, PathFindingBehaviour path, int task)
	{
		var controls = Entity.ComponentsOf("ControlsComponent").ToArray();
		if (task == 12) {
			var prey = World.Get(animal.I("mGreatestPrey"));
			if (prey?.Alive != true || prey.Dying || path == null) return;
			path.SetEscapeTarget(new(prey.X, prey.Y), animal.F("hide_from_prey_target_distance", 200));
			SelectAttack(animal, prey, allowBasicRanged: false);
			if (!path.HasCurrentNode || !path.HasRemainingNodes || path.B("path_is_stuck")) {
				AnimalPanicInput.EscapeWithoutPath(controls, World.Frame, Entity.X - prey.X, () => World.Random.Next(0, 32767));
				return;
			}
			AnimalPanicInput.Run(controls, animal.I("mGreatestPrey") != 0 || animal.I("mGreatestThreat") != 0);
			return;
		}
		if (path != null && path.I("read_state") != 2)
			AnimalPanicInput.Burning(animal, _defaultJob.Tasks, controls, () => World.Random.Next(0, 32767));
		else AnimalPanicInput.Run(controls, true);
	}
}

public sealed class IKLimbWalkerBehaviour() : NoitaComponent("IKLimbWalkerComponent"), IOrdered
{
	public int Order => 60;
	internal bool PlayerDriven { get; set; }
	private static bool _scopeNoted;
	private Func<int> _random;
	private Func<NVector, NVector, LimbKinematics.RayHit> _trace;
	public override void OnAdded()
	{
		if (Entity.Parent is { } parent) LimbKinematics.InitializeWalker(this, new(parent.X, parent.Y));
		if (_scopeNoted) return;
		_scopeNoted = true;
		NoitaWorldMod.Instance?.Logger.Warn("IK walking [ik_scope]: movement targets and two-circle poses follow native rules; shared engine random consumption and generic affect_flying remain host-adapted.");
	}
	private LimbKinematics.RayHit Trace(NVector start, NVector end)
	{
		ushort skip = (ushort)I("ray_skip_material");
		if (skip == 0 && Cells.MatterSystem.World is { } cells) {
			skip = cells.M.Id("aluminium");
			Set("ray_skip_material", (int)skip);
		}
		var hit = AnimalSurfaceRay.Trace(start, end, skip, PhysicsAIBehaviour.AttackRayCell);
		return new(hit.Hit, hit.Point);
	}
	public override void Update()
	{
		if (PlayerDriven) return;
		if (Entity.First("IKLimbComponent") is not { } limb) return;
		_random ??= LimbAnimationRandom.For(World);
		_trace ??= Trace;
		LimbKinematics.Walk(this, limb, new(Entity.X, Entity.Y), _random, _trace);
	}
}

public sealed partial class IKLimbBehaviour() : NoitaComponent("IKLimbComponent"), IOrdered
{
	public int Order => 65;
	internal EntityLimb? ReplicaLimb(List<DrawPart> parts)
	{
		// The same first two sprite components are positioned by Update. A hidden or separately
		// submitted sprite does not occupy an index in the complete look.
		if (parts.Count < 2)
			return null;
		Span<byte> indices = stackalloc byte[3];
		int count = 0;
		foreach (var component in Entity.Components) {
			if (component is not SpriteBehaviour sprite)
				continue;
			indices[count++] = RecordedSegment(parts, sprite);
			if (count == indices.Length)
				break;
		}
		if (count < 2 || indices[1] == EntityLimb.NoKnee)
			return null;
		var limb = new EntityLimb(indices[0], indices[1], count == 3 ? indices[2] : EntityLimb.NoKnee);
		return limb.Valid(CollectionsMarshal.AsSpan(parts)) ? limb : null;
	}

	private static byte RecordedSegment(List<DrawPart> parts, SpriteBehaviour sprite)
	{
		if (sprite.DrawAt == null || sprite.DrawRotation == null || sprite.AbsoluteDrawScale == null)
			return EntityLimb.NoKnee;
		int found = EntityLimb.NoKnee;
		for (int i = 0; i < parts.Count; i++) {
			if (parts[i].SortKey != sprite.Id)
				continue;
			if (found != EntityLimb.NoKnee)
				return EntityLimb.NoKnee;
			found = i;
		}
		return (byte)found;
	}

	public override void OnAdded()
	{
		if (Entity.Parent?.Components.OfType<IKLimbsAnimatorBehaviour>().FirstOrDefault()?.Initialized == true) return;
		if (Entity.Parent is { } parent) Set("end_position", new Vec2(parent.X, parent.Y));
	}
	public override void Update()
	{
		NVector start = new(Entity.X, Entity.Y);
		LimbKinematics.Pose pose = LimbKinematics.Solve(this, start);
		SpriteBehaviour[] sprites = Entity.Components.OfType<SpriteBehaviour>().ToArray();
		if (sprites.Length < 2) return;
		for (int index = 0; index < 2; index++) {
			Vector2 previous = (sprites[index].DrawAt ?? Vector2.Zero) / NoitaScale.Px;
			Set(index == 0 ? "mPart0PrevPos" : "mPart1PrevPos", new Vec2(previous.X, previous.Y));
			Set(index == 0 ? "mPart0PrevRotation" : "mPart1PrevRotation", sprites[index].DrawRotation ?? 0f);
		}
		Place(sprites[0], start, pose.Knee, pose.ThighExtra);
		Place(sprites[1], pose.Knee, pose.End, 0);
		if (sprites.Length > 2) {
			sprites[2].DrawAt = new Vector2(pose.Knee.X, pose.Knee.Y) * NoitaScale.Px;
			sprites[2].DrawRotation = MathF.Atan2(pose.End.Y - pose.Knee.Y, pose.End.X - pose.Knee.X);
			sprites[2].AbsoluteDrawScale = Vector2.One;
		}
	}
	private static void Place(SpriteBehaviour sprite, NVector a, NVector b, float extra)
	{
		sprite.DrawAt = new Vector2(a.X, a.Y) * NoitaScale.Px;
		sprite.DrawRotation = MathF.Atan2(b.Y - a.Y, b.X - a.X);
		int width = sprite.ResourceAnimation?.FrameWidth ?? 0;
		if (width <= 0 && sprite.Def?.ImageFile is { } image) width = NoitaRuntime.Image(image)?.Width ?? 0;
		if (width > 0) sprite.AbsoluteDrawScale = new Vector2((NVector.Distance(a, b) + extra) / width, 1);
	}
}

public sealed class BossHealthBarBehaviour() : NoitaComponent("BossHealthBarComponent")
{
	public override void Update()
	{
		if (Entity is NpcProxy p) p.Npc.boss = true;
	}
}

public sealed class ItemChestBehaviour() : NoitaComponent("ItemChestComponent")
{
	private bool _dropped;
	public override void OnEntityDeath()
	{
		if (!Enabled || _dropped || World is not TWorld w || Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) return;
		_dropped = true;
		if (B("enemy_drop") && Entity is not NpcProxy) NoitaDropsNPC.DropEnemy(new Terraria.DataStructures.EntitySource_Misc("enemy drop"),
			new Vector2(Entity.X, Entity.Y) * NoitaScale.Px, Math.Max(0, I("level")));
		foreach (string file in S("other_entities_to_spawn").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
			NoitaEntity item = w.Spawn(file, Entity.X, Entity.Y);
			LiteAcquisition.TrackNative(item, Entity);
			global::NoitaWorld.Content.World.NoitaPersistence.MarkWorldBorn(item);
		}
		foreach (string action in S("actions").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
			LiteAcquisition.TrackNative(w.CreateActionItem(action, Entity.X, Entity.Y), Entity);
		Set("other_entities_to_spawn", "");
		Set("actions", "");
	}
}
