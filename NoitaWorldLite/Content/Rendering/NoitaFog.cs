using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using BitOperations = System.Numerics.BitOperations;

namespace NoitaWorld.Content.Rendering;

/// <summary>A local, world-aligned fog-of-war grid and the visibility mask used after Terraria lighting.</summary>
internal sealed class NoitaFog(GraphicsDevice device) : IDisposable
{
	private const int FogCell = CameraFog.CellSize * WorldScale.WorldPixelsPerNoitaPixel;
	private const int MaskCell = FogCell / PostFxFogFilter.Subdivision;
	private const int TilesPerCell = FogCell / WorldScale.TileWorldPixels;
	private const int RayCount = 36;
	private const int SamplesPerRay = 4;
	private const int RevealPerSample = 5;
	private const int RevealRadius = 256 * WorldScale.WorldPixelsPerNoitaPixel;
	private const int RefillRadiusCells = 8;
	private const int RefillPerUpdate = 2;
	private const int MaxHoles = 96;
	private const int MaxMaskSide = 512;
	private const int MagicBlocksPerUpdate = 128;

	private readonly record struct Hole(Vector2 Position, float Radius, float Strength, ulong End, int Duration);
	private static readonly List<Hole> Holes = new();
	private static readonly Vector2[] Directions = BuildDirections();
	private byte[] _explored = Array.Empty<byte>();
	private byte[] _shown = Array.Empty<byte>();
	private int _gridWidth, _gridHeight;
	private Guid _world;
	private FogExplorationPlayer _owner;
	private bool _remember;
	private ulong _lastUpdate = ulong.MaxValue;
	private ulong? _cameraFogFrame;
	private Texture2D _texture;
	private Color[] _pixels = Array.Empty<Color>();
	private Color[] _uploaded = Array.Empty<Color>();
	private float[] _coarse = Array.Empty<float>();
	private readonly PostFxFogFilter _filter = new();
	private readonly Dictionary<Point, byte> _magicOccupancy = new();
	private readonly Dictionary<Point, (ulong UpdatedAt, byte Occupancy)> _cameraOccupancy = new();
	private readonly Dictionary<ushort, int> _cameraPlatform = new();
	internal int MagicGeneration { get; private set; }

	private static Vector2[] BuildDirections()
	{
		var result = new Vector2[RayCount];
		for (int i = 0; i < result.Length; i++) {
			float angle = MathHelper.TwoPi * i / result.Length;
			result[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
		}
		return result;
	}

	/// <summary>A soft reveal in world pixels, applied to the draw mask only. Animated sprites submit it each frame.</summary>
	internal static void RevealTemporary(Vector2 world, float radius, float strength, int lifetimeFrames = 1)
	{
		if (Main.dedServ || Main.gameMenu || !float.IsFinite(world.X) || !float.IsFinite(world.Y)
			|| !float.IsFinite(radius) || !float.IsFinite(strength) || radius <= 0f || strength <= 0f || lifetimeFrames <= 0)
			return;

		ulong now = Main.GameUpdateCount;
		if (Holes.Count >= MaxHoles) {
			RemoveExpired(now);
			if (Holes.Count >= MaxHoles)
				return;
		}
		int duration = Math.Min(lifetimeFrames, 180);
		Holes.Add(new Hole(world, Math.Min(radius, 4096f), Math.Min(strength, 1f), now + (ulong)duration, duration));
	}

	/// <summary>
	/// The red channel is visibility. Use linear clamp at sceneUV * uvTransform.xy + uvTransform.zw.
	/// worldToScreen maps absolute world pixels to pixels of the scene target, with the active camera zoom and gravity flip.
	/// </summary>
	internal Texture2D Render(int width, int height, Matrix worldToScreen, out Vector4 uvTransform, bool hostSkyRelief,
		FogExplorationMode mode, bool refill, bool remember, bool reduced = false, bool includeLocalApertures = true)
	{
		uvTransform = default;
		if (Main.gameMenu || width <= 0 || height <= 0 || Main.maxTilesX <= 0 || Main.maxTilesY <= 0
			|| MathF.Abs(worldToScreen.M12) > 0.0001f || MathF.Abs(worldToScreen.M21) > 0.0001f)
			return null;
		Guid world = Main.netMode switch {
			NetmodeID.SinglePlayer => Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty,
			NetmodeID.MultiplayerClient when NetworkSession.Ready => NetworkSession.Identity.Key.MainWorld,
			_ => Guid.Empty,
		};
		if (world == Guid.Empty || Main.LocalPlayer is not { active: true } player)
			return null;

		Matrix inverse = Matrix.Invert(worldToScreen);
		Vector2 first = Vector2.Transform(Vector2.Zero, inverse);
		Vector2 last = Vector2.Transform(new Vector2(width, height), inverse);
		Vector2 min = Vector2.Min(first, last), max = Vector2.Max(first, last);
		if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(max.X) || !float.IsFinite(max.Y)
			|| max.X - min.X > (MaxMaskSide - 4) * MaskCell || max.Y - min.Y > (MaxMaskSide - 4) * MaskCell)
			return null;

		int left = (int)MathF.Floor(min.X / MaskCell) - 1;
		int top = (int)MathF.Floor(min.Y / MaskCell) - 1;
		int w = (int)MathF.Ceiling((max.X - min.X) / MaskCell) + 3;
		int h = (int)MathF.Ceiling((max.Y - min.Y) / MaskCell) + 3;
		Vector2 origin = new(left * MaskCell, top * MaskCell);
		Vector2 extent = new(w * MaskCell, h * MaskCell);
		uvTransform = new Vector4((last.X - first.X) / extent.X, (last.Y - first.Y) / extent.Y,
			(first.X - origin.X + MaskCell * 0.5f) / extent.X, (first.Y - origin.Y + MaskCell * 0.5f) / extent.Y);

		bool rememberLocally = remember && !Main.ServerSideCharacter && Main.ActivePlayerFileData is { ServerSideCharacter: false };
		EnsureGrid(player.GetModPlayer<FogExplorationPlayer>(), world, rememberLocally);
		ulong now = Main.GameUpdateCount;
		bool advance = now != _lastUpdate;
		if (advance) {
			ulong elapsed = now > _lastUpdate ? now - _lastUpdate : 1;
			_lastUpdate = now;
			// Player autosave can copy this grid while a scene is being drawn.
			lock (_explored) {
				int biomeStep = 0;
				if (!player.dead) {
					var profile = NoitaBiomeModifiers.Profile;
					if (profile.HasFogDelta && NoitaBiomeModifiers.TryRegion(player.Center, out var region))
						biomeStep = profile.At(region).FogDelta;
					if (refill && biomeStep == 0)
						ApplyOpacity(player.Center, elapsed, RefillPerUpdate);
					if (HeldSunSeed.IsHeld(player) || LiteMovementDisplay.ClearsCameraFog(player)) _cameraFogFrame = now;
					bool cameraFogActive = mode != FogExplorationMode.HeavyNoClear && CameraFog.Active(now, _cameraFogFrame);
					if (cameraFogActive)
						RevealCameraWindow((first + last) * 0.5f, now);
					if (mode is FogExplorationMode.Default or FogExplorationMode.HeavyClearAtPlayer)
						Explore(player.Center, now, revealRays: !cameraFogActive && mode == FogExplorationMode.Default);
				}
				else _cameraFogFrame = null;
				if (mode != FogExplorationMode.HeavyNoClear)
					XRayVision.AdvanceFog(this, now);
				// The region adjusts the player window after the reveal systems have run.
				if (biomeStep != 0)
					ApplyOpacity(player.Center, elapsed, biomeStep);
			}
		}

		PrepareTexture(w, h);
		BuildMask(left, top, w, h, advance, hostSkyRelief, reduced);
		if (includeLocalApertures)
			ApplyTemporaryHoles(origin, w, h, now);
		if (!_pixels.AsSpan().SequenceEqual(_uploaded)) {
			_texture.SetData(_pixels);
			if (_uploaded.Length != _pixels.Length)
				_uploaded = new Color[_pixels.Length];
			_pixels.CopyTo(_uploaded, 0);
		}
		return _texture;
	}

	private void EnsureGrid(FogExplorationPlayer owner, Guid world, bool remember)
	{
		int width = (Main.maxTilesX + TilesPerCell - 1) / TilesPerCell;
		int height = (Main.maxTilesY + TilesPerCell - 1) / TilesPerCell;
		bool sameGrid = width == _gridWidth && height == _gridHeight && _world == world && ReferenceEquals(_owner, owner);
		if (sameGrid && _remember == remember)
			return;
		_gridWidth = width;
		_gridHeight = height;
		_world = world;
		_owner = owner;
		_remember = remember;
		byte[] saved = remember ? owner.Bind(world, width, height) : null;
		if (saved != null)
			_explored = saved;
		else if (sameGrid && !remember)
			_explored = (byte[])_explored.Clone();
		else
			_explored = new byte[width * height];
		if (!sameGrid) {
			_shown = (byte[])_explored.Clone();
			_cameraFogFrame = null;
			_cameraOccupancy.Clear();
			_cameraPlatform.Clear();
		}
		MagicGeneration++;
		_lastUpdate = ulong.MaxValue;
	}

	private void ApplyOpacity(Vector2 center, ulong elapsed, int step)
	{
		// World state pass adds opacity. This grid stores the inverse visibility for scene composition.
		int cx = (int)MathF.Floor(center.X / FogCell), cy = (int)MathF.Floor(center.Y / FogCell);
		int size = Math.Abs(step);
		int opacity = (int)Math.Min(elapsed, (ulong)((byte.MaxValue + size - 1) / size)) * step;
		for (int y = cy - RefillRadiusCells; y <= cy + RefillRadiusCells; y++)
			for (int x = cx - RefillRadiusCells; x <= cx + RefillRadiusCells; x++) {
				int i = ExploredIndex(x, y);
				if (i >= 0)
					_explored[i] = (byte)Math.Clamp(_explored[i] - opacity, 0, 255);
			}
	}

	private void Explore(Vector2 playerCenter, ulong frame, bool revealRays)
	{
		Vector2 center = playerCenter - new Vector2(0, (frame % 4) * 4 * WorldScale.WorldPixelsPerNoitaPixel);
		int cx = (int)MathF.Floor(center.X / FogCell), cy = (int)MathF.Floor(center.Y / FogCell);
		for (int y = cy - 1; y <= cy + 1; y++)
			for (int x = cx - 1; x <= cx + 1; x++) {
				int i = ExploredIndex(x, y);
				if (i < 0)
					continue;
				Vector2 cellCenter = new((x + 0.5f) * FogCell, (y + 0.5f) * FogCell);
				int reveal = (int)(255 * (1f - Math.Min(Vector2.Distance(center, cellCenter) / FogCell, 1f)));
				_explored[i] = Math.Max(_explored[i], (byte)reveal);
			}

		if (!revealRays)
			return;

		var projected = ClientMatter.World;
		const int px = WorldScale.WorldPixelsPerNoitaPixel;
		foreach (Vector2 direction in Directions) {
			Vector2 end = center + direction * RevealRadius;
			if (TileRay.Cast(center, end, out Vector2 hit, out _, out _, pixels: true))
				end = hit;
			if (projected != null) {
				float impact = projected.RayCells(center.X / px, center.Y / px, end.X / px, end.Y / px);
				if (impact >= 0f)
					end = Vector2.Lerp(center, end, impact);
			}
			Vector2 step = (end - center) / SamplesPerRay;
			for (int k = 0; k < SamplesPerRay; k++) {
				Vector2 sample = center + step * k;
				int i = ExploredIndex((int)MathF.Floor(sample.X / FogCell), (int)MathF.Floor(sample.Y / FogCell));
				if (i >= 0)
					_explored[i] = (byte)Math.Min(_explored[i] + RevealPerSample, 255);
			}
		}
	}

	internal void BeginMagicSweep() => _magicOccupancy.Clear();

	/// <summary>Advance one square perimeter in Noita pixels. Both original line walkers sample every 64 pixels.</summary>
	internal bool RevealMagicRing(Vector2 world, int radius)
	{
		const int px = WorldScale.WorldPixelsPerNoitaPixel;
		int centerX = (int)(world.X / px), centerY = (int)(world.Y / px);
		int left = centerX - radius, right = centerX + radius, top = centerY - radius, bottom = centerY + radius;
		bool complete = true;
		for (int x = left; x < right; x += CellChunk.Size) {
			complete &= RevealMagicAt(x, top);
			complete &= RevealMagicAt(x, bottom);
		}
		for (int y = top; y <= bottom; y += CellChunk.Size) {
			if (y < bottom)
				complete &= RevealMagicAt(left, y);
			complete &= RevealMagicAt(right, y);
		}
		return complete;
	}

	private bool RevealMagicAt(int x, int y)
	{
		const int fogPixels = FogCell / WorldScale.WorldPixelsPerNoitaPixel;
		const int side = WorldScale.NoitaPixelsPerTile;
		if ((uint)x >= (uint)(Main.maxTilesX * side) || (uint)y >= (uint)(Main.maxTilesY * side))
			return true;
		if (Main.netMode == NetmodeID.MultiplayerClient && !Main.sectionManager.TileLoaded(x / side, y / side))
			return true;
		int i = ExploredIndex(x / fogPixels, y / fogPixels);
		if (i < 0 || _explored[i] == byte.MaxValue)
			return true;
		Point block = new(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (!_magicOccupancy.TryGetValue(block, out byte target)) {
			if (_magicOccupancy.Count >= MagicBlocksPerUpdate)
				return false;
			_magicOccupancy[block] = target = MagicVisibility(block);
		}
		_explored[i] = Math.Max(_explored[i], target);
		return true;
	}

	private static byte MagicVisibility(Point block)
	{
		int occupancy = CoarseOccupancy(block);
		return (byte)(255 - (int)(220f * MathF.Sqrt(occupancy / 256f)));
	}

	private static byte CoarseOccupancy(Point block, bool unionMatter = false)
	{
		// Use the same 64-pixel coarse scale as the native world tree. Chunk population is available without unpacking cells.
		CellWorld cells = MatterSystem.World ?? ClientMatter.World;
		CellChunk chunk = cells?.GetChunk(block.X, block.Y);
		ushort[] matter = unionMatter && chunk is { Population: > 0, IsCompacted: false } ? chunk.Mat : null;
		int count = matter == null ? chunk?.Population ?? 0 : 0;
		const int side = CellChunk.TilesPerSide;
		int left = block.X * side, top = block.Y * side;
		bool remote = Main.netMode == NetmodeID.MultiplayerClient;
		for (int y = top; y < Math.Min(top + side, Main.maxTilesY); y++) {
			for (int x = left; x < Math.Min(left + side, Main.maxTilesX); x++) {
				if (remote && !Main.sectionManager.TileLoaded(x, y))
					continue;
				ulong terrain = TileSolids.SolidMask(x, y, out _);
				byte amount = Main.tile[x, y].LiquidAmount;
				if (remote)
					ClientMatter.ShownLiquid(x, y, out amount);
				if (matter == null) {
					int solid = BitOperations.PopCount(terrain);
					count += solid + Math.Min(WorldScale.TileArea - solid, HostLiquid.Cells(amount));
				}
				else {
					// Real debris or gas can overlap retained Terraria liquid. Count a cell once.
					ulong occupied = terrain | HostLiquid.Occupied(terrain, amount);
					count += BitOperations.PopCount(occupied);
					ulong open = WorldScale.FullTileMask & ~occupied;
					int lx = (x - left) << WorldScale.TileBits, ly = (y - top) << WorldScale.TileBits;
					while (open != 0) {
						int bit = BitOperations.TrailingZeroCount(open);
						int i = (ly + (bit >> WorldScale.TileBits)) * CellChunk.Size + lx + (bit & WorldScale.TileMask);
						if (matter[i] != 0) count++;
						open &= open - 1;
					}
				}
			}
		}
		return (byte)Math.Clamp(count / 16 - 1, 0, 255);
	}

	private void RevealCameraWindow(Vector2 camera, ulong now)
	{
		int radius = CameraFog.Radius(CellWorld.ViewWidth);
		Vector2 center = camera / FogCell;
		if (center.X < -radius || center.Y < -radius || center.X >= _gridWidth + radius || center.Y >= _gridHeight + radius)
			return;
		int cx = (int)MathF.Floor(center.X), cy = (int)MathF.Floor(center.Y);
		bool remote = Main.netMode == NetmodeID.MultiplayerClient;
		CellWorld cells = MatterSystem.World ?? ClientMatter.World;
		if (cells?.Rules == null) return;
		if (_cameraOccupancy.Count > 1024) _cameraOccupancy.Clear();
		for (int y = Math.Max(0, cy - radius); y <= Math.Min(cy + radius, _gridHeight - 1); y++) {
			for (int x = Math.Max(0, cx - radius); x <= Math.Min(cx + radius, _gridWidth - 1); x++) {
				int i = ExploredIndex(x, y);
				if (i < 0) continue;
				int tx = Math.Min(Main.maxTilesX - 1, x * TilesPerCell + TilesPerCell / 2);
				int ty = Math.Min(Main.maxTilesY - 1, y * TilesPerCell + TilesPerCell / 2);
				Point block = new(tx >> CellChunk.TileSideBits, ty >> CellChunk.TileSideBits);
				CellChunk chunk = cells.GetChunk(block.X, block.Y);
				// A packed offscreen chunk keeps its simulation storage dormant until the world needs it.
				if (chunk is { Population: > 0, IsCompacted: true }) continue;
				bool solid = remote || chunk is { IsCompacted: true } ? ProjectedPlatform(cells, chunk, tx, ty) :
					TWorld.Instance?.FlightGrid.FullSolid(new FlyingPathSearch.Point(tx << WorldScale.TileBits, ty << WorldScale.TileBits)) == true;
				if (!solid && _explored[i] == byte.MaxValue) continue;
				byte occupancy = 0;
				if (solid) {
					if (_cameraOccupancy.TryGetValue(block, out var cached) && now >= cached.UpdatedAt && now - cached.UpdatedAt < 8) {
						occupancy = cached.Occupancy;
					}
					else {
						if (remote && !CoarseBlockLoaded(block)) continue;
						occupancy = CoarseOccupancy(block, unionMatter: true);
						_cameraOccupancy[block] = (now, occupancy);
					}
				}
				_explored[i] = CameraFog.Advance(_explored[i], occupancy, solid ? PathGridMask.FullSolid : (byte)0);
			}
		}
	}

	private static bool CoarseBlockLoaded(Point block)
	{
		int x = block.X * CellChunk.TilesPerSide, y = block.Y * CellChunk.TilesPerSide;
		int right = Math.Min(Main.maxTilesX - 1, x + CellChunk.TilesPerSide - 1);
		int bottom = Math.Min(Main.maxTilesY - 1, y + CellChunk.TilesPerSide - 1);
		return Main.sectionManager.TileLoaded(x, y) && Main.sectionManager.TileLoaded(right, y) &&
			Main.sectionManager.TileLoaded(x, bottom) && Main.sectionManager.TileLoaded(right, bottom);
	}

	private bool ProjectedPlatform(CellWorld cells, CellChunk chunk, int tx, int ty)
	{
		ulong terrain = TileSolids.SolidMask(tx, ty, out ushort tileMaterial);
		if (chunk == null || chunk.Population == 0)
			return BitOperations.PopCount(terrain) >= 15 && (tileMaterial == 0 || IsPlatform(cells, tileMaterial, resting: true));
		int lx = (tx & CellChunk.TileSideMask) << WorldScale.TileBits;
		int ly = (ty & CellChunk.TileSideMask) << WorldScale.TileBits;
		ushort[] materials = chunk.Mat;
		int open = 0;
		for (int y = 0; y < WorldScale.NoitaPixelsPerTile; y++) {
			for (int x = 0; x < WorldScale.NoitaPixelsPerTile; x++) {
				int i = (ly + y) * CellChunk.Size + lx + x;
				ushort material = materials[i];
				bool full = material != 0
					? IsPlatform(cells, material, (chunk.Flags[i] & CellChunk.Stuck) != 0 || chunk.Fall[i] == 0)
					: (terrain & (1UL << (y * WorldScale.NoitaPixelsPerTile + x))) != 0 &&
						(tileMaterial == 0 || IsPlatform(cells, tileMaterial, resting: true));
				if (!full && ++open > 1) return false;
			}
		}
		return true;
	}

	private bool IsPlatform(CellWorld cells, ushort material, bool resting)
	{
		if (!_cameraPlatform.TryGetValue(material, out int type))
			_cameraPlatform[material] = type = BodyPlatform.Type(cells.Rules.Defs[material]);
		return cells.M.Rigid[material] ? type == 1 : cells.Rules.LiquidCell[material] && cells.M.Sand[material] &&
			type != 0 && (cells.M.Kind[material] == CellKind.Solid || resting);
	}

	/// <summary>Raw and displayed exploration visibility at a world point, before temporary masks or skylight.</summary>
	internal (byte Raw, byte Shown) ReadExploration(Vector2 world)
	{
		int i = ExploredIndex((int)MathF.Floor(world.X / FogCell), (int)MathF.Floor(world.Y / FogCell));
		return i < 0 ? default : (_explored[i], _shown[i]);
	}

	// The native source gate queries exploration opacity rather than the composited light or reveal mask.
	internal int SampleAudioOpacity(Vector2 world)
	{
		Vector2 cell = world / FogCell - new Vector2(0.5f);
		int x = (int)MathF.Floor(cell.X), y = (int)MathF.Floor(cell.Y);
		if (ExploredIndex(x, y) < 0)
			return -1;
		float u = cell.X - x, v = cell.Y - y;
		float top = MathHelper.Lerp(ExplorationOpacity(x, y), ExplorationOpacity(x + 1, y), u);
		float bottom = MathHelper.Lerp(ExplorationOpacity(x, y + 1), ExplorationOpacity(x + 1, y + 1), u);
		return (int)MathHelper.Lerp(top, bottom, v);
	}

	private int ExplorationOpacity(int x, int y)
	{
		int i = ExploredIndex(x, y);
		return i < 0 ? 255 : 255 - _explored[i];
	}

	private int ExploredIndex(int x, int y)
	{
		if ((uint)x >= (uint)_gridWidth || (uint)y >= (uint)_gridHeight)
			return -1;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			int tx = Math.Min(Main.maxTilesX - 1, x * TilesPerCell + TilesPerCell / 2);
			int ty = Math.Min(Main.maxTilesY - 1, y * TilesPerCell + TilesPerCell / 2);
			if (!Main.sectionManager.TileLoaded(tx, ty))
				return -1;
		}
		return x + y * _gridWidth;
	}

	private void PrepareTexture(int width, int height)
	{
		if (_texture != null && !_texture.IsDisposed && _texture.Width == width && _texture.Height == height)
			return;
		_texture?.Dispose();
		_texture = new Texture2D(device, width, height);
		_pixels = new Color[width * height];
		_uploaded = Array.Empty<Color>();
	}

	private void BuildMask(int left, int top, int w, int h, bool advance, bool hostSkyRelief, bool reduced)
	{
		// Align the display texel centers to the original tap knots. The saved grid remains 32 Noita pixels per cell.
		const int sub = PostFxFogFilter.Subdivision, bits = PostFxFogFilter.SubdivisionBits;
		int qx = left - sub / 2, qy = top - sub / 2;
		int x0 = (qx >> bits) - 1, y0 = (qy >> bits) - 1;
		int stride = ((qx + w - 1) >> bits) - x0 + 3, rows = ((qy + h - 1) >> bits) - y0 + 3;
		int count = stride * rows;
		if (_coarse.Length < count)
			_coarse = new float[count];
		for (int y = 0; y < rows; y++)
			for (int x = 0; x < stride; x++)
				_coarse[x + y * stride] = Visibility(x0 + x, y0 + y, advance, hostSkyRelief);

		var visibility = _filter.Apply(_coarse.AsSpan(0, count), stride, qx - x0 * sub, qy - y0 * sub, w, h, reduced);
		for (int i = 0; i < visibility.Length; i++)
			_pixels[i] = MaskColor(visibility[i]);
	}

	private float Visibility(int x, int y, bool advance, bool hostSkyRelief)
	{
		int i = ExploredIndex(x, y);
		if (i < 0)
			return 0f;
		int difference = _explored[i] - _shown[i];
		if (advance && difference != 0) {
			int step = Math.Max(1, (int)(Math.Abs(difference) * 0.15f));
			_shown[i] = (byte)(_shown[i] + Math.Sign(difference) * step);
		}

		// Noita grants open sky an ambient visibility floor. Use Terraria's outdoor surface here; colour and
		// brightness still come from the host's lighting, including its day/night cycle.
		int tx = x * TilesPerCell + TilesPerCell / 2;
		int ty = y * TilesPerCell + TilesPerCell / 2;
		if (hostSkyRelief && ty < Main.worldSurface && WorldGen.InWorld(tx, ty) && Main.tile[tx, ty].WallType == WallID.None && !TileRay.SolidTile(tx, ty))
			return 1f;
		return _shown[i] / 255f;
	}

	private void ApplyTemporaryHoles(Vector2 origin, int w, int h, ulong now)
	{
		RemoveExpired(now);
		for (int i = Holes.Count - 1; i >= 0; i--) {
			Hole hole = Holes[i];
			Vector2 at = (hole.Position - origin) / MaskCell;
			float radius = Math.Max(hole.Radius / MaskCell, 0.75f);
			float strength = hole.Strength * ((hole.End - now) / (float)hole.Duration);
			int left = Math.Max(0, (int)MathF.Ceiling(at.X - radius));
			int right = Math.Min(w - 1, (int)MathF.Floor(at.X + radius));
			int top = Math.Max(0, (int)MathF.Ceiling(at.Y - radius));
			int bottom = Math.Min(h - 1, (int)MathF.Floor(at.Y + radius));
			float radius2 = radius * radius;
			for (int y = top; y <= bottom; y++)
				for (int x = left; x <= right; x++) {
					float falloff = 1f - Vector2.DistanceSquared(at, new Vector2(x, y)) / radius2;
					if (falloff <= 0f)
						continue;
					int p = x + y * w;
					float visibility = _pixels[p].R / 255f;
					_pixels[p] = MaskColor(visibility + (1f - visibility) * strength * falloff * falloff);
				}
			if (hole.Duration == 1)
				Holes.RemoveAt(i);
		}
	}

	private static void RemoveExpired(ulong now)
	{
		for (int i = Holes.Count - 1; i >= 0; i--)
			if (Holes[i].End <= now)
				Holes.RemoveAt(i);
	}

	private static Color MaskColor(float visibility)
	{
		int value = Math.Clamp((int)MathF.Round(visibility * 255f), 0, 255);
		return new Color(value, value, value, 255);
	}

	/// <summary>Discard the renderer's grid reference, display easing and temporary holes.</summary>
	internal void Reset()
	{
		Holes.Clear();
		_magicOccupancy.Clear();
		_cameraOccupancy.Clear();
		_gridWidth = _gridHeight = 0;
		_world = Guid.Empty;
		_owner = null;
		_remember = false;
		_explored = _shown = Array.Empty<byte>();
		_lastUpdate = ulong.MaxValue;
	}

	public void Dispose()
	{
		Reset();
		_texture?.Dispose();
		_texture = null;
		_pixels = _uploaded = Array.Empty<Color>();
		_coarse = Array.Empty<float>();
	}
}
