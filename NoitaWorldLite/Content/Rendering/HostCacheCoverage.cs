using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

internal enum HostCacheLayer { Wall, NonSolidTile, SolidTile }

// Observe normalized stock submissions only while their cache is bound. Replaying the same queue
// operations preserves atlas coordinates, fractions, effects and TileBatch's four vertex alphas.
internal sealed class HostCacheCoverage(Mod mod, HostCacheLayer layer)
{
	private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
	private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
	private const int MaxCommands = 100_000;
	[ThreadStatic] private static HostCacheCoverage _active;
	private static ILHook _spriteHook, _tileHook, _paintHook;
	private static MethodDetourInfo _spriteDetours, _tileDetours;
	private static MethodDetourInfo _paintDetours;
	private static readonly ConditionalWeakTable<RenderTarget2D, object> PaintedAtlases = new();
	private static readonly object AtlasMarker = new();
	private static readonly RenderTargetBinding[][] CacheBindings = [null, new RenderTargetBinding[1],
		new RenderTargetBinding[2], new RenderTargetBinding[3], new RenderTargetBinding[4]];

	private readonly record struct SpriteDraw(Texture2D Texture, float SourceX, float SourceY, float SourceW, float SourceH,
		float X, float Y, float Width, float Height, Color Color, float OriginX, float OriginY, float Sin, float Cos, byte Effects);
	private readonly record struct TileDraw(Texture2D Texture, Vector4 Destination, Rectangle? Source, uint AlphaCorners,
		float Rotation, Vector2 Origin, SpriteEffects Effects);
	private List<TileDraw> _tiles = new(), _bakedTiles = new();
	private List<SpriteDraw> _sprites = new(), _bakedSprites = new();
	private RenderTarget2D _target, _stock, _mask, _bakedStock;
	private Vector2 _origin;
	private bool _failed, _rejected, _drawComplete, _mutableSource;
	internal int ReplayCount { get; private set; }
	internal int ReuseCount { get; private set; }

	internal static void Install(Mod mod)
	{
		try {
			var sprite = HostForegroundCoverage.ScalarDraw;
			var tile = typeof(TileBatch).GetMethod("InternalDraw", Instance, null, [typeof(Texture2D), typeof(Vector4), typeof(Rectangle?),
				typeof(VertexColors), typeof(float), typeof(Vector2), typeof(SpriteEffects), typeof(float)], null);
			if (sprite == null || tile == null || typeof(TileBatch).GetField("_spriteBatch", Instance)?.FieldType != typeof(SpriteBatch))
				throw new InvalidOperationException("The Terraria cache batch geometry could not be located.");
			_spriteDetours = DetourManager.GetDetourInfo(sprite);
			_tileDetours = DetourManager.GetDetourInfo(tile);
			_spriteHook = new ILHook(sprite, il => Observe(il, nameof(RecordStockSprite)));
			_tileHook = new ILHook(tile, il => Observe(il, nameof(RecordTile)));
		}
		catch (Exception error) {
			Uninstall();
			mod.Logger.Warn("Lite could not observe the Terraria foreground caches.", error);
			return;
		}
		InstallPaintObserver(mod);
	}

	private static void InstallPaintObserver(Mod mod)
	{
		try {
			var prepare = typeof(TilePaintSystemV2.ARenderTargetHolder).GetMethod("PrepareTextureIfNecessary", Instance,
				null, [typeof(Texture2D), typeof(Rectangle?)], null);
			if (prepare == null)
				return;
			_paintDetours = DetourManager.GetDetourInfo(prepare);
			_paintHook = new ILHook(prepare, il => {
				var cursor = new ILCursor(il);
				foreach (Instruction exit in il.Body.Instructions.Where(op => op.OpCode == OpCodes.Ret).ToArray()) {
					cursor.Goto(exit, MoveType.AfterLabel);
					cursor.Emit(OpCodes.Ldarg_0);
					cursor.EmitDelegate<Action<TilePaintSystemV2.ARenderTargetHolder>>(RememberPaintedAtlas);
				}
			});
		}
		catch (Exception error) { mod.Logger.Debug("Lite will rebuild coverage for painted cache inputs.", error); }
	}

	private static void RememberPaintedAtlas(TilePaintSystemV2.ARenderTargetHolder holder)
	{
		// The stock holder replaces its texture object on content loss rather than repainting it in place.
		if (!holder.IsReady || holder.Target is not { IsDisposed: false, IsContentLost: false } target)
			return;
		Type type = holder.GetType();
		if (type == typeof(TilePaintSystemV2.TileRenderTargetHolder) || type == typeof(TilePaintSystemV2.WallRenderTargetHolder))
			PaintedAtlases.GetValue(target, static _ => AtlasMarker);
	}

	internal static bool AcceptsScalarDraw(MethodDetourInfo draw) => _spriteHook == null ? !draw.IsDetoured :
		draw.FirstDetour == null && draw.ILHooks.Count() == 1;

	internal static void Uninstall()
	{
		_active = null;
		_spriteHook?.Dispose();
		_tileHook?.Dispose();
		_paintHook?.Dispose();
		_spriteHook = _tileHook = _paintHook = null;
		_spriteDetours = _tileDetours = null;
		_paintDetours = null;
		PaintedAtlases.Clear();
	}

	private static void Observe(ILContext il, string recorder)
	{
		var module = il.Method.Module;
		var cursor = new ILCursor(il);
		var active = module.ImportReference(typeof(HostCacheCoverage).GetField(nameof(_active), Static));
		var record = module.ImportReference(typeof(HostCacheCoverage).GetMethod(recorder, Static));
		// The stock method can throw before adding a quad. Only observe successful queue operations.
		foreach (Instruction exit in il.Body.Instructions.Where(op => op.OpCode == OpCodes.Ret).ToArray()) {
			cursor.Goto(exit, MoveType.AfterLabel);
			var skip = cursor.DefineLabel();
			cursor.Emit(OpCodes.Ldsfld, active);
			cursor.Emit(OpCodes.Brfalse, skip);
			if (il.Method.HasThis)
				cursor.Emit(OpCodes.Ldarg_0);
			foreach (var parameter in il.Method.Parameters)
				cursor.Emit(OpCodes.Ldarg, parameter);
			cursor.Emit(OpCodes.Call, record);
			cursor.MarkLabel(skip);
		}
	}

	internal static void MarkSuccessfulDraw(ILContext il)
	{
		var cursor = new ILCursor(il);
		foreach (Instruction exit in il.Body.Instructions.Where(op => op.OpCode == OpCodes.Ret).ToArray()) {
			cursor.Goto(exit, MoveType.AfterLabel);
			cursor.EmitDelegate<Action>(MarkDrawComplete);
		}
	}

	private static void MarkDrawComplete()
	{
		if (_active is { _rejected: false } capture && capture.TargetIsBound(capture._target.GraphicsDevice))
			capture._drawComplete = true;
	}

	internal bool Begin(RenderTarget2D target, Vector2 origin)
	{
		Invalidate();
		if (_failed || _active != null || target is not { IsDisposed: false } || !GeometryObservationCompatible)
			return false;
		_target = target;
		_origin = origin;
		_rejected = _drawComplete = _mutableSource = false;
		_active = this;
		return true;
	}

	internal static bool GeometryObservationCompatible => HostForegroundCoverage.CompatibleCacheDraws() &&
		_spriteHook != null && _tileHook != null && _spriteDetours.FirstDetour == null && _tileDetours.FirstDetour == null &&
		_spriteDetours.ILHooks.Count() == 1 && _tileDetours.ILHooks.Count() == 1;

	internal void Stop()
	{
		if (_active == this)
			_active = null;
	}

	internal static void RejectCustom()
	{
		if (_active is { } capture)
			capture._rejected = true;
	}

	internal void Invalidate()
	{
		_stock = _target = null;
		_tiles.Clear();
		_sprites.Clear();
	}

	internal void Reset()
	{
		Invalidate();
		_mask?.Dispose();
		_mask = null;
		_bakedStock = null;
		_bakedTiles.Clear();
		_bakedSprites.Clear();
		ReplayCount = ReuseCount = 0;
		_failed = false;
	}

	internal static void RecordSprite(SpriteBatch batch, Texture2D texture, float sourceX, float sourceY, float sourceW,
		float sourceH, float destinationX, float destinationY, float destinationW, float destinationH, Color color,
		float originX, float originY, float rotationSin, float rotationCos, float depth, byte effects)
	{
		if (_active is not { _rejected: false } capture || !capture.TargetIsBound(batch.GraphicsDevice))
			return;
		if (batch != Main.spriteBatch || !HostForegroundCoverage.IsDefaultCacheBatch(batch) || capture._sprites.Count >= MaxCommands) {
			capture._rejected = true;
			return;
		}
		if (color.A != 0) {
			capture._mutableSource |= IsMutableSource(texture);
			capture._sprites.Add(new(texture, sourceX, sourceY, sourceW, sourceH, destinationX, destinationY, destinationW,
				destinationH, Alpha(color), originX, originY, rotationSin, rotationCos, effects));
		}
	}

	private static void RecordStockSprite(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source,
		Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth)
	{
		Rectangle rect = source ?? texture.Bounds;
		if (rect.Width == 0 || rect.Height == 0)
			return;
		float sourceW = rect.Width / (float)texture.Width;
		float sourceH = rect.Height / (float)texture.Height;
		RecordSprite(batch, texture, rect.X / (float)texture.Width, rect.Y / (float)texture.Height, sourceW, sourceH,
			position.X, position.Y, scale * rect.Width, scale * rect.Height, color,
			origin.X / sourceW / texture.Width, origin.Y / sourceH / texture.Height,
			(float)Math.Sin(rotation), (float)Math.Cos(rotation), depth, (byte)(effects & (SpriteEffects.FlipHorizontally | SpriteEffects.FlipVertically)));
	}

	internal static void RecordTile(TileBatch batch, Texture2D texture, Vector4 destination, Rectangle? source,
		VertexColors colors, float rotation, Vector2 origin, SpriteEffects effects, float depth)
	{
		if (_active is not { _rejected: false } capture || !capture.TargetIsBound(capture._target.GraphicsDevice))
			return;
		if (batch != Main.tileBatch || !HostForegroundCoverage.IsDefaultCacheBatch(TileSpriteBatch(batch)) || capture._tiles.Count >= MaxCommands) {
			capture._rejected = true;
			return;
		}
		uint alphas = colors.TopLeftColor.A | ((uint)colors.TopRightColor.A << 8) |
			((uint)colors.BottomLeftColor.A << 16) | ((uint)colors.BottomRightColor.A << 24);
		capture._mutableSource |= IsMutableSource(texture);
		capture._tiles.Add(new(texture, destination, source, alphas, rotation, origin, effects));
	}

	private static bool IsMutableSource(Texture2D texture) => texture is RenderTarget2D && !IsStablePaintedAtlas(texture);

	internal static bool IsStablePaintedAtlas(Texture2D texture) =>
		texture is RenderTarget2D { IsDisposed: false, IsContentLost: false } target && PaintedAtlases.TryGetValue(target, out _);

	internal static bool PaintObservationCompatible => _paintHook == null ||
		_paintDetours.FirstDetour == null && _paintDetours.ILHooks.Count() == 1;

	private bool TargetIsBound(GraphicsDevice graphics)
	{
		if (graphics != _target.GraphicsDevice)
			return false;
		int count = graphics.GetRenderTargetsNoAllocEXT(null);
		if (count == 0)
			return false;
		var bindings = count < CacheBindings.Length ? CacheBindings[count] : graphics.GetRenderTargets();
		if (count < CacheBindings.Length)
			graphics.GetRenderTargetsNoAllocEXT(bindings);
		bool bound = false;
		foreach (RenderTargetBinding binding in bindings)
			bound |= binding.RenderTarget == _target;
		Array.Clear(bindings);
		if (bound && (count != 1 || graphics.Viewport.Bounds != _target.Bounds))
			_rejected = true;
		return bound && !_rejected;
	}

	internal void Complete(RenderTarget2D stock, GraphicsDevice graphics)
	{
		try {
			if (stock == null || stock != _target || _rejected || !_drawComplete || (_tiles.Count == 0 && _sprites.Count == 0) ||
				EntitySystem.SharedSpritePixelFilter is not { } shader || graphics.GetRenderTargetsNoAllocEXT(null) != 0)
				return;
			bool sameTarget = _mask is { IsDisposed: false } && _mask.GraphicsDevice == graphics &&
				_mask.Width == stock.Width && _mask.Height == stock.Height;
			// Stock cache color may change every refresh while the sampled texture and alpha stay identical.
			if (sameTarget && !_mutableSource && PaintObservationCompatible && stock == _bakedStock &&
				CollectionsMarshal.AsSpan(_tiles).SequenceEqual(CollectionsMarshal.AsSpan(_bakedTiles)) &&
				CollectionsMarshal.AsSpan(_sprites).SequenceEqual(CollectionsMarshal.AsSpan(_bakedSprites))) {
				_stock = stock;
				ReuseCount++;
				return;
			}
			if (!sameTarget) {
				_mask?.Dispose();
				_mask = new RenderTarget2D(graphics, stock.Width, stock.Height, false, SurfaceFormat.Color, DepthFormat.None);
			}
			graphics.SetRenderTarget(_mask);
			try {
				graphics.Clear(Color.Transparent);
				Replay(shader, graphics.Viewport);
			}
			finally { graphics.SetRenderTarget(null); }
			if (_mutableSource) {
				_bakedStock = null;
				_bakedTiles.Clear();
				_bakedSprites.Clear();
			}
			else {
				_bakedStock = stock;
				(_tiles, _bakedTiles) = (_bakedTiles, _tiles);
				(_sprites, _bakedSprites) = (_bakedSprites, _sprites);
			}
			_stock = stock;
			ReplayCount++;
		}
		catch (Exception error) {
			_failed = true;
			mod.Logger.Warn($"Lite could not build the Terraria {layer} coverage cache.", error);
		}
		finally {
			_target = null;
			_tiles.Clear();
			_sprites.Clear();
		}
	}

	internal Texture2D Find(Texture2D stock, Vector2 origin) =>
		stock != null && stock == _stock && origin == _origin && _mask is { IsDisposed: false } && _mask.GraphicsDevice == stock.GraphicsDevice
		&& _mask.Width == stock.Width && _mask.Height == stock.Height ? _mask : null;

	private void Replay(Effect shader, Viewport viewport)
	{
		var previous = shader.CurrentTechnique;
		var handles = SpritePixelFilter.GetHandles(shader);
		var matrix = handles.Matrix;
		Matrix previousMatrix = matrix.GetValueMatrix();
		try {
			shader.CurrentTechnique = handles.Coverage;
			SpritePixelFilter.SetTransform(shader, Matrix.Identity, viewport);
			if (_tiles.Count != 0)
				DrawTiles(shader);
			if (_sprites.Count != 0)
				DrawSprites(shader);
		}
		finally {
			shader.CurrentTechnique = previous;
			matrix.SetValue(previousMatrix);
		}
	}

	private void DrawTiles(Effect shader)
	{
		TileBatch batch = Main.tileBatch;
		batch.Begin(SpriteSortMode.Deferred, SpriteParticleCoverage.MaskBlend, SamplerState.LinearClamp,
			DepthStencilState.None, RasterizerState.CullCounterClockwise, null, Matrix.Identity);
		try {
			shader.CurrentTechnique.Passes[0].Apply();
			foreach (TileDraw tile in _tiles)
				QueueTile(batch, tile.Texture, tile.Destination, tile.Source, AlphaColors(tile.AlphaCorners),
					tile.Rotation, tile.Origin, tile.Effects, 0f);
		}
		finally { batch.End(); }
	}

	private void DrawSprites(Effect shader)
	{
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, SpriteParticleCoverage.MaskBlend, SamplerState.LinearClamp,
			DepthStencilState.None, RasterizerState.CullCounterClockwise, shader, Matrix.Identity);
		try {
			foreach (SpriteDraw sprite in _sprites)
				QueueSprite(batch, sprite.Texture, sprite.SourceX, sprite.SourceY, sprite.SourceW, sprite.SourceH,
					sprite.X, sprite.Y, sprite.Width, sprite.Height, sprite.Color, sprite.OriginX, sprite.OriginY,
					sprite.Sin, sprite.Cos, 0f, sprite.Effects);
		}
		finally { batch.End(); }
	}

	private static Color Alpha(Color color) => new(0, 0, 0, (int)color.A);

	private static VertexColors AlphaColors(uint packed) => new() {
		TopLeftColor = new Color(0, 0, 0, (int)(byte)packed),
		TopRightColor = new Color(0, 0, 0, (int)(byte)(packed >> 8)),
		BottomLeftColor = new Color(0, 0, 0, (int)(byte)(packed >> 16)),
		BottomRightColor = new Color(0, 0, 0, (int)(byte)(packed >> 24)),
	};

	[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PushSprite")]
	private static extern void QueueSprite(SpriteBatch batch, Texture2D texture, float sourceX, float sourceY, float sourceW,
		float sourceH, float x, float y, float width, float height, Color color, float originX, float originY,
		float sin, float cos, float depth, byte effects);
	[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InternalDraw")]
	private static extern void QueueTile(TileBatch batch, Texture2D texture, Vector4 destination, Rectangle? source,
		VertexColors colors, float rotation, Vector2 origin, SpriteEffects effects, float depth);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spriteBatch")]
	private static extern ref SpriteBatch TileSpriteBatch(TileBatch batch);
}
