using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Noita game effects applied to hit entities. Native damage statuses and character rules have their own handlers;
/// other implemented effects use host buffs, and unsupported ones are diagnosed once.
/// </summary>
public static class GameEffects
{
	public static readonly Dictionary<string, int> Unmapped = new();

	private static bool Absent(NoitaEntity target) => target is CastActor actor ?
		actor.Combat.Has(CastCombatProfile.Traits.Absent|CastCombatProfile.Traits.Dead) : PlayerCessation.IsAbsent(target);
	private static bool ResistsElectrocution(NoitaEntity target,string effect) => effect == "ELECTROCUTION" && (target is CastActor a ?
		a.PlayerActor && a.Combat.Wards("electricity") : target is PlayerProxy p && p.Player.GetModPlayer<LitePerkPlayer>().PreventsStatus(effect));

	public static int BuffFor(string effect) => effect switch {
		"ON_FIRE" or "BURN" => BuffID.OnFire3,
		"FROZEN" => BuffID.Frozen,
		"INTERNAL_ICE" or "SLOW" => BuffID.Slow,
		"ELECTROCUTION" => BuffID.Electrified,
		"POISON" or "INTERNAL_POISON" => BuffID.Poisoned,
		"RADIOACTIVE" or "INTERNAL_RADIOACTIVE" => BuffID.Venom,
		"WET" => BuffID.Wet,
		"OILED" => BuffID.Oiled,
		"CONFUSION" or "DRUNK" => BuffID.Confused,
		"CHARM" => BuffID.Lovestruck,
		"SLIMY" => BuffID.Slimed,
		"CURSE" or "CURSED" => BuffID.CursedInferno,
		"BLINDNESS" => BuffID.Darkness,
		"MANA_REGENERATION" => BuffID.ManaRegeneration,
		"INVISIBILITY" => BuffID.Invisibility,
		"TELEPATHY" => BuffID.Hunter,
		_ => -1,
	};

	private static readonly HashSet<string> Noted = new();

	private static void Note(string kind, string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(kind + ":" + key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"GameEffects [{kind}] {key}: {what}.");
	}

	/// <summary>Loads a game-effect entity file and applies each GameEffectComponent it contains to the target.</summary>
	public static void ApplyFile(NoitaEntity target, string file, NoitaEntity source)
	{
		if (target?.World is not SpellWorld host || !host.IsPrivateCast && !Core.Multiplayer.Authority.Write() || Absent(target)) return;
		EntityDef def = NoitaRuntime.Factory?.Xml.Load(file);
		if (def == null) return;
		using var fileScope = new Multiplayer.CastActorSamples.EffectScope(target,def.File);
		if (def.File == DirectStatusProjection.EnemyTeleportFile && target is PlayerProxy owner && owner.World is TWorld world) {
			ApplyEnemyTeleport(world, owner, def);
			return;
		}
		if (host is OwnerSpellWorld privateWorld) {
			if (!OwnerSpellWorld.ReadyForEffect(target,"effect states for "+def.File)) return;
			if (def.File == DirectStatusProjection.EnemyTeleportFile && target is CastActor {PlayerActor:true}) {
				privateWorld.ExpectHostEffect(target,def.File);
				return;
			}
		}
		else if (Necromancy.ApplyFile(target, def, source)) return;
		foreach (ComponentDef c in def.Components) {
			if (c.Type == "HitEffectComponent") {
				HitEffects.Apply(NoitaRuntime.Factory.CreateComponent(c, dataOnly: true), target, source);
				continue;
			}
			if (c.Type != "GameEffectComponent")
				continue;
			string effect = c.Attr("effect", "");
			int frames = (int)NoitaComponent.ToFloat(c.Attr("frames", "300"), 300);
			if (frames == 0 || ResistsElectrocution(target, effect)) continue; // The native pass removes an exhausted holder before dispatch.
			if (effect == "FROZEN") {
				ApplyFrozen(host, target, def.File, c, frames, source);
				continue;
			}
			if (effect == "LEVITATION" && def.File == "data/entities/misc/effect_levitation.xml" &&
				target is (NpcProxy or CastActor { PlayerActor: false, HostSlot: >= 0 })) {
				// The field attaches the status and its emitter independently of its movement capture.
				if (target.Alive && !target.Dying && !HasAttachedEffect(target, effect))
					host.Spawn(def.File, target.X, target.Y, holder => {
						target.AddChild(holder);
						holder.First<GameEffectBehaviour>()?.Set("mCasterHerdId", CasterHerdOf(source));
					});
				continue;
			}
			StatusPostEffects.Apply(target, def.File, frames < 0 ? 600 : frames);
			bool disable = c.Attr("disable_movement", "0") is "1" or "true";
			if (disable) ControlSuppression.Apply(target, frames);
			if (effect == "ON_FIRE") {
				if (!NativeStatuses.HostFireImmune(target) &&
					(target is not PlayerProxy firePlayer || !firePlayer.Player.GetModPlayer<LitePerkPlayer>().PreventsStatus(effect)) &&
					(target is not CastActor fireActor || !fireActor.Combat.Wards("fire")) && NativeStatuses.CanWatchFire(target)) {
					// The native pass retains the requested effect entity, including its particles and loop.
					var holder = StatusDamageRules.FireHolder(target) ?? StatusDamageRules.LoadFire(target, file);
					holder?.Set("frames", frames);
					NativeStatuses.WatchFire(target, frames, source);
				}
				continue;
			}
			if (NativeStatuses.Apply(target, effect, frames, source)) continue;
			// The native pass checks healing resistance only when granting a new regeneration effect. Direct
			// LOAD_CHILD_ENTITY (healing bolts) never goes through this loader.
			if (effect == "REGENERATION" && !Core.Physics.CreatureAllegiance.Effects(target).Any(c => c.S("effect") == effect && !CreatureMaterialStain(c)) &&
				!CanGrantRegeneration(target)) continue;
			// Native control lifetime was applied before buff fallback normalization.
			Apply(target, effect, frames <= 0 && effect is not ("CHARM" or "BERSERK" or "REGENERATION" or BloodGovernor.Effect) ? 600 : frames,
				c.Attr("polymorph_target", ""), RuleOf(c), casterHerd: CasterHerdOf(source), disableMovement: false, refreshExisting: false,
				effectDefinition: def);
			if (effect == "ELECTROCUTION" && host is TWorld formal && target is NpcProxy or PlayerProxy)
				ElectrocutionAudio.Attach(formal, target, def);
		}
	}

	private static void ApplyFrozen(SpellWorld world, NoitaEntity target, string file, ComponentDef definition, int frames, NoitaEntity source)
	{
		if (!target.Alive || target.Dying || HasAttachedEffect(target, "FROZEN")) return;
		// The native pass consumes the ice-multiplier draw even when a protection replaces the requested effect.
		bool allowed = Electric.DamageModelOf(target) is not { } damage || world.RollEngineUnit() < damage.OF("damage_multipliers", "ice", 1);
		bool speedUp = HasFreezeProtection(target, "PROTECTION_FREEZE");
		if (speedUp) {
			if (HasAttachedEffect(target, "FROZEN_SPEED_UP")) return;
			file = "data/entities/misc/effect_frozen_speed_up.xml";
		}
		else if (!allowed || HasFreezeProtection(target, "STUN_PROTECTION_FREEZE")) return;
		var holder = world.Spawn(file, target.X, target.Y, entity => {
			target.AddChild(entity);
			entity.First<GameEffectBehaviour>()?.Set("mCasterHerdId", CasterHerdOf(source));
		});
		if (holder is not { Alive: true } || speedUp) return;
		if (definition.Attr("disable_movement", "0") is "1" or "true") ControlSuppression.Apply(target, frames);
		Apply(target, "FROZEN", frames < 0 ? 600 : frames, componentOwned: true, disableMovement: false);
	}

	private static bool HasFreezeProtection(NoitaEntity target, string effect) => target switch {
		PlayerProxy player => player.Player.GetModPlayer<NoitaEffectsPlayer>().Has(effect),
		NpcProxy npc => npc.Npc.GetGlobalNPC<NoitaEffectsNPC>().Has(npc, effect),
		CastActor actor => actor.Combat.HostEffect(effect) || Electric.HasEffect(actor, effect),
		_ => Electric.HasEffect(target, effect),
	};

	internal static bool HasAttachedEffect(NoitaEntity target, string name)
	{
		// The native pass queries just the recipient and direct children. Repeated contacts retain the first holder's clock.
		bool HasEffect(NoitaEntity entity) => entity.Alive && entity.ComponentsOf("GameEffectComponent").Any(c => c.S("effect") == name);
		return HasEffect(target) || target.Children.Exists(HasEffect);
	}

	internal static string CasterHerdOf(NoitaEntity source) =>
		source?.First("ProjectileComponent")?.Get("mShooterHerdId") is { } stored ? Convert.ToString(stored, System.Globalization.CultureInfo.InvariantCulture) :
		source == null ? "0" : Core.Physics.CreatureAllegiance.Herd(source.First<ProjectileBehaviour>()?.Shooter?.Root ?? source.Root);

	private static void ApplyEnemyTeleport(TWorld world, PlayerProxy owner, EntityDef definition)
	{
		if (!owner.Player.active || owner.Player.dead || owner.Player.ghost) return;
		var component = definition.Components.FirstOrDefault(c => c.Type == "GameEffectComponent" && c.Attr("effect", "") == "TELEPORTATION");
		if (component == null) return;
		int frames = (int)NoitaComponent.ToFloat(component.Attr("frames", "320"), 320);
		if (frames == 0) return;
		var existing = Core.Physics.CreatureAllegiance.Effects(owner).FirstOrDefault(c => c.S("effect") == "TELEPORTATION");
		if (existing != null) existing.Set("frames", frames);
		else world.SpawnRestored(definition.File, owner.X, owner.Y, owner.AddChild);
	}

	internal static bool CanGrantRegeneration(NoitaEntity target) =>
		target.First("DamageModelComponent") is not { } model ||
		RecoveryAndBerserk.AcceptRegeneration(model.OF("damage_multipliers", "healing", 1), target.World.Random.Next(0, 32767));

	private static bool CreatureMaterialStain(NoitaComponent component) =>
		component is GameEffectBehaviour { SharedMaterial: true } && component.Entity.Root is NpcProxy;

	/// <summary>
	/// A status effect (a material's stain: WET, POISONED, BERSERK…) on the target for <paramref name="frames"/>: the
	/// game effects of the effect entity Noita's status list gives it (POISONED is effect_poison.xml's POISON, ALCOHOLIC
	/// effect_drunk.xml's DRUNK, HP_REGENERATION effect_regeneration.xml's REGENERATION). One without an effect entity
	/// (ON_FIRE) is the game effect of its own name.
	/// </summary>
	public static void ApplyStatus(NoitaEntity target, string status, int frames, float amount = 0)
	{
		if (target is NpcProxy && status == "RADIOACTIVE" && EnemyPerkEffects.MaterialStatusAmount(target, status, 1) == 0) return;
		StatusInfo s = status is "TRIP" or "INGESTION_DRUNK"
			? NoitaRuntime.Statuses?.AtAmount(status, amount)
			: NoitaRuntime.Statuses?[status];
		if (s == null)
			Note("status", status, "is not in Noita's status list; applied as the game effect of that name");
		if (s == null || s.EffectEntity.Length == 0) {
			Apply(target, status, frames, materialStatus: true);
			return;
		}
		StatusPostEffects.Apply(target, s.EffectEntity, frames);
		foreach (var (effect, polymorph, teleport, disable) in EffectsOf(s.EffectEntity))
			Apply(target, effect, frames, polymorph, teleport, disableMovement: disable, materialStatus: true);
	}

	/// <summary>A GameEffectComponent definition's teleportation fields.</summary>
	private static EffectTeleport.Rule RuleOf(ComponentDef c) =>
		EffectTeleport.Rule.From((name, fallback) => NoitaComponent.ToFloat(c.Attr(name, ""), fallback));

	private static readonly Dictionary<string, (string effect, string polymorph, EffectTeleport.Rule teleport, bool disable)[]> EntityEffects = new();

	/// <summary>The GameEffectComponents of an effect entity: each one's effect, polymorph target and teleportation fields.</summary>
	private static (string effect, string polymorph, EffectTeleport.Rule teleport, bool disable)[] EffectsOf(string file)
	{
		lock (EntityEffects) {
			if (EntityEffects.TryGetValue(file, out var known))
				return known;
			var found = new List<(string, string, EffectTeleport.Rule, bool)>();
			if (NoitaRuntime.Factory?.Xml.Load(file) is { } def)
				foreach (ComponentDef c in def.Components)
					if (c.Type == "GameEffectComponent" && c.Attr("effect", "") is { Length: > 0 } effect)
						found.Add((effect, c.Attr("polymorph_target", ""), RuleOf(c), c.Attr("disable_movement", "0") is "1" or "true"));
			return EntityEffects[file] = found.ToArray();
		}
	}

	/// <summary>
	/// Effects the character carries out itself (<see cref="NoitaEffectsPlayer"/>: the protections and WEAKNESS on the
	/// damage it takes, the movement effects on its speed; a Noita creature's own movement takes those too,
	/// <see cref="NoitaEffectsNPC"/>; the teleportations, <see cref="EffectTeleport"/>), or that wait for what they belong to
	/// (BLOODY's critical-hit boost is a ShotEffect, 2.0).
	/// </summary>
	private static bool OwnRule(string effect) =>
		effect is "BLOODY" or "JARATE" or "ALLERGY_RADIOACTIVE" or "PROTECTION_RADIOACTIVITY" or "LEVITATION"
		|| effect != "BLINDNESS" && Array.IndexOf(NoitaEffectsPlayer.Shown, effect) >= 0
		|| Array.IndexOf(EffectTeleport.Effects, effect) >= 0;

	/// <summary>
	/// The effect on the target for <paramref name="frames"/>; <paramref name="teleport"/> is its GameEffectComponent's
	/// teleportation fields (the game's defaults when not given).
	/// </summary>
	public static void Apply(NoitaEntity target, string effect, int frames, string polymorphTarget = null, EffectTeleport.Rule? teleport = null,
		bool componentOwned = false, string casterHerd = null, bool? disableMovement = null, bool refreshExisting = true,
		bool materialStatus = false, EntityDef effectDefinition = null)
	{
		if (target?.World is not SpellWorld domain || !domain.IsPrivateCast && !Core.Multiplayer.Authority.Write() || Absent(target) ||
			ResistsElectrocution(target,effect)) return;
		using var operation = new Multiplayer.CastActorSamples.EffectScope(target,effect);
		if (!componentOwned && (disableMovement ?? EffectControls.DefaultDisables(effect))) ControlSuppression.Apply(target, frames);
		if (NativeStatuses.Apply(target, effect, frames, materialStatus: materialStatus)) return;
		if (domain is OwnerSpellWorld local && target is CastActor actor && effect is not ("CHARM" or "BERSERK" or "REGENERATION") && effect!=BloodGovernor.Effect) {
			local.ApplyStatus(actor, effect, frames, componentOwned);
			return;
		}
		if (effect == BloodGovernor.Effect && (componentOwned || frames == 0)) return;
		if (!componentOwned && effect is ("CHARM" or "BERSERK" or "REGENERATION" or BloodGovernor.Effect) && target?.Alive == true) {
			// The native pass reuses an existing effect without replacing its caster. Newly attached effects get the
			// launch-time projectile herd (the native pass passes projectile herd to GameEffect).
			var existing = effect == BloodGovernor.Effect ? null : Core.Physics.CreatureAllegiance.Effects(target).FirstOrDefault(c =>
				c.S("effect") == effect && c is not GameEffectBehaviour { IngestedMaterial: true } && !CreatureMaterialStain(c));
			if (existing != null) { if (refreshExisting) existing.Set("frames", frames); }
			else {
				var world = target.World;
				var holder = new NoitaEntity { Name = "effect_" + effect, X = target.X, Y = target.Y };
				world.RegisterAuthored(holder);
				CastEvents.BindTree(holder,CastEvents.Next(CastEventSite.LoadEntity));
				target.AddChild(holder);
				var component = new GameEffectBehaviour(); component.Set("effect", effect); component.Set("frames", frames);
				component.Set("mCasterHerdId", casterHerd ?? "0"); world.AddComponent(holder, component); domain.Activate(holder);
			}
			componentOwned = true;
		}
		if (effect == BloodGovernor.Effect) return;
		bool keep = !componentOwned || effect is not ("CHARM" or "BERSERK" or "REGENERATION");
		if (keep && target is PlayerProxy player)
			player.Player.GetModPlayer<NoitaEffectsPlayer>().Apply(effect, frames, teleport);
		else if (keep && target is NpcProxy npc && NoitaEffectsNPC.Kept(effect))
			NoitaEffectsNPC.Holder(npc.Npc, effect).GetGlobalNPC<NoitaEffectsNPC>().Apply(effect, frames, teleport);
		else if (!componentOwned && effect == "INVISIBILITY" && frames != 0 && Main.netMode == NetmodeID.SinglePlayer && target is NpcProxy invisible)
			invisible.Npc.GetGlobalNPC<NoitaEffectsNPC>().Apply(effect, frames);
		if ((effect == "BLINDNESS" && target is PlayerProxy) || OwnRule(effect) || target is NpcProxy && EnemyPerkEffects.Handles(effect))
			return;
		if (Polymorph.IsEffect(effect)) {
			if (target is NpcProxy np)
				Polymorph.Apply(np.Npc, effect, frames, polymorphTarget, effectDefinition);
			else if (target is PlayerProxy pp)
				PlayerPolymorph.Apply(pp.Player, effect, frames, polymorphTarget);
			return;
		}
		int buff = BuffFor(effect);
		if (buff < 0) {
			lock (Unmapped) {
				Unmapped.TryGetValue(effect, out int n);
				Unmapped[effect] = n + 1;
			}
			Note("effect", effect, "has no Terraria counterpart here and is not applied");
			return;
		}
		switch (target) {
			case NpcProxy np when !np.Npc.buffImmune[buff]:
				np.Npc.AddBuff(buff, frames);
				break;
			case PlayerProxy pp:
				// a character's buffs are its client's (it sends them back to the server): the server only tells it
				if (Main.netMode == NetmodeID.Server)
					NetMessage.SendData(MessageID.AddPlayerBuff, pp.Player.whoAmI, -1, null, pp.Player.whoAmI, buff, frames);
				else
					pp.Player.AddBuff(buff, frames);
				break;
		}
	}
}

/// <summary>Present the installed loop for an NPC or player's accepted Terraria Electrified status.</summary>
internal sealed class ElectrocutionAudio() : NoitaComponent("ElectrocutionAudio"), IOrdered
{
	public int Order => 4;

	internal static void Attach(TWorld world, NoitaEntity recipient, EntityDef effect)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !Audio.NativeAudioSystem.CanPublish || !Electrified(recipient)) return;
		var definition = effect.Components.FirstOrDefault(component => component.Type == "AudioLoopComponent" &&
			component.Attr("auto_play", "0") is "1" or "true");
		if (definition == null) return;
		string cue = definition.Attr("event_name", "");
		if (cue.Length == 0 || Plays(recipient) || recipient.Children.Exists(Plays)) return;

		using var presentation = new CastEvents.Scope(null);
		var holder = world.Register(new NoitaEntity { X = recipient.X, Y = recipient.Y });
		recipient.AddChild(holder);
		world.AddComponent(holder, new ElectrocutionAudio());
		world.AddComponent(holder, new InheritTransformBehaviour());
		world.AddComponent(holder, world.Factory.CreateComponent(definition));
		world.Activate(holder);

		bool Plays(NoitaEntity entity) => entity.Alive && entity.ComponentsOf("AudioLoopComponent").OfType<AudioLoopComponent>()
			.Any(loop => loop.Active && loop.S("event_name") == cue);
	}

	public override void Update()
	{
		if (Entity.Parent is not { } parent || !Electrified(parent)) World.Unload(Entity);
	}

	private static bool Electrified(NoitaEntity recipient) => recipient switch {
		NpcProxy { Alive: true, Dying: false, Npc: { active: true, life: > 0 } npc } =>
			!npc.buffImmune[BuffID.Electrified] && npc.FindBuffIndex(BuffID.Electrified) is >= 0 and var slot && npc.buffTime[slot] > 0,
		PlayerProxy { Alive: true, Dying: false, Player: { active: true, dead: false } player } =>
			!player.buffImmune[BuffID.Electrified] && player.FindBuffIndex(BuffID.Electrified) is >= 0 and var slot && player.buffTime[slot] > 0,
		_ => false,
	};
}

/// <summary>HitEffectComponent on projectiles: effects executed on the entity that was hit.</summary>
public static class HitEffects
{
	internal static int ApplyProjectileHit(NoitaEntity projectile, NoitaEntity target)
	{
		int chance = 0;
		var comps = projectile.Components;
		for (int i = 0; i < comps.Count; i++) {
			var effect = comps[i];
			if (effect.Enabled && effect.TypeName == "HitEffectComponent")
				chance += Deliver(effect, target, projectile);
		}
		return chance;
	}

	private static bool MatchesConditions(NoitaComponent hit, NoitaEntity target)
	{
		string stain = hit.S("condition_status");
		// The installed component schema initializes StatusEffectType to 0.
		if (stain is not ("" or "0" or "NONE")) {
			bool covered = target is CastActor actor ? actor.Combat?.MeetsStainCondition(stain) == true
				: Cells.Stains.Value(target, stain) >= SpriteStains.On;
			if (!covered) return false;
		}
		string effect = hit.S("condition_effect");
		// The native pass uses raw stain coverage and searches the recipient's attached effect entities.
		return effect is "" or "NONE" ||
			Core.Physics.CreatureAllegiance.Effects(target).Any(c => c.Entity != target && c.S("effect") == effect);
	}

	public static void Apply(NoitaComponent effect, NoitaEntity target, NoitaEntity projectile)
		=> Deliver(effect, target, projectile);

	private static int Deliver(NoitaComponent he, NoitaEntity target, NoitaEntity projectile)
	{
		if ((projectile?.World ?? target?.World) is not SpellWorld w || !w.IsPrivateCast && !Core.Multiplayer.Authority.Write())
			return 0;
		string condition = he.S("condition_status"), requiredEffect = he.S("condition_effect");
		if (w is OwnerSpellWorld local) {
			if (condition is not ("" or "0" or "NONE") && !OwnerSpellWorld.ReadyForEffect(target, "hit effect stain coverage")) return 0;
			if (requiredEffect is not ("" or "NONE")) local.RequireActorState(target, "hit effect attachments");
		}
		if (!MatchesConditions(he, target)) return 0;
		string effect = he.S("effect_hit");
		string value = he.S("value_string");
		using var action = new Multiplayer.CastActorSamples.EffectScope(target,effect);
		switch (effect) {
			case "CRITICAL_HIT_BOOST":
				return he.I("value");
			case "LOAD_ENTITY":
				if (value.Length > 0) {
					if (w.IsPrivateCast && !OwnerSpellWorld.ReadyForEffect(target, "hit effect recipient")) break;
					NoitaEntity networkActor = !w.IsPrivateCast && Main.netMode == NetmodeID.Server ? target.Root : null;
					float oldX = networkActor?.X ?? 0f, oldY = networkActor?.Y ?? 0f;
					// The native pass loads these components onto the recipient before writing the shooter field.
					w.LoadInto(value, target);
					var source = w.Factory.CreateComponent("VariableStorageComponent", new Dictionary<string, string> {
						["name"] = "projectile_who_shot",
					});
					source.Set("value_int", projectile?.First("ProjectileComponent", includeDisabled: true)?.I("mWhoShot") ?? 0);
					w.AddComponent(target, source);
					if (networkActor is { Alive: true } && (networkActor.X != oldX || networkActor.Y != oldY))
						TeleportBehaviour.PublishActorPosition(networkActor);
				}
				break;
			case "LOAD_CHILD":
			case "LOAD_UNIQUE_CHILD":
			case "LOAD_CHILD_ENTITY":
			case "LOAD_UNIQUE_CHILD_ENTITY":
			case "LOAD_CHILD_ENTITY_LIMIT_TO_X":
				if (value.Length > 0) {
					if (effect is "LOAD_UNIQUE_CHILD" or "LOAD_UNIQUE_CHILD_ENTITY" or "LOAD_CHILD_ENTITY_LIMIT_TO_X" &&
						w.IsPrivateCast && !OwnerSpellWorld.ReadyForEffect(target,"attachment list for "+effect)) break;
					if (effect is "LOAD_UNIQUE_CHILD" or "LOAD_UNIQUE_CHILD_ENTITY" && target.Children.Exists(e => e.Alive && e.FilePath == value)) break;
					if (effect == "LOAD_CHILD_ENTITY_LIMIT_TO_X" && target.Children.Count(e => e.Alive && e.FilePath == value) >= he.I("value")) break;
					NoitaEntity child = w.Factory.Create(w, value, target.X, target.Y);
					if (child != null) {
						CastEvents.BindTree(child,CastEvents.Next(CastEventSite.LoadEntity));
						Damage.InheritDpsOwner(child, projectile);
						target.AddChild(child);
						// The native pass copies the firing handle, including a carrier or zero, to the attachment.
						int sourceId = projectile?.First("ProjectileComponent", includeDisabled: true)?.I("mWhoShot") ?? projectile?.Id ?? 0;
						w.AddComponent(child, w.Factory.CreateComponent("VariableStorageComponent", new Dictionary<string, string> {
							["name"] = "projectile_who_shot", ["value_int"] = sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
						}));
						w.Activate(child);
					}
				}
				break;
			case "LOAD_GAME_EFFECT":
				if (value.Length > 0)
					GameEffects.ApplyFile(target, value, projectile);
				break;
			case "LOAD_UNIQUE_GAME_EFFECT":
				if (value.Length > 0)
					LoadUniqueEffect(w, target, value, projectile);
				break;
			case "SWAPPER":
				if (w.Get(projectile?.First("ProjectileComponent", includeDisabled: true)?.I("mWhoShot") ?? 0) is { Alive: true, Dying: false } caster &&
					target is { Alive: true, Dying: false } &&
					(!w.IsPrivateCast || OwnerSpellWorld.ReadyForEffect(target, "swap recipient")))
					TeleportBehaviour.SwapPositions(w, caster, target);
				break;
			default:
				if (!w.IsPrivateCast || OwnerSpellWorld.ReadyForEffect(target,"effect "+effect)) GameEffects.Apply(target, effect, 300);
				break;
		}
		return 0;
	}

	private static void LoadUniqueEffect(SpellWorld world, NoitaEntity target, string path, NoitaEntity projectile)
	{
		if (target?.Alive != true || target.Dying || PlayerCessation.IsAbsent(target) ||
			world.IsPrivateCast && !OwnerSpellWorld.ReadyForEffect(target, "unique hit effect holder") ||
			world.Factory.Xml.Load(path)?.Components.FirstOrDefault(c => c.Type == "GameEffectComponent") is not { } definition)
			return;
		string name = definition.Attr("effect", "");
		if (name == "FROZEN") {
			GameEffects.ApplyFile(target, path, projectile);
			return;
		}
		if (GameEffects.HasAttachedEffect(target, name))
			return;
		string herd = GameEffects.CasterHerdOf(projectile);
		void Attach(NoitaEntity holder) {
			target.AddChild(holder);
			foreach (var effect in holder.ComponentsOf("GameEffectComponent"))
				effect.Set("mCasterHerdId", herd);
		}
		if (world is TWorld formal) formal.SpawnRestored(path, target.X, target.Y, Attach);
		else world.Spawn(path, target.X, target.Y, Attach);
	}
}

/// <summary>
/// GameEffectComponent: while alive, runs its native rule or supported host effect on the root entity;
/// counts down "frames" (-1 = until removed) then removes its holder entity.
/// </summary>
public sealed class GameEffectBehaviour() : NoitaComponent("GameEffectComponent"), IOrdered
{
	public int Order => 85;
	internal int InvisibilityCooldown { private get; set; }
	internal bool IngestedThermal { private get; set; }
	internal bool IngestedMaterial { get; set; }
	internal bool SharedMaterial { get; set; }
	internal bool OwnsTeleportClock => SharedMaterial || Entity.FilePath == DirectStatusProjection.EnemyTeleportFile;
	private EffectTeleport _teleport;
	private long _firstFrozenUpdate;
	public override void OnAdded()
	{
		EnemyPerkEffects.EffectAdded(this);
		if (S("effect") is "FROZEN" or "FROZEN_SPEED_UP") _firstFrozenUpdate = World.Frame + 1;
	}

	public override void Update()
	{
		int frames = I("frames", -1);
		NoitaEntity root = Entity.Root;
		string effect = S("effect");
		bool frozen = effect is "FROZEN" or "FROZEN_SPEED_UP";
		if (frozen && World.Frame < _firstFrozenUpdate) return;
		if (root is PlayerProxy { Player: { } actor } && (!actor.active || actor.dead || actor.ghost) &&
			DirectStatusProjection.KindOf(Entity.FilePath) != default) {
			World.Kill(Entity);
			return;
		}
		// Native herd LensValues remain published through the zero-count holder's removal frame.
		if (effect == "CHARM" && World is SpellWorld charmWorld)
			charmWorld.LastCharmFrame = charmWorld.Frame;
		Core.Physics.CreatureAllegiance.ApplyFrame(this);
		if (frames == 0) {
			if (frozen && root.Alive && !root.Dying) Entity.First<AudioBehaviour>()?.PlayGameEffectEnd();
			if (Entity != root) World.Kill(Entity); else World.RemoveComponent(this);
			EffectControls.Prepare(root);
			return;
		}
		EnemyPerkEffects.TickEffect(this);
		if (frozen && World is SpellWorld worldWithIce) {
			// The native pass also draws on the final colour restoration update.
			worldWithIce.RollEngine15();
			TintFrozenSprites(root, frames == 1);
		}
		// The native pass clears the remaining fire time before DamageModel publishes the end of the burn.
		if (effect is "WET" or "BLOODY" or "SLIMY" or "JARATE" or "POISON" or "RADIOACTIVE" &&
			Electric.DamageModelOf(root) is { Enabled: true } burning && burning.I("mFireFramesLeft") != 0)
			burning.Set("mFireFramesLeft", 0);
		if (effect == BloodGovernor.Effect) {
			if (World is TWorld world) world.PublishMoreBlood(root);
			if (frames > 0) Set("frames", frames - 1);
			return;
		}
		if (effect == "NO_HEAL") {
			NativeDamage.LimitHealing(this, root);
			if (frames > 0) Set("frames", frames - 1);
			return;
		}
		if (IngestedThermal) {
			if (effect == "INTERNAL_FIRE" && root is PlayerProxy player)
				IngestionThermal.ApplyHeat(this, player, Math.Max(0, frames - 1));
			if (frames > 0) Set("frames", frames - 1);
			return;
		}
		if (Entity.First("DrugEffectModifierComponent") != null)
			StatusPostEffects.Apply(root, Entity.FilePath, frames == 1 ? 1 : 2);
		if (B("disable_movement")) {
			// Publish this update before decrementing the holder, including its final active frame.
			ControlSuppression.Apply(root, 1);
			EffectControls.Prepare(root);
		}
		// Every holder runs independently (healing bolts attach up to six 170-frame holders).
		if (effect == "REGENERATION") {
			NativeDamage.Regenerate(root);
			// The native pass phases each tick by the recipient handle and current engine frame.
			if (World is TWorld world && Main.netMode != NetmodeID.MultiplayerClient &&
				Entity.Parent is { Alive: true, Dying: false } recipient && NativeAudioSystem.CanPublish &&
				unchecked((uint)(world.Frame + recipient.Id)) % 15 == 0) {
				const string cue = "game_effect/regeneration/tick";
				world.AccountVoiceStart(cue, recipient);
				using var presentation = new CastEvents.Scope(null);
				NativeAudioSystem.TryPlay("data/audio/Desktop/misc.bank", cue, recipient.X, recipient.Y, null);
			}
		}
		// a teleportation goes with its component (it ends on the frame after the component is gone)
		int keep = Array.IndexOf(EffectTeleport.Effects, effect) >= 0 ? 2 : IngestedMaterial ? 1 : frames > 0 ? Math.Min(frames, 60) : 30;
		if (OwnsTeleportClock && root is PlayerProxy playerProxy) {
			// The live holder supplies player status and network state. Teleports also keep a private clock.
			var player = playerProxy.Player;
			if (effect is ("TELEPORTATION" or "UNSTABLE_TELEPORTATION") && !player.dead && !player.ghost && !PlayerCessation.IsAbsent(player)) {
				_teleport ??= new EffectTeleport(EffectTeleport.Rule.From(F));
				if (_teleport.Due(EffectTeleports.Rand15) && player.GetModPlayer<NoitaEffectsPlayer>().Teleport(effect, _teleport.Rules))
					EffectTeleports.Record(_teleport);
			}
		}
		else if (EffectFumes.Handles(effect)) {
			if (effect == "RAINBOW_FARTS" && root is PlayerProxy rainbowOwner)
				rainbowOwner.RefreshJetpackRainbow(World.Frame);
			int age = I("mCounter") + 1;
			Set("mCounter", age);
			if (Entity.First("ParticleEmitterComponent", tag: "fart") is { } emitter) {
				bool previous = emitter.B("is_emitting");
				bool emitting = EffectFumes.Emitting(age, World.Frame, previous);
				if (emitting != previous) emitter.Set("is_emitting", emitting);
			}
		}
		else if (effect == "KNOCKBACK" && World is TWorld && Main.netMode != NetmodeID.MultiplayerClient) {
			// The native pass enables the holder's tagged sprite and script after five updates.
			int age = I("mCounter") + 1;
			Set("mCounter", age);
			if (age > 5) {
				foreach (var component in Entity.Components) {
					if (component.Enabled || !component.Tags.Contains("fx")) continue;
					component.Enabled = true;
					if (component is LuaScriptComponent { LifecycleAdded: false } script && !script.B("execute_on_added") &&
						script.I("execute_every_n_frame", 1) is > 0 and var interval) {
						// Game effects precede Lua. Keep the first due time relative to the holder.
						script.EnsureAdded();
						script.Set("mNextExecutionTime", unchecked((int)(World.Frame + Math.Max(0, interval - age))));
					}
				}
			}
		}
		else if (effect == "ON_FIRE") {
			if (root != Entity) NativeStatuses.WatchFire(root);
		}
		else if (effect is "POISON" or "RADIOACTIVE") NativeStatuses.Apply(root, effect, 1);
		else if (root is NpcProxy or PlayerProxy or CastActor { HostSlot: >= 0 } && effect is not ("KNOCKBACK" or "KNOCKBACK_IMMUNITY" or "FROZEN_SPEED_UP") && !(IngestedMaterial && effect == "MANA_REGENERATION"))
			GameEffects.Apply(root, effect, Polymorph.IsEffect(effect) ? frames : keep, S("polymorph_target"), EffectTeleport.Rule.From(F), componentOwned: true);
		if (effect == "INVISIBILITY" && Main.netMode != NetmodeID.MultiplayerClient && root is NpcProxy npc) {
			// The native holder decrements before choosing its sprite program. A message after this update takes effect next frame.
			if (InvisibilityCooldown > 0)
				InvisibilityCooldown--;
			if (InvisibilityCooldown == 0)
				npc.Npc.GetGlobalNPC<NoitaEffectsNPC>().PublishInvisibleHolder();
		}
		if (frames > 0) {
			Set("frames", frames - 1);
		}
	}

	private static void TintFrozenSprites(NoitaEntity entity, bool ending)
	{
		if (!entity.Alive) return;
		foreach (var component in entity.Components)
			if (component is SpriteBehaviour sprite) sprite.UpdateFrozenTint(ending);
		foreach (var child in entity.Children) TintFrozenSprites(child, ending);
	}
}
