using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

internal static class CastBodyBindings
{
	internal static void Rebind(NoitaEntity entity, PhysicsWorld physics, IReadOnlyDictionary<Body, Body> bodies,
		IReadOnlyDictionary<PhysicsWorld.Link, PhysicsWorld.Link> links)
	{
		foreach (var c in entity.Components) {
			switch (c) {
				case PhysicsBodyBehaviour component: component.Rebind(physics, bodies); break;
				case PhysicsImageShapeBehaviour image when image.Body is { } old:
					image.Body = bodies.GetValueOrDefault(old); break;
				case FallingGround ground: ground.Rebind(physics, bodies); break;
			}
		}
		BodyRig.Of(entity)?.Rebind(physics, bodies, links);
	}
}

public sealed partial class PhysicsBodyBehaviour
{
	internal void Rebind(PhysicsWorld world, IReadOnlyDictionary<Body, Body> bodies)
	{
		_world = world;
		if (_body != null) _body = bodies.GetValueOrDefault(_body);
		NormalBodyVisual.Register(_body, Entity);
	}
}

public sealed partial class FallingGround
{
	internal void Rebind(PhysicsWorld world, IReadOnlyDictionary<Body, Body> bodies)
	{
		_world = world;
		if (_body != null) _body = bodies.GetValueOrDefault(_body);
	}
}

public sealed partial class BodyRig
{
	internal void Rebind(PhysicsWorld world, IReadOnlyDictionary<Body, Body> bodies,
		IReadOnlyDictionary<PhysicsWorld.Link, PhysicsWorld.Link> links)
	{
		_world = world;
		foreach (int id in Bodies.Keys.ToArray()) {
			if (bodies.TryGetValue(Bodies[id], out var next)) Bodies[id] = next;
			else Bodies.Remove(id);
		}
		if (Root != null) Root = bodies.GetValueOrDefault(Root);
		var positions = _unrotatedBodyPositions.ToArray();
		_unrotatedBodyPositions.Clear();
		foreach (var (old, position) in positions)
			if (bodies.TryGetValue(old, out var next)) _unrotatedBodyPositions.Add(next, position);
		var scaled = _scaled.ToArray();
		_scaled.Clear();
		foreach (var old in scaled)
			if (bodies.TryGetValue(old, out var next)) _scaled.Add(next);
		for (int i = Links.Count - 1; i >= 0; i--) {
			if (links.TryGetValue(Links[i], out var next)) Links[i] = next;
			else { Links[i].Broken = true; Links.RemoveAt(i); }
		}
		for (int i = _mutators.Count - 1; i >= 0; i--) {
			var (l, m) = _mutators[i];
			if (links.TryGetValue(l, out var next)) _mutators[i] = (next, m); else _mutators.RemoveAt(i);
		}
		for (int i = _joint1Motors.Count - 1; i >= 0; i--) {
			var (l, m) = _joint1Motors[i];
			if (links.TryGetValue(l, out var next)) _joint1Motors[i] = (next, m); else _joint1Motors.RemoveAt(i);
		}
		for (int i = _breakOnModified.Count - 1; i >= 0; i--) {
			var (l, a, b) = _breakOnModified[i];
			if (links.TryGetValue(l, out var next)) _breakOnModified[i] = (next, a == null ? null : bodies.GetValueOrDefault(a),
				b == null ? null : bodies.GetValueOrDefault(b));
			else _breakOnModified.RemoveAt(i);
		}
	}
}
