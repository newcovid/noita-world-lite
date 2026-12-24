using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public sealed partial class MagicConvertMaterialBehaviour
{
	private NoitaEntity _caster;

	internal static void SetCaster(NoitaEntity spell, NoitaEntity caster)
	{
		foreach (NoitaComponent component in spell.Components)
			if (component is MagicConvertMaterialBehaviour converter && converter.B("convert_entities"))
				converter._caster = caster;
	}

	private void ConvertEntities(int radius)
	{
		if (radius <= 0 || !B("convert_entities") || World is not TWorld world || !Authority.Write()) return;
		Vector2 center = new(Entity.X, Entity.Y);
		bool circle = B("is_circle");
		float radiusSquared = (float)radius * radius;
		List<NoitaEntity> recipients = null;
		// The native pass collects a half-open box. The native pass then tests the prior radius and immunity.
		foreach (NoitaEntity target in world.Entities) {
			if (!target.Alive || target.Dying || target.Wreck || world.IsMarkedForRemoval(target) || target.HasTag("touchmagic_immunity")) continue;
			if (target is NpcProxy npcProxy && HostBossClassifier.IsProtectedTouchTarget(npcProxy.Npc)) continue;
			if (target is PlayerProxy { Player.dead: true }) continue;
			Vector2 position = target is PlayerProxy player ? InheritTransformBehaviour.NativePlayerPosition(player) : new(target.X, target.Y);
			Vector2 relative = position - center;
			if (!(relative.X >= -radius && relative.X < radius && relative.Y >= -radius && relative.Y < radius)) continue;
			if (circle && relative.LengthSquared() > radiusSquared) continue;
			if (Electric.DamageModelOf(target) is not { Enabled: true }) continue;
			(recipients ??= new()).Add(target);
		}
		if (recipients == null) return;

		Player owner = Damage.OwnerOf(_caster ?? Entity);
		string material = S("to_material");
		var blow = new Damage.Blow(Vector2.Zero, 1f, 0, center);
		foreach (NoitaEntity target in recipients) {
			if (!target.Alive || target.Dying || target.HasTag("touchmagic_immunity") || NativeDamage.Hp(target) is not (> 0 and var hp)) continue;
			if (target is NpcProxy deliveryNpc && HostBossClassifier.IsProtectedTouchTarget(deliveryNpc.Npc)) continue;
			if (owner != null && target is PlayerProxy player && (owner == player.Player ? !NoitaWorldConfig.SelfDamage : !Damage.Rivals(owner, player.Player)))
				continue;
			if (!NullDamageRules.AllowsDamage(Entity, world.EngineDraw)) continue;
			// DamageInfo uses curse with no responsible entity or projectile and requests corpse effect 5.
			using var terrain = TerrainProtection.Enter(Entity);
			using var conversion = EdibleRagdolls.EnterDamage(target, "curse", "CONVERT_TO_MATERIAL", material);
			var playerTarget = (target as PlayerProxy)?.Player;
			DeathMaterialStencil stencil = playerTarget != null && EdibleRagdolls.ConvertsPlayerCorpse(playerTarget)
				? WitchCostume.CaptureDeathMaterial(playerTarget) : null;
			Vector2 motion = playerTarget == null ? Vector2.Zero : NoitaScale.FromWorld(playerTarget.velocity) * NoitaScale.TicksPerSecondF;
			NativeDamage.ApplyAttributed(target, (float)(hp * 100d), "curse", cause: "$damage_midas", blow: blow, dpsSource: _caster ?? Entity);
			if (stencil != null && playerTarget.dead)
				stencil.Publish(world, material, motion);
		}
	}
}
