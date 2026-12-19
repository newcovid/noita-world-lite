using System;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Core.Entities;

/// <summary>projectile pass chooses the first registered hittable box. Numeric Lua handles can be signed
/// allocations, so the two orders are independent. Only actual hitboxes need this state.</summary>
internal static class HitboxRegistration
{
	internal sealed record Birth(long Frame, int Ordinal, bool Authoritative);
	private static readonly ConditionalWeakTable<NoitaComponent,Birth> Births = new();
	internal static bool Has(NoitaComponent component) => Births.TryGetValue(component,out _);
	internal static Birth Read(NoitaComponent component) => Births.TryGetValue(component,out var birth) ? birth : new(0,component.Id,true);
	internal static void Remember(NoitaComponent component,long frame,int ordinal,bool authoritative)
	{
		if (ordinal<=0 || frame<0) throw new ArgumentOutOfRangeException(nameof(ordinal));
		Births.Add(component,new(frame,ordinal,authoritative));
	}
	internal static int Compare(NoitaComponent a,NoitaComponent b,bool requireKnown)
	{
		var first=Read(a); var second=Read(b);
		int byFrame=first.Frame.CompareTo(second.Frame);
		if (byFrame!=0) return byFrame;
		if (requireKnown && first.Authoritative!=second.Authoritative)
			throw new InvalidOperationException("awaiting the server registration order of overlapping same-frame hitboxes");
		int byOrder=first.Ordinal.CompareTo(second.Ordinal);
		return byOrder!=0 ? byOrder : a.Id.CompareTo(b.Id);
	}
}
