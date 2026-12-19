using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace NoitaWorld.Core.Data;

/// <summary>The physical debit for one accepted press on an ordinary Noita potion.</summary>
internal sealed record PotionDrink(PotionDrink.Part[] Doses, Dictionary<string, float> Remaining)
{
	internal readonly record struct Part(string Name, ushort Material, float Amount);

	internal static PotionDrink Plan(IReadOnlyDictionary<string, float> contents, Func<string, ushort> materialId)
	{
		var doses = new List<Part>();
		foreach (var (name, count) in contents) {
			if (!(count > 0 && float.IsFinite(count))) continue;
			ushort id = materialId(name);
			if (id != 0) doses.Add(new(name, id, Math.Min(count, 100f)));
		}
		if (doses.Count == 0) return null;
		doses.Sort(static (a, b) => a.Material != b.Material ? a.Material.CompareTo(b.Material) : StringComparer.Ordinal.Compare(a.Name, b.Name));
		var remaining = new Dictionary<string, float>(contents, StringComparer.Ordinal);
		foreach (var dose in doses) {
			float left = contents[dose.Name] - dose.Amount;
			if (left > 0) remaining[dose.Name] = left;
			else remaining.Remove(dose.Name);
		}
		return new(doses.ToArray(), remaining);
	}

	internal static Guid Fingerprint(IReadOnlyDictionary<string, float> contents)
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		foreach (var entry in contents.OrderBy(static entry => entry.Key, StringComparer.Ordinal)) {
			writer.Write(entry.Key);
			writer.Write(entry.Value);
		}
		return new Guid(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)).AsSpan(0, 16));
	}

	internal const uint FlashFrames = 15;

	internal static float Flash(uint drawnAt, uint drankAt) =>
		1f - Math.Min(unchecked(drawnAt - drankAt), FlashFrames) / (float)FlashFrames;
}
