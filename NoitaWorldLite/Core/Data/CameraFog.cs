using System;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Data;

/// <summary>The native camera-window exploration update, expressed in visibility bytes.</summary>
internal static class CameraFog
{
	internal const int CellSize = 32;

	internal static int Radius(int virtualWidth) => (int)Math.Ceiling(virtualWidth / (2d * CellSize)) + 1;

	internal static bool Active(ulong frame, ulong? lastHeldFrame) =>
		lastHeldFrame is ulong held && unchecked(frame - held) <= 1;

	internal static byte Advance(byte visibility, byte occupancy, byte? pathFlags)
	{
		// An existing open node clears regardless of the surrounding block's occupancy.
		bool open = pathFlags is byte flags && (flags & PathGridMask.FullSolid) == 0;
		float targetOpacity = open ? 0f : 255f * MathF.Sqrt(MathF.Sqrt(occupancy / 256f));
		int opacity = 255 - visibility;
		// The native writer takes a whole step even when it crosses the target.
		return (byte)Math.Clamp(visibility + (targetOpacity > opacity ? -8 : 8), 0, 255);
	}
}
