namespace NoitaWorld.Core.Cells;

/// <summary>
/// The look of a cell left from a crumbled Terraria block: the block's kind, paint and Illuminant Coating, kept in the
/// cell's stain slot (<see cref="CellChunk.Stain"/>) so it is saved, sent to clients and carried with the cell as a
/// stain is. Native carriers also retain their source identity and Invisible Coating. The host draws a visible cell
/// from the block's own texture (its inside, and its edge where the cell is open)
/// instead of the material's colour; the material, and so the physics and chemistry, stays the block's Noita material.
	/// Stain colours carry their source alpha (mixes keep it, frosts raise it). Installed material textures leave alpha 1
	/// available to mark a skin. A real stain on a skinned cell (a liquid, a scorch) replaces the
/// skin as it would the material's colour; washing leaves it.
/// </summary>
public static class CellSkin
{
	private const uint Marker = 1u << 24;
	private const uint NativeSource = 1u << 19, InvisibleTile = 1u << 20;

	public static bool Is(uint stain) => stain >> 24 == 1;

	/// <summary>A block kind (below 8192), its paint (below 32) and whether it is coated to show fully lit.</summary>
	public static uint Encode(int tileType, int paint, bool fullbright) =>
		Marker | (uint)(tileType & 0x1FFF) | (uint)(paint & 0x1F) << 13 | (fullbright ? 1u << 18 : 0);

	/// <summary>A native carrier's host coating moves with its material without making it an ordinary host source.</summary>
	public static uint EncodeNative(int tileType, int paint, bool fullbright, bool invisible) =>
		Encode(tileType, paint, fullbright) | NativeSource | (invisible ? InvisibleTile : 0);
	public static bool HasNativeSource(uint skin) => Is(skin) && (skin & NativeSource) != 0;
	public static bool Invisible(uint skin) => Is(skin) && (skin & InvisibleTile) != 0;

	public static int TileType(uint skin) => (int)(skin & 0x1FFF);
	public static int Paint(uint skin) => (int)(skin >> 13 & 0x1F);
	public static bool Fullbright(uint skin) => (skin >> 18 & 1) != 0;
}
