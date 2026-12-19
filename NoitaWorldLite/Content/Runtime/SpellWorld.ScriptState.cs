using System;
using System.Collections.Generic;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private NoitaEntity _worldState;
	internal bool EverythingToGold => _worldState is { Alive: true } && _worldState.First("WorldStateComponent")?.B("EVERYTHING_TO_GOLD") == true;
	private sealed class WorldFields : NoitaComponent
	{
		internal WorldFields(NoitaComponent defaults) : base("WorldStateComponent")
		{
			foreach (var (key, value) in defaults.Fields) Fields[key] = value;
			foreach (var (key, fields) in defaults.Objects) Objects[key] = new(fields, StringComparer.Ordinal);
		}
		public override object Get(string field) => ((SpellWorld)World).ScriptValue(new(CastScriptKind.WorldField, field), base.Get(field));
		public override void Set(string field, object value)
		{
			if (!World.IsPrivateCast) base.Set(field, value);
			((SpellWorld)World).ScriptValue(new(CastScriptKind.WorldField, field), value, true);
		}
		public override object GetObjectField(string obj, string field) =>
			((SpellWorld)World).ScriptValue(new(CastScriptKind.WorldObject, field, obj), base.GetObjectField(obj, field));
		public override void SetObjectField(string obj, string field, object value)
		{
			if (!World.IsPrivateCast) base.SetObjectField(obj, field, value);
			((SpellWorld)World).ScriptValue(new(CastScriptKind.WorldObject, field, obj), value, true);
		}
	}
	public override NoitaEntity WorldState()
	{
		if (_worldState is { Alive: true }) return _worldState;
		_worldState = Register(new NoitaEntity { Name = "world_state" });
		AddComponent(_worldState, new WorldFields(Factory.CreateComponent("WorldStateComponent", null)));
		return _worldState;
	}
	private object ScriptValue(CastScriptAddress address, object value, bool write = false)
	{
		if (Main.netMode == NetmodeID.SinglePlayer && !IsPrivateCast) return value;
		var parent = CastEvents.Current;
		var key = parent.HasValue ? CastEvents.Next(CastEventSite.LuaState) : null;
		if (this is not OwnerSpellWorld owner) {
			if (Main.netMode == NetmodeID.Server) CastScriptDelivery.Record(address, value, write, key);
			return value;
		}
		// A different decision inside this callback can alter this projectile's later motion and triggers.
		var branch = UpdatedEntity != null && CastPredictionBridge.TryKey(UpdatedEntity, out var entity) ? entity : parent.GetValueOrDefault();
		return owner.ScriptState.Local(key, branch, address, write, value, static (from, to) => OwnerCastReconciliation.ReadFrom(from, to));
	}
	public override string ReadGlobal(string name) => (string)ScriptValue(new(CastScriptKind.Global, name), base.ReadGlobal(name));
	public override void WriteGlobal(string name, string value)
	{
		if (!IsPrivateCast) base.WriteGlobal(name, value);
		ScriptValue(new(CastScriptKind.Global, name), value, true);
	}
	public override bool HasRunFlag(string name) => (bool)ScriptValue(new(CastScriptKind.RunFlag, name), base.HasRunFlag(name));
	public override void WriteRunFlag(string name, bool value)
	{
		if (!IsPrivateCast) base.WriteRunFlag(name, value);
		ScriptValue(new(CastScriptKind.RunFlag, name), value, true);
	}
	private protected virtual bool PersistentValue(string name) => base.HasFlagPersistent(name);
	private protected virtual void StorePersistent(string name) => base.AddFlagPersistent(name);
	public override bool HasFlagPersistent(string name) => PersistentFlagRules.AlwaysUnlocked(name) ||
		(bool)ScriptValue(new(CastScriptKind.PersistentFlag, name), PersistentValue(name));
	public override void AddFlagPersistent(string name)
	{
		if (!IsPrivateCast) StorePersistent(name);
		ScriptValue(new(CastScriptKind.PersistentFlag, name), true, true);
	}
	private protected virtual string StatValue(string name) => base.ReadStat(name);
	public override string ReadStat(string name) => (string)ScriptValue(new(CastScriptKind.Stat, name), StatValue(name));
	public override string ReadRawStat(string name) => (string)ScriptValue(new(CastScriptKind.RawStat, name), base.ReadRawStat(name));

	internal Dictionary<CastScriptAddress,object> CaptureScriptValues()
	{
		var values = new Dictionary<CastScriptAddress,object>();
		foreach (var (name, value) in Globals) values[new(CastScriptKind.Global, name)] = value;
		foreach (string name in RunFlags) values[new(CastScriptKind.RunFlag, name)] = true;
		foreach (string name in NoitaLore.ReadableFlags()) values[new(CastScriptKind.PersistentFlag, name)] = true;
		foreach (var (name, value) in Stats) {
			values[new(CastScriptKind.RawStat, name)] = value;
			values[new(CastScriptKind.Stat, name)] = value;
		}
		foreach (string name in World.SubworldRun.Stats.Keys) values[new(CastScriptKind.Stat, name)] = StatValue(name);
		values[new(CastScriptKind.Stat, "enemies_killed")] = StatValue("enemies_killed");
		if (_worldState is { Alive: true } && _worldState.First("WorldStateComponent", true) is { } state) {
			foreach (var (name, value) in state.Fields) values[new(CastScriptKind.WorldField, name)] = value;
			foreach (var (obj, fields) in state.Objects)
				foreach (var (name, value) in fields) values[new(CastScriptKind.WorldObject, name, obj)] = value;
		}
		return values;
	}
}
