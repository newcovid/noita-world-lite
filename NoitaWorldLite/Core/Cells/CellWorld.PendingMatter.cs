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

	private bool ValidNaturalHeatCell(ushort material, byte flags) =>
		M.Kind[material] == CellKind.Fire ||
		(Rules != null && material == Rules.Id("wood_static") && (flags & CellChunk.Burning) != 0);

	private bool ValidTerminalHeatCell(ushort material, byte flags) =>
		M.Kind[material] == CellKind.Fire ||
		(Rules != null && Rules.Burnable[material] && (flags & CellChunk.Burning) != 0);

	private PendingMatter SavePending(LiftedCell cell)
	{
		uint verticalSpeedBits = cell.Fall != 0 && M.KeepsPausedFall(cell.Mat) && CellChunk.ValidExplicitVerticalSpeed(cell.VerticalSpeedBits)
			? cell.VerticalSpeedBits : 0;
		byte sourceFlags = cell.Fall == 0 || !M.KeepsPausedFall(cell.Mat)
			? (byte)(cell.Flags & ~CellChunk.FallPaused)
			: cell.Flags;
		float drift = float.IsFinite(cell.Vx) ? cell.Vx : 0f;
		int damage = Math.Max(0, cell.Damage);
		bool carriedLiquid = cell.CarriedLiquid && LiquidContact.PlainLiquid(this, cell.Mat);
		CellGroundSprite groundSprite = !carriedLiquid && cell.GroundSprite != null && IsGroundSpriteMaterial(cell.Mat)
			? cell.GroundSprite : null;
		bool terminalBoxHeat = cell.TerminalBoxHeat && ValidTerminalHeatCell(cell.Mat, sourceFlags);
		bool naturalBoxHeat = cell.NaturalBoxHeat && !terminalBoxHeat && !carriedLiquid && groundSprite == null &&
			ValidNaturalHeatCell(cell.Mat, sourceFlags);
		bool barrelWater = cell.BarrelWater && InBounds(cell.X, cell.Y) && IsBarrelMaterial(cell.Mat);
		PendingNaturalHeat? heat = naturalBoxHeat || terminalBoxHeat || carriedLiquid || groundSprite != null
			? new(cell.Life, unchecked((uint)Frame - cell.Born), cell.Heat, drift, cell.Rest, cell.Fall,
				cell.Origin, cell.Stain, cell.Made, cell.Shocked > 0 ? Frame - cell.Shocked : -1, verticalSpeedBits)
			: null;
		bool emitterExpires = cell.PlacementDeadline != long.MaxValue;
		int? emitterWait = emitterExpires && cell.PlacementDeadline != long.MinValue
			? (int)Math.Clamp(cell.PlacementDeadline - Frame, -1, 60) : null;
		return new(cell.X, cell.Y, cell.Mat, sourceFlags, cell.Fragment, heat, terminalBoxHeat, barrelWater, carriedLiquid,
			damage, damage > 0 ? cell.Stain : 0, damage > 0 ? (cell.Made != 0 ? cell.Made : MadeColourOf(cell.Mat, cell.Origin)) : 0,
			cell.EmitterCell ? new(unchecked((uint)Frame - cell.Born), cell.Life, (sbyte)Math.Sign(drift), cell.Made,
				emitterExpires, emitterWait) : null) {
			GroundSprite = groundSprite,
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
				cells.Add(new((int)p.X, (int)p.Y, p.Material, (byte)(p.SourceFlags | (p.Spent ? CellChunk.Spent : 0)), p.Fragment,
					BarrelWater: p.BarrelWater && InBounds((int)p.X, (int)p.Y) && IsBarrelMaterial(p.Material),
					Emitter: p.Birth is { } b ? new(unchecked((uint)Frame - b.Born), b.Life, b.Direction, p.BirthColour, p.ExpiresIfUnplaced) : null));
		foreach (var c in _homeless) cells.Add(SavePending(c));
		foreach (var c in _displaced) cells.Add(SavePending(c));
		foreach (var chunk in Chunks)
			foreach (var c in chunk.Lifted) cells.Add(SavePending(c));
		return cells.ToArray();
	}
	/// <summary>Reopened flying and waiting matter lands through the normal collision-safe placement queue.</summary>
	public void RestorePendingMatter(PendingMatter cell) => RestorePendingMatter(cell, out _);

	internal void RestorePendingMatter(PendingMatter cell, out int repaired)
	{
		repaired = 0;
		if (cell.Material == 0 || cell.Material >= M.Count) return;
		int x = Width > 0 ? Math.Clamp(cell.X, 0, Width - 1) : cell.X;
		int y = Height > 0 ? Math.Clamp(cell.Y, 0, Height - 1) : cell.Y;
		int damage = cell.Damage;
		if (damage < 0) {
			damage = 0;
			repaired++;
		}
		bool barrelWater = cell.BarrelWater;
		if (barrelWater && (!InBounds(x, y) || !IsBarrelMaterial(cell.Material))) {
			barrelWater = false;
			repaired++;
		}
		bool terminalBoxHeat = cell.TerminalBoxHeat;
		if (terminalBoxHeat && !cell.Heat.HasValue) {
			terminalBoxHeat = false;
			repaired++;
		}
		CellGroundSprite groundSprite = cell.GroundSprite;
		if (groundSprite != null && (!IsGroundSpriteMaterial(cell.Material) || !cell.Heat.HasValue)) {
			groundSprite = null;
			repaired++;
		}
		bool carriedLiquid = cell.CarriedLiquid;
		if (carriedLiquid && (!cell.Heat.HasValue || !LiquidContact.PlainLiquid(this, cell.Material))) {
			carriedLiquid = false;
			repaired++;
		}
		if (carriedLiquid && groundSprite != null) {
			groundSprite = null;
			repaired++;
		}
		if (cell.Heat is { } heat) {
			float drift = heat.Drift;
			if (!float.IsFinite(drift)) {
				drift = 0f;
				repaired++;
			}
			uint verticalSpeedBits = heat.VerticalSpeedBits;
			if (verticalSpeedBits != 0 && (heat.Fall == 0 || !M.KeepsPausedFall(cell.Material) || !CellChunk.ValidExplicitVerticalSpeed(verticalSpeedBits))) {
				verticalSpeedBits = 0u;
				repaired++;
			}
			byte sourceFlags = heat.Fall == 0 || !M.KeepsPausedFall(cell.Material)
				? (byte)(cell.SourceFlags & ~CellChunk.FallPaused)
				: cell.SourceFlags;
			if (sourceFlags != cell.SourceFlags) repaired++;
			if (terminalBoxHeat && !ValidTerminalHeatCell(cell.Material, sourceFlags)) {
				terminalBoxHeat = false;
				repaired++;
			}
			bool naturalBoxHeat = groundSprite == null && !terminalBoxHeat && !carriedLiquid;
			if (naturalBoxHeat && !ValidNaturalHeatCell(cell.Material, sourceFlags)) {
				naturalBoxHeat = false;
				repaired++;
			}
			if (naturalBoxHeat || terminalBoxHeat || carriedLiquid || groundSprite != null) {
				var lifted = new LiftedCell(x, y, cell.Material, heat.Life, unchecked((uint)Frame - heat.Age),
					heat.Temperature, drift, heat.Rest, heat.Fall, heat.Origin, sourceFlags,
					heat.Stain, Made: heat.Made, Fragment: cell.Fragment, NaturalBoxHeat: naturalBoxHeat,
					TerminalBoxHeat: terminalBoxHeat, BarrelWater: barrelWater, CarriedLiquid: carriedLiquid, Damage: damage, GroundSprite: groundSprite) {
					VerticalSpeedBits = verticalSpeedBits,
				};
				if (heat.ShockAge >= 0)
					_homeless.Add(lifted with { Shocked = Math.Max(1, (int)(Frame - heat.ShockAge)) });
				else
					_displaced.Add(lifted);
				return;
			}
		}
		PendingEmitterCell? emitter = cell.Emitter;
		if (emitter is { } e) {
			int? wait = e.WaitFrames;
			if (!e.ExpiresIfUnplaced && wait.HasValue) {
				wait = null;
				repaired++;
			}
			else if (wait is < -1 or > 60) {
				wait = Math.Clamp(wait.Value, -1, 60);
				repaired++;
			}
			emitter = e with { WaitFrames = wait };
		}
		CellBirth? birth = emitter is { } b ? new(unchecked((uint)Frame - b.Age), b.Life, b.Direction) : null;
		long deadline = emitter?.ExpiresIfUnplaced == true ? long.MinValue : long.MaxValue;
		if (emitter?.WaitFrames is int frames) deadline = Frame + frames;
		Drop(x, y, cell.Material, (cell.SourceFlags & CellChunk.Spent) != 0, (byte)(cell.SourceFlags & (CellChunk.EnemyMatter | CellChunk.PerkPowder)),
			cell.Fragment, barrelWater, emitter?.Colour ?? cell.DamageMade, damage, cell.DamageStain, birth, deadline);
	}
}
