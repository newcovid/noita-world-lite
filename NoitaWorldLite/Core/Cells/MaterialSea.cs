using System;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// MaterialSeaSpawnerComponent as Noita's material sea spawner pass: each update it fills the rows of a size.x ×
/// size.y area from the top down, starting at row m_position: speed + 1 rows, m_position moving on by speed (the
/// last row is filled again next update). A row is a sine wave: column x of row r is at y = top + r + (int)(sin(x /
/// sine_wavelength) × sine_amplitude); a column fills where simplex(x × noise_scale, y × noise_scale, 0) × 0.5 +
/// 0.5 reaches noise_threshold, and only an empty cell takes the material.
/// </summary>
public static class MaterialSea
{
	/// <summary>Noita's draw pass mixes a sea cell from white to its colour over 20 frames.</summary>
	public static uint Appearance(uint colour, int age) => age >= 20 ? colour : CellStains.Mix(uint.MaxValue, colour, 1f - Math.Max(0, age) / 20f);

	public readonly record struct Shape(int SizeX, int SizeY, int OffsetX, int OffsetY, int Speed, float SineWavelength, float SineAmplitude,
		double NoiseScale, double NoiseThreshold);

	/// <summary>One update of a sea whose entity stands at (x, y) (Noita px); the cells it made.</summary>
	public static int Step(CellWorld w, float x, float y, in Shape s, ushort material, ref int position, int framesRun = 0) =>
		Step(w, x, y, s, material, ref position, null, framesRun);

	internal static int Step(CellWorld w, float x, float y, in Shape s, ushort material, ref int position,
		Func<int, int, bool> bodyOccupied, int framesRun = 0)
	{
		if (material == 0 || position >= s.SizeY)
			return 0;
		int x0 = s.OffsetX + (int)x - (int)(s.SizeX * 0.5f), x1 = s.OffsetX + (int)x + (int)(s.SizeX * 0.5f);
		int width = x1 - x0;
		if (width <= 0)
			return 0;
		int top = s.OffsetY + (int)y - (int)(s.SizeY * 0.5f);
		Span<int> waveOffsets = width <= 1024 ? stackalloc int[width] : new int[width];
		for (int col = 0; col < width; col++)
			waveOffsets[col] = (int)((float)Math.Sin((float)(x0 + col) / s.SineWavelength) * s.SineAmplitude);
		int made = 0;
		int nextPosition = position;
		int lastChunkX = int.MinValue, lastChunkY = int.MinValue;
		CellChunk lastChunk = null;
		uint flashFrame = (uint)(w.Frame - framesRun);
		for (int rows = 0; ; ) {
			int rowTop = nextPosition + top;
			for (int col = 0; col < width; col++) {
				int cx = x0 + col;
				int cy = waveOffsets[col] + rowTop;
				if (s.NoiseThreshold > Simplex.Noise(cx * s.NoiseScale, cy * s.NoiseScale, 0) * 0.5 + 0.5)
					continue;
				if (!w.InBounds(cx, cy))
					continue;
				int chunkX = cx >> CellChunk.Bits, chunkY = cy >> CellChunk.Bits;
				if (chunkX != lastChunkX || chunkY != lastChunkY) {
					lastChunkX = chunkX;
					lastChunkY = chunkY;
					lastChunk = w.GetChunk(chunkX, chunkY);
				}
				int lx = cx & CellChunk.Mask, ly = cy & CellChunk.Mask, idx = ly << CellChunk.Bits | lx;
				bool empty = lastChunk != null
					? lastChunk.ReadMaterial(idx) == 0 && !lastChunk.IsSolidAt(lx, ly) && lastChunk.HostAt(lx, ly) == 0
					: w.MaterialAt(cx, cy, out bool occupied) == 0 && !occupied;
				if (empty && (bodyOccupied == null || !bodyOccupied(cx, cy)) && w.Set(cx, cy, material)) {
					CellChunk c = lastChunk ?? (lastChunk = w.GetChunk(chunkX, chunkY));
					c.Flags[idx] |= CellChunk.SeaFlash;
					c.SetFlashStart(idx, flashFrame);
					made++;
				}
			}
			if (++rows > s.Speed || ++nextPosition >= s.SizeY)
				break;
		}
		position = nextPosition;
		return made;
	}
}
