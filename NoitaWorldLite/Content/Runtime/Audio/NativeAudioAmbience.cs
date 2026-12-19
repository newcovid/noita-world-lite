using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NoitaWorld.Core.Audio;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	internal readonly record struct AmbienceState(uint Voice, string Base, string Surface, float SkyLight,
		float BaseGain, float SurfaceGain, float Rain);
	private AmbienceMix _ambienceMix = new();
	private LoopVoice _ambienceVoice;
	private bool _ambienceUnavailable, _ambienceDirty;
	private readonly Dictionary<uint, AmbienceState> _observedAmbience = new();
	internal static Action<AmbienceState> AmbienceObserved;

	private void UpdateAmbience()
	{
		if (_ambienceUnavailable || Main.LocalPlayer is not { active: true } player ||
			_ambienceVoice == null && Main.ambientVolume <= 0f)
			return;
		var input = TerrariaAmbience.Sample(player);
		_ambienceDirty |= _ambienceMix.Update(input.Base, input.Surface, input.SkyLight, input.Altitude, input.Rain, input.RainPan);
		if (_ambienceVoice == null) {
			if (RetainedVoiceCount >= MaxOutstanding || input.Base.Length == 0 && input.Surface.Length == 0)
				return;
			_ambienceVoice = new LoopVoice(NextVoice(), "ambience.bank", "event:/ambience", materialLowpass: false);
			_ambienceDirty = true;
		}
		var at = NoitaScale.FromWorld(player.Center);
		LoopVoice voice = _ambienceVoice;
		voice.Desired = new LoopValues(at.X, at.Y, 1f, 0, null, null);
		SendLoop(voice);
		if (voice.StartRequest == 0 || !_ambienceDirty)
			return;

		var command = new StringBuilder(224).Append(voice.Id.ToString(CultureInfo.InvariantCulture));
		foreach (float gain in _ambienceMix.Layers)
			command.Append('\t').Append(gain.ToString("R", CultureInfo.InvariantCulture));
		command.Append(FormattableString.Invariant($"\t{_ambienceMix.Altitude:R}\t{_ambienceMix.Rain:R}\t{_ambienceMix.RainPan:R}\t{_ambienceMix.SkyLight:R}"));
		if (_worker.TrySend("AMBIENCE", command.ToString(), out uint request)) {
			_ambienceDirty = false;
			if (AmbienceObserved != null)
				_observedAmbience.Add(request, new(voice.Id, input.Base, input.Surface, _ambienceMix.SkyLight,
					_ambienceMix.Gain(input.Base), _ambienceMix.Gain(input.Surface), _ambienceMix.Rain));
		}
	}

	private bool CompleteAmbience(NativeAudioProcess.Reply reply)
	{
		if (_observedAmbience.Remove(reply.Request, out var sample) && reply.Error == null)
			AmbienceObserved?.Invoke(sample);
		if (_ambienceVoice is not { } voice ||
			!(reply.VoiceEnded == voice.Id || reply.Error != null && reply.Request == voice.StartRequest))
			return false;
		_ambienceUnavailable = true;
		_ambienceVoice = null;
		return true;
	}

	private void ResetAmbiencePlayback()
	{
		_ambienceVoice = null;
		_ambienceUnavailable = _ambienceDirty = false;
		_observedAmbience.Clear();
	}
}
