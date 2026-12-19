using System;

namespace NoitaWorld.Core.Audio;

/// <summary>Counts active score updates across tracks and holds automatic selection after a periodic quiet interval.</summary>
internal sealed class NativeMusicQuietPeriod
{
	private int _activeUpdates;
	private uint? _until;
	private bool _holdWhilePlaying;

	internal bool Active => _until.HasValue;

	internal void StartScore()
	{
		_until = null;
		_holdWhilePlaying = false;
	}

	internal void Reset()
	{
		StartScore();
		_activeUpdates = 0;
	}

	internal bool Advance(uint frame, bool scoreReady, bool fading, int threshold, int defaultQuietFrames,
		int authoredQuietFrames, bool suppressQuiet)
	{
		if (suppressQuiet)
			StartScore();
		int duration = authoredQuietFrames > 0 ? authoredQuietFrames : defaultQuietFrames;
		if (!scoreReady) {
			if (_until is uint until && unchecked((int)(frame - until)) >= 0)
				StartScore();
			if (!Active && !suppressQuiet && _activeUpdates * .85f >= threshold)
				Begin(frame, duration, holdWhilePlaying: false);
			return false;
		}
		if (Active) {
			if (_holdWhilePlaying || fading)
				_until = unchecked(frame + (uint)duration);
			return false;
		}
		_activeUpdates = (int)Math.Min(_activeUpdates + 1L, int.MaxValue);
		if (suppressQuiet || fading || _activeUpdates < threshold)
			return false;
		bool requestsOutro = authoredQuietFrames > 0;
		Begin(frame, duration, requestsOutro);
		return requestsOutro;
	}

	private void Begin(uint frame, int duration, bool holdWhilePlaying)
	{
		_activeUpdates = 0;
		_until = unchecked(frame + (uint)duration);
		_holdWhilePlaying = holdWhilePlaying;
	}
}
