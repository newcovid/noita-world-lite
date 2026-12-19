using System;

namespace Box2D.NetStandard.Dynamics.Contacts;

[Flags]
public enum CollisionFlags
{
	Island = 1,
	Touching = 2,
	Enabled = 4,
	Filter = 8,
	BulletHit = 0x10,
	Toi = 0x20
}
