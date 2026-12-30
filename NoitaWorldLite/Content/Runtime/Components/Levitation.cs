using System;
using System.Linq;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using NVector = System.Numerics.Vector2;
using XVector = Microsoft.Xna.Framework.Vector2;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Native levitation pass: capture in a square, retain until expiry, control from the caster's aim. The GameEffect
/// LEVITATION is the accompanying status; it does not supply the motion.
/// </summary>
public sealed class LevitationBehaviour() : NoitaComponent("LevitationComponent"), IOrdered
{
	public int Order => 73;
	private static readonly LevitationRules.Captures<NoitaEntity, NoitaEntity> Entities = new();
	private static readonly LevitationRules.Captures<Body, NoitaEntity> Bodies = new();
	private static TWorld _world;
	private static PhysicsWorld _physics;

	public static void ClearWorld()
	{
		Entities.Clear(); Bodies.Clear(); _world = null; _physics = null;
	}

	public override void OnAdded() => BodyDamage.Note("levitation_scope",
		"Levitation uses player aim or non-player path clearance; capture persistence remains incomplete");

	public override void Update()
	{
		if (World is not TWorld world || Main.netMode == NetmodeID.MultiplayerClient) return;
		if (_world != world) { ClearWorld(); _world = world; }
		NoitaEntity source = Entity.First<ProjectileBehaviour>()?.Shooter;
		if (!SourceAlive(source)) return;
		foreach (NPC npc in Main.ActiveNPCs) world.NpcEntity(npc);
		foreach (Player player in Main.ActivePlayers) if (!player.dead) world.PlayerEntity(player);
		float radius = Math.Max(0, F("radius", 20));
		int lifetime = I("effect_lifetime_frames", 600);
		foreach (NoitaEntity target in world.Entities) {
			if (!TargetAlive(target) || Math.Abs(target.X - Entity.X) > radius || Math.Abs(target.Y - Entity.Y) > radius) continue;
			if (target.First("CharacterDataComponent") == null && target.First("VelocityComponent") == null) continue;
			Entities.Capture(target, source, F("entity_force", 0.3f), world.Frame, lifetime);
		}
		if (Cells.PhysicsSystem.World is not { } physics) return;
		if (_physics != physics) { Bodies.Clear(); _physics = physics; }
		physics.B2.QueryAABB(fixture => {
			Body body = fixture.Body;
			if (body.Type() == BodyType.Dynamic)
				Bodies.Capture(body, source, F("box2d_force", 0.3f), world.Frame, lifetime);
			return true;
		}, new AABB(PhysicsWorld.ToMeters(Entity.X - radius, Entity.Y - radius), PhysicsWorld.ToMeters(Entity.X + radius, Entity.Y + radius)));
	}

	private static bool SourceAlive(NoitaEntity source) => TargetAlive(source);
	private static bool TargetAlive(NoitaEntity target) => target?.Alive == true && !PlayerCessation.IsAbsent(target) && target switch {
		PlayerProxy p => p.Player.active && !p.Player.dead,
		NpcProxy n => n.Npc.active && !n.Retired,
		_ => true,
	};
	private static NVector Control(NoitaEntity source, float targetX, float targetY)
	{
		if (source is PlayerProxy player) {
			XVector aim = (PlayerAim.Of(player.Player) - player.Player.Center) / NoitaScale.Px;
			return new NVector(aim.X, aim.Y);
		}
		// The native pass truncates the supplied coordinates and selects a native 4 px path node. The native passes are
		// its upper/left/right neighbours. Their stored clearance byte is the same one consumed
		// (FlyingPathSearch.NodeCost).
		int x = (int)targetX, y = (int)targetY;
		byte? At(int px, int py) => _world.FlightGrid.TryClearance(new(px, py), out byte value) ? value : null;
		return LevitationRules.NonPlayerControl(_world.Frame * NoitaScale.Dt, At(x, y), At(x, y - 4), At(x - 4, y), At(x + 4, y));
	}

	/// <summary>Apply once after all field components, including after the field that captured an object has expired.</summary>
	public static void Tick(TWorld world)
	{
		if (_world != world || Main.netMode == NetmodeID.MultiplayerClient) return;
		Entities.Prune(world.Frame, TargetAlive, SourceAlive);
		foreach (var (target, entry) in Entities.Entries) {
			// Host characters apply the desired velocity immediately before their next movement; native gravity
			// compensation belongs to the ordinary VelocityComponent path below.
			if (target is PlayerProxy or NpcProxy) continue;
			if (target.First("VelocityComponent") is not { } velocity) continue;
			NVector value = LevitationRules.Velocity(Control(entry.Source, target.X, target.Y), entry.Force,
				new NVector(velocity.F("gravity_x"), velocity.F("gravity_y", 400)), NoitaScale.Dt);
			velocity.Set("mVelocity", new Vec2(value.X, value.Y));
		}
		if (_physics == null || _physics != Cells.PhysicsSystem.World) { Bodies.Clear(); return; }
		Bodies.Prune(world.Frame, b => _physics.Dynamic.Contains(b), SourceAlive);
		foreach (var (body, entry) in Bodies.Entries) {
			NVector center = PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
			body.ApplyForceToCenter(LevitationRules.BodyForce(Control(entry.Source, center.X, center.Y), entry.Force,
				_physics.B2.GetGravity(), body.GetMass(), PhysicsWorld.PxPerMeter), true);
		}
	}

	public static LevitationControl HostControl(NoitaEntity target)
	{
		if (target == null || _world == null || _world != TWorld.Instance || !TargetAlive(target) ||
			!Entities.TryGet(target, _world.Frame, out var entry) || !SourceAlive(entry.Source)) return default;
		NVector value = Control(entry.Source, target.X, target.Y) * entry.Force;
		XVector velocity = NoitaScale.VelToWorld(new XVector(value.X, value.Y));
		return new(LevitationControl.Remaining(entry.Until, _world.Frame), velocity.X, velocity.Y);
	}

	public static bool TryHostVelocity(NoitaEntity target, out XVector velocity)
	{
		LevitationControl control = HostControl(target);
		velocity = new(control.VelocityX, control.VelocityY);
		return control.Active;
	}
}

public sealed class LevitationPlayer : ModPlayer
{
	private readonly LevitationLease _lease = new();
	internal void FromServer(LevitationControl control, double age)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) _lease.Set(control, age, Main.GameUpdateCount);
	}
	public override void OnEnterWorld() => _lease.Clear();
	public override void PlayerDisconnect() => _lease.Clear();
	public override void UpdateDead() => _lease.Clear();
	public override void PreUpdateMovement()
	{
		if (!Player.active || Player.dead || PlayerCessation.IsAbsent(Player)) { _lease.Clear(); return; }
		XVector velocity;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (!_lease.TryGet(Main.GameUpdateCount, false, out var control)) return;
			velocity = new(control.VelocityX, control.VelocityY);
		}
		else if (!LevitationBehaviour.TryHostVelocity(TWorld.Instance?.PlayerEntityIfAny(Player), out velocity)) return;
		Player.velocity = velocity;
		Player.fallStart = (int)(Player.position.Y / 16);
	}
}

public sealed class LevitationNPC : GlobalNPC
{
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);

	public override void PostAI(NPC npc)
	{
		if (LevitationBehaviour.TryHostVelocity(TWorld.Instance?.NpcEntityIfAny(npc), out var velocity)) {
			npc.velocity = velocity;
			npc.GravityMultiplier *= 0;
			if (Main.netMode == NetmodeID.Server && (Main.GameUpdateCount + (uint)npc.whoAmI) % 6 == 0) npc.netUpdate = true;
		}
	}
}
