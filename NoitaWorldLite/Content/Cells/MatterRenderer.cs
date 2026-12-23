using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Data;
using Terraria;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Draws the matter layer over the tiles: one 64×64 core per chunk, with a sampling rim from its neighbors. A cell
/// takes its material's Noita texture sampled where it was made (CellChunk.Origin: sand looks like Noita's sand and
/// its grains travel with it), or the material colour. The scene compositor lights the raw colors. The host
/// fallback interpolates Terraria's tile corner colors, with a bright pass for glowing matter. Emission has its own
/// texture. A cell left from a crumbled Terraria block (<see cref="CellSkin"/>) takes the block's look (<see
/// cref="TileSkins"/>): its inside, an outline two world pixels wide on each side open to air, liquid or gas, and
/// its glow if the block glows. Resting host liquid uses the same pixel material rendering as moving liquid cells.
/// </summary>
public sealed partial class MatterRenderer : ModSystem
{
	public static double LastDrawMs { get; private set; }
	public static int LastUploads { get; private set; }
	public static ulong LastDrawUpdate { get; private set; }
	internal static bool PixelAntialiasing { get; set; } = true;
	private static bool _lastDrawUnlit;

	private sealed class ChunkTex
	{
		public MatterChunkPixels Lit, Glow, Albedo;
		internal List<(int Index, ushort Material)> SurfaceCandidates;
		public Texture2D Emission, RestingLavaEmission, LiquidMask;
		public Texture2D GasSource, GasMask;
		public byte[] GasCodes;
		public List<int> GasCells;
		public bool HasGas;
		public bool HasGlow, HasEmission, HasRestingLavaEmission, HasAlbedo, HasGlowingLiquidAlbedo;
		public bool AgingFire;
		public bool PendingFragmentPaint;
		public long FireFrame;
		public bool HasLiquid, MaskEnabled;
		public bool LavaRowsCurrent, HasLava;
		public ulong[] LavaRows;
		public WaterSeamCoverage.TileWater[] RealWater;
		public WaterSeamCoverage.LiquidSource[] RealLiquidSources;
		public int LastDrawn;
		public object Source;
		public ulong LiquidHash;
		public ulong AppearanceHash;
		public ulong RightGasHash;
		/// <summary>Per tile block: something is drawn in it.</summary>
		public readonly bool[] Filled = new bool[CellChunk.TileCount];
		/// <summary>Per tile block: summed glow colour (for Lighting.AddLight).</summary>
		public readonly Vector3[] BlockLight = new Vector3[CellChunk.TileCount];
		/// <summary>Per tile block: a cell of a crumbled block's look is in it.</summary>
		public readonly bool[] Skinned = new bool[CellChunk.TileCount];
		public bool AnySkin;
		/// <summary>Outlines of the crumbled blocks' cells: the cell, its open sides (1 left, 2 right, 4 up, 8 down), colour, glow.</summary>
		public readonly List<(int x, int y, byte open, uint colour, bool glow)> Edges = new();
		/// <summary>The crumbled blocks' cells, drawn from their block's texture over the chunk.</summary>
		public readonly List<(int x, int y, uint skin)> Skins = new();
	}

	private sealed class ChunkFringe
	{
		public MatterChunkPixels Lit, Glow;
		public int LastDrawn;
	}

	/// <summary>A chunk's cells (the world's, a client's display copy or its last snapshot; none where there are no cells) and Terraria's liquid in its tiles.</summary>
	private readonly struct View(int cx, int cy, CellChunk cell, MatterProjection replica, ulong liquidHash, ulong appearanceHash, bool isValid = true)
	{
		public bool IsValid => isValid;
		public int CX => cx;
		public int CY => cy;
		public ChunkKey Key => new((ushort)cx, (ushort)cy);
		public object Source => (object)cell ?? replica;
		/// <summary>0 when no tile of the chunk holds a liquid drawn here; else a hash of the liquids and those tiles' shapes.</summary>
		public ulong LiquidHash => liquidHash;
		public ulong AppearanceHash => appearanceHash;
		public bool Empty => (cell != null ? cell.Population <= 0 : replica?.Empty ?? true) && liquidHash == 0 && appearanceHash == 0;
		public bool Dirty => cell?.RenderDirty == true;
		public long Frame => (MatterSystem.World ?? Runtime.OwnerCastRuntime.ShownMatter(cx, cy) ?? ClientMatter.World)?.Frame ?? 0;
		public ushort GasMoves(int i) => cell != null ? cell.Life[i] : (ushort)Math.Min(ushort.MaxValue, replica?.CellPhase[i] ?? 0);
		public int FireAge(int i) => cell != null ? CellFireColors.Age((uint)Frame, cell.Born[i]) : Math.Max(0, (int)Math.Min((uint)CellFireColors.LastAge + 1, replica?.CellPhase[i] ?? 1) - 1);
		public int FieldFireOffset(int i) => cell != null ? cell.Fall[i] : replica?.Fall[i] ?? 0;
		public ReadOnlySpan<ushort> Mat => cell != null ? cell.ReadMaterials() : replica != null ? replica.Mat : default;
		public ReadOnlySpan<byte> Flags => cell != null ? cell.Flags : replica != null ? replica.Flags : default;
		public int FlashAge(int i) => cell != null ? cell.FlashAge(i) : replica != null ? CellChunk.ProjectedFlashAge(replica.Flags[i], replica.Rest[i]) : 21;
		public ReadOnlySpan<sbyte> Heat => cell != null ? cell.Heat : replica != null ? replica.Heat : default;
		/// <summary>Each cell's colour origin; a client's last snapshot has none (its cells take their colour where they are).</summary>
		public ReadOnlySpan<uint> Origin => cell != null ? cell.Origin : default;
		/// <summary>Each cell's recorded colour or skin; empty when none are present.</summary>
		public ReadOnlySpan<uint> Made => cell != null ? cell.Made : replica != null ? replica.Made : default;
		public TileFragmentLook FragmentAt(int i) => cell != null ? cell.FragmentAt(i) : replica?.FragmentAt(i) ?? default;
		public ReadOnlySpan<uint> Stain => cell != null ? cell.Stain : replica != null ? replica.Stain : default;
		/// <summary>A crumbled block's look on the cell (<see cref="CellSkin"/>), 0 for none.</summary>
		public uint SkinAt(int i) => (cell != null ? cell.StainAt(i) : replica?.StainAt(i) ?? 0) is var s && CellSkin.Is(s) ? s : 0;
		public void Clean() { if (cell != null) cell.RenderDirty = false; }
		public static View Get(int x, int y)
		{
			if (x < 0 || y < 0) return default;
			ulong liquid = DrawsLiquids ? LiquidHashOf(x, y) : 0;
			ulong appearance = CrystallizedAppearance.Hash(x, y);
			CellChunk c = null;
			MatterProjection p = null;
			if (MatterSystem.World is { } w) c = w.GetChunk(x, y);
			else if (Runtime.OwnerCastRuntime.ShownMatter(x, y) is { } owner) c = owner.GetChunk(x, y);
			// a client shows its display copy (moving every frame) once it has started, the last snapshot until then
			else if (ClientMatter.World is { } d) c = d.GetChunk(x, y);
			else p = NetworkSession.Replica?.Get(new((ushort)x, (ushort)y))?.Matter;
			return c == null && p == null && liquid == 0 && appearance == 0 ? default : new(x, y, c, p, liquid, appearance, isValid: true);
		}
	}

	/// <summary>Resting host liquid and live cells share one renderer during play.</summary>
	public static bool DrawsLiquids => MatterSystem.Rules != null && !Main.gameMenu;
	private static readonly Dictionary<ChunkKey, (uint UpdateCount, long MatterStamp, ulong Hash)> LiquidHashCache = new();
	private static readonly List<(ChunkKey Key, ChunkTex Tex)> VisibleGasChunks = new();

	/// <summary>A hash of the liquids drawn in chunk (cx, cy) and the shapes of their tiles; 0 when there are none.</summary>
	private static ulong LiquidHashOf(int cx, int cy)
	{
		var key = new ChunkKey((ushort)cx, (ushort)cy);
		uint updateCount = Main.GameUpdateCount;
		long matterStamp = (MatterSystem.World ?? ClientMatter.World)?.Frame ?? (long)(NetworkSession.Replica?.Revision ?? 0);
		if (!Main.gamePaused && LiquidHashCache.TryGetValue(key, out var cached) &&
			cached.UpdateCount == updateCount && cached.MatterStamp == matterStamp)
			return cached.Hash;
		ulong h = 0;
		int tx0 = cx * CellChunk.TilesPerSide, ty0 = cy * CellChunk.TilesPerSide;
		for (int ty = ty0; ty < ty0 + CellChunk.TilesPerSide; ty++)
			for (int tx = tx0; tx < tx0 + CellChunk.TilesPerSide; tx++) {
				if (!WorldGen.InWorld(tx, ty))
					continue;
				byte kind = LiquidShown(tx, ty, out byte amount);
				if (kind == 0 || LiquidLookOf(kind) == 0)
					continue;
				ulong solid = Main.tile[tx, ty].HasUnactuatedTile ? TileSolids.SolidMask(tx, ty, out _) : 0;
				ulong v = (uint)((ty - ty0) * CellChunk.TilesPerSide + tx - tx0) | (uint)amount << 8 | (uint)(kind - 1) << 16 | solid << 20;
				h = (h ^ v) * 0x100000001B3UL + 1;
			}
		LiquidHashCache[key] = (updateCount, matterStamp, h);
		return h;
	}

	/// <summary>
	/// The Terraria liquid drawn in a tile (kind 1 water … 4 shimmer, 0 none): the tile's own, on a multiplayer client the
	/// display copy's (<see cref="ClientMatter.ShownLiquid"/>), drawn at the server's frame the copy shows.
	/// </summary>
	private static byte LiquidShown(int tx, int ty, out byte amount)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return ClientMatter.ShownLiquid(tx, ty, out amount);
		Tile t = Main.tile[tx, ty];
		amount = t.LiquidAmount;
		return amount == 0 ? (byte)0 : (byte)(t.LiquidType + 1);
	}

	// The simulation consumes the same shaped host surfaces that the renderer displays.
	internal static void CollectLocalLiquidSurfaces(CellWorld world, ParticleUpdateBounds view)
	{
		for (int ty = view.Top >> WorldScale.TileBits; ty <= view.Bottom >> WorldScale.TileBits; ty++)
			for (int tx = view.Left >> WorldScale.TileBits; tx <= view.Right >> WorldScale.TileBits; tx++) {
				if (!WorldGen.InWorld(tx, ty)) continue;
				byte kind = LiquidShown(tx, ty, out byte amount);
				if (kind == 0) continue;
				ushort material = LiquidLookOf(kind);
				if (material == 0 || world.Rules.SurfaceEffects[material] == null) continue;
				var (full, edge, _) = HostLiquid.Surface(TileSolids.SolidMask(tx, ty, out _), amount);
				ulong filled = full | edge;
				ulong surface = filled & ~(filled << WorldScale.NoitaPixelsPerTile);
				while (surface != 0) {
					int bit = System.Numerics.BitOperations.TrailingZeroCount(surface);
					surface &= surface - 1;
					int x = (tx << WorldScale.TileBits) + (bit & WorldScale.TileMask);
					int y = (ty << WorldScale.TileBits) + (bit >> WorldScale.TileBits);
					if (world.Get(x, y) == 0) MaterialSurfaceParticles.Collect(x, y, material);
				}
			}
	}

	private static ushort[] _liquidLook;

	/// <summary>The material Terraria liquid <paramref name="kind"/> (1 water … 4 shimmer) is drawn as; 0 = none.</summary>
	private static ushort LiquidLookOf(int kind)
	{
		if (_liquidLook == null && MatterSystem.Rules is { } rules) {
			var look = new ushort[FusionMap.LiquidLook.Length];
			for (int k = 1; k < look.Length; k++)
				look[k] = rules.Id(FusionMap.LiquidLook[k]);
			_liquidLook = look;
		}
		return _liquidLook != null && kind > 0 && kind < _liquidLook.Length ? _liquidLook[kind] : (ushort)0;
	}


	public override void Load()
	{
		if (!Main.dedServ) {
			byte[] code = Mod.GetFileBytes("Effects/MatterPixelArt.fxb");
			Main.QueueMainThreadAction(() => {
				try {
					_pixelArt = new Effect(Main.graphics.GraphicsDevice, code);
					_pixelArt.Parameters["TextureSize"].SetValue(new Vector2(MatterChunkPixels.Extent));
				}
				catch (Exception ex) {
					_pixelArt?.Dispose();
					_pixelArt = null;
					Mod.Logger.Warn("Lite matter pixel filtering could not load. Using point sampling.", ex);
				}
			});
		}
		On_Main.DrawLiquid += (orig, self, bg, waterStyle, alpha, singlePass) => {
			if (!DrawsLiquids)
				orig(self, bg, waterStyle, alpha, singlePass);
		};
		On_TileDrawing.DrawTile_LiquidBehindTile += (orig, self, solidLayer, inFront, styleOverride, screenPosition, screenOffset, x, y, tile) => {
			if (!DrawsLiquids)
				orig(self, solidLayer, inFront, styleOverride, screenPosition, screenOffset, x, y, tile);
		};
	}

	private static readonly Dictionary<ChunkKey, ChunkTex> Textures = new();
	private static readonly Dictionary<ChunkKey, ChunkFringe> Fringes = new();
	private readonly MatterChunkPixels[] _litNeighbors = new MatterChunkPixels[9], _glowNeighbors = new MatterChunkPixels[9];
	private Effect _pixelArt;
	private static uint[] _pixels, _glowPixels, _emissionPixels, _restingLavaPixels, _liquidPixels;
	private static ulong[] _gasPixels;
	private static readonly Stopwatch Watch = new();
	private static int _frame;
	internal static bool HasPostFxLiquid { get; private set; }
	internal static bool HasPostFxGlow { get; private set; }
	internal static bool HasPostFxRestingLava { get; private set; }
	private readonly List<(View View, ChunkTex Texture)> _visibleSkins = new();
	private ulong _preparedSerial = ulong.MaxValue;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	/// <summary>A material's texture image (materials.xml Graphics texture_file), or null.</summary>
	public static PngImage MaterialImage(ushort m) =>
		MatterSystem.Rules is { } rules && m < rules.Textures.Length ? rules.Textures[m] : null;

	private static uint[] _average;

	/// <summary>A material's average colour (its texture's, or its plain colour), RGBA.</summary>
	public static uint AverageColor(ushort m)
	{
		if (MatterSystem.Rules is not { } current || m >= current.Table.Count || MatterSystem.BaseRules is not { } rules)
			return 0xFF808080;
		m = current.EffectiveOf(m);
		if (_average == null || _average.Length != rules.Table.Count)
			_average = new uint[rules.Table.Count];
		if (_average[m] != 0)
			return _average[m];
		uint col = rules.Table.Color[m] | 0xFF000000;
		if (MaterialImage(m) is { Width: > 0 } img) {
			long r = 0, g = 0, b = 0;
			int n = img.Width * img.Height;
			for (int i = 0; i < n; i++) {
				r += img.Rgba[i * 4];
				g += img.Rgba[i * 4 + 1];
				b += img.Rgba[i * 4 + 2];
			}
			col = 0xFF000000 | (uint)(r / n) | (uint)(g / n) << 8 | (uint)(b / n) << 16;
		}
		return _average[m] = col;
	}

	public override void OnWorldUnload() => Clear();

	public override void Unload()
	{
		Clear();
		_liquidLook = null;
		Effect effect = _pixelArt;
		_pixelArt = null;
		Main.QueueMainThreadAction(() => effect?.Dispose());
	}

	/// <summary>
	/// Lets go of the world's textures now and disposes them on the main thread: world unload may run on a
	/// worker thread, and FNA disposes graphics only on the main thread.
	/// </summary>
	private void Clear()
	{
		FireCellVisual.Clear();
		_lavaSoundGrid.Begin(default);
		_gasOwnersCaptured = false;
		_visibleSkins.Clear();
		VisibleGasChunks.Clear();
		LiquidHashCache.Clear();
		_preparedSerial = ulong.MaxValue;
		var old = new List<IDisposable>(Textures.Count * 4 + Fringes.Count * 2);
		ClearWaterSeams(old);
		foreach (ChunkTex t in Textures.Values) {
			old.Add(t.Lit);
			old.Add(t.Glow);
			old.Add(t.Albedo);
			old.Add(t.Emission);
			old.Add(t.RestingLavaEmission);
			old.Add(t.LiquidMask);
			old.Add(t.GasSource); old.Add(t.GasMask);
		}
		foreach (ChunkFringe fringe in Fringes.Values) {
			old.Add(fringe.Lit);
			old.Add(fringe.Glow);
		}
		Textures.Clear();
		Fringes.Clear();
		FungalSurfaceParticles.Clear();
		MaterialSurfaceParticles.Clear();
		ClearParticleDrawScratch();
		HasPostFxLiquid = HasPostFxGlow = HasPostFxRestingLava = false;
		_skinChunks = 0;
		Main.QueueMainThreadAction(() => old.ForEach(x => x?.Dispose()));
	}
	internal static void Forget(ChunkKey key)
	{
		LiquidHashCache.Remove(key);
		if (!Textures.Remove(key, out var old))
			return;
		if (old.AnySkin)
			_skinChunks--;
		Main.QueueMainThreadAction(() => { old.Lit?.Dispose(); old.Glow?.Dispose(); old.Albedo?.Dispose(); old.Emission?.Dispose(); old.RestingLavaEmission?.Dispose(); old.LiquidMask?.Dispose(); old.GasSource?.Dispose(); old.GasMask?.Dispose(); });
	}

	/// <summary>Glowing matter lights the tiles around it (during the update, when Terraria gathers lights).</summary>
	public override void PostUpdateEverything()
	{
		if ((MatterSystem.World ?? ClientMatter.World) is { } lit)
			LightElectricity(lit);
		if (MatterSystem.World == null && NetworkSession.Replica == null)
			return;
		NativeAudioSystem.PresentLavaSound(_lavaSoundGrid.Regions);
		foreach (var (c, t) in Textures) {
			if (!t.HasGlow || _frame - t.LastDrawn > 2)
				continue;
			for (int b = 0; b < CellChunk.TileCount; b++) {
				Vector3 l = t.BlockLight[b];
				if (l != Vector3.Zero)
					Lighting.AddLight(c.X * CellChunk.TilesPerSide + (b & CellChunk.TileSideMask), c.Y * CellChunk.TilesPerSide + (b >> CellChunk.TileSideBits), l.X, l.Y, l.Z);
			}
		}
	}

	private readonly Rendering.NativeForestCoat _forestCoat = new();
	private readonly LavaSoundGrid _lavaSoundGrid = new();

	public override void PostDrawTiles()
	{
		_preparedSerial = ulong.MaxValue;
		HasPostFxLiquid = HasPostFxGlow = HasPostFxRestingLava = false;
		_visibleSkins.Clear();
		VisibleGasChunks.Clear();
		_gasOwnersCaptured = false;
		bool collectLava = NativeAudioSystem.WantsLavaSound;
		_lavaSoundGrid.Begin(collectLava ? ParticleContactGrid.LocalBounds : default);
		CellWorld world = MatterSystem.World;
		CellWorld visibleWorld = world ?? ClientMatter.World;
		bool collectSurfaces = Main.netMode == NetmodeID.MultiplayerClient && MaterialSurfaceParticles.Begin(visibleWorld);
		if (world == null && NetworkSession.Replica == null) {
			EntitySystem.FlushFrontParticles();
			return;
		}
		Watch.Restart();
		_frame++;
		int uploads = 0;
		bool maskEnabled = ScenePostEffects.PreparesLiquid || ScenePostEffects.CapturesForegroundCoverage || ScenePostEffects.CapturesLiquidCoverage;
		bool hasAlbedo = false;
		Rectangle view = VisibleChunks();
		Span<ulong> rightGas = stackalloc ulong[CellChunk.Size];
		for (int cy = view.Top; cy < view.Bottom; cy++) {
			View next = View.Get(view.Left, cy);
			for (int cx = view.Left; cx < view.Right; cx++) {
				View c = next;
				next = View.Get(cx + 1, cy);
				ulong rightHash = GasEdge(next, rightGas);
				if ((!c.IsValid || c.Empty) && rightHash == 0 && !Textures.ContainsKey(new((ushort)cx, (ushort)cy)))
					continue;
				if (!c.IsValid)
					c = new View(cx, cy, null, null, 0, 0, isValid: true);
				if (!Textures.TryGetValue(c.Key, out ChunkTex t))
					Textures[c.Key] = t = new ChunkTex();
				if (c.Dirty || t.Source != c.Source || t.Lit == null || t.LiquidHash != c.LiquidHash ||
					t.AppearanceHash != c.AppearanceHash || t.RightGasHash != rightHash || t.MaskEnabled != maskEnabled || t.AgingFire && t.FireFrame != c.Frame ||
					t.PendingFragmentPaint && _frame % 8 == 0 || collectLava && !t.LavaRowsCurrent) {
					c.Clean(); t.Source = c.Source; t.LiquidHash = c.LiquidHash;
					t.AppearanceHash = c.AppearanceHash;
					t.RightGasHash = rightHash;
					Upload(c, t, maskEnabled, rightGas, collectLava);
					uploads++;
				}
				if (collectLava && t.HasLava)
					_lavaSoundGrid.AddChunk(c.CX, c.CY, t.LavaRows);
				if (collectSurfaces) MaterialSurfaceParticles.Collect(c.CX, c.CY, t.SurfaceCandidates);
				t.LastDrawn = _frame;
				HasPostFxLiquid |= t.HasLiquid;
				HasPostFxGlow |= t.HasEmission;
				HasPostFxRestingLava |= t.HasRestingLavaEmission;
				hasAlbedo |= t.HasAlbedo;
				if (t.HasGas)
					VisibleGasChunks.Add((c.Key, t));
				if (t.AnySkin)
					_visibleSkins.Add((c, t));
			}
		}
		if (collectLava)
			_lavaSoundGrid.Finish();
		if (collectSurfaces) MaterialSurfaceParticles.Emit(visibleWorld);
		PrepareWaterSeams(view);
		hasAlbedo |= VisibleSeams.Count > 0;
		HasPostFxLiquid |= maskEnabled && VisibleSeams.Count > 0;
		HasPostFxGlow |= _hasSeamEmission;
		HasPostFxRestingLava |= _hasSeamRestingLava;
		hasAlbedo |= _forestCoat.Prepare(view);
		_preparedSerial = Rendering.ScenePostEffects.DrawSerial;
		var material = hasAlbedo ? Rendering.ScenePostEffects.BeginMaterial() : null;
		_gasOwnersCaptured = material != null && Rendering.ScenePostEffects.CapturesGasOwners;
		try { DrawPreparedChunks(view, unlit: material != null); }
		finally { material?.EndMaterial(); }
		DrawSkins();
		DrawParticles(rearPass: false);
		if ((world ?? ClientMatter.World) is { } shown) {
			FungalSurfaceParticles.Emit(shown);
			DrawElectricity(shown);
		}
		EntitySystem.FlushFrontParticles();
		// textures of chunks that went away or out of view for a while
		if (_frame % 120 == 0) {
			List<ChunkKey> stale = null;
			foreach (var (c, t) in Textures)
				if (_frame - t.LastDrawn > 600 || t.RightGasHash == 0 && View.Get(c.X, c.Y) is not { IsValid: true, Empty: false })
					(stale ??= new()).Add(c);
			if (stale != null) {
				foreach (ChunkKey c in stale) {
					LiquidHashCache.Remove(c);
					if (Textures[c].AnySkin)
						_skinChunks--;
					Textures[c].Lit?.Dispose();
					Textures[c].Glow?.Dispose();
					Textures[c].Albedo?.Dispose();
					Textures[c].Emission?.Dispose();
					Textures[c].RestingLavaEmission?.Dispose();
					Textures[c].LiquidMask?.Dispose();
					Textures[c].GasSource?.Dispose(); Textures[c].GasMask?.Dispose();
					Textures.Remove(c);
				}
			}
			stale?.Clear();
			foreach (var (key, fringe) in Fringes)
				if (_frame - fringe.LastDrawn > 120)
					(stale ??= new()).Add(key);
			if (stale != null) {
				foreach (ChunkKey key in stale) {
					ChunkFringe fringe = Fringes[key];
					fringe.Lit?.Dispose();
					fringe.Glow?.Dispose();
					Fringes.Remove(key);
				}
			}
		}
		LastUploads = uploads;
		LastDrawUpdate = Main.GameUpdateCount;
		LastDrawMs = Watch.Elapsed.TotalMilliseconds;
	}

	private static Rectangle VisibleChunks()
	{
		const float size = CellChunk.WorldSize;
		int left = (int)(Main.screenPosition.X / size) - 1, top = (int)(Main.screenPosition.Y / size) - 1;
		int right = (int)((Main.screenPosition.X + Main.screenWidth) / size) + 2;
		int bottom = (int)((Main.screenPosition.Y + Main.screenHeight) / size) + 2;
		return new Rectangle(left, top, right - left, bottom - top);
	}

	internal void DrawPreparedChunks(bool unlit)
	{
		if (_preparedSerial == Rendering.ScenePostEffects.DrawSerial)
			DrawPreparedChunks(VisibleChunks(), unlit);
	}

	private void DrawPreparedChunks(Rectangle view, bool unlit)
	{
		_lastDrawUnlit = unlit;
		_forestCoat.Draw(unlit);
		bool antialias = PixelAntialiasing && _pixelArt != null;
		TileBatch batch = Main.tileBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, antialias ? SamplerState.LinearClamp : SamplerState.PointClamp,
			DepthStencilState.None, Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
		try {
			// TileBatch initializes SpriteBatch with an empty queue. Its custom effect parameter does not apply a pass.
			if (antialias)
				_pixelArt.CurrentTechnique.Passes[0].Apply();
			for (int cy = Math.Max(view.Top, 0); cy < view.Bottom; cy++)
				for (int cx = Math.Max(view.Left, 0); cx < view.Right; cx++)
					DrawChunk(batch, cx, cy, antialias, unlit);
		}
		finally {
			Array.Clear(_litNeighbors);
			Array.Clear(_glowNeighbors);
			batch.End();
		}
		DrawWaterSeams(unlit);
	}

	private static void AddLavaPixel(ChunkTex texture, int index)
	{
		texture.HasLava = true;
		texture.LavaRows ??= new ulong[CellChunk.Size];
		texture.LavaRows[index >> CellChunk.Bits] |= 1UL << (index & CellChunk.Mask);
	}

	private static void Upload(View c, ChunkTex t, bool maskEnabled, ReadOnlySpan<ulong> rightGas, bool collectLava)
	{
		NoitaMaterials rules = MatterSystem.Rules;
		_pixels ??= new uint[CellChunk.Area];
		_gasPixels ??= new ulong[CellChunk.Area];
		_glowPixels ??= new uint[CellChunk.Area];
		_emissionPixels ??= new uint[CellChunk.Area];
		t.HasEmission = t.HasRestingLavaEmission = false;
		t.PendingFragmentPaint = false;
		t.AgingFire = false;
		t.FireFrame = c.Frame;
		t.HasLiquid = false;
		if (t.RealWater != null) Array.Clear(t.RealWater);
		if (t.RealLiquidSources != null) Array.Clear(t.RealLiquidSources);
		t.MaskEnabled = maskEnabled;
		if (maskEnabled) {
			_liquidPixels ??= new uint[CellChunk.Area];
			Array.Clear(_liquidPixels);
		}
		t.LavaRowsCurrent = collectLava;
		t.HasLava = false;
		if (collectLava && t.LavaRows != null)
			Array.Clear(t.LavaRows);
		Array.Clear(t.BlockLight);
		Array.Clear(t.Filled);
		Array.Clear(t.Skinned);
		if (t.AnySkin)
			_skinChunks--;
		t.AnySkin = false;
		t.Edges.Clear();
		t.Skins.Clear();
		t.SurfaceCandidates?.Clear();
		bool collectSurfaces = Main.netMode == NetmodeID.MultiplayerClient;
		CellWorld cells = MatterSystem.World ?? ClientMatter.World;
		bool glow = false, gas = false;
		Span<ulong> gasRows = stackalloc ulong[CellChunk.Size];
		gasRows.Clear();
		int wx0 = c.CX << CellChunk.Bits, wy0 = c.CY << CellChunk.Bits;
		NoitaMap.TexturePhase phase = NoitaMap.Phase;
		ReadOnlySpan<ushort> mat = c.Mat;
		ReadOnlySpan<uint> origin = mat.IsEmpty ? default : c.Origin;
		ReadOnlySpan<byte> flags = mat.IsEmpty ? default : c.Flags;
		ReadOnlySpan<uint> stain = c.Stain, made = c.Made;
		Array.Clear(_pixels);
		Array.Clear(_glowPixels);
		Array.Clear(_emissionPixels);
		for (int i = 0; i < mat.Length; i++) {
			ushort m = mat[i];
			if (m == 0) {
				int next = mat[i..].IndexOfAnyExcept((ushort)0);
				if (next < 0) break;
				i += next;
				m = mat[i];
			}
			if (collectSurfaces && rules.SurfaceEffects[m] != null && (i < CellChunk.Size || mat[i - CellChunk.Size] == 0))
				(t.SurfaceCandidates ??= new()).Add((i, m));
			var kind = rules.Table.Kind[m];
			if (StaticMatterBody.OwnerDrawn[m] || kind == CellKind.Gas && !GasPixelColors.CanDraw(c.GasMoves(i), rules.Table.Lifetime[m] > 0)) continue;
			int lx = i & CellChunk.Mask, ly = i >> CellChunk.Bits;
			int ox = origin.IsEmpty ? wx0 + lx : (int)(origin[i] & 0xFFFF), oy = origin.IsEmpty ? wy0 + ly : (int)(origin[i] >> 16);
			uint tint = stain.IsEmpty ? 0 : stain[i];
			uint skin = CellSkin.Is(tint) ? tint : 0, look = skin != 0 ? TileSkins.Fill(skin, ox, oy) : 0;
			if (CellSkin.Invisible(skin)) continue;
			if (collectLava && rules.LavaSoundMaterial[m])
				AddLavaPixel(t, i);
			uint col = look != 0 ? look : tint != 0 && skin == 0 ? tint : !made.IsEmpty && made[i] != 0 ? made[i] : CellColor(m, ox, oy, phase);
			var fragment = c.FragmentAt(i);
			if (fragment.IsPresent && tint == 0) {
				col = TileSkins.FragmentColour(fragment, col, out bool pending);
				t.PendingFragmentPaint |= pending;
			}
			bool fireCell = kind == CellKind.Fire;
			bool fieldFire = fireCell && c.FieldFireOffset(i) != 0;
			uint fireGlow = fireCell ? CellFirePalette.Glow(col) : 0;
			if (fireCell && FireCellVisual.Colors is { } colors) {
				int age = c.FireAge(i);
				(col, fireGlow) = colors.At(rules.FireColorIndex[m], age);
				// The native pass uses the fresh-cell stamp separately from the fire cell's jittered palette clock.
				if (fieldFire && age + 1 - c.FieldFireOffset(i) < 10 && CellWorldHash(wx0 + lx, wy0 + ly, unchecked((int)c.Frame)) % 6 != 0)
					(col, fireGlow) = (0xffffe5e3, 0x003f3938);
				t.AgingFire |= age < CellFireColors.LastAge;
			}
			bool skinGlows = look != 0 && TileSkins.Glows(skin);
			if (look != 0) {
				int wx = wx0 + lx, wy = wy0 + ly;
				byte open = (byte)((TileSkins.Filled(cells, wx - 1, wy) ? 0 : 1) | (TileSkins.Filled(cells, wx + 1, wy) ? 0 : 2) |
					(TileSkins.Filled(cells, wx, wy - 1) ? 0 : 4) | (TileSkins.Filled(cells, wx, wy + 1) ? 0 : 8));
				uint edge = TileSkins.Edge(skin);
				if (open != 0 && edge != 0)
					t.Edges.Add((lx, ly, open, edge, skinGlows));
				t.Skinned[CellChunk.BlockOf(lx, ly)] = true;
				t.AnySkin = true;
				t.Skins.Add((lx, ly, skin));
			}
			byte cellFlags = flags[i];
			bool burning = (cellFlags & CellChunk.Burning) != 0;
			if (burning && !fireCell)
				col = Blend(col, 0xFF2080FF, (int)(CellWorldHash(wx0 + lx, wy0 + ly, c.Heat[i]) & 0x7F) + 64);
			if ((cellFlags & CellChunk.SeaFlash) != 0)
				col = MaterialSea.Appearance(col, c.FlashAge(i));
			bool fire = burning || fireCell;
			bool glows = fire || rules.Glow[m] > 0 || skinGlows;
			bool liquid = look == 0 && WaterSeamCoverage.IsSeamLiquid(m, rules);
			if (liquid) {
				bool shimmer = m == LiquidLookOf(4);
				bool customColor = (tint != 0 && skin == 0) || (!made.IsEmpty && made[i] != 0) || fragment.IsPresent || burning || (cellFlags & CellChunk.SeaFlash) != 0;
				if (shimmer && !customColor)
					col = Blend(col, ShimmerTint[CellWorldHash(ox, oy, 7) % (uint)ShimmerTint.Length], 70) & 0x00FFFFFF | col & 0xFF000000;
				NoteRealLiquid(t, i, WaterSeamCoverage.SourceForCell(m, rules, hostLiquid: false, isShimmer: shimmer,
					burning: burning, useExplicitColor: customColor, explicitColor: col));
			}
			if (liquid && maskEnabled) {
				_liquidPixels[i] = Color.Red.PackedValue;
				t.HasLiquid = true;
			}
			// Crumbled block cells use their texture and still light the host tile. In the fire-cell branch the colour is
			// mixed into the transparent world surface with factor 128.
			_pixels[i] = look != 0 ? 0 : fieldFire ? GasPixelColors.Over(col, 0, 128) : col;
			if (look == 0 && kind == CellKind.Gas) {
				if (!gas) Array.Clear(_gasPixels);
				gas = true;
				_gasPixels[i] = fragment.IsPresent ? GasSource(c, i, phase)
					: GasPixelColors.Source(col, c.GasMoves(i), rules.Table.Lifetime[m] > 0);
				if (_gasPixels[i] != 0) gasRows[ly] |= 1UL << lx;
			}
			t.Filled[CellChunk.BlockOf(lx, ly)] = true;
			if (glows) {
				uint lightColor = liquid ? MatterPixelColors.Premultiply(col) : col;
				if (look == 0) {
					glow = true;
					if (!fieldFire) _glowPixels[i] = col;
					_emissionPixels[i] = fireCell ? fireGlow & 0x00FFFFFF : burning ? lightColor & 0x00FFFFFF : rules.EncodeGlow(m, col);
					t.HasEmission |= _emissionPixels[i] != 0;
				}
				uint hostColor = !fire && look == 0 && rules.GlowColor[m] != 0 ? rules.GlowColor[m] : lightColor;
				var cc = new Color { PackedValue = hostColor };
				int b = CellChunk.BlockOf(lx, ly);
				t.BlockLight[b] += cc.ToVector3() * (1.6f / WorldScale.TileArea);
			}
		}
		if (t.AnySkin)
			_skinChunks++;
		if (c.AppearanceHash != 0)
			CrystallizedAppearance.Fill(c.CX, c.CY, _pixels, t.Filled, ref t.PendingFragmentPaint);
		bool glowingLiquid = c.LiquidHash != 0 && AddLiquids(c, t, collectLava, collectSurfaces);
		if (gas || rightGas.IndexOfAnyExcept(0UL) >= 0) {
			if (!gas) Array.Clear(_gasPixels);
			ApplyGas(c, t, gasRows, rightGas);
		} else if (t.HasGas) ClearGasSources(t);
		(t.Lit ??= new()).SetCore(_pixels);
		// The host-lit fallback draws resting lava from its bright pass. The albedo layer needs each pixel just once.
		t.HasGlowingLiquidAlbedo = glowingLiquid;
		if (glowingLiquid) {
			for (int i = 0; i < CellChunk.Area; i++)
				if (_pixels[i] == 0)
					_pixels[i] = _glowPixels[i];
			(t.Albedo ??= new()).SetCore(_pixels);
		}
		glow |= glowingLiquid;
		t.HasAlbedo = glow || Array.IndexOf(t.Filled, true) >= 0;
		t.HasGlow = glow;
		if (glow)
			(t.Glow ??= new()).SetCore(_glowPixels);
		if (t.HasEmission) {
			t.Emission ??= new Texture2D(Main.graphics.GraphicsDevice, CellChunk.Size, CellChunk.Size);
			t.Emission.SetData(_emissionPixels);
		}
		if (t.HasRestingLavaEmission) {
			t.RestingLavaEmission ??= new Texture2D(Main.graphics.GraphicsDevice, CellChunk.Size, CellChunk.Size);
			t.RestingLavaEmission.SetData(_restingLavaPixels);
		}
		if (t.HasLiquid) {
			t.LiquidMask ??= new Texture2D(Main.graphics.GraphicsDevice, CellChunk.Size, CellChunk.Size);
			t.LiquidMask.SetData(_liquidPixels);
		}
	}

	private static ulong GasEdge(View c, Span<ulong> edge)
	{
		edge.Clear();
		if (!c.IsValid || c.Mat.IsEmpty) return 0;
		ulong hash = 0;
		for (int y = 0; y < CellChunk.Size; y++) {
			edge[y] = GasSource(c, y * CellChunk.Size, NoitaMap.Phase);
			if (edge[y] == 0) continue;
			hash = (hash ^ edge[y] ^ (uint)y) * 0x100000001b3UL + 1;
		}
		return hash;
	}

	private static ulong GasSource(View c, int i, NoitaMap.TexturePhase phase)
	{
		ushort m = c.Mat[i];
		if (m == 0 || MatterSystem.Rules.Table.Kind[m] != CellKind.Gas || StaticMatterBody.OwnerDrawn[m]) return 0;
		uint skin = c.SkinAt(i);
		if (CellSkin.Invisible(skin)) return 0;
		int x = (c.CX << CellChunk.Bits) + (i & CellChunk.Mask), y = (c.CY << CellChunk.Bits) + (i >> CellChunk.Bits);
		uint origin = c.Origin.IsEmpty ? (uint)x | (uint)y << 16 : c.Origin[i];
		int ox = (int)(origin & 0xffff), oy = (int)(origin >> 16);
		if (skin != 0 && TileSkins.Fill(skin, ox, oy) != 0) return 0;
		uint stain = c.Stain.IsEmpty ? 0 : c.Stain[i], made = c.Made.IsEmpty ? 0 : c.Made[i];
		uint color = stain != 0 && !CellSkin.Is(stain) ? stain : made != 0 ? made : CellColor(m, ox, oy, phase);
		if ((c.Flags[i] & CellChunk.Burning) != 0)
			color = Blend(color, 0xff2080ff, (int)(CellWorldHash(x, y, c.Heat[i]) & 0x7f) + 64);
		if ((c.Flags[i] & CellChunk.SeaFlash) != 0) color = MaterialSea.Appearance(color, c.FlashAge(i));
		return GasPixelColors.Source(color, c.GasMoves(i), MatterSystem.Rules.Table.Lifetime[m] > 0);
	}

	private static void ApplyGas(View c, ChunkTex t, ReadOnlySpan<ulong> rows, ReadOnlySpan<ulong> rightGas)
	{
		PrepareGasSources(c, t, rows, rightGas);
		for (int y = 0; y < CellChunk.Size; y++) {
			ulong affected = rows[y] | GasPixelColors.FromEast(rows[y], rightGas[y]);
			while (affected != 0) {
				int x = System.Numerics.BitOperations.TrailingZeroCount(affected), i = y * CellChunk.Size + x;
				affected &= affected - 1;
				ulong own = _gasPixels[i], east = x == CellChunk.Mask ? rightGas[y] : _gasPixels[i + 1];
				uint raw = own != 0 ? GasPixelColors.Over(own, 0) : _pixels[i];
				_pixels[i] = GasPixelColors.Over(east, raw);
				t.Filled[CellChunk.BlockOf(x, y)] = true;
			}
		}
	}

	/// <summary>
	/// Terraria's resting liquid uses full rows and a fractional surface row. Lava goes in the unlit layer so its
	/// fractional edge blends once. Terraria already lights the lava tile. True when something glows.
	/// </summary>
	private static bool AddLiquids(View c, ChunkTex t, bool collectLava, bool collectSurfaces)
	{
		NoitaMaterials rules = MatterSystem.Rules;
		bool glow = false;
		int wx0 = c.CX << CellChunk.Bits, wy0 = c.CY << CellChunk.Bits;
		int tx0 = c.CX * CellChunk.TilesPerSide, ty0 = c.CY * CellChunk.TilesPerSide;
		NoitaMap.TexturePhase phase = NoitaMap.Phase;
		ReadOnlySpan<ushort> mat = c.Mat;
		const int side = WorldScale.NoitaPixelsPerTile;
		for (int b = 0; b < CellChunk.TileCount; b++) {
			int bx = b & CellChunk.TileSideMask, by = b >> CellChunk.TileSideBits, tx = tx0 + bx, ty = ty0 + by;
			if (!WorldGen.InWorld(tx, ty))
				continue;
			byte kind = LiquidShown(tx, ty, out byte amount);
			ushort m = kind == 0 ? (ushort)0 : LiquidLookOf(kind);
			if (m == 0)
				continue;
			var (full, edge, coverage) = HostLiquid.Surface(TileSolids.SolidMask(tx, ty, out _), amount);
			ulong liquidPixels = full | edge;
			ulong filled = liquidPixels;
			bool surfaceEffect = collectSurfaces && rules.SurfaceEffects[m] != null;
			bool glows = rules.Glow[m] > 0, shimmer = m == LiquidLookOf(4);
			bool lava = collectLava && rules.LavaSoundMaterial[m];
			var hostSource = WaterSeamCoverage.SourceForCell(m, rules, hostLiquid: true,
				isLavaHost: kind == LiquidID.Lava + 1, isShimmer: shimmer);
			while (filled != 0) {
				int bit = System.Numerics.BitOperations.TrailingZeroCount(filled);
				filled &= filled - 1;
				int i = (by * side + (bit >> WorldScale.TileBits)) << CellChunk.Bits | bx * side + (bit & WorldScale.TileMask);
				if (!mat.IsEmpty && mat[i] != 0)
					continue;
				if (kind > 0)
					NoteRealLiquid(t, i, hostSource, (edge & (1UL << bit)) != 0
						? (byte)Math.Ceiling(coverage * WorldScale.WorldPixelsPerNoitaPixel) : (byte)0);
				if (surfaceEffect && (bit < side || (liquidPixels >> (bit - side) & 1) == 0))
					(t.SurfaceCandidates ??= new()).Add((i, m));
				if (lava)
					AddLavaPixel(t, i);
				int wx = wx0 + (i & CellChunk.Mask), wy = wy0 + (i >> CellChunk.Bits);
				uint col = CellColor(m, wx, wy, phase);
				if (shimmer)
					col = Blend(col, ShimmerTint[CellWorldHash(wx, wy, 7) % (uint)ShimmerTint.Length], 70) & 0x00FFFFFF | col & 0xFF000000;
				uint cellColor = col;
				bool surface = (edge & (1UL << bit)) != 0;
				if (surface)
					col = col & 0x00FFFFFF | (uint)((col >> 24) * coverage) << 24;
				if (t.MaskEnabled) {
					byte wetness = surface ? (Color.White * coverage).R : (byte)255;
					// Blue 255 identifies non-emissive host liquid in the scene mask and is outside the gas code range.
					_liquidPixels[i] = new Color(wetness, (byte)0, glows ? (byte)0 : (byte)255, (byte)255).PackedValue;
					t.HasLiquid = true;
				}
				if (glows) {
					glow = true;
					_glowPixels[i] = col;
					uint emission = rules.EncodeGlow(m, cellColor);
					if (surface)
						emission = ((new Color { PackedValue = emission }) * coverage).PackedValue;
					if (kind == LiquidID.Lava + 1) {
						// Preserve the native material source and its immediate coverage separately from other light.
						if (!t.HasRestingLavaEmission) {
							_restingLavaPixels ??= new uint[CellChunk.Area];
							Array.Clear(_restingLavaPixels);
							t.HasRestingLavaEmission = true;
						}
						_restingLavaPixels[i] = emission | (col & 0xFF000000);
					}
					else {
						_emissionPixels[i] = emission;
						t.HasEmission |= emission != 0;
					}
				}
				else {
					_pixels[i] = col;
					t.Filled[b] = true;
				}
			}
		}
		return glow;
	}

	/// <summary>Submit the visible chunk masks or emission using absolute world positions.</summary>
	internal static void DrawPostFxLayer(SpriteBatch batch, bool liquid, Color tint)
	{
		foreach (var (key, t) in Textures) {
			if (t.LastDrawn != _frame || (liquid ? !t.HasLiquid : !t.HasEmission))
				continue;
			var area = new Rectangle(key.X * CellChunk.WorldSize, key.Y * CellChunk.WorldSize, CellChunk.WorldSize, CellChunk.WorldSize);
			batch.Draw(liquid ? t.LiquidMask : t.Emission, area, tint);
		}
		if (liquid) DrawWaterSeamMask(batch, tint);
		else DrawWaterSeamEmission(batch, tint);
	}

	internal static void DrawRestingLavaGlow(SpriteBatch batch)
	{
		foreach (var (key, t) in Textures) {
			if (t.LastDrawn != _frame || !t.HasRestingLavaEmission)
				continue;
			var area = new Rectangle(key.X * CellChunk.WorldSize, key.Y * CellChunk.WorldSize, CellChunk.WorldSize, CellChunk.WorldSize);
			batch.Draw(t.RestingLavaEmission, area, Color.White);
		}
		DrawWaterSeamRestingLavaGlow(batch);
	}

	/// <summary>
	/// A cell of <paramref name="m"/>'s colour (packed RGBA): its Noita texture sampled where it was made (at that point's
	/// place on Noita's map, as the ground there, <see cref="NoitaMap.TexturePhase"/>), or its plain colour. Texture alpha
	/// remains the material's coverage; stains retain it and the upload path handles premultiplication.
	/// </summary>
	public static uint CellColor(ushort m, int originX, int originY) => CellColor(m, originX, originY, NoitaMap.Phase);

	private static uint CellColor(ushort m, int originX, int originY, NoitaMap.TexturePhase phase)
	{
		if (MaterialImage(m) is not { Width: > 0 } img)
			return MatterSystem.Rules.Table.Color[m];
		var (x, y) = phase.Point(originX, originY);
		return img.GetPixel(Wrap(x, img.Width), Wrap(y, img.Height));
	}

	/// <summary>The colour last drawn at cell (x, y) before light (tests): null when its chunk has no texture.</summary>
	public static uint? DrawnColor(int x, int y)
	{
		if (!Textures.TryGetValue(new((ushort)(x >> CellChunk.Bits), (ushort)(y >> CellChunk.Bits)), out ChunkTex t))
			return null;
		MatterChunkPixels layer = AlbedoOf(t, _lastDrawUnlit);
		if (layer?.Texture == null)
			return null;
		var pixel = new Rectangle((x & CellChunk.Mask) + 1, (y & CellChunk.Mask) + 1, 1, 1);
		uint color = layer.ReadVisiblePixel(pixel);
		return color == 0 && !_lastDrawUnlit && t.HasGlow ? t.Glow.ReadVisiblePixel(pixel) : color;
	}

	/// <summary>Reads one uploaded emission pixel before the bloom gain. Used by the rendering fixture.</summary>
	internal static uint? DrawnEmission(int x, int y)
	{
		if (!Textures.TryGetValue(new((ushort)(x >> CellChunk.Bits), (ushort)(y >> CellChunk.Bits)), out ChunkTex t) || t.LastDrawn != _frame)
			return null;
		if (!t.HasEmission)
			return 0;
		var one = new uint[1];
		t.Emission.GetData(0, new Rectangle(x & CellChunk.Mask, y & CellChunk.Mask, 1, 1), one, 0, 1);
		return one[0];
	}

	/// <summary>Colours mixed into shimmer cell by cell (Terraria's shimmer glitters pink, violet and blue).</summary>
	private static readonly uint[] ShimmerTint = { 0xFFE6A0FF, 0xFFFFC8B4, 0xFFFFE6A0 };

	internal static uint FlightWeatherColor(ushort material, ushort sample, uint fallback)
	{
		if (sample == 0 || MaterialImage(material) is not { Width: > 0, Height: > 0 } image)
			return fallback;
		var (x, y) = SnowParticle.Texel(sample);
		return image.GetPixel(x % image.Width, y % image.Height);
	}

	internal static bool HasFlightGlow {
		get {
			if (MatterSystem.World is { } world) return world.Particles.CountInPool(GridParticleAppearance.Glow) != 0;
			foreach (var pixel in MatterFlightReplica.Shown) if (pixel.Raster.Halo != 0) return true;
			return false;
		}
	}

	internal static void DrawFlightGlow(SpriteBatch batch, Rectangle view)
	{
		if (!HasFlightGlow || Particles.FireGlowTexture is not { } glow || MatterSystem.Rules is not { } rules) return;
		var world = MatterSystem.World;
		var local = world != null ? world.Particles.LiveSpan : default;
		var remote = world == null ? MatterFlightReplica.Shown : null;
		int count = world != null ? local.Length : remote.Count;
		if (count == 0) return;
		if (TemporalGlow.ActiveParticleGlow is { } tg && !glow.IsDisposed) {
			int cap = world != null ? Math.Min(count, world.Particles.CountInPool(GridParticleAppearance.Glow)) : count;
			if (cap <= 0) return;
			var verts = tg.ReserveHaloQuads(glow, cap, out int startQuad);
			ref VertexPositionColorTexture baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
			int written = 0;
			int rulesCount = rules.Table.Count;
			if (world != null) {
				for (int i = 0; i < count; i++) {
					ref readonly CellParticles.P lp = ref local[i];
					if (!GridParticleGlow.HasHalo(lp.Appearance) || lp.Material >= rulesCount) continue;
					if (GridParticleGlow.HaloOpacity(lp.Alpha, lp.Life, lp.Appearance == GridParticleAppearance.Ultrabright, lp.DrawLong) == 0) continue;
					var p = MatterFlightPixel.From(lp);
					if (written >= cap) {
						tg.CommitHaloQuads(written);
						cap = count - i;
						verts = tg.ReserveHaloQuads(glow, cap, out startQuad);
						baseRef = ref MemoryMarshal.GetArrayDataReference(verts);
						written = 0;
					}
					Color color = new() { PackedValue = FlightColour(p, rules), A = p.Raster.Halo };
					var at = p.DrawOnGrid ? new Vector2(ParticleRaster.GridAnchor(p.X), ParticleRaster.GridAnchor(p.Y)) : new Vector2(p.X, p.Y);
					if (Particles.WriteGridHaloQuad(ref baseRef, (startQuad + written) * 4, view, at * NoitaScale.Px, new Vector2(p.DeltaX, p.DeltaY), p.DrawLong, color)) {
						written++;
						FlightHalo?.Invoke(p);
					}
				}
			}
			else {
				for (int i = 0; i < count; i++) {
					var p = remote[i];
					if (p.Raster.Halo == 0 || p.Material >= rulesCount) continue;
					if (!Main.sectionManager.TileLoaded((int)p.X / WorldScale.NoitaPixelsPerTile, (int)p.Y / WorldScale.NoitaPixelsPerTile)) continue;
					Color color = new() { PackedValue = FlightColour(p, rules), A = p.Raster.Halo };
					var at = p.DrawOnGrid ? new Vector2(ParticleRaster.GridAnchor(p.X), ParticleRaster.GridAnchor(p.Y)) : new Vector2(p.X, p.Y);
					if (Particles.WriteGridHaloQuad(ref baseRef, (startQuad + written) * 4, view, at * NoitaScale.Px, new Vector2(p.DeltaX, p.DeltaY), p.DrawLong, color)) {
						written++;
						FlightHalo?.Invoke(p);
					}
				}
			}
			tg.CommitHaloQuads(written);
			return;
		}
		for (int i = 0; i < count; i++) {
			if (world != null) {
				ref readonly CellParticles.P lp = ref local[i];
				if (!GridParticleGlow.HasHalo(lp.Appearance) || lp.Material >= rules.Table.Count) continue;
				if (GridParticleGlow.HaloOpacity(lp.Alpha, lp.Life, lp.Appearance == GridParticleAppearance.Ultrabright, lp.DrawLong) == 0) continue;
				var p = MatterFlightPixel.From(lp);
				Color color = new() { PackedValue = FlightColour(p, rules), A = p.Raster.Halo };
				var at = p.DrawOnGrid ? new Vector2(ParticleRaster.GridAnchor(p.X), ParticleRaster.GridAnchor(p.Y)) : new Vector2(p.X, p.Y);
				if (Particles.DrawGridHalo(batch, glow, view, at * NoitaScale.Px, new Vector2(p.DeltaX, p.DeltaY), p.DrawLong, color))
					FlightHalo?.Invoke(p);
			}
			else {
				var p = remote[i];
				if (p.Raster.Halo == 0 || p.Material >= rules.Table.Count) continue;
				if (!Main.sectionManager.TileLoaded((int)p.X / WorldScale.NoitaPixelsPerTile, (int)p.Y / WorldScale.NoitaPixelsPerTile)) continue;
				Color color = new() { PackedValue = FlightColour(p, rules), A = p.Raster.Halo };
				var at = p.DrawOnGrid ? new Vector2(ParticleRaster.GridAnchor(p.X), ParticleRaster.GridAnchor(p.Y)) : new Vector2(p.X, p.Y);
				if (Particles.DrawGridHalo(batch, glow, view, at * NoitaScale.Px, new Vector2(p.DeltaX, p.DeltaY), p.DrawLong, color))
					FlightHalo?.Invoke(p);
			}
		}
	}

	private static uint FlightColour(in MatterFlightPixel p, NoitaMaterials rules)
	{
		uint rgba = p.BirthColour != 0 ? p.BirthColour : FlightWeatherColor(p.Material, p.WeatherTexel, rules.Table.Color[p.Material]);
		return p.Fragment.IsPresent ? TileSkins.FragmentColour(p.Fragment, rgba, out _) : rgba;
	}

	private static uint FlightWeatherColorFrom(PngImage[] textures, ushort material, ushort sample, uint fallback)
	{
		if (sample == 0 || textures == null || material >= textures.Length || textures[material] is not { Width: > 0, Height: > 0 } image)
			return fallback;
		var (x, y) = SnowParticle.Texel(sample);
		return image.GetPixel(x % image.Width, y % image.Height);
	}

	private const int DrawParticlesParallelThreshold = 4096;
	private const int DrawParticlesParallelChunk = 2048;
	private static List<SpriteParticleCoverage.MatterParticleSubmission>[] _drawParticleChunks = Array.Empty<List<SpriteParticleCoverage.MatterParticleSubmission>>();
	private static byte[] _drawParticleBlendMasks = Array.Empty<byte>();
	private static bool[] _drawParticleHasFragments = Array.Empty<bool>();

	private static void EnsureParticleDrawScratch(int chunks)
	{
		if (_drawParticleChunks.Length < chunks) {
			int old = _drawParticleChunks.Length;
			Array.Resize(ref _drawParticleChunks, chunks);
			Array.Resize(ref _drawParticleBlendMasks, chunks);
			Array.Resize(ref _drawParticleHasFragments, chunks);
			for (int i = old; i < chunks; i++)
				_drawParticleChunks[i] = new List<SpriteParticleCoverage.MatterParticleSubmission>(256);
		}
	}

	private static void ClearParticleDrawScratch()
	{
		_drawParticleChunks = Array.Empty<List<SpriteParticleCoverage.MatterParticleSubmission>>();
		_drawParticleBlendMasks = Array.Empty<byte>();
		_drawParticleHasFragments = Array.Empty<bool>();
	}

	internal static Action<MatterFlightPixel, Vector2, Vector2, float, Color> FlightQuad { get; set; }
	internal static Action<MatterFlightPixel> FlightHalo { get; set; }

	/// <summary>Airborne cells enter the same scene layer as their original grid particle vector.</summary>
	internal static void DrawParticles(bool rearPass)
	{
		var particles = MatterSystem.World?.Particles;
		bool isLocal = particles != null;
		var remote = isLocal ? null : MatterFlightReplica.Shown;
		int count = isLocal ? particles.Count : remote.Count;
		if (count == 0)
			return;
		bool hasRear = EntitySystem.HasGridRearStage;
		if (isLocal) {
			int rearLive = particles.LiveCountInPool(GridParticleAppearance.Rear);
			if (rearPass && (!hasRear || rearLive == 0))
				return;
			if (!rearPass && hasRear && rearLive == count)
				return;
		}
		else if (rearPass && !hasRear) {
			return;
		}
		NoitaMaterials rules = isLocal ? MatterSystem.Rules : ClientMatter.World?.Rules;
		if (rules == null)
			return;
		const float scale = WorldScale.WorldPixelsPerNoitaPixel;
		float screenX = Main.screenPosition.X, screenY = Main.screenPosition.Y;
		float x0 = screenX / scale - 2, y0 = screenY / scale - 2;
		float x1 = x0 + Main.screenWidth / scale + 4, y1 = y0 + Main.screenHeight / scale + 4;
		var shader = EntitySystem.SharedSpritePixelFilter;
		var coverage = rearPass ? ScenePostEffects.BeginGridRearAlbedo(shader) : ScenePostEffects.BeginForegroundAlbedo(shader);

		if (isLocal && coverage != null && FlightQuad == null) {
			if (count >= DrawParticlesParallelThreshold)
				CollectLocalParticlesParallel(particles, rules, count, rearPass, hasRear, x0, y0, x1, y1, screenX, screenY, coverage);
			else
				CollectLocalParticlesSerial(particles.LiveSpan, rules, rearPass, hasRear, x0, y0, x1, y1, screenX, screenY, coverage);
			return;
		}

		Texture2D pixel = Terraria.GameContent.TextureAssets.MagicPixel.Value;
		var source = new Rectangle(0, 0, 1, 1);
		var localSpan = isLocal ? particles.LiveSpan : default;
		uint[] colors = rules.Table.Color;
		CellKind[] kinds = rules.Table.Kind;
		ushort[] glow = rules.Glow;
		int rulesCount = rules.Table.Count;
		var flightQuad = FlightQuad;
		SpriteBatch batch = Main.spriteBatch;
		bool began = false;
		try {
			for (int i = 0; i < count; i++) {
				if (isLocal && (localSpan[i].Appearance == GridParticleAppearance.Rear && hasRear) != rearPass)
					continue;
				MatterFlightPixel p = isLocal ? MatterFlightPixel.From(localSpan[i]) : remote[i];
				if (!isLocal && (p.DrawRear && hasRear) != rearPass) continue;
				float width = p.Raster.Wide ? 2f : 1f;
				float margin = p.DrawLong ? ParticleRaster.MaxLength * width : width;
				if (p.X < x0 - margin || p.X > x1 + margin || p.Y < y0 - margin || p.Y > y1 + margin)
					continue;
				if (!isLocal && !Main.sectionManager.TileLoaded((int)p.X / WorldScale.NoitaPixelsPerTile, (int)p.Y / WorldScale.NoitaPixelsPerTile))
					continue;
				ushort m = p.Material;
				if (m >= rulesCount) continue;
				Color raw = new() { PackedValue = FlightColour(p, rules) };
				if (p.Raster.Alpha is { } alpha) raw.A = alpha;
				if (raw.A == 0) continue;
				Vector2 anchor = new(p.X, p.Y);
				if (p.DrawOnGrid)
					anchor = p.DrawLong ? new(ParticleRaster.GridAnchor(p.X), ParticleRaster.GridAnchor(p.Y)) :
						new(ParticleRaster.PointAnchor(p.X), ParticleRaster.PointAnchor(p.Y));
				var (length, angle) = p.DrawLong ? ParticleRaster.Long(p.DeltaX, p.DeltaY) : (1f, 0f);
				Vector2 size = new(length * width * scale, scale);
				Vector2 position = (anchor - new Vector2(width, 1f)) * scale - Main.screenPosition;
				flightQuad?.Invoke(p, position, size, angle, raw);
				bool lit = p.Fragment.IsPresent || kinds[m] != CellKind.Fire && glow[m] <= 0;
				if (coverage != null) {
					bool luminous = !p.Fragment.IsPresent && glow[m] > 0;
					Color tint = luminous ? raw : raw.A == 255 ? raw : Color.FromNonPremultiplied(raw.R, raw.G, raw.B, raw.A);
					float cos = 1f, sin = 0f;
					if (angle != 0f)
						(sin, cos) = MathF.SinCos(angle);
					byte flags = (byte)((luminous ? SpriteParticleCoverage.MatterParticleSubmission.FlagAdditive : 0) |
						(lit ? SpriteParticleCoverage.MatterParticleSubmission.FlagLit : 0));
					coverage.AddMatterParticle(rearPass, new SpriteParticleCoverage.MatterParticleSubmission {
						X = position.X, Y = position.Y, ScaleX = size.X, Cos = cos, Sin = sin, Tint = tint, Flags = flags
					});
				}
				else {
					Color tint = raw.A == 255 ? raw : Color.FromNonPremultiplied(raw.R, raw.G, raw.B, raw.A);
					if (!began) {
						batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None,
							Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
						began = true;
					}
					batch.Draw(pixel, position, source, ScreenTarget.Light(tint, new Vector2(p.X, p.Y) * scale, lit),
						angle, Vector2.Zero, size, SpriteEffects.None, 0f);
				}
			}
		}
		finally {
			if (began) batch.End();
		}
	}

	private static void CollectLocalParticlesSerial(ReadOnlySpan<CellParticles.P> local, NoitaMaterials rules,
		bool rearPass, bool hasRear, float x0, float y0, float x1, float y1, float screenX, float screenY,
		SpriteParticleCoverage coverage)
	{
		const float scale = WorldScale.WorldPixelsPerNoitaPixel;
		uint[] colors = rules.Table.Color;
		CellKind[] kinds = rules.Table.Kind;
		ushort[] glow = rules.Glow;
		PngImage[] textures = rules.Textures;
		int rulesCount = rules.Table.Count;
		for (int i = 0; i < local.Length; i++) {
			ref readonly CellParticles.P lp = ref local[i];
			if ((lp.Appearance == GridParticleAppearance.Rear && hasRear) != rearPass)
				continue;
			float width = lp.Wide ? 2f : 1f;
			float margin = lp.DrawLong ? ParticleRaster.MaxLength * width : width;
			if (lp.X < x0 - margin || lp.X > x1 + margin || lp.Y < y0 - margin || lp.Y > y1 + margin)
				continue;
			ushort m = lp.Material;
			if (m >= rulesCount) continue;
			bool halfAlpha = lp.Wide && !lp.DrawLong;
			bool hasAlphaOverride = lp.OverrideAlpha || halfAlpha;
			byte alphaOverride = 0;
			if (hasAlphaOverride) {
				alphaOverride = GridParticleGlow.SharpOpacity(halfAlpha ? lp.Alpha * .5f : lp.Alpha);
				if (alphaOverride == 0) continue;
			}
			uint rgba = lp.BirthColour != 0 ? lp.BirthColour
				: lp.WeatherTexel != 0 ? FlightWeatherColorFrom(textures, m, lp.WeatherTexel, colors[m])
				: colors[m];
			bool hasFragment = lp.Fragment.IsPresent;
			if (hasFragment)
				rgba = TileSkins.FragmentColour(lp.Fragment, rgba, out _);
			Color raw = new() { PackedValue = rgba };
			if (hasAlphaOverride) raw.A = alphaOverride;
			if (raw.A == 0) continue;

			float ax = lp.X, ay = lp.Y;
			if (lp.DrawOnGrid) {
				if (lp.DrawLong) {
					ax = ParticleRaster.GridAnchor(ax);
					ay = ParticleRaster.GridAnchor(ay);
				}
				else {
					ax = ParticleRaster.PointAnchor(ax);
					ay = ParticleRaster.PointAnchor(ay);
				}
			}
			float length = 1f, cos = 1f, sin = 0f;
			if (lp.DrawLong) {
				float dx = lp.X - lp.PreviousX, dy = lp.Y - lp.PreviousY;
				float stepSq = dx * dx + dy * dy;
				if (stepSq > 0f) {
					float velSq = lp.VX * lp.VX + lp.VY * lp.VY;
					if (velSq > 0f) {
						float dist = MathF.Sqrt(velSq);
						length = dist + 1f;
						if (length > ParticleRaster.MaxLength) length = ParticleRaster.MaxLength;
						float invStep = 1f / MathF.Sqrt(stepSq);
						cos = dx * invStep;
						sin = dy * invStep;
					}
				}
			}
			bool luminous = !hasFragment && glow[m] > 0;
			bool lit = hasFragment || kinds[m] != CellKind.Fire && glow[m] <= 0;
			Color tint = luminous ? raw : raw.A == 255 ? raw : Color.FromNonPremultiplied(raw.R, raw.G, raw.B, raw.A);
			byte flags = (byte)((luminous ? SpriteParticleCoverage.MatterParticleSubmission.FlagAdditive : 0) |
				(lit ? SpriteParticleCoverage.MatterParticleSubmission.FlagLit : 0));
			coverage.AddMatterParticle(rearPass, new SpriteParticleCoverage.MatterParticleSubmission {
				X = (ax - width) * scale - screenX,
				Y = (ay - 1f) * scale - screenY,
				ScaleX = length * width * scale,
				Cos = cos,
				Sin = sin,
				Tint = tint,
				Flags = flags
			});
		}
	}

	private static void CollectLocalParticlesParallel(CellParticles particles, NoitaMaterials rules, int count,
		bool rearPass, bool hasRear, float x0, float y0, float x1, float y1, float screenX, float screenY,
		SpriteParticleCoverage coverage)
	{
		const float scale = WorldScale.WorldPixelsPerNoitaPixel;
		int chunks = (count + DrawParticlesParallelChunk - 1) / DrawParticlesParallelChunk;
		EnsureParticleDrawScratch(chunks);
		uint[] colors = rules.Table.Color;
		CellKind[] kinds = rules.Table.Kind;
		ushort[] glow = rules.Glow;
		PngImage[] textures = rules.Textures;
		int rulesCount = rules.Table.Count;
		var chunkBufs = _drawParticleChunks;
		var blendMasks = _drawParticleBlendMasks;
		var hasFragments = _drawParticleHasFragments;

		Parallel.For(0, chunks, Core.ParallelismPolicy.ForClient(), chunkIdx => {
			int start = chunkIdx * DrawParticlesParallelChunk;
			int end = Math.Min(start + DrawParticlesParallelChunk, count);
			ReadOnlySpan<CellParticles.P> local = particles.LiveSpan;
			var buf = chunkBufs[chunkIdx];
			buf.Clear();
			byte localBlend = 0;
			bool localFragments = false;

			for (int i = start; i < end; i++) {
				ref readonly CellParticles.P lp = ref local[i];
				if ((lp.Appearance == GridParticleAppearance.Rear && hasRear) != rearPass)
					continue;
				float width = lp.Wide ? 2f : 1f;
				float margin = lp.DrawLong ? ParticleRaster.MaxLength * width : width;
				if (lp.X < x0 - margin || lp.X > x1 + margin || lp.Y < y0 - margin || lp.Y > y1 + margin)
					continue;
				ushort m = lp.Material;
				if (m >= rulesCount) continue;
				bool halfAlpha = lp.Wide && !lp.DrawLong;
				bool hasAlphaOverride = lp.OverrideAlpha || halfAlpha;
				byte alphaOverride = 0;
				if (hasAlphaOverride) {
					alphaOverride = GridParticleGlow.SharpOpacity(halfAlpha ? lp.Alpha * .5f : lp.Alpha);
					if (alphaOverride == 0) continue;
				}
				bool hasFragment = lp.Fragment.IsPresent;
				Color raw = default;
				if (!hasFragment) {
					uint rgba = lp.BirthColour != 0 ? lp.BirthColour
						: lp.WeatherTexel != 0 ? FlightWeatherColorFrom(textures, m, lp.WeatherTexel, colors[m])
						: colors[m];
					raw = new() { PackedValue = rgba };
					if (hasAlphaOverride) raw.A = alphaOverride;
					if (raw.A == 0) continue;
				}
				float ax = lp.X, ay = lp.Y;
				if (lp.DrawOnGrid) {
					if (lp.DrawLong) {
						ax = ParticleRaster.GridAnchor(ax);
						ay = ParticleRaster.GridAnchor(ay);
					}
					else {
						ax = ParticleRaster.PointAnchor(ax);
						ay = ParticleRaster.PointAnchor(ay);
					}
				}
				float length = 1f, cos = 1f, sin = 0f;
				if (lp.DrawLong) {
					float dx = lp.X - lp.PreviousX, dy = lp.Y - lp.PreviousY;
					float stepSq = dx * dx + dy * dy;
					if (stepSq > 0f) {
						float velSq = lp.VX * lp.VX + lp.VY * lp.VY;
						if (velSq > 0f) {
							float dist = MathF.Sqrt(velSq);
							length = dist + 1f;
							if (length > ParticleRaster.MaxLength) length = ParticleRaster.MaxLength;
							float invStep = 1f / MathF.Sqrt(stepSq);
							cos = dx * invStep;
							sin = dy * invStep;
						}
					}
				}
				if (hasFragment) {
					localFragments = true;
					buf.Add(new SpriteParticleCoverage.MatterParticleSubmission {
						X = (ax - width) * scale - screenX,
						Y = (ay - 1f) * scale - screenY,
						ScaleX = length * width * scale,
						Cos = cos,
						Sin = sin,
						Tint = new Color { PackedValue = (uint)i },
						Flags = SpriteParticleCoverage.MatterParticleSubmission.FlagDeferredFragment
					});
					continue;
				}
				bool luminous = glow[m] > 0;
				bool lit = kinds[m] != CellKind.Fire && glow[m] <= 0;
				Color tint = luminous ? raw : raw.A == 255 ? raw : Color.FromNonPremultiplied(raw.R, raw.G, raw.B, raw.A);
				byte flags = (byte)((luminous ? SpriteParticleCoverage.MatterParticleSubmission.FlagAdditive : 0) |
					(lit ? SpriteParticleCoverage.MatterParticleSubmission.FlagLit : 0));
				localBlend |= luminous ? (byte)2 : (byte)1;
				buf.Add(new SpriteParticleCoverage.MatterParticleSubmission {
					X = (ax - width) * scale - screenX,
					Y = (ay - 1f) * scale - screenY,
					ScaleX = length * width * scale,
					Cos = cos,
					Sin = sin,
					Tint = tint,
					Flags = flags
				});
			}
			blendMasks[chunkIdx] = localBlend;
			hasFragments[chunkIdx] = localFragments;
		});

		ReadOnlySpan<CellParticles.P> localMain = particles.LiveSpan;
		int totalCount = 0;
		byte totalBlend = 0;
		for (int c = 0; c < chunks; c++) {
			var buf = chunkBufs[c];
			if (hasFragments[c]) {
				Span<SpriteParticleCoverage.MatterParticleSubmission> span = CollectionsMarshal.AsSpan(buf);
				int write = 0;
				for (int k = 0; k < span.Length; k++) {
					SpriteParticleCoverage.MatterParticleSubmission entry = span[k];
					if ((entry.Flags & SpriteParticleCoverage.MatterParticleSubmission.FlagDeferredFragment) == 0) {
						span[write++] = entry;
						continue;
					}
					int pi = (int)entry.Tint.PackedValue;
					ref readonly CellParticles.P lp = ref localMain[pi];
					ushort m = lp.Material;
					uint rgba = lp.BirthColour != 0 ? lp.BirthColour
						: lp.WeatherTexel != 0 ? FlightWeatherColorFrom(textures, m, lp.WeatherTexel, colors[m])
						: colors[m];
					rgba = TileSkins.FragmentColour(lp.Fragment, rgba, out _);
					Color raw = new() { PackedValue = rgba };
					bool halfAlpha = lp.Wide && !lp.DrawLong;
					if (lp.OverrideAlpha || halfAlpha)
						raw.A = GridParticleGlow.SharpOpacity(halfAlpha ? lp.Alpha * .5f : lp.Alpha);
					if (raw.A == 0) continue;
					entry.Tint = raw.A == 255 ? raw : Color.FromNonPremultiplied(raw.R, raw.G, raw.B, raw.A);
					entry.Flags = SpriteParticleCoverage.MatterParticleSubmission.FlagLit;
					blendMasks[c] |= 1;
					span[write++] = entry;
				}
				if (write < buf.Count)
					buf.RemoveRange(write, buf.Count - write);
			}
			totalCount += buf.Count;
			totalBlend |= blendMasks[c];
		}

		if (totalCount == 0)
			return;
		Span<SpriteParticleCoverage.MatterParticleSubmission> dest = coverage.AllocateMatterParticles(rearPass, totalCount, totalBlend);
		int offset = 0;
		for (int c = 0; c < chunks; c++) {
			var src = CollectionsMarshal.AsSpan(chunkBufs[c]);
			if (src.Length == 0) continue;
			src.CopyTo(dest.Slice(offset));
			offset += src.Length;
		}
	}

	/// <summary>
	/// Noita's electricity look: a cell electrified under 10 frames ago is drawn in the pale electric white instead of
	/// its own colour on five frames of six, unlit; it lights its tile a little.
	/// </summary>
	public static readonly Color ElectrifiedColor = new(227, 229, 255);

	/// <summary>Electrified cells drawn in the last frame (tests read it).</summary>
	public static int LastElectrifiedDrawn { get; private set; }

	private static void DrawElectricity(CellWorld world)
	{
		var predicted = OwnerCastRuntime.World?.Cells.Electricity;
		LastElectrifiedDrawn = 0;
		if (world.Electricity.RegionCount == 0 && (predicted?.RegionCount ?? 0) == 0)
			return;
		int x0 = (int)(Main.screenPosition.X / WorldScale.WorldPixelsPerNoitaPixel) - 1, y0 = (int)(Main.screenPosition.Y / WorldScale.WorldPixelsPerNoitaPixel) - 1;
		int x1 = x0 + Main.screenWidth / WorldScale.WorldPixelsPerNoitaPixel + 2, y1 = y0 + Main.screenHeight / WorldScale.WorldPixelsPerNoitaPixel + 2;
		Texture2D px = Terraria.GameContent.TextureAssets.MagicPixel.Value;
		var src = new Rectangle(0, 0, 1, 1);
		SpriteBatch sb = Main.spriteBatch;
		sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None,
			Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
		try {
			Draw(world.Electricity, false);
			if (predicted != null) Draw(predicted, true);
		}
		finally { sb.End(); }

		void Draw(Electricity e, bool local)
		{
			int now = e.Frame;
			foreach (Electricity.Region g in e.Regions) {
				int gx = g.CX << CellChunk.Bits, gy = g.CY << CellChunk.Bits;
				if (now - g.Last >= Electricity.Recent || gx > x1 || gy > y1 || gx + CellChunk.Size < x0 || gy + CellChunk.Size < y0)
					continue;
				for (int i = 0; i < CellChunk.Area; i++) {
					if (now - g.Stamp[i] >= Electricity.Recent)
						continue;
					int x = gx + (i & CellChunk.Mask), y = gy + (i >> CellChunk.Bits);
					// Noita leaves the cell its own colour one frame in six, at random
					if (PrivateChargeAt(x, y) != local || !e.IsRecent(x, y) || CellWorldHash(x, y, now) % 6 == 0)
						continue;
					// as the walkers see the cell (a client's copy sees Terraria's water through its tiles)
					e.Look(x, y, out bool occupied);
					if (!occupied)
						continue;
					LastElectrifiedDrawn++;
					sb.Draw(px, new Vector2(x * WorldScale.WorldPixelsPerNoitaPixel, y * WorldScale.WorldPixelsPerNoitaPixel) - Main.screenPosition, src, ElectrifiedColor,
						0f, Vector2.Zero, WorldScale.WorldPixelsPerNoitaPixel, SpriteEffects.None, 0f);
				}
			}
		}
	}

	private static bool PrivateChargeAt(int x, int y) => OwnerCastRuntime.World is { } owner &&
		owner.Cells.Electricity.PrivateCharges is { } marks && owner.Matter.HasPage(x >> CellChunk.Bits, y >> CellChunk.Bits) &&
		marks.Owns(x, y, (int)owner.Cells.Frame);

	/// <summary>Count each charged pixel once when lighting its host tile.</summary>
	private static void LightElectricity(CellWorld world)
	{
		var predicted = OwnerCastRuntime.World?.Cells.Electricity;
		if (Main.dedServ || world.Electricity.RegionCount == 0 && (predicted?.RegionCount ?? 0) == 0) return;
		var perTile = new Dictionary<Point, int>();
		Gather(world.Electricity, false);
		if (predicted != null) Gather(predicted, true);
		Vector3 light = ElectrifiedColor.ToVector3() * 0.8f;
		foreach (var (tile, count) in perTile)
			Lighting.AddLight(tile.X, tile.Y, light.X * count / WorldScale.TileArea, light.Y * count / WorldScale.TileArea, light.Z * count / WorldScale.TileArea);

		void Gather(Electricity e, bool local)
		{
			int now = e.Frame;
			foreach (Electricity.Region g in e.Regions) {
				if (now - g.Last >= Electricity.Recent)
					continue;
				int gx = g.CX << CellChunk.Bits, gy = g.CY << CellChunk.Bits;
				for (int i = 0; i < CellChunk.Area; i++)
					if (now - g.Stamp[i] < Electricity.Recent) {
						int x = gx + (i & CellChunk.Mask), y = gy + (i >> CellChunk.Bits);
						if (PrivateChargeAt(x, y) != local || !e.IsRecent(x, y)) continue;
						var t = new Point(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
						perTile[t] = perTile.GetValueOrDefault(t) + 1;
					}
			}
		}
	}

	private static ChunkTex DrawnChunk(int cx, int cy)
	{
		if (cx < 0 || cy < 0)
			return null;
		return Textures.TryGetValue(new((ushort)cx, (ushort)cy), out ChunkTex t) && t.LastDrawn == _frame ? t : null;
	}

	private void DrawChunk(TileBatch batch, int cx, int cy, bool antialias, bool unlit)
	{
		ChunkTex t = DrawnChunk(cx, cy);
		MatterChunkPixels lit = AlbedoOf(t, unlit), glow = !unlit && t?.HasGlow == true ? t.Glow : null;
		if (antialias) {
			bool litRim = false, glowRim = false;
			for (int dy = -1; dy <= 1; dy++) {
				for (int dx = -1; dx <= 1; dx++) {
					if (dx == 0 && dy == 0)
						continue;
					ChunkTex neighbor = DrawnChunk(cx + dx, cy + dy);
					int i = MatterChunkPixels.Index(dx, dy);
					_litNeighbors[i] = AlbedoOf(neighbor, unlit);
					_glowNeighbors[i] = !unlit && neighbor?.HasGlow == true ? neighbor.Glow : null;
					litRim |= _litNeighbors[i]?.HasBorder(-dx, -dy) == true;
					glowRim |= _glowNeighbors[i]?.HasBorder(-dx, -dy) == true;
				}
			}
			if ((lit == null && litRim) || (glow == null && glowRim)) {
				ChunkKey key = new((ushort)cx, (ushort)cy);
				if (!Fringes.TryGetValue(key, out ChunkFringe fringe))
					Fringes[key] = fringe = new ChunkFringe();
				fringe.LastDrawn = _frame;
				if (litRim)
					lit ??= fringe.Lit ??= new MatterChunkPixels();
				if (glowRim)
					glow ??= fringe.Glow ??= new MatterChunkPixels();
			}
		}
		if (lit == null && glow == null)
			return;
		GraphicsDevice device = Main.graphics.GraphicsDevice;
		Vector2 origin = new Vector2(cx * CellChunk.WorldSize, cy * CellChunk.WorldSize) - Main.screenPosition;
		if (lit != null) {
			lit.Prepare(device, antialias ? _litNeighbors : null, tileRims: antialias && !unlit);
			if (unlit)
				batch.Draw(lit.Texture, new Vector4(origin.X, origin.Y, CellChunk.WorldSize, CellChunk.WorldSize), MatterChunkPixels.Core, Color.White);
			else
				DrawLitTiles(batch, cx, cy, origin, t, lit, antialias);
		}
		if (glow != null) {
			glow.Prepare(device, antialias ? _glowNeighbors : null, tileRims: false);
			batch.Draw(glow.Texture, new Vector4(origin.X, origin.Y, CellChunk.WorldSize, CellChunk.WorldSize), MatterChunkPixels.Core, Color.White);
		}
	}

	private static MatterChunkPixels AlbedoOf(ChunkTex chunk, bool unlit) =>
		(unlit && chunk?.HasGlowingLiquidAlbedo == true ? chunk.Albedo : null) ?? chunk?.Lit;

	private static void DrawLitTiles(TileBatch batch, int cx, int cy, Vector2 origin, ChunkTex t, MatterChunkPixels lit, bool antialias)
	{
		const int tile = WorldScale.TileWorldPixels, side = WorldScale.NoitaPixelsPerTile;
		for (int b = 0; b < CellChunk.TileCount; b++) {
			if (t?.Filled[b] != true && !(antialias && lit.HasTileRim(b)))
				continue;
			int bx = b & CellChunk.TileSideMask, by = b >> CellChunk.TileSideBits;
			int tx = cx * CellChunk.TilesPerSide + bx, ty = cy * CellChunk.TilesPerSide + by;
			VertexColors light;
			if (Lighting.NotRetro)
				Lighting.GetCornerColors(tx, ty, out light);
			else
				light = Lighting.GetColor(tx, ty);
			batch.Draw(lit.Texture, new Vector4(origin.X + bx * tile, origin.Y + by * tile, tile, tile), new Rectangle(1 + bx * side, 1 + by * side, side, side), light);
		}
	}

	private void DrawSkins()
	{
		if (_visibleSkins.Count == 0)
			return;
		SpriteBatch sb = Main.spriteBatch;
		sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None,
			Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
		try {
			foreach (var (c, t) in _visibleSkins)
				DrawSkinChunk(sb, c, t);
		}
		finally {
			sb.End();
		}
	}

	private static void DrawSkinChunk(SpriteBatch sb, View c, ChunkTex t)
	{
		Vector2 origin = new Vector2(c.CX * CellChunk.WorldSize, c.CY * CellChunk.WorldSize) - Main.screenPosition;
		foreach (var (x, y, skin) in t.Skins) {
			if (_gasOwnersCaptured && CapturedGasSkin(t, x, y)) continue;
			if (TileSkins.Texture(skin) is not { } tex)
				continue;
			int wx = c.CX * CellChunk.Size + x, wy = c.CY * CellChunk.Size + y;
			// as Terraria draws the block: fully lit when it glows (gemspark) or is coated so, Rainbow Brick in its cycling
			// colour, else under the light at its tile
			Color tint = TileSkins.Light(skin, wx >> WorldScale.TileBits, wy >> WorldScale.TileBits);
			sb.Draw(tex, origin + new Vector2(x, y) * WorldScale.WorldPixelsPerNoitaPixel, TileSkins.Source(wx, wy), tint);
		}
		foreach (var (x, y, open, colour, glows) in t.Edges) {
			if (_gasOwnersCaptured && CapturedGasSkin(t, x, y)) continue;
			int tx = c.CX * CellChunk.TilesPerSide + (x >> WorldScale.TileBits), ty = c.CY * CellChunk.TilesPerSide + (y >> WorldScale.TileBits);
			Color tint = new Color { PackedValue = colour };
			if (!glows)
				tint = tint.MultiplyRGB(Lighting.GetColor(tx, ty));
			Outline(sb, origin + new Vector2(x, y) * WorldScale.WorldPixelsPerNoitaPixel, open, tint);
		}
	}

	/// <summary>Chunks drawn now that hold a crumbled block's cell (none: no tile needs <see cref="SkinNear"/>).</summary>
	private static int _skinChunks;

	public static bool AnySkins => _skinChunks > 0;

	/// <summary>Does tile (i, j) hold a cell of a crumbled block's look, as last drawn?</summary>
	public static bool SkinNear(int i, int j)
	{
		if (_skinChunks <= 0 || i < 0 || j < 0)
			return false;
		var key = new ChunkKey((ushort)(i / CellChunk.TilesPerSide), (ushort)(j / CellChunk.TilesPerSide));
		return Textures.TryGetValue(key, out ChunkTex t) && t.AnySkin &&
			t.Skinned[(j % CellChunk.TilesPerSide) * CellChunk.TilesPerSide + i % CellChunk.TilesPerSide];
	}

	/// <summary>Fast 8-neighbour check for <see cref="GroundBitesTile"/>: avoids 8 dictionary probes for chunk-interior tiles.</summary>
	public static bool AnySkinAround(int i, int j)
	{
		if (_skinChunks <= 0)
			return false;
		int lx = i & CellChunk.TileSideMask, ly = j & CellChunk.TileSideMask;
		if (i > 0 && j > 0 && lx > 0 && lx < CellChunk.TileSideMask && ly > 0 && ly < CellChunk.TileSideMask) {
			var key = new ChunkKey((ushort)(i >> CellChunk.TileSideBits), (ushort)(j >> CellChunk.TileSideBits));
			if (!Textures.TryGetValue(key, out ChunkTex t) || !t.AnySkin)
				return false;
			bool[] sk = t.Skinned;
			int rowUp = (ly - 1) << CellChunk.TileSideBits;
			int rowMid = ly << CellChunk.TileSideBits;
			int rowDown = (ly + 1) << CellChunk.TileSideBits;
			return sk[rowUp + lx - 1] || sk[rowUp + lx] || sk[rowUp + lx + 1] ||
				sk[rowMid + lx - 1] || sk[rowMid + lx + 1] ||
				sk[rowDown + lx - 1] || sk[rowDown + lx] || sk[rowDown + lx + 1];
		}
		for (int dy = -1; dy <= 1; dy++)
			for (int dx = -1; dx <= 1; dx++)
				if ((dx != 0 || dy != 0) && SkinNear(i + dx, j + dy))
					return true;
		return false;
	}

	/// <summary>
	/// The outline of a Noita pixel whose top left is at <paramref name="at"/> (screen px): two world pixels inside each
	/// side in <paramref name="open"/> (1 left, 2 right, 4 up, 8 down), as Terraria's blocks have one art pixel of outline.
	/// </summary>
	public static void Outline(SpriteBatch sb, Vector2 at, byte open, Color tint)
	{
		const int s = WorldScale.WorldPixelsPerNoitaPixel, w = 2;
		Texture2D pixel = Terraria.GameContent.TextureAssets.MagicPixel.Value;
		var one = new Rectangle(0, 0, 1, 1);
		if ((open & 1) != 0) sb.Draw(pixel, new Rectangle((int)at.X, (int)at.Y, w, s), one, tint);
		if ((open & 2) != 0) sb.Draw(pixel, new Rectangle((int)at.X + s - w, (int)at.Y, w, s), one, tint);
		if ((open & 4) != 0) sb.Draw(pixel, new Rectangle((int)at.X, (int)at.Y, s, w), one, tint);
		if ((open & 8) != 0) sb.Draw(pixel, new Rectangle((int)at.X, (int)at.Y + s - w, s, w), one, tint);
	}

	private static int Wrap(int a, int n) => (a % n + n) % n;

	private static uint CellWorldHash(int a, int b, int c)
	{
		uint h = (uint)(a * 374761393 + b * 668265263 + c * 2147483647);
		h = (h ^ h >> 13) * 1274126177;
		return h ^ h >> 16;
	}

	/// <summary>Mixes <paramref name="b"/> into <paramref name="a"/> (packed RGBA) by t/255.</summary>
	private static uint Blend(uint a, uint b, int t)
	{
		uint r = (uint)(((a & 0xFF) * (255 - t) + (b & 0xFF) * t) / 255);
		uint g = (uint)(((a >> 8 & 0xFF) * (255 - t) + (b >> 8 & 0xFF) * t) / 255);
		uint bl = (uint)(((a >> 16 & 0xFF) * (255 - t) + (b >> 16 & 0xFF) * t) / 255);
		return 0xFF000000 | bl << 16 | g << 8 | r;
	}
}
