using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Pure rules and bounded per-tick / per-tile budgets for host-to-CellWorld matter coupling
/// (wiring pulses, dynamic fire/water projectile cell coupling, and static-fire exclusions).
/// </summary>
public sealed class MatterCouplingBudget
{
	/// <summary>Minimum ticks between wiring electric walker spawns at the same tile.</summary>
	public const int WireCooldownTicks = 30;

	/// <summary>Maximum wiring-triggered electric walkers spawned globally per tick.</summary>
	public const int MaxWireElectricPulsesPerTick = 6;

	/// <summary>Minimum ticks between CellWorld ignition scans for a single projectile.</summary>
	public const int ProjectileCellTouchCooldownTicks = 8;

	/// <summary>Minimum ticks between empty CellWorld ignition scans for a single fire projectile.</summary>
	public const int ProjectileEmptyScanCooldownTicks = 2;

	/// <summary>Minimum ticks between CellWorld extinguish scans for a single water-spray projectile.</summary>
	public const int ProjectileExtinguishCooldownTicks = 2;

	/// <summary>Maximum cell ignitions triggered globally by host fire projectiles per tick.</summary>
	public const int MaxProjectileIgnitionsPerTick = 16;

	/// <summary>Maximum cell extinguishes triggered globally by host water projectiles per tick.</summary>
	public const int MaxProjectileExtinguishesPerTick = 48;

	/// <summary>Maximum Noita-pixel radius for dynamic fire projectile ignition.</summary>
	public const int FireIgnitionRadiusNoitaPx = 6;

	/// <summary>Maximum Noita-pixel radius for water-spray projectile extinguishment.</summary>
	public const int WaterExtinguishRadiusNoitaPx = 8;

	/// <summary>Maximum tracked wire tiles in the cooldown ring to keep memory bounded.</summary>
	public const int MaxWireCooldownEntries = 2048;

	/// <summary>Static placed fire furniture (Torches, Campfires, Furnaces, Fireplaces) never auto-ignites CellWorld.</summary>
	public const bool AllowStaticTileAutoIgnition = false;

	/// <summary>Ordinary CellWorld electricity never invokes Wiring.TripWire (strictly one-way Wiring -> CellWorld).</summary>
	public const bool AllowWireFromCellElectricity = false;

	// Known vanilla static fire furniture tile IDs (mirrored in pure Core without referencing host tile IDs).
	public const int TileTorches = 4;
	public const int TileFurnaces = 17;
	public const int TileHellforge = 77;
	public const int TileAdamantiteForge = 133;
	public const int TileCampfire = 215;
	public const int TileFireplace = 405;

	private struct WireSlot
	{
		public long Key;
		public ulong Tick;
		public bool Used;
	}

	private readonly WireSlot[] _wireSlots;
	private readonly Dictionary<long, int> _wireSlotByKey;
	private int _wireCursor;

	private ulong _wireTick;
	private int _wirePulsesThisTick;

	private ulong _igniteTick;
	private int _ignitionsThisTick;

	private ulong _extinguishTick;
	private int _extinguishesThisTick;

	public MatterCouplingBudget(int wireCapacity = MaxWireCooldownEntries)
	{
		int capacity = Math.Max(1, wireCapacity);
		_wireSlots = new WireSlot[capacity];
		_wireSlotByKey = new Dictionary<long, int>(capacity);
	}

	public int WireCapacity => _wireSlots.Length;
	public int TrackedWireTileCount => _wireSlotByKey.Count;

	/// <summary>Returns the center of tile (<paramref name="tx"/>, <paramref name="ty"/>) in 4x Noita cell coordinates.</summary>
	public static (float X, float Y) TileCenterNoitaCell(int tx, int ty) =>
		(tx * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile * 0.5f,
			ty * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile * 0.5f);

	public static bool IsExcludedStaticFireTile(int tileType) => tileType is
		TileTorches or
		TileFurnaces or
		TileHellforge or
		TileAdamantiteForge or
		TileCampfire or
		TileFireplace;

	public static bool CanStaticFireSourceIgniteCell(int tileType) => AllowStaticTileAutoIgnition && !IsExcludedStaticFireTile(tileType);

	public void Reset()
	{
		Array.Clear(_wireSlots);
		_wireSlotByKey.Clear();
		_wireCursor = 0;
		_wireTick = 0;
		_wirePulsesThisTick = 0;
		_igniteTick = 0;
		_ignitionsThisTick = 0;
		_extinguishTick = 0;
		_extinguishesThisTick = 0;
	}

	/// <summary>Read-only pre-check for wiring pulse budget and per-tile cooldown without mutating state.</summary>
	public bool CanTriggerWirePulse(int tx, int ty, ulong currentTick)
	{
		if (_wirePulsesThisTick >= MaxWireElectricPulsesPerTick && _wireTick == currentTick)
			return false;

		if (_wireSlotByKey.TryGetValue(TileKey(tx, ty), out int existingSlot)) {
			ulong lastTick = _wireSlots[existingSlot].Tick;
			if (currentTick >= lastTick && currentTick - lastTick < WireCooldownTicks)
				return false;
		}

		return true;
	}

	public bool TryConsumeWirePulse(int tx, int ty, ulong currentTick)
	{
		if (_wirePulsesThisTick == 0 || _wireTick != currentTick) {
			_wireTick = currentTick;
			_wirePulsesThisTick = 0;
		}
		if (_wirePulsesThisTick >= MaxWireElectricPulsesPerTick)
			return false;

		long key = TileKey(tx, ty);
		if (_wireSlotByKey.TryGetValue(key, out int existingSlot)) {
			ulong lastTick = _wireSlots[existingSlot].Tick;
			if (currentTick >= lastTick && currentTick - lastTick < WireCooldownTicks)
				return false;
			_wireSlots[existingSlot].Tick = currentTick;
			_wirePulsesThisTick++;
			return true;
		}

		int slot = _wireCursor;
		_wireCursor = (slot + 1) % _wireSlots.Length;
		if (_wireSlots[slot].Used)
			_wireSlotByKey.Remove(_wireSlots[slot].Key);

		_wireSlots[slot] = new WireSlot { Key = key, Tick = currentTick, Used = true };
		_wireSlotByKey[key] = slot;
		_wirePulsesThisTick++;
		return true;
	}

	public static bool CanProjectileTouchCells(bool hasTouched, ulong lastTouchTick, ulong currentTick) =>
		!hasTouched || currentTick < lastTouchTick || currentTick - lastTouchTick >= ProjectileCellTouchCooldownTicks;

	public static bool CanProjectileScanEmptyCells(bool hasScannedEmpty, ulong lastEmptyScanTick, ulong currentTick) =>
		!hasScannedEmpty || currentTick < lastEmptyScanTick || currentTick - lastEmptyScanTick >= ProjectileEmptyScanCooldownTicks;

	public static bool CanProjectileExtinguishCells(bool hasTouched, ulong lastTouchTick, ulong currentTick) =>
		!hasTouched || currentTick < lastTouchTick || currentTick - lastTouchTick >= ProjectileExtinguishCooldownTicks;

	public bool HasProjectileIgnitionBudget(ulong currentTick) =>
		_ignitionsThisTick == 0 || _igniteTick != currentTick || _ignitionsThisTick < MaxProjectileIgnitionsPerTick;

	public bool TryConsumeProjectileIgnition(ulong currentTick)
	{
		if (_ignitionsThisTick == 0 || _igniteTick != currentTick) {
			_igniteTick = currentTick;
			_ignitionsThisTick = 0;
		}
		if (_ignitionsThisTick >= MaxProjectileIgnitionsPerTick)
			return false;
		_ignitionsThisTick++;
		return true;
	}

	public bool HasProjectileExtinguishBudget(ulong currentTick) =>
		_extinguishesThisTick == 0 || _extinguishTick != currentTick || _extinguishesThisTick < MaxProjectileExtinguishesPerTick;

	public bool TryConsumeProjectileExtinguish(ulong currentTick)
	{
		if (_extinguishesThisTick == 0 || _extinguishTick != currentTick) {
			_extinguishTick = currentTick;
			_extinguishesThisTick = 0;
		}
		if (_extinguishesThisTick >= MaxProjectileExtinguishesPerTick)
			return false;
		_extinguishesThisTick++;
		return true;
	}

	private static long TileKey(int tx, int ty) => ((long)ty << 32) | (uint)tx;
}
