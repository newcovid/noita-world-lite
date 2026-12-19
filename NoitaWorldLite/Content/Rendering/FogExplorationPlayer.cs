using System;
using System.Collections.Generic;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Rendering;

/// <summary>The character owns its remembered exploration for each ordinary world.</summary>
public sealed class FogExplorationPlayer : ModPlayer
{
	private const int Version = 1;
	private const int MaxWorlds = 64;
	private const int MaxSide = 4096;
	private const int MaxGridBytes = 1024 * 1024;
	private const int MaxSavedBytes = 16 * MaxGridBytes;
	private sealed record Grid(int Width, int Height, byte[] Raw);
	private readonly Dictionary<Guid, Grid> _worlds = new();
	private int _bytes;
	private bool _warnedUnavailable;

	/// <summary>A renderer that acquires the live grid must lock it while changing its raw visibility.</summary>
	internal byte[] Bind(Guid world, int width, int height)
	{
		lock (_worlds) {
			if (_worlds.TryGetValue(world, out Grid saved)) {
				if (saved.Width == width && saved.Height == height)
					return saved.Raw;
			}
			else if (world != Guid.Empty && ValidSize(width, height) && Fits(width * height)) {
				byte[] raw = new byte[width * height];
				_worlds.Add(world, new Grid(width, height, raw));
				_bytes += raw.Length;
				return raw;
			}
			if (!_warnedUnavailable) {
				_warnedUnavailable = true;
				Mod?.Logger.Warn("Exploration fog is session-local for this world because its saved grid has an incompatible shape or the character's fog storage is full.");
			}
			return null;
		}
	}

	private static bool ValidSize(int width, int height) =>
		width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && width * height <= MaxGridBytes;

	private bool Fits(int bytes) => _worlds.Count < MaxWorlds && bytes <= MaxSavedBytes - _bytes;
	private static object Field(TagCompound tag, string key) => tag.TryGet<object>(key, out var value) ? value : null;

	public override void SaveData(TagCompound tag)
	{
		lock (_worlds) {
			if (_worlds.Count == 0)
				return;
			var worlds = new List<TagCompound>(_worlds.Count);
			foreach ((Guid world, Grid grid) in _worlds) {
				byte[] snapshot;
				lock (grid.Raw)
					snapshot = (byte[])grid.Raw.Clone();
				worlds.Add(new TagCompound {
					["world"] = world.ToString("D"), ["version"] = Version,
					["width"] = grid.Width, ["height"] = grid.Height, ["raw"] = snapshot,
				});
			}
			tag["worlds"] = worlds;
		}
	}

	public override void LoadData(TagCompound tag)
	{
		lock (_worlds) {
			_worlds.Clear();
			_bytes = 0;
			_warnedUnavailable = false;
			if (!tag.TryGet<object>("worlds", out var saved) || saved is not IList<TagCompound> worlds)
				return;
			foreach (TagCompound entry in worlds) {
				if (_worlds.Count == MaxWorlds)
					break;
				if (entry == null || Field(entry, "world") is not string name || !Guid.TryParseExact(name, "D", out Guid world) || world == Guid.Empty ||
					Field(entry, "version") is not int version || version != Version || Field(entry, "width") is not int width || Field(entry, "height") is not int height ||
					!ValidSize(width, height) || Field(entry, "raw") is not byte[] raw || raw.Length != width * height || !Fits(raw.Length) || _worlds.ContainsKey(world))
					continue;
				_worlds.Add(world, new Grid(width, height, (byte[])raw.Clone()));
				_bytes += raw.Length;
			}
		}
	}
}
