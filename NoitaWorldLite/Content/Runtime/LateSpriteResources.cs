using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

/// <summary>The actual late resources of one world, including resources that currently submit no colour.</summary>
internal sealed class LateSpriteResources
{
	internal readonly record struct Resource(SpriteBehaviour Component, Effects.Fx Particle, Multiplayer.LateSpriteClient.Sprite Managed = null)
	{
		internal bool Additive => Managed?.Additive ?? Component?.IsAdditive ?? Particle.Additive;
		internal bool Drawable => Managed?.Drawable ?? (Component != null ? Component.CanDrawLateColour :
			Particle.Stamp?.Hidden != true && Particle.Delay <= 0 && Particle.Sprite != null);
	}

	internal LateSpriteChildren<Resource> Children { get; } = new();
	internal Guid RegistryEpoch { get; } = Guid.NewGuid();

	internal ulong Insert(SpriteBehaviour component, float depth) =>
		Children.Insert(depth == -1f ? -1 : (int)depth, new(component, null));

	internal ulong Append(Effects.Fx particle) => Children.Append(new(null, particle));
	internal void Remove(ulong childId) { if (childId != 0) Children.Remove(childId); }

	internal bool HasDrawable
	{
		get {
			foreach (var child in Children)
				if (child.Payload.Drawable) return true;
			return false;
		}
	}

	internal void Collect(List<Resource> result)
	{
		foreach (var child in Children)
			if (child.Payload.Drawable) result.Add(child.Payload);
	}
}

public abstract partial class SpellWorld
{
	internal LateSpriteResources LateSprites { get; } = new();
}
