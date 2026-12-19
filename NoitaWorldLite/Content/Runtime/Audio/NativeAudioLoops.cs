using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private readonly record struct LoopValues(float X, float Y, float Volume, float Intensity, float? Intensity2, float? Speed, float? Lowpass = null);

	private sealed class LoopVoice(uint id, string bank, string path, bool materialLowpass, bool startAtZero = false)
	{
		internal readonly uint Id = id;
		internal readonly string Bank = bank;
		internal readonly string Path = path;
		internal readonly bool MaterialLowpass = materialLowpass;
		internal readonly bool StartAtZero = startAtZero;
		internal float? InitialIntensity;
		internal LoopValues Desired;
		internal LoopValues? Sent;
		internal uint StartRequest;
		internal bool NeedsVelocityReset;
		internal bool ResumeOnly;
		internal bool AwaitStart;
		internal bool IsRemote;
		internal long? StopFrame;
		internal float? Range;
	}

	private readonly Dictionary<AudioLoopComponent, LoopVoice> _loops = new();
	private readonly Dictionary<uint, LoopVoice> _recoveringLocalLoops = new();
	private readonly List<LoopVoice> _stoppingLoops = new();
	private readonly Dictionary<uint, (string Path, float Value)> _observedLowpass = new();
	internal static Action<string, float> LoopLowpassObserved { get; set; }
	private uint _lastVoice;
	private RobotLaserAudio.Listener _localLaser;
	private readonly SortedDictionary<uint, NativeLoopSource> _localLaserSources = new();
	private readonly NativeLoopState _localLaserState = new();
	private NativeLoopPeer _localLaserPeer = new();
	private uint _lastLocalLaser;
	private uint NextLocalLaser() => _lastLocalLaser = Protocol.Next(_lastLocalLaser);

	private void UpdateLocalRobotLaser()
	{
		if (Main.netMode != NetmodeID.SinglePlayer || Main.gamePaused || TWorld.Instance is not { } world) return;
		long frame = world.Frame;
		if (_localLaser == null && !RobotLaserAudio.HasBeams(world, frame)) return;
		_localLaser ??= new();
		var listener = NoitaScale.FromWorld(Main.LocalPlayer.Center);
		NativeLoopDelta delta;
		try {
			_localLaser.Stage(world, new(listener.X, listener.Y), frame, _localLaserSources, 3, NextLocalLaser);
			delta = _localLaserPeer.Prepare(_localLaserSources, _lastLocalLaser, frame, listener.X, listener.Y,
				NativeLoopDelta.MaxBytes, NativeLoopDelta.MaxBytes);
		}
		finally { _localLaser.Unstage(_localLaserSources); }
		_localLaserState.Apply(delta, AttachRemoteLoop, UpdateRemoteLoop, id => DetachRemoteLoop(id, false));
		_localLaserPeer.Commit(delta);
	}

	private void ResetLocalRobotLaser()
	{
		_localLaserState.Clear(null);
		_localLaserSources.Clear();
		_localLaserPeer = new();
		_localLaser = null;
		_lastLocalLaser = 0;
	}

	internal static void PresentLoop(AudioLoopComponent component)
	{
		if (_current is { } current)
			current.PresentLoopAt(component);
	}

	internal static void RebindLoop(AudioLoopComponent from, AudioLoopComponent to)
	{
		if (_current is { } current && current._loops.Remove(from, out var voice)) current._loops[to] = voice;
	}

	internal static bool StopLoop(AudioLoopComponent component, long frame)
	{
		if (_current is { } current && current._loops.Remove(component, out LoopVoice voice)) {
			voice.StopFrame = frame;
			current._stoppingLoops.Add(voice);
			return voice.StartRequest != 0;
		}
		return false;
	}

	private void PresentLoopAt(AudioLoopComponent component)
	{
		float x = component.Entity.X, y = component.Entity.Y;
		float? intensity2 = component.Intensity2;
		if (!IsCoordinate(x) || !IsCoordinate(y) || !float.IsFinite(component.Intensity) ||
			intensity2 is float value && !float.IsFinite(value))
			return;
		if (!_loops.TryGetValue(component, out LoopVoice voice)) {
			if (RetainedVoiceCount >= MaxOutstanding || !TryGetBankName(component.S("file"), out string bank) ||
				!TryGetEventPath(component.S("event_name"), out string path))
				return;
			_loops.Add(component, voice = new LoopVoice(NextVoice(), bank, path, component.B("calculate_material_lowpass")));
		}
		voice.Desired = new LoopValues(x, y, Math.Clamp(component.Volume, 0, 1), component.Intensity, intensity2, component.Speed is float speed && float.IsFinite(speed) ? speed : null);
		if (voice.StartRequest == 0 && _worker.Ready) {
			UpdateSettings();
			SendLoop(voice);
		}
	}

	private void SendLoops(long frame)
	{
		for (int i = _stoppingLoops.Count - 1; i >= 0; i--) {
			LoopVoice voice = _stoppingLoops[i];
			if (voice.StopFrame is not { } stop) {
				// A live remote loop can attach and detach before the audio service starts it.
				SendLoop(voice);
				if (voice.StartRequest != 0)
					voice.StopFrame = frame + 1;
				continue;
			}
			if (frame >= stop) {
				if (voice.StartRequest == 0 || _worker.TrySend("STOP", FormattableString.Invariant($"{voice.Id}"), out _))
					_stoppingLoops.RemoveAt(i);
			}
			else
				SendLoop(voice);
		}
		foreach (LoopVoice voice in _loops.Values)
			SendLoop(voice);
	}

	private uint SendLoop(LoopVoice voice)
	{
		LoopValues v = voice.Desired with {
			Lowpass = voice.MaterialLowpass ? GetLoopLowpass(voice.Desired.X, voice.Desired.Y, voice.Range) : null,
		};
		if (voice.StartRequest == 0) {
			string start = FormattableString.Invariant($"{voice.Id}\t{voice.Bank}\t{voice.Path}\t{v.X:R}\t{v.Y:R}");
			float? initialIntensity = voice.Path == NativeGoldDustAudio.EventPath ? v.Intensity : voice.InitialIntensity;
			if ((initialIntensity ?? (voice.StartAtZero ? 0f : (float?)null)) is float initial)
				start += FormattableString.Invariant($"\t{initial:R}");
			string command = voice.ResumeOnly ? "LOOP_RESUME" : voice.MaterialLowpass ? "LOOP_START" : "START";
			if (!_worker.TrySend(command, start, out uint request))
				return 0;
			voice.StartRequest = request;
			if (voice.ResumeOnly && !voice.IsRemote)
				_recoveringLocalLoops.Add(request, voice);
			if (PlayObserved != null || PositionedPlayObserved != null)
				_fallbacks.Add(request, (null, NoitaScale.ToWorld(v.X, v.Y), voice.Path, null));
		}
		if (!voice.AwaitStart && (voice.Sent != v || voice.NeedsVelocityReset)) {
			string intensity2 = v.Intensity2 is float second ? FormattableString.Invariant($"{second:R}") : "-";
			string speed = v.Speed is float value ? FormattableString.Invariant($"{value:R}") : "-";
			string update = FormattableString.Invariant($"{voice.Id}\t{v.X:R}\t{v.Y:R}\t{v.Volume:R}\t{v.Intensity:R}\t{intensity2}\t{speed}");
			if (v.Lowpass is float lowpass)
				update += FormattableString.Invariant($"\t{lowpass:R}");
			if (_worker.TrySend("UPDATE", update, out uint request)) {
				voice.NeedsVelocityReset = voice.Sent is { } sent && (sent.X != v.X || sent.Y != v.Y);
				voice.Sent = v;
				if (v.Lowpass is float accepted && LoopLowpassObserved != null)
					_observedLowpass.Add(request, (voice.Path, accepted));
				if (voice == _chemicalVoice && ChemicalSoundObserved != null)
					_observedChemical.Add(request, v);
				if (RemoteLoopUpdated != null && voice.IsRemote)
					_observedRemote.Add(request, (voice, v));
				return request;
			}
		}
		return 0;
	}

	private bool CompleteLoop(NativeAudioProcess.Reply reply)
	{
		if (CompleteChemicalSound(reply) || CompleteGrainSound(reply) || CompleteLiquidFlowSound(reply) || CompleteLavaSound(reply) ||
			CompleteGridFireSound(reply) || CompleteRemoteLoop(reply) || CompleteAmbience(reply))
			return true;
		if (_recoveringLocalLoops.Remove(reply.Request, out LoopVoice recovered)) {
			if (reply.Skipped || reply.Error != null) {
				foreach (var (component, voice) in _loops) {
					if (voice != recovered) continue;
					component.Ended();
					_loops.Remove(component);
					break;
				}
				_stoppingLoops.Remove(recovered);
			}
			else {
				recovered.AwaitStart = false;
				recovered.Range = recovered.MaterialLowpass ? reply.AudibleRange : null;
			}
			return true;
		}
		if (_observedLowpass.Remove(reply.Request, out var sample) && reply.Error == null)
			LoopLowpassObserved?.Invoke(sample.Path, sample.Value);
		if (reply.AudibleRange is float range) {
			foreach (LoopVoice voice in _loops.Values) {
				if (voice.StartRequest == reply.Request) {
					voice.Range = range;
					break;
				}
			}
		}
		if (reply.VoiceEnded == 0 && (reply.Request == 0 || reply.Error == null))
			return false;
		foreach (var (component, voice) in _loops) {
			if (reply.VoiceEnded == voice.Id || reply.VoiceEnded == 0 && reply.Request == voice.StartRequest) {
				component.Ended();
				_loops.Remove(component);
				return true;
			}
		}
		if (_stoppingLoops.RemoveAll(voice => reply.VoiceEnded == voice.Id ||
			reply.VoiceEnded == 0 && reply.Request == voice.StartRequest) > 0)
			return true;
		return reply.VoiceEnded != 0;
	}

	private void ResetLoopPlayback()
	{
		ResetChemicalPlayback();
		ResetGrainPlayback();
		ResetLiquidFlowPlayback();
		ResetLavaPlayback();
		ResetGridFirePlayback();
		ResetRemotePlayback();
		ResetAmbiencePlayback();
		_stoppingLoops.Clear();
		_recoveringLocalLoops.Clear();
		_observedLowpass.Clear();
		foreach (LoopVoice voice in _loops.Values) {
			voice.ResumeOnly |= voice.StartRequest != 0;
			voice.AwaitStart = voice.ResumeOnly;
			voice.StartRequest = 0;
			voice.Sent = null;
			voice.NeedsVelocityReset = false;
			voice.Range = null;
		}
	}
}
