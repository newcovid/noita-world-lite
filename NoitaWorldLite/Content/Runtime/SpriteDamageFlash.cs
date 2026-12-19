using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.Multiplayer;
using ReLogic.Content;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native sprite programs 6 and 7, for accepted hits to Lite's own sprites.</summary>
internal static class SpriteDamageFlash
{
	private sealed class Flash
	{
		public long Frame;
		public Color Color;
		public HostWeapon? Weapon;
	}
	private readonly record struct HostWeapon(object Source, uint Tick, double Health);

	private static readonly ConditionalWeakTable<NoitaEntity, Flash> Hits = new();

	internal static void BeginHostWeapon(NpcProxy target, object source)
	{
		if (Main.netMode != NetmodeID.SinglePlayer || !TryHostHealth(target, out double health))
			return;
		bool weapon = source switch {
			Item { IsAir: false, ModItem: null, damage: > 0 } => true,
			Projectile { ModProjectile: null, friendly: true, npcProj: false, trap: false } projectile => projectile.owner == Main.myPlayer,
			_ => false
		};
		if (weapon)
			Hits.GetValue(target, static _ => new Flash()).Weapon = new(source, Main.GameUpdateCount, health);
	}

	internal static void EndHostWeapon(NpcProxy target, object source, NPC.HitInfo hit)
	{
		if (Main.netMode != NetmodeID.SinglePlayer || target == null || !Hits.TryGetValue(target, out Flash flash) ||
			flash.Weapon is not { } weapon || !ReferenceEquals(source, weapon.Source))
			return;
		flash.Weapon = null;
		if (weapon.Tick == Main.GameUpdateCount && IsHostWeaponHit(hit))
			RecordHost(target, weapon.Health, hit, source is Item ? "melee" : "projectile");
	}

	internal static int StrikeHostNetwork(On_NPC.orig_StrikeNPC_HitInfo_bool_bool original, NPC npc, NPC.HitInfo hit, bool fromNet, bool noPlayerInteraction)
	{
		// Message 28 applies a client-resolved direct strike on the server. It retains the combat class.
		if (!fromNet || Main.netMode != NetmodeID.Server || !IsHostWeaponHit(hit))
			return original(npc, hit, fromNet, noPlayerInteraction);
		NpcProxy target = HostTarget(npc);
		bool sample = TryHostHealth(target, out double before) &&
			(Damage.Multiplier(target, "projectile") > 0 || Damage.Multiplier(target, "melee") > 0);
		int dealt = original(npc, hit, fromNet, noPlayerInteraction);
		if (sample)
			RecordHost(target, before, hit, IsHostMelee(hit.DamageType) ? "melee" : "projectile");
		return dealt;
	}

	private static bool IsHostMelee(DamageClass type) => type == DamageClass.Melee || type == DamageClass.MeleeNoSpeed;

	private static bool IsHostWeaponHit(NPC.HitInfo hit)
	{
		DamageClass type = hit.DamageType;
		return !hit.InstantKill && hit.Damage > 0 && float.IsFinite(hit.Knockback) &&
			(IsHostMelee(type) || type == DamageClass.Ranged || type == DamageClass.Magic || type == DamageClass.Summon ||
				type == DamageClass.SummonMeleeSpeed || type == DamageClass.MagicSummonHybrid || type == DamageClass.Throwing);
	}

	private static NpcProxy HostTarget(NPC npc) => npc.ModNPC switch {
		NoitaCreature creature => creature.Proxy,
		PhysicsCreature creature => creature.Proxy,
		_ => null
	};

	private static bool TryHostHealth(NpcProxy target, out double health)
	{
		health = 0;
		if (target is not { Alive: true, Npc: { active: true, immortal: false, dontTakeDamage: false, realLife: < 0 } npc } ||
			!ReferenceEquals(HostTarget(npc), target))
			return false;
		if (npc.ModNPC is PhysicsCreature physics) {
			if (physics.Protected || physics.HitboxProtected || physics.Health == null)
				return false;
			health = physics.Health.Hp;
		} else health = npc.life;
		return health > 0;
	}

	private static void RecordHost(NpcProxy target, double before, NPC.HitInfo hit, string damageType)
	{
		if (TryHostHealth(target, out double after) && after < before) {
			Record(target, damageType, null, hit.Crit, fatal: false, hit.Knockback, replica: true);
			if (Main.netMode == NetmodeID.SinglePlayer)
				NativeAudioSystem.ObserveMusicAttack(target, Main.LocalPlayer);
		}
	}

	internal static void Record(NoitaEntity entity, string damageType, NoitaComponent projectile, bool critical, bool fatal, float knockback, bool replica = false)
	{
		NpcProxy remote = replica && Main.netMode == NetmodeID.Server ? entity as NpcProxy : null;
		bool managedMortal = false;
		if (Main.netMode == NetmodeID.Server && entity is not NpcProxy && entity != null) {
			var comps = entity.Components;
			for (int i = 0; i < comps.Count; i++) {
				if (comps[i] is SpriteBehaviour { HasLateColourOwnership: true }) {
					managedMortal = true;
					break;
				}
			}
		}
		if ((Main.netMode != NetmodeID.SinglePlayer && remote == null && !managedMortal) ||
			entity is not { Alive: true } || entity.First<SpriteBehaviour>(includeDisabled: true) == null)
			return;
		uint kinds = Damage.ImpactFor(entity) != null ? AnimalDamageReaction.Kind(damageType) : AnimalDamageReaction.Kinds(damageType, projectile);
		// A surviving melee, projectile or explosion knockback hit goes through the white-only path.
		float force = projectile?.F("knockback_force") ?? knockback;
		bool whiteKnockback = !fatal && (kinds & 7u) != 0 && (kinds & 0x80u) == 0 &&
			MathF.Abs(force) >= (Electric.DamageModelOf(entity)?.F("minimum_knockback_force") ?? 0);
		if (!whiteKnockback && (kinds == AnimalDamageReaction.Fire || (kinds & 0x120u) != 0)) // material or drowning
			return;
		long frame = Main.GameUpdateCount;
		if (frame <= 4)
			return;
		Flash hit = Hits.GetValue(entity, static _ => new Flash());
		if (frame - hit.Frame <= 4)
			return;
		bool red = critical && !whiteKnockback;
		hit.Color = red ? Color.Red : Color.White;
		hit.Frame = frame;
		LateSpriteReplica.QueueHit(entity, (uint)frame, red ? SpriteHitColor.Red : SpriteHitColor.White);
		if (!fatal && remote != null)
			EntityReplica.QueueSpriteFlash(remote, (uint)frame, red ? SpriteHitColor.Red : SpriteHitColor.White);
	}

	internal static bool TryGet(NoitaEntity entity, out Color color)
	{
		color = default;
		if (entity == null || !Hits.TryGetValue(entity, out Flash hit) || hit.Frame == 0)
			return false;
		long elapsed = (long)Main.GameUpdateCount - hit.Frame;
		if (elapsed < 0 || elapsed >= EntitySpriteFlashBatch.Lifetime)
			return false;
		color = hit.Color;
		return true;
	}

	/// <summary>Read an accepted hit at the authority sample tick without advancing its lifetime or grace period.</summary>
	internal static bool TryCaptureHit(NoitaEntity entity, uint capturedTick, out LateSpriteHit sample)
	{
		sample = default;
		if (entity == null || !Hits.TryGetValue(entity, out Flash hit) || hit.Frame == 0 ||
			unchecked(capturedTick - (uint)hit.Frame) >= EntitySpriteFlashBatch.Lifetime)
			return false;
		SpriteHitColor colour = hit.Color == Color.White ? SpriteHitColor.White :
			hit.Color == Color.Red ? SpriteHitColor.Red : SpriteHitColor.None;
		if (colour == SpriteHitColor.None) return false;
		sample = new((uint)hit.Frame, colour);
		return true;
	}

	internal static Asset<Texture2D> PrepareMask(string path) => NoitaRuntime.Texture("sprite-damage:" + path, () => {
		if (NoitaRuntime.Image(path) is not { } image)
			return null;
		var mask = new PngImage(image.Width, image.Height);
		for (int i = 0; i < mask.Rgba.Length; i += 4) {
			mask.Rgba[i] = mask.Rgba[i + 1] = mask.Rgba[i + 2] = 255;
			mask.Rgba[i + 3] = image.Rgba[i + 3];
		}
		return mask;
	});
}

public sealed class HostSpriteDamageSystem : ModSystem
{
	public override bool IsLoadingEnabled(Mod mod) => Main.dedServ;
	public override void Load() => On_NPC.StrikeNPC_HitInfo_bool_bool += SpriteDamageFlash.StrikeHostNetwork;
	public override void Unload() => On_NPC.StrikeNPC_HitInfo_bool_bool -= SpriteDamageFlash.StrikeHostNetwork;
}
