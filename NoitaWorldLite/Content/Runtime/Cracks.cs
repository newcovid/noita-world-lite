using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Noita's crack walkers in play (the crack rows): the entities of crack.xml and crack_ice.xml carry a <see
/// cref="CrackWalker"/>, which cracks the rigid bodies' pixels it walks over (paler, a point of hp off) and, dying
/// off the edge of a body, breaks the cracked pixels off it (<see cref="BodyDamage.CrackOff"/>). A body of a
/// crackable material that hits something fast enough starts a walker in the simulation that owns its contact.
/// </summary>
public static class Cracks
{
	public const string File = "data/entities/misc/crack.xml";

	/// <summary>Walkers started by impacts, and body pixels cracked, so far (tests).</summary>
	public static int Started, Cracked;

	private static readonly HashSet<string> Noted = new();

	internal static void Note(string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"Cracks [{key}]: {what}.");
	}

	private static bool Crackable(string material)
	{
		ushort m = Matter.Id(material);
		return m != 0 && MatterSystem.Rules is { } rules && rules.Crackable[m];
	}
	private static bool Crackable(ushort material) => material != 0 && MatterSystem.Rules is { } rules && rules.Crackable[material];

	/// <summary>
	/// After a physics step: each new contact of a dynamic crackable body whose own point velocity was over 5 of
	/// Noita's Box2D units (10 px) a second starts a crack walker, at chance |v| / 10, one pixel back from the contact
	/// point into the body, heading back along its motion (Noita's collision handler).
	/// </summary>
	public static void AfterStep(PhysicsWorld pw) => AfterStep(pw, TWorld.Instance);

	internal static void AfterStep(PhysicsWorld pw, SpellWorld world)
	{
		if (world == null || MatterSystem.Rules == null)
			return;
		foreach (var contact in pw.NewContacts) {
			Impact(pw, contact.A, contact.At, contact.VelocityA, world);
			Impact(pw, contact.B, contact.At, contact.VelocityB, world);
		}
	}

	private static void Impact(PhysicsWorld physics, Body body, System.Numerics.Vector2 at, System.Numerics.Vector2 velocity, SpellWorld world)
	{
		if (body.Type() != BodyType.Dynamic || body.UserData is not NoitaEntity { Alive: true } e || e.Host != null) return;
		float speed = velocity.Length() / PhysicsWorld.PxPerMeter;
		if (speed <= 5) return;
		bool eligible = OwnerBodies.Current?.HasCrackMaterial(body) == true ||
			(e.First<FallingGround>() is { } loose && loose.Body == body ? Crackable(loose.Material) :
			BodyDamage.Shapes(e, body).Any(s => Crackable(s.shape.BridgeMaterial)));
		if (!eligible) return;
		var cause = CastBodyContacts.Next(physics, body);
		if (world.IsPrivateCast && !cause.HasValue) return;
		using var contact = new CastEvents.Scope(cause);
		if (R.Float(0, 10) > speed) return;
		var dir = System.Numerics.Vector2.Normalize(velocity);
		try {
			using var origin = TerrainProtection.Enter(e);
			if (world.Spawn(File, at.X - dir.X, at.Y - dir.Y) is { } crack && crack.First<ElectricityBehaviour>()?.Crack is { } walker) {
				(walker.DirX, walker.DirY) = (-dir.X * 5, -dir.Y * 5);
				if (!world.IsPrivateCast) Started++;
			}
		}
		catch (PredictionTerrainUnavailableException error) when (world.IsPrivateCast && cause.HasValue) {
			OwnerCastReconciliation.Suspend(cause.Value, error);
		}
	}

	/// <summary>The cells a walker cracks this frame: body pixels near it, then the matter's.</summary>
	internal sealed class Target : ICrackTarget
	{
		private readonly List<(NoitaEntity e, Body body)> _near = new();
		private readonly HashSet<PhysicsImageShapeBehaviour> _changed = new();
		private readonly HashSet<FallingGround> _changedLoose = new();

		/// <summary>Gathers the bodies whose images may reach within 16 px of the walker this frame.</summary>
		public void Around(float x, float y)
		{
			_near.Clear();
			if (PhysicsSystem.World is not { OwnedBodies.Count: > 0 } pw)
				return;
			foreach (Body body in pw.OwnedBodies) {
				if (body.UserData is not NoitaEntity { Alive: true } e || e.Host != null)
					continue;
				System.Numerics.Vector2 p = body.GetPosition() * PhysicsWorld.PxPerMeter;
				float reach = 16;
				if (e.First<FallingGround>() is { } loose && loose.Body == body)
					reach += loose.Mask.GetLength(0) + loose.Mask.GetLength(1) + MathF.Abs(loose.Pivot.X) + MathF.Abs(loose.Pivot.Y);
				foreach (var (_, mask, _, _) in BodyDamage.Shapes(e, body))
					reach = Math.Max(reach, mask.GetLength(0) + mask.GetLength(1) + 16);
				if (MathF.Abs(p.X - x) <= reach && MathF.Abs(p.Y - y) <= reach)
					_near.Add((e, body));
			}
		}

		private bool Find(int x, int y, out NoitaEntity entity, out Body hit, out PhysicsImageShapeBehaviour shape, out FallingGround loose, out int ix, out int iy)
		{
			var centre = new System.Numerics.Vector2(x + 0.5f, y + 0.5f) / PhysicsWorld.PxPerMeter;
			foreach (var (e, body) in _near) {
				if (e.First<FallingGround>() is { } part && part.Body == body) {
					System.Numerics.Vector2 local = body.GetLocalPoint(centre) * PhysicsWorld.PxPerMeter;
					int px = (int)MathF.Floor(local.X + part.Pivot.X), py = (int)MathF.Floor(local.Y + part.Pivot.Y);
					if ((uint)px < (uint)part.Mask.GetLength(0) && (uint)py < (uint)part.Mask.GetLength(1) && part.Mask[px, py] && Crackable(part.MaterialAt(px, py))) {
						(entity, hit, shape, loose, ix, iy) = (e, body, null, part, px, py);
						return true;
					}
				}
				foreach (var (s, mask, pivot, material) in BodyDamage.Shapes(e, body)) {
					System.Numerics.Vector2 local = body.GetLocalPoint(centre) * PhysicsWorld.PxPerMeter;
					int px = (int)MathF.Floor(local.X + pivot.X), py = (int)MathF.Floor(local.Y + pivot.Y);
					if ((uint)px < (uint)mask.GetLength(0) && (uint)py < (uint)mask.GetLength(1) && mask[px, py] && Crackable(s.MaterialAt(px, py))) {
						(entity, hit, shape, loose, ix, iy) = (e, body, s, null, px, py);
						return true;
					}
				}
			}
			(entity, hit, shape, loose, ix, iy) = (null, null, null, null, 0, 0);
			return false;
		}

		public bool Crack(int x, int y)
		{
			if (OwnerBodies.Current?.CrackAt(x, y) == true) return true;
			if (Find(x, y, out _, out var hit, out var shape, out var loose, out int ix, out int iy)) {
				CastIslandReplica.Mutation(PhysicsSystem.World, hit, 7u);
				if (loose != null) {
					loose.Crack(ix, iy);
					_changedLoose.Add(loose);
				}
				else {
					var mask = shape.Mask;
					shape.Crack(ix, iy, mask.GetLength(0), mask.GetLength(1));
					_changed.Add(shape);
				}
				Cracked++;
				return true;
			}
			if (MatterSystem.World is not { } cells) return false;
			if (cells.CrackCell(x, y)) { Cracked++; return true; }
			return Crackable(cells.MaterialAt(x, y));
		}

		public void Break(int x, int y)
		{
			if (OwnerBodies.Current?.BreakCrackedAt(x, y) == true) return;
			if (Find(x, y, out NoitaEntity e, out Body body, out _, out _, out _, out _))
				BodyDamage.CrackOff(e, body);
		}

		/// <summary>The bodies' pictures with this frame's cracks.</summary>
		public void Show()
		{
			foreach (PhysicsImageShapeBehaviour s in _changed)
				if (s.Entity?.Alive == true)
					s.Redraw();
			_changed.Clear();
			foreach (FallingGround part in _changedLoose)
				if (part.Entity?.Alive == true) part.Redraw();
			_changedLoose.Clear();
		}
	}

}
