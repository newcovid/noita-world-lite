using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem : ModSystem
{
	private const string WorkerFile = "Audio/audio-host.exe";
	private const string BankDirectory = "data/audio/Desktop/";
	private const float ListenerDepth = -60;
	private const float MaxCoordinate = 1_000_000;
	private const int MaxOutstanding = 128;
	private const int MaxWorkerRestarts = 4;
	private const long RestartCooldownMs = 1_500;
	private const int HealthyUpdatesToResetRestarts = 120;
	private static NativeAudioSystem _current;

	private readonly Dictionary<uint, (SoundStyle? Style, Vector2 Position, string EventName, Instruments.Note? Note)> _fallbacks = new();
	private readonly Dictionary<uint, string> _driverRequests = new();
	private NativeAudioProcess _worker;
	private byte[] _executable;
	private int _restartCount;
	private long _nextRestartAt;
	private int _healthyUpdates;
	private Vector2? _listener;
	private (float Effects, float Background, float Music)? _mixGains;
	private bool? _paused;
	private bool _warned;
	private NativeAudioProcess.Meter? _level;
	private uint _meterRequest;
	private NativeAudioProcess.DeviceInfo? _devices;
	private uint _devicesRequest;

	internal static bool Ready => _current?._worker?.Ready == true;
	internal static bool CanPublish => Main.netMode == NetmodeID.Server || Ready ||
		Main.netMode == NetmodeID.MultiplayerClient && CastEvents.Current.HasValue;
	internal static int WorkerProcessId => Ready ? _current._worker.ProcessId : 0;
	internal static NativeAudioProcess.Meter? Level => _current?._level;
	internal static NativeAudioProcess.DeviceInfo? Devices => _current?._devices;
	internal static Action<string, bool> PlayObserved;
	internal static Action<string, bool, Vector2> PositionedPlayObserved;
	internal static Action<string, bool> DriverSwitchObserved;
	internal static bool MeasureOutput { get; set; }

	internal static bool RequestMeter()
	{
		if (_current is not { _worker: { } worker } current || !worker.TrySend("METER", null, out uint request))
			return false;
		current._level = null;
		current._meterRequest = request;
		return true;
	}

	internal static bool RequestDevices()
	{
		if (_current is not { _worker: { } worker } current || !worker.TrySend("DEVICES", null, out uint request))
			return false;
		current._devices = null;
		current._devicesRequest = request;
		return true;
	}

	internal static bool RequestDriverSwitch(string target)
	{
		if (string.IsNullOrWhiteSpace(target) || _current is not { _worker: { } worker } current ||
			!worker.TrySend("DRIVER", target, out uint request))
			return false;
		current._driverRequests[request] = target;
		return true;
	}

	public override void OnWorldLoad()
	{
		if (Main.dedServ || Main.netMode == NetmodeID.Server || !OperatingSystem.IsWindows() || !Mod.FileExists(WorkerFile))
			return;
		Stop();
		try {
			_executable = Mod.GetFileBytes(WorkerFile);
			StartWorker();
			_current = this;
		}
		catch (System.IO.IOException error) {
			Mod.Logger.Warn("Could not load the native audio worker.", error);
		}
	}

	public override void Load()
	{
		if (Main.dedServ)
			return;
		NativeLoopReplica.Attached = AttachRemoteLoop;
		NativeLoopReplica.Updated = UpdateRemoteLoop;
		NativeLoopReplica.Detached = DetachRemoteLoop;
		On_Main.UpdateAudio += ObserveHostAudio;
	}

	public override void OnWorldUnload() => Stop();
	public override void UpdateUI(GameTime gameTime)
	{
		if (_worker?.Ready == true) {
			UpdateSettings();
			UpdateMusicReverb();
		}
	}

	public override void Unload()
	{
		if (!Main.dedServ) {
			On_Main.UpdateAudio -= ObserveHostAudio;
			NativeLoopReplica.Attached = null;
			NativeLoopReplica.Updated = null;
			NativeLoopReplica.Detached = null;
		}
		Stop();
	}

	private static void ObserveHostAudio(On_Main.orig_UpdateAudio orig, Main self)
	{
		orig(self);
		// In single-player, losing window focus returns from Main.DoUpdate before UpdateUI and PostUpdateEverything.
		if (_current is { _worker.Ready: true } current) {
			current.UpdateSettings();
			current.UpdateMusicReverb();
		}
	}

	public override void PostUpdateEverything()
	{
		if (_worker == null)
			return;
		UpdateSettings();
		while (_worker.TryRead(out NativeAudioProcess.Reply reply)) {
			if (CompleteMusic(reply))
				continue;
			if (CompleteComponentVoice(reply))
				continue;
			bool wasPlay = _fallbacks.Remove(reply.Request, out var fallback);
			if (wasPlay) {
				PlayObserved?.Invoke(fallback.EventName, reply.Error == null && !reply.Skipped);
				PositionedPlayObserved?.Invoke(fallback.EventName, reply.Error == null && !reply.Skipped, fallback.Position);
			}
			if (CompleteUnderwater(reply) || CompleteLoop(reply))
				continue;
			if (reply.Level is { } level && reply.Request == _meterRequest)
				_level = level;
			if (reply.Devices is { } devices && reply.Request == _devicesRequest)
				_devices = devices;
			if (_driverRequests.Remove(reply.Request, out string target))
				DriverSwitchObserved?.Invoke(target, reply.Error == null);
			if (reply.Error == null)
				continue;
			if (wasPlay && fallback.Note is { } note)
				Instruments.PlayFallback(note, fallback.Position);
			else if (wasPlay && fallback.Style is { } style) {
				if (fallback.EventName.StartsWith("event:/ui/", StringComparison.Ordinal))
					SoundEngine.PlaySound(style);
				else
					Cosmetics.Sound(style, fallback.Position);
			}
			if ((!wasPlay || fallback.Style.HasValue || fallback.Note.HasValue) && !_warned) {
				Mod.Logger.Warn(reply.Error);
				_warned = true;
			}
		}
		if (_worker.Ready) {
			if (_restartCount > 0 && ++_healthyUpdates >= HealthyUpdatesToResetRestarts)
				_restartCount = 0;
			UpdateComponentVoices();
			SendLoops(TWorld.Instance?.Frame ?? Main.GameUpdateCount);
			UpdateLocalRobotLaser();
			SendRemoteLoops();
			if (!Main.gamePaused) {
				UpdateAmbience();
				UpdateUnderwater();
				UpdateMusic();
			}
			UpdateMusicReverb();
		}
		else if (!_worker.Ready)
			_fallbacks.Clear();
		if (_worker.Finished) {
			if (_worker.WasReady && _restartCount < MaxWorkerRestarts) {
				long now = Environment.TickCount64;
				if (now >= _nextRestartAt) {
					_worker.Dispose();
					_restartCount++;
					_healthyUpdates = 0;
					_nextRestartAt = now + RestartCooldownMs;
					ResetLoopPlayback();
					ResetUnderwaterPlayback();
					ClearComponentVoices();
					ResetMusic();
					ResetMusicOutroWorker();
					StartWorker();
				}
			}
			else {
				_worker.Dispose();
				_worker = null;
				if (_current == this)
					_current = null;
			}
		}
	}

	public static bool TryPlay(string bankFile, string eventPath, float x, float y, SoundStyle? fallback,
		NativeSoundFallback networkFallback = NativeSoundFallback.None) =>
		NativeSoundReplica.TryQueueEvent(bankFile, eventPath, x, y, networkFallback, localFallback: fallback) ||
		_current?.TryPlayAt(bankFile, eventPath, x, y, fallback) == true;

	internal static bool TryPlayUi(string cue, SoundStyle fallback) =>
		_current?.TryPlayAt(BankDirectory + "ui.bank", "ui/" + cue, 0, 0, fallback) == true;

	internal static bool TryPlayExplosion(string eventPath, float x, float y, float radius, float liquidAmount, SoundStyle? fallback) =>
		NativeSoundReplica.TryQueueExplosion(eventPath, x, y, radius, liquidAmount) ||
		_current?.TryPlayAt(BankDirectory + "explosion.bank", eventPath, x, y, fallback, "BLAST", (radius, liquidAmount)) == true;

	internal static bool TryPlayMaterialImpact(string eventPath, float x, float y, float intensity, float size) =>
		NativeSoundReplica.TryQueueMaterialImpact(eventPath, x, y, intensity, size) ||
		_current?.TryPlayAt(BankDirectory + "materials.bank", eventPath, x, y, null, "IMPACT", (intensity, size)) == true;

	internal static bool TryPlayAtIntensity(string bankFile, string eventPath, float x, float y, float intensity, SoundStyle? fallback) =>
		_current?.TryPlayAt(bankFile, eventPath, x, y, fallback, command: "START", intensity: intensity) == true;

	internal static void PlayReplicatedInstrument(string bankFile, string eventPath, float x, float y)
	{
		if (!Instruments.TryRecord(eventPath, out Instruments.Note note))
			return;
		if (_current?.TryPlayAt(bankFile, eventPath, x, y, null, instrument: note) != true)
			Instruments.PlayFallback(note, NoitaScale.ToWorld(x, y));
	}

	private bool TryPlayAt(string bankFile, string eventPath, float x, float y, SoundStyle? fallback,
		string command = "PLAY", (float First, float Second)? values = null, float? intensity = null, Instruments.Note? instrument = null)
	{
		if (_worker?.Ready != true || _fallbacks.Count >= MaxOutstanding ||
			!TryGetBankName(bankFile, out string bank) || !TryGetEventPath(eventPath, out string eventName) ||
			!IsCoordinate(x) || !IsCoordinate(y))
			return false;
		if (Main.soundVolume <= 0)
			return true;
		UpdateSettings();
		uint audioFrame = (Main.GameUpdateCount % (uint.MaxValue - 1)) + 1;
		string args = (values, intensity) switch {
			(null, null) => FormattableString.Invariant($"{bank}\t{eventName}\t{x:R}\t{y:R}\t@{audioFrame}"),
			({ } p, null) => FormattableString.Invariant($"{bank}\t{eventName}\t{x:R}\t{y:R}\t{p.First:R}\t{p.Second:R}\t@{audioFrame}"),
			(null, { } v) => FormattableString.Invariant($"{NextVoice()}\t{bank}\t{eventName}\t{x:R}\t{y:R}\t{v:R}\t@{audioFrame}"),
			({ } p, { } v) => FormattableString.Invariant($"{NextVoice()}\t{bank}\t{eventName}\t{x:R}\t{y:R}\t{p.First:R}\t{p.Second:R}\t{v:R}\t@{audioFrame}"),
		};
		if (!_worker.TrySend(command, args, out uint request))
			return false;
		_fallbacks.Add(request, (fallback, NoitaScale.ToWorld(x, y), eventName, instrument));
		return true;
	}

	private static string AudioFrameArgument =>
		FormattableString.Invariant($"\t@{(Main.GameUpdateCount % (uint.MaxValue - 1)) + 1}");

	private void UpdateSettings()
	{
		if (_worker?.Ready != true)
			return;
		var gains = (Effects: Main.soundVolume, Background: Main.ambientVolume, Music: Main.musicVolume);
		if (_mixGains != gains &&
			_worker.TrySend("MIX", FormattableString.Invariant($"{gains.Effects:R}\t{gains.Background:R}\t{gains.Music:R}"), out _))
			_mixGains = gains;
		bool paused = Main.netMode == NetmodeID.SinglePlayer && (Main.gamePaused || Main.instance is { IsActive: false });
		if (_paused != paused && _worker.TrySend("PAUSE", paused ? "1" : "0", out _))
			_paused = paused;

		Vector2 position = NoitaScale.FromWorld(Main.LocalPlayer.Center);
		if (_listener != position && IsCoordinate(position.X) && IsCoordinate(position.Y) &&
			_worker.TrySend("LISTENER", FormattableString.Invariant($"{position.X:R}\t{position.Y:R}\t{ListenerDepth:R}"), out _))
			_listener = position;
	}

	private static readonly ConcurrentDictionary<string, string> CachedBankNames = new(StringComparer.Ordinal);

	private static bool TryGetBankName(string path, out string bank)
	{
		bank = null;
		if (string.IsNullOrEmpty(path))
			return false;
		if (CachedBankNames.TryGetValue(path, out string cached)) {
			bank = cached;
			return cached != null;
		}
		string normalized = path.Contains('\\') ? path.Replace('\\', '/') : path;
		if (!normalized.StartsWith(BankDirectory, StringComparison.OrdinalIgnoreCase))
			return false;
		string filename = normalized[BankDirectory.Length..];
		if (filename.Length is < 5 or > 64 || !IsWireField(filename) || filename.Contains('/') || filename.Contains(':'))
			return false;
		if (filename.EndsWith(".snd", StringComparison.OrdinalIgnoreCase))
			filename = filename[..^4] + ".bank";
		if (!filename.EndsWith(".bank", StringComparison.OrdinalIgnoreCase))
			return false;
		bank = filename;
		if (CachedBankNames.Count < 256)
			CachedBankNames.TryAdd(path, filename);
		return true;
	}

	private static bool TryGetEventPath(string path, out string eventName)
	{
		eventName = null;
		if (string.IsNullOrEmpty(path) || path.Length > 384 || !IsWireField(path))
			return false;
		eventName = path.StartsWith("event:/", StringComparison.Ordinal) ? path : "event:/" + path;
		return eventName.Length is > 7 and <= 384;
	}

	private static bool IsWireField(string text)
	{
		foreach (char c in text)
			if (c < ' ' || c > '~')
				return false;
		return true;
	}

	private static bool IsCoordinate(float value) => float.IsFinite(value) && Math.Abs(value) <= MaxCoordinate;

	private void StartWorker()
	{
		_listener = null;
		_mixGains = null;
		_paused = null;
		_level = null;
		_meterRequest = 0;
		_devices = null;
		_devicesRequest = 0;
		_driverRequests.Clear();
		_worker = new NativeAudioProcess(_executable, NoitaRuntime.InstallDir, MeasureOutput);
	}

	private void Stop()
	{
		if (_current == this)
			_current = null;
		_worker?.Dispose();
		_worker = null;
		_executable = null;
		_restartCount = 0;
		_nextRestartAt = 0;
		_healthyUpdates = 0;
		_fallbacks.Clear();
		_driverRequests.Clear();
		ClearComponentVoices();
		ResetMusic();
		ResetMusicOutroWorker();
		ResetChemicalPlayback();
		ResetGrainPlayback();
		ResetLiquidFlowPlayback();
		ResetLavaPlayback();
		ResetGridFirePlayback();
		_chemicalMix = default;
		ResetAmbiencePlayback();
		ResetUnderwaterPlayback();
		_ambienceMix = new();
		_remoteLoops.Clear();
		ResetLocalRobotLaser();
		_observedRemote.Clear();
		_observedLowpass.Clear();
		_loops.Clear();
		_recoveringLocalLoops.Clear();
		_stoppingLoops.Clear();
		_lastVoice = 0;
		_listener = null;
		_mixGains = null;
		_paused = null;
		_level = null;
		_meterRequest = 0;
		_devices = null;
		_devicesRequest = 0;
		PlayObserved = null;
		PositionedPlayObserved = null;
		DriverSwitchObserved = null;
		ChemicalSoundObserved = null;
		GrainSoundObserved = null;
		LiquidFlowObserved = null;
		LavaSoundObserved = null;
		GridFireSoundObserved = null;
		RemoteLoopUpdated = null;
		AmbienceObserved = null;
		UnderwaterObserved = null;
		MusicAdmissionObserved = null;
		NativeMusicOutputObserved = null;
		NativeMusicEnergyObserved = null;
		MusicOutroMarkerObserved = null;
		MusicReverbObserved = null;
		MusicOrdinaryOutroObserved = null;
		EncounterObserved = null;
		_warned = false;
	}
}
