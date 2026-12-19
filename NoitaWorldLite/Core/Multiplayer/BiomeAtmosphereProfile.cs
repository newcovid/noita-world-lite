using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Multiplayer;

// Values are one-based indices into the stable profile slots.
internal enum BiomeRegion : byte { None, Crypt, LavaLake, Winter, WinterCaves, FungiCave, Rainforest, Desert, ExcavationSite, CoalMine }

/// <summary>The ordinary world's resolved appearance and runtime parameters, in fixed wire order.</summary>
internal sealed class BiomeAtmosphereProfile
{
	// Keep existing slots stable for both the wire profile and per-character modifier visits.
	private static readonly string[] Zones = ["crypt", "lavalake", "winter", "winter_caves", "fungicave",
		"rainforest", "desert", "excavationsite", "coalmine"];
	internal static readonly BiomeAtmosphereProfile Empty = new(0, new(StringComparer.Ordinal));

	private readonly ushort _present;
	private readonly BiomeAppearance[] _byRegion;
	internal IReadOnlyDictionary<string, BiomeAppearance> Values { get; }
	internal static int KnownMask => (1 << Zones.Length) - 1;

	internal static int ZoneBit(string zone) => Array.IndexOf(Zones, zone) is int slot and >= 0 ? 1 << slot : 0;
	internal static int ZoneBit(BiomeRegion region) => region == BiomeRegion.None ? 0 : 1 << ((int)region - 1);
	internal static string ZoneName(BiomeRegion region) => region == BiomeRegion.None ? null : Zones[(int)region - 1];
	internal BiomeAppearance At(BiomeRegion region) =>
		(uint)region < (uint)_byRegion.Length ? _byRegion[(int)region] : BiomeAppearance.Neutral;
	internal bool HasGameplay { get; }
	internal bool HasCellModifiers { get; }
	internal bool HasConductive { get; }
	internal bool HasFogDelta { get; }

	private BiomeAtmosphereProfile(ushort present, Dictionary<string, BiomeAppearance> values)
	{
		_present = present;
		Values = new ReadOnlyDictionary<string, BiomeAppearance>(values);
		_byRegion = new BiomeAppearance[Zones.Length + 1];
		_byRegion[0] = BiomeAppearance.Neutral;
		for (int i = 0; i < Zones.Length; i++)
			_byRegion[i + 1] = values.GetValueOrDefault(Zones[i], BiomeAppearance.Neutral);
		foreach (BiomeAppearance value in values.Values) {
			if (value.Gameplay is { } gp) {
				HasGameplay = true;
				HasCellModifiers |= gp.Cells.Any;
				HasConductive |= gp.Conductive;
			}
			HasFogDelta |= value.FogDelta != 0;
		}
	}

	internal static BiomeAtmosphereProfile Capture(IReadOnlyDictionary<string, BiomeAppearance> source)
	{
		ArgumentNullException.ThrowIfNull(source);
		var values = new Dictionary<string, BiomeAppearance>(StringComparer.Ordinal);
		ushort present = 0;
		for (int i = 0; i < Zones.Length; i++) {
			string zone = Zones[i];
			if (!source.TryGetValue(zone, out var value) || value == BiomeAppearance.Neutral)
				continue;
			if (!Valid(value)) throw new ArgumentException("Invalid biome appearance.", nameof(source));
			present |= (ushort)(1 << i);
			values.Add(zone, value);
		}
		return present == 0 ? Empty : new(present, values);
	}

	internal BiomeAtmosphereProfile WithGameplay(bool enabled)
	{
		if (enabled || !HasGameplay) return this;
		var values = new Dictionary<string, BiomeAppearance>(StringComparer.Ordinal);
		foreach (var (zone, appearance) in Values) {
			var value = appearance with { Gameplay = null };
			if (!value.HasModifier) value = value with { Banner = null };
			values.Add(zone, value);
		}
		return Capture(values);
	}

	internal void Write(BinaryWriter writer)
	{
		writer.Write(_present);
		for (int i = 0; i < Zones.Length; i++) {
			if ((_present & (1 << i)) == 0) continue;
			BiomeAppearance value = Values[Zones[i]];
			writer.Write(value.Red);
			writer.Write(value.Green);
			writer.Write(value.Blue);
			writer.Write(value.Grayscale);
			writer.Write(value.Dust);
			writer.Write((byte)((value.Banner.HasValue ? 1 : 0) | (value.Gameplay.HasValue ? 2 : 0) | (value.FogDelta != 0 ? 4 : 0)));
			if (value.Banner is { } banner) banner.Write(writer);
			if (value.Gameplay is { } effects) {
				writer.Write(effects.Cells.Extinguish);
				writer.Write(effects.Cells.Freeze);
				writer.Write(effects.Cells.Unfreeze);
				writer.Write(effects.StainChance);
				writer.Write(effects.StainAmount);
				writer.Write(effects.Conductive);
				writer.Write(effects.Gravity);
				writer.Write(effects.ProjectileDrag);
			}
			if (value.FogDelta != 0) writer.Write(value.FogDelta);
		}
	}

	internal static BiomeAtmosphereProfile Read(BinaryReader reader)
	{
		ushort present = reader.ReadUInt16();
		if ((present & ~KnownMask) != 0) throw new InvalidDataException("Unknown biome appearance slot.");
		var values = new Dictionary<string, BiomeAppearance>(StringComparer.Ordinal);
		for (int i = 0; i < Zones.Length; i++) {
			if ((present & (1 << i)) == 0) continue;
			BiomeAppearance value = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
			if (!Valid(value)) throw new InvalidDataException("Invalid biome appearance.");
			byte flags = reader.ReadByte();
			if (flags > 7) throw new InvalidDataException("Invalid biome profile flags.");
			if ((flags & 1) != 0) value = value with { Banner = ImportantNotice.Read(reader) };
			if ((flags & 2) != 0) {
				var cells = new CellModifiers(reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
				byte stainChance = reader.ReadByte(), stainAmount = reader.ReadByte(), conductive = reader.ReadByte();
				if (conductive > 1) throw new InvalidDataException("Invalid biome conductivity.");
				value = value with { Gameplay = new(cells, stainChance, stainAmount, conductive == 1, reader.ReadSingle(), reader.ReadSingle()) };
			}
			if ((flags & 4) != 0) {
				sbyte fog = reader.ReadSByte();
				if (fog == 0) throw new InvalidDataException("Invalid biome fog delta.");
				value = value with { FogDelta = fog };
			}
			if (!Valid(value) || value == BiomeAppearance.Neutral) throw new InvalidDataException("Invalid biome profile.");
			values.Add(Zones[i], value);
		}
		Protocol.End(reader);
		return present == 0 ? Empty : new(present, values);
	}

	private static bool Valid(BiomeAppearance value) => value.Red is >= 0f and <= 4f && value.Green is >= 0f and <= 4f &&
		value.Blue is >= 0f and <= 4f && value.Grayscale is >= 0f and <= 1f && value.Dust is >= 0f and <= 1f &&
		(value.Gameplay is not { } effects || effects != BiomeGameplay.Neutral && effects.Gravity is >= 0f and <= 4f &&
			effects.ProjectileDrag is >= 0f and <= 4f && effects.StainChance <= 100 && effects.Cells.Extinguish <= 100 &&
			effects.Cells.Freeze <= 100 && effects.Cells.Unfreeze <= 100) &&
		(value.Banner is not { } banner || (value.HasModifier &&
			banner.Description == "" && ImportantNotice.TryCreate(banner.Title, "", banner.Decoration, out var checkedBanner) && banner == checkedBanner));
}
