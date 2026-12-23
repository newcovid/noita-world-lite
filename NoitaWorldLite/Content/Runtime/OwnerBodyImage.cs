using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;
/// <summary>The source image, physical mask and pixel state of one fixture image. Its rendered position and
/// worker cells use the same double-precision body. No official component or texture is mutated.</summary>
internal sealed class OwnerBodyImage : NoitaComponent, IEntityDrawable
{
	[Flags]
	private enum ImageSource : byte { Reactions = 1, Loose = 2, LooseSurface = 4, MixedMaterials = 8, Corpse = 16, Potion = 32, BridgeMaterial = 64, CasterSlot = 128 }
	internal readonly Body Body;
	internal readonly bool[, ] Mask;
	private readonly bool _baseCarries;
	internal readonly Vector2 Pivot;
	internal readonly RigidCell[] Pixels;
	private readonly uint[] _rgba;
	private uint[] _made;
	private readonly NormalImageSurface _surface;
	private readonly byte _flags;
	private readonly uint _tint;
	private string _material;
	private ImageSource _source;
	private ushort[] _materials;
	private uint _potionColour;
	private readonly BodyMaterialCharacters _characters = new();
	internal ushort StainMaterial { get; private set; }
	internal ushort ImpactMaterial { get; private set; }
	internal byte Origin { get; private set; }
	internal short CasterSlot { get; private set; } = -1;
	internal ushort[] PixelMaterials => _materials;
	internal bool Loose => (_source & ImageSource.Loose) != 0;
	internal bool IsCorpse => (_source & ImageSource.Corpse) != 0;
	private Dictionary<int, CastEventKey> _cracks;
	private BodyFirePixels _fire;
	private RuntimeImage _image;
	private bool _dirty;
	internal bool Presented { get; private set; }
	public bool Glow => false;
	internal bool HasGlow { get; private set; }

	private OwnerBodyImage(Body body, int width, int height, Vector2 pivot, bool carries, byte flags, uint tint) : base("CastBodyImage")
	{
		Body = body;
		Pivot = pivot;
		_baseCarries = carries;
		_flags = flags;
		_tint = tint;
		Mask = new bool[width, height];
		Pixels = new RigidCell[width * height];
		_rgba = new uint[Pixels.Length];
		_surface = NormalImageSurface.Plain(Pixels.Length);
	}

	internal static void WriteImages(BinaryWriter w, Body b, uint actor)
	{
		if (BodyDamage.OwnerOf(b)is not { } owner)
		{
			w.Write(0);
			return;
		}

		w.Write(owner.Id);
		List<PhysicsBodyApi.Root> roots = null;
		for (int i = 0; i < owner.Components.Count; i++) {
			if (owner.Components[i] is not PhysicsBodyBehaviour component) continue;
			bool handle = PhysicsBodyApi.RootBody(owner, component) == b, applies = component.OwnedBody == b;
			if (!handle && !applies) continue;
			int rank = i + (component.TypeName == "PhysicsBody2Component" ? PhysicsBodyApi.FirstPrivate : 0);
			(roots ??= new()).Add(new(component.Id, rank, handle, applies, component.LuaOriginPivot));
		}
		w.Write(owner.World is TWorld formal ? formal.IslandBodyHandle(b, roots != null || b.GetJointList() != null) : 0);
		w.Write7BitEncodedInt(roots?.Count ?? 0);
		if (roots != null) foreach (var root in roots) {
			w.Write(root.Component); w.Write(root.Rank); w.Write(root.Handle); w.Write(root.Applies);
			w.Write(root.OriginPivot.X); w.Write(root.OriginPivot.Y);
		}
		bool ownBirth = Content.Multiplayer.CastPredictionBridge.TryKey(owner, out var birth) && birth.Cast.ActorSession == actor;
		w.Write(ownBirth);
		if (ownBirth) {
			birth.Write(w);
			w.Write(Slot(owner, b));
		}
		w.Write(owner.PersistentId.ToByteArray());
		Protocol.Text(w, owner.FilePath ?? "");
		w.Write(owner.Host != null);
		w.Write(owner.First<MortalBehaviour>()is { Armed: true, Dead: false });
		var rig = BodyRig.Of(owner);
		w.Write(rig == null || rig.Root == b);
		w.Write(rig == null || owner.Components.OfType<PhysicsBodyBehaviour>().Any(c => (c.TypeName == "PhysicsBody2Component" ? rig.Root : c.OwnedBody) == b) ||
			owner.Components.OfType<PhysicsImageShapeBehaviour>().Any(s => s.LuaAdded && s.Body == b));
		var shapes = BodyDamage.Shapes(owner, b).ToArray();
		var hp = BodyDamage.Pixels(owner, b, MatterSystem.Rules).ToDictionary(p => p.mask, p => p.cell);
		var loose = owner.First<FallingGround>();
		if (loose?.Body == b && loose.Mask is { } mask)
		{
			short casterSlot = ResolveLooseCasterSlot(owner, loose);
			w.Write7BitEncodedInt(1);
			Write(mask, loose.Material, loose.Pivot, loose.MaterialAt, (x, y) => loose.Pixels[y * mask.GetLength(0) + x], (x, y) =>
			{
				int i = y * mask.GetLength(0) + x;
				return loose.Surface?.Encoded(i) == true ? loose.Surface.Colors[i] : null;
			}, loose.MadeColours is { } made ? (x, y) => made[y * mask.GetLength(0) + x] : null,
				hp[mask], loose.FirePixels, loose.Origin, (loose.CellReactions ? ImageSource.Reactions : 0) | ImageSource.Loose |
				(loose.Surface != null ? ImageSource.LooseSurface : 0) | (loose.PixelMaterials != null ? ImageSource.MixedMaterials : 0) |
				(EdibleRagdolls.IsCorpse(loose) ? ImageSource.Corpse : 0), BodyContacts.Carries(loose.Material), loose.NormalFlags, loose.NormalColor,
				casterSlot: casterSlot);
			return;
		}

		w.Write7BitEncodedInt(shapes.Length);
		foreach (var(shape, mask2, pivot, material)in shapes)
		{
			var style = shape.NormalStyle(b);
			Write(mask2, material, pivot, shape.MaterialAt, shape.SourceColour, (x, y) => shape.NormalMappedAt(x, y) ? shape.ShownColour(x, y) : null,
				shape.HasRecolouredPixels ? shape.MadeColour : null, hp[mask2], shape.FirePixels, TerrainProtection.OriginOf(owner),
				(shape.B("update_body", true) ? ImageSource.Reactions : 0) | (shape.PixelMaterials != null ? ImageSource.MixedMaterials : 0) |
				(owner.First("PotionComponent") is { } potion && !potion.B("never_color") ? ImageSource.Potion : 0),
				BodyContacts.Carries(material), style.Flags, style.Color, shape.BridgeMaterial);
		}

		void Write(bool[, ] pixels, string material, Vector2 pivot, Func<int, int, ushort> mat, Func<int, int, uint> rgba, Func<int, int, uint?> albedo,
			Func<int, int, uint> made, Func<int, int, (int hp, int durability)> resistance, BodyFirePixels fire, byte origin, ImageSource source, bool carries, byte flags, uint tint, ushort? bridge = null, short casterSlot = -1)
		{
			int width = pixels.GetLength(0), height = pixels.GetLength(1);
			if (width <= 0 || height <= 0 || pixels.Length > 1024 * 1024)
				throw new InvalidDataException("rigid image size");
			Protocol.Text(w, material ?? "");
			w.Write7BitEncodedInt(width);
			w.Write7BitEncodedInt(height);
			w.Write(pivot.X);
			w.Write(pivot.Y);
			w.Write(origin);
			if (bridge is ushort m && m != Matter.Id(material)) source |= ImageSource.BridgeMaterial;
			if (casterSlot >= 0) source |= ImageSource.CasterSlot;
			w.Write((byte)source);
			w.Write(carries);
			w.Write(flags);
			w.Write(tint);
			if ((source & ImageSource.Potion) != 0) w.Write(NormalBodyVisual.Albedo(owner, material));
			if ((source & ImageSource.BridgeMaterial) != 0) w.Write(bridge.Value);
			if ((source & ImageSource.CasterSlot) != 0) w.Write(casterSlot);
			byte[] burning = fire.Pack(pixels);
			w.Write7BitEncodedInt(burning.Length);
			w.Write(burning);
			for (int y = 0; y < height; y++)
				for (int x = 0; x < width; x++)
				{
					w.Write(pixels[x, y]);
					if (!pixels[x, y])
						continue;
					w.Write(mat(x, y));
					uint raw = rgba(x, y);
					w.Write(raw);
					var normal = albedo(x, y);
					uint shown = normal ?? raw, original = made?.Invoke(x, y) ?? shown;
					bool stained = original != shown;
					w.Write((byte)((normal.HasValue ? 1 : 0) | (stained ? 2 : 0)));
					if (normal.HasValue)
						w.Write(normal.Value);
					if (stained)
						w.Write(original);
					var(health, hardness) = resistance(x, y);
					w.Write(health);
					w.Write(hardness);
				}
		}
	}

	private static short ResolveLooseCasterSlot(NoitaEntity owner, FallingGround loose)
	{
		if (owner == null || loose == null || loose.IsCorpse || EdibleRagdolls.IsCorpse(loose) ||
			owner.HasTag("corpse") || owner.HasTag("necromancy_corpse") ||
			TerrainProtection.FromEnemy(owner) || TerrainProtection.HasEnvironmentTag(owner))
			return -1;
		if (owner.World is TWorld hostWorld) {
			return BodyCharacterContacts.TryGetFallingGroundCaster(owner, out int casterId, requireDamagesPlayer: false) &&
				hostWorld.Get(casterId) is PlayerProxy proxy &&
				proxy.Player.whoAmI >= 0 && proxy.Player.whoAmI < Terraria.Main.maxPlayers
				? (short)proxy.Player.whoAmI
				: (short)-1;
		}
		if (owner.World is OwnerSpellWorld localWorld) {
			int slot = Damage.OwnerSlot(owner);
			if (slot < 0 && localWorld.Caster is { PlayerActor: true } caster)
				slot = caster.HostSlot;
			return slot >= 0 && slot < Terraria.Main.maxPlayers ? (short)slot : (short)-1;
		}
		return -1;
	}

	internal static int Slot(NoitaEntity entity, Body body)
	{
		if (BodyRig.Of(entity) is { } rig)
			foreach (var (id, member) in rig.Bodies) if (member == body) return id;
		int ordinal = 0;
		foreach (var part in entity.Components) {
			if (part is not PhysicsBodyBehaviour physical) continue;
			if (physical.OwnedBody == body) return ordinal;
			ordinal++;
		}
		return 0;
	}

	internal static OwnerBodyImage Read(BinaryReader r, Body body)
	{
		string materialName = Protocol.Text(r);
		int width = IslandSolver.Count(r, 4096), height = IslandSolver.Count(r, 4096);
		if (width == 0 || height == 0 || (long)width * height > 1024 * 1024)
			throw new InvalidDataException("rigid image size");
		Vector2 pivot = new(r.ReadSingle(), r.ReadSingle());
		byte origin = r.ReadByte();
		var source = (ImageSource)r.ReadByte();
		bool carries = r.ReadBoolean();
		var image = new OwnerBodyImage(body, width, height, pivot, carries, r.ReadByte(), r.ReadUInt32()) {
			_source = source, _material = materialName, StainMaterial = Matter.Id(materialName), Origin = origin
		};
		if ((source & ImageSource.Potion) != 0) image._potionColour = r.ReadUInt32();
		image.ImpactMaterial = (source & ImageSource.BridgeMaterial) != 0 ? r.ReadUInt16() : image.StainMaterial;
		if (image.ImpactMaterial >= MatterSystem.Rules.Table.Count) throw new InvalidDataException("rigid bridge material");
		if ((source & ImageSource.CasterSlot) != 0) {
			short casterSlot = r.ReadInt16();
			if (casterSlot < 0 || casterSlot >= Terraria.Main.maxPlayers) throw new InvalidDataException("rigid image caster slot");
			image.CasterSlot = casterSlot;
		}
		if ((source & ImageSource.MixedMaterials) != 0) image._materials = new ushort[width * height];
		int fireBytes = IslandSolver.Count(r, 4 + 8 * width * height);
		if (fireBytes > r.BaseStream.Length - r.BaseStream.Position)
			throw new InvalidDataException("rigid image fire payload");
		byte[] burned = r.ReadBytes(fireBytes);
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
			{
				if (!r.ReadBoolean())
					continue;
				int i = y * width + x;
				image.Mask[x, y] = true;
				ushort material = r.ReadUInt16();
				if (image._materials != null) image._materials[i] = material;
				uint raw = image._rgba[i] = r.ReadUInt32();
				if (material >= MatterSystem.Rules.Table.Kind.Length)
					throw new InvalidDataException("rigid image material");
				byte appearance = r.ReadByte();
				if (appearance > 3) throw new InvalidDataException("rigid image colour flags");
				uint shown = raw;
				if ((appearance & 1) != 0)
				{
					image.HasGlow = true;
					image._surface.Normals[i >> 3] |= (byte)(1 << (i & 7));
					shown = image._surface.Colors[i] = r.ReadUInt32();
				}
				if ((appearance & 2) != 0) {
					image.RememberMade();
					image._made[i] = r.ReadUInt32();
				} else if (image._made != null) image._made[i] = shown;

				image.Pixels[i] = new(material, shown, origin)
				{
					Reactions = (source & ImageSource.Reactions) != 0,
					IsStatic = body.Type() == BodyType.Static,
					PixelHp = r.ReadInt32(),
					PixelDurability = r.ReadInt32()
				};
			}

		var fires = image._fire = BodyFirePixels.Unpack(burned, image.Mask);
		for (int i = 0; i < image.Pixels.Length; i++)
			if (image.Pixels[i] is { } pixel)
			{
				var fire = fires.Cell(i, pixel.Material, pixel.Colour, origin, MatterSystem.Rules);
				pixel.Fire = fire.Fire;
				image.HasGlow |= pixel.Fire.Burning;
				pixel.FireByDefault = fire.FireByDefault;
			}

		return image;
	}

	internal void Separate(Body body, string source)
	{
		var pieces = PhysicsWorld.SplitGridBody(Mask);
		BodyDamage.RetainStaticPiece(body, _material, pieces);
		int width = Mask.GetLength(0), height = Mask.GetLength(1);
		if (pieces.Count > 1) {
			var hp = new int[Pixels.Length]; var hardness = new int[Pixels.Length]; var material = new ushort[Pixels.Length];
			for (int i = 0; i < Pixels.Length; i++) {
				if (Pixels[i] is not { } pixel) continue;
				hp[i] = pixel.PixelHp; hardness[i] = pixel.PixelDurability; material[i] = pixel.Material;
				_fire.Cell(i, pixel.Material, pixel.Colour, pixel.Origin, MatterSystem.Rules).Fire = pixel.Fire;
			}
			BodyDamage.Fall(body, pieces, width, height, (x, y) => _rgba[y * width + x], source, _material, -1,
				Pivot, hardness, hp, surface: _surface, style: new(body.GetAngularVelocity(), _flags, _tint),
				made: _made, pixelMaterials: material, firePixels: _fire);
		}
		var keep = pieces.Count == 0 ? null : pieces[0].mask;
		for (int i = 0; i < Pixels.Length; i++) {
			if (Pixels[i] is not { Removed: false } p || keep?[i % width, i / width] == true) continue;
			p.Removed = true;
			Refresh(i);
		}
	}

	internal bool Refresh(int i)
	{
		var pixel = Pixels[i];
		if (pixel.Removed)
		{
			_cracks?.Remove(i);
			_characters.Invalidate();
			Mask[i % Mask.GetLength(0), i / Mask.GetLength(0)] = false;
			_rgba[i] = 0;
			_surface.Colors[i] = 0;
			_surface.Normals[i >> 3] &= (byte)~(1 << (i & 7));
		}
		else if ((_materials?[i] ?? StainMaterial) != pixel.Material) {
			// The worker converted this source pixel in place. The formal shape/loose component
			// records fresh material colour and resistance here, before a later stain or hit.
			if (_materials == null) { _materials = new ushort[Pixels.Length]; Array.Fill(_materials, StainMaterial); }
			_materials[i] = pixel.Material;
			_cracks?.Remove(i);
			_characters.Invalidate();
			var rules = MatterSystem.Rules;
			bool loose = (_source & ImageSource.Loose) != 0;
			bool normal = rules.NormalMapped[pixel.Material] && (loose ? (_source & ImageSource.LooseSurface) != 0 :
				rules.Table.Kind[pixel.Material] == CellKind.Solid);
			uint made = !normal || loose ? pixel.Colour : (_source & ImageSource.Potion) != 0 ? _potionColour : rules.Table.Color[pixel.Material];
			if (made != pixel.Colour) RememberMade();
			if (_made != null) _made[i] = made;
			_rgba[i] = pixel.Colour;
			_surface.Colors[i] = normal ? pixel.Colour : 0;
			if (normal) _surface.Normals[i >> 3] |= (byte)(1 << (i & 7));
			else _surface.Normals[i >> 3] &= (byte)~(1 << (i & 7));
			HasGlow |= normal;
			pixel.PixelHp = rules.Hp[pixel.Material]; pixel.PixelDurability = rules.Durability[pixel.Material];
			_dirty = true;
			return true;
		}
		else {
			if (ShownAt(i) == pixel.Colour) return false;
			RememberMade();
			if (_surface.Encoded(i)) _surface.Colors[i] = pixel.Colour;
			else _rgba[i] = pixel.Colour;
		}
		_dirty = true;
		return false;
	}

	private void UpdateCharacters() => _characters.Update(Mask, _materials, (_source & ImageSource.Corpse) != 0);
	internal bool Carries {
		get {
			if (_materials == null) return _baseCarries && (_source & ImageSource.Corpse) == 0;
			UpdateCharacters(); return _characters.Any;
		}
	}
	internal bool[,] CharacterMask {
		get { if (_materials == null) return Mask; UpdateCharacters(); return _characters.Mask; }
	}

	private uint ShownAt(int i) => _surface.Encoded(i) ? _surface.Colors[i] : _rgba[i];
	internal uint MadeAt(int i) => _made?[i] ?? ShownAt(i);
	internal bool Cracked(int i) => Pixels[i] is { Removed: false } p && p.PixelHp < (p.Material != 0 ? MatterSystem.Rules.Hp[p.Material] : 100);
	internal void ReadCrack(int i, CastEventKey key)
	{
		if (_cracks != null && _cracks.TryGetValue(i, out var prior)) OwnerCastReconciliation.Link(prior, key);
	}
	internal void Crack(int i, CastEventKey key)
	{
		if (Pixels[i] is not { Removed: false } p) return;
		ReadCrack(i, key);
		(_cracks ??= new())[i] = key;
		p.PixelHp--;
		Recolour(i, BodyPixels.CrackColour(p.Colour));
	}

	private void RememberMade()
	{
		if (_made != null) return;
		_made = (uint[])_rgba.Clone();
		for (int i = 0; i < _made.Length; i++)
			if (_surface.Encoded(i)) _made[i] = _surface.Colors[i];
	}

	internal bool Recolour(int i, uint now)
	{
		if (Pixels[i] is not { Removed: false, RemoveRequested: false } pixel || pixel.Colour == now) return false;
		pixel.Colour = now;
		Refresh(i);
		return true;
	}

	public void Draw(IDrawTarget target, float intensity)
	{
		if (OwnerCastRuntime.World?.Bodies.Present(Body) != true)
			return;
		if (!Ready())
			return;
		var pose = PhysicsWorld.ToPixelsPrecise(Body.GetPositionPrecise());
		var world = new Vector2((float)pose.X, (float)pose.Y) * NoitaScale.Px;
		float angle = Body.GetAngle();
		var style = new NormalBodyStyle(Body.GetAngularVelocity(), _flags, _tint, new(pose.X - world.X / NoitaScale.Px, pose.Y - world.Y / NoitaScale.Px, Body.GetAnglePrecise()));
		if (_materials != null) { UpdateCharacters(); style = style with { Characters = _characters.Visibility }; }
		target.NormalBodyTexture(_image, world, angle, Pivot, new(NoitaScale.Px), Color.White * intensity, true, Carries, style);
		Presented = true;
	}

	internal bool Ready()
	{
		if (_dirty)
		{
			_image?.Dispose();
			_image = null;
			_dirty = false;
		}

		_image ??= new RuntimeImage(Mask.GetLength(0), Mask.GetLength(1), _rgba, _surface);
		return _image.BodyTexture != null;
	}

	public override void OnUnloaded()
	{
		_image?.Dispose();
		_image = null;
	}
}
