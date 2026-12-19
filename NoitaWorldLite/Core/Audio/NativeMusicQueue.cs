using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Audio;

internal readonly record struct NativeMusicRequest(uint Id, string EventPath, bool CanBeFaded, bool IsEncounter = false,
	bool IsRegion = false);
internal readonly record struct NativeMusicFadeStep(uint Id, float Volume, bool Stop);

/// <summary>Orders music the host has admitted and tracks one started FMOD event at a time.</summary>
internal sealed class NativeMusicQueue
{
	private const float QuietFadePerSecond = 0.25f;
	private const float FrameSeconds = WorldScale.FixedDeltaSeconds;
	private const float StopThreshold = 0.001f;
	private const float OrdinaryFade = .22f, FastOutroFade = 8f;
	private const int FastOutroWait = 8;
	private const int MaxPending = 32;
	private readonly Queue<NativeMusicRequest> _pending = new();
	private NativeMusicRequest? _starting;
	private float? _startingFade;
	private float? _fadeSpeed;
	private float _volume = 1;
	private bool _waitForFastMarker;
	private int? _fastMarkerAge;

	internal NativeMusicRequest? Active { get; private set; }
	internal uint AdmissionGeneration { get; private set; }
	internal bool HasWork => Active.HasValue || _starting.HasValue || _pending.Count != 0;
	internal bool OrdinaryOutro { get; private set; }
	internal bool Fading => Active.HasValue && (OrdinaryOutro || _fadeSpeed.HasValue);
	internal bool CanResumeOrdinaryOutro => OrdinaryOutro && (_waitForFastMarker || !_fastMarkerAge.HasValue);

	internal bool EnqueueAccepted(NativeMusicRequest request, uint admissionGeneration)
	{
		if (admissionGeneration != AdmissionGeneration || _pending.Count >= MaxPending)
			return false;
		_pending.Enqueue(request);
		return true;
	}

	internal bool TryBeginStart(out NativeMusicRequest request)
	{
		request = default;
		if (Active.HasValue || _starting.HasValue || !_pending.TryDequeue(out request))
			return false;
		_starting = request;
		return true;
	}

	internal void CompleteStart(uint id, bool started)
	{
		if (_starting is not { } request || request.Id != id)
			return;
		if (started) {
			Active = request;
			_fadeSpeed = _startingFade;
			_volume = 1;
		}
		_starting = null;
		_startingFade = null;
	}

	internal void CompletePlayback(uint id)
	{
		if (_starting?.Id == id)
			CompleteStart(id, false);
		if (Active?.Id != id)
			return;
		Active = null;
		_fadeSpeed = null;
		ClearOrdinaryOutro();
	}

	internal bool BeginOrdinaryOutro(bool waitForMarker)
	{
		if (Active?.CanBeFaded != true || _fadeSpeed.HasValue || OrdinaryOutro)
			return false;
		OrdinaryOutro = true;
		_waitForFastMarker = waitForMarker;
		if (!waitForMarker)
			_fadeSpeed = OrdinaryFade;
		return true;
	}

	internal bool ReceiveFastMarker(uint id)
	{
		if (Active?.Id != id || !_waitForFastMarker || _fastMarkerAge.HasValue)
			return false;
		_fastMarkerAge = 0;
		return true;
	}

	internal void ResumeOrdinaryMusic()
	{
		if (!CanResumeOrdinaryOutro)
			return;
		ClearOrdinaryOutro();
		_fadeSpeed = null;
	}

	private void ClearOrdinaryOutro()
	{
		OrdinaryOutro = _waitForFastMarker = false;
		_fastMarkerAge = null;
	}

	internal void FadeOutAndDequeue(float relativeSpeed)
	{
		AdmissionGeneration++;
		_pending.Clear();
		ClearOrdinaryOutro();
		// Protect the FMOD host from non-finite or out-of-range gains.
		float speed = float.IsFinite(relativeSpeed) ? Math.Max(0, relativeSpeed) : 1f;
		if (Active.HasValue)
			_fadeSpeed = speed;
		if (_starting.HasValue)
			_startingFade = speed;
	}

	internal void FadeEncounterOut()
	{
		// The original miniboss exit reduces gain by 1/192 per update.
		const float relativeSpeed = (1f / 192f) / (QuietFadePerSecond * FrameSeconds);
		if (Active?.IsEncounter == true)
			_fadeSpeed = relativeSpeed;
		if (_starting?.IsEncounter == true)
			_startingFade = relativeSpeed;
	}

	internal NativeMusicFadeStep? AdvanceFade(float authoredSpeed = 1f, bool advanceOrdinary = true)
	{
		if (OrdinaryOutro && !advanceOrdinary)
			return null;
		if (_waitForFastMarker) {
			if (_fastMarkerAge is int age) {
				if (age == FastOutroWait) {
					_waitForFastMarker = false;
					_fadeSpeed = FastOutroFade;
				}
				else
					_fastMarkerAge = age + 1;
			}
			return null;
		}
		if (Active is not { } request)
			return null;
		if (_fadeSpeed == null) {
			if (_volume >= 1f)
				return null;
			_volume = Math.Min(1f, _volume + QuietFadePerSecond * FrameSeconds);
			return new(request.Id, _volume, Stop: false);
		}
		float speed = _fadeSpeed.Value * authoredSpeed;
		if (speed == 0)
			return null;
		float next = _volume - speed * QuietFadePerSecond * FrameSeconds;
		if (next < StopThreshold) {
			// The original stops while the previous gain is still applied, preserving the authored tail.
			CompletePlayback(request.Id);
			return new(request.Id, _volume, Stop: true);
		}
		_volume = next;
		return new(request.Id, _volume, Stop: false);
	}

	internal void Reset()
	{
		AdmissionGeneration++;
		_pending.Clear();
		_starting = null;
		_startingFade = null;
		Active = null;
		_fadeSpeed = null;
		_volume = 1;
		ClearOrdinaryOutro();
	}
}
