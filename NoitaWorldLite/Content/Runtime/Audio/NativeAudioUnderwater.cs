using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private const float DryUnderwaterIntensity = .3f;
	private LoopVoice _underwaterFx, _underwaterBreath;
	private bool _underwaterFxUnavailable, _underwaterBreathUnavailable;
	private float? _acceptedUnderwaterFx, _acceptedUnderwaterBreath;
	private float _underwaterBreathFade;
	private readonly Dictionary<uint, (LoopVoice Voice, float Intensity)> _underwaterUpdates = new();
	private int UnderwaterVoiceCount => (_underwaterFx == null ? 0 : 1) + (_underwaterBreath == null ? 0 : 1);
	internal static Action<uint, bool, float, float> UnderwaterObserved;

	private void UpdateUnderwater()
	{
		Player player = Main.LocalPlayer;
		var (headWet, lackOfAir) = TerrariaUnderwater.Sample(player);
		var at = NoitaScale.FromWorld(player.Center);
		float fxIntensity = headWet ? 1f : DryUnderwaterIntensity;
		if (_underwaterFx == null && !_underwaterFxUnavailable && RetainedVoiceCount < MaxOutstanding)
			_underwaterFx = new LoopVoice(NextVoice(), "fx.bank", "event:/fx/fx_underwater", materialLowpass: false) {
				InitialIntensity = fxIntensity,
			};
		if (_underwaterFx is { } fx)
			SendUnderwaterVoice(fx, new LoopValues(at.X, at.Y, 1f, fxIntensity, null, null));

		if (headWet && _underwaterBreath == null && !_underwaterBreathUnavailable && RetainedVoiceCount < MaxOutstanding)
			StartUnderwaterBreath(lackOfAir);
		if (_underwaterBreath is { } breath) {
			float volume = headWet ? 1f : Math.Max(0f, breath.Desired.Volume - _underwaterBreathFade);
			if (volume > 0f)
				SendUnderwaterVoice(breath, new LoopValues(at.X, at.Y, volume,
					headWet ? lackOfAir : breath.Desired.Intensity, null, null));
			else if (breath.StartRequest == 0 || _worker.TrySend("STOP", FormattableString.Invariant($"{breath.Id}"), out _)) {
				_underwaterBreath = null;
				_acceptedUnderwaterBreath = null;
			}
		}
		if (_underwaterFx is { } active && _acceptedUnderwaterFx is float intensity)
			UnderwaterObserved?.Invoke(active.Id, intensity == 1f, intensity, intensity == 1f ? _acceptedUnderwaterBreath ?? -1f : 0f);
	}

	private void StartUnderwaterBreath(float lackOfAir)
	{
		var authored = NoitaRuntime.Factory?.Xml.Load("data/entities/player_base.xml")?.Components.FirstOrDefault(c =>
			c.Type == "AudioLoopComponent" && (c.Attr("_tags") ?? "").Split(',').Contains("sound_underwater"));
		if (authored == null || !TryGetBankName(authored.Attr("file"), out string bank) ||
			!TryGetEventPath(authored.Attr("event_name"), out string path) ||
			!float.TryParse(authored.Attr("volume_autofade_speed"), NumberStyles.Float, CultureInfo.InvariantCulture, out _underwaterBreathFade) ||
			!float.IsFinite(_underwaterBreathFade) || _underwaterBreathFade <= 0f) {
			_underwaterBreathUnavailable = true;
			return;
		}
		_underwaterBreath = new LoopVoice(NextVoice(), bank, path, materialLowpass: false) { InitialIntensity = lackOfAir };
	}

	private void SendUnderwaterVoice(LoopVoice voice, LoopValues values)
	{
		voice.Desired = values;
		uint request = SendLoop(voice);
		if (request != 0)
			_underwaterUpdates.Add(request, (voice, values.Intensity));
	}

	private bool CompleteUnderwater(NativeAudioProcess.Reply reply)
	{
		if (_underwaterUpdates.Remove(reply.Request, out var update) && reply.Error == null) {
			if (update.Voice == _underwaterFx)
				_acceptedUnderwaterFx = update.Intensity;
			if (update.Voice == _underwaterBreath)
				_acceptedUnderwaterBreath = update.Intensity;
		}
		if (Failed(_underwaterFx, reply)) {
			_underwaterFxUnavailable = true;
			_underwaterFx = null;
			_acceptedUnderwaterFx = null;
			return true;
		}
		if (Failed(_underwaterBreath, reply)) {
			_underwaterBreathUnavailable = reply.Error != null;
			_underwaterBreath = null;
			_acceptedUnderwaterBreath = null;
			return true;
		}
		return false;
	}

	private static bool Failed(LoopVoice voice, NativeAudioProcess.Reply reply) => voice != null &&
		(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest);

	private void ResetUnderwaterPlayback()
	{
		_underwaterFx = _underwaterBreath = null;
		_underwaterFxUnavailable = _underwaterBreathUnavailable = false;
		_acceptedUnderwaterFx = _acceptedUnderwaterBreath = null;
		_underwaterUpdates.Clear();
	}
}
