using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>LooseGroundComponent cuts the installed collapse mask out of solid ground and gives it a falling body.</summary>
public sealed class LooseGroundBehaviour() : NoitaComponent("LooseGroundComponent"), IOrdered
{
	public int Order => 72;
	public static long DetachedPixels;
	public static int Chunks;
	private static readonly List<GroundBites.Bite> ScratchRemains = new();
	private static readonly List<Point> ScratchSettleTiles = new();
	public string LastAttempt { get; private set; } = "not updated";
	public int Attempts { get; private set; }

	private static ushort Material(int i, int j, Tile tile)
	{
		if (!tile.HasTile || tile.IsActuated || FusionMap.DropsInsteadOfMatter(tile.TileType)) return 0;
		if (NoitaTileKinds.IsNoitaTile(tile.TileType)) return NoitaTileData.MaterialAt(i, j);
		return GroundBites.Bitable(i, j, tile, out ushort material) ? material : (ushort)0;
	}

	public override void Update()
	{
		bool allowed = Authority.Write();
		if (Attempts++ == 0) LastAttempt = $"at ({Entity.X},{Entity.Y}), role={Authority.Role()}, write={allowed}, terrain={NoitaWorldConfig.TerrainDestruction}, physics={PhysicsSystem.World != null}";
		if (!allowed) return;
		if (!NoitaWorldConfig.TerrainDestruction || PhysicsSystem.World == null || World is not TWorld w ||
			I("chunk_count", -1) >= 0 && I("mChunkCount") >= I("chunk_count") || World.Random.Next() > F("probability")) return;
		float angle = (float)World.Random.NextRange(-F("chunk_max_angle", 0.7f), F("chunk_max_angle", 0.7f));
		float length = F("max_distance", 256);
		ulong Terrain(int i, int j) => WorldGen.InWorld(i, j, 10) && Material(i, j, Main.tile[i, j]) != 0
			? GroundBites.MaskOf(i, j, Main.tile[i, j]) : 0;
		var hit = GroundCollapse.Trace(new(Entity.X, Entity.Y), new(Entity.X + MathF.Sin(angle) * length, Entity.Y - MathF.Cos(angle) * length), Terrain);
		if (Attempts == 1) {
			var raw = GroundCollapse.Trace(new(Entity.X, Entity.Y), new(Entity.X, Entity.Y - length), (i, j) => WorldGen.InWorld(i, j, 10) ? GroundBites.MaskOf(i, j, Main.tile[i, j]) : 0);
			LastAttempt += $", ray={length}, max_durability={I("max_durability", int.MaxValue)}, hit={hit}, raw={raw}";
			if (raw is { } p) {
				int i = (int)p.X >> WorldScale.TileBits, j = (int)p.Y >> WorldScale.TileBits;
				Tile tile = Main.tile[i, j];
				LastAttempt += $", tile=({i},{j}) type={tile.TileType} solid={Main.tileSolid[tile.TileType]} frame={Main.tileFrameImportant[tile.TileType]} ore={FusionMap.DropsInsteadOfMatter(tile.TileType)} material={Material(i, j, tile)} chemistry={MatterSystem.MaterialOfTile(i, j, tile)}";
			}
		}
		if (hit == null || World.Random.Next() > F("chunk_probability")) return;
		string[] files = S("collapse_images").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		if (files.Length == 0) return;
		string file = World.Factory.ResolveVariant(World, files[World.Random.Next(0, files.Length - 1)]);
		var img = NoitaRuntime.Image(file);
		if (Attempts == 1) LastAttempt += $", mask={file} image={img != null}";
		if (img == null) return;
		var cutout = GroundCollapse.Cut(img, (int)hit.Value.X, (int)hit.Value.Y, (i, j) => {
			if (!WorldGen.InWorld(i, j, 10) || !TerrainProtection.CanDamageTile(i, j)) return 0;
			Tile tile = Main.tile[i, j];
			ushort material = Material(i, j, tile);
			if (material == 0) return 0;
			bool native = NoitaTileKinds.IsNoitaTile(tile.TileType);
			float durability = native ? MatterSystem.Rules.Durability[material] : Balance.TileDurability(i, j, tile);
			return GroundCollapse.Allowed(native, durability, F("max_durability", int.MaxValue),
				native || WorldGen.CanKillTile(i, j), native || Terraria.ModLoader.TileLoader.CanExplode(i, j)) ? GroundBites.MaskOf(i, j, tile) : 0;
		});
		if (Attempts == 1) LastAttempt += $", cut=({cutout.X},{cutout.Y}) tiles={cutout.Tiles.Count}";
		if (cutout.Tiles.Count == 0) return;
		int x0 = cutout.X, y0 = cutout.Y;
		bool[,] mask = cutout.Pixels;
		var rgba = new uint[img.Width * img.Height];
		for (int y = 0; y < img.Height; y++) for (int x = 0; x < img.Width; x++) {
			if (!mask[x, y]) continue;
			int wx = x0 + x, wy = y0 + y, i = wx >> WorldScale.TileBits, j = wy >> WorldScale.TileBits;
			int bit = (wy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (wx & WorldScale.TileMask);
			Tile tile = Main.tile[i, j];
			ushort material = Material(i, j, tile);
			uint color = NoitaTileData.VisualAt(i, j) is { } visual ? visual[bit] : MatterRenderer.AverageColor(material);
			rgba[y * img.Width + x] = color | 0xFF000000;
		}
		int detailed = 0;
		ScratchRemains.Clear();
		ScratchSettleTiles.Clear();
		foreach (var (at, cut) in cutout.Tiles) {
			ushort material = Material(at.x, at.y, Main.tile[at.x, at.y]);
			var bite = GroundBites.Take(at.x, at.y, cut, ref detailed);
			bite.Material = material;
			ScratchRemains.Add(bite);
			ScratchSettleTiles.Add(new Point(at.x, at.y));
			DetachedPixels += System.Numerics.BitOperations.PopCount(bite.Taken);
		}
		GroundBites.SettleTiles(ScratchSettleTiles);
		GroundBites.Scatter(ScratchRemains, blasted: false);
		ScratchRemains.Clear();
		ScratchSettleTiles.Clear();
		var entity = w.Register(new NoitaEntity { X = x0, Y = y0 });
		w.AddComponent(entity, new FallingGround(mask, rgba) { SourceFile = Entity.FilePath, Material = "concrete_collapsed", DamagesPlayer = true, CellReactions = false });
		w.Activate(entity);
		// Noita shakes the camera by 2–10 at the collapse
		Cosmetics.Shake(NoitaScale.ToWorld(hit.Value.X, hit.Value.Y), 2f + 8f * (float)World.Random.Next());
		Set("mChunkCount", I("mChunkCount") + 1);
		Chunks++;
	}
}

public sealed partial class FallingGround : NoitaComponent, IEntityDrawable, IOrdered
{
	private bool[,] _mask;
	private uint[] _rgba;
	/// <summary>The colours as the piece was made, kept from the first stain or scorch on (null till then).</summary>
	private uint[] _made;
	private RuntimeImage _image;

	public FallingGround(bool[,] mask, Color[] colors) : this(mask, Array.ConvertAll(colors, c => c.PackedValue)) { }

	/// <summary>A piece from its pixels and their colours (packed RGBA, row by row).</summary>
	public FallingGround(bool[,] mask, uint[] rgba, NormalImageSurface surface = null, uint[] made = null) : base("FallingGround")
	{
		_mask = mask;
		_rgba = rgba;
		_made = made == null ? null : (uint[])made.Clone();
		Surface = surface;
		_image = new RuntimeImage(mask.GetLength(0), mask.GetLength(1), rgba, surface);
	}

	/// <summary>Its pixels and colours now, for the stash and the world save (<see cref="BodyKeep"/>).</summary>
	public bool[,] Mask => _mask;
	public uint[] Pixels => _rgba;
	internal uint[] MadeColours => _made;
	public NormalImageSurface Surface { get; private set; }
	public byte NormalFlags { get; init; }
	public uint NormalColor { get; init; }
	internal NormalBodyStyle NormalStyle => new(_body?.GetAngularVelocity() ?? Spin, NormalFlags, NormalColor, Characters: CharacterVisibility);
	public Body Body => _body;
	internal void Cleaned() => _body = null;
	public ulong CreatedTick { get; private set; }
	/// <summary>Authoritative world frame from which corpse auto-despawn counts (refreshed while held or raised).</summary>
	internal long DespawnAnchorFrame { get; set; }

	public string SourceFile { get; init; } = "";
	/// <summary>A death-generated corpse or its fragments; sprite corpses keep their actual atlas path as the source.</summary>
	public bool IsCorpse { get; init; }
	/// <summary>Listed ragdolls use native group -1; retained through cutting and current-format saves.</summary>
	public short CollisionGroup { get; init; }
	/// <summary>The material of a piece cut off a body (characters stand on it as on the body, <see cref="BodyContacts.Carries"/>); collapsed ground uses concrete_collapsed.</summary>
	private string _material = "";
	public string Material { get => _material; init => _material = value; }
	private ushort[] _pixelMaterials;
	public ushort[] PixelMaterials { get => _pixelMaterials; init => _pixelMaterials = value; }
	/// <summary>The physics bridge self-reaction gate, inherited by cuts; LooseGround clears it at creation.</summary>
	public bool CellReactions { get; init; } = true;
	public bool RetainedSleepConversion { get; init; }
	internal MatterClearance SourceClearance { get; init; }
	internal ushort MaterialAt(int x, int y) => PixelMaterials?[y * Mask.GetLength(0) + x] ?? Matter.Id(Material);
	public byte Origin { get; init; }
	internal bool EnvironmentSource { get; init; }
	internal Guid NaturalRoot { get; init; }
	internal double? RetainedGravity { get; init; }
	internal double? RetainedLinearDamping { get; init; }
	/// <summary>LooseGround creation's bridge birth mark. New fragments do not inherit it.</summary>
	public bool DamagesPlayer { get; init; }
	/// <summary>
	/// Explicitly supplied durability; -1 uses <see cref="Material"/>.
	/// </summary>
	public int Hardness { get; init; } = -1;
	/// <summary>
	/// Explicitly supplied durability of each pixel (row by row, as <see cref="Pixels"/>), so a blast breaks
	/// the cells it can and leaves the harder ones; null: <see cref="Hardness"/> for all.
	/// </summary>
	public int[] PixelHardness { get; init; }
	/// <summary>Explicitly supplied hp of each pixel (as <see cref="PixelHardness"/>), which a blast's rays spend themselves on; null: its material's.</summary>
	private int[] _pixelHp;
	public int[] PixelHp { get => _pixelHp; init => _pixelHp = value; }
	/// <summary>Which kept piece it is (0: none), for the joints between the pieces of a wreck (<see cref="BodyKeep"/>).</summary>
	public int Key { get; set; }
	/// <summary>Its kept joints whose other piece is not back in the world yet (<see cref="BodyKeep.Restore"/>).</summary>
	public System.Collections.Generic.List<BodyKeep.PieceJoint> PendingJoints { get; } = new();
	/// <summary>The picture's pixel at the body origin, and how the body starts: a piece broken off a body keeps its turn and motion.</summary>
	public Vector2 Pivot { get; init; }
	public float Angle { get; init; }
	public Vector2 Velocity { get; init; }
	public float Spin { get; init; }
	/// <summary>The body's angular damping, including listed joints and automatic main-body damping.</summary>
	public float AngularDamping { get; init; }
	/// <summary>The actual retained body's state, independent of its material's static-type marker.</summary>
	public BodyType InitialType { get; init; } = BodyType.Dynamic;
	public bool InitiallyAwake { get; init; } = true;
	public bool SleepingAllowed { get; init; } = true;
	public int Order => 36;
	public bool Glow => false;
	private readonly BodyMaterialCharacters _characters = new();
	private NormalBodyVisibility CharacterVisibility {
		get { if (PixelMaterials == null) return null; _characters.Update(Mask, PixelMaterials, EdibleRagdolls.IsCorpse(this)); return _characters.Visibility; }
	}
	private bool CarriesCharacters {
		get { if (PixelMaterials == null) return !EdibleRagdolls.IsCorpse(this) && BodyContacts.Carries(Material);
			_characters.Update(Mask, PixelMaterials, EdibleRagdolls.IsCorpse(this)); return _characters.Any; }
	}
	private void RefreshCharacters()
	{
		if (_body == null || _world == null) return;
		if (PixelMaterials == null) {
			_world.SetCharacterImages(_body, CarriesCharacters ? new[] { (Mask, Pivot.X, Pivot.Y) } : Array.Empty<(bool[,], float, float)>());
			return;
		}
		_characters.Update(Mask, PixelMaterials, EdibleRagdolls.IsCorpse(this));
		_world.SetCharacterImages(_body, new[] { (_characters.Mask, Pivot.X, Pivot.Y) });
	}
	private Body _body;
	private PhysicsWorld _world;
	internal Body ReleaseBody() { Body body = _body; _body = null; return body; }
	internal void AdoptBody(Body body) => _body = body;
	public override void OnAdded()
	{
		using var origin = Core.Cells.CellOrigin.Enter(Origin);
		if (EnvironmentSource) TerrainProtection.MarkEnvironment(Entity);
		TerrainProtection.Inherit(Entity, null);
		CreatedTick = Main.GameUpdateCount;
		DespawnAnchorFrame = World?.Frame ?? (long)Main.GameUpdateCount;
		if (IsCorpse && World is TWorld hostWorld)
			hostWorld.TrackCorpse(this);
		_world = PhysicsSystem.World;
		if (_body != null) {
			_body.SetUserData(Entity);
			Entity.Rotation = _body.GetAngle();
			RefreshCharacters();
			return; // Ownership transfer preserves the actual fixtures, joints, motion and damping.
		}
		var (friction, restitution) = _world?.Surface(Matter.Id(Material)) ?? (PhysicsWorld.DefaultFriction, PhysicsWorld.DefaultRestitution);
		_body = _world?.CreateBody(_mask, Pivot.X, Pivot.Y, Entity.X, Entity.Y, Angle, InitialType,
			density: BodyCellRule.FixtureDensity(BodyRig.DensityOf(Matter.Id(Material))), friction: friction, restitution: restitution,
			userData: Entity, carries: CarriesCharacters, group: CollisionGroup);
		if (_body != null) BodyRig.SetCollisionFilter(_body, Material, null);
		BodyCells.ObserveMaterial(_body, Matter.Id(Material), RetainedSleepConversion);
		Entity.Rotation = Angle;
		_body?.SetLinearVelocity(new System.Numerics.Vector2(Velocity.X, Velocity.Y) / PhysicsWorld.PxPerMeter);
		_body?.SetAngularVelocity(Spin);
		_body?.SetAngularDamping(AngularDamping);
		_body?.SetGravityScale(RetainedGravity ?? BodyRig.GravityScaleOf(Material));
		if (RetainedLinearDamping is { } linearDamping) _body?.SetLinearDampling(linearDamping);
		_body?.SetSleepingAllowed(SleepingAllowed);
		_body?.SetAwake(InitiallyAwake);
		RefreshCharacters();
	}
	/// <summary>
	/// The piece keeps only these of its pixels (a blast took the others, <see cref="BodyDamage"/>): its body and picture are
	/// made again from them, as a body's are.
	/// </summary>
	public void Keep(bool[,] pixels)
	{
		bool[,] before = _mask;
		var rgba = new uint[_rgba.Length];
		int w = pixels.GetLength(0);
		for (int y = 0; y < pixels.GetLength(1); y++)
			for (int x = 0; x < w; x++)
				if (pixels[x, y])
					rgba[y * w + x] = _rgba[y * w + x];
				else if (_made != null)
					_made[y * w + x] = 0;
		_mask = pixels;
		BodyCells.ImageChanged(_body, this, before, pixels);
		if (PixelMaterials != null) {
			bool found = false;
			for (int y = 0; y < pixels.GetLength(1) && !found; y++) for (int x = 0; x < w; x++)
				if (pixels[x, y]) { _material = MatterSystem.Rules.Table.Name(MaterialAt(x, y)); found = true; break; }
		}
		_rgba = rgba;
		BodyCells.ObserveMaterial(_body, Matter.Id(Material));
		Surface = Surface?.Keep(pixels);
		_image?.Dispose();
		_image = new RuntimeImage(w, pixels.GetLength(1), rgba, Surface);
		if (_body != null)
			_world?.Reshape(_body, new[] { (pixels, Pivot.X, Pivot.Y, CarriesCharacters) }, group: CollisionGroup,
				material: (BodyCellRule.FixtureDensity(BodyRig.DensityOf(Matter.Id(Material))),
					_world.Surface(Matter.Id(Material)).friction, _world.Surface(Matter.Id(Material)).restitution));
		RefreshCharacters();
	}
	/// <summary>
	/// Gives the pixel (ix, iy) the colour <paramref name="next"/> makes of (its colour as made, its colour now), as a body
	/// cell takes a stain or scorch in Noita's grid; true when it changed (the picture is made again by <see cref="Redraw"/>).
	/// </summary>
	public bool Recolour(int ix, int iy, Func<uint, uint, uint> next)
	{
		int k = iy * _mask.GetLength(0) + ix;
		bool normal = Surface?.Encoded(k) == true;
		uint shown = normal ? Surface.Colors[k] : _rgba[k], now = next(_made?[k] ?? shown, shown);
		if (now == shown)
			return false;
		RememberMade();
		if (normal) Surface.Colors[k] = now;
		else _rgba[k] = now;
		return true;
	}

	private void RememberMade()
	{
		if (_made != null) return;
		_made = (uint[])_rgba.Clone();
		if (Surface != null)
			for (int i = 0; i < _made.Length; i++) if (Surface.Encoded(i)) _made[i] = Surface.Colors[i];
	}

	/// <summary>The picture made again from the pixels' colours now.</summary>
	public void Redraw()
	{
		_image?.Dispose();
		_image = new RuntimeImage(_mask.GetLength(0), _mask.GetLength(1), _rgba, Surface);
	}
	internal void ChangeMaterial(int x, int y, ushort material, uint colour)
	{
		int width = Mask.GetLength(0), k = y * width + x;
		if (_pixelMaterials == null) { _pixelMaterials = new ushort[Mask.Length]; Array.Fill(_pixelMaterials, Matter.Id(Material)); }
		if (_pixelHp == null) {
			_pixelHp = new int[Mask.Length];
			for (int i = 0; i < _pixelHp.Length; i++) _pixelHp[i] = MatterSystem.Rules.Hp[_pixelMaterials[i]];
		}
		_pixelMaterials[k] = material; _pixelHp[k] = MatterSystem.Rules.Hp[material];
		if (PixelHardness != null) PixelHardness[k] = MatterSystem.Rules.Durability[material];
		RememberMade(); _made[k] = _rgba[k] = colour;
		if (Surface != null) {
			if (MatterSystem.Rules.NormalMapped[material]) Surface.Normals[k >> 3] |= (byte)(1 << (k & 7));
			else Surface.Normals[k >> 3] &= (byte)~(1 << (k & 7));
			Surface.Colors[k] = colour;
		}
		_characters.Invalidate();
	}
	internal void CommitMaterialChanges() { BodyCells.MaterialChanged(_body, Mask, MaterialAt); RefreshCharacters(); }

	public override void Update()
	{
		if (_body == null) return;
		var p = _body.GetPosition() * PhysicsWorld.PxPerMeter;
		Entity.X = p.X; Entity.Y = p.Y; Entity.Rotation = _body.GetAngle();
	}
	/// <summary>Its picture is made at run time: remote clients get the pixels once (<see cref="RuntimeImage"/>) and stand on it.</summary>
	public void Draw(IDrawTarget target, float intensity)
	{
		if (_image != null && Surface != null)
			target.NormalBodyTexture(_image, NoitaScale.ToWorld(Entity), Entity.Rotation, Pivot, new Vector2(NoitaScale.Px), Color.White * intensity,
				true, CarriesCharacters,
				NormalBodyVisual.At(NormalStyle, _body, NoitaScale.ToWorld(Entity), Entity.Rotation, Mask));
		else if (_image != null)
			target.BodyTexture(_image, NoitaScale.ToWorld(Entity), Entity.Rotation, Pivot, new Vector2(NoitaScale.Px), Color.White * intensity, true,
				solid: CarriesCharacters);
	}
	public override void OnUnloaded() { if (_body != null) _world?.Destroy(_body); _body = null; _image?.Dispose(); _image = null; }
	public override void OnEntityDeath() => OnUnloaded();
}
