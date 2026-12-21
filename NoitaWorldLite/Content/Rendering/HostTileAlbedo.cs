using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Core;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>A neutral solid-tile cache using the installed renderer's ordinary tile geometry.</summary>
internal sealed class HostTileAlbedo : IDisposable
{
	private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
	private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
	private const int MaxCommands = 100_000;
	[ThreadStatic] private static HostTileAlbedo _recording;
	[ThreadStatic] private static ushort[] _shoreRows;
	[ThreadStatic] private static bool _shoreUnsupported;
	private readonly record struct DrawCommand(Texture2D Texture, Vector2 Position, Rectangle? Source,
		float Rotation, Vector2 Origin, float Scale, SpriteEffects Effects, float Depth);
	private delegate void TileGeometry(TileDrawing renderer, Vector2 screenPosition, Vector2 screenOffset,
		int x, int y, TileDrawInfo data, Rectangle source, Vector2 position);
	private readonly Mod _mod;
	private readonly Func<bool> _enabled;
	private readonly Func<bool> _coverageEnabled;
	private readonly Action<Texture2D, Vector4> _split;
	private List<DrawCommand> _commands = new(), _bakedCommands = new();
	private readonly HashSet<Point> _hits = new();
	private readonly MethodDetourInfo[] _unmodified;
	private readonly MethodDetourInfo _drawDetours, _singleDetours, _renderDetours, _submissionDetours;
	private readonly FieldInfo _globalPreDraw;
	private readonly FieldInfo[] _globalTileHooks;
	private readonly TileGeometry _geometry;
	private readonly TileDrawInfo _shoreDraw = new();
	private readonly ushort[] _shoreScratch = new ushort[WorldScale.TileWorldPixels];
	private readonly HostCacheCoverage _solidCoverage, _nonSolidCoverage;
	private MethodDetourInfo _renderNonSolidDetours, _submitNonSolidDetours;
	private ILHook _nonSolidSubmissionHook;
	private ILHook _drawHook, _singleHook, _submissionHook;
	private SpriteBatch _batch;
	private RenderTarget2D _stock, _raw, _bakedStock;
	private Texture2D _pendingSource;
	private Vector2 _origin;
	private Vector4 _pendingUv;
	private bool _unsafe, _failed;

	internal HostTileAlbedo(Mod mod, Func<bool> enabled, Action<Texture2D, Vector4> split, Func<bool> coverageEnabled)
	{
		_mod = mod;
		_enabled = enabled;
		_coverageEnabled = coverageEnabled;
		_split = split;
		_solidCoverage = new HostCacheCoverage(mod, HostCacheLayer.SolidTile);
		_nonSolidCoverage = new HostCacheCoverage(mod, HostCacheLayer.NonSolidTile);
		try {
			var draw = typeof(TileDrawing).GetMethod(nameof(TileDrawing.Draw));
			var single = typeof(TileDrawing).GetMethod("DrawSingleTile", PrivateInstance);
			var basic = typeof(TileDrawing).GetMethod("DrawBasicTile", PrivateInstance);
			var sliced = typeof(TileDrawing).GetMethod("DrawSingleTile_SlicedBlock", PrivateInstance);
			var mainDraw = typeof(Main).GetMethod("DrawTiles", PrivateInstance);
			var render = typeof(Main).GetMethod("RenderTiles", PrivateInstance);
			var submit = typeof(Main).GetMethod("DoDraw_Tiles_Solid", PrivateInstance);
			_globalPreDraw = typeof(TileLoader).GetField("HookPreDraw", PrivateStatic);
			_globalTileHooks = new[] { "HookDrawEffects", "HookPostDraw", "HookSpecialDraw" }
				.Select(name => typeof(TileLoader).GetField(name, PrivateStatic)).ToArray();
			if (draw == null || single == null || basic == null || sliced == null || mainDraw == null ||
				render == null || (split != null && submit == null) || _globalPreDraw == null || _globalTileHooks.Any(f => f == null))
				throw new InvalidOperationException("The Terraria tile renderer could not be located.");
			_drawDetours = DetourManager.GetDetourInfo(draw);
			_singleDetours = DetourManager.GetDetourInfo(single);
			_renderDetours = DetourManager.GetDetourInfo(render);
			_unmodified = new[] { basic, sliced, mainDraw }.Select(DetourManager.GetDetourInfo).ToArray();
			_geometry = CreateNeutralGeometry(basic);
			_drawHook = new ILHook(draw, PatchPreDraw);
			_singleHook = new ILHook(single, PatchSingleTile);
			if (split != null) {
				_submissionDetours = DetourManager.GetDetourInfo(submit);
				_submissionHook = new ILHook(submit, PatchSubmission);
			}
			On_Main.RenderTiles += RenderTiles;
			Main.OnRenderTargetsReleased += Reset;
		}
		catch (Exception error) {
			_submissionHook?.Dispose();
			_singleHook?.Dispose();
			_drawHook?.Dispose();
			_submissionHook = _singleHook = _drawHook = null;
			Fail(error);
			return;
		}
		InstallNonSolid();
	}

	private void InstallNonSolid()
	{
		try {
			var render = typeof(Main).GetMethod("RenderTiles2", PrivateInstance);
			var submit = typeof(Main).GetMethod("DoDraw_Tiles_NonSolid", PrivateInstance);
			if (render == null || submit == null)
				throw new InvalidOperationException("The Terraria non-solid tile cache could not be located.");
			_renderNonSolidDetours = DetourManager.GetDetourInfo(render);
			_submitNonSolidDetours = DetourManager.GetDetourInfo(submit);
			_nonSolidSubmissionHook = new ILHook(submit, PatchNonSolidSubmission);
			On_Main.RenderTiles2 += RenderNonSolidTiles;
		}
		catch (Exception error) {
			_nonSolidSubmissionHook?.Dispose();
			_nonSolidSubmissionHook = null;
			_mod.Logger.Warn("Lite could not observe the Terraria non-solid tile cache.", error);
		}
	}

	internal Texture2D Texture(Main self) => _stock != null && _enabled() && _stock == self.tileTarget &&
		_origin == Main.sceneTilePos && _raw is { IsDisposed: false, IsContentLost: false } ? _raw : null;

	// Use the same native geometry as the neutral tile cache, but write the atlas alpha to rows in world-pixel space.
	internal bool ReadTileOpenPixels(int x, int y, Tile tile, Span<ushort> open)
	{
		// TileDrawing.DrawBasicTile reads 4/8-neighbors (x±1, y±1) without bounds checks because TileDrawing.Draw clamps inside the world border.
		if (_geometry == null || _shoreRows != null || open.Length < WorldScale.TileWorldPixels ||
			!WorldGen.InWorld(x, y, 1) || x >= Main.tile.Width - 1 || y >= Main.tile.Height - 1)
			return false;
		const int side = WorldScale.TileWorldPixels;
		var renderer = Main.instance.TilesRenderer;
		TileDrawInfo data = _shoreDraw;
		data.tileCache = tile;
		data.typeCache = tile.TileType;
		Main.instance.LoadTiles(data.typeCache);
		data.tileFrameX = tile.TileFrameX;
		data.tileFrameY = tile.TileFrameY;
		renderer.GetTileDrawData(x, y, tile, data.typeCache, ref data.tileFrameX, ref data.tileFrameY,
			out data.tileWidth, out data.tileHeight, out data.tileTop, out data.halfBrickHeight,
			out data.addFrX, out data.addFrY, out data.tileSpriteEffect, out _, out _, out _);
		if (data.tileWidth != side || data.tileHeight != side || data.tileTop != 0 || data.halfBrickHeight is not (0 or 8))
			return false;
		data.drawTexture = renderer.GetTileDrawTexture(tile, x, y);
		if (data.drawTexture is not { IsDisposed: false }) return false;
		data.finalColor = data.tileLight = Color.White;
		Rectangle source = new(data.tileFrameX + data.addFrX, data.tileFrameY + data.addFrY, side, side - data.halfBrickHeight);
		Array.Clear(_shoreScratch);
		_shoreRows = _shoreScratch;
		_shoreUnsupported = false;
		try {
			_geometry(renderer, new Vector2(x * side, y * side), Vector2.Zero, x, y, data, source, new Vector2(0, data.halfBrickHeight));
			if (_shoreUnsupported) return false;
			for (int row = 0; row < side; row++) open[row] = (ushort)~_shoreRows[row];
			return true;
		}
		finally {
			_shoreRows = null;
			data.drawTexture = null;
		}
	}

	public void Dispose()
	{
		Unhook();
		Reset();
	}

	internal void Unhook()
	{
		if (_drawHook == null)
			return;
		Main.OnRenderTargetsReleased -= Reset;
		On_Main.RenderTiles -= RenderTiles;
		if (_nonSolidSubmissionHook != null) {
			On_Main.RenderTiles2 -= RenderNonSolidTiles;
			_nonSolidSubmissionHook.Dispose();
			_nonSolidSubmissionHook = null;
		}
		_submissionHook?.Dispose();
		_singleHook.Dispose();
		_drawHook.Dispose();
		_submissionHook = _singleHook = _drawHook = null;
	}

	internal void Reset()
	{
		_stock = null;
		_pendingSource = null;
		_raw?.Dispose();
		_batch?.Dispose();
		_raw = null;
		_batch = null;
		_commands.Clear();
		InvalidateBake();
		_hits.Clear();
		_solidCoverage.Reset();
		_nonSolidCoverage.Reset();
	}

	private bool CompatibleGeometry() =>
		_drawDetours.FirstDetour == null && _drawDetours.ILHooks.Count() == 1 &&
		_singleDetours.FirstDetour == null && _singleDetours.ILHooks.Count() == 1 &&
		_unmodified.All(d => !d.IsDetoured) &&
		_globalPreDraw.GetValue(null) is Delegate[] before && before.All(IsKnownPreDraw) &&
		_globalTileHooks.All(f => f.GetValue(null) is Array { Length: 0 });

	private static bool CompatibleCache(MethodDetourInfo render, MethodDetourInfo submit) =>
		render.ILHooks.Count() == 0 && render.Detours.Count() == 1 &&
		(submit == null || submit.FirstDetour == null && submit.ILHooks.Count() == 1);

	// GroundBites draws within its tile and suppresses DrawSingleTile when it takes over.
	private static bool IsKnownPreDraw(Delegate draw) => draw.Target is GroundBitesTile &&
		draw.Method.DeclaringType == typeof(GroundBitesTile) && draw.Method.Name == nameof(GroundBitesTile.PreDraw);

	private void RenderTiles(On_Main.orig_RenderTiles original, Main self)
	{
		_stock = null;
		_solidCoverage.Invalidate();
		RenderTarget2D stock = self.tileTarget;
		bool compatible = !_failed && !Main.drawToScreen &&
			stock is { IsDisposed: false } && CompatibleCache(_renderDetours, _submissionDetours) && CompatibleGeometry();
		bool capture = compatible && BeginCoverage(_solidCoverage, stock);
		Player player = Main.LocalPlayer;
		bool albedo = compatible && _enabled() && Main.shimmerAlpha <= 0f &&
			!player.dangerSense && !player.findTreasure && !player.biomeSight;
		if (albedo) {
			_commands.Clear();
			_hits.Clear();
			Protect(player.hitTile);
			Protect(player.hitReplace);
			_unsafe = false;
			_recording = this;
		}
		try { original(self); }
		finally {
			_recording = null;
			_solidCoverage.Stop();
		}
		if (capture)
			_solidCoverage.Complete(self.tileTarget, self.GraphicsDevice);
		if (!albedo || _unsafe || _commands.Count == 0) {
			_commands.Clear();
			InvalidateBake();
			return;
		}

		try { BakeRaw(self, stock); }
		catch (Exception error) { Fail(error); }
		finally { _commands.Clear(); }
	}

	private void RenderNonSolidTiles(On_Main.orig_RenderTiles2 original, Main self)
	{
		_nonSolidCoverage.Invalidate();
		bool capture = !_failed && !Main.drawToScreen &&
			CompatibleCache(_renderNonSolidDetours, _submitNonSolidDetours) && CompatibleGeometry() &&
			BeginCoverage(_nonSolidCoverage, self.tile2Target);
		try { original(self); }
		finally { _nonSolidCoverage.Stop(); }
		if (capture)
			_nonSolidCoverage.Complete(self.tile2Target, self.GraphicsDevice);
	}

	private bool BeginCoverage(HostCacheCoverage coverage, RenderTarget2D stock) =>
		_coverageEnabled() && !RuntimeTestHooks.SkipHostTileCoverage &&
		coverage.Begin(stock, Main.screenPosition - new Vector2(Main.offScreenRange));

	private void BakeRaw(Main self, RenderTarget2D stock)
	{
		GraphicsDevice graphics = self.GraphicsDevice;
		if (stock != self.tileTarget || stock.IsDisposed || graphics.GetRenderTargetsNoAllocEXT(null) != 0) {
			InvalidateBake();
			return;
		}
		Vector2 origin = Main.screenPosition - new Vector2(Main.offScreenRange);
		bool sameTarget = _raw is { IsDisposed: false, IsContentLost: false } && _raw.GraphicsDevice == graphics &&
			_raw.Width == stock.Width && _raw.Height == stock.Height;
		bool reusable = StableSources();
		// Host lighting may refresh the stock target without changing any of the neutral draw commands.
		if (sameTarget && reusable && stock == _bakedStock && origin == _origin &&
			CollectionsMarshal.AsSpan(_commands).SequenceEqual(CollectionsMarshal.AsSpan(_bakedCommands))) {
			_stock = stock;
			return;
		}
		InvalidateBake();
		if (!sameTarget) {
			_raw?.Dispose();
			_raw = new RenderTarget2D(graphics, stock.Width, stock.Height, false, SurfaceFormat.Color, DepthFormat.None);
		}
		if (_batch != null && (_batch.IsDisposed || _batch.GraphicsDevice != graphics)) {
			_batch.Dispose();
			_batch = null;
		}
		_batch ??= new SpriteBatch(graphics);
		graphics.SetRenderTarget(_raw);
		try {
			graphics.Clear(Color.Transparent);
			// Match the default batch used in Main.RenderTiles at its unscaled cache coordinates.
			_batch.Begin();
			try {
				foreach (var draw in _commands)
					_batch.Draw(draw.Texture, draw.Position, draw.Source, Color.White, draw.Rotation,
						draw.Origin, draw.Scale, draw.Effects, draw.Depth);
			}
			finally { _batch.End(); }
		}
		finally { graphics.SetRenderTarget(null); }
		if (reusable) {
			_bakedStock = stock;
			(_commands, _bakedCommands) = (_bakedCommands, _commands);
		}
		_origin = origin;
		_stock = stock;
	}

	private void InvalidateBake()
	{
		_bakedStock = null;
		_bakedCommands.Clear();
	}

	private bool StableSources()
	{
		if (!HostCacheCoverage.PaintObservationCompatible)
			return false;
		Texture2D previous = null;
		foreach (var command in _commands) {
			if (command.Texture == previous)
				continue;
			previous = command.Texture;
			// Raw colors can change in place. Trust only the stock holder's finalized paint targets.
			if (!HostCacheCoverage.IsStablePaintedAtlas(previous))
				return false;
		}
		return true;
	}

	private void Protect(HitTile hit)
	{
		foreach (var entry in hit.data)
			if (entry.type == 1 && entry.damage >= 20)
				_hits.Add(new Point(entry.X, entry.Y));
	}

	private static void PatchPreDraw(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.Before, op => op.MatchCall(typeof(TileLoader), nameof(TileLoader.PreDraw))))
			throw new InvalidOperationException("Unexpected Terraria tile PreDraw site.");
		cursor.Remove();
		cursor.EmitDelegate<Func<int, int, int, SpriteBatch, bool>>(ObservePreDraw);
		HostCacheCoverage.MarkSuccessfulDraw(il);
	}

	private void PatchSubmission(ILContext il)
	{
		var cursor = FindSubmission(il, nameof(Main.tileTarget));
		cursor.Remove();
		cursor.EmitDelegate<Action<SpriteBatch, Texture2D, Vector2, Color>>(SubmitStock);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchCallvirt<TileBatch>(nameof(TileBatch.End)),
			op => op.MatchLdsfld<Main>(nameof(Main.spriteBatch)), op => op.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.End))))
			throw new InvalidOperationException("Unexpected end of Terraria solid tile batches.");
		cursor.EmitDelegate<Action>(SplitAfterStock);
	}

	private void PatchNonSolidSubmission(ILContext il)
	{
		var cursor = FindSubmission(il, nameof(Main.tile2Target));
		cursor.Remove();
		cursor.EmitDelegate<Action<SpriteBatch, Texture2D, Vector2, Color>>(SubmitNonSolidStock);
	}

	private static ILCursor FindSubmission(ILContext il, string field)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchLdfld<Main>(field)) ||
			!cursor.TryGotoNext(MoveType.Before, op => op.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Draw))) ||
			cursor.Next.Operand is not MethodReference draw || draw.Parameters.Count != 3 ||
			draw.Parameters[0].ParameterType.FullName != typeof(Texture2D).FullName ||
			draw.Parameters[1].ParameterType.FullName != typeof(Vector2).FullName ||
			draw.Parameters[2].ParameterType.FullName != typeof(Color).FullName)
			throw new InvalidOperationException($"Unexpected Terraria tile submission for {field}.");
		return cursor;
	}

	private void SubmitStock(SpriteBatch batch, Texture2D stock, Vector2 position, Color tint)
	{
		_pendingSource = null;
		batch.Draw(stock, position, tint);
		if (tint == Color.White && !RuntimeTestHooks.SkipHostTileCoverage && _solidCoverage.Find(stock, Main.sceneTilePos) is { } coverage)
			ScenePostEffects.RecordHostCacheCoverage(HostCacheLayer.SolidTile, batch, coverage, position);
		if (stock != _stock || tint != Color.White || Texture(Main.instance) is not { } raw ||
			raw.GraphicsDevice != stock.GraphicsDevice || raw.Width != stock.Width || raw.Height != stock.Height)
			return;
		Matrix transform = Main.Transform;
		if (transform.M12 != 0 || transform.M21 != 0 || transform.M11 == 0 || transform.M22 == 0)
			return;
		_pendingSource = raw;
		_pendingUv = new Vector4(Main.screenWidth / (stock.Width * transform.M11), Main.screenHeight / (stock.Height * transform.M22),
			(-transform.M41 / transform.M11 - position.X) / stock.Width,
			(-transform.M42 / transform.M22 - position.Y) / stock.Height);
	}

	private void SubmitNonSolidStock(SpriteBatch batch, Texture2D stock, Vector2 position, Color tint)
	{
		batch.Draw(stock, position, tint);
		if (tint == Color.White && !RuntimeTestHooks.SkipHostTileCoverage && _nonSolidCoverage.Find(stock, Main.sceneTile2Pos) is { } coverage)
			ScenePostEffects.RecordHostCacheCoverage(HostCacheLayer.NonSolidTile, batch, coverage, position);
	}

	private void SplitAfterStock()
	{
		if (_pendingSource is not { } source)
			return;
		_pendingSource = null;
		_split(source, _pendingUv);
	}

	private static bool ObservePreDraw(int x, int y, int type, SpriteBatch batch)
	{
		// Item frame icons can invoke arbitrary item inventory drawing callbacks.
		if (type >= TileID.Count || type == TileID.ItemFrame)
			HostCacheCoverage.RejectCustom();
		if (_recording is { } capture && (type >= TileID.Count || Main.tileFrameImportant[type]))
			capture._unsafe = true;
		return TileLoader.PreDraw(x, y, type, batch);
	}

	private static void PatchSingleTile(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchCall(typeof(TileLoader), nameof(TileLoader.DrawEffects))))
			throw new InvalidOperationException("Unexpected Terraria single tile DrawEffects site.");
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldarg_2);
		for (int i = 4; i <= 7; i++)
			cursor.EmitLdarg(i);
		cursor.EmitDelegate<Action<TileDrawing, TileDrawInfo, bool, Vector2, Vector2, int, int>>(RecordTile);
	}

	private static void RecordTile(TileDrawing renderer, TileDrawInfo data, bool solid, Vector2 screenPosition, Vector2 screenOffset,
		int x, int y)
	{
		if (_recording is not { _unsafe: false } capture || !solid || data.typeCache is not (
			TileID.Dirt or TileID.Stone or TileID.WoodBlock or TileID.Mud or TileID.ClayBlock or
			TileID.Sand or TileID.Ebonsand or TileID.Crimsand or TileID.Silt or TileID.Slush or
			TileID.Crimstone or TileID.Sandstone or TileID.HardenedSand))
			return;
		Tile tile = data.tileCache;
		if (tile.IsTileInvisible || tile.IsTileFullbright || tile.IsActuated || data.drawTexture == null ||
			capture._hits.Contains(new Point(x, y)))
			return;

		Rectangle source = new(data.tileFrameX + data.addFrX, data.tileFrameY + data.addFrY,
			data.tileWidth, data.tileHeight - data.halfBrickHeight);
		const int size = WorldScale.TileWorldPixels;
		Vector2 position = new Vector2(x * size - (int)screenPosition.X - (data.tileWidth - size) * .5f,
			y * size - (int)screenPosition.Y + data.tileTop + data.halfBrickHeight) + screenOffset;
		try { capture._geometry(renderer, screenPosition, screenOffset, x, y, data, source, position); }
		catch (Exception error) {
			capture._unsafe = true;
			capture.Fail(error);
		}
	}

	private static TileGeometry CreateNeutralGeometry(MethodInfo original)
	{
		using var definition = new DynamicMethodDefinition(original);
		var method = definition.Definition;
		int batchLoads = 0, spriteDraws = 0, sliced = 0, flames = 0;
		foreach (var op in method.Body.Instructions) {
			if (op.MatchLdsfld<Main>(nameof(Main.spriteBatch))) {
				op.OpCode = OpCodes.Ldnull;
				op.Operand = null;
				batchLoads++;
			}
			else if (op.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Draw))) {
				ReplaceCall(op, nameof(RecordSprite));
				spriteDraws++;
			}
			else if (op.MatchCall(typeof(TileDrawing), "DrawSingleTile_SlicedBlock")) {
				ReplaceCall(op, nameof(RecordSlicedTile));
				sliced++;
			}
			else if (op.MatchCall(typeof(TileDrawing), "DrawSingleTile_Flames")) {
				ReplaceCall(op, nameof(SkipFlames));
				flames++;
			}
		}
		if (batchLoads != 24 || spriteDraws != 24 || sliced != 1 || flames != 1)
			throw new InvalidOperationException("Unexpected Terraria ordinary tile geometry.");
		return definition.Generate().CreateDelegate<TileGeometry>();

		void ReplaceCall(Instruction op, string name)
		{
			var from = (MethodReference)op.Operand;
			var to = method.Module.ImportReference(typeof(HostTileAlbedo).GetMethod(name, PrivateStatic));
			if (!from.HasThis || to.Parameters.Count != from.Parameters.Count + 1 ||
				to.ReturnType.FullName != from.ReturnType.FullName || to.Parameters[0].ParameterType.FullName != from.DeclaringType?.FullName ||
				from.Parameters.Where((p, i) => p.ParameterType.FullName != to.Parameters[i + 1].ParameterType.FullName).Any())
				throw new InvalidOperationException($"Unexpected Terraria draw signature for {from.Name}.");
			op.OpCode = OpCodes.Call;
			op.Operand = to;
		}
	}

	private static void RecordSprite(SpriteBatch _, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth)
	{
		if (_shoreRows is { } shore) {
			if (source is Rectangle { Width: 0 } or Rectangle { Height: 0 }) return;
			if (source is not Rectangle rectangle || rotation != 0 || origin != Vector2.Zero || scale != 1 ||
				TileSkins.OpaqueRows(texture, rectangle, effects) is not { } rows) {
				_shoreUnsupported = true;
				return;
			}
			int x = (int)position.X, y = (int)position.Y;
			if (x >= shore.Length || x + rectangle.Width <= 0) return;
			for (int i = Math.Max(0, -y); i < rows.Length && y + i < shore.Length; i++)
				shore[y + i] |= (ushort)(x < 0 ? rows[i] >> -x : rows[i] << x);
			return;
		}
		HostTileAlbedo capture = _recording;
		if (capture._commands.Count >= MaxCommands)
			capture._unsafe = true;
		else
			capture._commands.Add(new DrawCommand(texture, position, source, rotation, origin, scale, effects, depth));
	}

	private static void RecordSlicedTile(TileDrawing _, Vector2 position, int x, int y, TileDrawInfo data)
	{
		// The host's 4/9 rectangles only vary in light. Their union is the same atlas quad.
		Rectangle source = new(data.tileFrameX + data.addFrX, data.tileFrameY + data.addFrY, data.tileWidth, data.tileHeight);
		RecordSprite(null, data.drawTexture, position, source, Color.White, 0f, Vector2.Zero, 1f, data.tileSpriteEffect, 0f);
	}

	private static void SkipFlames(TileDrawing _, Vector2 position, Vector2 offset, int x, int y, TileDrawInfo data) { }

	private void Fail(Exception error)
	{
		if (_failed)
			return;
		_failed = true;
		_mod.Logger.Warn("Could not read neutral Terraria tile colors.", error);
	}
}
