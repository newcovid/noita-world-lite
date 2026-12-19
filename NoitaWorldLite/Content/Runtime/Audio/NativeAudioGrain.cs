using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal const string GrainSoundEvent = "event:/materials/grain_flow";
	private MaterialMotionSoundMix _grainMix;
	private LoopVoice _grainVoice;
	private bool _grainUnavailable;
	private int GrainVoiceCount => _grainVoice == null ? 0 : 1;
	private readonly Dictionary<uint, (uint Voice, LoopValues Sample)> _observedGrain = new();
	internal static Action<uint, NVector, float> GrainSoundObserved;

	private void SendGrainSound()
	{
		if (_grainUnavailable)
			return;
		if (_grainVoice == null) {
			if (RetainedVoiceCount >= MaxOutstanding)
				return;
			_grainVoice = new LoopVoice(NextVoice(), "materials.bank", GrainSoundEvent, materialLowpass: false, startAtZero: true);
		}
		NVector at = _grainMix.Position;
		_grainVoice.Desired = new LoopValues(at.X, at.Y, 1f, _grainMix.Intensity, null, null);
		uint request = SendLoop(_grainVoice);
		if (request != 0 && GrainSoundObserved != null)
			_observedGrain.Add(request, (_grainVoice.Id, _grainVoice.Desired));
	}

	private bool CompleteGrainSound(NativeAudioProcess.Reply reply)
	{
		if (_observedGrain.Remove(reply.Request, out var accepted) && reply.Error == null)
			GrainSoundObserved?.Invoke(accepted.Voice, new NVector(accepted.Sample.X, accepted.Sample.Y), accepted.Sample.Intensity);
		if (_grainVoice is not { } voice ||
			!(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest))
			return false;
		_grainUnavailable = true;
		_grainVoice = null;
		return true;
	}

	private void ResetGrainPlayback()
	{
		_grainVoice = null;
		_grainMix = default;
		_grainUnavailable = false;
		_observedGrain.Clear();
	}
}
