using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Collision;

[InlineArray(3)]
internal struct SimplexIndices { private byte _first; }

public struct SimplexCache
{
	internal ushort count;

	internal SimplexIndices indexA;

	internal SimplexIndices indexB;

	internal double metric;
}
