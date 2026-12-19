using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>The current recipient's pre-payment HP is visible only to its synchronous Lua damage receiver.</summary>
internal static class DamageCallbackHealth
{
	private readonly record struct Snapshot(NoitaComponent Model, double? Hp);
	[ThreadStatic] private static List<Snapshot> _stack;

	internal static bool HasPayment(double amount, bool instantKill) => instantKill || amount > 0;

	internal readonly struct Scope : IDisposable
	{
		private readonly int _depth;
		internal Scope(NoitaEntity recipient, double? hp)
		{
			_stack ??= new(4);
			_depth = _stack.Count;
			NoitaComponent model = hp.HasValue ? recipient.First("DamageModelComponent") : null;
			Invalidate(model);
			_stack.Add(new(model, hp));
		}
		public void Dispose() => _stack.RemoveAt(_depth);
	}

	internal static object Read(NoitaComponent component, string field)
	{
		if (field == "hp" && _stack is { Count: > 0 } && _stack[^1] is { Hp: double hp } top && ReferenceEquals(component, top.Model))
			return hp;
		return component.Get(field);
	}

	internal static void Written(NoitaComponent component, string field)
	{
		if (field == "hp") Invalidate(component);
	}

	private static void Invalidate(NoitaComponent model)
	{
		if (model == null || _stack == null) return;
		for (int i = _stack.Count - 1; i >= 0; i--)
			if (ReferenceEquals(_stack[i].Model, model)) _stack[i] = default;
	}
}
