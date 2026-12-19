using System.Runtime.InteropServices;

namespace Box2D.NetStandard.Collision;

[StructLayout(LayoutKind.Explicit)]
internal struct ContactID
{
	[FieldOffset(0)]
	internal ContactFeature cf;

	[FieldOffset(0)]
	internal uint key;
}
