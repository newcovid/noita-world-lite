using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;
using Terraria;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal const string LavaSoundEvent = "event:/materials/lava";
	internal readonly record struct LavaSoundSample(uint Voice, NVector At, float Intensity, float HeavyIntensity);
	private readonly Dictionary<uint, LavaSoundSample> _observedLava = new();
	private LavaSoundMix _lavaMix;
	private LoopVoice _lavaVoice;
	private bool _lavaUnavailable;
	private int LavaVoiceCount => _lavaVoice == null ? 0 : 1;
	internal static Action<LavaSoundSample> LavaSoundObserved;
	internal static bool WantsLavaSound => Ready && Main.soundVolume > 0;

	internal static void PresentLavaSound(IReadOnlyList<LavaSoundRegion> regions)
	{
		if (_current is { } current && Ready)
			current.UpdateLavaSound(regions);
	}

	private void UpdateLavaSound(IReadOnlyList<LavaSoundRegion> regions)
	{
		if (_lavaUnavailable)
			return;
		if (Main.soundVolume <= 0) {
			_lavaMix = default;
			if (_lavaVoice is { StartRequest: not 0 }) {
				_lavaVoice.Desired = _lavaVoice.Desired with { Intensity = 0f, Intensity2 = 0f };
				SendLoop(_lavaVoice);
			}
			return;
		}
		var listener = NoitaScale.FromWorld(Main.LocalPlayer.Center);
		_lavaMix.Step(regions, new NVector(listener.X, listener.Y));
		if (_lavaVoice == null) {
			if (RetainedVoiceCount >= MaxOutstanding)
				return;
			_lavaVoice = new LoopVoice(NextVoice(), "materials.bank", LavaSoundEvent, materialLowpass: false, startAtZero: true);
		}
		NVector at = _lavaMix.Position;
		float intensity = _lavaMix.Intensity, heavy = _lavaMix.HeavyIntensity;
		_lavaVoice.Desired = new LoopValues(at.X, at.Y, 1f, intensity, heavy, null);
		UpdateSettings();
		uint request = SendLoop(_lavaVoice);
		if (request != 0 && LavaSoundObserved != null)
			_observedLava.Add(request, new(_lavaVoice.Id, at, intensity, heavy));
	}

	private bool CompleteLavaSound(NativeAudioProcess.Reply reply)
	{
		if (_observedLava.Remove(reply.Request, out var accepted) && reply.Error == null)
			LavaSoundObserved?.Invoke(accepted);
		if (_lavaVoice is not { } voice ||
			!(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest))
			return false;
		_lavaUnavailable = true;
		_lavaVoice = null;
		return true;
	}

	private void ResetLavaPlayback()
	{
		_lavaVoice = null;
		_lavaMix = default;
		_lavaUnavailable = false;
		_observedLava.Clear();
	}
}
