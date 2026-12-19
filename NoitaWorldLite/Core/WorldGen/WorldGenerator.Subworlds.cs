using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

public sealed partial class WorldGenerator
{
	public SubworldArea? ExtendedArea { get; private set; }
	private readonly Dictionary<string, (int x, int y, int w, int h)> _extendedRects = new(StringComparer.Ordinal);
	public const int SubworldBandRows = 4;

	/// <summary>Row bands through the same biome workers and generation-ahead pipeline as the main world.</summary>
	public void GenerateSubworld(Action<int, int, NoitaRegion> place, Action<int, int> progress = null)
	{
		SubworldArea area = ExtendedArea ?? throw new InvalidOperationException("No sub-world area");
		var jobs = new List<(int row, int rows)>();
		foreach (var span in area.Bands())
			for (int i = 0; i < span.rows; i += SubworldBandRows)
				jobs.Add((span.row - area.Row0 + i, Math.Min(SubworldBandRows, span.rows - i)));
		int count = jobs.Count;
		GenerationAhead Start(int band) => GenerationAhead.Run(() => GenerateSubworldBand(jobs[band].row, jobs[band].rows));
		GenerationAhead next = null;
		try {
			next = Start(0);
			for (int band = 0; band < count; band++) {
				progress?.Invoke(band, count);
				using GenerationAhead made = next;
				next = null;
				NoitaRegion region = made.Finish();
				if (band + 1 < count)
					next = Start(band + 1);
				place(band, count, region);
			}
		}
		finally { next?.Dispose(); }
	}

	/// <summary>One cell row, with neighbours for material edges and scenes that cross the row boundary.</summary>
	public NoitaRegion GenerateSubworldRow(int row) => GenerateSubworldBand(row, 1);

	public NoitaRegion GenerateSubworldBand(int row, int rows)
	{
		SubworldArea area = ExtendedArea ?? throw new InvalidOperationException("No sub-world area");
		if (row < 0 || rows < 1 || row + rows > area.Rows)
			throw new ArgumentOutOfRangeException(nameof(row));
		int first = area.Row0 + row;
		foreach (var span in area.Bands()) {
			if (first < span.row || first + rows > span.row + span.rows)
				continue;
			int height = rows * CellSize, y = area.Y0 + row * CellSize;
			return GenerateWithNeighbours(area.X0, y, area.Cols * CellSize, height,
				Math.Min(StripMargin, (first - span.row) * CellSize),
				Math.Min(StripMargin, (span.row + span.rows - first - rows) * CellSize));
		}
		throw new ArgumentOutOfRangeException(nameof(row));
	}

	/// <summary>
	/// An area made with <paramref name="above"/> and <paramref name="below"/> px of the map rows round it and cut back to
	/// it: the material edges see their neighbours, and the neighbouring cells' scripts run, so the scenes they load into
	/// this area land in it (the hall's under the mountain, a holy mountain's lid over it, <see cref="SceneStamp"/>). What
	/// is placed by position (calls, entities, scenes) comes along only where it lies in the area; a background image
	/// wherever it reaches into it.
	/// </summary>
	public NoitaRegion GenerateWithNeighbours(int x, int y, int w, int h, int above = StripMargin, int below = StripMargin, Func<string, bool> skip = null)
	{
		above = Math.Max(0, above);
		below = Math.Max(0, below);
		if (PreserveFixedSites) {
			above = ScriptedSceneMargin(x, w, y, above, before: true);
			below = ScriptedSceneMargin(x, w, y + h, below, before: false);
		}
		NoitaRegion made = GenerateArea(x, y - above, w, h + above + below, skip);
		if (above == 0 && below == 0)
			return made;
		bool Mine(float py) => py >= y && py < y + h;
		if (ConserveMemory ?? GenerationHeap.Constrained) {
			// Release one old channel before allocating the next trimmed channel, rather than retaining both
			// complete seven-byte-per-pixel rectangles at once. Lua pools no longer retain this completed region.
			int start = above * w, length = w * h;
			made.Kind = made.Kind.Crop(start, length); GenerationHeap.BetweenBands();
			made.Mat = made.Mat.Crop(start, length); GenerationHeap.BetweenBands();
			made.Visual = made.Visual.Crop(start, length); GenerationHeap.BetweenBands();
			made.Y0 = y; made.Height = h; made.Stamped = null; made.EntityCallY.Clear();
			made.Calls.RemoveAll(c => !Mine(c.Y)); made.Entities.RemoveAll(e => !Mine(e.Y)); made.Scenes.RemoveAll(s => !Mine(s.Y));
			made.Backgrounds.RemoveAll(b => !(b.Height > 0 ? b.Y < y + h && b.Y + b.Height > y : Mine(b.Y)));
			return made;
		}
		var result = new NoitaRegion(x, y, w, h);
		int from = above * w;
		made.Kind.CopyTo(result.Kind, from, 0, result.Kind.Length);
		made.Mat.CopyTo(result.Mat, from, 0, result.Mat.Length);
		made.Visual.CopyTo(result.Visual, from, 0, result.Visual.Length);
		result.Calls.AddRange(made.Calls.Where(c => Mine(c.Y)));
		result.Entities.AddRange(made.Entities.Where(e => Mine(e.Y)));
		result.Scenes.AddRange(made.Scenes.Where(s => Mine(s.Y)));
		foreach (var (image, site) in made.ScriptedScenes)
			result.ScriptedScenes.Add(image, site);
		result.FixedSiteFootprints.AddRange(made.FixedSiteFootprints);
		// where it is drawn is clipped to the area as placed (SceneBackdrop)
		result.Backgrounds.AddRange(made.Backgrounds.Where(b => b.Height > 0 ? b.Y < y + h && b.Y + b.Height > y : Mine(b.Y)));
		result.Spills.AddRange(made.Spills);
		foreach (var (key, count) in made.Errors) result.Errors[key] = count;
		foreach (var (key, count) in made.UnknownColors) result.UnknownColors[key] = count;
		result.Timings.AddRange(made.Timings);
		return result;
	}

	// Match the authored scene heights and offsets at a band seam. A zero margin is a boundary of the source window.
	private int ScriptedSceneMargin(int x, int width, int seam, int current, bool before)
	{
		const int tallest = 520, capsuleOffset = 230;
		if (current == 0)
			return current;
		int left = FloorDiv(x, CellSize), right = FloorDiv(x + width - 1, CellSize);
		int first = FloorDiv(before ? seam - tallest : seam, CellSize);
		int last = FloorDiv(before ? seam - 1 : seam + capsuleOffset - 1, CellSize);
		for (int row = first; row <= last; row++)
			for (int col = left; col <= right; col++) {
				if (BiomeAt(col * CellSize, row * CellSize) is not { } file)
					continue;
				int reach = (Biome(file).LuaScript, before) switch {
					("data/scripts/biomes/coalmine.lua" or "data/scripts/biomes/coalmine_alt.lua", true) => 260,
					("data/scripts/biomes/excavationsite.lua", true) => 200,
					("data/scripts/biomes/snowcave.lua", true) => tallest,
					("data/scripts/biomes/snowcave.lua", false) => capsuleOffset,
					("data/scripts/biomes/vault.lua", true) => 400,
					("data/scripts/biomes/crypt.lua", true) => 440,
					_ => 0,
				};
				int distance = before ? Math.Max(0, seam - (row + 1) * CellSize) : Math.Max(0, row * CellSize - seam);
				if (reach > distance)
					current = Math.Max(current, reach);
			}
		return current;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static T[] Crop<T>(T[] source, int start, int length)
	{
		var output = new T[length]; Array.Copy(source, start, output, 0, length); return output;
	}

	/// <summary>Bounds the extended biomes before workers generate row windows of this world.</summary>
	public void ExtendTo(SubworldArea area)
	{
		ExtendedArea = area;
		Table.OffsetX = area.XOffset;
		_fixedScenes = null;
		if (area.CutRows > 0)
			foreach (FixedScene scene in FixedScenes()) {
				PlacedImage footprint = FixedFootprint(scene);
				if (area.CutIntersects(footprint))
					throw new InvalidOperationException($"Compact {area.Name} would cut the fixed scene {footprint.File} at ({scene.X}, {scene.Y}).");
			}
		_extendedRects.Clear();
		foreach (var span in area.Bands())
		for (int row = span.row - area.Row0; row < span.row - area.Row0 + span.rows; row++)
			for (int col = 0; col < area.Cols; col++) {
				int x = area.X0 + col * CellSize, y = area.Y0 + row * CellSize;
				if (BiomeAt(x, y) is not { } file)
					continue;
				if (_extendedRects.TryGetValue(file, out var r)) {
					int left = Math.Min(x, r.x), top = Math.Min(y, r.y);
					_extendedRects[file] = (left, top, Math.Max(x + CellSize, r.x + r.w) - left, Math.Max(y + CellSize, r.y + r.h) - top);
				}
				else
					_extendedRects[file] = (x, y, CellSize, CellSize);
			}
	}

	private (int x, int y, int w, int h) StaticRect(string file)
	{
		if (ExtendedArea is not { } area)
			return WorldRect(file);
		var e = Table.Extent(file) ?? throw new ArgumentException("biome not on the map: " + file);
		return ((e.x0 - MapCenterX) * CellSize + area.XOffset, (e.y0 - Table.OffsetY) * CellSize,
			(e.x1 - e.x0 + 1) * CellSize, (e.y1 - e.y0 + 1) * CellSize);
	}
}
