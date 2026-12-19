using System.Collections.Generic;
using System.Text.Json;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The running clock, weather and event counters carried across a world transition.</summary>
public sealed record WorldWeather
{
	public Dictionary<string, bool> Flags { get; init; } = new();
	public Dictionary<string, double> Numbers { get; init; } = new();
	public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(this);
	public static WorldWeather Load(byte[] bytes) => JsonSerializer.Deserialize<WorldWeather>(bytes);
}
