using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.Utilities;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkPlayer
{
	private const string PerkEntityRoot = "data/entities/misc/perks/";
	private EntityFactory _projectileVisualFactory;
	private NoitaComponent _aimLaser;
	private UnifiedRandom _projectileVisualRandom;
	private (Vector2 Start, Vector2 Direction)? _aimPose;

	internal void UpdateProjectilePerkVisuals(Particles particles)
	{
		if (!Has("LASER_AIM") || !Player.active || Player.dead || Player.ghost ||
			PlayerCessation.IsAbsent(Player) || PlayerPolymorph.ShapeOf(Player) >= 0 || NoitaRuntime.Factory is not { } factory) {
			_aimPose = null;
			return;
		}

		if (factory != _projectileVisualFactory) {
			_projectileVisualFactory = factory;
			_aimPose = null;
			var laser = factory.Xml.Load(PerkEntityRoot + "laser_aim.xml")?.Components.FirstOrDefault(c => c.Type == "LaserEmitterComponent");
			_aimLaser = laser == null ? null : factory.CreateComponent(laser);
			_projectileVisualRandom = new(Random.Shared.Next());
		}
		if (_aimLaser is not { } beam) return;
		// The native emitter runs ahead of laser_aim.lua and uses the wand pose captured in its preceding update.
		if (_aimPose is { } pose)
			EmitAimLaser(particles, beam, pose.Start, pose.Direction);
		_aimPose = null;
		if (Player.HeldItem.ModItem is NoitaWand && !Player.frozen && !Player.pulley && !Player.sleeping.isSleeping) {
			float wandAngle = HeldWandLayer.AimAngle(Player);
			Vector2 wandDirection = new(MathF.Cos(wandAngle), MathF.Sin(wandAngle));
			Vector2 start = HeldWandLayer.GripWorld(Player, wandAngle) / NoitaScale.Px + wandDirection * 6 + new Vector2(0, 0.5f);
			float beamAngle = wandAngle + beam.F("laser_angle_add_rad");
			_aimPose = (start, new Vector2(MathF.Cos(beamAngle), MathF.Sin(beamAngle)));
		}
	}

	private void EmitAimLaser(Particles particles, NoitaComponent beam, Vector2 start, Vector2 direction)
	{
		float length = beam.OF("laser", "max_length");
		if (length <= 0 || LaserEmitterBehaviour.BeamSparks(particles, beam, direction, _projectileVisualRandom, start) is not { } spark)
			return;
		Vector2 end = start + direction * length;
		CellRay.Walk(start.X, start.Y, end.X, end.Y, (x, y) => {
			spark(x, y);
			return ParticleContactGrid.CellTypeAt(x, y) is not (1 or 3);
		}, out _, out _);
	}
}
