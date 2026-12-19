using System;
using Microsoft.Xna.Framework;
using Terraria;

namespace NoitaWorld.Content.Runtime.Audio;

internal sealed partial class NativeAudioSystem
{
	private bool _encounterInRange, _encounterUnavailable;
	private uint _encounterTicket;
	internal static Action<bool> EncounterObserved;
	internal static bool EncounterMusicActive => NativeMusicPlaying && _current._musicQueue.Active?.IsEncounter == true;

	private void UpdateEncounterMusic(Vector2 cameraNoita)
	{
		var closest = TerrariaEncounterMusic.Sample(Main.LocalPlayer, cameraNoita);
		bool inRange = _encounterInRange ? closest?.CanRemain == true : closest?.CanEnter == true;
		if (_encounterInRange != inRange) {
			_encounterInRange = inRange;
			EncounterObserved?.Invoke(inRange);
			if (!inRange) {
				_encounterTicket = 0;
				_musicQueue.FadeEncounterOut();
				if (_musicStarting is { IsEncounter: true } starting && _musicStartCommand == 0) {
					_musicQueue.CompleteStart(starting.Id, started: false);
					_musicStarting = null;
				}
			}
		}
		if (!inRange || _encounterUnavailable || _encounterTicket != 0 ||
			_musicQueue.Active?.IsEncounter == true || _musicStarting?.IsEncounter == true)
			return;

		_unprobedMusic.Clear();
		_musicQueue.FadeOutAndDequeue(4f);
		_encounterTicket = SubmitMusic(TerrariaEncounterMusic.Score, canBeFaded: false, isEncounter: true);
	}

	private void CompleteEncounterTicket(uint voice)
	{
		if (_encounterTicket == voice)
			_encounterTicket = 0;
	}

	private void ResetEncounterMusic()
	{
		_encounterInRange = _encounterUnavailable = false;
		_encounterTicket = 0;
	}
}
