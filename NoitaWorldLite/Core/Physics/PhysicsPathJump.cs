using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's rigid-body path jump, independently of CharacterPlatforming's jump command.</summary>
public static class PhysicsPathJump
{
	public static Vector2 Velocity(Vector2 from,Vector2 landing,float speed,float gravity,bool swimming)
	{
		Vector2 value=AnimalJumpVelocity.Solve(from,landing,speed,1,gravity);
		return value*new Vector2(.6f,swimming?2:1.2f)/PhysicsWorld.PxPerMeter;
	}
	public static Vector2 LegacyForce(Vector2 from,Vector2 landing,float mass) =>
		// The native pass is gravity per squared frame, before the shared solver's 1/60 conversion.
		AnimalJumpVelocity.Solve(from,landing,40,1,600)*(mass*.05f)*60;
}
