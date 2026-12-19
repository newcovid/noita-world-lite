using System.Numerics;

namespace NoitaWorld.Core.Entities;

internal static class FrozenSpriteTint
{
	// The native pass blends each live sprite in the recipient's tree. The native pass restores white on the final update.
	private static readonly Vector3 Ice = new(0f, .5f, 1f);

	internal static Vector3 Advance(Vector3 current, bool ending) => ending ? Vector3.One : current + (Ice - current) * .15f;
}
