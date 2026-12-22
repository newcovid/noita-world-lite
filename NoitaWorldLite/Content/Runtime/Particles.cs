using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.GameContent;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Cosmetic material particles are a pixel or an oriented streak one Noita pixel wide.
/// Positions/velocities are kept in Terraria world pixels / ticks.
/// </summary>
public sealed class Particles
{
	public const int Max = CellParticles.NativePoolLimit;

	private const ushort FlagGlow = 1 << 0;
	private const ushort FlagFade = 1 << 1;
	private const ushort FlagCollide = 1 << 2;
	private const ushort FlagDrawLong = 1 << 3;
	private const ushort FlagDrawOnGrid = 1 << 4;
	private const ushort FlagNoitaAlpha = 1 << 5;
	private const ushort FlagFungalSurface = 1 << 6;
	private const ushort FlagContinuous = 1 << 7;
	private const ushort FlagKeepBirthFrame = 1 << 8;
	private const ushort FlagSurfaceMaterial = 1 << 9;
	private const ushort FlagNativeSlot = 1 << 10;
	private const ushort FlagBounces = 1 << 11;
	private const byte ParallelStepOk = 0;
	private const byte ParallelStepDead = 1;
	private const byte ParallelStepSerial = 2;

	internal struct P
	{
		public Vector2 Pos, PrevPos, Vel, Previous, LastCell;
		public Color Color;
		public float Life, MaxLife, Gravity, GravityX, Drag;
		// Native alpha advances independently; contact may replace Life without changing alpha or its speed.
		public float Alpha, AlphaSpeed;
		/// <summary>Its emitter's airflow_force (Noita px/s added a frame) and airflow_scale (<see cref="Core.Cells.Airflow"/>).</summary>
		public float AirForce, AirScale;
		public int StampIndex;
		public int BucketSlot;
		public ushort Flags;
		/// <summary>Authored material glow weight (0..1000; 255 = standard full glow).</summary>
		public ushort GlowWeight;
		/// <summary>Its emitter's attractor slot + 1 (0: none).</summary>
		public short Pull;
		public GridParticleAppearance Appearance;
		public byte CellType;

		public readonly bool Glow => (Flags & FlagGlow) != 0;
		public readonly bool Fade => (Flags & FlagFade) != 0;
		public readonly bool Collide => (Flags & FlagCollide) != 0;
		public readonly bool DrawLong => (Flags & FlagDrawLong) != 0;
		public readonly bool DrawOnGrid => (Flags & FlagDrawOnGrid) != 0;
		public readonly bool NoitaAlpha => (Flags & FlagNoitaAlpha) != 0;
		public readonly bool FungalSurface => (Flags & FlagFungalSurface) != 0;
		public readonly bool Continuous => (Flags & FlagContinuous) != 0;
		public readonly bool KeepBirthFrame => (Flags & FlagKeepBirthFrame) != 0;
		public readonly bool SurfaceMaterial => (Flags & FlagSurfaceMaterial) != 0;
		public readonly bool NativeSlot => (Flags & FlagNativeSlot) != 0;
		public readonly bool Bounces => (Flags & FlagBounces) != 0;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void SetFlag(ushort mask, bool value)
		{
			if (value) Flags |= mask;
			else Flags &= unchecked((ushort)~mask);
		}
	}

	private P[] _p = new P[1024];
	private List<CastStamp> _stamps;
	private Stack<int> _freeStampSlots;
	private int[] _rearIndices = new int[64];
	private int[] _haloIndices = new int[64];
	private int[] _additiveIndices = new int[64];
	private int _count, _rearCount, _haloCount, _additiveCount, _rearAdditiveCount, _nativeSlots;
	private CosmeticPoolCadence _cadence = CosmeticPoolCadence.Initial;
	private CellWorld _nativeSlotWorld;
	private readonly Func<float, float, float> _slotRandom;
	private static readonly Func<float, float, float> CachedContactRandom = ContactRandom;
	private static readonly Func<int, int, byte> CachedCellTypeAt = Cells.ParticleContactGrid.CellTypeAt;
	private ulong _emissionFrame = ulong.MaxValue;
	private Rectangle _emissionView;
	private uint _batchCacheFrame = uint.MaxValue;
	private bool _batchCacheSimulating, _batchCacheKeepBirthFrame, _batchCacheHasCastEvent;
	private byte _satCacheMask;
	private CellWorld _batchCacheCells;
	private Core.Cells.CellParticles _batchCachePoolCells;
	private Rectangle _batchCacheEmissionView;
	private int _batchCacheCellCount = -1, _batchCachePoolMax, _batchCacheOther0, _batchCacheOther1, _batchCacheOther2;
	private Cells.ParticleContactGrid.OwnerSamples _ownerSamples;
	private Cells.ParticleContactGrid.WorldSamples _worldSamples;
	// attractor slots: where each pulls to (world px) and its attractor_force
	private readonly List<(Vector2 At, float Force)> _attractors = new();

	public Particles() => _slotRandom = ContactSlotRandom;

	/// <summary>A new attractor slot for an emitter with attractor_force (<see cref="Core.Cells.CellParticles.NewAttractor"/>).</summary>
	public short NewAttractor()
	{
		_attractors.Add(default);
		return (short)(_attractors.Count - 1);
	}

	/// <summary>Where slot <paramref name="id"/> pulls to (world px) and how hard (attractor_force).</summary>
	public void SetAttractor(short id, Vector2 at, float force)
	{
		if (id >= 0 && id < _attractors.Count)
			_attractors[id] = (at, force);
	}

	public int Count => _count;
	internal bool HasActive => _count != 0 || Fire.Count != 0;
	internal ulong UpdatedFrame => _cadence.LastUpdateFrame;
	internal ulong NativeUpdatedFrame => _cadence.LastNativeUpdateFrame;
	internal ulong UpdateCount => _cadence.UpdateCount;
	internal ulong UnfocusedUpdateCount => _cadence.UnfocusedUpdateCount;
	internal float RemainingLife(int i) => _p[i].Life;
	internal float MaxLifeOf(int i) => _p[i].MaxLife;
	internal bool HasCastStamp(int i) => _p[i].StampIndex >= 0;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int AllocStamp(CastStamp stamp)
	{
		if (stamp == null) return -1;
		if (_freeStampSlots is { Count: > 0 }) {
			int idx = _freeStampSlots.Pop();
			_stamps[idx] = stamp;
			return idx;
		}
		_stamps ??= new();
		_stamps.Add(stamp);
		return _stamps.Count - 1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void ReleaseStamp(int stampIndex)
	{
		if (stampIndex < 0) return;
		_stamps[stampIndex] = null;
		(_freeStampSlots ??= new()).Push(stampIndex);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool IsStampHidden(int stampIndex) => stampIndex >= 0 && _stamps[stampIndex]?.Hidden == true;
	internal bool IsNativeSlot(int i) => _p[i].NativeSlot;
	internal int CountInPool(GridParticleAppearance appearance) => GridParticleGlow.PoolIndex(appearance) switch {
		1 => _rearCount,
		2 => _haloCount,
		_ => _count - _rearCount - _haloCount,
	};
	internal bool HasRear => _rearCount != 0;
	internal bool HasAdditiveWork(bool hasRearStage) => hasRearStage ? _additiveCount != 0 : (_additiveCount != 0 || _rearAdditiveCount != 0);
	internal bool HasTemporalGlow => _haloCount != 0 || Fire.Count != 0;

	/// <summary>Where live particle <paramref name="i"/> (below <see cref="Count"/>) is, Terraria world px (tests).</summary>
	public Vector2 Position(int i) => _p[i].Pos;

	/// <summary>Live particle <paramref name="i"/>'s colour (tests).</summary>
	public Color ColorOf(int i) => _p[i].Color;

	/// <summary>A server's: emissions also go to the clients around (<see cref="Multiplayer.CosmeticReplica"/>).</summary>
	public List<ParticleShot> Forward;
	public readonly List<Core.Cells.FireParticles.Record> FireForward = new();
	public bool ForwardFire = true;

	/// <param name="pull">Its emitter's attractor slot (<see cref="NewAttractor"/>), −1 for none.</param>
	/// <param name="noitaAlpha"> The colour's alpha is where the particle's alpha starts, as Noita's particles take it
	/// from their colour (a particle emitter's); with <paramref name="fade"/> it falls by 1 / lifetime a second (alpha
	/// speed −1 / lifetime, alpha += speed × dt, clamped to 0..1). </param>
	public void Emit(Vector2 pos, Vector2 vel, Color color, float lifeTicks, float gravity = 0, bool glow = false, bool fade = true,
		float drag = 0, bool collide = true, float airForce = 0, float airScale = 1, short pull = -1, bool noitaAlpha = false,
		bool drawLong = false, bool drawOnGrid = false, GridParticleAppearance appearance = GridParticleAppearance.Front,
		bool fungalSurface = false, bool continuous = false, byte cellType = 0, CastStamp replica = null, uint elapsed = 0)
	{
		var stamp = replica ?? (Main.netMode == Terraria.ID.NetmodeID.SinglePlayer || !CastEvents.Current.HasValue
			? null : CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: Forward == null));
		if (!noitaAlpha)
			appearance = GridParticleAppearance.Front;
		if (lifeTicks <= elapsed || !CanEmitMaterial(pos, appearance, noitaAlpha && collide && !fungalSurface))
			return;
		if (replica != null && !CastPredictionBridge.Formal(replica)) return;
		Add(pos, vel, color, lifeTicks, gravity, glow, fade, drag, collide, airForce, airScale, pull, noitaAlpha, drawLong,
			drawOnGrid, appearance, fungalSurface, continuous, cellType, stamp, replica != null, elapsed,
			glowWeight: MaterialGlowWeightByColor(color.PackedValue));
	}

	internal bool Replay(ParticleShot shot, uint elapsed)
	{
		Vector2 position = new(shot.X, shot.Y);
		byte flags = shot.Flags;
		bool nativeAlpha = (flags & ParticleShot.NoitaAlpha) != 0;
		bool collide = (flags & ParticleShot.Collide) != 0;
		float age = shot.NativeSlot ? elapsed * (WorldScale.NoitaEntityDelta * NoitaScale.TicksPerSecondF) : elapsed;
		if (shot.Life <= age || !CastPredictionBridge.Formal(shot.Stamp) ||
			!CanEmitMaterial(position, shot.Appearance, nativeAlpha && collide)) return false;
		if (shot.NativeSlot) _nativeSlotWorld = Multiplayer.ClientMatter.World;
		return Add(position, new(shot.VX, shot.VY), new Color { PackedValue = shot.Color }, shot.Life, shot.Gravity,
			(flags & ParticleShot.Glow) != 0, (flags & ParticleShot.Fade) != 0, shot.Drag, collide, shot.AirForce,
			shot.AirScale, -1, nativeAlpha, (flags & ParticleShot.DrawLong) != 0, (flags & ParticleShot.DrawOnGrid) != 0,
			shot.Appearance, false, shot.Continuous, shot.CellType, shot.Stamp, fromReplica: true, elapsed: elapsed, nativeSlot: shot.NativeSlot,
			glowWeight: MaterialGlowWeightByColor(shot.Color));
	}

	// The native constructor reserves capacity at the unshifted origin before sampling a lifetime.
	internal void EmitAdmittedMaterial(Vector2 pos, Vector2 vel, Color color, float lifeTicks, float gravity, bool glow,
		bool fade, bool collide, bool drawLong, bool drawOnGrid, GridParticleAppearance appearance, byte cellType)
	{
		var stamp = Main.netMode == Terraria.ID.NetmodeID.SinglePlayer
			? null : CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: Forward == null);
		Add(pos, vel, color, lifeTicks, gravity, glow, fade, 0f, collide, 0f, 1f, -1, true, drawLong, drawOnGrid,
			appearance, false, false, cellType, stamp, fromReplica: false, elapsed: 0,
			keepBirthFrame: !_cadence.HasUpdated(Main.GameUpdateCount));
	}

	internal void EmitAuthoredCosmetic(CellWorld cells, EmitterSpec spec, Vector2 position, Vector2 velocity, short pull)
	{
		bool collide = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
		if (!CanEmitMaterial(position, spec.ParticleAppearance, collide) ||
			(spec.Flags & EmitterSpec.P.OnlyInEmpty) != 0 && !Cells.Matter.Empty(position)) return;
		float[] v = spec.Values;
		// The slot constructor consumes its own stream. The native pass subsequently sets the authored raster flag.
		var (life, _) = Core.Physics.BodyImpactSplash.RollAppearance(ref cells.MaterialParticleRandom,
			v[EmitterSpec.P.LifeMin], v[EmitterSpec.P.LifeMax]);
		var stamp = Main.netMode == Terraria.ID.NetmodeID.SinglePlayer
			? null : CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: Forward == null);
		_nativeSlotWorld = cells;
		uint color = spec.Color;
		if (spec.TextureMaterial != 0) {
			// The native pass truncates the raw position before the native pass samples the material texture.
			Vector2 raw = NoitaScale.FromWorld(position);
			color = Cells.MatterRenderer.CellColor(spec.TextureMaterial, (int)raw.X, (int)raw.Y);
		}
		Add(position, NoitaScale.VelToWorld(velocity), new Color { PackedValue = color }, NoitaScale.SecondsToTicks(life),
			v[EmitterSpec.P.Gravity], (spec.Flags & EmitterSpec.P.Glow) != 0, (spec.Flags & EmitterSpec.P.Fade) != 0,
			v[EmitterSpec.P.Drag], collide, v[EmitterSpec.P.AirForce], v[EmitterSpec.P.AirScale], pull, true,
			(spec.Raster & ParticleShot.DrawLong) != 0, (spec.Raster & ParticleShot.DrawOnGrid) != 0,
			spec.ParticleAppearance, false, false, spec.CellType, stamp, fromReplica: false, elapsed: 0, nativeSlot: true,
			glowWeight: ResolveSpecGlowWeight(spec, color));
	}

	private void EnsureBatchCache(CellWorld cells, bool hasCastEvent)
	{
		uint frame = Main.GameUpdateCount;
		bool sim = TerrainPrediction.Simulating;
		if (_batchCacheFrame != frame || _batchCacheSimulating != sim || _batchCacheHasCastEvent != hasCastEvent || !ReferenceEquals(cells, _batchCacheCells)) {
			_batchCacheFrame = frame;
			_batchCacheSimulating = sim;
			_batchCacheHasCastEvent = hasCastEvent;
			_batchCacheCells = cells;
			_batchCachePoolCells = (hasCastEvent && !Main.dedServ ? CastPredictionBridge.PrivateMatter?.Invoke() : null)?.Particles ??
				(cells ?? Multiplayer.ClientMatter.World)?.Particles;
			_batchCacheEmissionView = Main.dedServ ? default : EmissionView();
			_batchCacheKeepBirthFrame = !_cadence.HasUpdatedNative(frame);
			_batchCacheCellCount = -1;
			_satCacheMask = 0;
		}
		var poolCells = _batchCachePoolCells;
		int cellCount = poolCells?.Count ?? 0;
		if (_batchCacheCellCount != cellCount) {
			_batchCacheCellCount = cellCount;
			_batchCachePoolMax = poolCells?.Max ?? Max;
			_satCacheMask = 0;
			if (poolCells != null) {
				_batchCacheOther0 = poolCells.CountInPool(GridParticleAppearance.Front);
				_batchCacheOther1 = poolCells.CountInPool(GridParticleAppearance.Rear);
				_batchCacheOther2 = poolCells.CountInPool(GridParticleAppearance.Glow);
			}
			else
				_batchCacheOther0 = _batchCacheOther1 = _batchCacheOther2 = 0;
		}
	}

	internal bool CurrentKeepBirthFrame(uint frame) => !_cadence.HasUpdatedNative(frame);

	internal void GetPoolRemainingCapacities(CellWorld cells, out int rem0, out int rem1, out int rem2)
	{
		EnsureBatchCache(cells, hasCastEvent: false);
		int max = _batchCachePoolMax;
		rem0 = Math.Max(0, max - _batchCacheOther0 - (_count - _rearCount - _haloCount));
		rem1 = Math.Max(0, max - _batchCacheOther1 - _rearCount);
		rem2 = Math.Max(0, max - _batchCacheOther2 - _haloCount);
	}

	internal readonly struct AuthoredStagedTemplate
	{
		private readonly float _lifeMin, _lifeMax, _gravity, _drag, _airForce, _airScale, _baseAlpha;
		private readonly uint _baseColor;
		private readonly ushort _textureMaterial, _flags, _glowWeight;
		private readonly bool _fade, _hasSpecGlow;
		private readonly GridParticleAppearance _appearance;
		private readonly byte _cellType;

		internal AuthoredStagedTemplate(EmitterSpec spec, bool keepBirthFrame)
		{
			float[] v = spec.Values;
			_lifeMin = v[EmitterSpec.P.LifeMin];
			_lifeMax = v[EmitterSpec.P.LifeMax];
			_gravity = v[EmitterSpec.P.Gravity];
			_drag = v[EmitterSpec.P.Drag];
			_airForce = v[EmitterSpec.P.AirForce];
			_airScale = v[EmitterSpec.P.AirScale];
			_baseColor = spec.Color;
			_textureMaterial = spec.TextureMaterial;
			_appearance = spec.ParticleAppearance;
			_cellType = spec.CellType;
			_fade = (spec.Flags & EmitterSpec.P.Fade) != 0;
			bool glow = (spec.Flags & EmitterSpec.P.Glow) != 0;
			bool collide = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
			bool drawLong = (spec.Raster & ParticleShot.DrawLong) != 0;
			bool drawOnGrid = (spec.Raster & ParticleShot.DrawOnGrid) != 0;
			_flags = (ushort)(FlagNoitaAlpha | FlagNativeSlot |
				(glow ? FlagGlow : 0) |
				(_fade ? FlagFade : 0) |
				(collide ? FlagCollide : 0) |
				(drawLong ? FlagDrawLong : 0) |
				(drawOnGrid ? FlagDrawOnGrid : 0) |
				(keepBirthFrame ? FlagKeepBirthFrame : 0) |
				(spec.CellType != 1 ? FlagBounces : 0));
			_hasSpecGlow = spec.HasGlowWeight;
			_glowWeight = _hasSpecGlow ? spec.GlowWeight : (_textureMaterial == 0 ? MaterialGlowWeightByColor(_baseColor) : (ushort)255);
			_baseAlpha = new Color { PackedValue = _baseColor }.A / 255f;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal void Build(float noitaX, float noitaY, float velNoitaX, float velNoitaY, ref double particleRandom, out P particle)
		{
			var (life, _) = Core.Physics.BodyImpactSplash.RollAppearance(ref particleRandom, _lifeMin, _lifeMax);
			uint color;
			ushort glowWeight;
			float alpha;
			if (_textureMaterial != 0) {
				color = Cells.MatterRenderer.CellColor(_textureMaterial, (int)noitaX, (int)noitaY);
				glowWeight = _hasSpecGlow ? _glowWeight : MaterialGlowWeightByColor(color);
				alpha = new Color { PackedValue = color }.A / 255f;
			}
			else {
				color = _baseColor;
				glowWeight = _glowWeight;
				alpha = _baseAlpha;
			}
			Vector2 pos = new(noitaX * NoitaScale.Px + NoitaScale.Px * .5f, noitaY * NoitaScale.Px + NoitaScale.Px * .5f);
			Vector2 vel = new(velNoitaX * (NoitaScale.Px * NoitaScale.Dt), velNoitaY * (NoitaScale.Px * NoitaScale.Dt));
			float lifeTicks = NoitaScale.SecondsToTicks(life);
			particle = new P {
				StampIndex = -1,
				Pos = pos, PrevPos = pos, Vel = vel, Color = new Color { PackedValue = color },
				Life = lifeTicks, MaxLife = lifeTicks,
				Gravity = _gravity, Drag = _drag, AirForce = _airForce, AirScale = _airScale, Flags = _flags,
				GlowWeight = glowWeight,
				Previous = pos, Appearance = _appearance, LastCell = pos, CellType = _cellType,
				Alpha = alpha, AlphaSpeed = _fade ? -1f / (lifeTicks / NoitaScale.TicksPerSecondF) : 0f,
				Pull = 0,
			};
		}
	}

	internal static void BuildAuthoredStagedParticle(EmitterSpec spec, float noitaX, float noitaY, float velNoitaX, float velNoitaY,
		bool keepBirthFrame, ref double particleRandom, out P particle)
	{
		var template = new AuthoredStagedTemplate(spec, keepBirthFrame);
		template.Build(noitaX, noitaY, velNoitaX, velNoitaY, ref particleRandom, out particle);
	}

	internal int AppendStagedParticles(CellWorld cells, List<P>[] chunkBuffers, int chunkCount)
	{
		GetPoolRemainingCapacities(cells, out int rem0, out int rem1, out int rem2);
		int totalStaged = 0;
		for (int c = 0; c < chunkCount; c++)
			totalStaged += chunkBuffers[c].Count;
		int maxAdmit = (int)Math.Min(totalStaged, (long)rem0 + rem1 + rem2);
		if (maxAdmit > 0 && _count + maxAdmit > _p.Length) {
			int newLen = _p.Length;
			while (newLen < _count + maxAdmit) newLen *= 2;
			Array.Resize(ref _p, newLen);
		}
		int totalAdmitted = 0;
		for (int c = 0; c < chunkCount; c++) {
			List<P> list = chunkBuffers[c];
			int n = list.Count;
			if (n == 0) continue;
			var span = CollectionsMarshal.AsSpan(list);
			for (int i = 0; i < span.Length; i++) {
				ref readonly P p = ref span[i];
				int poolIdx = GridParticleGlow.PoolIndex(p.Appearance);
				if (poolIdx == 1) {
					if (rem1 <= 0) continue;
					rem1--;
				}
				else if (poolIdx == 2) {
					if (rem2 <= 0) continue;
					rem2--;
				}
				else {
					if (rem0 <= 0) continue;
					rem0--;
				}
				int index = _count++;
				_p[index] = p;
				_nativeSlots++;
				AddBucketEntry(index, p.Appearance, p.Glow);
				totalAdmitted++;
			}
			list.Clear();
		}
		if (totalAdmitted > 0)
			_nativeSlotWorld = cells;
		byte satMask = 0;
		if (rem0 <= 0) satMask |= 1;
		if (rem1 <= 0) satMask |= 2;
		if (rem2 <= 0) satMask |= 4;
		_satCacheMask = satMask;
		return totalAdmitted;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal byte GetAuthoredSaturatedPoolMask(CellWorld cells)
	{
		bool hasCastEvent = Main.netMode != Terraria.ID.NetmodeID.SinglePlayer && CastEvents.Current.HasValue;
		EnsureBatchCache(cells, hasCastEvent);
		int max = _batchCachePoolMax;
		byte mask = 0;
		if (_batchCacheOther0 + (_count - _rearCount - _haloCount) >= max) mask |= 1;
		if (_batchCacheOther1 + _rearCount >= max) mask |= 2;
		if (_batchCacheOther2 + _haloCount >= max) mask |= 4;
		if (!hasCastEvent)
			_satCacheMask = mask;
		return mask;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool IsAuthoredCosmeticPoolSaturated(CellWorld cells, GridParticleAppearance appearance)
	{
		bool hasCastEvent = Main.netMode != Terraria.ID.NetmodeID.SinglePlayer && CastEvents.Current.HasValue;
		int poolIdx = GridParticleGlow.PoolIndex(appearance);
		if (!hasCastEvent && (_satCacheMask & (1 << poolIdx)) != 0 &&
			_batchCacheFrame == Main.GameUpdateCount &&
			_batchCacheSimulating == TerrainPrediction.Simulating &&
			!_batchCacheHasCastEvent &&
			ReferenceEquals(cells, _batchCacheCells) &&
			(_batchCachePoolCells == null || _batchCacheCellCount == _batchCachePoolCells.Count))
			return true;
		EnsureBatchCache(cells, hasCastEvent);
		int otherCount = poolIdx == 1 ? _batchCacheOther1 : poolIdx == 2 ? _batchCacheOther2 : _batchCacheOther0;
		int ownCount = poolIdx == 1 ? _rearCount : poolIdx == 2 ? _haloCount : _count - _rearCount - _haloCount;
		if (otherCount + ownCount >= _batchCachePoolMax) {
			if (!hasCastEvent)
				_satCacheMask |= (byte)(1 << poolIdx);
			return true;
		}
		return false;
	}

	internal AuthoredCosmeticBatch BeginAuthoredCosmeticBatch(CellWorld cells, EmitterSpec spec, short pull)
	{
		bool collide = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
		bool dedServ = Main.dedServ;
		bool hasCastEvent = Main.netMode != Terraria.ID.NetmodeID.SinglePlayer && CastEvents.Current.HasValue;
		EnsureBatchCache(cells, hasCastEvent);
		GridParticleAppearance appearance = spec.ParticleAppearance;
		int poolIdx = GridParticleGlow.PoolIndex(appearance);
		int otherCount = poolIdx == 1 ? _batchCacheOther1 : poolIdx == 2 ? _batchCacheOther2 : _batchCacheOther0;
		int ownCount = poolIdx == 1 ? _rearCount : poolIdx == 2 ? _haloCount : _count - _rearCount - _haloCount;
		int remainingCapacity = _batchCachePoolMax - otherCount - ownCount;
		short validPull = (short)(pull >= 0 && pull < _attractors.Count ? pull + 1 : 0);
		return new AuthoredCosmeticBatch(this, cells, spec, validPull, remainingCapacity,
			collide && !dedServ, _batchCacheEmissionView, (spec.Flags & EmitterSpec.P.OnlyInEmpty) != 0,
			hasCastEvent, _batchCacheKeepBirthFrame, dedServ);
	}

	internal struct AuthoredCosmeticBatch
	{
		private readonly Particles _particles;
		private readonly CellWorld _cells;
		private readonly float _lifeMin, _lifeMax, _gravity, _drag, _airForce, _airScale;
		private readonly uint _color;
		private readonly ushort _textureMaterial, _glowWeight;
		private readonly GridParticleAppearance _appearance;
		private readonly byte _cellType;
		private readonly bool _glow, _fade, _collide, _drawLong, _drawOnGrid, _checkView, _onlyInEmpty, _hasCastEvent, _keepBirthFrame, _dedServ;
		private readonly bool _ownerOnly;
		private readonly short _pull;
		private readonly Rectangle _emissionView;
		private int _remainingCapacity;
		internal readonly int RemainingCapacity => _remainingCapacity;

		internal AuthoredCosmeticBatch(Particles particles, CellWorld cells, EmitterSpec spec, short pull, int remainingCapacity,
			bool checkView, Rectangle emissionView, bool onlyInEmpty, bool hasCastEvent, bool keepBirthFrame, bool dedServ)
		{
			_particles = particles;
			_cells = cells;
			float[] v = spec.Values;
			_lifeMin = v[EmitterSpec.P.LifeMin];
			_lifeMax = v[EmitterSpec.P.LifeMax];
			_gravity = v[EmitterSpec.P.Gravity];
			_drag = v[EmitterSpec.P.Drag];
			_airForce = v[EmitterSpec.P.AirForce];
			_airScale = v[EmitterSpec.P.AirScale];
			_color = spec.Color;
			_textureMaterial = spec.TextureMaterial;
			_glowWeight = ResolveSpecGlowWeight(spec, spec.Color);
			_appearance = spec.ParticleAppearance;
			_cellType = spec.CellType;
			_glow = (spec.Flags & EmitterSpec.P.Glow) != 0;
			_fade = (spec.Flags & EmitterSpec.P.Fade) != 0;
			_collide = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
			_drawLong = (spec.Raster & ParticleShot.DrawLong) != 0;
			_drawOnGrid = (spec.Raster & ParticleShot.DrawOnGrid) != 0;
			_checkView = checkView;
			_emissionView = emissionView;
			_onlyInEmpty = onlyInEmpty;
			_hasCastEvent = hasCastEvent;
			_keepBirthFrame = keepBirthFrame;
			_dedServ = dedServ;
			_pull = pull;
			_remainingCapacity = remainingCapacity;
			_ownerOnly = particles.Forward == null;
		}

		internal void EmitNoita(float noitaX, float noitaY, float velNoitaX, float velNoitaY)
		{
			if (_remainingCapacity <= 0)
				return;
			if (_checkView && !_emissionView.Contains((int)noitaX, (int)noitaY))
				return;
			if (_onlyInEmpty) {
				_cells.MaterialAt((int)MathF.Floor(noitaX), (int)MathF.Floor(noitaY), out bool occupied);
				if (occupied)
					return;
			}
			var (life, _) = Core.Physics.BodyImpactSplash.RollAppearance(ref _cells.MaterialParticleRandom, _lifeMin, _lifeMax);
			CastStamp stamp = _hasCastEvent ? CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: _ownerOnly) : null;
			_particles._nativeSlotWorld = _cells;
			uint color = _color;
			if (_textureMaterial != 0)
				color = Cells.MatterRenderer.CellColor(_textureMaterial, (int)noitaX, (int)noitaY);
			Vector2 rawPos = new(noitaX * NoitaScale.Px, noitaY * NoitaScale.Px);
			Vector2 vel = new(velNoitaX * NoitaScale.Px * NoitaScale.Dt, velNoitaY * NoitaScale.Px * NoitaScale.Dt);
			float lifeTicks = NoitaScale.SecondsToTicks(life);
			Color c = new() { PackedValue = color };
			var send = _particles.Forward ?? (_dedServ && stamp != null ? CosmeticReplica.OwnerParticles : null);
			send?.Add(new(rawPos.X, rawPos.Y, vel.X, vel.Y, color, Math.Min(lifeTicks, ushort.MaxValue), _gravity, _drag,
				(byte)((_glow ? ParticleShot.Glow : 0) | (_fade ? ParticleShot.Fade : 0) | (_collide ? ParticleShot.Collide : 0)
					| ParticleShot.NoitaAlpha | (_drawLong ? ParticleShot.DrawLong : 0) | (_drawOnGrid ? ParticleShot.DrawOnGrid : 0) | (byte)_appearance),
				_airForce, _airScale, false, _cellType, NativeSlot: true) { Stamp = stamp });
			if (stamp != null && Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
				CastPredictionBridge.Local(stamp, live: true);
			Vector2 pos = rawPos + new Vector2(NoitaScale.Px * .5f);
			if (_particles._count == _particles._p.Length)
				Array.Resize(ref _particles._p, _particles._p.Length * 2);
			_particles._nativeSlots++;
			ushort flags = (ushort)(FlagNoitaAlpha | FlagNativeSlot |
				(_glow ? FlagGlow : 0) |
				(_fade ? FlagFade : 0) |
				(_collide ? FlagCollide : 0) |
				(_drawLong ? FlagDrawLong : 0) |
				(_drawOnGrid ? FlagDrawOnGrid : 0) |
				(_keepBirthFrame ? FlagKeepBirthFrame : 0) |
				(_cellType != 1 ? FlagBounces : 0));
			int index = _particles._count++;
			_particles._p[index] = new P {
				StampIndex = _particles.AllocStamp(stamp),
				Pos = pos, PrevPos = pos, Vel = vel, Color = c, Life = lifeTicks, MaxLife = lifeTicks, Gravity = _gravity, Drag = _drag,
				AirForce = _airForce, AirScale = _airScale, Flags = flags,
				GlowWeight = _textureMaterial != 0 ? MaterialGlowWeightByColor(color) : _glowWeight,
				Previous = pos, Appearance = _appearance, LastCell = pos, CellType = _cellType,
				Alpha = c.A / 255f, AlphaSpeed = _fade ? -1f / (lifeTicks / NoitaScale.TicksPerSecondF) : 0f,
				Pull = _pull,
			};
			_particles.AddBucketEntry(index, _appearance, _glow);
			_remainingCapacity--;
		}
	}

	internal void EmitSurfaceMaterial(Vector2 pos, Vector2 velocity, Color color, float lifetime,
		GridParticleAppearance appearance, byte cellType, MaterialSurfaceEffect effect)
	{
		const float acceleration = NoitaScale.Px / NoitaScale.TicksPerSecondSquaredF;
		var stamp = Main.netMode == Terraria.ID.NetmodeID.SinglePlayer
			? null : CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: Forward == null);
		Add(pos, NoitaScale.VelToWorld(velocity), color, NoitaScale.SecondsToTicks(lifetime), effect.Gravity.Y * acceleration,
			GridParticleGlow.HasHalo(appearance), effect.Fade, effect.Drag, true, effect.AirForce, effect.AirScale, -1,
			true, effect.DrawLong, effect.DrawOnGrid, appearance, false, true, cellType, stamp, fromReplica: false, elapsed: 0);
		ref P slot = ref _p[_count - 1];
		slot.GravityX = effect.Gravity.X * acceleration;
		slot.SetFlag(FlagSurfaceMaterial, true);
		slot.SetFlag(FlagKeepBirthFrame, !_cadence.HasUpdated(Main.GameUpdateCount));
	}

	private bool Add(Vector2 pos, Vector2 vel, Color color, float lifeTicks, float gravity, bool glow, bool fade,
		float drag, bool collide, float airForce, float airScale, short pull, bool noitaAlpha, bool drawLong, bool drawOnGrid,
		GridParticleAppearance appearance, bool fungalSurface, bool continuous, byte cellType, CastStamp stamp,
		bool fromReplica, uint elapsed, bool keepBirthFrame = false, bool nativeSlot = false, ushort glowWeight = 255)
	{
		if (_count == _p.Length)
			Array.Resize(ref _p, _p.Length * 2);
		continuous &= noitaAlpha && !drawLong && !drawOnGrid;
		var send = Forward ?? (Main.dedServ && stamp != null ? CosmeticReplica.OwnerParticles : null);
		send?.Add(new(pos.X, pos.Y, vel.X, vel.Y, color.PackedValue, Math.Min(lifeTicks, ushort.MaxValue), gravity, drag,
			(byte)((glow ? ParticleShot.Glow : 0) | (fade ? ParticleShot.Fade : 0) | (collide ? ParticleShot.Collide : 0)
				| (noitaAlpha ? ParticleShot.NoitaAlpha : 0) | (drawLong ? ParticleShot.DrawLong : 0) | (drawOnGrid ? ParticleShot.DrawOnGrid : 0) | (byte)appearance),
			airForce, airScale, continuous, cellType, nativeSlot) { Stamp = stamp });
		if (!fromReplica && stamp != null) CastPredictionBridge.Local(stamp, live: true);
		if (nativeSlot) {
			// The native pass seeds both the physical position and the collision anchor half a pixel from the raw sample.
			pos += new Vector2(NoitaScale.Px * .5f);
			_nativeSlots++;
		}
		bool keepBirth = keepBirthFrame || nativeSlot && !_cadence.HasUpdatedNative(Main.GameUpdateCount);
		ushort flags = (ushort)((glow ? FlagGlow : 0) |
			(fade ? FlagFade : 0) |
			(collide ? FlagCollide : 0) |
			(drawLong ? FlagDrawLong : 0) |
			(drawOnGrid ? FlagDrawOnGrid : 0) |
			(noitaAlpha ? FlagNoitaAlpha : 0) |
			(fungalSurface ? FlagFungalSurface : 0) |
			(continuous ? FlagContinuous : 0) |
			(keepBirth ? FlagKeepBirthFrame : 0) |
			(nativeSlot ? FlagNativeSlot : 0) |
			(noitaAlpha && cellType != 1 ? FlagBounces : 0));
		int index = _count++;
		_p[index] = new P {
			StampIndex = AllocStamp(stamp),
			Pos = pos, PrevPos = pos, Vel = vel, Color = color, Life = lifeTicks, MaxLife = lifeTicks, Gravity = gravity, Drag = drag,
			AirForce = airForce, AirScale = airScale, Flags = flags, GlowWeight = glowWeight,
			Previous = pos, Appearance = appearance, LastCell = pos, CellType = cellType,
			Alpha = color.A / 255f, AlphaSpeed = noitaAlpha && fade ? -1f / (lifeTicks / NoitaScale.TicksPerSecondF) : 0,
			Pull = (short)(pull >= 0 && pull < _attractors.Count ? pull + 1 : 0),
		};
		AddBucketEntry(index, appearance, glow);
		if (elapsed > 0) {
			var bounds = Cells.ParticleContactGrid.Bounds;
			var delegateLookup = new DelegateCellLookup(CachedCellTypeAt);
			var slotRandom = new SlotRandomLookup(_nativeSlotWorld);
			for (uint age = elapsed; age > 0; age--) {
				ref var particle = ref _p[_count - 1];
				bool alive = nativeSlot
					? AdvanceAuthoredSlot(ref particle, WorldVisualClock.Seconds - age / NoitaScale.TicksPerSecondF, bounds, ref delegateLookup, slotRandom)
					: StepParticle(ref particle, (Main.GameUpdateCount - age) / (double)NoitaScale.TicksPerSecond, bounds, ref delegateLookup);
				if (alive) continue;
				RemoveAt(_count - 1);
				return false;
			}
		}
		return true;
	}

	internal DirectCosmeticBatch BeginDirectCosmeticBatch(EmitterSpec spec)
	{
		bool dedServ = Main.dedServ;
		GridParticleAppearance appearance = spec.ParticleAppearance;
		int ownCount = CountInPool(appearance);
		int otherCount = 0;
		int max = Max;
		if (!dedServ) {
			var otherCells = (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer && CastEvents.Current.HasValue
				? CastPredictionBridge.PrivateMatter?.Invoke() : null)?.Particles ??
				(Cells.MatterSystem.World ?? Multiplayer.ClientMatter.World)?.Particles;
			if (otherCells != null) {
				otherCount = otherCells.CountInPool(appearance);
				max = otherCells.Max;
			}
		}
		else if (Cells.MatterSystem.World?.Particles is { } serverCells) {
			otherCount = serverCells.CountInPool(appearance);
			max = serverCells.Max;
		}
		int remainingCapacity = Math.Min(Max - ownCount, max - ownCount - otherCount);
		bool collide = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
		return new DirectCosmeticBatch(this, spec, remainingCapacity, collide && !dedServ, dedServ ? default : EmissionView());
	}

	internal struct DirectCosmeticBatch
	{
		private readonly Particles _particles;
		private readonly Color _color;
		private readonly float _gravity, _drag, _airForce, _airScale, _alpha;
		private readonly GridParticleAppearance _appearance;
		private readonly byte _cellType;
		private readonly ushort _baseFlags, _glowWeight;
		private readonly bool _glow, _fade, _checkView, _onlyInEmpty;
		private readonly Rectangle _emissionView;
		private int _remainingCapacity;

		internal DirectCosmeticBatch(Particles particles, EmitterSpec spec, int remainingCapacity, bool checkView, Rectangle emissionView)
		{
			_particles = particles;
			_color = new Color { PackedValue = spec.Color };
			_glowWeight = ResolveSpecGlowWeight(spec, spec.Color);
			float[] v = spec.Values;
			_gravity = v[EmitterSpec.P.Gravity];
			_drag = v[EmitterSpec.P.Drag];
			_airForce = v[EmitterSpec.P.AirForce];
			_airScale = v[EmitterSpec.P.AirScale];
			_appearance = spec.ParticleAppearance;
			_cellType = spec.CellType;
			_glow = (spec.Flags & EmitterSpec.P.Glow) != 0;
			_fade = (spec.Flags & EmitterSpec.P.Fade) != 0;
			bool collide = (spec.Flags & EmitterSpec.P.NoCollide) == 0;
			bool drawLong = (spec.Raster & ParticleShot.DrawLong) != 0;
			bool drawOnGrid = (spec.Raster & ParticleShot.DrawOnGrid) != 0;
			_onlyInEmpty = (spec.Flags & EmitterSpec.P.OnlyInEmpty) != 0;
			_baseFlags = (ushort)(FlagNoitaAlpha |
				(_glow ? FlagGlow : 0) |
				(_fade ? FlagFade : 0) |
				(collide ? FlagCollide : 0) |
				(drawLong ? FlagDrawLong : 0) |
				(drawOnGrid ? FlagDrawOnGrid : 0) |
				(_cellType != 1 ? FlagBounces : 0));
			_alpha = _color.A / 255f;
			_checkView = checkView;
			_emissionView = emissionView;
			_remainingCapacity = remainingCapacity;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		internal void Emit(Vector2 pos, Vector2 velNoita, float lifeTicks)
		{
			if (lifeTicks <= 0f || _remainingCapacity <= 0)
				return;
			if (_onlyInEmpty && !Cells.Matter.Empty(pos))
				return;
			if (_checkView && !_emissionView.Contains((int)(pos.X / NoitaScale.Px), (int)(pos.Y / NoitaScale.Px)))
				return;
			if (_particles._count == _particles._p.Length)
				Array.Resize(ref _particles._p, _particles._p.Length * 2);
			int index = _particles._count++;
			_particles._p[index] = new P {
				StampIndex = -1,
				Pos = pos, PrevPos = pos, Vel = NoitaScale.VelToWorld(velNoita), Color = _color,
				Life = lifeTicks, MaxLife = lifeTicks, Gravity = _gravity, Drag = _drag,
				AirForce = _airForce, AirScale = _airScale, Flags = _baseFlags, GlowWeight = _glowWeight,
				Previous = pos, Appearance = _appearance, LastCell = pos, CellType = _cellType,
				Alpha = _alpha, AlphaSpeed = _fade ? -1f / (lifeTicks / NoitaScale.TicksPerSecondF) : 0f,
				Pull = 0,
			};
			_particles.AddBucketEntry(index, _appearance, _glow);
			_remainingCapacity--;
		}
	}

	internal bool CanEmitMaterial(Vector2 origin, GridParticleAppearance appearance, bool bounded)
	{
		int ownCount = CountInPool(appearance);
		if (ownCount >= Max) return false;
		if (bounded && !Main.dedServ && !InsideEmissionView(origin)) return false;
		var cells = (Main.dedServ
			? Cells.MatterSystem.World
			: ((Main.netMode != Terraria.ID.NetmodeID.SinglePlayer && CastEvents.Current.HasValue
				? CastPredictionBridge.PrivateMatter?.Invoke() : null) ??
				Cells.MatterSystem.World ?? Multiplayer.ClientMatter.World))?.Particles;
		return cells == null || ownCount + cells.CountInPool(appearance) < cells.Max;
	}

	// The native pass bounds colliding cosmetic births to the current cell-render grid, expanding to at least native
	// 431x242 so 4px host zoom does not clip offscreen trails early.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Rectangle EmissionView()
	{
		if (_emissionFrame != Main.GameUpdateCount) {
			_emissionFrame = Main.GameUpdateCount;
			var view = Cells.ParticleContactGrid.LocalBounds;
			int width = view.Right - view.Left + 1;
			int height = view.Bottom - view.Top + 1;
			int w = Math.Max(width, 431);
			int h = Math.Max(height, 242);
			int x = view.Left - ((w - width) >> 1);
			int y = view.Top - ((h - height) >> 1);
			_emissionView = new(x, y, w, h);
		}
		return _emissionView;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal Rectangle CurrentEmissionView() => Main.dedServ ? default : EmissionView();

	private bool InsideEmissionView(Vector2 position) =>
		EmissionView().Contains((int)(position.X / NoitaScale.Px), (int)(position.Y / NoitaScale.Px));

	/// <summary>The fire pixels of custom_style FIRE emitters (<see cref="Core.Cells.FireParticles"/>; Noita px).</summary>
	public readonly Core.Cells.FireParticles Fire = new();

	/// <summary>
	/// A FIRE emitter's particle at <paramref name="world"/> moving <paramref name="velNoita"/> Noita px/s: a fire
	/// pixel where the point is in view and the cell above it empty, now and then a spark rising off it.
	/// </summary>
	public void EmitFire(Vector2 world, Vector2 velNoita, Color color)
	{
		var stamp = Main.netMode == Terraria.ID.NetmodeID.SinglePlayer
			? null : CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: !ForwardFire);
		float x = world.X / NoitaScale.Px, y = world.Y / NoitaScale.Px;
		Vector2 above = world - new Vector2(0, NoitaScale.Px);
		if (Main.dedServ && !ForwardFire && stamp == null || !Main.dedServ && !InsideEmissionView(world) ||
			Cells.ParticleContactGrid.CellTypeAt((int)MathF.Floor(x), (int)MathF.Floor(y) - 1) != 0)
			return;
		var record = Fire.Create(x, y, velNoita.X, velNoita.Y, color.PackedValue, out bool sparkBirth);
		record.Stamp = stamp;
		if (Main.dedServ) {
			var send = ForwardFire ? FireForward : CosmeticReplica.OwnerFire;
			if (send.Count < Core.Cells.FireParticles.Max) send.Add(record);
		}
		else { if (Fire.Count < Core.Cells.FireParticles.Max) CastPredictionBridge.Local(stamp, live: true); Fire.Add(record); }
		if (!sparkBirth)
			return;
		// the spark: at the cell above, 50 px/s up, 3 + 2√U s, rising 5 px/s², airflow 1.6 and 2, friction 0.02, fading
		var (spark, _) = MaterialLook("spark");
		Emit(above, NoitaScale.VelToWorld(new Vector2(0, -50)), spark, (3 + 2 * MathF.Sqrt(Main.rand.NextFloat())) * NoitaScale.TicksPerSecondF, NoitaScale.GravityToTick(-5f),
			glow: true, fade: true, drag: 0.02f / NoitaScale.TicksPerSecondF, collide: true, airForce: 1.6f, airScale: 2f);
	}

	/// <summary>A fire pixel ends on a liquid-class or solid cell, gas and fire it passes (cell_type 1 and 3 stop it).</summary>
	private static bool StopsFire(int x, int y)
	{
		return Cells.ParticleContactGrid.CellTypeAt(x, y) is 1 or 3 or CosmeticParticleMotion.Unavailable;
	}

	private struct TileMaskSlot
	{
		public int TileX, TileY, Pass;
		public ulong Mask;
		public bool HasLiquid;
	}

	private struct AirflowCacheSlot
	{
		public int Pass, QX, QY, ScaleBits;
		public float Vx, Vy;
	}

	private TileMaskSlot[] _tileMaskCache;
	private int _tileMaskPass;
	private AirflowCacheSlot[] _airflowCache;
	private int _airflowPass;
	private static int s_globalParallelPassId;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static int NextParallelPassId()
	{
		int pass = System.Threading.Interlocked.Increment(ref s_globalParallelPassId);
		if (pass == 0)
			pass = System.Threading.Interlocked.Increment(ref s_globalParallelPassId);
		return pass;
	}
	private List<int>[] _parallelDeadChunks;
	private List<int>[] _parallelSerialChunks;
	private List<int> _serialExtraDead;

	private void PrepareParallelChunkLists(int chunks, out List<int>[] deadChunks, out List<int>[] serialChunks)
	{
		if (_parallelDeadChunks == null || _parallelDeadChunks.Length < chunks)
			Array.Resize(ref _parallelDeadChunks, Math.Max(chunks, 64));
		if (_parallelSerialChunks == null || _parallelSerialChunks.Length < chunks)
			Array.Resize(ref _parallelSerialChunks, Math.Max(chunks, 64));
		deadChunks = _parallelDeadChunks;
		serialChunks = _parallelSerialChunks;
		for (int c = 0; c < chunks; c++) {
			deadChunks[c] ??= new List<int>(64);
			serialChunks[c] ??= new List<int>(16);
		}
	}

	private void RemoveParallelDead(List<int>[] deadChunks, int chunks, List<int> extraDead)
	{
		int ei = extraDead != null ? extraDead.Count - 1 : -1;
		int nextExtra = ei >= 0 ? extraDead[ei] : -1;
		int dc = chunks - 1;
		int di = -1;
		int nextDead = -1;
		while (dc >= 0) {
			if (deadChunks[dc].Count > 0) {
				di = deadChunks[dc].Count - 1;
				nextDead = deadChunks[dc][di];
				break;
			}
			dc--;
		}
		while (nextDead >= 0 || nextExtra >= 0) {
			if (nextDead >= nextExtra) {
				RemoveAt(nextDead);
				if (--di >= 0) {
					nextDead = deadChunks[dc][di];
				}
				else {
					nextDead = -1;
					while (--dc >= 0) {
						if (deadChunks[dc].Count > 0) {
							di = deadChunks[dc].Count - 1;
							nextDead = deadChunks[dc][di];
							break;
						}
					}
				}
			}
			else {
				RemoveAt(nextExtra);
				nextExtra = --ei >= 0 ? extraDead[ei] : -1;
			}
		}
	}
	private Core.Physics.IntBoxSpatialIndex _clientBodyBoxIndex;
	private bool _hasReusableClientBodyBoxes;
	private Core.Physics.IntBoxSpatialIndex _reusableClientBodyBoxes;
	[ThreadStatic]
	private static TileMaskSlot[] _tlsTileMaskCache;
	[ThreadStatic]
	private static int _tlsTileMaskPass;
	[ThreadStatic]
	private static AirflowCacheSlot[] _tlsAirflowCache;
	[ThreadStatic]
	private static int _tlsAirflowPass;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private TileMaskSlot[] NextTileMaskPass()
	{
		var cache = _tileMaskCache ??= new TileMaskSlot[4096];
		if (++_tileMaskPass == 0) {
			Array.Clear(cache);
			_tileMaskPass = 1;
		}
		return cache;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static TileMaskSlot[] GetThreadTileMaskCache(int dispatchPass)
	{
		var cache = _tlsTileMaskCache ??= new TileMaskSlot[4096];
		if (dispatchPass == 1 && _tlsTileMaskPass != 0)
			Array.Clear(cache);
		_tlsTileMaskPass = dispatchPass;
		return cache;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private AirflowCacheSlot[] NextAirflowPass()
	{
		var cache = _airflowCache ??= new AirflowCacheSlot[2048];
		if (++_airflowPass == 0) {
			Array.Clear(cache);
			_airflowPass = 1;
		}
		return cache;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static AirflowCacheSlot[] GetThreadAirflowCache(int dispatchPass)
	{
		var cache = _tlsAirflowCache ??= new AirflowCacheSlot[2048];
		if (dispatchPass == 1 && _tlsAirflowPass != 0)
			Array.Clear(cache);
		_tlsAirflowPass = dispatchPass;
		return cache;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static (float vx, float vy) SampleAirflowUnitCached(AirflowCacheSlot[] cache, int pass,
		float nx, float ny, float scale, double seconds)
	{
		int qx = (int)MathF.Floor(nx), qy = (int)MathF.Floor(ny);
		int scaleBits = BitConverter.SingleToInt32Bits(scale);
		int slot = ((qx * 73856093) ^ (qy * 19349663) ^ (scaleBits * 83492791)) & 2047;
		ref AirflowCacheSlot entry = ref cache[slot];
		if (entry.Pass == pass && entry.QX == qx && entry.QY == qy && entry.ScaleBits == scaleBits)
			return (entry.Vx, entry.Vy);
		var (vx, vy) = Core.Cells.Airflow.Push(qx + 0.5f, qy + 0.5f, 1f, scale, seconds);
		entry.Pass = pass;
		entry.QX = qx;
		entry.QY = qy;
		entry.ScaleBits = scaleBits;
		entry.Vx = vx;
		entry.Vy = vy;
		return (vx, vy);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ulong ReadTileMaskAndLiquidCached(TileMaskSlot[] cache, int pass, int tileX, int tileY, bool client, out bool hasLiquid)
	{
		int slot = ((tileX * 73856093) ^ (tileY * 19349663)) & 4095;
		ref TileMaskSlot entry = ref cache[slot];
		if (entry.Pass == pass && entry.TileX == tileX && entry.TileY == tileY) {
			hasLiquid = entry.HasLiquid;
			return entry.Mask;
		}
		ulong mask;
		if (!WorldGen.InWorld(tileX, tileY, 2)) {
			mask = Core.Cells.PixelMasks.Full;
			hasLiquid = true;
		}
		else {
			Tile tile = Main.tile[tileX, tileY];
			mask = tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]
				? Cells.GroundBites.MaskOf(tileX, tileY, tile) : 0UL;
			hasLiquid = tile.LiquidAmount > 0 ||
				(client && Multiplayer.ClientMatter.ShownLiquid(tileX, tileY, out byte shownAmount) != 0 && shownAmount > 0);
		}
		entry.TileX = tileX;
		entry.TileY = tileY;
		entry.Pass = pass;
		entry.Mask = mask;
		entry.HasLiquid = hasLiquid;
		return mask;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ulong ReadTileMaskCached(TileMaskSlot[] cache, int pass, int tileX, int tileY, bool client = false) =>
		ReadTileMaskAndLiquidCached(cache, pass, tileX, tileY, client, out _);

	private struct WorldCellLookup(ParticleUpdateBounds bounds, CellWorld world, bool client, bool hasBodies,
		Core.Physics.IntBoxSpatialIndex bodyBoxes, TileMaskSlot[] tileCache, int tilePass, bool parallelReadOnly = false)
		: Core.Cells.CosmeticParticleMotion.IParticleCorridorLookup
	{
		private readonly ParticleUpdateBounds _bounds = bounds;
		private readonly CellWorld _world = world;
		private readonly bool _client = client;
		private readonly bool _hasBodies = hasBodies;
		private readonly bool _hasSolids = world?.Solids != null;
		private readonly bool _hostSolidsCovered = world == null || world.Solids == null || world.Solids is Cells.TileSolids;
		private readonly bool _parallelReadOnly = parallelReadOnly;
		private readonly Core.Physics.IntBoxSpatialIndex _bodyBoxes = bodyBoxes;
		private readonly TileMaskSlot[] _tileCache = tileCache;
		private readonly int _tilePass = tilePass;
		private int _lastChunkX = int.MinValue, _lastChunkY = int.MinValue;
		private CellChunk _lastChunk;
		private bool _lastChunkAllEmpty;
		private int _lastCorridorTileX = int.MinValue, _lastCorridorTileY = int.MinValue;
		private bool _lastCorridorTileClear;
		private int _lastTileX = int.MinValue, _lastTileY = int.MinValue;
		private ulong _lastRayMask;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private void LoadChunk(int cx, int cy)
		{
			_lastChunkX = cx;
			_lastChunkY = cy;
			CellChunk c = _lastChunk = _parallelReadOnly ? _world.ResidentChunk(cx, cy) : _world.GetChunk(cx, cy);
			if (c == null) {
				_lastChunkAllEmpty = !_client && _hostSolidsCovered && (!_parallelReadOnly || _world.LoadPage == null);
				return;
			}
			if (c.Population == 0 && !c.HasRigidBound && !c.HasHostLiquid()) {
				ulong anySolid = 0UL;
				ulong[] solid = c.Solid;
				for (int ly = 0; ly < CellChunk.Size; ly++)
					anySolid |= solid[ly];
				_lastChunkAllEmpty = anySolid == 0UL;
			}
			else {
				_lastChunkAllEmpty = false;
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private bool OverlapsBodyBox(int minX, int minY, int maxX, int maxY) =>
			_bodyBoxes != null && _bodyBoxes.Overlaps(minX, minY, maxX, maxY);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool IsEmptyCorridor(int minX, int minY, int maxX, int maxY)
		{
			if (!_bounds.Contains(minX, minY) || !_bounds.Contains(maxX, maxY))
				return false;
			if (_hasBodies) {
				if (OverlapsBodyBox(minX, minY, maxX, maxY))
					return false;
				if (_client) {
					if ((maxX - minX + 1) * (maxY - minY + 1) > 64)
						return false;
					for (int y = minY; y <= maxY; y++)
						for (int x = minX; x <= maxX; x++)
							if (EntityReplica.HasParticleBodyCell(x, y))
								return false;
				}
			}
			int tx0 = minX >> WorldScale.TileBits, ty0 = minY >> WorldScale.TileBits;
			int tx1 = maxX >> WorldScale.TileBits, ty1 = maxY >> WorldScale.TileBits;
			if (tx0 == tx1 && ty0 == ty1) {
				if (tx0 == _lastCorridorTileX && ty0 == _lastCorridorTileY) {
					if (!_lastCorridorTileClear)
						return false;
				}
				else {
					bool clear = ReadTileMaskAndLiquidCached(_tileCache, _tilePass, tx0, ty0, _client, out bool hasLiquid) == 0UL && !hasLiquid;
					_lastCorridorTileX = tx0;
					_lastCorridorTileY = ty0;
					_lastCorridorTileClear = clear;
					if (!clear)
						return false;
				}
			}
			else {
				for (int ty = ty0; ty <= ty1; ty++)
					for (int tx = tx0; tx <= tx1; tx++)
						if (ReadTileMaskAndLiquidCached(_tileCache, _tilePass, tx, ty, _client, out bool hasLiquid) != 0UL || hasLiquid)
							return false;
			}
			if (_world != null) {
				int cx0 = minX >> CellChunk.Bits, cy0 = minY >> CellChunk.Bits;
				int cx1 = maxX >> CellChunk.Bits, cy1 = maxY >> CellChunk.Bits;
				if (cx0 == cx1 && cy0 == cy1) {
					if (cx0 != _lastChunkX || cy0 != _lastChunkY)
						LoadChunk(cx0, cy0);
					if (_lastChunkAllEmpty)
						return true;
					CellChunk c = _lastChunk;
					if (c == null)
						return false;
					if (c.HasRigidBound || c.HasHostLiquid())
						return false;
					int cMinY = cy0 << CellChunk.Bits, cMinX = cx0 << CellChunk.Bits;
					int ly0 = minY - cMinY, ly1 = maxY - cMinY;
					int lx0 = minX - cMinX, lx1 = maxX - cMinX;
					int width = lx1 - lx0 + 1;
					ulong rowMask = width >= 64 ? ulong.MaxValue : ((1UL << width) - 1UL) << lx0;
					ulong[] solid = c.Solid;
					for (int ly = ly0; ly <= ly1; ly++)
						if ((solid[ly] & rowMask) != 0UL)
							return false;
					if (c.Population > 0) {
						if (width * (ly1 - ly0 + 1) > 64)
							return false;
						for (int ly = ly0; ly <= ly1; ly++)
							for (int lx = lx0; lx <= lx1; lx++) {
								ushort material = CellWorld.MaterialIn(c, lx, ly, out bool occupied);
								if (occupied && (material == 0 ? (byte)3 : Cells.ParticleContactGrid.MaterialType(material)) is 1 or 3)
									return false;
							}
					}
					return true;
				}
				for (int cy = cy0; cy <= cy1; cy++) {
					int cMinY = cy << CellChunk.Bits;
					int ly0 = Math.Max(minY - cMinY, 0);
					int ly1 = Math.Min(maxY - cMinY, CellChunk.Mask);
					for (int cx = cx0; cx <= cx1; cx++) {
						if (cx != _lastChunkX || cy != _lastChunkY)
							LoadChunk(cx, cy);
						if (_lastChunkAllEmpty)
							continue;
						CellChunk c = _lastChunk;
						if (c == null)
							return false;
						if (c.HasRigidBound || c.HasHostLiquid())
							return false;
						int cMinX = cx << CellChunk.Bits;
						int lx0 = Math.Max(minX - cMinX, 0);
						int lx1 = Math.Min(maxX - cMinX, CellChunk.Mask);
						int width = lx1 - lx0 + 1;
						ulong rowMask = width >= 64 ? ulong.MaxValue : ((1UL << width) - 1UL) << lx0;
						ulong[] solid = c.Solid;
						for (int ly = ly0; ly <= ly1; ly++)
							if ((solid[ly] & rowMask) != 0UL)
								return false;
						if (c.Population > 0) {
							if (width * (ly1 - ly0 + 1) > 64)
								return false;
							for (int ly = ly0; ly <= ly1; ly++)
								for (int lx = lx0; lx <= lx1; lx++) {
									ushort material = CellWorld.MaterialIn(c, lx, ly, out bool occupied);
									if (occupied && (material == 0 ? (byte)3 : Cells.ParticleContactGrid.MaterialType(material)) is 1 or 3)
										return false;
								}
						}
					}
				}
			}
			return true;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public byte CellTypeAt(int x, int y)
		{
			if (!_bounds.Contains(x, y)) return 0;
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
			byte ambient = 0;
			if (_world != null) {
				int cx = tx >> CellChunk.TileSideBits, cy = ty >> CellChunk.TileSideBits;
				if (cx != _lastChunkX || cy != _lastChunkY)
					LoadChunk(cx, cy);
				if (!_lastChunkAllEmpty) {
					CellChunk c = _lastChunk;
					if (c != null) {
						ushort material = CellWorld.MaterialIn(c, x & CellChunk.Mask, y & CellChunk.Mask, out bool occupied);
						if (occupied) {
							ambient = material == 0 ? (byte)3 : Cells.ParticleContactGrid.MaterialType(material);
							if (ambient is 1 or 3) return ambient;
						}
					}
					else if (_hasSolids) {
						ushort material = _world.MaterialAt(x, y, out bool occupied);
						if (occupied) {
							ambient = material == 0 ? (byte)3 : Cells.ParticleContactGrid.MaterialType(material);
							if (ambient is 1 or 3) return ambient;
						}
					}
				}
			}
			if (_hasBodies && (_client
				? EntityReplica.HasParticleBodyCell(x, y)
				: _bodyBoxes != null && _bodyBoxes.Contains(x, y) && Cells.BodyCells.TryCell(x, y, out _, out _)))
				return 3;
			if (tx != _lastTileX || ty != _lastTileY) {
				_lastTileX = tx;
				_lastTileY = ty;
				_lastRayMask = ReadTileMaskCached(_tileCache, _tilePass, tx, ty, _client);
			}
			if (_lastRayMask != 0UL) {
				int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | (x & WorldScale.TileMask);
				if ((_lastRayMask >> bit & 1UL) != 0) return 1;
			}
			return ambient;
		}
	}

	private readonly struct DelegateCellLookup(Func<int, int, byte> read)
		: Core.Cells.CosmeticParticleMotion.IParticleCorridorLookup
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool IsEmptyCorridor(int minX, int minY, int maxX, int maxY) => false;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public byte CellTypeAt(int x, int y) => read(x, y);
	}

	private readonly struct SlotRandomLookup(CellWorld world)
		: Core.Cells.CosmeticParticleMotion.IParticleRandom
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public float Range(float min, float max) => world != null
			? NoitaRandom.RangeF(ref world.MaterialParticleRandom, min, max)
			: ContactRandom(min, max);
	}

	private readonly struct ContactRandomLookup
		: Core.Cells.CosmeticParticleMotion.IParticleRandom
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public float Range(float min, float max) => ContactRandom(min, max);
	}

	public void Update()
	{
		ulong frame = Main.GameUpdateCount;
		_hasReusableClientBodyBoxes = false;
		_reusableClientBodyBoxes = null;
		UpdateAuthoredSlots();
		bool builtClientBodyBoxes = _hasReusableClientBodyBoxes;
		Core.Physics.IntBoxSpatialIndex reusedClientBodyBoxes = _reusableClientBodyBoxes;
		_hasReusableClientBodyBoxes = false;
		_reusableClientBodyBoxes = null;
		if (!_cadence.TryBeginUpdate(frame, focused: Main.dedServ || Main.hasFocus)) return;
		if (Fire.Count == 0 && _nativeSlots == _count) return;
		bool simulating = TerrainPrediction.Simulating;
		bool steppedFire = Fire.Count > 0;
		if (steppedFire) {
			if (!simulating && Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
				EntityReplica.PrepareParticleBodyCells((uint)frame);
			Func<int, int, bool> stopsFire = simulating
				? (_ownerSamples ??= new()).Begin().StopsFire
				: (_worldSamples ??= new()).Begin().StopsFire;
			Rectangle view = EmissionView();
			// The host world stays loaded; native fire also checks its next point against the local render grid.
			Fire.Step(NoitaScale.Dt, WorldVisualClock.Seconds, 0, 0,
				Main.maxTilesX * WorldScale.NoitaPixelsPerTile - 1, Main.maxTilesY * WorldScale.NoitaPixelsPerTile - 1,
				stopsFire, (view.X, view.Y, view.Width, view.Height));
		}
		if (_nativeSlots < _count) {
			var bounds = Cells.ParticleContactGrid.Bounds;
			double airTime = Main.GameUpdateCount / (double)NoitaScale.TicksPerSecond;
			var airflowCache = NextAirflowPass();
			int airflowPass = _airflowPass;
			if (simulating) {
				var read = (steppedFire ? _ownerSamples : (_ownerSamples ??= new()).Begin()).Read;
				var cellLookup = new DelegateCellLookup(read);
				if (_nativeSlots == 0) {
					for (int i = 0; i < _count; i++)
						if (!StepParticle(ref _p[i], airTime, bounds, ref cellLookup, airflowCache: airflowCache, airflowPass: airflowPass)) RemoveAt(i--);
				}
				else {
					for (int i = 0; i < _count; i++)
						if (!_p[i].NativeSlot && !StepParticle(ref _p[i], airTime, bounds, ref cellLookup, airflowCache: airflowCache, airflowPass: airflowPass)) RemoveAt(i--);
				}
			}
			else {
				bool client = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
				if (client)
					EntityReplica.PrepareParticleBodyCells((uint)frame);
				CellWorld world = client ? Multiplayer.ClientMatter.World : Cells.MatterSystem.World;
				bool hasBodies = client || Cells.BodyCells.HasCells;
				Core.Physics.IntBoxSpatialIndex bodyBoxes = null;
				if (!client && hasBodies)
					bodyBoxes = Cells.BodyCells.GetBodyBoxIndex();
				else if (client)
					bodyBoxes = builtClientBodyBoxes ? reusedClientBodyBoxes : (EntityReplica.Visible > 0 ? BuildClientBodyBoxIndex() : null);
				bool canInlineTileRead = !client && world == null && !hasBodies;
				if (_count - _nativeSlots >= 8192) {
					int n = _count;
					int chunks = (n + 2047) >> 11;
					bool mixed = _nativeSlots != 0;
					int dispatchPass = NextParallelPassId();
					PrepareParallelChunkLists(chunks, out List<int>[] deadChunks, out List<int>[] serialChunks);
					P[] particles = _p;
					Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
						int start = chunkIdx << 11;
						int end = Math.Min(start + 2048, n);
						List<int> deadList = deadChunks[chunkIdx];
						deadList.Clear();
						List<int> serialList = serialChunks[chunkIdx];
						serialList.Clear();
						var tCache = GetThreadTileMaskCache(dispatchPass);
						var aCache = GetThreadAirflowCache(dispatchPass);
						var lookup = canInlineTileRead ? default : new WorldCellLookup(bounds, world, client, hasBodies,
							bodyBoxes, tCache, dispatchPass, parallelReadOnly: true);
						int airQX = int.MinValue, airQY = int.MinValue, airScaleBits = 0;
						float airVx = 0f, airVy = 0f;
						int lastTileX = int.MinValue, lastTileY = int.MinValue;
						ulong lastTileMask = 0UL;
						ref P pBase = ref MemoryMarshal.GetArrayDataReference(particles);
						for (int i = start; i < end; i++) {
							ref P p = ref Unsafe.Add(ref pBase, i);
							if (mixed && p.NativeSlot) continue;
							if (p.KeepBirthFrame) {
								p.Flags &= unchecked((ushort)~FlagKeepBirthFrame);
								p.PrevPos = p.Pos;
								continue;
							}
							byte status = TryStepParticleParallel(ref p, airTime, bounds, ref lookup, canInlineTileRead, tCache, dispatchPass, aCache, dispatchPass,
								ref airQX, ref airQY, ref airScaleBits, ref airVx, ref airVy, ref lastTileX, ref lastTileY, ref lastTileMask);
							if (status == ParallelStepDead)
								deadList.Add(i);
							else if (status == ParallelStepSerial)
								serialList.Add(i);
						}
					});
					TileMaskSlot[] serialTileCache = null;
					int serialTilePass = 0;
					WorldCellLookup serialLookup = default;
					bool hasSerialLookup = false;
					List<int> extraDead = null;
					for (int chunkIdx = 0; chunkIdx < chunks; chunkIdx++) {
						List<int> serialList = serialChunks[chunkIdx];
						int sCount = serialList.Count;
						if (sCount == 0) continue;
						if (!hasSerialLookup) {
							serialTileCache = NextTileMaskPass();
							serialTilePass = _tileMaskPass;
							serialLookup = new WorldCellLookup(bounds, world, client, hasBodies,
								bodyBoxes, serialTileCache, serialTilePass);
							hasSerialLookup = true;
							extraDead = _serialExtraDead ??= new List<int>(64);
							extraDead.Clear();
						}
						for (int k = 0; k < sCount; k++) {
							int idx = serialList[k];
							if (!StepParticle(ref _p[idx], airTime, bounds, ref serialLookup, canInlineTileRead, serialTileCache, serialTilePass, airflowCache, airflowPass))
								extraDead.Add(idx);
						}
					}
					RemoveParallelDead(deadChunks, chunks, extraDead);
					return;
				}
				var tileCache = NextTileMaskPass();
				int tilePass = _tileMaskPass;
				var cellLookup = new WorldCellLookup(bounds, world, client, hasBodies,
					bodyBoxes, tileCache, tilePass);
				if (_nativeSlots == 0) {
					for (int i = 0; i < _count; i++)
						if (!StepParticle(ref _p[i], airTime, bounds, ref cellLookup, canInlineTileRead, tileCache, tilePass, airflowCache, airflowPass)) RemoveAt(i--);
				}
				else {
					for (int i = 0; i < _count; i++)
						if (!_p[i].NativeSlot && !StepParticle(ref _p[i], airTime, bounds, ref cellLookup, canInlineTileRead, tileCache, tilePass, airflowCache, airflowPass)) RemoveAt(i--);
				}
			}
		}
	}

	private byte TryStepParticleParallel(ref P p, double airTime, ParticleUpdateBounds bounds, ref WorldCellLookup cellLookup,
		bool canInlineTileRead, TileMaskSlot[] tileCache, int tilePass, AirflowCacheSlot[] airflowCache, int airflowPass,
		ref int airQX, ref int airQY, ref int airScaleBits, ref float airVx, ref float airVy,
		ref int lastTileX, ref int lastTileY, ref ulong lastTileMask)
	{
		if (!p.NoitaAlpha || p.FungalSurface)
			return ParallelStepSerial;
		float nextLife = p.Life - 1f;
		if (nextLife <= 0f)
			return ParallelStepDead;
		const float px = NoitaScale.Px;
		const float invPx = 1f / px;
		Vector2 target = p.Pos + p.Vel;
		float tx = target.X * invPx, ty = target.Y * invPx;
		int txi = (int)tx, tyi = (int)ty;
		if (!bounds.Contains(txi, tyi))
			return ParallelStepDead;
		float nextAlpha = p.AlphaSpeed != 0f ? Math.Clamp(p.Alpha + p.AlphaSpeed * NoitaScale.Dt, 0f, 1f) : p.Alpha;
		Vector2 nextVel = p.Vel;
		if (p.Pull > 0) {
			var (at, force) = _attractors[p.Pull - 1];
			nextVel += (at - p.Pos) * force / NoitaScale.TicksPerSecondSquaredF;
		}
		if (p.GravityX != 0) nextVel.X += p.GravityX;
		if (p.Gravity != 0) nextVel.Y += p.Gravity;
		if (p.AirForce > 0) {
			int qx = (int)MathF.Floor(tx), qy = (int)MathF.Floor(ty);
			int sBits = BitConverter.SingleToInt32Bits(p.AirScale);
			float ax, ay;
			if (qx == airQX && qy == airQY && sBits == airScaleBits) {
				ax = airVx;
				ay = airVy;
			}
			else {
				(ax, ay) = SampleAirflowUnitCached(airflowCache, airflowPass, tx, ty, p.AirScale, airTime);
				airQX = qx; airQY = qy; airScaleBits = sBits; airVx = ax; airVy = ay;
			}
			const float scaleVel = NoitaScale.Px / NoitaScale.TicksPerSecondF;
			nextVel.X += ax * (p.AirForce * scaleVel);
			nextVel.Y += ay * (p.AirForce * scaleVel);
		}
		if (p.SurfaceMaterial) {
			if (p.Drag != 0) nextVel -= nextVel * p.Drag * NoitaScale.Dt;
		}
		else if (p.Drag > 0)
			nextVel *= 1f - p.Drag;
		if (!p.Collide) {
			p.Life = nextLife;
			p.Alpha = nextAlpha;
			if (p.DrawLong) p.Previous = p.Pos;
			p.PrevPos = p.Pos;
			p.Pos = target;
			p.Vel = nextVel;
			return ParallelStepOk;
		}
		float posX = p.Pos.X * invPx, posY = p.Pos.Y * invPx;
		float lastCellX = p.LastCell.X * invPx, lastCellY = p.LastCell.Y * invPx;
		float dx = tx - lastCellX, dy = ty - lastCellY;
		float distSq = dx * dx + dy * dy;
		if (distSq < 0.25f) {
			p.Life = nextLife;
			p.Alpha = nextAlpha;
			if (p.DrawLong) p.Previous = p.Pos;
			p.PrevPos = p.Pos;
			p.Pos = target;
			p.Vel = nextVel;
			return ParallelStepOk;
		}
		if (distSq <= 3600f &&
			MathF.Abs(posX - lastCellX) <= 1.5f &&
			MathF.Abs(posY - lastCellY) <= 1.5f) {
			int px0 = (int)posX, py0 = (int)posY;
			int minX = (px0 < txi ? px0 : txi) - 2;
			int maxX = (px0 > txi ? px0 : txi) + 2;
			int minY = (py0 < tyi ? py0 : tyi) - 2;
			int maxY = (py0 > tyi ? py0 : tyi) + 2;
			bool clear;
			if (canInlineTileRead) {
				if (bounds.Contains(minX, minY) && bounds.Contains(maxX, maxY)) {
					int tileX0 = minX >> WorldScale.TileBits, tileY0 = minY >> WorldScale.TileBits;
					int tileX1 = maxX >> WorldScale.TileBits, tileY1 = maxY >> WorldScale.TileBits;
					if (tileX0 == tileX1 && tileY0 == tileY1) {
						if (tileX0 == lastTileX && tileY0 == lastTileY) {
							clear = lastTileMask == 0UL;
						}
						else {
							ulong mask = ReadTileMaskCached(tileCache, tilePass, tileX0, tileY0);
							lastTileX = tileX0;
							lastTileY = tileY0;
							lastTileMask = mask;
							clear = mask == 0UL;
						}
					}
					else {
						clear = true;
						for (int tyTile = tileY0; tyTile <= tileY1 && clear; tyTile++)
							for (int txTile = tileX0; txTile <= tileX1; txTile++)
								if (ReadTileMaskCached(tileCache, tilePass, txTile, tyTile) != 0UL) {
									clear = false;
									break;
								}
					}
				}
				else {
					clear = false;
				}
			}
			else {
				clear = cellLookup.IsEmptyCorridor(minX, minY, maxX, maxY);
			}
			if (clear) {
				p.Life = nextLife;
				p.Alpha = nextAlpha;
				if (p.DrawLong) p.Previous = p.Pos;
				p.PrevPos = p.Pos;
				p.Pos = target;
				p.Vel = nextVel;
				p.LastCell = new Vector2(txi * px, tyi * px);
				return ParallelStepOk;
			}
		}
		return ParallelStepSerial;
	}

	private bool StepParticle<TCell>(ref P p, double airTime, ParticleUpdateBounds bounds, ref TCell cellLookup,
		bool canInlineTileRead = false, TileMaskSlot[] tileCache = null, int tilePass = 0,
		AirflowCacheSlot[] airflowCache = null, int airflowPass = 0)
		where TCell : struct, Core.Cells.CosmeticParticleMotion.IParticleCorridorLookup
	{
		if (p.KeepBirthFrame) {
			p.Flags &= unchecked((ushort)~FlagKeepBirthFrame);
			p.PrevPos = p.Pos;
			return true;
		}
		p.Life--;
		if (p.AlphaSpeed != 0f)
			p.Alpha = Math.Clamp(p.Alpha + p.AlphaSpeed * NoitaScale.Dt, 0f, 1f);
		if (p.Life <= 0) {
			return false;
		}
		p.PrevPos = p.Pos;
		if (p.DrawLong)
			p.Previous = p.Pos;
		Vector2 target = p.Pos + p.Vel;
		if (p.Pull > 0) {
			// the attractor (Noita's grid particles): v += (A − p) × dt × force, before gravity
			var (at, force) = _attractors[p.Pull - 1];
			p.Vel += (at - p.Pos) * force / NoitaScale.TicksPerSecondSquaredF;
		}
		if (p.GravityX != 0) p.Vel.X += p.GravityX;
		if (p.Gravity != 0) p.Vel.Y += p.Gravity;
		if (p.AirForce > 0) {
			const float invPx = 1f / NoitaScale.Px;
			float nx = target.X * invPx, ny = target.Y * invPx;
			var (ax, ay) = airflowCache != null
				? SampleAirflowUnitCached(airflowCache, airflowPass, nx, ny, p.AirScale, airTime)
				: Core.Cells.Airflow.Push(nx, ny, 1f, p.AirScale, airTime);
			const float scaleVel = NoitaScale.Px / NoitaScale.TicksPerSecondF;
			p.Vel.X += ax * (p.AirForce * scaleVel);
			p.Vel.Y += ay * (p.AirForce * scaleVel);
		}
		if (p.SurfaceMaterial) {
			if (p.Drag != 0) p.Vel -= p.Vel * p.Drag * NoitaScale.Dt;
		}
		else if (p.Drag > 0)
			p.Vel *= 1f - p.Drag;
		if (p.NoitaAlpha && !p.FungalSurface) {
			const float invPx = 1f / NoitaScale.Px;
			float tx = target.X * invPx, ty = target.Y * invPx;
			if (!bounds.Contains((int)tx, (int)ty))
				return false;
			if (!p.Collide) {
				p.Pos = target;
				return true;
			}
			float dx = tx - p.LastCell.X * invPx, dy = ty - p.LastCell.Y * invPx;
			if (dx * dx + dy * dy < 0.25f) {
				p.Pos = target;
				return true;
			}
			if (canInlineTileRead)
				return StepCollidingTileOnly(ref p, target, tx, ty, bounds, tileCache, tilePass);
			var motion = new Core.Cells.CosmeticParticleState {
				Position = new System.Numerics.Vector2(p.Pos.X, p.Pos.Y) * invPx,
				LastCell = new System.Numerics.Vector2(p.LastCell.X, p.LastCell.Y) * invPx,
				Velocity = new System.Numerics.Vector2(p.Vel.X, p.Vel.Y) * (NoitaScale.TicksPerSecondF * invPx),
				Life = p.Life / NoitaScale.TicksPerSecondF, CellType = p.CellType, Bounces = p.Bounces,
			};
			var result = Core.Cells.CosmeticParticleMotion.MoveWithCorridor(ref motion,
				new System.Numerics.Vector2(tx, ty), bounds, true, ref cellLookup, default(ContactRandomLookup));
			if (result == Core.Cells.ParticleContactResult.Dead)
				return false;
			p.Pos = new Vector2(motion.Position.X, motion.Position.Y) * NoitaScale.Px;
			p.LastCell = new Vector2(motion.LastCell.X, motion.LastCell.Y) * NoitaScale.Px;
			if (result == Core.Cells.ParticleContactResult.Bounced) {
				p.Vel = new Vector2(motion.Velocity.X, motion.Velocity.Y) * (NoitaScale.Px / NoitaScale.TicksPerSecondF);
				p.Life = NoitaScale.SecondsToTicks(motion.Life);
				p.SetFlag(FlagBounces, motion.Bounces);
			}
			return true;
		}
		Vector2 next = p.FungalSurface ? target : p.Pos + p.Vel;
		if ((p.FungalSurface || p.Collide) && TerrainPrediction.Simulating &&
			(!Cells.ParticleContactGrid.Available((int)Math.Floor(next.X / NoitaScale.Px), (int)Math.Floor(next.Y / NoitaScale.Px)) ||
			!Cells.ParticleContactGrid.Available((int)Math.Floor(p.Pos.X / NoitaScale.Px), (int)Math.Floor(p.Pos.Y / NoitaScale.Px)))) return false;
		if (p.FungalSurface) {
			if (!Cells.FungalSurfaceParticles.View.Contains((int)(next.X / NoitaScale.Px), (int)(next.Y / NoitaScale.Px))) {
				return false;
			}
			if (Cells.FungalSurfaceParticles.HitsGrid(p.Pos, next, out Vector2 lastFree)) {
				if (!p.Collide) return false;
				p.Pos = lastFree;
				p.SetFlag(FlagCollide, Cells.FungalSurfaceParticles.Bounce(lastFree, next - lastFree, ref p.Vel));
				return true;
			}
		}
		else if (p.Collide && TileRay.SolidAt(next)) {
			if (p.Glow || TileRay.SolidAt(p.Pos)) {
				return false;
			}
			p.Vel = Vector2.Zero;
			return true;
		}
		p.Pos = next;
		return true;
	}

	private static bool StepCollidingTileOnly(ref P p, Vector2 target, float tx, float ty, ParticleUpdateBounds bounds,
		TileMaskSlot[] tileCache, int tilePass)
	{
		const float px = NoitaScale.Px;
		const float invPx = 1f / px;
		float posX = p.Pos.X * invPx, posY = p.Pos.Y * invPx;
		float lastCellX = p.LastCell.X * invPx, lastCellY = p.LastCell.Y * invPx;
		float deltaX = tx - lastCellX, deltaY = ty - lastCellY;
		float distSq = deltaX * deltaX + deltaY * deltaY;
		if (distSq <= 3600f &&
			MathF.Abs(posX - lastCellX) <= 1.5f &&
			MathF.Abs(posY - lastCellY) <= 1.5f) {
			int px0 = (int)posX, py0 = (int)posY;
			int tx0i = (int)tx, ty0i = (int)ty;
			int minX = (px0 < tx0i ? px0 : tx0i) - 2;
			int maxX = (px0 > tx0i ? px0 : tx0i) + 2;
			int minY = (py0 < ty0i ? py0 : ty0i) - 2;
			int maxY = (py0 > ty0i ? py0 : ty0i) + 2;
			if (bounds.Contains(minX, minY) && bounds.Contains(maxX, maxY)) {
				int tileX0 = minX >> WorldScale.TileBits, tileY0 = minY >> WorldScale.TileBits;
				int tileX1 = maxX >> WorldScale.TileBits, tileY1 = maxY >> WorldScale.TileBits;
				bool clear;
				if (tileX0 == tileX1 && tileY0 == tileY1) {
					clear = ReadTileMaskCached(tileCache, tilePass, tileX0, tileY0) == 0UL;
				}
				else {
					clear = true;
					for (int tyTile = tileY0; tyTile <= tileY1 && clear; tyTile++)
						for (int txTile = tileX0; txTile <= tileX1; txTile++)
							if (ReadTileMaskCached(tileCache, tilePass, txTile, tyTile) != 0UL) {
								clear = false;
								break;
							}
				}
				if (clear) {
					p.Pos = target;
					p.LastCell = new Vector2(tx0i * px, ty0i * px);
					return true;
				}
			}
		}
		float distance = MathF.Sqrt(distSq);
		int steps = Math.Min(60, (int)(distance + 0.5f));
		if (steps > 0) {
			float stepX = deltaX / distance, stepY = deltaY / distance;
			float atX = posX, atY = posY;
			int lastTileX = int.MinValue, lastTileY = int.MinValue;
			ulong tileMask = 0;
			for (int i = 0; i < steps; i++) {
				atX += stepX;
				atY += stepY;
				int x = (int)atX, y = (int)atY;
				if (i > 0 && x == (int)posX && y == (int)posY)
					continue;
				if (bounds.Contains(x, y)) {
					int tileX = x >> WorldScale.TileBits, tileY = y >> WorldScale.TileBits;
					if (tileX != lastTileX || tileY != lastTileY) {
						lastTileX = tileX;
						lastTileY = tileY;
						tileMask = ReadTileMaskCached(tileCache, tilePass, tileX, tileY);
					}
					if (tileMask != 0UL) {
						int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | (x & WorldScale.TileMask);
						if ((tileMask >> bit & 1UL) != 0) {
							if (!p.Bounces || p.CellType == 1)
								return false;
							p.Pos = new Vector2(posX, posY) * px;
							p.LastCell = new Vector2(lastCellX, lastCellY) * px;
							float vx = p.Vel.X * (NoitaScale.TicksPerSecondF * invPx);
							float vy = p.Vel.Y * (NoitaScale.TicksPerSecondF * invPx);
							if (MathF.Abs(stepX) > MathF.Abs(stepY))
								vx = -vx;
							else
								vy = -vy;
							if (MathF.Abs(vx) < 10f)
								vx += ContactRandom(-10f, 10f);
							float scale = ContactRandom(0.1f, 0.3f);
							vx *= scale;
							vy *= scale;
							float speedSquared = vx * vx + vy * vy;
							float lifeSec = p.Life / NoitaScale.TicksPerSecondF;
							if (lifeSec > 1f && speedSquared < 1600f)
								p.Life = NoitaScale.SecondsToTicks(ContactRandom(0.5f, 1.5f));
							if (speedSquared < 100f)
								p.Flags &= unchecked((ushort)~FlagBounces);
							p.Vel = new Vector2(vx, vy) * (px / NoitaScale.TicksPerSecondF);
							return true;
						}
					}
				}
				posX = atX;
				posY = atY;
				lastCellX = x;
				lastCellY = y;
			}
		}
		p.Pos = target;
		p.LastCell = new Vector2(lastCellX * px, lastCellY * px);
		return true;
	}

	internal void RestoreFire(Core.Cells.FireParticles.Record fire, uint elapsed)
	{
		var view = EmissionView();
		Fire.AddElapsed(fire, elapsed, WorldVisualClock.Seconds, Main.maxTilesX * WorldScale.NoitaPixelsPerTile - 1,
			Main.maxTilesY * WorldScale.NoitaPixelsPerTile - 1, StopsFire, (view.X, view.Y, view.Width, view.Height));
	}

	private static float ContactRandom(float min, float max) => min + Main.rand.NextFloat() * (max - min);

	private Core.Physics.IntBoxSpatialIndex BuildClientBodyBoxIndex()
	{
		if (EntityReplica.Visible == 0)
			return null;
		var boxes = EntityReplica.SolidBoxesNear(new Rectangle(int.MinValue / 2, int.MinValue / 2, int.MaxValue, int.MaxValue));
		int count = boxes.Count;
		if (count == 0)
			return null;
		var index = _clientBodyBoxIndex ??= new Core.Physics.IntBoxSpatialIndex();
		index.BeginBuild(count);
		const float invPx = 1f / NoitaScale.Px;
		const double limit = 500_000_000.0;
		for (int i = 0; i < count; i++) {
			var (wx0, wy0, wx1, wy1, _) = boxes[i];
			if (!float.IsFinite(wx0) || !float.IsFinite(wy0) || !float.IsFinite(wx1) || !float.IsFinite(wy1))
				continue;
			int x0 = (int)Math.Clamp(Math.Floor((double)wx0 * invPx), -limit, limit) - 1;
			int y0 = (int)Math.Clamp(Math.Floor((double)wy0 * invPx), -limit, limit) - 1;
			int x1 = (int)Math.Clamp(Math.Floor((double)wx1 * invPx), -limit, limit) + 1;
			int y1 = (int)Math.Clamp(Math.Floor((double)wy1 * invPx), -limit, limit) + 1;
			index.Add(x0, y0, x1, y1);
		}
		index.EndBuild();
		return index.Count == 0 ? null : index;
	}

	internal void UpdateAuthoredSlots()
	{
		if (!_cadence.TryBeginNativeUpdate(Main.GameUpdateCount)) return;
		if (_nativeSlots == 0) return;
		float time = WorldVisualClock.Seconds;
		var bounds = Cells.ParticleContactGrid.Bounds;
		var slotRandom = new SlotRandomLookup(_nativeSlotWorld);
		var airflowCache = NextAirflowPass();
		int airflowPass = _airflowPass;
		if (TerrainPrediction.Simulating) {
			var cellLookup = new DelegateCellLookup((_ownerSamples ??= new()).Begin().Read);
			for (int i = 0; i < _count; i++) {
				ref P p = ref _p[i];
				if (!p.NativeSlot) continue;
				if (p.KeepBirthFrame) {
					p.Flags &= unchecked((ushort)~FlagKeepBirthFrame);
					p.PrevPos = p.Pos;
					continue;
				}
				if (!AdvanceAuthoredSlot(ref p, time, bounds, ref cellLookup, slotRandom, airflowCache, airflowPass)) RemoveAt(i--);
			}
		}
		else {
			bool client = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
			if (client)
				EntityReplica.PrepareParticleBodyCells(Main.GameUpdateCount);
			CellWorld world = client ? Multiplayer.ClientMatter.World : Cells.MatterSystem.World;
			bool hasBodies = client || Cells.BodyCells.HasCells;
			Core.Physics.IntBoxSpatialIndex bodyBoxes = null;
			if (!client && hasBodies)
				bodyBoxes = Cells.BodyCells.GetBodyBoxIndex();
			else if (client) {
				bodyBoxes = EntityReplica.Visible > 0 ? BuildClientBodyBoxIndex() : null;
				_hasReusableClientBodyBoxes = true;
				_reusableClientBodyBoxes = bodyBoxes;
			}
			if (_nativeSlots >= 8192) {
				int n = _count;
				int chunks = (n + 2047) >> 11;
				bool allNative = _nativeSlots == n;
				int dispatchPass = NextParallelPassId();
				PrepareParallelChunkLists(chunks, out List<int>[] deadChunks, out List<int>[] serialChunks);
				P[] particles = _p;
				Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
					int start = chunkIdx << 11;
					int end = Math.Min(start + 2048, n);
					List<int> deadList = deadChunks[chunkIdx];
					deadList.Clear();
					List<int> serialList = serialChunks[chunkIdx];
					serialList.Clear();
					var tCache = GetThreadTileMaskCache(dispatchPass);
					var aCache = GetThreadAirflowCache(dispatchPass);
					var lookup = new WorldCellLookup(bounds, world, client, hasBodies,
						bodyBoxes, tCache, dispatchPass, parallelReadOnly: true);
					int airQX = int.MinValue, airQY = int.MinValue, airScaleBits = 0;
					float airVx = 0f, airVy = 0f;
					ref P pBase = ref MemoryMarshal.GetArrayDataReference(particles);
					for (int i = start; i < end; i++) {
						ref P p = ref Unsafe.Add(ref pBase, i);
						if (!allNative && !p.NativeSlot) continue;
						if (p.KeepBirthFrame) {
							p.Flags &= unchecked((ushort)~FlagKeepBirthFrame);
							p.PrevPos = p.Pos;
							continue;
						}
						byte status = TryAdvanceAuthoredSlotParallel(ref p, time, bounds, ref lookup, aCache, dispatchPass,
							ref airQX, ref airQY, ref airScaleBits, ref airVx, ref airVy);
						if (status == ParallelStepDead)
							deadList.Add(i);
						else if (status == ParallelStepSerial)
							serialList.Add(i);
					}
				});
				TileMaskSlot[] serialTileCache = null;
				WorldCellLookup serialLookup = default;
				bool hasSerialLookup = false;
				List<int> extraDead = null;
				for (int chunkIdx = 0; chunkIdx < chunks; chunkIdx++) {
					List<int> serialList = serialChunks[chunkIdx];
					int sCount = serialList.Count;
					if (sCount == 0) continue;
					if (!hasSerialLookup) {
						serialTileCache = NextTileMaskPass();
						serialLookup = new WorldCellLookup(bounds, world, client, hasBodies,
							bodyBoxes, serialTileCache, _tileMaskPass);
						hasSerialLookup = true;
						extraDead = _serialExtraDead ??= new List<int>(64);
						extraDead.Clear();
					}
					for (int k = 0; k < sCount; k++) {
						int idx = serialList[k];
						if (!AdvanceAuthoredSlot(ref _p[idx], time, bounds, ref serialLookup, slotRandom, airflowCache, airflowPass))
							extraDead.Add(idx);
					}
				}
				RemoveParallelDead(deadChunks, chunks, extraDead);
				return;
			}
			var tileCache = NextTileMaskPass();
			var cellLookup = new WorldCellLookup(bounds, world, client, hasBodies,
				bodyBoxes, tileCache, _tileMaskPass);
			for (int i = 0; i < _count; i++) {
				ref P p = ref _p[i];
				if (!p.NativeSlot) continue;
				if (p.KeepBirthFrame) {
					p.Flags &= unchecked((ushort)~FlagKeepBirthFrame);
					p.PrevPos = p.Pos;
					continue;
				}
				if (!AdvanceAuthoredSlot(ref p, time, bounds, ref cellLookup, slotRandom, airflowCache, airflowPass)) RemoveAt(i--);
			}
		}
	}

	private byte TryAdvanceAuthoredSlotParallel(ref P p, float time, ParticleUpdateBounds bounds,
		ref WorldCellLookup cellLookup, AirflowCacheSlot[] airflowCache, int airflowPass,
		ref int airQX, ref int airQY, ref int airScaleBits, ref float airVx, ref float airVy)
	{
		const float dt = WorldScale.NoitaEntityDelta;
		const float px = NoitaScale.Px;
		const float invPx = 1f / px;
		const float invTicks = 1f / NoitaScale.TicksPerSecondF;
		const float dtTicks = dt * NoitaScale.TicksPerSecondF;
		const float velocityScale = NoitaScale.TicksPerSecondF * invPx;
		const float invVelocityScale = px * invTicks;
		const float gravityScale = velocityScale * NoitaScale.TicksPerSecondF * dt;
		float nextLifeTicks = p.Life - dtTicks;
		if (nextLifeTicks < 0f)
			return ParallelStepDead;
		Vector2 centre = p.Pos * invPx, speed = p.Vel * velocityScale;
		Vector2 target = centre + speed * dt;
		int txi = (int)target.X, tyi = (int)target.Y;
		if (!bounds.Contains(txi, tyi))
			return ParallelStepDead;
		float nextAlpha = p.AlphaSpeed != 0f ? Math.Clamp(p.Alpha + p.AlphaSpeed * dt, 0f, 1f) : p.Alpha;
		if (p.Pull > 0) {
			var (anchor, force) = _attractors[p.Pull - 1];
			speed += (anchor * invPx - centre) * dt * force;
		}
		if (p.GravityX != 0f) speed.X += p.GravityX * gravityScale;
		if (p.Gravity != 0f) speed.Y += p.Gravity * gravityScale;
		if (p.AirForce > 0f) {
			int qx = (int)MathF.Floor(target.X), qy = (int)MathF.Floor(target.Y);
			int sBits = BitConverter.SingleToInt32Bits(p.AirScale);
			float x, y;
			if (qx == airQX && qy == airQY && sBits == airScaleBits) {
				x = airVx;
				y = airVy;
			}
			else {
				(x, y) = SampleAirflowUnitCached(airflowCache, airflowPass, target.X, target.Y, p.AirScale, time);
				airQX = qx; airQY = qy; airScaleBits = sBits; airVx = x; airVy = y;
			}
			speed.X += x * p.AirForce;
			speed.Y += y * p.AirForce;
		}
		if (p.Drag != 0f) speed -= speed * (p.Drag * NoitaScale.TicksPerSecondF) * dt;
		if (!p.Collide) {
			if (p.DrawLong) p.Previous = p.Pos;
			p.PrevPos = p.Pos;
			p.Pos = target * px;
			p.Vel = speed * invVelocityScale;
			p.Alpha = nextAlpha;
			p.Life = nextLifeTicks;
			return ParallelStepOk;
		}
		float lastCellX = p.LastCell.X * invPx, lastCellY = p.LastCell.Y * invPx;
		float dx = target.X - lastCellX, dy = target.Y - lastCellY;
		float distSq = dx * dx + dy * dy;
		if (distSq < 0.249f) {
			if (p.DrawLong) p.Previous = p.Pos;
			p.PrevPos = p.Pos;
			p.Pos = target * px;
			p.Vel = speed * invVelocityScale;
			p.Alpha = nextAlpha;
			p.Life = nextLifeTicks;
			return ParallelStepOk;
		}
		if (distSq <= 3600f &&
			MathF.Abs(centre.X - lastCellX) <= 1.5f &&
			MathF.Abs(centre.Y - lastCellY) <= 1.5f) {
			int pxi = (int)centre.X, pyi = (int)centre.Y;
			int minX = (pxi < txi ? pxi : txi) - 1;
			int maxX = (pxi > txi ? pxi : txi) + 1;
			int minY = (pyi < tyi ? pyi : tyi) - 1;
			int maxY = (pyi > tyi ? pyi : tyi) + 1;
			if (cellLookup.IsEmptyCorridor(minX, minY, maxX, maxY)) {
				if (p.DrawLong) p.Previous = p.Pos;
				p.PrevPos = p.Pos;
				p.Pos = target * px;
				p.LastCell = new Vector2(txi * px, tyi * px);
				p.Vel = speed * invVelocityScale;
				p.Alpha = nextAlpha;
				p.Life = nextLifeTicks;
				return ParallelStepOk;
			}
		}
		return ParallelStepSerial;
	}

	private bool AdvanceAuthoredSlot<TCell>(ref P p, float time, ParticleUpdateBounds bounds, ref TCell cellLookup, SlotRandomLookup slotRandom,
		AirflowCacheSlot[] airflowCache = null, int airflowPass = 0)
		where TCell : struct, Core.Cells.CosmeticParticleMotion.IParticleCorridorLookup
	{
		const float dt = WorldScale.NoitaEntityDelta;
		const float px = NoitaScale.Px;
		const float invPx = 1f / px;
		const float invTicks = 1f / NoitaScale.TicksPerSecondF;
		const float dtTicks = dt * NoitaScale.TicksPerSecondF;
		const float velocityScale = NoitaScale.TicksPerSecondF * invPx;
		const float invVelocityScale = px * invTicks;
		const float gravityScale = velocityScale * NoitaScale.TicksPerSecondF * dt;
		Vector2 centre = p.Pos * invPx, speed = p.Vel * velocityScale;
		// The native pass forms the destination from the incoming motion, then uses accelerated velocity for contacts.
		Vector2 target = centre + speed * dt;
		if (p.AlphaSpeed != 0f)
			p.Alpha = Math.Clamp(p.Alpha + p.AlphaSpeed * dt, 0f, 1f);
		if (p.Pull > 0) {
			var (anchor, force) = _attractors[p.Pull - 1];
			speed += (anchor * invPx - centre) * dt * force;
		}
		if (p.GravityX != 0f) speed.X += p.GravityX * gravityScale;
		if (p.Gravity != 0f) speed.Y += p.Gravity * gravityScale;
		if (p.AirForce > 0f) {
			var (x, y) = airflowCache != null
				? SampleAirflowUnitCached(airflowCache, airflowPass, target.X, target.Y, p.AirScale, time)
				: Core.Cells.Airflow.Push(target.X, target.Y, 1f, p.AirScale, time);
			speed.X += x * p.AirForce;
			speed.Y += y * p.AirForce;
		}
		if (p.Drag != 0f) speed -= speed * (p.Drag * NoitaScale.TicksPerSecondF) * dt;

		if (!p.Collide) {
			float nextLifeTicks = p.Life - dtTicks;
			if (!bounds.Contains((int)target.X, (int)target.Y) || nextLifeTicks < 0f)
				return false;
			if (p.DrawLong)
				p.Previous = p.Pos;
			p.PrevPos = p.Pos;
			p.Pos = target * px;
			p.Vel = speed * invVelocityScale;
			p.Life = nextLifeTicks;
			return true;
		}
		float lastCellX = p.LastCell.X * invPx, lastCellY = p.LastCell.Y * invPx;
		float dx = target.X - lastCellX, dy = target.Y - lastCellY;
		float distSq = dx * dx + dy * dy;
		if (distSq < 0.249f) {
			float nextLifeTicks = p.Life - dtTicks;
			if (!bounds.Contains((int)target.X, (int)target.Y) || nextLifeTicks < 0f)
				return false;
			if (p.DrawLong)
				p.Previous = p.Pos;
			p.PrevPos = p.Pos;
			p.Pos = target * px;
			p.Vel = speed * invVelocityScale;
			p.Life = nextLifeTicks;
			return true;
		}

		float nextLifeTicksCorridor = p.Life - dtTicks;
		int txi = (int)target.X, tyi = (int)target.Y;
		if (!bounds.Contains(txi, tyi) || nextLifeTicksCorridor < 0f)
			return false;
		if (distSq <= 3600f &&
			MathF.Abs(centre.X - lastCellX) <= 1.5f &&
			MathF.Abs(centre.Y - lastCellY) <= 1.5f) {
			int pxi = (int)centre.X, pyi = (int)centre.Y;
			int minX = (pxi < txi ? pxi : txi) - 1;
			int maxX = (pxi > txi ? pxi : txi) + 1;
			int minY = (pyi < tyi ? pyi : tyi) - 1;
			int maxY = (pyi > tyi ? pyi : tyi) + 1;
			if (cellLookup.IsEmptyCorridor(minX, minY, maxX, maxY)) {
				if (p.DrawLong)
					p.Previous = p.Pos;
				p.PrevPos = p.Pos;
				p.Pos = target * px;
				p.LastCell = new Vector2(txi * px, tyi * px);
				p.Vel = speed * invVelocityScale;
				p.Life = nextLifeTicksCorridor;
				return true;
			}
		}

		float nextLife = p.Life * invTicks - dt;
		var motion = new CosmeticParticleState {
			Position = new(centre.X, centre.Y), LastCell = new(lastCellX, lastCellY),
			Velocity = new(speed.X, speed.Y), Life = nextLife, CellType = p.CellType, Bounces = p.Bounces,
		};
		var result = CosmeticParticleMotion.Move(ref motion, new(target.X, target.Y), bounds, true, ref cellLookup, slotRandom);
		if (result == ParticleContactResult.Dead || motion.Life < 0f) return false;
		var nextPos = new Vector2(motion.Position.X, motion.Position.Y) * px;
		if (p.DrawLong) {
			if (result == ParticleContactResult.Bounced) {
				Vector2 delta = p.Pos - nextPos;
				p.Previous = delta == Vector2.Zero ? nextPos : nextPos + Vector2.Normalize(delta) * (motion.Velocity.Length() * dt * px);
			}
			else {
				p.Previous = p.Pos;
			}
		}
		p.PrevPos = p.Pos;
		p.Pos = nextPos;
		p.LastCell = new Vector2(motion.LastCell.X, motion.LastCell.Y) * px;
		if (result == ParticleContactResult.Bounced) {
			p.Vel = new Vector2(motion.Velocity.X, motion.Velocity.Y) * invVelocityScale;
			p.Life = NoitaScale.SecondsToTicks(motion.Life);
			p.SetFlag(FlagBounces, motion.Bounces);
		}
		else {
			p.Vel = speed * invVelocityScale;
			p.Life = nextLifeTicksCorridor;
		}
		return true;
	}

	private float ContactSlotRandom(float min, float max) => _nativeSlotWorld is { } world
		? NoitaRandom.RangeF(ref world.MaterialParticleRandom, min, max)
		: ContactRandom(min, max);

	private static int AppendBucket(ref int[] arr, ref int count, int value)
	{
		if (count == arr.Length)
			Array.Resize(ref arr, arr.Length * 2);
		int slot = count++;
		arr[slot] = value;
		return slot;
	}

	private void RemoveFromBucket(int[] arr, ref int count, int slot)
	{
		int last = --count;
		if (slot != last) {
			int movedParticle = arr[last];
			arr[slot] = movedParticle;
			_p[movedParticle].BucketSlot = slot;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void AddBucketEntry(int index, GridParticleAppearance appearance, bool glow)
	{
		ref P p = ref _p[index];
		if (appearance == GridParticleAppearance.Rear) {
			p.BucketSlot = AppendBucket(ref _rearIndices, ref _rearCount, index);
			if (glow) _rearAdditiveCount++;
		}
		else if (GridParticleGlow.HasHalo(appearance)) {
			p.BucketSlot = AppendBucket(ref _haloIndices, ref _haloCount, index);
		}
		else if (glow) {
			p.BucketSlot = AppendBucket(ref _additiveIndices, ref _additiveCount, index);
		}
		else {
			p.BucketSlot = -1;
		}
	}

	private void RemoveAt(int index)
	{
		_satCacheMask = 0;
		ref P dead = ref _p[index];
		if (dead.NativeSlot) _nativeSlots--;
		ReleaseStamp(dead.StampIndex);
		int deadSlot = dead.BucketSlot;
		if (deadSlot >= 0) {
			if (dead.Appearance == GridParticleAppearance.Rear) {
				if (dead.Glow) _rearAdditiveCount--;
				RemoveFromBucket(_rearIndices, ref _rearCount, deadSlot);
			}
			else if (GridParticleGlow.HasHalo(dead.Appearance)) {
				RemoveFromBucket(_haloIndices, ref _haloCount, deadSlot);
			}
			else if (dead.Glow) {
				RemoveFromBucket(_additiveIndices, ref _additiveCount, deadSlot);
			}
		}
		int last = --_count;
		if (index != last) {
			_p[index] = _p[last];
			int movedSlot = _p[index].BucketSlot;
			if (movedSlot >= 0) {
				ref P moved = ref _p[index];
				if (moved.Appearance == GridParticleAppearance.Rear)
					_rearIndices[movedSlot] = index;
				else if (GridParticleGlow.HasHalo(moved.Appearance))
					_haloIndices[movedSlot] = index;
				else if (moved.Glow)
					_additiveIndices[movedSlot] = index;
			}
		}
	}

	/// <summary>Pulls particles within radius towards a point (black holes); strength in world px/frame².</summary>
	public void Attract(Vector2 center, float radius, float strength)
	{
		float r2 = radius * radius;
		for (int i = 0; i < _count; i++) {
			ref P p = ref _p[i];
			Vector2 d = center - p.Pos;
			float l2 = d.LengthSquared();
			if (l2 > r2 || l2 < 1)
				continue;
			if (l2 < 36) {
				p.Life = 0;
				continue;
			}
			p.Vel += d / MathF.Sqrt(l2) * strength;
		}
	}

	/// <summary>
	/// The ordinary front layer and sharp additive particles. Authored halos enter the temporal particle source separately.
	/// </summary>
	public void Draw(SpriteBatch sb, bool additivePass) => Draw(sb, additivePass, rearPass: false);

	internal void DrawRear(SpriteBatch sb) => Draw(sb, additivePass: false, rearPass: true);

	private struct LightCacheSlot
	{
		public int QX, QY, Pass;
		public Color Light;
	}

	private LightCacheSlot[] _lightCache;
	private int _lightCachePass;

	private void Draw(SpriteBatch sb, bool additivePass, bool rearPass)
	{
		bool hasRearStage = EntitySystem.HasGridRearStage;
		if (rearPass) {
			if (_rearCount == 0 || !hasRearStage)
				return;
		}
		Texture2D px = TextureAssets.MagicPixel.Value;
		var src = new Rectangle(0, 0, 1, 1);
		Vector2 screen = Main.screenPosition;
		if (!rearPass) {
			if (Fire.Count > 0)
				DrawFire(sb, additivePass, px, screen);
			if (additivePass ? !HasAdditiveWork(hasRearStage) : (_count == 0 || _count == _rearCount && hasRearStage))
				return;
		}
		Rectangle view = DrawView(sb);
		int longPad = (int)(Core.Cells.ParticleRaster.MaxLength * NoitaScale.Px);
		float viewLeft = view.Left, viewRight = view.Right, viewTop = view.Top, viewBottom = view.Bottom;
		float longLeft = viewLeft - longPad, longRight = viewRight + longPad, longTop = viewTop - longPad, longBottom = viewBottom + longPad;
		var coverage = !rearPass && !additivePass && _haloCount > 0
			? ScenePostEffects.BeginForegroundAlbedo(EntitySystem.SharedSpritePixelFilter) : null;
		if (coverage != null && _haloCount > 256)
			coverage.ReserveSharpParticles(_haloCount);
		bool interpolate = RenderInterpolation.IsActiveAndAlpha(out float alpha);
		Vector2 screenPlusPx = screen + new Vector2(NoitaScale.Px);
		if (!rearPass && !additivePass && (!hasRearStage || _rearCount == 0) && _haloCount == _count) {
			for (int i = 0; i < _count; i++) {
				ref P p = ref _p[i];
				if (IsStampHidden(p.StampIndex)) continue;
				if (p.FungalSurface && p.Life == p.MaxLife) continue;
				byte opacity = GridParticleGlow.SharpOpacity(p.Alpha);
				if (opacity == 0) continue;
				float minX, maxX, minY, maxY;
				if (interpolate) {
					if (p.PrevPos.X < p.Pos.X) { minX = p.PrevPos.X; maxX = p.Pos.X; }
					else { minX = p.Pos.X; maxX = p.PrevPos.X; }
					if (p.PrevPos.Y < p.Pos.Y) { minY = p.PrevPos.Y; maxY = p.Pos.Y; }
					else { minY = p.Pos.Y; maxY = p.PrevPos.Y; }
				}
				else {
					minX = maxX = p.Pos.X;
					minY = maxY = p.Pos.Y;
				}
				if (p.DrawLong) {
					if (maxX < longLeft || minX >= longRight || maxY < longTop || minY >= longBottom)
						continue;
				}
				else if (maxX < viewLeft || minX >= viewRight || maxY < viewTop || minY >= viewBottom)
					continue;
				Vector2 haloDrawPos = interpolate ? Vector2.Lerp(p.PrevPos, p.Pos, alpha) : p.Pos;
				if (coverage != null) {
					Color color = p.Color;
					color.A = opacity;
					Vector2 at = NativeParticleCenter(p, haloDrawPos) - screenPlusPx;
					float scaleX = NoitaScale.Px, cos = 1f, sin = 0f;
					if (p.DrawLong) {
						float dx = (p.Pos.X - p.Previous.X) * (1f / NoitaScale.Px);
						float dy = (p.Pos.Y - p.Previous.Y) * (1f / NoitaScale.Px);
						float dist = MathF.Sqrt(dx * dx + dy * dy);
						scaleX *= MathF.Min(ParticleRaster.MaxLength, dist + 1f);
						if (dist > 0f) {
							float inv = 1f / dist;
							cos = dx * inv;
							sin = dy * inv;
						}
					}
					coverage.AddSharpParticle(at.X, at.Y, scaleX, cos, sin, color);
				}
				else {
					DrawSharp(sb, px, src, screenPlusPx, p, haloDrawPos, opacity, null);
				}
			}
			return;
		}
		LightCacheSlot[] lightCache = null;
		int lightPass = 0;
		if (!additivePass) {
			lightCache = _lightCache ??= new LightCacheSlot[2048];
			if (++_lightCachePass == 0) {
				Array.Clear(lightCache);
				_lightCachePass = 1;
			}
			lightPass = _lightCachePass;
		}
		if (rearPass) {
			for (int idx = 0; idx < _rearCount; idx++)
				DrawParticle(sb, px, src, screen, screenPlusPx, viewLeft, viewRight, viewTop, viewBottom, longLeft, longRight, longTop, longBottom,
					coverage, interpolate, alpha, additivePass: false, lightCache, lightPass, ref _p[_rearIndices[idx]]);
			return;
		}
		if (additivePass) {
			for (int idx = 0; idx < _additiveCount; idx++)
				DrawParticle(sb, px, src, screen, screenPlusPx, viewLeft, viewRight, viewTop, viewBottom, longLeft, longRight, longTop, longBottom,
					coverage, interpolate, alpha, additivePass: true, null, 0, ref _p[_additiveIndices[idx]]);
			if (!hasRearStage && _rearAdditiveCount > 0) {
				for (int idx = 0; idx < _rearCount; idx++) {
					ref P p = ref _p[_rearIndices[idx]];
					if (p.Glow)
						DrawParticle(sb, px, src, screen, screenPlusPx, viewLeft, viewRight, viewTop, viewBottom, longLeft, longRight, longTop, longBottom,
							coverage, interpolate, alpha, additivePass: true, null, 0, ref p);
				}
			}
			return;
		}
		if (hasRearStage && _rearCount > 0) {
			for (int i = 0; i < _count; i++) {
				ref P p = ref _p[i];
				if (p.Appearance == GridParticleAppearance.Rear)
					continue;
				DrawParticle(sb, px, src, screen, screenPlusPx, viewLeft, viewRight, viewTop, viewBottom, longLeft, longRight, longTop, longBottom,
					coverage, interpolate, alpha, additivePass: false, lightCache, lightPass, ref p);
			}
		}
		else {
			for (int i = 0; i < _count; i++)
				DrawParticle(sb, px, src, screen, screenPlusPx, viewLeft, viewRight, viewTop, viewBottom, longLeft, longRight, longTop, longBottom,
					coverage, interpolate, alpha, additivePass: false, lightCache, lightPass, ref _p[i]);
		}
	}

	private void DrawParticle(SpriteBatch sb, Texture2D px, Rectangle src, Vector2 screen, Vector2 screenPlusPx,
		float viewLeft, float viewRight, float viewTop, float viewBottom,
		float longLeft, float longRight, float longTop, float longBottom,
		SpriteParticleCoverage coverage, bool interpolate, float alpha, bool additivePass,
		LightCacheSlot[] lightCache, int lightPass, ref P p)
	{
		if (IsStampHidden(p.StampIndex)) return;
		if (p.FungalSurface && p.Life == p.MaxLife) return;
		float minX, maxX, minY, maxY;
		if (interpolate) {
			if (p.PrevPos.X < p.Pos.X) { minX = p.PrevPos.X; maxX = p.Pos.X; }
			else { minX = p.Pos.X; maxX = p.PrevPos.X; }
			if (p.PrevPos.Y < p.Pos.Y) { minY = p.PrevPos.Y; maxY = p.Pos.Y; }
			else { minY = p.Pos.Y; maxY = p.PrevPos.Y; }
		}
		else {
			minX = maxX = p.Pos.X;
			minY = maxY = p.Pos.Y;
		}
		if (p.DrawLong) {
			if (maxX < longLeft || minX >= longRight || maxY < longTop || minY >= longBottom)
				return;
		}
		else if (maxX < viewLeft || minX >= viewRight || maxY < viewTop || minY >= viewBottom)
			return;
		if (GridParticleGlow.HasHalo(p.Appearance)) {
			byte opacity = GridParticleGlow.SharpOpacity(p.Alpha);
			if (opacity == 0) return;
			Vector2 haloDrawPos = interpolate ? Vector2.Lerp(p.PrevPos, p.Pos, alpha) : p.Pos;
			DrawSharp(sb, px, src, screenPlusPx, p, haloDrawPos, opacity, coverage);
			return;
		}
		if (p.NoitaAlpha && p.Alpha <= 0f) return;
		Vector2 drawPos = interpolate ? Vector2.Lerp(p.PrevPos, p.Pos, alpha) : p.Pos;
		float a;
		Color c = p.Color;
		if (p.NoitaAlpha) {
			a = p.Alpha;
			if (p.FungalSurface)
				a *= Math.Min(1, p.Life / NoitaScale.TicksPerSecondF);
			a *= additivePass ? 0.55f : 1f;
			c.A = 255;
		}
		else
			a = (p.Fade ? p.Life / p.MaxLife : 1f) * (additivePass ? 0.55f : p.Glow ? 0.85f : 1f);
		if (a <= 0f) return;
		if (!additivePass) {
			int qx = (int)drawPos.X >> 3, qy = (int)drawPos.Y >> 3;
			int slot = ((qx * 73856093) ^ (qy * 19349663)) & 2047;
			ref LightCacheSlot entry = ref lightCache[slot];
			Color light;
			if (entry.Pass == lightPass && entry.QX == qx && entry.QY == qy) {
				light = entry.Light;
			}
			else {
				light = WorldLight.At(drawPos);
				entry.QX = qx;
				entry.QY = qy;
				entry.Pass = lightPass;
				entry.Light = light;
			}
			c = c.MultiplyRGB(light);
		}
		if (p.DrawLong)
			DrawLongCore(sb, px, src, screenPlusPx, drawPos, (p.Pos - p.Previous) / NoitaScale.Px, c * a, p.DrawOnGrid);
		else if (p.NativeSlot || p.Continuous)
			sb.Draw(px, NativeParticleCenter(p, drawPos) - screenPlusPx, src, c * a, 0, Vector2.Zero,
				NoitaScale.Px, SpriteEffects.None, 0);
		else if (p.DrawOnGrid)
			sb.Draw(px, SnapToGrid(drawPos) - screen, src, c * a, 0, Vector2.Zero, NoitaScale.Px, SpriteEffects.None, 0);
		else
			sb.Draw(px, new Vector2((int)(drawPos.X - screen.X) & ~((int)NoitaScale.Px - 1), (int)(drawPos.Y - screen.Y) & ~((int)NoitaScale.Px - 1)), src, c * a, 0, Vector2.Zero, NoitaScale.Px, SpriteEffects.None, 0);
	}

	private static void DrawLongCore(SpriteBatch batch, Texture2D pixel, Rectangle source, Vector2 screenPlusPx,
		Vector2 at, Vector2 delta, Color color, bool onGrid)
	{
		var (length, angle) = Core.Cells.ParticleRaster.Long(delta.X, delta.Y);
		const float scale = NoitaScale.Px;
		if (onGrid)
			at = SnapToGrid(at);
		batch.Draw(pixel, at - screenPlusPx, source, color, angle, Vector2.Zero, new Vector2(length * scale, scale), SpriteEffects.None, 0);
	}

	// The native pass submits straight material RGB and the current alpha. Its foreground gains RGB * alpha and alpha
	// squared. The halo enters a different texture.
	private static void DrawSharp(SpriteBatch batch, Texture2D pixel, Rectangle source, Vector2 screenPlusPx,
		in P particle, Vector2 drawPos, byte opacity, SpriteParticleCoverage coverage)
	{
		Color color = particle.Color;
		color.A = opacity;
		Vector2 at = NativeParticleCenter(particle, drawPos) - screenPlusPx;
		float scaleX = NoitaScale.Px;
		float angle = 0f;
		if (particle.DrawLong) {
			Vector2 delta = (particle.Pos - particle.Previous) * (1f / NoitaScale.Px);
			var line = ParticleRaster.Long(delta.X, delta.Y);
			scaleX *= line.Length;
			angle = line.Angle;
		}
		if (coverage != null) {
			coverage.AddSharpParticle(at.X, at.Y, scaleX, angle, color);
			return;
		}
		// A combined host scene has already drawn its sky. Apply the sharp pixel’s coverage directly.
		batch.Draw(pixel, at, source, Color.FromNonPremultiplied(color.R, color.G, color.B, color.A),
			angle, Vector2.Zero, new Vector2(scaleX, NoitaScale.Px), SpriteEffects.None, 0f);
	}

	private static Rectangle DrawView(SpriteBatch batch)
	{
		Matrix m = Main.GameViewMatrix.TransformationMatrix;
		Viewport viewport = batch.GraphicsDevice.Viewport;
		Vector2 screen = Main.screenPosition;
		if (m.M12 == 0f && m.M21 == 0f && m.M11 != 0f && m.M22 != 0f) {
			float invX = 1f / m.M11, invY = 1f / m.M22;
			float ax = -m.M41 * invX, bx = (viewport.Width - m.M41) * invX;
			float ay = -m.M42 * invY, by = (viewport.Height - m.M42) * invY;
			float minX = (ax < bx ? ax : bx) + screen.X, maxX = (ax > bx ? ax : bx) + screen.X;
			float minY = (ay < by ? ay : by) + screen.Y, maxY = (ay > by ? ay : by) + screen.Y;
			int rx = (int)MathF.Floor(minX), ry = (int)MathF.Floor(minY);
			return new(rx - 32, ry - 32, (int)MathF.Ceiling(maxX) - rx + 64, (int)MathF.Ceiling(maxY) - ry + 64);
		}
		Matrix inverse = Matrix.Invert(m);
		Vector2 a = Vector2.Transform(Vector2.Zero, inverse), b = Vector2.Transform(new(viewport.Width, 0), inverse);
		Vector2 c = Vector2.Transform(new(0, viewport.Height), inverse), d = Vector2.Transform(new(viewport.Width, viewport.Height), inverse);
		Vector2 min = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d)) + screen;
		Vector2 max = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d)) + screen;
		int x = (int)MathF.Floor(min.X), y = (int)MathF.Floor(min.Y);
		return new(x - 32, y - 32, (int)MathF.Ceiling(max.X) - x + 64, (int)MathF.Ceiling(max.Y) - y + 64);
	}

	private static Vector2 NativeParticleCenter(in P p, Vector2 pos)
	{
		if (!p.NativeSlot) return p.DrawOnGrid ? SnapToGrid(pos) : pos + new Vector2(NoitaScale.Px * .5f);
		if (!p.DrawOnGrid) return pos;
		return p.DrawLong ? SnapToGrid(pos) : SnapNativePoint(pos);
	}

	private static Vector2 SnapNativePoint(Vector2 world) => new Vector2(ParticleRaster.PointAnchor(world.X * (1f / NoitaScale.Px)),
		ParticleRaster.PointAnchor(world.Y * (1f / NoitaScale.Px))) * NoitaScale.Px;

	// Noita's cosmetic particle setup adds 0.5 cell before the grid point floors it.
	private static Vector2 SnapToGrid(Vector2 world) =>
		new Vector2(Core.Cells.ParticleRaster.GridAnchor(world.X * (1f / NoitaScale.Px)),
			Core.Cells.ParticleRaster.GridAnchor(world.Y * (1f / NoitaScale.Px))) * NoitaScale.Px;

	internal static void DrawWeatherPoint(SpriteBatch batch, Texture2D pixel, Rectangle source, Vector2 at, Color color, bool onGrid)
	{
		const float scale = NoitaScale.Px;
		if (onGrid)
			at = SnapNativePoint(at);
		Vector2 position = at - Main.screenPosition - new Vector2(scale);
		batch.Draw(pixel, position, source, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
		HostForegroundCoverage.Record(HostForegroundCoverage.Kind.Dust, batch, pixel, position, source, color,
			0f, Vector2.Zero, new Vector2(scale), SpriteEffects.None);
	}

	/// <param name="delta">Displacement since the previous update, in Noita pixels.</param>
	internal static void DrawLong(SpriteBatch batch, Texture2D pixel, Rectangle source, Vector2 at, Vector2 delta, Color color,
		bool onGrid, HostForegroundCoverage.Kind? coverage = null)
	{
		var (length, angle) = Core.Cells.ParticleRaster.Long(delta.X, delta.Y);
		const float scale = NoitaScale.Px;
		if (onGrid)
			at = SnapToGrid(at);
		Vector2 position = at - Main.screenPosition - new Vector2(scale);
		Vector2 size = new(length * scale, scale);
		batch.Draw(pixel, position, source, color, angle, Vector2.Zero, size, SpriteEffects.None, 0);
		if (coverage is { } kind)
			HostForegroundCoverage.Record(kind, batch, pixel, position, source, color,
				angle, Vector2.Zero, size, SpriteEffects.None);
	}

	/// <summary>
	/// Fire pixels as Noita draws them: a block of their size at the cell they are in, at RENDER_FIRE_SHARP_ALPHA with
	/// scene lighting applied to its raw colour when enabled (the native pass packs only the record RGB and lifetime
	/// opacity), then a glow <see cref="Core.Cells.FireParticles.GlowSize"/> px wide round it at
	/// RENDER_FIRE_GLOW_ALPHA.
	/// </summary>
	private void DrawFire(SpriteBatch sb, bool additivePass, Texture2D px, Vector2 screen)
	{
		const float P = NoitaScale.Px;
		if (!additivePass)
			return;
		var coverage = Fire.Count == 0 ? null : ScenePostEffects.BeginForegroundAlbedo(EntitySystem.SharedSpritePixelFilter);
		for (int i = 0; i < Fire.Count; i++) {
			Core.Cells.FireParticles.Record r = Fire[i];
			if (r.Stamp?.Hidden == true) continue;
			var c = new Color { PackedValue = r.Color | 0xFF000000 };
			Vector2 at = new Vector2((int)(r.X + 0.5f), (int)(r.Y + 0.5f)) * P - screen;
			byte opacity = (byte)(r.LifeFraction * (Core.Cells.FireParticles.SharpAlpha * 255f));
			c.A = opacity;
			if (coverage != null) {
				coverage.AddNormalBody(new(px, new Rectangle(0, 0, 1, 1), at, 0f, Vector2.Zero,
					new Vector2(r.Width * P, r.Height * P), SpriteEffects.None, 0f, new Color(255, 255, 255, opacity), c, Additive: true));
				continue;
			}
			// Without layered lighting, keep the fire's emissive core alongside its unlit halo.
			sb.Draw(px, new Rectangle((int)at.X, (int)at.Y, (int)(r.Width * P), (int)(r.Height * P)), c);
		}
		if (Fire.Count != 0 && !Rendering.ScenePostEffects.CapturesFire && FireGlowTexture is { } glow)
			DrawFireHalo(sb, glow, screen);
	}

	internal static Texture2D FireGlowTexture => NoitaRuntime.Texture1x("data/particles/particle_glow.png") is { IsLoaded: true } asset ? asset.Value : null;

	private VertexPositionColorTexture[] _glowStagingVerts;
	private int[] _glowChunkCounts;

	internal void DrawTemporalGlow(SpriteBatch batch, Rectangle view)
	{
		if (FireGlowTexture is not { } glow)
			return;

		bool interpolate = RenderInterpolation.IsActiveAndAlpha(out float alpha);
		const float px = NoitaScale.Px;
		const float normalReach = GridParticleGlow.HaloSize * px * 0.5f + px;
		const float normalHalfReach = GridParticleGlow.HaloSize * px * 0.5f;
		const float longReach = 36f * px;
		float viewLeft = view.Left, viewRight = view.Right, viewTop = view.Top, viewBottom = view.Bottom;

		if (TemporalGlow.ActiveParticleGlow is { } tg && !glow.IsDisposed) {
			int fireCount = Fire.Count;
			if (fireCount > 0) {
				var fireVerts = tg.ReserveHaloQuads(glow, fireCount, out int fireStart);
				ref VertexPositionColorTexture fireBaseRef = ref MemoryMarshal.GetArrayDataReference(fireVerts);
				const int fireSize = (int)(Core.Cells.FireParticles.GlowSize * px);
				const float fireHalf = fireSize * 0.5f;
				int fireQuads = 0;
				for (int i = 0; i < fireCount; i++) {
					Core.Cells.FireParticles.Record r = Fire[i];
					if (r.Stamp?.Hidden == true) continue;
					uint opacity = (byte)(r.LifeFraction * (Core.Cells.FireParticles.GlowAlpha * 255f));
					if (opacity == 0)
						continue;
					float x0 = (int)((int)(r.X + 0.5f) * px - fireHalf);
					float y0 = (int)((int)(r.Y + 0.5f) * px - fireHalf);
					float x1 = x0 + fireSize, y1 = y0 + fireSize;
					if (x1 <= viewLeft || x0 >= viewRight || y1 <= viewTop || y0 >= viewBottom)
						continue;
					var color = new Color { PackedValue = (r.Color & 0x00FFFFFF) | opacity << 24 };
					WriteHaloQuad(ref fireBaseRef, (fireStart + fireQuads) * 4, x0, y0, x1, y1, color);
					fireQuads++;
				}
				tg.CommitHaloQuads(fireQuads);
			}
			if (_haloCount == 0)
				return;

			var verts = tg.ReserveHaloQuads(glow, _haloCount, out int startQuad);
			int quadCount = 0;
			if (_haloCount >= 4096) {
				int totalSlots = _haloCount;
				const int GlowChunk = 2048;
				int chunks = (totalSlots + GlowChunk - 1) >> 11;
				int neededStaging = totalSlots * 4;
				if (_glowStagingVerts == null || _glowStagingVerts.Length < neededStaging)
					_glowStagingVerts = new VertexPositionColorTexture[Math.Max(neededStaging, 16384)];
				if (_glowChunkCounts == null || _glowChunkCounts.Length < chunks)
					_glowChunkCounts = new int[Math.Max(chunks, 64)];
				VertexPositionColorTexture[] staging = _glowStagingVerts;
				int[] chunkCounts = _glowChunkCounts;
				bool sequential = totalSlots == _count;
				P[] particles = _p;
				int[] haloIndices = _haloIndices;
				Parallel.For(0, chunks, ParallelismPolicy.ForClient(), chunkIdx => {
					int start = chunkIdx << 11;
					int end = Math.Min(start + GlowChunk, totalSlots);
					ref VertexPositionColorTexture stageRef = ref MemoryMarshal.GetArrayDataReference(staging);
					int baseVi = start * 4;
					int localQuads = 0;
					if (sequential) {
						for (int i = start; i < end; i++) {
							if (WriteTemporalGlowQuad(ref stageRef, baseVi + localQuads * 4, viewLeft, viewRight, viewTop, viewBottom,
								normalHalfReach, normalReach, longReach, interpolate, alpha, ref particles[i]))
								localQuads++;
						}
					}
					else {
						for (int idx = start; idx < end; idx++) {
							if (WriteTemporalGlowQuad(ref stageRef, baseVi + localQuads * 4, viewLeft, viewRight, viewTop, viewBottom,
								normalHalfReach, normalReach, longReach, interpolate, alpha, ref particles[haloIndices[idx]]))
								localQuads++;
						}
					}
					chunkCounts[chunkIdx] = localQuads;
				});
				int dstQuad = startQuad;
				for (int chunkIdx = 0; chunkIdx < chunks; chunkIdx++) {
					int cCount = chunkCounts[chunkIdx];
					if (cCount <= 0) continue;
					Array.Copy(staging, (chunkIdx << 11) * 4, verts, dstQuad * 4, cCount * 4);
					dstQuad += cCount;
				}
				quadCount = dstQuad - startQuad;
			}
			else {
				ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
				if (_haloCount == _count) {
					for (int i = 0; i < _count; i++) {
						if (WriteTemporalGlowQuad(ref baseRef, (startQuad + quadCount) * 4, viewLeft, viewRight, viewTop, viewBottom,
							normalHalfReach, normalReach, longReach, interpolate, alpha, ref _p[i]))
							quadCount++;
					}
				}
				else {
					for (int idx = 0; idx < _haloCount; idx++) {
						if (WriteTemporalGlowQuad(ref baseRef, (startQuad + quadCount) * 4, viewLeft, viewRight, viewTop, viewBottom,
							normalHalfReach, normalReach, longReach, interpolate, alpha, ref _p[_haloIndices[idx]]))
							quadCount++;
					}
				}
			}
			tg.CommitHaloQuads(quadCount);
			return;
		}

		DrawFireHalo(batch, glow, Vector2.Zero);
		if (_haloCount == 0)
			return;

		float texW = glow.Width, texH = glow.Height;
		Vector2 glowTexSize = new(texW, texH);
		Vector2 normalOrigin = new(texW * 0.5f, texH * 0.5f);
		Vector2 normalScale = new(GridParticleGlow.HaloSize * px / texW, GridParticleGlow.HaloSize * px / texH);

		if (_haloCount == _count) {
			for (int i = 0; i < _count; i++)
				DrawTemporalGlowParticle(batch, glow, glowTexSize, view, viewLeft, viewRight, viewTop, viewBottom,
					normalHalfReach, normalReach, longReach, normalOrigin, normalScale, interpolate, alpha, ref _p[i]);
		}
		else {
			for (int idx = 0; idx < _haloCount; idx++)
				DrawTemporalGlowParticle(batch, glow, glowTexSize, view, viewLeft, viewRight, viewTop, viewBottom,
					normalHalfReach, normalReach, longReach, normalOrigin, normalScale, interpolate, alpha, ref _p[_haloIndices[idx]]);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void WriteHaloQuad(ref VertexPositionColorTexture baseRef, int vi,
		float x0, float y0, float x1, float y1, Color color)
	{
		ref VertexPositionColorTexture v0 = ref Unsafe.Add(ref baseRef, vi);
		v0.Position.X = x0; v0.Position.Y = y0; v0.Position.Z = 0f;
		v0.Color = color; v0.TextureCoordinate.X = 0f; v0.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture v1 = ref Unsafe.Add(ref baseRef, vi + 1);
		v1.Position.X = x1; v1.Position.Y = y0; v1.Position.Z = 0f;
		v1.Color = color; v1.TextureCoordinate.X = 1f; v1.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture v2 = ref Unsafe.Add(ref baseRef, vi + 2);
		v2.Position.X = x1; v2.Position.Y = y1; v2.Position.Z = 0f;
		v2.Color = color; v2.TextureCoordinate.X = 1f; v2.TextureCoordinate.Y = 1f;
		ref VertexPositionColorTexture v3 = ref Unsafe.Add(ref baseRef, vi + 3);
		v3.Position.X = x0; v3.Position.Y = y1; v3.Position.Z = 0f;
		v3.Color = color; v3.TextureCoordinate.X = 0f; v3.TextureCoordinate.Y = 1f;
	}

	private const float CalibratedLongHaloAlpha = 0.08f;
	private const float CalibratedLongHaloHeight = 10f;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool WriteTemporalGlowQuad(ref VertexPositionColorTexture baseRef, int vi,
		float viewLeft, float viewRight, float viewTop, float viewBottom, float normalHalfReach, float normalReach,
		float longReach, bool interpolate, float alpha, ref P p)
	{
		if (p.Alpha <= 0f || p.GlowWeight == 0)
			return false;
		bool drawLong = p.DrawLong;
		float glowWeight = p.GlowWeight * (1f / 255f);
		if (!drawLong && p.Appearance != GridParticleAppearance.Ultrabright && p.Alpha * MathF.Min(p.Life, 60f) * glowWeight < 7.843f)
			return false;
		if (IsStampHidden(p.StampIndex))
			return false;
		const float px = NoitaScale.Px;
		if (!interpolate && !drawLong) {
			Vector2 atFast = NativeParticleCenter(p, p.Pos);
			float x0 = atFast.X - normalHalfReach, x1 = atFast.X + normalHalfReach;
			float y0 = atFast.Y - normalHalfReach, y1 = atFast.Y + normalHalfReach;
			if (x1 <= viewLeft || x0 >= viewRight || y1 <= viewTop || y0 >= viewBottom)
				return false;
			float lifeFactor = Math.Clamp(p.Life * (1f / WorldScale.TicksPerSecondF), 0f, 1f);
			float boost = p.Appearance == GridParticleAppearance.Ultrabright ? 50f : 1f;
			byte haloAlphaFast = (byte)Math.Clamp((int)(p.Alpha * lifeFactor * 0.03f * boost * glowWeight * 255f), 0, byte.MaxValue);
			if (haloAlphaFast == 0)
				return false;
			Color colorFast = p.Color;
			colorFast.A = haloAlphaFast;
			WriteHaloQuad(ref baseRef, vi, x0, y0, x1, y1, colorFast);
			return true;
		}
		float minX, maxX, minY, maxY;
		if (interpolate) {
			if (p.PrevPos.X < p.Pos.X) { minX = p.PrevPos.X; maxX = p.Pos.X; }
			else { minX = p.Pos.X; maxX = p.PrevPos.X; }
			if (p.PrevPos.Y < p.Pos.Y) { minY = p.PrevPos.Y; maxY = p.Pos.Y; }
			else { minY = p.Pos.Y; maxY = p.PrevPos.Y; }
		}
		else {
			minX = maxX = p.Pos.X;
			minY = maxY = p.Pos.Y;
		}
		float reach = drawLong ? longReach : normalReach;
		if (maxX + reach <= viewLeft || minX - reach >= viewRight || maxY + reach <= viewTop || minY - reach >= viewBottom)
			return false;

		float lifeScale = Math.Clamp(p.Life * (1f / WorldScale.TicksPerSecondF), 0f, 1f);
		float coeff = drawLong ? CalibratedLongHaloAlpha : 0.03f;
		float ultraBoost = p.Appearance == GridParticleAppearance.Ultrabright ? (drawLong ? 3f : 50f) : 1f;
		byte haloAlpha = (byte)Math.Clamp((int)(p.Alpha * lifeScale * coeff * ultraBoost * glowWeight * 255f), 0, byte.MaxValue);
		if (haloAlpha == 0)
			return false;
		Color color = p.Color;
		color.A = haloAlpha;

		Vector2 drawPos = interpolate ? Vector2.Lerp(p.PrevPos, p.Pos, alpha) : p.Pos;
		Vector2 at = NativeParticleCenter(p, drawPos);
		if (!drawLong) {
			float x0 = at.X - normalHalfReach, x1 = at.X + normalHalfReach;
			float y0 = at.Y - normalHalfReach, y1 = at.Y + normalHalfReach;
			if (x1 <= viewLeft || x0 >= viewRight || y1 <= viewTop || y0 >= viewBottom)
				return false;
			WriteHaloQuad(ref baseRef, vi, x0, y0, x1, y1, color);
			return true;
		}
		float dx = (p.Pos.X - p.Previous.X) * (1f / px);
		float dy = (p.Pos.Y - p.Previous.Y) * (1f / px);
		float dist = MathF.Sqrt(dx * dx + dy * dy);
		float len = MathF.Min(ParticleRaster.MaxLength, dist + 1f);
		float width = CalibratedLongHaloHeight + 1.5f * len;
		float before = (CalibratedLongHaloHeight + len) * 0.5f;
		float cos = 1f, sin = 0f;
		if (dist > 0f) {
			float inv = 1f / dist;
			cos = dx * inv;
			sin = dy * inv;
		}
		float posX = at.X - px, posY = at.Y - px;
		float cx = posX + cos * ((width * .5f - before) * px);
		float cy = posY + sin * ((width * .5f - before) * px);
		float halfX = (MathF.Abs(cos) * width + MathF.Abs(sin) * CalibratedLongHaloHeight) * px * .5f;
		float halfY = (MathF.Abs(sin) * width + MathF.Abs(cos) * CalibratedLongHaloHeight) * px * .5f;
		if (cx + halfX <= viewLeft || cx - halfX >= viewRight || cy + halfY <= viewTop || cy - halfY >= viewBottom)
			return false;
		float ox = -before * px, oy = -CalibratedLongHaloHeight * px * .5f;
		float v0x = posX + (ox * cos - oy * sin), v0y = posY + (ox * sin + oy * cos);
		float w = width * px, h = CalibratedLongHaloHeight * px;
		float ux = w * cos, uy = w * sin;
		float vx = -h * sin, vy = h * cos;
		ref VertexPositionColorTexture q0 = ref Unsafe.Add(ref baseRef, vi);
		q0.Position.X = v0x; q0.Position.Y = v0y; q0.Position.Z = 0f;
		q0.Color = color; q0.TextureCoordinate.X = 0f; q0.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture q1 = ref Unsafe.Add(ref baseRef, vi + 1);
		q1.Position.X = v0x + ux; q1.Position.Y = v0y + uy; q1.Position.Z = 0f;
		q1.Color = color; q1.TextureCoordinate.X = 1f; q1.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture q2 = ref Unsafe.Add(ref baseRef, vi + 2);
		q2.Position.X = v0x + ux + vx; q2.Position.Y = v0y + uy + vy; q2.Position.Z = 0f;
		q2.Color = color; q2.TextureCoordinate.X = 1f; q2.TextureCoordinate.Y = 1f;
		ref VertexPositionColorTexture q3 = ref Unsafe.Add(ref baseRef, vi + 3);
		q3.Position.X = v0x + vx; q3.Position.Y = v0y + vy; q3.Position.Z = 0f;
		q3.Color = color; q3.TextureCoordinate.X = 0f; q3.TextureCoordinate.Y = 1f;
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void DrawTemporalGlowParticle(SpriteBatch batch, Texture2D glow, Vector2 glowTexSize, Rectangle view,
		float viewLeft, float viewRight, float viewTop, float viewBottom, float normalHalfReach, float normalReach,
		float longReach, Vector2 normalOrigin, Vector2 normalScale, bool interpolate, float alpha, ref P p)
	{
		if (p.Alpha <= 0f || p.GlowWeight == 0)
			return;
		bool drawLong = p.DrawLong;
		float glowWeight = p.GlowWeight * (1f / 255f);
		if (!drawLong && p.Appearance != GridParticleAppearance.Ultrabright && p.Alpha * MathF.Min(p.Life, 60f) * glowWeight < 7.843f)
			return;
		if (IsStampHidden(p.StampIndex))
			return;
		if (!interpolate && !drawLong) {
			Vector2 atFast = NativeParticleCenter(p, p.Pos);
			if (atFast.X + normalHalfReach <= viewLeft || atFast.X - normalHalfReach >= viewRight ||
				atFast.Y + normalHalfReach <= viewTop || atFast.Y - normalHalfReach >= viewBottom)
				return;
			float lifeFactor = Math.Clamp(p.Life * (1f / WorldScale.TicksPerSecondF), 0f, 1f);
			float boost = p.Appearance == GridParticleAppearance.Ultrabright ? 50f : 1f;
			byte haloAlphaFast = (byte)Math.Clamp((int)(p.Alpha * lifeFactor * 0.03f * boost * glowWeight * 255f), 0, byte.MaxValue);
			if (haloAlphaFast == 0)
				return;
			Color colorFast = p.Color;
			colorFast.A = haloAlphaFast;
			batch.Draw(glow, atFast, null, colorFast, 0f, normalOrigin, normalScale, SpriteEffects.None, 0f);
			return;
		}
		float minX, maxX, minY, maxY;
		if (interpolate) {
			if (p.PrevPos.X < p.Pos.X) { minX = p.PrevPos.X; maxX = p.Pos.X; }
			else { minX = p.Pos.X; maxX = p.PrevPos.X; }
			if (p.PrevPos.Y < p.Pos.Y) { minY = p.PrevPos.Y; maxY = p.Pos.Y; }
			else { minY = p.Pos.Y; maxY = p.PrevPos.Y; }
		}
		else {
			minX = maxX = p.Pos.X;
			minY = maxY = p.Pos.Y;
		}
		float reach = drawLong ? longReach : normalReach;
		if (maxX + reach <= viewLeft || minX - reach >= viewRight || maxY + reach <= viewTop || minY - reach >= viewBottom)
			return;

		float lifeScale = Math.Clamp(p.Life * (1f / WorldScale.TicksPerSecondF), 0f, 1f);
		float coeff = drawLong ? CalibratedLongHaloAlpha : 0.03f;
		float ultraBoost = p.Appearance == GridParticleAppearance.Ultrabright ? (drawLong ? 3f : 50f) : 1f;
		byte haloAlpha = (byte)Math.Clamp((int)(p.Alpha * lifeScale * coeff * ultraBoost * glowWeight * 255f), 0, byte.MaxValue);
		if (haloAlpha == 0)
			return;
		Color color = p.Color;
		color.A = haloAlpha;

		Vector2 drawPos = interpolate ? Vector2.Lerp(p.PrevPos, p.Pos, alpha) : p.Pos;
		Vector2 at = NativeParticleCenter(p, drawPos);
		if (!drawLong) {
			if (at.X + normalHalfReach > viewLeft && at.X - normalHalfReach < viewRight &&
				at.Y + normalHalfReach > viewTop && at.Y - normalHalfReach < viewBottom)
				batch.Draw(glow, at, null, color, 0f, normalOrigin, normalScale, SpriteEffects.None, 0f);
		}
		else
			DrawGridHalo(batch, glow, glowTexSize, view, at, (p.Pos - p.Previous) / NoitaScale.Px, true, color);
	}

	internal static bool WriteGridHaloQuad(ref VertexPositionColorTexture baseRef, int vi, Rectangle view,
		Vector2 at, Vector2 delta, bool drawLong, Color color)
	{
		const float px = NoitaScale.Px;
		float viewLeft = view.Left, viewRight = view.Right, viewTop = view.Top, viewBottom = view.Bottom;
		if (!drawLong) {
			const float half = GridParticleGlow.HaloSize * px * 0.5f;
			float x0 = at.X - half, x1 = at.X + half;
			float y0 = at.Y - half, y1 = at.Y + half;
			if (x1 <= viewLeft || x0 >= viewRight || y1 <= viewTop || y0 >= viewBottom)
				return false;
			WriteHaloQuad(ref baseRef, vi, x0, y0, x1, y1, color);
			return true;
		}
		float dx = delta.X, dy = delta.Y;
		float dist = MathF.Sqrt(dx * dx + dy * dy);
		float len = MathF.Min(ParticleRaster.MaxLength, dist + 1f);
		float width = CalibratedLongHaloHeight + 1.5f * len;
		float before = (CalibratedLongHaloHeight + len) * 0.5f;
		float cos = 1f, sin = 0f;
		if (dist > 0f) {
			float inv = 1f / dist;
			cos = dx * inv;
			sin = dy * inv;
		}
		float posX = at.X - px, posY = at.Y - px;
		float cx = posX + cos * ((width * 0.5f - before) * px);
		float cy = posY + sin * ((width * 0.5f - before) * px);
		float halfX = (MathF.Abs(cos) * width + MathF.Abs(sin) * CalibratedLongHaloHeight) * px * 0.5f;
		float halfY = (MathF.Abs(sin) * width + MathF.Abs(cos) * CalibratedLongHaloHeight) * px * 0.5f;
		if (cx + halfX <= viewLeft || cx - halfX >= viewRight || cy + halfY <= viewTop || cy - halfY >= viewBottom)
			return false;
		float ox = -before * px, oy = -CalibratedLongHaloHeight * px * 0.5f;
		float v0x = posX + (ox * cos - oy * sin), v0y = posY + (ox * sin + oy * cos);
		float w = width * px, h = CalibratedLongHaloHeight * px;
		float ux = w * cos, uy = w * sin;
		float vx = -h * sin, vy = h * cos;
		ref VertexPositionColorTexture q0 = ref Unsafe.Add(ref baseRef, vi);
		q0.Position.X = v0x; q0.Position.Y = v0y; q0.Position.Z = 0f;
		q0.Color = color; q0.TextureCoordinate.X = 0f; q0.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture q1 = ref Unsafe.Add(ref baseRef, vi + 1);
		q1.Position.X = v0x + ux; q1.Position.Y = v0y + uy; q1.Position.Z = 0f;
		q1.Color = color; q1.TextureCoordinate.X = 1f; q1.TextureCoordinate.Y = 0f;
		ref VertexPositionColorTexture q2 = ref Unsafe.Add(ref baseRef, vi + 2);
		q2.Position.X = v0x + ux + vx; q2.Position.Y = v0y + uy + vy; q2.Position.Z = 0f;
		q2.Color = color; q2.TextureCoordinate.X = 1f; q2.TextureCoordinate.Y = 1f;
		ref VertexPositionColorTexture q3 = ref Unsafe.Add(ref baseRef, vi + 3);
		q3.Position.X = v0x + vx; q3.Position.Y = v0y + vy; q3.Position.Z = 0f;
		q3.Color = color; q3.TextureCoordinate.X = 0f; q3.TextureCoordinate.Y = 1f;
		return true;
	}

	internal static bool DrawGridHalo(SpriteBatch batch, Texture2D glow, Rectangle view, Vector2 at,
		Vector2 delta, bool drawLong, Color color) =>
		DrawGridHalo(batch, glow, new Vector2(glow.Width, glow.Height), view, at, delta, drawLong, color);

	internal static bool DrawGridHalo(SpriteBatch batch, Texture2D glow, Vector2 textureSize, Rectangle view, Vector2 at,
		Vector2 delta, bool drawLong, Color color)
	{
		const float px = NoitaScale.Px;
		if (drawLong) {
			var (length, angle) = ParticleRaster.Long(delta.X, delta.Y);
			float width = CalibratedLongHaloHeight + 1.5f * length;
			float before = (CalibratedLongHaloHeight + length) * 0.5f;
			Vector2 axis = new(MathF.Cos(angle), MathF.Sin(angle));
			Vector2 center = at - new Vector2(px) + axis * ((width * .5f - before) * px);
			Vector2 half = new((MathF.Abs(axis.X) * width + MathF.Abs(axis.Y) * CalibratedLongHaloHeight) * px * .5f,
				(MathF.Abs(axis.Y) * width + MathF.Abs(axis.X) * CalibratedLongHaloHeight) * px * .5f);
			if (!HaloVisible(view, center, half)) return false;
			Vector2 origin = new(textureSize.X * before / width, textureSize.Y / 2f);
			Vector2 scale = new Vector2(width, CalibratedLongHaloHeight) * px / textureSize;
			batch.Draw(glow, at - new Vector2(px), null, color, angle, origin, scale, SpriteEffects.None, 0f);
		}
		else if (HaloVisible(view, at, new Vector2(GridParticleGlow.HaloSize * px * .5f))) {
			Vector2 scale = new Vector2(GridParticleGlow.HaloSize * px) / textureSize;
			batch.Draw(glow, at, null, color, 0f, textureSize / 2f, scale, SpriteEffects.None, 0f);
		}
		else return false;
		return true;
	}

	private static bool HaloVisible(Rectangle view, Vector2 center, Vector2 half) =>
		center.X + half.X > view.Left && center.X - half.X < view.Right &&
		center.Y + half.Y > view.Top && center.Y - half.Y < view.Bottom;

	private void DrawFireHalo(SpriteBatch batch, Texture2D glow, Vector2 screen)
	{
		const float P = NoitaScale.Px;
		const int size = (int)(Core.Cells.FireParticles.GlowSize * P);
		for (int i = 0; i < Fire.Count; i++) {
			Core.Cells.FireParticles.Record r = Fire[i];
			if (r.Stamp?.Hidden == true) continue;
			uint opacity = (byte)(r.LifeFraction * (Core.Cells.FireParticles.GlowAlpha * 255f));
			if (opacity == 0)
				continue;
			var color = new Color { PackedValue = (r.Color & 0x00FFFFFF) | opacity << 24 };
			Vector2 at = new Vector2((int)(r.X + 0.5f), (int)(r.Y + 0.5f)) * P - screen;
			batch.Draw(glow, new Rectangle((int)(at.X - size / 2f), (int)(at.Y - size / 2f), size, size), color);
		}
	}

	public void Clear()
	{
		_count = _rearCount = _haloCount = _additiveCount = _rearAdditiveCount = _nativeSlots = 0;
		_stamps?.Clear();
		_freeStampSlots?.Clear();
		_satCacheMask = 0;
		_emissionFrame = ulong.MaxValue;
		_batchCacheFrame = uint.MaxValue;
		_batchCacheCells = null;
		_batchCachePoolCells = null;
		_batchCacheCellCount = -1;
		_cadence.Reset();
		_nativeSlotWorld = null;
		_clientBodyBoxIndex?.Clear();
		_hasReusableClientBodyBoxes = false;
		_reusableClientBodyBoxes = null;
		Fire.Clear();
		FireForward.Clear();
	}

	// ---- material colours ----------------------------------------------------------------------------------------

	/// <summary>The engine's cell_type, including liquid-class powders and static terrain.</summary>
	internal static byte MaterialCellType(string material) => Cells.ParticleContactGrid.MaterialType(Cells.Matter.Id(material));

	// Published once per installed catalogue. Simulation and drawing only read the completed dictionaries.
	private static volatile Dictionary<string, (Color color, bool glow, bool authoredGlow)> _materialLooks;
	private static volatile Dictionary<string, ushort> _materialGlows;
	private static volatile Dictionary<uint, ushort> _colorGlows;

	internal static void SetMaterialLooks(Materials materials)
	{
		if (materials == null) {
			_materialLooks = null;
			_materialGlows = null;
			_colorGlows = null;
			return;
		}
		var looks = new Dictionary<string, (Color color, bool glow, bool authoredGlow)>(materials.All.Count, StringComparer.Ordinal);
		var glows = new Dictionary<string, ushort>(materials.All.Count, StringComparer.Ordinal);
		var colorGlows = new Dictionary<uint, ushort>(materials.All.Count);
		foreach (var material in materials.All) {
			string name = material.Name;
			var color = new Color(material.R, material.G, material.B, material.A);
			bool glow = material.OnFire || material.CellType == "fire" || name.Contains("spark") || name.Contains("plasma") ||
				name.Contains("fire") || name.Contains("glow") || name.Contains("neon") || name.Contains("magic") ||
				material.HasTag("fire") || material.HasTag("glow");
			int parsedGlow = int.TryParse(material.Attrs.GetValueOrDefault("gfx_glow"), out int value) ? value : 0;
			bool authoredGlow = parsedGlow > 0;
			ushort encodedGlow = authoredGlow ? (ushort)Math.Clamp(parsedGlow, 0, 1000) : (ushort)0;
			looks.Add(name, (color, glow, authoredGlow));
			glows.Add(name, encodedGlow);
			if (encodedGlow > 0)
				colorGlows.TryAdd(color.PackedValue, encodedGlow);
		}
		_materialLooks = looks;
		_materialGlows = glows;
		_colorGlows = colorGlows;
	}

	internal static ushort MaterialGlowWeight(string material)
	{
		if (string.IsNullOrEmpty(material))
			return 255;
		var glows = _materialGlows;
		return glows != null && glows.TryGetValue(material, out ushort weight) ? weight : (ushort)255;
	}

	internal static ushort MaterialGlowWeightByColor(uint packedColor)
	{
		var colorGlows = _colorGlows;
		return colorGlows != null && colorGlows.TryGetValue(packedColor, out ushort weight) ? weight : (ushort)255;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static void TagSpecGlowWeight(EmitterSpec spec, ushort weight) => spec?.SetGlowWeight(weight);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static ushort GetSpecGlowWeight(EmitterSpec spec) =>
		spec != null && spec.HasGlowWeight ? spec.GlowWeight : (ushort)255;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static ushort ResolveSpecGlowWeight(EmitterSpec spec, uint packedColor) =>
		spec != null && spec.HasGlowWeight ? spec.GlowWeight : MaterialGlowWeightByColor(packedColor);

	/// <summary>A Noita material colour's own alpha (spark's 0x7f; 255 for an unknown material).</summary>
	public static byte MaterialAlpha(string material) => GridMaterialLook(material).color.A;

	/// <summary>Colour of a Noita material and whether it should glow (fire, plasma, spark, magic...).</summary>
	public static (Color color, bool glow) MaterialLook(string material)
	{
		var (color, glow, _) = GridMaterialLook(material);
		color.A = Math.Max(color.A, (byte)160);
		return (color, glow);
	}

	internal static (Color color, bool glow, bool authoredGlow) GridMaterialLook(string material)
	{
		if (string.IsNullOrEmpty(material))
			return (Color.White, false, false);
		var looks = _materialLooks;
		return looks != null && looks.TryGetValue(material, out var look) ? look : (Color.Magenta, false, false);
	}
}

/// <summary>Short-lived sprite effects that aren't entities: explosion animations, muzzle flashes, sprite particles.</summary>
public sealed class Effects
{
	public sealed class Fx
	{
		internal CastStamp Stamp;
		internal bool AuthoritativeBloodSplatter;
		public SpriteDef Sprite;
		public RectAnimation Anim;
		public Vector2 Pos, PrevPos, Vel;
		public float Rotation, PrevRotation, AngularVel, Gravity;
		/// <summary>Its scale on each axis and their change a frame (Noita's scale, scale_velocity per second).</summary>
		public Vector2 Scale = Vector2.One, PrevScale = Vector2.One, ScaleVel;
		/// <summary>Share of its velocity lost a frame (Noita's velocity_slowdown × dt).</summary>
		public float Slowdown;
		public Color Color = Color.White;
		/// <summary>A colour that changes as it lives (Noita's color_change, per frame here), straight RGBA; drawn premultiplied.</summary>
		public Vector4 Rgba, RgbaVel;
		public float FadeStart = 1f;
		public bool Additive, Emissive;
		internal SpriteParticleLayer Layer { get; set; }
		/// <summary>Drawn and turned about its middle (sprite_centered), not its sprite's offset.</summary>
		public bool Centered;
		/// <summary>Turned to its velocity every frame (use_velocity_as_rotation: atan2(v) − π/2, −π/2 at rest).</summary>
		public bool VelocityRotation;
		/// <summary>Its animation's speed (randomize_animation_speed_coeff).</summary>
		public float AnimSpeed = 1f;
		/// <summary>Frames it waits, hidden, before it lives (a sprite particle's delay).</summary>
		public int Delay;
		public int Age, Lifetime;
		internal bool PendingBirthStep;
		internal bool HasPrevPose;
		internal bool ExplosionAnimation;
		internal int ExplosionFrame;
		internal float ExplosionFrameRemainder;
		internal ulong LateChildId;
		internal bool Forwarded;

		internal void ResetForPool()
		{
			Stamp = null;
			AuthoritativeBloodSplatter = false;
			Sprite = null;
			Anim = null;
			Pos = PrevPos = Vel = ScaleVel = default;
			Scale = PrevScale = Vector2.One;
			Rotation = PrevRotation = AngularVel = Gravity = Slowdown = 0f;
			Color = Color.White;
			Rgba = RgbaVel = default;
			FadeStart = 1f;
			Additive = Emissive = Centered = VelocityRotation = false;
			Layer = SpriteParticleLayer.Legacy;
			AnimSpeed = 1f;
			Delay = Age = Lifetime = ExplosionFrame = 0;
			ExplosionFrameRemainder = 0f;
			PendingBirthStep = HasPrevPose = ExplosionAnimation = Forwarded = false;
			LateChildId = 0;
		}
	}

	private const int MaxPooledFx = 512;
	private readonly List<Fx> _fx = new();
	private readonly Stack<Fx> _fxPool = new();
	private readonly LateSpriteResources _lateResources;
	private CosmeticPoolCadence _cadence = CosmeticPoolCadence.Initial;
	public Effects() { }
	internal Effects(LateSpriteResources lateResources) => _lateResources = lateResources;
	private readonly int[] _layerCounts = new int[4];
	internal bool HasLayer(SpriteParticleLayer layer) => _layerCounts[(int)layer] != 0;
	public int Count => _fx.Count;
	internal ulong UpdatedFrame => _cadence.LastUpdateFrame;
	internal ulong UpdateCount => _cadence.UpdateCount;
	internal ulong UnfocusedUpdateCount => _cadence.UnfocusedUpdateCount;
	internal bool ContainsSprite(string image) => _fx.Exists(effect => effect.Sprite.ImageFile == image);

	/// <summary>The live effects (tests).</summary>
	public IReadOnlyList<Fx> All => _fx;

	/// <summary>A server's: new effects, read at the end of the tick as their makers left them (<see cref="Multiplayer.CosmeticReplica"/>).</summary>
	public List<Fx> Forward;

	public Fx Add(SpriteDef sprite, Vector2 worldPos, int lifetime = -1, float rotation = 0, bool? additive = null, bool emissive = true) =>
		Add(sprite, worldPos, lifetime, rotation, additive, emissive, SpriteParticleLayer.Legacy);

	internal Fx Add(SpriteDef sprite, Vector2 worldPos, int lifetime, float rotation, bool? additive, bool emissive, SpriteParticleLayer layer, CastStamp replica = null)
	{
		var stamp = replica ?? CastPredictionBridge.Birth(CastEventSite.Decoration, ownerOnly: Forward == null);
		if (sprite == null || layer == SpriteParticleLayer.Legacy && _layerCounts[(int)layer] > 4000)
			return null;
		if (replica != null && !CastPredictionBridge.Formal(replica)) return null;
		RectAnimation anim = sprite.Get(sprite.DefaultAnimation);
		if (lifetime <= 0)
			lifetime = anim == null ? 20 : Math.Max(1, (int)Math.Ceiling(anim.FrameCount * anim.FrameWait * 60));
		var fx = _fxPool.TryPop(out Fx pooled) ? pooled : new Fx();
		fx.Stamp = stamp;
		fx.Sprite = sprite;
		fx.Anim = anim;
		fx.Pos = fx.PrevPos = worldPos;
		fx.Rotation = fx.PrevRotation = rotation;
		fx.PrevScale = fx.Scale;
		fx.HasPrevPose = false;
		fx.Lifetime = lifetime;
		fx.Additive = additive ?? sprite.Additive;
		fx.Layer = layer;
		fx.Emissive = layer == SpriteParticleLayer.Legacy ? emissive || sprite.Emissive : layer == SpriteParticleLayer.AfterScene;
		_fx.Add(fx);
		if (replica == null) {
			if (layer == SpriteParticleLayer.AfterScene && _lateResources != null) CastPredictionBridge.LateBirth(stamp);
			else CastPredictionBridge.Local(stamp, live: true);
		}
		_layerCounts[(int)layer]++;
		if (layer == SpriteParticleLayer.AfterScene && _lateResources != null)
			fx.LateChildId = _lateResources.Append(fx);
		var forward = Forward ?? (Main.dedServ && stamp != null ? CosmeticReplica.OwnerFx : null);
		if (forward != null) {
			fx.Forwarded = true;
			forward.Add(fx);
		}
		return fx;
	}

	public void Update()
	{
		if (!_cadence.TryBeginUpdate(Main.GameUpdateCount, focused: Main.dedServ || Main.hasFocus)) return;
		int retained = 0;
		for (int i = 0; i < _fx.Count; i++) {
			Fx f = _fx[i];
			if (Step(f)) {
				if (retained != i) _fx[retained] = f;
				retained++;
			}
			else {
				_layerCounts[(int)f.Layer]--;
				EndLate(f);
				if (!f.Forwarded && _fxPool.Count < MaxPooledFx) {
					f.ResetForPool();
					_fxPool.Push(f);
				}
			}
		}
		if (retained < _fx.Count) _fx.RemoveRange(retained, _fx.Count - retained);
	}

	/// <summary>One exact simulation update, shared with detached playback. Ownership and removal stay with the caller.</summary>
	internal static bool Step(Fx f)
	{
		if (f.PendingBirthStep) {
			f.PendingBirthStep = false;
			f.PrevPos = f.Pos;
			f.PrevRotation = f.Rotation;
			f.PrevScale = f.Scale;
			f.HasPrevPose = true;
			return true;
		}
		if (f.Delay > 0 && (--f.Delay > 0 || f.Age == 0)) return true;
		f.PrevPos = f.Pos;
		f.PrevRotation = f.Rotation;
		f.PrevScale = f.Scale;
		f.HasPrevPose = true;
		f.Age++;
		// colour, turn, scale, velocity rotation, movement, gravity, slowdown.
		if (f.RgbaVel != Vector4.Zero) {
			f.Rgba = Vector4.Clamp(f.Rgba + f.RgbaVel, Vector4.Zero, Vector4.One);
			f.Color = new Color(f.Rgba.X * f.Rgba.W, f.Rgba.Y * f.Rgba.W, f.Rgba.Z * f.Rgba.W, f.Rgba.W);
		}
		f.Rotation += f.AngularVel;
		Vector2 previousScale = f.Scale;
		f.Scale += f.ScaleVel;
		if (f.VelocityRotation)
			f.Rotation = (f.Vel == Vector2.Zero ? 0 : MathF.Atan2(f.Vel.Y, f.Vel.X)) - MathHelper.PiOver2;
		f.Pos += f.Vel;
		f.Vel.Y += f.Gravity;
		f.Vel -= f.Vel * f.Slowdown;
		if (f.Age >= f.Lifetime) return false;
		if (f.ExplosionAnimation) f.Anim?.AdvanceShadedFrame(ref f.ExplosionFrame, ref f.ExplosionFrameRemainder);
		return f.Layer != SpriteParticleLayer.Legacy || !(ReachedScaleLimit(previousScale.X, f.Scale.X) ||
			ReachedScaleLimit(previousScale.Y, f.Scale.Y) || f.RgbaVel.W < 0 && f.Rgba.W <= 0);
	}

	private static bool ReachedScaleLimit(float before, float after) => after == 0f || (before < 0f && after > 0f) || (before > 0f && after < 0f);

	internal static LateSpriteFx CaptureState(Fx f, ushort definition) => new(definition,
		f.Pos.X, f.Pos.Y, f.Vel.X, f.Vel.Y, f.Rotation, f.AngularVel, f.Gravity, f.Scale.X, f.Scale.Y,
		f.ScaleVel.X, f.ScaleVel.Y, f.Slowdown, f.Color.PackedValue,
		new(f.Rgba.X, f.Rgba.Y, f.Rgba.Z, f.Rgba.W), new(f.RgbaVel.X, f.RgbaVel.Y, f.RgbaVel.Z, f.RgbaVel.W),
		f.FadeStart, f.Additive, f.Emissive, f.Layer, f.Centered, f.VelocityRotation, f.AnimSpeed, f.Delay, f.Age, f.Lifetime);

	/// <summary>Detached playback never allocates an authority child, forwards a birth or changes a live effect list.</summary>
	internal static Fx RestorePlayback(in LateSpriteFx f, SpriteDef sprite, RectAnimation animation) => new() {
		Sprite = sprite, Anim = animation, Pos = new(f.X, f.Y), Vel = new(f.VX, f.VY), Rotation = f.Rotation,
		AngularVel = f.AngularVelocity, Gravity = f.Gravity, Scale = new(f.ScaleX, f.ScaleY),
		ScaleVel = new(f.ScaleVelocityX, f.ScaleVelocityY), Slowdown = f.Slowdown, Color = new() { PackedValue = f.Colour },
		Rgba = new(f.Rgba.R, f.Rgba.G, f.Rgba.B, f.Rgba.A),
		RgbaVel = new(f.RgbaVelocity.R, f.RgbaVelocity.G, f.RgbaVelocity.B, f.RgbaVelocity.A),
		FadeStart = f.FadeStart, Additive = f.Additive, Emissive = f.Emissive, Layer = f.Layer,
		Centered = f.Centered, VelocityRotation = f.VelocityRotation, AnimSpeed = f.AnimationSpeed,
		Delay = f.Delay, Age = f.Age, Lifetime = f.Lifetime
	};

	internal static (Rectangle Source, Vector2 Origin, Vector2 Scale) AuthorityGeometry(Fx f)
	{
		Rectangle source;
		float ox = f.Sprite.OffsetX, oy = f.Sprite.OffsetY;
		bool centeredAnimation = f.Centered && f.Anim is { FrameWidth: > 0 };
		if (centeredAnimation) { ox = f.Anim.FrameWidth / 2f; oy = f.Anim.FrameHeight / 2f; }
		if (f.Anim is { FrameWidth: > 0, FrameHeight: > 0 } animation) {
			int frame = animation.ParticleFrame(Math.Max(0, f.Age - 1), f.AnimSpeed);
			var (x, y, width, height) = animation.Frame(frame);
			source = new(x, y, width, height);
			if (animation.HasOffset) { ox = animation.OffsetX; oy = animation.OffsetY; }
		}
		else if (NoitaRuntime.Image(f.Sprite.ImageFile) is { } image) {
			source = new(0, 0, image.Width, image.Height);
			if (f.Centered && !centeredAnimation) { ox = image.Width / 2f; oy = image.Height / 2f; }
		}
		else throw new System.IO.InvalidDataException("late effect missing colour geometry");
		Vector2 scale = f.Scale;
		if (scale.X < 0) { scale.X = -scale.X; ox = source.Width - ox; }
		if (scale.Y < 0) { scale.Y = -scale.Y; oy = source.Height - oy; }
		return (source, new(ox, oy), scale * NoitaScale.Px);
	}

	public void Draw(SpriteBatch sb, bool additivePass) => Draw(sb, SpriteParticleLayer.Legacy, false, additivePass);

	internal void DrawLayer(SpriteBatch sb, SpriteParticleLayer layer, bool pixelFilter,
		List<SpriteParticleCoverage.Submission> coverage = null, bool deferColor = false) => Draw(sb, layer, pixelFilter, null, coverage, deferColor);

	private void Draw(SpriteBatch sb, SpriteParticleLayer layer, bool pixelFilter, bool? additivePass,
		List<SpriteParticleCoverage.Submission> coverage = null, bool deferColor = false)
	{
		if (_fx.Count == 0)
			return;
		bool interpolate = RenderInterpolation.IsActiveAndAlpha(out float alpha);
		foreach (Fx f in _fx) {
			if (f.Stamp?.Hidden == true || (additivePass.HasValue && additivePass.Value != f.Additive) || f.Delay > 0 || EntitySystem.DrawStage(f.Layer) != layer)
				continue;
			DrawOne(sb, f, pixelFilter, !additivePass.HasValue, coverage, deferColor, interpolate, alpha);
		}
	}

	internal void CollectAfterScene(List<LateSpriteResources.Resource> result)
	{
		foreach (Fx f in _fx)
			if (f.Stamp?.Hidden != true && f.Layer == SpriteParticleLayer.AfterScene && f.Delay <= 0 && f.Sprite != null)
				result.Add(new(null, f));
	}

	internal bool HasAfterScene => _fx.Exists(f => f.Stamp?.Hidden != true && f.Layer == SpriteParticleLayer.AfterScene && f.Delay <= 0 && f.Sprite != null);

	internal static void DrawAfterSceneSprite(SpriteBatch batch, Fx sprite, bool pixelFilter)
	{
		bool interpolate = RenderInterpolation.IsActiveAndAlpha(out float alpha);
		DrawOne(batch, sprite, pixelFilter, zeroAdditiveAlpha: false, interpolate: interpolate, alpha: alpha);
	}

	private static void DrawOne(SpriteBatch sb, Fx f, bool pixelFilter, bool zeroAdditiveAlpha,
		List<SpriteParticleCoverage.Submission> coverage = null, bool deferColor = false,
		bool interpolate = false, float alpha = 1f)
	{
		if (f.Stamp?.Hidden == true) return;
		int frame = f.ExplosionFrame;
		if (!f.ExplosionAnimation && f.Anim != null && f.Anim.FrameCount > 1) {
			if (f.Layer != SpriteParticleLayer.Legacy)
				frame = f.Anim.ParticleFrame(Math.Max(0, f.Age - 1), f.AnimSpeed);
			else {
				int perFrame = Math.Max(1, (int)Math.Round(f.Anim.FrameWait * 60));
				frame = (int)(f.Age * f.AnimSpeed) / perFrame;
				frame = f.Anim.Loop ? frame % f.Anim.FrameCount : Math.Min(frame, f.Anim.FrameCount - 1);
			}
		}
		Color c = f.Color;
		// Zero coverage preserves the destination and adds the premultiplied RGB in the shared batch.
		if (zeroAdditiveAlpha && f.Additive)
			c.A = 0;
		float ox = float.NaN, oy = float.NaN;
		if (f.Centered) {
			if (f.Anim is { FrameWidth: > 0 } a) {
				ox = a.FrameWidth / 2f;
				oy = a.FrameHeight / 2f;
			}
			else if (NoitaRuntime.Texture1x(f.Sprite.ImageFile) is { IsLoaded: true } t) {
				ox = t.Value.Width / 2f;
				oy = t.Value.Height / 2f;
			}
		}
		bool interp = interpolate && f.HasPrevPose;
		Vector2 pos = interp ? Vector2.Lerp(f.PrevPos, f.Pos, alpha) : f.Pos;
		float rot = interp ? f.PrevRotation + MathHelper.WrapAngle(f.Rotation - f.PrevRotation) * alpha : f.Rotation;
		Vector2 scale = interp ? Vector2.Lerp(f.PrevScale, f.Scale, alpha) : f.Scale;
		Color maskTint = coverage == null ? default : new Color(f.Additive ? 255 : 0, 0, 0, (int)f.Color.A);
		SpriteRenderer.DrawSprite(ScreenTarget.For(sb, pixelFilter, coverage, maskTint, deferColor,
			recordBodyOccluder: f.Layer != SpriteParticleLayer.AfterScene), f.Sprite, f.Anim, frame, pos, rot, scale,
			c, !f.Emissive, false, ox, oy, null, pixelFilter && f.Layer != SpriteParticleLayer.Legacy);
	}

	public void Clear()
	{
		foreach (Fx fx in _fx) {
			EndLate(fx);
			if (!fx.Forwarded && _fxPool.Count < MaxPooledFx) {
				fx.ResetForPool();
				_fxPool.Push(fx);
			}
		}
		_fx.Clear();
		Array.Clear(_layerCounts);
		_cadence.Reset();
	}

	private void EndLate(Fx fx)
	{
		_lateResources?.Remove(fx.LateChildId);
		if (fx.LateChildId != 0) CastPredictionBridge.ReleaseFuture(fx.Stamp?.Key);
	}
}
