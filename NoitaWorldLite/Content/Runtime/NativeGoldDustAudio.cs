using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

internal static class NativeGoldDustAudio
{
	internal const string LoopTag = "sound_pick_gold_sand";
	internal const string EventPath = "event:/player/pick_gold_sand";
	private const int MinimumCells = 10;
	private const int AccumulationFrames = 20;

	private sealed class Collector(Player player, object life, NetworkPeer peer)
	{
		internal readonly Player Player = player;
		internal readonly object Life = life;
		internal readonly NetworkPeer Peer = peer;
		internal int Credited;
		internal long LastCredit;
		internal AudioLoopComponent Loop;
	}

	private static readonly Dictionary<int, Collector> Collectors = new();
	private static readonly List<int> Retired = new();
	private static long _advancedAt = long.MinValue;

	internal static void Credit(TWorld world, Player player, int cells)
	{
		if (cells <= 0) return;
		int slot = player.whoAmI;
		if (!Collectors.TryGetValue(slot, out Collector collector) || !Owns(collector, player)) {
			if (collector != null) RemoveLoop(collector);
			NetworkPeer peer = Main.netMode == NetmodeID.Server ? NetworkSession.Peers.GetValueOrDefault(slot) : null;
			Collectors[slot] = collector = new(player, player.GetModPlayer<MatterContactPlayer>().Life, peer);
		}
		collector.LastCredit = world.Frame;
		collector.Credited += Math.Min(cells, MinimumCells - collector.Credited);
		if (collector.Credited == MinimumCells) {
			collector.Loop ??= Attach(world, player);
			collector.Loop?.Drive(1f, null);
		}
	}

	internal static void Advance(TWorld world)
	{
		long frame = world.Frame;
		if (_advancedAt == frame) return;
		_advancedAt = frame;
		foreach (var (slot, collector) in Collectors) {
			if (Owns(collector, Main.player[slot])) {
				long idle = frame - collector.LastCredit;
				if (idle == 0) continue;
				// Player proxy components are stepped here, in the same world update as the settlement.
				collector.Loop?.Update();
				if (idle > AccumulationFrames)
					collector.Credited = 0;
				if (collector.Credited > 0 || collector.Loop is { Active: true })
					continue;
			}
			RemoveLoop(collector);
			Retired.Add(slot);
		}
		foreach (int slot in Retired) Collectors.Remove(slot);
		Retired.Clear();
	}

	private static bool Owns(Collector collector, Player player) =>
		ReferenceEquals(collector.Player, player) && player is { active: true, dead: false, ghost: false } &&
		ReferenceEquals(collector.Life, player.GetModPlayer<MatterContactPlayer>().Life) &&
		(Main.netMode != NetmodeID.Server || collector.Peer is { } owner &&
			ReferenceEquals(owner, NetworkSession.Peers.GetValueOrDefault(player.whoAmI)));

	private static AudioLoopComponent Attach(TWorld world, Player player)
	{
		var definition = world.Factory?.Xml.Load("data/entities/player_base.xml")?.Components.FirstOrDefault(component =>
			component.Type == "AudioLoopComponent" &&
			(component.Attr("_tags") ?? "").Split(',', StringSplitOptions.TrimEntries).Contains(LoopTag));
		if (definition == null || world.Factory.CreateComponent(definition) is not AudioLoopComponent component ||
			component.F("volume_autofade_speed") is not (> 0 and <= 1))
			return null;
		world.AddComponent(world.PlayerEntity(player), component);
		world.OnComponentAddedLive(component);
		return component;
	}

	private static void RemoveLoop(Collector collector)
	{
		if (collector.Loop is { World: { } world } component)
			world.RemoveComponent(component);
	}

	internal static void Clear()
	{
		foreach (Collector collector in Collectors.Values) RemoveLoop(collector);
		Collectors.Clear();
		Retired.Clear();
		_advancedAt = long.MinValue;
	}
}
