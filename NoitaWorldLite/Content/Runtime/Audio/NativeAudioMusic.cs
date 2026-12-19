using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Audio;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private const int MaxMusicRequests = 32;
	private readonly record struct MusicAdmission(NativeMusicRequest Request, uint Generation);
	private readonly record struct MusicOutput(uint Id, float Gain, bool Paused, float? Energy);
	private readonly NativeMusicQueue _musicQueue = new();
	private readonly Queue<MusicAdmission> _unprobedMusic = new();
	private readonly Dictionary<uint, MusicAdmission> _musicProbes = new();
	private NativeMusicRequest? _musicStarting;
	private uint _musicStartCommand;
	private uint _musicReady, _musicMixCommand;
	private float _musicEnvelope = 1f;
	private MusicOutput? _lastMusicOutput;
	private readonly Dictionary<uint, MusicOutput> _observedMusicOutput = new();
	private NativeMusicFadeStep? _musicFadeStep;
	private bool _musicEnabledPreviously;
	internal static Action<string, float?> MusicAdmissionObserved;
	internal static Action<uint, float, bool> NativeMusicOutputObserved;
	internal static Action<uint, float> NativeMusicEnergyObserved;

	private static bool IsMusicEnabled => ModContent.GetInstance<NoitaWorldClientConfig>()?.NativeMusic == true;
	internal static bool NativeMusicPlaying => _current is { } current && current._worker?.Ready == true && IsMusicEnabled &&
		current._musicReady != 0 && current._musicQueue.Active?.Id == current._musicReady;
	internal static bool NativeMusicRetained => _current is { MusicVoiceCount: > 0 };
	private int MusicVoiceCount => _musicStarting.HasValue || _musicQueue.Active.HasValue || _musicFadeStep is { Stop: true } ? 1 : 0;

	internal static void QueueMusic(string path, bool canBeFaded)
	{
		if (_current is { } current && IsMusicEnabled)
			current.SubmitMusic(path, canBeFaded);
	}

	private uint SubmitMusic(string path, bool canBeFaded, bool isEncounter = false, bool isRegion = false)
	{
		if (!TryGetEventPath(path, out string name) || _unprobedMusic.Count >= MaxMusicRequests)
			return 0;
		uint voice = NextVoice();
		_unprobedMusic.Enqueue(new(new(voice, name, canBeFaded, isEncounter, isRegion), _musicQueue.AdmissionGeneration));
		return voice;
	}

	internal static void FadeMusic(float speed)
	{
		if (_current is not { } current || !IsMusicEnabled)
			return;
		current._unprobedMusic.Clear();
		current._musicQueue.FadeOutAndDequeue(speed);
		current.BlockRegionMusic();
		if (current._musicQueue.Active?.Id != current._encounterTicket && current._musicStarting?.Id != current._encounterTicket)
			current._encounterTicket = 0;
	}

	private void UpdateMusic()
	{
		if (!IsMusicEnabled) {
			if (_musicEnabledPreviously) {
				uint voice = _musicFadeStep?.Id ?? _musicQueue.Active?.Id ?? _musicStarting?.Id ?? 0;
				if (voice != 0 && !_worker.TrySend("STOP", FormattableString.Invariant($"{voice}"), out _))
					return;
				ResetMusic();
			}
			return;
		}
		_musicEnabledPreviously = true;
		Vector2 camera = Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f;
		Vector2 at = NoitaScale.FromWorld(camera);
		bool allowed = NativeHostMusicMixer.CanPlayNativeMusic;
		if (allowed) {
			UpdateEncounterMusic(at);
			UpdateRegionMusic(TerrariaMusicRegion.Sample(Main.LocalPlayer));
		}
		float authoredFade = _musicQueue.Active?.IsEncounter == true ? 1f : _musicAuthoredFade;
		_musicFadeStep ??= _musicQueue.AdvanceFade(authoredFade, advanceOrdinary: allowed);
		if (_musicFadeStep is { } fade) {
			if (fade.Stop) {
				if (!_worker.TrySend("STOP", FormattableString.Invariant($"{fade.Id}"), out _))
					return;
				CompleteEncounterTicket(fade.Id);
				ResetMusicOutput();
			}
			else
				_musicEnvelope = fade.Volume;
			_musicFadeStep = null;
		}
		if (_musicReady != 0 && _musicQueue.Active is { } playing && playing.Id == _musicReady)
			SendMusicMix(new(_musicReady, _musicEnvelope * NativeHostMusicMixer.NativeMixWeight, Paused: !allowed,
				playing.IsRegion ? _regionMusicEnergy : null));
		while (_musicProbes.Count < 4 && _unprobedMusic.TryPeek(out MusicAdmission music)) {
			if (!_worker.TrySend("MUSIC_CHECK", music.Request.EventPath, out uint request))
				break;
			_unprobedMusic.Dequeue();
			_musicProbes.Add(request, music);
		}
		if (!allowed)
			return;
		if (_musicStarting == null && RetainedVoiceCount < MaxOutstanding && _musicQueue.TryBeginStart(out NativeMusicRequest next)) {
			if (next.IsEncounter && next.Id != _encounterTicket)
				_musicQueue.CompleteStart(next.Id, started: false);
			else
				_musicStarting = next;
		}
		if (_musicStartCommand != 0 || _musicStarting is not { } starting)
			return;
		if (!_worker.TrySend("MUSIC_START", FormattableString.Invariant($"{starting.Id}\tmusic.bank\t{starting.EventPath}\t{at.X:R}\t{at.Y:R}"),
			out uint start))
			return;
		_musicStartCommand = start;
	}

	private void SendMusicMix(MusicOutput output)
	{
		if (_lastMusicOutput == output)
			return;
		string requestArgs = FormattableString.Invariant($"{output.Id}\t{output.Gain:R}\t{(output.Paused ? 1 : 0)}");
		if (output.Energy is float energy)
			requestArgs += FormattableString.Invariant($"\t{energy:R}");
		if (!_worker.TrySend("MUSIC_MIX", requestArgs, out uint request))
			return;
		_lastMusicOutput = output;
		_musicMixCommand = request;
		if (NativeMusicOutputObserved != null || NativeMusicEnergyObserved != null)
			_observedMusicOutput.Add(request, output);
	}

	private bool CompleteMusic(NativeAudioProcess.Reply reply)
	{
		if (CompleteMusicOutro(reply))
			return true;
		if (CompleteRegionMusic(reply))
			return true;
		if (_observedMusicOutput.Remove(reply.Request, out MusicOutput output) && reply.Error == null) {
			NativeMusicOutputObserved?.Invoke(output.Id, output.Gain, output.Paused);
			if (reply.MusicEnergyApplied && output.Energy is float energy)
				NativeMusicEnergyObserved?.Invoke(output.Id, energy);
		}
		if (reply.Request != 0 && reply.Request == _musicMixCommand) {
			_musicMixCommand = 0;
			if (reply.Error != null)
				_lastMusicOutput = null;
			return true;
		}
		if (_musicProbes.Remove(reply.Request, out MusicAdmission music)) {
			bool accepted = reply.MusicGroup.HasValue && (!music.Request.IsEncounter || music.Request.Id == _encounterTicket) &&
				_musicQueue.EnqueueAccepted(music.Request, music.Generation);
			if (!accepted && music.Request.IsEncounter && music.Request.Id == _encounterTicket) {
				_encounterUnavailable = !reply.MusicGroup.HasValue;
				CompleteEncounterTicket(music.Request.Id);
			}
			MusicAdmissionObserved?.Invoke(music.Request.EventPath, accepted ? reply.MusicGroup : null);
			return true;
		}
		if (reply.Request != 0 && reply.Request == _musicStartCommand && _musicStarting is { } starting) {
			_musicStartCommand = 0;
			_musicStarting = null;
			bool started = reply.Error == null;
			_musicQueue.CompleteStart(starting.Id, started);
			if (!started) {
				if (starting.IsEncounter) {
					_encounterUnavailable = true;
					CompleteEncounterTicket(starting.Id);
				}
				PlayObserved?.Invoke(starting.EventPath, false);
			}
			return true;
		}
		if (reply.MusicReady != 0) {
			if (_musicQueue.Active is { } playing && playing.Id == reply.MusicReady) {
				_musicReady = playing.Id;
				RecordMusicReady();
				PlayObserved?.Invoke(playing.EventPath, true);
			}
			return true;
		}
		if (reply.VoiceEnded != 0 && _musicQueue.Active is { } ended && ended.Id == reply.VoiceEnded) {
			if (_musicReady != ended.Id)
				PlayObserved?.Invoke(ended.EventPath, false);
			_musicQueue.CompletePlayback(reply.VoiceEnded);
			CompleteEncounterTicket(reply.VoiceEnded);
			if (_musicFadeStep?.Id == reply.VoiceEnded)
				_musicFadeStep = null;
			ResetMusicOutput();
			return true;
		}
		return false;
	}

	private void ResetMusic()
	{
		_musicQueue.Reset();
		_unprobedMusic.Clear();
		_musicProbes.Clear();
		_musicStarting = null;
		_musicStartCommand = 0;
		_musicFadeStep = null;
		_musicEnabledPreviously = false;
		_wetOutro = false;
		ResetEncounterMusic();
		ResetRegionMusic();
		ResetMusicOutput();
	}

	private void ResetMusicOutput()
	{
		_musicReady = _musicMixCommand = 0;
		_musicReadyAt = 0;
		_musicBarsReady = false;
		_musicProperties = default;
		_musicStartTopology = null;
		_musicEnvelope = 1f;
		_regionMusicEnergy = 0;
		_lastMusicOutput = null;
		_observedMusicOutput.Clear();
	}
}
