using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NoitaWorld.Core.Audio;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private readonly record struct ReverbOutput(float Intensity, float Gain);
	private NativeAudioProcess.MusicProperties _musicProperties;
	private long _musicReadyAt;
	private string _musicStartTopology;
	private bool _musicBarsReady;
	private float _musicAuthoredFade = 1f;
	private float _musicAuthoredEnergyDown = 1f;
	private uint? _nearPursuit, _flyingPursuit, _sustainedFlight, _damageDealt, _lastOrdinaryOutro;
	private long _damageTaken = -1;
	private int _flyingUpdates;
	private ReverbOutput? _submittedReverb;
	private readonly Dictionary<uint, ReverbOutput> _reverbRequests = new();
	private bool _reverbUsed, _wetOutro;
	internal static Action<uint, int> MusicOutroMarkerObserved;
	internal static Action<float, float> MusicReverbObserved;
	internal static Action<uint, bool> MusicOrdinaryOutroObserved;

	internal static void ObserveMusicDamage(Player target, int responsiblePlayer)
	{
		if (_current is { } audio && target.whoAmI == Main.myPlayer && responsiblePlayer != target.whoAmI)
			Volatile.Write(ref audio._damageTaken, Main.GameUpdateCount);
	}

	internal static void ObserveMusicAttack(NpcProxy target, Player owner)
	{
		if (_current is { } audio && owner == Main.LocalPlayer && TerrariaMusicRegion.QualifiesForCombatMusic(target))
			audio._damageDealt = Main.GameUpdateCount;
	}

	private void RecordMusicReady()
	{
		_musicReadyAt = Stopwatch.GetTimestamp();
		_musicStartTopology = TerrariaMusicRegion.Topology(Main.LocalPlayer);
		_regionQuiet.StartScore();
		_wetOutro = false;
	}

	private void UpdateOrdinaryMusicOutro(TerrariaMusicRegion.RegionSample region)
	{
		uint frame = Main.GameUpdateCount;
		if (region.NearbyPursuit)
			_nearPursuit = frame;
		if (region.VisibleFlyingPursuit)
			_flyingPursuit = frame;
		_flyingUpdates = MusicRecent(frame, _flyingPursuit, 10) ? Math.Min(_flyingUpdates + 1, 31) : 0;
		if (_flyingUpdates > 30)
			_sustainedFlight = frame;

		if (!(_musicQueue.Active is { CanBeFaded: true, IsEncounter: false } playing && _musicReady == playing.Id))
			return;
		long hit = Volatile.Read(ref _damageTaken);
		bool recentlyHurt = hit >= 0 && MusicRecent(frame, (uint)hit, 120);
		bool recentAttack = MusicRecent(frame, _damageDealt, 60);
		bool nearbyCombat = MusicRecent(frame, _nearPursuit, 120) || recentlyHurt || recentAttack ||
			MusicRecent(frame, _sustainedFlight, 60);
		bool changedBiome = region.Topology != _musicStartTopology;
		if (_musicQueue.OrdinaryOutro) {
			// Returning danger resumes an ordinary ending for a region-selected score.
			bool immediateCombat = region.ImmediateDanger || MusicRecent(frame, _nearPursuit, 10) || MusicRecent(frame, _flyingPursuit, 10) ||
				recentlyHurt || recentAttack;
			if (_musicQueue.CanResumeOrdinaryOutro && !_regionQuiet.Active && playing.IsRegion && !_musicProperties.ForceFadeOnDifferentBiome &&
				(immediateCombat || _regionMusicEnergy > .5f)) {
				_musicQueue.ResumeOrdinaryMusic();
				_wetOutro = false;
			}
			return;
		}
		if (playing.IsRegion && _regionMusicEnergy > .1f)
			_musicReadyAt = Stopwatch.GetTimestamp();
		bool mayFadeDuringCombat = _musicProperties.FadeOnDifferentBiome;
		bool quiet = !nearbyCombat && !MusicRecent(frame, _flyingPursuit, 60);
		if (!_musicBarsReady || Stopwatch.GetElapsedTime(_musicReadyAt).TotalSeconds <= 1.5 ||
			_musicProperties.NoFadeOnSameBiome && !changedBiome || MusicRecent(frame, _lastOrdinaryOutro, 61) ||
			!quiet && !mayFadeDuringCombat)
			return;
		StartOrdinaryMusicOutro(playing, frame);
	}

	private void StartOrdinaryMusicOutro(NativeMusicRequest playing, uint frame)
	{
		bool fast = _musicProperties.EndFast && !_musicProperties.ForceFadeOnDifferentBiome && !RegionMusicBlocked;
		if (_musicQueue.BeginOrdinaryOutro(fast)) {
			_lastOrdinaryOutro = frame;
			MusicOrdinaryOutroObserved?.Invoke(playing.Id, fast);
		}
	}

	private static bool MusicRecent(uint frame, uint? last, uint interval) =>
		last is uint at && unchecked(frame - at) < interval;

	private void UpdateMusicReverb()
	{
		if (!_reverbUsed || _worker?.Ready != true)
			return;
		bool enabled = IsMusicEnabled;
		var output = new ReverbOutput(enabled && _wetOutro ? 1f : 0f,
			enabled ? Main.musicVolume * NativeHostMusicMixer.NativeMixWeight : 0f);
		if (_submittedReverb == output ||
			!_worker.TrySend("MUSIC_REVERB", FormattableString.Invariant($"{output.Intensity:R}\t{output.Gain:R}"), out uint request))
			return;
		_submittedReverb = output;
		_reverbRequests.Add(request, output);
	}

	private bool CompleteMusicOutro(NativeAudioProcess.Reply reply)
	{
		if (reply.MusicMeta is { } properties) {
			if (_musicQueue.Active?.Id == reply.Request) {
				_musicProperties = properties;
				if (properties.FadeMultiplier is float speed)
					_musicAuthoredFade = speed;
				// The original owner carries this gain into the next score if it omits the property.
				if (properties.EnergyDownMultiplier is float energySpeed)
					_musicAuthoredEnergyDown = energySpeed;
			}
			return true;
		}
		if (reply.MusicBarsReady != 0) {
			if (_musicQueue.Active?.Id == reply.MusicBarsReady)
				_musicBarsReady = true;
			return true;
		}
		if (reply.MusicEndFast != 0) {
			if (_musicQueue.ReceiveFastMarker(reply.MusicEndFast)) {
				_reverbUsed = _wetOutro = true;
				MusicOutroMarkerObserved?.Invoke(reply.MusicEndFast, reply.MusicMarkerMs);
			}
			return true;
		}
		if (!_reverbRequests.Remove(reply.Request, out ReverbOutput applied))
			return false;
		if (reply.MusicReverbApplied)
			MusicReverbObserved?.Invoke(applied.Intensity, applied.Gain);
		else if (reply.Error != null) {
			if (_submittedReverb == applied)
				_submittedReverb = null;
			if (!_warned) {
				Mod.Logger.Warn(reply.Error);
				_warned = true;
			}
		}
		return true;
	}

	private void ResetMusicOutroWorker()
	{
		_reverbRequests.Clear();
		_submittedReverb = null;
		_reverbUsed = _wetOutro = false;
		_musicAuthoredFade = 1f;
		_musicAuthoredEnergyDown = 1f;
	}
}
