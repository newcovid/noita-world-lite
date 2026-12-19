using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>One ordered I/O lane. Workers receive detached values; only Pump publishes results on the caller's thread.</summary>
public sealed class DurableWorkQueue
{
	private sealed record Work(Task Task, int Bytes, Action<Exception> Complete);
	private readonly Queue<Work> _pending = new();
	private Task _tail = Task.CompletedTask;
	private readonly int _maxJobs, _maxBytes;
	public int Count => _pending.Count;
	public int Bytes { get; private set; }
	public Task WhenWritten => Task.WhenAll(System.Linq.Enumerable.Select(_pending, job => job.Task));
	public DurableWorkQueue(int maxJobs = 64, int maxBytes = 32 * 1024 * 1024) { _maxJobs = maxJobs; _maxBytes = maxBytes; }
	public bool CanAccept(int bytes) => bytes >= 0 && Count < _maxJobs && bytes <= _maxBytes - Bytes;
	public Task Enqueue(int bytes, Action persist, Action<Exception> complete)
	{
		if (!CanAccept(bytes)) throw new InvalidOperationException("carry persistence queue is full");
		// A failed write does not poison unrelated owners. Completion always observes the actual task result.
		var task = _tail.ContinueWith(_ => persist(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
		_tail = task; _pending.Enqueue(new(task, bytes, complete)); Bytes += bytes;
		return task;
	}
	public void Pump()
	{
		int budget = Count;
		while (budget-- > 0 && _pending.TryPeek(out var next) && next.Task.IsCompleted) {
			_pending.Dequeue(); Bytes -= next.Bytes;
			next.Complete(next.Task.Exception?.GetBaseException());
		}
	}
	/// <summary>Shutdown/save barrier only. Gameplay polls Pump and never waits for the worker.</summary>
	public void Drain()
	{
		while (_pending.TryPeek(out var next)) {
			try { next.Task.GetAwaiter().GetResult(); } catch (Exception) { /* delivered by Pump */ }
			Pump();
		}
	}
}
