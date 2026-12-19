using System.Collections.Generic;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerSpellWorld
{
	private readonly record struct KnownDraw(uint Ordinal, double Before, long Order);
	private struct CallbackDraws
	{
		internal CastEventKey? Entity;
		internal KnownDraw First;
		internal List<KnownDraw> More;
		internal bool TryGet(uint ordinal,out KnownDraw result)
		{
			if (First.Ordinal==ordinal) { result=First; return true; }
			if (More!=null) foreach (var row in More) if (row.Ordinal==ordinal) { result=row; return true; }
			result=default; return false;
		}
	}
	private readonly Dictionary<CastInputKey,Dictionary<(ulong,ulong),CallbackDraws>> _luaDraws = new();

	// Explicitly seeded local Lua needs no traffic. If a nested external operation consumed the
	// server's stream between two such draws, its exceptional receipt can still find the actual read.
	internal void RememberLuaDraw(CastEventKey callback,uint ordinal,double before)
	{
		if (!_luaDraws.TryGetValue(callback.Cast,out var scopes)) _luaDraws[callback.Cast]=scopes=new();
		var path=(callback.PathHigh,callback.PathLow);
		ref var calls=ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(scopes,path,out bool exists);
		var draw=new KnownDraw(ordinal,before,OwnerCastReconciliation.ReadOrder());
		if (!exists) {
			calls.Entity=UpdatedEntity!=null && CastPredictionBridge.TryKey(UpdatedEntity,out var owner) ? owner : null;
			calls.First=draw;
		} else (calls.More??=new()).Add(draw);
	}
	internal bool ReceivedKnownLuaDraw(CastScriptFact fact)
	{
		if (fact.Address.Kind!=CastScriptKind.RandomCursor || fact.Event is not { } key ||
			!_luaDraws.TryGetValue(key.Cast,out var scopes) ||
			!scopes.TryGetValue((fact.Address.CallbackHigh,fact.Address.CallbackLow),out var calls) ||
			!calls.TryGet(fact.Address.Draw,out var draw)) return false;
		var callback=new CastEventKey(key.Cast,fact.Address.CallbackHigh,fact.Address.CallbackLow);
		if ((double)fact.Value!=draw.Before) OwnerCastReconciliation.ChangedCursor(callback,calls.Entity,draw.Order);
		return true;
	}
	internal void ForgetLuaDraws(CastInputKey input) => _luaDraws.Remove(input);
}
