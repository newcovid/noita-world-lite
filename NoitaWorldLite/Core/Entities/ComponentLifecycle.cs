using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>Host policies already used by gameplay and headless wand generation. They intentionally differ:
/// gameplay registers disabled native components, stops activation on death, and checks ownership on update.</summary>
public readonly record struct ComponentLifecyclePolicy(bool InitializeDisabled, bool StopInitializationOnDeath, bool CheckOwner)
{
	public static readonly ComponentLifecyclePolicy Gameplay = new(true, true, true);
	public static readonly ComponentLifecyclePolicy Headless = new(false, false, false);
}

/// <summary>Shared component mechanics. The host chooses the phase and child traversal. Each activation
/// retains the entity's ordered membership while its callbacks run.</summary>
public sealed class ComponentLifecycle
{
	private readonly ComponentLifecyclePolicy _policy;
	private readonly Action<NoitaComponent, Action> _invoke;
	private readonly Action<NoitaComponent> _invokeAdded;

	public ComponentLifecycle(ComponentLifecyclePolicy policy, Action<NoitaComponent, Action> invoke)
	{
		_policy = policy;
		_invoke = invoke;
	}

	public ComponentLifecycle(ComponentLifecyclePolicy policy, Action<NoitaComponent> invokeAdded)
	{
		_policy = policy;
		_invokeAdded = invokeAdded;
	}

	[ThreadStatic] private static NoitaComponent[] t_sortSrc;
	[ThreadStatic] private static NoitaComponent[] t_sortDst;
	[ThreadStatic] private static int[] t_orderSrc;
	[ThreadStatic] private static int[] t_orderDst;

	public static void Sort(NoitaEntity entity)
	{
		if (!entity.ComponentOrderDirty)
			return;
		var components = entity.Components;
		int count = components.Count;
		if (count <= 1) {
			entity.ComponentOrderDirty = false;
			return;
		}
		bool sorted = true;
		int prevOrder = OrderOf(components[0]);
		for (int i = 1; i < count; i++) {
			int curOrder = OrderOf(components[i]);
			if (curOrder < prevOrder) {
				sorted = false;
				break;
			}
			prevOrder = curOrder;
		}
		if (sorted) {
			entity.ComponentOrderDirty = false;
			return;
		}
		List<NoitaComponent> list = entity.BeginComponentSort();
		// Authored entities usually have <= 64 components. Keep equal-priority registration order with zero allocations.
		if (count <= 64) {
			for (int i = 1; i < count; i++) {
				NoitaComponent next = list[i];
				int order = OrderOf(next), at = i;
				while (at > 0 && OrderOf(list[at - 1]) > order) {
					list[at] = list[at - 1];
					at--;
				}
				if (at != i) list[at] = next;
			}
			entity.ComponentOrderDirty = false;
			return;
		}
		StableMergeSort(list, count);
		entity.ComponentOrderDirty = false;
	}

	private static void StableMergeSort(List<NoitaComponent> list, int count)
	{
		NoitaComponent[] src = t_sortSrc;
		NoitaComponent[] dst = t_sortDst;
		int[] ordSrc = t_orderSrc;
		int[] ordDst = t_orderDst;
		t_sortSrc = null;
		t_sortDst = null;
		t_orderSrc = null;
		t_orderDst = null;
		if (src == null || src.Length < count) {
			int cap = Math.Max(128, count);
			src = new NoitaComponent[cap];
			dst = new NoitaComponent[cap];
			ordSrc = new int[cap];
			ordDst = new int[cap];
		}
		try {
			for (int i = 0; i < count; i++) {
				NoitaComponent c = list[i];
				src[i] = c;
				ordSrc[i] = OrderOf(c);
			}
			for (int width = 1; width < count; width <<= 1) {
				for (int start = 0; start < count; start += width << 1) {
					int mid = Math.Min(start + width, count);
					int end = Math.Min(start + (width << 1), count);
					int i = start, j = mid, k = start;
					while (i < mid && j < end) {
						if (ordSrc[i] <= ordSrc[j]) {
							dst[k] = src[i];
							ordDst[k++] = ordSrc[i++];
						}
						else {
							dst[k] = src[j];
							ordDst[k++] = ordSrc[j++];
						}
					}
					while (i < mid) {
						dst[k] = src[i];
						ordDst[k++] = ordSrc[i++];
					}
					while (j < end) {
						dst[k] = src[j];
						ordDst[k++] = ordSrc[j++];
					}
				}
				(src, dst) = (dst, src);
				(ordSrc, ordDst) = (ordDst, ordSrc);
			}
			for (int i = 0; i < count; i++)
				list[i] = src[i];
		}
		finally {
			Array.Clear(src, 0, count);
			Array.Clear(dst, 0, count);
			t_sortSrc ??= src;
			t_sortDst ??= dst;
			t_orderSrc ??= ordSrc;
			t_orderDst ??= ordDst;
		}
	}

	private static int OrderOf(NoitaComponent component) => component is IOrdered ordered ? ordered.Order : 50;

	public void Initialize(NoitaEntity entity)
	{
		using var components = entity.ReadComponents();
		foreach (var component in components)
			if (!InitializeMember(entity, component)) break;
	}

	public void Initialize(NoitaEntity entity, IEnumerable<NoitaComponent> components)
	{
		foreach (var component in components)
			if (!InitializeMember(entity, component)) break;
	}

	private bool InitializeMember(NoitaEntity entity, NoitaComponent component)
	{
		if (_policy.StopInitializationOnDeath && !entity.Alive) return false;
		if (_policy.InitializeDisabled || component.Enabled) {
			if (_invokeAdded != null) _invokeAdded(component);
			else _invoke(component, component.EnsureAddedCallback);
		}
		return true;
	}

	/// <summary>Initialization may disable, kill or reparent a component. Recheck before the host's update callback.
	/// Removing a component from the registry alone does not change an already captured phase snapshot.</summary>
	public bool PrepareUpdate(NoitaEntity entity, NoitaComponent component)
	{
		if (!Eligible()) return false;
		if (component.LifecycleAdded) return true;
		if (_invokeAdded != null) _invokeAdded(component);
		else _invoke(component, component.EnsureAddedCallback);
		return Eligible();
		bool Eligible() => component.Enabled && entity.Alive && (!_policy.CheckOwner || component.Entity == entity);
	}
}
