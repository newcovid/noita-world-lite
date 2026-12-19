using System;
using System.IO;
using System.Threading;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Waits under the relay's existing lock while its sender drains a bounded byte queue.</summary>
public static class RelayQueue
{
	public static bool WaitForSpace(object gate, int capacity, int size, Func<int> count, Func<bool> disconnected, int timeoutMs = 30000)
	{
		if (!Monitor.IsEntered(gate)) throw new SynchronizationLockException("relay queue lock");
		if (size <= 0 || size > capacity || timeoutMs < 0) throw new InvalidDataException("relay packet length");
		long started = Environment.TickCount64; bool waited = false;
		while (true) {
			int used = count();
			if (used < 0 || used > capacity) throw new InvalidDataException("relay queue length");
			if (disconnected()) throw new IOException("relay disconnected");
			if (size <= capacity - used) return waited;
			if (Environment.TickCount64 - started >= timeoutMs) throw new TimeoutException("relay queue did not drain");
			Monitor.Exit(gate);
			try { Thread.Sleep(1); }
			finally { Monitor.Enter(gate); }
			waited = true;
		}
	}
}
