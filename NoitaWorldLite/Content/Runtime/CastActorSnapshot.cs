using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Materializes proxy getters at the authoritative sample. The local VM only receives values,
/// including native fractional HP, wallet, velocity and control fields, never a live Terraria setter.</summary>
internal static class CastActorSnapshot
{
	internal readonly record struct Signature(ulong Layout, ulong Geometry, ulong Scripts, CastActorCollider Collider);
	private sealed class Scalar
	{
		internal long Calls = -1;
		internal int Files;
		internal bool Done;
		internal Dictionary<string,object> State;
		internal ulong Token;
	}
	private static readonly ConditionalWeakTable<LuaScriptComponent,Scalar> States = new();
	private static Scalar CurrentState(LuaScriptComponent script)
	{
		var sample = States.GetOrCreateValue(script);
		long calls = script.World?.Scripts?.SampleCalls(script) ?? 0;
		int files = 17;
		foreach (var field in script.EnumerateFields()) if (field.Key.StartsWith("script_",StringComparison.Ordinal) || field.Key is "vm_type" or "enable_coroutines")
			files = unchecked(files*31 + (field.Value?.GetHashCode() ?? 0));
		bool done = script.Progress.Done;
		if (sample.Calls == calls && sample.Files == files && sample.Done == done) return sample;
		sample.Calls = calls; sample.Files = files; sample.Done = done;
		try { sample.State = script.CaptureTransferState(); }
		catch (InvalidDataException) { sample.State = null; }
		ulong token = sample.State != null ? NoitaHashing.Fnv1a64((byte[])sample.State["globals"]) : 0;
		sample.Token = token;
		return sample;
	}
	private sealed class Probe
	{
		internal long Frame = -1;
		internal uint TagVersion;
		internal uint HitboxVersion;
		internal Signature Value;
		internal Rectangle PartBounds;
	}
	private static readonly ConditionalWeakTable<NoitaEntity, Probe> Probes = new();
	private static readonly ConditionalWeakTable<ProxyComponent,string[]> ProxyFields = new();
	private static string[] Materialized(ProxyComponent c) => ProxyFields.GetValue(c,static proxy => {
		var def = proxy.World.Factory.Schema[proxy.TypeName];
		return def == null ? Array.Empty<string>() : def.Fields.Keys
			.Where(name => proxy.Get(name) is { } value && TransfersActorField(proxy.TypeName, name, value)).ToArray();
	});
	// The authoritative host owns per-step working buffers (such as DamageModelComponent food-contact
	// arrays) and any non-transferable runtime values. Cast actor snapshots omit them so actor
	// outline and detail delivery stay intact for client prediction.
	internal static bool TransfersActorField(string type, string name, object value) =>
		(type != "DamageModelComponent" || name is not ("mCollisionMessageMaterials" or "mCollisionMessageMaterialCountsThisFrame")) &&
		EntityTransferCodec.CanTransferValue(value);

	private static Dictionary<string, object> TransferableBag(string type, Dictionary<string, object> values)
	{
		bool copy = false;
		foreach (var pair in values) {
			if (!TransfersActorField(type, pair.Key, pair.Value)) { copy = true; break; }
		}
		if (!copy) return values;
		var filtered = new Dictionary<string, object>(values.Count, StringComparer.Ordinal);
		foreach (var pair in values)
			if (TransfersActorField(type, pair.Key, pair.Value)) filtered[pair.Key] = pair.Value;
		return filtered;
	}

	// These nodes have their own birth, native projectile script and presentation claim, even after
	// Verlet attaches the projectile to its shooter. The actor component tree must leave them with that owner.
	internal static bool SeparateEntity(NoitaEntity e) => CastPredictionBridge.TryKey(e, out _) &&
		(e.First("ProjectileComponent", true) != null || e.First("VerletPhysicsComponent", true) != null || e.HasTag("projectile"));

	private static bool FastField(string k) => k is "hp" or "max_hp" or "mVelocity" or "mLastExecutionFrame" or "mNextExecutionTime" or "mTimesExecuted";
	internal static bool NoticeComponent(NoitaComponent c) => c.TypeName is "HitboxComponent" or "GenomeDataComponent" or "HotspotComponent";

	internal static bool OutlineType(string type) => type is "HitboxComponent" or "GenomeDataComponent" or "LuaComponent"
		or "GameEffectComponent" or "DamageModelComponent" or "HotspotComponent";
	private static bool InOutline(NoitaComponent component) => OutlineType(component.TypeName) || component is ProxyComponent;
	internal static bool CombatField(string type, string name) => type switch {
		"DamageModelComponent" => name is "invincibility_frames" or "critical_damage_resistance" or "in_liquid_shooting_electrify_prob" or
			"is_on_fire" or "mIsOnFire" or "mFireDurationFrames" or "mFireFramesLeft" or "mFireProbability" or "mFireDamageBuffered" or
			"mFireDamageBufferedNextDeliveryFrame" or "fire_damage_amount" or "fire_how_much_fire_generates",
		"GameEffectComponent" => name is "effect" or "frames" or "polymorph_target" or "mCasterHerdId",
		"LuaComponent" => name.StartsWith("script_",StringComparison.Ordinal) || name is "vm_type" or "enable_coroutines",
		_ => false,
	};

	internal static void Invalidate(NoitaEntity target)
	{
		if (Probes.TryGetValue(target.Root, out var probe)) probe.Frame = -1;
		CastCombatProfile.Invalidate(target);
	}

	internal static Signature Measure(NoitaEntity root)
	{
		var cached = Probes.GetOrCreateValue(root);
		var world = root.World;
		long frame = world?.Frame ?? -1;
		uint tagVer = world?.TagVersion ?? 0, hbVer = world?.HitboxVersion ?? 0;
		if (cached.Frame == frame && frame >= 0 && cached.TagVersion == tagVer && cached.HitboxVersion == hbVer) return cached.Value;
		ulong layout = NoitaHashing.Fnv64OffsetBasis, geometry = layout, scripts = layout, parts = layout;
		Rectangle bounds=default;
		void Mix(ref ulong h, int v) => h = NoitaHashing.Fnv1a64Step(h, (uint)v);
		ulong rootTagXor = 0, rootTagSum = 0;
		int rootTagCount = 0;
		foreach (var tag in root.Tags) {
			ulong th = NoitaHashing.Fnv1a64Step(NoitaHashing.Fnv64OffsetBasis, (uint)tag.GetHashCode(StringComparison.Ordinal));
			rootTagXor ^= th;
			rootTagSum = unchecked(rootTagSum + th);
			rootTagCount++;
		}
		Mix(ref parts, rootTagCount);
		Mix(ref parts, (int)rootTagXor);
		Mix(ref parts, (int)(rootTagXor >> 32));
		Mix(ref parts, (int)rootTagSum);
		Mix(ref parts, (int)(rootTagSum >> 32));
		void Fields(ref ulong h, Dictionary<string, object> fields, bool fast, string type = null) {
			foreach (var pair in fields) {
				if (!TransfersActorField(type, pair.Key, pair.Value) || fast && FastField(pair.Key)) continue;
				Mix(ref h,pair.Key.GetHashCode(StringComparison.Ordinal));
				if (pair.Value is byte[] blob) foreach (var value in blob) Mix(ref h,value);
				else Mix(ref h,pair.Value?.GetHashCode() ?? -1);
			}
		}
		void ComponentFields(ref ulong h, NoitaComponent.ReadOnlyFieldsEnumerable fields, bool fast, string type = null) {
			foreach (var pair in fields) {
				if (!TransfersActorField(type, pair.Key, pair.Value) || fast && FastField(pair.Key)) continue;
				Mix(ref h,pair.Key.GetHashCode(StringComparison.Ordinal));
				if (pair.Value is byte[] blob) foreach (var value in blob) Mix(ref h,value);
				else Mix(ref h,pair.Value?.GetHashCode() ?? -1);
			}
		}
		void Visit(NoitaEntity e, int depth) {
			if (depth > 128) { Mix(ref layout,e.Id); return; }
			Mix(ref layout,e.Id); Mix(ref layout,e.PersistentId.GetHashCode());
			Mix(ref layout,e.Name?.GetHashCode(StringComparison.Ordinal) ?? 0);
			foreach (var tag in e.Tags) Mix(ref layout,tag.GetHashCode(StringComparison.Ordinal));
			if (depth != 0) {
				Mix(ref geometry,e.Id);
				Mix(ref geometry,BitConverter.SingleToInt32Bits(e.X)); Mix(ref geometry,BitConverter.SingleToInt32Bits(e.Y));
				Mix(ref geometry,BitConverter.SingleToInt32Bits(e.Rotation)); Mix(ref geometry,BitConverter.SingleToInt32Bits(e.ScaleX));
				Mix(ref geometry,BitConverter.SingleToInt32Bits(e.ScaleY));
			}
			foreach (var c in e.Components) {
				if (CastActorCollider.NativePart(e,c)) {
					var box=CastActorCollider.Include(ref parts,root,e,c);
					bounds=bounds.IsEmpty ? box : Rectangle.Union(bounds,box);
				}
				Mix(ref layout,c.Id); Mix(ref layout,c.PersistentId.GetHashCode()); Mix(ref layout,c.Enabled ? 1 : 0);
				foreach (var tag in c.Tags) Mix(ref layout,tag.GetHashCode(StringComparison.Ordinal));
				if (c is LuaScriptComponent lua) {
					ulong token = CurrentState(lua).Token;
					Mix(ref scripts,c.Id); Mix(ref scripts,(int)token); Mix(ref scripts,(int)(token>>32));
					var clock = lua.Progress;
					Mix(ref geometry,c.Id); Mix(ref geometry,clock.Times); Mix(ref geometry,clock.Done ? 1 : 0);
				}
				if (NoticeComponent(c)) {
					Mix(ref geometry,c.Id); ComponentFields(ref geometry,c.EnumerateFields(),false,c.TypeName);
					if (c is ProxyComponent proxy)
						foreach (string field in Materialized(proxy)) {
							object value = c.Get(field);
							if (TransfersActorField(c.TypeName, field, value)) Mix(ref geometry,value?.GetHashCode() ?? -1);
						}
				}
				else {
					ComponentFields(ref layout,c.EnumerateFields(),true,c.TypeName);
					if (c is ProxyComponent proxy) {
						foreach (string field in Materialized(proxy)) if (!FastField(field) && c.Get(field) is { } value && TransfersActorField(c.TypeName, field, value)) {
							Mix(ref geometry,field.GetHashCode(StringComparison.Ordinal)); Mix(ref geometry,value.GetHashCode());
						}
					}
				}
				foreach (var pair in c.PeekObjects()) { Mix(ref layout,pair.Key.GetHashCode(StringComparison.Ordinal)); Fields(ref layout,pair.Value,false,c.TypeName); }
			}
			foreach (var child in e.Children) if (child.Alive && !SeparateEntity(child)) Visit(child,depth+1);
		}
		Visit(root,0);
		cached.Frame = frame;
		cached.TagVersion = tagVer;
		cached.HitboxVersion = hbVer;
		var herd=CastActorCollider.HerdOf(root);
		cached.PartBounds=bounds;
		return cached.Value = new(layout,geometry,scripts,new(parts,!bounds.IsEmpty,herd.Herd,herd.Base));
	}

	internal static void Write(BinaryWriter writer, NoitaEntity actor, ComponentSchema schema, bool detail = true, bool bare = false)
	{
		writer.Write(detail);
		writer.Write(!bare);
		var mark=Measure(actor);
		writer.Write(mark.Layout); mark.Collider.Write(writer,bare);
		var player = (actor as PlayerProxy)?.Player;
		var npc = (actor as NpcProxy)?.Npc;
		writer.Write(player != null);
		writer.Write(player?.whoAmI ?? npc?.whoAmI ?? -1);
		writer.Write(npc?.type ?? 0);
		writer.Write(actor is not PlayerProxy and not NpcProxy || actor is CreatureProxy or global::NoitaWorld.Content.Creatures.PhysicsCreatureProxy || actor.First<MortalBehaviour>() != null);
		var pose = CastActorPose.Of(actor);
		pose.Write(writer);
		if (bare) {
			var box = Probes.GetOrCreateValue(actor).PartBounds;
			writer.Write(box.X); writer.Write(box.Y); writer.Write(box.Width); writer.Write(box.Height);
		}
		WriteNode(writer, actor, schema, detail, bare, 0);
	}

	private static void WriteNode(BinaryWriter writer, NoitaEntity actor, ComponentSchema schema, bool detail, bool bare, int depth)
	{
		if (depth > 128) throw new InvalidDataException("cast actor child depth");
		writer.Write(actor.Id);
		Protocol.WriteGuid(writer, actor.PersistentId);
		CastEventKey birth=default;
		bool attachedBirth=!bare && actor.Parent!=null && CastPredictionBridge.TryKey(actor,out birth);
		writer.Write(attachedBirth);
		if (attachedBirth) birth.Write(writer);
		Protocol.Text(writer, bare ? "" : actor.Name);
		Protocol.Text(writer, bare ? "" : actor.FilePath);
		writer.Write(actor.X); writer.Write(actor.Y);
		writer.Write(actor.Rotation); writer.Write(actor.ScaleX); writer.Write(actor.ScaleY);
		if (bare) {
			bool homing = actor.HasTag("homing_target");
			writer.Write((ushort)(homing ? 1 : 0));
			if (homing) Protocol.Text(writer, "homing_target");
			writer.Write((ushort)0);
			writer.Write((ushort)0);
			return;
		}
		WriteTags(writer, actor.Tags);
		int count = detail ? actor.Components.Count : actor.Components.Count(InOutline);
		writer.Write(checked((ushort)count));
		foreach (var component in actor.Components) {
			if (!detail && !InOutline(component)) continue;
			Protocol.Text(writer, component.TypeName);
			writer.Write(component.Id);
			if (component.TypeName=="HitboxComponent") {
				var born=HitboxRegistration.Read(component);
				writer.Write7BitEncodedInt64(born.Frame); writer.Write7BitEncodedInt(born.Ordinal);
			}
			Protocol.WriteGuid(writer, component.PersistentId);
			CastEventKey direct=default;
			bool attached=actor.World is SpellWorld spells && spells.DirectKey(component,out direct);
			writer.Write(attached); if (attached) direct.Write(writer);
			writer.Write(component.Enabled);
			writer.Write(component.LifecycleAdded);
			WriteTags(writer, component.Tags);
			if (component is LuaScriptComponent lua) {
				var clock = lua.Progress;
				writer.Write(CurrentState(lua).Token); writer.Write(clock.Frame); writer.Write(clock.Times); writer.Write(clock.Done);
			}
			bool partial = !detail && !NoticeComponent(component);
			bool body = detail || NoticeComponent(component) || partial;
			writer.Write(body); if (!body) continue;
			writer.Write(partial);
			if (!partial && component is VelocityBehaviour velocity)
				velocity.FlushVelocity();
			Dictionary<string, object> singleFields = null;
			Dictionary<string, object> fields;
			if (partial) {
				fields = new(StringComparer.Ordinal);
				foreach (var pair in component.EnumerateFields())
					if (CombatField(component.TypeName, pair.Key) && TransfersActorField(component.TypeName, pair.Key, pair.Value))
						fields[pair.Key] = pair.Value;
			}
			else if (component.HasDirectFieldBagAccess) {
				fields = TransferableBag(component.TypeName, component.Fields);
			}
			else if ((singleFields = component.TryPeekSingleFieldDictionary()) != null) {
				fields = TransferableBag(component.TypeName, singleFields);
			}
			else {
				fields = new(component.FieldCount, StringComparer.Ordinal);
				foreach (var pair in component.EnumerateFields())
					if (TransfersActorField(component.TypeName, pair.Key, pair.Value))
						fields[pair.Key] = pair.Value;
			}
			if (component is ProxyComponent proxy) {
				if (singleFields != null && ReferenceEquals(fields, singleFields)) fields = new(fields,StringComparer.Ordinal);
				foreach (string name in Materialized(proxy))
					if ((!partial || !FastField(name)) && proxy.Get(name) is { } value && TransfersActorField(component.TypeName, name, value))
						fields[name] = value;
			}
			EntityTransferCodec.Bag(writer, fields);
			if (partial) {
				Dictionary<string, object> multipliers = null;
				bool resistance = component.TypeName == "DamageModelComponent" && component.TryPeekObject("damage_multipliers", out multipliers);
				writer.Write((ushort)(resistance ? 1 : 0));
				if (resistance) {
					Protocol.Text(writer,"damage_multipliers"); EntityTransferCodec.Bag(writer,TransferableBag(component.TypeName, multipliers));
				}
				if (component is LuaScriptComponent) writer.Write(false);
				continue;
			}
			writer.Write(checked((ushort)component.ObjectCount));
			foreach (var (name, values) in component.PeekObjects()) {
				Protocol.Text(writer, name);
				EntityTransferCodec.Bag(writer, TransferableBag(component.TypeName, values));
			}
			if (component is LuaScriptComponent script) {
				var scalarState = CurrentState(script).State;
				if (scalarState != null) {
					var clock = script.Progress;
					scalarState["frame"] = clock.Frame; scalarState["times"] = clock.Times; scalarState["done"] = clock.Done;
				}
				writer.Write(scalarState != null);
				if (scalarState != null) EntityTransferCodec.Bag(writer, scalarState);
			}
		}
		int children = 0;
		foreach (var child in actor.Children) if (child.Alive && !SeparateEntity(child)) children++;
		writer.Write(checked((ushort)children));
		foreach (var child in actor.Children) if (child.Alive && !SeparateEntity(child)) WriteNode(writer, child, schema, detail, false, depth+1);
	}

	internal static CastActor Read(BinaryReader reader)
	{
		var actor = new CastActor {
			Detailed = reader.ReadBoolean(), GeometryReady = reader.ReadBoolean(), Layout = reader.ReadUInt64(),
		};
		actor.Collider=CastActorCollider.Read(reader,!actor.GeometryReady);
		actor.PlayerActor=reader.ReadBoolean(); actor.HostSlot=reader.ReadInt32(); actor.NpcType=reader.ReadInt32(); actor.NativeNpc=reader.ReadBoolean();
		var pose = CastActorPose.Read(reader);
		if (!actor.GeometryReady) {
			actor.ProvisionalParts = new(reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32(),reader.ReadInt32());
			actor.ProvisionalCentre = pose.Centre;
			if (actor.Detailed || actor.ProvisionalParts.Width < 0 || actor.ProvisionalParts.Height < 0)
				throw new InvalidDataException("cast actor pending geometry");
		}
		ReadNode(reader, actor, actor, 0);
		actor.Combat = pose.Combat ?? throw new InvalidDataException("cast actor has no combat profile");
		pose.Apply(actor);
		return actor;
	}

	private static void ReadNode(BinaryReader reader, CastSampleNode node, CastActor actor, int depth)
	{
		if (depth > 128) throw new InvalidDataException("cast actor child depth");
		node.Id = ReadId(reader);
		node.PersistentId = Protocol.Guid(reader); if (reader.ReadBoolean()) node.Birth = CastEventKey.Read(reader);
		node.Name = Protocol.Text(reader); node.FilePath = Protocol.Text(reader);
		node.X = reader.ReadSingle(); node.Y = reader.ReadSingle(); node.Rotation = reader.ReadSingle();
		node.ScaleX = reader.ReadSingle(); node.ScaleY = reader.ReadSingle();
		if (node.PersistentId == Guid.Empty || !float.IsFinite(node.X) || !float.IsFinite(node.Y) ||
			!float.IsFinite(node.Rotation) || !float.IsFinite(node.ScaleX) || !float.IsFinite(node.ScaleY))
			throw new InvalidDataException("invalid cast actor transform");
		int tags = reader.ReadUInt16();
		for (int i = 0; i < tags; i++) node.Tags.Add(Protocol.Text(reader));
		int count = reader.ReadUInt16();
		for (int i = 0; i < count; i++) {
			string type = Protocol.Text(reader);
			NoitaComponent component = type == "LuaComponent" ? new LuaScriptComponent() : new NoitaComponent(type);
			component.Id = ReadId(reader);
			if (type=="HitboxComponent") HitboxRegistration.Remember(component,reader.Read7BitEncodedInt64(),reader.Read7BitEncodedInt(),true);
			if (!node.SampledComponents.Add(component.Id)) throw new InvalidDataException("duplicate cast component");
			component.PersistentId = Protocol.Guid(reader);
			if (reader.ReadBoolean()) (node.ComponentBirths??=new()).Add(component.Id,CastEventKey.Read(reader));
			component.Enabled = reader.ReadBoolean(); component.LifecycleAdded = reader.ReadBoolean();
			ReadTags(reader, component.Tags);
			node.Components.Add(component);
			if (component.PersistentId == Guid.Empty) throw new InvalidDataException("cast component generation");
			if (component is LuaScriptComponent) {
				actor.ScriptTokens.Add(component.PersistentId,reader.ReadUInt64());
				actor.ScriptClocks.Add(component.PersistentId,(reader.ReadInt32(),reader.ReadInt32(),reader.ReadBoolean()));
			}
			if (!reader.ReadBoolean()) continue;
			if (reader.ReadBoolean()) node.PartialComponents.Add(component.Id);
			else node.CompleteComponents.Add(component.Id);
			foreach (var (key, value) in EntityTransferCodec.Bag(reader)) component.Fields.Add(key, value);
			int objects = reader.ReadUInt16();
			for (int o = 0; o < objects; o++) component.Objects.Add(Protocol.Text(reader), EntityTransferCodec.Bag(reader));
			if (component is LuaScriptComponent script) {
				if (reader.ReadBoolean()) actor.ScriptState.Add(script, EntityTransferCodec.Bag(reader));
				else actor.DeferredCallbacks.Add(script.PersistentId);
			}
		}
		int children = reader.ReadUInt16();
		for (int i = 0; i < children; i++) {
			var child = new CastAttachment();
			ReadNode(reader, child, actor, depth + 1);
			node.AddChild(child);
		}
	}

	private static int ReadId(BinaryReader r) => r.ReadInt32() is > 0 and var id ? id : throw new InvalidDataException("cast actor handle");

	private static void WriteTags(BinaryWriter w, IReadOnlyCollection<string> tags)
	{
		w.Write(checked((ushort)tags.Count));
		foreach (string tag in tags) Protocol.Text(w, tag);
	}

	private static void ReadTags(BinaryReader r, HashSet<string> tags)
	{
		int count = r.ReadUInt16();
		for (int i = 0; i < count; i++) tags.Add(Protocol.Text(r));
	}
}

internal abstract class CastSampleNode : NoitaEntity
{
	internal CastEventKey? Birth;
	internal Dictionary<int,CastEventKey> ComponentBirths;
	internal HashSet<int> SampledComponents = new(), CompleteComponents = new(), PartialComponents = new();
}

internal sealed class CastAttachment : CastSampleNode { }

internal sealed partial class CastActor : CastSampleNode
{
	internal int Registration => Id;
	internal readonly CastActorTimeline Timeline = new();
	internal long LastSample => Timeline.PoseFrame;
	internal bool GeometryReady;
	internal CastActorCollider Collider;
	internal ulong? SampledCollider;
	internal bool ProjectilePartsReady => GeometryReady || SampledCollider==Collider.Parts;
	internal bool PendingCollisionStatus => WaitingStatus.Count!=0 || UncertainHealth.Count!=0 && Health.Value<=0;
	internal long ProvisionalAt = -1;
	internal long FirstOutlineReceived = -1, FirstDetailReceived = -1;
	internal Rectangle ProvisionalParts;
	internal Vector2 ProvisionalCentre;
	internal ulong Layout;
	internal bool Detailed;
	internal bool PlayerActor, Friendly, Critter, Invulnerable, NativeNpc;
	internal int HostSlot, NpcType;
	internal Rectangle Bounds;
	internal CastActorPose Authoritative;
	internal long CombatFrame = -1, CombatMotionFrame = -1;
	internal CastCombatProfile Combat;
	internal void SampleCombat(long frame, CastCombatProfile combat, bool motion)
	{
		if (combat == null || frame < CombatFrame || !motion && frame == CombatMotionFrame) return;
		Combat = combat; CombatFrame = frame;
		if (motion) CombatMotionFrame = frame;
	}
	internal readonly CastActorHealth Health = new();
	internal readonly HashSet<CastEventKey> UncertainHealth = new();
	internal readonly Dictionary<LuaScriptComponent, Dictionary<string, object>> ScriptState = new();
	internal HashSet<Guid> DeferredCallbacks = new();
	internal readonly Dictionary<Guid,(int Frame,int Times,bool Done)> ScriptClocks = new();
	internal readonly Dictionary<Guid,ulong> ScriptTokens = new(), RestoredTokens = new();

	internal void RestoreScripts()
	{
		foreach (var (component, state) in ScriptState) {
			component.RestoreTransferState(state, new(0, 0, 0));
			RestoredTokens[component.PersistentId] = ScriptTokens[component.PersistentId];
		}
		ScriptState.Clear();
	}

	internal void FollowLocalPlayer(Player player)
	{
		X = player.Center.X / NoitaScale.Px;
		Y = player.Center.Y / NoitaScale.Px;
		ScaleX = player.direction < 0 ? -1f : 1f;
		Bounds = player.Hitbox;
		SetVelocity(player.velocity / (NoitaScale.Px * NoitaScale.Dt));
	}

	internal void SetVelocity(Vector2 v)
	{
		var native = new Vec2(v.X, v.Y);
		Update(First("CharacterDataComponent", true)); Update(First("VelocityComponent", true));
		void Update(NoitaComponent c) { if (c != null && c.V("mVelocity") != native) c.Set("mVelocity", native); }
	}
	internal void ApplyHealth()
	{
		var model = First("DamageModelComponent", true);
		if (model == null) return;
		model.Set("hp", Health.Value); model.Set("max_hp", Health.Maximum);
		Invulnerable = Authoritative.Invulnerable || Health.Value <= 0;
		if (Health.Value > 0) DeathSent = false;
	}
}
