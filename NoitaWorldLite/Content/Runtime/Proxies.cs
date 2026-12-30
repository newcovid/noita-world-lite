using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>A component whose fields are read/written live from a Terraria object.</summary>
public sealed class ProxyComponent : NoitaComponent
{
	private readonly Func<string, object> _get;
	private readonly Action<string, object> _set;

	public ProxyComponent(string type, Func<string, object> get, Action<string, object> set = null) : base(type)
	{
		_get = get;
		_set = set;
	}

	public override object Get(string field) => _get(field) ?? base.Get(field);

	public override void Set(string field, object value)
	{
		base.Set(field, value);
		_set?.Invoke(field, value);
		if (TypeName == "DamageModelComponent" && field is ("is_on_fire" or "mIsOnFire" or "mFireDamageBuffered") && ToBool(value))
			NativeStatuses.WatchFire(Entity);
	}
}

/// <summary>A Terraria player seen as a Noita entity (tags player_unit, mortal, ...). Noita hp = Terraria life / 25.</summary>
public sealed class PlayerProxy : NoitaEntity
{
	public Player Player { get; }
	internal bool DeadCleaned;
	private PlayerJetpack _jetpack;
	private NoitaEntity _heldEvilEye;

	internal void RefreshJetpackRainbow(long frame) => _jetpack?.RefreshRainbow(frame);

	internal void UpdateHeldEvilEye(TWorld world)
	{
		bool holding = Player is { active: true, dead: false, ghost: false } &&
			!PlayerCessation.IsAbsent(Player) && PlayerPolymorph.ShapeOf(Player) < 0 &&
			HeldWandLayer.CanPoseHeldItem(Player) &&
			Player.HeldItem is { IsAir: false, ModItem: NoitaThing { IsEvilEye: true } };
		if (!holding) {
			if (_heldEvilEye is { Alive: true }) world.Unload(_heldEvilEye);
			_heldEvilEye = null;
			return;
		}
		float aim = HeldWandLayer.AimAngle(Player);
		Vector2 grip = NoitaScale.FromWorld(HeldWandLayer.GripWorld(Player, aim));
		if (_heldEvilEye is not { Alive: true } || _heldEvilEye.World != world) {
			NoitaEntity eye = world.Factory.Create(world, NoitaThing.EvilEyeFile, grip.X, grip.Y);
			if (eye == null) return;
			ApplyInHandState(eye);
			eye.Tags.Remove("hittable");
			eye.Tags.Remove("item_physics");
			eye.Tags.Remove("item_pickup");
			eye.Rotation = aim;
			if (eye.Children.Count > 0) eye.Children[0].Rotation = aim;
			AddChild(eye);
			world.Activate(eye);
			_heldEvilEye = eye;
			return;
		}
		_heldEvilEye.X = grip.X;
		_heldEvilEye.Y = grip.Y;
		_heldEvilEye.Rotation = aim;

		static void ApplyInHandState(NoitaEntity entity)
		{
			foreach (NoitaComponent c in entity.Components) {
				if (c.Tags.Contains("enabled_in_hand")) c.Enabled = true;
				else if (c.Tags.Contains("enabled_in_world")) c.Enabled = false;
			}
			foreach (NoitaEntity child in entity.Children)
				ApplyInHandState(child);
		}
	}

	internal void UpdateJetpack(TWorld world)
	{
		var movement = Player.GetModPlayer<LitePerkMovement>();
		bool flying = movement.Flying && Player.active && !Player.dead && !Player.ghost &&
			!PlayerCessation.IsAbsent(Player) && PlayerPolymorph.ShapeOf(Player) < 0;
		if (flying) {
			var witch = Player.GetModPlayer<WitchPlayer>();
			flying = !witch.AuthoritativeNativeInvisibility || !witch.AuthoritativeSpriteInvisible;
			if (flying) _jetpack ??= new(this, world.Factory);
		}
		_jetpack?.Update(world, movement, flying);
	}

	public PlayerProxy(Player player)
	{
		Player = player;
		Name = "DEBUG_NAME:player";
		ScaleX = player.direction < 0 ? -1f : 1f;
		foreach (string t in new[] { "player_unit", "mortal", "human", "hittable", "prey", "teleportable" })
			Tags.Add(t);
		// scripts see the character as Noita's player: polymorphable unless the server setting says otherwise
		if (!NoitaWorldConfig.PlayerPolymorph)
			Tags.Add("polymorphable_NOT");
		var damageModel = new ProxyComponent("DamageModelComponent", f => f switch {
			"hp" => NativeDamage.Hp(this),
			"max_hp" => Player.statLifeMax2 / 25f,
			"max_hp_cap" => Player.GetModPlayer<Perks.LitePerkVitality>().GlassCannonCapActive
				? Core.Perks.PerkVitalityRules.GlassCannonNoitaMaxHp : 0f,
			"is_on_fire" when Player.onFire => true,
			"mIsOnFire" when Player.onFire => true,
			_ => null,
		}, (f, v) => {
			// a script's max_hp is the character's max life until it dies or leaves (Noita's hearty, the bosses' spells)
			if (f == "max_hp") {
				int lifeBeforeMax = Player.statLife;
				Player.GetModPlayer<NoitaEffectsPlayer>().SetMaxHp(NoitaComponent.ToFloat(v));
				if (Player.statLife < lifeBeforeMax) {
					NativeDamage.Forget(this);
					if (Main.netMode == Terraria.ID.NetmodeID.Server)
						Multiplayer.NetworkDamage.Correct(Player, Player.statLife);
				}
				return;
			}
			if (f != "hp")
				return;
			int life = Math.Clamp((int)Math.Round(NoitaComponent.ToFloat(v) * 25), 1, Player.statLifeMax2);
			// a script setting hp is a heal or a hurt: journey's god mode or external host immunity takes no hurt, as Player.Hurt does
			if (life < Player.statLife && (Player.creativeGodMode || Multiplayer.NetworkDamage.IsDamageBlockedByHost(Player)))
				return;
			Player.statLife = life;
			NativeDamage.Forget(this);
		});
		// Noita's player multipliers (player_base.xml: explosions 0.35, holy 1.5, the rest 1): scripts scale them (the
		// essence of fire takes projectiles and explosions ×1.3); the player takes each type's damage times its multiplier
		// (Multiplier).
		ResetDamageMultipliers(damageModel);
		Components.Add(damageModel);
		var nativePlayer = NoitaRuntime.Factory?.Xml.Load("data/entities/player_base.xml");
		var nativeDamage = nativePlayer?.Components.FirstOrDefault(c => c.Type == "DamageModelComponent");
		// The installed player inherits the native DamageModel default for the primary blood.
		damageModel.Set("blood_material", nativeDamage?.Attr("blood_material", "blood_fading") ?? "blood_fading");
		if (nativeDamage != null)
			foreach (string field in new[] { "materials_damage", "materials_that_damage", "materials_how_much_damage",
				"materials_damage_proportional_to_maxhp", "material_damage_min_cell_count", "blood_multiplier", "create_ragdoll",
				"ragdoll_filenames_file", "ragdoll_fx_forced", "ragdollify_child_entity_sprites" })
				if (nativeDamage.Attrs.TryGetValue(field, out var value)) damageModel.Set(field, value);
		string bloodHealingSpeed = nativePlayer?.Components.FirstOrDefault(c => c.Type == "IngestionComponent")?.Attrs.GetValueOrDefault("blood_healing_speed");
		Components.Add(new ProxyComponent("IngestionComponent", f => f switch {
			"ingestion_capacity" => LitePerkDiet.Capacity,
			"ingestion_size" => Player.GetModPlayer<LitePerkDiet>().Satiety,
			"blood_healing_speed" => bloodHealingSpeed,
			_ => null,
		}));
		Components.Add(new ProxyComponent("WalletComponent", f => f switch {
			"money" => Core.Lite.GoldEconomy.WholeGold(NativeGoldWallet.Copper(Player)),
			"money_spent" => NativeGoldWallet.Spent(Player),
			_ => null,
		}, (f, v) => {
			if (f == "money") SetCoins(Player, v);
		}));
		var character = new ProxyComponent("CharacterDataComponent", f => f switch {
			"mVelocity" => new Vec2(Player.velocity.X / NoitaScale.Px * 60, Player.velocity.Y / NoitaScale.Px * 60),
			"is_on_ground" => Player.velocity.Y == 0,
			_ => null,
		}, (f, v) => {
			if (f == "mVelocity" && v is Vec2 vel)
				NoitaImpulsePlayer.SetVelocity(Player, NoitaScale.VelToWorld(new Vector2(vel.X, vel.Y)));
		});
		if (nativePlayer?.Components.FirstOrDefault(c => c.Type == "CharacterDataComponent") is { } nativeCharacter)
			foreach (string field in new[] { "collision_aabb_min_x", "collision_aabb_min_y", "collision_aabb_max_x", "collision_aabb_max_y" })
				if (nativeCharacter.Attrs.TryGetValue(field, out string value)) character.Set(field, value);
		Components.Add(character);
		Components.Add(new ProxyComponent("ControlsComponent", field => {
			if (field != "mAimingVector") return null;
			float angle = HeldWandLayer.AimAngle(Player);
			return new Vec2(MathF.Cos(angle), MathF.Sin(angle));
		}));
		Components.Add(new ProxyComponent("HitboxComponent", f => f switch {
			"aabb_min_x" => -Player.width / (2 * NoitaScale.Px),
			"aabb_max_x" => Player.width / (2 * NoitaScale.Px),
			"aabb_min_y" => -Player.height / (2 * NoitaScale.Px),
			"aabb_max_y" => Player.height / (2 * NoitaScale.Px),
			_ => null,
		}));
		Components.Add(new NoitaComponent("GenomeDataComponent") { Fields = { ["herd_id"] = "player", ["food_chain_rank"] = 20, ["is_predator"] = true, ["berserk_dont_attack_friends"] = true } });
		if (nativePlayer?.Components.FirstOrDefault(c =>
			c.Type == "PathFindingGridMarkerComponent") is { } marker)
			Components.Add(NoitaRuntime.Factory.CreateComponent(marker, dataOnly: true));
		// the song being played on the ocarina and the kantele, and how far into it (player_base.xml; the notes' scripts,
		// data/scripts/magic/ocarina.lua and kantele.lua, follow them)
		foreach (string song in new[] { "ocarina_song", "kantele_song" })
			Components.Add(new NoitaComponent("VariableStorageComponent") { Fields = { ["name"] = song, ["value_string"] = "" } });
		foreach (string pos in new[] { "ocarina_song_pos", "kantele_song_pos" })
			Components.Add(new NoitaComponent("VariableStorageComponent") { Fields = { ["name"] = pos, ["value_int"] = "0" } });
		Components.Add(new NoitaComponent("PlatformShooterPlayerComponent") {
			Fields = { ["mCessationDo"] = false, ["mCessationLifetime"] = 20 },
		});
	}

	internal static void ResetDamageMultipliers(NoitaComponent damageModel)
	{
		if (damageModel == null) return;
		foreach (string kind in DamageModelRules.Types)
			damageModel.SetObjectField("damage_multipliers", kind, kind switch { "explosion" => "0.35", "holy" => "1.5", _ => "1" });
	}

	/// <summary>
	/// What the player takes of a Noita damage type (DAMAGE_X or x): its damage_multipliers entry (1 for one it doesn't
	/// name), times what its game effects make of that type (<see cref="NoitaEffectsPlayer.Taken"/>: 0 protected, 10 weak),
	/// applicable perk modifiers, and—only for native Noita hits—the calibrated difficulty susceptibility.
	/// </summary>
	public float Multiplier(string type) => Multiplier(type, native: true);

	internal float Multiplier(string type, bool native, bool applyModelResistance = true)
	{
		string t = NewGamePlusRules.TypeName(type);
		float model = applyModelResistance ? First("DamageModelComponent")?.OF("damage_multipliers", t, 1) ?? 1 : 1;
		return model *
			Player.GetModPlayer<NoitaEffectsPlayer>().Taken(t) * Player.GetModPlayer<LitePerkPlayer>().DamageTaken(t, native) *
			Difficulty.PlayerDamageMultiplier(t, native);
	}

	/// <summary>The multiplier a blow carries: by its projectile's damage types when it has one, else by its type.</summary>
	public float Multiplier(NoitaComponent projectile, string type) => projectile == null ? Multiplier(type) : NewGamePlusRules.ByType(projectile, Multiplier);

	internal float Multiplier(NoitaComponent projectile, string type, Damage.Blow? blow) =>
		Damage.IsMeleeBite(projectile, blow) ? Multiplier(type, native: true, applyModelResistance: false) : Multiplier(projectile, type);

	public override float X { get => Player.Center.X / NoitaScale.Px; set => Player.Center = new Vector2(value * NoitaScale.Px, Player.Center.Y); }
	public override float Y { get => Player.Center.Y / NoitaScale.Px; set => Player.Center = new Vector2(Player.Center.X, value * NoitaScale.Px); }

	internal static long CoinValue(Player p)
	{
		long total = 0;
		for (int i = 0; i < 54; i++) {
			Item it = p.inventory[i];
			if (it.IsACoin)
				total += (long)it.value / 5 * it.stack;
		}
		return total;
	}

	private static void SetCoins(Player p, object value)
	{
		if (!Core.Multiplayer.Authority.Write()) return;
		double native = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
		if (!double.IsFinite(native) || native < 0 || native > long.MaxValue / Balance.CopperPerNoitaGold)
			throw new ArgumentOutOfRangeException(nameof(value), "native wallet gold");
		long have = NativeGoldWallet.Copper(p);
		long delta = Core.Lite.GoldEconomy.WalletDelta(have, checked((long)native));
		if (delta < 0)
			NativeGoldWallet.Debit(p, -delta);
		else if (delta > 0)
			NativeGoldWallet.Credit(p, delta);
	}
}

public enum NpcSpawnOrigin : byte { Unspecified, Natural, BossEncounter, WorldPersistent, ScriptSummon, PlayerOwned }

/// <summary>A Terraria NPC seen as a Noita entity (tags enemy, mortal, hittable, homing_target...).</summary>
public class NpcProxy : NoitaEntity
{
	public NPC Npc { get; }
	private readonly bool _hasAuthoredDefinition;
	private bool _hostTagsInitialized;
	private NpcBossPolicy.HostProxyTagState _lastHostTagState;

	/// <summary>Replaced while its NPC lives on (a transform, a creature taking over): dies without killing the NPC.</summary>
	public bool Retired { get; set; }
	public NpcSpawnOrigin SpawnOrigin { get; set; } = NpcSpawnOrigin.Unspecified;
	public Guid EncounterId { get; set; }
	public int AwayFrames { get; set; }

	public NpcProxy(NPC npc, bool hasAuthoredDefinition = false)
	{
		Npc = npc;
		_hasAuthoredDefinition = hasAuthoredDefinition;
		Name = npc.FullName;
		Tags.Add("mortal");
		Tags.Add("hittable");
		Tags.Add("prey");
		if (!hasAuthoredDefinition) {
			SyncHostTags();
		}
		else {
			Tags.Add("teleportable");
			if (!npc.friendly) {
				Tags.Add("enemy");
				Tags.Add("homing_target");
			}
			if (npc.boss)
				Tags.Add("boss");
			else if (!npc.friendly)
				Tags.Add("destruction_target"); // DESTRUCTION and similar scripts
		}
		Components.Add(new ProxyComponent("DamageModelComponent", f => f switch {
			"hp" => NativeDamage.Hp(this),
			"max_hp" => Npc.lifeMax / 25f,
			_ => null,
		}, (f, v) => {
			if (f == "hp") {
				Npc.life = Math.Clamp((int)Math.Round(NoitaComponent.ToFloat(v) * 25), 1, Npc.lifeMax);
				NativeDamage.Forget(this);
			}
		}));
		Components.Add(new ProxyComponent("HitboxComponent", f => f switch {
			"aabb_min_x" => -Npc.width / (2 * NoitaScale.Px),
			"aabb_max_x" => Npc.width / (2 * NoitaScale.Px),
			"aabb_min_y" => -Npc.height / (2 * NoitaScale.Px),
			"aabb_max_y" => Npc.height / (2 * NoitaScale.Px),
			_ => null,
		}));
		Components.Add(new ProxyComponent("CharacterDataComponent", f => f switch {
			"mVelocity" => new Vec2(Npc.velocity.X / NoitaScale.Px * 60, Npc.velocity.Y / NoitaScale.Px * 60),
			"collision_aabb_min_x" => -Npc.width / (2 * NoitaScale.Px),
			"collision_aabb_max_x" => Npc.width / (2 * NoitaScale.Px),
			"collision_aabb_min_y" => -Npc.height / (2 * NoitaScale.Px),
			"collision_aabb_max_y" => Npc.height / (2 * NoitaScale.Px),
			_ => null,
		}, (f, v) => {
			if (f == "mVelocity" && v is Vec2 vel)
				NoitaImpulsePlayer.ClampNpcVelocity(Npc, NoitaScale.VelToWorld(new Vector2(vel.X, vel.Y)));
		}));
		if (!hasAuthoredDefinition)
			Components.Add(new NoitaComponent("GenomeDataComponent") { Fields = { ["herd_id"] = npc.friendly ? "player" : "monster" } });
	}

	/// <summary>
	/// Allocation-free incremental refresh of Boss, touch-magic, polymorph, destruction, and teleportation immunity tags
	/// for non-authored Terraria/mod host NPCs (catches dynamic <c>npc.boss</c> transitions and <c>realLife</c> links).
	/// </summary>
	internal void SyncHostTags()
	{
		if (_hasAuthoredDefinition)
			return;
		NpcBossPolicy.HostProxyTagState next = HostBossClassifier.ComputeHostProxyTagState(Npc);
		if (_hostTagsInitialized && next == _lastHostTagState)
			return;
		_lastHostTagState = next;
		_hostTagsInitialized = true;
		NpcBossPolicy.ApplyHostProxyTags(next, this);
	}

	public override float X { get => Npc.Center.X / NoitaScale.Px; set => Npc.Center = new Vector2(value * NoitaScale.Px, Npc.Center.Y); }
	public override float Y { get => Npc.Center.Y / NoitaScale.Px; set => Npc.Center = new Vector2(Npc.Center.X, value * NoitaScale.Px); }
}

/// <summary>
/// The Noita entity a <see cref="global::NoitaWorld.Content.Creatures.NoitaCreature"/> NPC carries: an NPC proxy whose origin is the Noita entity's
/// origin (the hitbox hangs off it by the XML's aabb), with the creature's own components merged in.
/// </summary>
public sealed class CreatureProxy(NPC npc, Vector2 originFromCenter) : NpcProxy(npc, hasAuthoredDefinition: true)
{
	/// <summary>Noita px from the NPC centre to the entity origin.</summary>
	public Vector2 OriginFromCenter { get; } = originFromCenter;

	public override float X { get => Npc.Center.X / NoitaScale.Px + OriginFromCenter.X; set => Npc.Center = new Vector2((value - OriginFromCenter.X) * NoitaScale.Px, Npc.Center.Y); }
	public override float Y { get => Npc.Center.Y / NoitaScale.Px + OriginFromCenter.Y; set => Npc.Center = new Vector2(Npc.Center.X, (value - OriginFromCenter.Y) * NoitaScale.Px); }
}

/// <summary>A Terraria projectile's live transform, velocity and ownership for native shield scripts.</summary>
public sealed class ProjectileProxy : NoitaEntity
{
	private int _whoShot;
	private int _shooterHerdId;
	private bool _hasPlayerTag;

	public Projectile Projectile { get; }
	public int Identity { get; private set; }

	public ProjectileProxy(Projectile projectile, NoitaEntity shooter)
	{
		Projectile = projectile;
		Identity = projectile.identity;
		Tags.Add("projectile");
		bool isPlayerShot = projectile.friendly && !projectile.hostile;
		if (isPlayerShot) {
			Tags.Add("player_projectile");
			_hasPlayerTag = true;
			_whoShot = shooter?.Id ?? 0;
			_shooterHerdId = 0;
		}
		else {
			_hasPlayerTag = false;
			_whoShot = 0;
			_shooterHerdId = projectile.hostile ? 1 : -1;
		}
		var data = new ProxyComponent("ProjectileComponent", field => field switch {
			"lifetime" => Projectile.timeLeft / (Projectile.extraUpdates + 1),
			"damage" => Projectile.damage / Balance.NoitaDamageUnit,
			"mWhoShot" => _whoShot,
			"mShooterHerdId" => _shooterHerdId,
			_ => null,
		}, (field, value) => {
			if (field == "lifetime")
				TerrariaProjectileBridge.TrySetLifetime(Projectile, (int)NoitaComponent.ToFloat(value));
			else if (field == "mWhoShot" && World?.Get((int)NoitaComponent.ToFloat(value)) is NpcProxy &&
				TerrariaProjectileBridge.TryFlipToHostile(Projectile))
				SyncFromHost();
		});
		Components.Add(data);
		Components.Add(new ProxyComponent("VelocityComponent", field => field == "mVelocity"
			? new Vec2(Projectile.velocity.X * 60 / NoitaScale.Px, Projectile.velocity.Y * 60 / NoitaScale.Px) : null,
			(field, value) => {
				if (field == "mVelocity" && value is Vec2 v)
					TerrariaProjectileBridge.TrySetFromFieldScript(Projectile, v, World?.Frame ?? 0);
			}));
	}

	internal bool MatchesLiveHost(int slot)
	{
		if (!Alive || !Projectile.active || Projectile.whoAmI != slot ||
			!TerrariaProjectileFilter.IsNativeCombatProjectile(Projectile))
			return false;
		if (Projectile.identity == Identity)
			return true;
		return TerrariaProjectileState.TryGet(Projectile, out var state) &&
			state.LastTransferredFromIdentity == Identity;
	}

	internal void SyncFromHost(TWorld world = null)
	{
		Identity = Projectile.identity;
		bool isPlayerShot = Projectile.friendly && !Projectile.hostile;
		if (isPlayerShot != _hasPlayerTag) {
			if (isPlayerShot) Tags.Add("player_projectile");
			else Tags.Remove("player_projectile");
			_hasPlayerTag = isPlayerShot;
		}
		TWorld tw = world ?? World as TWorld;
		if (isPlayerShot) {
			int ownerSlot = Projectile.owner;
			if (ownerSlot == Main.maxPlayers && TerrariaProjectileState.TryGet(Projectile, out var projState))
				ownerSlot = projState.ReflectedByPlayerSlot;
			if (tw != null && ownerSlot is >= 0 and < Main.maxPlayers && Main.player[ownerSlot].active)
				_whoShot = tw.PlayerEntity(Main.player[ownerSlot]).Id;
			else
				_whoShot = 0;
			_shooterHerdId = tw?.PlayerHerdId ?? 0;
			return;
		}
		_whoShot = 0;
		if (Projectile.hostile) {
			int playerHerd = tw?.PlayerHerdId ?? 0;
			int monsterHerd = tw?.HerdRelations?.IdOf("monster") ?? (playerHerd == 1 ? 2 : 1);
			if (monsterHerd == playerHerd)
				monsterHerd = playerHerd == 1 ? 2 : 1;
			_shooterHerdId = monsterHerd;
		}
		else {
			_shooterHerdId = -1;
		}
	}

	public override float X
	{
		get => Projectile.Center.X / NoitaScale.Px;
		set => TerrariaProjectileBridge.TrySetPosition(Projectile, value, Y);
	}

	public override float Y
	{
		get => Projectile.Center.Y / NoitaScale.Px;
		set => TerrariaProjectileBridge.TrySetPosition(Projectile, X, value);
	}

	public override void SetTransformPosition(float x, float y) =>
		TerrariaProjectileBridge.TrySetPosition(Projectile, x, y);
}
