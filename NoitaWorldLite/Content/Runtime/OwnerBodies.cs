using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using NVec = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;
internal sealed partial class OwnerBodies : IDisposable
{
	internal sealed class Mirror(int id, Body body) : NoitaEntity
	{
		internal readonly int BodyId = id;
		internal readonly Body Body = body;
		internal int Registration;
		internal int LuaPublic;
		internal PhysicsBodyApi.Root[] LuaRoots;
		internal bool Hosted, Mortal, RootBody, ForceTarget;
		internal NoitaEntity Native;
		internal bool HasPose;
		internal Box2D.NetStandard.Numerics.Vector2d IndexedPosition;
		internal double IndexedAngle;
		internal CastEventKey? Birth, CutSource;
		internal readonly HashSet<OwnerBodyImage> CutImages = new();
		internal int Slot;
		internal readonly List<OwnerBodyImage> Images = new();
		internal readonly HashSet<CastEventKey> Dependencies = new();
		internal bool Tinted;
		internal bool HasLocalImage => Tinted || Dependencies.Count != 0;
		internal Vector2 Prior, Now;
		internal uint Handoff;
	}

	private readonly record struct Mutation(CastEventKey Event, long Frame, int Body, NVec Force, NVec? Point, bool Continuous, int Image = -1, int Pixel = -1, int Hp = 0, uint Colour = 0, ushort Material = 0, ushort Convert = 0, bool Removed = false, int X = 0, int Y = 0, float? Angular = null, BodyStains.Tint Tint = default, bool Crack = false, PhysicsBodyApi.Edit Pose = null);
	private readonly record struct Placed(Mirror Owner, OwnerBodyImage Image, int Layer, int Index);
	private readonly OwnerSpellWorld _world;
	private readonly CellWorld _cells;
	internal readonly List<PhysicsBodyBehaviour> Pending = new();
	private Dictionary<int, Mirror> _bodies = new();
	private readonly Dictionary<int, List<Mirror>> _byOwner = new();
	private readonly Dictionary<Body, Mirror> _byBody = new();
	private int _nextNative, _indexedVersion = -1;
	private bool _layoutDirty, _placing, _lagged, _covered, _hasCorpseCells;
	private readonly Dictionary<Body, int> _previousIds = new();
	private readonly Dictionary<CastEventKey, Rectangle> _awaitingBirth = new();
	private readonly Dictionary<long, Placed> _placed = new();
	private readonly Dictionary<long, RigidCell> _cellsByPosition = new();
	private readonly HashSet<(int, int)> _workers = new();
	private readonly HashSet<Mirror> _reshape = new();
	private readonly List<(CellChunk Chunk, int Row, ulong Bit, int Version)> _walls = new();
	private readonly List<Mutation> _journal = new();
	internal bool HasLocalChanges => _journal.Count != 0;
	internal bool Lagged => _lagged;
	private readonly CastRigidReads _vacant = new();
	private readonly HashSet<CastEventKey> _readScratch = new();
	private readonly Dictionary<uint, uint> _completed = new();
	private CastIslandFrame _basis;
	private long _frame;
	private bool _replaying;
	private HashSet<CastEventKey> _retainedBirths;
	internal PhysicsWorld Physics { get; private set; }
	internal static OwnerBodies Current => TerrainPrediction.SimulationMatter != null && OwnerCastRuntime.World is { } w && ReferenceEquals(w.Cells, TerrainPrediction.SimulationMatter) ? w.Bodies : null;

	internal OwnerBodies(OwnerSpellWorld world, CellWorld cells)
	{
		_world = world;
		_cells = cells;
		Physics = new(cells);
		_cells.RigidChanged = Changed;
		_cells.BeforeRigidRead = EnsurePlacement;
		Physics.BodyDestroyed += Forget;
		if (CastIslandReplica.Current is { } ready)
			Apply(ready);
	}

	internal void Require(Vector2 from, Vector2 to)
	{
		if (!CanReadSweep(from, to))
			throw new PredictionTerrainUnavailableException((int)(to.X / 16), (int)(to.Y / 16));
	}

	private bool CanReadSweep(Vector2 from, Vector2 to) => _basis != null && !_lagged && _covered && Has(from) && Has(to) &&
		(_awaitingBirth.Count == 0 || !PendingBodyIntersects(from, to));

	private bool PendingBodyIntersects(Vector2 from, Vector2 to)
	{
		var swept = new Rectangle((int)MathF.Min(from.X, to.X), (int)MathF.Min(from.Y, to.Y),
			Math.Max(1, (int)MathF.Ceiling(MathF.Abs(to.X - from.X)) + 1), Math.Max(1, (int)MathF.Ceiling(MathF.Abs(to.Y - from.Y)) + 1));
		foreach (var region in _awaitingBirth.Values)
			if (region.Intersects(swept)) return true;
		return false;
	}

	private Mirror ReadMirror(BinaryReader reader, int id, Body b)
	{
		var m = new Mirror(id, b) { Registration = reader.ReadInt32() };
		if (m.Registration == 0) return m;
		m.LuaPublic = reader.ReadInt32();
		if (m.LuaPublic < 0 || m.LuaPublic >= PhysicsBodyApi.FirstPrivate) throw new InvalidDataException("rigid public Lua handle");
		int rootCount = IslandSolver.Count(reader,4096);
		m.LuaRoots = new PhysicsBodyApi.Root[rootCount];
		for (int i = 0; i < rootCount; i++) {
			int component = reader.ReadInt32(), rank = reader.ReadInt32();
			bool handle = reader.ReadBoolean(), applies = reader.ReadBoolean();
			var pivot = new Vector2(reader.ReadSingle(), reader.ReadSingle());
			if (component <= 0 || rank < 0 || !handle && !applies || !float.IsFinite(pivot.X) || !float.IsFinite(pivot.Y))
				throw new InvalidDataException("rigid Lua component root");
			m.LuaRoots[i] = new(component, rank, handle, applies, pivot);
		}
		if (reader.ReadBoolean()) {
			m.Birth = CastEventKey.Read(reader);
			m.Slot = reader.ReadInt32();
			var guard = NetworkSession.Client.Guard;
			if (m.Birth.Value.Cast.WorldSession != guard.World.Session || m.Birth.Value.Cast.ActorSession != guard.ActorSession)
				throw new InvalidDataException("rigid birth belongs to another actor");
		}
		m.PersistentId = Protocol.Guid(reader);
		m.FilePath = Protocol.Text(reader);
		m.Hosted = reader.ReadBoolean();
		m.Mortal = reader.ReadBoolean();
		m.RootBody = reader.ReadBoolean();
		m.ForceTarget = reader.ReadBoolean();
		int count = IslandSolver.Count(reader, 2048);
		for (int i = 0; i < count; i++) m.Images.Add(OwnerBodyImage.Read(reader, b));
		return m;
	}

	private bool Has(Vector2 world) => _basis.View.Contains(new((ushort)(Math.Max(0, world.X) / (CellChunk.Size * NoitaScale.Px)), (ushort)(Math.Max(0, world.Y) / (CellChunk.Size * NoitaScale.Px))));
	internal bool CoversCell(int cx, int cy) => _covered && !_lagged && _basis != null &&
		cx is >= 0 and <= ushort.MaxValue && cy is >= 0 and <= ushort.MaxValue && _basis.View.Contains(new((ushort)cx, (ushort)cy));
	internal void Apply(CastIslandFrame frame)
	{
		if (_basis?.Revision >= frame.Revision)
			return;
		using var simulation = TerrainPrediction.BeginSimulation(_cells);
		var physics = new PhysicsWorld(_cells);
		var bodies = new Dictionary<int, Mirror>();
		using var stream = new MemoryStream(frame.Raw, writable: false);
		using var r = new BinaryReader(stream);
		int events = IslandSolver.Count(r, 65536);
		var official = new HashSet<CastEventKey>();
		for (int i = 0; i < events; i++)
		{
			var key = CastEventKey.Read(r);
			if (key.Cast.WorldSession != NetworkSession.Client.Guard.World.Session || key.Cast.ActorSession != NetworkSession.Client.Guard.ActorSession)
				throw new InvalidDataException("rigid event belongs to another cast session");
			official.Add(key);
		}

		bool coverage = r.ReadBoolean();
		if (coverage)
			physics.ReadIsland(r, (reader, id, b) =>
			{
				var m = ReadMirror(reader, id, b);

				if (!bodies.TryAdd(id, m))
					throw new InvalidDataException("duplicate rigid body metadata");
				b.SetUserData(m);
			}, (x, y, dx, dy) => BodyRig.GroundAlong(new(x, y), new(dx, dy)));
		Protocol.End(r);
		TrackNative();
		var priorSolver = Physics;
		var native = priorSolver.OwnedBodies.Where(b => b.UserData is NoitaEntity e && e is not (Mirror or CastActor) && e.World == _world && e.Alive).ToArray();
		var remap = new Dictionary<Body, Body>();
		var ownIds = native.Where(_byBody.ContainsKey).ToDictionary(b => b, b => _byBody[b].BodyId);
		var byBirth = bodies.Values.Where(m => m.Birth.HasValue).ToDictionary(m => (m.Birth.Value, m.Slot));
		foreach (var old in _bodies.Values)
			if (old.BodyId > 0 && bodies.TryGetValue(old.BodyId, out var next)) remap[old.Body] = next.Body;
		foreach (var b in native)
			if (b.UserData is NoitaEntity e && CastPredictionBridge.TryKey(e, out var birth) &&
				byBirth.TryGetValue((birth, OwnerBodyImage.Slot(e, b)), out var m)) remap[b] = m.Body;
		long cursor = Math.Max(_frame, frame.Frame); // preserve the displaying client’s logical phase on packet arrival
		foreach (var old in _bodies.Values)
		{
			if (bodies.TryGetValue(old.BodyId, out var next) && (old.HasLocalImage || old.Handoff != 0))
				next.Handoff = old.HasLocalImage ? frame.Tick : old.Handoff;
			if (old.World == _world && old.Alive) _world.Unload(old);
			foreach (var image in old.Images) image.OnUnloaded();
		}

		_byOwner.Clear();
		_byBody.Clear();
		_publicLua.Clear(); _birthLua.Clear();
		_indexedVersion = -1;
		_layoutDirty = true;
		_reshape.Clear();
		_bodies = bodies;
		Physics = physics;
		Physics.BodyDestroyed += Forget;
		_previousIds.Clear();
		foreach (var old in native) {
			if (!ownIds.TryGetValue(old, out int id) || !remap.TryGetValue(old, out var replacement)) continue;
			int adopted = physics.PublishedId(replacement);
			for (int n = 0; n < _journal.Count; n++) if (_journal[n].Body == id) _journal[n] = _journal[n] with { Body = adopted };
		}
		_basis = frame;
		_covered = coverage;
		_frame = frame.Frame;
		Physics.ForceApplied += Force;
		Physics.AngularApplied += Angular;
		// A body leaving interest has no solver entry for this checkpoint. Its pending pose can be read
		// again after returning, until the authority acknowledges the operation or closes its cast.
		_journal.RemoveAll(op => official.Contains(op.Event) || _completed.TryGetValue(op.Event.Cast.Input, out var end) && end <= frame.Tick);
		_vacant.Clear();
		ClearFormerFixtures();
		foreach (var op in _journal) if (op.Removed) _vacant.Add(op.X, op.Y, op.Event);
		// The first frame whose body facts include the mutation can retire its movement dependency.
		foreach (var id in _completed.Where(p => p.Value <= frame.Tick).Select(p => p.Key).ToArray())
			_completed.Remove(id);
		foreach (var m in bodies.Values) {
			Index(m);
			if (m.Birth is { } birth) _awaitingBirth.Remove(birth);
		}
		foreach (int id in _byOwner.Keys) BindOwner(id);

		_replaying = true;
		// The old local bodies stay outside this solver until the replay reaches the visible frame.
		// Their births are already live, including debris that would be born again from a replayed cut.
		foreach (var body in native)
			if (CastPredictionBridge.TryKey(BodyDamage.OwnerOf(body), out var key))
				(_retainedBirths ??= new()).Add(key);
		try
		{
			// Authoritative frames already contain matching changes. Only still-outstanding side effects
			// are reapplied; no gun/Lua/damage/drop callback runs here.
			int index = 0;
			_lagged = cursor - frame.Frame > 120 && bodies.Count != 0;
			if (_lagged) {
				foreach (var source in _journal.Select(op => op.Event.Cast).Distinct())
					_world.WaitFor(source, "rigid checkpoint predates the replay horizon");
			}
			long end = _lagged ? _frame : cursor;
			while (_frame < end)
			{
				while (index < _journal.Count && _journal[index].Frame <= _frame)
					Replay(_journal[index++]);
				if (_bodies.Count > 0)
				{
					CommitCuts();
					Physics.Step();
				}

				_frame++;
			}

			while (index < _journal.Count && _journal[index].Frame <= cursor)
				Replay(_journal[index++]);
			CommitCuts();
			RetainNative();
			Place();
		}
		catch (PredictionTerrainUnavailableException ex)
		{
			_lagged = true;
			RetainNative();
			foreach (var key in _journal.Select(m => m.Event.Cast).Distinct().ToArray())
				_world.WaitFor(key, ex.Message);
		}
		finally
		{
			_retainedBirths = null;
			_replaying = false;
		}

		void RetainNative()
		{
			if (native.Length == 0) return;
			var links = new Dictionary<PhysicsWorld.Link, PhysicsWorld.Link>();
			priorSolver.RetainBodies(physics, native, remap, links);
			foreach (var entity in native.Select(b => (NoitaEntity)b.UserData).Distinct())
				CastBodyBindings.Rebind(entity, physics, remap, links);
			foreach (var b in native) {
				if (_byBody.TryGetValue(remap[b], out var m)) { m.Native = (NoitaEntity)b.UserData; BindOwner(m.Registration); }
				else if (ownIds.TryGetValue(b, out int id) && id < 0) _previousIds[remap[b]] = id;
			}
			native = Array.Empty<Body>();
		}
	}

	private static Vector2 Position(Body body)
	{
		var p = PhysicsWorld.ToPixels(body.GetPositionPrecise());
		return new(p.X * NoitaScale.Px, p.Y * NoitaScale.Px);
	}

	private void Force(Body b, NVec force, NVec? point, bool continuous)
	{
		if (_replaying || !TryBody(b, out var m) || CastIslandReplica.Mutation(Physics, b, continuous ? 1u : 0u)is not { } key)
			return;
		Note(m, new(key, _world.Frame, m.BodyId, force, point, continuous));
	}

	private void Angular(Body b, float value, bool torque)
	{
		if (_replaying || !TryBody(b, out var m) || CastIslandReplica.Mutation(Physics, b, torque ? 4u : 5u) is not { } key) return;
		Note(m, new(key, _world.Frame, m.BodyId, default, null, torque, Angular: value));
	}

	private void Note(Mirror m, Mutation op)
	{
		_journal.Add(op);
		if (op.Crack || op.Tint.Kind != BodyStains.TintKind.None) {
			m.Tinted = true;
			return;
		}
		if (op.Removed) _vacant.Add(op.X, op.Y, op.Event);
		if (!m.Dependencies.Add(op.Event))
			return;
		foreach (var body in Physics.IslandBodies(b => b == m.Body))
			if (TryBody(body, out var bound))
				bound.Dependencies.Add(op.Event);
	}

	private void Replay(Mutation op)
	{
		if (!_bodies.TryGetValue(op.Body, out var m))
			return;
		if (!op.Crack && op.Tint.Kind == BodyStains.TintKind.None) CastBodyContacts.Remember(m.Body, op.Event);
		if (op.Pose != null) ApplyLuaPose(m,op.Pose,op.Event);
		else if (op.Image < 0)
		{
			if (op.Angular is { } angular) {
				if (op.Continuous) Physics.ApplyTorque(m.Body, angular);
				else Physics.AddAngularVelocity(m.Body, angular);
			} else if (op.Continuous) Physics.ApplyForce(m.Body, op.Force, op.Point);
			else
				Physics.ApplyImpulse(m.Body, op.Force, op.Point);
		}
		else if (op.Crack) {
			if ((uint)op.Image < (uint)m.Images.Count && (uint)op.Pixel < (uint)m.Images[op.Image].Pixels.Length)
				m.Images[op.Image].Crack(op.Pixel, op.Event);
			m.Tinted = true;
			return;
		}
		else if (op.Tint.Kind != BodyStains.TintKind.None) {
			if (op.Image < m.Images.Count && (uint)op.Pixel < (uint)m.Images[op.Image].Pixels.Length && m.Images[op.Image].Pixels[op.Pixel] is { } pixel) {
				var image = m.Images[op.Image];
				image.Recolour(op.Pixel, op.Tint.Apply(image.MadeAt(op.Pixel), pixel.Colour));
				m.Tinted = true;
			}
			return;
		}
		else if (op.Image < m.Images.Count && (uint)op.Pixel < (uint)m.Images[op.Image].Pixels.Length && m.Images[op.Image].Pixels[op.Pixel] is { } old)
		{
			old.Colour = op.Colour;
			old.PixelHp = op.Hp;
			old.Material = op.Material;
			old.ConvertTo = op.Convert;
			old.Removed = op.Removed;
			if (m.Images[op.Image].Refresh(op.Pixel)) UpdateCharacters(m);
			if (op.Removed) { m.CutSource ??= op.Event; m.CutImages.Add(m.Images[op.Image]); _reshape.Add(m); _layoutDirty = true; }
		}

		m.Dependencies.Add(op.Event);
	}

	internal void Reject(CastInputKey cast)
	{
		foreach (var key in _awaitingBirth.Keys.Where(k => k.Cast == cast).ToArray()) _awaitingBirth.Remove(key);
		if (_journal.RemoveAll(op => op.Event.Cast == cast) != 0) Reconcile();
	}

	private static bool OverlapsEvents(HashSet<CastEventKey> dependencies, IReadOnlySet<CastEventKey> events)
	{
		if (dependencies.Count == 0 || events.Count == 0) return false;
		if (dependencies.Count <= events.Count) {
			foreach (var k in dependencies)
				if (events.Contains(k)) return true;
			return false;
		}
		foreach (var k in events)
			if (dependencies.Contains(k)) return true;
		return false;
	}

	internal void RejectEvents(IReadOnlySet<CastEventKey> events)
	{
		if (!_journal.Any(op => events.Contains(op.Event))) return;
		// A just-born, unconfirmed island has no formal pre-impact pose. Only its small physical area
		// defers reads until the authoritative birth arrives. Other bodies and other casts keep advancing.
		foreach (var m in _bodies.Values) {
			if (m.BodyId >= 0 || m.Birth is not { } birth || events.Contains(birth) || !OverlapsEvents(m.Dependencies, events)) continue;
			var box = PhysicsWorld.CoveredChunks(m.Body, 1);
			const int span = CellChunk.Size * (int)NoitaScale.Px;
			_awaitingBirth[birth] = new(box.x0 * span, box.y0 * span, (box.x1 - box.x0 + 1) * span, (box.y1 - box.y0 + 1) * span);
		}
		_journal.RemoveAll(op => events.Contains(op.Event));
		Reconcile();
	}

	private void Reconcile()
	{
		if (_basis == null) return;
		var current = _basis;
		_basis = null;
		Apply(current);
	}

	internal void End(uint input, uint tick)
	{
		if (_journal.Any(entry => entry.Event.Cast.Input == input))
			_completed[input] = tick;
	}

	internal bool Present(Body b) => _byBody.TryGetValue(b, out var m) && (m.Birth is not { } birth || !_awaitingBirth.ContainsKey(birth)) && (m.Native is { Alive: true } || Showing(m.Registration));
	internal bool TryBody(Body b, out Mirror m)
	{
		if (!_byBody.TryGetValue(b, out m)) { TrackNative(); return _byBody.TryGetValue(b, out m); }
		return true;
	}

	internal bool HasBirth(CastEventKey key) => _retainedBirths?.Contains(key) == true || _bodies.Values.Any(m => m.Birth == key);
	internal void ReadSweep(Vector2 from, Vector2 to, Func<Mirror,bool> accepts)
	{
		if (!_vacant.Any && !HasFormerFixtures || OwnerCastReconciliation.BodyReader is not { } reader) return;
		_readScratch.Clear();
		_vacant.Gather(from.X / NoitaScale.Px, from.Y / NoitaScale.Px, to.X / NoitaScale.Px, to.Y / NoitaScale.Px, _readScratch, line: true);
		ReadFormerFixtures(from,to,_readScratch,ray:true,accepts);
		foreach (var dependency in _readScratch) if (dependency != reader) OwnerCastReconciliation.ReadFrom(dependency,reader);
	}
	internal void ReadBody(Body b)
	{
		if (OwnerCastReconciliation.BodyReader is not { } reader || !TryBody(b, out var body)) return;
		foreach (var dependency in body.Dependencies) if (dependency != reader) OwnerCastReconciliation.ReadFrom(dependency, reader);
		if (body.Birth is { } birth && birth != reader) OwnerCastReconciliation.ReadFrom(birth, reader);
	}

	private void Index(Mirror m)
	{
		_byBody.Add(m.Body, m);
		IndexLua(m);
		if (!_byOwner.TryGetValue(m.Registration, out var members)) _byOwner.Add(m.Registration, members = new());
		members.Add(m);
		m.Prior = m.Now = Position(m.Body);
	}

	internal void BindOwner(int id)
	{
		if (!_byOwner.TryGetValue(id, out var group) || group.Count == 0) return;
		var root = group.FirstOrDefault(m => m.RootBody) ?? group[0];
		var actor = _world.Get(id) as CastActor;
		bool exact = actor != null && actor.Alive && actor.PersistentId == root.PersistentId;
		NoitaEntity logical = group.FirstOrDefault(m => m.Native is { Alive: true })?.Native ?? (exact ? actor : null);
		if (logical == null && (!root.Mortal && !root.Hosted)) {
			logical = root;
			if (root.World == null || !root.Alive) { root.Alive = true; _world.Register(root); }
		}
		else if (root.World == _world && root.Alive) _world.Unload(root);
		foreach (var m in group) m.Body.SetUserData(logical ?? (NoitaEntity)m);
	}

	internal Mirror Target(NoitaEntity entity)
	{
		if (entity == null) return null;
		if (entity is Mirror m) return m;
		if (entity is CastActor && _byOwner.TryGetValue(entity.Id, out var group)) {
			var root = group.FirstOrDefault(b => b.RootBody) ?? group[0];
			if (root.PersistentId == entity.PersistentId && ReferenceEquals(root.Body.UserData, entity)) return root;
		}
		return null;
	}

	internal void PushTarget(Mirror m, float x, float y)
	{
		float k = BodyCellRule.ForceScale(BodyRig.ReferenceDensity, PhysicsWorld.PxPerMeter);
		foreach (var member in _byOwner[m.Registration])
			if (member.ForceTarget) Physics.ApplyForce(member.Body, new(x * k, y * k));
	}

	internal void CollectImages(List<EntitySystem.DrawableSubmission> result)
	{
		foreach (var m in _bodies.Values)
			if (Present(m.Body)) foreach (var image in m.Images) result.Add(new(((IEntityDrawable)image).Depth, image.Id, image, image));
	}

	internal bool HasGlow => _bodies.Values.Any(m => Present(m.Body) && m.Images.Any(i => i.HasGlow));
	internal void DrawGlow(IDrawTarget target)
	{
		foreach (var m in _bodies.Values)
			if (Present(m.Body)) foreach (var image in m.Images) if (image.HasGlow) image.Draw(target, 1f);
	}

	internal bool OwnsImage(NoitaComponent component)
	{
		var b = component switch {
			FallingGround loose => loose.Body,
			PhysicsImageShapeBehaviour image => image.Body ?? image.Entity.First<PhysicsBodyBehaviour>()?.Body,
			_ => null
		};
		return b != null && _byBody.TryGetValue(b, out var m) && m.Images.Count > 0 && m.Images.All(i => i.Ready());
	}

	internal void DetachForTransfer(NoitaEntity e)
	{
		var members = _byBody.Values.Where(m => ReferenceEquals(m.Native, e)).ToArray();
		if (!members.Any(m => m.BodyId > 0)) return;
		CastBodyBindings.Rebind(e, Physics, new Dictionary<Body, Body>(), new Dictionary<PhysicsWorld.Link, PhysicsWorld.Link>());
		foreach (var m in members) {
			m.Native = null;
			if (m.BodyId < 0) { Physics.Destroy(m.Body); continue; }
			m.Handoff = _basis.Tick;
			BindOwner(m.Registration);
		}
	}

	private void Forget(Body b)
	{
		if (!_byBody.Remove(b, out var m)) return;
		ForgetLua(m);
		foreach (var image in m.Images) image.OnUnloaded();
		_bodies.Remove(m.BodyId);
		_reshape.Remove(m);
		if (_byOwner.TryGetValue(m.Registration, out var members)) {
			members.Remove(m);
			if (members.Count == 0) _byOwner.Remove(m.Registration); else BindOwner(m.Registration);
		}
		if (m.Alive && m.World == _world) _world.Unload(m);
		_layoutDirty = true;
	}

	private void EnsurePlacement()
	{
		if (_placing || _indexedVersion == Physics.BodySetVersion && !_layoutDirty) return;
		_placing = true;
		try { Place(); } finally { _placing = false; }
	}

	private void TrackNative()
	{
		if (_indexedVersion == Physics.BodySetVersion) return;
		List<(Body Local, Mirror Received)> adoptions = null;
		foreach (var b in Physics.OwnedBodies) {
			if (_byBody.ContainsKey(b) || b.UserData is not NoitaEntity e || e is Mirror or CastActor || !e.Alive) continue;
			using var data = new MemoryStream();
			using var writer = new BinaryWriter(data);
			OwnerBodyImage.WriteImages(writer, b, NetworkSession.Client.Guard.ActorSession);
			data.Position = 0;
			using var reader = new BinaryReader(data);
			var m = ReadMirror(reader, _previousIds.Remove(b, out int id) ? id : --_nextNative, b);
			if (m.Birth is { } birth && _birthLua.TryGetValue(new(birth, m.Slot), out var received) &&
				received.BodyId > 0 && received.Native is not { Alive: true }) {
				(adoptions ??= new()).Add((b, received));
				continue;
			}
			m.Native = e;
			_bodies.Add(m.BodyId, m);
			Index(m);
			_layoutDirty = true;
		}
		if (adoptions != null) AdoptReadyBirths(adoptions);
		_indexedVersion = Physics.BodySetVersion;
	}

	// A snapshot may arrive after the entity's birth and before its physics component builds.
	// Keep the received fixtures and solver state, and attach the local Lua/entity lifecycle to them.
	private void AdoptReadyBirths(List<(Body Local, Mirror Received)> adoptions)
	{
		var replacements = Physics.OwnedBodies.ToDictionary(static b => b);
		var entities = adoptions.Select(item => (NoitaEntity)item.Local.UserData).ToHashSet();
		var native = Physics.OwnedBodies.Where(b => b.UserData is NoitaEntity e && entities.Contains(e)).ToArray();
		var unique = new HashSet<Mirror>();
		foreach (var (local, received) in adoptions) {
			if (!unique.Add(received)) throw new InvalidDataException("duplicate local rigid birth and slot");
			replacements[local] = received.Body;
		}
		var links = new Dictionary<PhysicsWorld.Link, PhysicsWorld.Link>();
		Physics.RetainBodies(Physics, native, replacements, links);
		foreach (var entity in entities) CastBodyBindings.Rebind(entity, Physics, replacements, links);
		foreach (var (local, received) in adoptions) {
			received.Native = (NoitaEntity)local.UserData;
			BindOwner(received.Registration);
			Physics.Destroy(local);
		}
		_layoutDirty = true;
	}

	private bool Showing(int entity)
	{
		if (!_byOwner.TryGetValue(entity, out var members))
			return false;
		foreach (var m in members)
		{
			if (m.HasLocalImage)
				return true;
			if (m.Handoff != 0)
			{
				if (!EntityReplica.BodyColourReady(entity, m.Handoff))
					return true;
				m.Handoff = 0;
			}
		}

		return false;
	}

	internal bool Claims(int entity)
	{
		if (!Showing(entity))
			return false;
		bool drawable = false;
		foreach (var m in _byOwner[entity])
			foreach (var image in m.Images)
			{
				if (!image.Ready())
					return false;
				drawable = true;
			}

		return drawable;
	}

	private ulong _lastPhysicsPhase = ulong.MaxValue;
	internal bool PhysicsPhaseFinished => _lastPhysicsPhase == Main.GameUpdateCount;

	internal void Step(long frame)
	{
		if (_basis == null)
			return;
		if (_lagged) {
			_lastPhysicsPhase = Main.GameUpdateCount;
			if (_world.PendingGunBodies.Count != 0)
				PhysicsBodyBehaviour.FinishGunBirths(_world);
			return;
		}
		if (_frame >= frame) {
			// Adopting an island advances its clock before this client's actual physics phase.
			_lastPhysicsPhase = Main.GameUpdateCount;
			if (_world.PendingGunBodies.Count != 0) {
				try {
					PhysicsBodyBehaviour.FinishGunBirths(_world);
					Place();
				}
				catch (PredictionTerrainUnavailableException missing) {
					DeferMissingStep(missing, _frame);
				}
			}
			return;
		}
		long priorFrame = _frame;
		try {
			_frame = frame;
			PhysicsBodyBehaviour.DispatchContacts(_world);
			PhysicsBodyBehaviour.BuildNew(beforeStep: true, Pending);
			TrackNative();
			if (_bodies.Count == 0 && Physics.BodyCount == 0) {
				_lastPhysicsPhase = Main.GameUpdateCount;
				PhysicsBodyBehaviour.FinishGunBirths(_world);
				Place();
				return;
			}
			CommitCuts();
			foreach (var m in _bodies.Values)
				m.Prior = m.Now;
			Physics.Step();
			_lastPhysicsPhase = Main.GameUpdateCount;
			PhysicsBodyBehaviour.FinishGunBirths(_world);
			Place();
			Cracks.AfterStep(Physics, _world);
			BodyBlasts.AfterStep(Physics, _world);
		}
		catch (PredictionTerrainUnavailableException missing) {
			DeferMissingStep(missing, priorFrame);
		}
	}

	private void DeferMissingStep(PredictionTerrainUnavailableException missing, long priorFrame)
	{
		// Keep OwnerSpellWorld.Tick running (including private Particles and Effects) when an unrelated
		// rigid body touches an unsynchronized page; cosmetic particles fall back to EntityReplica bodies
		// and clip only individual particles crossing unsynchronized pages via CosmeticParticleMotion.Unavailable.
		_frame = priorFrame;
		_lagged = true;
		_lastPhysicsPhase = Main.GameUpdateCount;
		missing.Phase ??= "rigid body step";
		foreach (var key in _journal.Select(m => m.Event.Cast).Distinct().ToArray())
			_world.WaitFor(key, missing.Message);
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_prediction_tick_deferred", new { missing.X, missing.Y, missing.Phase });
	}

	private void Place()
	{
		TrackNative();
		bool moved = _layoutDirty;
		foreach (var m in _bodies.Values) {
			var current = m.Body.GetPositionPrecise();
			double angle = m.Body.GetAnglePrecise();
			if (!m.HasPose || m.IndexedPosition.X != current.X || m.IndexedPosition.Y != current.Y || m.IndexedAngle != angle) moved = true;
			m.HasPose = true; m.IndexedPosition = current; m.IndexedAngle = angle;
		}
		if (!moved) return;
		_layoutDirty = false;
		_hasCorpseCells = false;
		_placed.Clear();
		_cellsByPosition.Clear();
		_workers.Clear();
		foreach (var m in _bodies.Values)
		{
			m.Now = Position(m.Body);
			m.X = m.Now.X / NoitaScale.Px;
			m.Y = m.Now.Y / NoitaScale.Px;
			m.Rotation = m.Body.GetAngle();
			var pose = PhysicsWorld.ToPixelsPrecise(m.Body.GetPositionPrecise());
			for (int layer = 0; layer < m.Images.Count; layer++)
			{
				var image = m.Images[layer];
				int width = image.Mask.GetLength(0);
				var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(pose.X, pose.Y, m.Body.GetAnglePrecise(), image.Pivot.X, image.Pivot.Y));
				for (int i = 0; i < image.Pixels.Length; i++)
				{
					if (image.Pixels[i] is not { Removed: false, RemoveRequested: false } pixel)
						continue;
					var at = transform.Cell(i % width, i / width);
					if (!_cells.InBounds(at.X, at.Y))
						continue;
					long key = BodyDamage.CellKey(at.X, at.Y);
					if (!_placed.TryAdd(key, new(m, image, layer, i)))
						continue;
					_hasCorpseCells |= image.IsCorpse;
					_cellsByPosition.Add(key, pixel);
					_workers.Add((at.X >> CellChunk.Bits, at.Y >> CellChunk.Bits));
				}
			}
		}

		_cells.RigidCells = _cellsByPosition;
		_cells.RigidWorkerChunks = _workers;
	}

	private void Changed(int x, int y, RigidCell pixel)
	{
		if (!_placed.TryGetValue(BodyDamage.CellKey(x, y), out var p))
			return;
		pixel.Removed = pixel.RemoveRequested;
		if (pixel.Removed) { p.Owner.CutImages.Add(p.Image); _reshape.Add(p.Owner); _layoutDirty = true; }
		if (p.Image.Refresh(p.Index)) UpdateCharacters(p.Owner);
		if (!_replaying && CastIslandReplica.Mutation(Physics, p.Owner.Body, pixel.Removed ? 2u : 3u)is { } key)
		{
			if (pixel.Removed) p.Owner.CutSource ??= key;
			Note(p.Owner, new(key, _world.Frame, p.Owner.BodyId, default, null, false, p.Layer, p.Index, pixel.PixelHp, pixel.Colour, pixel.Material, pixel.ConvertTo, pixel.Removed, x, y));
		}
	}

	private bool FindStainable(int x, int y, out Placed p)
	{
		EnsurePlacement();
		return _placed.TryGetValue(BodyDamage.CellKey(x, y), out p) && !p.Owner.Hosted &&
			p.Image.Pixels[p.Index] is { Removed: false, RemoveRequested: false } && BodyStains.Allows(p.Image.StainMaterial);
	}

	internal bool Stainable(int x, int y) => FindStainable(x, y, out _);

	internal bool Recolour(int x, int y, BodyStains.Tint tint, Func<uint, uint, uint> next = null)
	{
		if (!FindStainable(x, y, out var p)) return false;
		uint made = p.Image.MadeAt(p.Index), shown = p.Image.Pixels[p.Index].Colour;
		uint colour = next == null ? tint.Apply(made, shown) : next(made, shown);
		if (p.Image.Recolour(p.Index, colour) && !_replaying && CastIslandReplica.Mutation(Physics, p.Owner.Body, 6u) is { } key) {
			if (next != null) tint = new(BodyStains.TintKind.Set, Colour: colour);
			Note(p.Owner, new(key, _world.Frame, p.Owner.BodyId, default, null, false, p.Layer, p.Index, Tint: tint));
		}
		return true;
	}

	internal void Damaged(int x, int y, int amount, uint? colour)
	{
		if (_cells.RigidAt(x, y)is not { } pixel)
			return;
		pixel.PixelHp -= amount;
		if (colour.HasValue)
			pixel.Colour = colour.Value;
		Changed(x, y, pixel);
	}

	internal bool HasCorpseCells { get { EnsurePlacement(); return _hasCorpseCells; } }

	internal bool IsCorpseBody(Body body) => _byBody.TryGetValue(body, out var mirror) &&
		mirror.Images.Exists(static image => image.IsCorpse);

	internal bool TryCorpseCell(int x, int y, out Body body, out ushort material)
	{
		if (_placed.TryGetValue(BodyDamage.CellKey(x, y), out var placed) && placed.Image.IsCorpse &&
			placed.Image.Pixels[placed.Index] is { Removed: false, RemoveRequested: false } cell) {
			body = placed.Owner.Body;
			material = cell.Material;
			return true;
		}
		body = null;
		material = 0;
		return false;
	}

	internal bool TryPlacedPixel(int x, int y, out Body body, out ushort material)
	{
		var point = new Vector2(x + .5f, y + .5f) * NoitaScale.Px;
		Require(point, point);
		if (PlacedPixel(x, y, out var owner) is { } cell) {
			body = owner.Body;
			ReadBody(body);
			material = cell.Material;
			return true;
		}
		ReadSweep(point, point, null);
		body = null;
		material = 0;
		return false;
	}

	internal ushort KnownMaterialOnBody(Body body, Vector2 position)
	{
		int x = (int)MathF.Floor(position.X / NoitaScale.Px), y = (int)MathF.Floor(position.Y / NoitaScale.Px);
		var point = new Vector2(x + .5f, y + .5f) * NoitaScale.Px;
		return CanReadSweep(point, point) && PlacedPixel(x, y, out var owner) is { } cell && owner.Body == body
			? cell.Material : (ushort)0;
	}

	private RigidCell PlacedPixel(int x, int y, out Mirror owner)
	{
		EnsurePlacement();
		if (_placed.TryGetValue(BodyDamage.CellKey(x, y), out var placed) &&
			placed.Image.Pixels[placed.Index] is { Removed: false, RemoveRequested: false } cell) {
			owner = placed.Owner;
			return cell;
		}
		owner = null;
		return null;
	}

	internal bool Resistance(int x, int y, out int hp, out int durability)
	{
		var pixel = _cells.RigidAt(x, y);
		hp = pixel?.PixelHp ?? 0;
		durability = pixel?.PixelDurability ?? 0;
		return pixel != null;
	}

	internal void CommitCuts()
	{
		foreach (var m in _reshape)
		{
			using var change = new CastEvents.Scope(m.CutSource);
			foreach (var image in m.Images) if (m.CutImages.Contains(image)) image.Separate(m.Body, m.FilePath);
			m.CutImages.Clear();
			m.CutSource = null;
			var layers = m.Images.Select(image => (image.Mask, image.Pivot.X, image.Pivot.Y, image.Carries)).ToArray();
			Physics.Reshape(m.Body, layers, m.Body.GetFixtureList()?.FilterData.groupIndex ?? 0);
			UpdateCharacters(m);
		}

		_reshape.Clear();
	}

	private void UpdateCharacters(Mirror body) => Physics.SetCharacterImages(body.Body,
		body.Images.Where(i => i.Carries).Select(i => (i.CharacterMask, i.Pivot.X, i.Pivot.Y)).ToArray());

	internal void StampMatter()
	{
		if (_indexedVersion != Physics.BodySetVersion) Place();
		foreach (var(key, p)in _placed)
		{
			if (p.Image.Pixels[p.Index].Removed)
				continue;
			int x = (int)(key >> 32), y = (int)key;
			if (!_world.Matter.HasPage(x >> CellChunk.Bits, y >> CellChunk.Bits) || _cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)is not { } c)
				continue;
			int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask;
			if (c.IsSolidAt(lx, ly) || c.Mat[(ly << CellChunk.Bits) | lx] != 0)
				continue;
			ulong bit = 1ul << lx;
			c.StampTempSolid(lx, ly);
			_walls.Add((c, ly, bit, c.SolidRebuildVersion));
		}
	}

	internal void UnstampMatter()
	{
		foreach (var(chunk, row, bit, version)in _walls)
			if (chunk.SolidRebuildVersion == version)
				chunk.UnstampTempSolid(row, bit);
		_walls.Clear();
		foreach (var(key, p)in _placed)
		{
			var pixel = p.Image.Pixels[p.Index];
			if (pixel.RemoveRequested && !pixel.Removed)
				Changed((int)(key >> 32), (int)key, pixel);
		}

		CommitCuts();
	}

	internal List<(float X0, float Y0, float X1, float Y1, Vector2 Moved)> Boxes(Rectangle r)
	{
		var result = EntityReplica.SolidBoxesNear(r, id => !UsesPrivateBoxes(id));
		if (_basis == null)
			return result;
		const float s = NoitaScale.Px;
		foreach (var(body, x0, y0, x1, y1)in Physics.BoxesNear(r.Left / s, r.Top / s, r.Right / s, r.Bottom / s))
			if (TryBody(body, out var m) && (m.Native is { Alive: true } || UsesPrivateBoxes(m.Registration)))
				result.Add((x0 * s, y0 * s, x1 * s, y1 * s, m.Now - m.Prior));
		return result;
	}

	private bool UsesPrivateBoxes(int registration) => _covered && !_lagged && Showing(registration);

	internal bool OwnsGrappleEntity(int registration) => registration != 0 && UsesPrivateBoxes(registration);

	internal bool TryFindGrappleBody(Vector2 fromWorld, Vector2 toWorld,
		out int registration, out int bodyId, out Body body, out GrappleBodyHit hit)
	{
		registration = 0;
		bodyId = 0;
		body = null;
		hit = default;
		if (_basis == null || Physics.OwnedBodies.Count == 0)
			return false;
		TrackNative();
		if (!GrappleSupport.TryFindPhysicsBodyLatch(Physics, fromWorld.X, fromWorld.Y, toWorld.X, toWorld.Y, IsGrappleableMirror, out hit))
			return false;
		body = hit.Body;
		if (TryBody(body, out var m)) {
			registration = m.Registration;
			bodyId = m.BodyId;
		}
		return true;
	}

	internal bool TryFollowGrappleBody(ref Body body, int bodyId, int registration, float localX, float localY,
		out Vector2 worldCenter, out bool claimedLocally)
	{
		worldCenter = default;
		claimedLocally = false;
		if (_basis == null)
			return false;
		TrackNative();
		Mirror mirror = null;
		if (body != null && Physics.Owns(body))
			TryBody(body, out mirror);
		if (mirror == null && bodyId != 0 && _bodies.TryGetValue(bodyId, out var byId))
			mirror = byId;
		if (mirror == null && registration != 0 && _byOwner.TryGetValue(registration, out var members) && members.Count > 0)
			mirror = members[0];
		if (mirror == null || !IsGrappleableMirror(mirror.Body))
			return false;
		claimedLocally = true;
		body = mirror.Body;
		if (!GrappleSupport.TryFollowPhysicsBody(Physics, body, localX, localY, IsGrappleableMirror,
			out float wx, out float wy, HasMirrorMaskPixel))
			return false;
		worldCenter = new Vector2(wx, wy);
		return true;
	}

	private bool IsGrappleableMirror(Body b)
	{
		if (!TryBody(b, out var m) || m.Hosted)
			return false;
		if (m.Native is not { Alive: true } && !UsesPrivateBoxes(m.Registration))
			return false;
		if (m.Images.Exists(static img => img.IsCorpse))
			return false;
		if (m.Native is { Alive: true } native) {
			if (native.Parent != null || native.Host != null || native.First("ItemComponent", includeDisabled: true) != null)
				return false;
		}
		return true;
	}

	private bool HasMirrorMaskPixel(Body b, float noitaX, float noitaY)
	{
		if (!TryBody(b, out var m) || m.Images.Count == 0)
			return GrappleSupport.HasFixtureNearNoitaPoint(b, noitaX, noitaY);
		GrapplePose pose = GrappleSupport.BodyPose(b);
		float wx = noitaX * NoitaScale.Px, wy = noitaY * NoitaScale.Px;
		for (int i = 0; i < m.Images.Count; i++) {
			var image = m.Images[i];
			if (image.Mask != null && GrappleSupport.HasMaskPixelNear(image.Mask, image.Pivot.X, image.Pivot.Y, pose, wx, wy))
				return true;
		}
		return false;
	}

	public void Dispose()
	{
		UnstampMatter();
		_cells.RigidCells = null;
		_cells.RigidWorkerChunks = null;
		_cells.RigidChanged = null;
		_cells.BeforeRigidRead = null;
		foreach (var m in _bodies.Values) {
			if (m.World == _world && m.Alive) _world.Unload(m);
			foreach (var image in m.Images) image.OnUnloaded();
		}
		_bodies.Clear();
		ClearFormerFixtures();
		CloseLua();
		_journal.Clear();
		_completed.Clear();
	}
}
