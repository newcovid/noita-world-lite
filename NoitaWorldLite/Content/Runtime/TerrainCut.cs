using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// The world as lasers and boring projectiles cut it, a cell (Noita pixel) at a time: the ground pixel by pixel as a
/// blast's (<see cref="Cells.GroundBites"/>; ores, gems and blocks without a Noita material go whole, as in Terraria), the
/// matter's cells, the cells Terraria's liquid fills and rigid bodies' pixels (Noita's bodies are cells in the grid; here
/// the bodies near the cut are laid over the cells first, <see cref="Near"/>). Terraria's progression gates stay: nothing
/// harder than the durability allowed (<see cref="Balance.TileDurability"/>) breaks. The hp a cell loses stays on it
/// (<see cref="Wear"/>). One instance per frame's cut; <see cref="Finish"/> settles what it bit.
/// </summary>
public sealed class TerrainCut : ILaserTarget
{
	public static readonly CellWear Wear = new();
	private static readonly ConditionalWeakTable<CellWorld, CellWear> PrivateWear = new();
	private CellWear _wear;
	/// <summary>
	/// Cells a staged scene keeps whole (the video intro's letters and its set): they still stop a beam but take no damage.
	/// Null in play; <see cref="SparedHits"/> counts the hits it turned away.
	/// </summary>
	public static Func<int, int, bool> Spared;
	public static long SparedHits;
	/// <summary>A whole block without a Noita material counts as its 16 pixels of the default hp (CellData's 100).</summary>
	public const int DefaultHp = 100;
	/// <summary>The material <see cref="Wear"/> keeps a body pixel's hp under.</summary>
	private const ushort BodyCell = ushort.MaxValue;
	private Core.Cells.BodyCellAt _bodies;
	private bool _checkLiveBodyGrid;
	private bool _cutAxe;
	private int _axeMaxDurability;
	private int _lastDelegatedAxeX = int.MinValue, _lastDelegatedAxeY = int.MinValue;
	private HashSet<long> _bodyCut;
	private int _cutX0 = int.MaxValue, _cutY0 = int.MaxValue, _cutX1 = int.MinValue, _cutY1 = int.MinValue;
	private NoitaWorld.Core.Entities.NoitaEntity _source;
	private CellWorld _w;
	private NoitaMaterials _r;
	private List<Point> _bitten;
	private List<Cells.GroundBites.Bite> _bites;
	private List<(int x, int y, ushort m)> _melted;
	private int _detailed;
	[ThreadStatic] private static TerrainCut t_pool;

	public TerrainCut(NoitaWorld.Core.Entities.NoitaEntity source = null, bool cutAxe = false, int axeMaxDurability = -1) =>
		Reset(source, cutAxe, axeMaxDurability);

	internal static TerrainCut Acquire(NoitaWorld.Core.Entities.NoitaEntity source, bool cutAxe = false, int axeMaxDurability = -1)
	{
		TerrainCut cut = t_pool;
		if (cut != null) {
			t_pool = null;
			cut.Reset(source, cutAxe, axeMaxDurability);
			return cut;
		}
		return new TerrainCut(source, cutAxe, axeMaxDurability);
	}

	internal static void Release(TerrainCut cut)
	{
		if (cut == null) return;
		cut._source = null;
		cut._bodies = null;
		cut._cutAxe = false;
		cut._axeMaxDurability = -1;
		cut._lastDelegatedAxeX = cut._lastDelegatedAxeY = int.MinValue;
		cut._wear = null;
		cut._w = null;
		cut._r = null;
		cut._bodyCut?.Clear();
		cut._bitten?.Clear();
		cut._bites?.Clear();
		cut._melted?.Clear();
		t_pool ??= cut;
	}

	private void Reset(NoitaWorld.Core.Entities.NoitaEntity source, bool cutAxe = false, int axeMaxDurability = -1)
	{
		_wear = TerrainPrediction.SimulationMatter is { } world ? PrivateWear.GetOrCreateValue(world) : Wear;
		_bodies = null;
		_checkLiveBodyGrid = false;
		_cutAxe = cutAxe;
		_axeMaxDurability = axeMaxDurability;
		_lastDelegatedAxeX = _lastDelegatedAxeY = int.MinValue;
		_bodyCut?.Clear();
		_cutX0 = int.MaxValue; _cutY0 = int.MaxValue; _cutX1 = int.MinValue; _cutY1 = int.MinValue;
		_source = source ?? TerrainProtection.Source;
		_w = Cells.MatterSystem.World;
		_r = Cells.MatterSystem.Rules;
		_bitten?.Clear();
		_bites?.Clear();
		_melted?.Clear();
		_detailed = 0;
	}

	private static int Bit(int x, int y) => (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;

	/// <summary>Non-solid Terraria tree trunks, cacti, fallen logs, modded trees (<c>Main.tileAxe</c>), and bamboo stalks (<c>TileID.Bamboo</c>).</summary>
	internal static bool IsCuttableTreeOrStalk(ushort type) => Main.tileAxe[type] || type == TileID.Bamboo;

	/// <summary>Is the cell a pixel of a solid tile (or an axe-cuttable tree/vegetation tile when <paramref name="includeAxe"/> is set; outside the world counts as solid)?</summary>
	private static bool Ground(int x, int y, bool includeAxe, out bool axeOnly)
	{
		axeOnly = false;
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(i, j, 2))
			return true;
		var tile = new SpellTerrain.Foreground(i, j);
		if (!tile.Active)
			return false;
		if (Main.tileSolid[tile.Type] && !Main.tileSolidTop[tile.Type])
			return (tile.Pixels >> Bit(x, y) & 1) != 0;
		if (includeAxe && IsCuttableTreeOrStalk(tile.Type)) {
			axeOnly = true;
			return true;
		}
		return false;
	}

	/// <summary>Lays the rigid bodies' pixels near the cut from (x0, y0) to (x1, y1) (Noita px) over the cells.</summary>
	public void Near(float x0, float y0, float x1, float y1)
	{
		if (TerrainPrediction.Simulating) return;
		if (OwnerBodies.Current is { } owner) {
			_bodies = owner.Resistance;
			_checkLiveBodyGrid = false;
			return;
		}
		_bodies = null;
		_checkLiveBodyGrid = Cells.BodyCells.HasCells;
	}

	/// <summary>A body pixel over the cell, not cut yet: its hp and durability.</summary>
	private bool Body(int x, int y, out int hp, out int durability)
	{
		hp = durability = 0;
		if (_bodyCut != null && _bodyCut.Contains(BodyDamage.CellKey(x, y))) return false;
		if (!TerrainPrediction.Simulating) {
			if (_bodies != null) return _bodies(x, y, out hp, out durability);
			return _checkLiveBodyGrid && BodyDamage.TryPixelAt(x, y, out hp, out durability);
		}
		if (_w?.RigidAt(x, y) is not { RemoveRequested: false } pixel) return false;
		hp = pixel.PixelHp >= 0 ? pixel.PixelHp : _r.Hp[pixel.Material];
		durability = pixel.PixelDurability >= 0 ? pixel.PixelDurability : _r.Durability[pixel.Material];
		return true;
	}

	/// <summary>The body pixel over (x, y) goes when the frame's cut is settled.</summary>
	private void CutBody(int x, int y)
	{
		(_bodyCut ??= new()).Add(BodyDamage.CellKey(x, y));
		(_cutX0, _cutY0, _cutX1, _cutY1) = (Math.Min(_cutX0, x), Math.Min(_cutY0, y), Math.Max(_cutX1, x), Math.Max(_cutY1, y));
	}

	public bool Stops(int x, int y)
	{
		if (Ground(x, y, _cutAxe, out bool axeOnly) &&
			(!axeOnly || new SpellTerrain.Foreground(x >> WorldScale.TileBits, y >> WorldScale.TileBits).Breakable(_axeMaxDurability, _source, margin: 10)))
			return true;
		if (Body(x, y, out _, out _))
			return true;
		if (_w == null)
			return false;
		ushort cell = _w.Get(x, y);
		if (cell != 0)
			return _r.Table.Kind[cell] is not (CellKind.Gas or CellKind.Fire);
		// a host solid is the ground's to answer (the matter's walls lag a bitten tile until the frame ends)
		if (_w.IsExternalSolid(x, y))
			return false;
		ushort m = _w.MaterialAt(x, y, out bool occupied);
		return occupied && _r.Table.Kind[m] == CellKind.Liquid;
	}

	/// <summary>The laser's hit (<see cref="ILaserTarget.Damage"/>); a destroyed cell melts on Noita's roll or goes.</summary>
	public bool Damage(int x, int y, int maxDurability, int damage)
	{
		using var terrainSource = TerrainProtection.Enter(_source);
		if (Spared != null && Spared(x, y)) {
			SparedHits++;
			return false;
		}
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (Ground(x, y, _cutAxe, out bool axeOnly)) {
			if (!WorldGen.InWorld(i, j, 10))
				return false;
			var tile = new SpellTerrain.Foreground(i, j);
			if (!TerrainProtection.CanDamageTile(i, j, _source)) return false;
			if (!tile.Bitable(out ushort ground))
				return CellEaterBehaviour.EatTile(i, j, maxDurability, drop: axeOnly);
			if (!tile.Breakable(maxDurability, _source, margin: 10, allowSupportedTree: _cutAxe) || _r.Durability[ground] > maxDurability || !_wear.Hit(x, y, ground, _r.Hp[ground], damage))
				return false;
			if (_cutAxe) SpellTerrain.FellSupportedTreeIfAny(i, j, maxDurability, _source, margin: 10);
			return Bite(x, y, i, j, ground, melt: true);
		}
		if (Body(x, y, out int bodyHp, out int bodyDurability)) {
			if (bodyDurability > maxDurability || !_wear.Hit(x, y, BodyCell, bodyHp, damage))
				return false;
			CutBody(x, y);
			return true;
		}
		if (_w == null)
			return false;
		ushort cell = _w.Get(x, y);
		if (cell != 0) {
			var chunk = _w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			int index = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
			if (_r.IsProtectedLiquid(cell) || _r.Durability[cell] > maxDurability || _w.DamageCell(chunk, index, damage) > 0)
				return false;
			_w.Set(x, y, Melts(cell));
			Cells.Matter.CellsTouched++;
			return true;
		}
		ushort m = _w.MaterialAt(x, y, out _);
		if (m == 0 || _r.IsProtectedLiquid(m) || _r.Durability[m] > maxDurability || !_wear.Hit(x, y, m, _r.Hp[m], damage) || !_w.TakeHostCell(x, y))
			return false;
		if (Melts(m) is var into and not 0)
			_w.Set(x, y, into);
		return true;
	}

	/// <summary>
	/// A boring projectile's path meets the cell at (x, y) (<see cref="GroundPenetration"/>): static ground and solid
	/// matter take its energy and go when it breaks them (no melting, as Noita's removal); everything else it passes.
	/// Whether it flies on. A whole block without a Noita material breaks whole or not at all, and drops its item.
	/// </summary>
	public bool Bore(int x, int y, ref float vx, ref float vy, float coeffMass, int maxDurability, int noitaMaxDurability)
	{
		using var terrainSource = TerrainProtection.Enter(_source);
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (Ground(x, y, includeAxe: true, out bool axeOnly)) {
			if (!WorldGen.InWorld(i, j, 10))
				return axeOnly;
			var tile = new SpellTerrain.Foreground(i, j);
			bool delegated = !TerrainPrediction.Simulating && CastOwnerGround.DelegatesCut(i, j);
			bool allowed = delegated ? tile.BreakableForDelegatedBore(maxDurability, _source, margin: 10) :
				tile.Breakable(maxDurability, _source, margin: 10, allowSupportedTree: true);
			if (!allowed)
				return axeOnly;
			if (!tile.Bitable(out ushort ground)) {
				if (delegated && !axeOnly)
					return false;
				if (delegated && axeOnly && i == _lastDelegatedAxeX && j == _lastDelegatedAxeY)
					return true;
				ushort m = tile.Material;
				int whole = WorldScale.TileArea * (m != 0 ? _r.Hp[m] : DefaultHp), left = whole;
				float testVx = vx, testVy = vy;
				if (!GroundPenetration.Through(ref testVx, ref testVy, coeffMass, m != 0 ? _r.Durability[m] : 0, noitaMaxDurability, ref left)) {
					if (axeOnly)
						return true;
					vx = testVx; vy = testVy;
					return false;
				}
				vx = testVx; vy = testVy;
				if (delegated) {
					_lastDelegatedAxeX = i;
					_lastDelegatedAxeY = j;
					return true;
				}
				return CellEaterBehaviour.EatTile(i, j, maxDurability, drop: true) || axeOnly;
			}
			int hp = _wear.HpOf(x, y, ground, _r.Hp[ground]), before = hp;
			bool gone = GroundPenetration.Through(ref vx, ref vy, coeffMass, _r.Durability[ground], noitaMaxDurability, ref hp);
			// The caster owns the cut. The formal projectile still spends its energy on the projected ground.
			if (delegated)
				return gone;
			if (hp != before)
				_wear.Set(x, y, ground, hp);
			if (gone)
				SpellTerrain.FellSupportedTreeIfAny(i, j, maxDurability, _source, margin: 10);
			return gone && Bite(x, y, i, j, ground, melt: false);
		}
		if (Body(x, y, out int bodyHp, out int bodyDurability)) {
			// a body's cell digs as static ground does (Noita's dig takes cell type 3)
			int left = _wear.HpOf(x, y, BodyCell, bodyHp), was = left;
			bool through = GroundPenetration.Through(ref vx, ref vy, coeffMass, bodyDurability, noitaMaxDurability, ref left);
			if (left != was)
				_wear.Set(x, y, BodyCell, left);
			if (through)
				CutBody(x, y);
			return through;
		}
		if (_w == null)
			return true;
		ushort cell = _w.Get(x, y);
		if (cell == 0 || _r.Table.Kind[cell] != CellKind.Solid)
			return true;
		if (_r.Durability[cell] > maxDurability)
			return false;
		var occupied = _w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int cellIndex = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		int cellHp = _w.CellHp(occupied, cellIndex), had = cellHp;
		bool broke = GroundPenetration.Through(ref vx, ref vy, coeffMass, _r.Durability[cell], noitaMaxDurability, ref cellHp);
		if (cellHp != had)
			_w.DamageCell(occupied, cellIndex, had - cellHp);
		if (broke) {
			_w.Set(x, y, 0);
			Cells.Matter.CellsTouched++;
		}
		return broke;
	}

	private bool Bite(int x, int y, int i, int j, ushort ground, bool melt)
	{
		Cells.GroundBites.Bite b = Cells.GroundBites.Take(i, j, 1UL << Bit(x, y), ref _detailed);
		if (b.Taken == 0)
			return false;
		b.Material = ground;
		(_bites ??= new()).Add(b);
		(_bitten ??= new()).Add(new Point(i, j));
		if (melt && Melts(ground) is var to and not 0)
			(_melted ??= new()).Add((x, y, to));
		return true;
	}

	/// <summary>AnimalAI replaces one verified food pixel; native replacement has no melting or item drop.</summary>
	internal bool ReplaceFoodCell(int x, int y, ushort into)
	{
		using var terrainSource = TerrainProtection.Enter(_source);
		if ((!TerrainPrediction.Simulating && !Core.Multiplayer.Authority.Write()) || _w == null) return false;
		if (Ground(x, y, includeAxe: false, out _)) {
			if (!NoitaWorldConfig.TerrainDestruction) return false;
			int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
			if (!WorldGen.InWorld(i, j, 10)) return false;
			var tile = new SpellTerrain.Foreground(i, j);
			if (!tile.Bitable(out ushort ground) || !tile.Breakable(CellEaterBehaviour.BaseMaxDurability, _source, margin: 10) ||
				!Bite(x, y, i, j, ground, melt: false)) return false;
			if (into != 0) (_melted ??= new()).Add((x, y, into));
			return true;
		}
		if (!SpellTerrain.ConsumeBody(x, y, out _)) {
			ushort existing = _w.Get(x, y);
			if (existing != 0) {
				if (_r.IsProtectedLiquid(existing)) return false;
			}
			else {
				ushort hostMat = _w.MaterialAt(x, y, out _);
				if (_r.IsProtectedLiquid(hostMat) || !_w.TakeHostCell(x, y)) return false;
			}
		}
		_w.Set(x, y, into); Cells.Matter.CellsTouched++;
		return true;
	}

	/// <summary>Noita with 10000: the warmth_melts_to_material on a roll of 0..warmth_melts_chance_rev under 10000, else 0.</summary>
	private ushort Melts(ushort m) =>
		_r.WarmthMeltsTo[m] != 0 && SpellTerrain.Roll(_r.WarmthMeltsChanceRev[m] + 1) < 10000 ? _r.WarmthMeltsTo[m] : (ushort)0;

	/// <summary>After the frame's cut: bitten tiles framed and walled for the matter, crumbled tiles' last pixels as matter, melts placed.</summary>
	public void Finish()
	{
		using var terrainSource = TerrainProtection.Enter(_source);
		if (TerrainPrediction.Simulating) {
			if (_bodyCut != null)
				foreach (long pixel in _bodyCut) SpellTerrain.ConsumeBody((int)(pixel >> 32), (int)pixel, out _);
		}
		else if (_bodyCut is { Count: > 0 }) {
			float cx = (_cutX0 + _cutX1 + 1) / 2f, cy = (_cutY0 + _cutY1 + 1) / 2f;
			BodyDamage.CutCells(_bodyCut, cx, cy, MathF.Max(_cutX1 - _cutX0, _cutY1 - _cutY0) / 2f + 2);
		}
		if (_bites is not { Count: > 0 })
			return;
		Cells.GroundBites.SettleTiles(_bitten);
		Cells.GroundBites.Scatter(_bites, blasted: false);
		if (_melted != null)
			foreach (var (x, y, m) in _melted)
				_w?.Set(x, y, m);
	}
}
