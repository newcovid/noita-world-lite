using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

public interface IPathSearch
{
	bool Finished { get; }
	int NativeIterations { get; }
	IReadOnlyList<FlyingPathSearch.Point> Path { get; }
	IReadOnlyList<Vector2> JumpVelocities => Array.Empty<Vector2>();
	void BeginWorkerBatch() { }
	bool AdvanceWorker(int sharedIterations);
}

/// <summary>The native pass retries an unsuccessful ground/liquid search with flight, sharing the worker counter.</summary>
public sealed class PathSearchModes : IPathSearch
{
	private readonly Func<FlyingPathSearch>[] _modes;
	private readonly bool _retainFirstModeVisited;
	public PathSearchModes(params Func<FlyingPathSearch>[] modes) : this(false, modes) { }
	public PathSearchModes(bool retainFirstModeVisited, params Func<FlyingPathSearch>[] modes)
	{
		_retainFirstModeVisited = retainFirstModeVisited; _modes = modes;
	}
	private FlyingPathSearch _current;
	private int _mode;
	public bool Finished { get; private set; }
	public int NativeIterations { get; private set; }
	public IReadOnlyList<FlyingPathSearch.Point> Path => _current?.Path ?? Array.Empty<FlyingPathSearch.Point>();
	public IReadOnlyList<Vector2> JumpVelocities => _current?.JumpVelocities ?? Array.Empty<Vector2>();
	public void BeginWorkerBatch() => _current?.BeginWorkerBatch();
	public int ModesStarted { get; private set; }
	public bool AdvanceWorker(int sharedIterations)
	{
		if (Finished) return true;
		if (_current == null || _current.Finished) {
			// Unlike a running search's >1000 gate, a mode boundary yields at >=1000.
			if (_current != null && sharedIterations >= 1000) return false;
			if (_mode >= _modes.Length) { Finished = true; return true; }
			FlyingPathSearch next = _modes[_mode++]();
			if (_current != null && _mode == 2 && _retainFirstModeVisited) next.ContinueFrom(_current);
			_current = next; ModesStarted++;
		}
		int before = _current.NativeIterations;
		_current.AdvanceWorker(sharedIterations);
		NativeIterations += _current.NativeIterations - before;
		if (_current.Finished && (_current.Path.Count > 0 || _mode == _modes.Length)) Finished = true;
		return true;
	}
}
