using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.CoreLib;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Lua;

/// <summary>Loads the stock generator's literal sprite table once per archive. Each Lua VM owns its own tables.</summary>
public static class WandSpriteScript
{
	internal const string File = "data/scripts/gun/procedural/wands.lua";
	private const string LiteralTableHash = "CEF8A30C868C319BEFB8E8E75A157F95132E1640578916575947B522187CE66B";
	private sealed record Template(TablePair[][] Rows, WandSpriteSpec[] Specs);
	private static readonly ConditionalWeakTable<WakArchive, Template> Templates = new();

	internal static void Prepare(NoitaVfs vfs) => Templates.GetValue(vfs.Wak, Read);

	public static IReadOnlyList<WandSpriteSpec> Specs(NoitaVfs vfs) =>
		vfs?.Wak is { } wak && Templates.GetValue(wak, Read).Specs is { Length: > 0 } specs
			? specs : WandSpriteSpec.FallbackList;

	internal static void Bind(LuaHost host)
	{
		if (host.Vfs is not { } vfs || Templates.GetValue(vfs.Wak, Read).Rows is not { } rows) return;
		host.Register("dofile", (context, args) => {
			if (args.Count == 0 || args[0].Type != DataType.String || args[0].String != File || vfs.LooseStamp(File).Length >= 0)
				return LoadModule.dofile(context, args);
			var table = new Table(host.Script);
			for (int i = 0; i < rows.Length; i++) {
				var row = new Table(host.Script);
				foreach (TablePair field in rows[i]) row.Set(field.Key, field.Value);
				table.Set(i + 1, DynValue.NewTable(row));
			}
			host.Script.Globals["wands"] = table;
			return DynValue.Void;
		});
	}

	private static Template Read(WakArchive archive)
	{
		if (!archive.Contains(File)) return new(null, null);
		byte[] text = archive.Read(File);
		// Only this installed Lua chunk is known to contain a single assignment of literal values.
		if (!Convert.ToHexString(SHA256.HashData(text)).Equals(LiteralTableHash, StringComparison.Ordinal)) return new(null, null);
		var script = new Script(CoreModules.None);
		script.DoString(Encoding.UTF8.GetString(text), null, File);
		Table[] tables = script.Globals.Get("wands").Table.Pairs.Select(pair => pair.Value.Table).ToArray();
		TablePair[][] rows = tables.Select(t => t.Pairs.ToArray()).ToArray();
		WandSpriteSpec[] specs = tables.Select(ParseSpec).ToArray();
		return new(rows, specs);
	}

	private static WandSpriteSpec ParseSpec(Table row)
	{
		static float Num(Table t, string key) => t.Get(key) is { Type: DataType.Number } v ? (float)v.Number : 0f;
		static string Str(Table t, string key) => t.Get(key) is { Type: DataType.String } v ? v.String : "";
		return new WandSpriteSpec(
			Name: Str(row, "name"),
			File: Str(row, "file"),
			GripX: Num(row, "grip_x"),
			GripY: Num(row, "grip_y"),
			TipX: Num(row, "tip_x"),
			TipY: Num(row, "tip_y"),
			FireRateWait: Num(row, "fire_rate_wait"),
			ActionsPerRound: Num(row, "actions_per_round"),
			ShuffleDeckWhenEmpty: Num(row, "shuffle_deck_when_empty"),
			DeckCapacity: Num(row, "deck_capacity"),
			SpreadDegrees: Num(row, "spread_degrees"),
			ReloadTime: Num(row, "reload_time"));
	}
}
