using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>The world emitters of a player's native transformation and return.</summary>
internal static class PolymorphTransition
{
	private const string ExitFile = "data/entities/particles/polymorph_explosion.xml";

	internal static void Enter(Player player, NoitaEntity shape, string effect)
	{
		if (TWorld.Instance is not { } world || NoitaRuntime.Statuses?[effect]?.EffectEntity is not { Length: > 0 } file ||
			world.Factory.Xml.Load(file)?.Children.FirstOrDefault(child => child.Name == "explosion") is not { } definition) return;
		PlayerProxy owner = world.PlayerEntity(player);
		var position = InheritTransformBehaviour.NativePlayerPosition(owner);
		NoitaEntity burst = world.Factory.Instantiate(world, definition, position.X, position.Y);
		shape.AddChild(burst);
		if (burst.First<InheritTransformBehaviour>() is { } inherit) inherit.FollowFromFrame = world.Frame + 1;
		ForwardBirths(burst);
		world.Activate(burst);
	}

	internal static void Exit(Player player, NoitaEntity shape)
	{
		if (TWorld.Instance is not { } world) return;
		PlayerProxy owner = world.PlayerEntity(player);
		var position = shape is { Alive: true } && shape.World == world ? new Vector2(shape.X, shape.Y)
			: InheritTransformBehaviour.NativePlayerPosition(owner);
		using var terrain = TerrainProtection.Enter(owner);
		world.SpawnRestored(ExitFile, position.X, position.Y, burst => {
			if (burst.First<ProjectileBehaviour>() is { } projectile) {
				// Its clock and world collision move the emitters. The authored blast has no output.
				projectile.Set("collide_with_entities", false);
				projectile.Set("on_lifetime_out_explode", false);
			}
			ForwardBirths(burst);
		});
	}

	private static void ForwardBirths(NoitaEntity burst)
	{
		// Send the births of these brief emitters, including the frames before a replica snapshot could reach a client.
		foreach (NoitaComponent component in burst.Components) {
			if (component is ParticleEmitterBehaviour grid) grid.ForwardParticles = true;
			else if (component is SpriteParticleEmitterBehaviour sprite) sprite.ForwardParticles = true;
		}
	}
}
