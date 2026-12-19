using System;

namespace NoitaWorld.Core.WorldGen;

public static class RockBoundary
{
	// Player.BordersMovement keeps 640 world pixels off the file edge, plus 16 left / 32 right.
	public const int HostPadding = 40;
	public const int SideWidth = HostPadding + 24, CursedWidth = HostPadding + 9, CapHeight = 8;

	public static float TerminalX(int width, int bodyWidth, bool west)
	{
		float halfBody = bodyWidth / 32f;
		return west ? HostPadding + 1 + halfBody : width - HostPadding - 2 - halfBody;
	}

	public static int Direction(float tileX, int width, int bodyWidth)
	{
		int column = (int)MathF.Floor(tileX);
		return column == (int)TerminalX(width, bodyWidth, true) ? -1 :
			column == (int)TerminalX(width, bodyWidth, false) ? 1 : 0;
	}
}
