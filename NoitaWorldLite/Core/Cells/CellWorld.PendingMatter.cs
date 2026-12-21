using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

public sealed partial class CellWorld
{
	/// <summary>Real matter outside the grid at a save boundary. Cosmetic debris has no saved volume.</summary>
	public readonly record struct PendingMatter(int X, int Y, ushort Material, byte SourceFlags, TileFragmentLook Fragment = default,
		PendingNaturalHeat? Heat = null, bool TerminalBoxHeat = false, bool BarrelWater = false, bool CarriedLiquid = false, int Damage = 0, uint DamageStain = 0, uint DamageMade = 0,
		PendingEmitterCell? Emitter = null)
	{
		internal CellGroundSprite GroundSprite { get; init; }
	}

	public readonly record struct PendingNaturalHeat(ushort Life, uint Age, sbyte Temperature,
		float Drift, byte Rest, byte Fall, uint Origin, uint Stain, uint Made, long ShockAge, uint VerticalSpeedBits = 0);
	public readonly record struct PendingEmitterCell(uint Age, ushort Life, sbyte Direction, uint Colour, bool ExpiresIfUnplaced, int? WaitFrames = null);

	private PendingMatter SavePending(LiftedCell cell)
	{
		uint verticalSpeedBits = cell.Fall != 0 && CellChunk.ValidExplicitVerticalSpeed(cell.VerticalSpeedBits) ? cell.VerticalSpeedBits : 0;
		byte sourceFlags = cell.Fall == 0 || !M.KeepsPausedFall(cell.Mat)
			? (byte)(cell.Flags & ~CellChunk.FallPaused)
			: cell.Flags;
		PendingNaturalHeat? heat = cell.NaturalBoxHeat || cell.TerminalBoxHeat || cell.CarriedLiquid || cell.GroundSprite != null
			? new(cell.Life, unchecked((uint)Frame - cell.Born), cell.Heat, cell.Vx, cell.Rest, cell.Fall,
				cell.Origin, cell.Stain, cell.Made, cell.Shocked > 0 ? Frame - cell.Shocked : -1, verticalSpeedBits)
			: null;
		return new(cell.X, cell.Y, cell.Mat, sourceFlags, cell.Fragment, heat, cell.TerminalBoxHeat, cell.BarrelWater, cell.CarriedLiquid,
			cell.Damage, cell.Damage > 0 ? cell.Stain : 0, cell.Damage > 0 ? (cell.Made != 0 ? cell.Made : MadeColourOf(cell.Mat, cell.Origin)) : 0,
			cell.EmitterCell ? new(unchecked((uint)Frame - cell.Born), cell.Life, (sbyte)Math.Sign(cell.Vx), cell.Made,
				cell.PlacementDeadline != long.MaxValue, cell.PlacementDeadline is long.MaxValue or long.MinValue ? null : (int)Math.Clamp(cell.PlacementDeadline - Frame, -1, 60)) : null) {
			GroundSprite = cell.GroundSprite,
		};
	}
	internal void Drop(LiftedCell cell) => _displaced.Add(cell);
	public PendingMatter[] CapturePendingMatter()
	{
		var cells = new List<PendingMatter>();
		// A saved carried particle uses the same position as live retirement.
		foreach (var p in Particles.Live)
			if (p.PickedUp is { } source)
				cells.Add(SavePending(source.Cell with { X = (int)p.X, Y = (int)p.Y, Flags = (byte)(source.Cell.Flags | p.SourceFlags) }));
			else if (p.CarriesCell)
				cells.Add(new((int)p.X, (int)p.Y, p.Material, (byte)(p.SourceFlags | (p.Spent ? CellChunk.Spent : 0)), p.Fragment, BarrelWater: p.BarrelWater,
					Emitter: p.Birth is { } b ? new(unchecked((uint)Frame - b.Born), b.Life, b.Direction, p.BirthColour, p.ExpiresIfUnplaced) : null));
		foreach (var c in _homeless) cells.Add(SavePending(c));
		foreach (var c in _displaced) cells.Add(SavePending(c));
		foreach (var chunk in Chunks)
			foreach (var c in chunk.Lifted) cells.Add(SavePending(c));
		return cells.ToArray();
	}
	/// <summary>Reopened flying and waiting matter lands through the normal collision-safe placement queue.</summary>
	public void RestorePendingMatter(PendingMatter cell)
	{
		if (cell.Material == 0 || cell.Material >= M.Count) return;
		int x = Width > 0 ? Math.Clamp(cell.X, 0, Width - 1) : cell.X;
		int y = Height > 0 ? Math.Clamp(cell.Y, 0, Height - 1) : cell.Y;
		if (cell.Damage < 0) throw new System.IO.InvalidDataException("saved pending cell damage");
		if (cell.TerminalBoxHeat && !cell.Heat.HasValue)
			throw new System.IO.InvalidDataException("saved terminal electrical pending heat state");
		if (cell.GroundSprite != null && (!IsGroundSpriteMaterial(cell.Material) || !cell.Heat.HasValue))
			throw new System.IO.InvalidDataException("saved pending ground sprite");
		if (cell.CarriedLiquid && (!cell.Heat.HasValue || !LiquidContact.PlainLiquid(this, cell.Material)))
			throw new System.IO.InvalidDataException("saved carried liquid state");
		if (cell.Heat is { } heat) {
			if (!float.IsFinite(heat.Drift)) throw new System.IO.InvalidDataException("saved pending horizontal velocity");
			if (heat.VerticalSpeedBits != 0 && !CellChunk.ValidExplicitVerticalSpeed(heat.VerticalSpeedBits))
				throw new System.IO.InvalidDataException("saved pending vertical velocity");
			uint verticalSpeedBits = heat.Fall == 0 ? 0u : heat.VerticalSpeedBits;
			byte sourceFlags = heat.Fall == 0 || !M.KeepsPausedFall(cell.Material)
				? (byte)(cell.SourceFlags & ~CellChunk.FallPaused)
				: cell.SourceFlags;
			if (cell.GroundSprite == null && (!cell.CarriedLiquid || cell.TerminalBoxHeat) && M.Kind[cell.Material] != CellKind.Fire &&
				((cell.TerminalBoxHeat ? !Rules.Burnable[cell.Material] : cell.Material != Rules.Id("wood_static")) ||
				(sourceFlags & CellChunk.Burning) == 0))
				throw new System.IO.InvalidDataException("saved electrical pending heat material");
			var lifted = new LiftedCell(x, y, cell.Material, heat.Life, unchecked((uint)Frame - heat.Age),
				heat.Temperature, heat.Drift, heat.Rest, heat.Fall, heat.Origin, sourceFlags,
				heat.Stain, Made: heat.Made, Fragment: cell.Fragment, NaturalBoxHeat: cell.GroundSprite == null && !cell.TerminalBoxHeat && !cell.CarriedLiquid,
				TerminalBoxHeat: cell.TerminalBoxHeat, BarrelWater: cell.BarrelWater, CarriedLiquid: cell.CarriedLiquid, Damage: cell.Damage, GroundSprite: cell.GroundSprite) {
				VerticalSpeedBits = verticalSpeedBits,
			};
			if (heat.ShockAge >= 0)
				_homeless.Add(lifted with { Shocked = Math.Max(1, (int)(Frame - heat.ShockAge)) });
			else
				_displaced.Add(lifted);
			return;
		}
		if (cell.Emitter?.WaitFrames is < -1 or > 60 || cell.Emitter is { ExpiresIfUnplaced: false, WaitFrames: not null })
			throw new System.IO.InvalidDataException("saved emitter placement deadline");
		CellBirth? birth = cell.Emitter is { } b ? new(unchecked((uint)Frame - b.Age), b.Life, b.Direction) : null;
		long deadline = cell.Emitter?.ExpiresIfUnplaced == true ? long.MinValue : long.MaxValue;
		if (cell.Emitter?.WaitFrames is int frames) deadline = Frame + frames;
		Drop(x, y, cell.Material, (cell.SourceFlags & CellChunk.Spent) != 0, (byte)(cell.SourceFlags & (CellChunk.EnemyMatter | CellChunk.PerkPowder)),
			cell.Fragment, cell.BarrelWater, cell.Emitter?.Colour ?? cell.DamageMade, cell.Damage, cell.DamageStain, birth, deadline);
	}
}
