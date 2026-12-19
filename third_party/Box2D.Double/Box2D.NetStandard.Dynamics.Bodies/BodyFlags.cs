using System;

namespace Box2D.NetStandard.Dynamics.Bodies;

[Flags]
public enum BodyFlags
{
	Island = 1,
	Awake = 2,
	AutoSleep = 4,
	Bullet = 8,
	FixedRotation = 0x10,
	Enabled = 0x20,
	TOI = 0x40
}
