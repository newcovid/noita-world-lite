using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Diagnostics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

internal sealed class HostForegroundCoverage : IDisposable
{
	internal enum Kind { Rain, Gore, Dust, MatterFlight }

	private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
	internal static readonly MethodInfo ScalarDraw = typeof(SpriteBatch).GetMethod(nameof(SpriteBatch.Draw),
		[typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2),
			typeof(float), typeof(SpriteEffects), typeof(float)]);
	private static readonly MethodInfo VectorDraw = typeof(SpriteBatch).GetMethod(nameof(SpriteBatch.Draw),
		[typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2),
			typeof(Vector2), typeof(SpriteEffects), typeof(float)]);
	private static readonly MethodInfo PlainDraw = typeof(SpriteBatch).GetMethod(nameof(SpriteBatch.Draw),
		[typeof(Texture2D), typeof(Vector2), typeof(Color)]);
	private static readonly RenderTargetBinding[] BoundTarget = new RenderTargetBinding[1];
	private static bool _batchLayoutAvailable;
	private static MethodDetourInfo _scalarDetours, _vectorDetours, _plainDetours;
	private static bool _drawCompatible;
	private readonly ILHook _gore, _behindGore;

	private delegate void GoreDraw(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth, Gore gore);

	internal HostForegroundCoverage(Mod mod)
	{
		_batchLayoutAvailable = ScalarDraw != null && VectorDraw != null && HasBatchLayout();
		if (!_batchLayoutAvailable) {
			mod.Logger.Warn("Lite host sprite coverage could not identify the FNA batch layout.");
			return;
		}
		_scalarDetours = DetourManager.GetDetourInfo(ScalarDraw);
		_vectorDetours = DetourManager.GetDetourInfo(VectorDraw);
		if (PlainDraw != null)
			_plainDetours = DetourManager.GetDetourInfo(PlainDraw);
		_gore = HookGore(mod, "DrawGore");
		_behindGore = HookGore(mod, "DrawGoreBehind");
	}

	public void Dispose()
	{
		_gore?.Dispose();
		_behindGore?.Dispose();
		_batchLayoutAvailable = _drawCompatible = false;
		_scalarDetours = _vectorDetours = _plainDetours = null;
	}

	private static bool CompatibleDraws() => _batchLayoutAvailable && HostCacheCoverage.AcceptsScalarDraw(_scalarDetours) && !_vectorDetours.IsDetoured;
	internal static bool CompatibleCacheDraws() => CompatibleDraws() && _plainDetours is { IsDetoured: false };
	internal static void BeginFrame() => _drawCompatible = CompatibleDraws();

	private static ILHook HookGore(Mod mod, string name)
	{
		try {
			if (typeof(Main).GetMethod(name, Instance) is { } method)
				return new ILHook(method, il => CaptureGore(il, mod, name));
			mod.Logger.Warn($"Lite host sprite coverage could not find Terraria.Main.{name}.");
		}
		catch (Exception error) {
			mod.Logger.Warn($"Lite host sprite coverage could not observe Terraria.Main.{name}.", error);
		}
		return null;
	}

	private static void CaptureGore(ILContext il, Mod mod, string name)
	{
		var instructions = il.Body.Instructions;
		string signature = il.Method.Module.ImportReference(ScalarDraw).FullName;
		var draws = instructions.Where(op => op.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Draw)) ||
			op.MatchCall<SpriteBatch>(nameof(SpriteBatch.Draw))).ToArray();
		var colors = instructions.Where(op => op.MatchCallvirt<Gore>(nameof(Gore.GetAlpha)) ||
			op.MatchCall<Gore>(nameof(Gore.GetAlpha))).ToArray();
		if (draws.Length != 2 || colors.Length != draws.Length ||
			draws.Any(op => op.Operand is not MethodReference draw || draw.FullName != signature) ||
			!(instructions.IndexOf(colors[0]) < instructions.IndexOf(draws[0]) &&
			instructions.IndexOf(draws[0]) < instructions.IndexOf(colors[1]) &&
			instructions.IndexOf(colors[1]) < instructions.IndexOf(draws[1]))) {
			mod.Logger.Warn($"Lite host sprite coverage could not identify the stock submissions in Terraria.Main.{name}.");
			return;
		}

		var receiver = new VariableDefinition(il.Method.Module.ImportReference(typeof(Gore)));
		var light = new VariableDefinition(il.Method.Module.ImportReference(typeof(Color)));
		il.Body.Variables.Add(receiver);
		il.Body.Variables.Add(light);
		var cursor = new ILCursor(il);
		for (int i = 0; i < draws.Length; i++) {
			cursor.Goto(colors[i]);
			cursor.Emit(OpCodes.Stloc, light);
			cursor.Emit(OpCodes.Dup);
			cursor.Emit(OpCodes.Stloc, receiver);
			cursor.Emit(OpCodes.Ldloc, light);
			cursor.Goto(draws[i]);
			cursor.Emit(OpCodes.Ldloc, receiver);
			cursor.Remove();
			cursor.EmitDelegate<GoreDraw>(DrawGore);
		}
	}

	private static void DrawGore(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth, Gore gore)
	{
		batch.Draw(texture, position, source, color, rotation, origin, scale, effects, depth);
		if (gore.type > 0 && gore.type < GoreID.Count && ReferenceEquals(texture, TextureAssets.Gore[gore.type].Value))
			Record(Kind.Gore, batch, texture, position, source, color, rotation, origin, new Vector2(scale), effects);
	}

	internal static void Record(Kind kind, SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source,
		Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects)
	{
		if (RuntimeTestHooks.SkipHostSpriteCoverage || color.A == 0 || !ScenePostEffects.CapturesForegroundCoverage ||
			!TryGetWorldBatch(batch, out Matrix transform, out RasterizerState rasterizer, out SamplerState sampler))
			return;
		var mask = new Color(0, 0, 0, (int)color.A);
		ScenePostEffects.RecordHostSpriteCoverage(kind,
			new(texture, source ?? texture.Bounds, position, rotation, origin, scale, effects, 0f, mask),
			transform, rasterizer, sampler, batch.GraphicsDevice);
	}

	internal static bool TryGetWorldBatch(SpriteBatch batch, out Matrix transform, out RasterizerState rasterizer, out SamplerState sampler)
	{
		transform = default;
		rasterizer = null;
		sampler = null;
		if (!_drawCompatible || batch != Main.spriteBatch || !Begun(batch) || Sort(batch) != SpriteSortMode.Deferred ||
			!ReferenceEquals(Blend(batch), BlendState.AlphaBlend) || !ReferenceEquals(Depth(batch), DepthStencilState.None) || Shader(batch) != null)
			return false;
		sampler = Sampler(batch);
		rasterizer = Rasterizer(batch);
		transform = Transform(batch);
		return (sampler == SamplerState.PointClamp || sampler == SamplerState.LinearClamp) &&
			(rasterizer == Main.Rasterizer || rasterizer == RasterizerState.CullNone) && transform == Main.Transform;
	}

	internal static bool IsDefaultCacheBatch(SpriteBatch batch) => _batchLayoutAvailable &&
		Sort(batch) == SpriteSortMode.Deferred && Blend(batch) == BlendState.AlphaBlend &&
		Depth(batch) == DepthStencilState.None && Shader(batch) == null && Sampler(batch) == SamplerState.LinearClamp &&
		Rasterizer(batch) == RasterizerState.CullCounterClockwise && Transform(batch) == Matrix.Identity;

	internal static bool HasTarget(GraphicsDevice graphics, RenderTarget2D target)
	{
		if (target == null || graphics.Viewport.Bounds != target.Bounds || graphics.GetRenderTargetsNoAllocEXT(null) != 1)
			return false;
		graphics.GetRenderTargetsNoAllocEXT(BoundTarget);
		bool matches = BoundTarget[0].RenderTarget == target;
		BoundTarget[0] = default;
		return matches;
	}

	private static bool HasBatchLayout() =>
		Field<SpriteBatch, bool>("beginCalled") && Field<SpriteBatch, SpriteSortMode>("sortMode") &&
		Field<SpriteBatch, BlendState>("blendState") && Field<SpriteBatch, DepthStencilState>("depthStencilState") &&
		Field<SpriteBatch, SamplerState>("samplerState") && Field<SpriteBatch, RasterizerState>("rasterizerState") &&
		Field<SpriteBatch, Matrix>("transformMatrix") && Field<SpriteBatch, Effect>("customEffect");

	private static bool Field<TOwner, TValue>(string name) => typeof(TOwner).GetField(name, Instance)?.FieldType == typeof(TValue);

	// FNA installs deferred states at End, so the device still has the previous batch's states here.
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "beginCalled")]
	private static extern ref bool Begun(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "sortMode")]
	private static extern ref SpriteSortMode Sort(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "blendState")]
	private static extern ref BlendState Blend(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "depthStencilState")]
	private static extern ref DepthStencilState Depth(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "samplerState")]
	private static extern ref SamplerState Sampler(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "rasterizerState")]
	private static extern ref RasterizerState Rasterizer(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "transformMatrix")]
	private static extern ref Matrix Transform(SpriteBatch batch);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "customEffect")]
	private static extern ref Effect Shader(SpriteBatch batch);
}
