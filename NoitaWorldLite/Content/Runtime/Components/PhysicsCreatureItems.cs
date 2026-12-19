using System;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

public sealed partial class PhysicsAIBehaviour
{
	private bool UseHeldItem(NoitaComponent animal, NoitaEntity prey)
	{
		if (AnimalItemUse.Select(World, Entity, prey, (World.Frame + Entity.Id) % 60 == 0) is not { } selected) return false;
		animal.Set("ai_state", 18); animal.Set("ai_state_timer", World.Frame + 2);
		if (selected.Knowledge.B("is_consumed")) {
			if (selected.Item.First("ItemComponent", true) is { } data && data.I("mFramePickedUp") + 60 < World.Frame) {
				var origin = new System.Numerics.Vector2(selected.Item.X, selected.Item.Y);
				float horizontal = World.Random.Next(0, 32767) % 2 == 0 ? 80 : -80;
				World.ThrowInventoryItem(Entity, selected.Item, origin, origin + new System.Numerics.Vector2(horizontal, -80));
			}
			return true;
		}
		var world = (SpellWorld)World;
		world.EquipInventoryItem(Entity, selected.Item);
		int facing = selected.Target.X > Entity.X ? 1 : -1;
		Entity.ScaleX = MathF.Abs(Entity.ScaleX) * facing;
		if (Entity is CreatureProxy { Host: NoitaCreature host } && Entity.ScaleX != 0f)
			host.SetHeldItemFacing(facing);
		var aim = AnimalItemUse.Aim(selected.Item, selected.Target);
		Entity.First("ControlsComponent").Set("mAimingVector", new Vec2(aim.Direction.X, aim.Direction.Y));
		animal.Set("mLastFrameAttackWasDone", World.Frame);
		world.UseItemMessage(selected.Item, aim.Origin, aim.Target);
		return true;
	}
}
