using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Creatures;

public sealed class LiteBossChecklist : ModSystem
{
	private const string Prefix = ModIdentity.LocalizationPrefix + "BossChecklist";
	private readonly HashSet<string> _downed = new(StringComparer.Ordinal);

	internal static string EntryName(string id) => string.Concat(id.Where(char.IsLetterOrDigit));
	internal static bool IsDowned(string id) => ModContent.GetInstance<LiteBossChecklist>()._downed.Contains(id);

	public override void PostSetupContent()
	{
		if (!ModLoader.TryGetMod("BossChecklist", out Mod checklist)) return;
		foreach (var boss in LiteEnemyRegistry.All.Where(enemy => enemy.Entry.Boss)) {
			string id = boss.Entry.Id;
			var entry = new Dictionary<string, object> {
				["displayName"] = boss.DisplayName,
				["spawnInfo"] = (Func<LocalizedText>)(() => SpawnInfo(boss)),
			};
			if (LiteBossSummons.ItemTypeForBoss(id) is > 0 and int summonType) entry["spawnItems"] = summonType;
			if (LiteBossPortrait.Load(boss) is { } portrait)
				entry["customPortrait"] = (Action<SpriteBatch, Rectangle, Color>)portrait.Draw;
			// Boss Checklist's native ordering assigns the last mechanic, Plantera, Golem and Moon Lord
			// values 11, 12, 13 and 18. The Lite table supplies the real availability condition.
			float order = LiteEnemyRegistry.SpawnSource(boss.Entry).EarliestTier switch { 5 => 11.1f, 6 => 12.1f, 7 => 13.1f, _ => 18.1f };
			if (!Equals(checklist.Call("LogBoss", Mod, EntryName(id), order, (Func<bool>)(() => IsDowned(id)), boss.NpcType, entry), "Success"))
				Mod.Logger.Warn($"Boss Checklist rejected the Lite entry {id}.");
		}
	}

	private static LocalizedText SpawnInfo(LiteEnemyRegistry.Enemy boss)
	{
		string Text(string key) => Language.GetTextValue(Prefix + "." + key);
		string List(string kind, IEnumerable<string> values) => string.Join(Text("Separator"), values.Select(value => Text(kind + "." + value)));
		var entry = LiteEnemyRegistry.SpawnSource(boss.Entry);
		return Language.GetText(Prefix + ".SpawnInfo").WithFormatArgs(
			Language.GetTextValue($"{ModIdentity.LocalizationPrefix}Acquisition.Stage{entry.EarliestTier}"),
			List("Biomes", entry.Routes.SelectMany(route => route.Biomes).Distinct()),
			List("Layers", entry.Routes.SelectMany(route => route.Layers).Distinct()),
			List("Events", entry.Routes.SelectMany(route => route.Events).Distinct()),
			List("Water", entry.Routes.Select(route => route.Water).Distinct()));
	}

	internal void Record(string id)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !_downed.Add(id)) return;
		if (Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.WorldData);
	}

	internal Action SetForReview(string id, bool value)
	{
		if (!LiteEnemyRegistry.All.Any(boss => boss.Entry.Boss && boss.Entry.Id == id)) return null;
		bool before = _downed.Contains(id);
		void Set(bool target)
		{
			if (target) _downed.Add(id); else _downed.Remove(id);
			if (Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.WorldData);
		}
		Set(value);
		return () => { if (_downed.Contains(id) == value) Set(before); };
	}

	public override void ClearWorld() => _downed.Clear();
	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<LiteBossChecklist>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => {
			if (_downed.Count > 0) tag["downed"] = _downed.Order(StringComparer.Ordinal).ToList();
		});
	}
	public override void LoadWorldData(TagCompound tag) => _downed.UnionWith(tag.GetList<string>("downed"));

	public override void NetSend(BinaryWriter writer)
	{
		var ids = LiteEnemyRegistry.All.Where(boss => boss.Entry.Boss && _downed.Contains(boss.Entry.Id)).Select(boss => boss.Entry.Id).ToArray();
		writer.Write((byte)ids.Length);
		foreach (string id in ids) writer.Write(id);
	}

	public override void NetReceive(BinaryReader reader)
	{
		int count = reader.ReadByte();
		_downed.Clear();
		for (int i = 0; i < count; i++) _downed.Add(reader.ReadString());
	}
}

public sealed class LiteBossDefeat : GlobalNPC
{
	public override void OnKill(NPC npc)
	{
		if (!TWorld.TryGetNoitaBossDeathReceipt(npc, out var receipt) || receipt.State != NoitaBossDeathState.Completed)
			return;
		var checklist = ModContent.GetInstance<LiteBossChecklist>();
		foreach (string id in receipt.ChecklistIds) checklist.Record(id);
	}
}
