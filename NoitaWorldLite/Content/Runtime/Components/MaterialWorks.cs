using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>What a Noita material becomes in Terraria's much smaller vocabulary of liquids and blocks.</summary>
public enum TKind
{
	None,
	Water,
	Lava,
	Honey,
	Shimmer,
	Stone,
	Sand,
	Ice,
	Snow,
}

public static class MaterialMap
{
	/// <summary>Tiles filled or converted by material spells this session (tests read it).</summary>
	public static int TilesChanged;

	private static readonly Dictionary<string, TKind> Cache = new();

	public static TKind Of(string material)
	{
		if (string.IsNullOrEmpty(material))
			return TKind.None;
		lock (Cache) {
			if (Cache.TryGetValue(material, out TKind k))
				return k;
			Cache[material] = k = Classify(material, NoitaRuntime.Materials?[material]);
			return k;
		}
	}

	private static TKind Classify(string name, MaterialInfo m)
	{
		string n = name.ToLowerInvariant();
		if (m == null)
			return n.Contains("lava") ? TKind.Lava : n.Contains("water") ? TKind.Water : TKind.None;
		switch (m.CellType) {
			case "gas":
			case "fire":
				return TKind.None;
			case "liquid" when m.IsSand:
				return n.Contains("snow") ? TKind.Snow : TKind.Sand;
			case "liquid":
				if (n.Contains("lava"))
					return TKind.Lava;
				// Noita's magic liquids are Noita's alone: Terraria's shimmer is a place in the world with its own rules
				// (transmuting and decrafting items), never something Noita may pour out (the economy test caught silver ore
				// turning into iron in shimmer a magic liquid had made)
				if (n.Contains("mimic") || m.HasTag("[magic_liquid]"))
					return TKind.None;
				if (n.Contains("honey"))
					return TKind.Honey;
				if (n.Contains("oil") || n.Contains("slime") || n.Contains("glue"))
					return TKind.None;
				return TKind.Water;
			default:
				if (n.Contains("ice") || n.Contains("frozen"))
					return TKind.Ice;
				if (n.Contains("snow"))
					return TKind.Snow;
				if (n.Contains("sand"))
					return TKind.Sand;
				return TKind.Stone;
		}
	}

	public static bool IsLiquid(TKind k) => k is TKind.Water or TKind.Lava or TKind.Honey or TKind.Shimmer;

	public static int LiquidId(TKind k) => k switch {
		TKind.Lava => LiquidID.Lava,
		TKind.Honey => LiquidID.Honey,
		TKind.Shimmer => LiquidID.Shimmer,
		_ => LiquidID.Water,
	};

	public static ushort TileFor(TKind k) => k switch {
		TKind.Sand => TileID.Sand,
		TKind.Ice => TileID.IceBlock,
		TKind.Snow => TileID.SnowBlock,
		_ => TileID.Stone,
	};

	/// <summary>Kind of the block or liquid at a tile (block wins).</summary>
	public static TKind At(int i, int j)
	{
		var tile = new SpellTerrain.Foreground(i, j);
		if (tile.Solid) {
			ushort type = tile.Type;
			if (TileID.Sets.Conversion.Sand[type] || type is TileID.HardenedSand or TileID.Sandstone)
				return TKind.Sand;
			if (TileID.Sets.Conversion.Ice[type] || type is TileID.BreakableIce)
				return TKind.Ice;
			if (type is TileID.SnowBlock or TileID.SnowBrick)
				return TKind.Snow;
			return TKind.Stone;
		}
		byte liquid = SpellTerrain.Liquids.LiquidAt(i, j, out byte amount);
		if (amount > 0)
			return (liquid - 1) switch {
				LiquidID.Lava => TKind.Lava,
				LiquidID.Honey => TKind.Honey,
				LiquidID.Shimmer => TKind.Shimmer,
				_ => TKind.Water,
			};
		return TKind.None;
	}

	/// <summary>Turns a tile into another kind. Blocks harder than maxDurability are left alone.</summary>
	public static bool Convert(int i, int j, TKind to, int maxDurability)
	{
		if (!SpellTerrain.CanWrite) return false;
		if (!WorldGen.InWorld(i, j, 10) || !TerrainProtection.CanDamageTile(i, j))
			return false;
		var tile = new SpellTerrain.Foreground(i, j);
		var liquids = SpellTerrain.Liquids;
		byte liquidKind = liquids.LiquidAt(i, j, out byte amount);
		if (to == TKind.Shimmer)
			return false;
		if (tile.Solid) {
			if (tile.Durability > maxDurability || Main.tileContainer[tile.Type] || !WorldGen.CanKillTile(i, j))
				return false;
			if (IsLiquid(to) || to == TKind.None) {
				if (!SpellTerrain.CutWhole(i, j, false, vanillaMessage: false)) return false;
				if (IsLiquid(to))
					SetLiquid(i, j, to);
			}
			else {
				ushort type = TileFor(to);
				if (TerrainPrediction.Simulating) {
					if (CastEvents.Current is not { } key || !TerrainPrediction.TryReplace(key, i, j, type, Cells.MatterSystem.HostMaterial(type))) return false;
				}
				else {
					TerrainPrediction.BeforeAuthoritative(i, j);
					tile.Host.TileType = type;
					WorldGen.SquareTileFrame(i, j);
					TerrainPrediction.NoteAuthoritative(i, j);
				}
			}
		}
		else if (amount > 0) {
			if (liquidKind == LiquidID.Shimmer + 1)
				return false;
			if (IsLiquid(to))
				SetLiquid(i, j, to);
			else if (to != TKind.None) {
				if (!SpellTerrain.Place(i, j, TileFor(to), forced: true)) return false;
				liquids.SetLiquid(i, j, 0, 0);
			}
			else
				liquids.SetLiquid(i, j, 0, 0);
		}
		else
			return false;
		Sync(i, j);
		TilesChanged++;
		return true;
	}

	private static readonly Dictionary<Point, int> PowderBuildUp = new();
	private static readonly ConditionalWeakTable<CellWorld, Dictionary<Point, int>> LocalPowders = new();
	private const int FallbackPixelsPerUnit = 8;
	internal static void ClearWorld() => PowderBuildUp.Clear();

	/// <summary>
	/// Material cells arriving at a world position. Without the matter layer, each deposit unit represents eight native
	/// pixels, settling on the first non-solid tile at or above the position.
	/// </summary>
	public static void Deposit(Vector2 world, string material, int cells)
	{
		if (!SpellTerrain.CanWrite) return;
		using var operation = SpellTerrain.Begin();
		// the real thing: that many cells of the material, splashing out and landing (phase 2 matter layer)
		if (Cells.Matter.Active && Cells.Matter.Id(material) != 0) {
			Cells.Matter.Emit(world, new Vector2(0, -0.75f) * NoitaScale.Px, material, Math.Min(cells, 4000), spreadPx: 3 * NoitaScale.Px);
			return;
		}
		TKind kind = Of(material);
		if (kind == TKind.None)
			return;
		int i = (int)(world.X / 16), j = (int)(world.Y / 16);
		for (int k = 0; k < 3 && WorldGen.InWorld(i, j, 10) && new SpellTerrain.Foreground(i, j).Solid; k++)
			j--;
		if (!WorldGen.InWorld(i, j, 10))
			return;
		if (new SpellTerrain.Foreground(i, j).Solid)
			return;
		if (IsLiquid(kind)) {
			var liquids = SpellTerrain.Liquids;
			byte previous = liquids.LiquidAt(i, j, out byte amount), next = (byte)(LiquidId(kind) + 1);
			if (amount > 0 && previous != next)
				return; // Terraria mixes liquids on its own when they meet; do not overwrite
			liquids.SetLiquid(i, j, next, (byte)Math.Min(255L, amount + (long)FallbackPixelsPerUnit * WorldScale.LiquidPerPixel * cells));
			Sync(i, j);
			TilesChanged++;
			return;
		}
		var p = new Point(i, j);
		var powder = TerrainPrediction.SimulationMatter is { } privateWorld ? LocalPowders.GetOrCreateValue(privateWorld) : PowderBuildUp;
		powder.TryGetValue(p, out int n);
		n += cells;
		if (n >= WorldScale.TileArea / FallbackPixelsPerUnit) {
			powder.Remove(p);
			Fill(i, j, kind);
		}
		else
			powder[p] = n;
	}

	/// <summary>Fills an empty (non-solid) tile with a material.</summary>
	public static bool Fill(int i, int j, TKind kind)
	{
		if (!SpellTerrain.CanWrite) return false;
		if (!WorldGen.InWorld(i, j, 10) || !TerrainProtection.CanDamageTile(i, j))
			return false;
		if (new SpellTerrain.Foreground(i, j).Solid)
			return false;
		if (IsLiquid(kind)) {
			byte previous = SpellTerrain.Liquids.LiquidAt(i, j, out byte amount);
			if (amount == 255 && previous == LiquidId(kind) + 1)
				return false;
			SetLiquid(i, j, kind);
		}
		else if (kind != TKind.None) {
			if (!SpellTerrain.Place(i, j, TileFor(kind), forced: false))
				return false;
		}
		else
			return false;
		Sync(i, j);
		TilesChanged++;
		return true;
	}

	private static void SetLiquid(int i, int j, TKind kind)
	{
		SpellTerrain.Liquids.SetLiquid(i, j, (byte)(LiquidId(kind) + 1), 255);
		if (!TerrainPrediction.Simulating) WorldGen.SquareTileFrame(i, j, resetFrame: false);
	}

	private static void Sync(int i, int j)
	{
		if (Main.netMode == NetmodeID.Server)
			Multiplayer.WorldReplication.TileChanged(i, j);
	}
}

/// <summary>
/// MaterialSeaSpawnerComponent (Sea of Lava/Water/Acid/...): on the matter layer as Noita's system fills it
/// (<see cref="Core.Cells.MaterialSea"/>: rows from the top down, speed a frame, along a sine wave); a material the matter layer
/// doesn't have fills Terraria's liquid in the area, spreading outward "speed" Noita px per frame.
/// </summary>
public sealed class MaterialSeaSpawnerBehaviour() : NoitaComponent("MaterialSeaSpawnerComponent"), IOrdered
{
	public int Order => 78;
	private int _reach;
	public const int MaxTilesPerFrame = 600;

	public override void Update()
	{
		using var operation = SpellTerrain.Begin();
		if (Cells.Matter.Active && Cells.Matter.Id(S("material")) != 0) {
			UpdateMatter();
			return;
		}
		TKind kind = MaterialMap.Of(S("material"));
		if (kind == TKind.None)
			return;
		Vec2 size = V("size"), off = V("offset");
		Vector2 center = NoitaScale.ToWorld(Entity.X + off.X, Entity.Y + off.Y);
		float hw = size.X * NoitaScale.Px / 2, hh = size.Y * NoitaScale.Px / 2;
		if (_reach > Math.Max(hw, hh))
			return;
		_reach += Math.Max(1, I("speed", 10)) * (int)NoitaScale.Px;
		int filled = 0;
		int i0 = (int)((center.X - Math.Min(hw, _reach)) / 16), i1 = (int)((center.X + Math.Min(hw, _reach)) / 16);
		int j0 = (int)((center.Y - Math.Min(hh, _reach)) / 16), j1 = (int)((center.Y + Math.Min(hh, _reach)) / 16);
		for (int j = j1; j >= j0 && filled < MaxTilesPerFrame; j--)
			for (int i = i0; i <= i1 && filled < MaxTilesPerFrame; i++)
				if (MaterialMap.Fill(i, j, kind))
					filled++;
		Set("frames_run", I("frames_run") + 1);
	}

	/// <summary>The sea as real matter, row by row as Noita's (the component's defaults where the file sets none).</summary>
	private void UpdateMatter()
	{
		Vec2 size = V("size"), off = V("offset");
		var shape = new Core.Cells.MaterialSea.Shape((int)size.X, (int)size.Y, (int)off.X, (int)off.Y, I("speed", 10), F("sine_wavelength", 10),
			F("sine_amplitude", 5), D("noise_scale", 0.1), D("noise_threshold", 0.05));
		int position = I("m_position");
		Cells.Matter.SpawnSea(Entity.X, Entity.Y, shape, S("material"), ref position, I("frames_run"));
		Set("m_position", position);
		Set("frames_run", I("frames_run") + 1);
	}
}

/// <summary>
/// MagicConvertMaterialComponent (transmutations, freezing, Sea of X conversions...): converts from_material (or a
/// material tag, or any material) to to_material inside a radius that grows steps_per_frame Noita px per frame.
/// Conversions that are the same in Terraria (water → poison) do nothing.
/// </summary>
public sealed partial class MagicConvertMaterialBehaviour() : NoitaComponent("MagicConvertMaterialComponent"), IOrdered
{
	public int Order => 79;
	private int _nextRadius;
	private bool _done;
	public const int MaxTilesPerFrame = 400;

	public override void OnAdded()
	{
		_nextRadius = I("min_radius");
		if (I("temperature_reaction_temp") != 0)
			Note("temperature_reaction_temp", "freezes and melts matter and rigid-body cells: Terraria's own ice and water tiles in the ring are left");
	}

	private static readonly HashSet<string> Noted = new();

	private static void Note(string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"MagicConvertMaterial [{key}]: {what}.");
	}

	private bool Matches(TKind at)
	{
		if (at is TKind.None or TKind.Shimmer)
			return false;
		if (B("from_any_material"))
			return true;
		string tag = S("from_material_tag");
		if (tag.Length > 0)
			return tag switch {
				"[liquid]" or "[water]" => MaterialMap.IsLiquid(at),
				"[sand_ground]" or "[sand_metal]" or "[sand_other]" => at == TKind.Sand,
				"[static]" or "[earth]" or "[rock]" => at == TKind.Stone,
				"[ice]" or "[frozen]" => at is TKind.Ice or TKind.Snow,
				_ => false,
			};
		string from = S("from_material");
		if (from.Length > 0 && MaterialMap.Of(from) == at)
			return true;
		foreach (string f in S("from_material_array").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			if (MaterialMap.Of(f) == at)
				return true;
		return false;
	}

	private TKind Target(TKind at, TKind? scalar)
	{
		string[] froms = S("from_material_array").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		string[] tos = S("to_material_array").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		for (int k = 0; k < froms.Length && k < tos.Length; k++)
			if (MaterialMap.Of(froms[k]) == at)
				return MaterialMap.Of(tos[k]);
		return scalar ?? at;
	}

	private TKind? HostScalarTarget() => ScalarMaterial("to_material") is { } name ? MaterialMap.Of(name) : null;

	private string ScalarMaterial(string field)
	{
		string value = S(field);
		if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double id))
			return value;
		// CellFactory_GetType reports an installation index. The matter grid has a separate material table.
		var installed = World?.Materials?.All;
		return installed != null && id >= 0 && id < installed.Count && id == Math.Truncate(id)
			? installed.ElementAt((int)id).Name : null;
	}

	/// <summary>Per material id, what this converter turns it into (itself = untouched); built on first use.</summary>
	private ushort[] _map;
	private bool[] _replaceSame;
	private NoitaWorld.Core.Cells.NoitaMaterials _mapRules;


	/// <summary>The converter on real matter: cells, then tiles and Terraria liquids standing for a converted material.</summary>
	private void UpdateMatter(int previous, int radius, Vector2 c, int bonus)
	{
		if (_map == null || _mapRules != Cells.MatterSystem.Rules) {
			_mapRules = Cells.MatterSystem.Rules;
			_map = Core.Cells.MaterialConversion.Map(this, _mapRules, ScalarMaterial("from_material"),
				ScalarMaterial("to_material"), out _replaceSame);
		}
		bool circle = B("is_circle");
		ushort[] map = _map;
		ushort water = _mapRules.Id("water"), ice = _mapRules.Id("ice_static");
		bool freezing = water != 0 && ice != 0 && map[water] == ice;
		List<(int X, int Y)> hostPatches = null;
		bool clean = B("clean_stains");
		Func<int, int, uint> frost = B("stain_frozen") ? FrostAt : null;
		var stains = new Core.Cells.ConverterStains(clean, frost, I("radius", 256));
		Cells.Matter.Convert(c, previous, radius, circle, m => map[m], 40000,
			new Core.Cells.ConverterFire(I("fan_the_flames"), I("ignite_materials"), B("extinguish_fire"), I("temperature_reaction_temp")),
			stains, _replaceSame);
		if (stains.Any)
			RestainGround(c, previous, radius, circle, stains);
		// tiles and liquids in the ring (`WorldScale.NoitaPixelsPerTile` cells a tile side)
		float rw = radius * NoitaScale.Px, pw = previous * NoitaScale.Px;
		int ri = (int)Math.Ceiling(rw / 16), ci = (int)(c.X / 16), cj = (int)(c.Y / 16), changed = 0;
		for (int i = ci - ri; i <= ci + ri && changed < MaxTilesPerFrame; i++) {
			for (int j = cj - ri; j <= cj + ri && changed < MaxTilesPerFrame; j++) {
				if (!WorldGen.InWorld(i, j, 10))
					continue;
				Vector2 p = new(i * 16 + 8, j * 16 + 8);
				float d = circle ? Vector2.Distance(p, c) : Math.Max(Math.Abs(p.X - c.X), Math.Abs(p.Y - c.Y));
				if (d > rw || d < pw - 16)
					continue;
				if (!Cells.MatterSystem.ChemistryAllowed(i, j)) continue;
				var tile = new SpellTerrain.Foreground(i, j);
				if (tile.HasTile && TerrainProtection.CanDamageTile(i, j)) {
					ushort tm = tile.Material;
					if (tm != 0 && map[tm] != tm && tile.Durability <= CellEaterBehaviour.BaseMaxDurability + bonus
						&& Cells.MatterSystem.BreakTileToMatter(i, j, map[tm]))
						changed++;
				}
				else if (SpellTerrain.Liquids.LiquidAt(i, j, out byte amount) != 0 && amount > 0) {
					ushort lm = Cells.MatterSystem.LiquidMaterial(i, j);
					if (lm == 0 || _mapRules.IsProtectedLiquid(lm) || map[lm] == lm || map[lm] == 0)
						continue;
					if (freezing) {
						(hostPatches ??= new()).Add((i, j));
						changed++;
					}
					else if (Cells.MatterSystem.LiquidToMatter(i, j, map[lm]) > 0)
						changed++;
				}
			}
		}
		if (hostPatches != null)
			Cells.Matter.CellsTouched += Cells.MatterSystem.World.ConvertHostLiquidRegion(hostPatches, map);
	}

	private static Core.Data.PngImage _frost;

	/// <summary>stain_frozen's image (data/procedural_gfx/stain_frozen.png) at Noita pixel (x, y), tiled over the world.</summary>
	private static uint FrostAt(int x, int y)
	{
		_frost ??= NoitaRuntime.Image("data/procedural_gfx/stain_frozen.png") ?? new Core.Data.PngImage(1, 1);
		return _frost.GetPixel((x % _frost.Width + _frost.Width) % _frost.Width, (y % _frost.Height + _frost.Height) % _frost.Height);
	}

	/// <summary>
	/// clean_stains and stain_frozen on the Noita tiles' pixels in this frame's ring, as on the cells
	/// (<see cref="Core.Cells.CellWorld.Restain"/>): Noita's static ground is cells, here those pixels.
	/// </summary>
	private void RestainGround(Vector2 c, int previous, int radius, bool circle, Core.Cells.ConverterStains stains)
	{
		int cx = (int)(c.X / NoitaScale.Px), cy = (int)(c.Y / NoitaScale.Px);
		int x = 0, y = 0;
		float near = 0;
		// Recolour reads the current point synchronously, and only calls back for a stainable pixel.
		Func<uint, uint, uint> recolour = (made, shown) => {
			uint colour = stains.Clean ? made : shown;
			return stains.FrostAt == null ? colour : Core.Cells.CellStains.Frost(colour, stains.FrostAt(x, y), near);
		};
		void Visit(int px, int py)
		{
			x = px;
			y = py;
			Content.World.NoitaTileData.Recolour(x, y, recolour);
		}
		for (int ring = Math.Max(0, previous); ring < radius; ring++) {
			if (circle) {
				near = stains.Radius > 0 ? 1f - ring / stains.Radius : 1f;
				Core.Cells.ConverterCircle.Visit(cx, cy, ring, Visit);
			} else {
				Core.Cells.MaterialConversion.VisitSquare(cx, cy, ring, Visit);
			}
		}
	}

	public override void Update()
	{
		if (_done)
			return;
		using var operation = SpellTerrain.Begin();
		int max = I("radius", 256), previous = _nextRadius;
		int radius = (int)Math.Min(max, (long)previous + Math.Max(0, I("steps_per_frame", 10)));
		Vector2 c = NoitaScale.ToWorld(Entity);
		float rw = radius * NoitaScale.Px, pw = previous * NoitaScale.Px;
		if (radius <= previous || !TerrainProtection.AllowsSource(Entity)) {
			Finish(max, previous, radius, c, rw);
			return;
		}
		int bonus = Entity.Root.First<ProjectileBehaviour>()?.DurabilityBonus ?? 0;
		if (Cells.Matter.Active) {
			UpdateMatter(previous, radius, c, bonus);
			Finish(max, previous, radius, c, rw);
			return;
		}
		int ri = (int)Math.Ceiling(rw / 16), ci = (int)(c.X / 16), cj = (int)(c.Y / 16);
		bool circle = B("is_circle");
		TKind? scalar = HostScalarTarget();
		int changed = 0;
		for (int i = ci - ri; i <= ci + ri && changed < MaxTilesPerFrame; i++) {
			for (int j = cj - ri; j <= cj + ri && changed < MaxTilesPerFrame; j++) {
				if (!WorldGen.InWorld(i, j, 10))
					continue;
				Vector2 p = new(i * 16 + 8, j * 16 + 8);
				float d = circle ? Vector2.Distance(p, c) : Math.Max(Math.Abs(p.X - c.X), Math.Abs(p.Y - c.Y));
				if (d > rw || d < pw - 16)
					continue;
				TKind at = MaterialMap.At(i, j);
				if (!Matches(at))
					continue;
				TKind to = Target(at, scalar);
				if (to == at && !B("convert_same_material", true))
					continue;
				if (to != at && MaterialMap.Convert(i, j, to, CellEaterBehaviour.BaseMaxDurability + bonus))
					changed++;
			}
		}
		Finish(max, previous, radius, c, rw);
	}

	private void Finish(int max, int previous, int end, Vector2 c, float rw)
	{
		ConvertEntities(previous);
		if (!World.IsPrivateCast && B("extinguish_fire"))
			foreach (NPC npc in Main.ActiveNPCs)
				if (Explosion.Overlaps(npc.Hitbox, c, rw) && npc.FindBuffIndex(BuffID.OnFire) is var b and >= 0)
					npc.DelBuff(b);
		// The native pass keeps the starting radius of the last band while a finished non-looping converter lives.
		if (end < max)
			_nextRadius = end;
		else if (B("loop"))
			_nextRadius = I("min_radius");
		else if (B("kill_when_finished", true)) {
			_done = true;
			// Merged extra entities use the projectile's own lifetime.
			if (Entity.First<ProjectileBehaviour>() == null)
				World.Kill(Entity);
		}
	}
}

/// <summary>
/// MaterialSuckerComponent ordinary intake: sample a starting row, walk successive rows and draw one column per
/// attempt. Matching cells enter the material inventory until its authored capacity is reached.
/// </summary>
public sealed class MaterialSuckerBehaviour() : NoitaComponent("MaterialSuckerComponent"), IOrdered
{
	private const string Counts = "count_per_material_type";
	public int Order => 77;

	public override void Update()
	{
		if (World is not TWorld world || !Cells.Matter.Active || Cells.MatterSystem.World is not { } w ||
			B("suck_gold") || B("suck_health") || B("set_projectile_to_liquid"))
			return;
		var rules = Cells.MatterSystem.Rules;
		int used = I("mAmountUsed"), barrel = I("barrel_size", 50);
		NoitaComponent inv = Entity.First("MaterialInventoryComponent", includeDisabled: true);
		if (inv != null) {
			double total = 0;
			if (inv.Objects.TryGetValue(Counts, out var amounts))
				foreach (var amount in amounts.Values)
					total += Amount(amount);
			used = (int)total;
			Set("mAmountUsed", used);
		}
		if (used >= barrel)
			return;
		int type = I("material_type");
		bool suckStatic = B("suck_static_materials");
		bool suckHost = type == 0 && !suckStatic;
		string tag = S("suck_tag");
		int minX = I("randomized_position.min_x", -1), maxX = I("randomized_position.max_x", 1);
		int minY = I("randomized_position.min_y", -1), maxY = I("randomized_position.max_y", 1);
		int columns = maxX - minX + 1, startRows = maxY - minY + 1;
		if (columns <= 0 || startRows <= 0) return;
		int row = minY + world.RollEngine15() % startRows;
		// The native pass uses min_x as the wrap origin, including for asymmetric definitions.
		int rowCycle = Math.Max(1, maxY - minX);
		int ex = (int)Entity.X, ey = (int)Entity.Y, tries = I("num_cells_sucked_per_frame", 1);
		for (int k = 0; k < tries && used < barrel; k++) {
			int yOffset = (row + k) % rowCycle;
			if (yOffset < 0) yOffset += rowCycle;
			int x = ex + minX + world.RollEngine15() % columns;
			int y = ey + minX + yOffset;
			ushort m = w.Get(x, y);
			bool host = m == 0 && suckHost;
			if (host) m = w.LiveHostLiquidAt(x, y);
			if (m == 0 || !Accepts(rules.Table, m, type, suckStatic) ||
				Core.Data.PotionScoop.IsBlockedMaterial(rules.Table.Name(rules.EffectiveOf(m))) ||
				(tag.Length > 0 && !rules.HasTag(m, tag)))
				continue;
			bool taken = host ? w.TakeHostCell(x, y) : w.Set(x, y, 0, overwriteSolids: suckStatic);
			if (!taken)
				continue;
			used++;
			Cells.Matter.CellsTouched++;
			if (inv != null) {
				string name = rules.Table.Name(rules.EffectiveOf(m));
				double have = Amount(inv.GetObjectField(Counts, name));
				inv.SetObjectField(Counts, name, (have + 1).ToString(CultureInfo.InvariantCulture));
			}
		}
		Set("mAmountUsed", used);
	}

	private static bool Accepts(CellMaterialTable table, ushort material, int type, bool suckStatic)
	{
		if (type == 2) return table.Kind[material] == CellKind.Gas;
		if (table.Static[material] != suckStatic) return false;
		if (Core.Data.PotionScoop.IsBlockedMaterial(table.Name(material))) return false;
		return type switch {
			0 => table.Kind[material] == CellKind.Liquid ||
				table.Kind[material] == CellKind.Solid && !table.Sand[material] && !table.Rigid[material],
			1 => table.Sand[material],
			_ => false,
		};
	}

	private static double Amount(object value) => value switch {
		double d => d,
		int i => i,
		long l => l,
		uint u => u,
		string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
		_ => ToFloat(value),
	};
}

/// <summary>
/// MaterialInventoryComponent: the matter an entity carries (sucked up, or put in by scripts). With on_death_spill
/// it bursts out as real particles when the entity dies. With leak_on_damage_percent a hit may open a leak: a
/// ParticleEmitterComponent fed from this inventory that sprays it out of the hole and, with b2_force_on_leak,
/// pushes the entity's body away from the spray (<see cref="ParticleEmitterBehaviour"/>). With kill_when_empty the
/// entity dies once the inventory is drained.
/// </summary>
public sealed class MaterialInventoryBehaviour() : NoitaComponent("MaterialInventoryComponent"), IOrdered
{
	public int Order => 76;
	private const string Bag = "count_per_material_type";
	private bool _nativeDeathSpillDelivered;
	internal bool ThrownFromPlayerInventory { get; set; }
	/// <summary>Sources that contributed to the loss of the natural tank's finite inventory.</summary>
	internal byte DepletionOrigin { get; set; }

	/// <summary>Everything it holds (Noita sums count_per_material_type).</summary>
	public double Total()
	{
		double total = 0;
		if (Objects.TryGetValue(Bag, out var bag))
			foreach (var (_, value) in bag)
				total += ToFloat(value, 0);
		return total;
	}

	/// <summary>
	/// The material an emitter fed from this inventory sprays <paramref name="count"/> of, and how much is left to
	/// spray: <paramref name="current"/> while at least <paramref name="count"/> of it is left (left: the total less
	/// the count), else the lowest density of those that have that much (left: their sum); a PotionComponent with
	/// dont_spray_static_materials keeps its solids and static liquids in. Null when none has enough.
	/// </summary>
	public (string material, double left) Pick(string current, int count)
	{
		Objects.TryGetValue(Bag, out var bag);
		if (bag != null && current != null && bag.TryGetValue(current, out object have) && ToFloat(have, 0) >= count)
			return (current, Total() - count);
		var rules = Cells.MatterSystem.Rules;
		bool keepStatic = Entity.First("PotionComponent") is { } potion && potion.B("dont_spray_static_materials");
		string best = null;
		ushort bestId = 0;
		float bestDensity = 0;
		double sum = 0;
		if (bag != null) {
			foreach (var (name, value) in bag) {
				double n = ToFloat(value, 0);
				ushort id = Cells.Matter.Id(name);
				if (n < count || id == 0 || keepStatic && rules != null && id < rules.Table.Kind.Length && rules.Table.Kind[id] == Core.Cells.CellKind.Solid)
					continue;
				float density = rules != null && id < rules.Table.Density.Length ? rules.Table.Density[id] : 0;
				if (best == null || density < bestDensity || density == bestDensity && id < bestId)
					(best, bestId, bestDensity) = (name, id, density);
				sum += n;
			}
		}
		return (best, sum != 0 ? sum : Total() - count);
	}

	/// <summary>Takes <paramref name="n"/> of <paramref name="material"/> out (what an emitter fed from it sprayed).</summary>
	public void Drain(string material, int n)
	{
		if (material == null || !Objects.TryGetValue(Bag, out var bag) || !bag.TryGetValue(material, out object have))
			return;
		SetObjectField(Bag, material, (ToFloat(have, 0) - n).ToString(System.Globalization.CultureInfo.InvariantCulture));
		if (Core.Cells.CellOrigin.Flags != 0 && NaturalPropState.IsWorldOwned(Entity))
			DepletionOrigin |= Core.Cells.CellOrigin.Flags;
	}

	/// <summary>
	/// A hit of <paramref name="damage"/> (Noita units) at <paramref name="at"/> (Noita px), as Noita's damage message
	/// reaches the inventory: a hit that does not kill, does more than min_damage_to_leak and wins the
	/// leak_on_damage_percent roll opens a hole where it struck, in the entity's own frame (clamped into the
	/// HitboxComponent's box, or at the centre when farther than 256 px without one). The hole sprays one particle
	/// every 1–2 frames outward from the centre at leak_pressure × 100 px/s, varied per axis, and pushes the body with
	/// b2_force_on_leak.
	/// </summary>
	public void OnDamaged(float damage, Vector2 at, bool fatal)
	{
		float chance = F("leak_on_damage_percent");
		if (chance <= 0 || fatal || damage <= F("min_damage_to_leak", 0.09f) || World is not SpellWorld world)
			return;
		ref uint random = ref world.MaterialEffectRandom;
		// The native pass draws the leak decision before its seven velocity samples. Registration draws the first deadline.
		if (chance <= NoitaRandom.EngineUnit(ref random))
			return;
		float cos = MathF.Cos(Entity.Rotation), sin = MathF.Sin(Entity.Rotation);
		float dx = at.X - Entity.X, dy = at.Y - Entity.Y;
		if (Entity.ScaleX != 0)
			dx /= Entity.ScaleX;
		if (Entity.ScaleY != 0)
			dy /= Entity.ScaleY;
		var hole = new Vector2(dx * cos + dy * sin, -dx * sin + dy * cos);
		if (Entity.First("HitboxComponent") is { } box) {
			hole.X = Math.Max(box.F("aabb_min_x", -5), Math.Min(hole.X, box.F("aabb_max_x", 5)));
			hole.Y = Math.Max(box.F("aabb_min_y", -5), Math.Min(hole.Y, box.F("aabb_max_y", 5)));
		}
		else if (hole.LengthSquared() > 256 * 256)
			hole = Vector2.Zero;
		Vector2 dir = hole == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(hole);
		const float axisSpread = 1.15f - .85f, speedSpread = 1.4f - 1f;
		float kx = dir.X * (.85f + axisSpread * NoitaRandom.EngineUnit(ref random));
		float ky = dir.Y * (.85f + axisSpread * NoitaRandom.EngineUnit(ref random));
		float pmin = F("leak_pressure_min", 0.7f) * 100, pmax = F("leak_pressure_max", 1.1f) * 100;
		float pressure = (pmax - pmin) * NoitaRandom.EngineUnit(ref random) + pmin;
		kx *= pressure;
		ky *= pressure;
		int max = (int)Total();
		foreach (NoitaComponent other in Entity.ComponentsOf("ParticleEmitterComponent"))
			if (other.B("use_material_inventory"))
				max = Math.Max(max, other.I("mMaterialInventoryMax"));
		var inv = System.Globalization.CultureInfo.InvariantCulture;
		var attrs = new Dictionary<string, string> {
			["count_min"] = "1", ["count_max"] = "1", ["emission_interval_min_frames"] = "1", ["emission_interval_max_frames"] = "2",
			["offset.x"] = hole.X.ToString(inv), ["offset.y"] = hole.Y.ToString(inv), ["b2_force"] = F("b2_force_on_leak").ToString(inv),
			["x_vel_min"] = ((.6f + speedSpread * NoitaRandom.EngineUnit(ref random)) * kx).ToString(inv),
			["x_vel_max"] = ((1f + speedSpread * NoitaRandom.EngineUnit(ref random)) * kx).ToString(inv),
			["y_vel_min"] = ((.6f + speedSpread * NoitaRandom.EngineUnit(ref random)) * ky).ToString(inv),
			["y_vel_max"] = ((1f + speedSpread * NoitaRandom.EngineUnit(ref random)) * ky).ToString(inv),
			["use_material_inventory"] = "1", ["emit_real_particles"] = "1",
		};
		if (B("leak_gently", true))
			attrs["emit_only_if_there_is_space"] = "1";
		NoitaComponent leak = World.Factory.CreateComponent("ParticleEmitterComponent", attrs);
		leak.Set("mMaterialInventoryMax", max);
		if (leak is ParticleEmitterBehaviour emitter && NaturalPropState.IsWorldOwned(Entity))
			emitter.InventoryOrigin = TerrainProtection.OriginOf(Entity);
		World.AddComponent(Entity, leak);
		// The native pass registers the emitter before returning from the damage message.
		leak.EnsureAdded();
	}

	/// <summary>kill_when_empty: each update a 15-in-101 chance that a drained inventory kills its entity.</summary>
	public override void Update()
	{
		if (!B("kill_when_empty"))
			return;
		// The native pass advances the shared stream before it checks the remaining stock.
		int roll = World is SpellWorld runtime ? runtime.RollEngine15() % 101 : Main.rand.Next(101);
		if (roll >= 15 || (int)Total() >= 1)
			return;
		if (Entity.First<MortalBehaviour>() is { } mortal)
			mortal.Die(DepletionOrigin);
		else {
			World.SendDeath(Entity);
			World.Kill(Entity);
		}
	}

	// The native pass handles the death message while the bottle and the responsible entity are still registered.
	public override void OnDeathMessage()
	{
		if (AuthoredBottleWorld is { } world) FinishDeathSpill(world);
	}

	public override void OnEntityDeath()
	{
		SpillDeathInventory();
		Content.World.PotionThrowWorldEscrow.MarkSpent(Entity);
	}

	internal void SpillDeathInventory()
	{
		bool propane = Entity.FilePath == NaturalPropState.TankPath;
		FinishDeathSpill(propane ? World as TWorld : AuthoredBottleWorld, consumeNativeStock: propane);
	}

	// The installed flask variants inherit the same potion and body components as potion.xml.
	private TWorld AuthoredBottleWorld => Entity is { Parent: null, Host: null, World: TWorld world } &&
		Entity.First("PotionComponent", includeDisabled: true) != null && Entity.First<PhysicsBodyBehaviour>(includeDisabled: true) != null &&
		!ThrownFromPlayerInventory && !NaturalPropState.IsWorldOwned(Entity) && !Content.World.PotionThrowWorldEscrow.IsManagedBody(Entity) ? world : null;

	private void FinishDeathSpill(TWorld nativeWorld, bool consumeNativeStock = false)
	{
		if (_nativeDeathSpillDelivered || !Entity.DeathSent || !B("on_death_spill") || !Cells.Matter.Active ||
			!Objects.TryGetValue(Bag, out var bag))
			return;
		if (!EnemyDeathMatterRules.AllowsDeathInventorySpill(NoitaWorldConfig.EnemyDeathMatter, TerrainProtection.IsNoitaEnemy(Entity))) {
			_nativeDeathSpillDelivered = true;
			bag.Clear();
			return;
		}
		using var origin = Core.Cells.CellOrigin.Enter((byte)(Core.Cells.CellOrigin.Flags | (Entity.First<MortalBehaviour>()?.DeathOrigin ?? 0)));
		float coefficient = F("death_throw_particle_velocity_coeff", 1);
		if (nativeWorld != null) {
			_nativeDeathSpillDelivered = true;
			SpillNativeInventory(nativeWorld, bag, coefficient);
			if (!consumeNativeStock) return;
		}
		else
			Spill(NoitaScale.ToWorld(Entity), coefficient, bag, global::NoitaWorld.Content.World.NaturalWaterBarrel.IsOwned(Entity));
		bag.Clear();
		Content.World.PotionThrowWorldEscrow.MarkSpent(Entity);
	}

	private void SpillNativeInventory(TWorld world, Dictionary<string, object> amounts, float coefficient)
	{
		var source = world.Get(Entity.First<MortalBehaviour>()?.DeathResponsibleId ?? 0);
		bool hasLiveResponsible = source is { Dying: false } && !world.IsMarkedForRemoval(source);
		var box = Entity.First("HitboxComponent");
		var min = new Vec2(box?.F("aabb_min_x", -2) ?? -2, box?.F("aabb_min_y", -2) ?? -2);
		var max = new Vec2(box?.F("aabb_max_x", 2) ?? 2, box?.F("aabb_max_y", 2) ?? 2);
		var ejection = new InventoryDeathEjection(new(Entity.X, Entity.Y), min, max, coefficient);
		var appearance = new CellParticles.EmitterAppearance(0, false, false, false, -1, false, UseConstructorGrid: true);
		var rules = Cells.MatterSystem.Rules;
		var ordered = amounts.Select(pair => (Name: pair.Key, Material: Cells.Matter.Id(pair.Key), Amount: ToDouble(pair.Value)))
			.Where(entry => entry.Material != 0 && entry.Amount > 0)
			.OrderBy(entry => rules.Defs[entry.Material].ThermalResolveOrder).ThenBy(entry => entry.Material).ToArray();
		ref uint random = ref world.EngineRandomState;
		foreach (var entry in ordered) {
			double amount = hasLiveResponsible ? entry.Amount * .5 : entry.Amount;
			int count = (int)Math.Min(20000, amount);
			if (hasLiveResponsible) {
				amounts[entry.Name] = amount;
				world.AddRandomStains(source, entry.Name, count);
			}
			for (int i = 0; i < count; i++) {
				var (position, velocity) = ejection.Sample(ref random);
				Cells.Matter.EmitOne(NoitaScale.ToWorld(position.X + .5f, position.Y + .5f),
					NoitaScale.VelToWorld(new(velocity.X, velocity.Y)), entry.Material, useMaterialAlpha: true,
					airForce: 1f, airScale: .0833f, bounces: true, thrown: true, emitter: appearance, inventorySpill: true);
			}
		}
	}

	internal static void Spill(Vector2 at, float throwCoeff, IEnumerable<KeyValuePair<string, object>> amounts, bool fromBarrel = false)
	{
		foreach (var (name, value) in amounts) {
			int n = (int)Math.Min(20000, ToFloat(value, 0));
			ushort m = Cells.Matter.Id(name);
			for (int i = 0; i < n && m != 0; i++)
				Cells.Matter.EmitOne(at + Main.rand.NextVector2Circular(3, 3) * NoitaScale.Px,
					Main.rand.NextVector2Circular(2, 2) * NoitaScale.Px * throwCoeff, m, false,
					barrelWater: fromBarrel && m == Cells.Matter.Id("water"), inventorySpill: true);
		}
	}
}
