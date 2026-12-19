using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

public sealed partial class ScenePostEffects
{
	private RenderTarget2D _gasOwners;
	private bool _gasOwnersReady, _gasOwnersUnavailable;
	// A zero gas code is transparent so the liquid owner already in the blue channel survives.
	private static readonly BlendState GasBlue = new() {
		ColorWriteChannels = ColorWriteChannels.Blue,
		ColorDestinationBlend = Blend.InverseSourceAlpha,
	};
	private static readonly BlendState GasErase = new() {
		ColorWriteChannels = ColorWriteChannels.Green | ColorWriteChannels.Alpha,
		ColorSourceBlend = Blend.Zero, ColorDestinationBlend = Blend.InverseSourceAlpha,
		AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.InverseSourceAlpha,
	};
	internal static bool CapturesGasOwners => _capturing && ModContent.GetInstance<ScenePostEffects>()._gasOwnersReady;

	private int MaskAtlasRows(int width, int height, bool gas = false) => gas ||
		_frontMaskAtlas is { IsDisposed: false } atlas && atlas.Width == checked(width * 2) && atlas.Height == checked(height * 3) ? 3 : 2;

	private void PrepareGasOwnerTargets(GraphicsDevice graphics)
	{
		_gasOwnersReady = false;
		if (_gasOwnersUnavailable || !_tilesDrawn || _tileSource is not { IsDisposed: false } || !MatterRenderer.HasGasSources) return;
		try {
			int width = _foreground.Width, height = _foreground.Height;
			var previous = _frontMaskAtlas;
			EnsureTarget(graphics, ref _gasOwners, width, height);
			EnsureTarget(graphics, ref _frontMaskAtlas, checked(width * 2), checked(height * 3));
			LastSceneMaskAllocated |= previous != _frontMaskAtlas;
			_gasOwnersReady = true;
		}
		catch (Exception error) {
			_gasOwnersUnavailable = true;
			Mod.Logger.Warn("Lite could not prepare gas surface replacement. Using ordinary host surfaces.", error);
		}
	}

	private void ResetGasOwners()
	{
		_gasOwners?.Dispose(); _gasOwners = null;
		_gasOwnersReady = _gasOwnersUnavailable = false;
	}

	private void DrawGasOwnerAlbedo(GraphicsDevice graphics, int width, int height, Matrix worldToScreen)
	{
		graphics.SetRenderTarget(_gasOwners);
		graphics.Clear(Color.Transparent);
		graphics.Viewport = new Viewport(0, 0, width, height);
		graphics.ScissorRectangle = new Rectangle(0, 0, width, height);
		SpriteBatch batch = Main.spriteBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
			DepthStencilState.None, RasterizerState.CullNone, null, worldToScreen);
		try { ModContent.GetInstance<MatterRenderer>().DrawGasOwners(batch); }
		finally { batch.End(); }
	}

	private void EraseGasOwnerCoverage(GraphicsDevice graphics, Matrix transform, int width, int height, bool skin)
	{
		_composition.CurrentTechnique = _comp.GasCoverageErase;
		_comp.GasSkinBoundary.SetValue(skin);
		_comp.TileCaptureUv.SetValue(_tileUv);
		graphics.Textures[1] = _tileSource;
		graphics.Textures[2] = _gasOwners;
		graphics.SamplerStates[1] = graphics.SamplerStates[2] = SamplerState.PointClamp;
		try { MatterRenderer.DrawGasCoverage(Main.spriteBatch, _composition, GasErase, transform, width, height); }
		finally { graphics.Textures[1] = graphics.Textures[2] = null; }
	}

	private void PackGasOwners(GraphicsDevice graphics, int width, int height, Matrix transform)
	{
		SpriteBatch batch = Main.spriteBatch;
		graphics.Viewport = new Viewport(0, 0, width, height);
		graphics.ScissorRectangle = new Rectangle(0, 0, width, height);
		batch.Begin(SpriteSortMode.Deferred, GasBlue, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, null, transform);
		try { MatterRenderer.DrawGasInputs(batch, source: false); }
		finally { batch.End(); }
		graphics.Viewport = new Viewport(0, height * 2, width, height);
		graphics.ScissorRectangle = new Rectangle(0, height * 2, width, height);
		batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, null, transform);
		try { MatterRenderer.DrawGasInputs(batch, source: true); }
		finally { batch.End(); }
		graphics.Viewport = new Viewport(width, height * 2, width, height);
		graphics.ScissorRectangle = new Rectangle(width, height * 2, width, height);
		batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
		try { batch.Draw(_gasOwners, Vector2.Zero, Color.White); }
		finally { batch.End(); }
		graphics.Viewport = new Viewport(0, 0, width, height);
		graphics.ScissorRectangle = new Rectangle(0, 0, width, height);
	}
}
