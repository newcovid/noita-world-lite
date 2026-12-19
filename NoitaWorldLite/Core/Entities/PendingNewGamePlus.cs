using System;
using System.Text.Json;

namespace NoitaWorld.Core.Entities;

/// <summary>A parallel altar's request, carried with the run until the main world is loaded.</summary>
public sealed record PendingNewGamePlus(int FromWorld, int NextCount, bool DroppedSampo)
{
	public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(this);
	public static PendingNewGamePlus Load(byte[] bytes) => JsonSerializer.Deserialize<PendingNewGamePlus>(bytes);
	public bool Continue(int world, Action returnToMain, Action apply)
	{
		if (world != 0) {
			returnToMain();
			return false;
		}
		apply();
		return true;
	}
}
