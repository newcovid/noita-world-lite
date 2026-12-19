using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Lua;

/// <summary>Runs the selected visual initializer and stages its bindings until all phases succeed.</summary>
internal sealed class LuaPostFxInit(LuaPostFxImages images) : ILuaPostFxHost
{
	private const int ScriptBytes = 128 * 1024, TotalScriptBytes = 1024 * 1024, MaxIncludes = 64;
	private readonly Dictionary<LuaPostFxValue, Vector4> _values = new();
	private readonly Dictionary<LuaPostFxSampler, TextureBinding> _textures = new();

	private readonly record struct TextureBinding(string File, int Filter, int Wrap, bool Update);
	public LuaPostFxImages LuaImages { get; } = images;

	internal static LuaPostFxInit Load(NoitaVfs files, string path)
	{
		if (!LuaPostFxImages.VirtualPath(path, ".lua"))
			throw new InvalidDataException("Expected a virtual Lua path under data/ or mods/.");
		bool mod = path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase);
		int separator = mod ? path.IndexOf('/', "mods/".Length) : -1;
		string owner = mod ? path["mods/".Length..(separator >= 0 ? separator : path.Length)] : "";
		string modFolder = separator >= 0 ? path[..(separator + 1)] : "";
		var result = new LuaPostFxInit(new LuaPostFxImages(files, owner));
		var script = new Script(CoreModules.GlobalConsts | CoreModules.Basic | CoreModules.TableIterators |
			CoreModules.Table | CoreModules.String | CoreModules.Math | CoreModules.Bit32 | CoreModules.ErrorHandling);
		LuaPostFxImages.Register(script, () => result.LuaImages, files, allowCreate: true);
		NoitaApi.RegisterPostFx((name, callback) => script.Globals.Set(name, DynValue.NewCallback(callback, name)), () => result);

		int includes = 0, loadedBytes = 0;
		DynValue Compile(string file)
		{
			byte[] bytes = files.ReadBytes(file, Math.Min(ScriptBytes, TotalScriptBytes - loadedBytes), confined: true);
			loadedBytes += bytes.Length;
			int bom = bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
			return script.LoadString(Encoding.UTF8.GetString(bytes, bom, bytes.Length - bom), null, file);
		}
		DynValue Include(ScriptExecutionContext _, CallbackArguments args)
		{
			string file = args.Count > 0 && args[0].Type == DataType.String ? args[0].String : "";
			// The Lua cache uses the original spelling. Only file lookup collapses current-directory segments.
			while (file.Length <= 256 && file.Contains("/./", StringComparison.Ordinal))
				file = file.Replace("/./", "/", StringComparison.Ordinal);
			if (!LuaPostFxImages.VirtualPath(file, ".lua") || !(file.StartsWith("data/", StringComparison.OrdinalIgnoreCase) ||
				(mod && modFolder.Length != 0 && file.StartsWith(modFolder, StringComparison.OrdinalIgnoreCase))))
				return Failure("Invalid PostFX include path.");
			if (++includes > MaxIncludes || loadedBytes >= TotalScriptBytes)
				throw new ScriptRuntimeException("PostFX initialization exceeded its script load budget.");
			try { return Compile(file); }
			catch (SyntaxErrorException error) { return Failure(error.DecoratedMessage ?? error.Message); }
			catch (Exception error) when (LuaPostFxImages.ImageReadError(error)) {
				return Failure("Could not read PostFX include " + file);
			}
		}

		var runner = script.CreateCoroutine(script.LoadString(Bootstrap, null, "postfx initializer")).Coroutine;
		runner.AutoYieldCounter = 1_000_000;
		runner.Resume(DynValue.NewCallback(Include), Compile(path));
		if (runner.State != CoroutineState.Dead)
			throw new InvalidDataException("PostFX image initialization exceeded its instruction budget.");
		return result;
	}

	private static DynValue Failure(string message) => DynValue.NewTuple(DynValue.Nil, DynValue.NewString(message));

	void ILuaPostFxHost.SetLuaPostFxValue(LuaPostFxValue key, Vector4? value)
	{
		if (value is { } v) _values[key] = v;
		else _values.Remove(key);
	}

	void ILuaPostFxHost.SetLuaPostFxTexture(LuaPostFxSampler key, string file, int filter, int wrap, bool update)
	{
		if (LuaPostFxImages.VirtualPath(file, ".png"))
			_textures[key] = new TextureBinding(file, filter, wrap, update);
	}

	internal void ApplyTo(ILuaPostFxHost host)
	{
		foreach (var (key, value) in _values)
			host.SetLuaPostFxValue(key, value);
		foreach (var (key, binding) in _textures)
			host.SetLuaPostFxTexture(key, binding.File, binding.Filter, binding.Wrap, binding.Update);
	}

	// All includes and callbacks share the same coroutine and its instruction budget.
	private const string Bootstrap = """
		local compile, entry = ...
		local globals, pcall, error, type, ipairs, bit32 = _G, pcall, error, type, ipairs, bit32
		local cache, running = {}, {}
		local depth = 0

		local function include(path, once)
			if once and type(path) == 'string' then
				if cache[path] then return cache[path][1] end
				if running[path] then return nil end
			end
			local chunk, message = compile(path)
			if not chunk then return nil, message end
			if depth >= 24 then error('PostFX include depth exceeded.', 0) end
			depth = depth + 1
			if once then running[path] = true end
			local ok, value = pcall(chunk)
			if once then running[path] = nil end
			depth = depth - 1
			if not ok then error(value, 0) end
			if once then cache[path] = { value } end
			return value
		end

		function dofile(path) return include(path, false) end
		function dofile_once(path) return include(path, true) end

		local function signed(value)
			return value >= 2147483648 and value - 4294967296 or value
		end
		bit = {
			band = function(...) return signed(bit32.band(...)) end,
			bor = function(...) return signed(bit32.bor(...)) end,
			lshift = function(value, count) return signed(bit32.lshift(value, bit32.band(count, 31))) end,
			rshift = function(value, count) return signed(bit32.rshift(value, bit32.band(count, 31))) end,
		}

		entry()
		for _, name in ipairs({ 'OnModPreInit', 'OnModInit', 'OnModPostInit' }) do
			local callback = globals[name]
			if type(callback) == 'function' then callback() end
		end
		""";
}
