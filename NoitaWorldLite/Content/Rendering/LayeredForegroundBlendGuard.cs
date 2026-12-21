using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Core.Rendering;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>
/// Preserves transparent foreground layer alpha when host or third-party draws bind additive or
/// straight-alpha blend states onto Lite's layered foreground render targets, without mutating
/// <see cref="GraphicsDevice.BlendState"/> or affecting private offscreen targets.
/// </summary>
internal static class LayeredForegroundBlendGuard
{
	private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
	private const BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public;
	private const int MaxCustomCacheEntries = 64;

	private static readonly BlendState LayeredAdditive = new() {
		Name = ModIdentity.ModName + ".LayeredAdditive",
		ColorBlendFunction = BlendFunction.Add,
		ColorSourceBlend = Blend.SourceAlpha,
		ColorDestinationBlend = Blend.One,
		AlphaBlendFunction = BlendFunction.Add,
		AlphaSourceBlend = Blend.Zero,
		AlphaDestinationBlend = Blend.One,
		ColorWriteChannels = ColorWriteChannels.All,
		ColorWriteChannels1 = ColorWriteChannels.All,
		ColorWriteChannels2 = ColorWriteChannels.All,
		ColorWriteChannels3 = ColorWriteChannels.All,
		BlendFactor = Color.White,
		MultiSampleMask = -1,
	};

	private static readonly BlendState LayeredNonPremultiplied = new() {
		Name = ModIdentity.ModName + ".LayeredNonPremultiplied",
		ColorBlendFunction = BlendFunction.Add,
		ColorSourceBlend = Blend.SourceAlpha,
		ColorDestinationBlend = Blend.InverseSourceAlpha,
		AlphaBlendFunction = BlendFunction.Add,
		AlphaSourceBlend = Blend.One,
		AlphaDestinationBlend = Blend.InverseSourceAlpha,
		ColorWriteChannels = ColorWriteChannels.All,
		ColorWriteChannels1 = ColorWriteChannels.All,
		ColorWriteChannels2 = ColorWriteChannels.All,
		ColorWriteChannels3 = ColorWriteChannels.All,
		BlendFactor = Color.White,
		MultiSampleMask = -1,
	};

	private readonly record struct CustomBlendKey(
		BlendFunction ColorFunc,
		Blend ColorSrc,
		Blend ColorDst,
		BlendFunction AlphaFunc,
		Blend AlphaSrc,
		Blend AlphaDst,
		ColorWriteChannels Ch0,
		ColorWriteChannels Ch1,
		ColorWriteChannels Ch2,
		ColorWriteChannels Ch3,
		uint BlendFactorPacked,
		int MultiSampleMask);

	private static readonly MethodInfo ResolveBlendMethod = typeof(LayeredForegroundBlendGuard).GetMethod(
		nameof(ResolveBlendState), BindingFlags.Static | BindingFlags.NonPublic);
	private static readonly Dictionary<CustomBlendKey, BlendState> CustomCache = new();
	private static readonly RenderTargetBinding[] SingleTargetBinding = new RenderTargetBinding[1];

	private static ILHook _applyStateHook;
	private static ILHook _drawIndexedHook;
	private static ILHook _drawPrimitivesHook;
	private static ILHook _spriteBatchDrawHook;
	private static bool _anchored;
	private static bool _active;
	private static RenderTarget2D _foreground, _afterWalls, _afterGridRear, _afterTiles, _afterMaterial;

	internal static bool Installed => _applyStateHook != null && _anchored;

	internal static void Install(Mod mod)
	{
		Uninstall();
		try {
			MethodInfo applyState = typeof(GraphicsDevice).GetMethod("ApplyState", PrivateInstance, null, Type.EmptyTypes, null);
			MethodInfo drawIndexed = typeof(GraphicsDevice).GetMethod(nameof(GraphicsDevice.DrawIndexedPrimitives), PublicInstance, null,
				[typeof(PrimitiveType), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int)], null);
			MethodInfo drawPrimitives = typeof(GraphicsDevice).GetMethod(nameof(GraphicsDevice.DrawPrimitives), PublicInstance, null,
				[typeof(PrimitiveType), typeof(int), typeof(int)], null);
			MethodInfo spriteBatchDraw = typeof(SpriteBatch).GetMethod("DrawPrimitives", PrivateInstance, null,
				[typeof(Texture), typeof(int), typeof(int)], null);
			if (applyState == null || drawIndexed == null || drawPrimitives == null || spriteBatchDraw == null || ResolveBlendMethod == null) {
				mod.Logger.Warn("Lite could not locate FNA draw-state hooks for layered foreground blend preservation.");
				return;
			}

			// Hook ApplyState FIRST so MonoMod marks it NoInlining before re-JITting pre-Load hot callers.
			_anchored = false;
			_applyStateHook = new ILHook(applyState, PatchApplyState);
			if (!_anchored) {
				Uninstall();
				mod.Logger.Warn("Lite could not verify FNA GraphicsDevice.ApplyState anchors for layered foreground blend preservation.");
				return;
			}

			// Pass-through IL hooks force pre-Load Tier-1/PGO bodies (menu SpriteBatch & GraphicsDevice draws)
			// to re-JIT against the now-NoInlining ApplyState and DrawIndexedPrimitives detours.
			_drawIndexedHook = new ILHook(drawIndexed, static _ => { });
			_drawPrimitivesHook = new ILHook(drawPrimitives, static _ => { });
			_spriteBatchDrawHook = new ILHook(spriteBatchDraw, static _ => { });
		}
		catch (Exception error) {
			Uninstall();
			mod.Logger.Warn("Lite could not install layered foreground blend preservation hooks.", error);
		}
	}

	internal static void Uninstall()
	{
		EndLayeredForeground();
		_spriteBatchDrawHook?.Dispose();
		_drawPrimitivesHook?.Dispose();
		_drawIndexedHook?.Dispose();
		_applyStateHook?.Dispose();
		_spriteBatchDrawHook = _drawPrimitivesHook = _drawIndexedHook = _applyStateHook = null;
		_anchored = false;
		// Do not dispose cached BlendStates here: GraphicsDevice.currentBlend may still reference one until the next draw,
		// and FNA BlendState holds no unmanaged resources.
		CustomCache.Clear();
	}

	internal static void BeginLayeredForeground(RenderTarget2D foreground)
	{
		_foreground = foreground;
		_afterWalls = _afterGridRear = _afterTiles = _afterMaterial = null;
		_active = foreground != null;
	}

	internal static void RegisterAfterWalls(RenderTarget2D target)
	{
		if (_active)
			_afterWalls = target;
	}

	internal static void RegisterAfterGridRear(RenderTarget2D target)
	{
		if (_active)
			_afterGridRear = target;
	}

	internal static void RegisterAfterTiles(RenderTarget2D target)
	{
		_afterTiles = _active ? target : null;
	}

	internal static void RegisterAfterMaterial(RenderTarget2D target)
	{
		if (_active)
			_afterMaterial = target;
	}

	internal static void EndLayeredForeground()
	{
		_active = false;
		_foreground = _afterWalls = _afterGridRear = _afterTiles = _afterMaterial = null;
	}

	private static void PatchApplyState(ILContext il)
	{
		_anchored = false;
		string deviceType = typeof(GraphicsDevice).FullName;
		string blendType = typeof(BlendState).FullName;
		var instructions = il.Body.Instructions;
		var nextBlendLoads = new List<Instruction>(3);
		Instruction currentBlendLoad = null;

		foreach (Instruction op in instructions) {
			if (op.OpCode == OpCodes.Ldfld && op.Operand is FieldReference field && field.DeclaringType?.FullName == deviceType) {
				if (field.Name == "nextBlend")
					nextBlendLoads.Add(op);
				else if (field.Name == "currentBlend" && currentBlendLoad == null)
					currentBlendLoad = op;
			}
		}

		if (currentBlendLoad == null || nextBlendLoads.Count != 3)
			return;
		if (instructions.IndexOf(currentBlendLoad) >= instructions.IndexOf(nextBlendLoads[0]))
			return;

		Instruction load0 = nextBlendLoads[0], load1 = nextBlendLoads[1], load2 = nextBlendLoads[2];
		if (load0.Previous?.OpCode != OpCodes.Ldarg_0 ||
			load1.Previous?.OpCode != OpCodes.Ldarg_0 ||
			load2.Previous?.OpCode != OpCodes.Ldarg_0)
			return;
		if (load0.Next?.OpCode.FlowControl != FlowControl.Cond_Branch)
			return;
		if (load1.Next?.OpCode != OpCodes.Ldflda ||
			load1.Next.Operand is not FieldReference stateField ||
			stateField.DeclaringType?.FullName != blendType || stateField.Name != "state")
			return;
		if (load1.Next.Next?.OpCode != OpCodes.Call ||
			load1.Next.Next.Operand is not MethodReference setBlend ||
			setBlend.Name != "FNA3D_SetBlendState")
			return;
		if (load2.Next?.OpCode != OpCodes.Stfld ||
			load2.Next.Operand is not FieldReference currentStore ||
			currentStore.DeclaringType?.FullName != deviceType || currentStore.Name != "currentBlend")
			return;

		var effective = new VariableDefinition(il.Method.Module.ImportReference(typeof(BlendState)));
		il.Body.Variables.Add(effective);
		il.Body.InitLocals = true;
		var nextBlendField = (FieldReference)load0.Operand;

		// Compute effective = ResolveBlendState(this, this.nextBlend) once at method entry without mutating nextBlend.
		var cursor = new ILCursor(il);
		cursor.Goto(instructions[0], MoveType.Before);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldfld, nextBlendField);
		cursor.Emit(OpCodes.Call, il.Method.Module.ImportReference(ResolveBlendMethod));
		cursor.Emit(OpCodes.Stloc, effective);

		// Replace each (ldarg.0, ldfld nextBlend) pair with (ldloc effective), keeping any label on ldarg.0 intact.
		foreach (Instruction load in nextBlendLoads) {
			Instruction receiver = load.Previous;
			receiver.OpCode = OpCodes.Ldloc;
			receiver.Operand = effective;
			cursor.Goto(load, MoveType.Before);
			cursor.Remove();
		}

		_anchored = true;
	}

	private static BlendState ResolveBlendState(GraphicsDevice graphics, BlendState requested)
	{
		if (!_active || requested == null)
			return requested;
		if ((requested.ColorWriteChannels & ColorWriteChannels.All) != ColorWriteChannels.All)
			return requested;

		BlendFunction colorFunc = requested.ColorBlendFunction;
		Blend colorSrc = requested.ColorSourceBlend;
		Blend colorDst = requested.ColorDestinationBlend;
		BlendFunction alphaFunc = requested.AlphaBlendFunction;
		Blend alphaSrc = requested.AlphaSourceBlend;
		Blend alphaDst = requested.AlphaDestinationBlend;

		// Fast-reject standard AlphaBlend / Opaque (no target query required).
		if (colorFunc == BlendFunction.Add && colorSrc == Blend.One &&
			(colorDst == Blend.InverseSourceAlpha || colorDst == Blend.Zero))
			return requested;

		// Fast-reject already-normalized additive/subtractive blends (including SpriteRenderer.* and FancyLighting-mutated Additive).
		if (colorDst == Blend.One && alphaFunc == BlendFunction.Add &&
			alphaSrc == Blend.Zero && alphaDst == Blend.One)
			return requested;

		LayeredBlendSpec spec = new(
			ToFunc(colorFunc), ToFactor(colorSrc), ToFactor(colorDst),
			ToFunc(alphaFunc), ToFactor(alphaSrc), ToFactor(alphaDst),
			ToChannels(requested.ColorWriteChannels));
		if (!LayeredForegroundBlendPolicy.TryNormalizeForTransparentLayer(spec, out LayeredBlendSpec normalized))
			return requested;

		// Only alter draws targeting Lite's own transparent layered foreground targets; leave private RTs (e.g. PixelationManager) untouched.
		if (!IsLayeredForegroundBound(graphics))
			return requested;

		bool defaultExtra =
			requested.ColorWriteChannels1 == ColorWriteChannels.All &&
			requested.ColorWriteChannels2 == ColorWriteChannels.All &&
			requested.ColorWriteChannels3 == ColorWriteChannels.All &&
			requested.BlendFactor == Color.White &&
			requested.MultiSampleMask == -1;
		if (defaultExtra) {
			if (normalized.ColorBlendFunction == LayeredBlendFunc.Add &&
				normalized.ColorSourceBlend == LayeredBlendFactor.SourceAlpha &&
				normalized.ColorDestinationBlend == LayeredBlendFactor.One &&
				normalized.AlphaBlendFunction == LayeredBlendFunc.Add &&
				normalized.AlphaSourceBlend == LayeredBlendFactor.Zero &&
				normalized.AlphaDestinationBlend == LayeredBlendFactor.One)
				return LayeredAdditive;
			if (normalized.ColorBlendFunction == LayeredBlendFunc.Add &&
				normalized.ColorSourceBlend == LayeredBlendFactor.SourceAlpha &&
				normalized.ColorDestinationBlend == LayeredBlendFactor.InverseSourceAlpha &&
				normalized.AlphaBlendFunction == LayeredBlendFunc.Add &&
				normalized.AlphaSourceBlend == LayeredBlendFactor.One &&
				normalized.AlphaDestinationBlend == LayeredBlendFactor.InverseSourceAlpha)
				return LayeredNonPremultiplied;
		}

		return GetOrCreateCustom(requested, normalized);
	}

	private static bool IsLayeredForegroundBound(GraphicsDevice graphics)
	{
		if (graphics.GetRenderTargetsNoAllocEXT(null) != 1)
			return false;
		graphics.GetRenderTargetsNoAllocEXT(SingleTargetBinding);
		var bound = SingleTargetBinding[0].RenderTarget;
		SingleTargetBinding[0] = default;
		return bound != null && (
			ReferenceEquals(bound, _afterMaterial) ||
			ReferenceEquals(bound, _afterTiles) ||
			ReferenceEquals(bound, _afterGridRear) ||
			ReferenceEquals(bound, _afterWalls) ||
			ReferenceEquals(bound, _foreground));
	}

	private static BlendState GetOrCreateCustom(BlendState requested, in LayeredBlendSpec normalized)
	{
		BlendFunction alphaFunc = FromFunc(normalized.AlphaBlendFunction, requested.AlphaBlendFunction);
		Blend alphaSrc = FromFactor(normalized.AlphaSourceBlend, requested.AlphaSourceBlend);
		Blend alphaDst = FromFactor(normalized.AlphaDestinationBlend, requested.AlphaDestinationBlend);
		var key = new CustomBlendKey(
			requested.ColorBlendFunction, requested.ColorSourceBlend, requested.ColorDestinationBlend,
			alphaFunc, alphaSrc, alphaDst,
			requested.ColorWriteChannels, requested.ColorWriteChannels1, requested.ColorWriteChannels2, requested.ColorWriteChannels3,
			requested.BlendFactor.PackedValue, requested.MultiSampleMask);
		if (CustomCache.TryGetValue(key, out BlendState cached))
			return cached;
		if (CustomCache.Count >= MaxCustomCacheEntries)
			CustomCache.Clear();
		var created = new BlendState {
			Name = ModIdentity.ModName + ".LayeredCustom",
			ColorBlendFunction = requested.ColorBlendFunction,
			ColorSourceBlend = requested.ColorSourceBlend,
			ColorDestinationBlend = requested.ColorDestinationBlend,
			AlphaBlendFunction = alphaFunc,
			AlphaSourceBlend = alphaSrc,
			AlphaDestinationBlend = alphaDst,
			ColorWriteChannels = requested.ColorWriteChannels,
			ColorWriteChannels1 = requested.ColorWriteChannels1,
			ColorWriteChannels2 = requested.ColorWriteChannels2,
			ColorWriteChannels3 = requested.ColorWriteChannels3,
			BlendFactor = requested.BlendFactor,
			MultiSampleMask = requested.MultiSampleMask,
		};
		CustomCache[key] = created;
		return created;
	}

	private static LayeredBlendFunc ToFunc(BlendFunction value) => value switch {
		BlendFunction.Add => LayeredBlendFunc.Add,
		BlendFunction.Subtract => LayeredBlendFunc.Subtract,
		BlendFunction.ReverseSubtract => LayeredBlendFunc.ReverseSubtract,
		BlendFunction.Min => LayeredBlendFunc.Min,
		BlendFunction.Max => LayeredBlendFunc.Max,
		_ => LayeredBlendFunc.Other,
	};

	private static BlendFunction FromFunc(LayeredBlendFunc value, BlendFunction fallback) => value switch {
		LayeredBlendFunc.Add => BlendFunction.Add,
		LayeredBlendFunc.Subtract => BlendFunction.Subtract,
		LayeredBlendFunc.ReverseSubtract => BlendFunction.ReverseSubtract,
		LayeredBlendFunc.Min => BlendFunction.Min,
		LayeredBlendFunc.Max => BlendFunction.Max,
		_ => fallback,
	};

	private static LayeredBlendFactor ToFactor(Blend value) => value switch {
		Blend.Zero => LayeredBlendFactor.Zero,
		Blend.One => LayeredBlendFactor.One,
		Blend.SourceColor => LayeredBlendFactor.SourceColor,
		Blend.InverseSourceColor => LayeredBlendFactor.InverseSourceColor,
		Blend.SourceAlpha => LayeredBlendFactor.SourceAlpha,
		Blend.InverseSourceAlpha => LayeredBlendFactor.InverseSourceAlpha,
		Blend.DestinationAlpha => LayeredBlendFactor.DestinationAlpha,
		Blend.InverseDestinationAlpha => LayeredBlendFactor.InverseDestinationAlpha,
		Blend.DestinationColor => LayeredBlendFactor.DestinationColor,
		Blend.InverseDestinationColor => LayeredBlendFactor.InverseDestinationColor,
		Blend.BlendFactor => LayeredBlendFactor.BlendFactor,
		Blend.InverseBlendFactor => LayeredBlendFactor.InverseBlendFactor,
		Blend.SourceAlphaSaturation => LayeredBlendFactor.SourceAlphaSaturation,
		_ => LayeredBlendFactor.Other,
	};

	private static Blend FromFactor(LayeredBlendFactor value, Blend fallback) => value switch {
		LayeredBlendFactor.Zero => Blend.Zero,
		LayeredBlendFactor.One => Blend.One,
		LayeredBlendFactor.SourceColor => Blend.SourceColor,
		LayeredBlendFactor.InverseSourceColor => Blend.InverseSourceColor,
		LayeredBlendFactor.SourceAlpha => Blend.SourceAlpha,
		LayeredBlendFactor.InverseSourceAlpha => Blend.InverseSourceAlpha,
		LayeredBlendFactor.DestinationAlpha => Blend.DestinationAlpha,
		LayeredBlendFactor.InverseDestinationAlpha => Blend.InverseDestinationAlpha,
		LayeredBlendFactor.DestinationColor => Blend.DestinationColor,
		LayeredBlendFactor.InverseDestinationColor => Blend.InverseDestinationColor,
		LayeredBlendFactor.BlendFactor => Blend.BlendFactor,
		LayeredBlendFactor.InverseBlendFactor => Blend.InverseBlendFactor,
		LayeredBlendFactor.SourceAlphaSaturation => Blend.SourceAlphaSaturation,
		_ => fallback,
	};

	private static LayeredWriteChannels ToChannels(ColorWriteChannels value)
	{
		LayeredWriteChannels result = LayeredWriteChannels.None;
		if ((value & ColorWriteChannels.Red) != 0) result |= LayeredWriteChannels.Red;
		if ((value & ColorWriteChannels.Green) != 0) result |= LayeredWriteChannels.Green;
		if ((value & ColorWriteChannels.Blue) != 0) result |= LayeredWriteChannels.Blue;
		if ((value & ColorWriteChannels.Alpha) != 0) result |= LayeredWriteChannels.Alpha;
		return result;
	}
}
