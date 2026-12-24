using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Rigid bodies as they are now, for the stash and the world save. Noita's chunk save (IMPL_SaveWorldChunk) writes
/// every body in the chunk with its cells as they are and the joints still holding it, so a blasted crate comes
/// back blasted and a piece stays where it fell. Here:
/// <list type="bullet">
/// <item>a world-born entity with a body keeps the pixels its images have left, its turn and motion, where each part of
/// a rig is and which of its joints let go (<see cref="Capture"/>, applied before its bodies are made again: <see cref="Apply"/>);</item>
/// <item>a wreck (an entity that died leaving its bodies, <see cref="BodyDamage.Die"/>) is kept as its bodies' pieces,
/// and so are the pieces cut off bodies and the ground that collapsed (<see cref="FallingGround"/>).</item>
/// <item>a pixel sprite blasts cut or darkened keeps the pixels it has left and their colours (<see cref="PixelSpriteBehaviour.Kept"/>).</item>
/// </list>
/// </summary>
public static partial class BodyKeep
{
	/// <summary>A loose body: its pixels and their colours, its origin, turn and motion (Noita px, px/s, rad/s), and the picture's pixel at the origin.</summary>
	public sealed class Piece
	{
		public float X, Y, Angle, PivotX, PivotY, Vx, Vy, Spin, AngularDamping;
		public bool[,] Mask;
		public uint[] Rgba;
		public uint[] Made;
		public BodyType Type = BodyType.Dynamic;
		public bool Awake = true, Sleep = true;
		public byte Origin;
		internal bool EnvironmentSource;
		internal Guid NaturalRoot;
		internal double? Gravity, LinearDamping;
		public NormalImageSurface Surface;
		public byte NormalFlags;
		public uint NormalColor;
		public string Source = "", Material = "";
		public ushort[] PixelMaterials;
		public bool SleepConversion;
		public bool DamagesPlayer;
		public bool AutoFreezeStatic;
		public bool CellReactions = true;
		public bool IsCorpse;
		public short CollisionGroup;
		public TagCompound Bleeding;
		public int Hardness = -1;
		/// <summary>Collapsed ground: each pixel's durability (<see cref="FallingGround.PixelHardness"/>); null when the piece has none.</summary>
		public int[] PixelHardness;
		/// <summary>Collapsed ground: each pixel's hp (<see cref="FallingGround.PixelHp"/>); null when the piece has none.</summary>
		public int[] PixelHp;
		public Core.Cells.BodyFirePixels FirePixels = new();
		/// <summary>Which piece it is (0: none), and the joints still holding it (each kept on one of its two pieces).</summary>
		public int Key;
		public List<PieceJoint> Joints = new();
	}

	/// <summary>
	/// A joint kept with a piece: to the piece <see cref="Peer"/> (0: to the world), at this piece's local point (Noita
	/// px from its body's origin), a weld or a revolute joint with its motor, the force it gives at, and for a hook to the
	/// world the ray along which it needs ground (zero: none).
	/// </summary>
	public sealed class PieceJoint
	{
		public int Peer;
		public float X, Y, Limit, MotorSpeed, MotorTorque, RayX, RayY, BreakDistance, BreakShear;
		public bool Weld;
		public bool HasPeerAnchor;
		public float PeerX, PeerY, ReferenceAngle;
	}

	private static int _lastKey;

	/// <summary>A key no kept or live piece has.</summary>
	internal static int NewKey() => ++_lastKey;

	/// <summary>The keys in a loaded save: new ones start past them.</summary>
	public static void KeysSeen(IEnumerable<Piece> pieces)
	{
		foreach (Piece p in pieces)
			_lastKey = Math.Max(_lastKey, p.Key);
	}

	/// <summary>A link as a joint of the piece on body <paramref name="a"/> (to <paramref name="peer"/>, 0 for the world).</summary>
	private static PieceJoint JointOf(PhysicsWorld.Link link, Body a, int peer)
	{
		System.Numerics.Vector2 anchor = link.Joint.GetBodyA() == a ? link.Joint.GetAnchorA : link.Joint.GetAnchorB;
		System.Numerics.Vector2 local = a.GetLocalPoint(anchor) * PhysicsWorld.PxPerMeter;
		Body other = link.Joint.GetBodyA() == a ? link.Joint.GetBodyB() : link.Joint.GetBodyA();
		var otherWorld = link.Joint.GetBodyA() == a ? link.Joint.GetAnchorB : link.Joint.GetAnchorA;
		var otherLocal = other.GetLocalPoint(otherWorld) * PhysicsWorld.PxPerMeter;
		return new PieceJoint {
			Peer = peer, X = local.X, Y = local.Y, Limit = link.Limit, Weld = link.Weld,
			MotorSpeed = link.Joint.GetBodyA() == a ? link.MotorSpeed : -link.MotorSpeed, MotorTorque = link.MotorTorque,
			BreakDistance = link.BreakDistance, BreakShear = link.BreakShear,
			HasPeerAnchor = true, PeerX = otherLocal.X, PeerY = otherLocal.Y,
			ReferenceAngle = link.Joint.GetBodyA() == a ? link.ReferenceAngle : -link.ReferenceAngle,
			RayX = peer == 0 ? link.HookRayX : 0, RayY = peer == 0 ? link.HookRayY : 0,
		};
	}

	private static readonly ConditionalWeakTable<NoitaEntity, TagCompound> Pending = new();

	internal static bool UnbuiltOverlaps(Piece piece, Rectangle worldBox)
	{
		float reach = piece.Mask.GetLength(0) + piece.Mask.GetLength(1) + Math.Abs(piece.PivotX) + Math.Abs(piece.PivotY);
		return CouldOverlap(worldBox, piece.X, piece.Y, reach);
	}

	internal static bool UnbuiltOverlaps(NoitaEntity entity, Rectangle worldBox)
	{
		if (Pending.TryGetValue(entity, out var state))
			return UnbuiltOverlaps(state, entity.X, entity.Y, worldBox);
		if (entity.First("PhysicsImageShapeComponent") is not { } shape ||
			PhysicsBodyBehaviour.MaskOf(shape.S("image_file")) is not { } mask)
			return false;
		var body = entity.First<PhysicsBodyBehaviour>();
		float reach = mask.GetLength(0) + mask.GetLength(1) + Math.Abs(shape.F("offset_x")) + Math.Abs(shape.F("offset_y")) +
			Math.Abs(body.F("init_offset_x")) + Math.Abs(body.F("init_offset_y"));
		return CouldOverlap(worldBox, entity.X, entity.Y, reach);
	}

	internal static bool UnbuiltOverlaps(TagCompound state, float x, float y, Rectangle worldBox)
	{
		if (state == null || !state.ContainsKey("owners"))
			return false;
		// The recorded image dimensions and pivots bound their rotated positions around the saved body origins.
		float reach = 1;
		foreach (var shape in state.GetList<TagCompound>("shapes"))
			reach = Math.Max(reach, shape.GetInt("w") + shape.GetInt("h") +
				Math.Abs(shape.GetFloat("pivotX")) + Math.Abs(shape.GetFloat("pivotY")));
		if (CouldOverlap(worldBox, x, y, reach))
			return true;
		return state.GetList<TagCompound>("parts").Any(part =>
			CouldOverlap(worldBox, part.GetFloat("x"), part.GetFloat("y"), reach));
	}

	private static bool CouldOverlap(Rectangle worldBox, float x, float y, float reach)
	{
		float scale = WorldScale.WorldPixelsPerNoitaPixel;
		return (x + reach) * scale > worldBox.Left && (x - reach) * scale < worldBox.Right &&
			(y + reach) * scale > worldBox.Top && (y - reach) * scale < worldBox.Bottom;
	}

	private static readonly HashSet<string> Noted = new();

	private static void Note(string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"BodyKeep [{key}]: {what}.");
	}

	// ---- entities --------------------------------------------------------------------------------------------------------

	/// <summary>What an entity's bodies are now, beyond what its file makes; null when there is nothing to keep.</summary>
	public static TagCompound Capture(NoitaEntity e, bool complete = false)
	{
		// pixel sprites as blasts left them
		var sprites = new List<TagCompound>();
		var drawn = e.Components.OfType<PixelSpriteBehaviour>().ToList();
		for (int k = 0; k < drawn.Count; k++)
			if (drawn[k].Kept() is { } kept) {
				kept["i"] = k;
				sprites.Add(kept);
			}
		var images = e.Components.OfType<PhysicsImageShapeBehaviour>().ToList();
		if (e.First<PhysicsBodyBehaviour>() == null && BodyRig.Of(e) == null && !images.Any(s => s.Live != null))
			return KeepPositionSeed(e, sprites.Count == 0 ? null : new TagCompound { ["sprites"] = sprites });
		var shapes = new List<TagCompound>();
		for (int k = 0; k < images.Count; k++) {
			TagCompound colors = images[k].KeepColours();
			TagCompound damage = images[k].KeepDamage();
			byte[] fire = images[k].Mask is { } fireMask ? images[k].FirePixels.Pack(fireMask) : Array.Empty<byte>();
			ushort[] materials = images[k].PixelMaterials;
			uint[] generated = images[k].GeneratedColours;
			if ((images[k].Live ?? (colors != null || damage != null || fire.Length > 4 || materials != null || generated != null ? images[k].Mask : null)) is not { } live) continue;
			var kept = new TagCompound { ["i"] = k, ["w"] = live.GetLength(0), ["h"] = live.GetLength(1), ["bits"] = BodyPixels.Pack(live), ["enabled"] = images[k].Enabled };
			if (colors != null) kept["colors"] = colors;
			if (damage != null) kept["damage"] = damage;
			kept["fire"] = fire;
			if (materials != null) kept["materials"] = SaveMaterials(materials, live);
			if (generated != null) kept["generated"] = Array.ConvertAll(generated, c => unchecked((int)c));
			kept["bridgeMaterial"] = images[k].BridgeMaterialName;
			kept["pivotX"] = images[k].Pivot.X; kept["pivotY"] = images[k].Pivot.Y;
			shapes.Add(kept);
		}
		var parts = new List<TagCompound>();
		var links = new List<TagCompound>();
		if (BodyRig.Of(e) is { Built: true } rig) {
			foreach (var (id, body) in rig.Bodies)
				parts.Add(Part(id, body));
			// each joint by what made it (the k-th of its joint component's), whether it let go, and a hook's world point
			var seen = new Dictionary<int, int>();
			foreach (PhysicsWorld.Link l in rig.Links) {
				int k = seen[l.Source] = seen.GetValueOrDefault(l.Source, -1) + 1;
				var t = new TagCompound { ["src"] = l.Source, ["k"] = k, ["broken"] = l.Broken };
				if (complete) {
					t["limit"] = l.Limit; t["distance"] = l.BreakDistance; t["shear"] = l.BreakShear;
					t["motorSpeed"] = l.MotorSpeed; t["motorTorque"] = l.MotorTorque; t["weld"] = l.Weld;
				}
				if (!l.Broken) {
					var a = l.Joint.GetBodyA().GetLocalPoint(l.Joint.GetAnchorA);
					var b = l.Joint.GetBodyB().GetLocalPoint(l.Joint.GetAnchorB);
					t["ax"] = a.X; t["ay"] = a.Y; t["bx"] = b.X; t["by"] = b.Y;
					t["ref"] = l.ReferenceAngle;
				}
				if (!l.Broken && (l.HookRayX != 0 || l.HookRayY != 0)) {
					t["hx"] = l.HookX;
					t["hy"] = l.HookY;
					t["rx"] = l.HookRayX;
					t["ry"] = l.HookRayY;
					t["weld"] = l.Weld;
				}
				links.Add(t);
			}
		}
		else if (e.First<PhysicsBodyBehaviour>() is { Body: { } one } single && (complete || single.SingleBody2RootLocal != null || one.GetLinearVelocity() != System.Numerics.Vector2.Zero || one.GetAngularVelocity() != 0))
			parts.Add(Part(-1, one));
		var singleBody2 = e.First<PhysicsBodyBehaviour>()?.SingleBody2RootLocal;
		if (shapes.Count == 0 && sprites.Count == 0 && !links.Any(l => l.GetBool("broken")) && e.Rotation == 0 && parts.Count == 0 && singleBody2 == null)
			return KeepPositionSeed(e, null);
		var owners = e.Components.OfType<PhysicsBodyBehaviour>().Select(c => new TagCompound { ["type"] = c.TypeName, ["shape"] = c.ShapeId }).ToList();
		var saved = new TagCompound { ["angle"] = e.Rotation, ["shapes"] = shapes, ["parts"] = parts, ["links"] = links, ["sprites"] = sprites, ["complete"] = complete, ["owners"] = owners };
		var luaImages = SaveLuaImages(images);
		if (luaImages.Count > 0) saved["luaImages"] = luaImages;
		if (owners.Count == 0 && parts.Count > 0 && BodyRig.Of(e)?.BuildSource is { } source) {
			var builder = InventoryKeep.SaveComponent(source);
			builder["shape"] = source.ShapeId;
			saved["builder"] = builder;
		}
		// Stable body-local physics coordinates, also carried by complete inventory transfers.
		if (singleBody2 is { } local) saved["singleBody2"] = new TagCompound { ["rootX"] = local.X, ["rootY"] = local.Y };
		if (BodyRig.Of(e) is { Root: not null } built) {
			var root = built.TransferRoot; saved["root"] = root.Id; saved["rootX"] = root.Local.X; saved["rootY"] = root.Local.Y;
		}
		return KeepPositionSeed(e, saved);
	}

	private static TagCompound KeepPositionSeed(NoitaEntity entity, TagCompound state)
	{
		if (entity.First("PositionSeedComponent", includeDisabled: true) is not { } seed) return state;
		state ??= new TagCompound();
		state["positionSeedX"] = seed.F("pos_x");
		state["positionSeedY"] = seed.F("pos_y");
		return state;
	}

	/// <summary>A body's place, turn and motion (Noita px, px/s).</summary>
	private static TagCompound Part(int id, Body body)
	{
		System.Numerics.Vector2 p = body.GetPosition() * PhysicsWorld.PxPerMeter, v = body.GetLinearVelocity() * PhysicsWorld.PxPerMeter;
		return new TagCompound { ["id"] = id, ["x"] = p.X, ["y"] = p.Y, ["a"] = body.GetAngle(), ["vx"] = v.X, ["vy"] = v.Y, ["spin"] = body.GetAngularVelocity(),
			["awake"] = body.IsAwake(), ["sleep"] = body.IsSleepingAllowed(), ["type"] = (int)body.Type(),
			["gravity"] = body.GetGravityScalePrecise(), ["linearDamping"] = body.GetLinearDampingPrecise(), ["angularDamping"] = body.GetAngularDampingPrecise(),
			["sleepConversion"] = Cells.PhysicsSystem.World?.ConvertsOnSleep(body) == true };
	}

	private static void Move(Body body, TagCompound p)
	{
		body.SetLinearVelocity(new System.Numerics.Vector2(p.GetFloat("vx"), p.GetFloat("vy")) / PhysicsWorld.PxPerMeter);
		body.SetAngularVelocity(p.GetFloat("spin"));
		body.SetType((Box2D.NetStandard.Dynamics.Bodies.BodyType)p.GetInt("type"));
		body.SetGravityScale(p.GetDouble("gravity")); body.SetLinearDampling(p.GetDouble("linearDamping")); body.SetAngularDamping(p.GetDouble("angularDamping"));
		body.SetSleepingAllowed(p.GetBool("sleep")); body.SetAwake(p.GetBool("awake"));
		Cells.PhysicsSystem.World?.RememberSleepConversion(body, p.GetBool("sleepConversion"));
	}

	/// <summary>A stashed entity back in the world: what it kept is applied before its bodies are made (<see cref="Apply"/>).</summary>
	public static void Restore(NoitaEntity e, TagCompound state)
	{
		PrepareRestoredBodies(e, state);
		RestoreSprites(e, state);
	}

	internal static void RestoreSprites(NoitaEntity e, TagCompound state)
	{
		if (e == null || state == null) return;
		var drawn = e.Components.OfType<PixelSpriteBehaviour>().ToList();
		foreach (TagCompound s in state.GetList<TagCompound>("sprites"))
			if (s.GetInt("i") < drawn.Count) drawn[s.GetInt("i")].Keep(s);
	}

	/// <summary>Restore physical ownership before file components can initialize; sprite masks need their initialized images.</summary>
	internal static void PrepareRestoredBodies(NoitaEntity e, TagCompound state)
	{
		if (e == null || state == null)
			return;
		if (state.ContainsKey("positionSeedX") && state.ContainsKey("positionSeedY") &&
			e.First("PositionSeedComponent", includeDisabled: true) is { } seed) {
			seed.Set("pos_x", state.GetFloat("positionSeedX"));
			seed.Set("pos_y", state.GetFloat("positionSeedY"));
		}
		e.Rotation = state.GetFloat("angle");
		bool hasLuaImages = PrepareLuaImages(e, state);
		ApplyImages(e, state);
		if (state.ContainsKey("owners")) {
			static string Key(string type, int shape) => type + ":" + shape;
			var owners = state.GetList<TagCompound>("owners").GroupBy(t => Key(t.GetString("type"), t.GetInt("shape"))).ToDictionary(g => g.Key, g => g.Count());
			foreach (var c in e.Components.OfType<PhysicsBodyBehaviour>().ToArray()) {
				string key = Key(c.TypeName, c.ShapeId);
				if (owners.GetValueOrDefault(key) > 0) owners[key]--;
				else { c.Enabled = false; e.World.RemoveComponent(c); }
			}
		}
		if (e.First<PhysicsBodyBehaviour>() == null) {
			if (hasLuaImages && !state.ContainsKey("builder")) { Pending.AddOrUpdate(e, state); return; }
			if (state.GetList<TagCompound>("parts").Count > 0 && state.ContainsKey("builder") && Cells.PhysicsSystem.World is { } physics) {
				var saved = state.GetCompound("builder");
				var builder = NoitaRuntime.Factory.CreateComponent(saved.GetString("type"), null) as PhysicsBodyBehaviour
					?? throw new InvalidDataException("Body builder type");
				builder.Entity = e;
				foreach (var field in saved.GetList<TagCompound>("fields"))
					if (InventoryKeep.Value(field) is { } value) builder.Fields[field.GetString("name")] = value;
				builder.Set("uid", saved.GetInt("shape"));
				var rig = BodyRig.For(e);
				rig.Build(physics, e, transfer: true, builder: builder);
				Built(rig, e, state);
			}
			return;
		}
		Pending.AddOrUpdate(e, state);
		if (!state.GetBool("complete")) Note("components", "non-inventory components start again from the file; InventoryKeep restores the inventory graph and initialization, while bodies retain their pixels, place, motion and released joints");
	}

	/// <summary>Before the entity's bodies are made: its images keep the pixels they had, it its turn. The state, or null.</summary>
	internal static TagCompound Apply(NoitaEntity e)
	{
		if (!Pending.TryGetValue(e, out TagCompound state))
			return null;
		Pending.Remove(e);
		e.Rotation = state.GetFloat("angle");
		ApplyImages(e, state);
		return state;
	}

	private static void ApplyImages(NoitaEntity e, TagCompound state)
	{
		var images = e.Components.OfType<PhysicsImageShapeBehaviour>().ToList();
		foreach (TagCompound s in state.GetList<TagCompound>("shapes")) {
			int k = s.GetInt("i"), w = s.GetInt("w"), h = s.GetInt("h");
			if (k >= 0 && k < images.Count && images[k].Mask is { } whole && whole.GetLength(0) == w && whole.GetLength(1) == h) {
				bool[,] mask = BodyPixels.Unpack(s.GetByteArray("bits"), w, h);
				if (s.ContainsKey("materials")) images[k].RestoreMaterials(LoadMaterials(s.GetCompound("materials"), mask));
				images[k].SetBridgeMaterial(Cells.Matter.Id(s.GetString("bridgeMaterial")));
				images[k].RestoredPivot = new Vector2(s.GetFloat("pivotX"), s.GetFloat("pivotY"));
				if (s.ContainsKey("generated")) images[k].RestoreGeneratedColours(Array.ConvertAll(s.GetIntArray("generated"), c => unchecked((uint)c)));
				images[k].Keep(mask);
				images[k].Enabled = s.GetBool("enabled");
				if (s.ContainsKey("colors")) images[k].RestoreColours(s.GetCompound("colors"));
				if (s.ContainsKey("damage")) images[k].RestoreDamage(s.GetCompound("damage"));
				images[k].FirePixels = Core.Cells.BodyFirePixels.Unpack(s.GetByteArray("fire"), mask);
			}
		}
	}

	/// <summary>A kept entity's one body made again: moving as it was.</summary>
	internal static void Built(Body body, TagCompound state, bool restorePosition = true)
	{
		foreach (TagCompound p in state.GetList<TagCompound>("parts"))
			if (p.GetInt("id") == -1) {
				if (restorePosition && (state.GetBool("complete") || state.ContainsKey("singleBody2"))) body.SetTransform(new System.Numerics.Vector2(p.GetFloat("x"), p.GetFloat("y")) / PhysicsWorld.PxPerMeter, p.GetFloat("a"));
				Move(body, p);
			}
	}

	/// <summary>
	/// A kept rig made again: its parts where they were and moving as they were, the joints that had let go gone, the
	/// hooks to the ground that held made again where they held, and parts left with no pixels gone.
	/// </summary>
	internal static void Built(BodyRig rig, NoitaEntity e, TagCompound state)
	{
		if (state.ContainsKey("root")) rig.RestoreTransferRoot(state.GetInt("root"), new Vector2(state.GetFloat("rootX"), state.GetFloat("rootY")));
		var parts = state.GetList<TagCompound>("parts");
		foreach (TagCompound p in parts)
			if (rig.Bodies.TryGetValue(p.GetInt("id"), out Body body)) {
				body.SetTransform(new System.Numerics.Vector2(p.GetFloat("x"), p.GetFloat("y")) / PhysicsWorld.PxPerMeter, p.GetFloat("a"));
				Move(body, p);
			}
		var made = rig.Links.GroupBy(l => l.Source).ToDictionary(g => g.Key, g => g.ToList());
		foreach (TagCompound t in state.GetList<TagCompound>("links")) {
			int src = t.GetInt("src"), k = t.GetInt("k");
			PhysicsWorld.Link link = made.TryGetValue(src, out var list) && k < list.Count ? list[k] : null;
			if (link != null && t.ContainsKey("limit")) {
				link.Limit = t.GetFloat("limit"); link.BreakDistance = t.GetFloat("distance"); link.BreakShear = t.GetFloat("shear");
				link.MotorSpeed = t.GetFloat("motorSpeed"); link.MotorTorque = t.GetFloat("motorTorque"); link.Weld = t.GetBool("weld");
			}
			if (t.GetBool("broken")) {
				if (link != null)
					Cells.PhysicsSystem.World?.Unjoin(link);
			}
			else if (t.ContainsKey("hx"))
				link = rig.Rehook(src, link, t.GetFloat("hx"), t.GetFloat("hy"), t.GetFloat("rx"), t.GetFloat("ry"), t.GetBool("weld"));
			if (!t.GetBool("broken") && link != null && t.ContainsKey("ax"))
				Cells.PhysicsSystem.World?.RestoreAnchors(link,
					new System.Numerics.Vector2(t.GetFloat("ax"), t.GetFloat("ay")),
					new System.Numerics.Vector2(t.GetFloat("bx"), t.GetFloat("by")), t.GetFloat("ref"));
		}
		foreach (Body part in rig.Parts.ToList()) {
			var shapes = e.Components.OfType<PhysicsImageShapeBehaviour>().Where(s => s.Body == part).ToList();
			if (shapes.Count > 0 && shapes.All(s => s.Live != null && BodyDamage.Count(s.Live) == 0))
				rig.RemovePart(part);
		}
		// Destroying/replacing joints wakes their bodies. Apply the saved sleep state after all links are rebuilt.
		if (state.GetBool("complete")) foreach (TagCompound p in parts)
			if (rig.Bodies.TryGetValue(p.GetInt("id"), out Body body)) Move(body, p);
	}

	// ---- loose pieces ----------------------------------------------------------------------------------------------------

	/// <summary>
	/// A wreck's bodies as pieces: each body one picture of what its images have left, with the joints still holding
	/// them, between them and to the world.
	/// </summary>
	public static List<Piece> WreckPieces(NoitaEntity e, Action<Body, Piece> captured = null) =>
		WreckPieces(e, captured, allocateKeys: true);

	private static List<Piece> WreckPieces(NoitaEntity e, Action<Body, Piece> captured, bool allocateKeys)
	{
		var pieces = new List<Piece>();
		var pieceOf = new Dictionary<Body, Piece>();
		IEnumerable<Body> bodies = BodyRig.Of(e) is { } rig ? rig.Parts : e.First<PhysicsBodyBehaviour>()?.Body is { } one ? new[] { one } : Array.Empty<Body>();
		foreach (Body body in bodies) {
			var shapes = BodyDamage.Shapes(e, body).Where(s => BodyDamage.Count(s.mask) > 0).ToList();
			if (shapes.Count == 0)
				continue;
			var (w, h, px, py, at) = BodyPixels.Compose(shapes.Select(s => (s.mask.GetLength(0), s.mask.GetLength(1), s.pivot.X, s.pivot.Y)).ToList());
			var mask = new bool[w, h];
			var rgba = new uint[w * h];
			var firePixels = new Core.Cells.BodyFirePixels();
			ushort[] materials = shapes.Any(s => s.shape.PixelMaterials != null) ? new ushort[w * h] : null;
			// Plain-colour image bodies also use the recorded grid pose and visibility after becoming loose pieces.
			var surface = NormalImageSurface.Plain(w * h);
			for (int k = 0; k < shapes.Count; k++) {
				bool[,] m = shapes[k].mask;
				var img = NoitaRuntime.Image(shapes[k].shape.S("image_file"));
				for (int y = 0; y < m.GetLength(1); y++)
					for (int x = 0; x < m.GetLength(0); x++) {
						if (!m[x, y])
							continue;
						int cx = at[k].x + x, cy = at[k].y + y;
						mask[cx, cy] = true;
						firePixels.CopyPixelFrom(shapes[k].shape.FirePixels, y * m.GetLength(0) + x, cy * w + cx);
						if (materials != null) materials[cy * w + cx] = shapes[k].shape.MaterialAt(x, y);
						// the colour now: cracks, stains and scorch kept
						if (img != null && x < img.Width && y < img.Height) {
							int pixel = cy * w + cx;
							rgba[pixel] = shapes[k].shape.SourceColour(x, y);
							if (shapes[k].shape.NormalMappedAt(x, y)) {
								surface.Colors[pixel] = shapes[k].shape.ShownColour(x, y);
								surface.Normals[pixel >> 3] |= (byte)(1 << (pixel & 7));
							}
							else { surface.Colors[pixel] = 0; surface.Normals[pixel >> 3] &= (byte)~(1 << (pixel & 7)); }
						}
					}
			}
			System.Numerics.Vector2 origin = body.GetPosition() * PhysicsWorld.PxPerMeter, v = body.GetLinearVelocity() * PhysicsWorld.PxPerMeter;
			var piece = new Piece {
				X = origin.X, Y = origin.Y, Angle = body.GetAngle(), Vx = v.X, Vy = v.Y, Spin = body.GetAngularVelocity(), AngularDamping = body.GetAngularDamping(),
				PivotX = px, PivotY = py, Mask = mask, Rgba = rgba, Source = e.FilePath ?? "", Material = shapes[0].shape.BridgeMaterialName,
				PixelMaterials = materials, Key = allocateKeys ? NewKey() : 0,
				CollisionGroup = body.GetFixtureList()?.FilterData.groupIndex ?? 0,
				SleepConversion = Cells.PhysicsSystem.World?.ConvertsOnSleep(body) == true,
				Surface = surface,
				FirePixels = firePixels,
			};
			pieces.Add(piece);
			pieceOf[body] = piece;
			captured?.Invoke(body, piece);
		}
		if (BodyRig.Of(e) is { } r && Cells.PhysicsSystem.World is { } pw)
			foreach (PhysicsWorld.Link link in r.Links) {
				if (link.Broken)
					continue;
				Body a = link.Joint.GetBodyA(), b = link.Joint.GetBodyB();
				if (b == pw.Ground && pieceOf.TryGetValue(a, out Piece hooked))
					hooked.Joints.Add(JointOf(link, a, 0));
				else if (a == pw.Ground && pieceOf.TryGetValue(b, out Piece hookedB))
					hookedB.Joints.Add(JointOf(link, b, 0));
				else if (pieceOf.TryGetValue(a, out Piece pa) && pieceOf.TryGetValue(b, out Piece pb))
					pa.Joints.Add(JointOf(link, a, pb.Key));
			}
		return pieces;
	}

	/// <summary>Admit the current single installed root as a detached piece in the snapshot only.</summary>
	internal static Piece DetachedCrate(NoitaEntity entity, byte origin, bool environment)
	{
		if (BodyDamage.ExplosiveCrateRoot(entity) is not { } root)
			return null;
		var shapes = BodyDamage.Shapes(entity, root).ToArray();
		if (shapes.Length == 0 || BodyDamage.Count(shapes[0].mask) == 0)
			return null;
		if (shapes.Length != 1 || Cells.MatterSystem.Rules is not { } rules)
			throw new InvalidDataException("Natural explosive crate has an unsupported retained root.");

		var piece = WreckPieces(entity, null, allocateKeys: false).Single();
		var (shape, mask, pivot, material) = shapes[0];
		var image = BodyDamage.Pixels(entity, root, rules).Single();
		var layout = BodyPixels.Compose(new List<(int, int, float, float)> { (mask.GetLength(0), mask.GetLength(1), pivot.X, pivot.Y) });
		int width = piece.Mask.GetLength(0);
		piece.PixelHp = new int[piece.Mask.Length];
		piece.PixelHardness = new int[piece.Mask.Length];
		piece.PixelMaterials ??= new ushort[piece.Mask.Length];
		ushort materialId = Cells.Matter.Id(material);
		var (dx, dy) = layout.at[0];
		for (int y = 0; y < mask.GetLength(1); y++) {
			for (int x = 0; x < mask.GetLength(0); x++) {
				if (!mask[x, y]) continue;
				int index = (dy + y) * width + dx + x;
				(piece.PixelHp[index], piece.PixelHardness[index]) = image.cell(x, y);
				ushort cellMaterial = shape.PixelMaterials?[y * mask.GetLength(0) + x] ?? 0;
				piece.PixelMaterials[index] = cellMaterial != 0 ? cellMaterial : materialId;
			}
		}
		var style = shape.NormalStyle(root);
		piece.NormalFlags = style.Flags;
		piece.NormalColor = style.Color;
		piece.Type = root.Type();
		piece.Awake = root.IsAwake();
		piece.Sleep = root.IsSleepingAllowed();
		piece.Gravity = root.GetGravityScalePrecise();
		piece.LinearDamping = root.GetLinearDampingPrecise();
		piece.Origin = (byte)(origin | (entity.First<MortalBehaviour>()?.DeathOrigin ?? 0) |
			(TerrainProtection.FromEnemy(entity) ? Core.Cells.CellChunk.EnemyMatter : 0));
		piece.EnvironmentSource = environment;
		piece.NaturalRoot = entity.PersistentId;
		return piece;
	}

	/// <summary>The native pass removes the dead watcher before EntityKill; retain its other actual bodies and fixtures.</summary>
	internal static void ReleaseUnwatched(TWorld world, NoitaEntity entity)
	{
		if (BodyRig.Of(entity) is not { } rig) return;
		var parts = new List<(Body Body, Piece Piece)>();
		WreckPieces(entity, (body, piece) => parts.Add((body, piece)));
		foreach (var (body, piece) in parts) {
			var shapes = BodyDamage.Shapes(entity, body).Where(s => BodyDamage.Count(s.mask) > 0).ToList();
			var layout = BodyPixels.Compose(shapes.Select(s => (s.mask.GetLength(0), s.mask.GetLength(1), s.pivot.X, s.pivot.Y)).ToList());
			piece.PixelHp = new int[piece.Mask.Length]; piece.PixelHardness = new int[piece.Mask.Length];
			for (int k = 0; k < shapes.Count; k++) {
				var shape = shapes[k]; ushort material = Cells.Matter.Id(shape.material);
				for (int y = 0; y < shape.mask.GetLength(1); y++) for (int x = 0; x < shape.mask.GetLength(0); x++) {
					if (!shape.mask[x, y]) continue;
					int i = (layout.at[k].y + y) * piece.Mask.GetLength(0) + layout.at[k].x + x;
					ushort own = shape.shape.MaterialAt(x, y);
					piece.PixelHp[i] = (Cells.MatterSystem.Rules?.Hp[own] ?? 100) - shape.shape.HpLost(x, y);
					piece.PixelHardness[i] = Cells.MatterSystem.Rules?.Durability[own] ?? 0;
				}
			}
			var style = shapes[0].shape.NormalStyle(body); piece.NormalFlags = style.Flags; piece.NormalColor = style.Color;
			piece.Origin = (byte)(TerrainProtection.FromEnemy(entity) ? Core.Cells.CellChunk.EnemyMatter : 0);
		}
		rig.ReleaseBodies();
		foreach (var (body, piece) in parts) Restore(world, piece, body);
	}

	/// <summary>A loose piece in the world as a <see cref="Piece"/>.</summary>
	public static Piece Of(NoitaEntity e, FallingGround g)
	{
		System.Numerics.Vector2 v = (g.Body?.GetLinearVelocity() ?? System.Numerics.Vector2.Zero) * PhysicsWorld.PxPerMeter;
		return new Piece {
			X = e.X, Y = e.Y, Angle = e.Rotation, Vx = v.X, Vy = v.Y, Spin = g.Body?.GetAngularVelocity() ?? 0, AngularDamping = g.Body?.GetAngularDamping() ?? g.AngularDamping,
			Type = g.Body?.Type() ?? g.InitialType, Awake = g.Body?.IsAwake() ?? g.InitiallyAwake, Sleep = g.Body?.IsSleepingAllowed() ?? g.SleepingAllowed,
			SleepConversion = g.Body != null ? Cells.PhysicsSystem.World?.ConvertsOnSleep(g.Body) == true : g.RetainedSleepConversion,
			PivotX = g.Pivot.X, PivotY = g.Pivot.Y, Mask = g.Mask, Rgba = g.Pixels, Source = g.SourceFile ?? "", Material = g.Material ?? "", PixelMaterials = g.PixelMaterials,
			Made = g.MadeColours,
			Origin = (byte)(g.Origin | (TerrainProtection.FromEnemy(e) ? Core.Cells.CellChunk.EnemyMatter : 0)),
			EnvironmentSource = g.EnvironmentSource, NaturalRoot = g.NaturalRoot,
			Gravity = g.RetainedGravity.HasValue ? g.Body?.GetGravityScalePrecise() ?? g.RetainedGravity : null,
			LinearDamping = g.RetainedLinearDamping.HasValue ? g.Body?.GetLinearDampingPrecise() ?? g.RetainedLinearDamping : null,
			Hardness = g.Hardness, PixelHardness = g.PixelHardness, PixelHp = g.PixelHp, Key = g.Key, Joints = JointsOf(g), DamagesPlayer = g.DamagesPlayer, AutoFreezeStatic = g.AutoFreezeStatic, IsCorpse = g.IsCorpse, CollisionGroup = g.CollisionGroup,
			FirePixels = g.FirePixels.Copy(g.Mask),
			CellReactions = g.CellReactions,
			Surface = g.Surface, NormalFlags = g.NormalFlags, NormalColor = g.NormalColor,
			Bleeding = RagdollBleeding.Capture(e),
		};
	}

	/// <summary>
	/// A live piece's joints still holding: to the world, and to another kept piece (on the one of the two with the lower
	/// key; the other keeps it pending or has it already), with those still waiting for their other piece.
	/// </summary>
	private static List<PieceJoint> JointsOf(FallingGround g)
	{
		var joints = new List<PieceJoint>(g.PendingJoints);
		if (g.Key == 0 || g.Body is not { } body || Cells.PhysicsSystem.World is not { } pw)
			return joints;
		foreach (PhysicsWorld.Link link in pw.Links) {
			if (link.Broken)
				continue;
			Body a = link.Joint.GetBodyA(), b = link.Joint.GetBodyB();
			if (a != body && b != body)
				continue;
			Body other = a == body ? b : a;
			if (other == pw.Ground)
				joints.Add(JointOf(link, body, 0));
			else if ((other.UserData as NoitaEntity)?.First<FallingGround>() is { Key: > 0 } peer && peer.Key > g.Key)
				joints.Add(JointOf(link, body, peer.Key));
		}
		return joints;
	}

	/// <summary>A kept piece back in the world, moving as it was.</summary>
	public static NoitaEntity Restore(TWorld world, Piece p, Body existingBody = null)
	{
		NoitaEntity e = world.Register(new NoitaEntity { X = p.X, Y = p.Y });
		var g = new FallingGround(p.Mask, p.Rgba, p.Surface, p.Made) {
			SourceFile = p.Source, Material = p.Material, PixelMaterials = p.PixelMaterials, IsCorpse = p.IsCorpse, Hardness = p.Hardness, PixelHardness = p.PixelHardness, PixelHp = p.PixelHp, FirePixels = p.FirePixels.Copy(p.Mask), Pivot = new Vector2(p.PivotX, p.PivotY), Angle = p.Angle, Velocity = new Vector2(p.Vx, p.Vy),
			Spin = p.Spin, AngularDamping = p.AngularDamping, Key = p.Key, DamagesPlayer = p.DamagesPlayer, AutoFreezeStatic = p.AutoFreezeStatic, CollisionGroup = p.CollisionGroup,
			CellReactions = p.CellReactions,
			NormalFlags = p.NormalFlags, NormalColor = p.NormalColor,
			InitialType = p.Type, InitiallyAwake = p.Awake, SleepingAllowed = p.Sleep,
			RetainedSleepConversion = p.SleepConversion,
			Origin = p.Origin,
			EnvironmentSource = p.EnvironmentSource, NaturalRoot = p.NaturalRoot,
			RetainedGravity = p.Gravity, RetainedLinearDamping = p.LinearDamping,
		};
		if (existingBody != null) g.AdoptBody(existingBody);
		world.AddComponent(e, g);
		world.Activate(e);
		RagdollBleeding.Restore(world, e, p.Bleeding);
		if (existingBody == null && p.Key > 0 && g.Body != null && Cells.PhysicsSystem.World is { } pw) {
			var live = world.Live.Select(x => x.Alive ? x.First<FallingGround>() : null).Where(x => x is { Key: > 0, Body: not null } && x != g).ToList();
			foreach (PieceJoint j in p.Joints) {
				FallingGround peer = j.Peer == 0 ? null : live.FirstOrDefault(x => x.Key == j.Peer);
				if (j.Peer != 0 && peer == null)
					g.PendingJoints.Add(j);
				else
					Join(pw, g, peer, j);
			}
			// the joints pieces back already keep waiting for this one
			foreach (FallingGround other in live)
				for (int k = other.PendingJoints.Count - 1; k >= 0; k--)
					if (other.PendingJoints[k].Peer == p.Key) {
						Join(pw, other, g, other.PendingJoints[k]);
						other.PendingJoints.RemoveAt(k);
					}
		}
		return e;
	}

	/// <summary>A kept joint made again: between the piece <paramref name="g"/> and <paramref name="peer"/> (null: the world) at its point.</summary>
	private static void Join(PhysicsWorld pw, FallingGround g, FallingGround peer, PieceJoint j)
	{
		System.Numerics.Vector2 at = g.Body.GetWorldPoint(new System.Numerics.Vector2(j.X, j.Y) / PhysicsWorld.PxPerMeter) * PhysicsWorld.PxPerMeter;
		var hookAt = new Vector2(at.X, at.Y);
		var ray = new Vector2(j.RayX, j.RayY);
		Func<bool> hold = peer == null && ray != Vector2.Zero ? () => BodyRig.GroundAlong(hookAt, ray) : null;
		PhysicsWorld.Link link = pw.Join(g.Body, peer?.Body, at.X, at.Y, j.Weld, j.Limit, hold, g.Entity, j.MotorSpeed, j.MotorTorque,
			new System.Numerics.Vector2(j.X, j.Y) / PhysicsWorld.PxPerMeter,
			j.HasPeerAnchor ? new System.Numerics.Vector2(j.PeerX, j.PeerY) / PhysicsWorld.PxPerMeter : null,
			j.HasPeerAnchor ? j.ReferenceAngle : null);
		link.BreakDistance = j.BreakDistance;
		link.BreakShear = j.BreakShear;
		if (peer == null)
			(link.HookX, link.HookY, link.HookRayX, link.HookRayY) = (at.X, at.Y, j.RayX, j.RayY);
	}

	/// <summary>A piece for the world save: its pixels one bit each, the colours of those that are set in order.</summary>
	public static TagCompound Save(Piece p)
	{
		int w = p.Mask.GetLength(0), h = p.Mask.GetLength(1);
		var colors = new List<int>();
		var hard = p.PixelHardness != null ? new List<int>() : null;
		var hp = p.PixelHp != null ? new List<int>() : null;
		var made = p.Made != null ? new List<int>() : null;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
				if (p.Mask[x, y]) {
					colors.Add(unchecked((int)p.Rgba[y * w + x]));
					hard?.Add(p.PixelHardness[y * w + x]);
					hp?.Add(p.PixelHp[y * w + x]);
					made?.Add(unchecked((int)p.Made[y * w + x]));
				}
		var tag = new TagCompound {
			["x"] = p.X, ["y"] = p.Y, ["a"] = p.Angle, ["vx"] = p.Vx, ["vy"] = p.Vy, ["spin"] = p.Spin, ["angularDamping"] = p.AngularDamping, ["px"] = p.PivotX, ["py"] = p.PivotY,
			["w"] = w, ["h"] = h, ["bits"] = BodyPixels.Pack(p.Mask), ["rgba"] = colors.ToArray(), ["src"] = p.Source, ["mat"] = p.Material, ["group"] = p.CollisionGroup,
			["type"] = (int)p.Type, ["awake"] = p.Awake, ["sleep"] = p.Sleep,
			["origin"] = p.Origin,
			["fire"] = p.FirePixels.Pack(p.Mask),
			["cellReactions"] = p.CellReactions,
		};
		if (p.Hardness >= 0)
			tag["hard"] = p.Hardness;
		if (p.EnvironmentSource) tag["environment"] = true;
		if (p.NaturalRoot != Guid.Empty) tag["naturalRoot"] = p.NaturalRoot.ToString();
		if (p.Gravity is { } gravity) tag["gravity"] = gravity;
		if (p.LinearDamping is { } linearDamping) tag["linearDamping"] = linearDamping;
		if (p.DamagesPlayer) tag["damagesPlayer"] = true;
		if (p.AutoFreezeStatic) tag["autoFreezeStatic"] = true;
		if (p.IsCorpse) tag["corpse"] = true;
		if (p.Surface != null) tag["normal"] = SaveSurface(p.Surface, p.NormalFlags, p.NormalColor);
		if (p.Bleeding != null) tag["bleeding"] = p.Bleeding;
		if (p.PixelMaterials != null) tag["materials"] = SaveMaterials(p.PixelMaterials, p.Mask);
		tag["sleepConversion"] = p.SleepConversion;
		if (hard != null)
			tag["hardpx"] = hard.ToArray();
		if (hp != null)
			tag["hppx"] = hp.ToArray();
		if (made != null) tag["made"] = made.ToArray();
		if (p.Key > 0)
			tag["key"] = p.Key;
		if (p.Joints.Count > 0)
			tag["joints"] = p.Joints.Select(j => new TagCompound {
				["peer"] = j.Peer, ["x"] = j.X, ["y"] = j.Y, ["limit"] = j.Limit, ["weld"] = j.Weld, ["ms"] = j.MotorSpeed, ["mt"] = j.MotorTorque, ["rx"] = j.RayX, ["ry"] = j.RayY,
				["bd"] = j.BreakDistance, ["bs"] = j.BreakShear,
				["pa"] = j.HasPeerAnchor, ["px"] = j.PeerX, ["py"] = j.PeerY, ["ref"] = j.ReferenceAngle,
			}).ToList();
		return tag;
	}

	public static Piece Load(TagCompound t)
	{
		int w = t.GetInt("w"), h = t.GetInt("h");
		if (w <= 0 || h <= 0 || (long)w * h > 4_000_000)
			throw new InvalidDataException("incomplete body piece");
		int area = w * h;
		byte[] bits = t.GetByteArray("bits");
		if (bits.Length != (area + 7) / 8 || !t.ContainsKey("type") || !t.ContainsKey("awake") || !t.ContainsKey("sleep"))
			throw new InvalidDataException("incomplete body piece");
		BodyType type = (BodyType)t.GetInt("type");
		if (!Enum.IsDefined(type)) throw new InvalidDataException("body piece type");
		bool[,] mask = BodyPixels.Unpack(bits, w, h);
		int[] colors = t.GetIntArray("rgba");
		int[] hardIn = t.ContainsKey("hardpx") ? t.GetIntArray("hardpx") : null;
		int[] hpIn = t.ContainsKey("hppx") ? t.GetIntArray("hppx") : null;
		int[] madeIn = t.ContainsKey("made") ? t.GetIntArray("made") : null;
		int count = BodyDamage.Count(mask);
		if (colors.Length != count || hardIn != null && hardIn.Length != count || hpIn != null && hpIn.Length != count || madeIn != null && madeIn.Length != count)
			throw new InvalidDataException("body piece pixel count");
		int hard0 = t.ContainsKey("hard") ? t.GetInt("hard") : -1;
		var rgba = new uint[w * h];
		int[] hard = hardIn != null ? new int[w * h] : null;
		int[] hp = hpIn != null ? new int[w * h] : null;
		uint[] made = madeIn != null ? new uint[w * h] : null;
		int n = 0;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
				if (mask[x, y]) {
					if (hard != null)
						hard[y * w + x] = hardIn[n];
					if (hp != null)
						hp[y * w + x] = hpIn[n];
					if (made != null) made[y * w + x] = unchecked((uint)madeIn[n]);
					rgba[y * w + x] = unchecked((uint)colors[n++]);
				}
		byte flags = 0; uint normalColor = 0;
		NormalImageSurface surface = t.ContainsKey("normal") ? LoadSurface(t.GetCompound("normal"), rgba.Length, out flags, out normalColor) : null;
		return new Piece {
			X = t.GetFloat("x"), Y = t.GetFloat("y"), Angle = t.GetFloat("a"), Vx = t.GetFloat("vx"), Vy = t.GetFloat("vy"), Spin = t.GetFloat("spin"), AngularDamping = t.GetFloat("angularDamping"),
			Type = type, Awake = t.GetBool("awake"), Sleep = t.GetBool("sleep"), Made = made, Origin = t.GetByte("origin"),
			EnvironmentSource = t.GetBool("environment"), NaturalRoot = t.ContainsKey("naturalRoot") && Guid.TryParse(t.GetString("naturalRoot"), out Guid naturalRoot) ? naturalRoot : Guid.Empty,
			Gravity = t.ContainsKey("gravity") ? t.GetDouble("gravity") : null,
			LinearDamping = t.ContainsKey("linearDamping") ? t.GetDouble("linearDamping") : null,
			SleepConversion = t.GetBool("sleepConversion"),
			PivotX = t.GetFloat("px"), PivotY = t.GetFloat("py"),
			Mask = mask, Rgba = rgba, Source = t.GetString("src") ?? "", Material = t.GetString("mat") ?? "",
			FirePixels = Core.Cells.BodyFirePixels.Unpack(t.GetByteArray("fire"), mask),
			CellReactions = t.GetBool("cellReactions"),
			PixelMaterials = t.ContainsKey("materials") ? LoadMaterials(t.GetCompound("materials"), mask) : null,
			Surface = surface, NormalFlags = flags, NormalColor = normalColor,
			Hardness = hard0, PixelHardness = hard, PixelHp = hp, Key = t.ContainsKey("key") ? t.GetInt("key") : 0, DamagesPlayer = t.GetBool("damagesPlayer"), AutoFreezeStatic = t.GetBool("autoFreezeStatic"), IsCorpse = t.GetBool("corpse"), CollisionGroup = t.GetShort("group"),
			Bleeding = t.ContainsKey("bleeding") ? t.GetCompound("bleeding") : null,
			Joints = t.ContainsKey("joints") ? t.GetList<TagCompound>("joints").Select(j => new PieceJoint {
				Peer = j.GetInt("peer"), X = j.GetFloat("x"), Y = j.GetFloat("y"), Limit = j.GetFloat("limit"), Weld = j.GetBool("weld"),
				MotorSpeed = j.GetFloat("ms"), MotorTorque = j.GetFloat("mt"), RayX = j.GetFloat("rx"), RayY = j.GetFloat("ry"),
				BreakDistance = j.GetFloat("bd"), BreakShear = j.GetFloat("bs"),
				HasPeerAnchor = j.GetBool("pa"), PeerX = j.GetFloat("px"), PeerY = j.GetFloat("py"),
				ReferenceAngle = j.GetFloat("ref"),
			}).ToList() : new List<PieceJoint>(),
		};
	}
}
