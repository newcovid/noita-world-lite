using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private CastEventKey? _luaWriter;
	private double _luaWrittenCursor;
	private protected virtual void LuaCursorChanged() { }
	private protected void ForgetLuaCursorWriter() => _luaWriter=null;
	internal override void BeginLuaRandom()
	{
		if (!IsPrivateCast && Main.netMode != Terraria.ID.NetmodeID.Server) return;
		double before = Random.Cursor;
		if (!CastEvents.LuaCursorUse(before,out var parent,out uint ordinal,out bool known)) return;
		var local = this as OwnerSpellWorld;
		if (known && (local == null || !local.ScriptState.HasEarly)) {
			local?.RememberLuaDraw(parent,ordinal,before);
			return;
		}
		var access = parent.Child((uint)CastEventSite.LuaRandom,ordinal,0);
		if (known && !local.ScriptState.HasEarlyFact(access)) {
			local.RememberLuaDraw(parent,ordinal,before);
			return;
		}
		OwnerCastReconciliation.Link(parent,access);
		var address = CastScriptAddress.Cursor(parent,ordinal);
		if (local == null) {
			CastScriptDelivery.Record(address,before,false,access);
			return;
		}
		// One inherited cursor validates the following native draws up to the next seed or an actual
		// change of the shared stream. Give this read its own phase within a script that spawns children.
		OwnerCastReconciliation.BeginScope();
		double inherited = (double)local.ScriptState.Local(access, access, address, false, before,
			static (source,reader) => OwnerCastReconciliation.ReadFrom(source,reader));
		if (inherited==before && _luaWriter is { } from && _luaWrittenCursor==before && !OwnerCastReconciliation.Closed(from.Cast))
			OwnerCastReconciliation.ReadFrom(from,access);
		OwnerCastReconciliation.ReadFrom(access,parent);
		if (UpdatedEntity!=null && CastPredictionBridge.TryKey(UpdatedEntity,out var entity))
			OwnerCastReconciliation.ReadFrom(access,entity);
		Random.Cursor = inherited;
	}
	internal override void EndLuaRandom()
	{
		if (!IsPrivateCast && Main.netMode != Terraria.ID.NetmodeID.Server) return;
		double cursor=Random.Cursor;
		CastEvents.MarkLuaCursor(cursor);
		if (IsPrivateCast) {
			_luaWriter = CastEvents.Current; _luaWrittenCursor=cursor;
			LuaCursorChanged();
		}
	}

	private sealed class ScriptTime(long frame, long hostUpdate)
	{
		internal long Frame=frame;
		internal readonly long Started=hostUpdate;
		internal long Now => Frame+(long)Main.GameUpdateCount-Started;
		internal int References;
		internal bool Confirmed;
		internal HashSet<CastEventKey> Readers;
	}
	private readonly Dictionary<CastInputKey,ScriptTime> _scriptTimes=new();
	private readonly ConditionalWeakTable<NoitaComponent,ScriptTime> _inventoryTimes=new();
	private readonly record struct TimedWrite(object Native,object Script);
	private readonly ConditionalWeakTable<NoitaComponent,Dictionary<string,TimedWrite>> _writtenTimes=new();

	internal readonly struct TimeScope(SpellWorld world, CastInputKey input) : IDisposable
	{
		public void Dispose() => world.HoldScriptTime(input,-1);
	}
	internal TimeScope BeginScriptTime(CastInputKey input,long frame)
	{
		if (!_scriptTimes.TryGetValue(input,out var clock))
			_scriptTimes.Add(input,clock=new(frame,(long)Main.GameUpdateCount) {Confirmed=!IsPrivateCast});
		else if (clock.Frame!=frame) throw new InvalidOperationException("cast input changed its script clock");
		if (!IsPrivateCast) clock.References++;
		return new(this,input);
	}
	internal void HoldScriptTime(CastInputKey input, int delta)
	{
		// Client retirement includes the per-input feedback and drawing watermarks. Queued
		// authoritative work can outlive its originating peer and keeps the server clock here.
		if (IsPrivateCast || !_scriptTimes.TryGetValue(input,out var clock)) return;
		clock.References+=delta;
		if (clock.References<0) throw new InvalidOperationException("cast script clock lifetime underflow");
		if (clock.References==0 && clock.Confirmed) _scriptTimes.Remove(input);
	}
	internal void ForgetScriptTime(CastInputKey input) => _scriptTimes.Remove(input);
	internal void ConfirmScriptTime(CastInputKey input,long chosen)
	{
		if (!_scriptTimes.TryGetValue(input,out var clock)) return;
		if (clock.Confirmed) return;
		clock.Confirmed=true;
		if (chosen>=0 && clock.Frame!=chosen) {
			clock.Frame=chosen;
			if (clock.Readers!=null) {
				foreach (var reader in clock.Readers) OwnerCastReconciliation.RequestCorrection(reader);
				OwnerCastReconciliation.FlushLocal();
			}
		}
		clock.Readers=null;
	}
	private ScriptTime ReadingTime()
	{
		if (CastEvents.Current is not { } key || !_scriptTimes.TryGetValue(key.Cast,out var time)) return null;
		return time;
	}
	private void ObserveTime(ScriptTime time)
	{
		if (!IsPrivateCast || time.Confirmed || CastEvents.Current is not { } source) return;
		if (UpdatedComponent!=null && DirectKey(UpdatedComponent,out var direct)) source=direct;
		else if (UpdatedEntity!=null && CastPredictionBridge.TryKey(UpdatedEntity,out var entity)) source=entity;
		(time.Readers??=new()).Add(source);
	}
	// An accepted input has the same elapsed clock at both hosts even when its real arrival updates differ.
	internal long? ObservedCastFrame {
		get {
			if (ReadingTime() is not { } time) return null;
			ObserveTime(time);
			return time.Now;
		}
	}
	internal int CastElapsedUpdates(CastInputKey input) => _scriptTimes.TryGetValue(input, out var time)
		? (int)Math.Min(int.MaxValue, (long)Main.GameUpdateCount - time.Started) : -1;
	internal long? CastFrameForDiagnostics(CastInputKey input) => _scriptTimes.GetValueOrDefault(input)?.Now;
	internal override long ScriptFrame => ObservedCastFrame ?? Frame;
	internal override void BindInventoryClock(NoitaComponent c)
	{
		if (ReadingTime() is { } time) _inventoryTimes.Add(c,time);
	}
	// These are native absolute ticks, including the wrapped signed damage clocks. Durations and sentinel
	// values retain their original representation. The host still stores and compares its real deadlines.
	private static bool IsClockField(string type,string field,out bool signed,out bool zero)
	{
		signed=type=="DamageModelComponent";
		zero=signed || type=="LifetimeComponent" && field=="creation_frame" ||
			type=="PathFindingComponent" && field=="next_search_frame" || type=="VerletWeaponComponent" && field=="mPlayerCooldownEnd";
		return EntityTransferSnapshot.IsFrame(type,field) || zero && !signed;
	}
	private ScriptTime FieldTime(NoitaComponent c)
	{
		if (_inventoryTimes.TryGetValue(c,out var inventory)) return inventory;
		if (DirectKey(c,out var direct)) return _scriptTimes.GetValueOrDefault(direct.Cast);
		return CastPredictionBridge.TryKey(c.Entity,out var owner) ? _scriptTimes.GetValueOrDefault(owner.Cast) : null;
	}
	internal override object ScriptClockField(NoitaComponent c,string field,object value,bool write)
	{
		if (value is not (int or long or float or double) || !IsClockField(c.TypeName,field,out bool signed,out bool zero)) return value;
		double number=Convert.ToDouble(value);
		if (!double.IsFinite(number) || number<long.MinValue || number>=long.MaxValue || number==0 && !zero || number<0 && !signed) return value;
		if (ReadingTime() is not { } caller) return value;
		if (!write && _writtenTimes.TryGetValue(c,out var writes) && writes.TryGetValue(field,out var prior)) {
			if (Equals(prior.Native,value)) return prior.Script;
			writes.Remove(field);
		}
		var time=FieldTime(c);
		// Unowned actors use the server's sampled world timestamps. A cast writing an external
		// deadline records both representations until the native component replaces this particular field.
		if (!write && time==null) return value;
		ObserveTime(time??caller);
		long offset=(time??caller).Now-Frame;
		long translated=unchecked((long)number+(write?-offset:offset));
		object result=value switch { int=> (object)unchecked((int)translated), long=>translated, float=>(float)translated, _=>(double)translated };
		if (write && time==null) _writtenTimes.GetOrCreateValue(c)[field]=new(result,value);
		return result;
	}
}
