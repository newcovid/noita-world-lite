using System;
using System.Collections.Generic;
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
		return m != 0 && MatterSystem.Rules is { } rules && IsCrackableId(rules.Crackable, m);
	}
	private static bool Crackable(ushort material) =>
		material != 0 && MatterSystem.Rules is { } rules && IsCrackableId(rules.Crackable, material);
	private static bool IsCrackableId(bool[] crackable, ushort material) =>
		material != 0 && material < crackable.Length && crackable[material];
	private static bool IsCrackableMaterial(bool[] crackable, string material) =>
		IsCrackableId(crackable, Matter.Id(material));

	private static bool HasCrackableShapeBridgeMaterial(NoitaEntity e, Body body)
	{
		if (BodyRig.Of(e) != null) {
			foreach (PhysicsImageShapeBehaviour s in e.ComponentsOf<PhysicsImageShapeBehaviour>())
				if (s.Body == body && s.Mask != null && Crackable(s.BridgeMaterial))
					return true;
			return false;
		}
		return e.First<PhysicsBodyBehaviour>() is { Body: { } b, ImageShape: { Mask: not null } shape } &&
			b == body && Crackable(shape.BridgeMaterial);
	}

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
			HasCrackableShapeBridgeMaterial(e, body));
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
		private const float CoordLimit = 4_000_000f;

		private readonly struct BodyShape(PhysicsImageShapeBehaviour shape, Vector2 pivot)
		{
			public readonly PhysicsImageShapeBehaviour Shape = shape;
			public readonly Vector2 Pivot = pivot;
		}

		private readonly struct Candidate(
			NoitaEntity entity, Body body, FallingGround loose,
			PhysicsImageShapeBehaviour singleShape, Vector2 singleShapePivot,
			int extraShapeStart, int extraShapeCount,
			float posX, float posY, float reach)
		{
			public readonly NoitaEntity Entity = entity;
			public readonly Body Body = body;
			public readonly FallingGround Loose = loose;
			public readonly PhysicsImageShapeBehaviour SingleShape = singleShape;
			public readonly Vector2 SingleShapePivot = singleShapePivot;
			public readonly int ExtraShapeStart = extraShapeStart;
			public readonly int ExtraShapeCount = extraShapeCount;
			public readonly float PosX = posX;
			public readonly float PosY = posY;
			public readonly float Reach = reach;
		}

		private readonly List<Candidate> _candidates = new();
		private readonly List<BodyShape> _extraShapes = new();
		private readonly IntBoxSpatialIndex _bodyIndex = new(cellShift: 6);
		private readonly List<int> _queryHits = new();
		private readonly List<int> _near = new();
		private readonly HashSet<PhysicsImageShapeBehaviour> _changed = new();
		private readonly HashSet<FallingGround> _changedLoose = new();

		private PhysicsWorld _indexWorld;
		private int _indexBodySetVersion = -1;
		private bool _inPass;
		private bool _indexValid;
		private bool _hasExtremeCoords;
		private float _queryX, _queryY;
		private bool _hasQuery;
		private bool _nearPopulated;

		internal void BeginPass()
		{
			_inPass = true;
			InvalidateBodyIndex();
		}

		internal void EndPass()
		{
			_inPass = false;
			InvalidateBodyIndex();
			_hasQuery = false;
			_nearPopulated = false;
			_near.Clear();
			_queryHits.Clear();
			_candidates.Clear();
			_extraShapes.Clear();
			_bodyIndex.Clear();
		}

		private void InvalidateBodyIndex()
		{
			_indexValid = false;
			_indexWorld = null;
			_indexBodySetVersion = -1;
			_hasExtremeCoords = false;
		}

		private static bool MayBeCrackable(bool[] crackable, PhysicsImageShapeBehaviour shape)
		{
			if (shape.PixelMaterials != null)
				return true;
			return IsCrackableMaterial(crackable, shape.S("material"));
		}

		/// <summary>Records the walker's position so nearby crackable bodies are gathered lazily when a step inspects bodies.</summary>
		public void Around(float x, float y)
		{
			_queryX = x;
			_queryY = y;
			_hasQuery = true;
			_nearPopulated = false;
			_near.Clear();
			if (!_inPass)
				InvalidateBodyIndex();
		}

		private void EnsureBodyIndex(PhysicsWorld pw)
		{
			var owned = pw.OwnedBodies;
			int version = pw.BodySetVersion;
			if (_indexValid && ReferenceEquals(_indexWorld, pw) && _indexBodySetVersion == version)
				return;
			_candidates.Clear();
			_extraShapes.Clear();
			_bodyIndex.BeginBuild();
			_indexWorld = pw;
			_indexBodySetVersion = version;
			_hasExtremeCoords = false;
			_indexValid = true;
			var rules = MatterSystem.Rules;
			if (rules == null || owned.Count == 0) {
				_bodyIndex.EndBuild();
				return;
			}
			bool[] crackable = rules.Crackable;
			float pxPerMeter = PhysicsWorld.PxPerMeter;
			for (int i = 0; i < owned.Count; i++) {
				Body body = owned[i];
				if (body.UserData is not NoitaEntity { Alive: true } e || e.Host != null)
					continue;
				float reach = 16f;
				FallingGround crackableLoose = null;
				if (e.First<FallingGround>() is { } loose && loose.Body == body && loose.Mask is { } looseMask) {
					reach += looseMask.GetLength(0) + looseMask.GetLength(1) + MathF.Abs(loose.Pivot.X) + MathF.Abs(loose.Pivot.Y);
					if (loose.PixelMaterials != null || IsCrackableMaterial(crackable, loose.Material))
						crackableLoose = loose;
				}
				PhysicsImageShapeBehaviour singleShape = null;
				Vector2 singlePivot = default;
				int extraStart = _extraShapes.Count;
				int extraCount = 0;
				if (BodyRig.Of(e) != null) {
					foreach (PhysicsImageShapeBehaviour s in e.ComponentsOf<PhysicsImageShapeBehaviour>()) {
						if (s.Body != body || s.Mask is not { } mask)
							continue;
						reach = Math.Max(reach, mask.GetLength(0) + mask.GetLength(1) + 16);
						if (!MayBeCrackable(crackable, s))
							continue;
						if (singleShape == null) {
							singleShape = s;
							singlePivot = s.Pivot;
						}
						else {
							_extraShapes.Add(new BodyShape(s, s.Pivot));
							extraCount++;
						}
					}
				}
				else if (e.First<PhysicsBodyBehaviour>() is { Body: { } b, ImageShape: { Mask: { } mask } shape } pb && b == body) {
					reach = Math.Max(reach, mask.GetLength(0) + mask.GetLength(1) + 16);
					if (MayBeCrackable(crackable, shape)) {
						singleShape = shape;
						singlePivot = pb.ImagePivot;
					}
				}
				if (crackableLoose == null && singleShape == null)
					continue;
				System.Numerics.Vector2 p = body.GetPosition() * pxPerMeter;
				if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(reach)) {
					if (extraCount > 0)
						_extraShapes.RemoveRange(extraStart, extraCount);
					continue;
				}
				_candidates.Add(new Candidate(e, body, crackableLoose, singleShape, singlePivot, extraStart, extraCount, p.X, p.Y, reach));
				if (MathF.Abs(p.X) + reach > CoordLimit || MathF.Abs(p.Y) + reach > CoordLimit) {
					_hasExtremeCoords = true;
					_bodyIndex.Add(0, 0, 0, 0);
				}
				else {
					int x0 = (int)Math.Floor((double)p.X - reach) - 1;
					int y0 = (int)Math.Floor((double)p.Y - reach) - 1;
					int x1 = (int)Math.Ceiling((double)p.X + reach) + 1;
					int y1 = (int)Math.Ceiling((double)p.Y + reach) + 1;
					_bodyIndex.Add(x0, y0, x1, y1);
				}
			}
			_bodyIndex.EndBuild();
		}

		private void EnsureNear()
		{
			if (_nearPopulated)
				return;
			_nearPopulated = true;
			_near.Clear();
			if (!_hasQuery || !float.IsFinite(_queryX) || !float.IsFinite(_queryY))
				return;
			if (PhysicsSystem.World is not { OwnedBodies.Count: > 0 } pw)
				return;
			EnsureBodyIndex(pw);
			int count = _candidates.Count;
			if (count == 0)
				return;
			if (_hasExtremeCoords || MathF.Abs(_queryX) > CoordLimit || MathF.Abs(_queryY) > CoordLimit) {
				for (int i = 0; i < count; i++) {
					Candidate c = _candidates[i];
					if (MathF.Abs(c.PosX - _queryX) <= c.Reach && MathF.Abs(c.PosY - _queryY) <= c.Reach)
						_near.Add(i);
				}
				return;
			}
			int qx = (int)MathF.Floor(_queryX);
			int qy = (int)MathF.Floor(_queryY);
			_bodyIndex.CollectContaining(qx, qy, _queryHits);
			for (int i = 0; i < _queryHits.Count; i++) {
				int idx = _queryHits[i];
				Candidate c = _candidates[idx];
				if (MathF.Abs(c.PosX - _queryX) <= c.Reach && MathF.Abs(c.PosY - _queryY) <= c.Reach)
					_near.Add(idx);
			}
		}

		private bool Find(int x, int y, out NoitaEntity entity, out Body hit, out PhysicsImageShapeBehaviour shape, out FallingGround loose, out int ix, out int iy)
		{
			EnsureNear();
			int nearCount = _near.Count;
			if (nearCount == 0 || MatterSystem.Rules is not { } rules) {
				(entity, hit, shape, loose, ix, iy) = (null, null, null, null, 0, 0);
				return false;
			}
			bool[] crackable = rules.Crackable;
			float pxPerMeter = PhysicsWorld.PxPerMeter;
			var centre = new System.Numerics.Vector2(x + 0.5f, y + 0.5f) / pxPerMeter;
			for (int ni = 0; ni < nearCount; ni++) {
				Candidate c = _candidates[_near[ni]];
				Body body = c.Body;
				System.Numerics.Vector2 local = body.GetLocalPoint(centre) * pxPerMeter;
				if (c.Loose is { } part && part.Mask is { } lMask) {
					int px = (int)MathF.Floor(local.X + part.Pivot.X), py = (int)MathF.Floor(local.Y + part.Pivot.Y);
					if ((uint)px < (uint)lMask.GetLength(0) && (uint)py < (uint)lMask.GetLength(1) && lMask[px, py] &&
						IsCrackableId(crackable, part.MaterialAt(px, py))) {
						(entity, hit, shape, loose, ix, iy) = (c.Entity, body, null, part, px, py);
						return true;
					}
				}
				if (c.SingleShape is { } firstShape) {
					bool[,] mask = firstShape.Mask;
					if (mask != null) {
						int px = (int)MathF.Floor(local.X + c.SingleShapePivot.X), py = (int)MathF.Floor(local.Y + c.SingleShapePivot.Y);
						if ((uint)px < (uint)mask.GetLength(0) && (uint)py < (uint)mask.GetLength(1) && mask[px, py] &&
							IsCrackableId(crackable, firstShape.MaterialAt(px, py))) {
							(entity, hit, shape, loose, ix, iy) = (c.Entity, body, firstShape, null, px, py);
							return true;
						}
					}
					int extraEnd = c.ExtraShapeStart + c.ExtraShapeCount;
					for (int si = c.ExtraShapeStart; si < extraEnd; si++) {
						BodyShape bs = _extraShapes[si];
						bool[,] emask = bs.Shape.Mask;
						if (emask == null) continue;
						int px = (int)MathF.Floor(local.X + bs.Pivot.X), py = (int)MathF.Floor(local.Y + bs.Pivot.Y);
						if ((uint)px < (uint)emask.GetLength(0) && (uint)py < (uint)emask.GetLength(1) && emask[px, py] &&
							IsCrackableId(crackable, bs.Shape.MaterialAt(px, py))) {
							(entity, hit, shape, loose, ix, iy) = (c.Entity, body, bs.Shape, null, px, py);
							return true;
						}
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
			if (OwnerBodies.Current?.BreakCrackedAt(x, y) == true) {
				InvalidateBodyIndex();
				_nearPopulated = false;
				_near.Clear();
				return;
			}
			if (Find(x, y, out NoitaEntity e, out Body body, out _, out _, out _, out _)) {
				InvalidateBodyIndex();
				_nearPopulated = false;
				_near.Clear();
				BodyDamage.CrackOff(e, body);
			}
		}

		/// <summary>The bodies' pictures with this frame's cracks.</summary>
		public void Show()
		{
			if (_changed.Count != 0) {
				foreach (PhysicsImageShapeBehaviour s in _changed)
					if (s.Entity?.Alive == true)
						s.Redraw();
				_changed.Clear();
			}
			if (_changedLoose.Count != 0) {
				foreach (FallingGround part in _changedLoose)
					if (part.Entity?.Alive == true) part.Redraw();
				_changedLoose.Clear();
			}
		}
	}

}
