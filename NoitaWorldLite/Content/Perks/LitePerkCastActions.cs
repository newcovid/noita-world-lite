using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkPlayer
{
	private NoitaEntity _personalLaser;
	private PersonalLaserPose? _previousLaserPose;
	private readonly record struct PersonalLaserPose(long Frame, Vector2 Grip, Vector2 Velocity, float Angle);

	internal bool PersonalLaser => Has("PERSONAL_LASER") && Player.HeldItem.ModItem is NoitaWand;

	internal static bool CanCopy(ShotProjectile shot) =>
		shot.Payload == null && shot.ActionId is { } id && NoitaRuntime.Catalog[id] is {
			Type: ActionType.Projectile, MaxUses: < 0, NeverUnlimited: false, IsDangerousBlast: false,
		};

	private void UpdatePersonalLaser(TWorld world)
	{
		if (_personalLaser?.World != world) {
			_personalLaser = null;
			_previousLaserPose = null;
		}
		if (Player.dead || !PersonalLaser || PlayerCessation.IsAbsent(Player)) {
			if (_personalLaser?.Alive == true)
				world.Unload(_personalLaser);
			_personalLaser = null;
			_previousLaserPose = null;
			return;
		}
		float heldAngle = HeldWandLayer.AimAngle(Player);
		var current = new PersonalLaserPose(world.Frame, HeldWandLayer.GripWorld(Player, heldAngle), Player.velocity, heldAngle);
		// Native personal_laser_aim.lua observes the wand pose and player velocity from the preceding update.
		var pose = _previousLaserPose is { } previous && previous.Frame == world.Frame - 1 ? previous : current;
		_previousLaserPose = current;
		float angle = pose.Angle;
		Vector2 direction = new(MathF.Cos(angle), MathF.Sin(angle));
		// personal_laser_aim.lua offsets the wand transform before the emitter child adds its own five pixels.
		Vector2 position = (pose.Grip + pose.Velocity * 1.5f) / NoitaScale.Px + direction * 6f;
		if (_personalLaser?.Alive == true) {
			SetPose(_personalLaser);
			return;
		}
		_personalLaser = MakeChild(world, world.PlayerEntity(Player), "data/entities/misc/perks/personal_laser.xml", entity => {
			foreach (LuaScriptComponent script in entity.Components.OfType<LuaScriptComponent>())
				script.Enabled = false;
			foreach (NoitaEntity child in entity.Children)
				child.First<LaserEmitterBehaviour>()?.Set("is_emitting", true);
			SetPose(entity);
		});

		void SetPose(NoitaEntity entity)
		{
			entity.X = position.X;
			entity.Y = position.Y + 0.5f;
			entity.Rotation = angle;
		}
	}
}
