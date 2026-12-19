using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Read-only authority sampling after TWorld.Tick. This adapter does not send or install a client view.</summary>
internal static class LateSpriteCapture
{
	internal readonly record struct InterestArea(float X, float Y, float HalfWidth, float HalfHeight)
	{
		internal bool Intersects(Bounds b) => Math.Abs(b.X - X) <= HalfWidth + b.Radius &&
			Math.Abs(b.Y - Y) <= HalfHeight + b.Radius;
		internal void Validate()
		{
			if (!float.IsFinite(X) || !float.IsFinite(Y) || !float.IsFinite(HalfWidth) || !float.IsFinite(HalfHeight) ||
				HalfWidth < 0 || HalfHeight < 0) throw new InvalidDataException("late sprite interest");
		}
	}

	internal readonly record struct Bounds(float X, float Y, float Radius);

	/// <summary>All stored values are immutable; interest selection never replays registration or filters before ordinal assignment.</summary>
	internal sealed class Frame
	{
		internal LateSpriteSnapshot Complete { get; }
		internal int EncodedBytes { get; }
		private readonly Dictionary<LateSpriteOwner, Bounds> _components;
		private readonly Dictionary<ulong, Bounds> _particles;
		internal Frame(LateSpriteSnapshot complete, Dictionary<LateSpriteOwner, Bounds> components,
			Dictionary<ulong, Bounds> particles)
		{
			Complete = complete;
			EncodedBytes = complete.Bytes;
			// Capture transfers these two maps after their final write.
			_components = components; _particles = particles;
		}

		internal LateSpriteSnapshot ForInterest(InterestArea area, uint revision,
			IEnumerable<LateSpriteRetirement> retirements = null, uint viewer = 0)
		{
			area.Validate();
			var components = Complete.Components.Where(c => area.Intersects(_components[c.Owner])).ToArray();
			var owners = components.Select(c => c.Owner).ToHashSet();
			var children = Complete.Children.Where(c => c.Fx.HasValue ? area.Intersects(_particles[c.ChildId]) : owners.Contains(c.Owner))
				.Select(c => CastMemberWriter.VisibleTo(c.Birth,viewer) ? c : c with { Birth = null }).ToArray();
			var definitions = components.Where(c => c.Colour.HasValue).Select(c => c.Colour.Value.Definition)
				.Concat(children.Where(c => c.Fx.HasValue).Select(c => c.Fx.Value.Definition)).ToHashSet();
			var gridIds = components.Where(c => c.Appearance.Stain.HasValue).Select(c => c.Appearance.Stain.Value.Grid).ToHashSet();
			var grids = Complete.StainGrids.Where(g => gridIds.Contains(g.Id)).ToArray();
			var materials = new HashSet<ushort>();
			foreach (var grid in grids)
				foreach (ushort material in grid.Pixels)
					if (material != 0) materials.Add(material);
			return new(Complete.Stream, revision, Complete.CapturedTick, Complete.SampledAt,
				Complete.Definitions.Where(d => definitions.Contains(d.Id)), components, children,
				grids, Complete.StainPalette.Where(m => materials.Contains(m.Material)), retirements);
		}
	}

	/// <summary>Call on the world owner thread after its component and effect update, using that same settled tick.</summary>
	internal static Frame Capture(TWorld world, LateSpriteStream stream, uint revision, uint capturedTick, long sampledAt)
	{
		ArgumentNullException.ThrowIfNull(world);
		if (stream.RegistryEpoch != world.LateSprites.RegistryEpoch || unchecked((uint)world.Frame) != capturedTick)
			throw new InvalidDataException("late sprite capture epoch or phase");
		if (world.LateSprites.Children.Count > LateSpriteSnapshot.MaxResources || world.Effects.Count > 4001)
			throw new InvalidDataException("late sprite authority capacity");

		var definitions = new List<LateSpriteDefinition>();
		var definitionIds = new Dictionary<LateSpriteDefinition, ushort>();
		ushort Definition(SpriteDef sprite, RectAnimation animation)
		{
			if (sprite == null || NoitaRuntime.Image(sprite.ImageFile) is not { } image)
				throw new InvalidDataException("late sprite missing image: " + sprite?.ImageFile);
			LateSpriteAnimation? anim = animation == null ? null : new(animation.Name, animation.FrameCount,
				animation.FrameWidth, animation.FrameHeight, animation.FrameWait, animation.FramesPerRow,
				animation.PosX, animation.PosY, animation.Loop, animation.ShrinkByOnePixel, animation.NextAnimation,
				animation.HasOffset, animation.OffsetX, animation.OffsetY);
			var value = new LateSpriteDefinition(0, sprite.File, sprite.ImageFile, image.Width, image.Height,
				sprite.OffsetX, sprite.OffsetY, sprite.Emissive, sprite.Additive, anim);
			if (definitionIds.TryGetValue(value, out ushort known)) return known;
			if (definitions.Count == LateSpriteSnapshot.MaxDefinitions) throw new InvalidDataException("late sprite definition capacity");
			ushort id = checked((ushort)(definitions.Count + 1));
			definitionIds.Add(value, id); definitions.Add(value with { Id = id }); return id;
		}

		var components = new List<LateSpriteComponent>();
		var grids = new List<LateSpriteStainGrid>();
		var gridIds = new Dictionary<SpriteStains, ushort>(ReferenceEqualityComparer.Instance);
		var palette = new Dictionary<ushort, LateSpriteStainMaterial>();
		var recorder = new PartRecorder();
		LateSpriteStain? Stain()
		{
			if (recorder.StainParts.Count == 0) return null;
			if (recorder.StainParts.Count != 1 || recorder.StainParts[0].Index != 0)
				throw new InvalidDataException("late sprite stain operation count");
			var stain = recorder.StainParts[0];
			if (!gridIds.TryGetValue(stain.Pixels, out ushort id)) {
				if (grids.Count == LateSpriteSnapshot.MaxResources)
					throw new InvalidDataException("late sprite stain grid capacity");
				id = checked((ushort)(grids.Count + 1));
				var frozen = new LateSpriteStainGrid(id, stain.Pixels.Width, stain.Pixels.Height, stain.Pixels.Pixels);
				foreach (ushort material in frozen.Pixels) {
					if (material == 0 || palette.ContainsKey(material)) continue;
					var rules = Cells.MatterSystem.Rules;
					if (rules == null || material >= rules.Table.Count || material >= rules.LiquidStains.Length)
						throw new InvalidDataException("late sprite missing stain material");
					palette.Add(material, new(material, rules.Table.Color[material], rules.LiquidStains[material]));
				}
				gridIds.Add(stain.Pixels, id); grids.Add(frozen);
			}
			var layout = stain.Layout;
			return new(id, new(layout.X, layout.Y, layout.Width, layout.Height,
				layout.AnchorX, layout.AnchorY, layout.HitboxX, layout.HitboxY, layout.Fade), stain.Tint, stain.Invisible);
		}
		var byComponent = new Dictionary<SpriteBehaviour, LateSpriteComponent>();
		var componentBounds = new Dictionary<LateSpriteOwner, Bounds>();
		foreach (var entity in world.Live) {
			if (!entity.Alive) continue;
			foreach (var sprite in entity.Components.OfType<SpriteBehaviour>()) {
				if (!sprite.TryCaptureColour(recorder)) continue;
				if (components.Count == LateSpriteSnapshot.MaxResources) throw new InvalidDataException("late sprite component capacity");
				ushort definition = Definition(sprite.Def, sprite.ResourceAnimation);
				if (recorder.Parts.Count > 1) throw new InvalidDataException("late sprite colour operation count");
				var state = sprite.ResourceState;
				bool colourResource = !sprite.B("fog_of_war_hole") && !sprite.Tags.Contains("ui");
				var stage = !colourResource ? LateSpriteStage.None : state.AfterScene ? LateSpriteStage.AfterScene : LateSpriteStage.World;
				LateSpriteColour? colour = null;
				if (recorder.Parts.Count == 1) {
					var p = recorder.Parts[0];
					if (p.Image != sprite.Def.ImageFile || p.Picture is not (DrawPictureKind.Ordinary or DrawPictureKind.DefaultSprite or DrawPictureKind.SmoothSprite) ||
						(p.Flags & ~(DrawPart.Lit | DrawPart.Glow)) != 0)
						throw new InvalidDataException("late sprite unsupported colour operation");
					var sampling = p.Picture == DrawPictureKind.DefaultSprite ? LateSpriteSampling.Default :
						p.Picture == DrawPictureKind.SmoothSprite ? LateSpriteSampling.Smooth : LateSpriteSampling.Ordinary;
					colour = new(definition, p.SourceX, p.SourceY, p.Width, p.Height, p.X, p.Y, p.Rotation,
						p.OriginX, p.OriginY, p.ScaleX, p.ScaleY, p.Effects, p.Tint,
						(p.Flags & DrawPart.Lit) != 0, (p.Flags & DrawPart.Glow) != 0, sampling, sprite.Depth,
						!state.AfterScene && entity.FilePath == TripEyes.EntityFile && sprite.IsAdditive);
				}
				var owner = new LateSpriteOwner(entity.Id, sprite.Id);
				var mode = colourResource ? sprite.AuthorityFlashMode : LateSpriteFlashMode.None;
				LateSpriteHit? hit = mode == LateSpriteFlashMode.SourceAlphaMask &&
					SpriteDamageFlash.TryCaptureHit(entity, capturedTick, out var acceptedHit) ? acceptedHit : null;
				var appearance = new LateSpriteAppearance(capturedTick, mode, hit, Stain());
				var component = new LateSpriteComponent(owner, state.Generation, state.AfterScene, stage,
					sprite.Enabled, state.Visible, state.Ready, colour.HasValue, sprite.LateChildId,
					appearance, colour);
				components.Add(component); byComponent.Add(sprite, component);
				var geometry = sprite.AuthorityGeometry();
				componentBounds.Add(owner, Bound(geometry.Position, geometry.Source, geometry.Origin, geometry.Scale));
			}
		}

		var effects = world.Effects.All.Where(f => f.Layer == SpriteParticleLayer.AfterScene).ToHashSet();
		var joined = new HashSet<Effects.Fx>();
		var particleBounds = new Dictionary<ulong, Bounds>();
		var children = new List<LateSpriteChild>(world.LateSprites.Children.Count);
		int ordinal = 0;
		foreach (var node in world.LateSprites.Children) {
			int globalOrdinal = ordinal++;
			if (node.Payload.Component is { } sprite) {
				if (!byComponent.TryGetValue(sprite, out var component)) {
					if (sprite.HasLateColourOwnership) throw new InvalidDataException("late sprite stale component resource");
					continue;
				}
				if (component.ChildId != node.ChildId || !component.CachedAfterScene)
					throw new InvalidDataException("late sprite component registry mismatch");
				children.Add(new(node.ChildId, globalOrdinal, component.Owner, component.Generation));
			}
			else if (node.Payload.Particle is { } fx) {
				if (!effects.Contains(fx) || fx.LateChildId != node.ChildId || !joined.Add(fx))
					throw new InvalidDataException("late sprite effect registry mismatch");
				ushort definition = Definition(fx.Sprite, fx.Anim);
				children.Add(new(node.ChildId, globalOrdinal, default, 0, Effects.CaptureState(fx, definition), fx.Stamp?.Key));
				var geometry = Effects.AuthorityGeometry(fx);
				particleBounds.Add(node.ChildId, Bound(fx.Pos, geometry.Source, geometry.Origin, geometry.Scale));
			}
			else throw new InvalidDataException("late sprite empty resource");
		}
		if (joined.Count != effects.Count) throw new InvalidDataException("late sprite unregistered effect");
		var snapshot = new LateSpriteSnapshot(stream, revision, capturedTick, sampledAt, definitions, components, children, grids, palette.Values);
		return new(snapshot, componentBounds, particleBounds);
	}

	private static Bounds Bound(Vector2 position, Rectangle source, Vector2 origin, Vector2 worldScale)
	{
		// Sum of the maximum local X/Y extents encloses every rotated corner, including hidden resources.
		float radius = Math.Max(Math.Abs(origin.X), Math.Abs(source.Width - origin.X)) * Math.Abs(worldScale.X) +
			Math.Max(Math.Abs(origin.Y), Math.Abs(source.Height - origin.Y)) * Math.Abs(worldScale.Y);
		if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(radius))
			throw new InvalidDataException("late sprite interest bounds");
		return new(position.X, position.Y, radius);
	}
}
