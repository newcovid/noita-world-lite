using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkMovement
{
	private const int KickRange = 18, GrabRange = 250;
	private const float MaxHoldDistance = 78 * NoitaScale.Px;
	internal const uint KickWindup = 18;
	private const string Lukki = "data/entities/misc/perks/attack_foot/";
	private const string Leggy = "data/entities/misc/perks/attack_leggy/";
	private const string PlayerSoundBank = "data/audio/Desktop/player.bank";
	internal static readonly Terraria.Audio.SoundStyle KickFallback = SoundID.DD2_MonkStaffSwing with { Volume = .55f };
	private enum Mutation : byte { None, Lukki, Leggy }
	private sealed class BodyGrip
	{
		public LitePerkMovement Holder;
		public int LastImpulse = int.MinValue;
		public int Caster;
		public bool DirectThrow;
	}

	private static readonly ConditionalWeakTable<Body, BodyGrip> Grips = new();
	private static readonly ConditionalWeakTable<bool[,], int[]> GripPixels = new();
	private readonly List<(int[] Pixels, int Width, Vector2 Pivot)> _gripShapes = new();
	private readonly List<NoitaEntity> _limbs = new(5);
	private Mutation _shape;
	private Body _held;
	private Vector2 _grabAim;
	private uint _grabStarted;
	private ulong _nextKick;
	private (Vector2 Aim, uint Started, bool AuthoredSound)? _pendingKick;
	private (byte Pose, uint Started)? _kickPose;
	private (uint Started, uint Delay)? _kickSound;
	internal static event Action<Player, Vector2, Vector2> Kicked;
	internal static event Action<Player, uint> KickSoundRequested;
	internal bool HoldingBody => _held != null;
	internal static bool IsBodyHeldByAnyPlayer(Body body) =>
		body != null && Grips.TryGetValue(body, out BodyGrip grip) &&
		grip.Holder is { Player: { active: true, dead: false, ghost: false } } holder &&
		holder._held == body;

	private Mutation ActiveShape => Has("ATTACK_FOOT") ? Mutation.Lukki : Has("LEGGY_FEET") ? Mutation.Leggy : Mutation.None;
	internal static void ClearMovementWorld() => Grips.Clear();
	internal static bool IsMutationLimb(string file) => file?.StartsWith(Lukki, StringComparison.Ordinal) == true ||
		file?.StartsWith(Leggy, StringComparison.Ordinal) == true;

	private static bool Enemy(NPC npc) => npc.active && !npc.friendly && !npc.townNPC &&
		!npc.CountsAsACritter && npc.life > 0 && !npc.dontTakeDamage && !npc.immortal &&
		npc.CanBeChasedBy() && !TWorld.IsTargetProxy(npc);

	private Vector2 Direction(Vector2 aim, Vector2? origin = null)
	{
		Vector2 d = aim - (origin ?? Player.Center);
		return d.LengthSquared() >= 1 && float.IsFinite(d.LengthSquared()) ? Vector2.Normalize(d)
			: new Vector2(Player.direction == -1 ? -1 : 1, 0);
	}

	private static bool Visible(Vector2 from, Vector2 to) => Collision.CanHitLine(from, 1, 1, to, 1, 1);

	internal bool Kick(Vector2 aim)
	{
		if (!Authority.Write() || !ControlsAvailable() || TWorld.Instance is not { } world || Main.GameUpdateCount < _nextKick) return false;
		Vector2 origin = Player.Center, direction = Direction(aim);
		bool strong = Has("STRONG_KICK");
		bool telekinesis = Has("TELEKINESIS");
		_nextKick = Main.GameUpdateCount + (telekinesis && _held == null ? 8UL : 20UL);
		if (telekinesis) {
			bool searching = _held == null;
			bool used = UseTelekinesis(world, aim, direction, strong);
			// The original sends Message_Kick after the search, including a miss. Throwing a held body is separate.
			if (searching) Player.GetModPlayer<WitchPlayer>().RevealSprite();
			return used;
		}

		ReleaseGrab();
		byte pose = (byte)(Main.rand.Next(101) < 50 ? 1 : 0);
		if (Player.controlDown && Grounded()) pose |= 2;
		if (direction.X < 0 || direction.X == 0 && Player.direction == -1) pose |= 4;
		UpdateKickSound();
		_pendingKick = (aim, Main.GameUpdateCount, ScheduleKickSound(pose));
		ShowKick(pose);
		NetworkPerkActions.SendKickPose(Player, pose);
		return true;
	}

	internal void ShowKick(byte pose) => _kickPose = (pose, Main.GameUpdateCount);

	private bool ScheduleKickSound(byte pose)
	{
		if (!NativeAudioSystem.CanPublish || NoitaRuntime.Vfs == null)
			return false;
		var sprite = SpriteDef.Load(NoitaRuntime.Vfs, WitchSprite.BodyFile);
		var animation = WitchSprite.KickAnimation(sprite, pose);
		if (animation == null)
			return false;
		foreach (var cue in animation.Events) {
			if (cue.Name != "kick" || cue.CheckPhysicsMaterial || cue.OnFinished || cue.Probability < 1 ||
				cue.Frame < 0 || cue.Frame >= animation.FrameCount)
				continue;
			double delay = Math.Ceiling(cue.Frame * animation.FrameWait * 60d);
			if (delay is >= 0 and < 60) {
				_kickSound = (Main.GameUpdateCount, (uint)delay);
				return true;
			}
		}
		return false;
	}

	private void UpdateKickSound()
	{
		if (_kickSound is not { } sound)
			return;
		if (!ControlsAvailable() || Has("TELEKINESIS")) {
			_kickSound = null;
			return;
		}
		uint age = unchecked(Main.GameUpdateCount - sound.Started);
		if (age < sound.Delay)
			return;
		_kickSound = null;
		Vector2 origin = Player.Center;
		Vector2 position = NoitaScale.FromWorld(origin);
		KickSoundRequested?.Invoke(Player, age);
		if (!NativeAudioSystem.TryPlay(PlayerSoundBank, "player/kick", position.X, position.Y, KickFallback))
			Cosmetics.Sound(KickFallback, origin);
	}

	internal bool KickPose(out byte pose, out uint age)
	{
		pose = 0;
		age = 0;
		if (_kickPose is not { } playback || !ControlsAvailable())
			return false;
		age = unchecked(Main.GameUpdateCount - playback.Started);
		pose = playback.Pose;
		return age < 60;
	}

	private void FinishKick(TWorld world)
	{
		if (_pendingKick is not { } kick || unchecked(Main.GameUpdateCount - kick.Started) < KickWindup)
			return;
		_pendingKick = null;
		if (!ControlsAvailable() || Has("TELEKINESIS")) return;
		Vector2 origin = Player.Center, direction = Direction(kick.Aim);
		bool strong = Has("STRONG_KICK");
		var source = world.PlayerEntity(Player);
		using var terrain = TerrainProtection.Enter(source);
		if (!KickTablets(source, kick.Aim, strong, world.Frame))
			KickNearby(world, Player, source, origin, direction, strong);
		if (strong) KickCrack(world, source, origin, direction);
		if (!kick.AuthoredSound)
			Cosmetics.Sound(KickFallback, origin);
		Player.GetModPlayer<WitchPlayer>().RevealSprite();
		Kicked?.Invoke(Player, origin, direction);
	}

	private static void KickNearby(TWorld world, Player player, NoitaEntity source, Vector2 origin, Vector2 direction, bool strong)
	{
		float reach = KickRange * NoitaScale.Px;
		var body = BodyAlongRay(origin, direction, reach) ?? BodyInKickZone(player, origin, direction, reach);
		NPC enemy = NearestEnemy(origin, reach, direction);
		if (body != null && (enemy == null || Vector2.DistanceSquared(origin, BodyCenter(body)) <
			Vector2.DistanceSquared(origin, enemy.Center)))
			Impulse(body, direction, strong ? 12 * 1.7f : 12, source, world.Frame);
		else if (enemy != null)
			Damage.Apply(world.NpcEntity(enemy), (strong ? 2.44f : .04f) * Balance.NoitaDamageUnit,
				source, direction, false, knockback: strong ? 8 : 3, damageType: "kick");
	}

	private static Body BodyInKickZone(Player player, Vector2 origin, Vector2 direction, float reach)
	{
		if (PhysicsSystem.World is not { } physics) return null;
		Vector2 end = origin + direction * reach;
		Rectangle hitbox = player.Hitbox;
		hitbox.Inflate(10, 10);
		float minX = MathF.Min(hitbox.Left, end.X - 16) / NoitaScale.Px;
		float minY = MathF.Min(hitbox.Top, end.Y - 16) / NoitaScale.Px;
		float maxX = MathF.Max(hitbox.Right, end.X + 16) / NoitaScale.Px;
		float maxY = MathF.Max(hitbox.Bottom + 12, end.Y + 16) / NoitaScale.Px;
		var area = new Box2D.NetStandard.Collision.AABB(
			PhysicsWorld.ToMetersPrecise(minX, minY),
			PhysicsWorld.ToMetersPrecise(maxX, maxY));
		Vector2 feet = player.gravDir > 0
			? new Vector2(origin.X, player.Bottom.Y - 4)
			: new Vector2(origin.X, player.Top.Y + 4);
		float maxDistSq = (reach + 28) * (reach + 28);
		Body best = null;
		float bestDistSq = float.PositiveInfinity;
		var seen = new HashSet<Body>();
		physics.B2.QueryAABB(fixture => {
			Body candidate = fixture.GetBody();
			if (!seen.Add(candidate) || !LooseBody(candidate))
				return true;
			Vector2 center = BodyCenter(candidate);
			Vector2 toBody = center - origin;
			float distSq = toBody.LengthSquared();
			if (distSq > maxDistSq || distSq >= bestDistSq)
				return true;
			bool overlapsPlayer = hitbox.Contains((int)center.X, (int)center.Y);
			if (!overlapsPlayer && distSq > 1f && Vector2.Dot(direction, Vector2.Normalize(toBody)) < -0.1f)
				return true;
			if (!Visible(origin, center) && !Visible(feet, center))
				return true;
			best = candidate;
			bestDistSq = distSq;
			return true;
		}, area);
		return best;
	}

	private bool KickTablets(NoitaEntity source, Vector2 aim, bool strong, long frame)
	{
		if (PhysicsSystem.World is not { } physics) return false;
		Vector2 worldFeet = Player.gravDir > 0 ? Player.Bottom : Player.Top;
		Vector2 feet = worldFeet / NoitaScale.Px;
		Vector2 direction = Direction(aim, worldFeet);
		// Noita uses kick_pos at the feet. The native pass queries the surrounding box and applies a mass-capped one-tick
		// impulse at that point, so a tablet can spin and retains its pickup identity.
		const float radius = 3;
		const float baseImpulse = 28, maximumDeltaSpeed = 12;
		var area = new Box2D.NetStandard.Collision.AABB(PhysicsWorld.ToMetersPrecise(feet.X - radius, feet.Y - radius),
			PhysicsWorld.ToMetersPrecise(feet.X + radius, feet.Y + radius));
		var hit = new HashSet<Body>();
		physics.B2.QueryAABB(fixture => {
			Body body = fixture.GetBody();
			if (body.Type() != BodyType.Dynamic || BodyDamage.OwnerOf(body) is not { Alive: true, Parent: null, Host: null } item ||
				body.GetJointList() != null || !LiteItemAcquisition.IsTablet(item.FilePath) || TerrainProtection.FromEnemy(item) ||
				BuildingAt(BodyCenter(body)) || Grips.TryGetValue(body, out var held) && held.Holder != null ||
				!Visible(worldFeet - Vector2.UnitY * Player.gravDir, BodyCenter(body)))
				return true;
			hit.Add(body);
			return true;
		}, area);
		var point = PhysicsWorld.ToMetersPrecise(feet.X, feet.Y);
		foreach (Body body in hit) {
			double impulse = Math.Min(baseImpulse, maximumDeltaSpeed * body.GetMass()) * (strong ? 1.7 : 1);
			body.ApplyLinearImpulse(new(direction.X * impulse, direction.Y * impulse), point);
			CreditImpulse(body, source, frame, directThrow: false);
		}
		return hit.Count != 0;
	}

	private static void KickCrack(TWorld world, NoitaEntity source, Vector2 origin, Vector2 direction)
	{
		Vector2 from = origin / NoitaScale.Px, to = from + direction * KickRange;
		var hit = world.RaytraceTerrain(from.X, from.Y, to.X, to.Y, 0);
		if (!hit.hit) return;
		Vector2 contact = new Vector2(hit.x, hit.y) + direction;
		int cx = (int)contact.X, cy = (int)contact.Y;
		int x = cx >> WorldScale.TileBits, y = cy >> WorldScale.TileBits;
		if (!TerrainProtection.CanDamageTile(x, y, source)) return;
		ushort material = MatterSystem.World?.MaterialAt(cx, cy) ?? 0;
		var data = material == 0 ? null : MatterSystem.Rules.Defs[material];
		bool brittle = data != null && data.S("convert_to_box2d_material").Length != 0 &&
			(data.Name.StartsWith("ice_", StringComparison.Ordinal) || data.Name == "glass_static");
		if (!brittle) return;
		world.Spawn("data/entities/misc/crack_ice.xml", cx, cy);
	}

	private bool UseTelekinesis(TWorld world, Vector2 aim, Vector2 direction, bool strong)
	{
		if (_held is { } held) {
			ReleaseGrab();
			if (!LooseBody(held, allowTablets: true)) return false;
			ThrowFeedback(world.Particles, GrabTarget(aim, direction, BodyCenter(held)), direction);
			Impulse(held, direction, strong ? 50 : 25, world.PlayerEntity(Player), world.Frame, directThrow: true);
			Player.GetModPlayer<LitePerkTactics>().Expose();
			return true;
		}

		Body body = BodyAlongRay(Player.Center, direction, GrabRange * NoitaScale.Px, allowTablets: true);
		if (body == null) return false;
		BodyGrip grip = Grips.GetOrCreateValue(body);
		if (grip.Holder != null || !CanHoldBodyAt(BodyCenter(body))) return false;
		_held = body;
		_grabAim = aim;
		_grabStarted = Main.GameUpdateCount;
		grip.Holder = this;
		Cosmetics.Shake(Player.Center, 4 + 3 * SparkRoll());
		return true;
	}

	private bool CanHoldBodyAt(Vector2 at)
	{
		float max = GrabRange * NoitaScale.Px;
		return Vector2.DistanceSquared(at, Player.Center) <= max * max && Visible(Player.Center, at);
	}

	private Vector2 GrabTarget(Vector2 aim, Vector2 direction, Vector2 bodyAt)
	{
		float distance = Math.Clamp(Vector2.Distance(Player.Center, aim), 50, MaxHoldDistance);
		Vector2 target = Player.Center + direction * distance;
		return Visible(Player.Center, target) ? target : bodyAt;
	}

	private void UpdateGrab(TWorld world)
	{
		if (_held == null) return;
		if (!Has("TELEKINESIS") || !ControlsAvailable() || !LooseBody(_held, this, allowTablets: true)) {
			ReleaseGrab();
			return;
		}
		Vector2 at = BodyCenter(_held);
		if (!CanHoldBodyAt(at)) {
			ReleaseGrab();
			return;
		}
		Vector2 aim = PlayerAim.Of(Player);
		if (!float.IsFinite(aim.X) || !float.IsFinite(aim.Y) || aim == Vector2.Zero) aim = _grabAim;
		Vector2 target = GrabTarget(aim, Direction(aim), at);
		NVector error = new NVector(target.X - at.X, target.Y - at.Y) / (NoitaScale.Px * PhysicsWorld.PxPerMeter);
		NVector force = error * 30 - _held.GetLinearVelocity() * 10;
		if (force.LengthSquared() > 70 * 70) force = NVector.Normalize(force) * 70;
		force -= PhysicsSystem.World.B2.GetGravity() * _held.GetGravityScale();
		_held.ApplyForceToCenter(force * _held.GetMass(), true);
		BodyGrip grip = Grips.GetOrCreateValue(_held);
		grip.LastImpulse = unchecked((int)world.Frame);
		grip.Caster = world.PlayerEntity(Player).Id;
		grip.DirectThrow = true;
		HoldFeedback(world.Particles, _held, target - at);
	}

	// The original emits the blue particles from occupied body pixels during the hold, and from its target on throw.
	private void HoldFeedback(Particles particles, Body body, Vector2 delta)
	{
		float age = (Main.GameUpdateCount - _grabStarted) * NoitaScale.Dt;
		if (age == 0) return;
		int count = Random.Shared.Next(4) + (age < .2f ? Random.Shared.Next(4) : 0);
		if (count == 0) return;
		_gripShapes.Clear();
		if (BodyDamage.OwnerOf(body) is { } owner) {
			if (owner.First<FallingGround>() is { } loose && loose.Body == body && loose.Mask != null)
				AddGripShape(loose.Mask, loose.Pivot);
			else
				foreach (var (_, mask, pivot, _) in BodyDamage.Shapes(owner, body))
					AddGripShape(mask, pivot);
		}
		if (_gripShapes.Count == 0) return;
		Vector2 velocity = Vector2.Zero;
		float distance = delta.Length() / NoitaScale.Px;
		if (age < .5f && distance > 0) {
			float meters = distance / PhysicsWorld.PxPerMeter;
			float speed = distance < 1 ? .1f : distance >= 10 ? 30 : Math.Clamp(meters * meters, 10, 1000);
			velocity = Vector2.Normalize(delta) * speed * Math.Min(1, age / .35f);
		}
		Color color = Particles.GridMaterialLook("spark_blue").color;
		for (int i = 0; i < count; i++) {
			var (pixels, width, pivot) = _gripShapes[Random.Shared.Next(_gripShapes.Count)];
			int index = pixels[Random.Shared.Next(pixels.Length)];
			NVector local = new(index % width - pivot.X, index / width - pivot.Y);
			NVector at = body.GetWorldPoint(local / PhysicsWorld.PxPerMeter) * (PhysicsWorld.PxPerMeter * NoitaScale.Px);
			EmitBlue(particles, new Vector2(at.X, at.Y), velocity * (.5f + 2 * SparkRoll()), color, .5f + SparkRoll(), .5f + SparkRoll(), collide: false);
		}
	}

	private static void ThrowFeedback(Particles particles, Vector2 at, Vector2 direction)
	{
		Color color = Particles.GridMaterialLook("spark_blue").color;
		int count = Random.Shared.Next(20, 41);
		float facing = MathF.Atan2(direction.Y, direction.X);
		for (int i = 0; i < count; i++) {
			Vector2 offset = new Vector2(10 * SparkRoll() - 5, 10 * SparkRoll() - 5) * NoitaScale.Px;
			bool collide = Random.Shared.Next(100) >= 80;
			float life = .25f + SparkRoll() * (collide ? 3.25f : .5f);
			var (sin, cos) = MathF.SinCos(facing + .4f * SparkRoll() - .2f);
			Vector2 velocity = new Vector2(cos, sin) * (25 + 100 * SparkRoll());
			EmitBlue(particles, at + offset, velocity, color, life, 1 + 2 * SparkRoll(), collide);
		}
		Cosmetics.Shake(at, 5 + 2 * SparkRoll());
	}

	private static float SparkRoll() => Random.Shared.Next(32768) / 32767f;

	private static void EmitBlue(Particles particles, Vector2 at, Vector2 velocity, Color color, float seconds, float airForce, bool collide) =>
		particles.Emit(at, NoitaScale.VelToWorld(velocity), color, NoitaScale.SecondsToTicks(seconds), glow: true, collide: collide, airForce: airForce, airScale: .25f,
			noitaAlpha: true, drawOnGrid: true, appearance: GridParticleAppearance.Glow, cellType: Particles.MaterialCellType("spark"));

	private void ReleaseGrab()
	{
		if (_held != null && Grips.TryGetValue(_held, out BodyGrip grip) && grip.Holder == this) grip.Holder = null;
		_held = null;
		_gripShapes.Clear();
	}

	internal static (int Frame, int Caster, bool DirectThrow) BodyCredit(Body body)
	{
		if (Grips.TryGetValue(body, out BodyGrip grip)) return (grip.LastImpulse, grip.Caster, grip.DirectThrow);
		if (body.UserData is NoitaEntity entity && entity.HasTag("lite_thrown_tablet") &&
			entity.First<ProjectileBehaviour>() is { Shooter: PlayerProxy owner } shot)
			return (unchecked((int)entity.World.Frame - shot.Age), owner.Id, false);
		return (int.MinValue, 0, false);
	}

	private static void Impulse(Body body, Vector2 direction, float speed, NoitaEntity source, long frame, bool directThrow = false)
	{
		body.SetLinearVelocity(new NVector(direction.X, direction.Y) * speed);
		body.SetAwake(true);
		CreditImpulse(body, source, frame, directThrow);
	}

	private static void CreditImpulse(Body body, NoitaEntity source, long frame, bool directThrow)
	{
		BodyGrip grip = Grips.GetOrCreateValue(body);
		grip.LastImpulse = unchecked((int)frame);
		grip.Caster = source.Id;
		grip.DirectThrow = directThrow;
	}

	private void AddGripShape(bool[,] mask, Vector2 pivot)
	{
		int[] pixels = GripPixels.GetValue(mask, static m => {
			var occupied = new List<int>();
			int width = m.GetLength(0);
			for (int y = 0; y < m.GetLength(1); y++)
				for (int x = 0; x < width; x++)
					if (m[x, y]) occupied.Add(y * width + x);
			return occupied.ToArray();
		});
		if (pixels.Length != 0) _gripShapes.Add((pixels, mask.GetLength(0), pivot));
	}

	private static Body BodyAlongRay(Vector2 from, Vector2 direction, float range, bool allowTablets = false)
	{
		if (PhysicsSystem.World is not { } physics) return null;
		Vector2 to = from + direction * range;
		if (physics.RayCast(new NVector(from.X, from.Y) / NoitaScale.Px, new NVector(to.X, to.Y) / NoitaScale.Px,
			body => LooseBody(body, allowTablets: allowTablets), out Body hit, out NVector point, out _)) {
			Vector2 world = new Vector2(point.X, point.Y) * NoitaScale.Px;
			if (Visible(from, world - direction))
				return hit;
		}
		// Box2D RayCast ignores fixtures containing the ray origin; check for an overlapping body at the origin.
		Vector2 originPx = from / NoitaScale.Px;
		var probe = PhysicsWorld.ToMetersPrecise(originPx.X, originPx.Y);
		var box = new Box2D.NetStandard.Collision.AABB(
			PhysicsWorld.ToMetersPrecise(originPx.X - 2f, originPx.Y - 2f),
			PhysicsWorld.ToMetersPrecise(originPx.X + 2f, originPx.Y + 2f));
		Body overlapping = null;
		physics.B2.QueryAABB(fixture => {
			Body candidate = fixture.GetBody();
			if (!LooseBody(candidate, allowTablets: allowTablets))
				return true;
			if (fixture.TestPoint(new NVector((float)probe.X, (float)probe.Y))) {
				overlapping = candidate;
				return false;
			}
			return true;
		}, box);
		return overlapping;
	}

	private static Vector2 BodyCenter(Body body)
	{
		NVector p = PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
		return new Vector2(p.X, p.Y) * NoitaScale.Px;
	}

	private static bool LooseBody(Body body, LitePerkMovement holder = null, bool allowTablets = false)
	{
		if (PhysicsSystem.World is not { } physics || !physics.Dynamic.Contains(body))
			return false;
		bool heldByOther = Grips.TryGetValue(body, out BodyGrip grip) && grip.Holder != null && grip.Holder != holder;
		RigidBodyDescriptor desc = BodyDamage.Describe(body, heldByOther);
		return RigidBodyInteractionRules.CanManipulate(desc, allowTablets);
	}

	private static bool BuildingAt(Vector2 at) =>
		TerrainProtection.IsBuilding((int)(at.X / 16), (int)(at.Y / 16));

	private static NPC NearestEnemy(Vector2 from, float range, Vector2? direction = null)
	{
		float nearest = range * range;
		NPC result = null;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (!Enemy(npc)) continue;
			Vector2 d = npc.Center - from;
			float distance = d.LengthSquared();
			if (distance > nearest || direction is { } dir && Vector2.Dot(dir, d) < MathF.Sqrt(distance) * .5f ||
				!Visible(from, npc.Center)) continue;
			nearest = distance;
			result = npc;
		}
		return result;
	}

	public override void PostUpdateRunSpeeds()
	{
		if (ActiveShape == Mutation.None) return;
		Player.maxRunSpeed *= 1.25f;
		Player.accRunSpeed *= 1.25f;
		ApplyLukkiGravity();
	}

	private bool ApplyLeggyClimb()
	{
		if (ActiveShape != Mutation.Leggy || Player.grapCount > 0 || Player.controlDown ||
			Player.wet || Player.controlJump || Player.gravDir != 1) return false;
		Vector2 at = Player.position;
		bool ceiling = Collision.SolidCollision(at + new Vector2(0, -6), Player.width, Player.height);
		bool wall = Collision.SolidCollision(at + new Vector2(-6, 0), Player.width, Player.height)
			|| Collision.SolidCollision(at + new Vector2(6, 0), Player.width, Player.height);
		if (!wall && !ceiling) return false;
		Player.velocity.Y = ceiling || !Player.controlUp ? 0 : -NoitaScale.VelToWorld(new Vector2(0, BaseRiseSpeed)).Y;
		Player.fallStart = (int)(Player.position.Y / 16);
		return true;
	}

	private void UpdateLimbs(TWorld world)
	{
		EnsureLimbs(world);
		if (_limbs.Count == 0) return;
		var limb = _limbs[^1];
		if (limb.First("IKLimbComponent") is not { } joint ||
			limb.First("IKLimbAttackerComponent") is not { } attack) return;
		Vector2 at = InheritTransformBehaviour.NativePlayerPosition(Player);
		NVector origin = new(at.X, at.Y);
		if (!ControlsAvailable()) {
			EnemyLimbAttackRules.Reset(attack);
			return;
		}

		if (attack.I("mState") == 0) {
			var nearby = world.InRadiusWithTag(at.X, at.Y, attack.F("targeting_radius", 85),
				attack.S("target_entities_with_tag", "enemy")).FirstOrDefault(e =>
				e is NpcProxy npc && Enemy(npc.Npc) &&
				(!attack.B("targeting_raytrace", true) || !world.Raytrace(at.X, at.Y, e.X, e.Y, 0).hit));
			NVector desired = origin - new NVector(3, 0);
			if (nearby != null) {
				NVector delta = new(nearby.X - at.X, nearby.Y - at.Y);
				float distance = delta.Length(), length = joint.F("length", 40);
				desired = origin + delta * (.6f * Math.Min(1f, length / Math.Max(distance, .001f)));
				if (distance <= attack.F("radius", 40)) EnemyLimbAttackRules.Acquire(attack, nearby);
			}
			attack.Set("mTarget", new Vec2(desired.X, desired.Y));
			EnemyLimbAttackRules.FollowTarget(attack, joint);
			return;
		}

		var target = world.Get(attack.I("mTargetEntity"));
		NVector? position = target is NpcProxy npcTarget && Enemy(npcTarget.Npc) ? new NVector(target.X, target.Y) : null;
		Vec2 previousTip = joint.V("end_position");
		if (!EnemyLimbAttackRules.Step(attack, joint, origin, position, () => world.Random.Next(0, 32767) / 32767f)) return;
		Vec2 end = joint.V("end_position");
		var owner = world.PlayerEntity(Player);
		Vector2 direction = Direction(new Vector2(end.X, end.Y), at);
		float knockback = Vector2.Distance(new(previousTip.X, previousTip.Y), new(end.X, end.Y)) * 80;
		bool hit = false;
		foreach (var victim in world.InRadiusWithTag(end.X, end.Y, 3.5f, "mortal").ToArray()) {
			if (victim is not NpcProxy npc || !Enemy(npc.Npc)) continue;
			double before = NativeDamage.Hp(victim);
			NativeDamage.Apply(victim, .5, "melee", owner, blow: new(direction * 100, 1, 1, new(end.X, end.Y)));
			double after = NativeDamage.Hp(victim);
			if (after < before)
				SpriteDamageFlash.Record(victim, "melee", null, critical: false, fatal: after <= 0, knockback, replica: true);
			hit = true;
		}
		if (hit) EnemyLimbAttackRules.Reset(attack);
		// The contact query uses the first relaxation. The native system then relaxes the displayed endpoint again.
		EnemyLimbAttackRules.FollowTarget(attack, joint);
	}

	private void EnsureLimbs(TWorld world)
	{
		Mutation desired = Player.dead || Player.ghost || PlayerCessation.IsAbsent(Player) ? Mutation.None : ActiveShape;
		if (_shape == desired) return;
		ClearLimbs();
		_shape = desired;
		if (desired == Mutation.None) return;
		var parent = world.PlayerEntity(Player);
		for (int i = 0; i < 4; i++)
			AddLimb(world, parent, desired == Mutation.Lukki ? LukkiWalker :
				Leggy + (i < 2 ? "leggy_limb_left.xml" : "leggy_limb_right.xml"));
		AddLimb(world, parent, desired == Mutation.Lukki ? Lukki + "limb_attacker.xml" : Leggy + "leggy_limb_attacker.xml");
	}

	private void AddLimb(TWorld world, NoitaEntity parent, string file)
	{
		if (world.Factory.Create(world, file, parent.X, parent.Y) is not { } limb) return;
		parent.AddChild(limb);
		if (_shape == Mutation.Lukki && limb.First<IKLimbWalkerBehaviour>() is { } walker)
			walker.PlayerDriven = true;
		world.Activate(limb);
		_limbs.Add(limb);
	}

	private void ClearLimbs()
	{
		foreach (var limb in _limbs)
			if (limb.Alive) limb.World?.Unload(limb);
		_limbs.Clear();
		_shape = Mutation.None;
	}
}
