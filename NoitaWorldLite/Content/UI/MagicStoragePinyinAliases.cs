using System;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.UI;

/// <summary>Add the audited Lite item readings to Magic Storage's optional pinyin search.</summary>
public sealed class MagicStoragePinyinAliases : ModSystem
{
	private const string Plugin = "MagicStoragePinYin144";
	private const string PluginType = Plugin + "." + Plugin;
	private static readonly Version LegacyVersion = new(1, 0);
	private static readonly Version CurrentVersion = new(2, 1, 1);
	private ILHook _itemSearch;

	public override void PostSetupContent()
	{
		if (Main.dedServ || !ModLoader.TryGetMod(Plugin, out Mod pinyin))
			return;
		bool legacy = pinyin.Version == LegacyVersion;
		if (!legacy && pinyin.Version != CurrentVersion)
			return;

		try {
			var filter = pinyin.Code.GetType(PluginType)?.GetMethod(legacy ? "DetourItemFilters" : "DetourFilterBySearchText",
				BindingFlags.NonPublic | BindingFlags.Static);
			if (filter == null) {
				ReportUnavailable();
				return;
			}
			_itemSearch = new ILHook(filter, il => AddItemAliases(il, legacy));
		}
		catch (Exception error) {
			Mod.Logger.Warn("Could not attach Lite pinyin item aliases to Magic Storage.", error);
		}
	}

	public override void Unload()
	{
		_itemSearch?.Dispose();
		_itemSearch = null;
	}

	private void AddItemAliases(ILContext il, bool legacy)
	{
		int itemArgument = legacy ? 0 : 1;
		string matcherType = legacy ? PluginType : Plugin + ".Matching.PinyinNameMatcher";
		bool LoadItem(Instruction op) => op.MatchLdarg(itemArgument);
		static bool LoadName(Instruction op) => op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference {
			FullName: "System.String Terraria.Item::get_Name()" };
		static bool LoadQuery(Instruction op) => op.OpCode == OpCodes.Ldloc_0;
		bool MatchName(Instruction op) => op.OpCode == OpCodes.Call && op.Operand is MethodReference method &&
			method.FullName == $"System.Boolean {matcherType}::Matches(System.String,System.String)";
		static bool ReturnMatch(Instruction op) => op.OpCode == OpCodes.Ret;

		var cursor = new ILCursor(il);
		bool found = legacy
			? cursor.TryGotoNext(MoveType.Before, LoadItem, LoadName, LoadQuery,
				op => op.OpCode == OpCodes.Ldfld && op.Operand is FieldReference {
					Name: "filter", DeclaringType.DeclaringType.FullName: PluginType, FieldType.MetadataType: MetadataType.String },
				MatchName, ReturnMatch)
			: cursor.TryGotoNext(MoveType.Before, LoadItem, LoadName, LoadQuery, MatchName, ReturnMatch);
		if (!found) {
			ReportUnavailable();
			return;
		}

		// Read the final name query after the plugin has handled mod and tooltip filters.
		Instruction match = il.Instrs[cursor.Index + (legacy ? 4 : 3)];
		var query = new VariableDefinition(il.Method.Module.TypeSystem.String);
		il.Body.Variables.Add(query);
		cursor.Goto(match, MoveType.Before);
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Stloc, query);
		cursor.Goto(match, MoveType.After);
		cursor.Emit(legacy ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldloc, query);
		cursor.EmitDelegate<Func<bool, Item, string, bool>>(MatchesWithAlias);
	}

	private static bool MatchesWithAlias(bool originalMatch, Item item, string query) =>
		originalMatch || LitePinyinNames.Matches(item, query, useItemName: true);

	private void ReportUnavailable() => Mod.Logger.Warn("Magic Storage pinyin catalogue changed. Lite item aliases are unavailable.");
}
