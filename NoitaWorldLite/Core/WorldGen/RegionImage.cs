using System.Collections.Generic;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Renders a generated region the way Noita colours its world: material textures at world position, pixel-scene visuals on top.</summary>
public static class RegionImage
{
	public const uint AirRgba = 0xFF201818, OutsideRgba = 0xFF0A0A0A;

	public static PngImage Render(NoitaRegion region, NoitaMaterials mats, NoitaVfs vfs, bool markSpawns = true)
	{
		var img = new PngImage(region.Width, region.Height);
		var textures = new Dictionary<ushort, PngImage>();
		PngImage Tex(ushort m)
		{
			if (textures.TryGetValue(m, out PngImage t))
				return t;
			string file = mats.Defs[m]?.Graphics?.Attribute("texture_file")?.Value;
			t = null;
			if (!string.IsNullOrEmpty(file) && vfs.Exists(file)) {
				try {
					t = PngImage.Decode(vfs.ReadBytes(file));
				}
				catch {
					t = null;
				}
			}
			return textures[m] = t;
		}
		for (int y = 0; y < region.Height; y++) {
			for (int x = 0; x < region.Width; x++) {
				int i = y * region.Width + x;
				uint c;
				switch (region.Kind[i]) {
					case GenCell.None:
						c = OutsideRgba;
						break;
					case GenCell.Air:
						c = AirRgba;
						break;
					default:
						ushort m = region.Mat[i];
						if (region.Visual[i] != 0) {
							c = region.Visual[i] | 0xFF000000;
						}
						else if (m == 0) {
							c = AirRgba;
						}
						else {
							PngImage t = Tex(m);
							c = t != null && t.Width > 0
								? t.GetPixel(Mod(region.X0 + x, t.Width), Mod(region.Y0 + y, t.Height)) | 0xFF000000
								: mats.Table.Color[m] | 0xFF000000;
						}
						break;
				}
				Put(img, x, y, c);
			}
		}
		if (markSpawns) {
			foreach (EntitySpawn s in region.Entities) {
				uint c = s.File.Contains("/animals/") ? 0xFF2020FFu
					: s.File.StartsWith("action:") || s.File.Contains("/items/") ? 0xFF20FF20u
					: 0xFF20FFFFu;
				int ex = (int)s.X - region.X0, ey = (int)s.Y - region.Y0;
				for (int d = -2; d <= 2; d++) {
					Put(img, ex + d, ey, c);
					Put(img, ex, ey + d, c);
				}
			}
		}
		return img;
	}

	private static void Put(PngImage img, int x, int y, uint rgba)
	{
		if ((uint)x >= (uint)img.Width || (uint)y >= (uint)img.Height)
			return;
		int i = (y * img.Width + x) * 4;
		img.Rgba[i] = (byte)rgba;
		img.Rgba[i + 1] = (byte)(rgba >> 8);
		img.Rgba[i + 2] = (byte)(rgba >> 16);
		img.Rgba[i + 3] = 255;
	}

	private static int Mod(int a, int n) => (a % n + n) % n;
}
