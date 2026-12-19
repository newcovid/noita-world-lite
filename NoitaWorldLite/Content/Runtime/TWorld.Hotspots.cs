using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private Player AnchorPlayer(NoitaEntity entity) => entity switch {
		PlayerProxy proxy => proxy.Player,
		CastActor { PlayerActor: true, HostSlot: >= 0 } actor when IsPrivateCast && ReferenceEquals(actor.World, this) &&
			actor.HostSlot < Main.maxPlayers && Main.player[actor.HostSlot] is { active: true } player => player,
		_ => null,
	};

	// The shape, grip and animation come from the Terraria host. The private actor supplies
	// the translation, including its own changes within the isolated spell world.
	private static Vector2 AnchorTranslation(NoitaEntity entity, Player player) => entity is CastActor
		? new Vector2(entity.X, entity.Y) - NoitaScale.FromWorld(player.Center) : Vector2.Zero;

	internal Vector2 NativePlayerAnchor(NoitaEntity entity) => AnchorPlayer(entity) is { } player
		? InheritTransformBehaviour.NativePlayerPosition(player) + AnchorTranslation(entity, player)
		: new(entity.X, entity.Y);

	public override Vec2 GetHotspot(NoitaEntity entity, string tag, bool transformed, bool includeDisabled = false)
	{
		if (tag is not ("hand" or "cape_root") || AnchorPlayer(entity) is not { } holder)
			return base.GetHotspot(entity, tag, transformed, includeDisabled);
		if (tag == "cape_root") {
			// Terraria's player has no Noita cape animation. Use the upper back of its current hitbox.
			var offset = new Vec2(-holder.direction * holder.width / (4f * NoitaScale.Px), -holder.height / (4f * NoitaScale.Px));
			return transformed ? new Vec2(entity.X + offset.X, entity.Y + offset.Y) : offset;
		}
		var origin = InheritTransformBehaviour.NativePlayerPosition(holder);
		var translation = AnchorTranslation(entity, holder);
		if (WitchCostume.Sprite is { HasBodyHandHotspots: true } sprite) {
			var offset = WitchCostume.BodyHand(sprite, holder);
			return transformed ? new Vec2(origin.X + translation.X + offset.X * holder.direction,
				origin.Y + translation.Y + offset.Y * holder.gravDir) : offset;
		}
		var grip = NoitaScale.FromWorld(HeldWandLayer.GripWorld(holder, HeldWandLayer.AimAngle(holder)));
		return transformed ? new Vec2(grip.X + translation.X, grip.Y + translation.Y)
			: new Vec2((grip.X - origin.X) * holder.direction, (grip.Y - origin.Y) * holder.gravDir);
	}
}

public sealed partial class TWorld
{
	private static readonly HashSet<string> UnresolvedHotspots = new();
	public override Vec2 GetHotspot(NoitaEntity entity, string tag, bool transformed, bool includeDisabled = false)
	{
		var result = base.GetHotspot(entity, tag, transformed, includeDisabled);
		if (entity?.ComponentsOf("HotspotComponent", includeDisabled, tag).FirstOrDefault()?.S("sprite_hotspot_name").Length > 0 &&
			UnresolvedHotspots.Add(entity.FilePath + ":" + tag))
			NoitaWorldMod.Instance?.Logger.Warn($"Entity hotspot '{tag}' on '{entity.FilePath}' uses its component offset until animated sprite anchors are supported.");
		return result;
	}
}
