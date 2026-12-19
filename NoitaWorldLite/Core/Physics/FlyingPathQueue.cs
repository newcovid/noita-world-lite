using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's FIFO worker budget shared by the world's flight searches.</summary>
public sealed class FlyingPathQueue
{
	private readonly record struct Job(IPathSearch Search, long Submitted, Func<bool> Alive);
	private readonly Queue<Job> _jobs = new();
	private long _frame = long.MinValue;
	public int Pending => _jobs.Count;
	public int LastIterations { get; private set; }
	public void Submit(IPathSearch search, long frame, Func<bool> alive = null) => _jobs.Enqueue(new(search, frame, alive));
	public void Advance(long frame)
	{
		if (_frame == frame) return;
		_frame = frame;
		LastIterations = 0;
		int completed = 0;
		while (_jobs.TryPeek(out Job job)) {
			if (job.Alive != null && !job.Alive()) { _jobs.Dequeue(); continue; }
			if (job.Submitted >= frame || completed > 0 && LastIterations > 899 || LastIterations >= 1000) break;
			int before = job.Search.NativeIterations;
			job.Search.BeginWorkerBatch();
			// Native search returns only after its counter exceeds1000. The caller then yields.
			while (!job.Search.Finished && LastIterations + job.Search.NativeIterations - before <= 1000)
				if (!job.Search.AdvanceWorker(LastIterations + job.Search.NativeIterations - before)) break;
			LastIterations += job.Search.NativeIterations - before;
			if (!job.Search.Finished) break;
			_jobs.Dequeue(); completed++;
		}
	}
}
