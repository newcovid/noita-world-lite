using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Lua;

public sealed partial class EntityScripts
{
	private sealed class TransferBaseline
	{
		private readonly struct TableSnapshot(Table table, Table meta, TablePair[] entries)
		{
			internal readonly Table Table = table;
			internal readonly Table Meta = meta;
			internal readonly TablePair[] Entries = entries;
		}

		private readonly TablePair[] _rawGlobals;
		private readonly List<TableSnapshot> _rawTables;
		private Dictionary<DynValue, DynValue> _globals;
		private (Table Table, Table Meta, Dictionary<DynValue, DynValue> Values)[] _tables;

		[ThreadStatic] private static List<TablePair> _pairBuffer;
		[ThreadStatic] private static HashSet<Table> _visitedTables;

		internal Dictionary<DynValue, DynValue> Globals => EnsureMaterialized();

		internal TransferBaseline(LuaHost host)
		{
			var buf = _pairBuffer ??= new List<TablePair>(384);
			var visited = _visitedTables ??= new HashSet<Table>(16);
			buf.Clear();
			visited.Clear();
			foreach (TablePair pair in host.Script.Globals.Pairs)
				buf.Add(pair);
			_rawGlobals = buf.ToArray();
			_rawTables = new List<TableSnapshot>(12);
			for (int i = 0; i < _rawGlobals.Length; i++)
				Visit(_rawGlobals[i].Value, host.Script.Globals, visited, buf);
			buf.Clear();
			visited.Clear();
		}

		private void Visit(DynValue value, Table rootGlobals, HashSet<Table> visited, List<TablePair> scratch)
		{
			if (value.Type != DataType.Table || value.Table == rootGlobals || !visited.Add(value.Table))
				return;
			Table table = value.Table;
			scratch.Clear();
			foreach (TablePair p in table.Pairs)
				scratch.Add(p);
			TablePair[] copy = scratch.Count == 0 ? Array.Empty<TablePair>() : scratch.ToArray();
			_rawTables.Add(new TableSnapshot(table, table.MetaTable, copy));
			for (int i = 0; i < copy.Length; i++) {
				Visit(copy[i].Key, rootGlobals, visited, scratch);
				Visit(copy[i].Value, rootGlobals, visited, scratch);
			}
			if (table.MetaTable != null && table.MetaTable != rootGlobals)
				VisitTable(table.MetaTable, rootGlobals, visited, scratch);
		}

		private void VisitTable(Table table, Table rootGlobals, HashSet<Table> visited, List<TablePair> scratch)
		{
			if (!visited.Add(table))
				return;
			scratch.Clear();
			foreach (TablePair p in table.Pairs)
				scratch.Add(p);
			TablePair[] copy = scratch.Count == 0 ? Array.Empty<TablePair>() : scratch.ToArray();
			_rawTables.Add(new TableSnapshot(table, table.MetaTable, copy));
			for (int i = 0; i < copy.Length; i++) {
				Visit(copy[i].Key, rootGlobals, visited, scratch);
				Visit(copy[i].Value, rootGlobals, visited, scratch);
			}
			if (table.MetaTable != null && table.MetaTable != rootGlobals)
				VisitTable(table.MetaTable, rootGlobals, visited, scratch);
		}

		private Dictionary<DynValue, DynValue> EnsureMaterialized()
		{
			if (_globals != null)
				return _globals;
			var globals = new Dictionary<DynValue, DynValue>(_rawGlobals.Length);
			for (int i = 0; i < _rawGlobals.Length; i++)
				globals[_rawGlobals[i].Key] = _rawGlobals[i].Value;
			var tables = new (Table Table, Table Meta, Dictionary<DynValue, DynValue> Values)[_rawTables.Count];
			for (int i = 0; i < _rawTables.Count; i++) {
				TableSnapshot snap = _rawTables[i];
				var dict = new Dictionary<DynValue, DynValue>(snap.Entries.Length);
				for (int j = 0; j < snap.Entries.Length; j++)
					dict[snap.Entries[j].Key] = snap.Entries[j].Value;
				tables[i] = (snap.Table, snap.Meta, dict);
			}
			_tables = tables;
			_globals = globals;
			return globals;
		}

		internal void ValidateTables()
		{
			EnsureMaterialized();
			for (int i = 0; i < _tables.Length; i++) {
				var (table, meta, values) = _tables[i];
				if (table.MetaTable != meta)
					throw new InvalidDataException("LuaComponent: modified VM tables require a script adapter");
				int count = 0;
				foreach (TablePair p in table.Pairs) {
					count++;
					if (!values.TryGetValue(p.Key, out var old) || !old.Equals(p.Value))
						throw new InvalidDataException("LuaComponent: modified VM tables require a script adapter");
				}
				if (count != values.Count)
					throw new InvalidDataException("LuaComponent: modified VM tables require a script adapter");
			}
		}
	}
	private readonly ConditionalWeakTable<LuaHost, TransferBaseline> _transferBaselines = new();

	/// <summary>Private scalar globals have unambiguous ownership. Shared mutable VM state, closures and coroutines
	/// need a script-specific adapter; rejecting them preserves the complete source graph.</summary>
	public Dictionary<string, object> CaptureTransfer(LuaScriptComponent c)
	{
		if (c.B("enable_coroutines")) throw new InvalidDataException("LuaComponent: coroutine continuation requires an adapter");
		var result = new Dictionary<string, object>(StringComparer.Ordinal);
		if (_own.TryGetValue(c, out var own)) {
			Capture(own, true);
		}
		else {
			HashSet<string> seenFiles = null;
			string sourceFile = c.S("script_source_file");
			bool skipOneShotSource = c.Progress.Done && !c.B("execute_on_removed");
			if (skipOneShotSource && !string.IsNullOrEmpty(sourceFile)) {
				foreach (var p in c.EnumerateFields()) {
					if (p.Key.StartsWith("script_", StringComparison.Ordinal) && p.Key != "script_source_file" && Equals(p.Value, sourceFile)) {
						skipOneShotSource = false;
						break;
					}
				}
			}
			foreach (var p in c.EnumerateFields()) {
				if (!p.Key.StartsWith("script_", StringComparison.Ordinal) || p.Value is not string file || string.IsNullOrEmpty(file))
					continue;
				if (!(seenFiles ??= new(StringComparer.Ordinal)).Add(file))
					continue;
				// A completed one-shot initializer has no remaining source execution; its effects are already in the graph.
				if (skipOneShotSource && file == sourceFile)
					continue;
				if (_byFile.TryGetValue(SourceKey(file), out var host)) Capture(host, false);
			}
		}
		return result;
		void Capture(LuaHost host, bool privateVm) {
			var baseline = _transferBaselines.GetValue(host, h => new(h));
			baseline.ValidateTables();
			foreach (var key in baseline.Globals.Keys)
				if (host.Script.Globals.Get(key).IsNil()) throw new InvalidDataException("LuaComponent: removed VM global requires an adapter");
			foreach (var pair in host.Script.Globals.Pairs) {
				if (baseline.Globals.TryGetValue(pair.Key, out var original) && original.Equals(pair.Value)) continue;
				if (!privateVm) throw new InvalidDataException("LuaComponent: shared mutable globals require a script adapter");
				if (pair.Key.Type != DataType.String) throw new InvalidDataException("LuaComponent: global key");
				object value = pair.Value.Type switch {
					DataType.Nil or DataType.Void => null, DataType.Boolean => pair.Value.Boolean,
					DataType.Number => pair.Value.Number, DataType.String => pair.Value.String,
					_ => throw new InvalidDataException($"LuaComponent: global {pair.Key.String} ({pair.Value.Type}) requires an adapter"),
				};
				result.Add(pair.Key.String, value);
			}
		}
	}
	public void RestoreTransfer(LuaScriptComponent c, Dictionary<string, object> state)
	{
		if (state.Count == 0) return;
		if (c.S("vm_type") != "ONE_PER_COMPONENT_INSTANCE") throw new InvalidDataException("LuaComponent: private globals on shared VM");
		var host = HostFor(c, c.S("script_source_file"));
		foreach (var (key, value) in state) host.Script.Globals.Set(key, DynValue.FromObject(host.Script, value));
	}
}
