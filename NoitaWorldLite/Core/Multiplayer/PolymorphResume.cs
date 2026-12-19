using System;

namespace NoitaWorld.Core.Multiplayer;

public enum PolymorphResumeResult : byte { Waiting, Done, Refused }

/// <summary>One upload in the first 600 active player updates of an entry; death and respawn close it permanently.</summary>
public sealed class PolymorphEntry
{
	public const int WindowFrames = 600;
	private int _frames;
	private bool _closed;
	public void Advance() { if (_frames < WindowFrames) _frames++; }
	public void Close() => _closed = true;
	public bool TryConsume()
	{
		bool open = !_closed && _frames < WindowFrames;
		_closed = true;
		return open;
	}
}

/// <summary>Server-owned attempt: only an existing form is done; resource waits expire after 600 updates.</summary>
public sealed class PolymorphResume
{
	public const int WaitFrames = 600;
	public PolymorphRecord Pending { get; private set; }
	public PolymorphResumeResult Result { get; private set; } = PolymorphResumeResult.Refused;
	private int _waited;

	public void Begin(PolymorphRecord saved)
	{
		Pending = saved;
		_waited = 0;
		Result = PolymorphResumeResult.Waiting;
	}

	public PolymorphResumeResult Step(bool eligible, Func<PolymorphRecord, bool> create, bool advance = true)
	{
		if (Result != PolymorphResumeResult.Waiting) return Result;
		if (!eligible || Pending?.Valid != true || (advance && ++_waited >= WaitFrames))
			return Refuse();
		if (!create(Pending)) return Result;
		Pending = null;
		return Result = PolymorphResumeResult.Done;
	}

	public PolymorphResumeResult Refuse()
	{
		Pending = null;
		return Result = PolymorphResumeResult.Refused;
	}
}
