using System;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Noita's map scripts run to the map they paint (the magic number BIOME_MAP names one in place of the image):
/// new game+'s <c>data/biome_impl/biome_map_newgame_plus.lua</c> (Expert), the nightmare mod's
/// <c>mods/nightmare/files/biome_map.lua</c> (Master). They size the map, load an image into it and paint over it
/// from the world's seed; the colours are the biome table's (<c>_biomes_all.xml</c>).
/// </summary>
public static class BiomeMapScript
{
	public const string NewGamePlus = "data/biome_impl/biome_map_newgame_plus.lua";
	public const string Nightmare = "mods/nightmare/files/biome_map.lua";

	/// <param name="newGamePlus">SessionNumbers NEW_GAME_PLUS_COUNT (the scripts paint some things on odd or even runs).</param>
	public static PngImage Run(NoitaVfs vfs, string file, long seed, int newGamePlus = 1)
	{
		PngImage map = null;
		var world = new GenWorld { NewGamePlusCount = newGamePlus };
		world.Random.WorldSeed = seed;
		var host = new LuaHost(vfs);
		NoitaApi.Register(host, () => world);
		int I(CallbackArguments a, int i) => a.Count > i ? (int)Math.Floor(a[i].CastToNumber() ?? 0) : 0;
		void Set(int x, int y, uint argb)
		{
			if (map == null || x < 0 || y < 0 || x >= map.Width || y >= map.Height)
				return;
			int i = (y * map.Width + x) * 4;
			map.Rgba[i] = (byte)(argb >> 16);
			map.Rgba[i + 1] = (byte)(argb >> 8);
			map.Rgba[i + 2] = (byte)argb;
			map.Rgba[i + 3] = (byte)(argb >> 24);
		}
		host.Register("BiomeMapSetSize", (ctx, a) => {
			map = new PngImage(Math.Max(1, I(a, 0)), Math.Max(1, I(a, 1)));
			return DynValue.Nil;
		});
		host.Register("BiomeMapLoadImage", (ctx, a) => {
			int ox = I(a, 0), oy = I(a, 1);
			PngImage img = PngImage.Decode(vfs.ReadBytes(a.Count > 2 ? a[2].CastToString() : ""));
			map ??= new PngImage(img.Width, img.Height);
			for (int y = 0; y < img.Height; y++)
				for (int x = 0; x < img.Width; x++) {
					uint p = img.GetPixel(x, y);
					Set(ox + x, oy + y, (p & 0xFF) << 16 | (p & 0xFF00) | (p >> 16 & 0xFF) | (p & 0xFF000000));
				}
			return DynValue.Nil;
		});
		host.Register("BiomeMapSetPixel", (ctx, a) => {
			Set(I(a, 0), I(a, 1), unchecked((uint)(long)(a.Count > 2 ? a[2].CastToNumber() ?? 0 : 0)));
			return DynValue.Nil;
		});
		host.Register("BiomeMapGetPixel", (ctx, a) => {
			int x = I(a, 0), y = I(a, 1);
			if (map == null || x < 0 || y < 0 || x >= map.Width || y >= map.Height)
				return DynValue.NewNumber(0);
			uint p = map.GetPixel(x, y);
			return DynValue.NewNumber((p & 0xFF) << 16 | (p & 0xFF00) | (p >> 16 & 0xFF) | (p & 0xFF000000));
		});
		host.Register("SessionNumbersGetValue", (ctx, a) =>
			DynValue.NewString(a.Count > 0 && a[0].CastToString() == "NEW_GAME_PLUS_COUNT" ? newGamePlus.ToString() : "0"));
		// the orb map's update (WorldStateComponent) is the game's, after the map: no world state here
		host.Register("GameGetWorldStateEntity", (ctx, a) => DynValue.NewNumber(0));
		host.Register("EntityGetComponent", (ctx, a) => DynValue.Nil);
		host.DoFile(file);
		return map ?? throw new InvalidOperationException(file + " painted no map");
	}
}
