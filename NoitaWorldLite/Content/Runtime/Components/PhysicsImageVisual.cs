using System;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Physics;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public sealed partial class PhysicsImageShapeBehaviour
{
	private string _normalFile, _normalMaterial;
	private uint _normalBase;
	private RuntimeImage _paletteReplica;
	private bool _projectionLimitNoted;
	private ushort[] _normalMaterialPixels;
	private Core.Cells.NoitaMaterials _normalMaterialRules;
	private bool _hasNormalMaterial;
	internal bool NormalMapped {
		get {
			if (PixelMaterials is not { } materials) return NormalBodyVisual.IsMapped(S("material"));
			var rules = Cells.MatterSystem.Rules;
			if (_normalMaterialPixels != materials || _normalMaterialRules != rules) {
				_hasNormalMaterial = System.Linq.Enumerable.Any(materials, m => m != 0 && rules.NormalMapped[m] && rules.Table.Kind[m] == Core.Cells.CellKind.Solid);
				_normalMaterialPixels = materials; _normalMaterialRules = rules;
			}
			return _hasNormalMaterial;
		}
	}
	internal uint BaseColour => NormalBodyVisual.Albedo(Entity, S("material"));
	internal uint MadeColour(int x, int y) => NormalMappedAt(x, y) ? BaseColourAt(x, y) : SourcePixel(x, y);
	internal uint SourceColour(int x, int y) => NormalMappedAt(x, y) ? SourcePixel(x, y) : ShownColour(x, y);
	internal NormalBodyStyle NormalStyle(Body body) => NormalBodyVisual.Style(Entity, body) with { Characters = CharacterVisibility };

	private void RememberNormalSource()
	{
		_normalFile = S("image_file"); _normalMaterial = S("material"); _normalBase = BaseColour;
	}

	internal void EnsureNormalImage()
	{
		if (LiveImage?.Surface == null || _normalFile != S("image_file") || _normalMaterial != S("material") || _normalBase != BaseColour) Redraw();
	}

	private NormalImageSurface BuildImageSurface(PngImage image, bool[,] mask, uint[] rgba)
	{
		int width = image.Width, height = image.Height;
		if (PixelMaterials != null || _generatedColours != null || !UsesImageColours ||
			width != mask.GetLength(0) || height != mask.GetLength(1)) {
			for (int y = 0; y < height && y < mask.GetLength(1); y++)
				for (int x = 0; x < width && x < mask.GetLength(0); x++)
					if (mask[x, y]) rgba[y * width + x] = SourceColour(x, y);
			return MakeNormalSurface(width, height, rgba);
		}

		// A single material can share its albedo lookup while keeping the original RGBA and each damaged pixel.
		bool normal = NormalMapped;
		uint albedo = normal ? BaseColourAt(0, 0) : 0;
		var surface = NormalImageSurface.Plain(rgba.Length);
		byte[] source = image.Rgba;
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++) {
				if (!mask[x, y]) continue;
				int index = y * width + x, at = index * 4;
				uint original = new Color(source[at], source[at + 1], source[at + 2], source[at + 3]).PackedValue;
				uint shown = normal ? albedo : original;
				if (_colour != null && _colour.TryGetValue(index, out uint changed)) shown = changed;
				rgba[index] = normal ? original : shown;
				if (normal) {
					surface.Normals[index >> 3] |= (byte)(1 << (index & 7));
					surface.Colors[index] = shown;
				}
			}
		return surface;
	}

	internal NormalImageSurface MakeNormalSurface(int width, int height, uint[] raw)
	{
		if (!NormalMapped) return NormalImageSurface.Plain(raw.Length);
		var surface = NormalImageSurface.Plain(raw.Length);
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
				if (Mask[x, y] && NormalMappedAt(x, y)) {
					int i = y * width + x;
					surface.Normals[i >> 3] |= (byte)(1 << (i & 7));
					surface.Colors[i] = ShownColour(x, y);
				}
		return surface;
	}

	private void DrawImage(IDrawTarget target, Vector2 world, float angle, Vector2 origin, Vector2 scale, Color tint, bool solid, Body body)
	{
		if (target.Remote && !NormalMapped && LiveImage.Encoded == null) {
			if (!_projectionLimitNoted) {
				_projectionLimitNoted = true;
				NoitaWorldMod.Instance?.Logger.Warn($"Physics image [{S("image_file")}]: projected source exceeds the network image limit; using the ordinary image replica.");
			}
			if (Live == null && _colour == null)
				target.Image(S("image_file"), null, null, world, angle, origin, scale, Microsoft.Xna.Framework.Graphics.SpriteEffects.None, tint, true, solid);
			else {
				_paletteReplica ??= new RuntimeImage(LiveImage.Width, LiveImage.Height, LiveImage.Rgba);
				target.BodyTexture(_paletteReplica, world, angle, origin, scale, tint, true, solid);
			}
			return;
		}
		if (LiveImage.Surface != null) target.NormalBodyTexture(LiveImage, world, body?.GetAngle() ?? angle, origin, scale, tint, true, solid,
			NormalBodyVisual.At(NormalStyle(body), body, world, angle, Mask));
		else target.BodyTexture(LiveImage, world, angle, origin, scale, tint, true, solid);
	}

	internal TagCompound KeepColours()
	{
		if (_colour is not { Count: > 0 }) return null;
		var indices = new int[_colour.Count]; var colors = new int[_colour.Count]; int n = 0;
		foreach (var (index, color) in _colour) { indices[n] = index; colors[n++] = unchecked((int)color); }
		return new() { ["indices"] = indices, ["colors"] = colors };
	}

	internal TagCompound KeepDamage()
	{
		if (_pixelDamage is not { Count: > 0 }) return null;
		var indices = new int[_pixelDamage.Count]; var damage = new int[_pixelDamage.Count]; int n = 0;
		foreach (var (index, value) in _pixelDamage) { indices[n] = index; damage[n++] = value; }
		return new() { ["indices"] = indices, ["damage"] = damage };
	}

	internal void RestoreDamage(TagCompound saved)
	{
		int[] indices = saved.GetIntArray("indices"), damage = saved.GetIntArray("damage");
		if (indices.Length != damage.Length) throw new System.IO.InvalidDataException("body image damage");
		int width = Mask.GetLength(0), height = Mask.GetLength(1);
		DamagedPixels = new bool[width, height];
		_pixelDamage = new();
		for (int n = 0; n < indices.Length; n++) {
			int index = indices[n];
			if ((uint)index >= (uint)(width * height) || damage[n] <= 0 || !_pixelDamage.TryAdd(index, damage[n]))
				throw new System.IO.InvalidDataException("body image damage value");
			DamagedPixels[index % width, index / width] = true;
		}
	}

	internal void RestoreColours(TagCompound saved)
	{
		if (saved == null) return;
		int[] indices = saved.GetIntArray("indices"), colors = saved.GetIntArray("colors");
		if (indices.Length != colors.Length) throw new System.IO.InvalidDataException("body image colors");
		int count = Mask.GetLength(0) * Mask.GetLength(1);
		for (int i = 0; i < indices.Length; i++) {
			if ((uint)indices[i] >= (uint)count) throw new System.IO.InvalidDataException("body image color index");
			(_colour ??= new())[indices[i]] = unchecked((uint)colors[i]);
		}
		Redraw();
	}
}
