using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// One walker of electricity: Noita's ElectricityComponent (data/entities/misc/electricity.xml and its kin). Each frame it
/// takes up to <see cref="Speed"/> steps, one <see cref="Energy"/> a step, stamping the cells it passes with the frame number.
/// </summary>
public sealed class Spark
{
	/// <summary>Position in cells (Noita px), as Noita's entity position: steps add whole cells to it.</summary>
	public float X, Y;
	/// <summary>Average heading: a running sum in liquid, the last hop in other conductors.</summary>
	public float DirX, DirY;
	public int Energy, Speed, SplittingsLeft, SplittingEnergy;
	public float ProbabilityToHeat;
	/// <summary>Seed for registration and for worlds without the host's shared engine stream.</summary>
	public uint Rng;
	/// <summary>
	/// Killed this frame. A split can finish its current step budget. Reaching zero or losing the path stops the update.
	/// </summary>
	public bool Killed;
	/// <summary>Gone (killed in an earlier frame).</summary>
	public bool Dead;
	/// <summary>Its first step happened (Noita plays materials/electric_spark once, there).</summary>
	public bool Sounded;
	/// <summary>Whatever the host attaches (the entity that carries it).</summary>
	public object Tag;
	public byte SourceFlags = CellOrigin.Flags;
	internal bool NaturalBoxHeat, TerminalBoxHeat;
	internal CastEventKey? Birth, Voice;
	/// <summary>Nonzero for a player-owned walker. Host policy may filter heating in protected terrain.</summary>
	public int DamageSource;
	/// <summary>Accounting-only player slot (-1 when none) for non-perk conductive shocks; never alters combat rules.</summary>
	internal short DpsOwnerSlot = -1;
	public Func<int, int, bool> AllowHeat;

	internal float Rand01() => NoitaRandom.EngineUnit(ref Rng);

	internal int RandInt(int min, int max)
	{
		int roll = NoitaRandom.EngineRoll15(ref Rng);
		return max <= min ? min : min + (int)((uint)roll % (uint)(max - min + 1));
	}
}

/// <summary>
/// Electricity in the matter layer, as Noita runs it. Nothing is a charged material:
/// walkers (<see cref="Spark"/>) stamp the cells they pass with the frame number, and a cell is electrified while its stamp
/// is recent (under <see cref="Recent"/> frames for walkers, sources, receivers and the look, <see cref="Shocking"/> for
/// damage). Cells are what <see cref="CellWorld.MaterialAt(int, int, out bool)"/> sees: loose matter, the host's tiles as
/// the materials they stand for, the host's resting liquid. Loose and rigid pixels carry their stamp through movement.
/// Inside a conducting liquid a walker wanders ±135° about its running direction, two cells a step, into any cell not just
/// stamped; anywhere else it hops to the best conductor within 4 cells (along its direction, near) and stamps the
/// conductors round it, so it runs straight along metal and dies where nothing conducts.
/// </summary>
public sealed class Electricity
{
	/// <summary>Frames a stamp electrifies a cell for walkers, sources, receivers and the look; for damage.</summary>
	public const int Recent = 10, Shocking = 5;
	/// <summary>Noita's search rings for the next conductor (cells).</summary>
	public const int SearchRadius = 4;
	/// <summary>Stamps before any frame: never recent.</summary>
	public const int Never = -1000;
	/// <summary>Flow-mode tries before the last-chance step.</summary>
	public const int FlowTries = 16;

	private readonly CellWorld _w;
	private NoitaMaterials Rules => _w.Rules;
	private readonly List<Spark> _sparks = new(), _born = new();
	private readonly Dictionary<long, Region> _regions = new();
	private readonly List<long> _stale = new();
	private readonly List<CellStamp> _moving = new();
	internal bool HasMovingCharge => _moving.Count > 0;

	internal sealed class CellStamp
	{
		internal int Frame = Never, Source, X, Y, PublishedX, PublishedY;
		internal bool Placed, Published, Tracked;
		internal CastEventKey? Cast;
		internal void Place(int x, int y) { X = x; Y = y; Placed = true; }
	}
	private uint _rng = 0x2545F491;

	/// <summary>Stamps of a 64×64 block of cells (keyed like the chunks), made where a walker passed.</summary>
	public sealed class Region
	{
		public readonly int CX, CY;
		public readonly int[] Stamp = new int[CellChunk.Area];
		internal int[] DamageSources;
		internal CellStamp[] Owners;
		public int Last = Never;

		public Region(int cx, int cy)
		{
			CX = cx;
			CY = cy;
			Array.Fill(Stamp, Never);
		}
	}

	public Electricity(CellWorld world)
	{
		_w = world;
	}

	/// <summary>Noita's biome modifier everything_is_conductive at a cell; null = nowhere.</summary>
	public Func<int, int, bool> EverythingConductive;

	/// <summary>Called once per walker at its first step (Noita's materials/electric_spark sound).</summary>
	public Action<Spark> Sounded;
	internal CastChargeHistory PrivateCharges;
	internal Action<CastEventKey?> Began, Ended;

	// The native pass draws the walker's trajectory from the shared engine stream after the grid has finished.
	internal Func<int?> RollEngine;

	/// <summary>Reloads the parent walker's authored entity for a native split and returns its registered walker.</summary>
	internal Func<Spark, int, Spark> CreateSplitChild = null;

	// Attributed multiplayer walkers keep their continuation with the cast. The live world still owns
	// the native shared stream for ordinary electrical activity and single-player simulation.
	private float WalkRandom(Spark spark) => !spark.Birth.HasValue && RollEngine?.Invoke() is int sample
		? sample / NoitaRandom.LcgScale : spark.Rand01();

	/// <summary>When set, every stamp a walker makes is listed here with its frame (a server sends them to its clients).</summary>
	public List<(int X, int Y, int Frame)> Fresh;

	/// <summary>
	/// A display copy's look at the host's liquid, which its chunks keep no record of: the material of the liquid where it
	/// sits at a cell, 0 elsewhere (<see cref="Look"/> asks it for cells nothing else fills). Null on the world's owner.
	/// </summary>
	public Func<int, int, ushort> HostLiquid;

	/// <summary>
	/// The host's rigid bodies: the material of a body's pixel at a cell, 0 where none is (<see cref="Look"/> asks it for
	/// cells nothing else fills, and for the grid's walls a body's pixels make, which have no material of their own). In
	/// Noita a body's pixels are cells of the grid, so a metal body conducts like the ground.
	/// </summary>
	public Func<int, int, ushort> BodyAt;

	public int Frame => (int)_w.Frame;
	public IReadOnlyList<Spark> Sparks => _sparks;
	public int Count => _sparks.Count + _born.Count;
	public IEnumerable<Region> Regions => _regions.Values;
	public int RegionCount => _regions.Count;
	/// <summary>Steps walked in the last <see cref="Step"/> (diagnostics, perf).</summary>
	public int LastSteps { get; private set; }

	public static long Key(int x, int y) => (long)y << 32 | (uint)x;

	/// <summary>A new seed for a walker (the host's spawns; copies get the one it was given).</summary>
	public uint NextSeed()
	{
		_rng = NoitaRandom.EngineAdvance(_rng);
		return _rng ^ (uint)Frame * 0x9E3779B9;
	}

	/// <summary>
	/// A walker as Noita's component starts it: a random direction, its splittings and the energy it splits at drawn from
	/// the ranges. It walks from the next <see cref="Step"/>.
	/// </summary>
	public Spark Add(float x, float y, int energy = 1000, int speed = 32, float probabilityToHeat = 0, int splittingsMin = 0, int splittingsMax = 0,
		int splittingEnergyMin = 0, int splittingEnergyMax = 0, uint? seed = null, object tag = null, bool terminalBoxHeat = false,
		CastEventKey? birth = null, bool initializeFromEngine = false, CastEventKey? voice = null)
	{
		var s = new Spark { X = x, Y = y, Energy = energy, Speed = speed, ProbabilityToHeat = probabilityToHeat, Rng = seed ?? NextSeed(), Tag = tag,
			TerminalBoxHeat = terminalBoxHeat, Birth = birth, Voice = voice ?? birth };
		float a = s.Rand01() * MathF.PI * 2;
		s.DirX = MathF.Cos(a);
		s.DirY = MathF.Sin(a);
		if (initializeFromEngine) {
			s.SplittingsLeft = Entities.NoitaRandom.EngineRange(ref s.Rng, splittingsMin, splittingsMax);
			s.SplittingEnergy = Entities.NoitaRandom.EngineRange(ref s.Rng, splittingEnergyMin, splittingEnergyMax);
		}
		else {
			s.SplittingsLeft = s.RandInt(splittingsMin, splittingsMax);
			s.SplittingEnergy = s.RandInt(splittingEnergyMin, splittingEnergyMax);
		}
		_born.Add(s);
		if (birth.HasValue) Began?.Invoke(birth);
		return s;
	}

	internal void Cancel(CastInputKey? input, IReadOnlySet<CastEventKey> events = null)
	{
		bool Affected(Spark s) => s.Birth is { } key && (key.Cast == input || events?.Contains(key) == true ||
			s.Voice is { } voice && events?.Contains(voice) == true);
		_sparks.RemoveAll(Affected); _born.RemoveAll(Affected);
		PrivateCharges?.Prune(Frame, input, events);
		foreach (var mark in _moving) {
			if (mark.Cast is not { } key || key.Cast != input && events?.Contains(key) != true) continue;
			if (mark.Published) Unpublish(mark);
			if (PrivateCharges?.Restore(mark, Frame) == true) Publish(mark.X, mark.Y, mark.Frame, mark.Source, mark, mark.Cast);
			else { mark.Frame = Never; mark.Source = 0; mark.Cast = null; }
		}
	}

	public void Clear()
	{
		if (Ended != null) {
			foreach (var spark in _sparks) if (spark.Birth.HasValue) Ended(spark.Birth);
			foreach (var spark in _born) if (spark.Birth.HasValue) Ended(spark.Birth);
		}
		_sparks.Clear();
		_born.Clear();
		foreach (var mark in _moving) { mark.Frame = Never; mark.Tracked = mark.Published = false; }
		_moving.Clear();
		_regions.Clear();
	}

	// ---- cells -----------------------------------------------------------------------------------------------------

	private CellChunk _lastChunk;
	private int _lastCX = int.MinValue, _lastCY = int.MinValue;

	/// <summary>The material at a cell and whether anything fills it (an inert tile does, with material 0).</summary>
	public ushort Look(int x, int y, out bool occupied)
	{
		int cx = x >> CellChunk.Bits, cy = y >> CellChunk.Bits;
		ushort m;
		if (cx == _lastCX && cy == _lastCY && _lastChunk != null)
			m = CellWorld.MaterialIn(_lastChunk, x & CellChunk.Mask, y & CellChunk.Mask, out occupied);
		else {
			CellChunk c = _w.GetChunk(cx, cy);
			if (c != null && _w.InBounds(x, y)) {
				_lastChunk = c;
				_lastCX = cx;
				_lastCY = cy;
				m = CellWorld.MaterialIn(c, x & CellChunk.Mask, y & CellChunk.Mask, out occupied);
			}
			else
				m = _w.MaterialAt(x, y, out occupied);
		}
		// a moving body's pixels are walls of the grid without a material of their own: the body says what it is there
		if ((!occupied || m == 0) && BodyAt != null && BodyAt(x, y) is var body and not 0) {
			m = body;
			occupied = true;
		}
		if (!occupied && HostLiquid != null) {
			m = HostLiquid(x, y);
			occupied = m != 0;
		}
		return m;
	}

	/// <summary>A cell's stamp (<see cref="Never"/> where no walker passed).</summary>
	public int StampAt(int x, int y) => StampAt(x, y, out _);
	internal int StampAt(int x, int y, out int source)
	{
		if (PrivateCharges != null) return PrivateCharges.At(x, y, Frame, out source);
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		var mark = _w.RigidAt(x, y)?.Charge ?? _w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)?.ChargeAt(i);
		if (mark != null) { source = mark.Source; return mark.Frame; }
		source = 0;
		if (!_regions.TryGetValue(Key(x >> CellChunk.Bits, y >> CellChunk.Bits), out var region)) return Never;
		if (region.Owners?[i] is { } owner && (!owner.Placed || owner.X != x || owner.Y != y)) return Never;
		source = region.DamageSources?[i] ?? 0;
		return region.Stamp[i];
	}

	/// <summary>Stamped less than <paramref name="window"/> frames ago (and something fills it).</summary>
	public bool IsRecent(int x, int y, int window = Recent) => IsRecent(x, y, StampAt(x, y), window);
	private bool IsRecent(int x, int y, int stamp, int window) => stamp <= Frame && Frame - stamp < window &&
		!(_w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } c &&
		(c.Flags[(y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)] & CellChunk.SeaFlash) != 0);

	private void StampCell(int x, int y, Spark spark)
	{
		int stampedSource = spark.DamageSource != 0
			? spark.DamageSource
			: spark.DpsOwnerSlot >= 0 ? -(spark.DpsOwnerSlot + 1) : 0;
		Inject(x, y, Frame, stampedSource, spark.Birth);
		Fresh?.Add((x, y, Frame));
	}

	/// <summary>Stamps a cell as of <paramref name="frame"/> (a client lays the server's stamps over its copy this way).</summary>
	public void Inject(int x, int y, int frame, int damageSource = 0, CastEventKey? birth = null)
	{
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		var c = _w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		CellStamp owner = null;
		if (_w.RigidAt(x, y) is { } rigid) owner = rigid.Charge ??= new();
		else if (c != null && c.ReadMaterial(i) != 0) {
			owner = c.ChargeAt(i) ?? new();
			c.SetCharge(i, owner);
		}
		if (owner != null) {
			if (owner.Published && (owner.PublishedX != x || owner.PublishedY != y)) Unpublish(owner);
			owner.Frame = frame; owner.Source = damageSource; owner.Cast = birth; owner.Place(x, y);
			if (!owner.Tracked) { _moving.Add(owner); owner.Tracked = true; }
		}
		Publish(x, y, frame, damageSource, owner, birth);
		if (c != null && (c.Flags[i] & CellChunk.SeaFlash) != 0) {
			c.SetFlashStart(i, (uint)frame);
			c.RenderDirty = c.ProjectionDirty = true;
		}
	}

	private void Publish(int x, int y, int frame, int damageSource, CellStamp owner, CastEventKey? birth)
	{
		if (birth is { } key) PrivateCharges?.Set(x, y, frame, damageSource, owner, key);
		long k = Key(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (!_regions.TryGetValue(k, out Region g))
			_regions[k] = g = new Region(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int stamp = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		g.Stamp[stamp] = frame;
		if (damageSource != 0) (g.DamageSources ??= new int[CellChunk.Area])[stamp] = damageSource;
		else if (g.DamageSources != null) g.DamageSources[stamp] = 0;
		g.Last = Math.Max(g.Last, frame);
		if (owner != null) {
			(g.Owners ??= new CellStamp[CellChunk.Area])[stamp] = owner;
			owner.PublishedX = x; owner.PublishedY = y; owner.Published = true;
		}
		else if (g.Owners != null) g.Owners[stamp] = null;
	}

	private void Unpublish(CellStamp mark)
	{
		int x = mark.PublishedX, y = mark.PublishedY, i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		if (_regions.TryGetValue(Key(x >> CellChunk.Bits, y >> CellChunk.Bits), out var region) && region.Owners?[i] == mark) {
			region.Owners[i] = null; region.Stamp[i] = Never;
			if (region.DamageSources != null) region.DamageSources[i] = 0;
		}
		mark.Published = false;
	}

	// Workers only move the pixel-owned mark. Publish the completed movement once after all four parity passes.
	internal void PublishMovement()
	{
		for (int i = _moving.Count - 1; i >= 0; i--) {
			var mark = _moving[i];
			bool expired = Frame - mark.Frame >= Recent;
			if (mark.Published && (expired || !mark.Placed || mark.X != mark.PublishedX || mark.Y != mark.PublishedY)) Unpublish(mark);
			if (expired) {
				mark.Tracked = false;
				_moving[i] = _moving[^1]; _moving.RemoveAt(_moving.Count - 1);
			}
			else if (mark.Placed && !mark.Published) Publish(mark.X, mark.Y, mark.Frame, mark.Source, mark, mark.Cast);
		}
	}

	private bool Conductor(ushort m, bool occupied, int x, int y) =>
		occupied && (m != 0 && Rules.Conductive[m] || EverythingConductive?.Invoke(x, y) == true);

	/// <summary>Electrified cells in a box (inclusive) for damage: stamped under <see cref="Shocking"/> frames ago and filled.</summary>
	public int CountShocking(int x0, int y0, int x1, int y1, IDictionary<int, int> sources = null)
	{
		sources?.Clear();
		int now = Frame, n = 0;
		if (now <= Shocking || _regions.Count == 0 && PrivateCharges?.Baseline == null)
			return 0;
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				if (IsRecent(x, y, StampAt(x, y, out int source), Shocking)) {
					Look(x, y, out bool occupied);
					if (!occupied)
						continue;
					n++;
					if (sources != null) {
						sources.TryGetValue(source, out int count);
						sources[source] = count + 1;
					}
				}
		return n;
	}

	/// <summary>Any electrified cell (stamped under <see cref="Recent"/> frames ago, filled) in a box, inclusive: receivers.</summary>
	public bool AnyRecent(int x0, int y0, int x1, int y1)
	{
		if (_regions.Count == 0 && PrivateCharges?.Baseline == null)
			return false;
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				if (IsRecent(x, y)) {
					Look(x, y, out bool occupied);
					if (occupied)
						return true;
				}
		return false;
	}

	/// <summary>
	/// ElectricitySourceComponent's emission: on each row of the disc of <paramref name="radius"/> round (cx, cy), the first
	/// conductor not just electrified gets a walker (<paramref name="spawn"/> at that cell). Returns how many.
	/// </summary>
	public int Emit(int cx, int cy, int radius, Action<int, int> spawn)
	{
		int n = 0;
		for (int dy = -radius; dy <= radius; dy++) {
			for (int dx = -radius; dx <= radius; dx++) {
				if (dx * dx + dy * dy > radius * radius)
					continue;
				int x = cx + dx, y = cy + dy;
				ushort m = Look(x, y, out bool occupied);
				if (!Conductor(m, occupied, x, y) || IsRecent(x, y))
					continue;
				spawn(x, y);
				n++;
				break;
			}
		}
		return n;
	}

	/// <summary>In a liquid (any liquid cell that isn't a sand), as ElectricChargeComponent charges.</summary>
	public bool Submerged(int x, int y)
	{
		ushort m = Look(x, y, out bool occupied);
		return occupied && m != 0 && Rules.LiquidCell[m] && !Rules.Sand[m];
	}

	// ---- walking ---------------------------------------------------------------------------------------------------

	/// <summary>One frame: every walker takes its steps; stamps older than any window are let go.</summary>
	public void Step()
	{
		_naturalHeatPending.Clear();
		LastSteps = 0;
		_lastChunk = null; // chunks may have been freed since
		if (_born.Count > 0) {
			_sparks.AddRange(_born);
			_born.Clear();
		}
		for (int i = 0; i < _sparks.Count; i++) {
			Spark s = _sparks[i];
			using var cast = CellCastOrigin.EnterCast(s.Birth, _w);
			using var source = CellOrigin.Enter(s.SourceFlags);
			if (s.Dead)
				continue;
			for (int k = 0; k < s.Speed; k++) {
				LastSteps++;
				if (!Walk(s)) {
					s.Killed = true;
					break;
				}
				if (!s.Sounded) {
					s.Sounded = true;
					Sounded?.Invoke(s);
				}
				// The native pass retires on the decrement to zero and returns immediately.
				if (--s.Energy == 0) {
					s.Killed = true;
					break;
				}
				if (s.SplittingsLeft > 0 && s.Energy == s.SplittingEnergy)
					Split(s);
			}
			if (s.Killed)
				s.Dead = true;
		}
		if (Ended != null) foreach (var spark in _sparks) if (spark.Dead && spark.Birth.HasValue) Ended(spark.Birth);
		_sparks.RemoveAll(s => s.Dead);
		if (PrivateCharges != null && Frame % Recent == 0) PrivateCharges.Prune(Frame);
		if (Frame % 30 == 0) {
			_stale.Clear();
			foreach (var (k, g) in _regions)
				if (Frame - g.Last > Recent * 2)
					_stale.Add(k);
			foreach (long k in _stale)
				_regions.Remove(k);
		}
	}

	/// <summary>Two walkers take over at the parent's energy halved, splitting once less, nearly along its direction.</summary>
	private void Split(Spark s)
	{
		float len = MathF.Sqrt(s.DirX * s.DirX + s.DirY * s.DirY);
		float ax = len > 0 ? s.DirX / len : 0, ay = len > 0 ? s.DirY / len : 0;
		for (int c = 0; c < 2; c++) {
			Spark child;
			if (CreateSplitChild != null && s.Tag != null)
				child = CreateSplitChild(s, c);
			else {
				// A standalone grid represents the stock electricity.xml child. Its registration draws a heading before the
				// native pass replaces it with the split direction.
				WalkRandom(s);
				child = Add(s.X, s.Y, probabilityToHeat: 0.1f, tag: s.Tag, birth: s.Birth, voice: s.Voice?.Child(0, 0, (uint)c));
			}
			if (child == null || !_born.Remove(child))
				continue;

			child.Energy = s.Energy / 2;
			child.SplittingsLeft = s.SplittingsLeft - 1;
			child.SplittingEnergy = s.SplittingEnergy / 2;
			child.SourceFlags = s.SourceFlags;
			child.DamageSource = s.DamageSource;
			child.DpsOwnerSlot = s.DpsOwnerSlot;
			child.AllowHeat = s.AllowHeat;
			child.NaturalBoxHeat = s.NaturalBoxHeat;
			child.TerminalBoxHeat = s.TerminalBoxHeat;
			float t = (WalkRandom(s) * 2 - 1) * 0.1f;
			float cos = MathF.Cos(t), sin = MathF.Sin(t);
			child.DirX = (ax * cos - ay * sin) * 30;
			child.DirY = (ax * sin + ay * cos) * 30;
			// Original component dispatch visits newly registered split children after the existing walkers.
			_sparks.Add(child);
		}
		s.Killed = true;
	}

	/// <summary>One step; false where it found nowhere to go (the walker dies there).</summary>
	private bool Walk(Spark s)
	{
		int x = (int)s.X, y = (int)s.Y;
		ushort m = Look(x, y, out bool occupied);
		return occupied && (m != 0 && Rules.ConductiveLiquid[m] || EverythingConductive?.Invoke(x, y) == true) ? Flow(s, x, y) : Search(s, x, y);
	}

	/// <summary>In a conducting liquid: two cells at a time, within ±135° of the running direction, into any filled cell not just stamped.</summary>
	private bool Flow(Spark s, int x, int y)
	{
		float len = MathF.Sqrt(s.DirX * s.DirX + s.DirY * s.DirY);
		float ax = len > 0 ? s.DirX / len : 0, ay = len > 0 ? s.DirY / len : 0;
		for (int t = 0; t <= FlowTries; t++) {
			float th = WalkRandom(s) * (3 * MathF.PI / 2) - 3 * MathF.PI / 4;
			float cos = MathF.Cos(th), sin = MathF.Sin(th);
			float dx = (ax * cos - ay * sin) * 2, dy = (ax * sin + ay * cos) * 2;
			int ox = (int)dx, oy = (int)dy, nx = x + ox, ny = y + oy;
			ushort n = Look(nx, ny, out bool occupied);
			bool ok = t < FlowTries
				? occupied && (ox != 0 || oy != 0) && !IsRecent(nx, ny)
				: Conductor(n, occupied, nx, ny);
			if (!ok)
				continue;
			StampCell(nx, ny, s);
			s.X += ox;
			s.Y += oy;
			s.DirX += dx;
			s.DirY += dy;
			return true;
		}
		return false;
	}

	/// <summary>
	/// Not in a conducting liquid: the best conductor not just stamped within the nearest ring that has one (along the
	/// direction, near: dot − half the distance), the conductors round the walker stamped; the non-conductors it looks at
	/// may catch fire (probability_to_heat). None within <see cref="SearchRadius"/>: the walker dies.
	/// </summary>
	private bool Search(Spark s, int x0, int y0)
	{
		float len = MathF.Sqrt(s.DirX * s.DirX + s.DirY * s.DirY);
		float ax = len > 0 ? s.DirX / len : 0, ay = len > 0 ? s.DirY / len : 0;
		float best = -3f;
		int bx = 0, by = 0;
		bool found = false;
		for (int r = 1; r <= SearchRadius && !found; r++) {
			for (int dy = -r; dy <= r; dy++) {
				for (int dx = -r; dx <= r; dx++) {
					int x = x0 + dx, y = y0 + dy;
					ushort m = Look(x, y, out bool occupied);
					if (!occupied)
						continue;
					if (m != 0 && Rules.Conductive[m]) {
						if (IsRecent(x, y))
							continue;
						float d = MathF.Sqrt(dx * dx + dy * dy);
						float score = d == 0 ? 0 : (dx * ax + dy * ay) / d - 0.5f * d;
						if (score > best) {
							best = score;
							bx = x;
							by = y;
							found = true;
						}
					}
					else if (m != 0 || s.ProbabilityToHeat > 0)
						Heat(s, x, y, m);
				}
			}
		}
		if (!found)
			return false;
		for (int dy = -1; dy <= 1; dy++)
			for (int dx = -1; dx <= 1; dx++) {
				int x = x0 + dx, y = y0 + dy;
				ushort m = Look(x, y, out bool occupied);
				if (occupied && m != 0 && Rules.Conductive[m] && !IsRecent(x, y))
					StampCell(x, y, s);
			}
		s.X = bx;
		s.Y = by;
		s.DirX = bx - x0;
		s.DirY = by - y0;
		return true;
	}

	/// <summary>probability_to_heat: a burnable cell the walker looked at may catch fire, as hot as (100 − autoignition)%.</summary>
	private readonly HashSet<(int X, int Y, ushort Material)> _naturalHeatPending = new();

	private void Heat(Spark s, int x, int y, ushort m)
	{
		float first = WalkRandom(s);
		if (first >= s.ProbabilityToHeat || _w.DisplayOnly)
			return;
		if (s.TerminalBoxHeat) {
			HeatFromTerminalBox(s, x, y, m);
			return;
		}
		if (m == 0 || !Rules.Burnable[m])
			return;
		if (s.NaturalBoxHeat) {
			HeatFromNaturalBox(s, x, y, m);
			return;
		}
		// The native pass calls the cell's ignition virtual only for an eligible, unlit nonconductor.
		var rigid = _w.RigidAt(x, y);
		if ((rigid?.Fire.Burning ?? _w.IsBurning(x, y)) || s.AllowHeat?.Invoke(x, y) == false)
			return;

		int heat = (int)Math.Clamp(s.ProbabilityToHeat * 100f, 0f, 100f);
		if (_w.Get(x, y) == m || rigid != null)
			_w.ApplyGridIgnition(x, y, heat);
		else if (Entities.NoitaRandom.EngineRoll15(ref _w.FactoryRandom) % 101 < 100 - Rules.AutoignitionTemperature[m])
			_w.Events.Enqueue(new CellEvent(CellEventKind.SolidIgnited, x, y, m, B: heat));
	}

	/// <summary>
	/// Sets a cell burning as Noita's Ignite does: loose matter burns where it is; a burnable tile is the host's to light
	/// (an event, as when fire touches it). Returns false where nothing burnable is.
	/// </summary>
	private void HeatFromTerminalBox(Spark s, int x, int y, ushort m)
	{
		// The collision projection has no material for a non-conducting moving body. Use its actual fire pixel.
		RigidCell rigid = m == 0 ? _w.RigidAt(x, y) : null;
		if (rigid != null) m = rigid.Material;
		bool burning = rigid?.Fire.Burning ?? _w.IsBurning(x, y);
		if (m == 0 || !Rules.Burnable[m] || burning) {
			return;
		}
		int second = s.RandInt(0, 100); // Inclusive upper endpoint, as in native TryIgnite's modulo 101.
		if (second >= 100 - Rules.AutoignitionTemperature[m] || s.AllowHeat?.Invoke(x, y) == false)
			return;
		int heat = (int)Math.Clamp(s.ProbabilityToHeat * 100f, 0f, 100f);
		_ = rigid == null
			? IgniteAt(x, y, m, true, heat)
			: _w.TryIgnite(x, y, heat, s.Rng);
	}

	private void HeatFromNaturalBox(Spark s, int x, int y, ushort m)
	{
		if (m != Rules.Id("wood_static") || _w.RigidAt(x, y) != null || _w.IsBurning(x, y) ||
			s.AllowHeat?.Invoke(x, y) == false)
			return;
		bool projected = _w.Get(x, y) != m;
		var target = (x, y, m);
		if (projected && (_w.MaterialAt(x, y) != m || _naturalHeatPending.Contains(target)))
			return;
		int roll = s.RandInt(0, 100);
		if (roll >= 100 - Rules.AutoignitionTemperature[m])
			return;
		int heat = (int)Math.Clamp(s.ProbabilityToHeat * 100f, 0f, 100f);
		if (projected) {
			_naturalHeatPending.Add(target);
			_w.Events.Enqueue(new CellEvent(CellEventKind.SolidChanged, x, y, m, "ignite", heat) { NaturalBoxHeat = true });
		}
		else _w.ApplyNaturalBoxIgnition(x, y, m, heat);
	}

	public bool IgniteAt(int x, int y, ushort m) => IgniteAt(x, y, m, false);

	private bool IgniteAt(int x, int y, ushort m, bool terminalBoxHeat, int heat = 100)
	{
		if (m == 0 || !Rules.Burnable[m] || _w.DisplayOnly)
			return false;
		if (_w.Get(x, y) == m) {
			bool ignited = !_w.IsBurning(x, y) && _w.Ignite(x, y, heat);
			if (ignited && terminalBoxHeat) _w.MarkTerminalBoxHeat(x, y);
			return ignited;
		}
		_w.Events.Enqueue(new CellEvent(CellEventKind.SolidChanged, x, y, m, "ignite", terminalBoxHeat ? heat : 0) {
			TerminalBoxHeat = terminalBoxHeat,
		});
		return true;
	}
}
