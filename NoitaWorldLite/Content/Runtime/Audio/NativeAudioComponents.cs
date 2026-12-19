using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria.Audio;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private sealed class ComponentVoice(uint id, NoitaComponent component, Vector2 position)
	{
		internal readonly uint Id = id;
		internal readonly NoitaComponent Component = component;
		internal Vector2 Position = position;
		internal bool NeedsVelocityReset;
	}

	private readonly Dictionary<uint, ComponentVoice> _startingComponents = new();
	private readonly Dictionary<uint, ComponentVoice> _componentVoices = new();
	private readonly Dictionary<NoitaComponent, ComponentVoice> _latestComponentVoice = new();
	private readonly List<ComponentVoice> _releasedComponents = new();
	private readonly Dictionary<uint, (NoitaComponent Component, Vector2 Position)> _observedMoves = new();
	internal static Action<NoitaComponent, Vector2> ComponentMoveObserved { get; set; }

	private int RetainedVoiceCount => _componentVoices.Count + _startingComponents.Count + _loops.Count + _stoppingLoops.Count +
		_remoteLoops.Count + (_chemicalVoice == null ? 0 : 1) + (_ambienceVoice == null ? 0 : 1) +
		UnderwaterVoiceCount + MusicVoiceCount + GrainVoiceCount + LiquidFlowVoiceCount + LavaVoiceCount + GridFireVoiceCount;

	private uint NextVoice()
	{
		if (++_lastVoice == 0)
			_lastVoice++;
		return _lastVoice;
	}

	internal static bool TryPlayComponent(NoitaComponent component, string bankFile, string path, SoundStyle? fallback = null,
		float? intensity = null, Instruments.Note? instrument = null, NativeSoundFallback networkFallback = NativeSoundFallback.None,
		bool visibleOnly = false, bool authoritativeOnly = false)
	{
		if (Terraria.Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient && CastEvents.Current.HasValue) {
			if (!CastPredictionBridge.Local(CastPredictionBridge.Birth(CastEventSite.Audio))) return true;
			using var playback = new CastEvents.Scope(null);
			if (_current?.PlayComponent(component, bankFile, path, fallback, intensity, instrument) != true) {
				if (instrument is { } note) Instruments.PlayFallback(note, NoitaScale.ToWorld(component.Entity));
				else if (fallback is { } style) Cosmetics.Sound(style, NoitaScale.ToWorld(component.Entity));
			}
			return true;
		}
		return NativeSoundReplica.TryQueueEvent(bankFile, path, component.Entity.X, component.Entity.Y,
			instrument.HasValue ? NativeSoundFallback.Instrument : networkFallback, visibleOnly, intensity,
			authoritativeOnly: authoritativeOnly) ||
		_current?.PlayComponent(component, bankFile, path, fallback, intensity, instrument) == true;
	}

	private bool PlayComponent(NoitaComponent component, string bankFile, string path, SoundStyle? fallback, float? intensity, Instruments.Note? instrument)
	{
		Vector2 pos = new(component.Entity.X, component.Entity.Y);
		if (_worker?.Ready != true || _fallbacks.Count >= MaxOutstanding || RetainedVoiceCount >= MaxOutstanding ||
			!IsCoordinate(pos.X) || !IsCoordinate(pos.Y) || !TryGetBankName(bankFile, out string bank) ||
			!TryGetEventPath(path, out string eventPath))
			return false;
		UpdateSettings();
		var voice = new ComponentVoice(NextVoice(), component, pos);
		string args = FormattableString.Invariant($"{voice.Id}\t{bank}\t{eventPath}\t{pos.X:R}\t{pos.Y:R}");
		if (intensity is float value)
			args += FormattableString.Invariant($"\t{value:R}");
		if (!_worker.TrySend("START", args + AudioFrameArgument, out uint request))
			return false;
		_startingComponents.Add(request, voice);
		_fallbacks.Add(request, (fallback, NoitaScale.ToWorld(pos.X, pos.Y), eventPath, instrument));
		return true;
	}

	private bool CompleteComponentVoice(NativeAudioProcess.Reply reply)
	{
		if (_observedMoves.Remove(reply.Request, out var move) && reply.Error == null)
			ComponentMoveObserved?.Invoke(move.Component, move.Position);
		if (reply.VoiceEnded != 0 && _componentVoices.Remove(reply.VoiceEnded, out ComponentVoice ended)) {
			if (ForgetLatest(ended) && ended.Component.B("send_message_on_event_dead") && ended.Component.World is TWorld world)
				world.QueueLocalAudioCompletion(ended.Component);
			return true;
		}
		if (_startingComponents.Remove(reply.Request, out ComponentVoice started) && reply.Error == null && !reply.Skipped) {
			_componentVoices.Add(started.Id, started);
			_latestComponentVoice[started.Component] = started;
		}
		return false;
	}

	private void UpdateComponentVoices()
	{
		foreach (ComponentVoice voice in _latestComponentVoice.Values) {
			NoitaComponent component = voice.Component;
			if (component.World.GetComponent(component.Id) != component) {
				if (_startingComponents.Values.Any(start => start.Component == component))
					continue;
				if (!component.B("remove_latest_event_on_destroyed")) {
					if (UpdateComponentPosition(voice, voice.Position))
						_releasedComponents.Add(voice);
				}
				else if (_worker.TrySend("STOP", FormattableString.Invariant($"{voice.Id}"), out _)) {
					_componentVoices.Remove(voice.Id);
					_releasedComponents.Add(voice);
				}
				continue;
			}
			Vector2 pos = component.Enabled && component.B("set_latest_event_position")
				? new Vector2(component.Entity.X, component.Entity.Y) : voice.Position;
			UpdateComponentPosition(voice, pos);
		}
		foreach (ComponentVoice voice in _releasedComponents)
			ForgetLatest(voice);
		_releasedComponents.Clear();
		// A superseded voice can finish at its last position, with stationary velocity.
		foreach (ComponentVoice voice in _componentVoices.Values)
			if (voice.NeedsVelocityReset && _latestComponentVoice.GetValueOrDefault(voice.Component) != voice)
				UpdateComponentPosition(voice, voice.Position);
	}

	private bool UpdateComponentPosition(ComponentVoice voice, Vector2 pos)
	{
		bool moved = pos != voice.Position;
		if (!moved && !voice.NeedsVelocityReset)
			return true;
		if (!IsCoordinate(pos.X) || !IsCoordinate(pos.Y) ||
			!_worker.TrySend("UPDATE", FormattableString.Invariant($"{voice.Id}\t{pos.X:R}\t{pos.Y:R}\t1\t-\t-"), out uint request))
			return false;
		voice.Position = pos;
		voice.NeedsVelocityReset = moved;
		if (ComponentMoveObserved != null)
			_observedMoves.Add(request, (voice.Component, pos));
		return true;
	}

	private bool ForgetLatest(ComponentVoice voice) =>
		_latestComponentVoice.TryGetValue(voice.Component, out ComponentVoice current) &&
		ReferenceEquals(current, voice) && _latestComponentVoice.Remove(voice.Component);

	private void ClearComponentVoices()
	{
		_startingComponents.Clear();
		_componentVoices.Clear();
		_latestComponentVoice.Clear();
		_releasedComponents.Clear();
		_observedMoves.Clear();
	}
}
