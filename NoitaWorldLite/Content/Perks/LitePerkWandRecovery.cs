using System;
using System.Collections.Generic;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed class LitePerkWandRecovery : ModPlayer
{
	internal const string KillManaEffect = "data/entities/misc/perks/mana_from_kills_effect.xml";
	private static readonly int[] OrderedHealing = [30, 15, 9, 6, 4, 3, 2];
	private static readonly int[] ShuffleHealing = [48, 24, 12, 8, 6, 4, 2];
	private readonly Dictionary<Guid, int> _tested = new();
	private uint? _manaUntil;
	private uint _nextManaMark;
	private NoitaEntity _manaEffect;

	public override void SaveData(TagCompound tag)
	{
		var rows = new List<TagCompound>();
		foreach (var (wand, count) in _tested)
			rows.Add(new() { ["wand"] = wand.ToString("N"), ["count"] = count });
		tag["testedWands"] = rows;
	}

	public override void LoadData(TagCompound tag)
	{
		_tested.Clear();
		foreach (TagCompound row in tag.GetList<TagCompound>("testedWands"))
			if (Guid.TryParse(row.GetString("wand"), out Guid wand) && wand != Guid.Empty)
				_tested[wand] = Math.Clamp(row.GetInt("count"), 0, 7);
	}

	internal void ObserveCast(NoitaWand wand)
	{
		if (!Authority.Write() || wand.Edited || wand.NetworkId == Guid.Empty)
			return;
		int count;
		if (Main.netMode == NetmodeID.Server) {
			Guid character = NetworkPerkActions.CharacterId(Player);
			if (character == Guid.Empty)
				return;
			count = PerkWandHistory.Mark(character, wand.NetworkId);
		}
		else {
			count = _tested.GetValueOrDefault(wand.NetworkId);
			if (count < OrderedHealing.Length)
				_tested[wand.NetworkId] = count + 1;
		}
		if (count >= OrderedHealing.Length || !Player.GetModPlayer<LitePerkPlayer>().Has("WAND_EXPERIMENTER"))
			return;
		LitePerkVitality.HealWithNativeEffect(Player, (wand.State.Stats.Shuffle ? ShuffleHealing : OrderedHealing)[count]);
	}

	public override void PostUpdate()
	{
		if (!Authority.Write() || !Player.active || Player.dead || Player.ghost || TWorld.Instance is not { } world ||
			!Player.GetModPlayer<LitePerkPlayer>().Has("MANA_FROM_KILLS") || Main.GameUpdateCount < _nextManaMark) return;
		_nextManaMark = Main.GameUpdateCount + 20;
		LiteMovementKills.MarkForMana(world, Player);
	}

	internal void RecoverFromMarkedKill()
	{
		if (!Player.GetModPlayer<LitePerkPlayer>().Has("MANA_FROM_KILLS") || TWorld.Instance is not { } world) return;
		int next = Player.GetModPlayer<WandPlayer>().LastChargeFrame == NoitaWand.Frame ? 1 : 0;
		_manaUntil = unchecked(Main.GameUpdateCount + (uint)(WandRechargeWindow.KillDuration + next));
		if (_manaEffect is { Alive: true }) world.Unload(_manaEffect);
		var wearer = world.PlayerEntity(Player);
		_manaEffect = world.SpawnRestored(KillManaEffect, wearer.X, wearer.Y, effect => {
			// WandRechargeWindow owns the recovery, independent of the ingestion effect's dose.
			if (effect.First<GameEffectBehaviour>() is { } original) world.RemoveComponent(original);
			var lifetime = new LifetimeBehaviour();
			lifetime.Set("lifetime", WandRechargeWindow.KillDuration);
			world.AddComponent(effect, lifetime);
			wearer.AddChild(effect);
		});
	}
	internal int ManaRecoveryFrames => _manaUntil is { } until
		? Math.Clamp(unchecked((int)(until - Main.GameUpdateCount)), 0, WandRechargeWindow.KillDuration) : 0;

	public override void OnEnterWorld() => (_manaUntil, _nextManaMark, _manaEffect) = (null, 0, null);
	public override void UpdateDead()
	{
		_manaUntil = null;
		if (_manaEffect is { Alive: true } effect && Authority.Write()) effect.World.Unload(effect);
		_manaEffect = null;
	}
}

public sealed class PerkWandHistory : ModSystem
{
	private static readonly Dictionary<(Guid Character, Guid Wand), int> Casts = new();

	internal static int Mark(Guid character, Guid wand)
	{
		int count = Casts.GetValueOrDefault((character, wand));
		if (count < 7)
			Casts[(character, wand)] = count + 1;
		return count;
	}

	public override void OnWorldUnload() => Casts.Clear();

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<PerkWandHistory>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => {
			var rows = new List<TagCompound>(Casts.Count);
			foreach (var ((character, wand), count) in Casts)
				rows.Add(new() { ["character"] = character.ToString("N"), ["wand"] = wand.ToString("N"), ["count"] = count });
			tag["wandTrials"] = rows;
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		Casts.Clear();
		foreach (TagCompound row in tag.GetList<TagCompound>("wandTrials"))
			if (Guid.TryParse(row.GetString("character"), out Guid character) && character != Guid.Empty &&
				Guid.TryParse(row.GetString("wand"), out Guid wand) && wand != Guid.Empty)
				Casts[(character, wand)] = Math.Clamp(row.GetInt("count"), 0, 7);
	}
}
