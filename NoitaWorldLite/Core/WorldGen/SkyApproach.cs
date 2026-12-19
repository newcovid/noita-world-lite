using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>A small cloud's tile outline. The centre of its upper surface is a landing point.</summary>
public readonly record struct SkyCloud(int X, int Top, int Radius, int Depth, int Row, int Column)
{
	public bool Covers(int x, int y)
	{
		int dx = Math.Abs(x - X);
		return dx < Radius && y >= Top + dx * dx * 2 / (Radius * Radius) &&
			y <= Top + Depth - dx * dx * Depth / (Radius * Radius);
	}
}

/// <summary>Fusion approach islands below the native sky. Uses its own coordinate hash, leaving generation RNG alone.</summary>
public static class SkyApproach
{
	public const int Rows = 16, StepX = 48, StepY = 32;

	public static IEnumerable<SkyCloud> Plan(int width, SubworldArea sky, long seed)
	{
		for (int row = 0; row < Rows; row++)
			for (int col = 0, x = SubworldArea.Margin + 28; x < width - SubworldArea.Margin - 28; col++, x += StepX) {
				uint h = Mix(unchecked((uint)seed ^ (uint)(seed >> 32) ^ (uint)sky.Index * 0x9E3779B9u ^ (uint)row * 0x85EBCA6Bu ^ (uint)col * 0xC2B2AE35u));
				int cx = x + (row % 2 == 0 ? 0 : 12) + (int)(h % 7) - 3;
				int top = sky.SkyExit - 34 - row * StepY + (int)(h >> 8 & 3) - 1;
				yield return new SkyCloud(cx, top, 10 + (int)(h >> 12 & 3), 3 + (int)((h >> 16) % 3), row, col);
			}
	}

	private static uint Mix(uint x)
	{
		x ^= x >> 16; x *= 0x7FEB352Du;
		x ^= x >> 15; x *= 0x846CA68Bu;
		return x ^ x >> 16;
	}
}
