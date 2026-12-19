using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Creatures;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent.Events;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Apply the handoff gain after Terraria and tModLoader have picked the host track.</summary>
internal sealed class NativeHostMusicMixer : ModSystem
{
	private const float GainStep = 1f / 20f;
	private const int BossMusicReach = 5000, CultistMusicReach = 1600;
	private const string MinibossTag = "miniboss";
	private delegate void SelectSceneMusic(SceneEffectLoader self, ref int music, ref SceneEffectPriority priority);
	private delegate void ObserveSceneMusic(SelectSceneMusic orig, SceneEffectLoader self,
		ref int music, ref SceneEffectPriority priority);
	private static readonly HashSet<int> ProtectedTails = new();
	private static readonly Dictionary<int, float> LimitedTails = new();
	private Hook _sceneMusic;
	private static bool _insideAudioUpdate;
	private static bool _updatedGain;
	private static bool _eligibleThisUpdate;
	private static bool _observedHostTrack;
	private static int _modMusic = -1;
	private static int _nativeBossFallback = -1;
	private static float _hostGain = 1;
	private static float _newTailLimit = 1;

	internal readonly record struct HostTrackSample(int Track, int MusicBox, bool IsSelected, float Input, float Output,
		bool AllowsNative, float NativeWeight);
	internal static Action<HostTrackSample> HostTrackObserved;

	internal static float NativeMixWeight => CanPlayNativeMusic ? 1f - _hostGain : 0f;

	internal static bool CanPlayNativeMusic => _observedHostTrack && !Main.gameMenu && Main.musicVolume > 0 &&
		Main.audioSystem is LegacyAudioSystem && Main.instance is { IsActive: true } &&
		!(Main.netMode == NetmodeID.SinglePlayer && Main.gamePaused) &&
		(IsExplorationTrack(Main.curMusic) || _nativeBossFallback >= 0 && Main.curMusic == _nativeBossFallback) &&
		!HostClaimedCurrentMusic && NPC.MoonLordCountdown == 0;

	private static bool HostClaimedCurrentMusic => Main.curMusic == _modMusic || Main.musicBox2 >= 0 ||
		Main.SceneMetrics is not { ActiveMusicBox: < 0 };

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		_sceneMusic = new Hook(typeof(SceneEffectLoader).GetMethod(nameof(SceneEffectLoader.UpdateMusic)),
			(ObserveSceneMusic)RememberModMusic);
		On_Main.UpdateAudio += UpdateAudio;
		On_LegacyAudioSystem.UpdateCommonTrack += UpdateCommonTrack;
		On_LegacyAudioSystem.UpdateCommonTrackTowardStopping += UpdateCommonTrackTowardStopping;
	}

	public override void Unload()
	{
		On_LegacyAudioSystem.UpdateCommonTrackTowardStopping -= UpdateCommonTrackTowardStopping;
		On_LegacyAudioSystem.UpdateCommonTrack -= UpdateCommonTrack;
		On_Main.UpdateAudio -= UpdateAudio;
		_sceneMusic.Dispose();
		_sceneMusic = null;
		HostTrackObserved = null;
		Reset();
	}

	public override void OnWorldUnload() => Reset();

	private static void Reset()
	{
		ProtectedTails.Clear();
		LimitedTails.Clear();
		_observedHostTrack = false;
		_modMusic = -1;
		_nativeBossFallback = -1;
		_hostGain = 1;
	}

	private static void UpdateAudio(On_Main.orig_UpdateAudio orig, Main self)
	{
		if (_insideAudioUpdate) {
			orig(self);
			return;
		}
		_insideAudioUpdate = true;
		_updatedGain = false;
		_newTailLimit = 1;
		_modMusic = -1;
		try {
			orig(self);
		}
		finally {
			_insideAudioUpdate = false;
		}
	}

	private static void RememberModMusic(SelectSceneMusic orig, SceneEffectLoader self,
		ref int music, ref SceneEffectPriority priority)
	{
		orig(self, ref music, ref priority);
		// The incoming candidate includes ModNPC music. The returned candidate also accounts for ModSceneEffect.
		if (_insideAudioUpdate && priority > SceneEffectPriority.None)
			_modMusic = music;
	}

	private static void UpdateCommonTrack(On_LegacyAudioSystem.orig_UpdateCommonTrack orig, LegacyAudioSystem self,
		bool active, int track, float volume, ref float fade) =>
		orig(self, active, track, MixGain(self, track, volume, fade), ref fade);

	private static void UpdateCommonTrackTowardStopping(On_LegacyAudioSystem.orig_UpdateCommonTrackTowardStopping orig,
		LegacyAudioSystem self, int track, float volume, ref float fade, bool mainTrackAudible) =>
		orig(self, track, MixGain(self, track, volume, fade), ref fade, mainTrackAudible);

	private static float MixGain(LegacyAudioSystem self, int track, float volume, float fade)
	{
		if (!_insideAudioUpdate || !ReferenceEquals(self, Main.audioSystem))
			return volume;
		if (!_updatedGain)
			UpdateGain();
		bool selected = track == Main.curMusic;
		if (!selected && fade <= 0)
			ProtectedTails.Remove(track);
		bool canDuck = IsMixerTrack(track) && !ProtectedTails.Contains(track);
		float gain = _eligibleThisUpdate && canDuck ? _hostGain : 1;
		if (selected || fade <= 0)
			LimitedTails.Remove(track);
		else if (canDuck) {
			// Keep the old exploration gain while Terraria waits for the incoming track to fade in.
			if (_newTailLimit < 1)
				LimitedTails.TryAdd(track, _newTailLimit);
			if (LimitedTails.TryGetValue(track, out float tailLimit))
				gain = Math.Min(gain, tailLimit);
		}
		float output = volume * gain;
		if (selected || fade > 0)
			HostTrackObserved?.Invoke(new(track, Main.SceneMetrics?.ActiveMusicBox ?? -1, selected, volume, output,
				_eligibleThisUpdate, NativeMixWeight));
		return output;
	}

	private static void UpdateGain()
	{
		// Main.curMusic is assigned after the mod scene, boss and music box decisions.
		_updatedGain = true;
		_observedHostTrack = true;
		int current = Main.curMusic;
		bool genericBoss = IsBossFallbackSlot(current);
		bool claimed = HostClaimedCurrentMusic;
		_nativeBossFallback = genericBoss && !claimed && IsNativeMinibossFallback(current) ? current : -1;
		if (IsMixerTrack(current) && (claimed || genericBoss && current != _nativeBossFallback))
			ProtectedTails.Add(current);
		else
			ProtectedTails.Remove(current);
		_eligibleThisUpdate = CanPlayNativeMusic;
		if (!_eligibleThisUpdate) {
			_newTailLimit = _hostGain;
			_hostGain = 1;
		}
		else if (NativeAudioSystem.NativeMusicPlaying)
			_hostGain = Math.Max(0, _hostGain - GainStep);
		else
			_hostGain = Math.Min(1, _hostGain + GainStep);
	}

	private static bool IsMixerTrack(int track) => IsExplorationTrack(track) || IsBossFallbackSlot(track);

	private static bool IsBossFallbackSlot(int track) => track is MusicID.Boss1 or MusicID.OtherworldlyBoss1;

	private static bool IsNativeMinibossFallback(int track)
	{
		if (Main.gameMenu || Main.bloodMoon || Main.eclipse || Main.pumpkinMoon || Main.snowMoon ||
			Main.slimeRain || Main.invasionType > 0 || DD2Event.Ongoing)
			return false;

		// Main.UpdateAudio chooses the soundtrack before the music-box override.
		bool otherworld = Main.swapMusic != (Main.drunkWorld && !Main.remixWorld);
		if (track != (otherworld ? MusicID.OtherworldlyBoss1 : MusicID.Boss1))
			return false;

		var screen = new Rectangle((int)Main.screenPosition.X, (int)Main.screenPosition.Y, Main.screenWidth, Main.screenHeight);
		bool hasNativeBoss = false;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (!npc.boss && !UsesBossSlotByType(npc.type, otherworld))
				continue;
			// Both stock selectors use a full square around the integer-rounded NPC centre.
			int reach = npc.type == NPCID.CultistDevote && npc.ai[1] == 1f ? CultistMusicReach : BossMusicReach;
			var footprint = new Rectangle((int)(npc.position.X + npc.width / 2) - reach,
				(int)(npc.position.Y + npc.height / 2) - reach, reach * 2, reach * 2);
			if (!screen.Intersects(footprint))
				continue;
			if (!IsAuthoredMiniboss(npc))
				return false;
			hasNativeBoss = true;
		}
		return hasNativeBoss;
	}

	private static bool UsesBossSlotByType(int type, bool otherworld)
	{
		if (type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail)
			return true;
		if (!otherworld)
			return type is NPCID.SkeletronPrime or NPCID.PrimeCannon or NPCID.PrimeSaw or NPCID.PrimeVice or NPCID.PrimeLaser;
		// In the Otherworld selector the remix mechanical-boss branch shares slot 81.
		return type is NPCID.BrainofCthulhu or NPCID.QueenBee ||
			Main.remixWorld && Main.getGoodWorld && (type is NPCID.SkeletronPrime or NPCID.TheDestroyer or NPCID.Retinazer or NPCID.Spazmatism);
	}

	private static bool IsAuthoredMiniboss(NPC npc)
	{
		if (npc.life <= 0 || !npc.boss)
			return false;
		(NpcProxy Proxy, string File) source = npc.ModNPC switch {
			NoitaCreature { PuppetOf: < 0 } creature => (creature.Proxy, creature.File),
			PhysicsCreature creature => (creature.Proxy, creature.File),
			_ => (null, null),
		};
		if (string.IsNullOrEmpty(source.File) ||
			(source.Proxy == null ? Main.netMode != NetmodeID.MultiplayerClient :
				!source.Proxy.Alive || source.Proxy.Dying || !source.Proxy.HasTag(MinibossTag)))
			return false;
		return NoitaRuntime.Factory?.Xml.Load(source.File)?.Tags.Contains(MinibossTag) == true;
	}

	private static bool IsExplorationTrack(int track) => track is
		MusicID.OverworldDay or MusicID.AltOverworldDay or MusicID.Night or MusicID.Underground or MusicID.AltUnderground or
		MusicID.Jungle or MusicID.JungleUnderground or MusicID.JungleNight or MusicID.Corruption or MusicID.TheHallow or
		MusicID.UndergroundCorruption or MusicID.UndergroundHallow or MusicID.Crimson or MusicID.UndergroundCrimson or
		MusicID.Snow or MusicID.Ice or MusicID.Desert or MusicID.UndergroundDesert or MusicID.Ocean or MusicID.OceanNight or
		MusicID.Dungeon or MusicID.Mushrooms or MusicID.Hell or MusicID.Space or MusicID.SpaceDay or
		MusicID.WindyDay or MusicID.Rain or MusicID.Monsoon or MusicID.MorningRain or
		MusicID.OtherworldlyDay or MusicID.OtherworldlyNight or MusicID.OtherworldlyUnderground or MusicID.OtherworldlyJungle or
		MusicID.OtherworldlyCorruption or MusicID.OtherworldlyUGCorrption or MusicID.OtherworldlyHallow or MusicID.OtherworldlyUGHallow or
		MusicID.OtherworldlyCrimson or MusicID.OtherworldlyUGCrimson or MusicID.OtherworldlySnow or MusicID.OtherworldlyIce or
		MusicID.OtherworldlyDesert or MusicID.OtherworldlyOcean or MusicID.OtherworldlyDungeon or MusicID.OtherworldlyMushrooms or
		MusicID.OtherworldlyUnderworld or MusicID.OtherworldlySpace;
}
