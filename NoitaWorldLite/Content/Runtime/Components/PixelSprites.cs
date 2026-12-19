using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// PixelSpriteComponent (Noita's PixelSprite): an image of pixels drawn as a sprite with its anchor pixel
/// (anchor_x, anchor_y) at the entity, made of the component's material (default wood_loose). Its pixels are not
/// cells: fire, chemistry and characters don't touch them and the grid's rays go through. A blast takes them by its
/// own rays (<see cref="SpriteBlast"/>, pixel_sprites_enabled; with is_digger only diggable ones), and when a pixel
/// that had fewer than three of its four neighbours goes the image is split into its 4-connected parts: the part
/// holding the anchor pixel stays, one-pixel parts go, and every other part falls away — a rigid body when the
/// material is a solid (a tree's crown, a statue's pieces) or the material's cells in the image's colours otherwise
/// (clean_overlapping_pixels drops a part's pixels over cells already there). With create_box2d_bodies the parts
/// are bodies whatever the material. A sprite whose anchor part is gone is dead and with kill_when_sprite_dies its
/// entity is killed. Each spell world owns its sprites and the parts they shed.
/// </summary>
public sealed partial class PixelSpriteBehaviour() : NoitaComponent("PixelSpriteComponent"), IEntityDrawable
{
	private bool[,] _mask;
	private uint[] _rgba;
	private RuntimeImage _image;
	private bool _changed, _split, _dead, _touched;
	private ushort _material;

	public bool Glow => false;

	/// <summary>The image's pixels still there (null until the image is read).</summary>
	public bool[,] Mask => _mask;
	public bool Dead => _dead;
	public int AnchorX => I("anchor_x");
	public int AnchorY => I("anchor_y");
	public ushort Material => _material;

	/// <summary>The image's top-left cell.</summary>
	public (int x, int y) Origin => ((int)MathF.Floor(Entity.X) - AnchorX, (int)MathF.Floor(Entity.Y) - AnchorY);

	public override void OnAdded()
	{
		var img = NoitaRuntime.Image(S("image_file"));
		_material = Matter.Id(S("material", "wood_loose"));
		if (_material == 0)
			BodyCells.Note("pixel_sprite_material", $"a pixel sprite's material {S("material", "wood_loose")} isn't known: its pixels take wood_loose's hp");
		if (img == null)
			return;
		_mask = new bool[img.Width, img.Height];
		_rgba = new uint[img.Width * img.Height];
		for (int y = 0; y < img.Height; y++)
			for (int x = 0; x < img.Width; x++) {
				int o = (y * img.Width + x) * 4;
				if (img.Rgba[o + 3] == 0)
					continue;
				_mask[x, y] = true;
				_rgba[y * img.Width + x] = new Color(img.Rgba[o], img.Rgba[o + 1], img.Rgba[o + 2], img.Rgba[o + 3]).PackedValue;
			}
		_changed = true;
		if (World is SpellWorld spells) spells.PixelSprites.Add(this);
	}

	public override void Update()
	{
		FinishChanges();
		if (_dead && B("kill_when_sprite_dies", true))
			World?.Kill(Entity);
	}

	internal void FinishChanges()
	{
		if (_split)
			Split();
		if (_changed) {
			_changed = false;
			_image?.Dispose();
			_image = _mask == null ? null : new RuntimeImage(_mask.GetLength(0), _mask.GetLength(1), (uint[])_rgba.Clone());
		}
	}

	public override void OnEntityDeath() => Release();

	public override void OnUnloaded() => Release();

	private void Release()
	{
		if (World is SpellWorld spells) spells.PixelSprites.Remove(this);
		_image?.Dispose();
		_image = null;
	}

	public void Draw(IDrawTarget target, float intensity)
	{
		if (_mask == null || _dead)
			return;
		Vector2 at = NoitaScale.ToWorld(MathF.Floor(Entity.X), MathF.Floor(Entity.Y)), origin = new(AnchorX, AnchorY), scale = new(NoitaScale.Px);
		Color tint = Color.White * intensity;
		if (_image != null && target is ScreenTarget screen && screen.PixelSprite(_image, at, origin, scale, tint, _touched))
			return;
		// cut or darkened: the picture made here (remote clients get its pixels once); as made, or a cut picture too large
		// to send: the Noita image itself, which clients read from their own data
		if (_touched && _image != null) {
			if (!target.Remote || _image.Encoded != null) {
				if (target is PartRecorder recorder)
					recorder.PixelSprite(_image, at, origin, scale, tint);
				else
					target.Texture(_image, at, 0, origin, scale, tint, true);
				return;
			}
			BodyCells.Note("pixel_sprite_client", "a cut pixel sprite whose picture is too large to send (over 1024 px a side, 512 × 512 px or 16 KB packed) goes to clients as its image as made");
		}
		string file = S("image_file");
		if (target is PartRecorder authored && authored.PixelSprite(file, at, origin, scale, tint))
			return;
		Texture2D tex = NoitaRuntime.Texture1x(file) is { IsLoaded: true } asset ? asset.Value : null;
		if (tex == null && !target.Remote) {
			if (_image != null)
				target.Texture(_image, at, 0, origin, scale, tint, true);
			return;
		}
		target.Image(file, tex, null, at, 0, origin, scale, SpriteEffects.None, tint, true);
	}

	/// <summary>The image pixel over cell (x, y), if one is there.</summary>
	internal bool PixelAt(int x, int y, out int ix, out int iy)
	{
		var (ox, oy) = Origin;
		ix = x - ox;
		iy = y - oy;
		return _mask != null && !_dead && (uint)ix < (uint)_mask.GetLength(0) && (uint)iy < (uint)_mask.GetLength(1) && _mask[ix, iy];
	}

	internal bool TryBlastBounds(out SpriteBounds bounds)
	{
		bounds = default;
		if (_mask == null || _dead)
			return false;
		var (ox, oy) = Origin;
		bounds = new(ox, oy, ox + _mask.GetLength(0), oy + _mask.GetLength(1));
		return true;
	}

	internal uint ColourAt(int ix, int iy) => _rgba[iy * _mask.GetLength(0) + ix];

	/// <summary>Takes pixel (ix, iy) away (Noita's SetPixel 0): a pixel that had fewer than three of its four neighbours marks a split.</summary>
	internal void Take(int ix, int iy)
	{
		int n = 0;
		if (Has(ix - 1, iy)) n++;
		if (Has(ix + 1, iy)) n++;
		if (Has(ix, iy - 1)) n++;
		if (Has(ix, iy + 1)) n++;
		_mask[ix, iy] = false;
		_rgba[iy * _mask.GetLength(0) + ix] = 0;
		_changed = _touched = true;
		if (n < 3)
			_split = true;
	}

	internal void Darken(int ix, int iy, float amount)
	{
		int k = iy * _mask.GetLength(0) + ix;
		uint now = CellStains.Scorch(_rgba[k], amount);
		if (now != _rgba[k]) {
			_rgba[k] = now;
			_changed = _touched = true;
		}
	}

	private bool Has(int ix, int iy) => (uint)ix < (uint)_mask.GetLength(0) && (uint)iy < (uint)_mask.GetLength(1) && _mask[ix, iy];

	/// <summary>
	/// The image split into its 4-connected parts after a blast (the native pass with create_box2d_bodies): the
	/// anchor's part stays, one-pixel parts go, the others fall away; with no part holding the anchor the sprite is
	/// dead and every part falls away.
	/// </summary>
	private void Split()
	{
		_split = false;
		int w = _mask.GetLength(0), h = _mask.GetLength(1);
		var labels = new int[w, h];
		var parts = new List<(int Label, List<(int X, int Y)> Pixels)>();
		var stack = new Stack<(int X, int Y)>();
		int partLabel = 0, largest = 0;
		void Visit(int x, int y)
		{
			if (!Has(x, y) || labels[x, y] != 0)
				return;
			labels[x, y] = partLabel;
			stack.Push((x, y));
		}

		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (!_mask[x, y] || labels[x, y] != 0)
					continue;
				partLabel++;
				Visit(x, y);
				var pixels = new List<(int, int)>();
				while (stack.TryPop(out var pixel)) {
					pixels.Add(pixel);
					Visit(pixel.X - 1, pixel.Y);
					Visit(pixel.X + 1, pixel.Y);
					Visit(pixel.X, pixel.Y - 1);
					Visit(pixel.X, pixel.Y + 1);
				}
				// The native pass keeps isolated pixels out of the part list and places the largest part first.
				if (pixels.Count < 2)
					continue;
				if (parts.Count != 0 && pixels.Count > parts[largest].Pixels.Count)
					largest = parts.Count;
				parts.Add((partLabel, pixels));
			}
		bool bodies = B("create_box2d_bodies");
		if (!bodies && parts.Count < 2)
			return;
		int anchor = Has(AnchorX, AnchorY) ? labels[AnchorX, AnchorY] : 0;
		int keep = parts.Exists(p => p.Label == anchor) ? anchor : 0;
		_dead = keep == 0;
		if (largest != 0)
			(parts[0], parts[largest]) = (parts[largest], parts[0]);
		foreach (var (label, pixels) in parts)
			if (label != keep)
				FallAway(pixels, bodies);
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (!_mask[x, y] || keep != 0 && labels[x, y] == keep)
					continue;
				_mask[x, y] = false;
				_rgba[y * w + x] = 0;
			}
		_changed = true;
	}

	/// <summary>
	/// A part cut off (cell grid cut slot, or a new body sprite): a rigid body of the material with the part's colours
	/// when the material is a solid or the sprite makes bodies, else the material's cells in the part's colours where
	/// the cells are free; clean_overlapping_pixels leaves out the pixels over cells already there.
	/// </summary>
	private void FallAway(List<(int x, int y)> pixels, bool bodies)
	{
		CellWorld cells = MatterSystem.World;
		var (ox, oy) = Origin;
		int w = _mask.GetLength(0), h = _mask.GetLength(1);
		bool clean = B("clean_overlapping_pixels", true);
		var piece = new bool[w, h];
		var rgba = new uint[w * h];
		int n = 0;
		foreach (var (x, y) in pixels) {
			if (clean && cells != null && (cells.Get(ox + x, oy + y) != 0 || cells.IsExternalSolid(ox + x, oy + y)))
				continue;
			piece[x, y] = true;
			rgba[y * w + x] = _rgba[y * w + x];
			n++;
		}
		if (n == 0)
			return;
		NoitaMaterials rules = MatterSystem.Rules;
		bool solid = rules != null && _material != 0 && _material < rules.IsBox2D.Length && rules.IsBox2D[_material];
		if ((solid || bodies) && World is SpellWorld world) {
			var key = CastEvents.Next(CastEventSite.LoadEntity);
			if (key is { } birth && world is OwnerSpellWorld owner && owner.Bodies.HasBirth(birth)) return;
			var debris = new NoitaEntity { X = MathF.Floor(Entity.X), Y = MathF.Floor(Entity.Y) };
			TerrainProtection.Inherit(debris, Entity);
			world.RegisterFallingBody(debris, new FallingGround(piece, rgba) {
				SourceFile = Entity.FilePath ?? "", Material = S("material", "wood_loose"), Pivot = new Vector2(AnchorX, AnchorY),
				Origin = CellOrigin.Flags,
			}, key);
			Cut++;
			return;
		}
		if (cells == null || _material == 0)
			return;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (!piece[x, y] || cells.Get(ox + x, oy + y) != 0 || cells.IsExternalSolid(ox + x, oy + y) || !cells.Set(ox + x, oy + y, _material))
					continue;
				if (cells.GetChunk((ox + x) >> CellChunk.Bits, (oy + y) >> CellChunk.Bits) is { } c) {
					c.SetMade(((oy + y) & CellChunk.Mask) << CellChunk.Bits | ((ox + x) & CellChunk.Mask), rgba[y * w + x]);
					c.RenderDirty = true;
				}
			}
		Cut++;
	}

	/// <summary>
	/// The image as blasts left it, for the stash and the world save (<see cref="BodyKeep.Capture"/>, as Noita's chunk save
	/// keeps a sprite's pixels): its pixels one bit each and the colours of those set, in order; null while it is as made.
	/// </summary>
	internal TagCompound Kept()
	{
		if (!_touched || _mask == null || _dead)
			return null;
		int w = _mask.GetLength(0), h = _mask.GetLength(1);
		var colours = new List<int>();
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
				if (_mask[x, y])
					colours.Add((int)_rgba[y * w + x]);
		return new TagCompound { ["w"] = w, ["h"] = h, ["bits"] = BodyPixels.Pack(_mask), ["rgba"] = colours.ToArray() };
	}

	/// <summary>A kept image back on the sprite (<see cref="BodyKeep.Restore(NoitaEntity, TagCompound)"/>); one of another size is left out.</summary>
	internal void Keep(TagCompound t)
	{
		int w = t.GetInt("w"), h = t.GetInt("h");
		if (_mask == null || _mask.GetLength(0) != w || _mask.GetLength(1) != h)
			return;
		bool[,] kept = BodyPixels.Unpack(t.GetByteArray("bits"), w, h);
		int[] colours = t.GetIntArray("rgba");
		int k = 0;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				_mask[x, y] = kept[x, y];
				_rgba[y * w + x] = kept[x, y] && k < colours.Length ? (uint)colours[k++] : 0;
			}
		_changed = _touched = true;
	}

	/// <summary>Parts cut off sprites so far (tests).</summary>
	public static int Cut;
}

/// <summary>A blast's view of the pixel sprites within its radius, in their registration order.</summary>
internal sealed class SpritePixels : ISpritePixels
{
	private readonly record struct Layer(PixelSpriteBehaviour Sprite, SpriteBounds Bounds, int Hp, int Durability);
	private readonly List<Layer> _near = new();

	public int Count => _near.Count;

	/// <summary>Sprite pixels blasts took so far (tests).</summary>
	public static int Taken;

	public SpritePixels(IReadOnlyList<PixelSpriteBehaviour> sprites, float x, float y, float radius, bool digger)
	{
		NoitaMaterials rules = MatterSystem.Rules;
		foreach (PixelSpriteBehaviour sprite in sprites) {
			if (!sprite.TryBlastBounds(out SpriteBounds bounds) || !bounds.IntersectsCircle(x, y, radius * radius)
				|| (digger && !sprite.B("diggable", true)))
				continue;
			ushort material = sprite.Material != 0 ? sprite.Material : Matter.Id("wood_loose");
			int hp = rules != null && material < rules.Hp.Length ? rules.Hp[material] : 0;
			int durability = rules != null && material < rules.Durability.Length ? rules.Durability[material] : 0;
			_near.Add(new(sprite, bounds, hp, durability));
		}
	}

	internal void CompleteScan()
	{
		foreach (Layer layer in _near)
			layer.Sprite.FinishChanges();
	}

	public SpriteBounds Bounds(int layer) => _near[layer].Bounds;

	public bool At(int layer, int x, int y, out int hp, out int durability)
	{
		Layer candidate = _near[layer];
		hp = candidate.Hp;
		durability = candidate.Durability;
		return candidate.Sprite.PixelAt(x, y, out _, out _);
	}

	public bool Remove(int layer, int x, int y, out ushort material, out uint colour)
	{
		material = 0;
		colour = 0;
		PixelSpriteBehaviour sprite = _near[layer].Sprite;
		if (!sprite.PixelAt(x, y, out int ix, out int iy))
			return false;
		material = sprite.Material;
		colour = sprite.ColourAt(ix, iy);
		sprite.Take(ix, iy);
		Taken++;
		return true;
	}

	public void Darken(int layer, int x, int y, float amount)
	{
		PixelSpriteBehaviour sprite = _near[layer].Sprite;
		if (sprite.PixelAt(x, y, out int ix, out int iy))
			sprite.Darken(ix, iy, amount);
	}
}
