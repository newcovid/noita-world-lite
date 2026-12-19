namespace NoitaWorld.Core.Cells;

/// <summary>
/// The host's own liquids (Terraria water / lava / honey / shimmer, one amount 0-255 per tile). They stay the
/// host's: the matter layer only borrows them while Noita matter disturbs them (lifting them into cells) and hands
/// resting Noita water / lava back (point 3). Called on the thread that runs <see cref="CellWorld.Step"/>.
/// </summary>
public interface ILiquidHost
{
	/// <summary>Liquid kind in tile (tx, ty): 0 none, 1 water, 2 lava, 3 honey, 4 shimmer; and its amount (0-255).</summary>
	byte LiquidAt(int tx, int ty, out byte amount);

	/// <summary>Sets the tile's liquid (kind 0 or amount 0 = none) and lets the host's liquid simulation know.</summary>
	void SetLiquid(int tx, int ty, byte kind, byte amount);

	/// <summary>
	/// The tile is one of the host's blocks, which its liquid can't pass: the liquid kept in it stays there, and the host's
	/// liquid beside it can't enter as a tile-wide amount. Cells can move through the pixels its shape leaves open.
	/// </summary>
	bool Sealed(int tx, int ty) => false;

	/// <summary>Native terrain that exchanges water through open pixels and retains its tile-wide transfer rules.</summary>
	bool WaterPassage(int tx, int ty) => false;
}

/// <summary>A private display copy of host liquids. A display-only cell world may advance this copy when it has
/// no real tile writer. Implementations must never forward writes to the authoritative host.</summary>
public interface IDisplayLiquidHost : ILiquidHost { }

internal readonly record struct BarrelLiquidChange(int X, int Y, byte BeforeKind, byte Before,
	byte Kind, byte After, ulong SolidMask, bool Sealed);

/// <summary>The host can commit every raw destination together before publishing the usual notifications.</summary>
internal interface IBarrelLiquidHost
{
	bool TryWriteBarrelLiquid(CellWorld owner, System.ReadOnlySpan<BarrelLiquidChange> moves);
	void PublishBarrelLiquid(System.ReadOnlySpan<BarrelLiquidChange> moves);
}

/// <summary>
/// The host's tiles, for crystallization: a resting, nearly full block of tile-bound matter asks the host to place its
/// tile. Synchronous so the cells are only removed once the tile really exists (conservation: nothing lost, nothing
/// minted). Called on the thread that runs <see cref="CellWorld.Step"/>.
/// </summary>
public interface ITileHost
{
	/// <summary>Places the tile <paramref name="material"/> becomes at tile (tx, ty); false keeps the cells.</summary>
	bool Crystallize(int tx, int ty, ushort material);
}
