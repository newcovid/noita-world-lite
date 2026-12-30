using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Lightweight invisible Terraria target proxy for key non-creature combat sub-entities
/// (Master of Masters death/blood orbs, ghost crystals) so Terraria weapons, minions, and whips
/// can target and damage them without treating them as full Noita creatures.
/// </summary>
public sealed class NativePropTargetNpc : ModNPC
{
	public NoitaEntity Target { get; private set; }
	internal MortalBehaviour Mortal { get; private set; }
	internal bool Killable => _killable;

	private string _file = "";
	private bool _chaseable = true;
	private bool _killable = true;
	private float _meleeMultiplier = 1f;
	private float _projectileMultiplier = 1f;
	private float _defaultMultiplier = 1f;
	private NoitaEntity _pendingResponsible;
	private string _pendingChannel;
	private bool _finishing;

	public override string Texture => "Terraria/Images/NPC_" + NPCID.Bunny;
	public override LocalizedText DisplayName => LocalizedText.Empty;

	public override void SetStaticDefaults()
	{
		NPCID.Sets.NPCBestiaryDrawOffset[Type] = new NPCID.Sets.NPCBestiaryDrawModifiers { Hide = true };
		NPCID.Sets.ShouldBeCountedAsBoss[Type] = false;
		NPCID.Sets.ImmuneToAllBuffs[Type] = true;
	}

	public override void SetDefaults()
	{
		NPC.width = 32;
		NPC.height = 32;
		NPC.lifeMax = 500;
		NPC.life = 500;
		NPC.boss = false;
		NPC.friendly = false;
		NPC.townNPC = false;
		NPC.noGravity = true;
		NPC.noTileCollide = true;
		NPC.knockBackResist = 0f;
		NPC.damage = 0;
		NPC.defense = 0;
		NPC.aiStyle = -1;
		NPC.npcSlots = 0f;
		NPC.value = 0;
		NPC.chaseable = true;
		NPC.HitSound = SoundID.NPCHit1;
		NPC.DeathSound = SoundID.NPCDeath1;
	}

	public override bool CheckActive() => false;
	public override bool CanHitPlayer(Player target, ref int cooldownSlot) => false;
	public override bool PreDraw(SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor) => false;

	internal static NativePropTargetNpc Attach(NoitaEntity entity, PropTargetSpec spec)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || entity is not { Alive: true, Host: null } ||
			entity.First<MortalBehaviour>() == null)
			return null;

		var (width, height, centerX, centerY) = ResolveWorldGeometry(entity);
		int idx = NPC.NewNPC(new EntitySource_Misc("NoitaWorld"), (int)centerX, (int)centerY, ModContent.NPCType<NativePropTargetNpc>());
		if (idx < 0 || idx >= Main.maxNPCs)
			return null;
		if (Main.npc[idx].ModNPC is not NativePropTargetNpc proxyNpc) {
			Main.npc[idx].active = false;
			return null;
		}

		proxyNpc.NPC.width = width;
		proxyNpc.NPC.height = height;
		proxyNpc.NPC.Center = new Vector2(centerX, centerY);
		proxyNpc.Bind(entity, spec);
		entity.Host = proxyNpc;
		Main.npc[idx].netUpdate = true;
		return proxyNpc;
	}

	internal void Bind(NoitaEntity entity, PropTargetSpec spec)
	{
		Target = entity;
		Mortal = entity.First<MortalBehaviour>();
		_file = spec.File;
		_chaseable = spec.Chaseable;
		_killable = spec.Killable;
		_finishing = false;
		NPC.chaseable = _chaseable;
		NoitaComponent dm = entity.First("DamageModelComponent", includeDisabled: true);
		_meleeMultiplier = dm?.OF("damage_multipliers", "melee", 1f) ?? 1f;
		_projectileMultiplier = dm?.OF("damage_multipliers", "projectile", 1f) ?? 1f;
		_defaultMultiplier = 1f;
		SyncGeometryFromTarget();
		SyncLifeFromTarget();
	}

	internal void SyncLifeFromTarget()
	{
		if (Mortal == null)
			return;
		double maxNoita = Mortal.D("max_hp", 1);
		int lifeMax = Math.Max(1, NativeDamage.CreatureBar(maxNoita));
		if (NPC.lifeMax != lifeMax) {
			NPC.lifeMax = lifeMax;
			NPC.netUpdate = true;
		}
		int life = NativePropTargetPolicy.ResolveProxyLife(
			Mortal.PreciseHp,
			(int)Balance.NoitaDamageUnit,
			Mortal.Dead,
			_killable,
			NPC.lifeMax);
		if (NPC.life != life) {
			NPC.life = life;
			NPC.netUpdate = true;
		}
	}

	private void SyncGeometryFromTarget()
	{
		if (Target is not { Alive: true })
			return;
		var (width, height, centerX, centerY) = ResolveWorldGeometry(Target);
		Vector2 center = new(centerX, centerY);
		if (NPC.width != width || NPC.height != height) {
			NPC.width = width;
			NPC.height = height;
			NPC.netUpdate = true;
		}
		if (Vector2.DistanceSquared(NPC.Center, center) > 0.01f)
			NPC.Center = center;
	}

	private static (int Width, int Height, float CenterX, float CenterY) ResolveWorldGeometry(NoitaEntity entity)
	{
		NoitaComponent hitbox = entity.First("HitboxComponent");
		float minX = -5f, minY = -5f, maxX = 5f, maxY = 5f;
		Vec2 offset = default;
		if (hitbox != null)
			hitbox.GetLocalHitboxBounds(out offset, out minX, out minY, out maxX, out maxY);
		var (width, height, localCenterX, localCenterY) = NativePropTargetPolicy.ComputeWorldBounds(
			minX, maxX, minY, maxY, NoitaScale.Px);
		float worldX = (entity.X + offset.X * entity.ScaleX + localCenterX) * NoitaScale.Px;
		float worldY = (entity.Y + offset.Y * entity.ScaleY + localCenterY) * NoitaScale.Px;
		return (width, height, worldX, worldY);
	}

	public override void AI()
	{
		NPC.velocity = Vector2.Zero;
		NPC.timeLeft = NPC.activeTime;
		NPC.chaseable = _chaseable;
		if (!Authority.IsOwner)
			return;

		if (Target is not { Alive: true } || Target.World != TWorld.Instance) {
			if (_killable && Mortal is { Dead: true } && !_finishing)
				Finish();
			else
				Retire();
			return;
		}

		SyncGeometryFromTarget();
		if (_killable && Mortal is { Dead: true }) {
			Finish();
			return;
		}

		SyncLifeFromTarget();
		if (Main.netMode == NetmodeID.Server && Main.GameUpdateCount % 6 == 0)
			NPC.netUpdate = true;
	}

	private void Finish()
	{
		if (_finishing || !Authority.IsOwner)
			return;
		_finishing = true;
		NPC.life = 0;
		NPC.checkDead();
		if (!NPC.active && Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.SyncNPC, number: NPC.whoAmI);
	}

	private void Retire()
	{
		if (Target != null && Target.Host == this)
			Target.Host = null;
		NPC.active = false;
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.SyncNPC, number: NPC.whoAmI);
	}

	private float ChannelMultiplier(string channel)
	{
		if (Target != null)
			return Damage.Multiplier(Target, channel);
		return channel switch {
			"melee" => _meleeMultiplier,
			"projectile" => _projectileMultiplier,
			_ => _defaultMultiplier,
		};
	}

	private static string ClassifyProjectileChannel(Projectile projectile)
	{
		if (projectile == null)
			return "projectile";
		bool isWhip = (uint)projectile.type < (uint)ProjectileID.Sets.IsAWhip.Length &&
			ProjectileID.Sets.IsAWhip[projectile.type];
		bool isOwnerHeldProj = projectile.owner is >= 0 and < Main.maxPlayers &&
			Main.player[projectile.owner] is { active: true } owner &&
			owner.heldProj == projectile.whoAmI;
		return TerrariaProjectileRules.ClassifyDamageChannel(
			isWhip,
			projectile.DamageType != null && projectile.CountsAsClass(DamageClass.SummonMeleeSpeed),
			projectile.DamageType != null && projectile.CountsAsClass(DamageClass.Melee),
			isOwnerHeldProj,
			projectile.usesOwnerMeleeHitCD,
			projectile.ownerHitCheck,
			projectile.tileCollide,
			projectile.aiStyle);
	}

	public override bool? CanBeHitByItem(Player player, Item item)
	{
		if (Authority.IsOwner && (Target is not { Alive: true } || Mortal?.Dead == true))
			return false;
		return ChannelMultiplier("melee") <= 0f ? false : null;
	}

	public override bool? CanBeHitByProjectile(Projectile projectile)
	{
		if (Authority.IsOwner && (Target is not { Alive: true } || Mortal?.Dead == true))
			return false;
		string channel = ClassifyProjectileChannel(projectile);
		return ChannelMultiplier(channel) <= 0f ? false : null;
	}

	public override void ModifyHitByItem(Player player, Item item, ref NPC.HitModifiers modifiers)
	{
		_pendingResponsible = TWorld.Instance?.PlayerEntity(player);
		_pendingChannel = "melee";
		modifiers.FinalDamage *= ChannelMultiplier("melee");
	}

	public override void ModifyHitByProjectile(Projectile projectile, ref NPC.HitModifiers modifiers)
	{
		string channel = ClassifyProjectileChannel(projectile);
		_pendingResponsible = projectile.owner is >= 0 and < Main.maxPlayers && Main.player[projectile.owner].active
			? TWorld.Instance?.PlayerEntity(Main.player[projectile.owner])
			: null;
		_pendingChannel = channel;
		modifiers.FinalDamage *= ChannelMultiplier(channel);
	}

	public override void HitEffect(NPC.HitInfo hit)
	{
		try {
			if (!Authority.IsOwner || Mortal == null || Target is not { Alive: true })
				return;

			NoitaEntity responsible = _pendingResponsible;
			if (responsible == null && (uint)NPC.lastInteraction < Main.maxPlayers &&
				Main.player[NPC.lastInteraction] is { active: true } lastPlayer) {
				responsible = TWorld.Instance?.PlayerEntity(lastPlayer);
			}

			string channel = _pendingChannel ?? NativePropTargetPolicy.ResolveFallbackChannel(
				hit.DamageType?.CountsAsClass(DamageClass.SummonMeleeSpeed) == true,
				hit.DamageType?.CountsAsClass(DamageClass.Melee) == true ||
				hit.DamageType?.CountsAsClass(DamageClass.MeleeNoSpeed) == true);

			if (hit.InstantKill) {
				if (!_killable) {
					SyncLifeFromTarget();
					return;
				}
				float lethalNoita = (float)Math.Max(0.01, Mortal.PreciseHp);
				Mortal.TakeHostDamage(lethalNoita, responsible, channel, new Vector2(Target.X, Target.Y), channel,
					critical: hit.Crit, knockback: hit.Knockback);
				SyncLifeFromTarget();
				return;
			}

			if (hit.Damage <= 0) {
				SyncLifeFromTarget();
				return;
			}

			float noitaDamage = hit.Damage / (float)Balance.NoitaDamageUnit;
			Mortal.TakeHostDamage(noitaDamage, responsible, channel, new Vector2(Target.X, Target.Y), channel,
				critical: hit.Crit, knockback: hit.Knockback);
			SyncLifeFromTarget();
		}
		finally {
			_pendingResponsible = null;
			_pendingChannel = null;
		}
	}

	public override bool CheckDead()
	{
		if (!_killable || (Authority.IsOwner && Mortal?.Dead != true)) {
			NPC.life = Math.Max(1, Authority.IsOwner && Mortal != null
				? NativeDamage.CreatureBar(Mortal.PreciseHp)
				: NPC.lifeMax);
			return false;
		}
		return true;
	}

	public override void OnKill()
	{
		if (!Authority.IsOwner || !_killable)
			return;
		if (Target is { Alive: true } && Mortal is { Dead: false })
			Mortal.Die();
		if (Target != null && Target.Host == this)
			Target.Host = null;
	}

	public override void SendExtraAI(BinaryWriter writer)
	{
		writer.Write(_file ?? "");
		writer.Write(NPC.lifeMax);
		writer.Write((short)NPC.width);
		writer.Write((short)NPC.height);
		writer.Write(_chaseable);
		writer.Write(_killable);
		writer.Write(_meleeMultiplier);
		writer.Write(_projectileMultiplier);
		writer.Write(_defaultMultiplier);
	}

	public override void ReceiveExtraAI(BinaryReader reader)
	{
		_file = reader.ReadString();
		int lifeMax = Math.Max(1, reader.ReadInt32());
		short width = Math.Max((short)4, reader.ReadInt16());
		short height = Math.Max((short)4, reader.ReadInt16());
		_chaseable = reader.ReadBoolean();
		_killable = reader.ReadBoolean();
		_meleeMultiplier = reader.ReadSingle();
		_projectileMultiplier = reader.ReadSingle();
		_defaultMultiplier = reader.ReadSingle();

		Vector2 center = NPC.Center;
		NPC.lifeMax = lifeMax;
		NPC.width = width;
		NPC.height = height;
		NPC.Center = center;
		NPC.chaseable = _chaseable;
		if (!_killable && NPC.life < 1)
			NPC.life = NPC.lifeMax;
	}
}
