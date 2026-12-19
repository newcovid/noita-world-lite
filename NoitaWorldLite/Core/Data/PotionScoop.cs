using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Data;

/// <summary>
/// Pure handheld scooping logic for Noita flasks (liquids/slimes) and powder pouches (loose powders).
/// Mirrors Noita's enabled_in_hand MaterialSuckerComponent while blocking synthetic host bridge materials
/// (such as Terraria Shimmer) and loose gold powder (reserved for direct wallet redemption).
/// </summary>
public sealed record PotionScoop(
	PotionScoop.CellTake[] TakenCells,
	Dictionary<string, int> Added,
	Dictionary<string, float> Updated,
	int TotalTaken)
{
	public const byte NetworkBatch = 6;
	public const int DefaultLiquidPerFrame = 5;
	public const int DefaultPowderPerFrame = 10;
	public const int LiquidMaterialType = 0;
	public const int PowderMaterialType = 1;

	public readonly record struct CellTake(int X, int Y, ushort Material, string Name, bool Host);
	public readonly record struct SampleBox(int MinX, int MinY, int MaxX, int MaxY);

	private static readonly HashSet<string> BlockedMaterials = new(StringComparer.Ordinal) {
		"fusion_shimmer",
		"fusion_honey",
		"gold",
		"gold_radioactive",
	};

	public static bool IsBlockedMaterial(string name) =>
		string.IsNullOrEmpty(name) ||
		BlockedMaterials.Contains(name) ||
		name.StartsWith("fusion_", StringComparison.Ordinal);

	public static int RemainingCapacity(IReadOnlyDictionary<string, float> contents, int capacity)
	{
		if (capacity <= 0)
			return 0;
		double total = 0;
		if (contents != null) {
			foreach (float amount in contents.Values)
				if (float.IsFinite(amount) && amount > 0)
					total += amount;
		}
		if (total >= capacity)
			return 0;
		return (int)Math.Floor(capacity - total);
	}

	public static bool CanScoop(CellMaterialTable table, ushort material, int materialType)
	{
		if (table == null || material == 0 || material >= table.Kind.Length)
			return false;
		if (table.Static[material] || table.Rigid[material])
			return false;
		string name = table.Name(material);
		if (IsBlockedMaterial(name))
			return false;
		return materialType switch {
			LiquidMaterialType => table.Kind[material] == CellKind.Liquid ||
				table.Kind[material] == CellKind.Solid && !table.Sand[material] && !table.Rigid[material],
			PowderMaterialType => table.Sand[material],
			_ => false,
		};
	}

	public static bool CanScoopEffective(NoitaMaterials rules, ushort material, int materialType)
	{
		if (rules == null || material == 0)
			return false;
		ushort effective = rules.EffectiveOf(material);
		return CanScoop(rules.Table, material, materialType) && CanScoop(rules.Table, effective, materialType);
	}

	/// <summary>
	/// Scans one or more cell rectangles around the held container and scoops up to <paramref name="maxCells"/>
	/// matching cells without exceeding <paramref name="capacity"/>. When <paramref name="consume"/> is true,
	/// cells are removed from <paramref name="world"/> immediately.
	/// </summary>
	public static PotionScoop Collect(
		CellWorld world,
		IReadOnlyDictionary<string, float> contents,
		int capacity,
		int materialType,
		int maxCells,
		ReadOnlySpan<SampleBox> boxes,
		bool consume = true)
	{
		if (world?.Rules is not { } rules || maxCells <= 0)
			return null;
		int room = RemainingCapacity(contents, capacity);
		int budget = Math.Min(room, maxCells);
		if (budget <= 0)
			return null;

		var table = rules.Table;
		bool allowHost = materialType == LiquidMaterialType;
		var taken = new List<CellTake>(Math.Min(budget, 64));
		var seen = new HashSet<(int X, int Y)>();
		var added = new Dictionary<string, int>(StringComparer.Ordinal);

		foreach (var box in boxes) {
			if (taken.Count >= budget)
				break;
			int minX = Math.Min(box.MinX, box.MaxX), maxX = Math.Max(box.MinX, box.MaxX);
			int minY = Math.Min(box.MinY, box.MaxY), maxY = Math.Max(box.MinY, box.MaxY);
			// Scan bottom-up so shallow puddles at the player's feet or cup rim fill reliably.
			for (int y = maxY; y >= minY && taken.Count < budget; y--) {
				for (int x = minX; x <= maxX && taken.Count < budget; x++) {
					if (!world.InBounds(x, y) || !seen.Add((x, y)))
						continue;
					ushort m = world.Get(x, y);
					bool host = m == 0 && allowHost;
					if (host)
						m = world.LiveHostLiquidAt(x, y);
					if (m == 0)
						continue;
					if (!CanScoopEffective(rules, m, materialType))
						continue;
					ushort effective = rules.EffectiveOf(m);
					if (consume) {
						bool ok = host ? world.TakeHostCell(x, y) : world.Set(x, y, 0);
						if (!ok)
							continue;
					}
					string name = table.Name(effective);
					taken.Add(new(x, y, effective, name, host));
					added[name] = added.GetValueOrDefault(name) + 1;
				}
			}
		}

		if (taken.Count == 0)
			return null;

		var updated = contents != null
			? new Dictionary<string, float>(contents, StringComparer.Ordinal)
			: new Dictionary<string, float>(StringComparer.Ordinal);
		foreach (var (name, count) in added) {
			float current = updated.TryGetValue(name, out float have) && float.IsFinite(have) && have > 0 ? have : 0f;
			updated[name] = current + count;
		}
		return new(taken.ToArray(), added, updated, taken.Count);
	}

	/// <summary>Validates that a server-proposed scoop result adds 1..maxAdded legal cells without losing contents or overfilling.</summary>
	public static bool IsValidClientDelta(
		IReadOnlyDictionary<string, float> before,
		IReadOnlyDictionary<string, float> after,
		int capacity,
		int maxAdded,
		CellMaterialTable table,
		int materialType)
	{
		if (after == null || capacity <= 0 || maxAdded <= 0 || table == null)
			return false;
		double totalAfter = 0;
		double totalDelta = 0;
		if (before != null) {
			foreach (var (name, prev) in before) {
				if (!(prev > 0 && float.IsFinite(prev)))
					continue;
				if (!after.TryGetValue(name, out float next) || !float.IsFinite(next) || next < prev)
					return false;
			}
		}
		foreach (var (name, next) in after) {
			if (!float.IsFinite(next) || next <= 0)
				return false;
			totalAfter += next;
			float prev = before != null && before.TryGetValue(name, out float have) && float.IsFinite(have) && have > 0 ? have : 0f;
			double delta = next - prev;
			if (delta < 0)
				return false;
			if (delta > 0) {
				ushort id = table.Id(name);
				if (!CanScoop(table, id, materialType))
					return false;
				totalDelta += delta;
			}
		}
		return totalDelta >= 1 && totalDelta <= maxAdded + 0.001 && totalAfter <= capacity + 0.001;
	}
}
