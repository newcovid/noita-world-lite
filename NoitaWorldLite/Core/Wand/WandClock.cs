namespace NoitaWorld.Core.Wand;

/// <summary>
/// The frame count wand timers run on (<see cref="WandState.NextCastFrame"/>, the recharge): the host's update counter,
/// made to keep counting up when the host sets it back. Terraria sets its counter to 0 whenever a world loads (a
/// sub-world, leaving and entering again), while a wand in the inventory keeps the frame it may cast again from, so on
/// the raw counter it would wait until the new world's count caught up with the old one.
/// </summary>
public sealed class WandClock
{
	private readonly object _lock = new();
	private long _offset;
	private uint _last;

	/// <summary>The wand frame for the host's counter at <paramref name="raw"/>: never less than an earlier reading.</summary>
	public long Now(uint raw)
	{
		lock (_lock) {
			if (raw < _last)
				_offset += (long)_last + 1;
			_last = raw;
			return _offset + raw;
		}
	}
}
