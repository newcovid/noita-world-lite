using System;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.UI;

/// <summary>Add pronunciation aliases to Lite items in the optional Recipe Browser pinyin catalogue.</summary>
public sealed class RecipeBrowserPinyinAliases : ModSystem
{
	private const string Plugin = "RecipeBrowserPinyin";
	private const string PluginType = Plugin + "." + Plugin;
	private static readonly Version SupportedVersion = new(1, 3, 0);
	private ILHook _itemSearch;

	public override void PostSetupContent()
	{
		if (Main.dedServ || !ModLoader.TryGetMod(Plugin, out Mod pinyin) || pinyin.Version != SupportedVersion)
			return;

		try {
			var filter = pinyin.Code.GetType(PluginType)?.GetMethod("DetourItemFilters", BindingFlags.NonPublic | BindingFlags.Static);
			if (filter == null) {
				ReportUnavailable();
				return;
			}
			_itemSearch = new ILHook(filter, AddItemAliases);
		}
		catch (Exception error) {
			Mod.Logger.Warn("Could not attach Lite pinyin item aliases.", error);
		}
	}

	public override void Unload()
	{
		_itemSearch?.Dispose();
		_itemSearch = null;
	}

	private void AddItemAliases(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.Before,
			op => op.MatchLdfld<Item>(nameof(Item.type)),
			op => op.MatchCall(typeof(Lang), nameof(Lang.GetItemNameValue)),
			op => op.MatchLdarg(1),
			op => op.Operand is FieldReference { Name: "itemNameFilter", DeclaringType.FullName: "RecipeBrowser.ItemCatalogueUI" } &&
				op.OpCode == OpCodes.Ldfld,
			op => op.Operand is FieldReference { Name: "currentString", DeclaringType.FullName: "RecipeBrowser.NewUITextBox", FieldType.MetadataType: MetadataType.String } &&
				op.OpCode == OpCodes.Ldfld,
			op => op.Operand is MethodReference { FullName: "System.Boolean " + PluginType + "::Matches(System.Int32,System.String,System.String)" } &&
				op.OpCode == OpCodes.Call)) {
			ReportUnavailable();
			return;
		}

		// Keep the plugin's name and query path, but remember the actual item while it is still on the stack.
		Instruction match = il.Instrs[cursor.Index + 5];
		var item = new VariableDefinition(il.Method.Module.ImportReference(typeof(Item)));
		var query = new VariableDefinition(il.Method.Module.TypeSystem.String);
		il.Body.Variables.Add(item);
		il.Body.Variables.Add(query);
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Stloc, item);
		cursor.Goto(match);
		cursor.Emit(OpCodes.Dup);
		cursor.Emit(OpCodes.Stloc, query);
		cursor.Goto(match, MoveType.After);
		cursor.Emit(OpCodes.Ldloc, item);
		cursor.Emit(OpCodes.Ldloc, query);
		cursor.EmitDelegate<Func<bool, Item, string, bool>>(MatchesWithAlias);
	}

	private static bool MatchesWithAlias(bool originalMatch, Item item, string query) =>
		originalMatch || LitePinyinNames.Matches(item, query);

	private void ReportUnavailable() => Mod.Logger.Warn("Recipe Browser pinyin catalogue changed. Lite item aliases are unavailable.");
}
