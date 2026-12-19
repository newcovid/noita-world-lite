using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.World;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Diagnostics;

/// <summary>Generation observation points. Capturing and retaining scenario history belongs to the installed observer.</summary>
internal static class GenerationDiagnostics
{
	internal static IGenerationDiagnostics Provider { get; set; }
	internal static IGenerationDiagnostics Observer => Provider?.Enabled == true ? Provider : null;
	internal static bool Enabled => Observer != null;
	internal static string SurfaceBefore(int x) => Provider?.SurfaceBefore(x) ?? "not captured";
	internal static void SurfaceStage(string stage, int left = 0, int right = int.MaxValue) =>
		Provider?.SurfaceStage(stage, left, right);

	// This description is also used by ordinary generation errors, with no observer installed.
	internal static string TileAt(int x, int y)
	{
		if (!WorldGen.InWorld(x, y, 1)) return $"({x},{y}) outside world";
		Tile t = Main.tile[x, y];
		ushort m = NoitaTileData.MaterialAt(x, y);
		string name = t.TileType < TileID.Count ? TileID.Search.GetName(t.TileType) : TileLoader.GetTile(t.TileType)?.FullName;
		string mat = m < (MatterSystem.Rules?.Defs.Count ?? 0) ? MatterSystem.Rules.Defs[m]?.Name : null;
		return $"({x},{y}) {(t.HasTile ? name : "air")}#{t.TileType}, material {mat ?? "none"}, biome {Path.GetFileNameWithoutExtension(NoitaTileData.BiomeFileAt(x, y))}, " +
			$"wall {t.WallType}, liquid {t.LiquidType}:{t.LiquidAmount}, solid {Main.tileSolid[t.TileType]}, platform {Main.tileSolidTop[t.TileType]}, " +
			$"actuated {t.IsActuated}, slope {(int)t.Slope}, half {t.IsHalfBlock}, protected {NoitaWorldGen.ProtectedTile(x, y)}";
	}

	internal sealed class Rejections
	{
		private readonly Dictionary<string, (int count, string sample)> _reasons = new();
		public void Add(string reason, Rectangle rect)
		{
			string key = reason.Split(' ')[0];
			var old = _reasons.GetValueOrDefault(key);
			_reasons[key] = (old.count + 1, old.sample ?? $"candidate {rect}: {reason}");
		}
		public override string ToString() => string.Join("; ", _reasons.Select(kv => $"{kv.Key} {kv.Value.count} ({kv.Value.sample})"));
	}
}

internal interface IGenerationDiagnostics
{
	bool Enabled { get; }
	void Note(string element, string detail);
	void Capture(string stage, bool paths = false);
	void CapturePaths(string stage);
	void CaptureSurface(FusionLayout layout, int[] surface);
	void SurfaceStage(string stage, int left, int right);
	string SurfaceBefore(int x);
}
