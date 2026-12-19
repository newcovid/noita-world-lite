using System;
using System.IO;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public sealed partial class PhysicsImageShapeBehaviour
{
	private ushort[] _pixelMaterials;
	private string _materialMapSource;
	private uint[] _generatedColours;
	private ushort? _bridgeMaterial;
	internal Microsoft.Xna.Framework.Vector2? RestoredPivot;
	internal ushort BridgeMaterial => _bridgeMaterial ?? Matter.Id(S("material"));
	internal string BridgeMaterialName => MatterSystem.Rules?.Table.Name(BridgeMaterial) ?? S("material");
	internal void SetBridgeMaterial(ushort material) => _bridgeMaterial = material;
	private readonly BodyMaterialCharacters _characters = new();
	internal bool CarriesCharacters {
		get { if (PixelMaterials is not { } materials) return BodyContacts.Carries(S("material")); _characters.Update(Mask, materials); return _characters.Any; }
	}
	internal bool[,] CharacterMask {
		get { if (PixelMaterials is not { } materials) return Mask; _characters.Update(Mask, materials); return _characters.Mask; }
	}
	internal NormalBodyVisibility CharacterVisibility {
		get { if (PixelMaterials is not { } materials) return null; _characters.Update(Mask, materials); return _characters.Visibility; }
	}
	internal uint[] GeneratedColours {
		get { if (_generatedColours == null && !UsesImageColours) SourcePixel(0, 0); return _generatedColours; }
	}
	internal void RestoreGeneratedColours(uint[] colours)
	{
		if (colours.Length != Mask.Length) throw new InvalidDataException("Body generated colour dimensions");
		_generatedColours = colours;
	}
	internal ushort[] PixelMaterials {
		get {
			string file = S("material_image_file");
			if (_pixelMaterials != null && _materialMapSource == file) return _pixelMaterials;
			if (file.Length == 0) return null;
			if (_pixelMaterials == null || _materialMapSource != file) {
				var image = NoitaRuntime.Image(file) ?? throw new InvalidDataException("Missing body material image: " + file);
				var mask = PhysicsBodyBehaviour.MaskOf(S("image_file"));
				if (mask == null || MatterSystem.BodyImagePalette == null) return null;
				_pixelMaterials = BodyMaterialImage.Decode(mask, image, Matter.Id(S("material")), MatterSystem.BodyImagePalette);
				_materialMapSource = file;
			}
			return _pixelMaterials;
		}
	}

	internal ushort MaterialAt(int x, int y) => PixelMaterials is { } materials
		? materials[y * Mask.GetLength(0) + x] : Matter.Id(S("material"));
	internal string MaterialNameAt(int x, int y) => MatterSystem.Rules?.Table.Name(MaterialAt(x, y)) ?? S("material");
	internal bool NormalMappedAt(int x, int y) => MaterialAt(x, y) is var material and > 0 &&
		MatterSystem.Rules is { } rules && rules.NormalMapped[material] && rules.Table.Kind[material] == Core.Cells.CellKind.Solid;
	internal uint BaseColourAt(int x, int y) => NormalBodyVisual.Albedo(Entity, MaterialNameAt(x, y));
	private bool UsesImageColours => !LuaAdded || B("use_image_as_colors", true);

	private uint SourcePixel(int x, int y)
	{
		if (_generatedColours != null) return _generatedColours[y * Mask.GetLength(0) + x];
		if (UsesImageColours) return ColourAt(x, y);
		if (_generatedColours == null) {
			var mask = PhysicsBodyBehaviour.MaskOf(S("image_file"));
			int width = mask.GetLength(0), height = mask.GetLength(1);
			_generatedColours = new uint[width * height];
			int ox = (int)Entity.X + (int)(B("centered") ? width / 2f : F("offset_x"));
			int oy = (int)Entity.Y + (int)(B("centered") ? height / 2f : F("offset_y"));
			for (int iy = 0; iy < height; iy++) for (int ix = 0; ix < width; ix++)
				if (mask[ix, iy]) _generatedColours[iy * width + ix] = MatterRenderer.CellColor(MaterialAt(ix, iy), ox + ix, oy + iy);
		}
		return _generatedColours[y * Mask.GetLength(0) + x];
	}

	internal void RestoreMaterials(ushort[] materials)
	{
		if (materials.Length != Mask.Length) throw new InvalidDataException("Body material image dimensions");
		_pixelMaterials = materials; _materialMapSource = S("material_image_file");
	}

	/// <summary>The native passes reset source/display colours and HP while keeping the rigid pixel.</summary>
	internal void ChangeMaterial(int x, int y, ushort material, uint colour)
	{
		int width = Mask.GetLength(0), index = y * width + x;
		if (_generatedColours == null) {
			var made = new uint[Mask.Length];
			for (int iy = 0; iy < Mask.GetLength(1); iy++) for (int ix = 0; ix < width; ix++) made[iy * width + ix] = SourcePixel(ix, iy);
			_generatedColours = made;
		}
		if (PixelMaterials == null) {
			var values = new ushort[Mask.Length]; Array.Fill(values, Matter.Id(S("material"))); RestoreMaterials(values);
		}
		_pixelMaterials[index] = material; _generatedColours[index] = colour;
		(_colour ??= new())[index] = colour;
		_pixelDamage?.Remove(index);
		if (DamagedPixels != null) DamagedPixels[x, y] = false;
		_characters.Invalidate(); _normalMaterialPixels = null;
	}
	internal void CommitMaterialChanges()
	{
		Cells.BodyCells.MaterialChanged(Body, Mask, MaterialAt);
		if (Body == null) return;
		Cells.PhysicsSystem.World?.SetCharacterImages(Body, System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(BodyDamage.Shapes(Entity, Body),
			s => (s.shape.CharacterMask, s.pivot.X, s.pivot.Y))));
	}
}
