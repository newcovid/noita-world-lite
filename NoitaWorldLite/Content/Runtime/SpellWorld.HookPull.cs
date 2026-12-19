using System;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private const string HookProjectileFile = "data/entities/projectiles/deck/hook.xml";
	private const string HookScriptFile = "data/scripts/projectiles/hook.lua";
	private sealed class HookWrite(LuaScriptComponent script, NoitaEntity shooter)
	{
		internal readonly LuaScriptComponent Script = script;
		internal readonly NoitaEntity Shooter = shooter;
		internal Vec2? Velocity;
	}
	private HookWrite _hookWrite;

	private static bool IsHookRemoval(NoitaEntity entity, NoitaComponent component) =>
		Main.netMode != NetmodeID.SinglePlayer && entity.FilePath == HookProjectileFile &&
		component is LuaScriptComponent lua && lua.B("execute_on_removed") && lua.S("script_source_file") == HookScriptFile;

	internal override void SetScriptVector(NoitaComponent component, string field, Vec2 value)
	{
		if (_hookWrite is { } hook && ReferenceEquals(UpdatedComponent, hook.Script) && ReferenceEquals(component.Entity, hook.Shooter) &&
			field == "mVelocity" && component.TypeName is "CharacterDataComponent" or "VelocityComponent") {
			hook.Velocity = value;
			// The authoritative PlayerProxy setter writes the host immediately. Apply the two Lua writes as one motion.
			if (hook.Shooter is PlayerProxy) return;
		}
		base.SetScriptVector(component, field, value);
	}

	private void RunHookRemoval(NoitaEntity root, LuaScriptComponent script)
	{
		var projectile = root.First<ProjectileBehaviour>(true);
		var shooter = projectile == null ? null : Get(projectile.I("mWhoShot"));
		if (shooter is not PlayerProxy && (this is not OwnerSpellWorld owner || shooter == null || !ReferenceEquals(shooter, owner.Caster))) {
			script.OnEntityDeath();
			return;
		}
		var hook = new HookWrite(script, shooter);
		var prior = _hookWrite;
		_hookWrite = hook;
		try { script.OnEntityDeath(); }
		finally { _hookWrite = prior; }

		if (!projectile.GameplayRetirement || hook.Velocity is not { } velocity || CastEvents.Current is not { } key ||
			!CastPredictionBridge.TryKey(root, out var birth) || birth.Cast != key.Cast) return;
		var motion = new HookPullMotion(key, new(root.X, root.Y), velocity);
		if (!motion.Valid) return;
		if (shooter is PlayerProxy proxy) CooperativeMovement.PublishHookPull(proxy.Player, motion);
		else if (ReferenceEquals(this, OwnerCastRuntime.World) && ((OwnerSpellWorld)this).UsesLocalPresentation(birth))
			CooperativeMovement.PredictHookPull(motion);
	}
}
