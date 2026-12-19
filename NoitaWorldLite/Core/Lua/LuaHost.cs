using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Loaders;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Lua;

/// <summary>
/// A MoonSharp Lua state that loads Noita scripts from the VFS. Noita engine functions are registered by the caller;
/// any capitalised global that is read but not registered resolves to a recording stub returning nil, so missing
/// engine API surfaces in <see cref="MissingApi"/> instead of crashing a spell.
/// </summary>
public sealed class LuaHost
{
	private const CoreModules SafeSandboxModules =
		CoreModules.GlobalConsts |
		CoreModules.TableIterators |
		CoreModules.Metatables |
		CoreModules.String |
		CoreModules.LoadMethods |
		CoreModules.Table |
		CoreModules.Basic |
		CoreModules.ErrorHandling |
		CoreModules.Math |
		CoreModules.Coroutine |
		CoreModules.Bit32 |
		CoreModules.OS_Time;

	static LuaHost()
	{
		// MoonSharp's OsTimeModule is beforefieldinit and reads DateTime.UtcNow before loading Time0 inside clock(),
		// so the first os.clock() call in a process can see UtcNow < Time0 and return nil unless initialized upfront.
		System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MoonSharp.Interpreter.CoreLib.OsTimeModule).TypeHandle);
	}

	private static readonly ConcurrentDictionary<string, int> Missing = new();

	/// <summary>Unimplemented Noita API functions that scripts called, with call counts (process-wide).</summary>
	public static IReadOnlyDictionary<string, int> MissingApi => Missing;

	internal static void ReportMissingApi(string name)
	{
		if (Missing.AddOrUpdate(name, 1, (_, n) => n + 1) == 1)
			Log($"[lua] unimplemented Noita API called: {name}");
	}

	public static Action<string> Log { get; set; } = Console.WriteLine;

	public Script Script { get; }
	public NoitaVfs Vfs { get; }
	public Func<string, string, string> SourceTransform { get; set; }
	internal string TransformSource(string file, string source) => SourceTransform?.Invoke(file, source) ?? source;
	public LuaPhase Phase { get; set; } = LuaPhase.Data;
	internal EntityWorld PredictionWorld { get; }
	internal bool TrackPurity;
	internal bool ImpureAccess;
	private readonly Dictionary<string, (string source, DynValue factory)> _files;

	public LuaHost(NoitaVfs vfs) : this(vfs, false) { }
	public LuaHost(NoitaVfs vfs, bool cacheFiles) : this(vfs, cacheFiles, null) { }
	internal LuaHost(NoitaVfs vfs, bool cacheFiles, EntityWorld predictionWorld)
	{
		if (predictionWorld is { IsPrivateCast: false }) throw new ArgumentException("expected a private cast world", nameof(predictionWorld));
		PredictionWorld = predictionWorld;
		Vfs = vfs;
		if (cacheFiles) _files = new(StringComparer.Ordinal);
		Script = new Script(SafeSandboxModules);
		Script.Options.ScriptLoader = new VfsScriptLoader(vfs, TransformSource);
		Script.Options.DebugPrint = s => Log("[lua] " + s);

		Authority.Lua(LuaPhase.Data);
		Script.DoString(@"
__loaded_once = {}
function dofile_once(f)
	local r = __loaded_once[f]
	if r == nil then
		r = dofile(f)
		if r == nil then r = true end
		__loaded_once[f] = r
	end
	return r
end
function print_error(s) print('ERROR: ' .. tostring(s)) end
", null, "luahost_prelude");
		// LuaJIT (Noita) visits a table's array part 1..n before its hash part; MoonSharp goes in insertion order.
		// Noita scripts depend on it: gun_procedural's get_gun_probs iterates { name=, total_prob=, {..}, {..} } with pairs
		// and must see the entries before the total_prob number.
		Script.Globals["pairs"] = PairsCallback;

		// Catch-all for unknown engine functions (Noita API names are CamelCase).
		var meta = new Table(Script);
		meta["__index"] = MissingIndexCallback;
		Script.Globals.MetaTable = meta;
		if (cacheFiles) Register("dofile", (ctx, args) => {
			try { return DynValue.NewTailCallReq(FileChunk(args.AsType(0, "dofile", DataType.String).String)); }
			catch (SyntaxErrorException error) { throw new ScriptRuntimeException(error); }
		});
	}

	/// <summary>MoonSharp appends each compilation to its state. A private factory reuses the code but gives
	/// every execution fresh file locals and an independent environment upvalue, as LoadFile does. File text is
	/// read and compared on every request, so a changed loose file is compiled again. Other loader formats retain
	/// the standard path. This is enabled only for generation states; normal loadfile remains unchanged.</summary>
	private DynValue FileChunk(string file)
	{
		if (_files == null) return Script.LoadFile(file);
#pragma warning disable CS0618 // Match the resolver used by this bundled MoonSharp version's LoadFile.
		string resolved = Script.Options.ScriptLoader.ResolveFileName(file, Script.Globals);
#pragma warning restore CS0618
		object content = Script.Options.ScriptLoader.LoadFile(resolved, Script.Globals);
		if (content is byte[] bytes) {
			using var stream = new MemoryStream(bytes); return Script.LoadStream(stream, null, resolved);
		}
		if (content is Stream input) {
			using (input) return Script.LoadStream(input, null, resolved);
		}
		if (content is not string source)
			throw new InvalidCastException(content == null ? "Unexpected null from IScriptLoader.LoadFile"
				: $"Unsupported return type from IScriptLoader.LoadFile : {content.GetType()}");
		if (source.StartsWith("#!")) return Script.LoadString(source, null, resolved);
		if (!_files.TryGetValue(resolved, out var cached) || cached.source != source) {
			DynValue factory;
			try { factory = Script.LoadString("local _ENV = ...; return function(...) " + source + "\nend", null, resolved); }
			catch (SyntaxErrorException) {
				// Preserve the standard diagnostic for malformed source, including first-line column positions.
				return Script.LoadString(source, null, resolved);
			}
			_files[resolved] = cached = (source, factory);
		}
		return Script.Call(cached.factory, DynValue.NewTable(Script.Globals));
	}

	public void Register(string name, Func<ScriptExecutionContext, CallbackArguments, DynValue> fn) =>
		Script.Globals[name] = DynValue.NewCallback(fn, name);

	public void Register(string name, Delegate fn) => Script.Globals[name] = fn;

	public DynValue DoFile(string path) { Authority.Lua(Phase, PredictionWorld); return _files == null ? Script.DoFile(path) : Script.Call(FileChunk(path)); }

	public DynValue DoString(string code, string chunkName = null) { Authority.Lua(Phase, PredictionWorld); return Script.DoString(code, null, chunkName); }

	public DynValue Call(string function, params object[] args)
	{
		Authority.Lua(Phase, PredictionWorld);
		DynValue fn = Script.Globals.Get(function);
		if (fn.Type != DataType.Function)
			throw new InvalidOperationException("Lua function not found: " + function);
		return Script.Call(fn, args);
	}

	internal DynValue Call(string function, DynValue arg0)
	{
		Authority.Lua(Phase, PredictionWorld);
		DynValue fn = Script.Globals.Get(function);
		if (fn.Type != DataType.Function)
			throw new InvalidOperationException("Lua function not found: " + function);
		return Script.Call(fn, arg0);
	}

	private static readonly DynValue JitNextCallback = DynValue.NewCallback(JitNext, "jit_next");
	private static readonly DynValue PairsCallback = DynValue.NewCallback(JitPairs, "pairs");
	private static readonly DynValue MissingIndexCallback = DynValue.NewCallback(ResolveMissingGlobal, "__index");

	private static bool IsArrayIndex(DynValue key, int length, out int index)
	{
		if (key.Type == DataType.Number) {
			double d = key.Number;
			if (d >= 1 && d <= length && d == Math.Floor(d)) {
				index = (int)d;
				return true;
			}
		}
		index = 0;
		return false;
	}

	private static DynValue ReadTableIndex(ScriptExecutionContext ctx, DynValue tableVal, Table table, int index)
	{
		DynValue val = table.Get(index);
		if (!val.IsNil() || table.MetaTable == null)
			return val;
		DynValue metaIndex = table.MetaTable.Get("__index");
		if (metaIndex.IsNil())
			return val;
		if (metaIndex.Type == DataType.Table)
			return ctx.GetScript().Call(JitIndexHelper(ctx.GetScript()), tableVal, DynValue.NewNumber(index));
		return ctx.GetScript().Call(metaIndex, tableVal, DynValue.NewNumber(index));
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Script, DynValue> IndexHelpers = new();
	private static DynValue JitIndexHelper(Script script) =>
		IndexHelpers.GetValue(script, static s => s.LoadString("local t, k = ...; return t[k]"));

	private static DynValue HashNext(Table table, DynValue key, int arrayLen)
	{
		TablePair? pair = table.NextKey(key);
		while (true) {
			if (!pair.HasValue)
				throw new ScriptRuntimeException("invalid key to 'next'");
			TablePair p = pair.Value;
			if (p.Key.IsNil())
				return DynValue.Nil;
			if (!IsArrayIndex(p.Key, arrayLen, out _))
				return DynValue.NewTuple(p.Key, p.Value);
			pair = table.NextKey(p.Key);
		}
	}

	private static DynValue JitNext(ScriptExecutionContext ctx, CallbackArguments args)
	{
		DynValue tableVal = args.AsType(0, "next", DataType.Table);
		Table table = tableVal.Table;
		DynValue key = args.Count > 1 ? args[1] : DynValue.Nil;
		int n = table.Length;
		if (key.IsNil()) {
			if (n > 0)
				return DynValue.NewTuple(DynValue.NewNumber(1), ReadTableIndex(ctx, tableVal, table, 1));
			return HashNext(table, DynValue.Nil, n);
		}
		if (IsArrayIndex(key, n, out int idx)) {
			if (idx < n)
				return DynValue.NewTuple(DynValue.NewNumber(idx + 1), ReadTableIndex(ctx, tableVal, table, idx + 1));
			return HashNext(table, DynValue.Nil, n);
		}
		return HashNext(table, key, n);
	}

	private static DynValue JitPairs(ScriptExecutionContext ctx, CallbackArguments args)
	{
		DynValue v = args[0];
		DynValue meta = ctx.GetMetamethod(v, "__pairs");
		if (meta != null && !meta.IsNil())
			return DynValue.NewTailCallReq(meta, v);
		return DynValue.NewTuple(JitNextCallback, v, DynValue.Nil);
	}

	private static DynValue ResolveMissingGlobal(ScriptExecutionContext ctx, CallbackArguments args)
	{
		string name = args.Count > 1 && args[1].Type == DataType.String ? args[1].String : null;
		if (name is "ModImageMakeEditable" or "GameUnsetPostFxTextureParameter")
			return DynValue.Nil;
		if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
			return DynValue.Nil;
		bool hasLower = false;
		for (int i = 1; i < name.Length; i++) {
			if (char.IsLower(name[i])) {
				hasLower = true;
				break;
			}
		}
		if (!hasLower)
			return DynValue.Nil;
		return DynValue.NewCallback((_, _) => {
			ReportMissingApi(name);
			return DynValue.Nil;
		}, name);
	}

	public static void ResetMissing() => Missing.Clear();

	public static string MissingReport() =>
		string.Join(", ", Missing.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}×{kv.Value}"));

	private sealed class VfsScriptLoader(NoitaVfs vfs, Func<string, string, string> transform) : ScriptLoaderBase
	{
		public override object LoadFile(string file, Table globalContext)
		{
			try {
				return transform(file, vfs.ReadTextConfined(file));
			}
			catch (InvalidDataException error) {
				throw new ScriptRuntimeException(error.Message);
			}
		}

		public override bool ScriptFileExists(string name)
		{
			try {
				return vfs.ExistsConfined(name);
			}
			catch (InvalidDataException) {
				return false;
			}
		}

		public override string ResolveModuleName(string modname, Table globalContext) => modname;
	}
}
