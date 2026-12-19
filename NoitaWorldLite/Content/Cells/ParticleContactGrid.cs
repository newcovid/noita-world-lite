using System;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Cells;

/// <summary>Read-only material and body pixels consumed by cosmetic contact on the owner or display copy.</summary>
internal static class ParticleContactGrid
{
	/// <summary>The native local material grid: visible size plus its five/two-cell padding.</summary>
	internal static ParticleUpdateBounds LocalBounds
	{
		get {
			var center = (Main.screenPosition + new Microsoft.Xna.Framework.Vector2(Main.screenWidth, Main.screenHeight) * .5f) / NoitaScale.Px;
			var size = new Microsoft.Xna.Framework.Vector2(Main.screenWidth, Main.screenHeight) / Main.GameViewMatrix.Zoom / NoitaScale.Px;
			int width = (int)size.X + 5, height = (int)size.Y + 2;
			int x = (int)(center.X - width * .5f) - 2, y = (int)(center.Y - height * .5f);
			return new(x, y, x + width - 1, y + height - 1);
		}
	}

	internal static ParticleUpdateBounds Bounds => new(0, 0,
		Main.maxTilesX * WorldScale.NoitaPixelsPerTile - 1, Main.maxTilesY * WorldScale.NoitaPixelsPerTile - 1);

	internal static byte MaterialType(ushort material)
	{
		if (material == 0 || MatterSystem.Rules is not { } rules || material >= rules.Table.Kind.Length)
			return 0;
		if (rules.LiquidCell[material]) return 1;
		return rules.Table.Kind[material] switch {
			CellKind.Gas => 2, CellKind.Fire => 4, CellKind.Solid => 3,
			CellKind.Liquid or CellKind.Powder => 1, _ => 0,
		};
	}

	internal static byte CellTypeAt(int x, int y)
	{
		if (!Bounds.Contains(x, y)) return 0;
		if (TerrainPrediction.Simulating) {
			var tile = new OwnerTile(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
			return tile.Read(x, y);
		}
		bool client = Main.netMode == NetmodeID.MultiplayerClient;
		CellWorld world = client ? ClientMatter.World : MatterSystem.World;
		byte ambient = 0;
		if (world != null && (world.Solids != null || world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) != null)) {
			ushort material = world.MaterialAt(x, y, out bool occupied);
			if (occupied) {
				ambient = material == 0 ? (byte)3 : MaterialType(material);
				if (ambient is 1 or 3) return ambient;
			}
		}
		if (client ? EntityReplica.HasParticleBodyCell(x, y) : BodyCells.HasCells && BodyCells.TryCell(x, y, out _, out _))
			return 3;
		var at = new Microsoft.Xna.Framework.Vector2(x + .5f, y + .5f) * NoitaScale.Px;
		return TileRay.SolidPixelAt(at) ? (byte)1 : ambient;
	}

	private struct OwnerTile
	{
		private readonly int _tx, _ty;
		private readonly bool _known;
		private readonly CellChunk _material;
		private readonly CellWorld _localBodies;
		private ulong _solidMask, _liquidMask, _rayMask;
		private byte _groundType, _liquidType;
		private bool _sampledSolid, _sampledLiquid, _sampledRay;

		internal OwnerTile(int tx, int ty)
		{
			_tx = tx;
			_ty = ty;
			_known = TerrainPrediction.Known(tx, ty);
			if (!_known) return;
			int cx = tx >> CellChunk.TileSideBits, cy = ty >> CellChunk.TileSideBits;
			var local = OwnerCastRuntime.ShownMatter(cx, cy);
			_material = local?.ResidentChunk(cx, cy) ?? ClientMatter.World?.ResidentChunk(cx, cy);
			if (OwnerBodies.Current?.CoversCell(cx, cy) == true) _localBodies = TerrainPrediction.SimulationMatter;
		}

		internal byte Read(int x, int y)
		{
			if (!_known) return CosmeticParticleMotion.Unavailable;
			using var visual = new OwnerCastReconciliation.VisualRead();
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
			int index = (y & CellChunk.Mask) << CellChunk.Bits | x & CellChunk.Mask;
			byte ambient = MaterialType(_material?.ReadMaterial(index) ?? 0);
			if (ambient == 0) ambient = ReadHost(bit);
			if (ambient is 1 or 3) return ambient;
			bool rigid = _localBodies != null ? _localBodies.RigidAt(x, y) != null : EntityReplica.HasParticleBodyCell(x, y);
			if (rigid) return 3;
			if (!_sampledRay) {
				_rayMask = TileRay.SolidPixels(_tx, _ty, local: true);
				_sampledRay = true;
			}
			return (_rayMask >> bit & 1) != 0 ? (byte)1 : ambient;
		}

		private byte ReadHost(int bit)
		{
			if (!_sampledSolid) {
				_solidMask = TileSolids.SolidMask(_tx, _ty, out ushort ground);
				_groundType = ground == 0 ? (byte)3 : MaterialType(ground);
				_sampledSolid = true;
			}
			if ((_solidMask >> bit & 1) != 0) return _groundType;
			if (!_sampledLiquid) {
				byte kind = ClientMatter.ShownLiquid(_tx, _ty, out byte amount);
				if (kind != 0 && amount != 0 && MatterSystem.Rules is { } rules && kind < rules.LiquidMaterial.Length) {
					_liquidMask = HostLiquid.Occupied(_solidMask, amount);
					_liquidType = MaterialType(rules.LiquidMaterial[kind]);
				}
				_sampledLiquid = true;
			}
			return (_liquidMask >> bit & 1) != 0 ? _liquidType : (byte)0;
		}
	}

	// A cosmetic motion pass reads the same world state for all its particles. Tile, body
	// and material changes between motion passes must be visible to the next one.
	internal sealed class OwnerSamples
	{
		[InlineArray(WorldScale.TileArea)]
		private struct Types { private byte _first; }

		private struct Sample
		{
			internal CoordKey Coordinate;
			internal int Pass;
			internal ushort Read;
			internal OwnerTile Tile;
			internal Types CellTypes;
		}

		private readonly Sample[] _tiles = new Sample[2048];
		private int _pass;
		private ParticleUpdateBounds _bounds;
		internal readonly Func<int, int, byte> Read;
		internal readonly Func<int, int, bool> StopsFire;

		internal OwnerSamples()
		{
			Read = ReadPixel;
			StopsFire = (x, y) => ReadPixel(x, y) is 1 or 3 or CosmeticParticleMotion.Unavailable;
		}

		internal OwnerSamples Begin()
		{
			if (++_pass == 0) { Array.Clear(_tiles); _pass = 1; }
			_bounds = Bounds;
			return this;
		}

		private byte ReadPixel(int x, int y)
		{
			if (!_bounds.Contains(x, y)) return 0;
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
			var coordinate = new CoordKey(tx, ty);
			ref var sample = ref _tiles[coordinate.GetHashCode() & (_tiles.Length - 1)];
			if (sample.Pass != _pass || sample.Coordinate != coordinate)
				sample = new() { Coordinate = coordinate, Pass = _pass, Tile = new(tx, ty) };
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
			ushort mask = (ushort)(1 << bit);
			if ((sample.Read & mask) == 0) {
				sample.CellTypes[bit] = sample.Tile.Read(x, y);
				sample.Read |= mask;
			}
			return sample.CellTypes[bit];
		}
	}

	internal sealed class WorldSamples
	{
		[InlineArray(WorldScale.TileArea)]
		private struct Types { private byte _first; }

		private struct Sample
		{
			internal CoordKey Coordinate;
			internal int Pass;
			internal ushort Read;
			internal bool SampledRay;
			internal ulong RayMask;
			internal CellChunk Chunk;
			internal Types CellTypes;
		}

		private readonly Sample[] _tiles = new Sample[2048];
		private int _pass;
		private ParticleUpdateBounds _bounds;
		private bool _client;
		private bool _hasBodies;
		private CellWorld _world;
		internal readonly Func<int, int, byte> Read;
		internal readonly Func<int, int, bool> StopsFire;

		internal WorldSamples()
		{
			Read = ReadPixel;
			StopsFire = (x, y) => ReadPixel(x, y) is 1 or 3 or CosmeticParticleMotion.Unavailable;
		}

		internal WorldSamples Begin()
		{
			if (++_pass == 0) { Array.Clear(_tiles); _pass = 1; }
			_bounds = Bounds;
			_client = Main.netMode == NetmodeID.MultiplayerClient;
			_world = _client ? ClientMatter.World : MatterSystem.World;
			_hasBodies = _client || BodyCells.HasCells;
			return this;
		}

		private byte ReadPixel(int x, int y)
		{
			if (!_bounds.Contains(x, y)) return 0;
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
			var coordinate = new CoordKey(tx, ty);
			ref var sample = ref _tiles[coordinate.GetHashCode() & (_tiles.Length - 1)];
			if (sample.Pass != _pass || sample.Coordinate != coordinate) {
				CellChunk chunk = _world?.GetChunk(tx >> CellChunk.TileSideBits, ty >> CellChunk.TileSideBits);
				sample = new() { Coordinate = coordinate, Pass = _pass, Chunk = chunk };
			}
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
			ushort mask = (ushort)(1 << bit);
			if ((sample.Read & mask) == 0) {
				sample.CellTypes[bit] = ComputePixel(ref sample, x, y, tx, ty, bit);
				sample.Read |= mask;
			}
			return sample.CellTypes[bit];
		}

		private byte ComputePixel(ref Sample sample, int x, int y, int tx, int ty, int bit)
		{
			byte ambient = 0;
			if (_world != null) {
				if (sample.Chunk is { } c) {
					ushort material = CellWorld.MaterialIn(c, x & CellChunk.Mask, y & CellChunk.Mask, out bool occupied);
					if (occupied) {
						ambient = material == 0 ? (byte)3 : MaterialType(material);
						if (ambient is 1 or 3) return ambient;
					}
				}
				else if (_world.Solids != null) {
					ushort material = _world.MaterialAt(x, y, out bool occupied);
					if (occupied) {
						ambient = material == 0 ? (byte)3 : MaterialType(material);
						if (ambient is 1 or 3) return ambient;
					}
				}
			}
			if (_hasBodies && (_client ? EntityReplica.HasParticleBodyCell(x, y) : BodyCells.TryCell(x, y, out _, out _)))
				return 3;
			if (!sample.SampledRay) {
				sample.RayMask = TileRay.SolidPixels(tx, ty, local: false);
				sample.SampledRay = true;
			}
			return (sample.RayMask >> bit & 1UL) != 0 ? (byte)1 : ambient;
		}
	}

	internal static bool Available(int x, int y) => !TerrainPrediction.Simulating || TerrainPrediction.Known(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
}
