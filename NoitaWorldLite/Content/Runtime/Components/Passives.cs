using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using MoonSharp.Interpreter;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Passive spells (ACTION_TYPE_PASSIVE: energy shield, torch, tiny ghost...) work while their wand is held. Noita enables
/// the card entity's components tagged enabled_in_hand (and not not_enabled_in_wand); we load the card's custom_xml_file
/// with only those components and attach it to the player. Electric cards (lightning, electric charge...) come too: their
/// ElectricChargeComponent samples liquid at the held card's authored transform, with its charge_indicator sparks.
/// Emitters authored for shoot_pos use the wand's actual tip.
/// The grip-relative emitters, including both torches, follow their authored wand transform.
/// </summary>
public sealed class PassivePlayer : ModPlayer
{
	private static readonly HashSet<string> Skip = new() { "AbilityComponent", "ItemComponent", "HotspotComponent", "ItemActionComponent" };
	private const string TinyGhostCard = "data/entities/misc/custom_cards/tiny_ghost.xml";

	internal static bool IsTorchAperture(string card, string image) => (card, image) is
		("data/entities/misc/custom_cards/torch.xml", "data/particles/torch_fog_of_war_hole.xml") or
		("data/entities/misc/custom_cards/torch_electric.xml", "data/particles/torch_electric_fog_of_war_hole.xml");
	private readonly List<(NoitaEntity Entity, bool GripProjectile)> _active = new();
	private readonly List<ActionInfo> _scratchPassives = new();
	private ulong _passiveSignature = ulong.MaxValue;
	private int _passiveCount = -1;
	private Guid _wandId;
	private NoitaEntity _wandAnchor;
	private NoitaEntity _wandTipAnchor;

	public static IEnumerable<ActionInfo> PassivesIn(WandState wand) =>
		wand.Stats.AlwaysCasts.Concat(wand.Slots.Where(s => s != null).Select(s => s.ActionId)).Select(id => NoitaRuntime.Catalog[id])
			.Where(a => a != null && !string.IsNullOrEmpty(a.CustomXmlFile) && MountFor(a) != HandMount.None);

	private static bool TryGetPassive(string id, out ActionInfo action)
	{
		action = string.IsNullOrEmpty(id) ? null : NoitaRuntime.Catalog?[id];
		return action != null && !string.IsNullOrEmpty(action.CustomXmlFile) && MountFor(action) != HandMount.None;
	}

	private static ulong ComputePassiveSignature(WandState wand, out int count, List<ActionInfo> destination = null)
	{
		count = 0;
		destination?.Clear();
		if (wand == null)
			return 0UL;
		ulong hash = NoitaHashing.Fnv64OffsetBasis;
		var always = wand.Stats.AlwaysCasts;
		for (int i = 0; i < always.Count; i++) {
			if (!TryGetPassive(always[i], out var action))
				continue;
			count++;
			hash = NoitaHashing.Fnv1a64Step(hash, (ulong)StringComparer.Ordinal.GetHashCode(action.Id));
			destination?.Add(action);
		}
		var slots = wand.Slots;
		for (int i = 0; i < slots.Length; i++) {
			if (slots[i] is not { } slot || !TryGetPassive(slot.ActionId, out var action))
				continue;
			count++;
			hash = NoitaHashing.Fnv1a64Step(hash, (ulong)StringComparer.Ordinal.GetHashCode(action.Id));
			destination?.Add(action);
		}
		return hash;
	}

	private bool AllActiveAlive()
	{
		for (int i = 0; i < _active.Count; i++)
			if (!_active[i].Entity.Alive)
				return false;
		return true;
	}

	private enum HandMount { None, Player, WandGrip, WandTip }

	private static readonly Dictionary<(string File, ActionType Type), HandMount> HandMounts = new();

	private static HandMount MountFor(ActionInfo action)
	{
		if (action.CustomXmlFile == TinyGhostCard)
			return HandMount.WandGrip;
		HandMount mount = ReadHandMount(action.CustomXmlFile, action.Type);
		return mount == HandMount.None && action.Type == ActionType.Passive ? HandMount.Player : mount;
	}

	private static HandMount ReadHandMount(string file, ActionType type)
	{
		var key = (file, type);
		lock (HandMounts) {
			if (HandMounts.TryGetValue(key, out var known))
				return known;
			EntityDef def = NoitaRuntime.Factory?.Xml.Load(file);
			if (def == null)
				return HandMount.None;

			bool electrical = false;
			bool wandEmitter = false;
			bool tipEmitter = false;
			bool projectileSparks = false;
			bool shootPosition = false;
			bool handLight = false;
			bool handCosmeticEmitter = false;
			int handTransforms = 0;
			foreach (ComponentDef component in def.Components) {
				string[] tags = component.Attr("_tags", "").Split(',', StringSplitOptions.TrimEntries);
				if (!tags.Contains("enabled_in_hand") || tags.Contains("not_enabled_in_wand"))
					continue;
				electrical |= component.Type == "ElectricChargeComponent";
				handLight |= component.Type == "LightComponent";
				if (component.Type == "InheritTransformComponent") {
					handTransforms++;
					shootPosition |= component.Attr("parent_hotspot_tag") == "shoot_pos";
				}
				if (component.Type == "ParticleEmitterComponent") {
					string material = component.Attr("emitted_material_name");
					if (NoitaComponent.ToBool(component.Attr("create_real_particles"))) {
						wandEmitter |= material is "acid_gas" or "poison_gas" or "spark" or "steam";
						tipEmitter |= material == "smoke";
					}
					else if (NoitaComponent.ToBool(component.Attr("emit_cosmetic_particles")) &&
						!NoitaComponent.ToBool(component.Attr("emit_real_particles"))) {
						handCosmeticEmitter = true;
						wandEmitter |= material is "plasma_fading_pink" or "spark_white" or "spark_blue" or "gold" or "blood";
						tipEmitter |= type == ActionType.Modifier && (material is "spark_red" or "spark_green" or "plasma_fading");
						projectileSparks |= type == ActionType.Projectile && (material is "spark" or "spark_green" or "spark_purple_bright");
					}
				}
			}
			HandMount mount = HandMount.None;
			// Cards with nested grip and tip transforms need separate anchors for their emitters.
			bool emitAtTip = shootPosition && (tipEmitter || projectileSparks && handTransforms == 1);
			// A projectile card can author a held light and cosmetic emitter on the same grip transform.
			bool gripEffect = type == ActionType.Projectile && handTransforms == 1 && !shootPosition &&
				handLight && handCosmeticEmitter;
			if (wandEmitter || emitAtTip || gripEffect)
				mount = shootPosition ? HandMount.WandTip : HandMount.WandGrip;
			else if (electrical) mount = HandMount.Player;
			return HandMounts[key] = mount;
		}
	}

	public override void PostUpdate()
	{
		TWorld w = TWorld.Instance;
		if (w == null || !Core.Multiplayer.Authority.IsOwner)
			return;
		var wand = Player.dead ? null : Player.HeldItem?.ModItem as NoitaWand;
		ulong sig = ComputePassiveSignature(wand?.State, out int count);
		Guid wandId = count == 0 ? Guid.Empty : wand.NetworkId;
		if (sig == _passiveSignature && count == _passiveCount && wandId == _wandId && AllActiveAlive()) {
			if (_wandAnchor is { Alive: true }) PlaceWandAnchor(_wandAnchor);
			if (_wandTipAnchor is { Alive: true }) PlaceWandAnchor(_wandTipAnchor, wand);
			return;
		}
		ComputePassiveSignature(wand?.State, out _, _scratchPassives);
		_passiveSignature = sig;
		_passiveCount = count;
		_wandId = wandId;
		Clear();
		PlayerProxy owner = w.PlayerEntity(Player);
		for (int i = 0; i < _scratchPassives.Count; i++) {
			ActionInfo a = _scratchPassives[i];
			NoitaEntity parent = owner;
			var mount = MountFor(a);
			if (mount == HandMount.WandGrip) {
				// These cards use the wand transform as their parent. The ghost also targets from the root.
				_wandAnchor ??= CreateWandAnchor(w, owner);
				PlaceWandAnchor(_wandAnchor);
				parent = _wandAnchor;
			}
			else if (mount == HandMount.WandTip) {
				_wandTipAnchor ??= CreateWandAnchor(w, owner);
				PlaceWandAnchor(_wandTipAnchor, wand);
				parent = _wandTipAnchor;
			}
			NoitaEntity e = Load(w, a.CustomXmlFile, parent);
			if (e != null)
				_active.Add((e, a.Type == ActionType.Projectile && mount == HandMount.WandGrip));
		}
	}

	private static NoitaEntity CreateWandAnchor(TWorld world, PlayerProxy owner)
	{
		var anchor = world.Register(new NoitaEntity());
		owner.AddChild(anchor);
		return anchor;
	}

	private void PlaceWandAnchor(NoitaEntity anchor, NoitaWand tipWand = null)
	{
		float angle = HeldWandLayer.AimAngle(Player);
		Vector2 position = HeldWandLayer.GripWorld(Player, angle);
		if (tipWand != null)
			position = WandLook.For(tipWand).TipWorld(position, angle, MathF.Cos(angle) < 0f ? -1 : 1);
		position = NoitaScale.FromWorld(position);
		anchor.X = position.X;
		anchor.Y = position.Y;
		anchor.Rotation = angle;
	}

	public static NoitaEntity Load(TWorld w, string file, NoitaEntity owner)
	{
		NoitaEntity e = w.Factory.Create(w, file, owner.X, owner.Y);
		if (e == null)
			return null;
		// a charge's indicator stays, off until the card holds a charge (ElectricChargeBehaviour switches it)
		bool tinyGhost = file == TinyGhostCard;
		foreach (NoitaComponent c in e.Components.ToArray())
			if (!c.Tags.Contains("enabled_in_hand") && !c.Tags.Contains("charge_indicator") ||
				c.Tags.Contains("not_enabled_in_wand") || Skip.Contains(c.TypeName) ||
				c.TypeName == "SpriteComponent" && !(c.B("fog_of_war_hole") && IsTorchAperture(file, c.S("image_file")) ||
					tinyGhost && c.S("image_file") == "data/projectiles_gfx/tiny_ghost.xml"))
				w.RemoveComponent(c);
		foreach (NoitaComponent c in e.Components)
			c.Enabled = !c.Tags.Contains("charge_indicator");
		owner.AddChild(e);
		w.Activate(e);
		if (e.Alive)
			RunEquipScripts(e, enabled: true);
		return e;
	}

	private static void RunEquipScripts(NoitaEntity effect, bool enabled)
	{
		foreach (var script in effect.Components.OfType<LuaScriptComponent>().ToArray())
			if (script.Enabled && script.S("script_enabled_changed") is { Length: > 0 } file)
				effect.World.Scripts?.Call(script, file, "enabled_changed", DynValue.NewNumber(effect.Id), DynValue.NewBoolean(enabled));
	}

	private void Clear()
	{
		if (TWorld.Instance is { } world) {
			foreach (var (e, gripProjectile) in _active) {
				if (!e.Alive || e.World != world) continue;
				RunEquipScripts(e, enabled: false);
				// The installed card disables its grip light when the wand is put away.
				if (gripProjectile && e.Alive) {
					foreach (var light in e.Components.OfType<LightBehaviour>().ToArray())
						world.RemoveComponent(light);
				}
				world.Kill(e);
			}
			if (_wandAnchor is { Alive: true } anchor && anchor.World == world)
				world.Kill(anchor);
			if (_wandTipAnchor is { Alive: true } tip && tip.World == world)
				world.Kill(tip);
		}
		_active.Clear();
		_wandAnchor = null;
		_wandTipAnchor = null;
	}

	public override void OnRespawn() { _passiveSignature = ulong.MaxValue; _passiveCount = -1; }

	public override void PlayerDisconnect() => Clear();
}

/// <summary>
/// EnergyShieldComponent: intercepts projectiles while charged. The perk, ordinary drone and Kolmi's weak shield reflect native shots
/// crossing into the ring. Other shield paths use host damage and sector rules.
/// </summary>
public sealed class EnergyShieldBehaviour() : NoitaComponent("EnergyShieldComponent"), IOrdered
{
	public int Order => 80;
	private static readonly HashSet<EnergyShieldBehaviour> ActiveShields = new();
	private static readonly List<EnergyShieldBehaviour> PruneScratch = new();
	private Vector2? _previousReflectionCentre;

	public override void OnAdded()
	{
		base.OnAdded();
		if (Enabled) {
			lock (ActiveShields) ActiveShields.Add(this);
		}
	}

	protected override void OnEnabledChanged(bool enabled)
	{
		lock (ActiveShields) {
			if (enabled) ActiveShields.Add(this);
			else ActiveShields.Remove(this);
		}
	}

	public override void OnEntityDeath()
	{
		lock (ActiveShields) ActiveShields.Remove(this);
	}

	public override void OnUnloaded()
	{
		lock (ActiveShields) ActiveShields.Remove(this);
	}

	internal static bool HasActiveShield(EntityWorld world)
	{
		if (world == null) return false;
		lock (ActiveShields) {
			if (ActiveShields.Count == 0) return false;
			bool found = false;
			PruneScratch.Clear();
			foreach (var shield in ActiveShields) {
				if (shield.Entity is not { Alive: true } || !shield.Enabled) {
					PruneScratch.Add(shield);
					continue;
				}
				if (shield.World == world)
					found = true;
			}
			for (int i = 0; i < PruneScratch.Count; i++)
				ActiveShields.Remove(PruneScratch[i]);
			PruneScratch.Clear();
			return found;
		}
	}

	private bool IsOrdinaryDroneShield => Entity.HasTag("energy_shield") &&
		Entity.Parent is PhysicsCreatureProxy { FilePath: "data/entities/animals/drone_physics.xml" };
	private bool IsDetachedProjectileShield => Entity is not NpcProxy && Entity.Parent == null &&
		Entity.First<ProjectileBehaviour>(includeDisabled: true) != null;
	private bool IsOrdinaryKolmiShield => Entity.Parent is PhysicsCreatureProxy {
		Alive: true, Dying: false, Retired: false, Npc: { active: true, life: > 0 }
	} boss && InstalledShieldRules.IsKolmiWeak(Entity.FilePath, boss.FilePath);

	public override void Update()
	{
		if (World is not TWorld w)
			return;
		if (Entity.HasTag("lite_perk_shield")) {
			UpdatePerkShield(w);
			return;
		}
		float max = F("max_energy", 1), energy = F("energy");
		float previousEnergy = energy;
		energy = Math.Min(max, energy + F("recharge_speed", 1) * NoitaScale.Dt);
		bool droneShield = IsOrdinaryDroneShield;
		bool spellShield = IsDetachedProjectileShield;
		bool kolmiWeak = IsOrdinaryKolmiShield;
		// The native ring density samples the charge after recharge, before either kind of block spends it.
		if (droneShield)
			UpdateRingDensity(energy >= F("energy_required_to_shield", .2f));
		bool nativeKolmiShield = Entity.HasTag("energy_shield") &&
			Entity.Parent is NpcProxy { Host: global::NoitaWorld.Content.Creatures.PhysicsCreature { IsKolmi: true } } &&
			NativeAudioSystem.CanPublish;
		// The EnergyShield system has its own recharge edge, separate from the boss phase's authored Lua transition.
		if ((nativeKolmiShield || droneShield && NativeAudioSystem.CanPublish) && previousEnergy < F("energy_required_to_shield", 0.2f) &&
			energy >= F("energy_required_to_shield", 0.2f))
			w.PlayEntitySound(Entity, "activate");
		if (droneShield || spellShield || kolmiWeak) {
			Set("energy", kolmiWeak ? Math.Max(0f, energy) : energy);
			if (spellShield)
				w.DeferSpellShieldReflection(this);
			else
				w.DeferInstalledShieldReflection(this);
			return;
		}
		Vector2 c = NoitaScale.ToWorld(Entity);
		float r = F("radius", 16) * NoitaScale.Px;
		float sector = F("sector_degrees", 360);
		Vector2 facing = Facing();
		bool guardsEnemy = Entity.Root is NpcProxy { Npc.friendly: false };
		double units = Entity.Root.Host is global::NoitaWorld.Content.Creatures.PhysicsCreature creature ? creature.Health.Units : Balance.NoitaDamageUnit;
		if (Authority.Write()) {
			foreach (Projectile p in Main.ActiveProjectiles) {
				if (!TerrariaProjectileFilter.CanDeflectOrEat(p) ||
					!TerrariaProjectileRules.ShouldDeflect(p.friendly, p.hostile, guardsEnemy) ||
					!Explosion.Overlaps(p.Hitbox, c, r))
					continue;
				if (sector < 360 && facing != Vector2.Zero) {
					Vector2 d = p.Center - c;
					if (d != Vector2.Zero && MathHelper.ToDegrees(MathF.Acos(Math.Clamp(Vector2.Dot(Vector2.Normalize(d), facing), -1, 1))) > sector / 2)
						continue;
				}
				if (energy < F("energy_required_to_shield", 0.2f))
					break;
				if (!TerrariaProjectileBridge.TryKill(p))
					continue;
				energy -= (float)(p.damage / units) * F("damage_multiplier", 1.5f);
				PresentInterception();
				for (int i = 0; i < 40; i++) {
					float a = Main.rand.NextFloat(MathHelper.TwoPi);
					w.Particles.Emit(c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r, new Vector2(MathF.Cos(a), MathF.Sin(a)) * 0.6f,
						new Color(255, 120, 255), Main.rand.Next(12, 30), 0, glow: true);
				}
			}
		}
		var slots = w.ProjectileSlots;
		for (int i = 0; i < slots.Count; i++) {
			if (slots[i] is not ProjectileBehaviour projectile || projectile.Entity is not { Alive: true } shot ||
				shot.Root == Entity.Root || (projectile.Shooter is PlayerProxy) != guardsEnemy ||
				Vector2.DistanceSquared(NoitaScale.ToWorld(shot), c) > r * r)
				continue;
			Vector2 direction = NoitaScale.ToWorld(shot) - c;
			if (sector < 360 && facing != Vector2.Zero && direction != Vector2.Zero &&
				MathHelper.ToDegrees(MathF.Acos(Math.Clamp(Vector2.Dot(Vector2.Normalize(direction), facing), -1, 1))) > sector / 2) continue;
			if (energy < F("energy_required_to_shield", 0.2f)) break;
			energy -= projectile.TotalDamage() * F("damage_multiplier", 1.5f);
			w.Unload(shot);
			PresentInterception();
		}
		Set("energy", energy);
		UpdateInstalledRing(energy);

		void PresentInterception()
		{
			if (nativeKolmiShield)
				w.PlayEntitySound(Entity, energy >= F("energy_required_to_shield", 0.2f) ? "block" : "deactivate");
		}
	}

	private void UpdatePerkShield(TWorld world)
	{
		var (centre, previous) = AdvanceReflectionCentre();
		float threshold = F("energy_required_to_shield", .2f);
		float oldEnergy = F("energy");
		float energy = Math.Clamp(oldEnergy + F("recharge_speed", .22f) * NoitaScale.Dt, 0f, F("max_energy", 1));
		bool charged = energy >= threshold;
		if (charged && oldEnergy < threshold) world.PlayEntitySound(Entity, "activate");
		UpdateRingDensity(charged);
		if (charged) energy = ReflectNativeShots(world, centre, previous, F("radius", 10), energy, threshold, perkShield: true);
		Set("energy", energy);
	}

	internal void ReflectInstalledProjectiles()
	{
		bool kolmiWeak = IsOrdinaryKolmiShield;
		bool droneShield = IsOrdinaryDroneShield;
		if ((!kolmiWeak && !droneShield) || World is not TWorld world) return;
		ReflectChargedProjectiles(world, kolmiWeak: kolmiWeak, updateInstalledRing: !droneShield);
	}

	internal void ReflectSpellProjectiles()
	{
		if (!IsDetachedProjectileShield || World is not TWorld world)
			return;
		// Only the server and the single-player world resolve these contacts.
		using var presentation = new CastEvents.Scope(null);
		ReflectChargedProjectiles(world, kolmiWeak: false, updateInstalledRing: true);
	}

	private void ReflectChargedProjectiles(TWorld world, bool kolmiWeak, bool updateInstalledRing)
	{
		var (centre, previous) = AdvanceReflectionCentre();
		float energy = F("energy"), threshold = F("energy_required_to_shield", .2f);
		if (energy >= threshold) {
			energy = ReflectNativeShots(world, centre, previous, F("radius", 16), energy, threshold, perkShield: false, kolmiWeak: kolmiWeak);
			Set("energy", energy);
		}
		if (updateInstalledRing)
			UpdateInstalledRing(energy);
	}

	private void UpdateRingDensity(bool charged)
	{
		foreach (var emitter in Entity.ComponentsOf("ParticleEmitterComponent", tag: "shield_ring")) {
			emitter.Set("count_min", charged ? 90 : 5);
			emitter.Set("count_max", charged ? 100 : 8);
		}
	}

	private (Vector2 Centre, Vector2 Previous) AdvanceReflectionCentre()
	{
		Vector2 centre = new(Entity.X, Entity.Y);
		Vector2 previous = _previousReflectionCentre ?? centre;
		_previousReflectionCentre = centre;
		return (centre, previous);
	}

	private void UpdateInstalledRing(float energy)
	{
		foreach (NoitaComponent emitter in Entity.Components)
			if (emitter.TypeName == "ParticleEmitterComponent" && emitter.Tags.Contains("shield_ring"))
				emitter.Enabled = energy >= F("energy_required_to_shield", .2f);
	}

	private float ReflectNativeShots(TWorld world, Vector2 centre, Vector2 previous, float radius, float energy, float threshold, bool perkShield,
		bool kolmiWeak = false)
	{
		if (!Authority.Write())
			return energy;
		// The native pass samples the moving ring after projectile motion and charges the authored damage field.
		float squared = radius * radius;
		// Detached spell shields start the native ancestor check with the default herd.
		bool spellShield = IsDetachedProjectileShield;
		int herd = spellShield ? -1 : world.HerdRelations?.IdOf(CreatureAllegiance.Herd(Entity.Root)) ?? -1;
		bool guardsEnemy = (kolmiWeak || !spellShield) && Entity.Root is NpcProxy { Npc.friendly: false };
		int shieldTeam = guardsEnemy ? TerrariaProjectileRules.TeamEnemy : TerrariaProjectileRules.TeamPlayer;
		double units = Entity.Root.Host is global::NoitaWorld.Content.Creatures.PhysicsCreature creature ? creature.Health.Units : Balance.NoitaDamageUnit;
		float sector = kolmiWeak ? F("sector_degrees", 360) : 360;
		Vector2 facing = sector < 360 ? Facing() : Vector2.Zero;
		Vector2 worldCentre = NoitaScale.ToWorld(centre.X, centre.Y);
		float worldRadius = radius * NoitaScale.Px;
		foreach (var shot in world.Live.ToArray()) {
			if (!shot.Alive)
				continue;
			if (shot.First<ProjectileBehaviour>() is { } projectile && shot.First<VelocityBehaviour>() is { } velocity) {
				if (projectile.I("mShooterHerdId", -1) == herd || projectile.OF("damage_by_type", "healing") < 0 ||
					kolmiWeak && (shot.Root == Entity.Root || (projectile.Shooter is PlayerProxy) != guardsEnemy))
					continue;
				Vector2 at = new(shot.X, shot.Y), offset = at - centre;
				Vector2 prior = at - velocity.Velocity * NoitaScale.Dt - previous;
				if (!InstalledShieldRules.CrossesIntoRing(squared, offset.LengthSquared(), prior.LengthSquared(), offset == Vector2.Zero))
					continue;
				Vector2 radial = Vector2.Normalize(offset);
				if (facing != Vector2.Zero && MathHelper.ToDegrees(MathF.Acos(Math.Clamp(Vector2.Dot(radial, facing), -1, 1))) > sector / 2)
					continue;
				velocity.Velocity = Vector2.Reflect(velocity.Velocity, Rotate(radial, Main.rand.NextFloat(-.04f, .04f)));
				shot.X = centre.X + radial.X * radius;
				shot.Y = centre.Y + radial.Y * radius;
				foreach (var emitter in Entity.ComponentsOf("ParticleEmitterComponent", includeDisabled: true, tag: "shield_hit").OfType<ParticleEmitterBehaviour>())
					emitter.EmitCosmeticBurst();
				if (perkShield) EmitPerkSparks(world, at, velocity.Velocity);
				else OwnerCastReconciliation.HandOverReflectedShot(shot);
				energy = InstalledShieldRules.ConsumeAuthoredDamage(energy, F("damage_multiplier", 1.5f), projectile.F("damage"));
				PlayShieldImpactSound(world, energy, threshold, perkShield, spellShield);
				if (energy < threshold) break;
			}
			else if (shot is ProjectileProxy hostProxy) {
				Projectile p = hostProxy.Projectile;
				if (!TerrariaProjectileState.CanReflect(p, shieldTeam) ||
					!TerrariaProjectileRules.ShouldDeflect(p.friendly, p.hostile, guardsEnemy) ||
					hostProxy.First("ProjectileComponent")?.I("mShooterHerdId", -1) == herd ||
					kolmiWeak && shot.Root == Entity.Root)
					continue;
				Vector2 at = new(shot.X, shot.Y), offset = at - centre;
				Vector2 prior = at - (p.velocity / NoitaScale.Px) - previous;
				bool crosses = InstalledShieldRules.CrossesIntoRing(squared, offset.LengthSquared(), prior.LengthSquared(), offset == Vector2.Zero);
				bool overlaps = Explosion.Overlaps(p.Hitbox, worldCentre, worldRadius);
				if (!crosses && !overlaps)
					continue;
				Vector2 radial = offset != Vector2.Zero
					? Vector2.Normalize(offset)
					: (p.velocity != Vector2.Zero ? Vector2.Normalize(-p.velocity) : Vector2.UnitX);
				if (facing != Vector2.Zero && MathHelper.ToDegrees(MathF.Acos(Math.Clamp(Vector2.Dot(radial, facing), -1, 1))) > sector / 2)
					continue;
				int rawDamage = p.damage;
				float jitter = Main.rand.NextFloat(-.04f, .04f);
				Vector2 exitNoita = centre + radial * radius;
				Vector2 exitWorld = NoitaScale.ToWorld(exitNoita.X, exitNoita.Y);
				if (!TerrariaProjectileBridge.TryReflect(p, (Entity.Root as PlayerProxy)?.Player, worldCentre, jitter, shieldTeam, exitWorld))
					continue;
				hostProxy.SyncFromHost(world);
				foreach (var emitter in Entity.ComponentsOf("ParticleEmitterComponent", includeDisabled: true, tag: "shield_hit").OfType<ParticleEmitterBehaviour>())
					emitter.EmitCosmeticBurst();
				if (perkShield)
					EmitPerkSparks(world, at, NoitaScale.FromWorld(p.velocity) * NoitaScale.TicksPerSecondF);
				energy = InstalledShieldRules.ConsumeAuthoredDamage(energy, F("damage_multiplier", 1.5f), (float)(rawDamage / units));
				PlayShieldImpactSound(world, energy, threshold, perkShield, spellShield);
				if (energy < threshold) break;
			}
		}
		return energy;
	}

	private void PlayShieldImpactSound(TWorld world, float energy, float threshold, bool perkShield, bool spellShield)
	{
		if (!perkShield && !NativeAudioSystem.CanPublish)
			return;
		string cue = energy < threshold ? "deactivate" : "block";
		if (spellShield)
			PlayInstalledImpact(cue);
		else
			world.PlayEntitySound(Entity, cue);
	}

	private void PlayInstalledImpact(string cue)
	{
		if (NoitaRuntime.AudioEvents is not { } events)
			return;
		foreach (var (component, bank, path) in EntityWorld.EntitySoundLayers(Entity, cue))
			if (NativeSoundShot.NormalizeEvent(path) is { } eventPath && events.TryGetVoice(eventPath, out _, out _))
				NativeAudioSystem.TryPlayComponent(component, bank, path);
	}

	private static void EmitPerkSparks(TWorld world, Vector2 at, Vector2 velocity)
	{
		var (color, glow, _) = Particles.GridMaterialLook("spark");
		for (int i = Main.rand.Next(4, 11); i > 0; i--) {
			Vector2 scatter = Rotate(velocity, Main.rand.NextFloat(-.2f, .2f)) * Main.rand.NextFloat(.1f, .2f);
			world.Particles.Emit(at * NoitaScale.Px, NoitaScale.VelToWorld(scatter), color, Main.rand.NextFloat(12, 120),
				12f * NoitaScale.Px * NoitaScale.Dt * NoitaScale.Dt, glow: glow, noitaAlpha: true, drawLong: true,
				cellType: Particles.MaterialCellType("spark"));
		}
	}

	private static Vector2 Rotate(Vector2 value, float angle)
	{
		var (sin, cos) = MathF.SinCos(angle);
		return new(value.X * cos - value.Y * sin, value.X * sin + value.Y * cos);
	}

	private Vector2 Facing()
	{
		if (Entity.Root is PlayerProxy pp) {
			Vector2 d = PlayerAim.Of(pp.Player) - pp.Player.Center;
			return d == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(d);
		}
		return new Vector2(MathF.Cos(Entity.Rotation), MathF.Sin(Entity.Rotation));
	}
}
