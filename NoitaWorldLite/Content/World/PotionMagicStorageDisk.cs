using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Content.Items;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>Read a saved Magic Storage Heart and its official connected Units independently of the active game.</summary>
internal static class PotionMagicStorageDisk
{
	internal readonly record struct Position(int X, int Y);
	internal sealed record Unit(Position Where, IReadOnlyList<TagCompound> Items);
	internal sealed record Receipt(Guid World, Position Heart, IReadOnlyList<Unit> Units, string NativeHash, string SidecarHash,
		Guid Endpoint);

	internal static Receipt Read(string path, Guid world, Position heart)
	{
		using var native = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		using var sidecar = File.Open(Path.ChangeExtension(path, ".twld"), FileMode.Open, FileAccess.Read, FileShare.Read);
		if (NaturalPotionDiskReader.ReadNativeWorld(native) != world)
			throw new InvalidDataException("The verified Magic Storage files belong to a different world.");
		var root = NaturalPotionDiskReader.ReadCompleteSidecar(sidecar);
		var entities = root.GetList<TagCompound>("tileEntities").Where(tag => tag.GetString("mod") == "MagicStorage").ToArray();
		var storedHeart = ExactEntity(entities, "TEStorageHeart", heart);
		var data = storedHeart.GetCompound("data");
		var units = new List<Unit>();
		var centers = new Dictionary<Position, TagCompound> { [heart] = data };
		foreach (Position point in Network(data)) {
			if (OptionalEntity(entities, "TERemoteAccess", point) is not { } remote) continue;
			var linked = remote.GetCompound("data");
			if (!PointsTo(linked.GetCompound("Center"), heart) && !PointsTo(linked.GetCompound("Locator"), heart))
				throw new InvalidDataException("The real saved remote access does not point to the selected Heart.");
			if (!centers.TryAdd(point, linked))
				throw new InvalidDataException("The saved remote access is repeated.");
		}
		var positions = new HashSet<Position>();
		foreach (var (center, saved) in centers) {
			var connected = Network(saved).ToHashSet();
			if (saved.GetList<TagCompound>("StorageUnits").Any(entry => !connected.Contains(Locate(entry, "X", "Y"))))
				throw new InvalidDataException("The saved storage-unit indexes disagree.");
			foreach (Position point in connected) {
				if (OptionalEntity(entities, "TEStorageUnit", point) is not { } row) continue;
				var unit = row.GetCompound("data");
				if (!PointsTo(unit.GetCompound("Center"), center) || !positions.Add(point))
					throw new InvalidDataException("A real saved Unit points to a different center or is repeated.");
				units.Add(new(point, unit.GetList<TagCompound>("Items").ToArray()));
			}
		}
		native.Position = 0;
		sidecar.Position = 0;
		var generations = root.GetList<TagCompound>("modData").Where(row =>
			row.GetString("mod") == NaturalPotionPayload.ModName && row.GetString("name") == nameof(PotionMagicStorageCustody))
			.SelectMany(row => row.GetCompound("data").GetList<TagCompound>(PotionMagicStorageCustody.Generations))
			.Where(row => row.GetInt("x") == heart.X && row.GetInt("y") == heart.Y).Take(2).ToArray();
		Guid endpoint = Guid.Empty;
		if (generations.Length > 1 || generations is [var mark] &&
			(!Guid.TryParseExact(mark.GetString("id"), "N", out endpoint) || endpoint == Guid.Empty))
			throw new InvalidDataException("The actual Magic Storage Heart generation is ambiguous.");
		return new(world, heart, units, Convert.ToHexString(SHA256.HashData(native)), Convert.ToHexString(SHA256.HashData(sidecar)), endpoint);
	}

	private static IEnumerable<Position> Network(TagCompound data) => data.GetCompound("networkMeta").GetCompound("components")
		.GetList<TagCompound>("locations").Select(tag => Locate(tag, "x", "y"));

	private static TagCompound ExactEntity(IEnumerable<TagCompound> entities, string type, Position position) =>
		OptionalEntity(entities, type, position) ?? throw new InvalidDataException("The real saved Magic Storage tile entity is missing.");

	private static TagCompound OptionalEntity(IEnumerable<TagCompound> entities, string type, Position position)
	{
		var matches = entities.Where(tag => tag.GetString("name") == type && Locate(tag, "X", "Y") == position)
			.Take(2).ToArray();
		return matches.Length <= 1 ? matches.SingleOrDefault() :
			throw new InvalidDataException("The real saved Magic Storage tile entity is ambiguous.");
	}

	private static bool PointsTo(TagCompound tag, Position position) =>
		tag.ContainsKey("X") && tag.ContainsKey("Y") && tag.GetShort("X") == position.X && tag.GetShort("Y") == position.Y;

	private static Position Locate(TagCompound record, string x, string y) =>
		new(Coordinate(record, x), Coordinate(record, y));

	private static int Coordinate(TagCompound tag, string key)
	{
		if (!tag.ContainsKey(key))
			throw new InvalidDataException("Magic Storage entity data has no native coordinate.");
		return tag[key] switch {
			short value when value >= 0 => value,
			int value when value is >= 0 and <= short.MaxValue => value,
			_ => throw new InvalidDataException("Magic Storage entity data has an invalid native coordinate."),
		};
	}
}
