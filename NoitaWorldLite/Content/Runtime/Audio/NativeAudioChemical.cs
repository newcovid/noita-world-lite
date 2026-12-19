using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal const string ChemicalSoundEvent = "event:/materials/chemical_reaction";
	private ChemicalSoundMix _chemicalMix;
	private LoopVoice _chemicalVoice;
	private bool _chemicalUnavailable;
	private readonly Dictionary<uint, LoopValues> _observedChemical = new();
	internal static Action<NVector, float> ChemicalSoundObserved;

	private void SendChemicalSound()
	{
		if (_chemicalUnavailable)
			return;
		if (_chemicalVoice == null) {
			if (RetainedVoiceCount >= MaxOutstanding)
				return;
			_chemicalVoice = new LoopVoice(NextVoice(), "materials.bank", ChemicalSoundEvent, materialLowpass: false, startAtZero: true);
		}
		NVector at = _chemicalMix.Position;
		_chemicalVoice.Desired = new LoopValues(at.X, at.Y, 1f, _chemicalMix.Intensity, null, null);
		SendLoop(_chemicalVoice);
	}

	private bool CompleteChemicalSound(NativeAudioProcess.Reply reply)
	{
		if (_observedChemical.Remove(reply.Request, out LoopValues sample) && reply.Error == null)
			ChemicalSoundObserved?.Invoke(new NVector(sample.X, sample.Y), sample.Intensity);
		if (_chemicalVoice is not { } voice ||
			!(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest))
			return false;
		_chemicalUnavailable = true;
		_chemicalVoice = null;
		return true;
	}

	private void ResetChemicalPlayback()
	{
		_chemicalVoice = null;
		_chemicalUnavailable = false;
		_observedChemical.Clear();
	}
}
