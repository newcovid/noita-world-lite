using System;
using System.Collections.Generic;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkMovement
{
	private const string LukkiWalker = Lukki + "limb_walker.xml";
	private NoitaEntity _lukkiPrediction;
	private float _lukkiGravity = LukkiMovement.RestingGravity;
	private ulong _lukkiMotionFrame = ulong.MaxValue;
	private uint _lukkiRoll = 1;
	private Func<int> _nextLukkiRoll;

	public override void PostUpdateEquips()
	{
		if (ActiveShape == Mutation.Lukki) Player.noFallDmg = true;
	}

	private void ApplyLukkiGravity()
	{
		if (ActiveShape != Mutation.Lukki || Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI != Main.myPlayer)
			return;
		var anchor = InheritTransformBehaviour.NativePlayerPosition(Player);
		var at = new NVector(anchor.X, anchor.Y);
		bool attached = StepLukkiFeet(at);
		bool nativeFlight = Player.controlJump && (Player.wingsLogic != 0 && Player.wingTime > 0 ||
			Player.rocketBoots > 0 && Player.rocketTime > 0) || Player.carpetFrame >= 0;
		if (!CanLevitate() || Player.gravDir != 1 || nativeFlight || Player.sliding) {
			_lukkiGravity = LukkiMovement.RestingGravity;
			return;
		}
		float vy = Player.velocity.Y / (NoitaScale.Px * NoitaScale.Dt);
		_lukkiGravity = LukkiMovement.Gravity(_lukkiGravity, vy, attached: attached, swimming: Player.wet,
			up: Player.controlUp, down: Player.controlDown);
		if (Math.Abs(_lukkiGravity - LukkiMovement.RestingGravity) < .001f) {
			_lukkiGravity = LukkiMovement.RestingGravity;
			return;
		}
		// Apply the native gravity ratio before vanilla integrates movement, retaining host liquid and zone scaling.
		Player.gravity *= _lukkiGravity / LukkiMovement.RestingGravity;
		_lukkiMotionFrame = Main.GameUpdateCount;
	}

	private bool StepLukkiFeet(NVector at)
	{
		List<NoitaEntity> feet;
		if (TWorld.Instance is { } world) {
			EnsureLimbs(world);
			feet = _limbs;
		}
		else if (Main.netMode == NetmodeID.MultiplayerClient && NoitaRuntime.Factory is { } factory) {
			// The owner needs support at the current pose, before the server's leg drawings arrive.
			// This private entity table never writes to the replicated world.
			if (_lukkiPrediction == null) {
				var prediction = new EntityWorld();
				_lukkiPrediction = prediction.Register(new NoitaEntity { X = at.X, Y = at.Y });
				for (int i = 0; i < 4; i++) {
					if (factory.Create(prediction, LukkiWalker, at.X, at.Y) is not { } foot) continue;
					_lukkiPrediction.AddChild(foot);
					foot.First<IKLimbWalkerBehaviour>()?.EnsureAdded();
					foot.First<IKLimbBehaviour>()?.EnsureAdded();
				}
			}
			feet = _lukkiPrediction.Children;
		}
		else return false;

		bool attached = false;
		_nextLukkiRoll ??= RollLukki;
		foreach (NoitaEntity foot in feet) {
			if (!foot.Alive || foot.First<IKLimbWalkerBehaviour>() is not { } walker || foot.First<IKLimbBehaviour>() is not { } limb)
				continue;
			LimbKinematics.Walk(walker, limb, at, _nextLukkiRoll, TraceSupport);
			attached |= walker.I("mState") > 0;
		}
		return attached;
	}

	private int RollLukki() => NoitaRandom.EngineRoll15(ref _lukkiRoll);

	private static LimbKinematics.RayHit TraceSupport(NVector from, NVector to)
	{
		var hit = AnimalSurfaceRay.Trace(from, to, MatterSystem.Rules?.Id("aluminium") ?? -1, SupportCell);
		return new(hit.Hit, hit.Point);
	}

	private static AnimalSurfaceRay.Cell SupportCell(int x, int y)
	{
		bool client = Main.netMode == NetmodeID.MultiplayerClient;
		if (!client && MatterSystem.World != null)
			return PhysicsAIBehaviour.AttackRayCell(x, y);
		if (client && EntityReplica.HasParticleBodyCell(x, y))
			return new(0, 1, true);
		if (ClientMatter.World is { } cells && cells.InBounds(x, y))
			return PhysicsAIBehaviour.TerrainRayCell(cells, x, y);
		ulong mask = TileSolids.SolidMask(x >> WorldScale.TileBits, y >> WorldScale.TileBits, out ushort material);
		int bit = (y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask);
		return new(material, (mask >> bit & 1) != 0 ? 1 : -1);
	}

	private void ResetLukkiMotion()
	{
		_lukkiPrediction = null;
		_lukkiGravity = LukkiMovement.RestingGravity;
		_lukkiMotionFrame = ulong.MaxValue;
		_lukkiRoll = 1;
	}
}
