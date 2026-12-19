using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Lua;

/// <summary>
/// Runs LuaComponent scripts. Like Noita (vm_type SHARED_BY_MANY_COMPONENTS, the default), all components running the
/// same script file share one VM, so globals persist between runs but different files never see each other's functions
/// (gun_procedural.lua and gun_procedural_better.lua define the same names). vm_type ONE_PER_COMPONENT_INSTANCE and
/// coroutine-enabled components get their own VM. Compiled chunks are cached per VM.
/// </summary>
public sealed partial class EntityScripts
{
	private readonly NoitaVfs _vfs;
	private readonly Func<EntityWorld> _world;
	private readonly EntityWorld _predictionWorld;
	private readonly Dictionary<string, LuaHost> _byFile = new(StringComparer.Ordinal);
	private readonly Dictionary<string, long> _lastUse = new(StringComparer.Ordinal);
	private long _useCounter;
	private LuaHost _swirlHost;
	private bool _swirlWarmed;
	private readonly Dictionary<LuaHost, ProjectionSpellScripts.FastStep> _fastProjections = new();
	internal uint FastBindingsEpoch { get; private set; } = 1;

	/// <summary>Shared per-file VMs beyond this limit are evicted least-recently-used and recreated on demand.</summary>
	public const int MaxSharedVms = 256;
	// Component identity owns a private VM; a phase snapshot may still use a removed component this frame.
	// Neither this registry nor the compiled-chunk cache should keep that component/VM alive afterwards.
	private readonly ConditionalWeakTable<LuaHost, Dictionary<string, DynValue>> _chunks = new();
	private readonly ConditionalWeakTable<NoitaComponent, LuaHost> _own = new();

	/// <summary>Script errors by "file: message", counted (each distinct one is logged once).</summary>
	public Dictionary<string, int> Errors { get; } = new();

	public int Executions => Volatile.Read(ref _executions);
	private int _executions;
	private readonly object _resolveLock = new();
	private readonly object _errorLock = new();
	internal Action<NoitaComponent,string,string> ObserveExecution { get; set; }
	private sealed class CallStamp { internal long Value; }
	private readonly ConditionalWeakTable<NoitaComponent,CallStamp> _sampledCalls = new();
	private readonly Dictionary<string,long> _sampledFiles = new(StringComparer.Ordinal);
	private long _observedCall;
	private bool _hasSampledCalls;
	internal long SampleCalls(NoitaComponent c)
	{
		_hasSampledCalls = true;
		var own = _sampledCalls.GetOrCreateValue(c);
		long latest = own.Value;
		if (c.S("vm_type") == "ONE_PER_COMPONENT_INSTANCE" || c.B("enable_coroutines")) return latest;
		foreach (var pair in c.EnumerateFields()) {
			if (!pair.Key.StartsWith("script_",StringComparison.Ordinal) || pair.Value is not string file || file.Length == 0) continue;
			var key = SourceKey(file);
			if (_sampledFiles.TryGetValue(key,out long change)) latest = Math.Max(latest,change);
			else _sampledFiles.Add(key,0);
		}
		return latest;
	}
	public Func<NoitaEntity, IDisposable> EnterHostScope { get; init; }
	internal Action<string, LuaHost> ConfigureHost { get; init; }

	/// <summary>Lua VMs alive: one per script file plus private ones (memory diagnostics).</summary>
	public int VmCount => _byFile.Count + _own.Count();

	/// <summary>Scripts that run scripts (EntityLoad → execute_on_added → ...) nest; past this depth we refuse instead of overflowing the stack.</summary>
	public const int MaxDepth = 48;
	[ThreadStatic] private static int t_depth;

	public EntityScripts(NoitaVfs vfs, Func<EntityWorld> world)
	{
		_vfs = vfs;
		_world = world;
	}

	internal EntityScripts(NoitaVfs vfs, EntityWorld predictionWorld) : this(vfs, () => predictionWorld)
	{
		if (predictionWorld is not { IsPrivateCast: true }) throw new ArgumentException("expected a private cast world", nameof(predictionWorld));
		_predictionWorld = predictionWorld;
	}

	private LuaHost NewHost(string file, bool coroutines)
	{
		var h = new LuaHost(_vfs, false, _predictionWorld) { SourceTransform = (path, source) => _world()?.AdaptLuaSource(path, source) ?? source };
		NoitaApi.Register(h, _world);
		ConfigureHost?.Invoke(file, h);
		if (file.StartsWith("data/scripts/gun/procedural/wand_", StringComparison.Ordinal)) WandSpriteScript.Bind(h);
		if (coroutines) {
			h.DoString("""
				local resume = coroutine.resume
				function coroutine.resume(co, ...)
					local result = table.pack(resume(co, ...))
					if not result[1] then error(result[2]) end
					return table.unpack(result, 1, result.n)
				end
				""", "coroutine_errors");
			h.DoFile("data/scripts/lib/coroutines.lua");
		}
		h.Phase = LuaPhase.Gameplay;
		_transferBaselines.Add(h, new TransferBaseline(h));
		return h;
	}

	public LuaHost HostFor(NoitaComponent c, string file)
	{
		lock (_resolveLock) {
			var host = ResolveHost(c, file);
			// Callers receiving a VM can replace any of its engine functions or Lua globals.
			if (host == _swirlHost) _swirlHost = null;
			if (_fastProjections.Remove(host)) FastBindingsEpoch++;
			return host;
		}
	}

	private LuaHost ResolveHost(NoitaComponent c, string file)
	{
		lock (_resolveLock) {
			string key = SourceKey(file);
			bool own = c.S("vm_type") == "ONE_PER_COMPONENT_INSTANCE" || c.B("enable_coroutines");
			if (!own) {
				if (!_byFile.TryGetValue(key, out LuaHost shared)) {
					if (_byFile.Count >= MaxSharedVms)
						EvictOldest();
					_byFile[key] = shared = NewHost(file, false);
					if (file == SwirlMovement.File) {
						_swirlHost = shared;
						_swirlWarmed = false;
					}
					else if (ProjectionSpellScripts.TryBind(shared, file, _predictionWorld != null, out var fastStep)) {
						_fastProjections[shared] = fastStep;
					}
				}
				_lastUse[key] = ++_useCounter;
				return shared;
			}
			if (!_own.TryGetValue(c, out LuaHost h))
				_own.Add(c, h = NewHost(file, c.B("enable_coroutines")));
			return h;
		}
	}

	private void EvictOldest()
	{
		string oldest = null;
		long best = long.MaxValue;
		foreach (var (f, t) in _lastUse)
			if (t < best) {
				best = t;
				oldest = f;
			}
		if (oldest == null)
			return;
		if (_byFile.Remove(oldest, out LuaHost h)) {
			_chunks.Remove(h);
			if (h == _swirlHost) _swirlHost = null;
			if (_fastProjections.Remove(h)) FastBindingsEpoch++;
		}
		_lastUse.Remove(oldest);
	}

	/// <summary>Drops a component's private VM (call when the component/entity dies).</summary>
	public void Release(NoitaComponent c)
	{
		if (_own.TryGetValue(c, out LuaHost h)) {
			_own.Remove(c);
			_chunks.Remove(h);
		}
	}

	private DynValue Chunk(LuaHost host, string file)
	{
		string key = SourceKey(file);
		if (!_chunks.TryGetValue(host, out var cache))
			_chunks.Add(host, cache = new Dictionary<string, DynValue>(StringComparer.Ordinal));
		if (!cache.TryGetValue(key, out DynValue fn)) {
			string text = null;
			if (_vfs.ExistsConfined(file))
				text = _vfs.ReadTextConfined(file);
			if (text != null) {
				string source = SampoPickupScript.Adapt(file, host.TransformSource(file, text));
				fn = host.Script.LoadString(source, null, file);
				if (host == _swirlHost && !SwirlMovement.Matches(host, source)) _swirlHost = null;
			}
			else {
				fn = DynValue.Nil;
				if (host == _swirlHost) _swirlHost = null;
			}
			cache[key] = fn;
		}
		return fn;
	}
	private string SourceKey(string file)
	{
		var variant = _world()?.LuaSourceVariant(file);
		return string.IsNullOrEmpty(variant) ? file : file + "\0" + variant;
	}

	internal bool TryResolveFastProjection(NoitaComponent c, string file, out ProjectionSpellScripts.FastStep step, out uint epoch)
	{
		if (string.IsNullOrEmpty(file) || !ProjectionSpellScripts.IsCandidate(file) ||
			c.S("vm_type") == "ONE_PER_COMPONENT_INSTANCE" || c.B("enable_coroutines")) {
			step = null;
			epoch = 0;
			return false;
		}
		lock (_resolveLock) {
			LuaHost host = ResolveHost(c, file);
			if (_fastProjections.TryGetValue(host, out step)) {
				epoch = FastBindingsEpoch;
				return true;
			}
		}
		epoch = 0;
		return false;
	}

	internal bool RunFastProjection(NoitaComponent c, string file, ProjectionSpellScripts.FastStep step)
	{
		if (_predictionWorld == null && ObserveExecution == null && !_hasSampledCalls && _sampledFiles.Count == 0 &&
			c is LuaScriptComponent { IsVerifiedPureTransform: true }) {
			Authority.Lua(LuaPhase.Gameplay, null);
			try {
				if (step(c.World ?? _world(), c)) {
					Interlocked.Increment(ref _executions);
					return true;
				}
			}
			catch (Exception e) when (e is not OutOfMemoryException) {
				lock (_errorLock)
					Record(file, e.GetType().Name + ": " + e.Message);
				return false;
			}
		}
		return Guard(c, file, step, static (scripts, component, path, fast) => {
			if (fast(component.World ?? scripts._world(), component))
				return;
			LuaHost vm = scripts.ResolveHost(component, path);
			DynValue fn = scripts.Chunk(vm, path);
			if (fn.Type == DataType.Function)
				vm.Script.Call(fn);
		});
	}

	internal bool TryRunFastProjectionNoFallback(NoitaComponent c, string file, ProjectionSpellScripts.FastStep step)
	{
		if (step == null || _predictionWorld != null || ObserveExecution != null || _hasSampledCalls || _sampledFiles.Count != 0 ||
			c is not LuaScriptComponent { IsVerifiedPureTransform: true })
			return false;
		Authority.Lua(LuaPhase.Gameplay, null);
		try {
			if (step(c.World ?? _world(), c)) {
				Interlocked.Increment(ref _executions);
				return true;
			}
		}
		catch (Exception e) when (e is not OutOfMemoryException) {
			lock (_errorLock)
				Record(file, e.GetType().Name + ": " + e.Message);
		}
		return false;
	}

	/// <summary>Executes a script file's body (script_source_file) with this component as the "updated" one.</summary>
	public bool Run(NoitaComponent c, string file) => RunSource(c, file, initialize: false);

	// The native pass invokes init in the same Lua context after the initial chunk, before counting the execution.
	internal bool RunWithInit(NoitaComponent c, string file) => RunSource(c, file, initialize: true);

	private bool RunSource(NoitaComponent c, string file, bool initialize)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = ResolveHost(c, file);
		return Guard(c, file, (host, initialize), static (scripts, component, path, run) => {
			var (vm, init) = run;
			if (!init && vm == scripts._swirlHost && scripts._swirlWarmed && SwirlMovement.TryStep(component.World, component.Entity)) return;
			if (!init && scripts._fastProjections.TryGetValue(vm, out var fast) && fast(component.World ?? scripts._world(), component)) return;
			DynValue fn = scripts.Chunk(vm, path);
			if (fn.Type == DataType.Function) {
				vm.Script.Call(fn);
				if (init && vm.Script.Globals.Get("init") is { Type: DataType.Function } callback)
					vm.Script.Call(callback, DynValue.NewNumber(component.Entity.Id));
				// Warm the real VM first, including dofile_once and its global definitions.
				if (vm == scripts._swirlHost) scripts._swirlWarmed = true;
			}
		});
	}

	/// <summary>Zero-argument callback overload avoiding params array allocation.</summary>
	public bool Call(NoitaComponent c, string file, string function)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = HostFor(c, file);
		return Guard(c, file, (host, function), static (scripts, _, path, call) => {
			DynValue fn = scripts.Chunk(call.host, path);
			if (fn.Type == DataType.Function)
				call.host.Script.Call(fn);
			DynValue f = call.host.Script.Globals.Get(call.function);
			if (f.Type == DataType.Function)
				call.host.Script.Call(f);
		}, function);
	}

	public bool Call(NoitaComponent c, string file, string function, int arg0) =>
		Call(c, file, function, DynValue.NewNumber(arg0));

	public bool Call(NoitaComponent c, string file, string function, bool arg0) =>
		Call(c, file, function, DynValue.NewBoolean(arg0));

	public bool Call(NoitaComponent c, string file, string function, DynValue arg0)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = HostFor(c, file);
		return Guard(c, file, (host, function, arg0), static (scripts, _, path, call) => {
			DynValue fn = scripts.Chunk(call.host, path);
			if (fn.Type == DataType.Function)
				call.host.Script.Call(fn);
			DynValue f = call.host.Script.Globals.Get(call.function);
			if (f.Type == DataType.Function)
				call.host.Script.Call(f, call.arg0);
		}, function);
	}

	public bool Call(NoitaComponent c, string file, string function, DynValue arg0, DynValue arg1)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = HostFor(c, file);
		return Guard(c, file, (host, function, arg0, arg1), static (scripts, _, path, call) => {
			DynValue fn = scripts.Chunk(call.host, path);
			if (fn.Type == DataType.Function)
				call.host.Script.Call(fn);
			DynValue f = call.host.Script.Globals.Get(call.function);
			if (f.Type == DataType.Function)
				call.host.Script.Call(f, call.arg0, call.arg1);
		}, function);
	}

	public bool Call(NoitaComponent c, string file, string function, DynValue arg0, DynValue arg1, DynValue arg2, DynValue arg3)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = HostFor(c, file);
		return Guard(c, file, (host, function, arg0, arg1, arg2, arg3), static (scripts, _, path, call) => {
			DynValue fn = scripts.Chunk(call.host, path);
			if (fn.Type == DataType.Function)
				call.host.Script.Call(fn);
			DynValue f = call.host.Script.Globals.Get(call.function);
			if (f.Type == DataType.Function)
				call.host.Script.Call(f, call.arg0, call.arg1, call.arg2, call.arg3);
		}, function);
	}

	public bool Call(NoitaComponent c, string file, string function, DynValue arg0, DynValue arg1, DynValue arg2, DynValue arg3, DynValue arg4)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = HostFor(c, file);
		return Guard(c, file, (host, function, arg0, arg1, arg2, arg3, arg4), static (scripts, _, path, call) => {
			DynValue fn = scripts.Chunk(call.host, path);
			if (fn.Type == DataType.Function)
				call.host.Script.Call(fn);
			DynValue f = call.host.Script.Globals.Get(call.function);
			if (f.Type == DataType.Function)
				call.host.Script.Call(f, call.arg0, call.arg1, call.arg2, call.arg3, call.arg4);
		}, function);
	}

	/// <summary>Loads a callback script then calls one of its global functions (death, damage_received, ...).</summary>
	public bool Call(NoitaComponent c, string file, string function, params object[] args)
	{
		if (string.IsNullOrEmpty(file))
			return false;
		LuaHost host = HostFor(c, file);
		return Guard(c, file, (host, function, args), static (scripts, _, path, call) => {
			DynValue fn = scripts.Chunk(call.host, path);
			if (fn.Type == DataType.Function)
				call.host.Script.Call(fn);
			DynValue f = call.host.Script.Globals.Get(call.function);
			if (f.Type == DataType.Function)
				call.host.Script.Call(f, call.args);
		},function);
	}

	/// <summary>Advances Noita coroutines (wait()) in a coroutine-enabled component's VM.</summary>
	public void TickCoroutines(NoitaComponent c)
	{
		if (!_own.TryGetValue(c, out LuaHost h))
			return;
		Guard(c, "coroutines", h, static (_, _, _, vm) => vm.Call("wake_up_waiting_threads", DynValue.NewNumber(1)),"wake_up_waiting_threads");
	}

	private bool Guard<T>(NoitaComponent c, string file, T state, Action<EntityScripts, NoitaComponent, string, T> invoke,string callback=null)
	{
		if (_predictionWorld != null && c.World != _predictionWorld) throw new InvalidOperationException("component belongs to another cast world");
		_predictionWorld?.ValidateScriptState(c);
		Authority.Lua(LuaPhase.Gameplay, _predictionWorld);
		if (t_depth >= MaxDepth) {
			lock (_errorLock)
				Record(file, $"script nesting deeper than {MaxDepth}, skipped");
			return false;
		}
		EntityWorld w = _world();
		NoitaEntity prevE = w.UpdatedEntity;
		NoitaComponent prevC = w.UpdatedComponent;
		w.UpdatedEntity = c.Entity;
		w.UpdatedComponent = c;
		Interlocked.Increment(ref _executions);
		t_depth++;
		try {
			using var hostScope = EnterHostScope?.Invoke(c.Entity);
			ObserveExecution?.Invoke(c,file,callback);
			invoke(this, c, file, state);
			return true;
		}
		catch (InterpreterException e) {
			if (_predictionWorld != null) throw;
			lock (_errorLock)
				Record(file, e.DecoratedMessage ?? e.Message);
			return false;
		}
		catch (Exception e) when (e is not OutOfMemoryException) {
			if (_predictionWorld != null) throw;
			lock (_errorLock)
				Record(file, e.GetType().Name + ": " + e.Message);
			return false;
		}
		finally {
			if (_hasSampledCalls && _sampledCalls.TryGetValue(c,out var stamp)) stamp.Value = ++_observedCall;
			if (_sampledFiles.Count != 0 && c.S("vm_type") != "ONE_PER_COMPONENT_INSTANCE" && !c.B("enable_coroutines")) {
				string source = SourceKey(file);
				if (_sampledFiles.ContainsKey(source)) _sampledFiles[source] = ++_observedCall;
			}
			t_depth--;
			w.UpdatedEntity = prevE;
			w.UpdatedComponent = prevC;
		}
	}

	private void Record(string file, string message)
	{
		string key = file + ": " + message;
		Errors.TryGetValue(key, out int n);
		Errors[key] = n + 1;
		if (n == 0)
			LuaHost.Log("[lua script error] " + key);
	}
}
