using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.IO;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>The ordinary Terraria world's counters and Lua state used by shared spell components.</summary>
public sealed class LiteWorldState : ModSystem
{
	private sealed record SaveRequest(TWorld World, WorldFileData File, NativeGoldSaving.Lease Lease,
		Action Capture, TaskCompletionSource<bool> Done);
	private static readonly object SaveSync = new();
	private static readonly Queue<SaveRequest> Saves = new();
	private static TWorld _saveWorld;
	private static NativeGoldSaving.Lease _leased;
	private static TagCompound _pending;

	public override void PostUpdateEverything()
	{
		while (true) {
			SaveRequest save;
			lock (SaveSync) {
				if (!Saves.TryDequeue(out save)) return;
				if (!Matches(save.World, save.File) || save.Lease != null && _leased != null) {
					save.Done.SetResult(false);
					continue;
				}
				if (save.Lease != null) _leased = save.Lease;
			}
			try {
				save.Capture();
				save.Done.SetResult(true);
			}
			catch (Exception ex) { save.Done.SetException(ex); }
		}
	}

	private static bool Matches(TWorld world, WorldFileData file) =>
		world != null && ReferenceEquals(_saveWorld, world) && ReferenceEquals(TWorld.Instance, world) &&
		ReferenceEquals(Main.ActiveWorldFileData, file);

	internal static void OpenSaveWorld(TWorld world)
	{
		lock (SaveSync) _saveWorld = world;
	}

	internal static void CloseSaveWorld(TWorld world)
	{
		lock (SaveSync) {
			if (world == null || !ReferenceEquals(_saveWorld, world)) return;
			_saveWorld = null;
			while (Saves.TryDequeue(out var save)) save.Done.SetResult(false);
		}
	}

	/// <summary>Dedicated autosaves take a coherent snapshot between simulation updates.</summary>
	internal static void CaptureForSave(Action capture)
	{
		if (Program.IsMainThread) { capture(); return; }
		if (!CaptureForSave(TWorld.Instance, Main.ActiveWorldFileData, null, capture))
			throw new OperationCanceledException("World changed while waiting for a save capture.");
	}

	internal static bool CaptureForSave(NativeGoldSaving.Lease lease, Action capture) =>
		CaptureForSave(lease.World, lease.File, lease, capture);

	private static bool CaptureForSave(TWorld world, WorldFileData file, NativeGoldSaving.Lease lease, Action capture)
	{
		var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (SaveSync) {
			if (!Matches(world, file)) return false;
			Saves.Enqueue(new(world, file, lease, capture, done));
		}
		return done.Task.GetAwaiter().GetResult();
	}

	internal static bool TryStartWriter(NativeGoldSaving.Lease lease)
	{
		lock (SaveSync) return ReferenceEquals(_leased, lease) && Matches(lease.World, lease.File);
	}

	internal static bool IsSaving(TWorld world)
	{
		lock (SaveSync) return _leased is { } lease && ReferenceEquals(lease.World, world) && Matches(world, lease.File);
	}

	internal static void EndWriter(NativeGoldSaving.Lease lease)
	{
		lock (SaveSync)
			if (ReferenceEquals(_leased, lease)) _leased = null;
	}

	public override void ClearWorld()
	{
		CloseSaveWorld(TWorld.Instance);
		SubworldRun.Stats.Clear();
		SubworldRun.EnemiesKilled = 0;
		_pending = null;
	}

	public override void OnWorldLoad() => NoitaWorldGen.Seed = Main.ActiveWorldFileData.Seed;

	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<LiteWorldState>(tag)) return;
		if (!Program.IsMainThread && !WorldGen.generatingWorld && Runtime.TWorld.Instance != null) {
			if (Main.netMode == NetmodeID.Server) { CaptureForSave(() => SaveWorldData(tag)); return; }
			if (!Main.gameMenu) { Main.RunOnMainThread(() => SaveWorldData(tag)).GetAwaiter().GetResult(); return; }
		}
		tag["kills"] = SubworldRun.EnemiesKilled;
		var stats = new TagCompound();
		foreach (var (key, value) in SubworldRun.Stats) stats[key] = value;
		tag["stats"] = stats;
		if (Runtime.TWorld.Instance is { } world) {
			tag["flags"] = world.RunFlags.ToList();
			tag["globals"] = world.Globals.Select(p => new TagCompound { ["key"] = p.Key, ["value"] = p.Value }).ToList();
		}
	}

	public override void LoadWorldData(TagCompound tag)
	{
		SubworldRun.EnemiesKilled = tag.GetLong("kills");
		SubworldRun.Stats.Clear();
		foreach (var (key, value) in tag.GetCompound("stats"))
			if (value is long count) SubworldRun.Stats[key] = count;
		_pending = tag;
		RestoreRuntime();
	}

	internal static void RestoreRuntime()
	{
		if (_pending == null || Runtime.TWorld.Instance is not { } world) return;
		world.RunFlags.Clear();
		world.RunFlags.UnionWith(_pending.GetList<string>("flags"));
		world.Globals.Clear();
		foreach (var pair in _pending.GetList<TagCompound>("globals"))
			world.Globals[pair.GetString("key")] = pair.GetString("value");
		_pending = null;
	}
}

// Stable host names keep common runtime patches small. All state belongs to this one Terraria world.
public static class SubworldRun
{
	public static int NewGamePlusCount => 0;
	public static long EnemiesKilled;
	public static readonly Dictionary<string, long> Stats = new();
	public static long Count(string key) => Stats[key] = Stats.GetValueOrDefault(key) + 1;
	public static void RestoreRuntime() => LiteWorldState.RestoreRuntime();
}

public static class NoitaWorldGen
{
	public static long Seed;
	public static int WorldIndex => 0;
	public static Core.WorldGen.WorldGenerator.Kind Kind => Core.WorldGen.WorldGenerator.Kind.Normal;
	public static bool ProtectedTile(int x, int y) => false;
}

public static class SubworldTravel
{
	public static int Index => 0;
}

public static class NoitaMap
{
	public sealed class TexturePhase
	{
		public (int x, int y) Point(int x, int y) => (x, y);
	}
	public static TexturePhase Phase { get; } = new();
	public static Vector2? ToMap(float x, float y, bool nearest = false) => null;
	public static (Vector2 at, bool exact, string piece)? ToWorld(float x, float y) => null;
}

public static class EntityCarry
{
	public static bool Owns(NoitaEntity entity) => false;
}

public static class WorldBoundary
{
	public static bool Present => false;
	public static bool HasCursedRock(int x, int y, Tile tile) => false;
	public static bool InTowerWall(float x, float y) => false;
}
