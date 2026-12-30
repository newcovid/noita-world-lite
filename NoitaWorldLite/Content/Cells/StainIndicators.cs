using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

public sealed class StainIndicatorLayer : PlayerDrawLayer
{
	internal static bool ReplacesContactWet(Player player)
	{
		int slot = player.FindBuffIndex(BuffID.Wet);
		if (Main.gameMenu || Main.mapFullscreen || (slot >= 0 && player.buffTime[slot] > Stains.ContactBuffFrames))
			return false;
		foreach (var glyph in Stains.HeadGlyphs(player))
			if (NoitaRuntime.Statuses?.ByIndex(glyph.StatusIndex - 1)?.Id == "WET" && Texture(glyph.StatusIndex) != null)
				return true;
		return false;
	}

	internal static string IconPath(ushort status) => NoitaRuntime.Statuses?.ByIndex(status - 1)?.UiIcon;
	internal static Texture2D Texture(ushort status) => LoadTexture(IconPath(status));

	private static Texture2D LoadTexture(string path) => path is { Length: > 0 } &&
		NoitaRuntime.Texture1x(path) is { IsLoaded: true } icon ? icon.Value : null;

	internal static Texture2D FallbackGlyph(ReadOnlySpan<HeadStainDisplay> stains, ReadOnlySpan<HeadEffectGlyph> effects, int index, out float fill)
	{
		if (index < stains.Length) {
			fill = stains[index].Fill;
			return Texture(stains[index].StatusIndex);
		}
		fill = 1f;
		return LoadTexture(HeadEffectGlyphs.IconPath(effects[index - stains.Length]));
	}

	public override Position GetDefaultPosition() => new Between(PlayerDrawLayers.Head, PlayerDrawLayers.FinchNest);

	public override bool GetDefaultVisibility(PlayerDrawSet drawInfo)
	{
		Player player = drawInfo.drawPlayer;
		return !drawInfo.headOnlyRender && drawInfo.shadow == 0 && player.active && !player.dead &&
			(uint)player.whoAmI < Main.maxPlayers && ReferenceEquals(Main.player[player.whoAmI], player) &&
			(!Stains.HeadGlyphs(player).IsEmpty || !Stains.HeadEffects(player).IsEmpty);
	}

	protected override void Draw(ref PlayerDrawSet drawInfo)
	{
		if (!StainHeadRenderer.WorldDrawOpen) return;
		Player player = drawInfo.drawPlayer;
		ReadOnlySpan<HeadStainDisplay> glyphs = Stains.HeadGlyphs(player);
		ReadOnlySpan<HeadEffectGlyph> effects = Stains.HeadEffects(player);
		int count = glyphs.Length + effects.Length;
		if (count == 0) return;
		float y = player.gravDir < 0 ? player.height + 2f * NoitaScale.Px : -StainHeadRenderer.AboveHitbox;
		Vector2 first = StainHeadRenderer.First(drawInfo.Position + new Vector2(player.width * 0.5f, y), count);
		first = CollectionVisualCompatibility.PlaceNoitaHeadRow(player, first, StainHeadRenderer.RowHeight(!glyphs.IsEmpty));
		if (StainHeadRenderer.Submit(player.whoAmI, first, glyphs, effects)) return;
		for (int i = 0; i < count; i++) {
			if (FallbackGlyph(glyphs, effects, i, out float fill) is not { } icon) continue;
			Vector2 at = first + new Vector2(i * StainHeadRenderer.Pitch, 0f) - Main.screenPosition;
			var (dim, lit) = StainHeadRenderer.Slices(icon, fill);
			if (dim.Height > 0)
				drawInfo.DrawDataCache.Add(new DrawData(icon, at, dim, StainHeadRenderer.DimTint, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None));
			if (lit.Height > 0)
				drawInfo.DrawDataCache.Add(new DrawData(icon, at + new Vector2(0f, lit.Y * NoitaScale.Px), lit,
					Color.White, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None));
		}
	}
}

public sealed partial class StainIndicatorNPC : GlobalNPC
{
	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => lateInstantiation &&
		!TWorld.IsTargetProxy(entity) && entity.ModNPC is NoitaCreature or PhysicsCreature;

	public override void PostDraw(NPC npc, SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor)
	{
		if (!StainHeadRenderer.WorldDrawOpen || !npc.active || npc.life <= 0 || npc.IsABestiaryIconDummy ||
			(uint)npc.whoAmI >= Main.maxNPCs || !ReferenceEquals(Main.npc[npc.whoAmI], npc)) return;
		ReadDrawHead(npc, out ReadOnlySpan<HeadStainDisplay> glyphs, out ReadOnlySpan<HeadEffectGlyph> effects, out Vector2? worldAnchor);
		int count = glyphs.Length + effects.Length;
		if (count == 0) return;
		Vector2 anchor = worldAnchor ?? new Vector2(StainHeadRenderer.NpcOriginX(npc), npc.Top.Y);
		anchor.Y -= StainHeadRenderer.AboveHitbox;
		Vector2 first = StainHeadRenderer.First(anchor, count);
		if (StainHeadRenderer.Submit(Main.maxPlayers + npc.whoAmI, first, glyphs, effects)) return;
		for (int i = 0; i < count; i++) {
			if (StainIndicatorLayer.FallbackGlyph(glyphs, effects, i, out float fill) is not { } icon) continue;
			Vector2 at = first + new Vector2(i * StainHeadRenderer.Pitch, 0f) - screenPos;
			var (dim, lit) = StainHeadRenderer.Slices(icon, fill);
			if (dim.Height > 0)
				spriteBatch.Draw(icon, at, dim, StainHeadRenderer.DimTint, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None, 0f);
			if (lit.Height > 0)
				spriteBatch.Draw(icon, at + new Vector2(0f, lit.Y * NoitaScale.Px), lit, Color.White, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None, 0f);
		}
	}
}

/// <summary>Native head icons in their world order, before host scene compositing.</summary>
public sealed class StainHeadRenderer : ModSystem
{
	internal const float Pitch = 6f * NoitaScale.Px, AboveHitbox = 14f * NoitaScale.Px;
	internal static readonly Color DimTint = new(140, 140, 140, 255);
	private const int StainSize = 12, EffectSize = 9, MaxTextures = 64, MaxOrigins = 512;
	internal static float RowHeight(bool stained) => (stained ? StainSize : EffectSize) * NoitaScale.Px;
	private const float EffectDepth = 3f; // Encodes the 9px size and the native full fill of 1.
	private static readonly int MaxCommands = (Main.maxPlayers + Main.maxNPCs) * (HeadStainGlyph.MaxGlyphs + HeadEffectGlyphs.MaxGlyphs);
	private readonly record struct Command(ushort Status, HeadEffectGlyph Kind, Vector2 TopLeft, float Fill);
	private readonly List<Command> _commands = new();
	private readonly HashSet<int> _submitted = new();
	private readonly Dictionary<string, Texture2D> _straight = new(StringComparer.Ordinal);
	private readonly Dictionary<string, float> _originOffsets = new(StringComparer.Ordinal);
	private static StainHeadRenderer _active;
	private Effect _shader;
	private bool _drawing;
	internal static bool WorldDrawOpen => _active?._drawing == true;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		_active = this;
		Main.OnPreDraw += BeginDraw;
		Main.OnPostDraw += EndDraw;
		byte[] code = Mod.GetFileBytes("Effects/StainHead.fxb");
		Main.QueueMainThreadAction(() => {
			if (_active != this) return;
			try { _shader = new Effect(Main.instance.GraphicsDevice, code); }
			catch (Exception error) { Mod.Logger.Warn("Native head stains are using texel rows because their shader could not load.", error); }
		});
	}

	public override void Unload()
	{
		_active = null;
		Main.OnPreDraw -= BeginDraw;
		Main.OnPostDraw -= EndDraw;
		Main.QueueMainThreadAction(() => {
			Reset();
			_shader?.Dispose();
			_shader = null;
			foreach (Texture2D texture in _straight.Values) texture.Dispose();
			_straight.Clear();
			_originOffsets.Clear();
		});
	}

	private void BeginDraw(GameTime time)
	{
		Reset();
		_drawing = !Main.gameMenu && !Main.mapFullscreen;
	}

	private void EndDraw(GameTime time) => Reset();

	private void Reset()
	{
		_drawing = false;
		_commands.Clear();
		_submitted.Clear();
	}

	internal static Vector2 First(Vector2 topCenter, int count) => topCenter - new Vector2(Pitch * (count + 1) * 0.5f, 0f);

	internal static (Rectangle Dim, Rectangle Lit) Slices(Texture2D texture, float fill)
	{
		int rows = NoitaGift.HudDimRows(texture.Bounds, texture.Height, fill);
		return (new Rectangle(0, 0, texture.Width, rows), new Rectangle(0, rows, texture.Width, texture.Height - rows));
	}

	internal static bool Submit(int actor, Vector2 first, ReadOnlySpan<HeadStainDisplay> glyphs, ReadOnlySpan<HeadEffectGlyph> effects)
	{
		if (_active is not { _drawing: true, _shader: not null } renderer || !EntitySystem.HasStainHeadStage) return false;
		if (!renderer._submitted.Add(actor)) return true;
		int count = Math.Min(glyphs.Length, HeadStainGlyph.MaxGlyphs);
		int effectCount = Math.Min(effects.Length, HeadEffectGlyphs.MaxGlyphs);
		if (renderer._commands.Count + count + effectCount > MaxCommands) return true;
		for (int i = 0; i < count; i++)
			renderer._commands.Add(new(glyphs[i].StatusIndex, default, first + new Vector2(i * Pitch, 0f), glyphs[i].Fill));
		for (int i = 0; i < effectCount; i++)
			renderer._commands.Add(new(0, effects[i], first + new Vector2((count + i) * Pitch, 0f), 1f));
		return true;
	}

	internal static float NpcOriginX(NPC npc)
	{
		if (npc.ModNPC is not NoitaCreature creature) return npc.Center.X;
		if (creature.Proxy is { } proxy) return proxy.X * NoitaScale.Px;
		if (_active is not { } renderer || string.IsNullOrEmpty(creature.File)) return npc.Center.X;
		if (!renderer._originOffsets.TryGetValue(creature.File, out float offset)) {
			offset = NpcOriginOffset(creature.File);
			if (renderer._originOffsets.Count < MaxOrigins) renderer._originOffsets.Add(creature.File, offset);
		}
		return npc.Center.X + offset;
	}

	private static float NpcOriginOffset(string file)
	{
		if (NoitaRuntime.Factory?.Xml.Load(file) is not { } definition) return 0f;
		ComponentDef hitbox = null, character = null;
		foreach (ComponentDef component in definition.Components) {
			if (component.Type == "HitboxComponent") { hitbox = component; break; }
			if (component.Type == "CharacterDataComponent") character ??= component;
		}
		hitbox ??= character;
		if (hitbox == null) return 0f;
		float min = NoitaComponent.ToFloat(hitbox.Attr("aabb_min_x", hitbox.Attr("collision_aabb_min_x", "-4")), -4f);
		float max = NoitaComponent.ToFloat(hitbox.Attr("aabb_max_x", hitbox.Attr("collision_aabb_max_x", "4")), 4f);
		return -(min + max) * (0.5f * NoitaScale.Px);
	}

	internal static void Flush()
	{
		if (_active is not { } renderer) return;
		try { renderer.Draw(); }
		finally { renderer.Reset(); }
	}

	private void Draw()
	{
		if (_shader == null || _commands.Count == 0) return;
		SpriteBatch batch = Main.spriteBatch;
		GraphicsDevice device = batch.GraphicsDevice;
		Matrix transform = Main.GameViewMatrix.TransformationMatrix;
		SpritePixelFilter.SetTransform(_shader, transform, device.Viewport);
		var coverage = ScenePostEffects.RecordStainHeadCoverage(_shader, transform);
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp, DepthStencilState.None,
			Main.Rasterizer, _shader, transform);
		try {
			foreach (Command command in _commands) {
				bool effect = command.Kind != default;
				string path = effect ? HeadEffectGlyphs.IconPath(command.Kind) : StainIndicatorLayer.IconPath(command.Status);
				if (StraightTexture(device, path, effect ? EffectSize : StainSize) is not { } texture) continue;
				if (effect)
					DrawEffect(batch, command.Kind, texture, command.TopLeft);
				else
					DrawGlyph(batch, command.Status, texture, command.TopLeft, command.Fill);
				coverage?.Add(new(texture, texture.Bounds, command.TopLeft - Main.screenPosition, 0f, Vector2.Zero,
					new Vector2(NoitaScale.Px), SpriteEffects.None, effect ? EffectDepth : command.Fill, Color.White));
			}
		}
		finally { batch.End(); }
	}

	private Texture2D StraightTexture(GraphicsDevice device, string path, int size)
	{
		if (string.IsNullOrEmpty(path)) return null;
		if (_straight.TryGetValue(path, out Texture2D texture)) return texture;
		if (_straight.Count >= MaxTextures || NoitaRuntime.Image(path) is not { } png || png.Width != size || png.Height != size) return null;
		texture = new Texture2D(device, size, size, false, SurfaceFormat.Color);
		try { texture.SetData(png.Rgba); }
		catch { texture.Dispose(); throw; }
		return _straight[path] = texture;
	}

	private void DrawGlyph(SpriteBatch batch, ushort status, Texture2D texture, Vector2 topLeft, float fill) =>
		batch.Draw(texture, topLeft - Main.screenPosition, null, Color.White, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None, fill);

	private void DrawEffect(SpriteBatch batch, HeadEffectGlyph kind, Texture2D texture, Vector2 topLeft) =>
		batch.Draw(texture, topLeft - Main.screenPosition, null, Color.White, 0f, Vector2.Zero, NoitaScale.Px, SpriteEffects.None, EffectDepth);
}
