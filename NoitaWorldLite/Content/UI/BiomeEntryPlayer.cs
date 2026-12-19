using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.UI;

internal enum EntryBiome
{
	// Saved visit masks use these bit positions. Add new biomes at the end.
	Forest, Underground, Cavern, Snow, Ice, Jungle, Desert, UndergroundDesert, Mushroom, Dungeon, Temple,
	Corruption, Crimson, Hallow, Ocean, Space, Underworld,
}

/// <summary>Local biome transitions and per-character first visits in an ordinary world.</summary>
public sealed class BiomeEntryPlayer : ModPlayer
{
	internal sealed class Notice(uint entered, EntryBiome? biome = null, FungalShiftBanner fungal = default,
		ImportantNotice? important = null, bool standalone = false, bool host = false, BiomeAppearance? modifier = null)
	{
		internal EntryBiome? Biome { get; } = biome;
		internal FungalShiftBanner Fungal { get; } = fungal;
		internal ImportantNotice? Important { get; } = important;
		internal bool Standalone { get; } = standalone;
		internal bool Host { get; } = host;
		internal bool Modifier => modifier.HasValue;
		internal uint Entered { get; } = entered;
		internal uint Deadline { get; set; } = unchecked(entered + FungalBannerLayout.ImportantDuration + (standalone ? 1u : 0u));
		internal int Presentations { get; set; }

		internal bool Enabled(NoitaWorldClientConfig config) => modifier is { } appearance ? config.BiomeEntryBanner && ScenePostEffects.BiomeModifierEnabled(config, appearance) :
			Biome.HasValue ? config.BiomeEntryBanner :
			Host ? config.TerrariaEventBanner : Important.HasValue ? config.ImportantNoticeBanner : config.FungalShiftBanner;
	}

	private const int CheckInterval = 61;
	private const int MaxNotices = 64;
	private const int KnownBiomes = (1 << ((int)EntryBiome.Underworld + 1)) - 1;
	private readonly Dictionary<Guid, int> _visited = new();
	private readonly Dictionary<Guid, int> _modifierVisits = new();
	private readonly Queue<Notice> _notices = new();
	private Guid _world;
	private bool _enabled;
	private EntryBiome? _lastBiome;
	private uint _lastCheck;
	private long? _lastFungal;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void OnEnterWorld()
	{
		_world = Guid.Empty;
		_enabled = false;
		_lastBiome = null;
		_notices.Clear();
		_lastFungal = null;
	}

	public override void PostUpdate()
	{
		if (Player.whoAmI != Main.myPlayer || !EnsureWorld()) return;
		var config = ModContent.GetInstance<NoitaWorldClientConfig>();
		uint now = Main.GameUpdateCount;
		DiscardExpired(now, config);
		if (config.BiomeEntryBanner || _notices.Count > 0)
			TrackFungal(now, config.FungalShiftBanner);
		if (!config.BiomeEntryBanner) {
			_enabled = false;
			_lastBiome = null;
			return;
		}
		if (!_enabled) {
			_enabled = true;
			_lastCheck = now;
			FungalShiftBannerLayer.PreloadDefaultArt();
		}
		if (Player.dead || Player.ghost || Main.netMode == NetmodeID.MultiplayerClient && !NetworkSession.Ready ||
			unchecked(now - _lastCheck) < CheckInterval) return;
		_lastCheck = now;
		EntryBiome biome = CurrentBiome(Player);
		int bit = 1 << (int)biome;
		int history = _visited.GetValueOrDefault(_world);
		if (_notices.Count >= MaxNotices) return;
		bool firstVisit = (history & bit) == 0;
		if (firstVisit || config.RepeatBiomeEntryBanner && _lastBiome != biome) {
			_visited[_world] = history | bit;
			_notices.Enqueue(new(now, biome));
			RuntimeDiagnostics.Observer?.Event("biome_entry_seen", new { biome = biome.ToString(), tick = now, world = _world });
		}
		_lastBiome = biome;
		if (_notices.Count < MaxNotices)
			TrackModifier(now, biome);
		if (firstVisit)
			NativeAudioSystem.TryPlay("data/audio/Desktop/event_cues.bank", "event_cues/new_biome/create", 0, 0, null);
	}

	private void TrackModifier(uint now, EntryBiome biome)
	{
		if (!ModContent.GetInstance<ScenePostEffects>().TryBiomeModifier(Player, out int bit, out var appearance) || appearance.Banner is not { } banner)
			return;
		int history = _modifierVisits.GetValueOrDefault(_world);
		if ((history & bit) != 0) return;
		_modifierVisits[_world] = history | bit;
		_notices.Enqueue(new(now, important: banner, modifier: appearance));
		FungalShiftBannerLayer.PreloadImportant(banner);
		RuntimeDiagnostics.Observer?.Event("biome_modifier_seen", new { biome = biome.ToString(), bit, tick = now,
			banner.Title, banner.Decoration, world = _world });
	}

	private bool EnsureWorld()
	{
		Guid world = Main.netMode switch {
			NetmodeID.SinglePlayer => Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty,
			NetmodeID.MultiplayerClient when NetworkSession.Client != null => NetworkSession.Identity.Key.MainWorld,
			_ => Guid.Empty,
		};
		if (world != _world) {
			_world = world;
			_enabled = false;
			_lastBiome = null;
			_notices.Clear();
			_lastFungal = null;
		}
		return world != Guid.Empty;
	}

	internal void EnqueueImportant(ImportantNotice notice, bool host = false)
	{
		if (!EnsureWorld()) return;
		var config = ModContent.GetInstance<NoitaWorldClientConfig>();
		uint now = Main.GameUpdateCount;
		DiscardExpired(now, config);
		TrackFungal(now, config.FungalShiftBanner, standalone: _notices.Count == 0 && !config.BiomeEntryBanner);
		if (_notices.Count >= MaxNotices) return;
		_notices.Enqueue(new(now, important: notice, host: host));
		FungalShiftBannerLayer.PreloadImportant(notice);
		RuntimeDiagnostics.Observer?.Event("important_notice_queued", new { tick = now, notice.Title, notice.Description, notice.Decoration, host });
	}

	private void TrackFungal(uint now, bool enabled, bool standalone = false)
	{
		long frame = FungalShiftRuntime.BannerFrame;
		if (_lastFungal == frame) return;
		long age = FungalShiftRuntime.BannerAge;
		if (age < 0) return;
		_lastFungal = frame;
		if (!enabled || _notices.Count >= MaxNotices || age >= FungalBannerLayout.ImportantDuration + (standalone ? 1 : 0)) return;
		FungalShiftBanner banner = FungalShiftRuntime.BannerFor(Player);
		if (!string.IsNullOrEmpty(banner.Texture))
			_notices.Enqueue(new(unchecked(now - (uint)age), fungal: banner, standalone: standalone));
	}

	internal bool StandaloneFungal => _lastFungal != FungalShiftRuntime.BannerFrame;

	internal Notice First(uint now, NoitaWorldClientConfig config)
	{
		if (!EnsureWorld()) return null;
		DiscardExpired(now, config);
		if ((config.BiomeEntryBanner || _notices.Count > 0) && Main.netMode == NetmodeID.MultiplayerClient)
			TrackFungal(now, config.FungalShiftBanner);
		return _notices.TryPeek(out var notice) ? notice : null;
	}

	private void DiscardExpired(uint now, NoitaWorldClientConfig config)
	{
		while (_notices.TryPeek(out var notice) &&
			(unchecked((int)(notice.Deadline - now)) <= 0 || !notice.Enabled(config)))
			AdvanceQueue();
	}

	private void AdvanceQueue()
	{
		_notices.Dequeue();
		// The native log update extends the next head, preserving the time it already spent queued.
		if (_notices.TryPeek(out var next))
			next.Deadline = unchecked(next.Deadline + FungalBannerLayout.ImportantDuration);
	}

	private static EntryBiome CurrentBiome(Player player) => player switch {
		{ ZoneDungeon: true } => EntryBiome.Dungeon,
		{ ZoneLihzhardTemple: true } => EntryBiome.Temple,
		{ ZoneUnderworldHeight: true } => EntryBiome.Underworld,
		{ ZoneSkyHeight: true } => EntryBiome.Space,
		{ ZoneSnow: true, ZoneOverworldHeight: true } => EntryBiome.Snow,
		{ ZoneSnow: true } => EntryBiome.Ice,
		{ ZoneGlowshroom: true } => EntryBiome.Mushroom,
		{ ZoneJungle: true } => EntryBiome.Jungle,
		{ ZoneUndergroundDesert: true } => EntryBiome.UndergroundDesert,
		{ ZoneCorrupt: true } => EntryBiome.Corruption,
		{ ZoneCrimson: true } => EntryBiome.Crimson,
		{ ZoneHallow: true } => EntryBiome.Hallow,
		{ ZoneBeach: true } => EntryBiome.Ocean,
		{ ZoneDesert: true } => EntryBiome.Desert,
		{ ZoneRockLayerHeight: true } => EntryBiome.Cavern,
		{ ZoneDirtLayerHeight: true } => EntryBiome.Underground,
		_ => EntryBiome.Forest,
	};

	public override void SaveData(TagCompound tag)
	{
		if (_visited.Count > 0 || _modifierVisits.Count > 0)
			tag["worlds"] = _visited.Keys.Union(_modifierVisits.Keys).Select(world => new TagCompound {
				["id"] = world.ToString("N"),
				["visited"] = _visited.GetValueOrDefault(world),
				["modifiers"] = _modifierVisits.GetValueOrDefault(world),
			}).ToList();
	}

	public override void LoadData(TagCompound tag)
	{
		_visited.Clear();
		_modifierVisits.Clear();
		foreach (var entry in tag.GetList<TagCompound>("worlds")) {
			if (!Guid.TryParseExact(entry.GetString("id"), "N", out var world) || world == Guid.Empty) continue;
			if ((entry.GetInt("visited") & KnownBiomes) is var visited and not 0)
				_visited[world] = _visited.GetValueOrDefault(world) | visited;
			if ((entry.GetInt("modifiers") & BiomeAtmosphereProfile.KnownMask) is var modifiers and not 0)
				_modifierVisits[world] = _modifierVisits.GetValueOrDefault(world) | modifiers;
		}
	}
}
