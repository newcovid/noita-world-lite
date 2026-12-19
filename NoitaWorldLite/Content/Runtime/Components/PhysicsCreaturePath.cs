using System.Linq;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public sealed partial class PhysicsAIBehaviour
{
	private void FollowPathInput(NoitaComponent animal, PathFindingBehaviour path)
	{
		if (path.CurrentNode is not { } node || Entity.First("CharacterDataComponent") is not { } character ||
			Entity.First("CharacterPlatformingComponent") == null) return;
		var controls = Entity.ComponentsOf("ControlsComponent").ToArray();
		if (controls.Length == 0) return;
		Entity.First("ControllerGoombaAIComponent")?.Set("auto_turn_around_enabled", false);
		var hitbox = Entity.First("HitboxComponent");
		var delta = path.V("path_next_node_vector_to");
		var point = FlyingPathSearch.Point.FromPixel((int)node.X, (int)node.Y);
		var input = new AnimalPathInput.Input(new(Entity.X, Entity.Y), node, new(delta.X, delta.Y), path.PreviousNode,
			animal.B("can_fly"), path.B("can_walk"), character.B("is_on_ground"), ((SpellWorld)World).FlightGrid.Liquid(point),
			path.I("distance_to_reach_node_y", 6), path.ApproachesJump, path.ApproachesDown, hitbox != null,
			hitbox?.F("aabb_min_x") ?? 0, hitbox?.F("aabb_max_x") ?? 0, hitbox?.F("aabb_min_y") ?? 0);
		AnimalPathInput.Apply(path, controls, input, World.Frame, Entity.Id,
			(from,to) => AnimalSurfaceRay.Trace(from, to, -1, AttackRayCell), () => DispatchPathJump(animal, path));
	}
}
