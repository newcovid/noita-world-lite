using System;
using System.Collections.Generic;
using System.Globalization;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Lua;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal const string FireWoodEvent = "event:/materials/fire_wood";
	internal const string FireGasEvent = "event:/materials/fire_gas";

	internal readonly record struct GridFireSoundSample(string Event, uint Voice, NVector At, float Intensity);
	private sealed class FireVoice(string path, float gain)
	{
		internal readonly string Path = path;
		internal FireSoundMix Mix = new(gain);
		internal LoopVoice Voice;
		internal bool Unavailable;
	}

	private FireVoice _woodFire, _gasFire;
	private readonly Dictionary<uint, GridFireSoundSample> _observedGridFire = new();
	private int GridFireVoiceCount => (_woodFire?.Voice == null ? 0 : 1) + (_gasFire?.Voice == null ? 0 : 1);
	internal static Action<GridFireSoundSample> GridFireSoundObserved;

	private void SampleGridFireSound(IReadOnlyList<MaterialSoundRegion> wood, IReadOnlyList<MaterialSoundRegion> gas, NVector listener)
	{
		_woodFire ??= new(FireWoodEvent, WoodFireGain());
		_gasFire ??= new(FireGasEvent, 200f);
		if (!_woodFire.Unavailable) _woodFire.Mix.Step(wood, listener);
		if (!_gasFire.Unavailable) _gasFire.Mix.Step(gas, listener);
	}

	private static float WoodFireGain() =>
		NoitaRuntime.Vfs is { } vfs &&
		float.TryParse(NoitaApi.MagicNumber(vfs, "AUDIO_FIRE_WEIGHT"), NumberStyles.Float, CultureInfo.InvariantCulture, out float gain) &&
		float.IsFinite(gain) && gain >= 0 ? gain : 1000f;

	private void SendFireVoice(FireVoice lane)
	{
		if (lane == null || lane.Unavailable)
			return;
		if (lane.Voice == null) {
			if (RetainedVoiceCount >= MaxOutstanding)
				return;
			lane.Voice = new LoopVoice(NextVoice(), "materials.bank", lane.Path, materialLowpass: false, startAtZero: true);
		}
		NVector at = lane.Mix.Position;
		float intensity = lane.Mix.Intensity;
		lane.Voice.Desired = new LoopValues(at.X, at.Y, 1f, intensity, null, null);
		uint request = SendLoop(lane.Voice);
		if (request != 0 && GridFireSoundObserved != null)
			_observedGridFire.Add(request, new(lane.Path, lane.Voice.Id, at, intensity));
	}

	private bool CompleteGridFireSound(NativeAudioProcess.Reply reply)
	{
		if (_observedGridFire.Remove(reply.Request, out GridFireSoundSample sample) && reply.Error == null)
			GridFireSoundObserved?.Invoke(sample);
		return CompleteFireVoice(_woodFire, reply) || CompleteFireVoice(_gasFire, reply);
	}

	private static bool CompleteFireVoice(FireVoice lane, NativeAudioProcess.Reply reply)
	{
		if (lane?.Voice is not { } voice ||
			!(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest))
			return false;
		lane.Unavailable = true;
		lane.Voice = null;
		return true;
	}

	private void ResetGridFirePlayback()
	{
		_woodFire = _gasFire = null;
		_observedGridFire.Clear();
	}
}
