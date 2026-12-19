using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameContent.Biomes;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.WorldBuilding;

namespace NoitaWorld.Content.World;

/// <summary>Captures the generated underground desert hive bounds and coordinates natural worldgen cleanup.</summary>
public sealed class NaturalWaterBarrelGeneration : ModSystem
{
	private sealed class Generation(WorldFileData world, int seed)
	{
		internal readonly WorldFileData World = world;
		internal readonly int Seed = seed;
		internal Rectangle? Hive;
	}

	private readonly List<Hook> _hooks = [];
	private static Generation _generation;

	internal static Rectangle? CurrentDesertHive =>
		_generation is { Hive: { Width: > 0, Height: > 0 } hive } &&
		ReferenceEquals(_generation.World, Main.ActiveWorldFileData) ? hive :
		GenVars.UndergroundDesertHiveLocation is { Width: > 0, Height: > 0 } fallback ? fallback : null;

	public override void Load()
	{
		try {
			Hook(typeof(WorldGen), "GenerateWorld", [typeof(int), typeof(GenerationProgress)],
				(Action<Action<int, GenerationProgress>, int, GenerationProgress>)Generate);
			Hook(typeof(DesertBiome), "Place", [typeof(Point), typeof(StructureMap)],
				(Func<Func<DesertBiome, Point, StructureMap, bool>, DesertBiome, Point, StructureMap, bool>)PlaceDesert);
		}
		catch (Exception error) {
			Unload();
			Mod.Logger.Warn("Natural water barrel registration could not bind to this world's generation entry points.", error);
		}
	}

	public override void ClearWorld()
	{
		NaturalWaterBarrel.Clear();
		WarmBarrelSites.Clear();
	}

	public override void OnWorldUnload() => ClearWorld();

	public override void Unload()
	{
		_generation = null;
		NaturalWaterBarrel.Clear();
		WarmBarrelSites.Clear();
		for (int i = _hooks.Count - 1; i >= 0; i--)
			_hooks[i].Dispose();
		_hooks.Clear();
	}

	private void Hook(Type type, string method, Type[] input, Delegate target)
	{
		var resolved = type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
			BindingFlags.Instance | BindingFlags.DeclaredOnly, binder: null, types: input, modifiers: null)
			?? throw new MissingMethodException(type.FullName, method);
		_hooks.Add(new Hook(resolved, target));
	}

	private void Generate(Action<int, GenerationProgress> original, int seed, GenerationProgress progress)
	{
		if (_generation != null || Main.netMode == NetmodeID.MultiplayerClient ||
			Main.ActiveWorldFileData is not { } world) {
			original(seed, progress);
			return;
		}
		_generation = new(world, seed);
		try {
			original(seed, progress);
		}
		finally {
			_generation = null;
		}
	}

	private bool PlaceDesert(Func<DesertBiome, Point, StructureMap, bool> original, DesertBiome biome, Point at, StructureMap structures)
	{
		bool placed = original(biome, at, structures);
		if (placed && _generation is { } generation && ReferenceEquals(generation.World, Main.ActiveWorldFileData))
			generation.Hive = GenVars.UndergroundDesertHiveLocation;
		return placed;
	}
}
