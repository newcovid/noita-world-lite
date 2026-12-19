using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>The explicit A3 support registry. Adding a component requires auditing both fields and private state.</summary>
internal sealed class EntityTransferHost(NoitaEntity carrier) : EntityTransferSnapshot.IAdapter
{
	private static readonly HashSet<string> FieldOnly = new(StringComparer.Ordinal) {
		"ItemComponent", "ItemActionComponent", "UIInfoComponent", "VariableStorageComponent", "HotspotComponent", "HitboxComponent",
		"PhysicsThrowableComponent", "PhysicsBodyCollisionDamageComponent", "PhysicsShapeComponent", "PhysicsJointComponent", "PhysicsJoint2Component",
		"ExplodeOnDamageComponent", "PotionComponent", "SimplePhysicsComponent", "StreamingKeepAliveComponent",
		"AbilityComponent", "ManaReloaderComponent", "InheritTransformComponent", "SetStartVelocityComponent", "MaterialInventoryComponent",
		"MaterialSuckerComponent", "AudioComponent", "AudioLoopComponent", "LightComponent", "SpriteParticleEmitterComponent",
		"DieIfSpeedBelowComponent", "LoadEntitiesComponent", "CollisionTriggerComponent",
	};
	private int _pixels, _bodies, _joints;
	public void Validate(EntityTransferSnapshot graph)
	{
		int pixels = 0, bodies = 0, joints = 0;
		float minX = 0, maxX = 0, minY = 0, maxY = 0;
		foreach (var node in graph.Nodes) {
			var status = Unpack((byte[])node.State["statuses"]);
			foreach (var s in status?.GetList<TagCompound>("states") ?? Array.Empty<TagCompound>()) {
				string who = s.GetString("source");
				if (who != "" && who != "carrier" && (!Guid.TryParse(who, out var id) || !graph.Nodes.Any(n => n.Id == id))) throw new InvalidDataException("transfer external status source");
			}
			var body = Unpack((byte[])node.State["bodies"]);
			bodies += body?.GetList<TagCompound>("parts").Count ?? 0;
			joints += body?.GetList<TagCompound>("links").Count ?? 0;
			foreach (var part in body?.GetList<TagCompound>("parts") ?? Array.Empty<TagCompound>()) {
				if (!float.IsFinite(part.GetFloat("x")) || !float.IsFinite(part.GetFloat("y")) ||
					Math.Abs(part.GetFloat("x") - graph.OriginX) > 4096 || Math.Abs(part.GetFloat("y") - graph.OriginY) > 4096)
					throw new InvalidDataException("transfer body bounds");
				float x = part.GetFloat("x") - graph.OriginX, y = part.GetFloat("y") - graph.OriginY;
				minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
				if (new[] { "a", "vx", "vy", "spin" }.Any(k => !float.IsFinite(part.GetFloat(k)))) throw new InvalidDataException("transfer body motion");
			}
			foreach (var c in node.Components) {
				if (!FieldOnly.Contains(c.Type) && carrier.World.Factory.CreateComponent(c.Type, null) is not IEntityTransferState)
					throw new InvalidDataException(c.Type + ": transfer adapter missing");
				if (c.Type == "PhysicsImageShapeComponent" && c.State.TryGetValue("w", out var width)) {
					int w = (int)width, h = (int)c.State["h"]; CheckImage(w, h); pixels += w * h;
					CheckMask((byte[])c.State["pixels"], w, h);
					if (c.State.TryGetValue("cracked", out var cracked)) CheckMask((byte[])cracked, w, h);
				}
				if (c.Type == "PixelSpriteComponent" && Unpack((byte[])c.State["pixels"]) is { } sprite) {
					int w = sprite.GetInt("w"), h = sprite.GetInt("h"); CheckImage(w,h); pixels += w * h; CheckMask(sprite.GetByteArray("bits"), w,h);
					if (sprite.GetIntArray("rgba").Length != w * h) throw new InvalidDataException("transfer sprite colors");
				}
			}
		}
		if (pixels > 262144 || bodies > 64 || joints > 128 || maxX - minX > 4096 || maxY - minY > 4096) throw new InvalidDataException("transfer aggregate physical budget");
	}
	private static void CheckMask(byte[] bits, int w, int h) { if (bits.Length != (w * h + 7) / 8) throw new InvalidDataException("transfer pixel mask length"); }
	public Dictionary<string, object> Capture(NoitaComponent c)
	{
		try {
			if (c.TypeName == "AbilityComponent" && c.B("use_gun_script")) throw new InvalidDataException("live Gun execution state requires an adapter");
			if (c is IEntityTransferState own) return own.CaptureTransferState();
			if (FieldOnly.Contains(c.TypeName)) return new();
			throw new InvalidDataException("component has no complete transfer adapter");
		}
		catch (Exception ex) when (ex is not OutOfMemoryException) { throw new InvalidDataException($"{c.Entity.FilePath} / {c.TypeName}: {ex.Message}", ex); }
	}
	public Dictionary<string, object> Capture(NoitaEntity e)
	{
		if (e.Wreck || e.DeathSent || Explosion.HasPending(e)) throw new InvalidDataException($"{e.FilePath}: destruction or queued world explosion is still in progress");
		var bodies = BodyRig.Of(e)?.Bodies.Values.ToHashSet() ?? e.Components.OfType<PhysicsBodyBehaviour>().Where(b => b.Body != null).Select(b => b.Body).ToHashSet();
		_bodies += bodies.Count;
		var links = Cells.PhysicsSystem.World?.Links.Where(l => !l.Broken && (bodies.Contains(l.Joint.GetBodyA()) || bodies.Contains(l.Joint.GetBodyB()))).ToArray() ?? Array.Empty<Core.Physics.PhysicsWorld.Link>();
		if (links.Any(l => !bodies.Contains(l.Joint.GetBodyA()) || !bodies.Contains(l.Joint.GetBodyB())))
			throw new InvalidDataException($"{e.FilePath}: attached to source terrain or another entity; detach before travelling");
		_joints += BodyRig.Of(e)?.Links.Count ?? 0;
		if (_bodies > 64 || _joints > 128) throw new InvalidDataException("transfer physical graph budget");
		foreach (var mask in e.Components.OfType<PhysicsImageShapeBehaviour>().Select(s => s.Mask).Concat(e.Components.OfType<PixelSpriteBehaviour>().Select(s => s.Mask)).Where(m => m != null)) {
			CheckImage(mask.GetLength(0), mask.GetLength(1)); _pixels += mask.Length;
		}
		if (_pixels > 262144) throw new InvalidDataException("transfer pixel budget");
		var state = BodyKeep.Capture(e, complete: true);
		// Image state is carried by the explicit image adapters, only once in the byte budget.
		if (state != null) { state.Remove("shapes"); state.Remove("sprites"); }
		return new() { ["bodies"] = Pack(state), ["statuses"] = Pack(NativeStatuses.CaptureTransfer(e, carrier)) };
	}
	public void Restore(NoitaComponent c, Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context)
	{
		if (c is IEntityTransferState own) own.RestoreTransferState(state, context);
		else if (!FieldOnly.Contains(c.TypeName)) throw new InvalidDataException($"{c.TypeName}: transfer adapter missing");
	}
	public void Restore(NoitaEntity e, Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context)
	{
		var physical = Unpack((byte[])state["bodies"]);
		if (physical != null) {
			foreach (var p in physical.GetList<TagCompound>("parts")) { p["x"] = p.GetFloat("x") + context.OffsetX; p["y"] = p.GetFloat("y") + context.OffsetY; }
			BodyKeep.Restore(e, physical);
		}
		NativeStatuses.RestoreTransfer(e, carrier, Unpack((byte[])state["statuses"]), context.FrameDelta);
		float x = e.X, y = e.Y, angle = e.Rotation;
		foreach (var body in e.Components.OfType<PhysicsBodyBehaviour>()) body.BuildTransferred();
		// Body1's initialization coordinate changes are already represented in the snapshot.
		e.X = x; e.Y = y; e.Rotation = angle;
	}
	internal static void CheckImage(int w, int h) { if (w <= 0 || h <= 0 || w > 1024 || h > 1024 || (long)w * h > 262144) throw new InvalidDataException("transfer image budget"); }
	internal static byte[] Pack(TagCompound tag) => TransferTagCodec.Encode(tag);
	internal static TagCompound Unpack(byte[] bytes) => TransferTagCodec.Decode(bytes);
}
