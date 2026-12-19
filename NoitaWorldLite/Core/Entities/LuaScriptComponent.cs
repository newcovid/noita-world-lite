using System;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Entities;

/// <summary>Component update priority: lower runs first each frame (roughly Noita's system order).</summary>
public interface IOrdered
{
	int Order { get; }
}

/// <summary>
/// LuaComponent scheduling: script_source_file every execute_every_n_frame frames (-1 = never), execute_on_added,
/// execute_on_removed, execute_times, remove_after_executed, call_init_function, coroutines and the death callback.
/// </summary>
public sealed class LuaScriptComponent() : NoitaComponent("LuaComponent"), IOrdered, IEntityTransferState
{
	public int Order => 10;
	private int _frame;
	private int _times;
	private long _audioCallbackFrame = long.MinValue;
	private int _audioCallbacks;
	private bool _done, _afterProjectile;
	private long _registeredAt = long.MinValue;
	private bool _configCacheDirty = true;
	private bool _hasUnboxedNextExec, _dirtyNextExec;
	private int _nextExecutionTime;
	private bool _hasUnboxedLastFrame, _dirtyLastFrame;
	private int _lastExecutionFrame = -1;
	private bool _hasUnboxedTimesExecuted, _dirtyTimesExecuted;
	private int _timesExecutedField;
	private bool _cachedCoroutines, _cachedRemoveAfter;
	private int _cachedEvery, _cachedLimit;
	private string _cachedFile, _cachedVmType;
	private EntityScripts _cachedScripts;
	private uint _cachedFastEpoch;
	private string _cachedSourceVariant;
	private ProjectionSpellScripts.FastStep _cachedFastStep;
	private bool _usesTerrainScope = true;
	internal object FastScriptCache;

	private static readonly object[] SmallTimes = MakeSmallInts(256);
	[ThreadStatic] private static int _cachedFrameInt = int.MinValue;
	[ThreadStatic] private static object _cachedFrameObj;
	[ThreadStatic] private static int _cachedNextInt = int.MinValue;
	[ThreadStatic] private static object _cachedNextObj;

	private static object[] MakeSmallInts(int count)
	{
		var arr = new object[count];
		for (int i = 0; i < count; i++) arr[i] = i;
		return arr;
	}

	private static object BoxFrame(int value)
	{
		if (_cachedFrameInt == value && _cachedFrameObj != null) return _cachedFrameObj;
		if (_cachedNextInt == value && _cachedNextObj != null) return _cachedNextObj;
		object boxed = value;
		_cachedFrameInt = value;
		_cachedFrameObj = boxed;
		return boxed;
	}

	private static object BoxNextExec(int value)
	{
		if (_cachedNextInt == value && _cachedNextObj != null) return _cachedNextObj;
		if (_cachedFrameInt == value && _cachedFrameObj != null) return _cachedFrameObj;
		object boxed = value;
		_cachedNextInt = value;
		_cachedNextObj = boxed;
		return boxed;
	}

	private static object BoxTimes(int value) =>
		(uint)value < (uint)SmallTimes.Length ? SmallTimes[value] : value;

	protected override void OnBeforeFieldBagRead()
	{
		if (_dirtyNextExec) {
			_dirtyNextExec = false;
			base.Set("mNextExecutionTime", BoxNextExec(_nextExecutionTime));
		}
		if (_dirtyLastFrame) {
			_dirtyLastFrame = false;
			base.Set("mLastExecutionFrame", BoxFrame(_lastExecutionFrame));
		}
		if (_dirtyTimesExecuted) {
			_dirtyTimesExecuted = false;
			base.Set("mTimesExecuted", BoxTimes(_timesExecutedField));
		}
	}

	public override object Get(string field)
	{
		if (!HasDirectFieldBagAccess) {
			switch (field) {
				case "mNextExecutionTime":
					if (_hasUnboxedNextExec) return BoxNextExec(_nextExecutionTime);
					break;
				case "mLastExecutionFrame":
					if (_hasUnboxedLastFrame) return BoxFrame(_lastExecutionFrame);
					break;
				case "mTimesExecuted":
					if (_hasUnboxedTimesExecuted) return BoxTimes(_timesExecutedField);
					break;
			}
		}
		return base.Get(field);
	}

	public override void Set(string field, object value)
	{
		if (!HasDirectFieldBagAccess) {
			switch (field) {
				case "mNextExecutionTime":
					if (value is int nextExec) {
						_nextExecutionTime = nextExec;
						_hasUnboxedNextExec = true;
						_dirtyNextExec = true;
						return;
					}
					_hasUnboxedNextExec = false;
					_dirtyNextExec = false;
					base.Set(field, value);
					return;
				case "mLastExecutionFrame":
					if (value is int lastFrame) {
						_lastExecutionFrame = lastFrame;
						_hasUnboxedLastFrame = true;
						_dirtyLastFrame = true;
						return;
					}
					_hasUnboxedLastFrame = false;
					_dirtyLastFrame = false;
					base.Set(field, value);
					return;
				case "mTimesExecuted":
					if (value is int timesExecuted) {
						_timesExecutedField = timesExecuted;
						_hasUnboxedTimesExecuted = true;
						_dirtyTimesExecuted = true;
						return;
					}
					_hasUnboxedTimesExecuted = false;
					_dirtyTimesExecuted = false;
					base.Set(field, value);
					return;
			}
		}
		base.Set(field, value);
		_configCacheDirty = true;
	}

	private int ReadNextExecutionTime()
	{
		if (_hasUnboxedNextExec && !HasDirectFieldBagAccess)
			return _nextExecutionTime;
		int v = I("mNextExecutionTime");
		if (!HasDirectFieldBagAccess) {
			_nextExecutionTime = v;
			_hasUnboxedNextExec = true;
		}
		return v;
	}

	private void WriteNextExecutionTime(int value)
	{
		if (!HasDirectFieldBagAccess) {
			_nextExecutionTime = value;
			_hasUnboxedNextExec = true;
			_dirtyNextExec = true;
		}
		else {
			base.Set("mNextExecutionTime", BoxNextExec(value));
		}
	}

	private int ReadLastExecutionFrame()
	{
		if (_hasUnboxedLastFrame && !HasDirectFieldBagAccess)
			return _lastExecutionFrame;
		int v = I("mLastExecutionFrame", -1);
		if (!HasDirectFieldBagAccess) {
			_lastExecutionFrame = v;
			_hasUnboxedLastFrame = true;
		}
		return v;
	}

	private void WriteLastExecutionFrame(int value)
	{
		if (!HasDirectFieldBagAccess) {
			_lastExecutionFrame = value;
			_hasUnboxedLastFrame = true;
			_dirtyLastFrame = true;
		}
		else {
			base.Set("mLastExecutionFrame", BoxFrame(value));
		}
	}

	private void WriteTimesExecuted(int value)
	{
		if (!HasDirectFieldBagAccess) {
			_timesExecutedField = value;
			_hasUnboxedTimesExecuted = true;
			_dirtyTimesExecuted = true;
		}
		else {
			base.Set("mTimesExecuted", BoxTimes(value));
		}
	}

	private void EnsureConfigCache()
	{
		if (!_configCacheDirty && !HasDirectFieldBagAccess)
			return;
		_cachedCoroutines = B("enable_coroutines");
		_cachedEvery = I("execute_every_n_frame", 1);
		_cachedLimit = I("execute_times");
		_cachedRemoveAfter = B("remove_after_executed");
		_cachedFile = S("script_source_file");
		_cachedVmType = S("vm_type");
		if (!HasDirectFieldBagAccess)
			_configCacheDirty = false;
		_cachedScripts = null;
		_cachedFastStep = null;
		_usesTerrainScope = true;
	}

	private void EnsureFastBinding(EntityScripts scripts)
	{
		EnsureConfigCache();
		string file = _cachedFile;
		if (file.Length == 0 || _cachedVmType == "ONE_PER_COMPONENT_INSTANCE" || _cachedCoroutines) {
			_cachedScripts = null;
			_cachedFastStep = null;
			_usesTerrainScope = true;
			return;
		}
		uint epoch = scripts.FastBindingsEpoch;
		string variant = World.LuaSourceVariant(file);
		if (ReferenceEquals(_cachedScripts, scripts) && _cachedFastEpoch == epoch &&
			string.Equals(_cachedSourceVariant, variant, StringComparison.Ordinal))
			return;
		_cachedScripts = scripts;
		_cachedFastEpoch = epoch;
		_cachedSourceVariant = variant;
		if (scripts.TryResolveFastProjection(this, file, out var resolved, out uint resolvedEpoch)) {
			_cachedFastEpoch = resolvedEpoch;
			_cachedFastStep = resolved;
			_usesTerrainScope = !ProjectionSpellScripts.IsPureTransformScript(file);
		}
		else {
			_cachedFastStep = null;
			_usesTerrainScope = true;
		}
	}

	internal void PreResolveFastBinding()
	{
		if (World?.Scripts is { } scripts)
			EnsureFastBinding(scripts);
	}

	internal bool HasPreResolvedPureTransform(EntityScripts scripts, EntityWorld world) =>
		!_usesTerrainScope && !_configCacheDirty && !HasDirectFieldBagAccess &&
		!_cachedCoroutines && _cachedVmType != "ONE_PER_COMPONENT_INSTANCE" &&
		_cachedFastStep != null && scripts != null && ReferenceEquals(_cachedScripts, scripts) &&
		_cachedFastEpoch == scripts.FastBindingsEpoch &&
		string.Equals(_cachedSourceVariant, world.LuaSourceVariant(_cachedFile), StringComparison.Ordinal);

	internal string CachedFile => (!_configCacheDirty && !HasDirectFieldBagAccess) ? _cachedFile : S("script_source_file");

	internal bool IsVerifiedPureTransform => !_usesTerrainScope && !_configCacheDirty && !HasDirectFieldBagAccess;

	public override bool UsesTerrainScope {
		get {
			if (World?.Scripts is not { } scripts)
				return true;
			EnsureFastBinding(scripts);
			return _usesTerrainScope;
		}
	}
	internal (int Frame, int Times, bool Done) Progress {
		get {
			int elapsed = _frame;
			if (LifecycleAdded && I("execute_every_n_frame", 1) is > 0 and var every)
				elapsed = (int)System.Math.Clamp(every - (ReadNextExecutionTime() - World.Frame), 0, every);
			return (elapsed, _times, _done);
		}
	}
	internal void RestoreProgress(int frame, int times, bool done)
	{
		OnBeforeFieldBagRead();
		_frame = frame; _times = times; _done = done;
		// Inventory and entity transfer restore these engine clocks relative to the destination world.
		_afterProjectile = LifecycleAdded && Entity?.First("ProjectileComponent", includeDisabled: true) != null && Get("mNextExecutionTime") != null;
		_registeredAt = long.MinValue;
		_configCacheDirty = true;
		_hasUnboxedNextExec = _dirtyNextExec = false;
		_hasUnboxedLastFrame = _dirtyLastFrame = false;
		_hasUnboxedTimesExecuted = _dirtyTimesExecuted = false;
		FastScriptCache = null;
	}
	public System.Collections.Generic.Dictionary<string, object> CaptureTransferState()
	{
		var state = World?.Scripts?.CaptureTransfer(this) ?? new();
		using var bytes = new System.IO.MemoryStream(); using (var writer = new System.IO.BinaryWriter(bytes, System.Text.Encoding.UTF8, true)) EntityTransferCodec.Bag(writer, state);
		return new() { ["frame"] = Progress.Frame, ["times"] = _times, ["done"] = _done, ["globals"] = bytes.ToArray() };
	}
	public void RestoreTransferState(System.Collections.Generic.Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context)
	{
		RestoreProgress((int)state["frame"], (int)state["times"], (bool)state["done"]);
		using var bytes = new System.IO.MemoryStream((byte[])state["globals"]); using var reader = new System.IO.BinaryReader(bytes);
		World?.Scripts?.RestoreTransfer(this, EntityTransferCodec.Bag(reader));
	}

	private string File => (!_configCacheDirty && !HasDirectFieldBagAccess) ? _cachedFile : S("script_source_file");

	public override void OnAdded()
	{
		_registeredAt = World.Frame;
		if (Get("mLastExecutionFrame") == null) WriteLastExecutionFrame(-1);
		if (Get("mTimesExecuted") == null) WriteTimesExecuted(0);
		WriteNextExecutionTime(unchecked((int)(_registeredAt + I("execute_every_n_frame", 1))));
		if (B("execute_on_added")) {
			if (B("call_init_function")) ExecuteBody(initialize: true);
			else Execute();
		}
	}

	// Lua pass registers and rearms at current frame + interval. A held gun's first movement is its native birth
	// update, even when the host accepted the input between updates.
	internal void ScheduleAfterProjectile(long firstMovement)
	{
		if (_afterProjectile) return;
		_afterProjectile = true;
		int every = I("execute_every_n_frame", 1);
		if (_registeredAt == long.MinValue) {
			int elapsed = every > 0 ? System.Math.Clamp(_frame, 0, every) : 0;
			WriteNextExecutionTime(unchecked((int)(World.Frame + every - elapsed)));
		}
		else if (firstMovement > _registeredAt && ReadNextExecutionTime() == unchecked((int)(_registeredAt + every)))
			WriteNextExecutionTime(unchecked((int)(firstMovement + every)));
	}

	public override void Update()
	{
		EntityScripts scripts = World?.Scripts;
		if (scripts == null)
			return;
		EnsureConfigCache();
		if (_cachedCoroutines)
			scripts.TickCoroutines(this);
		int every = _cachedEvery;
		if (_done || every < 0) return;
		if (LifecycleAdded || _afterProjectile) {
			if (unchecked((int)World.Frame) >= ReadNextExecutionTime())
				Execute();
		}
		else if (every > 0 && ++_frame % every == 0)
			Execute();
	}

	internal readonly record struct ParallelStepResult(
		bool Handled,
		bool Executed,
		bool IncrementFrameOnly,
		bool Registered,
		int FrameNow,
		int Every,
		int NextTimes,
		bool MarkDone,
		bool Disable);

	[ThreadStatic] private static ProjectionSpellScripts.PureTransformState t_pureState;
	[ThreadStatic] private static string t_pureFile;
	[ThreadStatic] private static bool t_pureRan;
	private static readonly ProjectionSpellScripts.FastStep PureComputeAdapter = RunPureComputeAdapter;

	private static bool RunPureComputeAdapter(EntityWorld world, NoitaComponent caller)
	{
		t_pureRan = ProjectionSpellScripts.TryComputePureStep(world, (LuaScriptComponent)caller, t_pureFile, ref t_pureState);
		return t_pureRan;
	}

	internal ParallelStepResult TryComputeParallelFast(ref ProjectionSpellScripts.PureTransformState state)
	{
		EntityScripts scripts = World?.Scripts;
		if (scripts == null)
			return new ParallelStepResult(Handled: true, false, false, false, 0, 0, 0, false, false);
		if (_configCacheDirty || HasDirectFieldBagAccess || _cachedCoroutines)
			return default;
		int every = _cachedEvery;
		if (_done || every < 0)
			return new ParallelStepResult(Handled: true, false, false, false, 0, 0, 0, false, false);
		bool registered = LifecycleAdded || _afterProjectile;
		int frameNow = unchecked((int)World.Frame);
		if (registered) {
			if (frameNow < ReadNextExecutionTime())
				return new ParallelStepResult(Handled: true, false, false, false, 0, 0, 0, false, false);
		}
		else {
			if (every <= 0)
				return new ParallelStepResult(Handled: true, false, false, false, 0, 0, 0, false, false);
			if ((_frame + 1) % every != 0)
				return new ParallelStepResult(Handled: true, Executed: false, IncrementFrameOnly: true, false, 0, 0, 0, false, false);
		}
		string file = _cachedFile;
		if (file.Length == 0)
			return new ParallelStepResult(Handled: true, false, false, false, 0, 0, 0, false, false);
		if (!HasPreResolvedPureTransform(scripts, World))
			return default;
		t_pureState = state;
		t_pureFile = file;
		t_pureRan = false;
		bool ok;
		try {
			ok = scripts.TryRunFastProjectionNoFallback(this, file, PureComputeAdapter);
			if (ok && t_pureRan)
				state = t_pureState;
		}
		finally {
			t_pureState = default;
			t_pureFile = null;
		}
		if (!ok || !t_pureRan)
			return default;
		int nextTimes = _times + 1;
		int limit = _cachedLimit;
		bool removeAfter = _cachedRemoveAfter;
		bool markDone = removeAfter || (limit > 0 && nextTimes >= limit);
		bool disable = markDone && (removeAfter || !_cachedCoroutines);
		return new ParallelStepResult(Handled: true, Executed: true, IncrementFrameOnly: false, registered, frameNow, every, nextTimes, markDone, disable);
	}

	internal void CommitParallelFast(in ParallelStepResult result)
	{
		if (!result.Handled)
			return;
		if (result.IncrementFrameOnly) {
			_frame++;
			return;
		}
		if (!result.Executed)
			return;
		if (!result.Registered) {
			_frame++;
		}
		else {
			WriteNextExecutionTime(unchecked(result.FrameNow + result.Every));
			WriteLastExecutionFrame(result.FrameNow);
		}
		_times = result.NextTimes;
		WriteTimesExecuted(_times);
		if (result.MarkDone) {
			_done = true;
			if (result.Disable)
				Enabled = false;
		}
	}

	public bool TryUpdateParallelFast()
	{
		EntityScripts scripts = World?.Scripts;
		if (scripts == null)
			return true;
		EnsureConfigCache();
		if (_cachedCoroutines)
			return false;
		int every = _cachedEvery;
		if (_done || every < 0)
			return true;
		bool registered = LifecycleAdded || _afterProjectile;
		int frameNow = unchecked((int)World.Frame);
		if (registered) {
			if (frameNow < ReadNextExecutionTime())
				return true;
		}
		else {
			if (every <= 0)
				return true;
			if ((_frame + 1) % every != 0) {
				_frame++;
				return true;
			}
		}
		string file = _cachedFile;
		if (file.Length == 0)
			return true;
		if (_cachedVmType == "ONE_PER_COMPONENT_INSTANCE")
			return false;
		if (!ReferenceEquals(_cachedScripts, scripts) || _cachedFastEpoch != scripts.FastBindingsEpoch ||
			!string.Equals(_cachedSourceVariant, World.LuaSourceVariant(file), StringComparison.Ordinal))
			return false;
		if (_cachedFastStep == null || !scripts.TryRunFastProjectionNoFallback(this, file, _cachedFastStep))
			return false;
		if (!registered)
			_frame++;
		else {
			WriteNextExecutionTime(unchecked(frameNow + every));
			WriteLastExecutionFrame(frameNow);
		}
		_times++;
		WriteTimesExecuted(_times);
		EnsureConfigCache();
		int limit = _cachedLimit;
		bool removeAfter = _cachedRemoveAfter;
		if (removeAfter || (limit > 0 && _times >= limit)) {
			_done = true;
			if (removeAfter || !_cachedCoroutines)
				Enabled = false;
		}
		return true;
	}

	public void Execute() => ExecuteBody(initialize: false);

	private void ExecuteBody(bool initialize)
	{
		if (_done || World?.Scripts is not { } scripts)
			return;
		EnsureConfigCache();
		string file = _cachedFile;
		if (file.Length == 0)
			return;
		bool registered = LifecycleAdded || _afterProjectile;
		if (registered)
			WriteNextExecutionTime(unchecked((int)(World.Frame + _cachedEvery)));
		if (!initialize && _cachedVmType != "ONE_PER_COMPONENT_INSTANCE" && !_cachedCoroutines) {
			EnsureFastBinding(scripts);
			if (_cachedFastStep != null)
				scripts.RunFastProjection(this, file, _cachedFastStep);
			else
				scripts.Run(this, file);
		}
		else if (initialize)
			scripts.RunWithInit(this, file);
		else
			scripts.Run(this, file);
		if (registered)
			WriteLastExecutionFrame(unchecked((int)World.Frame));
		_times++;
		WriteTimesExecuted(_times);
		EnsureConfigCache();
		int limit = _cachedLimit;
		bool removeAfter = _cachedRemoveAfter;
		if (removeAfter || (limit > 0 && _times >= limit)) {
			_done = true;
			if (removeAfter || !_cachedCoroutines)
				Enabled = false;
		}
	}

	public override void OnUnloaded() => World?.Scripts?.Release(this);

	public override void OnEntityDeath()
	{
		if (World?.Scripts == null)
			return;
		if (B("execute_on_removed") && File.Length > 0)
			World.Scripts.Run(this, File);
		World.Scripts.Release(this);
	}

	/// <summary>script_death: Noita's death message only, not every removal (<see cref="EntityWorld.SendDeath"/>).</summary>
	public override void OnDeathMessage()
	{
		string death = S("script_death");
		if (death.Length > 0 && World?.Scripts != null)
			World.Scripts.Call(this, World.ResolveDeathScript(Entity, death), "death",
				DynValue.NewNumber(0), DynValue.NewString(""), DynValue.NewNumber(0), DynValue.False);
	}

	/// <summary>script_damage_received receives the hit's fixed fatal flag and the responsible projectile's entity ID.</summary>
	public void DamageReceived(float damage, string message, int responsible, bool isFatal, NoitaEntity projectile = null)
	{
		string file = S("script_damage_received");
		if (!CanReceiveMessage(file)) return;
		World.Scripts.Call(this, file, "damage_received",
			DynValue.NewNumber(damage), DynValue.NewString(message ?? ""), DynValue.NewNumber(responsible),
			DynValue.NewBoolean(isFatal), DynValue.NewNumber(projectile?.Id ?? 0));
		FinishMessage();
	}

	// The native passes pass the contact ID and zero arguments, respectively.
	internal void CollisionTrigger(NoitaEntity other, string field)
	{
		string file = S(field);
		if (!CanReceiveMessage(file)) return;
		if (other == null) World.Scripts.Call(this, file, "collision_trigger_timer_finished");
		else World.Scripts.Call(this, file, "collision_trigger", other.Id);
		FinishMessage();
	}

	// The native pass gates these messages on the component's own clock and execution count.
	private bool CanReceiveMessage(string file)
	{
		if (!Enabled || file.Length == 0 || World?.Scripts == null || World.GetComponent(Id) != this) return false;
		if (!B("limit_all_callbacks")) return true;
		int frame = unchecked((int)World.Frame), previous = ReadLastExecutionFrame();
		int count = frame == previous ? I("mTimesExecutedThisFrame") : 0;
		int limit = I("limit_how_many_times_per_frame", -1), spacing = I("limit_to_every_n_frame");
		return (limit < 0 || count < limit) && (spacing <= 1 || unchecked(frame - previous) >= spacing);
	}

	// The native pass records the execution after returning from Lua and unregisters one-shot receivers.
	private void FinishMessage()
	{
		if (World.GetComponent(Id) != this) return;
		int frame = unchecked((int)World.Frame);
		int count = frame == ReadLastExecutionFrame() ? I("mTimesExecutedThisFrame") + 1 : 1;
		Set("mTimesExecutedThisFrame", count);
		WriteLastExecutionFrame(frame);
		if (B("remove_after_executed")) {
			World.RemoveComponent(this);
			return;
		}
		_times = I("mTimesExecuted", _times) + 1;
		WriteTimesExecuted(_times);
		int limit = I("execute_times");
		if (limit > 0 && limit == _times && !B("enable_coroutines")) World.RemoveComponent(this);
	}

	/// <summary>
	/// Pickup hook (script_item_picked_up): Noita calls item_pickup(entity_item, entity_who_picked, item_name)
	/// when something picks the item up. The script decides what picking it up means (an orb gives its spell, a chest
	/// opens, an essence is taken in) and may kill the item. False when the script failed (true without one).
	/// </summary>
	public bool ItemPickedUp(int whoPicked, string itemName)
	{
		string f = S("script_item_picked_up");
		if (_done || f.Length == 0 || World?.Scripts == null)
			return true;
		bool ok = World.Scripts.Call(this, f, "item_pickup", Entity.Id, whoPicked, itemName);
		if (ok && B("remove_after_executed")) { _done = true; Enabled = false; }
		return ok;
	}

	/// <summary>Kick hook (script_kick): runestones switch on and off, chests are kicked open.</summary>
	public bool Kicked(int whoKicked)
	{
		string f = S("script_kick");
		if (f.Length == 0 || World?.Scripts == null)
			return false;
		World.Scripts.Call(this, f, "kick", whoKicked);
		return true;
	}

	/// <summary>Throw hook (script_throw_item): runestones switch when thrown.</summary>
	public bool Thrown(float fromX, float fromY, float toX, float toY)
	{
		string f = S("script_throw_item");
		if (f.Length == 0 || World?.Scripts == null)
			return false;
		World.Scripts.Call(this, f, "throw_item",
			DynValue.NewNumber(fromX), DynValue.NewNumber(fromY), DynValue.NewNumber(toX), DynValue.NewNumber(toY));
		return true;
	}

	/// <summary>Portal hook (script_portal_teleport_used): a portal's script after it sent someone (a flag, the music).</summary>
	public void PortalTeleportUsed(int who, float fromX, float fromY, float toX, float toY)
	{
		string f = S("script_portal_teleport_used");
		if (f.Length > 0)
			World?.Scripts?.Call(this, f, "portal_teleport_used",
				DynValue.NewNumber(who), DynValue.NewNumber(fromX), DynValue.NewNumber(fromY),
				DynValue.NewNumber(toX), DynValue.NewNumber(toY));
	}

	/// <summary>Physics body hook (script_physics_body_modified): the body lost cells (a shot lantern catches fire).</summary>
	public void PhysicsBodyModified(bool destroyed)
	{
		string f = S("script_physics_body_modified");
		if (f.Length > 0)
			World?.Scripts?.Call(this, f, "physics_body_modified", destroyed);
	}

	internal void AudioEventDead(string bank, string root)
	{
		string script = S("script_audio_event_dead");
		if (script.Length == 0 || World?.Scripts == null)
			return;
		if (B("limit_all_callbacks")) {
			if (_audioCallbackFrame != World.Frame) {
				_audioCallbackFrame = World.Frame;
				_audioCallbacks = 0;
			}
			if (_audioCallbacks >= I("limit_how_many_times_per_frame"))
				return;
			_audioCallbacks++;
		}
		World.Scripts.Call(this, script, "audio_event_dead", DynValue.NewString(bank ?? ""), DynValue.NewString(root ?? ""));
	}

	/// <summary>Wand shot hook (script_shot): called with each projectile entity a wand-holding entity shoots.</summary>
	public void Shot(int projectileId)
	{
		string f = S("script_shot");
		if (f.Length > 0)
			World?.Scripts?.Call(this, f, "shot", projectileId);
	}

	/// <summary>
	/// Electricity receiver hooks (Message_ElectricityReceiverSwitched / Electrified): a trap or a puzzle target switches
	/// on when electricity reaches it and off when its active time runs out.
	/// </summary>
	public void ElectricityReceiverSwitched(bool on)
	{
		string f = S("script_electricity_receiver_switched");
		if (f.Length > 0)
			World?.Scripts?.Call(this, f, "electricity_receiver_switched", on);
	}

	public void ElectricityReceiverElectrified()
	{
		string f = S("script_electricity_receiver_electrified");
		if (f.Length > 0)
			World?.Scripts?.Call(this, f, "electricity_receiver_electrified");
	}
}
