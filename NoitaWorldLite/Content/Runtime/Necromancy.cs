using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Death bridge for effect_necromancy. A corpse is a mortal body, never a second loot-bearing NPC.</summary>
public static class Necromancy
{
	internal readonly record struct HitContext(NoitaEntity Target, NoitaComponent Projectile, NoitaEntity Source);
	[ThreadStatic] private static HitContext _hit;
	/// <summary>The projectile of this target's current damage delivery; nested hits cannot borrow another victim's source.</summary>
	internal static NoitaComponent ProjectileFor(NoitaEntity target) => target != null && ReferenceEquals(_hit.Target, target) ? _hit.Projectile : null;
	internal readonly struct Scope : IDisposable
	{
		private readonly HitContext _previous;
		internal Scope(HitContext previous) => _previous = previous;
		public void Dispose() => _hit = _previous;
	}
	internal static Scope ObserveHit(NoitaEntity target, NoitaComponent projectile, NoitaEntity source, bool healing)
	{
		var old = _hit;
		_hit = !healing && projectile != null ? new HitContext(target, projectile, source) : default;
		return new Scope(old);
	}

	public static bool Eligible(NPC n, bool dying = false) => !TWorld.IsTargetProxy(n) && NecromancyRules.Eligible(
		HostBossClassifier.IsBossOrPart(n), n.townNPC, n.friendly, n.realLife >= 0,
		n.immortal, !dying && n.dontTakeDamage, HostBossClassifier.IsCountsAsCritter(n),
		n.ModNPC is NoitaCreature { PuppetOf: >= 0 });

	/// <summary>HitEffect runs after health loss and before checkDead. Failed hits never reach this marker.</summary>
	internal static void Hit(NPC npc, NPC.HitInfo hit)
	{
		if (!Authority.Write() || hit.Damage <= 0 || _hit.Target is not NpcProxy target || target.Npc != npc || !Eligible(npc)) return;
		foreach (string file in _hit.Projectile.S("damage_game_effect_entities").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			var effect = NoitaRuntime.Factory.Xml.Load(file)?.Components.FirstOrDefault(NecromancyRules.IsEffect);
			if (effect != null) Mark(npc, effect, _hit.Source);
		}
	}

	/// <summary>Consume this full custom effect before the generic buff mapper. Projectile marks are owned by HitEffect.</summary>
	internal static bool ApplyFile(NoitaEntity target, EntityDef def, NoitaEntity source)
	{
		var effect = def.Components.FirstOrDefault(NecromancyRules.IsEffect);
		if (effect == null) return false;
		if (source?.First<ProjectileBehaviour>(includeDisabled: true) == null && target is NpcProxy np && np.Npc.active && np.Npc.life > 0 && Eligible(np.Npc))
			Mark(np.Npc, effect, source);
		return true;
	}

	private static void Mark(NPC npc, ComponentDef effect, NoitaEntity source)
	{
		if (!Authority.Write() || TWorld.Instance is not { } world) return;
		var state = npc.GetGlobalNPC<NecromancyNPC>();
		state.Window.Apply(world.Frame, (int)NoitaComponent.ToFloat(effect.Attr("frames"), 200));
		state.CorpseFile = effect.Attr("ragdoll_effect_custom_entity_file");
		state.Owner = Damage.OwnerOf(source)?.whoAmI ?? -1;
	}

	private sealed record Part(string File, string Material, bool[,] Mask, Vector2 At, float Rotation);
	private static Part CorpsePart(NoitaEntity source, NPC npc)
	{
		var parts = new List<Part>();
		bool native = npc.ModNPC is NoitaCreature or PhysicsCreature;
		if (native) {
			// Preserve a live physics creature's surviving pixels, not a fresh copy of its whole sprite.
			foreach (var shape in source.Components.OfType<PhysicsImageShapeBehaviour>()) {
				var body = shape.Body ?? source.Components.OfType<PhysicsBodyBehaviour>().Select(c => c.OwnedBody).FirstOrDefault(b => b != null);
				if (shape.Mask == null || body == null) continue;
				var centre = PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
				parts.Add(new(shape.S("image_file"), shape.S("material", "meat"), shape.Mask, new(centre.X, centre.Y), body.GetAngle()));
			}
		}
		var largest = NecromancyRules.Largest(parts.Select(p => p.Mask).ToArray());
		return largest.index < 0 ? null : parts[largest.index] with { Mask = largest.mask };
	}

	internal static NoitaEntity Raise(NPC npc, NecromancyNPC mark)
	{
		if (!Authority.Write() || TWorld.Instance is not { } world || !mark.Window.Consume(world.Frame) || !Eligible(npc, dying: true)) return null;
		var source = world.NpcEntity(npc);
		var def = world.Factory.Xml.Load(mark.CorpseFile);
		if (def == null) return null;
		var part = CorpsePart(source, npc);
		List<NoitaEntity> listed = null;
		FallingGround main = null;
		if (part == null) {
			bool native = npc.ModNPC is NoitaCreature or PhysicsCreature;
			var damage = native ? Electric.DamageModelOf(source) : null;
			if (native && (damage == null || !damage.B("create_ragdoll", true))) return null;
			string list = native ? damage.S("ragdoll_filenames_file") : "data/ragdolls/zombie/filenames.txt";
			string material = native ? damage.S("ragdoll_material", "meat") : "meat";
			// Empty-list automatic sprites stay ordinary corpses (native Lukki positive/off/create controls).
			if (!EdibleRagdolls.IsPart(list) || list.EndsWith("/filenames_empty.txt", StringComparison.Ordinal)) return null;
			listed = EdibleRagdolls.CreateListed(world, source, npc, list, material, damage);
			// The native pass selects the actual largest b2Body mass after the complete ragdoll has been built.
			main = listed.Select(e => e.First<FallingGround>()).Where(g => g.Body != null).OrderByDescending(g => g.Body.GetMass()).FirstOrDefault();
			if (main == null) return null;
			part = new(main.SourceFile, main.Material, main.Mask, new(main.Entity.X, main.Entity.Y), main.Entity.Rotation);
		}
		var corpse = new NoitaEntity { Name = source.Name, FilePath = def.File, X = part.At.X, Y = part.At.Y, Rotation = part.Rotation };
		corpse.Tags.UnionWith(def.Tags); corpse.Tags.Add(NecromancyRules.CorpseTag);
		foreach (var cd in def.Components) {
			// Do not replay birth/death rewards or inherited item-chest scripts on a second life.
			if (cd.Type is "LuaComponent" or "ItemChestComponent") continue;
			corpse.Components.Add(world.Factory.CreateComponent(cd, dataOnly: cd.Type == "AnimalAIComponent"));
		}
		corpse.First("GenomeDataComponent")?.Set("herd_id", "player");
		// Ordinary Terraria proxies have rank zero and no predator flag. Include them in native prey selection.
		corpse.First("GenomeDataComponent")?.Set("is_predator", true);
		corpse.First("GenomeDataComponent")?.Set("food_chain_rank", -1);
		var camera = corpse.First("CameraBoundComponent");
		// Dynamically assembled corpses are temporary summons: file-only freeze/reload cannot rebuild their parts.
		camera?.Set("freeze_on_distance_kill", false); camera?.Set("freeze_on_max_count_kill", false);
		var body = (PhysicsBodyBehaviour)world.Factory.CreateComponent("PhysicsBodyComponent", new Dictionary<string, string> {
			["allow_sleep"] = "0", ["on_death_leave_physics_body"] = "0", ["fixed_rotation"] = "0", ["angular_damping"] = "0.02",
		});
		var shape = (PhysicsImageShapeBehaviour)world.Factory.CreateComponent("PhysicsImageShapeComponent", new Dictionary<string, string> {
			["image_file"] = part.File, ["material"] = part.Material, ["centered"] = main == null ? "1" : "0",
		});
		shape.Keep(part.Mask);
		if (main != null) {
			int width = main.Mask.GetLength(0), height = main.Mask.GetLength(1);
			for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
				if (main.Mask[x, y]) { uint rgba = main.Pixels[y * width + x]; shape.Recolour(x, y, (_, _) => rgba); }
			shape.Redraw();
		}
		corpse.Components.Add(body); corpse.Components.Add(shape);
		var control = new NecromancyCorpseBehaviour(); control.Set("owner", mark.Owner);
		control.BodyKey = main?.Key ?? BodyKeep.NewKey();
		corpse.Components.Add(control);
		world.Register(corpse);
		if (main != null) {
			body.AdoptBody(main.ReleaseBody(), shape);
			world.Unload(main.Entity);
			foreach (var member in listed) if (member.Alive) corpse.AddChild(member);
		}
		world.Activate(corpse);
		mark.Raised = corpse;
		return corpse;
	}
}

/// <summary>Per NPC hit marker and exactly-once death bridge. No reward or NPC identity is cloned.</summary>
public sealed class NecromancyNPC : GlobalNPC
{
	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);
	internal NecromancyRules.Mark Window = new();
	internal string CorpseFile;
	internal int Owner = -1;
	public NoitaEntity Raised { get; internal set; }
	public bool Marked => TWorld.Instance is { } w && Window.Active(w.Frame);
	public override void OnSpawn(NPC npc, IEntitySource source) { Window = new(); CorpseFile = null; Owner = -1; Raised = null; }
	public override void HitEffect(NPC npc, NPC.HitInfo hit) => Necromancy.Hit(npc, hit);
	public override bool PreKill(NPC npc) { Necromancy.Raise(npc, this); return true; }
}

/// <summary>Corpse-only missing animation callback and nearby-caster following; steering, pathing, HP and physics stay native.</summary>
public sealed class NecromancyCorpseBehaviour() : NoitaComponent("LiteNecromancyCorpseComponent"), IOrdered
{
	public int Order => 38;
	public int MeleeHits { get; private set; }
	internal int BodyKey;
	/// <summary>Second death releases the existing head and joints, rather than making another corpse or deleting meat.</summary>
	internal bool LeaveBody(Box2D.NetStandard.Dynamics.Bodies.Body body, PhysicsImageShapeBehaviour shape)
	{
		if (!EnemyDeathMatterRules.AllowsNecromancyLeftoverBody(NoitaWorldConfig.EnemyDeathMatter))
			return false;
		if (!Authority.Write() || World is not TWorld world || shape?.Mask is not { } mask || BodyDamage.Count(mask) == 0) return false;
		int width = mask.GetLength(0), height = mask.GetLength(1);
		var rgba = new uint[width * height];
		for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
			if (mask[x, y]) rgba[y * width + x] = shape.ShownColour(x, y);
		var at = PhysicsWorld.ToPixels(body.GetPositionPrecise());
		var loose = new FallingGround(mask, rgba) {
			SourceFile = shape.S("image_file"), Material = shape.S("material"), IsCorpse = true,
			CollisionGroup = body.GetFixtureList()?.FilterData.groupIndex ?? 0, Key = BodyKey, Pivot = shape.Pivot,
		};
		loose.AdoptBody(body);
		var remains = world.Register(new NoitaEntity { X = at.X, Y = at.Y });
		world.AddComponent(remains, loose); world.Activate(remains);
		shape.Body = null;
		return true;
	}
	public override void OnEntityDeath()
	{
		bool keepBodies = EnemyDeathMatterRules.AllowsNecromancyLeftoverBody(NoitaWorldConfig.EnemyDeathMatter);
		foreach (var child in Entity.Children.ToArray()) {
			if (child.First<FallingGround>() == null) continue;
			child.Parent = null; Entity.Children.Remove(child);
			if (!keepBodies) World?.Unload(child);
		}
	}
	public override void Update()
	{
		if (Entity.First<PhysicsAIBehaviour>() is not { } ai || Entity.First("AnimalAIComponent") is not { } animal ||
			Entity.First<MortalBehaviour>() is not { Dead: false }) return;
		var target = ai.TargetEntity();
		if (target != null && target is not PlayerProxy && animal.B("mMeleeAttacking") && World.Frame >= animal.I("mMeleeAttackNextFrame")) {
			Vector2 delta = new(target.X - Entity.X, target.Y - Entity.Y);
			if (delta.LengthSquared() <= MathF.Pow(animal.F("attack_melee_max_distance", 20), 2)) {
				Damage.Apply(target, animal.F("mNextMeleeAttackDamage") * Balance.NoitaDamageUnit, Entity,
					delta == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(delta), false, knockback: .1f, damageType: "melee");
				animal.Set("mMeleeAttackNextFrame", World.Frame + animal.I("attack_melee_frames_between", 10));
				animal.Set("mMeleeAttacking", false); MeleeHits++;
			}
		}
		ai.Goal = null;
		// Vanilla NPC proxies have no native PathFindingGridMarker. DefaultTarget cannot find their herd in
		// the native search grid, even after perception selects them. Supply the observed target as an explicit goal.
		if (target is NpcProxy npc && npc.Npc.ModNPC is not NoitaCreature and not PhysicsCreature)
			ai.Goal = new(target.X, target.Y);
		int owner = I("owner", -1);
		if (target == null && owner >= 0 && owner < Main.maxPlayers && Main.player[owner] is { active: true, dead: false } player) {
			var at = player.Center / NoitaScale.Px;
			float distance = Vector2.DistanceSquared(at, new(Entity.X, Entity.Y));
			float range = animal.F("creature_detection_range_x", 300);
			if (distance > 24 * 24 && distance < range * range) ai.Goal = new(at.X, at.Y);
		}
	}
}
