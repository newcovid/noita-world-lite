using System;
using MonoMod.Cil;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Final host strikes also include client-resolved Message 28 and direct third-party NPC strikes.</summary>
public sealed class EnemyPerkDamageSystem : ModSystem
{
	private readonly record struct NativeHit(NpcProxy Target, double Hp, double Damage);
	private readonly record struct AcceptedHit(NpcProxy Target, double Damage);
	private readonly record struct CallbackHealth(NpcProxy Target, double Before);
	[ThreadStatic] private static NativeHit? _pending;
	[ThreadStatic] private static AcceptedHit? _accepted, _receiver;
	[ThreadStatic] private static CallbackHealth? _callbackHealth;
	internal static double? TakeCallbackHealth(NpcProxy target)
	{
		if (_callbackHealth is not { } hit || hit.Target != target) return null;
		_callbackHealth = null;
		return hit.Before;
	}
	private readonly struct HealthScope : IDisposable
	{
		private readonly CallbackHealth? _previous;
		internal HealthScope(NpcProxy target, double before)
		{
			_previous = _callbackHealth;
			_callbackHealth = new(target, before);
		}
		public void Dispose() => _callbackHealth = _previous;
	}
	internal static double? AcceptedImpact(NpcProxy target) => _accepted is { } hit && hit.Target == target ? hit.Damage : null;
	internal static double? ReceiveImpact(NpcProxy target)
	{
		if (_receiver is not { } hit || hit.Target != target) return null;
		_receiver = null;
		return hit.Damage;
	}

	internal readonly struct NativeStrikeScope : IDisposable
	{
		private readonly NativeHit? _previous;
		private readonly AcceptedHit? _previousAccepted, _previousReceiver;
		private readonly bool _active;
		internal NativeStrikeScope(NpcProxy target, double hp, double damage)
		{
			_active = true;
			_previous = _pending; _previousAccepted = _accepted; _previousReceiver = _receiver;
			_pending = new(target, hp, damage); _accepted = _receiver = null;
		}
		public void Dispose()
		{
			if (!_active) return;
			_pending = _previous; _accepted = _previousAccepted; _receiver = _previousReceiver;
		}
	}

	public override void Load()
	{
		On_NPC.StrikeNPC_HitInfo_bool_bool += Strike;
		IL_NPC.UpdateNPC_BuffApplyDOTs += DotWrites;
	}
	public override void Unload()
	{
		On_NPC.StrikeNPC_HitInfo_bool_bool -= Strike;
		IL_NPC.UpdateNPC_BuffApplyDOTs -= DotWrites;
	}

	private static void DotWrites(ILContext context)
	{
		// Keep vanilla and other mods' final regeneration calculation and pulse order. Intercept the actual HP write
		// before vanilla can turn a fatal DOT pulse into its management-only InstantKill strike.
		var cursor = new ILCursor(context);
		int writes = 0;
		while (cursor.TryGotoNext(MoveType.Before, instruction => instruction.MatchStfld<NPC>(nameof(NPC.life)))) {
			cursor.Remove(); cursor.EmitDelegate<Action<NPC, int>>(WriteDotLife); writes++;
		}
		if (writes != 6) throw new InvalidOperationException($"Unsupported NPC DOT layout: expected six HP writes, found {writes}.");
	}

	private static void WriteDotLife(NPC npc, int next)
	{
		if (!Authority.IsOwner || next >= npc.life || npc.immortal || !npc.active) { npc.life = next; return; }
		NpcProxy target = npc.ModNPC switch {
			NoitaCreature creature => creature.Proxy,
			PhysicsCreature creature => creature.Proxy,
			_ => null,
		};
		if (target is not { Alive: true, Dying: false }) { npc.life = next; return; }
		if (EnemyPerkEffects.IsInvulnerable(target)) { npc.lifeRegenCount = Math.Max(0, npc.lifeRegenCount); return; }
		double requested = ((double)npc.life - next) / NativeDamage.Units(target);
		double accepted = EnemyPerkEffects.AdjustDamage(target, requested);
		if (npc.ModNPC is PhysicsCreature physics) {
			physics.Health.Set("hp", accepted < requested ? EnemyPerkRules.GraceHp : physics.Health.Hp - accepted);
			physics.DamageData.Set("hp", physics.Health.Hp);
			npc.life = physics.Health.Dead ? 0 : physics.Health.BarLife;
		}
		else npc.life = accepted < requested ? 1 : next;
		if (accepted < requested) {
			NativeDamage.Forget(target);
			npc.lifeRegenCount = Math.Max(0, npc.lifeRegenCount);
		}
		npc.netUpdate = true;
		EnemyPerkEffects.DamageReceived(target, accepted);
	}

	private static int Strike(On_NPC.orig_StrikeNPC_HitInfo_bool_bool original, NPC npc, NPC.HitInfo hit,
		bool fromNet, bool noPlayerInteraction)
	{
		if (!Authority.IsOwner || !DamageCallbackHealth.HasPayment(hit.Damage, hit.InstantKill) || !npc.active || npc.life <= 0 ||
			npc.immortal || npc.dontTakeDamage || npc.ModNPC is not NoitaCreature { Proxy: { Alive: true, Dying: false } target })
			return original(npc, hit, fromNet, noPlayerInteraction);
		double hpBefore = _pending is { } pending && pending.Target == target ? pending.Hp : NativeDamage.Hp(target);
		using var health = new HealthScope(target, hpBefore);
		if (hit.InstantKill) return original(npc, hit, fromNet, noPlayerInteraction);
		if (EnemyPerkEffects.IsInvulnerable(target)) return 0;
		if (_pending is { } exact && exact.Target == target) {
			_pending = null;
			double accepted = EnemyPerkEffects.AdjustDamage(target, exact.Damage, exact.Hp);
			if (accepted <= 0) return 0;
			_accepted = _receiver = new(target, accepted);
			int whole = NativeDamage.ProjectCreatureImpact(target, accepted, accepted < exact.Damage);
			if (whole <= 0) {
				// The native HP and damage receiver change even while the host bar stays at the same integer.
				((NoitaCreature)npc.ModNPC).HitEffect(hit);
				return 0;
			}
			hit.Damage = whole;
			return original(npc, hit, fromNet, noPlayerInteraction);
		}
		double hostDamage = hit.Damage / 25d;
		double hostAccepted = EnemyPerkEffects.AdjustDamage(target, hostDamage);
		if (hostAccepted < hostDamage) {
			// Whole host life represents the native 1/25 HP floor. Retire any sub-HP DOT debit at that floor.
			NativeDamage.Forget(target);
			npc.netUpdate = true;
			int whole = Math.Min(hit.Damage, npc.life - 1);
			// HitInfo.Damage clamps its setter to one: an invulnerable or sub-HP hit must skip the strike.
			if (hostAccepted <= 0 || whole <= 0) return 0;
			hit.Damage = whole;
		}
		return original(npc, hit, fromNet, noPlayerInteraction);
	}
}
