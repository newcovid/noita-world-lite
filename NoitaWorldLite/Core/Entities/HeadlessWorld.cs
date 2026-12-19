using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// A world with no game behind it: entities load, activate (OnAdded, scripts on_added) and tick, but nothing is drawn or
/// collides. Used for wand generation and headless tests.
/// </summary>
public class HeadlessWorld : EntityWorld
{
	public readonly List<NoitaEntity> Live = new();
	private readonly ComponentLifecycle _lifecycle = new(ComponentLifecyclePolicy.Headless, static c => c.EnsureAdded());

	protected override void OnRegistered(NoitaEntity e) => Live.Add(e);

	public override NoitaEntity Load(string file, float x, float y)
	{
		NoitaEntity e = Factory?.Create(this, file, x, y);
		if (e != null)
			Activate(e);
		return e;
	}

	public void Activate(NoitaEntity e)
	{
		ComponentLifecycle.Sort(e);
		_lifecycle.Initialize(e);
		if (e.HasChildren)
			foreach (NoitaEntity child in e.Children.ToArray())
				Activate(child);
	}

	public override void OnComponentAddedLive(NoitaComponent component) => component.EnsureAdded();

	public void Tick()
	{
		FrameCounter++;
		foreach (NoitaEntity e in Live.ToArray()) {
			if (!e.Alive)
				continue;
			UpdatedEntity = e;
			using var components = e.ReadComponents();
			foreach (NoitaComponent c in components)
				if (_lifecycle.PrepareUpdate(e, c)) c.Update();
		}
		Live.RemoveAll(e => !e.Alive);
	}
}
