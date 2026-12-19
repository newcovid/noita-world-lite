using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace NoitaWorld.Core.WorldGen;

/// <summary>One segment generated while the preceding segment is placed, on the generation's large stack.</summary>
public sealed class GenerationAhead : IDisposable
{
	private NoitaRegion _region;
	private Exception _error;
	private Thread _thread;
	private Func<NoitaRegion> _deferred;
	public double Ms;

	public static GenerationAhead Run(Func<NoitaRegion> make)
	{
		var a = new GenerationAhead();
		// The caller already has the generation's large stack. Under pressure the same job runs at Finish,
		// after the preceding region was placed, rather than keeping two regions and their workers live together.
		if (GenerationHeap.Constrained) { a._deferred = make; return a; }
		a._thread = new Thread(() => {
			var clock = Stopwatch.StartNew();
			try { a._region = make(); }
			catch (Exception e) { a._error = e; }
			a.Ms = clock.Elapsed.TotalMilliseconds;
		}, 256 * 1024 * 1024) { IsBackground = true, Name = "NoitaWorld generation ahead" };
		a._thread.Start();
		return a;
	}

	public NoitaRegion Finish()
	{
		if (_deferred is { } make) {
			_deferred = null;
			GenerationHeap.BetweenBands();
			var clock = Stopwatch.StartNew();
			_region = make(); Ms = clock.Elapsed.TotalMilliseconds;
		}
		else _thread?.Join();
		GenerationHeap.BetweenBands();
		if (_error != null)
			ExceptionDispatchInfo.Capture(_error).Throw();
		return _region;
	}

	public void Dispose()
	{
		_thread?.Join();
		_deferred = null;
		_region = null;
	}
}
