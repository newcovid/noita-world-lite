using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>Apply loose footing to Terraria's free item motion, after tile collision and before the final displacement.</summary>
public sealed class LooseFootingItems : ModSystem
{
	public override void Load() => On_Item.MoveInWorld += Move;
	public override void Unload() => On_Item.MoveInWorld -= Move;

	private static void Move(On_Item.orig_MoveInWorld original, Item item, float gravity, float maxFallSpeed, ref Vector2 wetVelocity, int index)
	{
		original(item, gravity, maxFallSpeed, ref wetVelocity, index);
		Vector2 motion = item.wet ? wetVelocity : item.velocity;
		if (motion.Y < 0 || LooseFootingContacts.World is not { } world) return;
		float bottom = item.position.Y + item.height;
		// A pile may settle around an item or reach the client after the item already reached the native floor.
		float lift = LooseFooting.ItemLift(world, item.position.X, bottom, item.width, item.height);
		if (lift > 0) {
			float allowed = Collision.TileCollision(item.position, new Vector2(0, -lift), item.width, item.height).Y;
			item.position.Y += Math.Clamp(allowed, -lift, 0);
		}
		else if (LooseFooting.TryLandItem(world, item.position.X, bottom, item.width, motion.X, motion.Y, out float floor))
			item.position.Y = floor - item.height;
		else
			return;
		item.velocity.Y = wetVelocity.Y = 0;
	}
}
