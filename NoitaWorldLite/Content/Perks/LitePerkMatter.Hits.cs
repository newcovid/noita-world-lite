using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkMatter
{
	internal const string BloodSplatterRoot = "data/particles/bloodsplatters/";
	private const string MoreBlood = BloodGovernor.Effect;
	private const string CorpseBlast = "EXPLODING_CORPSES";
	private const string RevengeBlast = "REVENGE_EXPLOSION";
	private const string BlastTag = "lite_perk_explosion";
	private const string CorpseFile = "data/entities/props/physics_ragdoll_part_exploding.xml";
	private const double MinimumCorpsePartMass = .01f;
	private const int RevengeFrames = 5, BloodFrames = 12, CorpseFrames = 18;
	private static readonly ConditionalWeakTable<NoitaEntity, Player> CorpseOwners = new();
	private ulong _revengeUntil, _bleedUntil, _attackBleedUntil, _corpseUntil;
	[ThreadStatic] private static bool _perkExplosion;
	private bool ChangesBloodMaterial => Has("BLEED_SLIME") || Has("BLEED_OIL") || Has("BLEED_GAS");

	private void SaveCooldowns(TagCompound tag)
	{
		if (_revengeUntil > Main.GameUpdateCount)
			tag["revenge"] = (int)Math.Min(_revengeUntil - Main.GameUpdateCount, RevengeFrames);
		if (_corpseUntil > Main.GameUpdateCount)
			tag["corpse"] = (int)Math.Min(_corpseUntil - Main.GameUpdateCount, CorpseFrames);
	}

	private void LoadCooldowns(TagCompound tag)
	{
		_revengeUntil = Main.GameUpdateCount + (uint)Math.Clamp(tag.GetInt("revenge"), 0, RevengeFrames);
		_corpseUntil = Main.GameUpdateCount + (uint)Math.Clamp(tag.GetInt("corpse"), 0, CorpseFrames);
	}

	internal readonly struct BlastScope : IDisposable
	{
		private readonly bool _outer;
		internal BlastScope(NoitaEntity source)
		{
			_outer = _perkExplosion;
			_perkExplosion |= source?.HasTag(BlastTag) == true;
		}
		public void Dispose() => _perkExplosion = _outer;
	}

	public override void ModifyHurt(ref Player.HurtModifiers modifiers)
	{
		if (!modifiers.PvP && Matter.Active && ChangesBloodMaterial && !Player.HasBuff(BuffID.Frozen) && FromEnemy(Damage.HurtSource, modifiers.DamageSource))
			modifiers.DisableDust();
	}

	public override void OnHurt(Player.HurtInfo info)
	{
		if (!Authority.IsOwner || info.Damage <= 0 || info.PvP || !FromEnemy(Damage.HurtSource, info.DamageSource) || TWorld.Instance is not { } tw)
			return;
		if (Has(MoreBlood) || ChangesBloodMaterial)
			BleedOnHit(tw.PlayerEntity(Player), info);
		RevengeIfReady(tw);
	}

	internal void NativeRetaliation(NoitaEntity source)
	{
		if (Has(RevengeBlast) && TWorld.Instance is { } world && FromEnemy(source, null)) RevengeIfReady(world);
	}

	private void RevengeIfReady(TWorld world)
	{
		if (!Has(RevengeBlast) || Main.GameUpdateCount < _revengeUntil) return;
		_revengeUntil = Main.GameUpdateCount + RevengeFrames;
		Revenge(world, world.PlayerEntity(Player));
	}

	private static bool FromEnemy(NoitaEntity source, PlayerDeathReason reason)
	{
		if (source != null)
			return Damage.OwnerOf(source) == null &&
				(TerrainProtection.FromEnemy(source) || source.Root is NpcProxy { Npc.friendly: false } ||
					source.Root.First<ProjectileBehaviour>(true)?.Shooter?.Root is NpcProxy { Npc.friendly: false });
		if (reason == null) return false;
		int npc = reason.SourceNPCIndex;
		if (npc >= 0 && npc < Main.maxNPCs)
			return Eligible(Main.npc[npc]);
		int projectile = reason.SourceProjectileLocalIndex;
		return projectile >= 0 && projectile < Main.maxProjectiles &&
			Main.projectile[projectile] is { active: true, hostile: true, friendly: false };
	}

	private void BleedOnHit(PlayerProxy owner, Player.HurtInfo hit)
	{
		if (!Matter.Active || Player.HasBuff(BuffID.Frozen) || Main.GameUpdateCount < _bleedUntil)
			return;
		_bleedUntil = Main.GameUpdateCount + BloodFrames;
		// With multiple blood accessories, choose one material. Gore changes quantity, not the number of emitters.
		string material = Has("BLEED_GAS") ? "acid_gas" : Has("BLEED_OIL") ? "oil" : Has("BLEED_SLIME") ? "slime" : "blood";
		int count = Math.Clamp((Has(MoreBlood) ? 4 : 2) + hit.Damage / 20, 2, 8);
		using var source = TerrainProtection.Enter(owner);
		Matter.Emit(Player.Center, new Vector2(hit.HitDirection * 2, -1), material, count, gravityScale: material == "acid_gas" ? 0 : 1);
		string palette = material switch { "acid_gas" => "green", "oil" => "oil", "slime" => "purple", _ => null };
		if (palette == null || owner.World is not TWorld world) return;
		// The authored directional sprite opens to its right, toward the incoming blow.
		Vector2 direction = -(Damage.Current?.ProjectileVelocity ?? new Vector2(hit.HitDirection, 0));
		string kind = direction == Vector2.Zero ? "" : "directional_";
		float rotation = direction == Vector2.Zero ? 0 : MathF.Atan2(direction.Y, direction.X);
		var sprite = SpriteDef.Load(NoitaRuntime.Vfs, $"{BloodSplatterRoot}bloodsplatter_{kind}{palette}_{Random.Shared.Next(1, 4)}.xml");
		if (sprite != null && !Main.dedServ && NoitaRuntime.Texture1x(sprite.ImageFile) is { IsLoaded: false } texture)
			texture.Wait?.Invoke();
		Vector2 at = Damage.Current is { } blow ? blow.At * NoitaScale.Px : Player.Center;
		world.Effects.Add(sprite, at, rotation: rotation, emissive: false);
	}

	internal static void OnAttack(Player player, NPC npc, int damage)
	{
		if (!Authority.IsOwner || player is not { active: true, dead: false } || damage <= 0 || !ValidTarget(npc) ||
			npc.HasBuff(BuffID.Frozen) || TWorld.Instance is not { } tw)
			return;
		// Noita's DamageModel uses the world blood multiplier in its shared hit path.
		if (npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature)
			return;
		var perks = player.GetModPlayer<LitePerkMatter>();
		if (!perks.Has(MoreBlood) || Main.GameUpdateCount < perks._attackBleedUntil)
			return;
		perks._attackBleedUntil = Main.GameUpdateCount + BloodFrames;
		ushort material = Matter.Id(Electric.DamageModelOf(tw.NpcEntity(npc))?.S("blood_material", "blood") ?? "blood");
		Damage.Blow blow = Damage.Current ?? new(Vector2.Zero, 1, 1, npc.Center / NoitaScale.Px);
		if (blow.Count <= 0)
			return;
		using var source = TerrainProtection.Enter(tw.PlayerEntity(player));
		float impulseX = blow.Impulse.X * blow.Scale, impulseY = blow.Impulse.Y * blow.Scale;
		for (int i = 0, count = Math.Clamp(2 + damage / 20, 2, 8); i < count; i++) {
			var (vx, vy, dx, dy) = BloodSpray.Particle(ref impulseX, ref impulseY, Main.rand.NextFloat);
			Matter.EmitOne(NoitaScale.ToWorld(blow.At.X + dx, blow.At.Y + dy),
				NoitaScale.VelToWorld(new Vector2(vx, vy)), material);
		}
	}

	private static bool ValidTarget(NPC npc) => npc != null && !TWorld.IsTargetProxy(npc) && !npc.friendly && !npc.townNPC && !npc.CountsAsACritter &&
		!npc.SpawnedFromStatue && npc.lifeMax > 5 && (npc.realLife < 0 || npc.realLife == npc.whoAmI);

	private static void Revenge(TWorld tw, PlayerProxy owner)
	{
		using var source = TerrainProtection.Enter(owner);
		var origin = InheritTransformBehaviour.NativePlayerPosition(owner);
		if (tw.Factory.Create(tw, NativePerks + "revenge_explosion.xml", origin.X, origin.Y) is not { } shot)
			return;
		shot.Tags.Add(BlastTag);
		tw.ShootProjectile(owner, origin.X, origin.Y, origin.X + 1, origin.Y, shot);
		if (shot.First<VelocityBehaviour>() is { } velocity) velocity.Velocity = Vector2.Zero;
		if (shot.First<ProjectileBehaviour>() is { } projectile) {
			projectile.SetObjectField("config_explosion", "dont_damage_this", owner.Id);
			projectile.SetObjectField("config_explosion", "lite_native_game_effect_sparks", true);
		}
		tw.Activate(shot);
	}

	internal static Player CorpseOwner(NoitaEntity source) => source.HasTag(BlastTag) &&
		CorpseOwners.TryGetValue(source, out Player player) && player is { active: true, dead: false } &&
		Main.player[player.whoAmI] == player ? player : null;

	internal static void OnEnemyDeath(NPC npc, Player player, IReadOnlyList<NoitaEntity> parts = null)
	{
		if (!Authority.IsOwner || _perkExplosion || !ValidTarget(npc) || player is not { active: true, dead: false } ||
			TWorld.Instance is not { } tw)
			return;
		var perks = player.GetModPlayer<LitePerkMatter>();
		if (!perks.Has(CorpseBlast) || Main.GameUpdateCount < perks._corpseUntil)
			return;
		perks._corpseUntil = Main.GameUpdateCount + CorpseFrames;
		PlayerProxy owner = tw.PlayerEntity(player);
		using var source = TerrainProtection.Enter(owner);
		if (parts is { Count: > 0 }) {
			// Damage model pass keeps a lightweight body without attaching the custom entity.
			foreach (var part in parts)
				if (part.First<FallingGround>()?.Body?.GetMass() >= MinimumCorpsePartMass)
					Arm(part, part.X, part.Y);
		}
		else Arm(null, npc.Center.X / NoitaScale.Px, npc.Center.Y / NoitaScale.Px);

		void Arm(NoitaEntity part, float x, float y)
		{
			if (tw.Factory.Create(tw, CorpseFile, x, y) is not { } charge) return;
			charge.Tags.Add(BlastTag);
			if (part == null) owner.AddChild(charge);
			else {
				part.AddChild(charge);
				charge.Components.Add(new InheritTransformBehaviour { Entity = charge });
				CorpseOwners.Add(charge, player);
			}
			TerrainProtection.Inherit(charge, owner);
			tw.Activate(charge);
		}
	}
}

internal sealed class LitePerkMatterNpc : GlobalNPC
{
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);

	public override void OnHitByItem(NPC npc, Player player, Item item, NPC.HitInfo hit, int damageDone) =>
		LitePerkMatter.OnAttack(player, npc, damageDone);

	public override void OnHitByProjectile(NPC npc, Projectile projectile, NPC.HitInfo hit, int damageDone)
	{
		if (projectile.friendly && projectile.owner is >= 0 and < Main.maxPlayers)
			LitePerkMatter.OnAttack(Main.player[projectile.owner], npc, damageDone);
	}

	public override void OnKill(NPC npc)
	{
		if (npc.ModNPC is not (NoitaCreature or PhysicsCreature) && PerkKillAttribution.Owner(npc) is { } owner)
			LitePerkMatter.OnEnemyDeath(npc, owner);
	}
}
