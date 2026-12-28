using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Cells;
using NoitaWorld.Content.World;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Pixel-exact ground: explosions, eaters and chemistry take Noita pixels
/// out of the ground, so craters are round and acid eats rock grain by grain.
/// <list type="bullet">
/// <item>A bitten Terraria tile keeps its type (drops, biome counts, spreading, other mods' hooks all unchanged) and
/// remembers which of its pixels are left: it is drawn with only those, the matter layer sees only those, and it
/// collides as the Terraria shape nearest to them (full, half, one of four slopes; <see cref="PixelMasks.Fit"/>).
/// When too little is left to stand on, the tile goes and its last pixels become matter that still looks like the block
/// (<see cref="CellSkin"/>, drawn by <see cref="MatterRenderer"/>).</item>
/// <item>Noita ground already has its pixels (<see cref="NoitaTileData"/>); bites change those.</item>
/// <item>Conservation: an item is a whole tile's pixels (<see cref="WorldScale.TileArea"/>). Breaking a tile that
/// has lost pixels drops its item only once the pixels of such tiles add up to a tile's (per tile kind, per world):
/// blasted sand that settles back into a tile plus the bitten tile it came from can never give more items than
/// there were tiles.</item>
/// </list>
/// Clients receive committed masks; pixel credit belongs to the world server.
/// </summary>
public sealed class GroundBites : ModSystem
{
	private static readonly Dictionary<int, ulong> Bites = new();
	private static readonly Dictionary<int, int> BiteSectorCounts = new();
	/// <summary>Pixels of partly gone tiles broken so far, by tile kind (type, and material for Noita ground).</summary>
	private static readonly Dictionary<long, int> Credit = new();
	[ThreadStatic] private static (int I, int J, bool Native, bool Wake)? _crumble;
	internal static bool NativeCrumbleAt(int i, int j) => _crumble is { } c && c.Native && c.I == i && c.J == j;
	internal static bool WakeOnKill(int i, int j) => _crumble is not { } c || c.Wake || c.I != i || c.J != j;

	public static int Count => Bites.Count;
	/// <summary>Pixels taken out of the ground and tiles that went because too little was left (tests, /noita stats).</summary>
	public static long PixelsTaken, TilesCrumbled;

	/// <summary>Debris cells one blast may put into the matter layer (a nuke over sand: the rest is gone).</summary>
	public const int MaxDebrisCells = 16000;

	private static int Key(int i, int j) => i << 16 | j;
	private static int SectorKey(int sx, int sy) => sx << 16 | (sy & 0xFFFF);

	private static void AdjustBiteSectors(int i, int j, int delta)
	{
		int sx0 = (i - 1) >> 4, sx1 = (i + 1) >> 4;
		int sy0 = (j - 1) >> 4, sy1 = (j + 1) >> 4;
		for (int sy = sy0; sy <= sy1; sy++)
			for (int sx = sx0; sx <= sx1; sx++) {
				int sk = SectorKey(sx, sy);
				if (delta > 0) {
					BiteSectorCounts[sk] = BiteSectorCounts.GetValueOrDefault(sk) + delta;
				}
				else if (BiteSectorCounts.TryGetValue(sk, out int count)) {
					int next = count + delta;
					if (next <= 0) BiteSectorCounts.Remove(sk);
					else BiteSectorCounts[sk] = next;
				}
			}
	}

	private static void SetBite(int i, int j, ulong mask)
	{
		int key = Key(i, j);
		if (!Bites.ContainsKey(key))
			AdjustBiteSectors(i, j, 1);
		Bites[key] = mask;
	}

	private static void RemoveBite(int i, int j)
	{
		if (Bites.Remove(Key(i, j)))
			AdjustBiteSectors(i, j, -1);
	}

	private static void ClearBites()
	{
		Bites.Clear();
		BiteSectorCounts.Clear();
	}

	internal static bool HasBiteNearSector(int i, int j) =>
		BiteSectorCounts.Count > 0 && BiteSectorCounts.ContainsKey(SectorKey(i >> 4, j >> 4));

	public static ulong ShapeMask(Tile t) => PixelMasks.Shape(t.IsHalfBlock ? PixelMasks.Half : (int)t.Slope);

	/// <summary>The pixels tile (i, j) covers now: Noita ground's own, a bitten tile's remembered ones, else its shape's.</summary>
	public static ulong MaskOf(int i, int j, Tile t)
	{
		if (!t.HasTile)
			return 0;
		if (NoitaTileKinds.IsNoitaTile(t.TileType))
			return NoitaTileData.PixelsAt(i, j);
		return TryGetBite(i, j, out ulong m) ? m : ShapeMask(t);
	}

	/// <summary>
	/// Whether tile (<paramref name="i"/>, <paramref name="j"/>) has pixel-driven geometry (a Noita tile or a bitten
	/// Terraria tile) whose collision shape is fitted from its pixels and must not be altered by host hammering/sloping.
	/// </summary>
	public static bool IsPixelShaped(int i, int j)
	{
		if (!WorldGen.InWorld(i, j))
			return false;
		if (TerrainPrediction.TryLocalChange(i, j, out var predicted))
			return predicted.HasTile && ((predicted.Flags & PredictedTileFlags.Bitten) != 0 || NoitaTileKinds.IsNoitaTile(predicted.Type));
		Tile t = Main.tile[i, j];
		if (!t.HasTile)
			return false;
		return NoitaTileKinds.IsNoitaTile(t.TileType) || TryGetBite(i, j, out _);
	}

	/// <summary>The remembered pixels of a bitten Terraria tile (false: a whole tile, or none).</summary>
	public static bool TryGetBite(int i, int j, out ulong mask)
	{
		mask = 0;
		int key = Key(i, j);
		if (Bites.Count == 0 || !Bites.TryGetValue(key, out mask))
			return false;
		if (!Main.tile[i, j].HasTile || !PixelMasks.IsValidPartialMask(mask)) {
			// the tile went without KillTile (world generation, another mod's code) or held a corrupt mask: drop it
			if (Authority.IsOwner) RemoveBite(i, j);
			mask = 0;
			return false;
		}
		return true;
	}

	/// <summary>A new tile at (i, j) (placed, or the old one broken): no bite.</summary>
	public static void Forget(int i, int j)
	{
		if (!Authority.IsOwner) return;
		if (Bites.Count > 0)
			RemoveBite(i, j);
	}

	/// <summary>
	/// Pixel-shaped tiles (bitten Terraria tiles and Noita ground) keep the collision shape fitted to their pixels and
	/// are not reshaped by host hammering. If an external caller bypasses <c>CanPoundTile</c>, restore the pixel-fitted
	/// shape (or clear any corrupt non-fitting mask).
	/// </summary>
	public static void Reshaped(int i, int j)
	{
		if (!Authority.Write() || !WorldGen.InWorld(i, j)) return;
		Tile t = Main.tile[i, j];
		if (t.HasTile && NoitaTileKinds.IsNoitaTile(t.TileType)) {
			ApplyPartialShape(t, PixelMasks.Nearest(NoitaTileData.PixelsAt(i, j)));
			return;
		}
		int key = Key(i, j);
		if (Bites.Count == 0 || !Bites.TryGetValue(key, out ulong m))
			return;
		if (!t.HasTile) {
			RemoveBite(i, j);
			return;
		}
		if (PixelMasks.IsValidPartialMask(m)) {
			ApplyPartialShape(t, PixelMasks.Fit(m));
			return;
		}
		ushort removedType = t.TileType;
		RemoveBite(i, j);
		CrystallizedAppearance.Forget(i, j);
		t.ClearTile();
		t.ClearBlockPaintAndCoating();
		GroundClears.Mark(i, j, removedType);
		WorldGen.SquareTileFrame(i, j);
	}

	// Vanilla broadcasts TileManipulation pound/slope/slope-and-pound packets even when server-side CanPoundTile rejects them.
	// Intercept and resync the sender before broadcast when targeting a pixel-shaped tile.
	internal static bool RejectShapeEdit(MessageBuffer buffer, int start, int length)
	{
		ReadOnlySpan<byte> packet = buffer.readBuffer.AsSpan(start, length);
		if (packet.Length < 6 || packet[0] != MessageID.TileManipulation || packet[1] is not (7 or 14 or 23))
			return false;
		int x = BitConverter.ToInt16(packet[2..]), y = BitConverter.ToInt16(packet[4..]);
		if (!WorldGen.InWorld(x, y) || !IsPixelShaped(x, y))
			return false;
		if (Netplay.Clients[buffer.whoAmI].TileSections[Netplay.GetSectionX(x), Netplay.GetSectionY(y)])
			NetMessage.SendTileSquare(buffer.whoAmI, x, y);
		return true;
	}

	/// <summary>Can tile (i, j) lose single pixels? Blocks with a Noita material; ores and gems go whole (they drop).</summary>
	public static bool Bitable(int i, int j, Tile t, out ushort material, bool allowCursedRock = false)
	{
		material = 0;
		if (!t.HasTile || t.IsActuated)
			return false;
		ushort type = t.TileType;
		if (!Main.tileSolid[type] || Main.tileSolidTop[type] || Main.tileFrameImportant[type] || FusionMap.DropsInsteadOfMatter(type))
			return false;
		material = MatterSystem.MaterialOfTile(i, j, t);
		// Keep the cursed material out of ordinary host chemistry. Native black holes can remove it pixel by pixel.
		if (material == 0 && allowCursedRock && WorldBoundary.HasCursedRock(i, j, t))
			material = NoitaTileData.MaterialAt(i, j);
		return material != 0;
	}

	/// <summary>
	/// Resolves a tile's Noita material for structural terrain collapse (<c>LooseGroundComponent</c>), independent of the
	/// <see cref="NoitaWorldConfig.MatterOnTiles"/> chemistry toggle. Sacred tiles and ore/gem drop tiles stay excluded.
	/// </summary>
	public static bool TerrainBitable(int i, int j, Tile t, out ushort material)
	{
		material = 0;
		if (!t.HasTile || t.IsActuated)
			return false;
		ushort type = t.TileType;
		if (!Main.tileSolid[type] || Main.tileSolidTop[type] || Main.tileFrameImportant[type] || FusionMap.DropsInsteadOfMatter(type))
			return false;
		if (NoitaTileKinds.IsNoitaTile(type)) {
			ushort nm = NoitaTileData.MaterialAt(i, j);
			material = NoitaTileKinds.Of(nm) == NoitaTileKind.Sacred ? (ushort)0 : nm;
			return material != 0;
		}
		if (CrystallizedAppearance.MaterialOf(i, j, type) is var native and > 0) {
			material = native;
			return true;
		}
		material = MatterSystem.HostMaterial(type);
		return material != 0;
	}

	public struct Bite
	{
		public int I, J;
		public ulong Taken, Leftover;
		public ushort Material;
		internal CellCastSource Cause;
		/// <summary>A crumbled Terraria block's look for its leftover pixels (<see cref="CellSkin"/>), 0 for Noita ground.</summary>
		public uint Skin;
		/// <summary>Recorded material colours of the leftover pixels, captured before the host tile is removed.</summary>
		public uint[] Colours, Stains;
		public TileFragmentLook Fragment;
		public TileFragmentLook[] FragmentPixels;
	}

	internal readonly record struct PreparedTerminalBite(int X, int Y, Tile Tile, ulong Bit, ulong Remainder, int Shape);

	internal static bool TryPrepareTerminalBite(int x, int y, ushort type, ulong expected, ulong bit, out PreparedTerminalBite ready)
	{
		ready = default;
		var tile = new Runtime.SpellTerrain.Foreground(x, y);
		if (!tile.Active || tile.Type != type || Runtime.SpellTerrain.Liquids.LiquidAt(x, y, out byte volume) != 0 && volume != 0 ||
			!tile.Bitable(out _) || (expected & bit) == 0 || tile.Pixels != expected)
			return false;
		ulong remainder = expected & ~bit;
		int shape = PixelMasks.Fit(remainder);
		if (shape == PixelMasks.None || type != TileID.WoodBlock) return false;
		if (!TerrainPrediction.Simulating) Bites.EnsureCapacity(Bites.Count + 1);
		ready = new(x, y, tile.Host, bit, remainder, shape);
		return true;
	}

	internal static bool CommitTerminalBite(PreparedTerminalBite bite)
	{
		if (TerrainPrediction.Simulating) return Runtime.CastEvents.Current is { } key && TerrainPrediction.TryCut(key, bite.X, bite.Y, bite.Bit, out _);
		var tile = bite.Tile;
		TerrainPrediction.BeforeAuthoritative(bite.X, bite.Y);
		SetBite(bite.X, bite.Y, bite.Remainder);
		tile.IsHalfBlock = bite.Shape == PixelMasks.Half;
		tile.Slope = tile.IsHalfBlock ? SlopeType.Solid : (SlopeType)bite.Shape;
		PixelsTaken++;
		TerrainPrediction.NotePartialCut(bite.X, bite.Y, bite.Bit);
		return true;
	}

	internal readonly record struct BarrelBite(int X, int Y, ushort NativeType, ushort Material,
		ulong Before, ulong Remaining, SlopeType OldSlope, bool OldHalf, int Shape);

	internal static bool TryPrepareBarrelBite(int x, int y, ulong bit, ushort expected, out BarrelBite result)
	{
		result = default;
		if (!Authority.Write() || !WorldGen.InWorld(x, y, 2) || PixelMasks.Count(bit) != 1) return false;
		Tile tile = Main.tile[x, y];
		if (tile.TileType >= TileID.Count || !Bitable(x, y, tile, out ushort material) || material != expected ||
			TileID.Sets.Falling[tile.TileType] || Main.tileSand[tile.TileType]) return false;
		ulong before = MaskOf(x, y, tile);
		ulong remaining = before & ~bit;
		if (before == remaining || PixelMasks.Fit(remaining) is var shape && shape == PixelMasks.None) return false;
		Bites.EnsureCapacity(Bites.Count + 1);
		result = new(x, y, tile.TileType, expected, before, remaining, tile.Slope, tile.IsHalfBlock, shape);
		return true;
	}

	internal static bool BarrelBiteStillCurrent(BarrelBite prepared)
	{
		Tile tile = Main.tile[prepared.X, prepared.Y];
		return tile.HasTile && !tile.IsActuated && tile.TileType == prepared.NativeType &&
			tile.Slope == prepared.OldSlope && tile.IsHalfBlock == prepared.OldHalf &&
			MaskOf(prepared.X, prepared.Y, tile) == prepared.Before &&
			MatterSystem.MaterialOfTile(prepared.X, prepared.Y, tile) == prepared.Material;
	}

	internal static void CommitBarrelBite(BarrelBite prepared)
	{
		Tile tile = Main.tile[prepared.X, prepared.Y];
		SetBite(prepared.X, prepared.Y, prepared.Remaining);
		ApplyPartialShape(tile, prepared.Shape);
		PixelsTaken++;
	}

	private static void ApplyPartialShape(Tile tile, int shape)
	{
		tile.IsHalfBlock = shape == PixelMasks.Half;
		tile.Slope = shape == PixelMasks.Half ? SlopeType.Solid : (SlopeType)shape;
	}

	/// <summary>
	/// Takes <paramref name="remove"/> out of tile (i, j). The rest keeps the tile, shaped for collision; if too little
	/// is left the tile goes and <see cref="Bite.Leftover"/> holds its last pixels. The caller refreshes the matter
	/// layer's walls over the area and frames it (<see cref="Settle"/>), then places debris.
	/// </summary>
	public static Bite Take(int i, int j, ulong remove, ref int detailedKills, ulong wakeBits = ulong.MaxValue, bool silent = false)
	{
		if (TerrainPrediction.Simulating) {
			var result = new Bite { I = i, J = j, Cause = CellCastOrigin.Current };
			if (Runtime.CastEvents.Current is not { } key) return result;
			var source = new Runtime.SpellTerrain.Foreground(i, j);
			if (!TerrainPrediction.TryCut(key, i, j, remove, ref detailedKills, out result.Taken, out result.Leftover)) return result;
			if (result.Leftover != 0 && source.HasTile) {
				if (!NoitaTileKinds.IsNoitaTile(source.Type))
					result.Skin = CellSkin.Encode(source.Type, source.Changed ? source.State.Paint : source.Host.TileColor,
						source.Changed ? (source.State.Flags & PredictedTileFlags.Fullbright) != 0 : source.Host.IsTileFullbright);
				if (source.Host.HasTile && source.Host.TileType == source.Type) {
					result.FragmentPixels = NoitaTileData.FragmentsAt(i, j);
					if (NoitaTileData.VisualAt(i, j) is { } colours && (NoitaTileKinds.IsNoitaTile(source.Type) ||
						CrystallizedAppearance.HasNativeColours(i, j))) {
						result.Colours = colours;
						result.Stains = NoitaTileData.StainsAt(i, j);
						result.Skin = 0;
					}
				}
			}
			return result;
		}
		if (!Authority.Write() || CastOwnerGround.DelegatesCut(i, j)) return default;
		var bite = new Bite { I = i, J = j, Cause = CellCastOrigin.Current };
		Tile t = Main.tile[i, j];
		ulong old = MaskOf(i, j, t);
		bite.Taken = old & remove;
		if (bite.Taken == 0)
			return bite;
		TerrainPrediction.BeforeAuthoritative(i, j);
		ulong left = old & ~remove;
		PixelsTaken += PixelMasks.Count(bite.Taken);
		bool noita = NoitaTileKinds.IsNoitaTile(t.TileType);
		bool native = noita || CrystallizedAppearance.HasNativeColours(i, j);
			bite.FragmentPixels = NoitaTileData.FragmentsAt(i, j);
		// a bitten falling block (sand, silt, slush...) crumbles into loose powder: Terraria would drop it as a whole tile
		int shape = PixelMasks.AfterBite(left, TileID.Sets.Falling[t.TileType] || Main.tileSand[t.TileType]);
		if (shape == PixelMasks.None) {
			ushort removedType = t.TileType;
			bite.Leftover = left;
			if (left != 0 && native && NoitaTileData.VisualAt(i, j) is { } colours) {
				bite.Colours = (uint[])colours.Clone();
				bite.Stains = NoitaTileData.StainsAt(i, j)?.AsSpan().ToArray();
			}
			bite.Skin = noita || bite.Colours != null ? 0 : CellSkin.Encode(t.TileType, t.TileColor, t.IsTileFullbright);
			TilesCrumbled++;
			RemoveBite(i, j);
			MatterSystem.ForgetMatterSupportedFallingTile(i, j);
			if (!silent && UseDetailedKill(t.TileType, ref detailedKills)) {
				var previous = _crumble;
				try {
					_crumble = (i, j, native, (bite.Taken & wakeBits) != 0);
					TileBreakSounds.KillTile(i, j, noItem: true);
				}
				finally { _crumble = previous; }
			}
			else if (silent) {
				Runtime.TWorld.Instance?.ElectricTerminals.NativeCutTileChanged(i, j);
				CrystallizedAppearance.Forget(i, j);
			}
			if (Main.tile[i, j].HasTile) {
				t.HasTile = false;
				t.ClearBlockPaintAndCoating();
			}
			if (noita)
				NoitaTileData.SetPixels(i, j, 0);
			GroundClears.Mark(i, j, removedType);
			TerrainPrediction.NoteAuthoritative(i, j);
			return bite;
		}
		if (noita)
			NoitaTileData.SetPixels(i, j, left);
		else
			SetBite(i, j, left);
		ApplyPartialShape(t, shape);
		TerrainPrediction.NotePartialCut(i, j, bite.Taken);
		return bite;
	}

	internal static bool UseDetailedKill(ushort type, ref int count)
	{
		if (count >= Runtime.Explosion.DetailedKillsPerExplosion && type < TileID.Count) return false;
		count++;
		return true;
	}

	/// <summary>After bites over [i0..i1]×[j0..j1]: frames the tiles and gives the matter layer the new walls.</summary>
	public static void Settle(int i0, int j0, int i1, int j1)
	{
		if (TerrainPrediction.SimulationMatter is { } local) {
			local.RefreshSolids(i0 << WorldScale.TileBits, j0 << WorldScale.TileBits,
				((i1 + 1) << WorldScale.TileBits) - 1, ((j1 + 1) << WorldScale.TileBits) - 1);
			return;
		}
		if (!Authority.Write()) return;
		WorldGen.RangeFrame(i0 - 1, j0 - 1, i1 + 1, j1 + 1);
		MatterSystem.TilesChanged(i0, j0, i1, j1);
		if (Main.netMode == NetmodeID.Server)
			for (int y = Math.Max(1, j0 - 1); y <= Math.Min(Main.maxTilesY - 2, j1 + 1); y += 32)
				for (int x = Math.Max(1, i0 - 1); x <= Math.Min(Main.maxTilesX - 2, i1 + 1); x += 32)
					Multiplayer.WorldReplication.TileChanged(x, y, Math.Min(32, Math.Min(Main.maxTilesX - 1, i1 + 2) - x), Math.Min(32, Math.Min(Main.maxTilesY - 1, j1 + 2) - y));
	}

	internal static Point MatterChunkAt(Point tile) => new(tile.X >> (CellChunk.Bits - WorldScale.TileBits),
		tile.Y >> (CellChunk.Bits - WorldScale.TileBits));

	/// <summary>Frames scattered tiles, incrementally refreshes affected tile solids and local wakes, and disturbs adjacent host liquids.</summary>
	public static void SettleTiles(IEnumerable<Point> tiles, IReadOnlySet<Point> wakeChunks = null)
	{
		bool local = TerrainPrediction.Simulating;
		if (!local && !Authority.Write()) return;
		CellWorld world = local ? TerrainPrediction.SimulationMatter : MatterSystem.World;
		var direct = new HashSet<Point>();
		var refreshed = new HashSet<Point>();
		var disturbed = local ? null : new HashSet<Point>();
		foreach (Point p in tiles) {
			if (!local) WorldGen.SquareTileFrame(p.X, p.Y);
			direct.Add(p);
			if (!local && world != null) {
				WakeHostLiquid(p.X, p.Y);
				WakeHostLiquid(p.X - 1, p.Y);
				WakeHostLiquid(p.X + 1, p.Y);
				WakeHostLiquid(p.X, p.Y - 1);
				WakeHostLiquid(p.X, p.Y + 1);
			}
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(p.X, p.Y);
		}
		if (world != null) {
			foreach (Point p in direct) {
				for (int dy = -1; dy <= 1; dy++)
					for (int dx = -1; dx <= 1; dx++) {
						int nx = p.X + dx, ny = p.Y + dy;
						if (!WorldGen.InWorld(nx, ny)) continue;
						var np = new Point(nx, ny);
						if (!refreshed.Add(np)) continue;
						bool isDirect = direct.Contains(np);
						bool wake = wakeChunks?.Contains(MatterChunkAt(np)) ?? true;
						world.RefreshTileSolids(nx, ny, wake, forceWake: wake && isDirect);
					}
			}
		}

		void WakeHostLiquid(int x, int y)
		{
			if (WorldGen.InWorld(x, y) && Main.tile[x, y].LiquidAmount > 0 && disturbed.Add(new Point(x, y)))
				world.Disturb(x, y);
		}
	}

	/// <summary>
	/// Debris of bites, after <see cref="Settle"/>: blasted pixels of loose ground (sand, soil, snow, mud...) become
	/// loose matter where they were (the blast that follows throws them); the last pixels of crumbled tiles become
	/// matter too, loose ground falling, rock staying where it was (and keeping the block's look). Other blasted pixels are
	/// gone, as in Noita.
	/// </summary>
	public static int Scatter(List<Bite> bites, bool blasted, bool loosen = false, bool scatterTaken = false)
	{
		if (MatterSystem.World is not { } w || bites.Count == 0)
			return 0;
		int placed = 0;
		foreach (Bite b in bites) {
			using var cast = CellCastOrigin.EnterCell(b.Cause ?? CellCastOrigin.Current);
			ushort loose = MatterSystem.LooseOf(b.Material);
			ushort placedMat = loose != 0 ? loose : b.Material;
			if (blasted && loose != 0)
				placed += Place(w, b.I, b.J, b.Taken, loose, ref placed, BlastDebris, fragment: b.Fragment, fragmentPixels: b.FragmentPixels, loosen: loosen);
			else if (scatterTaken && b.Taken != 0)
				placed += Place(w, b.I, b.J, b.Taken, placedMat, ref placed,
					skin: loose != 0 || b.Fragment.IsPresent ? 0 : b.Skin, colours: b.Colours, stains: b.Stains,
					fragment: b.Fragment, fragmentPixels: b.FragmentPixels, loosen: loosen);
			if (b.Leftover != 0)
				placed += Place(w, b.I, b.J, b.Leftover, placedMat, ref placed,
					skin: loose != 0 || b.Fragment.IsPresent ? 0 : b.Skin, colours: b.Colours, stains: b.Stains,
					fragment: b.Fragment, fragmentPixels: b.FragmentPixels, loosen: loosen);
		}
		return placed;
	}

	/// <summary>
	/// Cells (x | y &lt;&lt; 32) the blasted pixels of loose ground became in the blast going on: its own broken ground, which
	/// the blast on the matter (<see cref="Matter.Explode(Blast, string, float, bool, Func{int, int, bool})"/>) throws
	/// whatever its rays, to land again. <see cref="Runtime.Explosion.Do"/> empties it before and after each blast.
	/// </summary>
	public static readonly HashSet<long> BlastDebris = new();

	public static bool IsBlastDebris(int x, int y) => BlastDebris.Count > 0 && BlastDebris.Contains((long)y << 32 | (uint)x);

	private static int Place(CellWorld w, int i, int j, ulong mask, ushort mat, ref int budgetUsed, HashSet<long> record = null,
		uint skin = 0, uint[] colours = null, uint[] stains = null, TileFragmentLook fragment = default, TileFragmentLook[] fragmentPixels = null,
		bool loosen = false)
	{
		int n = 0;
		while (mask != 0 && budgetUsed + n < MaxDebrisCells) {
			int b = System.Numerics.BitOperations.TrailingZeroCount(mask);
			mask &= mask - 1;
			int x = i * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask), y = j * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
			if (w.Set(x, y, mat)) {
				n++;
				record?.Add((long)y << 32 | (uint)x);
				if (w.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } c) {
					int index = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
					if (loosen && w.M.Static[mat] && !w.M.Rigid[mat] && w.M.Sand[mat]) {
						c.Flags[index] = (byte)((c.Flags[index] & ~(CellChunk.Stuck | CellChunk.FallPaused)) | CellChunk.Loose);
						c.Vx[index] = 0;
						c.Fall[index] = 0;
						c.SetVerticalSpeedBits(index, 0);
						c.Rest[index] = 0;
					}
					c.SetMade(index, colours?[b] ?? 0);
					c.SetFragment(index, fragmentPixels?[b] ?? fragment.At(b));
					c.SetStain(index, stains?[b] ?? skin);
					c.RenderDirty = true;
				}
			}
		}
		return n;
	}

	// ---- conservation: an item is a whole tile's pixels ----------------------------------------------------------

	private static long CreditKey(int i, int j, Tile t) =>
		NoitaTileKinds.IsNoitaTile(t.TileType) ? (long)t.TileType << 16 | NoitaTileData.MaterialAt(i, j) : (long)t.TileType << 16 | 0xFFFF;

	/// <summary>
	/// Should breaking tile (i, j) drop its item? A whole tile: yes. A partly gone one adds its pixels to the credit of its
	/// kind and drops once the credit reaches a whole tile's pixels.
	/// </summary>
	public static bool DropAllowed(int i, int j)
	{
		if (!Authority.IsOwner) return false;
		Tile t = Main.tile[i, j];
		bool bitten = TryGetBite(i, j, out ulong biteMask);
		ulong mask = NoitaTileKinds.IsNoitaTile(t.TileType) ? NoitaTileData.PixelsAt(i, j) : bitten ? biteMask : ShapeMask(t);
		if (mask == PixelMasks.Full || mask == ShapeMask(t) && !NoitaTileKinds.IsNoitaTile(t.TileType) && !bitten)
			return true;
		long key = CreditKey(i, j, t);
		int credit = Credit.GetValueOrDefault(key) + PixelMasks.Count(mask);
		bool drop = credit >= WorldScale.TileArea;
		Credit[key] = drop ? credit - WorldScale.TileArea : credit;
		return drop;
	}

	/// <summary>
	/// Loose cells a pickaxe dug count as pixels of the tile they would crystallize into, together with the bitten
	/// tiles of that kind: how many whole items the credit now makes up (they are taken off it).
	/// </summary>
	public static int CreditLoose(ushort tileType, int cells)
	{
		if (!Authority.IsOwner) return 0;
		long key = (long)tileType << 16 | 0xFFFF;
		int credit = Credit.GetValueOrDefault(key) + cells, items = credit / WorldScale.TileArea;
		Credit[key] = credit - items * WorldScale.TileArea;
		return items;
	}

	/// <summary>Tests: no bites, no credit (each test builds its own ground).</summary>
	public static void ResetForTests()
	{
		ClearBites();
		Credit.Clear();
	}

	// ---- saving -------------------------------------------------------------------------------------------------

	public override void ClearWorld()
	{
		ClearBites();
		Credit.Clear();
		PixelsTaken = TilesCrumbled = 0;
	}
	public override void OnWorldUnload() => ClearWorld();

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<GroundBites>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => WriteWorldData(tag));
	}

	private static void WriteWorldData(TagCompound tag)
	{
		var bites = new List<KeyValuePair<int, ulong>>(Bites);
		var credit = new List<KeyValuePair<long, int>>(Credit);
		if (bites.Count == 0 && credit.Count == 0)
			return;
		using var ms = new MemoryStream();
		using (var bw = new BinaryWriter(ms)) {
			bw.Write(bites.Count);
			foreach (var (k, m) in bites) {
				bw.Write(k);
				bw.Write(m);
			}
			bw.Write(credit.Count);
			foreach (var (k, c) in credit) {
				bw.Write(k);
				bw.Write(c);
			}
		}
		tag["bites"] = ms.ToArray();
	}

	public override void LoadWorldData(TagCompound tag)
	{
		ClearBites();
		Credit.Clear();
		if (!Authority.IsOwner) return;
		if (!tag.ContainsKey("bites"))
			return;
		byte[] raw = tag.GetByteArray("bites");
		if (raw == null || raw.Length < sizeof(int)) {
			(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn("GroundBites: discarded truncated saved bites header.");
			return;
		}
		try {
			using var ms = new MemoryStream(raw, writable: false);
			using var br = new BinaryReader(ms);
			int n = br.ReadInt32();
			long remainingBitesBytes = ms.Length - ms.Position;
			if (n < 0 || (long)n * (sizeof(int) + sizeof(ulong)) > remainingBitesBytes) {
				int safeCount = n < 0 ? 0 : (int)(remainingBitesBytes / (sizeof(int) + sizeof(ulong)));
				(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn($"GroundBites: saved bite count {n} exceeds buffer; recovering {safeCount} complete entries.");
				ReadBiteEntries(br, safeCount);
				return;
			}
			ReadBiteEntries(br, n);
			if (ms.Position + sizeof(int) > ms.Length) {
				(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn("GroundBites: saved credit section missing; retained restored tile bites.");
				return;
			}
			int creditCount = br.ReadInt32();
			long remainingCreditBytes = ms.Length - ms.Position;
			if (creditCount < 0 || (long)creditCount * (sizeof(long) + sizeof(int)) > remainingCreditBytes) {
				int safeCredits = creditCount < 0 ? 0 : (int)(remainingCreditBytes / (sizeof(long) + sizeof(int)));
				(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn($"GroundBites: saved credit count {creditCount} exceeds buffer; recovering {safeCredits} complete entries.");
				creditCount = safeCredits;
			}
			for (int k = 0; k < creditCount; k++)
				Credit[br.ReadInt64()] = br.ReadInt32();
		}
		catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentException) {
			(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn("GroundBites: stopped reading damaged saved bites payload; retained valid entries loaded so far.", ex);
		}
	}

	private static void ReadBiteEntries(BinaryReader br, int count)
	{
		for (int k = 0; k < count; k++) {
			int key = br.ReadInt32();
			ulong mask = br.ReadUInt64();
			int x = key >> 16, y = key & 0xFFFF;
			if (!WorldGen.InWorld(x, y))
				continue;
			Tile tile = Main.tile[x, y];
			if (!tile.HasTile || NoitaTileKinds.IsNoitaTile(tile.TileType))
				continue;
			if (mask == PixelMasks.Full)
				continue;
			if (!PixelMasks.IsValidPartialMask(mask)) {
				// Heal legacy 0-pixel or sub-threshold corrupt tiles left by prior hammer-intersection bugs.
				CrystallizedAppearance.Forget(x, y);
				tile.ClearTile();
				tile.ClearBlockPaintAndCoating();
				continue;
			}
			SetBite(x, y, mask);
			ApplyPartialShape(tile, PixelMasks.Fit(mask));
		}
	}

	internal static void ForgetReplica(int x, int y) => RemoveBite(x, y);

	internal static void ApplyReplica(ReplicaWorld replica)
	{
		ClearBites();
		foreach (var (key, chunk) in replica.Chunks)
			for (int i = 0; i < CellChunk.TileCount; i++) {
				if (!chunk.Terrain[i].Bitten || !PixelMasks.IsValidPartialMask(chunk.Terrain[i].Bite)) continue;
				int x = key.X * CellChunk.TilesPerSide + (i & CellChunk.TileSideMask);
				int y = key.Y * CellChunk.TilesPerSide + (i >> CellChunk.TileSideBits);
				if (x >= Main.maxTilesX || y >= Main.maxTilesY || GroundClears.AheadOf(x, y, chunk.Revision)) continue;
				var projected = chunk.Terrain[i];
				Tile live = Main.tile[x, y];
				int shape = live.IsHalfBlock ? 5 : (int)live.Slope;
				if (live.HasTile && live.TileType == projected.Tile && shape == projected.Shape)
					SetBite(x, y, projected.Bite);
			}
	}
}

/// <summary>
/// Bitten Terraria tiles: drawn with only their pixels, as one piece with what is round them; their drops go through the
/// pixel credit.
/// </summary>
public sealed class GroundBitesTile : GlobalTile
{
	// Replays our own partial geometry from current masks; cached host frames need not invoke PreDraw again.
	internal static bool TryGasOwner(int x, int y, out Texture2D texture, out Rectangle source, out byte open, out uint edge)
	{
		texture = null; source = default; open = 0; edge = 0;
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(i, j) || CrystallizedAppearance.Draws(i, j)) return false;
		Tile t = Main.tile[i, j];
		if (!t.HasTile || t.IsActuated || t.IsTileInvisible || TileSkins.Glows(t.TileType, t.IsTileFullbright)) return false;
		ulong mask;
		if (!TerrainPrediction.TryMask(i, j, out mask) && !GroundBites.TryGetBite(i, j, out mask)) {
			if (!Seamed(i, j) || !GroundBites.Bitable(i, j, t, out _)) return false;
			mask = GroundBites.ShapeMask(t);
		}
		int lx = x & WorldScale.TileMask, ly = y & WorldScale.TileMask;
		if ((mask >> (ly * WorldScale.NoitaPixelsPerTile + lx) & 1) == 0 ||
			!TileSkins.Opaque(CellSkin.Encode(t.TileType, t.TileColor, false), x, y)) return false;
		texture = Main.instance.TilesRenderer.GetTileDrawTexture(t, i, j);
		if (texture == null) return false;
		source = TileSkins.Source(x, y);
		CellWorld cells = MatterSystem.World ?? Multiplayer.ClientMatter.World;
		bool Has(int dx, int dy) {
			int xx = lx + dx, yy = ly + dy;
			return xx >= 0 && yy >= 0 && xx < WorldScale.NoitaPixelsPerTile && yy < WorldScale.NoitaPixelsPerTile
				? (mask >> (yy * WorldScale.NoitaPixelsPerTile + xx) & 1) != 0 : TileSkins.Filled(cells, x + dx, y + dy);
		}
		open = (byte)((Has(-1, 0) ? 0 : 1) | (Has(1, 0) ? 0 : 2) | (Has(0, -1) ? 0 : 4) | (Has(0, 1) ? 0 : 8));
		edge = TileSkins.Edge(t.TileType, t.TileColor);
		return true;
	}
	// The remaining pixels already become native matter. Host mining and ordinary block debris keep their dust.
	public override bool CreateDust(int i, int j, int type, ref int dustType) => !GroundBites.NativeCrumbleAt(i, j);

	/// <summary>
	/// A bitten block, or a whole one beside a bitten block or a crumbled block's cells (Terraria would frame it as an edge:
	/// a bitten neighbour is shaped as a half block or a slope), is drawn here: its pixels from one of the frames Terraria
	/// gives a block with neighbours all round (so it is one piece with its neighbours and the crumbled cells,
	/// <see cref="TileSkins"/>), and an outline on each pixel side open to air, liquid or gas, two world pixels wide as
	/// Terraria's own. Other blocks are Terraria's to draw.
	/// </summary>
	public override bool PreDraw(int i, int j, int type, SpriteBatch spriteBatch)
	{
		if (CrystallizedAppearance.Draws(i, j))
			return false;
		Tile t = Main.tile[i, j];
		ulong mask = 0;
		if (TerrainPrediction.TryMask(i, j, out mask)) {
			TerrainPrediction.Drawn(i, j, mask);
			if (mask == 0) return false;
		}
		else if (!GroundBites.HasBiteNearSector(i, j) || !GroundBites.TryGetBite(i, j, out mask)) {
			if (!Seamed(i, j))
				return true;
			if (!GroundBites.Bitable(i, j, t, out _))
				return true;
			mask = GroundBites.ShapeMask(t);
		}
		Texture2D tex = Main.instance.TilesRenderer.GetTileDrawTexture(t, i, j);
		if (tex == null)
			return true;
		DrawPixels(i, j, type, t.TileColor, t.IsTileFullbright, mask, tex, spriteBatch);
		return false;
	}

	internal static void DrawPixels(int i, int j, int type, byte paint, bool fullbright, ulong mask, Texture2D tex, SpriteBatch spriteBatch)
	{
		const int n = WorldScale.NoitaPixelsPerTile, s = WorldScale.WorldPixelsPerNoitaPixel;
		Vector2 zero = Main.drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange);
		Vector2 pos = new Vector2(i * 16 - (int)Main.screenPosition.X, j * 16 - (int)Main.screenPosition.Y) + zero;
		// as Terraria draws the block: fully lit when it glows (gemspark) or is coated so, Rainbow Brick in its cycling colour
		Color light = TileSkins.Light(type, fullbright, i, j);
		int fx = 18 * (1 + TileSkins.Variant(i, j)), fy = 18;
		for (int ly = 0; ly < n; ly++) {
			int row = (int)(mask >> (ly * n) & WorldScale.TileRowMask);
			for (int lx = 0; lx < n;) {
				if ((row >> lx & 1) == 0) {
					lx++;
					continue;
				}
				int start = lx;
				while (lx < n && (row >> lx & 1) != 0)
					lx++;
				spriteBatch.Draw(tex, pos + new Vector2(start * s, ly * s), new Rectangle(fx + start * s, fy + ly * s, (lx - start) * s, s), light);
			}
		}
		uint edge = TileSkins.Edge(type, paint);
		if (edge == 0)
			return;
		CellWorld cells = MatterSystem.World ?? Multiplayer.ClientMatter.World;
		Color tint = new Color { PackedValue = edge }.MultiplyRGB(light);
		for (int b = 0; b < WorldScale.TileArea; b++) {
			if ((mask >> b & 1) == 0)
				continue;
			int lx = b & WorldScale.TileMask, ly = b >> WorldScale.TileBits, wx = i * n + lx, wy = j * n + ly;
			bool Has(int dx, int dy)
			{
				int x = lx + dx, y = ly + dy;
				return x >= 0 && y >= 0 && x < n && y < n ? (mask >> (y * n + x) & 1) != 0 : TileSkins.Filled(cells, wx + dx, wy + dy);
			}
			byte open = (byte)((Has(-1, 0) ? 0 : 1) | (Has(1, 0) ? 0 : 2) | (Has(0, -1) ? 0 : 4) | (Has(0, 1) ? 0 : 8));
			if (open != 0)
				MatterRenderer.Outline(spriteBatch, pos + new Vector2(lx * s, ly * s), open, tint);
		}
	}

	/// <summary>Is a tile round (i, j) bitten, or does it hold a crumbled block's cells?</summary>
	private static bool Seamed(int i, int j)
	{
		bool hasBiteSector = GroundBites.HasBiteNearSector(i, j);
		bool predicted = TerrainPrediction.MayTouch(i, j, 1);
		bool anySkins = MatterRenderer.AnySkins;
		if (!hasBiteSector && !predicted && !anySkins)
			return false;
		if (hasBiteSector) {
			for (int dy = -1; dy <= 1; dy++)
				for (int dx = -1; dx <= 1; dx++)
					if ((dx != 0 || dy != 0) && GroundBites.TryGetBite(i + dx, j + dy, out _))
						return true;
		}
		if (predicted) {
			for (int dy = -1; dy <= 1; dy++)
				for (int dx = -1; dx <= 1; dx++)
					if ((dx != 0 || dy != 0) && TerrainPrediction.TryMask(i + dx, j + dy, out _))
						return true;
		}
		return anySkins && MatterRenderer.AnySkinAround(i, j);
	}

	public override bool Slope(int i, int j, int type) => !GroundBites.IsPixelShaped(i, j);

	public override bool CanDrop(int i, int j, int type) => GroundBites.DropAllowed(i, j);
}
