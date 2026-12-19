using System;
using System.Collections.Generic;
using NoitaWorld.Core.Audio;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private readonly Dictionary<string, string> _lastRegionTracks = new(StringComparer.Ordinal);
	private readonly HashSet<string> _unavailableRegions = new(StringComparer.Ordinal);
	private readonly NativeMusicQuietPeriod _regionQuiet = new();
	private uint _regionMusicCommand, _regionMusicGeneration;
	private string _regionMusicPool;
	private uint _regionMusicBlockedUntil;
	private float _regionMusicEnergy;
	private (float Up, float Down, float ActionUp, float ActionDown)? _regionRates;
	private (int Threshold, int DefaultFrames)? _quietTiming;
	private bool RegionMusicBlocked => unchecked((int)(_regionMusicBlockedUntil - Main.GameUpdateCount)) > 0;
	internal static bool AutomaticMusicQuiet => _current?._regionQuiet.Active == true;

	private bool CanSelectRegionMusic => !RegionMusicBlocked && !_regionQuiet.Active && !_encounterInRange && !_musicQueue.HasWork && _musicFadeStep == null &&
		_unprobedMusic.Count == 0 && _musicProbes.Count == 0;

	private void UpdateRegionMusic(TerrariaMusicRegion.RegionSample region)
	{
		if (_musicQueue.Active?.IsRegion == true && !RegionMusicBlocked) {
			var rates = _regionRates ??= (RegionMusicRate("AUDIO_MUSIC_NORMAL_FADE_UP_SPEED", .2f),
				RegionMusicRate("AUDIO_MUSIC_NORMAL_FADE_DOWN_SPEED", .04f),
				RegionMusicRate("AUDIO_MUSIC_ACTION_FADE_UP_SPEED", .3f),
				RegionMusicRate("AUDIO_MUSIC_ACTION_FADE_DOWN_SPEED", .06f));
			float target = region.EnergyTarget;
			bool action = target > .5f;
			if (_regionMusicEnergy < target) {
				float rise = (action ? rates.ActionUp : rates.Up) * region.EnergyRiseMultiplier;
				_regionMusicEnergy = Math.Min(target, _regionMusicEnergy + rise);
			}
			else {
				float fall = (action ? rates.ActionDown : rates.Down) * _musicAuthoredEnergyDown;
				_regionMusicEnergy = Math.Max(target, _regionMusicEnergy - fall);
			}
		}
		UpdateOrdinaryMusicOutro(region);
		var quiet = _quietTiming ??= (MusicQuietFrames("AUDIO_MUSIC_FORCED_QUIETNESS_TRIGGERS_AFTER_SECONDS", 150),
			MusicQuietFrames("AUDIO_MUSIC_FORCED_QUIETNESS_DURATION_SECONDS", 45));
		uint frame = Main.GameUpdateCount;
		bool ready = _musicReady != 0 && _musicQueue.Active?.Id == _musicReady;
		if (_regionQuiet.Advance(frame, ready, _musicQueue.Fading, quiet.Threshold, quiet.DefaultFrames,
			region.AuthoredQuietFrames, region.SuppressQuiet) && _musicQueue.Active is { } playing)
			StartOrdinaryMusicOutro(playing, frame);
		if (_regionMusicCommand != 0 || !CanSelectRegionMusic)
			return;
		if (!region.ImmediateDanger || string.IsNullOrEmpty(region.Pool) || _unavailableRegions.Contains(region.Pool))
			return;
		string last = _lastRegionTracks.GetValueOrDefault(region.Pool) ?? "-";
		if (!_worker.TrySend("MUSIC_PICK", $"{region.Pool}\t{last}", out uint request))
			return;
		_regionMusicCommand = request;
		_regionMusicGeneration = _musicQueue.AdmissionGeneration;
		_regionMusicPool = region.Pool;
	}

	private bool CompleteRegionMusic(NativeAudioProcess.Reply reply)
	{
		if (reply.Request == 0 || reply.Request != _regionMusicCommand)
			return false;
		string pool = _regionMusicPool;
		_regionMusicCommand = 0;
		_regionMusicPool = null;
		if (!TryGetEventPath(reply.MusicPicked, out string path) || !path.StartsWith($"event:/music/{pool}/", StringComparison.Ordinal)) {
			_unavailableRegions.Add(pool);
			if (reply.Error != null)
				Mod.Logger.Warn(reply.Error);
			return true;
		}
		if (IsMusicEnabled && NativeHostMusicMixer.CanPlayNativeMusic && CanSelectRegionMusic &&
			_regionMusicGeneration == _musicQueue.AdmissionGeneration && TerrariaMusicRegion.Sample(Main.LocalPlayer).Pool == pool &&
			SubmitMusic(path, canBeFaded: true, isRegion: true) != 0)
			_lastRegionTracks[pool] = path;
		return true;
	}

	private void ResetRegionMusic()
	{
		_regionMusicCommand = _regionMusicGeneration = 0;
		_regionMusicBlockedUntil = Main.GameUpdateCount;
		_regionRates = null;
		_quietTiming = null;
		_regionQuiet.Reset();
		_regionMusicPool = null;
		_nearPursuit = _flyingPursuit = _sustainedFlight = _damageDealt = _lastOrdinaryOutro = null;
		System.Threading.Volatile.Write(ref _damageTaken, -1);
		_flyingUpdates = 0;
		_lastRegionTracks.Clear();
		_unavailableRegions.Clear();
	}

	private void BlockRegionMusic()
	{
		// GameTriggerMusicFadeOutAndDequeueAll blocks native automatic selection for 600 updates.
		_regionMusicBlockedUntil = unchecked(Main.GameUpdateCount + 600u);
		_regionMusicEnergy = 0;
	}

	private static float RegionMusicRate(string key, float fallback)
	{
		float rate = NoitaComponent.ToFloat(NoitaApi.MagicNumber(NoitaRuntime.Vfs, key), fallback);
		return (float.IsFinite(rate) && rate >= 0 ? rate : fallback) / NoitaScale.TicksPerSecondF;
	}

	private static int MusicQuietFrames(string key, int fallback)
	{
		float seconds = NoitaComponent.ToFloat(NoitaApi.MagicNumber(NoitaRuntime.Vfs, key), fallback);
		return (seconds >= 1 && seconds < int.MaxValue / NoitaScale.TicksPerSecond ? (int)seconds : fallback) * NoitaScale.TicksPerSecond;
	}
}
