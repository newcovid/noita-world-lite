using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public sealed partial class TWorld
{
	/// <summary>Move an NPC's native origin and its owned physical family without changing velocities or joint geometry.</summary>
	public bool TryTeleportEnemy(NpcProxy target, Vector2 nativeOrigin)
	{
		if (!Authority.Write() || target is not { Alive: true, Dying: false, Npc.active: true } ||
			!float.IsFinite(nativeOrigin.X) || !float.IsFinite(nativeOrigin.Y)) return false;
		var family = new List<NoitaEntity>();
		void Visit(NoitaEntity entity) {
			if (!entity.Alive) return;
			family.Add(entity); foreach (var child in entity.Children) Visit(child);
		}
		Visit(target);
		var components = family.SelectMany(e => e.Components.OfType<PhysicsBodyBehaviour>()).ToArray();
		// A stamp has become actual static matter, rather than a movable body. Do not leave that matter behind.
		if (components.Any(c => c.Stamped)) return false;
		var bodies = new HashSet<Body>();
		foreach (var entity in family) {
			foreach (var body in entity.Components.OfType<PhysicsBodyBehaviour>().Select(c => c.OwnedBody))
				if (body != null) bodies.Add(body);
			if (BodyRig.Of(entity) is { } rig) foreach (var body in rig.Bodies.Values) bodies.Add(body);
		}
		if (target.Npc.ModNPC is global::NoitaWorld.Content.Creatures.PhysicsCreature && bodies.Count == 0) return false;
		Vector2 delta = nativeOrigin - new Vector2(target.X, target.Y);
		var physicalDelta = PhysicsWorld.ToMetersPrecise(delta.X, delta.Y);
		foreach (var body in bodies) {
			body.SetTransform(body.GetPositionPrecise() + physicalDelta, body.GetAngle());
			body.SetAwake(true);
			Cells.BodyCells.Relocated(body);
		}
		foreach (var entity in family) { entity.X += delta.X; entity.Y += delta.Y; CameraBodies.PublishedPosition(entity); }
		target.Npc.netUpdate = true;
		return true;
	}
}
