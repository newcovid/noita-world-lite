using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>A reaction compiled to material ids: each input is a material id, or a tag (matches every material carrying it).</summary>
public sealed class CompiledReaction
{
	public ReactionDef Def;
	/// <summary>Per input slot: material id, or -1 - tagIndex for a tag, or int.MinValue for none.</summary>
	public int In1, In2, In3;
	/// <summary>Per output slot: material id, or -1 = keep the cell that matched the same-numbered input.</summary>
	public int Out1, Out2, Out3;
	/// <summary>Probability × 100 (0..10000), as Noita keeps it: checked against a roll of 0..10000.</summary>
	public int Prob;
	/// <summary>cosmetic_particle: the material of the visual particle a blob gives off at each cell it changes, 0 none.</summary>
	public ushort Cosmetic;
	/// <summary>A Terraria-only recipe whose outputs stay in the host's material table.</summary>
	public bool HostOverride;

	// The native pass compares the resolved record within one ordered pair.
	internal bool SameCandidate(CompiledReaction other, int first, int second)
	{
		var a = Def;
		var b = other.Def;
		return Prob == other.Prob && (Out1 < 0 ? first : Out1) == (other.Out1 < 0 ? first : other.Out1) &&
			(Out2 < 0 ? second : Out2) == (other.Out2 < 0 ? second : other.Out2) &&
			In3 == other.In3 && Out3 == other.Out3 && a.ReqLifetime == b.ReqLifetime &&
			a.BlobRadius1 == b.BlobRadius1 && a.BlobRadius2 == b.BlobRadius2 &&
			a.BlobRestrict1 == b.BlobRestrict1 && a.BlobRestrict2 == b.BlobRestrict2 &&
			a.DestroyLonely == b.DestroyLonely && a.Direction == b.Direction &&
			a.Entity == b.Entity && a.AudioVolume1 == b.AudioVolume1 && ReferenceEquals(a.Explosion, b.Explosion);
	}
}

/// <summary>Noita's material set compiled into a <see cref="CellMaterialTable"/> plus burning, freezing and reaction data.</summary>
public sealed class NoitaMaterials
{
	public const int None = int.MinValue;

	public readonly CellMaterialTable Table = new();
	public readonly List<MaterialDef> Defs = new() { null };
	public readonly Dictionary<string, int> TagIds = new(StringComparer.Ordinal);
	internal int NativeCount { get; private set; }
	private sealed record BuildInput(List<MaterialDef> Materials, List<ReactionDef> Reactions, FusionSpec Fusion, Func<string, PngImage> Image, NoitaVfs Assets, uint? Seed = null);
	private PngImage[] _creationMasks;
	internal PngImage[] Textures { get; private set; }
	internal MaterialSurfaceEffect[] SurfaceEffects { get; private set; }
	internal MaterialVegetation[] Vegetation { get; private set; }
	internal SpriteDef LoadVegetation(string file) => _input.Assets is { } assets ? SpriteDef.Load(assets, file) : null;
	private readonly BuildInput _input;
	internal uint? WorldSeed => _input.Seed;
	private FungalMaterialProfiles _fungal;
	private NoitaMaterials(BuildInput input) => _input = input;

	internal ushort SourceOf(ushort slot) => _fungal?.SourceOf(slot) ?? slot;
	internal ushort EffectiveOf(ushort slot) => _fungal?.EffectiveOf(slot) ?? slot;
	internal ushort FungalSlotOf(ushort source) => _fungal?.Slot(source) ?? source;
	internal bool IsFungalSlot(ushort slot) => _fungal != null && slot >= _fungal.Count;
	internal int FungalAliasCount => _fungal?.AliasCount ?? 0;
	internal bool HasFungalProfiles => _fungal is { AliasCount: > 0 };
	internal bool IsShiftedOutput(int literal) => literal > 0 && _fungal?.Shifted((ushort)literal) == true;
	internal bool MatchesReactionInput(int input, ushort slot) => input >= 0 ? input == EffectiveOf(slot) : Matches(input, slot);
	internal int FungalReactionOutput(int literal, ushort current)
	{
		if (literal < 0 || literal == EffectiveOf(current)) return -1;
		return FungalSlotOf((ushort)literal);
	}
	internal bool ExtendsFungalProfiles(NoitaMaterials previous) => _fungal != null && ReferenceEquals(_input, previous._input) &&
		(previous._fungal == null ? _fungal.Count == previous.Table.Count : _fungal.Extends(previous._fungal));
	/// <summary>Tag bitset per material: tag t is bit t of Tags[id * TagWords + t / 64].</summary>
	public ulong[] Tags = Array.Empty<ulong>();
	public int TagWords { get; private set; } = 1;

	public ushort[] FastFlags;
	public const ushort FlagRigid = 1;
	public const ushort FlagStatic = 2;
	public const ushort FlagSand = 4;
	public const ushort FlagSlime = 8;
	public const ushort FlagLiquidClass = 16;
	public const ushort FlagBurnable = 32;
	public const ushort FlagRequiresOxygen = 64;
	public const ushort FlagOnFireByDefault = 128;
	public const ushort FlagIsBox2D = 256;

	public bool[] Burnable, OnFireByDefault, RequiresOxygen, IsBox2D;
	/// <summary>CellData admits this material to the DamageModel fire scan and counts it twice.</summary>
	public bool[] AlwaysIgnitesDamageModel;
	internal bool[] LavaSoundMaterial;
	/// <summary>
	/// Conducts electricity (Noita's CellData.electrical_conductivity as the engine fills it): a liquid that isn't a
	/// sand conducts unless its own element says 0 (oil, glue); anything else only when its definition says 1, its own
	/// or its parent's (metals, gold and silver sand, wet wood).
	/// </summary>
	public bool[] Conductive;
	/// <summary>Noita's liquid cell class (cell_type liquid: liquids, powders and static ground alike) and its liquid_sand.</summary>
	public bool[] LiquidCell, Sand;
	/// <summary>liquid_sand_never_box2d: a resting sand of it is never solid to rigid bodies (concrete sand, fungi).</summary>
	public bool[] SandNeverBox2D;
	// The native pass treats any nonzero platform_type (including the default -1) as a blocking sand platform.
	internal bool[] ProjectileSandPlatform;
	/// <summary>A conducting liquid that isn't a sand: electricity flows through it (the walker's flow mode).</summary>
	public bool[] ConductiveLiquid;
	public ushort[] WarmthMeltsTo, ColdFreezesTo, OnFireConvertTo, SolidBreakTo;
	/// <summary>warmth_melts_chance_rev / cold_freezes_chance_rev (default 100): a biome's melt or freeze chance U is out of this + 1.</summary>
	public short[] WarmthMeltsChanceRev, ColdFreezesChanceRev;
	/// <summary>
	/// fire_hp: a burning cell burns out with chance 1 / (fire_hp + 1) per update (default 0, at once); −1 never burns out.
	/// </summary>
	public int[] FireHp;
	/// <summary>temperature_of_fire (default 10) as the signed byte a cell keeps it in.</summary>
	public sbyte[] TemperatureOfFire;
	/// <summary>
	/// autoignition_temperature (default 100): a fire of any temperature lights the cell with chance (100 − this) / 101.
	/// generates_flames (default 30) and generates_smoke (default 0): percent per update a burning cell puts a flame or
	/// smoke in one of the three cells above it.
	/// </summary>
	public byte[] AutoignitionTemperature, GeneratesFlames, GeneratesSmoke, Durability;
	/// <summary>Optional explicit Terraria pickaxe gate per material (-1 = derive from <see cref="Durability"/> in <see cref="LooseDig.PickFor"/>).</summary>
	public int[] ExplicitPickPower;
	/// <summary>Material emission strength and packed RGBA override. A zero override uses the resolved cell colour.</summary>
	public ushort[] Glow;
	public uint[] GlowColor;
	/// <summary>Graphics.normal_mapped: solid physics-image R/G store a planar normal instead of display RGB.</summary>
	public bool[] NormalMapped;
	/// <summary>Graphics.fire_colors_index, default zero: row of colors_lava.bmp for a burning non-fire cell.</summary>
	public int[] FireColorIndex;
	private const int MaxEncodedGlow = 4 * byte.MaxValue;

	/// <summary>on_fire_flame_material (fire) and on_fire_smoke_material (smoke): what burning puts out, and what a cell burns out into.</summary>
	public ushort[] FlameMaterial, SmokeMaterial;
	/// <summary>
	/// Noita's CellData.hp (100 when unset): what an explosion's ray spends on a cell of it and how strong a ray must be to
	/// break or throw it (<see cref="CellWorld.Explode(Blast, ushort, int, bool, Func{int, int, bool}, bool)"/>).
	/// </summary>
	public int[] Hp;
	/// <summary>crackability: a cell of it with more than 0 is one the crack walker cracks (<see cref="CrackWalker"/>; Noita tests only &gt; 0).</summary>
	public bool[] Crackable;
	/// <summary>
	/// Stains on cells (<see cref="CellStains"/>): liquid_stains (how a moving cell of it recolours a neighbour, 0 none),
	/// liquid_stains_self (it stains cells of its own material too), liquid_stains_custom_color (packed, 0 = its own
	/// colour) and stainable (default 1: others may stain it).
	/// </summary>
	public byte[] LiquidStains;
	public bool[] StainsSelf, Stainable;
	public uint[] StainColor;
	/// <summary>Has an ExplosionConfig: while burning it may explode (chance from cell_explosion_damage_required).</summary>
	public bool[] ExplodesWhenBurnt;
	public float[] ExplosionDamageRequired;
	/// <summary>cell_explosion_power (default 1): sets the radius of the explosion a burning cell makes.</summary>
	public float[] ExplosionPower;
	/// <summary>
	/// The rest of the ExplosionConfig's cell_explosion_* fields a rigid body's hit reads: radius_min (default 5),
	/// radius_max (150), velocity_min (0), probability (0).
	/// </summary>
	public float[] ExplosionRadiusMin, ExplosionRadiusMax, ExplosionVelocityMin, ExplosionProbability;
	/// <summary>solid_on_collision_explode and solid_go_through_sand: a rigid body of it explodes on a hit / goes through sand.</summary>
	public bool[] CollisionExplode, GoThroughSand;
	/// <summary>Contact output, cosmetic splash multiplier, and whole-body conversion fields in CellData.</summary>
	public ushort[] CollisionMaterial;
	public float[] CollisionSplashPower;
	public bool[] CollisionConvert;
	/// <summary>solid_gravity_scale (default 1): the gravity scale of a rigid body made of it (potion glass 1.3, the sun gems 0).</summary>
	public float[] GravityScale;
	/// <summary>
	/// solid_friction and solid_restitution (CellData defaults 0.3 and 0.2, a child copies its parent's): the friction
	/// and restitution of the Box2D fixtures of a rigid body made of it, and of the terrain its cells make.
	/// </summary>
	public float[] Friction, Restitution;

	/// <summary>
	/// The radius of a burning cell's explosion, as Noita writes it into the material's explosion config before queueing
	/// it: sqrt(cell_explosion_power × (0.75 + 0.5 × a roll in [0, 1))), at most 150.
	/// </summary>
	public static float BurnExplosionRadius(float power, float roll) => Math.Min(150f, MathF.Sqrt(power * (0.75f + 0.5f * roll)));
	/// <summary>
	/// Reactions per (material a, material b) pair with a as input 1 and b as input 2 (entries r + 1). Null = none. A
	/// reaction is checked from its input-1 cell: Noita keeps its per-material bounds over the reactions a material is
	/// input 1 of.
	/// </summary>
	public int[][] Pairs, FastPairs;
	/// <summary>
	/// Highest probability × 100 among the normal, fast and requirement reactions a material is input 1 of: a roll above
	/// it skips the check.
	/// </summary>
	public int[] NormalMax, FastMax, RequirementMax;
	internal int[] HostPairMax;
	/// <summary>ReqReaction rules per input-1 material (fire when no neighbour matches input 2).</summary>
	public int[][] Requirements;

	public CompiledReaction[] Reactions = Array.Empty<CompiledReaction>();
	/// <summary>Reactions in which a material can be input 1 / input 2 (indices into <see cref="Reactions"/>).</summary>
	public int[][] AsInput1, AsInput2;

	public ushort Id(string name) => Table.Id(name);

	/// <summary>RGB for Noita's separate emission texture. The bloom pass scales this quarter-range value by four.</summary>
	public uint EncodeGlow(ushort material, uint cellColor)
	{
		uint color = GlowColor[material] != 0 ? GlowColor[material] : cellColor;
		// The original cell blitter truncates the scaled channels and keeps the separate shading flags out of RGB. Source
		// opacity does not attenuate the emitted colour.
		float weight = (Glow[material] / 255f) * 0.25f;
		uint r = (uint)((color & 0xFF) * weight);
		uint g = (uint)((color >> 8 & 0xFF) * weight);
		uint b = (uint)((color >> 16 & 0xFF) * weight);
		return r | g << 8 | b << 16;
	}

	private static uint ReadGlowColor(string hex)
	{
		hex = hex.Trim();
		if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			hex = hex[2..];
		// Preserve literal zero as the native sentinel and accept either hexadecimal spelling from materials.xml.
		return MaterialsXml.ArgbHexToRgba(hex.PadLeft(8, '0'), 0);
	}

	/// <summary>Does a reaction (normal or fast) take these two materials, either as input 1?</summary>
	public bool Reacts(int a, int b)
	{
		int n = Table.Count;
		return Pairs[a * n + b] != null || Pairs[b * n + a] != null || FastPairs[a * n + b] != null || FastPairs[b * n + a] != null;
	}

	public bool HasTag(int material, int tag) => tag >= 0 && (Tags[material * TagWords + (tag >> 6)] >> (tag & 63) & 1UL) != 0;

	public bool HasTag(int material, string tag) => TagIds.TryGetValue(tag, out int t) && HasTag(material, t);

	/// <summary>Does material m match a compiled input (id, or tag)?</summary>
	public bool Matches(int input, int m) => input == None ? false : input >= 0 ? input == m : HasTag(m, -1 - input);

	/// <summary>Resting full blocks of these crystallize into Terraria tiles (from <see cref="FusionSpec.TileBound"/>).</summary>
	public bool[] TileBound;
	/// <summary>Terraria liquid a resting block of this material turns into (0 none, 1 water, 2 lava, 3 honey, 4 shimmer).</summary>
	public byte[] LiquidKind;
	/// <summary>Per Terraria liquid kind, the material it lifts into when Noita matter disturbs it (0 = never lifted).</summary>
	public ushort[] LiquidMaterial;
	/// <summary>Protected host liquids (e.g. Terraria Shimmer) that converters, eaters, and liquid-destroying blasts cannot convert or destroy.</summary>
	public bool[] ProtectedLiquid;

	public bool IsProtectedLiquid(ushort material) =>
		ProtectedLiquid != null && material != 0 && material < ProtectedLiquid.Length && ProtectedLiquid[material];

	public bool IsProtectedHostLiquidKind(byte kind) =>
		LiquidMaterial != null && kind != 0 && kind < LiquidMaterial.Length && IsProtectedLiquid(LiquidMaterial[kind]);

	/// <summary>A reaction's percent × 100, as Noita parses it (probability="0.3" → 30).</summary>
	private static int ProbOf(float percent) => percent <= 0 ? 0 : Math.Clamp((int)Math.Round(percent * 100), 1, 10000);

	public static NoitaMaterials Build(List<MaterialDef> defs, List<ReactionDef> reactions, FusionSpec fusion = null,
		Func<string, PngImage> image = null, NoitaVfs assets = null) => Build(new(defs, reactions, fusion ?? new(), image, assets), null);

	/// <summary>The native pass checks texture alpha before allocating a loose cell. Coordinates are world pixels.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal bool HasCreationMask(ushort material) => _creationMasks[material] != null;

	internal bool TextureAllowsCreation(ushort material, int x, int y)
	{
		if (_creationMasks[material] is not { } mask) return true;
		int tx = x % mask.Width, ty = y % mask.Height;
		return mask.Alpha(tx < 0 ? tx + mask.Width : tx, ty < 0 ? ty + mask.Height : ty) != 0;
	}

	// The native passes sample the installed material texture in its own pixel coordinates.
	internal uint ParticleColour(ushort material, int x, int y)
	{
		if (Textures[material] is not { } texture) return Table.Color[material];
		int tx = x % texture.Width, ty = y % texture.Height;
		return texture.GetPixel(tx < 0 ? tx + texture.Width : tx, ty < 0 ? ty + texture.Height : ty);
	}

	/// <summary>Compiles the ordered material and reaction profiles from the installed baseline.</summary>
	internal NoitaMaterials WithFungalProfiles(FungalMaterialProfiles fungal) => Build(_input, fungal);

	internal NoitaMaterials WithWorldSeed(uint seed) => _input.Seed == seed ? this : Build(_input with { Seed = seed }, null);

	private static NoitaMaterials Build(BuildInput input, FungalMaterialProfiles fungal)
	{
		var nm = new NoitaMaterials(input);
		var (defs, reactions, fusion, image, assets, seed) = input;
		// air keeps id 0; Noita's "air" material is the empty cell
		foreach (MaterialDef d in defs) {
			if (d.Name == "air")
				continue;
			CellKind kind = d.Kind;
			string color = d.Graphics?.Attribute("color")?.Value ?? d.S("wang_color");
			ushort id = nm.Table.Add(d.Name, kind, d.F("density", 1), (byte)Math.Clamp(d.F("liquid_viscosity", 50), 0, 255),
				d.F("liquid_gravity", 0.5f), (ushort)Math.Clamp(d.F("lifetime"), 0, 60000), MaterialsXml.ArgbHexToRgba(color),
				d.F("liquid_flow_speed", 0.9f), d.F("liquid_damping", 0.8f));
			CellMaterialTable tb = nm.Table;
			tb.Sand[id] = d.S("cell_type", "liquid") == "liquid" && d.B("liquid_sand");
			tb.Rigid[id] = d.IsBox2D;
			tb.Static[id] = d.B("liquid_static") && !d.IsBox2D;
			tb.Slime[id] = d.B("liquid_slime");
			tb.Sticks[id] = (byte)Math.Clamp(d.F("liquid_sticks_to_ceiling"), 0, 255);
			tb.GasSpeed[id] = (byte)Math.Clamp(d.F("gas_speed", 50), 0, 255);
			tb.GasUp[id] = (byte)Math.Clamp(d.F("gas_upwards_speed", 100), 0, 255);
			tb.GasSide[id] = (byte)Math.Clamp(d.F("gas_horizontal_speed", 100), 0, 255);
			tb.GasDown[id] = (byte)Math.Clamp(d.F("gas_downwards_speed", 90), 0, 255);
			nm.Defs.Add(d);
		}
		nm.NativeCount = nm.Table.Count;
		var synthetic = new List<MaterialDef>();
		Dictionary<int, int> explicitPicks = null;
		HashSet<int> protectedLiquids = null;
		foreach (FusionSpec.Synthetic s in fusion.SyntheticMaterials) {
			if (nm.Table.Has(s.Name))
				continue;
			MaterialDef parent = s.Parent == null ? null : defs.Find(d => d.Name == s.Parent);
			if (parent != null) {
				var d = new MaterialDef { Name = s.Name, Parent = parent.Name, InheritReactions = true, Graphics = parent.Graphics, Explosion = parent.Explosion };
				foreach (var (k, v) in parent.Attr)
					d.Attr[k] = v;
				d.Attr["name"] = s.Name;
				if (s.Conductive.HasValue) {
					d.Attr["electrical_conductivity"] = s.Conductive.Value ? "1" : "0";
					d.Own.Add("electrical_conductivity");
				}
				if (s.Glow > 0)
					d.Attr["gfx_glow"] = s.Glow.ToString(System.Globalization.CultureInfo.InvariantCulture);
				d.Tags.UnionWith(parent.Tags);
				if (s.DropTags != null)
					d.Tags.ExceptWith(s.DropTags);
				d.Attr["tags"] = string.Join(",", d.Tags);
				d.Stains.AddRange(parent.Stains);
				d.Ingestion.AddRange(parent.Ingestion);
				ushort copyId = nm.Table.AddCopy(s.Name, nm.Id(parent.Name));
				nm.Defs.Add(d);
				synthetic.Add(d);
				if (s.PickPower.HasValue)
					(explicitPicks ??= new())[copyId] = s.PickPower.Value;
				if (s.ProtectedLiquid)
					(protectedLiquids ??= new()).Add(copyId);
				continue;
			}
			ushort id = nm.Table.Add(s.Name, s.Kind, s.Density, color: s.Color);
			var plain = new MaterialDef { Name = s.Name };
			plain.Attr["burnable"] = "0";
			plain.Attr["requires_oxygen"] = "0";
			// its cell class as Noita encodes it (a fusion block is static ground, shimmer a liquid)
			plain.Attr["cell_type"] = s.Kind switch { CellKind.Gas => "gas", CellKind.Fire => "fire", _ => "liquid" };
			if (s.Kind is CellKind.Solid or CellKind.Powder)
				plain.Attr["liquid_sand"] = "1";
			if (s.Kind == CellKind.Solid)
				plain.Attr["liquid_static"] = "1";
			if (s.Conductive.HasValue) {
				plain.Attr["electrical_conductivity"] = s.Conductive.Value ? "1" : "0";
				plain.Own.Add("electrical_conductivity");
			}
			if (s.Glow > 0)
				plain.Attr["gfx_glow"] = s.Glow.ToString(System.Globalization.CultureInfo.InvariantCulture);
			if (s.Durability != 0)
				plain.Attr["durability"] = s.Durability.ToString(System.Globalization.CultureInfo.InvariantCulture);
			if (s.Hp != 100)
				plain.Attr["hp"] = s.Hp.ToString(System.Globalization.CultureInfo.InvariantCulture);
			if (s.Tags is { Length: > 0 }) {
				foreach (string tag in s.Tags)
					if (!string.IsNullOrWhiteSpace(tag))
						plain.Tags.Add(tag);
				if (plain.Tags.Count > 0)
					plain.Attr["tags"] = string.Join(",", plain.Tags);
			}
			nm.Defs.Add(plain);
			if (s.PickPower.HasValue)
				(explicitPicks ??= new())[id] = s.PickPower.Value;
			if (s.ProtectedLiquid)
				(protectedLiquids ??= new()).Add(id);
		}
		int baseCount = nm.Table.Count;
		nm.AppendFungalProfiles(fungal);
		int n = nm.Table.Count;
		nm._creationMasks = new PngImage[n];
		nm.Textures = new PngImage[n];
		nm.SurfaceEffects = new MaterialSurfaceEffect[n];
		nm.Vegetation = new MaterialVegetation[n];
		foreach (var definition in nm.Defs.Skip(1))
			foreach (string t in ReactionVariants.FactoryTags(definition))
				nm.TagIds.TryAdd(t, nm.TagIds.Count);
		nm.TagWords = Math.Max(1, (nm.TagIds.Count + 63) / 64);
		nm.Tags = new ulong[n * nm.TagWords];
		nm.Burnable = new bool[n];
		nm.OnFireByDefault = new bool[n];
		nm.LavaSoundMaterial = new bool[n];
		nm.RequiresOxygen = new bool[n];
		nm.Conductive = new bool[n];
		nm.LiquidCell = new bool[n];
		nm.Sand = new bool[n];
		nm.SandNeverBox2D = new bool[n];
		nm.ProjectileSandPlatform = new bool[n];
		nm.ConductiveLiquid = new bool[n];
		nm.IsBox2D = new bool[n];
		nm.FireHp = new int[n];
		nm.WarmthMeltsTo = new ushort[n];
		nm.ColdFreezesTo = new ushort[n];
		nm.WarmthMeltsChanceRev = new short[n];
		nm.ColdFreezesChanceRev = new short[n];
		nm.OnFireConvertTo = new ushort[n];
		nm.SolidBreakTo = new ushort[n];
		nm.TemperatureOfFire = new sbyte[n];
		nm.AlwaysIgnitesDamageModel = new bool[n];
		nm.AutoignitionTemperature = new byte[n];
		nm.GeneratesFlames = new byte[n];
		nm.GeneratesSmoke = new byte[n];
		nm.FlameMaterial = new ushort[n];
		nm.SmokeMaterial = new ushort[n];
		nm.ExplodesWhenBurnt = new bool[n];
		nm.ExplosionDamageRequired = new float[n];
		nm.ExplosionPower = new float[n];
		nm.ExplosionRadiusMin = new float[n];
		nm.ExplosionRadiusMax = new float[n];
		nm.ExplosionVelocityMin = new float[n];
		nm.ExplosionProbability = new float[n];
		nm.CollisionExplode = new bool[n];
		nm.CollisionMaterial = new ushort[n];
		nm.CollisionSplashPower = new float[n];
		nm.CollisionConvert = new bool[n];
		nm.GoThroughSand = new bool[n];
		nm.GravityScale = new float[n];
		nm.Friction = new float[n];
		nm.Restitution = new float[n];
		nm.Glow = new ushort[n];
		nm.GlowColor = new uint[n];
		nm.NormalMapped = new bool[n];
		nm.FireColorIndex = new int[n];
		nm.Durability = new byte[n];
		nm.ExplicitPickPower = new int[n];
		Array.Fill(nm.ExplicitPickPower, -1);
		if (explicitPicks != null)
			foreach (var (pickId, power) in explicitPicks)
				nm.ExplicitPickPower[pickId] = power;
		nm.ProtectedLiquid = new bool[n];
		if (protectedLiquids != null)
			foreach (int protectedId in protectedLiquids)
				nm.ProtectedLiquid[protectedId] = true;
		nm.Hp = new int[n];
		nm.Crackable = new bool[n];
		nm.LiquidStains = new byte[n];
		nm.StainsSelf = new bool[n];
		nm.Stainable = new bool[n];
		nm.StainColor = new uint[n];
		ushort fire = nm.Id("fire"), smoke = nm.Id("smoke");
		for (int id = 1; id < n; id++) {
			MaterialDef d = nm.Defs[id];
			if (d.ParticleEffect is { } effect) nm.SurfaceEffects[id] = new(effect);
			if (assets != null && d.S("vegetation_sprite") is { Length: > 0 } plant) {
				nm.Vegetation[id] = new(plant, (int)d.F("vegetation_full_lifetime_growth"), d.B("vegetation_random_flip_x_scale"));
				nm.Table.UsesBirthFrame[id] = true;
			}
			if (d.Graphics?.Attribute("texture_file")?.Value is { Length: > 0 } file) {
				nm.Textures[id] = image?.Invoke(file);
				if (d.B("cell_holes_in_texture")) nm._creationMasks[id] = nm.Textures[id];
			}
			foreach (string t in ReactionVariants.FactoryTags(d)) {
				int ti = nm.TagIds[t];
				nm.Tags[id * nm.TagWords + (ti >> 6)] |= 1UL << (ti & 63);
			}
			nm.Burnable[id] = d.B("burnable");
			nm.OnFireByDefault[id] = d.B("on_fire");
			nm.AlwaysIgnitesDamageModel[id] = d.B("always_ignites_damagemodel");
			nm.LavaSoundMaterial[id] = d.S("audio_materialaudio_type") == "LAVA";
			nm.RequiresOxygen[id] = d.B("requires_oxygen", true);
			nm.LiquidCell[id] = d.S("cell_type", "liquid") == "liquid";
			nm.Sand[id] = nm.LiquidCell[id] && d.B("liquid_sand");
			nm.SandNeverBox2D[id] = d.B("liquid_sand_never_box2d");
			nm.ProjectileSandPlatform[id] = nm.Sand[id] &&
				(!int.TryParse(d.S("platform_type"), out int projectilePlatform) || projectilePlatform != 0);
			nm.Conductive[id] = Conducts(d, nm);
			nm.ConductiveLiquid[id] = nm.Conductive[id] && nm.LiquidCell[id] && !nm.Sand[id];
			nm.IsBox2D[id] = d.IsBox2D;
			nm.FireHp[id] = (int)Math.Clamp(d.F("fire_hp"), -1, 1e9f);
			nm.ColdFreezesTo[id] = nm.Id(d.S("cold_freezes_to_material"));
			nm.WarmthMeltsChanceRev[id] = (short)Math.Clamp(d.F("warmth_melts_chance_rev", 100), 0, short.MaxValue);
			nm.ColdFreezesChanceRev[id] = (short)Math.Clamp(d.F("cold_freezes_chance_rev", 100), 0, short.MaxValue);
			nm.OnFireConvertTo[id] = nm.Id(d.S("on_fire_convert_to_material"));
			nm.SolidBreakTo[id] = nm.Id(d.S("solid_break_to_type"));
			nm.TemperatureOfFire[id] = unchecked((sbyte)(int)d.F("temperature_of_fire", 10));
			nm.AutoignitionTemperature[id] = (byte)Math.Clamp(d.F("autoignition_temperature", 100), 0, 255);
			nm.GeneratesFlames[id] = (byte)Math.Clamp(d.F("generates_flames", 30), 0, 255);
			nm.GeneratesSmoke[id] = (byte)Math.Clamp(d.F("generates_smoke"), 0, 255);
			nm.FlameMaterial[id] = nm.Id(d.S("on_fire_flame_material")) is var fm and > 0 ? fm : fire;
			nm.SmokeMaterial[id] = nm.Id(d.S("on_fire_smoke_material")) is var sm and > 0 ? sm : smoke;
			nm.ExplodesWhenBurnt[id] = d.Explosion != null;
			nm.ExplosionDamageRequired[id] = float.TryParse((string)d.Explosion?.Attribute("cell_explosion_damage_required"),
				System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float req) ? req : 0;
			nm.ExplosionPower[id] = float.TryParse((string)d.Explosion?.Attribute("cell_explosion_power"),
				System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float power) ? power : 1;
			float Blast(string field, float otherwise) => float.TryParse((string)d.Explosion?.Attribute(field),
				System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) ? v : otherwise;
			nm.ExplosionRadiusMin[id] = Blast("cell_explosion_radius_min", 5);
			nm.ExplosionRadiusMax[id] = Blast("cell_explosion_radius_max", 150);
			nm.ExplosionVelocityMin[id] = Blast("cell_explosion_velocity_min", 0);
			nm.ExplosionProbability[id] = Blast("cell_explosion_probability", 0);
			nm.CollisionExplode[id] = d.B("solid_on_collision_explode");
			nm.CollisionMaterial[id] = nm.Id(d.S("solid_on_collision_material"));
			nm.CollisionSplashPower[id] = d.F("solid_on_collision_splash_power", 1);
			nm.CollisionConvert[id] = d.B("solid_on_collision_convert");
			nm.GoThroughSand[id] = d.B("solid_go_through_sand");
			nm.GravityScale[id] = d.F("solid_gravity_scale", 1);
			nm.Friction[id] = d.F("solid_friction", 0.3f);
			nm.Restitution[id] = d.F("solid_restitution", 0.2f);
			nm.Glow[id] = (ushort)Math.Clamp(d.F("gfx_glow"), 0, MaxEncodedGlow);
			nm.GlowColor[id] = ReadGlowColor(d.S("gfx_glow_color"));
			nm.NormalMapped[id] = d.Graphics?.Attribute("normal_mapped")?.Value is "1" or "true";
			nm.FireColorIndex[id] = int.TryParse((string)d.Graphics?.Attribute("fire_colors_index"),
				System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int fireRow) ? fireRow : 0;
			nm.Durability[id] = (byte)Math.Clamp(d.F("durability"), 0, 255);
			nm.Hp[id] = (int)Math.Clamp(d.F("hp", 100), 0f, 1e9f);
			nm.Crackable[id] = d.F("crackability") > 0;
			nm.LiquidStains[id] = (byte)Math.Clamp(d.F("liquid_stains"), 0, 255);
			nm.StainsSelf[id] = d.B("liquid_stains_self");
			nm.Stainable[id] = d.B("stainable", true);
			nm.StainColor[id] = d.S("liquid_stains_custom_color") is { Length: > 0 } sc ? MaterialsXml.ArgbHexToRgba(sc, 0) : 0;
		}

		// The native resolver writes the reverse link, then replaces this material's own melt target.
		foreach (int id in Enumerable.Range(1, baseCount - 1).OrderBy(id => nm.Defs[id].ThermalResolveOrder)) {
			MaterialDef d = nm.Defs[id];
			ushort frozen = nm.ColdFreezesTo[id];
			if (frozen != 0 && !d.B("cold_freezes_to_dont_do_reverse_reaction"))
				nm.WarmthMeltsTo[frozen] = (ushort)id;
			nm.WarmthMeltsTo[id] = nm.Id(d.S("warmth_melts_to_material"));
		}
		for (int id = baseCount; id < n; id++) {
			ushort effective = nm.EffectiveOf((ushort)id);
			nm.WarmthMeltsTo[id] = nm.WarmthMeltsTo[effective];
			nm.ExplicitPickPower[id] = nm.ExplicitPickPower[effective];
			nm.ProtectedLiquid[id] = nm.ProtectedLiquid[effective];
		}

		var compiled = new List<CompiledReaction>();
		var variants = ReactionVariants.Resolve(reactions, defs.Concat(synthetic));
		if (seed.HasValue) variants = variants.Concat(WorldAlchemy.Recipes(seed.Value));
		foreach (ReactionDef v in variants) {
			var c = new CompiledReaction {
				Def = v,
				In1 = nm.Input(v.In1), In2 = nm.Input(v.In2), In3 = nm.Input(v.In3),
				Prob = ProbOf(v.Probability),
			};
			if (c.In1 == None || c.In2 == None || v.In3 != null && c.In3 == None)
				continue;
			c.Out1 = nm.Output(v.Out1, v.In1);
			c.Out2 = nm.Output(v.Out2, v.In2);
			c.Out3 = v.In3 == null ? None : nm.Output(v.Out3, v.In3);
			c.Cosmetic = v.CosmeticParticle.Length > 0 ? nm.Id(v.CosmeticParticle) : (ushort)0;
			compiled.Add(c);
		}
		// fusion overrides go last; their pairs are filled exclusively below, from either side (Terraria's result where
		// the two meet, whichever cell is updating)
		int firstOverride = compiled.Count;
		foreach (FusionSpec.Override o in fusion.Overrides.SelectMany(o => new[] { o, new FusionSpec.Override(o.In2, o.In1, o.Out2, o.Out1, o.Probability) })) {
			// A replacement product can keep an unconditional authored cue for the same reactants in either order.
			float audio = reactions.FirstOrDefault(r => !r.IsRequirement && r.In3 == null && string.IsNullOrEmpty(r.Direction) &&
				(r.In1 == o.In1 && r.In2 == o.In2 || r.In1 == o.In2 && r.In2 == o.In1))?.AudioVolume1 ?? 0;
			var v = new ReactionDef { In1 = o.In1, In2 = o.In2, Out1 = o.Out1, Out2 = o.Out2, Probability = o.Probability, AudioVolume1 = audio };
			var c = new CompiledReaction {
				Def = v, In1 = nm.Input(v.In1), In2 = nm.Input(v.In2), In3 = None,
				Prob = ProbOf(v.Probability), HostOverride = true,
			};
			if (c.In1 == None || c.In2 == None)
				continue;
			c.Out1 = nm.Output(v.Out1, v.In1);
			c.Out2 = nm.Output(v.Out2, v.In2);
			c.Out3 = None;
			compiled.Add(c);
		}
		nm.TileBound = new bool[n];
		nm.LiquidMaterial = new ushort[8];
		nm.LiquidKind = new byte[n];
		foreach (string name in fusion.TileBound)
			if (nm.Id(name) is var tb and > 0)
				nm.TileBound[tb] = true;
		foreach (var (name, kind) in fusion.LiquidBound) {
			if (nm.Id(name) is var lb and > 0) {
				nm.LiquidKind[lb] = kind;
				if (kind > 0)
					nm.ProjectileSandPlatform[lb] = false;
				if (nm.LiquidMaterial[kind] == 0)
					nm.LiquidMaterial[kind] = lb;
			}
		}
		var pairs = new List<int>[n * n];
		var fastPairs = new List<int>[n * n];
		var reqs = new List<int>[n];
		nm.NormalMax = new int[n];
		Array.Fill(nm.NormalMax, 50);
		nm.HostPairMax = new int[n];
		nm.FastMax = new int[n];
		nm.RequirementMax = new int[n];
		for (int r = 0; r < firstOverride; r++) {
			CompiledReaction c = compiled[r];
			if (c.Def.IsRequirement) {
				for (int a = 1; a < baseCount; a++) {
					if (nm.Matches(c.In1, a)) {
						(reqs[a] ??= new()).Add(r);
						nm.RequirementMax[a] = Math.Max(nm.RequirementMax[a], c.Prob);
					}
				}
				continue;
			}
			List<int>[] table = c.Def.Fast ? fastPairs : pairs;
			int[] max = c.Def.Fast ? nm.FastMax : nm.NormalMax;
			for (int a = 0; a < baseCount; a++) {
				if (!nm.Matches(c.In1, a))
					continue;
				max[a] = Math.Max(max[a], c.Prob);
				for (int b = 0; b < baseCount; b++) {
					if (!nm.Matches(c.In2, b)) continue;
					var candidates = table[a * n + b] ??= new();
					bool duplicate = false;
					foreach (int ri in candidates)
						if (c.SameCandidate(compiled[ri - 1], a, b)) { duplicate = true; break; }
					if (!duplicate) candidates.Add(r + 1);
				}
			}
		}
		int afterOverrides = compiled.Count;
		nm.ReplayFungalChemistry(compiled, pairs, fastPairs, reqs, baseCount);
		for (int r = firstOverride; r < afterOverrides; r++) {
			CompiledReaction c = compiled[r];
			for (int a = 1; a < baseCount; a++) {
				if (!nm.Matches(c.In1, a))
					continue;
				for (int b = 1; b < baseCount; b++) {
					if (!nm.Matches(c.In2, b))
						continue;
					pairs[a * n + b] = new List<int> { r + 1 };
					fastPairs[a * n + b] = fastPairs[b * n + a] = null;
					nm.HostPairMax[a] = Math.Max(nm.HostPairMax[a], c.Prob);
				}
			}
		}
		nm.Reactions = compiled.ToArray();
		nm.Pairs = new int[n * n][];
		nm.FastPairs = new int[n * n][];
		for (int i = 0; i < pairs.Length; i++) {
			nm.Pairs[i] = pairs[i]?.ToArray();
			nm.FastPairs[i] = fastPairs[i]?.ToArray();
		}
		nm.Requirements = reqs.Select(l => l?.ToArray()).ToArray();
		for (int a = 1; a < n; a++) {
			if (nm.Table.Kind[a] is CellKind.Fire or CellKind.Gas) continue;
			for (int b = 0; b < n && !nm.Table.UsesBirthFrame[a]; b++) {
				int pair = a * n + b;
				nm.Table.UsesBirthFrame[a] = HasAgeGate(nm.Pairs[pair]) || HasAgeGate(nm.FastPairs[pair]);
			}
		}
		bool HasAgeGate(int[] candidates)
		{
			if (candidates != null)
				foreach (int k in candidates) if (compiled[k - 1].Def.ReqLifetime > 0) return true;
			return false;
		}
		var as1 = new List<int>[n];
		var as2 = new List<int>[n];
		for (int id = 1; id < baseCount; id++) {
			for (int r = 0; r < afterOverrides; r++) {
				if (nm.Matches(compiled[r].In1, id))
					(as1[id] ??= new()).Add(r);
				if (nm.Matches(compiled[r].In2, id))
					(as2[id] ??= new()).Add(r);
			}
		}
		nm.AsInput1 = as1.Select(l => l?.ToArray() ?? Array.Empty<int>()).ToArray();
		nm.AsInput2 = as2.Select(l => l?.ToArray() ?? Array.Empty<int>()).ToArray();
		var fastFlags = new ushort[n];
		var tbl = nm.Table;
		for (int i = 0; i < n; i++) {
			ushort f = 0;
			if (tbl.Rigid[i]) f |= FlagRigid;
			if (tbl.Static[i]) f |= FlagStatic;
			if (tbl.Sand[i]) f |= FlagSand;
			if (tbl.Slime[i]) f |= FlagSlime;
			if (!tbl.Rigid[i] && tbl.Kind[i] is CellKind.Liquid or CellKind.Powder or CellKind.Solid) f |= FlagLiquidClass;
			if (nm.Burnable[i]) f |= FlagBurnable;
			if (nm.RequiresOxygen[i]) f |= FlagRequiresOxygen;
			if (nm.OnFireByDefault[i]) f |= FlagOnFireByDefault;
			if (nm.IsBox2D[i]) f |= FlagIsBox2D;
			fastFlags[i] = f;
		}
		nm.FastFlags = fastFlags;
		return nm;
	}

	private void ReplayFungalChemistry(List<CompiledReaction> compiled, List<int>[] pairs, List<int>[] fastPairs,
		List<int>[] requirements, int baseCount)
	{
		if (_fungal is not { AliasCount: > 0 }) return;
		int stride = Table.Count;
		var normal = new Dictionary<ushort, List<int>[]>();
		var fast = new Dictionary<ushort, List<int>[]>();
		for (int i = 0; i < _fungal.AliasCount; i++) {
			FungalMaterialAlias alias = _fungal.Alias(i);
			ushort source = alias.Source, target = SourceOf(alias.CopiedSlot);
			var variants = new Dictionary<(int Entry, int Neighbor), int>();
			int Rewrite(int material) => material == target ? source : material;
			List<int>[] CopyRow(List<int>[] table, Dictionary<ushort, List<int>[]> rows)
			{
				rows.TryGetValue(target, out var previous);
				var row = new List<int>[baseCount];
				for (int b = 0; b < baseCount; b++) {
					var entries = previous == null ? table[target * stride + b] : previous[b];
					if (entries == null) continue;
					var copy = new List<int>(entries.Count);
					foreach (int entry in entries) {
						var r = compiled[entry - 1];
						int first = r.In1 >= 0 ? r.In1 : target;
						int second = r.In2 >= 0 ? r.In2 : b;
						var key = (entry, second);
						if (!variants.TryGetValue(key, out int rewritten)) {
							int BindTag(string text, int fallback)
							{
								if (text == null || fallback >= 0) return fallback;
								if (r.In1 < 0 && text == r.Def.In1) return first;
								return r.In2 < 0 && text == r.Def.In2 ? second : fallback;
							}
							compiled.Add(new() {
								Def = r.Def, Prob = r.Prob, Cosmetic = (ushort)Rewrite(r.Cosmetic),
								In1 = Rewrite(first), In2 = Rewrite(second), In3 = Rewrite(BindTag(r.Def.In3, r.In3)),
								Out1 = Rewrite(BindTag(r.Def.Out1, r.Out1)), Out2 = Rewrite(BindTag(r.Def.Out2, r.Out2)),
								Out3 = Rewrite(BindTag(r.Def.Out3, r.Out3)),
							});
							rewritten = compiled.Count;
							variants.Add(key, rewritten);
						}
						copy.Add(rewritten);
					}
					row[b] = copy;
				}
				return row;
			}
			// The original rewrites only the self column from the literal target's current lists.
			normal[source] = CopyRow(pairs, normal);
			fast[source] = CopyRow(fastPairs, fast);
			int slot = baseCount + i;
			NormalMax[slot] = NormalMax[alias.Effective];
			FastMax[slot] = FastMax[alias.Effective];
			RequirementMax[slot] = RequirementMax[alias.Effective];
			requirements[slot] = requirements[alias.Effective];
		}
		// Lookup uses both effective IDs. A canonical self can be a protected host material and keeps its stock lists.
		Project(pairs, normal);
		Project(fastPairs, fast);
		void Project(List<int>[] table, Dictionary<ushort, List<int>[]> rows)
		{
			for (int a = 0; a < stride; a++) {
				ushort effective = EffectiveOf((ushort)a);
				List<int>[] row = null;
				if (a >= baseCount) rows.TryGetValue(effective, out row);
				for (int b = a < baseCount ? baseCount : 0; b < stride; b++) {
					ushort neighbor = EffectiveOf((ushort)b);
					table[a * stride + b] = row == null ? table[effective * stride + neighbor] : row[neighbor];
				}
			}
		}
	}

	private void AppendFungalProfiles(FungalMaterialProfiles profiles)
	{
		if (profiles == null) return;
		if (profiles.Count != Table.Count)
			throw new ArgumentException("Fungal profiles use a different baseline material table", nameof(profiles));
		_fungal = profiles.Copy();
		for (int index = 0; index < _fungal.AliasCount; index++) {
			var alias = _fungal.Alias(index);
			if (alias.Source >= NativeCount || _fungal.SourceOf(alias.CopiedSlot) >= NativeCount)
				throw new ArgumentException("Fungal profiles require native material slots", nameof(profiles));
			MaterialDef source = Defs[alias.Source], target = Defs[alias.Effective];
			string name = FormattableString.Invariant($"@fungal/{index}/{source.Name}/{target.Name}");
			if (Table.Has(name)) throw new ArgumentException("Duplicate fungal material name", nameof(profiles));
			Table.AddCopy(name, alias.Effective);
			var definition = new MaterialDef {
				Name = name, Parent = target.Parent, InheritReactions = target.InheritReactions,
				Graphics = target.Graphics, Explosion = target.Explosion,
			};
			foreach (var (key, value) in target.Attr) definition.Attr.Add(key, value);
			definition.Attr["name"] = name;
			if (source.Attr.TryGetValue("wang_color", out var wang)) definition.Attr["wang_color"] = wang;
			else definition.Attr.Remove("wang_color");
			definition.Own.UnionWith(target.Own);
			definition.Tags.UnionWith(target.Tags);
			definition.Stains.AddRange(target.Stains);
			definition.Ingestion.AddRange(target.Ingestion);
			definition.OtherWangColors.AddRange(source.OtherWangColors);
			Defs.Add(definition);
		}
	}

	/// <summary>
	/// electrical_conductivity as Noita's material parser fills it: a child starts from its parent's value, a liquid that
	/// isn't a sand is made conductive, and the element's own attribute has the last word (oil and glue say 0).
	/// </summary>
	private static bool Conducts(MaterialDef d, NoitaMaterials nm, int depth = 0)
	{
		bool c = false;
		if (d.Parent != null && depth < 16 && nm.Id(d.Parent) is var p and > 0)
			c = Conducts(nm.Defs[p], nm, depth + 1);
		if (d.S("cell_type", "liquid") == "liquid" && !d.B("liquid_sand"))
			c = true;
		if (d.Own.Contains("electrical_conductivity"))
			c = d.B("electrical_conductivity");
		return c;
	}

	private int Input(string s)
	{
		if (string.IsNullOrEmpty(s))
			return None;
		if (s.StartsWith('[') && s.EndsWith(']'))
			return TagIds.TryGetValue(s, out int t) ? -1 - t : None;
		if (s == "air")
			return 0;
		ushort id = Id(s);
		return id == 0 ? None : id;
	}

	/// <summary>Output: a material name, "air" (0), or a tag meaning "keep what matched this slot".</summary>
	private int Output(string s, string input)
	{
		if (string.IsNullOrEmpty(s) || (s.StartsWith('[') && s.EndsWith(']')))
			return -1;
		if (s == "air")
			return 0;
		ushort id = Id(s);
		return id == 0 ? -1 : id;
	}
}
