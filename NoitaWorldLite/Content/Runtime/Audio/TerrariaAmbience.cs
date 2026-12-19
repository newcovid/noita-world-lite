using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using BitOperations = System.Numerics.BitOperations;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Local Terraria scene input for the authored Noita ambience event.</summary>
internal static class TerrariaAmbience
{
	internal readonly record struct Input(string Base, string Surface, float SkyLight, float Altitude, float Rain, float RainPan);
	private readonly record struct Topology(string Base, string Surface, bool HasRain);
	private readonly record struct Roof(float Light, float Pan);
	private readonly record struct RoofSample(int World, Guid StreamWorld, int Player, uint Frame, Point At, Roof Value);

	private const int TileSide = WorldScale.NoitaPixelsPerTile;
	private const int RoofRows = 192, RoofRefreshFrames = 6;
	private const ulong FirstColumn = WorldScale.FullTileMask / ((1UL << TileSide) - 1);
	private static readonly Point[] Nearby = [new(-24, 0), new(24, 0), new(-72, -48), new(72, -48),
		new(-160, 0), new(160, 0), new(-112, 112), new(112, 112)];
	private static readonly Dictionary<string, Topology> Topologies = new(StringComparer.Ordinal);
	private static NoitaVfs _vfs;
	private static RoofSample? _roof;
	private static float _altitudeScale = 1000;

	internal static Input Sample(Player player)
	{
		Vector2 at = NoitaScale.FromWorld(player.Center);
		if (!(at.X >= 0 && at.X < Main.maxTilesX * TileSide) || !float.IsFinite(at.Y) || Main.maxTilesY <= 0)
			return new("", "", 0, 0, 0, 0);
		Topology topology = ReadTopology(BiomeRegionScan.FromPlayer(player) switch {
			BiomeRegion.Winter => "winter",
			BiomeRegion.WinterCaves => "winter_caves",
			BiomeRegion.FungiCave => "fungicave",
			BiomeRegion.Rainforest => "rainforest",
			BiomeRegion.Desert => "desert",
			_ => at.Y < Main.worldSurface * TileSide ? "mountain_tree" : "coalmine",
		});
		int y = (int)Math.Clamp(MathF.Floor(at.Y), -1, Main.maxTilesY * TileSide);
		Roof roof = SampleRoof(player.whoAmI, new((int)MathF.Floor(at.X), y));
		float altitude = Math.Clamp((at.Y - (float)Main.worldSurface * TileSide) / _altitudeScale, -1f, 1f);
		float rain = topology.HasRain && !player.ZoneSnow && Main.raining && float.IsFinite(Main.maxRaining)
			? Math.Clamp(Main.maxRaining, 0f, 1f) : 0f;
		return new(topology.Base, topology.Surface, roof.Light, altitude, rain, rain > 0 ? roof.Pan : 0f);
	}

	private static Topology ReadTopology(string name)
	{
		NoitaVfs vfs = NoitaRuntime.Vfs;
		if (!ReferenceEquals(vfs, _vfs)) {
			_vfs = vfs;
			Topologies.Clear();
			_roof = null;
			_altitudeScale = vfs != null && float.TryParse(NoitaApi.MagicNumber(vfs, "AUDIO_AMBIENCE_ALTITUDE_SCALE"),
				NumberStyles.Float, CultureInfo.InvariantCulture, out float scale) && float.IsFinite(scale) && scale > 0f ? scale : 1000f;
		}
		if (Topologies.TryGetValue(name, out var topology))
			return topology;
		string file = "data/biome/" + name + ".xml";
		topology = new("", "", false);
		if (vfs != null) {
			try {
				var definition = EntityXml.ParseXml(vfs.ReadText(file))?.Element("Topology");
				// The original Topology constructor supplies both omitted names.
				if (definition != null)
					topology = new(Parameter(definition.Attribute("audio_ambience")?.Value ?? "cave"),
						Parameter(definition.Attribute("audio_ambience_surface")?.Value ?? "hills"),
						definition.Attribute("has_rain")?.Value.Trim() is not ("0" or "false"));
			}
			catch (Exception error) when (error is IOException or XmlException) {
				NoitaWorldMod.Instance?.Logger.Warn($"Could not read ambience topology {file}.", error);
			}
		}
		Topologies.Add(name, topology);
		return topology;
	}

	private static string Parameter(string value)
	{
		string parameter = value?.Trim() ?? "";
		if (parameter.Length > 64)
			return "";
		foreach (char c in parameter)
			if (c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
				return "";
		return parameter;
	}

	private static Roof SampleRoof(int player, Point at)
	{
		uint frame = Main.GameUpdateCount;
		Guid session = NetworkSession.Identity.Session;
		if (_roof is { } previous && previous.World == Main.worldID && previous.StreamWorld == session && previous.Player == player &&
			unchecked(frame - previous.Frame) < RoofRefreshFrames && Math.Abs(at.X - previous.At.X) <= 16 &&
			Math.Abs(at.Y - previous.At.Y) <= 16)
			return previous.Value;

		bool remote = Main.netMode == NetmodeID.MultiplayerClient;
		CellWorld matter = remote ? ClientMatter.World : MatterSystem.World;
		float light = ColumnLight(at, matter, remote), weight = light, horizontal = 0f;
		bool Passes(int x, int y) {
			int bit = (y & WorldScale.TileMask) * TileSide + (x & WorldScale.TileMask);
			return Occupied(x >> WorldScale.TileBits, y >> WorldScale.TileBits, 1UL << bit, matter, remote) == 0;
		}
		uint? authoredQueries = remote ? null : TWorld.Instance?.AmbienceSkyQuerySeed;
		uint query = authoredQueries.GetValueOrDefault();
		for (int i = 0; i < AmbienceSkyQueries.Count; i++) {
			Point nearby;
			if (authoredQueries.HasValue) {
				Vec2 point = AmbienceSkyQueries.Position(ref query, at.X, at.Y);
				nearby = new((int)point.X, (int)point.Y);
			}
			else
				nearby = at + Nearby[i];
			float sample = ColumnLight(nearby, matter, remote);
			if (sample <= 0 || CellRay.Walk(at.X + .5f, at.Y + .5f, nearby.X + .5f, nearby.Y + .5f, Passes, out _, out _))
				continue;
			light = Math.Max(light, sample);
			weight += sample;
			horizontal += (nearby.X - at.X) * sample;
		}
		var result = new Roof(light, weight > 0 ? Math.Clamp(horizontal / (300f * weight), -1f, 1f) : 0f);
		_roof = new(Main.worldID, session, player, frame, at, result);
		return result;
	}

	private static float ColumnLight(Point at, CellWorld matter, bool remote)
	{
		int tx = at.X >> WorldScale.TileBits, ty = at.Y >> WorldScale.TileBits;
		if ((uint)tx >= (uint)Main.maxTilesX || ty >= Main.maxTilesY)
			return 0f;
		if (ty <= 0)
			return 1f;

		// Estimate the native 64 px block's occupancy from this vertical column. Fully opaque roofs attenuate by thickness.
		int top = Math.Max(0, ty - RoofRows + 1);
		ulong column = FirstColumn << (at.X & WorldScale.TileMask);
		ulong startRows = (1UL << (((at.Y & WorldScale.TileMask) + 1) * TileSide)) - 1;
		int filled = 0;
		float light = 1f;
		for (int row = ty; row >= top; row--) {
			filled += BitOperations.PopCount(Occupied(tx, row, row == ty ? column & startRows : column, matter, remote));
			if (row % CellChunk.TilesPerSide == 0 || row == top) {
				light -= SkyLight.BlockValue(filled * SkyLight.Block) * SkyLight.PerValue;
				if (light <= 0)
					return 0f;
				filled = 0;
			}
		}
		return top >= Main.worldSurface ? 0f : light;
	}

	private static ulong Occupied(int tx, int ty, ulong wanted, CellWorld matter, bool remote)
	{
		if ((uint)tx >= (uint)Main.maxTilesX || ty >= Main.maxTilesY)
			return wanted;
		if (ty <= 0)
			return 0;
		if (remote && Main.sectionManager?.TileLoaded(tx, ty) != true)
			return ty < Main.worldSurface ? 0 : wanted;

		ulong occupied = TileSolids.SolidMask(tx, ty, out _) & wanted;
		if (occupied == wanted)
			return occupied;
		int x0 = tx * TileSide, y0 = ty * TileSide;
		CellChunk chunk = matter?.GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits);
		bool bodyCells = !remote && BodyCells.LastPixels > 0;
		if (chunk is not { Population: > 0 } && !bodyCells)
			return occupied;
		for (ulong missing = wanted & ~occupied; missing != 0; missing &= missing - 1) {
			int bit = BitOperations.TrailingZeroCount(missing), x = x0 + (bit & WorldScale.TileMask), y = y0 + (bit >> WorldScale.TileBits);
			int index = (x & CellChunk.Mask) + (y & CellChunk.Mask) * CellChunk.Size;
			ushort material = chunk?.ReadMaterial(index) ?? 0;
			if ((material != 0 && matter.M.Kind[material] is CellKind.Solid or CellKind.Powder) ||
				bodyCells && BodyCells.TryCell(x, y, out _, out _))
				occupied |= 1UL << bit;
		}
		return occupied;
	}
}
