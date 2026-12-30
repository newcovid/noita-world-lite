using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>Area queries over Terraria NPCs and players, in Noita units, returning their proxies.</summary>
public static class Area
{
	public static List<NoitaEntity> Mortals(SpellWorld world, Vector2 worldCenter, float worldRadius, Rectangle? box = null)
	{
		var list = new List<NoitaEntity>();
		if (world is OwnerSpellWorld owner) {
			foreach (var actor in owner.Actors)
				if (actor.Alive && actor.HostSlot >= 0 && (!actor.PlayerActor || !actor.Combat.Has(CastCombatProfile.Traits.Dead)) &&
					(box is { } query ? query.Intersects(actor.Bounds) : Explosion.Overlaps(actor.Bounds, worldCenter, worldRadius)))
					list.Add(actor);
			// Host Area queries visit NPC slots first, then player slots, regardless of which actor page arrived first.
			list.Sort(static (a,b) => {
				var left=(CastActor)a; var right=(CastActor)b;
				int kind=left.PlayerActor.CompareTo(right.PlayerActor);
				return kind!=0 ? kind : left.HostSlot.CompareTo(right.HostSlot);
			});
			return list;
		}
		var w = (TWorld)world;
		foreach (NPC npc in Main.ActiveNPCs)
			if (!TWorld.IsTargetProxy(npc) && (box is { } b ? b.Intersects(npc.Hitbox) : Explosion.Overlaps(npc.Hitbox, worldCenter, worldRadius)))
				list.Add(w.NpcEntity(npc));
		foreach (Player p in Main.ActivePlayers)
			if (!p.dead && (box is { } b ? b.Intersects(p.Hitbox) : Explosion.Overlaps(p.Hitbox, worldCenter, worldRadius)))
				list.Add(w.PlayerEntity(p));
		return list;
	}

	/// <summary>True when target is the player who (ultimately) created source and friendly fire / self damage says to spare them.</summary>
	public static bool SpareOwner(NoitaEntity target, NoitaEntity source, bool friendlyFire = false) =>
		(!friendlyFire || !NoitaWorldConfig.SelfDamage) && target switch {
			PlayerProxy pp => pp.Player.whoAmI == Damage.OwnerSlot(source),
			CastActor { PlayerActor: true } actor => actor.HostSlot == Damage.OwnerSlot(source),
			_ => false,
		};

	internal static Rectangle Hitbox(NoitaEntity actor) => actor is CastActor snapshot ? snapshot.Bounds :
		actor is NpcProxy npc ? npc.Npc.Hitbox : ((PlayerProxy)actor).Player.Hitbox;
}

/// <summary>
/// CellEaterComponent (black holes, worm shot, discs): eats terrain in a radius every frame. Eaten cells vanish (no drops),
/// like Noita. Tiles harder than the wand tier allows survive, which keeps Terraria's progression gates.
/// </summary>
public sealed class CellEaterBehaviour() : NoitaComponent("CellEaterComponent"), IOrdered
{
	public int Order => 70;

	/// <summary>Noita's matter eaters ignore only indestructible materials; Terraria caps by durability (see <see cref="Balance.TileDurability"/>).</summary>
	public const int BaseMaxDurability = 12;

	private uint _filterVersion = uint.MaxValue;
	private bool _limitedMaterials, _onlyStain, _eatDynamicBodies = true;
	private int _eatProbability = 100;
	private float _radius = 10f;
	private ushort _ignoredMaterial, _sparkMaterial;
	private string _ignoredTag = "";
	private HashSet<ushort> _allowedMaterials;
	private Func<ushort, bool> _acceptsDelegate;
	private readonly List<Point> _bitten = new();
	private readonly List<Cells.GroundBites.Bite> _bites = new();

	private bool AcceptsMaterial(ushort m) =>
		m != _ignoredMaterial && m != _sparkMaterial && (_allowedMaterials == null || _allowedMaterials.Contains(m)) &&
		(_ignoredTag.Length == 0 || !Cells.MatterSystem.Rules.HasTag(m, _ignoredTag));

	private Func<ushort, bool> MaterialFilter()
	{
		if (!HasDirectFieldBagAccess && _filterVersion == FieldVersion && _acceptsDelegate != null)
			return _acceptsDelegate;
		_limitedMaterials = B("limited_materials");
		_onlyStain = B("only_stain");
		_eatDynamicBodies = B("eat_dynamic_physics_bodies", true);
		_eatProbability = I("eat_probability", 100);
		_radius = F("radius", 10);
		if (_limitedMaterials) {
			_allowedMaterials ??= new HashSet<ushort>();
			_allowedMaterials.Clear();
			ReadOnlySpan<char> rest = S("materials").AsSpan();
			while (!rest.IsEmpty) {
				int comma = rest.IndexOf(',');
				ReadOnlySpan<char> token = (comma < 0 ? rest : rest[..comma]).Trim();
				if (!token.IsEmpty)
					_allowedMaterials.Add(Cells.Matter.Id(token.ToString()));
				if (comma < 0)
					break;
				rest = rest[(comma + 1)..];
			}
		}
		else {
			_allowedMaterials = null;
		}
		string ignoredName = S("ignored_material");
		_ignoredTag = S("ignored_material_tag");
		_ignoredMaterial = ushort.TryParse(ignoredName, out ushort id) ? id : Cells.Matter.Id(ignoredName);
		_sparkMaterial = Cells.Matter.Id("spark");
		_acceptsDelegate ??= AcceptsMaterial;
		if (!HasDirectFieldBagAccess)
			_filterVersion = FieldVersion;
		return _acceptsDelegate;
	}

	public override void Update()
	{
		var accepts = MaterialFilter();
		if (NoitaWorldConfig.TerrainOnTiles == MatterTileMode.Off || !TerrainProtection.AllowsSource(Entity) ||
			_onlyStain && !_limitedMaterials || Perks.LitePerkEcology.DetersDigging(Entity))
			return;
		int probability = _eatProbability;
		bool blackHole = Entity.HasTag("black_hole");
		// A long-lived hole can cross already received terrain while its owner's matter clock is still unavailable.
		using var terrainSource = TerrainProtection.Enter(Entity);
		using var operation = SpellTerrain.Begin(ownsFormalGround: blackHole);
		bool canEatTree = !_limitedMaterials || accepts(Cells.Matter.Id("wood_static"));
		int bonus = Entity.Root.First<ProjectileBehaviour>()?.DurabilityBonus ?? 0;
		Vector2 c = NoitaScale.ToWorld(Entity);
		float nr = _radius;
		Cells.Matter.Eat(c, nr, BaseMaxDurability + bonus, probability, accepts);
		if (World.IsPrivateCast) PrivateBodyEater(accepts);
		else BodyDamage.Eaten(this, accepts);
		float r = nr * NoitaScale.Px;
		int ri = (int)Math.Ceiling(r / 16f) + 1, ci = (int)(c.X / 16f), cj = (int)(c.Y / 16f);
		float ncx = c.X / NoitaScale.Px, ncy = c.Y / NoitaScale.Px;
		int detailed = 0;
		var bitten = _bitten;
		var bites = _bites;
		bitten.Clear();
		bites.Clear();
		for (int i = ci - ri; i <= ci + ri; i++) {
			for (int j = cj - ri; j <= cj + ri; j++) {
				if (!WorldGen.InWorld(i, j, 10))
					continue;
				var foreground = new SpellTerrain.Foreground(i, j);
				if (!foreground.HasTile)
					continue;
				if (foreground.Bitable(out ushort ground, allowCursed: blackHole)) {
					// pixel-exact ground: each pixel inside goes with the eater's probability
					if (!accepts(ground) || !CanEatGround(foreground, BaseMaxDurability + bonus, blackHole, allowSupportedTree: canEatTree))
						continue;
					ulong disc = 0;
					for (int bit = 0; bit < Core.WorldScale.TileArea; bit++) {
						int dx = i * Core.WorldScale.NoitaPixelsPerTile + (bit & Core.WorldScale.TileMask) - (int)ncx;
						int dy = j * Core.WorldScale.NoitaPixelsPerTile + (bit >> Core.WorldScale.TileBits) - (int)ncy;
						if (dx * dx + dy * dy < nr * nr && SpellTerrain.Roll(101) < probability) disc |= 1UL << bit;
					}
					if (disc != 0 && canEatTree)
						SpellTerrain.FellSupportedTreeIfAny(i, j, BaseMaxDurability + bonus, Entity, margin: 10);
					Cells.GroundBites.Bite b = Cells.GroundBites.Take(i, j, disc, ref detailed);
					if (b.Taken != 0) {
						b.Material = ground;
						for (int bit = 0; bit < Core.WorldScale.TileArea; bit++)
							if ((b.Taken >> bit & 1) != 0)
								CellEaterParticles.Emit(i * Core.WorldScale.NoitaPixelsPerTile + (bit & Core.WorldScale.TileMask),
									j * Core.WorldScale.NoitaPixelsPerTile + (bit >> Core.WorldScale.TileBits), ground);
						bites.Add(b);
						bitten.Add(new Point(i, j));
						Explosion.TilesDestroyed++;
					}
					continue;
				}
				if (!Explosion.TileTouched(i, j, c, r) || SpellTerrain.Roll(101) >= probability)
					continue;
				ushort mapped = foreground.Material;
				if (mapped != 0 && !accepts(mapped)) continue;
				EatTile(i, j, BaseMaxDurability + bonus, drop: TerrainCut.IsCuttableTreeOrStalk(foreground.Type), allowSupportedTree: canEatTree);
			}
		}
		if (bites.Count > 0) {
			Cells.GroundBites.SettleTiles(bitten);
			Cells.GroundBites.Scatter(bites, blasted: false);
			bitten.Clear();
			bites.Clear();
		}
	}

	private void PrivateBodyEater(Func<ushort, bool> accepts)
	{
		if (Multiplayer.TerrainPrediction.SimulationMatter is not { } cells) return;
		int cx = (int)Entity.X, cy = (int)Entity.Y;
		float radius = _radius, r2 = radius * radius;
		int range = (int)Math.Ceiling(radius), chance = _eatProbability;
		bool moving = _limitedMaterials || _eatDynamicBodies;
		for (int y = cy - range; y <= cy + range; y++)
			for (int x = cx - range; x <= cx + range; x++)
				if ((x - cx) * (x - cx) + (y - cy) * (y - cy) < r2 && cells.RigidAt(x, y) is { } rigid &&
					(moving || rigid.IsStatic) && accepts(rigid.Material) && SpellTerrain.BodyRoll(x, y) < chance &&
					SpellTerrain.ConsumeBody(x, y, out ushort material))
					CellEaterParticles.Emit(x, y, material);
	}

	internal static bool CanEatGround(int i, int j, Tile tile, int limit, bool blackHole) =>
		CanEatGround(new(i, j), limit, blackHole);

	internal static bool CanEatGround(SpellTerrain.Foreground tile, int limit, bool blackHole, bool allowSupportedTree = true) =>
		tile.CheckBreakable(limit, TerrainProtection.Source, margin: 0, delegatedBore: false,
			allowSupportedTree: allowSupportedTree, blackHole: blackHole);

	public static bool EatTile(int i, int j, int maxDurability, bool drop = false, bool allowSupportedTree = true)
	{
		if (!WorldGen.InWorld(i, j) || !new SpellTerrain.Foreground(i, j).Breakable(maxDurability, TerrainProtection.Source, allowSupportedTree: allowSupportedTree))
			return false;
		if (allowSupportedTree)
			SpellTerrain.FellSupportedTreeIfAny(i, j, maxDurability, TerrainProtection.Source);
		if (!SpellTerrain.CutWhole(i, j, drop)) return false;
		Explosion.TilesDestroyed++;
		return true;
	}
}

/// <summary>BlackHoleComponent: pulls creatures, items and particles in, and randomly hurts what is inside.</summary>
public sealed class BlackHoleBehaviour() : NoitaComponent("BlackHoleComponent"), IOrdered
{
	private readonly Cells.BlackHoleCells _cells = new();
	private readonly List<NoitaEntity> _mortalTargets = new();
	public override void OnAdded() => BodyDamage.Note("blackhole_scope", "BlackHole host liquids use volume projection; host items use their centre as an ordinary VelocityComponent origin and retain Terraria collision/gravity; cosmetic particle flags and host knockback remain projected; fixture forces use the verified reference grid origin");
	public int Order => 39; // The native pass reads the centre before this update's projectile motion.

	public override void Update()
	{
		if (World is not SpellWorld w)
			return;
		using var operation = SpellTerrain.Begin(ownsFormalGround: true);
		_cells.Update(w, this);
		Vector2 c = NoitaScale.ToWorld(Entity);
		float r = F("radius", 16) * NoitaScale.Px;
		float pullRadius = r * 3;
		float force = F("particle_attractor_force", 2);
		float prob = F("damage_probability", 0.25f), amount = F("damage_amount", 0.1f);
		if (Cells.PhysicsSystem.World is { } physics) {
			var centre = new System.Numerics.Vector2(Entity.X, Entity.Y);
			float radius = F("radius", 16);
			foreach (var body in physics.Dynamic) {
				if (body.Type() != Box2D.NetStandard.Dynamics.Bodies.BodyType.Dynamic || body.GetFixtureList() == null) continue;
				var delta = body.GetWorldCenter() * Core.Physics.PhysicsWorld.PxPerMeter - centre;
				if (delta.LengthSquared() > radius * radius * 2.25f) continue;
				var applied = Core.Physics.BlackHolePull.FixtureForce(delta, radius, force, body.GetMass(), Core.Physics.BlackHolePull.ReferencePhysicsOrigin);
				physics.ApplyForce(body, applied, centre / Core.Physics.PhysicsWorld.PxPerMeter);
				physics.ApplyTorque(body, w.RollEngineUnit() * 30 - 15);
			}
		}
		// Native black hole pass also edits VelocityComponent directly, including fixtureless suns. VelocityBehaviour
		// applies that delta to Body1 once mPrevVelocity becomes nonzero. Register host characters before the same native
		// component query (the square includes its corners).
		if (w is TWorld host) {
			foreach (NPC npc in Main.ActiveNPCs) if (!TWorld.IsTargetProxy(npc)) host.NpcEntity(npc);
			foreach (Player player in Main.ActivePlayers) if (!player.dead) host.PlayerEntity(player);
		}
		float rawRadius = F("radius", 16);
		foreach (NoitaEntity target in w.Entities) {
			if (!target.Alive || target == Entity) continue;
			float dx = target.X - Entity.X, dy = target.Y - Entity.Y;
			if (MathF.Abs(dx) > rawRadius || MathF.Abs(dy) > rawRadius) continue;
			if (target.First("DieIfSpeedBelowComponent") is { Enabled: true }) continue;
			var delta = Core.Physics.BlackHolePull.VelocityDelta(new System.Numerics.Vector2(dx, dy), rawRadius, force);
			if (delta == System.Numerics.Vector2.Zero) continue;
			if (float.IsFinite(delta.X) && float.IsFinite(delta.Y) && target.TryGetFastVelocity(out float vx, out float vy))
				target.TrySetFastVelocity(vx + delta.X, vy + delta.Y);
			if (target.First("CharacterDataComponent") is { } charComp) {
				if (target is PlayerProxy pp)
					NoitaImpulsePlayer.ApplyImpulse(pp.Player, NoitaScale.VelToWorld(new Vector2(delta.X, delta.Y)));
				else if (target is NpcProxy np)
					NoitaImpulsePlayer.AddNpcImpulse(np.Npc, NoitaScale.VelToWorld(new Vector2(delta.X, delta.Y)));
				else if (float.IsFinite(delta.X) && float.IsFinite(delta.Y)) {
					Vec2 v = charComp.V("mVelocity");
					charComp.Set("mVelocity", new Vec2(v.X + delta.X, v.Y + delta.Y));
				}
			}
		}
		// The native pass rolls once per update and collects mortal points through before damage callbacks.
		if (w.RollEngineUnit() < prob) {
			var nativeImpulse = Core.Physics.BlackHolePull.DamageImpulse(w.RollEngineUnit(), w.RollEngineUnit());
			var impulse = new Vector2(nativeImpulse.X, nativeImpulse.Y);
			string herd = Entity.First("GenomeDataComponent")?.S("herd_id");
			float radius = rawRadius;
			float damage = amount * (Entity.Root.First<ProjectileBehaviour>()?.DamageScale ?? 1f);
			bool isTWorld = w is TWorld;
			_mortalTargets.Clear();
			foreach (NoitaEntity candidate in w.RawWithTag("mortal")) {
				if (isTWorld && candidate is PlayerProxy p && (!p.Player.active || p.Player.dead || p.Player.ghost)) continue;
				if (!w.IsMarkedForRemoval(candidate))
					_mortalTargets.Add(candidate);
			}
			try {
				for (int i = 0; i < _mortalTargets.Count; i++) {
					NoitaEntity m = _mortalTargets[i];
					if (!m.Alive || m == Entity) continue;
					float dx = m.X - Entity.X, dy = m.Y - Entity.Y;
					if (dx * dx + dy * dy >= radius * radius || m.First("DamageModelComponent") == null ||
						herd != null && m.First("GenomeDataComponent")?.S("herd_id") == herd) continue;
					NativeDamage.Script(m, damage, "physics_hit", Entity, "",
						new Damage.Blow(impulse, 1, 1, new Vector2(m.X, m.Y)));
				}
			}
			finally {
				_mortalTargets.Clear();
			}
		}
		ApplyItemPull();
		w.Particles.Attract(c, pullRadius, force * 0.15f);
	}

	/// <summary>Native ordinary-item velocity projection; the server owns the summed velocity.</summary>
	internal void ApplyItemPull()
	{
		if (!Core.Multiplayer.Authority.IsOwner || Main.netMode == NetmodeID.MultiplayerClient) return;
		Vector2 centre = NoitaScale.ToWorld(Entity);
		float radius = F("radius", 16), force = F("particle_attractor_force", 2);
		foreach (Item item in Main.ActiveItems) {
			Vector2 offset = item.Center - centre;
			var delta = Core.Physics.BlackHolePull.WorldVelocityDelta(new(offset.X, offset.Y), radius, force, NoitaScale.Dt);
			if (delta == System.Numerics.Vector2.Zero) continue;
			NoitaImpulsePlayer.AddItemImpulse(item, new Vector2(delta.X, delta.Y));
			if (Main.netMode == NetmodeID.Server) BlackHoleItemSync.Queue(item);
		}
	}
}

/// <summary>Publish each affected world's item once per six ticks, after all holes have added their velocity.</summary>
public sealed class BlackHoleItemSync : Terraria.ModLoader.ModSystem
{
	private static readonly Dictionary<int, Item> Pending = new();
	internal static void Queue(Item item) => Pending[item.whoAmI] = item;
	public override void OnWorldUnload() => Pending.Clear();
	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.Server) { Pending.Clear(); return; }
		if (Main.GameUpdateCount % 6 != 0) return;
		foreach (var (index, item) in Pending)
			if ((uint)index < Main.maxItems && item.active && ReferenceEquals(Main.item[index], item))
				NetMessage.SendData(MessageID.SyncItem, -1, -1, null, index);
		Pending.Clear();
	}
}

/// <summary>
/// AreaDamageComponent: on each eligible global frame, deliver the configured damage to tagged entity origins inside
/// the relative AABB and optional circle. Host HP fractions survive between deliveries in NativeDamage.
/// </summary>
public sealed class AreaDamageBehaviour() : NoitaComponent("AreaDamageComponent"), IOrdered
{
	public int Order => 39; // The native pass reads the carrier's position before the native pass advances it.
	private uint _cachedVersion = uint.MaxValue;
	private int _every = 1, _responsibleId;
	private float _damagePerFrame = 10f, _circleRadiusSq;
	private Vec2 _aabbMin, _aabbMax;
	private string _tag = "mortal", _damageType = "physics_hit", _deathCause = "$damage_curse";
	private readonly List<NoitaEntity> _targets = new();

	private void EnsureCachedFields()
	{
		if (!HasDirectFieldBagAccess && _cachedVersion == FieldVersion)
			return;
		_every = I("update_every_n_frame", 1);
		_damagePerFrame = F("damage_per_frame", 10);
		_responsibleId = I("entity_responsible");
		_tag = S("entities_with_tag", "mortal");
		_damageType = AreaDamageRules.DamageType(this);
		_deathCause = S("death_cause", "$damage_curse");
		_aabbMin = V("aabb_min");
		_aabbMax = V("aabb_max");
		float r = F("circle_radius");
		_circleRadiusSq = r * r;
		if (!HasDirectFieldBagAccess)
			_cachedVersion = FieldVersion;
	}

	private bool ContainsCached(float x, float y)
	{
		float x0 = Entity.X + _aabbMin.X, y0 = Entity.Y + _aabbMin.Y;
		float x1 = Entity.X + _aabbMax.X, y1 = Entity.Y + _aabbMax.Y;
		if (!(x >= x0 && x < x1 && y >= y0 && y < y1)) return false;
		if (_circleRadiusSq == 0f) return true;
		float dx = x - (x0 + x1) * .5f, dy = y - (y0 + y1) * .5f;
		return dx * dx + dy * dy < _circleRadiusSq;
	}

	private bool EligibleCached(NoitaEntity target)
	{
		if (target?.Alive != true || target.Dying || target.DeathSent || target.Wreck || target == Entity ||
			!ContainsCached(target.X, target.Y) || !target.HasTag(_tag) || target.First("DamageModelComponent") == null)
			return false;
		return Entity.First("GenomeDataComponent") == null || target.First("GenomeDataComponent") == null ||
			Core.Physics.CreatureAllegiance.Herd(Entity) != Core.Physics.CreatureAllegiance.Herd(target);
	}

	public override void Update()
	{
		if (World is not SpellWorld w || !w.IsPrivateCast && !Core.Multiplayer.Authority.Write() || !Entity.Alive || Entity.Dying)
			return;
		EnsureCachedFields();
		int every = _every;
		if (every <= 0) {
			BodyDamage.Note("area_damage_interval", "AreaDamage requires a positive update_every_n_frame; invalid intervals do not deliver damage");
			return;
		}
		if (!AreaDamageRules.Due(w.Frame, every)) return;
		float scale = Entity.Root.First<ProjectileBehaviour>()?.DamageScale ?? 1f;
		float damage = _damagePerFrame * scale;
		if (!(damage > 0) || !float.IsFinite(damage)) return;
		// Registration makes host characters part of the same tag query as ordinary DamageModel entities.
		if (w is TWorld formal)
			formal.EnsureLivingHostActorsRegistered();
		NoitaEntity responsible = AreaDamageRules.Responsible(Entity, w.Get(_responsibleId), Entity.Root.First<ProjectileBehaviour>(includeDisabled: true)?.Shooter);
		bool fusedCurse = Entity.FilePath == "data/entities/misc/rock_curse.xml" && WorldBoundary.Present &&
			Core.WorldGen.SubworldArea.IsFused(SubworldTravel.Index);
		string type = _damageType;
		// The native pass drops marked entities while collecting the damage batch, before any damage callbacks.
		_targets.Clear();
		if (_tag == "player_unit") {
			foreach (NoitaEntity candidate in w.WithTag(_tag))
				if (!w.IsMarkedForRemoval(candidate))
					_targets.Add(candidate);
		}
		else {
			bool isTWorld = w is TWorld;
			foreach (NoitaEntity candidate in w.RawWithTag(_tag)) {
				if (isTWorld && candidate is PlayerProxy p && (!p.Player.active || p.Player.dead || p.Player.ghost)) continue;
				if (!w.IsMarkedForRemoval(candidate))
					_targets.Add(candidate);
			}
		}
		try {
			for (int i = 0; i < _targets.Count; i++) {
				NoitaEntity target = _targets[i];
				EnsureCachedFields();
				if (!EligibleCached(target) || fusedCurse && !WorldBoundary.InTowerWall(target.X, target.Y)) continue;
				// Keep the area's launch scale separate from its resolved responsibility. NativeDamage.Apply owns
				// fractional HP, type resistance, SelfDamage, PvP, authority and death delivery.
				float amount = Damage.DirectAmount(target, damage, type, responsible, Entity, Perks.LitePerkCompanions.IsSummonDamage(Entity));
				NativeDamage.ApplyAttributed(target, amount, type, responsible, _deathCause, dpsSource: Entity.Root);
				if (w is TWorld hostAfterDamage)
					hostAfterDamage.InvalidateHostActorRegistration();
			}
		}
		finally {
			_targets.Clear();
		}
	}
}

/// <summary>
/// GameAreaEffectComponent (freeze/charm/berserk/... fields): applies its game effect entities, plus the projectile's
/// damage_game_effect_entities, through tagged hitboxes overlapping its area.
/// </summary>
public sealed class GameAreaEffectBehaviour() : NoitaComponent("GameAreaEffectComponent"), IOrdered
{
	public int Order => 73;
	private readonly Dictionary<NoitaEntity, int> _applied = new();
	private readonly List<(NoitaEntity Target, NoitaComponent Box)> _contacts = new();
	private uint _cachedVersion = uint.MaxValue;
	private int _every = -1;
	private float _radius;
	private string _collideTag = "hittable";
	private string _source;
	private string[] _files = Array.Empty<string>();

	private void EnsureCachedFields()
	{
		if (!HasDirectFieldBagAccess && _cachedVersion == FieldVersion)
			return;
		string configured = S("game_effect_entitities");
		if (_source != configured) {
			_source = configured;
			_files = configured.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		}
		_every = I("frame_length", -1);
		_radius = F("radius");
		_collideTag = S("collide_with_tag", "hittable");
		if (!HasDirectFieldBagAccess)
			_cachedVersion = FieldVersion;
	}

	public override void Update()
	{
		if (World is not SpellWorld w)
			return;
		EnsureCachedFields();
		if (_collideTag.Length == 0) return;
		ProjectileBehaviour pb = Entity.First<ProjectileBehaviour>() ?? Entity.Root.First<ProjectileBehaviour>();
		if (_files.Length == 0 && pb == null) return;
		if (w is TWorld formal)
			formal.EnsureLivingHostActorsRegistered();
		bool friendly = pb?.B("friendly_fire") ?? false;
		bool healingShot = pb?.OF("damage_by_type", "healing") < 0;
		bool projectileBatchReady = pb?.HitBatchReady == true;
		int every = _every;
		int now = (int)w.Frame;
		Vector2 centre = new(Entity.X, Entity.Y);
		Vector2 extent = new(_radius);
		Vector2 min = centre - extent, max = centre + extent;
		if (w is OwnerSpellWorld local) {
			foreach (var actor in local.Actors) {
				if (actor.ProjectilePartsReady && !actor.PendingCollisionStatus) continue;
				bool spared = Area.SpareOwner(actor, Entity, friendly) && !healingShot;
				bool hostCandidate = !spared && !actor.NativeNpc;
				bool unknownParts = !actor.ProjectilePartsReady && actor.Collider.HasParts;
				bool unsettled = actor.PendingCollisionStatus;
				if (!hostCandidate && !unknownParts && !unsettled) continue;
				OwnerSpellWorld.RequireActorAreaGeometry(actor, min, max, hostCandidate || unsettled);
			}
		}
		_contacts.Clear();
		// The native pass snapshots the tagged hitboxes overlapping the closed area rectangle.
		if (_collideTag == "player_unit") {
			foreach (NoitaEntity target in w.WithTag(_collideTag))
				CollectOverlap(target);
		}
		else {
			bool isTWorld = w is TWorld;
			foreach (NoitaEntity target in w.RawWithTag(_collideTag)) {
				if (isTWorld && target is PlayerProxy p && (!p.Player.active || p.Player.dead || p.Player.ghost)) continue;
				if (isTWorld && target is NpcProxy n && (!n.Npc.active || n.Npc.life <= 0)) continue;
				CollectOverlap(target);
			}
		}
		void CollectOverlap(NoitaEntity target) {
			if (!target.HasHitbox || target == Entity || target == pb?.Entity || target.Dying || w.IsMarkedForRemoval(target)) return;
			if (target is CastSampleNode && target.Root is CastActor { ProjectilePartsReady: false }) return;
			Vector2 position = new(target.X, target.Y);
			foreach (var box in target.Components) {
				if (!box.Enabled || box.TypeName != "HitboxComponent") continue;
				box.GetLocalHitboxBounds(out var offset, out float minX, out float minY, out float maxX, out float maxY);
				Vector2 scaledOffset = new(offset.X * target.ScaleX, offset.Y * target.ScaleY);
				Vector2 low = position + new Vector2(minX, minY) + scaledOffset;
				Vector2 high = position + new Vector2(maxX, maxY) + scaledOffset;
				if (low.X <= max.X && low.Y <= max.Y && high.X >= min.X && high.Y >= min.Y) {
					if (target is CastSampleNode && target.Root is CastActor { PendingCollisionStatus: true } unsettledPart)
						throw OwnerSpellWorld.MissingCollider(unsettledPart);
					_contacts.Add((target, box));
					break;
				}
			}
		}
		if (_contacts.Count == 0)
			return;
		try {
			// The native pass sends one batch. The native pass checks the projectile's interval before visiting any recipient.
			for (int i = 0; i < _contacts.Count; i++) {
				var (m, box) = _contacts[i];
				if (Area.SpareOwner(m, Entity, friendly) && !healingShot)
					continue;
				if (_applied.TryGetValue(m, out int at) && (every == -1 || now - at <= every))
					continue;
				// The native pass feeds the area candidates into projectile pass's real hit dispatch. This includes signed
				// healing and HitEffect children, not only damage_game_effect_entities.
				bool retired = projectileBatchReady && pb.AreaHit(m, box);
				_applied[m] = now;
				foreach (string f in _files)
					GameEffects.ApplyFile(m, f, Entity);
				if (retired) break;
			}
		}
		finally {
			_contacts.Clear();
		}
	}
}

/// <summary>
/// TeleportProjectileComponent: when the bolt dies, the shooter appears where it was, backed off from walls. The shooter's
/// origin goes there as Noita moves its entity: Noita's player has its origin 2.1 px above the bottom of its collision box
/// (player_base.xml), so the feet land just under the spot and the body stands above it, and a bolt skimming the floor
/// sets the player down on it. Where the body would overlap the ground or a ceiling it is pushed out up or down by up to
/// a tile and a half, nearest first, as a character's collision would; failing that the spot backs off further the way
/// the bolt came.
/// </summary>
public sealed class TeleportProjectileBehaviour() : NoitaComponent("TeleportProjectileComponent"), IOrdered
{
	/// <summary>Extra-info marker carried on server-to-client teleport packets when reset_shooter_y_vel applies.</summary>
	internal const int ResetYVelocityMark = ('N' << 24) | ('W' << 16) | ('T' << 8) | 'Y';

	public int Order => 74;

	/// <summary>
	/// Brakes vertical velocity on teleport while avoiding Terraria's next-frame <c>velocity.Y == 0f</c> false-ground
	/// flight refill when landing in mid-air.
	/// </summary>
	internal static void ApplyYVelocityReset(Player p)
	{
		float dir = p.gravDir < 0f ? -1f : 1f;
		var flags = (Collision.up, Collision.down);
		bool grounded;
		try {
			grounded = Collision.TileCollision(p.position, new Vector2(0f, dir), p.width, p.height,
				fallThrough: p.controlDown, fall2: p.controlDown, gravDir: (int)dir).Y == 0f;
		}
		finally {
			(Collision.up, Collision.down) = flags;
		}
		if (!grounded && dir > 0f && Cells.LooseFootingContacts.World is { } w) {
			const int c = Core.WorldScale.WorldPixelsPerNoitaPixel;
			int x0 = (int)Math.Floor(p.position.X / c), x1 = (int)Math.Floor((p.position.X + p.width - 1) / c);
			int top = (int)Math.Floor(p.position.Y / c), bottom = (int)Math.Floor((p.position.Y + p.height - 1) / c);
			bool privateView = Main.netMode == NetmodeID.MultiplayerClient && p.whoAmI == Main.myPlayer &&
				Multiplayer.TerrainPrediction.PlayerMatterAt != null;
			grounded = Core.Cells.LooseFooting.Lift(w, x0, x1, top, bottom,
				privateView ? Multiplayer.TerrainPrediction.PlayerCellWorld : null) >= 0;
		}
		p.velocity.Y = TeleportDestinationRules.ResetYVelocity(grounded, dir);
	}

	public override void OnEntityDeath()
	{
		if (World.IsPrivateCast || !Core.Multiplayer.Authority.Write())
			return;
		if (Entity.First<ProjectileBehaviour>() is not { Shooter: PlayerProxy { Player: { } p } } projectile)
			return;
		if (!p.active || p.dead || p.ghost || PlayerCessation.IsAbsent(p) || PlayerPolymorph.ShapeOf(p) >= 0)
			return;
		Vector2 target = NoitaScale.ToWorld(Entity);
		Vector2 currentVelocity = Entity.First<VelocityBehaviour>()?.Velocity ?? Vector2.Zero;
		Vector2 lastVelocity = projectile.LastVelocity;
		float wallNoita = F("min_distance_from_wall", TeleportDestinationRules.DefaultWallDistanceNoita);
		System.Numerics.Vector2? destination = TeleportDestinationRules.TryFindDestination(
			new(target.X, target.Y),
			new(currentVelocity.X, currentVelocity.Y),
			new(lastVelocity.X, lastVelocity.Y),
			wallNoita,
			p.width,
			p.height,
			Main.maxTilesX,
			Main.maxTilesY,
			(x, y) => Collision.SolidCollision(new Vector2(x, y), p.width, p.height));
		if (destination is not { } resolved)
			return;
		Vector2 pos = new(resolved.X, resolved.Y);
		bool resetY = B("reset_shooter_y_vel", true);
		int extraInfo = resetY ? ResetYVelocityMark : 0;
		if (Main.netMode == NetmodeID.Server)
			RemoteClient.CheckSection(p.whoAmI, pos);
		p.Teleport(pos, TeleportationStyleID.RodOfDiscord, extraInfo);
		if (resetY)
			ApplyYVelocityReset(p);
		p.fallStart = (int)(p.position.Y / Core.WorldScale.TileWorldPixels);
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.TeleportEntity, -1, -1, null, 0, p.whoAmI, pos.X, pos.Y,
				TeleportationStyleID.RodOfDiscord, 0, extraInfo);
	}
}
