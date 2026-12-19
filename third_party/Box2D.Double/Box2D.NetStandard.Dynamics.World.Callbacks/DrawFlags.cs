using System;

namespace Box2D.NetStandard.Dynamics.World.Callbacks;

[Flags]
public enum DrawFlags
{
	Shape = 1,
	Joint = 2,
	Aabb = 8,
	Pair = 0x20,
	CenterOfMass = 0x40
}
