using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>The native pass advances at most one returned path node per component update.</summary>
public sealed class PathCursor
{
	private IReadOnlyList<FlyingPathSearch.Point> _path = Array.Empty<FlyingPathSearch.Point>();
	private IReadOnlyList<Vector2> _jumps=Array.Empty<Vector2>();
	private int _index, _frames;
	public Vector2? Current { get; private set; }
	public FlyingPathSearch.Point? LastReached { get; private set; }
	public bool HasRemaining => _index < _path.Count;
	public int FramesStuck => _frames;
	public Vector2 JumpVelocity { get; private set; }
	/// <summary>The native pass computes this from the old handle before selecting its successor.</summary>
	public Vector2 VectorTo { get; private set; }
	public bool ApproachesDown => _index + 1 < _path.Count && _path[_index + 1] == new FlyingPathSearch.Point(_path[_index].X, _path[_index].Y + 4);
	public bool ApproachesJump => _index + 1 < _jumps.Count && _jumps[_index + 1] != Vector2.Zero;
	public bool JumpDispatched { get; set; }
	/// <summary>The native pass clears the route vector when fire interrupts it; the current node handle survives.</summary>
	public void ClearRoute() { _path = Array.Empty<FlyingPathSearch.Point>(); _jumps = Array.Empty<Vector2>(); _index = 0; }
	public void Receive(IReadOnlyList<FlyingPathSearch.Point> path,IReadOnlyList<Vector2> jumps=null)
	{
		_jumps=jumps??Array.Empty<Vector2>();JumpDispatched=false;
		_path = path; _index = 0; _frames = 0; Current = null; LastReached = null; JumpVelocity=Vector2.Zero;
		if (HasRemaining) Select();
	}
	/// <summary>Populate a live direct-flight waypoint while retaining LastReached so AnimalPathInput can take off from ground.</summary>
	public void ReceiveDirect(Vector2 from, Vector2 to)
	{
		var start = FlyingPathSearch.Point.FromPixel((int)MathF.Floor(from.X), (int)MathF.Floor(from.Y));
		var end = FlyingPathSearch.Point.FromPixel((int)MathF.Floor(to.X), (int)MathF.Floor(to.Y));
		_path = [start, end];
		_jumps = Array.Empty<Vector2>();
		_index = 1;
		_frames = 0;
		LastReached = start;
		Current = to;
		VectorTo = to - from;
		JumpVelocity = Vector2.Zero;
		JumpDispatched = false;
	}
	private void Select()
	{
		Current = new Vector2(_path[_index].X, _path[_index].Y);
		JumpVelocity=_index<_jumps.Count?_jumps[_index]:Vector2.Zero;JumpDispatched=false;
	}
	/// <returns>Native read_state:2 following,3 finished,0 stuck. Completion retains the last handle.</returns>
	public int Advance(Vector2 at, float reachX, float reachY, int stuckFrames, float offsetY = 0, float walkingY = 0)
	{
		if (!HasRemaining) return 3;
		if (++_frames > stuckFrames) { _index = _path.Count; return 0; }
		// The native pass marks the approach node when its successor jumps or is directly below it. The native pass then
		// uses 8 px for a jump approach and 2 px for a downward step.
		if (_index+1<_path.Count) {
			if (_path[_index+1] == new FlyingPathSearch.Point(_path[_index].X,_path[_index].Y+4)) reachX=2;
			else if (_index+1<_jumps.Count && _jumps[_index+1]!=Vector2.Zero) reachX=8;
		}
		Vector2 delta = Current.Value + new Vector2(0, offsetY) - at;
		VectorTo = delta + new Vector2(0, walkingY);
		if (Math.Abs(delta.X) <= reachX && Math.Abs(delta.Y) <= reachY) {
			LastReached = _path[_index];
			_index++; _frames = 0;
			if (!HasRemaining) return 3;
			Select();
		}
		return 2;
	}
}
