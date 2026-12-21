using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>A neutral wall bake alongside Terraria's ordinary wall target.</summary>
internal sealed partial class HostWallAlbedo
{
	private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
	private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
	private static HostWallAlbedo _baking;
	private static HostWallAlbedo _paintingStock;
	private readonly Mod _mod;
	private readonly Func<bool> _enabled;
	private readonly Action<Vector4> _split;
	private readonly HostCacheCoverage _coverage;
	private readonly List<Rectangle> _protected = new();
	private readonly Dictionary<(int Wall, int Paint), Texture2D> _readyPaint = new();
	private ILHook _lightingHook, _submissionHook, _paintHook;
	private MethodDetourInfo _rendererDetours, _drawDetours, _renderDetours, _submissionDetours;
	private MethodDetourInfo _textureDetours, _paintDetours;
	private FieldInfo _globalPreDraw, _globalPostDraw;
	private RenderTarget2D _albedo, _stock;
	private Vector2 _origin;
	private Point _bakeOrigin;
	private bool _hasWall, _hasModWall, _failed, _compatibilityReported, _reusePaint;

	internal Texture2D Texture => _albedo;

	internal HostWallAlbedo(Mod mod, Func<bool> enabled, Action<Vector4> split)
	{
		_mod = mod;
		_enabled = enabled;
		_split = split;
		_coverage = new HostCacheCoverage(mod, HostCacheLayer.Wall);
		var renderer = typeof(WallDrawing).GetMethod(nameof(WallDrawing.DrawWalls));
		var draw = typeof(Main).GetMethod("DrawWalls", PrivateInstance);
		var render = typeof(Main).GetMethod("RenderWalls", PrivateInstance);
		var submit = typeof(Main).GetMethod("DoDraw_WallsAndBlacks", PrivateInstance);
		_globalPreDraw = typeof(WallLoader).GetField("HookPreDraw", PrivateStatic);
		_globalPostDraw = typeof(WallLoader).GetField("HookPostDraw", PrivateStatic);
		if (renderer == null || draw == null || render == null || submit == null || _globalPreDraw == null || _globalPostDraw == null) {
			ReportFailure("The Terraria wall hooks could not be located.");
			return;
		}

		try {
			_rendererDetours = DetourManager.GetDetourInfo(renderer);
			_drawDetours = DetourManager.GetDetourInfo(draw);
			_renderDetours = DetourManager.GetDetourInfo(render);
			_submissionDetours = DetourManager.GetDetourInfo(submit);
			_lightingHook = new ILHook(renderer, PatchLighting);
			_submissionHook = new ILHook(submit, PatchSubmission);
			On_Main.RenderWalls += RenderWalls;
			Main.OnRenderTargetsReleased += Reset;
		}
		catch (Exception ex) {
			_submissionHook?.Dispose();
			_lightingHook?.Dispose();
			_submissionHook = _lightingHook = null;
			ReportFailure("The Terraria wall hooks do not match this build.", ex);
			return;
		}
		HookPaintLookup();
		InitializeInputCache();
	}

	private void HookPaintLookup()
	{
		try {
			var texture = typeof(WallDrawing).GetMethod("GetTileDrawTexture", PrivateInstance);
			var paint = typeof(TilePaintSystemV2).GetMethod(nameof(TilePaintSystemV2.TryGetWallAndRequestIfNotReady));
			if (texture == null || paint == null)
				return;
			_textureDetours = DetourManager.GetDetourInfo(texture);
			_paintDetours = DetourManager.GetDetourInfo(paint);
			_paintHook = new ILHook(texture, PatchPaintLookup);
		}
		catch (Exception ex) {
			_mod.Logger.Debug("Lite wall rendering will look up paint for each wall.", ex);
		}
	}

	internal void Unhook()
	{
		if (_submissionHook == null)
			return;
		Main.OnRenderTargetsReleased -= Reset;
		On_Main.RenderWalls -= RenderWalls;
		_paintHook?.Dispose();
		_submissionHook.Dispose();
		_lightingHook.Dispose();
	}

	internal void Reset()
	{
		_stock = null;
		_albedo?.Dispose();
		_albedo = null;
		_coverage.Reset();
		ResetInputCache();
	}

	private static void PatchLighting(ILContext il)
	{
		Replace(typeof(WallLoader), nameof(WallLoader.PreDraw), nameof(PreDraw));
		Replace(typeof(Lighting), nameof(Lighting.GetColor), nameof(CenterLight));
		Replace(typeof(Lighting), nameof(Lighting.GetCornerColors), nameof(CornerLight));
		Replace(typeof(WallLoader), nameof(WallLoader.PostDraw), nameof(PostDraw));
		Replace(typeof(Main), nameof(Main.DrawTileCracks), nameof(DrawCracks), 2);

		var cursor = new ILCursor(il);
		var outline = il.Method.Module.ImportReference(typeof(HostWallAlbedo).GetMethod(nameof(DrawOutline), PrivateStatic));
		for (int edge = 0; edge < 4; edge++) {
			if (!cursor.TryGotoNext(MoveType.After, op => op.OpCode == OpCodes.Ldsfld && op.Operand is FieldReference field &&
				field.Name == nameof(TextureAssets.WallOutline) && field.DeclaringType?.FullName == typeof(TextureAssets).FullName) ||
				!cursor.TryGotoNext(MoveType.After, IsSpriteDraw) || !Matches((MethodReference)cursor.Prev.Operand, outline))
				throw new InvalidOperationException("Unexpected Terraria wall outline submission.");
			cursor.Prev.OpCode = OpCodes.Call;
			cursor.Prev.Operand = outline;
		}
		HostCacheCoverage.MarkSuccessfulDraw(il);

		void Replace(Type owner, string name, string replacement, int expected = 1)
		{
			var method = il.Method.Module.ImportReference(typeof(HostWallAlbedo).GetMethod(replacement, PrivateStatic));
			var calls = il.Body.Instructions.Where(op => (op.OpCode == OpCodes.Call || op.OpCode == OpCodes.Callvirt)
				&& op.Operand is MethodReference call && call.DeclaringType?.FullName == owner.FullName && call.Name == name).ToArray();
			if (calls.Length != expected || calls.Any(op => !Matches((MethodReference)op.Operand, method)))
				throw new InvalidOperationException($"Unexpected Terraria wall call to {name}.");
			foreach (var call in calls) {
				call.OpCode = OpCodes.Call;
				call.Operand = method;
			}
		}
	}

	private static bool IsSpriteDraw(Instruction op) => op.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Draw)) ||
		op.MatchCall<SpriteBatch>(nameof(SpriteBatch.Draw));

	private static void PatchPaintLookup(ILContext il)
	{
		const string name = nameof(TilePaintSystemV2.TryGetWallAndRequestIfNotReady);
		var replacement = il.Method.Module.ImportReference(typeof(HostWallAlbedo).GetMethod(nameof(WallPaint), PrivateStatic));
		var call = il.Body.Instructions.Single(op => op.MatchCallvirt<TilePaintSystemV2>(name) || op.MatchCall<TilePaintSystemV2>(name));
		if (!Matches((MethodReference)call.Operand, replacement))
			throw new InvalidOperationException("Unexpected Terraria wall paint lookup.");
		call.OpCode = OpCodes.Call;
		call.Operand = replacement;
	}

	private static Texture2D WallPaint(TilePaintSystemV2 paints, int wall, int paint)
	{
		HostWallAlbedo owner = _baking is { _reusePaint: true } bake ? bake : _paintingStock;
		if (owner == null || wall >= WallID.Count)
			return paints.TryGetWallAndRequestIfNotReady(wall, paint);
		var key = (wall, paint);
		if (owner._readyPaint.TryGetValue(key, out Texture2D ready) && !ready.IsDisposed)
			return ready;
		Texture2D texture = paints.TryGetWallAndRequestIfNotReady(wall, paint);
		if (owner == _baking)
			owner.ObserveBakeSource(wall, paint, texture);
		// Keep Terraria's requests for missing paint. Ready textures are stable for one wall pass.
		if (texture is { IsDisposed: false })
			owner._readyPaint[key] = texture;
		return texture;
	}

	private static bool Matches(MethodReference call, MethodReference replacement)
	{
		if (call.ReturnType.FullName != replacement.ReturnType.FullName)
			return false;
		var parameters = replacement.Parameters;
		int receiver = call.HasThis ? 1 : 0;
		if (parameters.Count != call.Parameters.Count + receiver ||
			(receiver != 0 && parameters[0].ParameterType.FullName != call.DeclaringType?.FullName))
			return false;
		for (int i = 0; i < call.Parameters.Count; i++)
			if (call.Parameters[i].ParameterType.FullName != parameters[i + receiver].ParameterType.FullName)
				return false;
		return true;
	}

	private void PatchSubmission(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchLdfld<Main>(nameof(Main.wallTarget))) ||
			!cursor.TryGotoNext(MoveType.Before, IsSpriteDraw) ||
			cursor.Next.Operand is not MethodReference draw ||
			!Matches(draw, il.Method.Module.ImportReference(GetType().GetMethod(nameof(SubmitStock), PrivateInstance))))
			throw new InvalidOperationException("The cached Terraria wall submission could not be located.");
		cursor.Remove();
		cursor.EmitDelegate<Action<SpriteBatch, Texture2D, Vector2, Color>>(SubmitStock);
	}

	private static bool PreDraw(int x, int y, int wall, SpriteBatch sprites)
	{
		if (_baking is not { } bake) {
			if (wall >= WallID.Count && !NativeWall(wall))
				HostCacheCoverage.RejectCustom();
			return WallLoader.PreDraw(x, y, wall, sprites);
		}
		bake.ObserveBakeCell(x, y, wall);
		if (NativeWall(wall)) {
			bake._hasWall = true;
			NoitaTileRenderer.DrawWall(x, y, sprites, unlit: true);
			return false;
		}
		if (wall >= WallID.Count) {
			// A custom wall can draw outside its normal quad.
			bake._hasModWall = true;
			return false;
		}
		if (ProtectedWall(Main.tile[x, y], wall)) {
			bake.Protect(x, y);
			return false;
		}
		bake._hasWall = true;
		return true;
	}

	private static bool NativeWall(int wall) => wall == ModContent.WallType<NoitaSceneWall>() ||
		wall == ModContent.WallType<NoitaBackdropWall>();

	private static void PostDraw(int x, int y, int wall, SpriteBatch sprites)
	{
		if (_baking == null)
			WallLoader.PostDraw(x, y, wall, sprites);
	}

	private static Color CenterLight(int x, int y) => _baking == null ? Lighting.GetColor(x, y) : Color.White;

	private static void CornerLight(int x, int y, out VertexColors colors, float scale)
	{
		if (_baking == null)
			Lighting.GetCornerColors(x, y, out colors, scale);
		else
			colors = new VertexColors(Color.White);
	}

	private static void DrawCracks(Main self, int type, HitTile hitter)
	{
		if (_baking is not { } bake) {
			self.DrawTileCracks(type, hitter);
			return;
		}
		foreach (var hit in hitter.data)
			if (hit.type == type && hit.damage >= 20) {
				bake.Protect(hit.X, hit.Y);
				bake.ObserveBakeCrack(hit.X, hit.Y);
			}
	}

	private static void DrawOutline(SpriteBatch sprites, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth)
	{
		if (_baking == null)
			sprites.Draw(texture, position, source, color, rotation, origin, scale, effects, depth);
		else if (source is { } edge)
			// Keep the seam under the host's original light gate, even if it did not draw.
			_baking._protected.Add(new Rectangle((int)position.X, (int)position.Y, edge.Width, edge.Height));
	}

	private void Protect(int x, int y)
	{
		// The source quad extends eight pixels beyond each side of its wall cell.
		_protected.Add(new Rectangle(x * 16 - _bakeOrigin.X - 8, y * 16 - _bakeOrigin.Y - 8, 32, 32));
	}

	private bool Compatible() => _rendererDetours.FirstDetour == null && _rendererDetours.ILHooks.Count() == 1 &&
		!_drawDetours.IsDetoured && _renderDetours.ILHooks.Count() == 0 && _renderDetours.Detours.Count() == 1 &&
		_submissionDetours.FirstDetour == null && _submissionDetours.ILHooks.Count() == 1 &&
		_globalPreDraw.GetValue(null) is Array { Length: 0 } && _globalPostDraw.GetValue(null) is Array { Length: 0 };

	private bool CanReusePaint() => _paintHook != null && _textureDetours.FirstDetour == null &&
		_textureDetours.ILHooks.Count() == 1 && !_paintDetours.IsDetoured;

	private void RenderWalls(On_Main.orig_RenderWalls original, Main self)
	{
		_stock = null;
		_coverage.Invalidate();
		bool compatible = !_failed && !Main.drawToScreen && _enabled() && Compatible();
		bool paint = compatible && CanReusePaint();
		RenderTarget2D previousStock = self.wallTarget;
		bool capture = compatible && !RuntimeTestHooks.SkipHostWallCoverage &&
			_coverage.Begin(previousStock, Main.screenPosition - new Vector2(Main.offScreenRange));
		if (paint)
			_paintingStock = this;
		try { original(self); }
		finally {
			_coverage.Stop();
			_paintingStock = null;
			_readyPaint.Clear();
		}
		if (_failed || !_enabled() || Main.drawToScreen || self.wallTarget is not { IsDisposed: false } stock)
			return;
		GraphicsDevice graphics = self.GraphicsDevice;
		if (!Compatible() || graphics.GetRenderTargetsNoAllocEXT(null) != 0) {
			_coverage.Invalidate();
			ReportCompatibility();
			return;
		}
		if (capture && stock == previousStock)
			_coverage.Complete(stock, graphics);

		try {
			if (_albedo == null || _albedo.IsDisposed || _albedo.Width != stock.Width || _albedo.Height != stock.Height) {
				_albedo?.Dispose();
				_albedo = new RenderTarget2D(graphics, stock.Width, stock.Height, false, SurfaceFormat.Color, DepthFormat.None);
			}
			_origin = Main.screenPosition - new Vector2(Main.offScreenRange);
			_bakeOrigin = new Point((int)Main.screenPosition.X - Main.offScreenRange, (int)Main.screenPosition.Y - Main.offScreenRange);
			if (TryReuseInputs(stock)) {
				_stock = stock;
				return;
			}
			Bake(self, graphics);
			if (_hasModWall)
				ReportCompatibility();
			else if (_hasWall)
				_stock = stock;
		}
		catch (Exception ex) { ReportFailure("Could not bake the Terraria wall colors.", ex); }
	}

	private void Bake(Main self, GraphicsDevice graphics)
	{
		BeginBakeInputs(self.wallTarget);
		_protected.Clear();
		_hasWall = _hasModWall = false;
		_reusePaint = CanReusePaint();
		SpriteBatch sprites = Main.spriteBatch;
		TileBatch tiles = Main.tileBatch;
		bool complete = false;
		graphics.SetRenderTarget(_albedo);
		try {
			graphics.Clear(Color.Transparent);
			sprites.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend);
			try {
				tiles.Begin();
				try {
					_baking = this;
					self.WallsRenderer.DrawWalls();
				}
				finally {
					_baking = null;
					tiles.End();
				}
			}
			finally { sprites.End(); }

			if (_protected.Count > 0 && _hasWall && !_hasModWall) {
				sprites.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp,
					DepthStencilState.None, RasterizerState.CullNone, null);
				try {
					foreach (Rectangle rect in _protected)
						sprites.Draw(TextureAssets.MagicPixel.Value, rect, Color.Transparent);
				}
				finally { sprites.End(); }
			}
			complete = true;
		}
		finally {
			_readyPaint.Clear();
			graphics.SetRenderTarget(null);
			EndBakeInputs(complete ? self.wallTarget : null);
		}
	}

	private void SubmitStock(SpriteBatch sprites, Texture2D stock, Vector2 position, Color color)
	{
		sprites.Draw(stock, position, color);
		if (color == Color.White && !RuntimeTestHooks.SkipHostWallCoverage && _coverage.Find(stock, Main.sceneWallPos) is { } coverage)
			ScenePostEffects.RecordHostCacheCoverage(HostCacheLayer.Wall, sprites, coverage, position);
		if (_failed || stock != _stock || _origin != Main.sceneWallPos || color != Color.White || !_enabled() ||
			_albedo is not { IsDisposed: false } || _albedo.GraphicsDevice != stock.GraphicsDevice ||
			_albedo.Width != stock.Width || _albedo.Height != stock.Height)
			return;
		Matrix transform = Main.Transform;
		if (transform.M12 != 0 || transform.M21 != 0 || transform.M11 == 0 || transform.M22 == 0)
			return;
		// Undo the same camera transform and position used by the stock wall quad.
		Vector4 uv = new(Main.screenWidth / (stock.Width * transform.M11), Main.screenHeight / (stock.Height * transform.M22),
			(-transform.M41 / transform.M11 - position.X) / stock.Width, (-transform.M42 / transform.M22 - position.Y) / stock.Height);
		_split(uv);
	}

	private void ReportCompatibility()
	{
		if (_compatibilityReported)
			return;
		_compatibilityReported = true;
		_mod.Logger.Info("Terraria wall rendering extensions detected. Using the host wall cache where needed.");
	}

	private void ReportFailure(string message, Exception error = null)
	{
		if (_failed)
			return;
		_failed = true;
		_mod.Logger.Warn($"{message} Using the host wall cache.", error);
	}
}
