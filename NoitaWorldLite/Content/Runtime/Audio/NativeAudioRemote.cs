using System;
using System.Collections.Generic;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private sealed class RemoteLoop(LoopVoice voice, bool suppressed = false, long attachedFrame = 0)
	{
		internal readonly LoopVoice Voice = voice;
		internal readonly long AttachedFrame = attachedFrame;
		internal bool Suppressed = suppressed;
		internal bool Ended;
	}

	private readonly Dictionary<uint, RemoteLoop> _remoteLoops = new();
	private readonly Dictionary<uint, (LoopVoice Voice, LoopValues Values)> _observedRemote = new();
	internal static Action<string, uint, float, float, float> RemoteLoopUpdated;

	private void AttachRemoteLoop(NativeLoopAttach attachment)
	{
		if (_worker == null || _remoteLoops.ContainsKey(attachment.Id))
			return;
		if (NativeLoopReplica.TakeLocal(attachment.Stamp) is { } local && _loops.Remove(local, out var existing)) {
			existing.IsRemote = true;
			existing.Desired = Of(attachment.Sample);
			_remoteLoops.Add(attachment.Id, new(existing));
			return;
		}
		if (RetainedVoiceCount >= MaxOutstanding) return;
		bool suppressed = NativeLoopReplica.ConsumeStoppedLocal(attachment.Stamp);
		var voice = new LoopVoice(NextVoice(), attachment.Bank, attachment.EventPath, attachment.MaterialLowpass) {
			IsRemote = true,
			AwaitStart = true,
			ResumeOnly = attachment.Resuming || !_worker.Ready,
			InitialIntensity = RobotLaserAudio.Matches(attachment) ? attachment.Sample.Intensity : null,
			Desired = Of(attachment.Sample),
		};
		_remoteLoops.Add(attachment.Id, new RemoteLoop(voice, suppressed, attachment.Sample.Frame));
	}

	private void UpdateRemoteLoop(NativeLoopUpdate update)
	{
		if (_remoteLoops.TryGetValue(update.Id, out RemoteLoop remote) && !remote.Ended) {
			remote.Voice.Desired = Of(update.Sample);
			// If a locally ended short loop stays alive on the server, resume it smoothly rather than staying silent.
			if (remote.Suppressed && update.Sample.Frame - remote.AttachedFrame >= 2) {
				remote.Suppressed = false;
				remote.Voice.ResumeOnly = true;
			}
		}
	}

	private static LoopValues Of(NativeLoopSample sample) =>
		new(sample.X, sample.Y, sample.Volume, sample.Intensity, sample.Intensity2, sample.Speed);

	private void DetachRemoteLoop(uint id, bool playPendingStart)
	{
		if (!_remoteLoops.Remove(id, out RemoteLoop remote) || remote.Ended)
			return;

		LoopVoice voice = remote.Voice;
		if (voice.StartRequest != 0)
			voice.StopFrame = 0;
		else if (!playPendingStart || remote.Suppressed || voice.ResumeOnly)
			return;

		_stoppingLoops.Add(voice);
	}

	internal static void CancelPendingRemoteLoopStarts()
	{
		_current?._stoppingLoops.RemoveAll(voice => voice.IsRemote && voice.StopFrame == null);
	}

	private void SendRemoteLoops()
	{
		foreach (RemoteLoop remote in _remoteLoops.Values)
			if (!remote.Ended && !remote.Suppressed)
				SendLoop(remote.Voice);
	}

	private bool CompleteRemoteLoop(NativeAudioProcess.Reply reply)
	{
		if (_observedRemote.Remove(reply.Request, out var sample) && reply.Error == null)
			RemoteLoopUpdated?.Invoke(sample.Voice.Path, sample.Voice.Id, sample.Values.X, sample.Values.Y, sample.Values.Intensity);
		foreach (RemoteLoop remote in _remoteLoops.Values) {
			LoopVoice voice = remote.Voice;
			if (reply.VoiceEnded == voice.Id) {
				remote.Ended = true;
				return true;
			}
			if (!voice.AwaitStart || voice.StartRequest == 0 || reply.Request != voice.StartRequest)
				continue;
			voice.AwaitStart = false;
			voice.Range = reply.AudibleRange;
			remote.Ended = reply.Skipped || reply.Error != null;
			return true;
		}
		return false;
	}

	private void ResetRemotePlayback()
	{
		_observedRemote.Clear();
		foreach (RemoteLoop remote in _remoteLoops.Values) {
			if (remote.Ended)
				continue;
			LoopVoice voice = remote.Voice;
			voice.StartRequest = 0;
			voice.Sent = null;
			voice.Range = null;
			voice.NeedsVelocityReset = false;
			voice.AwaitStart = true;
			voice.ResumeOnly = true;
		}
	}
}
