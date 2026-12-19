using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	internal Action<NoitaEntity,CastEventKey,bool> ObserveLifetime;
	private readonly record struct ExceptionHandle(CastEventKey Registration, int Actual, bool Component);
	private sealed class Authored(CastEventKey key)
	{
		internal readonly CastEventKey Key = key;
		internal List<ExceptionHandle> Conflicts;
		internal CastEventKey? Birth;
		internal bool External, Retained;
	}
	private readonly ConditionalWeakTable<NoitaEntity,Authored> _authored = new();
	private readonly ConditionalWeakTable<NoitaComponent,Authored> _direct = new();
	private bool _hasAuthoredRegistrations;
	private bool _hasDirectRegistrations;
	private readonly Dictionary<CastInputKey, Dictionary<(ulong High, ulong Low), int>> _replayHandles = new();
	private protected readonly Dictionary<CastEventKey,NoitaComponent> DirectComponents = new();

	internal override void PrepareAuthoredEntity(NoitaEntity entity)
	{
		if (entity.Id!=0 || Main.netMode==NetmodeID.SinglePlayer || entity is PlayerProxy or NpcProxy or CastSampleNode ||
			CastEvents.NextRegistration(CastEventSite.RegisterEntity) is not { } register) return;
		var owner=new Authored(register);
		_hasAuthoredRegistrations = true;
		_authored.Add(entity,owner);
		entity.Id=Issue(register,owner,false);
		for (int i=0;i<entity.Components.Count;i++) {
			var component=entity.Components[i];
			if (component.Id==0) component.Id=Issue(register.Child((uint)CastEventSite.RegisterComponent,0,(uint)i),owner,true);
		}
	}

	internal override bool AuthoredOwner(NoitaEntity entity) => Main.netMode!=NetmodeID.SinglePlayer && _authored.TryGetValue(entity,out _);

	internal override NoitaComponent PrepareLiveComponent(NoitaEntity entity,NoitaComponent component)
	{
		if (component.Id!=0 || Main.netMode==NetmodeID.SinglePlayer || CastEvents.Current is not { } parent ||
			CastEvents.NextRegistration(CastEventSite.RegisterComponent) is not { } register) return component;
		if (entity is CastSampleNode sample && sample.ComponentBirths!=null) {
			foreach (var pair in sample.ComponentBirths)
				if (pair.Value==register && GetComponent(pair.Key) is { } received && received.Entity==entity) return received;
		}
		var owner=new Authored(register);
		_hasDirectRegistrations = true;
		_direct.Add(component,owner);
		component.Id=Issue(register,owner,true);
		owner.Birth=OwnerCastReconciliation.Link(parent,register);
		return component;
	}

	private int Issue(CastEventKey key,Authored made,bool component)
	{
		Dictionary<(ulong High, ulong Low), int> replay = null;
		var path = (key.PathHigh, key.PathLow);
		int? saved=null;
		if (IsPrivateCast) {
			if (!_replayHandles.TryGetValue(key.Cast,out replay)) _replayHandles.Add(key.Cast,replay=new());
			if (CastHandleExceptions.TryActual(key,out int formal)) saved=formal;
			else if (replay.TryGetValue(path,out int previous)) saved=previous;
		}
		int actual=IssueCastHandle(key,component,saved,out bool conflicted);
		if (replay!=null) replay[path]=actual;
		if (conflicted) (made.Conflicts??=new()).Add(new(key,actual,component));
		return actual;
	}

	internal void BindRegistration(NoitaEntity entity,CastEventKey birth)
	{
		if (!_authored.TryGetValue(entity,out var made)) return;
		made.Birth=birth;
		if (this is OwnerSpellWorld local) local.IndexRegistration(entity,birth);
		PublishExceptions(made,birth);
	}

	// A detached region has its own registration scope, even when an earlier sibling already
	// reached this client in the authoritative island. All its Lua handles are allocated together.
	internal void RegisterFallingBody(NoitaEntity entity, FallingGround ground, CastEventKey? birth)
	{
		using var allocation = new CastEvents.Scope(birth);
		entity.Components.Add(ground);
		RegisterAuthored(entity);
		CastEvents.BindTree(entity, birth);
		Activate(entity);
	}

	internal override void FinishScriptBirth(NoitaEntity entity) => BindUnaddressedRegistration(entity);
	private void BindUnaddressedRegistration(NoitaEntity entity)
	{
		if (!_hasAuthoredRegistrations || Main.netMode == NetmodeID.SinglePlayer) return;
		if (_authored.TryGetValue(entity,out var made) && !CastPredictionBridge.TryKey(entity,out _))
			CastEvents.BindTree(entity,made.Key);
	}
	private void RegisterDirect(NoitaComponent component)
	{
		if (!_hasDirectRegistrations || !_direct.TryGetValue(component,out var made) || made.Birth is not { } key) return;
		CastEvents.BindDirect(component,key);
		if (!DirectComponents.TryAdd(key,component)) throw new InvalidOperationException("duplicate live cast component birth");
		made.External=!CastPredictionBridge.TryKey(component.Entity,out var original) || original.Cast!=key.Cast;
		if (made.External) {
			// Inert fields have no future feedback after registration. A live effect/script on
			// somebody else's actor can drive new events long after the original shot retired.
			made.Retained=component.GetType()!=typeof(NoitaComponent);
			CastPredictionBridge.ComponentLifetime(component.Id,key,false,made.Retained);
			CastPredictionBridge.CheckDirect(this,component,key);
		}
		PublishExceptions(made,key);
	}
	private void ForgetDirect(NoitaComponent component)
	{
		if (!_hasDirectRegistrations || !_direct.TryGetValue(component,out var made) || made.Birth is not { } key || !DirectComponents.Remove(key)) return;
		if (made.External) CastPredictionBridge.ComponentLifetime(component.Id,key,true,made.Retained);
		_direct.Remove(component);
	}
	private protected bool ExternalComponent(NoitaComponent component) => _hasDirectRegistrations && _direct.TryGetValue(component,out var made) && made.External;

	internal bool DirectKey(NoitaComponent component,out CastEventKey key)
	{
		if (_hasDirectRegistrations && _direct.TryGetValue(component,out var made) && made.Birth is { } birth) { key=birth; return true; }
		key=default; return false;
	}
	private void PublishExceptions(Authored made,CastEventKey birth)
	{
		if (made.Conflicts==null) return;
		foreach (var entry in made.Conflicts) {
			if (IsPrivateCast) OwnerCastReconciliation.RequestCorrection(birth);
			else CastHandleExceptions.Publish(birth,entry.Registration,entry.Actual,entry.Component);
		}
		made.Conflicts=null;
	}
	internal void AcceptRegistrationException(CastEventKey birth,CastEventKey register,int actual)
	{
		if (OwnerCastReconciliation.Closed(register.Cast)) return;
		if (_replayHandles.TryGetValue(register.Cast,out var known) && known.TryGetValue((register.PathHigh,register.PathLow),out int local) && local!=actual)
			OwnerCastReconciliation.RequestCorrection(birth);
	}
	internal void FinishRegistrations(uint through,IReadOnlySet<uint> open)
	{
		foreach (var pair in _replayHandles)
			if (pair.Key.Input<=through && !open.Contains(pair.Key.Input)) _replayHandles.Remove(pair.Key);
		CastHandleExceptions.Finish(through,open);
	}
	internal override void ObserveHandle(NoitaEntity entity,NoitaComponent component=null)
	{
		if (CastEvents.Current is not { } reader) return;
		if (entity==UpdatedEntity && (component==null || component==UpdatedComponent)) return;
		if (component!=null && DirectKey(component,out var direct)) OwnerCastReconciliation.ReadFrom(direct,reader);
		else if (CastPredictionBridge.TryKey(entity,out var birth) && birth!=reader)
			OwnerCastReconciliation.ReadFrom(birth,reader);
	}
}
