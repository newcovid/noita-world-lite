using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;

namespace NoitaWorld.Content.Rendering;

internal sealed partial class HostWallAlbedo
{
	private const int MaxInputs = 100_000;
	private readonly record struct WallInput(int X, int Y, int Wall, int Paint, int FrameX, int FrameY, byte Edges, bool Protected, bool Corners);
	private readonly record struct WallSource(int Wall, int Paint, Texture2D Texture);
	private readonly record struct WallView(int World, Vector2 Screen, int Width, int Height, int Border, Rectangle Bounds, bool Smooth, bool Invisible);
	private readonly List<WallInput> _bakedInputs = new(), _currentInputs = new();
	private readonly List<WallSource> _bakedSources = new(), _currentSources = new();
	private readonly List<Point> _bakedCracks = new(), _currentCracks = new();
	private readonly HashSet<(int Wall, int Paint)> _sourceKeys = new();
	private Func<WallDrawing, int, int, bool> _fullTile;
	private Func<WallDrawing, bool> _invisibleWalls;
	private Func<WallDrawing, TilePaintSystemV2> _wallPaints;
	private Func<SpriteViewMatrix, bool> _viewOverride;
	private Func<SpriteViewMatrix, GraphicsDevice> _viewDevice;
	private readonly List<MethodDetourInfo> _viewMethods = new();
	private SpriteViewMatrix _inputView;
	private GraphicsDevice _inputViewDevice;
	private Point _inputViewSize;
	private MethodDetourInfo _fullTileDetours, _solidTileDetours, _overdrawDetours, _loadWallDetours;
	private RenderTarget2D _bakedWallTarget;
	private WallView _bakedView;
	private bool _captureInputs, _stableInputs, _inputsReady;
	internal int BakeCount { get; private set; }
	internal int ReuseCount { get; private set; }

	private void InitializeInputCache()
	{
		try {
			var full = typeof(WallDrawing).GetMethod("FullTile", PrivateInstance);
			var solid = typeof(WorldGen).GetMethod(nameof(WorldGen.SolidTile), [typeof(Tile)]);
			var overdraw = typeof(Main).GetMethod(nameof(Main.GetScreenOverdrawOffset));
			var load = typeof(Main).GetMethod(nameof(Main.LoadWall));
			if (full == null || solid == null || overdraw == null || load == null) return;
			_fullTile = full.CreateDelegate<Func<WallDrawing, int, int, bool>>();
			_invisibleWalls = WallField<bool>("_shouldShowInvisibleWalls");
			_wallPaints = WallField<TilePaintSystemV2>("_paintSystem");
			_viewOverride = FieldGetter<SpriteViewMatrix, bool>("_overrideSystemViewport");
			_viewDevice = FieldGetter<SpriteViewMatrix, GraphicsDevice>("_graphicsDevice");
			foreach (var method in new[] {
				typeof(Camera).GetProperty(nameof(Camera.ScaledPosition))?.GetMethod,
				typeof(Camera).GetProperty(nameof(Camera.UnscaledPosition))?.GetMethod,
				typeof(Camera).GetProperty(nameof(Camera.GameViewMatrix))?.GetMethod,
				typeof(SpriteViewMatrix).GetProperty(nameof(SpriteViewMatrix.Translation))?.GetMethod,
				typeof(SpriteViewMatrix).GetProperty(nameof(SpriteViewMatrix.Zoom))?.GetMethod,
				typeof(SpriteViewMatrix).GetMethod("Rebuild", PrivateInstance),
				typeof(Utils).GetMethod(nameof(Utils.ToTileCoordinates), [typeof(Vector2)])
			}) _viewMethods.Add(DetourManager.GetDetourInfo(method ?? throw new MissingMethodException("Wall view calculation")));
			_fullTileDetours = DetourManager.GetDetourInfo(full);
			_solidTileDetours = DetourManager.GetDetourInfo(solid);
			_overdrawDetours = DetourManager.GetDetourInfo(overdraw);
			_loadWallDetours = DetourManager.GetDetourInfo(load);
		}
		catch (Exception error) {
			_fullTile = null;
			_mod.Logger.Debug("Lite will refresh wall colors with each host cache.", error);
		}
	}

	private static Func<WallDrawing, T> WallField<T>(string name) => FieldGetter<WallDrawing, T>(name);

	private static Func<TObject, TValue> FieldGetter<TObject, TValue>(string name)
	{
		var value = Expression.Parameter(typeof(TObject));
		var field = typeof(TObject).GetField(name, PrivateInstance) ?? throw new MissingFieldException(typeof(TObject).FullName, name);
		return Expression.Lambda<Func<TObject, TValue>>(Expression.Field(value, field), value).Compile();
	}

	private bool CanCacheInputs() => _fullTile != null && _invisibleWalls != null && _wallPaints != null && CanReusePaint() &&
		HostCacheCoverage.GeometryObservationCompatible && HostCacheCoverage.PaintObservationCompatible &&
		ViewInputsCompatible() &&
		!_fullTileDetours.IsDetoured && !_solidTileDetours.IsDetoured && !_overdrawDetours.IsDetoured && !_loadWallDetours.IsDetoured &&
		// Neutral white always passes the native seam-light gate throughout the host's quality range.
		Main.gfxQuality is >= 0f and <= 1f;

	private bool ViewInputsCompatible()
	{
		if (_viewOverride == null || _viewDevice == null || _viewDevice(Main.GameViewMatrix) != Main.instance.GraphicsDevice) return false;
		foreach (var method in _viewMethods)
			if (method.IsDetoured) return false;
		return true;
	}

	private Point WallOverdraw()
	{
		SpriteViewMatrix view = Main.GameViewMatrix;
		if (_viewOverride(view)) return Main.GetScreenOverdrawOffset();
		// Camera translation is evaluated while the wall target is bound. Ask a separate native
		// view matrix at that size, preserving the live device viewport and the game's view state.
		Point size = new(_albedo.Width, _albedo.Height);
		if (_inputView == null || _inputViewDevice != _albedo.GraphicsDevice || _inputViewSize != size) {
			_inputViewDevice = _albedo.GraphicsDevice;
			_inputViewSize = size;
			_inputView = new SpriteViewMatrix(_inputViewDevice);
			_inputView.SetViewportOverride(new Viewport(0, 0, size.X, size.Y));
		}
		_inputView.Zoom = view.Zoom;
		Vector2 position = Main.screenPosition;
		// Retain the host's float addition/subtraction before conversion, including large coordinates.
		return (position + _inputView.Translation - position).ToTileCoordinates();
	}

	private WallView CurrentWallView()
	{
		int pad = Main.offScreenRange / 16;
		Vector2 p = Main.screenPosition;
		int left = Math.Max((int)((p.X - Main.offScreenRange) / 16f - 1f), pad + 4) - pad;
		int right = Math.Min((int)((p.X + Main.screenWidth + Main.offScreenRange) / 16f) + 2, Main.maxTilesX - pad - 4) + pad;
		int top = Math.Max((int)((p.Y - Main.offScreenRange) / 16f - 1f), pad + 4) - pad;
		int bottom = Math.Min((int)((p.Y + Main.screenHeight + Main.offScreenRange) / 16f) + 5, Main.maxTilesY - pad - 4) + pad;
		Point trim = WallOverdraw();
		var bounds = new Rectangle(left + trim.X, top + trim.Y, right - left - 2 * trim.X, bottom - top - 2 * trim.Y);
		return new(Main.worldID, p, Main.screenWidth, Main.screenHeight, Main.offScreenRange, bounds, Lighting.NotRetro, _invisibleWalls(Main.instance.WallsRenderer));
	}

	private static bool ProtectedWall(Tile tile, int wall) => tile.IsWallFullbright || Main.wallLight[wall] || wall is 44 or 318 or >= 341 and <= 346;

	private static WallInput ReadWallInput(int x, int y, int wall)
	{
		Tile tile = Main.tile[x, y];
		if (ProtectedWall(tile, wall)) return new(x, y, wall, tile.WallColor, 0, 0, 0, true, false);
		int frame = tile.WallFrameY + Main.wallFrame[wall] * 180;
		if (wall is 242 or 243) frame = tile.WallFrameY + 180 * ((Main.wallFrameCounter[wall] + x * 11 + y * 27) % 160 / 20);
		int blend = Main.wallBlend[wall];
		bool Edge(int a, int b) => Main.tile[a, b].WallType is var neighbor && neighbor > 0 && Main.wallBlend[neighbor] != blend;
		byte edges = (byte)((Edge(x - 1, y) ? 1 : 0) | (Edge(x + 1, y) ? 2 : 0) | (Edge(x, y - 1) ? 4 : 0) | (Edge(x, y + 1) ? 8 : 0));
		bool corners = Lighting.NotRetro && wall != 241 && wall is not (>= 88 and <= 93) && !WorldGen.SolidTile(tile);
		return new(x, y, wall, tile.WallColor, tile.WallFrameX, frame, edges, false, corners);
	}

	private bool TryReuseInputs(RenderTarget2D stock)
	{
		if (!_inputsReady || stock != _bakedWallTarget || !CanCacheInputs() || stock.IsContentLost ||
			_albedo is not { IsDisposed: false, IsContentLost: false } || _albedo.GraphicsDevice != stock.GraphicsDevice ||
			_albedo.Width != stock.Width || _albedo.Height != stock.Height || CurrentWallView() != _bakedView) return false;
		_currentInputs.Clear(); _currentSources.Clear(); _currentCracks.Clear(); _sourceKeys.Clear();
		WallDrawing renderer = Main.instance.WallsRenderer;
		TilePaintSystemV2 paints = _wallPaints(renderer);
		Rectangle bounds = _bakedView.Bounds;
		for (int x = bounds.Left; x < bounds.Right; x++)
			for (int y = bounds.Top; y < bounds.Bottom; y++) {
				Tile tile = Main.tile[x, y];
				int wall = tile.WallType;
				if (wall == 0 || _fullTile(renderer, x, y) || !_bakedView.Invisible && (wall == 318 || tile.IsWallInvisible)) continue;
				if (wall >= WallID.Count || _currentInputs.Count >= MaxInputs) return false;
				var input = ReadWallInput(x, y, wall);
				_currentInputs.Add(input);
				if (!input.Protected && _sourceKeys.Add((wall, input.Paint))) {
					Texture2D texture = paints.TryGetWallAndRequestIfNotReady(wall, input.Paint);
					if (!HostCacheCoverage.IsStablePaintedAtlas(texture)) return false;
					_currentSources.Add(new(wall, input.Paint, texture));
				}
			}
		foreach (var hit in Main.LocalPlayer.hitReplace.data)
			if (hit.type == 2 && hit.damage >= 20) _currentCracks.Add(new(hit.X, hit.Y));
		foreach (var hit in Main.LocalPlayer.hitTile.data)
			if (hit.type == 2 && hit.damage >= 20) _currentCracks.Add(new(hit.X, hit.Y));
		if (!CollectionsMarshal.AsSpan(_currentInputs).SequenceEqual(CollectionsMarshal.AsSpan(_bakedInputs)) ||
			!CollectionsMarshal.AsSpan(_currentSources).SequenceEqual(CollectionsMarshal.AsSpan(_bakedSources)) ||
			!CollectionsMarshal.AsSpan(_currentCracks).SequenceEqual(CollectionsMarshal.AsSpan(_bakedCracks))) return false;
		ReuseCount++;
		return true;
	}

	private void BeginBakeInputs(RenderTarget2D stock)
	{
		BakeCount++;
		_inputsReady = false;
		_bakedWallTarget = stock;
		_bakedInputs.Clear(); _bakedSources.Clear(); _bakedCracks.Clear(); _sourceKeys.Clear();
		_captureInputs = _stableInputs = CanCacheInputs();
		if (_captureInputs) {
			_bakedView = CurrentWallView();
			_captureInputs = _stableInputs = _bakedView.Bounds.Width > 0 && _bakedView.Bounds.Height > 0 &&
				(long)_bakedView.Bounds.Width * _bakedView.Bounds.Height <= MaxInputs;
		}
	}

	private void ObserveBakeCell(int x, int y, int wall)
	{
		if (!_captureInputs) return;
		if (wall >= WallID.Count || _bakedInputs.Count >= MaxInputs) { _stableInputs = false; return; }
		_bakedInputs.Add(ReadWallInput(x, y, wall));
	}

	private void ObserveBakeSource(int wall, int paint, Texture2D texture)
	{
		if (!_captureInputs) return;
		_stableInputs &= HostCacheCoverage.IsStablePaintedAtlas(texture);
		if (_sourceKeys.Add((wall, paint))) _bakedSources.Add(new(wall, paint, texture));
	}

	private void ObserveBakeCrack(int x, int y)
	{
		if (_captureInputs) _bakedCracks.Add(new(x, y));
	}

	private void EndBakeInputs(RenderTarget2D stock)
	{
		_inputsReady = _captureInputs && _stableInputs && stock != null && stock == _bakedWallTarget && _hasWall && !_hasModWall &&
			_bakedSources.Count > 0 && CanCacheInputs() && CurrentWallView() == _bakedView;
		_captureInputs = false;
	}

	private void ResetInputCache()
	{
		_inputsReady = _captureInputs = false;
		_bakedWallTarget = null;
		_inputView = null; _inputViewDevice = null;
		_bakedInputs.Clear(); _currentInputs.Clear(); _bakedSources.Clear(); _currentSources.Clear();
		_bakedCracks.Clear(); _currentCracks.Clear(); _sourceKeys.Clear();
		BakeCount = ReuseCount = 0;
	}
}
