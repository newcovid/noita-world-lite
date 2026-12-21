using System;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Cells;

/// <summary>Actual liquid cells intersecting an actor, and volume-conserving entry splashes.</summary>
public static class LiquidContact
{
	public readonly record struct Sample(int Cells, bool Water, bool Lava, bool Honey, bool Shimmer);
	public static bool IsLiquid(CellWorld world, ushort material) => material != 0 &&
		(world.M.Kind[material] == CellKind.Liquid || world.Rules?.LiquidKind[material] > 0);

	/// <summary>Inclusive cell coordinates. A collision hook adds active cells to its host's native liquid check.</summary>
	public static Sample Read(CellWorld world, int x0, int y0, int x1, int y1, bool includeHost = false,
		Func<int, int, CellWorld> viewAt = null)
	{
		if (world == null) return default;
		int count = 0; bool water = false, lava = false, honey = false, shimmer = false;
		for (int y = Math.Max(0, y0); y <= (world.Height > 0 ? Math.Min(world.Height - 1, y1) : y1); y++)
			for (int x = Math.Max(0, x0); x <= (world.Width > 0 ? Math.Min(world.Width - 1, x1) : x1); x++) {
				var view = viewAt?.Invoke(x, y) ?? world;
				ushort m = view.Get(x, y);
				if (m == 0 && includeHost) m = view.MaterialAt(x, y);
				if (!IsLiquid(view, m)) continue;
				count++;
				switch (view.Rules?.LiquidKind[m] ?? 0) {
					case 1: water = true; break;
					case 2: lava = true; break;
					case 3: honey = true; break;
					case 4: shimmer = true; break;
				}
			}
		return new(count, water, lava, honey, shimmer);
	}

	/// <summary>The radius-five entry record from character platforming pass, after host movement.</summary>
	internal static void SplashCharacterEntry(CellWorld world, float x, float y,
		CharacterAiVelocity.WaterEntrySample entry, ref uint random)
	{
		if (world == null || world.DisplayOnly || !entry.Splashes) return;
		const int radius = 5;
		world.Particles.RefreshViews();
		for (int dy = -radius; dy <= radius; dy++)
			for (int dx = -radius; dx <= radius; dx++) {
				// The native pass advances the engine stream even over empty pixels.
				float scale = .1f + .7f * NoitaRandom.EngineUnit(ref random);
				float angle = .4f * NoitaRandom.EngineUnit(ref random) - .2f;
				int sx = (int)(x + dx), sy = (int)(y + dy);
				if (!world.InBounds(sx, sy)) continue;
				ushort material = world.MaterialAtWithLiveHost(sx, sy);
				if (!TakeCell(world, sx, sy, material, out var source)) continue;
				float vx = entry.Velocity.X * scale, vy = entry.Velocity.Y * scale;
				var (sin, cos) = MathF.SinCos(angle);
				// The third engine draw is for a born slot. A full pool returns the lifted cell.
				bool drawLong = world.Particles.HasCapacity(material) && (NoitaRandom.EngineRoll15(ref random) & 1) == 0;
				world.Particles.Splash(sx, sy, (vx * cos - vy * sin) / WorldScale.TicksPerSecondF,
					(vy * cos + vx * sin) / WorldScale.TicksPerSecondF, material, source, drawLong);
			}
	}

	internal static bool PlainLiquid(CellWorld w, ushort m) => m != 0 &&
		(w.Rules?.LiquidKind[m] > 0 || (w.Rules?.LiquidCell[m] ?? w.M.Kind[m] == CellKind.Liquid) && !w.M.Sand[m]);

	/// <summary>The native pass takes one movable liquid cell. The host bridge pays one whole cell.</summary>
	internal static bool TakeCell(CellWorld w, int x, int y, ushort material, out LiftedCell? source)
	{
		source = null;
		if (!PlainLiquid(w, material) || !w.Particles.InLocalView(x, y)) return false;
		if (w.Get(x, y) == material) {
			var chunk = w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			int i = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
			byte state = chunk.Flags[i];
			if ((state & CellChunk.Stuck) != 0 || w.M.Static[material] && (state & CellChunk.Loose) == 0) return false;
			source = LiftedCell.Of(chunk, i, x, y);
			return w.Set(x, y, 0);
		}
		return w.TakeHostCell(x, y);
	}
}

/// <summary>Character platforming pass's entry event and velocity pass's grounded player displacement.</summary>
public struct PlayerLiquidMotion
{
	private int _dryFrames;
	private float _lastX, _lastY;
	private bool _hasPosition;
	private uint _random;

	public PlayerLiquidMotion(uint seed) => _random = seed;

	private int Roll(Func<int> sample) => sample != null ? sample() : NoitaRandom.EngineRoll15(ref _random);

	/// <param name="vx">Character movement in Noita pixels per second, before liquid drag.</param>
	/// <param name="vy">Vertical character movement, positive down in the grid.</param>
	public int Step(CellWorld world, float x, float y, float vx, float vy, bool grounded, Func<int> rand15 = null, int buoyancyOffsetY = -7)
	{
		if (world == null || world.DisplayOnly) return 0;
		int cx = (int)x, cy = (int)y, moved = 0;
		bool swimming = LiquidContact.PlainLiquid(world, world.MaterialAtWithLiveHost(cx, cy + buoyancyOffsetY));
		if (swimming) {
			// first swimming frame after >15 dry updates, descending, speed >40 and off the ground.
			if (_dryFrames >= 16 && vy > 0 && vx * vx + vy * vy > 40f * 40f && !grounded) {
				world.Particles.RefreshViews();
				for (int dy = -5; dy <= 5; dy++)
					for (int dx = -5; dx <= 5; dx++) {
						float scale = .1f + .7f * (Roll(rand15) / NoitaRandom.LcgScale);
						float angle = .4f * (Roll(rand15) / NoitaRandom.LcgScale) - .2f;
						int sx = (int)(x + dx), sy = (int)(y + dy);
						ushort m = world.MaterialAtWithLiveHost(sx, sy);
						if (!LiquidContact.TakeCell(world, sx, sy, m, out var source)) continue;
						var (sin, cos) = MathF.SinCos(angle);
						if (world.Particles.Splash(sx, sy, scale * (vx * cos - vy * sin) / WorldScale.TicksPerSecondF,
							scale * (vy * cos + vx * sin) / WorldScale.TicksPerSecondF, m, source, (Roll(rand15) & 1) == 0)) moved++;
					}
			}
			_dryFrames = 0;
		} else if (_dryFrames < 16) _dryFrames++;

		// The stock player's VelocityComponent holds the transform displacement for this frame.
		if (grounded && _hasPosition && (cx != (int)_lastX || cy != (int)_lastY)) {
			world.Particles.RefreshViews();
			for (int sy = cy - 1; sy <= cy + 1; sy++)
				for (int sx = cx - 1; sx <= cx + 1; sx++) {
					ushort m = world.MaterialAtWithLiveHost(sx, sy);
					if (!LiquidContact.PlainLiquid(world, m) || Roll(rand15) % 101 >= Entities.EntityVelocity.DisplacePercent ||
						!LiquidContact.PlainLiquid(world, world.MaterialAtWithLiveHost(sx, sy + 1))) continue;
					var (dx, dy) = Entities.EntityVelocity.Splash(x - _lastX, y - _lastY, Roll(rand15) / NoitaRandom.LcgScale);
					if (LiquidContact.TakeCell(world, sx, sy, m, out var source) &&
						world.Particles.Splash(sx, sy, dx / WorldScale.TicksPerSecondF, dy / WorldScale.TicksPerSecondF, m, source, false)) moved++;
				}
		}
		(_lastX, _lastY, _hasPosition) = (x, y, true);
		return moved;
	}
}
