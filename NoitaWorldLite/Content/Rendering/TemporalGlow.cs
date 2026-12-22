using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Content.Runtime;

namespace NoitaWorld.Content.Rendering;

/// <summary>
/// Screen-aligned emission history at Noita pixel resolution. The previous image follows the camera in world space.
/// Each rendered frame diffuses the history horizontally and vertically before adding the new emission.
/// </summary>
internal sealed class TemporalGlow : IDisposable
{
	// The native vertical pass adds these sources before its one normalized write.
	// Scale particle source gain by (3/4)^2 to match native 3px viewport energy density at 4px host zoom.
	private const float MatterSourceGain = (0.125f + 0.05f) * 4f;
	private const float ParticleSourceGain = (0.125f + 0.05f) * 2.5f * 0.5625f;
	private const int LingerFrames = 120;
	private const float TapSpacing = 1.5f;
	private const int NativeWidth = CellWorld.ViewWidth + 4;
	private const int NativeHeight = CellWorld.ViewHeight;
	internal static readonly Vector4 IdentityUv = new(1, 1, 0, 0);

	private const int HaloBatchQuads = 16383;
	private readonly GraphicsDevice _device;
	private readonly Effect _effect, _quadEffect;
	private readonly EffectTechnique _horizontalPass, _verticalPass, _compositePass, _fireQuadsPass, _fireQuadsGpuPass, _reprojectCompositePass;
	private readonly EffectParameter _historyOrigin, _historyX, _historyY, _tapStep, _particleSampleSize, _sourceWeights, _matrixTransform;
	private RenderTarget2D _history, _horizontal, _decayed, _matterSource, _particleSource;
	private DynamicVertexBuffer _haloVertexBuffer;
	private int _haloVertexQuadCapacity;
	private int _haloQueuedQuads;
	private Texture2D _haloBatchTexture;
	private IndexBuffer _haloIndexBuffer;
	private VertexPositionColorTexture[] _haloVertices;
	private Matrix _activeParticleTransform;
	internal static TemporalGlow ActiveParticleGlow { get; private set; }
	private readonly RenderTargetBinding[][] _bindingBuffers = [
		Array.Empty<RenderTargetBinding>(),
		new RenderTargetBinding[1],
		new RenderTargetBinding[2],
		new RenderTargetBinding[3],
		new RenderTargetBinding[4],
	];
	private Matrix _previousWorldToScreen;
	private Vector2 _previousViewportSize;
	private ulong _lastSimFrame;
	private bool _valid, _hasTicked;
	private int _sourceFreeFrames;
	internal bool HasHistory => _valid;
	internal Rectangle ParticleWorldBounds { get; private set; }

	internal TemporalGlow(GraphicsDevice device, byte[] bytecode, byte[] quadBytecode = null)
	{
		_device = device;
		_effect = new Effect(device, bytecode);
		_horizontalPass = _effect.Techniques["Horizontal"];
		_verticalPass = _effect.Techniques["Vertical"];
		_compositePass = _effect.Techniques["Composite"];
		_fireQuadsPass = _effect.Techniques["FireQuads"];
		_reprojectCompositePass = _effect.Techniques["ReprojectComposite"];
		_historyOrigin = _effect.Parameters["HistoryOrigin"];
		_historyX = _effect.Parameters["HistoryX"];
		_historyY = _effect.Parameters["HistoryY"];
		_tapStep = _effect.Parameters["TapStep"];
		_particleSampleSize = _effect.Parameters["ParticleSampleSize"];
		_sourceWeights = _effect.Parameters["SourceWeights"];
		if (quadBytecode != null) {
			_quadEffect = new Effect(device, quadBytecode);
			_fireQuadsGpuPass = _quadEffect.Techniques["FireQuadsGpu"];
			_matrixTransform = _quadEffect.Parameters["MatrixTransform"];
		}
	}

	/// <summary>
	/// Advance one rendered frame. Source callbacks draw at absolute Terraria world coordinates in additive batches.
	/// Particle and fire halos accumulate at Noita pixel resolution (glowWidth × glowHeight) in a HalfVector4 target
	/// before compositing. Both history passes diffuse once per simulation tick; subsequent subframe draws reproject
	/// history without decay onto a separate composite target. Use a separate destination for the composite, since
	/// restoring a discard-on-bind target cannot preserve its pixels.
	/// </summary>
	internal Texture2D Render(SpriteBatch batch, int width, int height, Matrix worldToScreen, Vector2 cameraCenter,
		Action<SpriteBatch> drawMatter, Action<SpriteBatch> drawParticles, bool expandHistory, out Vector4 glowUv,
		ulong simFrame, bool matterCoverage = false)
	{
		glowUv = IdentityUv;
		bool hasSource = drawMatter != null || drawParticles != null;
		bool newSimFrame = !_hasTicked || !_valid || simFrame != _lastSimFrame;
		if (!hasSource) {
			if (!_valid || (newSimFrame && ++_sourceFreeFrames >= LingerFrames)) {
				Reset();
				return null;
			}
		}
		else
			_sourceFreeFrames = 0;

		if (width <= 0 || height <= 0)
			return null;

		const int scale = WorldScale.WorldPixelsPerNoitaPixel;
		Vector2 pixelsPerCell = new(new Vector2(worldToScreen.M11, worldToScreen.M12).Length() * scale,
			new Vector2(worldToScreen.M21, worldToScreen.M22).Length() * scale);
		if (!(pixelsPerCell.X > 0f) || !(pixelsPerCell.Y > 0f))
			return null;
		Vector2 screenToGrid = Vector2.One / pixelsPerCell;
		int visibleWidth = (int)MathF.Ceiling(width * screenToGrid.X), visibleHeight = (int)MathF.Ceiling(height * screenToGrid.Y);
		// MatterRenderer prepares at least one offscreen chunk on each side at the normal host zoom.
		const int maxExtra = CellChunk.Size * 2;
		int glowWidth = expandHistory ? Math.Clamp(NativeWidth, visibleWidth, visibleWidth + maxExtra) : visibleWidth;
		int glowHeight = expandHistory ? Math.Clamp(NativeHeight, visibleHeight, visibleHeight + maxExtra) : visibleHeight;
		EnsureTargets(glowWidth, glowHeight);
		newSimFrame = !_hasTicked || !_valid || simFrame != _lastSimFrame;
		if (!_valid && !hasSource)
			return null;

		// Keep one history texel per world cell, independent of host zoom. Native source origins truncate
		// the camera minus half the allocation, with two additional columns before the horizontal origin.
		Vector2 historyViewport = new(glowWidth, glowHeight);
		Vector2 direction = new(MathF.CopySign(1f, worldToScreen.M11), MathF.CopySign(1f, worldToScreen.M22));
		Vector2 center = cameraCenter / scale;
		Vector2 origin = new(MathF.Truncate(center.X - direction.X * glowWidth * 0.5f) - direction.X * 2f,
			MathF.Truncate(center.Y - direction.Y * glowHeight * 0.5f));
		Matrix historyView = worldToScreen * Matrix.CreateScale(screenToGrid.X, screenToGrid.Y, 1f);
		Vector2 offset = (center - origin) * direction - Vector2.Transform(cameraCenter, historyView);
		historyView *= Matrix.CreateTranslation(offset.X, offset.Y, 0f);
		glowUv = new(width * screenToGrid.X / glowWidth, height * screenToGrid.Y / glowHeight,
			offset.X / glowWidth, offset.Y / glowHeight);
		int particleWidth = glowWidth, particleHeight = glowHeight;
		if (drawParticles != null)
			ParticleWorldBounds = WorldBounds(historyView, historyViewport);

		int rtCount = _device.GetRenderTargetsNoAllocEXT(null);
		RenderTargetBinding[] bindings = rtCount < _bindingBuffers.Length ? _bindingBuffers[rtCount] : _device.GetRenderTargets();
		if (rtCount > 0 && rtCount < _bindingBuffers.Length)
			_device.GetRenderTargetsNoAllocEXT(bindings);
		Viewport viewport = _device.Viewport;
		Rectangle scissor = _device.ScissorRectangle;
		try {
			_device.Textures[1] = _device.Textures[2] = null;
			if (drawParticles != null) {
				EnsureParticleSource(particleWidth, particleHeight);
				_device.Textures[0] = null;
				_device.SetRenderTarget(_particleSource);
				_device.Clear(Color.Transparent);
				_effect.CurrentTechnique = _fireQuadsPass;
				_activeParticleTransform = historyView;
				_haloQueuedQuads = 0;
				_haloBatchTexture = null;
				ActiveParticleGlow = _quadEffect != null ? this : null;
				try {
					DrawSource(batch, historyView, drawParticles, _effect);
					FlushQueuedHalos();
				}
				finally {
					_haloQueuedQuads = 0;
					_haloBatchTexture = null;
					ActiveParticleGlow = null;
				}
			}
			if (drawMatter != null) {
				_matterSource ??= CreateTarget(glowWidth, glowHeight);
				_device.Textures[0] = null;
				_device.SetRenderTarget(_matterSource);
				_device.Clear(Color.Transparent);
				DrawSource(batch, historyView, drawMatter, keepCoverage: matterCoverage);
			}

			MapPreviousView(historyView, historyViewport);
			_particleSampleSize.SetValue(new Vector4(particleWidth, particleHeight, glowWidth, glowHeight));
			_sourceWeights.SetValue(new Vector3(drawMatter == null ? 0f : MatterSourceGain, drawParticles == null ? 0f : ParticleSourceGain,
				matterCoverage && drawMatter != null ? 1f : 0f));
			if (newSimFrame) {
				if (_valid) {
					_tapStep.SetValue(new Vector2(TapSpacing / glowWidth, TapSpacing / glowHeight));
					Filter(batch, _history, _horizontal, _horizontalPass);
					Filter(batch, _horizontal, _decayed, _verticalPass);
				}
				else {
					_device.Textures[0] = null;
					_device.SetRenderTarget(_decayed);
					_device.Clear(Color.Transparent);
				}

				_device.Textures[1] = drawMatter == null ? _decayed : _matterSource;
				_device.Textures[2] = drawParticles == null ? _decayed : _particleSource;
				_device.SamplerStates[1] = _device.SamplerStates[2] = SamplerState.PointClamp;
				Filter(batch, _decayed, _history, _compositePass);
				_previousWorldToScreen = historyView;
				_previousViewportSize = historyViewport;
				_lastSimFrame = simFrame;
				_hasTicked = true;
				_valid = true;
				return _history;
			}

			_device.Textures[1] = drawMatter == null ? _decayed : _matterSource;
			_device.Textures[2] = drawParticles == null ? _decayed : _particleSource;
			_device.SamplerStates[1] = _device.SamplerStates[2] = SamplerState.PointClamp;
			Filter(batch, _decayed, _horizontal, _reprojectCompositePass);
			return _horizontal;
		}
		finally {
			_device.Textures[0] = _device.Textures[1] = _device.Textures[2] = null;
			_device.SetRenderTargets(bindings);
			if (rtCount > 0 && rtCount < _bindingBuffers.Length)
				Array.Clear(bindings);
			_device.Viewport = viewport;
			_device.ScissorRectangle = scissor;
		}
	}

	private static Rectangle WorldBounds(Matrix worldToGrid, Vector2 size)
	{
		if (worldToGrid.M12 == 0f && worldToGrid.M21 == 0f && worldToGrid.M11 != 0f && worldToGrid.M22 != 0f) {
			float invX = 1f / worldToGrid.M11, invY = 1f / worldToGrid.M22;
			float ax = -worldToGrid.M41 * invX, bx = (size.X - worldToGrid.M41) * invX;
			float ay = -worldToGrid.M42 * invY, by = (size.Y - worldToGrid.M42) * invY;
			float minX = ax < bx ? ax : bx, maxX = ax > bx ? ax : bx;
			float minY = ay < by ? ay : by, maxY = ay > by ? ay : by;
			int rx = (int)MathF.Floor(minX), ry = (int)MathF.Floor(minY);
			return new Rectangle(rx, ry, (int)MathF.Ceiling(maxX) - rx, (int)MathF.Ceiling(maxY) - ry);
		}
		Matrix inverse = Matrix.Invert(worldToGrid);
		Vector2 a = Vector2.Transform(Vector2.Zero, inverse), b = Vector2.Transform(new(size.X, 0), inverse);
		Vector2 c = Vector2.Transform(new(0, size.Y), inverse), d = Vector2.Transform(size, inverse);
		Vector2 min = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d)), max = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
		int x = (int)MathF.Floor(min.X), y = (int)MathF.Floor(min.Y);
		return new Rectangle(x, y, (int)MathF.Ceiling(max.X) - x, (int)MathF.Ceiling(max.Y) - y);
	}

	private void MapPreviousView(Matrix worldToScreen, Vector2 viewport)
	{
		if (!_valid) {
			_historyOrigin.SetValue(Vector2.Zero);
			_historyX.SetValue(Vector2.UnitX);
			_historyY.SetValue(Vector2.UnitY);
			return;
		}
		Matrix toPreviousScreen = Matrix.Invert(worldToScreen) * _previousWorldToScreen;
		_historyOrigin.SetValue(Vector2.Transform(Vector2.Zero, toPreviousScreen) / _previousViewportSize);
		_historyX.SetValue(Vector2.TransformNormal(new Vector2(viewport.X, 0), toPreviousScreen) / _previousViewportSize);
		_historyY.SetValue(Vector2.TransformNormal(new Vector2(0, viewport.Y), toPreviousScreen) / _previousViewportSize);
	}

	private void Filter(SpriteBatch batch, RenderTarget2D from, RenderTarget2D to, EffectTechnique technique)
	{
		_device.Textures[0] = null;
		_device.SetRenderTarget(to);
		_effect.CurrentTechnique = technique;
		batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp,
			DepthStencilState.None, RasterizerState.CullNone, _effect);
		batch.Draw(from, to.Bounds, Color.White);
		batch.End();
	}

	private static void DrawSource(SpriteBatch batch, Matrix view, Action<SpriteBatch> draw, Effect effect = null, bool keepCoverage = false)
	{
		batch.Begin(SpriteSortMode.Deferred, keepCoverage ? BlendState.Opaque : SpriteRenderer.AdditiveBlend, SamplerState.LinearClamp,
			DepthStencilState.None, RasterizerState.CullNone, effect, view);
		try { draw(batch); }
		finally { batch.End(); }
	}

	private void EnsureParticleSource(int width, int height)
	{
		if (_particleSource is { IsDisposed: false } && _particleSource.Width == width && _particleSource.Height == height)
			return;
		_particleSource?.Dispose();
		_particleSource = CreateTarget(width, height);
	}

	private void EnsureTargets(int width, int height)
	{
		if (_history?.Width == width && _history.Height == height)
			return;
		_history?.Dispose();
		_horizontal?.Dispose();
		_decayed?.Dispose();
		_matterSource?.Dispose();
		_particleSource?.Dispose();
		_history = _horizontal = _decayed = _matterSource = _particleSource = null;
		_valid = false;
		_history = CreateTarget(width, height);
		try {
			_horizontal = CreateTarget(width, height);
			_decayed = CreateTarget(width, height);
		}
		catch {
			_history?.Dispose();
			_horizontal?.Dispose();
			_decayed?.Dispose();
			_history = _horizontal = _decayed = null;
			throw;
		}
	}

	private RenderTarget2D CreateTarget(int width, int height) => new(_device, width, height, false,
		SurfaceFormat.HalfVector4, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);

	internal void Reset()
	{
		_valid = false;
		_hasTicked = false;
		_lastSimFrame = 0;
		_sourceFreeFrames = 0;
	}

	internal struct HaloBatchState
	{
		public BlendState Blend;
		public DepthStencilState Depth;
		public RasterizerState Raster;
		public SamplerState Sampler;
		public Texture Texture;
		public IndexBuffer Indices;
		public VertexBufferBinding[] Vertices;
	}

	private void EnsureHaloBuffers(int requiredQuads, int preserveQuads)
	{
		if (_haloVertexBuffer == null || _haloVertexBuffer.IsDisposed ||
			!ReferenceEquals(_haloVertexBuffer.GraphicsDevice, _device) ||
			_haloVertexQuadCapacity < requiredQuads) {
			_haloVertexBuffer?.Dispose();
			_haloVertexBuffer = null;
			int oldCapacity = _haloVertexQuadCapacity;
			_haloVertexQuadCapacity = 0;
			int cap = Math.Max(HaloBatchQuads, requiredQuads);
			if (cap > HaloBatchQuads)
				cap = Math.Min(Math.Max(cap, oldCapacity * 2), 131072);
			if (cap < requiredQuads)
				cap = requiredQuads;
			var newVerts = new VertexPositionColorTexture[cap * 4];
			if (preserveQuads > 0 && _haloVertices != null)
				Array.Copy(_haloVertices, 0, newVerts, 0, Math.Min(preserveQuads * 4, _haloVertices.Length));
			_haloVertexBuffer = new DynamicVertexBuffer(_device, VertexPositionColorTexture.VertexDeclaration,
				cap * 4, BufferUsage.WriteOnly);
			_haloVertices = newVerts;
			_haloVertexQuadCapacity = cap;
		}
		if (_haloIndexBuffer == null || _haloIndexBuffer.IsDisposed || !ReferenceEquals(_haloIndexBuffer.GraphicsDevice, _device)) {
			_haloIndexBuffer?.Dispose();
			var indices = new ushort[HaloBatchQuads * 6];
			for (int q = 0, v = 0, idx = 0; q < HaloBatchQuads; q++, v += 4, idx += 6) {
				indices[idx] = (ushort)v;
				indices[idx + 1] = (ushort)(v + 1);
				indices[idx + 2] = (ushort)(v + 2);
				indices[idx + 3] = (ushort)v;
				indices[idx + 4] = (ushort)(v + 2);
				indices[idx + 5] = (ushort)(v + 3);
			}
			_haloIndexBuffer = new IndexBuffer(_device, IndexElementSize.SixteenBits, indices.Length, BufferUsage.WriteOnly);
			_haloIndexBuffer.SetData(indices);
		}
	}

	internal VertexPositionColorTexture[] ReserveHaloQuads(Texture2D glow, int additionalQuads, out int startQuad)
	{
		if (_haloQueuedQuads > 0 && !ReferenceEquals(_haloBatchTexture, glow))
			FlushQueuedHalos();
		_haloBatchTexture = glow;
		startQuad = _haloQueuedQuads;
		if (additionalQuads > 0)
			EnsureHaloBuffers(startQuad + additionalQuads, startQuad);
		return _haloVertices;
	}

	internal void CommitHaloQuads(int writtenQuads)
	{
		if (writtenQuads > 0)
			_haloQueuedQuads += writtenQuads;
	}

	private void FlushQueuedHalos()
	{
		int totalQuads = _haloQueuedQuads;
		Texture2D glow = _haloBatchTexture;
		_haloQueuedQuads = 0;
		_haloBatchTexture = null;
		if (totalQuads <= 0 || glow is not { IsDisposed: false })
			return;
		EnsureHaloBuffers(totalQuads, totalQuads);
		HaloBatchState saved = new() {
			Blend = _device.BlendState,
			Depth = _device.DepthStencilState,
			Raster = _device.RasterizerState,
			Sampler = _device.SamplerStates[0],
			Texture = _device.Textures[0],
			Indices = _device.Indices,
			Vertices = _device.GetVertexBuffers(),
		};
		try {
			Viewport vp = _device.Viewport;
			Matrix projection = Matrix.Identity;
			projection.M11 = 2f / vp.Width;
			projection.M22 = -2f / vp.Height;
			projection.M41 = -1f;
			projection.M42 = 1f;
			_matrixTransform.SetValue(_activeParticleTransform * projection);
			_quadEffect.CurrentTechnique = _fireQuadsGpuPass;
			_device.BlendState = SpriteRenderer.AdditiveBlend;
			_device.DepthStencilState = DepthStencilState.None;
			_device.RasterizerState = RasterizerState.CullNone;
			_device.SamplerStates[0] = SamplerState.LinearClamp;
			_device.Textures[0] = glow;
			int totalVerts = totalQuads * 4;
			_haloVertexBuffer.SetData(_haloVertices, 0, totalVerts, SetDataOptions.Discard);
			_device.SetVertexBuffer(_haloVertexBuffer);
			_device.Indices = _haloIndexBuffer;
			_fireQuadsGpuPass.Passes[0].Apply();
			int offset = 0;
			while (offset < totalQuads) {
				int chunkCount = Math.Min(HaloBatchQuads, totalQuads - offset);
				_device.DrawIndexedPrimitives(PrimitiveType.TriangleList, offset * 4, 0, chunkCount * 4, 0, chunkCount * 2);
				offset += chunkCount;
			}
		}
		finally {
			EndHaloBatch(in saved);
		}
	}

	private void EndHaloBatch(in HaloBatchState saved)
	{
		_device.BlendState = saved.Blend;
		_device.DepthStencilState = saved.Depth;
		_device.RasterizerState = saved.Raster;
		_device.SamplerStates[0] = saved.Sampler;
		_device.Textures[0] = saved.Texture;
		_device.Indices = saved.Indices;
		if (saved.Vertices.Length == 0) _device.SetVertexBuffer(null);
		else _device.SetVertexBuffers(saved.Vertices);
	}

	public void Dispose()
	{
		_haloVertexBuffer?.Dispose();
		_haloIndexBuffer?.Dispose();
		_haloVertices = null;
		_haloVertexQuadCapacity = 0;
		_haloQueuedQuads = 0;
		_haloBatchTexture = null;
		_history?.Dispose();
		_horizontal?.Dispose();
		_decayed?.Dispose();
		_matterSource?.Dispose();
		_particleSource?.Dispose();
		_quadEffect?.Dispose();
		_effect.Dispose();
	}
}
