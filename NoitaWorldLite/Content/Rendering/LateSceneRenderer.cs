using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>One RGBA target for the filtered scene and its late sprite particles, before the host post-draw event.</summary>
internal static class LateSceneRenderer
{
	private static readonly BlendState Normal = new() {
		ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.InverseSourceAlpha,
		AlphaSourceBlend = Blend.SourceAlpha, AlphaDestinationBlend = Blend.InverseSourceAlpha
	};
	private static readonly BlendState Additive = new() {
		ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
		AlphaSourceBlend = Blend.SourceAlpha, AlphaDestinationBlend = Blend.One
	};
	private static readonly BlendState FinalCopy = new() {
		ColorSourceBlend = Blend.SourceAlpha, ColorDestinationBlend = Blend.InverseSourceAlpha,
		AlphaSourceBlend = Blend.SourceAlpha, AlphaDestinationBlend = Blend.InverseSourceAlpha
	};
	private static readonly List<LateSpriteResources.Resource> Sprites = new();
	private static readonly HashSet<string> Warnings = new(StringComparer.Ordinal);
	private static Mod _mod;
	private static RenderTarget2D _late, _final;
	private static bool _anchors, _active, _pending, _consumed, _appended;
	private static ulong _serial;
	private static LateSpriteResources Local => EntitySystem.DrawWorld?.LateSprites;
	private static Effects Remote => Main.netMode == NetmodeID.MultiplayerClient ? CosmeticReplica.ClientEffects : null;
	internal static bool RequestsCapture => _active && _anchors && EntitySystem.HasAfterSceneStage &&
		(Local?.HasDrawable == true || Remote?.HasAfterScene == true || LateSpriteClient.HasAfterScene);

	internal static void Install(Mod mod)
	{
		_mod = mod;
		Warnings.Clear();
		try {
			IL_FilterManager.EndCapture += Insert;
			if (!_anchors) IL_FilterManager.EndCapture -= Insert;
		}
		catch (Exception error) {
			_anchors = false;
			try { IL_FilterManager.EndCapture -= Insert; }
			catch (Exception cleanup) { Warn("Lite could not remove its unavailable late-scene hook.", cleanup); }
			Warn("Lite could not install its late-scene hook. Late particles use the visible world fallback.", error);
		}
		Main.OnRenderTargetsReleased += Release;
	}

	internal static void Uninstall()
	{
		IL_FilterManager.EndCapture -= Insert;
		Main.OnRenderTargetsReleased -= Release;
		_anchors = _active = _pending = _consumed = false;
		Sprites.Clear();
		Warnings.Clear();
		Main.QueueMainThreadAction(Release);
		_mod = null;
	}

	private static bool Calls(Instruction i, string type, string name) =>
		i?.Operand is MethodReference m && m.DeclaringType?.FullName == type && m.Name == name;

	private static void Insert(ILContext il)
	{
		_anchors = false;
		var targets = new List<Instruction>();
		var events = new List<Instruction>();
		foreach (Instruction i in il.Body.Instructions) {
			if (i.OpCode == OpCodes.Ldarg_1 && Calls(i.Next, typeof(GraphicsDevice).FullName, "SetRenderTarget"))
				targets.Add(i);
			if (i.OpCode == OpCodes.Ldarg_0 && i.Next?.Operand is FieldReference { Name: "OnPostDraw" } field &&
				field.DeclaringType?.FullName == typeof(FilterManager).FullName && i.Next.Next?.OpCode.FlowControl == FlowControl.Cond_Branch)
				events.Add(i);
		}
		// MonoMod clones instance methods into static methods with an explicit first self parameter.
		// Resolve the value by type so the operand belongs to this actual ILContext definition.
		var clear = il.Method.Parameters.Where(p => p.ParameterType.FullName == typeof(Color).FullName).ToArray();
		if (targets.Count != 1 || events.Count != 1 || clear.Length != 1 || targets[0].Offset >= events[0].Offset) {
			Warn("Lite could not locate both late-scene boundaries. Late particles use the visible world fallback.");
			return;
		}
		// Both sites are checked before either is installed. The original argument and event remain intact.
		new ILCursor(il).Goto(events[0], MoveType.Before)
			.Emit(OpCodes.Ldarg_0).Emit(OpCodes.Ldarg_1).Emit(OpCodes.Ldarg, clear[0])
			.EmitDelegate<Action<FilterManager, RenderTarget2D, Color>>(FinishCapture);
		new ILCursor(il).Goto(targets[0], MoveType.After)
			.Emit(OpCodes.Ldarg_0).Emit(OpCodes.Ldarg_2).Emit(OpCodes.Ldarg_3)
			.EmitDelegate<Func<RenderTarget2D, FilterManager, RenderTarget2D, RenderTarget2D, RenderTarget2D>>(SelectTarget);
		_anchors = true;
	}

	internal static void BeginDraw()
	{
		LateSpriteClient.BeginDraw();
		_serial = ScenePostEffects.DrawSerial;
		_active = NoitaRuntime.Available && !Main.gameMenu && !Main.mapFullscreen;
		_pending = _consumed = _appended = false;
		_final = null;
		Sprites.Clear();
	}

	internal static void EndDraw()
	{
		try {
			// An interrupted host filter must not leave our private target bound for subsequent UI draws.
			if (_pending && Main.instance?.GraphicsDevice is { } graphics && IsBound(graphics, _late)) {
				try { Main.spriteBatch.End(); }
				catch (InvalidOperationException) {
					// The host can be interrupted before Begin. End resets its open flag before flushing.
				}
				finally {
					try { graphics.SetRenderTarget(_final); }
					finally { for (int i = 0; i < 8; i++) graphics.Textures[i] = null; }
				}
			}
		}
		catch (Exception error) { Warn("Lite could not restore its interrupted late-scene target.", error); }
		finally {
			LateSpriteClient.EndDraw();
			_active = _pending = _consumed = false;
			_final = null;
			Sprites.Clear();
		}
	}

	private static void Collect()
	{
		Sprites.Clear();
		Local?.Collect(Sprites);
		Remote?.CollectAfterScene(Sprites);
		LateSpriteClient.Collect(Sprites);
	}

	private static RenderTarget2D SelectTarget(RenderTarget2D final, FilterManager manager, RenderTarget2D source, RenderTarget2D swap)
	{
		if (!_active || !_anchors || _consumed || _pending || manager != Filters.Scene ||
			_serial != ScenePostEffects.DrawSerial || !EntitySystem.HasAfterSceneStage)
			return final;
		Collect();
		if (Sprites.Count == 0) return final;
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		int width = final?.Width ?? graphics.PresentationParameters.BackBufferWidth;
		int height = final?.Height ?? graphics.PresentationParameters.BackBufferHeight;
		SurfaceFormat format = final?.Format ?? graphics.PresentationParameters.BackBufferFormat;
		try {
			if (_late == null || _late.IsDisposed || _late.Width != width || _late.Height != height || _late.Format != format) {
				_late?.Dispose();
				_late = new RenderTarget2D(graphics, width, height, false, format, DepthFormat.None);
			}
			if (_late == source || _late == swap || _late == final) return final;
			_final = final;
			_pending = true;
			return _late;
		}
		catch (Exception error) {
			Warn("Lite could not allocate its late-scene target. Late particles use the visible world fallback.", error);
			return final;
		}
	}

	private static readonly RenderTargetBinding[] SingleBinding = new RenderTargetBinding[1];

	private static bool IsBound(GraphicsDevice graphics, RenderTarget2D target)
	{
		if (graphics.GetRenderTargetsNoAllocEXT(null) != 1)
			return false;
		graphics.GetRenderTargetsNoAllocEXT(SingleBinding);
		bool match = SingleBinding[0].RenderTarget == target;
		SingleBinding[0] = default;
		return match;
	}

	private static void FinishCapture(FilterManager manager, RenderTarget2D final, Color clear)
	{
		if (!_pending || _consumed || manager != Filters.Scene || _serial != ScenePostEffects.DrawSerial) return;
		bool copied = false;
		GraphicsDevice graphics = Main.instance.GraphicsDevice;
		try { FinishCore(graphics, final, clear, ref copied); }
		catch (Exception error) { Warn("Lite could not restore its late-scene render state.", error); }
		finally {
			_pending = false;
			_consumed = copied && _appended;
			// This helper never bypasses the host's natural OnPostDraw invocation, even during recovery.
			try { BindFinal(graphics, final); }
			catch (Exception error) { Warn("Lite could not restore the host final target.", error); }
			try { for (int i = 0; i < 8; i++) graphics.Textures[i] = null; }
			catch (Exception error) { Warn("Lite could not clear its host texture bindings.", error); }
		}
	}

	private static void FinishCore(GraphicsDevice graphics, RenderTarget2D final, Color clear, ref bool copied)
	{
		bool canAppend = _appended = IsBound(graphics, _late);
		if (!canAppend) {
			// Another target does not prove that our current texture contains a completed host scene.
			Warn("Lite's late-scene target changed before its post-draw boundary. Using the visible fallback.");
			return;
		}
		BlendState blend = graphics.BlendState;
		DepthStencilState depth = graphics.DepthStencilState;
		RasterizerState rasterizer = graphics.RasterizerState;
		SamplerState sampler = graphics.SamplerStates[0];
		Viewport viewport = graphics.Viewport;
		Rectangle scissor = graphics.ScissorRectangle;
		try {
			try { if (canAppend) DrawSprites(); }
			catch (Exception error) {
				// A completed run may already contain additive pixels. Preserve it rather than replaying the queue.
				Warn("Lite could not finish its late sprite batch.", error);
			}
			copied = WriteFinal(graphics, final, clear);
		}
		finally {
			graphics.BlendState = blend;
			graphics.DepthStencilState = depth;
			graphics.RasterizerState = rasterizer;
			graphics.SamplerStates[0] = sampler;
			graphics.Viewport = viewport;
			graphics.ScissorRectangle = scissor;
		}
	}

	private static void BindFinal(GraphicsDevice graphics, RenderTarget2D final)
	{
		int count = graphics.GetRenderTargetsNoAllocEXT(null);
		bool bound;
		if (final == null)
			bound = count == 0;
		else if (count == 1) {
			graphics.GetRenderTargetsNoAllocEXT(SingleBinding);
			bound = SingleBinding[0].RenderTarget == final;
			SingleBinding[0] = default;
		}
		else
			bound = false;
		// Rebinding a successfully written discard final target would erase this frame's output.
		if (!bound) graphics.SetRenderTarget(final);
	}

	private static bool WriteFinal(GraphicsDevice graphics, RenderTarget2D final, Color clear)
	{
		// Only the completed current-generation late texture is read. It is never rebound to append or retry.
		for (int attempt = 0; attempt < 3; attempt++) {
			try {
				BindFinal(graphics, final);
				graphics.Clear(clear);
				bool native = attempt < 2;
				Copy(graphics, native ? FinalCopy : BlendState.Opaque);
				return true;
			}
			catch (Exception error) {
				Warn("Lite could not copy its late scene. Retrying this frame's target before the host post-draw event.", error);
			}
		}
		return false;
	}

	private static void Copy(GraphicsDevice graphics, BlendState blend)
	{
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, blend, SamplerState.PointClamp,
			DepthStencilState.None, RasterizerState.CullNone);
		try { batch.Draw(_late, new Rectangle(0, 0, graphics.Viewport.Width, graphics.Viewport.Height), Color.White); }
		finally { batch.End(); }
	}

	private static void DrawSprites()
	{
		SpriteBatch batch = Main.spriteBatch;
		Effect shader = EntitySystem.SharedSpritePixelFilter is { IsDisposed: false } effect ? effect : null;
		if (shader == null) Warn("Lite late particles use point sampling because sprite filtering is unavailable.");
		Matrix transform = Main.GameViewMatrix.TransformationMatrix;
		if (shader != null) SpritePixelFilter.SetTransform(shader, transform, batch.GraphicsDevice.Viewport);
		bool begun = false, additive = false;
		try {
			foreach (LateSpriteResources.Resource sprite in Sprites) {
				if (!begun || sprite.Additive != additive) {
					if (begun) { batch.End(); begun = false; }
					additive = sprite.Additive;
					batch.Begin(SpriteSortMode.Deferred, additive ? Additive : Normal, SamplerState.PointClamp,
						DepthStencilState.None, Main.Rasterizer, shader, transform);
					begun = true;
				}
				if (sprite.Managed is { } managed)
					managed.Draw(ScreenTarget.For(batch, shader != null, additive: additive, recordBodyOccluder: false));
				else if (sprite.Component is { } component)
					component.Draw(ScreenTarget.For(batch, shader != null, additive: additive, recordBodyOccluder: false), 1f);
				else
					Effects.DrawAfterSceneSprite(batch, sprite.Particle, shader != null);
			}
		}
		finally { if (begun) batch.End(); }
	}

	internal static void DrawFallback()
	{
		if (!_active || _consumed || _pending || _serial != ScenePostEffects.DrawSerial) return;
		Collect();
		if (Sprites.Count == 0) return;
		// Direct-screen/Retro has no current scene texture for the whole-target alpha copy.
		try { DrawSprites(); }
		catch (Exception error) { Warn("Lite could not draw its late particle fallback.", error); }
		finally { _consumed = true; }
	}

	private static void Release()
	{
		_late?.Dispose();
		_late = null;
	}

	private static void Warn(string message, Exception error = null)
	{
		if (!Warnings.Add(message)) return;
		_mod?.Logger.Warn(message, error);
	}
}
