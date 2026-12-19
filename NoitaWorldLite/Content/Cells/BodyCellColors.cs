using System;
using System.Collections.Generic;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Cells;

internal static partial class BodyCells
{
	private static long _colorFrame = long.MinValue;
	private static CellWorld _colorWorld;
	private static bool _colorFullInvalid = true;
	private static readonly Dictionary<(Body Body, bool[,] Image), NormalBodyColorMap> ColorMaps = new();
	private static readonly Dictionary<long, byte> ReusableColorChanges = new(CoordinateKeyComparer.Instance);
	private static readonly List<(int X0, int Y0, int X1, int Y1)> DirtyColorBoxes = new();
	private static readonly Dictionary<Body, Dictionary<bool[,], byte[]>> ReusableAffected = new();
	private static readonly Stack<Dictionary<bool[,], byte[]>> ImageFlagDictPool = new();
	private static readonly List<(byte[] Flags, int Index)> ReusableMarked = new();
	private static readonly List<Body> DirtyColorBodies = new();

	private static void RecheckColorInputs() => _colorFrame = long.MinValue;

	private static void InvalidateColors()
	{
		RecheckColorInputs();
		_colorWorld = null;
		_colorFullInvalid = true;
		ColorMaps.Clear();
		DirtyColorBoxes.Clear();
	}

	private static void AddDirtyColorBox(int x0, int y0, int x1, int y1)
	{
		DirtyColorBoxes.Add((x0 - 3, y0 - 1, x1 + 3, y1 + 1));
	}

	private static void InvalidateColorsForBody(Body body, Placed placed)
	{
		RecheckColorInputs();
		if (_colorFullInvalid || placed == null) return;
		placed.ColorDirty = true;
		if (placed.HasColorBounds)
			AddDirtyColorBox(placed.ColorX0, placed.ColorY0, placed.ColorX1, placed.ColorY1);
		if (placed.HasWorldBounds)
			AddDirtyColorBox(placed.WorldX0, placed.WorldY0, placed.WorldX1, placed.WorldY1);
	}

	private static void InvalidateColorsAtCell(Body body, Placed placed, int x, int y)
	{
		RecheckColorInputs();
		if (_colorFullInvalid) return;
		if (placed != null) placed.ColorDirty = true;
		AddDirtyColorBox(x, y, x, y);
	}

	private static void RetireBodyColors(Body body, Placed removed)
	{
		RecheckColorInputs();
		if (removed == null) return;
		for (int i = 0; i < removed.ColorMapImages.Count; i++)
			ColorMaps.Remove((body, removed.ColorMapImages[i]));
		removed.ColorMapImages.Clear();
		removed.ColorWatchedNeighbours.Clear();
		if (!_colorFullInvalid) {
			if (removed.HasColorBounds)
				AddDirtyColorBox(removed.ColorX0, removed.ColorY0, removed.ColorX1, removed.ColorY1);
			if (removed.HasWorldBounds)
				AddDirtyColorBox(removed.WorldX0, removed.WorldY0, removed.WorldX1, removed.WorldY1);
		}
	}

	private static void ClearBodyColorState(Body owner, Placed placed)
	{
		for (int i = 0; i < placed.ColorMapImages.Count; i++)
			ColorMaps.Remove((owner, placed.ColorMapImages[i]));
		placed.ColorMapImages.Clear();
		placed.ColorWatchedNeighbours.Clear();
		placed.ColorRotated = owner.GetAnglePrecise() != 0;
		if (placed.HasWorldBounds) {
			placed.ColorX0 = placed.WorldX0; placed.ColorY0 = placed.WorldY0;
			placed.ColorX1 = placed.WorldX1; placed.ColorY1 = placed.WorldY1;
			placed.HasColorBounds = true;
		}
		else {
			placed.HasColorBounds = false;
		}
	}

	private static void RecordWatchedNeighbour(int nx, int ny, ushort material, bool onlyDirty)
	{
		// A neighbour query at (nx, ny) came from a rotated body's pixel at (nx + 1, ny).
		if (Grid.TryGet(Key(nx + 1, ny), out var owner, out _) && Bodies.TryGetValue(owner, out var placed)) {
			if (!onlyDirty || placed.ColorDirty)
				placed.ColorWatchedNeighbours.Add((nx, ny, material));
		}
	}

	/// <summary>Final display-colour ownership; physical visibility and glow remain independent.</summary>
	internal static NormalBodyColorMap ColorMapOf(Body body, bool[,] image)
	{
		if (body == null || image == null || MatterSystem.World is not { } world) return null;
		long frame = TWorld.Instance?.Frame ?? -1;
		if (_colorFrame == frame && _colorWorld == world && !_colorFullInvalid && DirtyColorBoxes.Count == 0)
			return ColorMaps.GetValueOrDefault((body, image));

		RefreshGrid();

		if (_colorWorld != world || _colorFullInvalid) {
			ColorMaps.Clear();
			DirtyColorBoxes.Clear();
			foreach (var (owner, p) in Bodies) {
				p.ColorDirty = true;
				ClearBodyColorState(owner, p);
			}
			var changes = BodyColorGrid.Resolve(Grid, static owner => owner.GetAnglePrecise() != 0, (x, y) => {
				ushort material = world.MaterialAt(x, y);
				RecordWatchedNeighbour(x, y, material, onlyDirty: false);
				return material;
			}, ReusableColorChanges);
			if (changes.Count != 0) BuildAffectedMaps(changes, onlyDirtyBodies: false);
			foreach (var p in Bodies.Values) p.ColorDirty = false;
			ReusableColorChanges.Clear();
			_colorWorld = world;
			_colorFullInvalid = false;
			_colorFrame = frame;
			return ColorMaps.GetValueOrDefault((body, image));
		}

		foreach (var (owner, p) in Bodies) {
			if (p.ColorDirty) continue;
			bool rotatedNow = owner.GetAnglePrecise() != 0;
			bool changed = rotatedNow != p.ColorRotated;
			if (!changed) {
				var watched = p.ColorWatchedNeighbours;
				for (int i = 0; i < watched.Count; i++) {
					var w = watched[i];
					if (world.MaterialAt(w.X, w.Y) != w.Material) {
						changed = true;
						break;
					}
				}
			}
			if (changed) {
				p.ColorDirty = true;
				if (p.HasColorBounds) AddDirtyColorBox(p.ColorX0, p.ColorY0, p.ColorX1, p.ColorY1);
				if (p.HasWorldBounds) AddDirtyColorBox(p.WorldX0, p.WorldY0, p.WorldX1, p.WorldY1);
			}
		}

		if (DirtyColorBoxes.Count != 0) {
			foreach (var (_, p) in Bodies) {
				if (p.ColorDirty) continue;
				for (int bi = 0; bi < DirtyColorBoxes.Count; bi++) {
					var box = DirtyColorBoxes[bi];
					bool hitsWorld = p.HasWorldBounds &&
						p.WorldX1 >= box.X0 && p.WorldX0 <= box.X1 &&
						p.WorldY1 >= box.Y0 && p.WorldY0 <= box.Y1;
					bool hitsOld = !hitsWorld && p.HasColorBounds &&
						p.ColorX1 >= box.X0 && p.ColorX0 <= box.X1 &&
						p.ColorY1 >= box.Y0 && p.ColorY0 <= box.Y1;
					if (hitsWorld || hitsOld) {
						p.ColorDirty = true;
						break;
					}
				}
			}
			DirtyColorBoxes.Clear();
		}

		DirtyColorBodies.Clear();
		foreach (var (owner, p) in Bodies)
			if (p.ColorDirty)
				DirtyColorBodies.Add(owner);

		if (DirtyColorBodies.Count != 0) {
			if (DirtyColorBodies.Count * 2 >= Bodies.Count) {
				DirtyColorBodies.Clear();
				_colorFullInvalid = true;
				return ColorMapOf(body, image);
			}
			int ux0 = int.MaxValue, uy0 = int.MaxValue, ux1 = int.MinValue, uy1 = int.MinValue;
			for (int i = 0; i < DirtyColorBodies.Count; i++) {
				Body owner = DirtyColorBodies[i];
				Placed p = Bodies[owner];
				ClearBodyColorState(owner, p);
				if (p.HasWorldBounds) {
					if (p.WorldX0 < ux0) ux0 = p.WorldX0;
					if (p.WorldX1 > ux1) ux1 = p.WorldX1;
					if (p.WorldY0 < uy0) uy0 = p.WorldY0;
					if (p.WorldY1 > uy1) uy1 = p.WorldY1;
				}
			}
			if (ux0 <= ux1 && uy0 <= uy1) {
				int minTX = (ux0 - 3) >> WorldScale.TileBits;
				int minTY = (uy0 - 1) >> WorldScale.TileBits;
				int maxTX = (ux1 + 3) >> WorldScale.TileBits;
				int maxTY = (uy1 + 1) >> WorldScale.TileBits;
				var changes = BodyColorGrid.ResolveInBox(Grid, minTX, minTY, maxTX, maxTY,
					static owner => owner.GetAnglePrecise() != 0,
					(x, y) => {
						ushort material = world.MaterialAt(x, y);
						RecordWatchedNeighbour(x, y, material, onlyDirty: true);
						return material;
					},
					ReusableColorChanges);
				if (changes.Count != 0) BuildAffectedMaps(changes, onlyDirtyBodies: true);
				ReusableColorChanges.Clear();
			}
			for (int i = 0; i < DirtyColorBodies.Count; i++)
				Bodies[DirtyColorBodies[i]].ColorDirty = false;
			DirtyColorBodies.Clear();
		}

		_colorFrame = frame;
		return ColorMaps.GetValueOrDefault((body, image));
	}

	private static void BuildAffectedMaps(Dictionary<long, byte> changes, bool onlyDirtyBodies)
	{
		const byte overrideMarker = 8;
		ReusableAffected.Clear();
		ReusableMarked.Clear();
		try {
			foreach (long coordinate in changes.Keys) {
				if (!Grid.TryGet(coordinate, out var owner, out _)) continue;
				if (!Bodies.TryGetValue(owner, out var ownerPlaced) || (onlyDirtyBodies && !ownerPlaced.ColorDirty)) continue;
				var pixel = ownerPlaced.Pixels[coordinate];
				bool[,] source = pixel.Image;
				if (!ReusableAffected.TryGetValue(owner, out var images)) {
					images = ImageFlagDictPool.TryPop(out var pooled) ? pooled : new Dictionary<bool[,], byte[]>(2);
					images.Clear();
					ReusableAffected.Add(owner, images);
				}
				if (!images.TryGetValue(source, out var flags)) images.Add(source, flags = new byte[source.Length]);
				flags[pixel.Index] = overrideMarker;
				ReusableMarked.Add((flags, pixel.Index));
			}
			bool checkOwner = Grid.HasIgnoredAdditions;
			foreach (var (owner, images) in ReusableAffected) {
				Placed ownerPlaced = Bodies[owner];
				bool[,] image = null;
				byte[] flags = null;
				foreach (var (coordinate, pixel) in ownerPlaced.Pixels) {
					if (!ReferenceEquals(pixel.Image, image)) {
						image = pixel.Image;
						images.TryGetValue(image, out flags);
					}
					if (flags == null ||
						(checkOwner && (!Grid.TryGet(coordinate, out var resident, out _) || resident != owner))) continue;
					// Keep the marker through repeated writes to the same source index. Their existing order still wins.
					flags[pixel.Index] = (flags[pixel.Index] & overrideMarker) == 0 ? NormalBodyColorMap.Current :
						(byte)(overrideMarker | changes.GetValueOrDefault(coordinate, NormalBodyColorMap.Current));
				}
			}
			for (int i = 0; i < ReusableMarked.Count; i++) {
				var (flags, index) = ReusableMarked[i];
				flags[index] &= overrideMarker - 1;
			}
			foreach (var (owner, images) in ReusableAffected) {
				Placed ownerPlaced = Bodies[owner];
				foreach (var (image, flags) in images) {
					ColorMaps[(owner, image)] = NormalBodyColorMap.FromFlags(flags);
					ownerPlaced.ColorMapImages.Add(image);
				}
			}
		}
		finally {
			foreach (var images in ReusableAffected.Values) {
				images.Clear();
				ImageFlagDictPool.Push(images);
			}
			ReusableAffected.Clear();
			ReusableMarked.Clear();
		}
	}
}
