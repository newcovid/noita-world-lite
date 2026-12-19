using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	internal Core.Physics.FlyingPathQueue FlightPaths { get; private set; } = new();
	private FlightPathGrid _flightGrid;
	internal FlightPathGrid FlightGrid => _flightGrid ??= new(this, phased:true);
	internal double LastFlightGridMs { get; private set; }
	private long _flightFrame = long.MinValue;
	/// <summary>Arena reconstruction replaces its matter/physics world after killing the preceding scene's entities.</summary>
	internal void ResetPathStateForTests()
	{
		if (Entities.Any(e => e.Alive && e.First<PathFindingBehaviour>() != null))
			throw new InvalidOperationException("navigation fixture reset requires the preceding path entities to be removed");
		FlightPaths = new(); _flightGrid = new(this, phased: true); _flightFrame = long.MinValue; LastFlightGridMs = 0;
	}
	internal void AdvanceFlightPaths()
	{
		if (_flightFrame == Frame) return;
		_flightFrame = Frame;
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		FlightGrid.Advance();
		LastFlightGridMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		FlightGrid.BeginSearchBatch();
		try { FlightPaths.Advance(Frame); }
		finally { FlightGrid.EndSearchBatch(); }
	}

	internal virtual IEnumerable<(int id,FlyingPathSearch.Point camera)> PathCameras() => CastViewports.PathCameras();
}
