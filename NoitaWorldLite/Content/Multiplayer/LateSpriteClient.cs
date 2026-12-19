using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>One prepared colour view, pinned for all world and late passes of a draw.</summary>
internal static class LateSpriteClient
{
	private sealed record Definition(LateSpriteDefinition Value, SpriteDef Sprite, RectAnimation Animation, Texture2D Texture);
	private sealed record Offered(LateSpriteSnapshot Snapshot, long ReceivedAt);
	private sealed record Hint(LateSpriteEntityHit Hit, uint CapturedTick, long SampledAt, long ReceivedAt);
	internal sealed class Sprite
	{
		internal LateSpriteComponent State;
		internal string Image;
		internal Texture2D Texture, Mask, Stained;
		internal SpriteStains Pixels;
		internal LateSpriteStainGrid Grid;
		internal object StainKey;
		internal LateSpriteColour? Previous;
		internal long At;
		internal float Interval;
		internal bool Additive => State.Colour?.Additive == true;
		internal bool Drawable => State.Eligible && CanShow(State.Owner.EntityId);
		internal LateSpriteColour Pose(long now)
		{
			var p = State.Colour.Value;
			if (Previous is not { } previous) return p;
			float t = Math.Clamp((now - At) / Interval, 0, 1);
			return p with { X = MathHelper.Lerp(previous.X, p.X, t), Y = MathHelper.Lerp(previous.Y, p.Y, t),
				Rotation = previous.Rotation + MathHelper.WrapAngle(p.Rotation - previous.Rotation) * t };
		}
		internal DrawPart Part
		{
			get {
				var p = Pose(DrawTime);
				return new(Image, p.SourceX, p.SourceY, p.Width, p.Height, p.X, p.Y, p.Rotation, p.OriginX, p.OriginY,
					p.ScaleX, p.ScaleY, p.Effects, p.Tint, (byte)((p.Lit ? DrawPart.Lit : 0) | (p.Additive ? DrawPart.Glow : 0)),
					Picture: p.Sampling == LateSpriteSampling.Smooth ? DrawPictureKind.SmoothSprite :
					p.Sampling == LateSpriteSampling.Default ? DrawPictureKind.DefaultSprite : DrawPictureKind.Ordinary,
					Depth: p.Depth, SortKey: State.Owner.ComponentId);
			}
		}
		internal void Draw(ScreenTarget target)
		{
			if (!Drawable) return;
			var p = Pose(DrawTime);
			var at = new Vector2(p.X, p.Y);
			var origin = new Vector2(p.OriginX, p.OriginY); var scale = new Vector2(p.ScaleX, p.ScaleY);
			var source = new Rectangle(p.SourceX, p.SourceY, p.Width, p.Height);
			var texture = Texture; var tint = new Color { PackedValue = p.Tint };
			var sampling = p.Sampling; bool lit = p.Lit;
			var hit = Flash(State);
			if (hit != SpriteHitColor.None && Mask != null) {
				texture = Mask; tint = hit == SpriteHitColor.Red ? Color.Red : Color.White;
				lit = false; sampling = LateSpriteSampling.Default;
			}
			else if (Stained != null && State.Appearance.Stain is { } stain) {
				texture = Stained; source = texture.Bounds; tint = new Color { PackedValue = stain.BaseTint };
			}
			if (sampling == LateSpriteSampling.Smooth)
				target.SmoothSprite(Image, texture, source, at, p.Rotation, origin, scale, (SpriteEffects)p.Effects, tint, lit);
			else if (sampling == LateSpriteSampling.Default)
				target.DefaultSprite(Image, texture, source, at, p.Rotation, origin, scale, (SpriteEffects)p.Effects, tint, lit, p.NativeCoverage);
			else target.Image(Image, texture, source, at, p.Rotation, origin, scale, (SpriteEffects)p.Effects, tint, lit);
		}
	}

	private sealed class Particle(Effects.Fx fx, int delay, int remaining)
	{
		internal readonly Effects.Fx Fx = fx;
		private bool _claimed;
		internal bool Drawable {
			get {
				if (!Alive || Fx.Delay > 0) return false;
				if (!_claimed && Fx.Stamp is { } stamp) { stamp.Hidden = !CastPredictionBridge.FormalLate(stamp); _claimed = true; }
				return Fx.Stamp?.Hidden != true;
			}
		}
		internal readonly long UntilDeath = (long)delay + Math.Max(1, remaining);
		internal long Steps;
		internal bool Alive = true;
		internal void Step() { if (Alive) { Alive = Effects.Step(Fx); Steps++; } }
	}
	private sealed class View(LateSpriteSnapshot snapshot, long receivedAt)
	{
		internal readonly LateSpriteSnapshot Snapshot = snapshot;
		internal readonly long ReceivedAt = receivedAt;
		internal readonly Dictionary<LateSpriteOwner, Sprite> Sprites = new();
		internal readonly List<(Sprite Sprite, Particle Particle)> Children = new();
		internal readonly List<Particle> Particles = new();
		internal readonly HashSet<object> StainKeys = new();
		internal SpriteStainRenderer.Palette Palette;
		internal long At;
	}
	private sealed class Preparation(Offered input)
	{
		internal readonly View View = new(input.Snapshot, input.ReceivedAt);
		private readonly Dictionary<ushort, Definition> _definitions = new();
		private readonly Dictionary<ushort, LateSpriteStainGrid> _grids = input.Snapshot.StainGrids.ToDictionary(g => g.Id);
		private int _definition, _component, _child, _particle;
		private int _pendingDefinition = -1, _pendingMaskComponent = -1;
		internal bool Advance(long deadline, long now)
		{
			var snapshot = View.Snapshot;
			View.Palette ??= _view != null && _view.Snapshot.StainPalette.SequenceEqual(snapshot.StainPalette)
				? _view.Palette : new(snapshot.StainPalette);
			long waitReserve = Stopwatch.Frequency / 2000;
			while (_definition < snapshot.Definitions.Count) {
				var d = snapshot.Definitions[_definition];
				if (NoitaRuntime.Image(d.Image) is not { } image || image.Width != d.ImageWidth || image.Height != d.ImageHeight)
					throw new InvalidDataException("late sprite installed image differs");
				var asset = NoitaRuntime.Texture1x(d.Image);
				if (asset == null) throw new InvalidDataException("late sprite texture unavailable");
				if (!asset.IsLoaded) {
					for (int ahead = _definition + 1; ahead < snapshot.Definitions.Count && Stopwatch.GetTimestamp() < deadline; ahead++)
						NoitaRuntime.Texture1x(snapshot.Definitions[ahead].Image);
					if (_pendingDefinition != _definition || Stopwatch.GetTimestamp() + waitReserve >= deadline) {
						_pendingDefinition = _definition;
						return false;
					}
					asset.Wait?.Invoke();
					if (!asset.IsLoaded) return false;
				}
				_pendingDefinition = -1;
				var sprite = new SpriteDef { File = d.File, ImageFile = d.Image, OffsetX = d.OffsetX, OffsetY = d.OffsetY,
					Emissive = d.Emissive, Additive = d.Additive, DefaultAnimation = d.Animation?.Name ?? "" };
				RectAnimation animation = d.Animation is { } a ? new() { Name = a.Name, FrameCount = a.FrameCount,
					FrameWidth = a.FrameWidth, FrameHeight = a.FrameHeight, FrameWait = a.FrameWait, FramesPerRow = a.FramesPerRow,
					PosX = a.PosX, PosY = a.PosY, Loop = a.Loop, ShrinkByOnePixel = a.ShrinkByOnePixel,
					NextAnimation = a.NextAnimation, HasOffset = a.HasOffset, OffsetX = a.OffsetX, OffsetY = a.OffsetY } : null;
				if (animation != null) sprite.Animations.Add(animation.Name, animation);
				_definitions.Add(d.Id, new(d, sprite, animation, asset.Value)); _definition++;
				if (Stopwatch.GetTimestamp() >= deadline) return false;
			}
			while (_component < snapshot.Components.Count) {
				var state = snapshot.Components[_component];
				var sprite = new Sprite { State = state };
				if (state.Colour is { } p) {
					var definition = _definitions[p.Definition]; sprite.Image = definition.Value.Image; sprite.Texture = definition.Texture;
					if (state.Appearance.FlashMode == LateSpriteFlashMode.SourceAlphaMask) {
						var mask = SpriteDamageFlash.PrepareMask(sprite.Image);
						if (mask == null) throw new InvalidDataException("late sprite mask unavailable");
						if (!mask.IsLoaded) {
							if (_pendingMaskComponent != _component || Stopwatch.GetTimestamp() + waitReserve >= deadline) {
								_pendingMaskComponent = _component;
								return false;
							}
							mask.Wait?.Invoke();
							if (!mask.IsLoaded) return false;
						}
						_pendingMaskComponent = -1;
						sprite.Mask = mask.Value;
					}
					if (state.Appearance.Stain is { } stain) {
						sprite.Grid = _grids[stain.Grid];
						Sprite old = null; _view?.Sprites.TryGetValue(state.Owner, out old);
						if (old?.Grid is { } previous && previous.Width == sprite.Grid.Width && previous.Height == sprite.Grid.Height &&
							previous.Pixels.SequenceEqual(sprite.Grid.Pixels)) sprite.Pixels = old.Pixels;
						else sprite.Pixels = SpriteStains.FromPixels(sprite.Grid.Width, sprite.Grid.Height, sprite.Grid.Pixels);
						if (old != null && old.Pixels == sprite.Pixels && old.Image == sprite.Image && old.Stained != null &&
							_view.Palette == View.Palette && old.State.Appearance.Stain?.Layout == stain.Layout &&
							old.State.Appearance.Stain?.Invisible == stain.Invisible && old.State.Colour is { } before &&
							before.SourceX == p.SourceX && before.SourceY == p.SourceY && before.Width == p.Width && before.Height == p.Height) {
							sprite.Stained = old.Stained; sprite.StainKey = old.StainKey;
						}
						else {
							var layout = stain.Layout; sprite.StainKey = new object(); View.StainKeys.Add(sprite.StainKey);
							sprite.Stained = SpriteStainRenderer.SnapshotFrame(sprite.StainKey, sprite.Image,
								new(p.SourceX, p.SourceY, p.Width, p.Height), sprite.Pixels, 1,
								new(layout.X, layout.Y, layout.Width, layout.Height, layout.AnchorX, layout.AnchorY, layout.HitboxX, layout.HitboxY, layout.Fade),
								stain.Invisible, View.Palette);
						}
					}
				}
				View.Sprites.Add(state.Owner, sprite); _component++;
				if (Stopwatch.GetTimestamp() >= deadline) return false;
			}
			while (_child < snapshot.Children.Count) {
				var child = snapshot.Children[_child++];
				if (child.Fx is { } f) {
					var definition = _definitions[f.Definition];
					var particle = new Particle(Effects.RestorePlayback(f, definition.Sprite, definition.Animation), f.Delay, f.Lifetime - f.Age);
					if (child.Birth is { } birth) particle.Fx.Stamp = new(birth);
					View.Particles.Add(particle); View.Children.Add((null, particle));
				}
				else View.Children.Add((View.Sprites[child.Owner], null));
				if (Stopwatch.GetTimestamp() >= deadline) return false;
			}
			long target = Elapsed(snapshot.SampledAt, View.ReceivedAt, now, WorldReplication.ServerTime(now));
			while (_particle < View.Particles.Count) {
				var particle = View.Particles[_particle];
				if (target >= particle.UntilDeath) particle.Alive = false;
				while (particle.Alive && particle.Steps < target) {
					particle.Step();
					if (Stopwatch.GetTimestamp() >= deadline) return false;
				}
				_particle++;
			}
			_particle = 0;
			return View.Particles.All(p => !p.Alive || p.Steps >= target);
		}
	}

	private static NetworkPeer _peer;
	private static LateSpriteStream _stream;
	private static View _view, _pinned;
	private static Offered _latest;
	private static Preparation _preparing;
	private static readonly Dictionary<int, Hint> Ledger = new();
	private static readonly List<(LateSpriteHitBatch Batch, long ReceivedAt)> IncomingHits = new();
	private static readonly HashSet<int> Suppressed = new();
	private static readonly HashSet<object> Retire = new();
	private static readonly HashSet<string> Warnings = new(StringComparer.Ordinal);
	private static bool _drawing;
	private static long _drawAt;
	private static double _drawServerAt;
	private static uint _updated = uint.MaxValue;
	internal static uint Revision => _view?.Snapshot.Revision ?? 0;
	internal static uint CapturedTick => _view?.Snapshot.CapturedTick ?? 0;
	internal static int Resources => _view?.Sprites.Count + _view?.Particles.Count ?? 0;
	private static View Drawing => _peer == NetworkSession.Client ? (_drawing ? _pinned : _view) : null;
	private static long DrawTime => _drawing ? _drawAt : Environment.TickCount64;
	private static bool CanShow(int entity) => _drawing ? !Suppressed.Contains(entity) : !CastPredictionBridge.OwnsPresentation(entity);

	internal static void Clear() => Main.QueueMainThreadAction(() => {
		RetireView(_view, null); if (_preparing != null) RetireView(_preparing.View, null);
		_peer = null; _view = _pinned = null; _latest = null; _preparing = null;
		Ledger.Clear(); IncomingHits.Clear(); Suppressed.Clear(); Warnings.Clear(); _drawing = false; _updated = uint.MaxValue; Release();
	});
	internal static void BeginStream(NetworkPeer peer, LateSpriteStream stream)
	{
		_peer = peer; _stream = stream;
	}
	internal static void Offer(NetworkPeer peer, LateSpriteSnapshot snapshot, long receivedAt)
	{
		if (peer != _peer || snapshot.Stream != _stream || snapshot.Revision <= (_view?.Snapshot.Revision ?? 0)) return;
		_latest = new(snapshot, receivedAt);
	}
	internal static void Hits(NetworkPeer peer, LateSpriteHitBatch batch)
	{
		if (peer == _peer && batch.Stream == _stream && IncomingHits.Count < 4) IncomingHits.Add((batch, Environment.TickCount64));
	}

	private static long Elapsed(long sampledAt, long receivedAt, long now, double serverNow) =>
		(long)Math.Clamp(Math.Floor(Math.Max(0, double.IsNaN(serverNow) ? now - receivedAt : serverNow - sampledAt) * 0.06), 0, int.MaxValue);
	internal static void Update()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || _drawing || _peer != NetworkSession.Client || _updated == Main.GameUpdateCount) return;
		_updated = Main.GameUpdateCount;
		long now = Environment.TickCount64;
		Touch(_view); if (_preparing != null) Touch(_preparing.View);
		foreach (var incoming in IncomingHits)
			foreach (var hit in incoming.Batch.Hits) {
				if (Ledger.TryGetValue(hit.Entity, out var old) && unchecked((int)(hit.HitTick - old.Hit.HitTick)) <= 0) continue;
				if (Ledger.Count < LateSpriteSnapshot.MaxResources || Ledger.ContainsKey(hit.Entity))
					Ledger[hit.Entity] = new(hit, incoming.Batch.CapturedTick, incoming.Batch.SampledAt, incoming.ReceivedAt);
			}
		IncomingHits.Clear();
		foreach (var id in Ledger.Where(p => now - p.Value.ReceivedAt > 1000).Select(p => p.Key).ToArray()) Ledger.Remove(id);
		if (_view != null) foreach (var particle in _view.Particles) particle.Step();
		if (_preparing == null && _latest != null) { _preparing = new(_latest); _latest = null; }
		if (_preparing == null) return;
		try {
			long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
			if (!_preparing.Advance(deadline, now)) return;
			var next = _preparing.View;
			float interval = Math.Clamp(now - (_view?.At ?? now - 33), 16, 200);
			foreach (var sprite in next.Sprites.Values) {
				sprite.At = now; sprite.Interval = interval;
				if (_view?.Sprites.TryGetValue(sprite.State.Owner, out var previous) == true && previous.State.Eligible && sprite.State.Eligible &&
					previous.State.Generation == sprite.State.Generation && previous.State.Stage == sprite.State.Stage && previous.Image == sprite.Image)
					sprite.Previous = previous.Pose(now);
			}
			foreach (var group in next.Sprites.Values.Where(s => s.State.Eligible).GroupBy(s => s.State.Owner.EntityId)) {
				if (_view?.Sprites.Values.Any(s => s.State.Owner.EntityId == group.Key && s.State.Eligible) == true) continue;
				var p = group.First().Pose(now);
				CastPredictionBridge.Arrived(group.Key, new Vector2(p.X, p.Y));
			}
			if (_view != null) foreach (int entity in _view.Sprites.Keys.Select(o => o.EntityId).Distinct())
				if (!next.Sprites.Keys.Any(o => o.EntityId == entity) && !EntityReplica.HasColour(entity)) CastPredictionBridge.Gone(entity);
			next.At = now; RetireView(_view, next); _view = next; _preparing = null; LateSpriteReplica.Committed++;
			CastPredictionBridge.LateColourCommitted(next.Snapshot.CapturedTick);
			Release();
		}
		catch (Exception error) {
			if (_preparing != null) RetireView(_preparing.View, _view);
			_preparing = null; Release();
			if (Warnings.Add(error.Message)) NoitaWorldMod.Instance.Logger.Warn("Late sprite preparation retained its previous complete view.", error);
		}
	}

	internal static void BeginDraw()
	{
		_pinned = _view; _drawing = true; _drawAt = Environment.TickCount64; _drawServerAt = WorldReplication.ServerTime(_drawAt);
		Suppressed.Clear();
		if (_pinned != null) foreach (var owner in _pinned.Sprites.Keys)
			if (CastPredictionBridge.OwnsPresentation(owner.EntityId)) Suppressed.Add(owner.EntityId);
	}
	internal static void EndDraw() { _drawing = false; _pinned = null; Release(); }
	// Tests can follow the prepared authoritative look even while the owner draws its private copy.
	internal static (uint Tick, float X, float Y) ReceivedPose(int entity)
	{
		if (_view is { } view)
			foreach (var sprite in view.Sprites.Values)
				if (sprite.State.Owner.EntityId == entity && sprite.State.Eligible && sprite.State.Colour is { } colour)
					return (view.Snapshot.CapturedTick, colour.X, colour.Y);
		return default;
	}

	internal static bool HasAfterScene => Drawing?.Children.Any(c => c.Sprite?.Drawable == true || c.Particle?.Drawable == true) == true;
	internal static IEnumerable<Sprite> WorldSprites(bool rear) => Drawing?.Sprites.Values.Where(s => s.Drawable &&
		(s.State.Stage == LateSpriteStage.World || !EntitySystem.HasAfterSceneStage && s.State.Stage == LateSpriteStage.AfterScene) &&
		(EntitySystem.HasGridRearStage && s.State.Colour.Value.Depth > 0) == rear) ?? Enumerable.Empty<Sprite>();
	internal static void Collect(List<LateSpriteResources.Resource> result)
	{
		if (Drawing is not { } view) return;
		foreach (var child in view.Children) {
			if (child.Sprite is { Drawable: true } sprite) result.Add(new(null, null, sprite));
			else if (child.Particle is { Drawable: true } particle) result.Add(new(null, particle.Fx));
		}
	}
	private static SpriteHitColor Flash(LateSpriteComponent sprite)
	{
		if (sprite.Appearance.FlashMode != LateSpriteFlashMode.SourceAlphaMask || Drawing is not { } view) return SpriteHitColor.None;
		long now = DrawTime; double server = _drawing ? _drawServerAt : WorldReplication.ServerTime(now);
		if (double.IsNaN(server)) return SpriteHitColor.None;
		// An accepted hit may follow this sample within the same authority update.
		if (Ledger.TryGetValue(sprite.Owner.EntityId, out var hint) && unchecked((int)(hint.Hit.HitTick - sprite.Appearance.ObservedThroughTick)) >= 0 &&
			unchecked(hint.CapturedTick - hint.Hit.HitTick) + Elapsed(hint.SampledAt, hint.ReceivedAt, now, server) < EntitySpriteFlashBatch.Lifetime)
			return hint.Hit.Colour;
		return sprite.Appearance.Hit is { } hit &&
			unchecked(view.Snapshot.CapturedTick - hit.HitTick) + Elapsed(view.Snapshot.SampledAt, view.ReceivedAt, now, server) < EntitySpriteFlashBatch.Lifetime
			? hit.Colour : SpriteHitColor.None;
	}
	private static void RetireView(View old, View keep)
	{
		if (old == null) return;
		var retained = keep?.Sprites.Values.Where(s => s.StainKey != null).Select(s => s.StainKey).ToHashSet();
		foreach (var sprite in old.Sprites.Values)
			if (sprite.StainKey != null && retained?.Contains(sprite.StainKey) != true) Retire.Add(sprite.StainKey);
		foreach (var key in old.StainKeys)
			if (retained?.Contains(key) != true) Retire.Add(key);
	}
	private static void Touch(View view)
	{
		if (view == null) return;
		foreach (var sprite in view.Sprites.Values) SpriteStainRenderer.TouchRemoteFrame(sprite.StainKey);
	}
	private static void Release()
	{
		if (_drawing) return;
		foreach (object key in Retire) SpriteStainRenderer.RetireRemoteFrame(key);
		Retire.Clear();
	}
}

public sealed class LateSpriteClientSystem : ModSystem
{
	public override void PostUpdateEverything() => LateSpriteClient.Update();
}
