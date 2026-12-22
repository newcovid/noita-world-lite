using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.GameContent;

namespace NoitaWorld.Content.Rendering;

// Shares the scene mask with the liquid coverage in red. Green accumulates squared sprite alpha,
// and alpha records the coverage already contributed by the ordinary sprite blend.
internal sealed class SpriteParticleCoverage
{
	internal static readonly BlendState LiquidRed = new() { ColorWriteChannels = ColorWriteChannels.Red };
	private static readonly BlendState Coverage = new() {
		ColorWriteChannels = ColorWriteChannels.Green | ColorWriteChannels.Alpha,
		ColorSourceBlend = Blend.One, ColorDestinationBlend = Blend.One,
		AlphaSourceBlend = Blend.One, AlphaDestinationBlend = Blend.InverseSourceAlpha,
	};
	internal static BlendState MaskBlend => Coverage;

	// Additive submissions name their RGB representation so asset sprites and straight-colour fire retain their own blend.
	internal readonly record struct Submission(Texture2D Texture, Rectangle Source, Vector2 Position, float Rotation,
		Vector2 Origin, Vector2 Scale, SpriteEffects Effects, float Depth, Color MaskTint, Color Tint = default, bool Additive = false,
		bool Premultiplied = false, bool NativeSpriteCoverage = false, bool Lit = true);
	private readonly record struct Stage(Effect Shader, Matrix Transform, Viewport Viewport, Rectangle Scissor,
		RasterizerState Rasterizer, SamplerState Sampler)
	{
		// FNA's Viewport uses ValueType.Equals, which boxes every viewport field on each sprite.
		internal bool Matches(Stage other) => Shader == other.Shader && Rasterizer == other.Rasterizer && Sampler == other.Sampler &&
			Scissor == other.Scissor && Transform == other.Transform && Viewport.Bounds == other.Viewport.Bounds &&
			Viewport.MinDepth.Equals(other.Viewport.MinDepth) && Viewport.MaxDepth.Equals(other.Viewport.MaxDepth);
	}
	private readonly record struct CacheProjection(Texture2D Texture, Vector2 Position, Matrix Transform, Rectangle Scissor,
		RasterizerState Rasterizer, SamplerState Sampler);
	private enum Pass { Coverage, Albedo, HostLit, Erase }
	private static readonly BlendState EraseAlbedo = new() {
		ColorSourceBlend = Blend.Zero, ColorDestinationBlend = Blend.InverseSourceAlpha,
		AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.InverseSourceAlpha,
	};
	internal struct SharpParticleSubmission
	{
		public float X, Y, ScaleX, Cos, Sin;
		public Color Tint;
	}
	internal struct MatterParticleSubmission
	{
		public const byte FlagAdditive = 1;
		public const byte FlagLit = 2;
		public const byte FlagDeferredFragment = 4;

		public float X, Y, ScaleX, Cos, Sin;
		public Color Tint;
		public byte Flags;
	}

	private readonly List<Submission> _rear = new(), _head = new(), _front = new(), _entityCoverage = new();
	private readonly List<Submission> _host = new();
	private readonly List<Submission> _normalBodies = new();
	private readonly List<SharpParticleSubmission> _sharpParticles = new();
	private readonly List<MatterParticleSubmission> _frontMatter = new();
	private byte _frontMatterBlendMask;
	private readonly List<Submission> _gridRear = new();
	private readonly List<MatterParticleSubmission> _gridRearMatter = new();
	private byte _gridRearMatterBlendMask;
	private enum GridRearKind : byte { Sprites, MatterParticles }
	private struct GridRearOrderEntry
	{
		public GridRearKind Kind;
		public int Start;
		public int Count;
	}
	private readonly List<GridRearOrderEntry> _gridRearOrder = new();
	private Stage _gridRearStage;
	private bool _gridRearHostLit;
	private enum AlbedoKind { Host, Normal, SharpParticles, FrontParticles, MatterParticles }
	private struct OrderEntry
	{
		public AlbedoKind Kind;
		public int Start;
		public int Count;
		public int Stage;
	}
	private readonly List<OrderEntry> _bodyOrder = new();
	private Stage _normalBodyStage;
	private readonly List<(int Start, Stage Stage)> _hostStages = new();
	private Stage _rearStage, _headStage, _frontStage, _entityCoverageStage;
	private readonly CacheProjection[] _caches = new CacheProjection[3];
	private int _cacheMask;
	internal bool Active => _rear.Count != 0 || _head.Count != 0 || _front.Count != 0 || _entityCoverage.Count != 0 ||
		_normalBodies.Count != 0 || _sharpParticles.Count != 0 || _frontMatter.Count != 0 ||
		_gridRear.Count != 0 || _gridRearMatter.Count != 0 || _host.Count != 0 || _cacheMask != 0;
	internal bool HasPendingGridRear => (_gridRear.Count != 0 || _gridRearMatter.Count != 0) && !_gridRearHostLit;
	internal bool HasFront => _front.Count != 0 || _normalBodies.Count != 0 || _sharpParticles.Count != 0 || _frontMatter.Count != 0;
	internal bool HasCache(HostCacheLayer layer) => (_cacheMask & (1 << (int)layer)) != 0;
	internal int HostCount => _host.Count;
	internal int RainCount { get; private set; }
	internal int GoreCount { get; private set; }
	internal int DustCount { get; private set; }

	internal List<Submission> Begin(SpriteParticleLayer layer, Effect shader, Matrix transform, GraphicsDevice graphics)
	{
		var stage = new Stage(shader, transform, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.PointClamp);
		if (layer == SpriteParticleLayer.Rear) {
			_rearStage = stage;
			return _rear;
		}
		_frontStage = stage;
		_bodyOrder.Add(new() { Kind = AlbedoKind.FrontParticles, Start = _front.Count });
		return _front;
	}

	internal List<Submission> BeginHead(Effect shader, Matrix transform, GraphicsDevice graphics)
	{
		_headStage = new(shader, transform, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.LinearClamp);
		return _head;
	}

	internal void AddEntityCoverage(Submission sprite, Effect shader, Matrix transform, GraphicsDevice graphics)
	{
		_entityCoverageStage = new(shader, transform, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.PointClamp);
		_entityCoverage.Add(sprite);
	}

	internal void AddHost(HostForegroundCoverage.Kind kind, Submission sprite, Effect shader, Matrix transform,
		RasterizerState rasterizer, SamplerState sampler, GraphicsDevice graphics)
	{
		var stage = new Stage(shader, transform, graphics.Viewport, graphics.ScissorRectangle, rasterizer, sampler);
		if (_hostStages.Count == 0 || !_hostStages[^1].Stage.Matches(stage))
			_hostStages.Add((_host.Count, stage));
		int stageIdx = _hostStages.Count - 1;
		int idx = _host.Count;
		_host.Add(sprite);
		if (_bodyOrder.Count > 0) {
			ref var tail = ref CollectionsMarshal.AsSpan(_bodyOrder)[^1];
			if (tail.Kind == AlbedoKind.Host && tail.Stage == stageIdx && tail.Start + tail.Count == idx) {
				tail.Count++;
				goto CountKind;
			}
		}
		_bodyOrder.Add(new() { Kind = AlbedoKind.Host, Start = idx, Count = 1, Stage = stageIdx });
	CountKind:
		switch (kind) {
			case HostForegroundCoverage.Kind.Rain: RainCount++; break;
			case HostForegroundCoverage.Kind.Gore: GoreCount++; break;
			case HostForegroundCoverage.Kind.Dust: DustCount++; break;
		}
	}

	internal void ReserveNormalBodies(int additionalCount)
	{
		if (additionalCount > 0)
			_normalBodies.EnsureCapacity(_normalBodies.Count + additionalCount);
	}

	internal void ReserveSharpParticles(int additionalCount)
	{
		if (additionalCount > 0)
			_sharpParticles.EnsureCapacity(_sharpParticles.Count + additionalCount);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void AddSharpParticle(float x, float y, float scaleX, float rotation, Color tint)
	{
		float cos = rotation == 0f ? 1f : MathF.Cos(rotation);
		float sin = rotation == 0f ? 0f : MathF.Sin(rotation);
		AddSharpParticle(x, y, scaleX, cos, sin, tint);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void AddSharpParticle(float x, float y, float scaleX, float cos, float sin, Color tint)
	{
		int idx = _sharpParticles.Count;
		_sharpParticles.Add(new SharpParticleSubmission { X = x, Y = y, ScaleX = scaleX, Cos = cos, Sin = sin, Tint = tint });
		if (_bodyOrder.Count > 0) {
			ref var tail = ref CollectionsMarshal.AsSpan(_bodyOrder)[^1];
			if (tail.Kind == AlbedoKind.SharpParticles && tail.Start + tail.Count == idx) {
				tail.Count++;
				return;
			}
		}
		_bodyOrder.Add(new() { Kind = AlbedoKind.SharpParticles, Start = idx, Count = 1 });
	}

	internal void BeginNormalBodies(Effect shader, Matrix transform, GraphicsDevice graphics) =>
		_normalBodyStage = new(shader, transform, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.PointClamp);

	internal void AddNormalBody(in Submission sprite)
	{
		int idx = _normalBodies.Count;
		_normalBodies.Add(sprite);
		if (_bodyOrder.Count > 0) {
			ref var tail = ref CollectionsMarshal.AsSpan(_bodyOrder)[^1];
			if (tail.Kind == AlbedoKind.Normal && tail.Start + tail.Count == idx) {
				tail.Count++;
				return;
			}
		}
		_bodyOrder.Add(new() { Kind = AlbedoKind.Normal, Start = idx, Count = 1 });
	}

	internal void ReserveMatterParticles(bool rear, int additionalCount)
	{
		if (additionalCount <= 0) return;
		var list = rear ? _gridRearMatter : _frontMatter;
		list.EnsureCapacity(list.Count + additionalCount);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void AddMatterParticle(bool rear, in MatterParticleSubmission item)
	{
		byte blendBit = (item.Flags & MatterParticleSubmission.FlagAdditive) != 0 ? (byte)2 : (byte)1;
		if (rear) {
			int idx = _gridRearMatter.Count;
			_gridRearMatter.Add(item);
			_gridRearMatterBlendMask |= blendBit;
			RecordGridRearOrder(GridRearKind.MatterParticles, idx, 1);
		}
		else {
			int idx = _frontMatter.Count;
			_frontMatter.Add(item);
			_frontMatterBlendMask |= blendBit;
			RecordBodyOrder(AlbedoKind.MatterParticles, idx, 1);
		}
	}

	internal Span<MatterParticleSubmission> AllocateMatterParticles(bool rear, int count, byte blendMask)
	{
		if (count <= 0) return default;
		if (rear) {
			int start = _gridRearMatter.Count;
			CollectionsMarshal.SetCount(_gridRearMatter, start + count);
			_gridRearMatterBlendMask |= blendMask;
			RecordGridRearOrder(GridRearKind.MatterParticles, start, count);
			return CollectionsMarshal.AsSpan(_gridRearMatter).Slice(start, count);
		}
		else {
			int start = _frontMatter.Count;
			CollectionsMarshal.SetCount(_frontMatter, start + count);
			_frontMatterBlendMask |= blendMask;
			RecordBodyOrder(AlbedoKind.MatterParticles, start, count);
			return CollectionsMarshal.AsSpan(_frontMatter).Slice(start, count);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void RecordBodyOrder(AlbedoKind kind, int start, int count)
	{
		if (_bodyOrder.Count > 0) {
			ref var tail = ref CollectionsMarshal.AsSpan(_bodyOrder)[^1];
			if (tail.Kind == kind && tail.Start + tail.Count == start) {
				tail.Count += count;
				return;
			}
		}
		_bodyOrder.Add(new() { Kind = kind, Start = start, Count = count });
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void RecordGridRearOrder(GridRearKind kind, int start, int count)
	{
		if (_gridRearOrder.Count > 0) {
			ref var tail = ref CollectionsMarshal.AsSpan(_gridRearOrder)[^1];
			if (tail.Kind == kind && tail.Start + tail.Count == start) {
				tail.Count += count;
				return;
			}
		}
		_gridRearOrder.Add(new() { Kind = kind, Start = start, Count = count });
	}

	internal SpriteParticleCoverage BeginGridRear(Effect shader, Matrix transform, GraphicsDevice graphics)
	{
		_gridRearStage = new(shader, transform, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.PointClamp);
		return this;
	}

	internal void AddGridRear(in Submission sprite)
	{
		int idx = _gridRear.Count;
		_gridRear.Add(sprite);
		RecordGridRearOrder(GridRearKind.Sprites, idx, 1);
	}

	internal void DrawGridRearHostLit(SpriteBatch batch)
	{
		if (!HasPendingGridRear) return;
		DrawOrderedGridRear(batch, Pass.HostLit);
		_gridRearHostLit = true;
	}

	internal void DrawGridRearAlbedo(SpriteBatch batch, int offsetX, int offsetY)
	{
		if (HasPendingGridRear)
			DrawOrderedGridRear(batch, Pass.Albedo, offsetY, offsetX);
	}

	internal void ReplayGridRearHostLit(SpriteBatch batch)
	{
		if (HasPendingGridRear)
			DrawOrderedGridRear(batch, Pass.HostLit);
	}

	private void DrawOrderedGridRear(SpriteBatch batch, Pass pass, int offsetY = 0, int offsetX = 0)
	{
		var sprites = CollectionsMarshal.AsSpan(_gridRear);
		var order = CollectionsMarshal.AsSpan(_gridRearOrder);
		for (int i = 0; i < order.Length; i++) {
			ref readonly var entry = ref order[i];
			if (entry.Kind == GridRearKind.Sprites)
				DrawAlbedoRuns(batch, _gridRearStage, sprites.Slice(entry.Start, entry.Count), pass, offsetY, offsetX);
			else
				DrawMatterParticles(batch, _gridRearStage, _gridRearMatter, entry.Start, entry.Count, pass, isGridRear: true, offsetY, offsetX);
		}
	}

	internal void AddBodyOccluder(Submission sprite, Effect shader, Matrix transform, GraphicsDevice graphics)
	{
		var stage = new Stage(shader, transform, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.PointClamp);
		if (_hostStages.Count == 0 || !_hostStages[^1].Stage.Matches(stage)) _hostStages.Add((_host.Count, stage));
		int stageIdx = _hostStages.Count - 1;
		int idx = _host.Count;
		_host.Add(sprite);
		if (_bodyOrder.Count > 0) {
			ref var tail = ref CollectionsMarshal.AsSpan(_bodyOrder)[^1];
			if (tail.Kind == AlbedoKind.Host && tail.Stage == stageIdx && tail.Start + tail.Count == idx) {
				tail.Count++;
				return;
			}
		}
		_bodyOrder.Add(new() { Kind = AlbedoKind.Host, Start = idx, Count = 1, Stage = stageIdx });
	}

	internal void Clear()
	{
		_rear.Clear();
		_head.Clear();
		_front.Clear();
		_entityCoverage.Clear();
		_host.Clear();
		_normalBodies.Clear(); _sharpParticles.Clear(); _frontMatter.Clear(); _frontMatterBlendMask = 0;
		_sharpVerticesGeometryCount = _rearMatterGeometryCount = _frontMatterGeometryCount = 0;
		_bodyOrder.Clear(); _normalBodyStage = default;
		_gridRear.Clear(); _gridRearMatter.Clear(); _gridRearMatterBlendMask = 0; _gridRearOrder.Clear(); _gridRearStage = default; _gridRearHostLit = false;
		_hostStages.Clear();
		Array.Clear(_caches);
		_cacheMask = 0;
		RainCount = GoreCount = DustCount = 0;
		_rearStage = _headStage = _frontStage = _entityCoverageStage = default;
	}

	internal double Draw(SpriteBatch batch, Action hostBoundary = null, Action materialBoundary = null)
	{
		double submitMs = 0;
		for (int i = 0; i < _caches.Length; i++)
			if ((hostBoundary == null || i != (int)HostCacheLayer.NonSolidTile) && _caches[i].Texture != null)
				submitMs += DrawCacheProjection(batch, _caches[i]);
		if (hostBoundary != null) {
			if (_gridRear.Count != 0)
				submitMs += Draw(batch, _gridRearStage, CollectionsMarshal.AsSpan(_gridRear));
			if (_gridRearMatter.Count != 0)
				submitMs += DrawMatterParticles(batch, _gridRearStage, _gridRearMatter, 0, _gridRearMatter.Count, Pass.Coverage, isGridRear: true);
		}
		hostBoundary?.Invoke();
		if (hostBoundary != null && _caches[(int)HostCacheLayer.NonSolidTile].Texture != null)
			submitMs += DrawCacheProjection(batch, _caches[(int)HostCacheLayer.NonSolidTile]);
		materialBoundary?.Invoke();
		if (_rear.Count != 0)
			submitMs += Draw(batch, _rearStage, CollectionsMarshal.AsSpan(_rear));
		if (_head.Count != 0)
			submitMs += Draw(batch, _headStage, CollectionsMarshal.AsSpan(_head));
		if (_front.Count != 0)
			submitMs += Draw(batch, _frontStage, CollectionsMarshal.AsSpan(_front));
		if (_entityCoverage.Count != 0)
			submitMs += Draw(batch, _entityCoverageStage, CollectionsMarshal.AsSpan(_entityCoverage));
		if (hostBoundary == null) {
			if (_gridRear.Count != 0)
				submitMs += Draw(batch, _gridRearStage, CollectionsMarshal.AsSpan(_gridRear));
			if (_gridRearMatter.Count != 0)
				submitMs += DrawMatterParticles(batch, _gridRearStage, _gridRearMatter, 0, _gridRearMatter.Count, Pass.Coverage, isGridRear: true);
		}
		var normal = CollectionsMarshal.AsSpan(_normalBodies);
		for (int i = 0; i < normal.Length;) {
			if (!normal[i].Additive && !normal[i].NativeSpriteCoverage) { i++; continue; }
			int start = i++;
			while (i < normal.Length && (normal[i].Additive || normal[i].NativeSpriteCoverage)) i++;
			submitMs += Draw(batch, _normalBodyStage, normal[start..i]);
		}
		if (_sharpParticles.Count != 0)
			submitMs += DrawSharpParticles(batch, _normalBodyStage, _sharpParticles, 0, _sharpParticles.Count, Pass.Coverage);
		if (_frontMatter.Count != 0)
			submitMs += DrawMatterParticles(batch, _normalBodyStage, _frontMatter, 0, _frontMatter.Count, Pass.Coverage, isGridRear: false);
		var host = CollectionsMarshal.AsSpan(_host);
		for (int i = 0; i < _hostStages.Count; i++) {
			var (start, stage) = _hostStages[i];
			int end = i + 1 < _hostStages.Count ? _hostStages[i + 1].Start : host.Length;
			submitMs += Draw(batch, stage, host[start..end]);
		}
		return submitMs;
	}

	internal void DrawFrontAlbedo(SpriteBatch batch, int offsetY, int offsetX = 0)
		=> DrawOrderedFront(batch, Pass.Albedo, offsetY, offsetX);

	// Host-lit replay is rendered into its own transparent layer, so later host submissions erase only deferred colour.
	internal void DrawFrontHostLit(SpriteBatch batch) => DrawOrderedFront(batch, Pass.HostLit);

	private void DrawOrderedFront(SpriteBatch batch, Pass pass, int offsetY = 0, int offsetX = 0)
	{
		if (!HasFront) return;
		var normal = CollectionsMarshal.AsSpan(_normalBodies);
		var host = CollectionsMarshal.AsSpan(_host);
		var front = CollectionsMarshal.AsSpan(_front);
		var order = CollectionsMarshal.AsSpan(_bodyOrder);
		for (int i = 0; i < order.Length; i++) {
			ref readonly var entry = ref order[i];
			if (entry.Kind == AlbedoKind.FrontParticles) {
				int end = front.Length;
				for (int next = i + 1; next < order.Length; next++)
					if (order[next].Kind == AlbedoKind.FrontParticles) { end = order[next].Start; break; }
				if (end > entry.Start)
					Draw(batch, _frontStage, front[entry.Start..end], pass, offsetY, offsetX);
			}
			else if (entry.Kind == AlbedoKind.SharpParticles)
				DrawSharpParticles(batch, _normalBodyStage, _sharpParticles, entry.Start, entry.Count, pass, offsetY, offsetX);
			else if (entry.Kind == AlbedoKind.MatterParticles)
				DrawMatterParticles(batch, _normalBodyStage, _frontMatter, entry.Start, entry.Count, pass, isGridRear: false, offsetY, offsetX);
			else if (entry.Kind == AlbedoKind.Normal)
				DrawAlbedoRuns(batch, _normalBodyStage, normal.Slice(entry.Start, entry.Count), pass, offsetY, offsetX);
			else
				Draw(batch, _hostStages[entry.Stage].Stage, host.Slice(entry.Start, entry.Count), Pass.Erase, offsetY, offsetX);
		}
	}

	private const int SharpBatchQuads = 16383;
	private DynamicVertexBuffer _sharpVertexBuffer;
	private int _sharpVertexQuadCapacity;
	private IndexBuffer _sharpIndexBuffer;
	private VertexPositionColorTexture[] _sharpVertices;
	private VertexPositionColorTexture[] _rearMatterVertices;
	private VertexPositionColorTexture[] _frontMatterVertices;
	private struct LightCacheSlot { public int QX, QY, Pass; public Color Light; }
	private LightCacheSlot[] _sharpLightCache;
	private int _sharpLightCachePass;
	private int _sharpVerticesGeometryCount;
	private int _rearMatterGeometryCount;
	private int _frontMatterGeometryCount;

	internal void Reset()
	{
		Clear();
		Dispose();
		_rear.TrimExcess();
		_head.TrimExcess();
		_front.TrimExcess();
		_entityCoverage.TrimExcess();
		_host.TrimExcess();
		_normalBodies.TrimExcess();
		_sharpParticles.TrimExcess();
		_frontMatter.TrimExcess();
		_gridRear.TrimExcess();
		_gridRearMatter.TrimExcess();
		_gridRearOrder.TrimExcess();
		_bodyOrder.TrimExcess();
		_hostStages.TrimExcess();
		_sharpLightCache = null;
	}

	internal void Dispose()
	{
		_sharpVertexBuffer?.Dispose();
		_sharpVertexBuffer = null;
		_sharpVertexQuadCapacity = 0;
		_sharpVertices = null;
		_rearMatterVertices = null;
		_frontMatterVertices = null;
		_sharpVerticesGeometryCount = _rearMatterGeometryCount = _frontMatterGeometryCount = 0;
		_sharpIndexBuffer?.Dispose();
		_sharpIndexBuffer = null;
	}

	private static int NextQuadCapacity(int currentCap, int requiredQuads)
	{
		int cap = Math.Max(SharpBatchQuads, requiredQuads);
		if (cap > SharpBatchQuads)
			cap = Math.Min(Math.Max(cap, currentCap * 2), 131072);
		if (cap < requiredQuads)
			cap = requiredQuads;
		return cap;
	}

	private void EnsureQuadGpuBuffers(GraphicsDevice graphics, int requiredQuads)
	{
		if (_sharpVertexBuffer == null || _sharpVertexBuffer.IsDisposed ||
			!ReferenceEquals(_sharpVertexBuffer.GraphicsDevice, graphics) ||
			_sharpVertexQuadCapacity < requiredQuads) {
			_sharpVertexBuffer?.Dispose();
			int cap = NextQuadCapacity(_sharpVertexQuadCapacity, requiredQuads);
			_sharpVertexQuadCapacity = cap;
			_sharpVertexBuffer = new DynamicVertexBuffer(graphics, VertexPositionColorTexture.VertexDeclaration,
				cap * 4, BufferUsage.WriteOnly);
		}
		if (_sharpIndexBuffer == null || _sharpIndexBuffer.IsDisposed || !ReferenceEquals(_sharpIndexBuffer.GraphicsDevice, graphics)) {
			_sharpIndexBuffer?.Dispose();
			var indices = new ushort[SharpBatchQuads * 6];
			for (int q = 0, v = 0, idx = 0; q < SharpBatchQuads; q++, v += 4, idx += 6) {
				indices[idx] = (ushort)v;
				indices[idx + 1] = (ushort)(v + 1);
				indices[idx + 2] = (ushort)(v + 2);
				indices[idx + 3] = (ushort)v;
				indices[idx + 4] = (ushort)(v + 2);
				indices[idx + 5] = (ushort)(v + 3);
			}
			_sharpIndexBuffer = new IndexBuffer(graphics, IndexElementSize.SixteenBits, indices.Length, BufferUsage.WriteOnly);
			_sharpIndexBuffer.SetData(indices);
		}
	}

	private static VertexPositionColorTexture[] EnsureQuadVertexArray(ref VertexPositionColorTexture[] verts, ref int geometryCount, int requiredQuads)
	{
		int requiredVerts = requiredQuads * 4;
		if (verts == null || verts.Length < requiredVerts) {
			int cap = NextQuadCapacity(verts != null ? verts.Length / 4 : 0, requiredQuads);
			verts = new VertexPositionColorTexture[cap * 4];
			geometryCount = 0;
		}
		return verts;
	}

	private double DrawSharpParticles(SpriteBatch batch, Stage stage, List<SharpParticleSubmission> list, int listStart, int count,
		Pass pass, int offsetY = 0, int offsetX = 0)
	{
		if (count == 0 || batch?.GraphicsDevice is not { IsDisposed: false } graphics ||
			stage.Shader is not { IsDisposed: false } shader || TextureAssets.MagicPixel?.Value is not { IsDisposed: false } pixel)
			return 0;
		EnsureQuadGpuBuffers(graphics, count);
		VertexPositionColorTexture[] verts = EnsureQuadVertexArray(ref _sharpVertices, ref _sharpVerticesGeometryCount, count);
		Viewport viewport = graphics.Viewport;
		Rectangle scissor = graphics.ScissorRectangle;
		BlendState previousBlend = graphics.BlendState;
		DepthStencilState previousDepth = graphics.DepthStencilState;
		RasterizerState previousRaster = graphics.RasterizerState;
		SamplerState previousSampler = graphics.SamplerStates[0];
		Texture previousTexture = graphics.Textures[0];
		IndexBuffer previousIndices = graphics.Indices;
		VertexBufferBinding[] previousVertices = graphics.GetVertexBuffers();
		EffectTechnique technique = shader.CurrentTechnique;
		var handles = SpritePixelFilter.GetHandles(shader);
		EffectParameter matrix = handles.Matrix;
		Matrix previousMatrix = matrix.GetValueMatrix();
		double submitMs = 0;
		try {
			Viewport target = stage.Viewport;
			target.X += offsetX;
			target.Y += offsetY;
			Rectangle clip = stage.Scissor;
			clip.Offset(offsetX, offsetY);
			graphics.Viewport = target;
			graphics.ScissorRectangle = clip;
			shader.CurrentTechnique = pass == Pass.Coverage ? handles.Coverage : handles.PixelArt;
			SpritePixelFilter.SetTransform(shader, stage.Transform, stage.Viewport);
			graphics.BlendState = pass == Pass.Coverage ? Coverage : pass == Pass.Erase ? EraseAlbedo :
				SpriteRenderer.ParticleAdditiveBlend;
			graphics.DepthStencilState = DepthStencilState.None;
			graphics.RasterizerState = stage.Rasterizer;
			graphics.SamplerStates[0] = stage.Sampler;
			graphics.Textures[0] = pixel;

			const float scaleY = NoitaScale.Px;
			int totalVerts = count * 4;
			bool canReuseGeometry = pass == Pass.Albedo && listStart == 0 && _sharpVerticesGeometryCount == list.Count;
			if (pass == Pass.Coverage && listStart == 0)
				_sharpVerticesGeometryCount = count;
			else if (!canReuseGeometry)
				_sharpVerticesGeometryCount = 0;
			if (pass == Pass.HostLit) {
				ReadOnlySpan<SharpParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				Vector2 screen = Main.screenPosition;
				LightCacheSlot[] lightCache = _sharpLightCache ??= new LightCacheSlot[2048];
				if (++_sharpLightCachePass == 0) {
					Array.Clear(lightCache);
					_sharpLightCachePass = 1;
				}
				int lightPass = _sharpLightCachePass;
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					ref readonly SharpParticleSubmission s = ref sprites[i];
					float wx = s.X + screen.X, wy = s.Y + screen.Y;
					int qx = (int)wx >> 3, qy = (int)wy >> 3;
					int slot = ((qx * 73856093) ^ (qy * 19349663)) & 2047;
					ref LightCacheSlot entry = ref lightCache[slot];
					Color light;
					if (entry.Pass == lightPass && entry.QX == qx && entry.QY == qy) {
						light = entry.Light;
					}
					else {
						light = WorldLight.At(new Vector2(wx, wy));
						entry.QX = qx;
						entry.QY = qy;
						entry.Pass = lightPass;
						entry.Light = light;
					}
					Color c = s.Tint.MultiplyRGB(light);
					c.A = s.Tint.A;
					WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, c);
					vi += 4;
				}
			}
			else if (count >= 4096) {
				const int SharpParallelChunk = 2048;
				int chunks = (count + SharpParallelChunk - 1) / SharpParallelChunk;
				if (canReuseGeometry) {
					Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
						int cStart = chunkIdx * SharpParallelChunk;
						int cLen = Math.Min(SharpParallelChunk, count - cStart);
						ReadOnlySpan<SharpParticleSubmission> chunk = CollectionsMarshal.AsSpan(list).Slice(cStart, cLen);
						ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
						int vi = cStart * 4;
						for (int i = 0; i < chunk.Length; i++) {
							Color c = chunk[i].Tint;
							Unsafe.Add(ref baseRef, vi).Color = c;
							Unsafe.Add(ref baseRef, vi + 1).Color = c;
							Unsafe.Add(ref baseRef, vi + 2).Color = c;
							Unsafe.Add(ref baseRef, vi + 3).Color = c;
							vi += 4;
						}
					});
				}
				else {
					bool isAlbedo = pass == Pass.Albedo;
					Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
						int cStart = chunkIdx * SharpParallelChunk;
						int cLen = Math.Min(SharpParallelChunk, count - cStart);
						ReadOnlySpan<SharpParticleSubmission> chunk = CollectionsMarshal.AsSpan(list).Slice(listStart + cStart, cLen);
						ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
						int vi = cStart * 4;
						if (isAlbedo) {
							for (int i = 0; i < chunk.Length; i++) {
								ref readonly SharpParticleSubmission s = ref chunk[i];
								WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, s.Tint);
								vi += 4;
							}
						}
						else {
							for (int i = 0; i < chunk.Length; i++) {
								ref readonly SharpParticleSubmission s = ref chunk[i];
								WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, new Color(255, 0, 0, (int)s.Tint.A));
								vi += 4;
							}
						}
					});
				}
			}
			else if (canReuseGeometry) {
				ReadOnlySpan<SharpParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(0, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					Color c = sprites[i].Tint;
					Unsafe.Add(ref baseRef, vi).Color = c;
					Unsafe.Add(ref baseRef, vi + 1).Color = c;
					Unsafe.Add(ref baseRef, vi + 2).Color = c;
					Unsafe.Add(ref baseRef, vi + 3).Color = c;
					vi += 4;
				}
			}
			else if (pass == Pass.Albedo) {
				ReadOnlySpan<SharpParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					ref readonly SharpParticleSubmission s = ref sprites[i];
					WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, s.Tint);
					vi += 4;
				}
			}
			else {
				ReadOnlySpan<SharpParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					ref readonly SharpParticleSubmission s = ref sprites[i];
					WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, new Color(255, 0, 0, (int)s.Tint.A));
					vi += 4;
				}
			}

			long start = Stopwatch.GetTimestamp();
			_sharpVertexBuffer.SetData(verts, 0, totalVerts, SetDataOptions.Discard);
			graphics.SetVertexBuffer(_sharpVertexBuffer);
			graphics.Indices = _sharpIndexBuffer;
			shader.CurrentTechnique.Passes[0].Apply();
			int offset = 0;
			while (offset < count) {
				int chunkCount = Math.Min(SharpBatchQuads, count - offset);
				graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, offset * 4, 0, chunkCount * 4, 0, chunkCount * 2);
				offset += chunkCount;
			}
			submitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
			return submitMs;
		}
		finally {
			shader.CurrentTechnique = technique;
			matrix.SetValue(previousMatrix);
			graphics.Viewport = viewport;
			graphics.ScissorRectangle = scissor;
			graphics.BlendState = previousBlend;
			graphics.DepthStencilState = previousDepth;
			graphics.RasterizerState = previousRaster;
			graphics.SamplerStates[0] = previousSampler;
			graphics.Textures[0] = previousTexture;
			graphics.Indices = previousIndices;
			if (previousVertices.Length == 0) graphics.SetVertexBuffer(null);
			else graphics.SetVertexBuffers(previousVertices);
		}
	}

	private double DrawMatterParticles(SpriteBatch batch, Stage stage, List<MatterParticleSubmission> list, int listStart, int count,
		Pass pass, bool isGridRear, int offsetY = 0, int offsetX = 0)
	{
		if (count == 0 || batch?.GraphicsDevice is not { IsDisposed: false } graphics ||
			stage.Shader is not { IsDisposed: false } shader || TextureAssets.MagicPixel?.Value is not { IsDisposed: false } pixel)
			return 0;
		EnsureQuadGpuBuffers(graphics, count);
		ref VertexPositionColorTexture[] vertsRef = ref (isGridRear ? ref _rearMatterVertices : ref _frontMatterVertices);
		ref int geomCountRef = ref (isGridRear ? ref _rearMatterGeometryCount : ref _frontMatterGeometryCount);
		byte blendMask = isGridRear ? _gridRearMatterBlendMask : _frontMatterBlendMask;
		VertexPositionColorTexture[] verts = EnsureQuadVertexArray(ref vertsRef, ref geomCountRef, count);
		Viewport viewport = graphics.Viewport;
		Rectangle scissor = graphics.ScissorRectangle;
		BlendState previousBlend = graphics.BlendState;
		DepthStencilState previousDepth = graphics.DepthStencilState;
		RasterizerState previousRaster = graphics.RasterizerState;
		SamplerState previousSampler = graphics.SamplerStates[0];
		Texture previousTexture = graphics.Textures[0];
		IndexBuffer previousIndices = graphics.Indices;
		VertexBufferBinding[] previousVertices = graphics.GetVertexBuffers();
		EffectTechnique technique = shader.CurrentTechnique;
		var handles = SpritePixelFilter.GetHandles(shader);
		EffectParameter matrix = handles.Matrix;
		Matrix previousMatrix = matrix.GetValueMatrix();
		try {
			Viewport target = stage.Viewport;
			target.X += offsetX;
			target.Y += offsetY;
			Rectangle clip = stage.Scissor;
			clip.Offset(offsetX, offsetY);
			graphics.Viewport = target;
			graphics.ScissorRectangle = clip;
			shader.CurrentTechnique = pass == Pass.Coverage ? handles.Coverage : handles.PixelArt;
			SpritePixelFilter.SetTransform(shader, stage.Transform, stage.Viewport);
			graphics.DepthStencilState = DepthStencilState.None;
			graphics.RasterizerState = stage.Rasterizer;
			graphics.SamplerStates[0] = stage.Sampler;
			graphics.Textures[0] = pixel;

			const float scaleY = NoitaScale.Px;
			int totalVerts = count * 4;
			bool canReuseGeometry = pass == Pass.Albedo && listStart == 0 && count == list.Count && geomCountRef == list.Count;
			if (pass == Pass.Coverage && listStart == 0 && count == list.Count)
				geomCountRef = count;
			else if (!canReuseGeometry)
				geomCountRef = 0;

			if (pass == Pass.HostLit) {
				ReadOnlySpan<MatterParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				Vector2 screen = Main.screenPosition;
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					ref readonly MatterParticleSubmission s = ref sprites[i];
					Color c = (s.Flags & MatterParticleSubmission.FlagLit) != 0
						? ScreenTarget.Light(s.Tint, new Vector2(s.X + screen.X, s.Y + screen.Y), true)
						: s.Tint;
					WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, c);
					vi += 4;
				}
			}
			else if (count >= 4096) {
				const int MatterParallelChunk = 2048;
				int chunks = (count + MatterParallelChunk - 1) / MatterParallelChunk;
				if (canReuseGeometry) {
					Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
						int cStart = chunkIdx * MatterParallelChunk;
						int cLen = Math.Min(MatterParallelChunk, count - cStart);
						ReadOnlySpan<MatterParticleSubmission> chunk = CollectionsMarshal.AsSpan(list).Slice(cStart, cLen);
						ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
						int vi = cStart * 4;
						for (int i = 0; i < chunk.Length; i++) {
							Color c = chunk[i].Tint;
							Unsafe.Add(ref baseRef, vi).Color = c;
							Unsafe.Add(ref baseRef, vi + 1).Color = c;
							Unsafe.Add(ref baseRef, vi + 2).Color = c;
							Unsafe.Add(ref baseRef, vi + 3).Color = c;
							vi += 4;
						}
					});
				}
				else {
					bool isAlbedo = pass == Pass.Albedo;
					Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
						int cStart = chunkIdx * MatterParallelChunk;
						int cLen = Math.Min(MatterParallelChunk, count - cStart);
						ReadOnlySpan<MatterParticleSubmission> chunk = CollectionsMarshal.AsSpan(list).Slice(listStart + cStart, cLen);
						ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
						int vi = cStart * 4;
						if (isAlbedo) {
							for (int i = 0; i < chunk.Length; i++) {
								ref readonly MatterParticleSubmission s = ref chunk[i];
								WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, s.Tint);
								vi += 4;
							}
						}
						else {
							for (int i = 0; i < chunk.Length; i++) {
								ref readonly MatterParticleSubmission s = ref chunk[i];
								int r = (s.Flags & MatterParticleSubmission.FlagAdditive) != 0 ? 255 : 0;
								WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, new Color(r, 0, 0, (int)s.Tint.A));
								vi += 4;
							}
						}
					});
				}
			}
			else if (canReuseGeometry) {
				ReadOnlySpan<MatterParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(0, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					Color c = sprites[i].Tint;
					Unsafe.Add(ref baseRef, vi).Color = c;
					Unsafe.Add(ref baseRef, vi + 1).Color = c;
					Unsafe.Add(ref baseRef, vi + 2).Color = c;
					Unsafe.Add(ref baseRef, vi + 3).Color = c;
					vi += 4;
				}
			}
			else if (pass == Pass.Albedo) {
				ReadOnlySpan<MatterParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					ref readonly MatterParticleSubmission s = ref sprites[i];
					WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, s.Tint);
					vi += 4;
				}
			}
			else {
				ReadOnlySpan<MatterParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				int vi = 0;
				for (int i = 0; i < sprites.Length; i++) {
					ref readonly MatterParticleSubmission s = ref sprites[i];
					int r = (s.Flags & MatterParticleSubmission.FlagAdditive) != 0 ? 255 : 0;
					WriteSharpQuad(ref baseRef, vi, s.X, s.Y, s.ScaleX, scaleY, s.Cos, s.Sin, new Color(r, 0, 0, (int)s.Tint.A));
					vi += 4;
				}
			}

			long start = Stopwatch.GetTimestamp();
			_sharpVertexBuffer.SetData(verts, 0, totalVerts, SetDataOptions.Discard);
			graphics.SetVertexBuffer(_sharpVertexBuffer);
			graphics.Indices = _sharpIndexBuffer;
			if (pass == Pass.Coverage || pass == Pass.Erase) {
				graphics.BlendState = pass == Pass.Coverage ? Coverage : EraseAlbedo;
				shader.CurrentTechnique.Passes[0].Apply();
				int offset = 0;
				while (offset < count) {
					int chunkCount = Math.Min(SharpBatchQuads, count - offset);
					graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, offset * 4, 0, chunkCount * 4, 0, chunkCount * 2);
					offset += chunkCount;
				}
			}
			else if (blendMask is 1 or 2) {
				graphics.BlendState = blendMask == 2 ? SpriteRenderer.ParticleAdditiveBlend : BlendState.AlphaBlend;
				shader.CurrentTechnique.Passes[0].Apply();
				int offset = 0;
				while (offset < count) {
					int chunkCount = Math.Min(SharpBatchQuads, count - offset);
					graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, offset * 4, 0, chunkCount * 4, 0, chunkCount * 2);
					offset += chunkCount;
				}
			}
			else {
				shader.CurrentTechnique.Passes[0].Apply();
				ReadOnlySpan<MatterParticleSubmission> sprites = CollectionsMarshal.AsSpan(list).Slice(listStart, count);
				for (int runStart = 0; runStart < count;) {
					bool additive = (sprites[runStart].Flags & MatterParticleSubmission.FlagAdditive) != 0;
					int runEnd = runStart + 1;
					while (runEnd < count && ((sprites[runEnd].Flags & MatterParticleSubmission.FlagAdditive) != 0) == additive)
						runEnd++;
					graphics.BlendState = additive ? SpriteRenderer.ParticleAdditiveBlend : BlendState.AlphaBlend;
					int offset = runStart;
					while (offset < runEnd) {
						int chunkCount = Math.Min(SharpBatchQuads, runEnd - offset);
						graphics.DrawIndexedPrimitives(PrimitiveType.TriangleList, offset * 4, 0, chunkCount * 4, 0, chunkCount * 2);
						offset += chunkCount;
					}
					runStart = runEnd;
				}
			}
			return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		}
		finally {
			shader.CurrentTechnique = technique;
			matrix.SetValue(previousMatrix);
			graphics.Viewport = viewport;
			graphics.ScissorRectangle = scissor;
			graphics.BlendState = previousBlend;
			graphics.DepthStencilState = previousDepth;
			graphics.RasterizerState = previousRaster;
			graphics.SamplerStates[0] = previousSampler;
			graphics.Textures[0] = previousTexture;
			graphics.Indices = previousIndices;
			if (previousVertices.Length == 0) graphics.SetVertexBuffer(null);
			else graphics.SetVertexBuffers(previousVertices);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void WriteSharpQuad(ref VertexPositionColorTexture baseRef, int vi, float x, float y, float w, float h, float cos, float sin, Color color)
	{
		ref VertexPositionColorTexture v0 = ref Unsafe.Add(ref baseRef, vi);
		v0.Color = color;
		v0.TextureCoordinate.X = 0f;
		v0.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture v1 = ref Unsafe.Add(ref baseRef, vi + 1);
		v1.Color = color;
		v1.TextureCoordinate.X = 1f;
		v1.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture v2 = ref Unsafe.Add(ref baseRef, vi + 2);
		v2.Color = color;
		v2.TextureCoordinate.X = 1f;
		v2.TextureCoordinate.Y = 1f;
		ref VertexPositionColorTexture v3 = ref Unsafe.Add(ref baseRef, vi + 3);
		v3.Color = color;
		v3.TextureCoordinate.X = 0f;
		v3.TextureCoordinate.Y = 1f;
		if (sin == 0f && cos == 1f) {
			v0.Position.X = x; v0.Position.Y = y; v0.Position.Z = 0f;
			v1.Position.X = x + w; v1.Position.Y = y; v1.Position.Z = 0f;
			v2.Position.X = x + w; v2.Position.Y = y + h; v2.Position.Z = 0f;
			v3.Position.X = x; v3.Position.Y = y + h; v3.Position.Z = 0f;
			return;
		}
		float wx = w * cos, wy = w * sin;
		float hx = -h * sin, hy = h * cos;
		v0.Position.X = x; v0.Position.Y = y; v0.Position.Z = 0f;
		v1.Position.X = x + wx; v1.Position.Y = y + wy; v1.Position.Z = 0f;
		v2.Position.X = x + wx + hx; v2.Position.Y = y + wy + hy; v2.Position.Z = 0f;
		v3.Position.X = x + hx; v3.Position.Y = y + hy; v3.Position.Z = 0f;
	}

	private static void DrawAlbedoRuns(SpriteBatch batch, Stage stage, ReadOnlySpan<Submission> sprites, Pass pass, int offsetY = 0, int offsetX = 0)
	{
		for (int i = 0; i < sprites.Length;) {
			int start = i++;
			while (i < sprites.Length && sprites[i].Additive == sprites[start].Additive && sprites[i].Premultiplied == sprites[start].Premultiplied) i++;
			Draw(batch, stage, sprites[start..i], pass, offsetY, offsetX);
		}
	}

	internal void SetCache(HostCacheLayer layer, Texture2D texture, Vector2 position, Matrix transform, Rectangle scissor,
		RasterizerState rasterizer, SamplerState sampler)
	{
		_caches[(int)layer] = new(texture, position, transform, scissor, rasterizer, sampler);
		_cacheMask |= 1 << (int)layer;
	}

	private static double DrawCacheProjection(SpriteBatch batch, CacheProjection mask)
	{
		GraphicsDevice graphics = batch.GraphicsDevice;
		Rectangle previous = graphics.ScissorRectangle;
		try {
			graphics.ScissorRectangle = mask.Scissor;
			batch.Begin(SpriteSortMode.Deferred, Coverage, mask.Sampler, DepthStencilState.None, mask.Rasterizer, null, mask.Transform);
			long start;
			try { batch.Draw(mask.Texture, mask.Position, Color.White); }
			finally {
				start = Stopwatch.GetTimestamp();
				batch.End();
			}
			return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		}
		finally { graphics.ScissorRectangle = previous; }
	}


	internal static (double LiquidMs, double SpriteMs) Warm(SpriteBatch batch, Effect shader, Texture2D pixel)
	{
		GraphicsDevice graphics = batch.GraphicsDevice;
		batch.Begin(SpriteSortMode.Deferred, LiquidRed, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
		long start;
		try { batch.Draw(pixel, Vector2.Zero, Color.White); }
		finally {
			start = Stopwatch.GetTimestamp();
			batch.End();
		}
		double liquidMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		var stage = new Stage(shader, Matrix.Identity, graphics.Viewport, graphics.ScissorRectangle, Main.Rasterizer, SamplerState.PointClamp);
		return (liquidMs, Draw(batch, stage, [new(pixel, pixel.Bounds, Vector2.Zero, 0f, Vector2.Zero,
			Vector2.One, SpriteEffects.None, 0f, Color.Red)]));
	}

	private static double Draw(SpriteBatch batch, Stage stage, ReadOnlySpan<Submission> sprites, Pass pass = Pass.Coverage, int offsetY = 0, int offsetX = 0)
	{
		GraphicsDevice graphics = batch.GraphicsDevice;
		Viewport viewport = graphics.Viewport;
		Rectangle scissor = graphics.ScissorRectangle;
		EffectTechnique technique = stage.Shader.CurrentTechnique;
		var handles = SpritePixelFilter.GetHandles(stage.Shader);
		EffectParameter matrix = handles.Matrix;
		Matrix previousMatrix = matrix.GetValueMatrix();
		try {
			Viewport target = stage.Viewport;
			target.X += offsetX;
			target.Y += offsetY;
			Rectangle clip = stage.Scissor;
			clip.Offset(offsetX, offsetY);
			graphics.Viewport = target;
			graphics.ScissorRectangle = clip;
			stage.Shader.CurrentTechnique = pass == Pass.Coverage ? handles.Coverage : handles.PixelArt;
			SpritePixelFilter.SetTransform(stage.Shader, stage.Transform, stage.Viewport);
			batch.Begin(SpriteSortMode.Deferred, pass == Pass.Coverage ? Coverage : pass == Pass.Erase ? EraseAlbedo :
				sprites[0].Additive ? sprites[0].Premultiplied ? SpriteRenderer.AdditiveBlend : SpriteRenderer.ParticleAdditiveBlend : BlendState.AlphaBlend, stage.Sampler, DepthStencilState.None,
				stage.Rasterizer, stage.Shader, stage.Transform);
			long start;
			try {
				if (pass == Pass.HostLit) {
					Vector2 screen = Main.screenPosition;
					for (int i = 0; i < sprites.Length; i++) {
						ref readonly Submission s = ref sprites[i];
						Color color = s.Lit ? ScreenTarget.Light(s.Tint, s.Position + screen, true) : s.Tint;
						batch.Draw(s.Texture, s.Position, s.Source, color, s.Rotation, s.Origin, s.Scale, s.Effects, s.Depth);
					}
				}
				else if (pass == Pass.Albedo) {
					for (int i = 0; i < sprites.Length; i++) {
						ref readonly Submission s = ref sprites[i];
						batch.Draw(s.Texture, s.Position, s.Source, s.Tint, s.Rotation, s.Origin, s.Scale, s.Effects, s.Depth);
					}
				}
				else {
					for (int i = 0; i < sprites.Length; i++) {
						ref readonly Submission s = ref sprites[i];
						batch.Draw(s.Texture, s.Position, s.Source, s.MaskTint, s.Rotation, s.Origin, s.Scale, s.Effects, s.Depth);
					}
				}
			}
			finally {
				start = Stopwatch.GetTimestamp();
				batch.End();
			}
			return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		}
		finally {
			stage.Shader.CurrentTechnique = technique;
			matrix.SetValue(previousMatrix);
			graphics.Viewport = viewport;
			graphics.ScissorRectangle = scissor;
		}
	}
}
