using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Content.Runtime;

/// <summary>Host terrain bridge at native 4 px spacing. Runtime uses the persistent phased field;
/// isolated material/kernel probes may request an instantaneous snapshot.</summary>
internal sealed class FlightPathGrid(SpellWorld world, bool phased = false)
{
	private const int SnapshotNodes = 134;
	private readonly PathClearanceField _field = new();
	private readonly Dictionary<int, PathClearanceField> _workers = new();
	private byte[] _solidKinds;
	private long _frame = long.MinValue;
	private bool _searchBatch;
	private bool _sampling;
	private readonly Dictionary<Point, bool> _solidSamples = new();
	private readonly Dictionary<Point, ulong[]> _snapshots = new();
	private readonly List<ulong[]> _snapshotBuffers = new();
	private int _snapshotsUsed;
	private readonly Dictionary<ushort, (int danger, int platform)> _materials = new();
	private readonly Dictionary<Point, byte> _flags = new();
	private readonly Dictionary<Point, byte> _liquidPixels = new();
	private readonly Dictionary<Point, byte> _clearance = new();
	private readonly PathTargetField _targets = new();
	private readonly HashSet<NoitaComponent> _markers = new();
	// The host's material layer cannot change inside the synchronous worker batch. Cache only
	// that interval; component/Lua edits outside it must be observable immediately.
	public void BeginSearchBatch() { _flags.Clear(); _liquidPixels.Clear(); _solidSamples.Clear(); _searchBatch = true; }
	public void EndSearchBatch() { _searchBatch = false; _flags.Clear(); _liquidPixels.Clear(); _solidSamples.Clear(); }
	public void Advance()
	{
		if (_frame == world.Frame) return;
		_frame = world.Frame;
		_flags.Clear(); _liquidPixels.Clear(); _clearance.Clear();
		foreach (var marker in new List<NoitaComponent>(_markers))
			if (!marker.Enabled || marker.Entity?.Alive != true || !marker.Entity.Components.Contains(marker)) {
				_targets.ClearMarker(marker.Id); _markers.Remove(marker);
			}
		if (!phased) return;
		var active = new HashSet<int>();
		// Both camera snapshots read one synchronous terrain state. Reuse overlapping node queries only here;
		// Lua or component terrain edits after the batch must remain visible immediately.
		_solidSamples.Clear(); _snapshots.Clear(); _snapshotsUsed = 0; _sampling = true;
		try {
			foreach (var (id, camera) in world.PathCameras()) {
				active.Add(id);
				if (!_workers.TryGetValue(id, out var worker)) _workers.Add(id, worker = _field.CreateWorker());
				worker.Advance(camera, Solid, captureSnapshot: CaptureSnapshot);
			}
		}
		finally { _sampling = false; _solidSamples.Clear(); _snapshots.Clear(); }
		foreach (int id in new List<int>(_workers.Keys)) if (!active.Contains(id)) _workers.Remove(id);
	}

	/// <summary>Capture the 134x134 pinned sample before terrain can change again. Read rows on the
	/// calling thread to avoid waiting for workers on the update path. Equal camera chunks share the sample.</summary>
	internal void CaptureSnapshot(Point origin, ulong[] output)
	{
		if (_snapshots.TryGetValue(origin, out var previous)) { previous.CopyTo(output, 0); return; }
		var cells = Cells.MatterSystem.World;
		if (cells?.Rules != null) EnsureSolidKinds(cells);
		bool hasBodies = !world.IsPrivateCast && Cells.BodyCells.HasCells;
		int extent = SnapshotNodes * WorldScale.NoitaPixelsPerTile;
		// The game cannot edit cells or replace the body overlay while the synchronous snapshot runs.
		// With a host solid source, reading an absent chunk uses the tile directly and leaves it absent.
		if (!world.IsPrivateCast && phased && !_searchBatch && cells is { Rules: { } rules, Solids: not null } &&
			((origin.X | origin.Y) & (WorldScale.NoitaPixelsPerTile - 1)) == 0 &&
			cells.InBounds(origin.X, origin.Y) && cells.InBounds(origin.X + extent - 1, origin.Y + extent - 1)) {
			for (int y = 0; y < SnapshotNodes; y++) {
				int py = origin.Y + y * WorldScale.NoitaPixelsPerTile;
				for (int x = 0; x < SnapshotNodes;) {
					int px = origin.X + x * WorldScale.NoitaPixelsPerTile;
					CellChunk chunk = cells.GetChunk(px >> CellChunk.Bits, py >> CellChunk.Bits);
					int remaining = (CellChunk.Size - (px & CellChunk.Mask)) / WorldScale.NoitaPixelsPerTile;
					int end = Math.Min(SnapshotNodes, x + remaining);
					for (; x < end; x++, px += WorldScale.NoitaPixelsPerTile)
						if (ReadAlignedSolid(new(px, py), cells, rules, chunk, hasBodies))
							output[y * 3 + (x >> 6)] |= 1UL << (x & 63);
				}
			}
		}
		else {
			for (int y = 0; y < SnapshotNodes; y++)
				for (int x = 0; x < SnapshotNodes; x++)
					if (ReadSolid(new(origin.X + x * WorldScale.NoitaPixelsPerTile, origin.Y + y * WorldScale.NoitaPixelsPerTile)))
						output[y * 3 + (x >> 6)] |= 1UL << (x & 63);
		}
		if (_sampling) {
			if (_snapshotsUsed == _snapshotBuffers.Count) _snapshotBuffers.Add(new ulong[SnapshotNodes * 3]);
			var saved = _snapshotBuffers[_snapshotsUsed++]; output.CopyTo(saved, 0); _snapshots.Add(origin, saved);
		}
	}

	private void EnsureSolidKinds(CellWorld cells)
	{
		var rules = cells.Rules;
		if (_solidKinds?.Length == rules.Defs.Count) return;
		_solidKinds = new byte[rules.Defs.Count];
		for (ushort id = 1; id < _solidKinds.Length; id++) {
			int platform = Metadata(id, rules).platform;
			_solidKinds[id] = cells.M.Rigid[id] ? (byte)(platform == 1 ? 1 : 0) :
				rules.LiquidCell[id] && cells.M.Sand[id] && platform != 0 ? (byte)(cells.M.Kind[id] == CellKind.Solid ? 1 : 2) : (byte)0;
		}
	}
	public void RefreshMarkers()
	{
		_targets.ExpireSight(unchecked((int)world.Frame));
		var markers = world.PathMarkers;
		for (int i = 0; i < markers.Count; i++) {
			var marker = markers[i];
			if (!marker.Enabled || marker.Entity is not { Alive: true } entity) continue;
			int x = (int)(entity.X + marker.F("marker_offset_x")), y = (int)(entity.Y + marker.F("marker_offset_y"));
			var point = Point.FromPixel(x, y);
			_targets.ClearMarker(marker.Id);
			if (!Available(point)) continue;
			int? herd = entity.First("GenomeDataComponent") == null ? null : HerdOf(entity);
			_targets.Mark(marker.Id, point, herd); _markers.Add(marker);
			_targets.MarkPlayerSight(x, y, marker.F("player_marker_radius"), unchecked((int)world.Frame), Solid, Available);
		}
	}
	internal bool Available(Point p) => Cells.MatterSystem.World is { } cells
		? cells.InBounds(p.X, p.Y) && cells.InBounds(p.X + 3, p.Y + 3)
		: p.X >= 0 && p.Y >= 0 &&
			p.X + 3 < Terraria.Main.maxTilesX * WorldScale.NoitaPixelsPerTile &&
			p.Y + 3 < Terraria.Main.maxTilesY * WorldScale.NoitaPixelsPerTile;
	public int HerdOf(NoitaEntity entity)
	{
		string herd = CreatureAllegiance.Herd(entity);
		return int.TryParse(herd, out int id) && id < 0 ? id : world.HerdRelations?.IdOf(herd) ?? -1;
	}
	public bool HerdMarked(Point p) => _targets.HerdAt(p) >= 0;
	public int HerdAt(Point p) => _targets.HerdAt(p);
	public bool DefaultTarget(Point p, int herd, float aggression, bool sight, System.Numerics.Vector2 home, float radius) =>
		_targets.Accept(p, herd, aggression,
			(a,b) => world.HerdRelations?.Between(world.HerdRelations.NameOf(a),world.HerdRelations.NameOf(b)) ?? 0,
			sight, unchecked((int)world.Frame), home, radius);
	public bool Solid(Point p)
	{
		bool cache = _sampling || _searchBatch;
		if (cache && _solidSamples.TryGetValue(p, out bool known)) return known;
		bool result = ReadSolid(p);
		if (cache) _solidSamples[p] = result;
		return result;
	}
	private bool ReadSolid(Point p)
	{
		if (world.IsPrivateCast) return (Flags(p) & PathGridMask.AnySolid) != 0;
		if ((!phased || _searchBatch) && _flags.TryGetValue(p, out byte flags)) return (flags & PathGridMask.AnySolid) != 0;
		// Clearance needs only the presence of a solid pixel. Avoid computing six mask
		// populations (including temperature/danger) for every snapshot node. A node is
		// aligned to one host tile, so read its host projection or material chunk once.
		if (Cells.MatterSystem.World is not { Rules: { } rules } cells ||
			(p.X & 3) != 0 || (p.Y & 3) != 0 || !cells.InBounds(p.X, p.Y) || !cells.InBounds(p.X + 3, p.Y + 3))
			return (Flags(p) & PathGridMask.AnySolid) != 0;
		EnsureSolidKinds(cells);
		CellChunk chunk = cells.GetChunk(p.X >> CellChunk.Bits, p.Y >> CellChunk.Bits);
		return ReadAlignedSolid(p, cells, rules, chunk, hasBodies: true);
	}

	private bool ReadAlignedSolid(Point p, CellWorld cells, NoitaMaterials rules, CellChunk chunk, bool hasBodies)
	{
		var (bodyMask, bodyMaterialForTile) = hasBodies
			? Cells.BodyCells.TileCoverage(p.X >> WorldScale.TileBits, p.Y >> WorldScale.TileBits) : default;
		// For a covered pixel the body material replaces the host and matter input.
		if (bodyMaterialForTile != 0) {
			bool blocks = Metadata(bodyMaterialForTile, rules).platform == 1;
			if (blocks || bodyMask == WorldScale.FullTileMask) return blocks;
		}
		bool readBodies = bodyMask != 0 && bodyMaterialForTile == 0;
		ulong ignored = readBodies ? 0 : bodyMask;
		if (chunk != null && !readBodies && !PathGridMask.TileHasMatter(chunk, p.X & CellChunk.Mask, p.Y & CellChunk.Mask))
			return PathGridMask.EmptyTileSolid(chunk, p.X & CellChunk.Mask, p.Y & CellChunk.Mask, _solidKinds, ignored);
		ulong? hostSolid = null;
		ushort hostMaterial = 0;
		if (chunk == null) {
			int tx = p.X >> WorldScale.TileBits, ty = p.Y >> WorldScale.TileBits;
			if (cells.Solids is Cells.TileSolids)
				hostSolid = Cells.TileSolids.SolidMask(tx, ty, out hostMaterial);
			else {
				hostSolid = cells.Solids?.SolidCells(tx, ty);
				if (hostSolid is > 0) hostMaterial = cells.Solids.SolidMaterial(tx, ty);
			}
		}
		if (!readBodies && (hostSolid.GetValueOrDefault() & ~ignored) != 0 && (hostMaterial == 0 || _solidKinds[hostMaterial] == 1))
			return true;
		ulong liquidMask = 0; ushort liquidMaterial = 0;
		if (hostSolid.HasValue && cells.Liquids != null) {
			byte kind = cells.Liquids.LiquidAt(p.X >> WorldScale.TileBits, p.Y >> WorldScale.TileBits, out byte amount);
			if (kind > 0 && amount > 0 && kind < rules.LiquidMaterial.Length) {
				liquidMask = HostLiquid.Occupied(hostSolid.Value, amount); liquidMaterial = rules.LiquidMaterial[kind];
			}
		}
		if (hostSolid.HasValue && !readBodies) return (liquidMask & ~ignored) != 0 && _solidKinds[liquidMaterial] == 1;
		for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) {
			int bit = y * 4 + x;
			ulong mask = 1ul << bit;
			if ((ignored & mask) != 0) continue;
			int px = p.X + x, py = p.Y + y, lx = px & CellChunk.Mask, ly = py & CellChunk.Mask;
			bool occupied; ushort material;
			if (chunk != null) material = CellWorld.MaterialIn(chunk, lx, ly, out occupied);
			else if (hostSolid.HasValue) {
				occupied = (hostSolid.Value >> bit & 1) != 0;
				material = occupied ? hostMaterial : (liquidMask >> bit & 1) != 0 ? liquidMaterial : (ushort)0;
				occupied |= material != 0;
			}
			else {
				material = cells.MaterialAt(px, py, out occupied);
				chunk = cells.GetChunk(px >> CellChunk.Bits, py >> CellChunk.Bits);
			}
			ushort bodyMaterial = 0;
			bool bodyCell = readBodies && (bodyMask & mask) != 0 && Cells.BodyCells.TryCell(px, py, out _, out bodyMaterial);
			if (bodyCell) material = bodyMaterial;
			if (material == 0) { if (occupied) return true; continue; }
			if (bodyCell) { if (Metadata(material, rules).platform == 1) return true; continue; }
			byte kind = _solidKinds[material];
			if (kind == 1 || kind == 2 && chunk != null &&
				((chunk.Flags[ly * CellChunk.Size + lx] & CellChunk.Stuck) != 0 || chunk.Fall[ly * CellChunk.Size + lx] == 0)) return true;
		}
		return false;
	}
	public bool FullSolid(Point p) => (Flags(p) & PathGridMask.FullSolid) != 0;

	internal static bool DisplayFullSolid(CellWorld cells, Point point)
	{
		NoitaMaterials rules = cells.Rules;
		int open = 0;
		for (int y = point.Y; y < point.Y + 4; y++) for (int x = point.X; x < point.X + 4; x++) {
			ushort material = cells.MaterialAt(x, y, out bool occupied);
			bool solid = material == 0 ? occupied :
				BlocksModeZero(cells, rules, material, BodyPlatform.Type(rules.Defs[material]), false,
					cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits), (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask));
			if (!solid && ++open == 2) return false;
		}
		return true;
	}

	public bool Liquid(Point p) => (Flags(p) & PathGridMask.Liquid) != 0;
	public byte Flags(Point p)
	{
		if ((!phased || _searchBatch) && _flags.TryGetValue(p, out byte flags)) return flags;
		return ReadMask(p).flags;
	}
	public byte LiquidPixels(Point p)
	{
		if ((!phased || _searchBatch) && _liquidPixels.TryGetValue(p, out byte count)) return count;
		return ReadMask(p).liquid;
	}
	private (byte flags, byte liquid) ReadMask(Point p)
	{
		Span<byte> pixels = stackalloc byte[16];
		byte liquid = 0;
		for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) {
			byte pixel = Pixel(p.X + x, p.Y + y); pixels[y * 4 + x] = pixel;
			if ((pixel & 32) != 0) liquid++;
		}
		byte result = PathGridMask.Aggregate(pixels);
		if (!phased || _searchBatch) { _flags[p] = result; _liquidPixels[p] = liquid; }
		return (result, liquid);
	}
	private byte Pixel(int x, int y)
	{
		if (Cells.MatterSystem.World is not { Rules: { } rules } cells)
			return world.RaytraceTerrain(x, y, x, y, 0).hit ? (byte)16 : (byte)0;
		if (!cells.InBounds(x, y)) return 16;
		ushort bodyMaterial=0;
		bool bodyCell=world.IsPrivateCast ? (bodyMaterial=cells.RigidAt(x,y)?.Material??0)!=0 : Cells.BodyCells.TryCell(x,y,out _,out bodyMaterial);
		ushort material = cells.MaterialAt(x, y, out bool occupied);
		if (bodyCell) material = bodyMaterial;
		if (material == 0) return occupied ? (byte)16 : (byte)0;
		var metadata = Metadata(material, rules);
		int mask = metadata.danger;
		var chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask;
		// A fire cell's burning query always returns true; its temperature field reads the signed temperature initialized
		// from temperature_of_fire. Host fire cells keep that in the rules.
		bool hot = cells.M.Kind[material] == CellKind.Fire ? rules.TemperatureOfFire[material] >= 86 :
			cells.IsBurning(x, y) && chunk?.Heat[ly * CellChunk.Size + lx] >= 86;
		if (hot) mask |= 1;
		if (BlocksModeZero(cells, rules, material, metadata.platform, bodyCell, chunk, ly * CellChunk.Size + lx))
			mask |= 16;
		else if (!bodyCell && !cells.M.Rigid[material] && rules.LiquidCell[material] && !cells.M.Sand[material])
			mask |= 32;
		return (byte)mask;
	}
	private static bool BlocksModeZero(CellWorld cells, NoitaMaterials rules, ushort material, int platform,
		bool bodyCell, CellChunk chunk, int index)
	{
		if (bodyCell || cells.M.Rigid[material]) return platform == 1;
		// The native pass reads state3. Powder Fall==0 is the host's resting state; fresh native liquid cells start in state3.
		return rules.LiquidCell[material] && cells.M.Sand[material] && platform != 0 &&
			(cells.M.Kind[material] == CellKind.Solid || chunk != null && ((chunk.Flags[index] & CellChunk.Stuck) != 0 || chunk.Fall[index] == 0));
	}
	private (int danger, int platform) Metadata(ushort material, NoitaMaterials rules)
	{
		if (!_materials.TryGetValue(material, out var metadata)) {
			var def = rules.Defs[material];
			metadata = ((def.B("danger_fire") ? 1 : 0) | (def.B("danger_poison") ? 2 : 0) |
				(def.B("danger_radioactive") ? 4 : 0) | (def.B("danger_water") ? 8 : 0), BodyPlatform.Type(def));
			_materials.Add(material, metadata);
		}
		return metadata;
	}
	public byte Clearance(Point p)
	{
		if (phased) return _field.At(p);
		if (!_clearance.TryGetValue(p, out byte value))
			_clearance[p] = value = FlyingPathSearch.Clearance((x, y) => Solid(new(p.X + x * 4, p.Y + y * 4)));
		return value;
	}
	public bool TryClearance(Point p, out byte value)
	{
		if (phased) return _field.TryAt(p, out value);
		value = Clearance(p);
		return true;
	}
	public float Cost(Point p, float flyingCost, byte avoid = 0)
	{
		var below = new Point(p.X, p.Y + 4);
		return FlyingPathSearch.NodeCost(flyingCost, Clearance(below), Solid(p), Solid(below), (Flags(below) & avoid & 15) != 0,
			Solid(new(p.X, p.Y - 4)), Solid(new(p.X - 4, p.Y)), Solid(new(p.X + 4, p.Y)));
	}
	public float BossFlightCost(Point p, byte avoid = 0)
	{
		var below = new Point(p.X, p.Y + 4);
		return BossNavigationRules.FlightNodeCost(Clearance(below), Solid(p), Solid(below), (Flags(below) & avoid & 15) != 0,
			Solid(new(p.X, p.Y - 4)), Solid(new(p.X - 4, p.Y)), Solid(new(p.X + 4, p.Y)));
	}
}
