using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Why a sub-world waits for its server.</summary>
public enum SubserverWait : byte { None, Full, Generating, Closing, NewGamePlus }

/// <summary>
/// Which sub-world servers run (MP S5). At most <see cref="MaxServers"/> server processes at once, counting one still saving
/// after its last player left; at most <see cref="MaxGenerating"/> of them making a world that has no save yet. Worlds asked
/// for beyond that wait in the order they were asked for. A world whose previous process is still saving waits for it to
/// exit, so two processes never open one save. Keys are the library's sub-world indices.
/// </summary>
public sealed class SubserverPool
{
	public int MaxServers { get; set; } = 3;
	public int MaxGenerating { get; set; } = 1;
	/// <summary>Nothing new starts (New Game+ is replacing the sub-worlds).</summary>
	public bool Halted { get; set; }

	private readonly List<int> _queue = new();
	/// <summary>Started and not yet closed; the value: it makes a new world.</summary>
	private readonly Dictionary<int, bool> _running = new();
	private readonly HashSet<int> _live = new();
	private readonly HashSet<int> _closing = new();

	public IReadOnlyList<int> Queue => _queue;
	public IEnumerable<int> RunningWorlds => _running.Keys;
	public IEnumerable<int> ClosingWorlds => _closing;
	/// <summary>Processes that hold a world: starting, live or still saving.</summary>
	public int Servers => _running.Count + _closing.Count;
	public int Generating => _running.Count(p => p.Value && !_live.Contains(p.Key));
	public int Live => _live.Count;
	public bool Queued(int world) => _queue.Contains(world);
	public bool IsRunning(int world) => _running.ContainsKey(world);
	public bool IsLive(int world) => _live.Contains(world);
	public bool IsClosing(int world) => _closing.Contains(world);
	/// <summary>No process holds a sub-world save.</summary>
	public bool Quiet => _running.Count == 0 && _closing.Count == 0;

	/// <summary>A player moves to this world and it has no server yet.</summary>
	public void Want(int world)
	{
		if (!_running.ContainsKey(world) && !_queue.Contains(world))
			_queue.Add(world);
	}

	/// <summary>No one waits for it any more.</summary>
	public void Cancel(int world) => _queue.Remove(world);

	public void CancelAll() => _queue.Clear();

	/// <summary>The waiting worlds that start now, in the order they were asked for; each becomes running.</summary>
	public List<int> Admit(Func<int, bool> generates)
	{
		var started = new List<int>();
		if (Halted)
			return started;
		for (int i = 0; i < _queue.Count && Servers < MaxServers;) {
			int world = _queue[i];
			if (_running.ContainsKey(world)) {
				_queue.RemoveAt(i);
				continue;
			}
			if (_closing.Contains(world)) {
				i++;
				continue;
			}
			bool make = generates(world);
			if (make && Generating >= MaxGenerating) {
				i++;
				continue;
			}
			_queue.RemoveAt(i);
			_running[world] = make;
			started.Add(world);
		}
		return started;
	}

	/// <summary>Its world is loaded and players can join it.</summary>
	public void Connected(int world)
	{
		if (_running.ContainsKey(world))
			_live.Add(world);
	}

	/// <summary>The library dropped its link; the process may still be saving.</summary>
	public void Closed(int world)
	{
		if (!_running.Remove(world))
			return;
		_live.Remove(world);
		_closing.Add(world);
	}

	/// <summary>Its process ended (after saving, or not: a crash or a failed start).</summary>
	public void Exited(int world)
	{
		if (!_closing.Remove(world)) {
			_running.Remove(world);
			_live.Remove(world);
		}
	}

	/// <summary>Why a waiting world waits and how many worlds wait before it.</summary>
	public (SubserverWait Reason, int Ahead) Status(int world, Func<int, bool> generates)
	{
		int at = _queue.IndexOf(world);
		if (at < 0)
			return (SubserverWait.None, 0);
		if (Halted)
			return (SubserverWait.NewGamePlus, at);
		if (_closing.Contains(world))
			return (SubserverWait.Closing, at);
		if (Servers >= MaxServers)
			return (SubserverWait.Full, at);
		if (generates(world) && Generating >= MaxGenerating)
			return (SubserverWait.Generating, at);
		return (SubserverWait.None, at);
	}
}
