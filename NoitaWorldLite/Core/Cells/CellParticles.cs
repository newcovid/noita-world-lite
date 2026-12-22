using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's grid particles: matter in flight and material-only debris from body contacts. Each flies as Noita's grid
/// particles do (grid particle update and move): the frame's target is the position plus the velocity it had before
/// gravity was added; it walks towards the target from the cell it last entered, in unit steps, as many as the
/// distance from that cell rounds to (at most 60), so it can run a cell or two ahead of its path; a step into a new
/// cell that holds a liquid, powder, solid or tile stops it and it lands on the last free cell it reached,
/// otherwise it ends the frame on the target. Gas and fire are no obstacle (it flies through and lands in them, as
/// in Noita). A liquid an explosion throws starts "thrown" (<see cref="Add"/>): while it rises it falls at a
/// quarter of the gravity and passes through matter denser than itself, up to 21 cells, until it reaches a free
/// cell. A particle whose frame's target leaves the simulated region ends where it is. Bounded particles
/// additionally read the local material grid (<see cref="LocalViews"/>, or <see cref="CellWorld.Cameras"/> and <see
/// cref="CellWorld.ParticleView"/>), ending when a step leaves it. An emitter's particle with an attractor is
/// pulled to it before gravity (<see cref="NewAttractor"/>). A particle carrying a cell that ends (stopped, out of
/// view or life) goes back into the grid as Noita's dead grid particles do: its cell joins the cells placed again
/// after the passes (<see cref="CellWorld.Drop"/>), up its column, else waiting. Material-only debris disappears..
/// </summary>
public sealed class CellParticles
{
	internal sealed record CarriedLiquid(LiftedCell Cell);
	public readonly record struct EmitterAppearance(uint Colour, bool ColourAtPosition, bool SingleWidth,
		bool Ultrabright, float CustomAlpha, bool Fade, bool UseConstructorGrid = false, bool ExpiresIfUnplaced = false);
	internal enum StepEnd : byte { None, Landed, MissingPage, Removed }

	public struct P
	{
		internal CastStamp CastBirth;
		internal CellCastSource CastSource;
		public float X, Y, VX, VY, GravityX, Gravity;

		/// <summary>Share of its velocity lost a frame (an emitter's or displaced gas cell's friction × dt).</summary>
		public float Drag;

		/// <summary>Its emitter's airflow_force (px/s added a frame) and airflow_scale (<see cref="Airflow"/>).</summary>
		public float AirForce, AirScale;

		/// <summary>Where the frame's steps count from: its start, then the cell it last entered.</summary>
		public float LX, LY;

		/// <summary>Thrown out of matter (Noita mode 1): quarter gravity, passes through denser matter.</summary>
		public bool Thrown;

		/// <summary>A cell a blast threw (the native pass flies the cell itself): it lands <see cref="CellChunk.Spent"/>.</summary>
		public bool Spent;
		/// <summary>False for material-only debris: it carries no cell to put back on landing.</summary>
		public bool CarriesCell;
		public byte SourceFlags;
		internal int LandingOwner;
		internal bool BarrelWater;
		internal CarriedLiquid PickedUp;
		/// <summary>Use the local material-grid bounds and local-coordinate truncation (native bit 1).</summary>
		public bool Bounded;

		/// <summary>Noita bit 5. Only a solid-class particle uses it to bounce.</summary>
		public bool Bounces;
		internal bool SplashBirth;
		internal bool SettlesWhenSlow;

		/// <summary>Render the flight as an oriented streak using the position before the last step.</summary>
		public bool DrawLong, DrawOnGrid, UseMaterialAlpha;
		internal bool Wide, OverrideAlpha, Fade, ExpiresIfUnplaced;
		internal float Alpha;
		internal CellBirth? Birth;
		internal bool FungalBurst;
		internal bool InventorySpill;
		internal int ContactAge;
		internal StepEnd End;
		public ushort WeatherTexel;
		public uint BirthColour;
		public float PreviousX, PreviousY;

		/// <summary>Cells of matter a thrown particle may still pass (Noita starts at 20 and stops below 0).</summary>
		public sbyte PassLeft;

		/// <summary>The density it passes matter by (thrown: 0 when slow or by a coin toss, else its material's).</summary>
		public float Density;

		public ushort Material;
		public GridParticleAppearance Appearance;
		public TileFragmentLook Fragment;
		public int Life;
		/// <summary>The lifetime flag is clear for native real particles; their initial one-second value is not a timer.</summary>
		public bool HasLifetime;

		/// <summary>Its emitter's attractor slot + 1 (Noita's particle; 0: none).</summary>
		public short Pull;
	}

	private readonly CellWorld _w;
	private readonly ushort _spark;
	private readonly List<P> _list = new();
	private readonly int[] _poolCounts = new int[3];
	private int[] _retirementSlots = Array.Empty<int>();
	internal static Func<CastStamp> NewCastFlight = null;
	internal enum FlightChange { Began, Ended, LandedAtBirth }
	internal static Action<CellWorld, CastStamp, FlightChange, float, float> CastFlightChanged = null;

	/// <summary>Particles in flight (renderers read it between steps).</summary>
	public IReadOnlyList<P> Live => _list;
	internal ReadOnlySpan<P> LiveSpan => CollectionsMarshal.AsSpan(_list);


	public int Count => _list.Count;

	/// <summary>The host's local material-grid regions; a server supplies one for each active player.</summary>
	public Func<IReadOnlyList<ParticleUpdateBounds>> LocalViews;
	internal Func<int, int, int, ushort, bool> ConvertOwnedLanding { get; set; }
	internal Vector2 SoundListener;
	internal MaterialLandingSound LiquidLandings, GrainLandings;

	// attractor slots (grid particles): where each pulls to, in cells, and its attractor_force
	private readonly List<(float X, float Y, float Force)> _attractors = new();

	/// <summary>
	/// Noita's grid particle gravity in cells per frame²: 100 px/s² (gravity rate × 10 px/s², set; verified in-game).
	/// </summary>
	public const float NoitaGravity = 100f / WorldScale.TicksPerSecondSquaredF;

	public const int NativePoolLimit = 100000;
	/// <summary>Number of slots per native pool, shared by decorative and cell-carrying particles.</summary>
	public int Max { get; set; } = NativePoolLimit;
	internal Func<GridParticleAppearance, int> CosmeticCount { get; set; }
	internal int CountInPool(GridParticleAppearance appearance) => _poolCounts[GridParticleGlow.PoolIndex(appearance)] + _w.PendingShards(appearance);
	internal bool HasCapacity(GridParticleAppearance appearance) =>
		CountInPool(appearance) + (CosmeticCount?.Invoke(appearance) ?? 0) < Max;
	internal GridParticleAppearance AppearanceOf(ushort material, bool renderBack) =>
		GridParticleGlow.Classify(_w.Rules?.Glow[material] > 0, renderBack, false);
	internal bool HasCapacity(ushort material, bool renderBack = true) => HasCapacity(AppearanceOf(material, renderBack));

	public CellParticles(CellWorld w)
	{
		_w = w;
		_spark = w.M.Id("spark");
	}

	/// <summary>
	/// A new attractor slot for an emitter with attractor_force above 0 (once when the component starts); its
	/// particles carry it (<see cref="Add"/>'s pull) and the emitter sets it every frame it emits.
	/// </summary>
	public short NewAttractor()
	{
		_attractors.Add(default);
		return (short)(_attractors.Count - 1);
	}

	/// <summary>Where slot <paramref name="id"/> pulls to (cells) and how hard (attractor_force).</summary>
	public void SetAttractor(short id, float x, float y, float force)
	{
		if (id >= 0 && id < _attractors.Count)
			_attractors[id] = (x, y, force);
	}

	/// <param name="x">Position in cells.</param>
	/// <param name="vx">Velocity in cells per frame.</param>
	/// <param name="gravity">Cells per frame².</param>
	/// <param name="drag">Share of the velocity lost each frame.</param>
	/// <param name="thrown"> Thrown out of matter by an explosion: it passes matter by density 0 when it rises slower
	/// than 50 px/s or on a coin toss, else by its own material's density. </param>
	/// <param name="spent">A cell a blast threw: it lands with its hp spent (<see cref="CellChunk.Spent"/>).</param>
	/// <param name="bounces">A real particle (the native pass sets the bounce bit on every one): a solid material's bounces.</param>
	/// <param name="pull">Its emitter's attractor slot (<see cref="NewAttractor"/>), −1 for none.</param>
	/// <param name="life">Lifetime in frames; zero leaves the native real-particle lifetime flag clear.</param>
	/// <param name="thrownDensity">Emitter mode 1 always uses zero; null keeps an explosion's density selection.</param>
	public bool Add(float x, float y, float vx, float vy, ushort material, float gravity = NoitaGravity, int life = 0, float drag = 0,
		bool thrown = false, float airForce = 0, float airScale = 1, bool spent = false, bool bounces = false, short pull = -1,
		bool carriesCell = true, byte sourceFlags = 0, bool drawLong = false, bool drawOnGrid = false, bool useMaterialAlpha = false,
		ushort weatherTexel = 0, bool fungalBurst = false, float? thrownDensity = null, bool bounded = false,
		TileFragmentLook fragment = default, bool barrelWater = false, int landingOwner = 0, bool sampleMaterialAppearance = false,
		uint birthColour = 0, bool renderBack = true, EmitterAppearance? emitter = null, float gravityX = 0,
		bool inventorySpill = false)
	{
		if (material == 0 || barrelWater && (!_w.InBounds((int)x,(int)y) || !carriesCell))
			return false;
		sourceFlags |= CellOrigin.Flags;
		if (bounded) RefreshViews();
		bool wide = false;
		CellBirth? birth = null;
		if (emitter is { } look) {
			// The native pass has liquid, fire and gas constructors. A Box2D member needs its body.
			if (_w.M.Rigid[material]) return false;
			int cx = (int)(x - .5f), cy = (int)(y - .5f);
			if (_w.Rules != null && !_w.Rules.TextureAllowsCreation(material, cx, cy)) return false;
			// The native pass uses the engine stream before the class constructor uses the world stream.
			if (_w.Rules?.OnFireByDefault[material] == true) _w.RollBurningBirth?.Invoke();
			birth = _w.RollCellBirth(material, ref _w.FactoryRandom);
			birthColour = look.Colour;
			if (birthColour == 0) {
				int ty = look.ColourAtPosition ? cy : NoitaRandom.Range(ref _w.MaterialParticleRandom, 0, 32);
				int tx = look.ColourAtPosition ? cx : NoitaRandom.Range(ref _w.MaterialParticleRandom, 0, 32);
				birthColour = _w.Rules?.ParticleColour(material, tx, ty) ?? _w.M.Color[material];
			}
			// A fire cell's colour setter returns immediately. Its getter reads CellData.
			if (_w.M.Kind[material] == CellKind.Fire) birthColour = _w.M.Color[material];
			// The native pass asks the cell for its material ID (installed ID 2 is spark). The native pass instead reads the
			// particle's gas/fire class for wide points.
			wide = !look.SingleWidth && (drawLong ? (_w.Rules?.EffectiveOf(material) ?? material) == _spark :
				_w.M.Kind[material] is CellKind.Gas or CellKind.Fire);
			useMaterialAlpha = true;
			if (birthColour == _w.M.Color[material] && _w.Rules?.Textures[material] == null)
				birthColour = 0;
		}
		else if (sampleMaterialAppearance)
			birthColour = _w.MadeColourOf(material, (uint)(ushort)(x - .5f) | (uint)(ushort)(y - .5f) << 16);
		return Append(new P {
			X = x, Y = y, VX = vx, VY = vy, GravityX = gravityX, Gravity = gravity, Drag = drag, LX = x, LY = y, Thrown = thrown, PassLeft = 20,
			Fragment = fragment, BarrelWater = barrelWater, LandingOwner = landingOwner,
			Density = thrown ? thrownDensity ?? ThrownDensity(x, y, vy, material) : _w.M.Density[material],
			Material = material, Life = life > 0 ? life : 60, HasLifetime = life > 0 && !fungalBurst,
			AirForce = airForce, AirScale = airScale, Spent = spent,
			Bounces = bounces && SolidType(material), Pull = (short)(pull >= 0 && pull < _attractors.Count ? pull + 1 : 0), CarriesCell = carriesCell, SourceFlags = sourceFlags, Bounded = bounded,
			DrawLong = drawLong, DrawOnGrid = drawOnGrid, UseMaterialAlpha = useMaterialAlpha || birthColour != 0,
			WeatherTexel = weatherTexel, BirthColour = birthColour, Birth = birth, ExpiresIfUnplaced = emitter?.ExpiresIfUnplaced == true,
			Wide = wide,
			OverrideAlpha = emitter is { CustomAlpha: >= 0 } or { Fade: true },
			Fade = emitter is { Fade: true },
			Alpha = emitter is { CustomAlpha: >= 0 } alpha ? alpha.CustomAlpha : ((birthColour != 0 ? birthColour : _w.M.Color[material]) >> 24) / 255f,
			FungalBurst = fungalBurst,
			InventorySpill = inventorySpill,
			PreviousX = x, PreviousY = y,
		}, renderBack, emitter is { Ultrabright: true }, emitter is { UseConstructorGrid: true });
	}

	private float ThrownDensity(float x, float y, float vy, ushort m) =>
		vy * 60 <= -50 && (CellWorld.Hash((int)x, (int)y, (int)_w.Frame) & 1) == 0 ? _w.M.Density[m] : 0;

	/// <summary>The native pass admits material-only debris against the views refreshed by the body projection.</summary>
	internal bool AddBodyDebris(float x, float y, float vx, float vy, ushort material, bool thrown)
	{
		if (material == 0 || !InLocalView((int)x, (int)y) || !HasCapacity(material))
			return false;
		NoitaRandom.Step(ref _w.MaterialParticleRandom); // Native slot construction.
		float seconds = NoitaRandom.RangeF(ref _w.MaterialParticleRandom, 5, 10);
		bool drawOnGrid = NoitaRandom.Range(ref _w.MaterialParticleRandom, 0, 100) >= 75;
		return Add(x + .5f, y + .5f, vx, vy, material, life: (int)(60 * seconds), thrown: thrown,
			bounces: true, carriesCell: false, drawOnGrid: drawOnGrid, bounded: true);
	}

	internal bool Splash(int x, int y, float vx, float vy, ushort material, LiftedCell? source, bool drawLong,
		float gravity = NoitaGravity, float drag = 0, bool settlesWhenSlow = false)
	{
		float px = x + .5f, py = y + .5f;
		uint colour = source is { } c ? c.Stain != 0 && !CellSkin.Is(c.Stain) ? c.Stain :
			c.Made != 0 ? c.Made : _w.MadeColourOf(material, c.Origin) : _w.MadeColourOf(material, (uint)(ushort)x | (uint)(ushort)y << 16);
		var fragment = source?.Fragment ?? default;
		return Append(new P {
			X = px, LX = px, PreviousX = px, Y = py, LY = py, PreviousY = py, VX = vx, VY = vy,
			Gravity = gravity, Drag = drag, Thrown = true, PassLeft = 20, SplashBirth = true, SettlesWhenSlow = settlesWhenSlow,
			Material = material, Life = 60, Bounded = true, CarriesCell = true, DrawLong = drawLong,
			SourceFlags = (byte)((source?.Flags ?? 0) & CellChunk.EnemyMatter | CellOrigin.Flags),
			Spent = (source?.Flags & CellChunk.Spent) == CellChunk.Spent, BarrelWater = source?.BarrelWater == true,
			Fragment = fragment, BirthColour = fragment.IsPresent ? 0 : colour, UseMaterialAlpha = true,
			Alpha = (colour >> 24) / 255f,
			PickedUp = source is { } cell ? new(cell with { CarriedLiquid = LiquidContact.PlainLiquid(_w, material) }) : null
		}, true);
	}

	private bool Append(P p, bool renderBack, bool ultrabright = false, bool useConstructorGrid = false)
	{
		p.CastBirth = NewCastFlight?.Invoke();
		p.CastSource = p.CastBirth is { } birth ? new(birth.Key) : CellCastOrigin.Current;
		if (p.PickedUp is { } picked) p.CastSource = CellCastSource.Join(p.CastSource, picked.Cell.CastSource);
		bool fromFactory = p.Birth.HasValue;
		int x = p.Bounded || fromFactory ? (int)(p.X - .5f) : (int)MathF.Floor(p.X);
		int y = p.Bounded || fromFactory ? (int)(p.Y - .5f) : (int)MathF.Floor(p.Y);
		p.Appearance = AppearanceOf(p.Material, renderBack);
		if (ultrabright && p.Appearance == GridParticleAppearance.Glow) p.Appearance = GridParticleAppearance.Ultrabright;
		if (!HasCapacity(p.Appearance) || p.Bounded && !InLocalView(x, y)) {
			Land(p, x, y);
			if (p.CastBirth != null) CastFlightChanged?.Invoke(_w, p.CastBirth, FlightChange.LandedAtBirth, p.X, p.Y);
			return p.CarriesCell;
		}
		if (fromFactory) {
			NoitaRandom.Step(ref _w.MaterialParticleRandom); // The native pass slot, then the native pass bounce.
			NoitaRandom.Step(ref _w.MaterialParticleRandom);
			int roll = NoitaRandom.Range(ref _w.MaterialParticleRandom, 0, 100);
			if (useConstructorGrid) p.DrawOnGrid = roll >= 75; // Lua keeps the bit set; component emitters overwrite it.
		} else if (p.SplashBirth) {
			// a lifted cell pays these draws only after obtaining a slot.
			NoitaRandom.Step(ref _w.MaterialParticleRandom);
			p.Bounces = NoitaRandom.RangeF(ref _w.MaterialParticleRandom, 0, 100) < 30;
			int densityRoll = NoitaRandom.Range(ref _w.MaterialParticleRandom, 0, 100);
			if (p.VY * WorldScale.TicksPerSecondF <= -50f && densityRoll >= 50)
				p.Density = _w.M.Density[p.Material];
		}
		_list.Add(p);
		if (p.CastBirth != null) CastFlightChanged?.Invoke(_w, p.CastBirth, FlightChange.Began, p.X, p.Y);
		_poolCounts[GridParticleGlow.PoolIndex(p.Appearance)]++;
		return true;
	}

	private void Land(in P p, int x, int y)
	{
		if (!p.CarriesCell) return;
		using var cast = CellCastOrigin.EnterPlacement(_w.ActiveSources(p.CastSource), p.CastBirth);
		if (p.LandingOwner != 0 && ConvertOwnedLanding?.Invoke(p.LandingOwner, x, y, p.Material) == true) return;
		if (p.PickedUp is { } source) _w.Drop(source.Cell with { X = x, Y = y, Flags = (byte)(source.Cell.Flags | p.SourceFlags), CastSource = p.CastSource, DirectWrite = p.CastBirth });
		else _w.Drop(x, y, p.Material, p.Spent, p.SourceFlags, p.Fragment, p.BarrelWater, p.BirthColour, birth: p.Birth, placementDeadline: p.ExpiresIfUnplaced ? long.MinValue : long.MaxValue);
	}

	private readonly List<ParticleUpdateBounds> _views = new();
	private readonly List<(float MinX, float MinY, float MaxX, float MaxY)> _hitboxes = new();

	internal Action<CellParticles> CollectHitboxes { get; set; }

	/// <summary>Add the first enabled hitbox for an entity that intersects a particle view expanded by 10 cells.</summary>
	internal bool TryAddHitbox(float minX, float minY, float maxX, float maxY)
	{
		if (!float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY) ||
			maxX < minX || maxY < minY)
			return false;
		foreach (var (x0, y0, x1, y1) in _views) {
			if (minX <= x1 + 10 && minY <= y1 + 10 && maxX >= x0 - 10 && maxY >= y0 - 10) {
				_hitboxes.Add((minX, minY, maxX, maxY));
				return true;
			}
		}
		if (_views.Count != 0)
			return false;
		_hitboxes.Add((minX, minY, maxX, maxY));
		return true;
	}

	private bool TouchesHitbox(float x, float y)
	{
		foreach (var (minX, minY, maxX, maxY) in _hitboxes)
			if (x >= minX && x <= maxX && y >= minY && y <= maxY)
				return true;
		return false;
	}

	/// <summary>The rectangles particles live in this step (cells): each camera's view; none when there are no cameras.</summary>
	internal void RefreshViews()
	{
		_views.Clear();
		if (LocalViews?.Invoke() is { } local) {
			_views.AddRange(local);
			return;
		}
		if (_w.Cameras?.Invoke() is not { } cams)
			return;
		var (vw, vh) = _w.ParticleView;
		foreach (var (cx, cy) in cams)
			_views.Add(new(cx - vw / 2, cy - vh / 2, cx + (vw + 1) / 2 - 1, cy + (vh + 1) / 2 - 1));
	}

	/// <summary>Tests an integer source cell against the most recently refreshed local views.</summary>
	internal bool InLocalView(int x, int y)
	{
		if (_views.Count == 0)
			return LocalViews == null && _w.Cameras == null;
		foreach (var view in _views)
			if (view.Contains(x, y))
				return true;
		return false;
	}

	private bool LocalCell(float x, float y, out int cellX, out int cellY)
	{
		foreach (var (x0, y0, x1, y1) in _views) {
			int lx = (int)(x - x0), ly = (int)(y - y0);
			if (lx >= 0 && ly >= 0 && lx <= x1 - x0 && ly <= y1 - y0) {
				cellX = x0 + lx; cellY = y0 + ly;
				return true;
			}
		}
		cellX = (int)x; cellY = (int)y;
		return _views.Count == 0 && LocalViews == null && _w.Cameras == null;
	}

	// The ordinary world uses its active simulation region. A sparse predicted world can read a
	// synchronized page before a cell worker has made its first change in it.
	internal Func<int, int, bool> FlightRegion = null;
	internal Func<P, Exception, bool> HandoffMissingPage = null;
	private bool InUpdate(float x, float y)
	{
		var region = FlightRegion ?? _w.Simulated;
		return _w.InBounds((int)x, (int)y) && (region == null || region((int)x >> CellChunk.Bits, (int)y >> CellChunk.Bits));
	}

	internal void Step()
	{
		LiquidLandings = GrainLandings = default;
		RefreshViews();
		_hitboxes.Clear();
		bool collectedHitboxes = false, anyEnded = false;
		int count = _list.Count;
		for (int i = 0; i < count; i++) {
			P p = _list[i];
			try { p.End = Advance(ref p, ref collectedHitboxes) ? StepEnd.Landed : StepEnd.None; }
			catch (Exception error) when (HandoffMissingPage?.Invoke(p, error) == true) { p.End = StepEnd.MissingPage; }
			anyEnded |= p.End != StepEnd.None;
			_list[i] = p;
		}
		if (!anyEnded) return;

		// The native pass completes the movement batches before the native pass drains the rear, front, and luminous pools.
		if (_retirementSlots.Length < count)
			Array.Resize(ref _retirementSlots, Math.Max(count, _retirementSlots.Length * 2));
		Span<int> slots = _retirementSlots.AsSpan(0, count);
		Span<int> ends = stackalloc int[] { 0, _poolCounts[0], _poolCounts[0] + _poolCounts[1] };
		for (int i = 0; i < count; i++)
			slots[ends[GridParticleGlow.PoolIndex(_list[i].Appearance)]++] = i;
		RetirePool(slots[ends[0]..ends[1]]);
		RetirePool(slots[..ends[0]]);
		RetirePool(slots[ends[1]..]);
		_list.RemoveAll(static p => p.End == StepEnd.Removed);
	}

	private void RetirePool(ReadOnlySpan<int> slots)
	{
		int remaining = slots.Length;
		for (int i = 0; i < remaining;) {
			int index = slots[i];
			P p = _list[index];
			if (p.End == StepEnd.None) { i++; continue; }
			if (p.End == StepEnd.Landed) {
				// The native pass truncates the last free position when returning the carried cell to the grid.
				Land(p, (int)p.X, (int)p.Y);
				AddLandingSound(p);
			}
			// A dead slot takes the last slot of its own pool, which the loop inspects next.
			int last = slots[--remaining];
			_list[index] = _list[last];
			p.End = StepEnd.Removed;
			_list[last] = p;
			if (p.CastBirth != null) CastFlightChanged?.Invoke(_w, p.CastBirth, FlightChange.Ended, p.X, p.Y);
			_poolCounts[GridParticleGlow.PoolIndex(p.Appearance)]--;
		}
	}

	private bool Advance(ref P p, ref bool collectedHitboxes)
	{
		if (p.CastSource != null) p.CastSource = _w.ActiveSources(p.CastSource);
		if (p.Fade) p.Alpha = Math.Clamp(p.Alpha - WorldScale.FixedDeltaSeconds, 0f, 1f);
		if (p.DrawLong) {
			p.PreviousX = p.X;
			p.PreviousY = p.Y;
		}
		float tx = p.X + p.VX, ty = p.Y + p.VY;
		if (p.Pull > 0) {
			// the attractor: v += (A − p) × dt × force (px/s), a spring with no reach limit, before gravity
			var (ax, ay, force) = _attractors[p.Pull - 1];
			p.VX += (ax - p.X) * force / WorldScale.TicksPerSecondSquaredF;
			p.VY += (ay - p.Y) * force / WorldScale.TicksPerSecondSquaredF;
		}
		float gravityScale = p.Thrown ? .25f : 1f;
		p.VX += p.GravityX * gravityScale;
		p.VY += p.Gravity * gravityScale;
		if (p.AirForce > 0) {
			var (ax, ay) = Airflow.Push(tx, ty, p.AirForce, p.AirScale, (double)_w.Frame / WorldScale.TicksPerSecond);
			p.VX += ax / WorldScale.TicksPerSecondF;
			p.VY += ay / WorldScale.TicksPerSecondF;
		}
		bool settled = false;
		if (p.Drag != 0) {
			p.VX -= p.VX * p.Drag;
			p.VY -= p.VY * p.Drag;
			if (p.SettlesWhenSlow) {
				// The native pass marks this displaced gas slot for retirement before its final move.
				float vx = p.VX * WorldScale.TicksPerSecondF, vy = p.VY * WorldScale.TicksPerSecondF;
				settled = vx * vx + vy * vy < .010000001f;
			}
		}
		if (p.Thrown && p.VY > 0)
			p.Thrown = false;
		bool stopped = !InUpdate(tx, ty) || Move(ref p, tx, ty);
		stopped |= settled;
		// The native pass decrements only particles bit 5; real births leave that bit clear.
		bool expired = !stopped && p.HasLifetime && --p.Life <= 0;
		bool contact = false;
		// The native pass checks the current point after movement, only on live particles carrying a cell.
		if (!stopped && !expired && p.CarriesCell && ++p.ContactAge > 5) {
			if (!collectedHitboxes) {
				CollectHitboxes?.Invoke(this);
				collectedHitboxes = true;
			}
			contact = TouchesHitbox(p.X, p.Y);
		}
		return stopped || expired || contact;
	}

	private void AddLandingSound(in P particle)
	{
		if (!particle.CarriesCell || !(_w.TrackLiquidFlowSound || _w.TrackGrainSound))
			return;
		ushort material = particle.Material;
		if (_w.M.Rigid[material] || _w.M.Kind[material] is not (CellKind.Liquid or CellKind.Powder or CellKind.Solid))
			return;
		Vector2 position = new(particle.X, particle.Y);
		if (_w.M.Sand[material]) {
			if (_w.TrackGrainSound)
				GrainLandings.Add(position, SoundListener, particle.InventorySpill ? .1f : .075f);
		}
		else if (_w.TrackLiquidFlowSound)
			LiquidLandings.Add(position, SoundListener, particle.InventorySpill ? .2f : .1f);
	}

	/// <summary>
	/// One frame's walk towards (tx, ty) as does it; true when a cell stopped it (it stays on the last free cell it
	/// reached), else it ends on the target.
	/// </summary>
	private bool Move(ref P p, float tx, float ty)
	{
		float dx = tx - p.LX, dy = ty - p.LY, d = MathF.Sqrt(dx * dx + dy * dy);
		int n = Math.Min(60, (int)(d + 0.5f));
		if (n > 0) {
			float ux = dx / d, uy = dy / d, sx = p.X, sy = p.Y;
			int lastChunkX = int.MinValue, lastChunkY = int.MinValue;
			CellChunk lastChunk = null;
			for (int k = 0; k < n; k++) {
				sx += ux;
				sy += uy;
				int cx = (int)sx, cy = (int)sy;
				if (k >= 1 && cx == (int)p.X && cy == (int)p.Y)
					continue;
				if (p.Bounded && !LocalCell(sx, sy, out cx, out cy))
					return true;
				if (!_w.InBounds(cx, cy))
					return true;
				int chunkX = cx >> CellChunk.Bits, chunkY = cy >> CellChunk.Bits;
				if (chunkX != lastChunkX || chunkY != lastChunkY) {
					lastChunkX = chunkX;
					lastChunkY = chunkY;
					lastChunk = _w.GetOrCreateChunk(chunkX, chunkY);
				}
				if (BlockedInChunk(lastChunk, cx, cy, out ushort hitMat, out bool hitSolid)) {
					if (!p.Thrown) {
						if (!p.Bounces || !SolidType(p.Material))
							return true;
						Bounce(ref p, ux, uy);
						return false;
					}
					// thrown: through denser matter while its passes last (the step that runs out still goes in)
					if (p.PassLeft < 0)
						p.Thrown = false;
					p.PassLeft--;
					ushort matAt = hitMat != 0 ? hitMat : hitSolid ? lastChunk.SolidMatAt((cy & CellChunk.Mask) << CellChunk.Bits | (cx & CellChunk.Mask)) : lastChunk.HostAt(cx & CellChunk.Mask, cy & CellChunk.Mask);
					if (!(p.Density < _w.M.Density[matAt]))
						p.Thrown = false;
				}
				else
					p.Thrown = false;
				p.X = sx;
				p.Y = sy;
				p.LX = (int)sx;
				p.LY = (int)sy;
			}
		}
		// Rounded native steps may not visit the fractional endpoint. Carried grains must land on
		// their side of a host tile even when less than half a cell remains in this frame.
		int endX = (int)tx, endY = (int)ty;
		if (!p.Thrown && p.CarriesCell && (endX != (int)p.X || endY != (int)p.Y) && LooseFooting.Holds(_w, p.Material) &&
			_w.GetOrCreateWallChunk(endX >> CellChunk.Bits, endY >> CellChunk.Bits).IsSolidAt(endX & CellChunk.Mask, endY & CellChunk.Mask)) {
			if (!p.Bounces || !SolidType(p.Material)) return true;
			Bounce(ref p, dx, dy);
			return false;
		}
		p.X = tx;
		p.Y = ty;
		return false;
	}

	/// <summary>Noita's solid cell type (box2d materials): not liquid-class (liquids, powders, static ground), gas or fire.</summary>
	private bool SolidType(ushort m) => _w.M.Kind[m] == CellKind.Solid && (_w.Rules == null || !_w.Rules.LiquidCell[m]);

	private uint _seed = 1;

	/// <summary>A uniform draw in [a, b) (Noita draws these from its own Park–Miller generator).</summary>
	private float U(float a, float b)
	{
		_seed = _seed * 1664525 + 1013904223;
		return a + (b - a) * (_seed >> 8) / 16777216f;
	}

	/// <summary>
	/// The native pass at a cell it can't enter, for a particle that bounces: the velocity's component along the
	/// larger one of the step reverses, one under 10 px/s across gets U(−10, 10) px/s, the whole keeps U(0.1, 0.3) of
	/// itself; a lifetime over a second under 40 px/s is drawn again from 0.5..1.5 s, and under 10 px/s it bounces no
	/// more. It stays where it last was free and flies on.
	/// </summary>
	private void Bounce(ref P p, float ux, float uy)
	{
		if (MathF.Abs(ux) > MathF.Abs(uy))
			p.VX = -p.VX;
		else
			p.VY = -p.VY;
		if (MathF.Abs(p.VX) * 60 < 10)
			p.VX += U(-10, 10) / 60;
		float r = U(0.1f, 0.3f);
		p.VX *= r;
		p.VY *= r;
		float speed2 = (p.VX * p.VX + p.VY * p.VY) * 3600;
		if (p.Life > 60 && speed2 < 1600)
			p.Life = (int)(U(0.5f, 1.5f) * 60);
		if (speed2 < 100)
			p.Bounces = false;
	}

	/// <summary>A wall or matter a particle cannot pass: gas and fire it flies through.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private bool BlockedInChunk(CellChunk c, int x, int y, out ushort mat, out bool solid)
	{
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask;
		solid = c.IsSolidAt(lx, ly);
		if (solid) {
			mat = 0;
			return true;
		}
		mat = c.Population > 0 ? c.ReadMaterial(ly << CellChunk.Bits | lx) : (ushort)0;
		return mat != 0 && _w.M.Kind[mat] is not (CellKind.Gas or CellKind.Fire);
	}

	internal void Cancel(CastInputKey? input, IReadOnlySet<CastEventKey> events = null,
		CastEventKey? birth = null)
	{
		bool removed = false;
		for (int i = _list.Count - 1; i >= 0; i--) {
			var particle = _list[i];
			bool bornHere = particle.CastBirth is { } owner &&
				(owner.Key.Cast == input || owner.Key == birth || events?.Contains(owner.Key) == true);
			if (!bornHere && (events == null || particle.CastSource?.Intersects(events) != true)) continue;
			particle.End = StepEnd.Removed;
			_list[i] = particle;
			removed = true;
			_poolCounts[GridParticleGlow.PoolIndex(particle.Appearance)]--;
			if (particle.CastBirth != null) CastFlightChanged?.Invoke(_w, particle.CastBirth, FlightChange.Ended, particle.X, particle.Y);
		}
		if (removed) _list.RemoveAll(static p => p.End == StepEnd.Removed);
	}

	public void Clear()
	{
		if (CastFlightChanged != null) foreach (var p in _list)
			if (p.CastBirth != null) CastFlightChanged(_w, p.CastBirth, FlightChange.Ended, p.X, p.Y);
		_list.Clear();
		Array.Clear(_poolCounts);
	}
}
