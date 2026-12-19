using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal const string LiquidFlowEvent = "event:/materials/liquid_flow";
	internal const string LiquidDropletEvent = "event:/materials/liquid_droplet";
	private MaterialMotionSoundMix _liquidFlowMix;
	private LiquidDropletSoundMix _liquidDropletMix;
	private LoopVoice _liquidFlowVoice;
	private bool _liquidFlowUnavailable;
	private int LiquidFlowVoiceCount => _liquidFlowVoice == null ? 0 : 1;
	private readonly Dictionary<uint, (uint Voice, LoopValues Sample)> _observedLiquidFlow = new();
	internal static Action<uint, NVector, float> LiquidFlowObserved;

	private void SendLiquidFlowSound()
	{
		if (_liquidFlowUnavailable)
			return;
		if (_liquidFlowVoice == null) {
			if (RetainedVoiceCount >= MaxOutstanding)
				return;
			_liquidFlowVoice = new LoopVoice(NextVoice(), "materials.bank", LiquidFlowEvent, materialLowpass: false, startAtZero: true);
		}
		NVector at = _liquidFlowMix.Position;
		_liquidFlowVoice.Desired = new LoopValues(at.X, at.Y, 1f, _liquidFlowMix.Intensity, null, null);
		uint request = SendLoop(_liquidFlowVoice);
		if (request != 0 && LiquidFlowObserved != null)
			_observedLiquidFlow.Add(request, (_liquidFlowVoice.Id, _liquidFlowVoice.Desired));
	}

	private bool CompleteLiquidFlowSound(NativeAudioProcess.Reply reply)
	{
		if (_observedLiquidFlow.Remove(reply.Request, out var accepted) && reply.Error == null)
			LiquidFlowObserved?.Invoke(accepted.Voice, new NVector(accepted.Sample.X, accepted.Sample.Y), accepted.Sample.Intensity);
		if (_liquidFlowVoice is not { } voice ||
			!(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest))
			return false;
		_liquidFlowUnavailable = true;
		_liquidFlowVoice = null;
		return true;
	}

	private void ResetLiquidFlowPlayback()
	{
		_liquidFlowVoice = null;
		_liquidFlowMix = default;
		_liquidDropletMix = default;
		_liquidFlowUnavailable = false;
		_observedLiquidFlow.Clear();
	}
}
