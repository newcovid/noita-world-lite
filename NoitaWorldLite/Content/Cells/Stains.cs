using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.UI;
using NoitaWorld.Core;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Noita's stains on players and on creatures whose entity has a SpriteStainsComponent (sprite stains pass and
/// status effect data pass). The character's hitbox in Noita pixels stands for its sprite: on its update frames
/// each pixel over matter that stains takes it, a moving character shakes stains off, and a status is on while the
/// pixels stained for it make up 0.15 or more. An on status keeps its effect entity's effects; a polymorphing one
/// wipes its stains and gives its effect once.
/// </summary>
public sealed class Stains : ModSystem
{
	private sealed class SegmentStain(NoitaComponent settings, SpriteDef definition, SpriteStainLayout layout, SpriteStains pixels)
	{
		internal readonly NoitaComponent Settings = settings;
		internal readonly SpriteDef Definition = definition;
		internal readonly SpriteStainLayout Layout = layout;
		internal readonly SpriteStains Pixels = pixels;
		private uint _visibleRevision;
		private bool _visible;

		internal bool Visible {
			get {
				if (_visibleRevision != Pixels.Revision) {
					_visibleRevision = Pixels.Revision;
					_visible = Pixels.Stained > 0;
				}
				return _visible;
			}
		}
	}

	private sealed class State
	{
		public SpriteStains Pixels;
		public SpriteBehaviour ReferenceSprite;
		public float[] Values;
		public bool[] On;
		public float[] HudValues;
		public HeadStainList Head;
		public BodyDrunkBubbles DrunkBubbles;
		public NoitaEntity CharmHolder, RegenerationHolder;
		public bool HasVisualStains;
		public bool RevealsInvisibility;
		public Vector2 Last;
		public Dictionary<SpriteBehaviour, SegmentStain> Segments;
		/// <summary>The entity it belongs to: an NPC slot is reused by the next creature.</summary>
		public NoitaEntity Owner;
	}

	private static readonly Dictionary<int, State> Players = new(), Npcs = new();
	private static readonly Dictionary<int, State> Shapes = new();
	private static StainRules _rules;
	private static StainState _pendingHudStains;
	private static float[] _remoteRaw, _remoteShown;
	private static HeadStainList _ownerHead;
	internal const int ContactBuffFrames = 2;
	private static readonly string[] DelayedHudStatuses = [
		"WET", "OILED", "BLOODY", "SLIMY", "JARATE", "ALCOHOLIC", "MOVEMENT_FASTER_2X", "FASTER_LEVITATION",
		.. StainToolbar.Statuses,
	];
	private static readonly (float Raw, float Smoothed)?[] PreviousHud = new (float, float)?[DelayedHudStatuses.Length];
	private static uint _delayedHudFrame;
	internal static long DripsEmitted { get; private set; }
	internal static ulong LastDripFrame { get; private set; }

	/// <summary>The status values of a player's stains (tests).</summary>
	public static float Value(Player p, string status)
	{
		if (_rules == null && MatterSystem.Rules != null && NoitaRuntime.Statuses != null)
			_rules = new StainRules(MatterSystem.Rules, NoitaRuntime.Statuses);
		if (_rules == null)
			return 0;
		float[] values = Players.TryGetValue(p.whoAmI, out State s) ? s.Values :
			Main.netMode == NetmodeID.MultiplayerClient && p.whoAmI == Main.myPlayer ? p.GetModPlayer<StainPlayer>().Values(_rules) : null;
		if (values == null) return 0;
		int idx = _rules.IndexOf(status);
		return (uint)idx < (uint)values.Length ? values[idx] : 0;
	}

	internal static (float Raw, float Smoothed)? HudValues(Player player, string status)
	{
		if (player.dead || _rules == null)
			return null;
		float[] raw, shown;
		if (Main.netMode == NetmodeID.MultiplayerClient && player.whoAmI == Main.myPlayer) {
			raw = _remoteRaw; shown = _remoteShown;
		}
		else if (Players.TryGetValue(player.whoAmI, out State state)) {
			raw = state.Values; shown = state.HudValues;
		}
		else return null;
		if (shown == null) return null;
		int idx = _rules.IndexOf(status);
		return (uint)idx < (uint)shown.Length ? (raw[idx], shown[idx]) : null;
	}

	internal static float? HudFill((float Raw, float Smoothed)? values) => values is { Raw: >= SpriteStains.On } active
		? Math.Clamp((active.Smoothed - SpriteStains.On) / (1f - SpriteStains.On), 0f, 1f)
		: null;

	internal static float? DelayedHudFill(Player player, string status) => HudFill(DelayedHudValues(player, status));

	internal static (float Raw, float Smoothed)? DelayedHudValues(Player player, string status)
	{
		if (player.dead || player.whoAmI != Main.myPlayer || _delayedHudFrame != Main.GameUpdateCount)
			return null;
		int index = Array.IndexOf(DelayedHudStatuses, status);
		return index >= 0 ? PreviousHud[index] : null;
	}

	public override void PostSetupContent()
	{
		if (Main.dedServ) return;
		foreach (string status in DelayedHudStatuses)
			if (NoitaRuntime.Statuses?[status]?.UiIcon is { Length: > 0 } path)
				_ = NoitaRuntime.Texture2x(path);
	}

	private static void CaptureDelayedHud(Player player)
	{
		// The stock toolbar draws the preceding stain update. Overhead glyphs use the current one.
		_delayedHudFrame = Main.GameUpdateCount;
		for (int i = 0; i < DelayedHudStatuses.Length; i++)
			PreviousHud[i] = HudValues(player, DelayedHudStatuses[i]);
	}

	private static void RefreshHudStatusBuffs(Player player)
	{
		NativeStainStatusBuff.Refresh<NativeBloodyStatusBuff>(player);
		NativeStainStatusBuff.Refresh<NativeJarateStatusBuff>(player);
		NativeStainStatusBuff.Refresh<NativeAlcoholicStatusBuff>(player, player.HasBuff(BuffID.Confused));
		NativeStainStatusBuff.Refresh<NativeMovementStatusBuff>(player);
		NativeStainStatusBuff.Refresh<NativeLevitationStatusBuff>(player);
		NoitaEffectsBuff.Refresh(player);
	}

	internal static void ReceiveHudStains(StainState stains) => _pendingHudStains = stains;

	private static void ClearRemoteHud()
	{
		_pendingHudStains = null;
		_remoteRaw = _remoteShown = null;
		_ownerHead = null;
	}

	private static void UpdateRemoteHud()
	{
		if (Main.LocalPlayer.dead) {
			ClearRemoteHud();
			return;
		}
		if (_pendingHudStains is { } stains && MatterSystem.Rules is { } materials && NoitaRuntime.Statuses is { } statuses) {
			_rules ??= new StainRules(materials, statuses);
			_remoteRaw ??= new float[_rules.Statuses.Count];
			_remoteShown ??= new float[_rules.Statuses.Count];
			if (stains.Materials.Length == 0) Array.Clear(_remoteRaw);
			else SpriteStains.Load(stains.Width, stains.Height, stains.Materials, materials.Id).Effects(_rules, _remoteRaw);
			_pendingHudStains = null;
		}
		if (_remoteShown != null)
			UpdateHead(_remoteRaw, _remoteShown, player: true, ref _ownerHead);
	}

	private static void UpdateHead(float[] raw, float[] shown, bool player, ref HeadStainList head)
	{
		Span<HeadStainGlyph> glyphs = stackalloc HeadStainGlyph[HeadStainGlyph.MaxGlyphs];
		Span<HeadStainDisplay> display = stackalloc HeadStainDisplay[HeadStainGlyph.MaxGlyphs];
		int count = 0;
		// Native world glyphs use the current eased amount and registration order, including between contact updates.
		for (int i = 0; i < raw.Length; i++) {
			shown[i] += (raw[i] - shown[i]) * (5f * NoitaScale.Dt);
			if (raw[i] < SpriteStains.On || count >= glyphs.Length || _rules.Statuses[i] is not { UiIcon.Length: > 0 } status ||
				(!player && status.Id == "INVISIBILITY")) continue;
			ushort id = checked((ushort)(i + 1));
			glyphs[count] = HeadStainGlyph.FromAmounts(id, raw[i], shown[i]);
			display[count++] = new(id, HeadStainList.Fill(shown[i]));
		}
		if (head != null || count > 0) (head ??= new()).Update(glyphs[..count], display[..count]);
	}

	/// <summary>The same stain quantities used by native burning, including non-player characters.</summary>
	public static float Value(NoitaEntity entity, string status)
	{
		if (_rules == null || StateOf(entity) is not { } s) return 0;
		int idx = _rules.IndexOf(status);
		return (uint)idx < (uint)s.Values.Length ? s.Values[idx] : 0;
	}

	internal static ReadOnlySpan<float> ConditionCoverage(NoitaEntity entity) => StateOf(entity)?.Values;

	/// <summary>Thresholds consumed by DamageModel burning. Read the same material stain state for actor sampling and live payment.</summary>
	internal static (bool Protects, bool Oiled) FireLayers(NoitaEntity entity)
	{
		bool hostOiled = TerrariaStatusSync.HasHostOiled(entity);
		if (_rules == null || StateOf(entity) is not { } state) return (false, hostOiled);
		bool protects = false;
		int[] protecting = _rules.FireProtectingIndices;
		for (int i = 0; i < protecting.Length; i++) {
			if (state.Values[protecting[i]] >= .15f) {
				protects = true;
				break;
			}
		}
		bool oiled = hostOiled || (_rules.OiledIndex >= 0 && state.Values[_rules.OiledIndex] >= .15f);
		return (protects, oiled);
	}

	private static State StateOf(NoitaEntity entity)
	{
		State state = entity switch {
			PlayerProxy p => Players.GetValueOrDefault(p.Player.whoAmI),
			NpcProxy n => NpcVisualState(n),
			_ => null,
		};
		return state?.Owner == entity ? state : null;
	}

	internal static bool UsesReference(NpcProxy owner, SpriteBehaviour sprite) => NpcVisualState(owner)?.ReferenceSprite == sprite;

	internal static void AddRandom(NoitaEntity entity, ushort material, int count, ref uint random)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || count <= 0 || material == 0 ||
			MatterSystem.Rules is not { } materials || NoitaRuntime.Statuses is not { } statuses) return;
		_rules ??= new StainRules(materials, statuses);
		if (material >= _rules.Stains.Length || _rules.Stains[material] == 0) return;
		State state;
		if (entity is PlayerProxy player) {
			var p = player.Player;
			state = Ensure(Players, p.whoAmI, p.Hitbox, p.Center, true, player);
		} else if (entity is NpcProxy npc && entity.First("SpriteStainsComponent") != null) {
			var n = npc.Npc;
			var states = n.ModNPC is Creatures.NoitaCreature { PuppetOf: >= 0 } ? Shapes : Npcs;
			state = Ensure(states, n.whoAmI, n.Hitbox, n.Center, false, npc);
			if (state.ReferenceSprite == null) return;
		} else return;
		uint previous = state.Pixels.Revision;
		state.Pixels.Add(material, count, ref random, _rules.Stains[material]);
		if (state.Pixels.Revision != previous) state.HasVisualStains = true;
	}

	private static void BindReference(State state, bool restored)
	{
		if (state.Owner is not NpcProxy npc || npc.First("SpriteStainsComponent") is not { } settings) return;
		var sprite = SpriteStainRenderer.SelectedSprite(npc, settings);
		if (!SpriteStainRenderer.TryStainSurface(sprite, out var bounds, out var mask)) return;
		if (restored && (state.Pixels.Width != bounds.Width || state.Pixels.Height != bounds.Height)) return;
		if (!restored) state.Pixels = new SpriteStains(bounds.Width, bounds.Height);
		state.Pixels.SetReference(mask, 0, 0);
		state.ReferenceSprite = sprite;
	}

	private static State Ensure(Dictionary<int, State> states, int key, Rectangle hitbox, Vector2 center, bool player, NoitaEntity proxy)
	{
		if (states.TryGetValue(key, out State state) && state.Owner == proxy) return state;
		state = new State { Values = new float[_rules.Statuses.Count], On = new bool[_rules.Statuses.Count], Last = center, Owner = proxy };
		BindReference(state, restored: false);
		if (state.Pixels == null) {
			const int px = WorldScale.WorldPixelsPerNoitaPixel;
			int w = Math.Max(1, (hitbox.Width + px - 1) / px), h = Math.Max(1, (hitbox.Height + px - 1) / px);
			state.Pixels = player ? Main.player[key].GetModPlayer<StainPlayer>().Pixels(w, h) : new SpriteStains(w, h);
		}
		state.HasVisualStains = state.Pixels.Stained > 0;
		state.Pixels.Effects(_rules, state.Values);
		return states[key] = state;
	}

	internal static int IgnitionFrames(NoitaEntity entity)
	{
		// The native pass applies these overrides in order. Effect enum 46 is PROTECTION_FIRE.
		bool protection = entity switch {
			PlayerProxy p => p.Player.GetModPlayer<NoitaEffectsPlayer>().Has("PROTECTION_FIRE"),
			NpcProxy n => n.Npc.GetGlobalNPC<NoitaEffectsNPC>().Has(n, "PROTECTION_FIRE"),
			_ => Electric.HasEffect(entity, "PROTECTION_FIRE"),
		};
		if (protection) return NpcControlPolicy.ProtectedFireIgnitionFrames;
		if (TerrariaStatusSync.HasHostOiled(entity)) return NpcControlPolicy.OiledIgnitionFrames;
		if (_rules == null || StateOf(entity) is not { } state) return NpcControlPolicy.DefaultIgnitionFrames;
		bool alcoholic = false, protectedStain = false;
		for (int i = 0; i < _rules.Statuses.Count; i++) {
			if (state.Values[i] < SpriteStains.On) continue;
			var status = _rules.Statuses[i];
			if (status.Id == "OILED") return NpcControlPolicy.OiledIgnitionFrames;
			if (status.Id == "ALCOHOLIC") alcoholic = true;
			protectedStain |= status.ProtectsFromFire;
		}
		return NpcControlPolicy.IgnitionDurationFrames(fireProtected: false, oiled: false, alcoholic, protectedStain);
	}

	/// <summary>Stained pixels of a player (tests).</summary>
	public static int StainedPixels(Player p) => Players.TryGetValue(p.whoAmI, out State s) ? s.Pixels.Stained : 0;

	private static State NpcVisualState(NpcProxy proxy)
	{
		var states = proxy.Npc.ModNPC is Creatures.NoitaCreature { PuppetOf: >= 0 } ? Shapes : Npcs;
		return states.GetValueOrDefault(proxy.Npc.whoAmI) is { } state && state.Owner == proxy ? state : null;
	}

	internal static bool HasStainedPixels(NpcProxy proxy) => NpcVisualState(proxy)?.Pixels.Stained > 0;

	internal static bool RevealsInvisibleSprite(NpcProxy proxy) =>
		Npcs.TryGetValue(proxy.Npc.whoAmI, out State s) && s.Owner == proxy && s.RevealsInvisibility;

	internal static bool RevealsInvisibleSprite(Player player) =>
		PlayerState(player)?.RevealsInvisibility == true;

	internal static (SpriteStains Pixels, uint Version) RenderStains(Player player) =>
		PlayerState(player) is { HasVisualStains: true } state
			? (state.Pixels, state.Pixels.Revision) : default;

	private static State PlayerState(Player player) => Players.GetValueOrDefault(player.whoAmI) is { Owner: PlayerProxy owner } state &&
		ReferenceEquals(owner.Player, player) ? state : null;

	internal static (SpriteStains Pixels, uint Version) RenderStains(NpcProxy proxy) =>
		NpcVisualState(proxy) is { HasVisualStains: true } s
			? (s.Pixels, s.Pixels.Revision) : default;

	internal static (SpriteStains Pixels, SpriteStainLayout Layout, bool Visible) RenderSegmentStains(SpriteBehaviour sprite) =>
		sprite.Entity is CreatureProxy owner && Npcs.TryGetValue(owner.Npc.whoAmI, out State state) && state.Owner == owner &&
		state.Segments?.GetValueOrDefault(sprite) is { Settings.Enabled: true } segment && segment.Definition == sprite.Def
			? (segment.Pixels, segment.Layout, segment.Visible) : default;

	internal static ReadOnlySpan<HeadStainDisplay> HeadGlyphs(Player player)
	{
		if (!player.active || player.dead) return default;
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return player.whoAmI == Main.myPlayer ? (_ownerHead == null ? default : _ownerHead.Draw()) : player.GetModPlayer<StainPlayer>().RemoteHeadGlyphs();
		return PlayerState(player)?.Head is { } head ? head.Draw() : default;
	}

	internal static ReadOnlySpan<HeadStainGlyph> HeadGlyphSnapshot(Player player) => !player.dead && PlayerState(player)?.Head is { } head ? head.Samples : default;
	internal static ReadOnlySpan<HeadEffectGlyph> HeadEffects(Player player) => player.active && !player.dead
		? player.GetModPlayer<StainPlayer>().HeadEffects : default;

	internal static float ShapeStainValue(NPC shape, string status)
	{
		if (_rules == null || !shape.active || shape.ModNPC is not Creatures.NoitaCreature { PuppetOf: >= 0, Proxy: { } proxy } ||
			NpcVisualState(proxy) is not { } state) return 0f;
		int index = StatusIndex(status);
		return index >= 0 ? state.Values[index] : 0f;
	}

	internal static int ShapeStainedPixels(NPC shape) => shape.active && shape.ModNPC is Creatures.NoitaCreature { PuppetOf: >= 0, Proxy: { } proxy }
		? NpcVisualState(proxy)?.Pixels.Stained ?? 0 : 0;

	internal static void ForgetShape(NPC shape)
	{
		Shapes.Remove(shape.whoAmI);
		if (shape.TryGetGlobalNPC(out StainIndicatorNPC visual)) visual.Publish(shape, null);
	}

	private static int StatusIndex(string status) => _rules.IndexOf(status);

	/// <summary>The NPC is followed for stains, as itself and not as an earlier NPC of its slot (tests).</summary>
	public static bool Follows(NPC n) => Npcs.TryGetValue(n.whoAmI, out State s) && TWorld.Instance is { } tw && s.Owner == tw.NpcEntity(n);

	public override void OnWorldUnload()
	{
		Players.Clear();
		Npcs.Clear();
		Shapes.Clear();
		ClearRemoteHud();
		Array.Clear(PreviousHud);
		_delayedHudFrame = uint.MaxValue;
		DripsEmitted = 0;
		LastDripFrame = 0;
		_rules = null;
	}

	public override void PostUpdateEverything()
	{
		if (!Main.dedServ && Main.LocalPlayer is { active: true } local) {
			if (_delayedHudFrame != Main.GameUpdateCount)
				CaptureDelayedHud(local);
			RefreshHudStatusBuffs(local);
		}
		if (Main.netMode == NetmodeID.MultiplayerClient)
			UpdateRemoteHud();
	}

	internal static void UpdateHosted(TWorld tw)
	{
		if (MatterSystem.World is not { } world || MatterSystem.Rules == null || NoitaRuntime.Statuses == null)
			return;
		if (!Main.dedServ && Main.LocalPlayer is { active: true } local)
			CaptureDelayedHud(local);
		_rules ??= new StainRules(MatterSystem.Rules, NoitaRuntime.Statuses);
		uint frame = Main.GameUpdateCount;
		foreach (Player p in Main.ActivePlayers) {
			if (p.dead) {
				Players.Remove(p.whoAmI);
				p.GetModPlayer<StainPlayer>().Clear();
				continue;
			}
			if (!Multiplayer.NetworkStains.Ready(p)) continue;
			Step(world, Players, p.whoAmI, p.Hitbox, p.Center, true, Burning(p.HasBuff) || NativeStatuses.Has(tw.PlayerEntity(p), "ON_FIRE"), tw.PlayerEntity(p), frame);
		}
		foreach (NPC n in Main.ActiveNPCs) {
			if (n.life <= 0 || n.ModNPC is not (Creatures.NoitaCreature or Creatures.PhysicsCreature))
				continue;
			NoitaEntity proxy = tw.NpcEntity(n);
			if (proxy?.First("SpriteStainsComponent") == null) continue;
			bool burning = Burning(n.HasBuff) || NativeStatuses.Has(proxy, "ON_FIRE");
			if (n.ModNPC is Creatures.NoitaCreature { PuppetOf: >= 0 } shape)
				StepShape(world, shape, proxy, burning, frame);
			else
				Step(world, Npcs, n.whoAmI, n.Hitbox, n.Center, false, burning, proxy, frame);
		}
		if (frame % 600 == 0)
			Forget();
	}

	/// <summary>Fire trying to ignite an entity stands as burning here.</summary>
	private static bool Burning(Func<int, bool> has) => has(BuffID.OnFire) || has(BuffID.OnFire3) || has(BuffID.Burning);

	/// <summary>Drops the states of NPCs that are gone (their slots are reused).</summary>
	private static void Forget()
	{
		foreach (int k in Npcs.Keys)
			if (!Main.npc[k].active) Npcs.Remove(k);
		foreach (int k in Shapes.Keys)
			if (!Main.npc[k].active) Shapes.Remove(k);
	}

	private static void StepSegments(CellWorld world, State state, CreatureProxy owner, bool burning)
	{
		if (state.Segments == null) {
			state.Segments = new();
			var sprites = new List<SpriteBehaviour>();
			foreach (var component in owner.Components)
				if (component is SpriteBehaviour sprite)
					sprites.Add(sprite);
			foreach (var settings in owner.ComponentsOf("SpriteStainsComponent", includeDisabled: true)) {
				int slot = settings.I("sprite_id");
				if ((uint)slot < sprites.Count && SpriteStainRenderer.TrySegmentReference(sprites[slot], settings, out var layout, out var mask)) {
					var pixels = state.ReferenceSprite == sprites[slot] ? state.Pixels : new SpriteStains(layout.Width, layout.Height);
					if (pixels != state.Pixels) pixels.SetReference(mask, 0, 0);
					state.Segments.TryAdd(sprites[slot], new SegmentStain(settings, sprites[slot].Def, layout, pixels));
				}
			}
		}
		foreach (var (sprite, segment) in state.Segments) {
			if (!sprite.Enabled || !segment.Settings.Enabled || segment.Definition != sprite.Def || segment.Pixels == state.Pixels)
				continue;
			var (position, scale, rotation, anchor) = sprite.StainContactPose();
			int x0 = (int)MathF.Floor(position.X + MathF.CopySign(0.5f, position.X));
			int y0 = (int)MathF.Floor(position.Y + MathF.CopySign(0.5f, position.Y));
			var (sin, cos) = MathF.SinCos(rotation);
			// Native contact takes the selected sprite's render transform. Scale signs mirror indices in its reference grid.
			segment.Pixels.Update(_rules, (x, y) => {
				int dx = (scale.X < 0f ? segment.Pixels.Width - 1 - x : x) - (int)anchor.X;
				int dy = (scale.Y < 0f ? segment.Pixels.Height - 1 - y : y) - (int)anchor.Y;
				return world.Rules.EffectiveOf(world.MaterialAt(x0 + (int)(cos * dx - sin * dy), y0 + (int)(sin * dx + cos * dy)));
			}, false, true, burning, ref TWorld.Instance.MaterialEffectRandom);
		}
	}

	private static void Step(CellWorld world, Dictionary<int, State> states, int key, Rectangle hitbox, Vector2 center, bool player,
		bool burning, NoitaEntity proxy, uint frame)
	{
		int px = WorldScale.WorldPixelsPerNoitaPixel;
		int w = Math.Max(1, (hitbox.Width + px - 1) / px), h = Math.Max(1, (hitbox.Height + px - 1) / px);
		State s = Ensure(states, key, hitbox, center, player, proxy);
		bool moved = Moved(s, center);
		int retained = player && PlayerPolymorph.StainCause(Main.player[key]).Status() is { } statusId ? StatusIndex(statusId) : -1;
		bool changedVisual = SpriteStains.Due(player, frame, proxy?.Id ?? key);
		if (changedVisual) {
			if (proxy is CreatureProxy worm && EntitySpriteStain.WormEntity(worm.FilePath) != WormStainFamily.None)
				StepSegments(world, s, worm, burning);
			Moist(s, center, player, ref TWorld.Instance.MaterialEffectRandom);
			float movementShake = player
				? Main.player[key].GetModPlayer<LitePerkPlayer>().Has("REPELLING_CAPE") ? EnemyPerkEffects.StainShakeMultiplier() : 1f
				: EnemyPerkEffects.StainShake(proxy);
			// The third-frame branch divides the shake chance by two. The actor-ID branch uses the full chance.
			Sample(world, s, hitbox, player && frame % 3 == 0, moved, burning, ref TWorld.Instance.MaterialEffectRandom, Dropped, movementShake);
			var dropPose = Dropped.Count > 0 && s.ReferenceSprite is { } stainedSprite ? SurfacePose(stainedSprite, s.Pixels) : default;
			foreach (var (lx, ly, m, angle) in Dropped) {
				if (s.ReferenceSprite != null) {
					var pos = dropPose.At(lx, ly);
					Drip(new Vector2((pos.x + .5f) * px, (pos.y + .5f) * px), m, angle);
					continue;
				}
				var at = s.Pixels.MapTo(lx, ly, w, h);
				Drip(new Vector2((hitbox.X / px + at.x + 0.5f) * px, (hitbox.Y / px + at.y + 0.5f) * px), m, angle);
			}
			Dropped.Clear();
			s.Pixels.Effects(_rules, s.Values);
		}
		if (proxy == null)
			return;
		// The live shape owns recontact with the material that caused it, including doses below the status threshold.
		if (retained >= 0) {
			uint before = s.Pixels.Revision;
			s.Pixels.Wipe(_rules, retained);
			if (s.Pixels.Revision != before) {
				changedVisual = true;
				s.Pixels.Effects(_rules, s.Values);
			}
		}
		bool playerWard = player && Main.player[key].GetModPlayer<LitePerkPlayer>().RadioactiveMaterialWard;
		for (int i = 0; i < s.Values.Length; i++) {
			string status = _rules.Statuses[i].Id;
			s.Values[i] = player ? EnemyPerkRules.MaterialStatusAmount(status, s.Values[i], playerWard)
				: EnemyPerkEffects.MaterialStatusAmount(proxy, status, s.Values[i]);
		}
		s.RevealsInvisibility = false;
		string bodyBubbleFile = null;
		for (int i = 0; i < s.Values.Length; i++) {
			bool on = s.Values[i] >= SpriteStains.On;
			StatusInfo status = _rules.Statuses[i];
			if (!player && (status.Id is "CHARM" or "HP_REGENERATION")) {
				ref NoitaEntity holder = ref (status.Id == "CHARM" ? ref s.CharmHolder : ref s.RegenerationHolder);
				StatusInfo active = on ? NoitaRuntime.Statuses.AtStainAmount(status.Id, s.Values[i]) : null;
				IngestionEffectHolder.UpdateShared((TWorld)proxy.World, proxy, active, fromIngestion: false, ref holder);
			}
			else if (on && !s.On[i] && status.RemoveCellsWhenActivated) {
				// a polymorph takes its stains with it and runs its effect entity's own time
				s.Pixels.Wipe(_rules, i);
				changedVisual = true;
				s.Values[i] = 0;
				if (status.EffectEntity.Length > 0) {
					int formerShape = player ? PlayerPolymorph.ShapeOf(Main.player[key]) : -1;
					GameEffects.ApplyFile(proxy, status.EffectEntity, null);
					if (player && formerShape < 0)
						PlayerPolymorph.MarkStainCause(Main.player[key], PolymorphStain.FromStatus(status.Id));
				}
				on = false;
			}
			else if (on) {
				// Noita ends a stain's effect on the frame after the stain is gone: refreshed for two ticks at a time
				if (IngestionOpticalStatus.Supports(status.Id) && proxy is PlayerProxy playerProxy)
					playerProxy.Player.GetModPlayer<LitePerkDiet>().TrackOpticalStain(status.Id);
				else if (IngestedMaterialEffects.SharesStainHolder(status.Id) && proxy is PlayerProxy sharedPlayer)
					sharedPlayer.Player.GetModPlayer<LitePerkDiet>().TrackSharedMaterialStain();
				else GameEffects.ApplyStatus(proxy, status.Id, ContactBuffFrames, s.Values[i]);
				if (status.Id == "ALCOHOLIC" && status.EffectEntity.Length > 0)
					bodyBubbleFile = status.EffectEntity;
			}
			s.On[i] = on;
			if (on && status.Id != "INVISIBILITY") // Noita: ignore the invisibility stain itself.
				s.RevealsInvisibility = true;
		}
		if (bodyBubbleFile != null || s.DrunkBubbles != null) {
			if (proxy.World is not TWorld visualWorld || proxy is PlayerProxy owner &&
				(owner.Player.ghost || PlayerCessation.IsAbsent(owner.Player))) {
				s.DrunkBubbles = null;
			} else {
				if (bodyBubbleFile != null) s.DrunkBubbles ??= new(bodyBubbleFile);
				if (!s.DrunkBubbles.Update(visualWorld, center, bodyBubbleFile != null, frame)) s.DrunkBubbles = null;
			}
		}
		if ((player || proxy is CreatureProxy) && changedVisual)
			s.HasVisualStains = s.Pixels.Stained > 0;
		UpdateHead(s.Values, s.HudValues ??= new float[s.Values.Length], player, ref s.Head);
		if (!player && proxy is NpcProxy npc && npc.Npc.TryGetGlobalNPC(out StainIndicatorNPC visual))
			visual.Publish(npc.Npc, s.Head);
	}

	private static void StepShape(CellWorld world, Creatures.NoitaCreature shape, NoitaEntity proxy, bool burning, uint frame)
	{
		NPC npc = shape.NPC;
		if (frame == shape.PuppetBornAt || proxy == null || proxy.First("StatusEffectDataComponent", includeDisabled: true) == null ||
			!PlayerPolymorph.IsShapeOf(npc, Main.player[shape.PuppetOf])) return;
		State state = Ensure(Shapes, npc.whoAmI, npc.Hitbox, npc.Center, false, proxy);
		bool moved = Moved(state, npc.Center);
		if (SpriteStains.Due(false, frame, proxy.Id)) {
			// A shape retains the stain of its live causing effect without refreshing that effect or the owner's stains.
			Moist(state, npc.Center, false, ref TWorld.Instance.MaterialEffectRandom);
			Sample(world, state, npc.Hitbox, false, moved, burning, ref TWorld.Instance.MaterialEffectRandom);
			state.Pixels.Effects(_rules, state.Values);
			bool wiped = false;
			string cause = shape.PuppetStain.Status();
			for (int i = 0; i < state.Values.Length; i++) {
				StatusInfo status = _rules.Statuses[i];
				if (state.Values[i] < SpriteStains.On || !status.RemoveCellsWhenActivated || status.Id == cause) continue;
				state.Pixels.Wipe(_rules, i);
				wiped = true;
			}
			if (wiped) state.Pixels.Effects(_rules, state.Values);
			state.HasVisualStains = state.Pixels.Stained > 0;
		}
		UpdateHead(state.Values, state.HudValues ??= new float[state.Values.Length], false, ref state.Head);
		if (npc.TryGetGlobalNPC(out StainIndicatorNPC visual))
			visual.Publish(npc, state.Head);
	}

	private static bool Moved(State state, Vector2 center)
	{
		const int px = WorldScale.WorldPixelsPerNoitaPixel;
		int dx = (int)MathF.Floor(center.X / px) - (int)MathF.Floor(state.Last.X / px);
		int dy = (int)MathF.Floor(center.Y / px) - (int)MathF.Floor(state.Last.Y / px);
		state.Last = center;
		return dx * dx + dy * dy is >= 1 and <= 9999;
	}

	private static void Sample(CellWorld world, State state, Rectangle hitbox, bool player, bool moved, bool burning,
		ref uint random, List<(int, int, ushort, float)> dropped = null, float movementShake = 1f)
	{
		if (state.ReferenceSprite is { } sprite) {
			var pose = SurfacePose(sprite, state.Pixels);
			state.Pixels.Update(_rules, (x, y) => {
				var p = pose.At(x, y);
				return world.Rules.EffectiveOf(world.MaterialAt(p.x, p.y));
			}, player, moved, burning, ref random, dropped, movementShake);
			return;
		}
		const int px = WorldScale.WorldPixelsPerNoitaPixel;
		int x0 = hitbox.X / px, y0 = hitbox.Y / px;
		int width = (hitbox.Width + px - 1) / px, height = (hitbox.Height + px - 1) / px;
		state.Pixels.Update(_rules, (x, y) => {
			var at = state.Pixels.MapTo(x, y, width, height);
			return world.Rules.EffectiveOf(world.MaterialAt(x0 + at.x, y0 + at.y));
		}, player, moved, burning, ref random, dropped, movementShake);
	}

	private readonly record struct StainPose(int X, int Y, int AnchorX, int AnchorY, int FlipX, int FlipY, float Sin, float Cos)
	{
		internal (int x, int y) At(int x, int y)
		{
			int dx = (FlipX < 0 ? x : FlipX - x) - AnchorX, dy = (FlipY < 0 ? y : FlipY - y) - AnchorY;
			return (X + (int)(Cos * dx - Sin * dy), Y + (int)(Sin * dx + Cos * dy));
		}
	}

	private static StainPose SurfacePose(SpriteBehaviour sprite, SpriteStains grid)
	{
		var (position, scale, rotation, anchor) = sprite.StainContactPose();
		var (sin, cos) = MathF.SinCos(rotation);
		return new((int)MathF.Round(position.X, MidpointRounding.AwayFromZero), (int)MathF.Round(position.Y, MidpointRounding.AwayFromZero),
			(int)anchor.X, (int)anchor.Y, scale.X < 0 ? grid.Width - 1 : -1, scale.Y < 0 ? grid.Height - 1 : -1, sin, cos);
	}

	internal static bool HasActive(Player player)
	{
		if (Players.TryGetValue(player.whoAmI, out State state))
			return Array.Exists(state.On, on => on);
		if (Main.netMode != NetmodeID.MultiplayerClient || MatterSystem.Rules == null)
			return false;
		_rules ??= new StainRules(MatterSystem.Rules, NoitaRuntime.Statuses);
		return player.GetModPlayer<StainPlayer>().HasActive(_rules);
	}

	/// <summary>Native armour reads raw stain status quantities, excluding ingestion and eased HUD values.</summary>
	internal static bool HasActive(NoitaEntity target) => target is NpcProxy npc && Npcs.TryGetValue(npc.Npc.whoAmI, out State state) &&
		state.Owner == target && Array.Exists(state.Values, value => value >= SpriteStains.On);

	/// <summary>Radiation protection clears the status quantity while retaining the actual contaminated sprite pixels.</summary>
	internal static void ClearRadioactiveDose(NoitaEntity target)
	{
		if (_rules == null || target is not NpcProxy npc || !Npcs.TryGetValue(npc.Npc.whoAmI, out State state) || state.Owner != target) return;
		int radIdx = _rules.RadioactiveIndex;
		if ((uint)radIdx < (uint)state.Values.Length) {
			state.Values[radIdx] = 0;
			state.On[radIdx] = false;
		}
	}

	internal static void ForgetPlayer(Player player) => Players.Remove(player.whoAmI);

	internal static TagCompound Save(SpriteStains pixels) => pixels == null ? new() : new() {
		["width"] = pixels.Width, ["height"] = pixels.Height,
		["materials"] = new List<string>(pixels.Save(m => MatterSystem.BaseRules.Table.Name(m)))
	};

	internal static SpriteStains Load(TagCompound tag) => tag?.ContainsKey("materials") == true
		? SpriteStains.Load(tag.GetInt("width"), tag.GetInt("height"), tag.GetList<string>("materials"), MatterSystem.BaseRules.Id) : null;

	public static TagCompound Capture(NoitaEntity entity) => entity is NpcProxy np &&
		Npcs.TryGetValue(np.Npc.whoAmI, out State s) && s.Owner == entity ? Save(s.Pixels) : null;

	public static void Restore(NoitaEntity entity, TagCompound tag)
	{
		if (entity is not NpcProxy np || Load(tag) is not { } pixels)
			return;
		_rules ??= new StainRules(MatterSystem.Rules, NoitaRuntime.Statuses);
		var state = new State { Pixels = pixels, Values = new float[_rules.Statuses.Count], On = new bool[_rules.Statuses.Count],
			Last = np.Npc.Center, Owner = entity, HasVisualStains = np is CreatureProxy && pixels.Stained > 0 };
		BindReference(state, restored: true);
		pixels.Effects(_rules, state.Values);
		int invisIdx = _rules.InvisibilityIndex;
		for (int i = 0; i < state.Values.Length && !state.RevealsInvisibility; i++)
			state.RevealsInvisibility = state.Values[i] >= SpriteStains.On && i != invisIdx;
		Npcs[np.Npc.whoAmI] = state;
	}

	private static readonly List<(int, int, ushort, float)> Dropped = new();

	/// <summary>A dropped stain falls off as a drop that is only shown (no matter is made of it: stains take none).</summary>
	private static void Drip(Vector2 world, ushort material, float angle)
	{
		if (TWorld.Instance is not { } host) return;
		var (color, glow) = Particles.MaterialLook(MatterSystem.Rules.Table.Name(material));
		Vector2 v = new Vector2(-(float)Math.Sin(angle), (float)Math.Cos(angle)) * 10f;
		host.Particles.Emit(world, NoitaScale.VelToWorld(v), color, Main.rand.Next(5, 11), Core.Cells.CellParticles.NoitaGravity * WorldScale.WorldPixelsPerNoitaPixel,
			glow, fade: true, collide: true);
		DripsEmitted++;
		LastDripFrame = Main.GameUpdateCount;
	}

	/// <summary>
	/// A moist biome's water stains (random_water_stains_chance C, _amount A), before the update's pixels: a creature (a
	/// player on one update in six) rolls rand % 100 + 1 &lt;= C and A of its pixels take water.
	/// </summary>
	private static void Moist(State s, Vector2 center, bool player, ref uint random)
	{
		random = Blast.Advance(random);
		if ((random >> 16 & 0x7fff) % 6 == 1 || !player) {
			var biome = World.NoitaBiomeModifiers.AtTile((int)(center.X / 16), (int)(center.Y / 16));
			if (biome.StainChance > 0) {
				random = Blast.Advance(random);
				ushort water = MatterSystem.Rules.Id("water");
				if (water != 0 && (random >> 16 & 0x7fff) % 100 + 1 <= biome.StainChance)
					s.Pixels.Add(water, biome.StainAmount, ref random, _rules.Stains[water]);
			}
		}
		// The native pass advances twice before its first pixel, including in dry rooms.
		random = Blast.Advance(Blast.Advance(random));
	}
}

/// <summary>The player's sprite survives runtime proxies and world unloads, as the player's entity does in Noita.</summary>
public sealed class StainPlayer : ModPlayer
{
	private SpriteStains _pixels;
	private TagCompound _saved;
	private float[] _projectedValues;
	private HeadStainList _remoteHead;
	private HeadEffectGlyph[] _headEffects;
	internal ReadOnlySpan<HeadEffectGlyph> HeadEffects => _headEffects;

	internal void ReceiveHeadGlyphs(HeadStainGlyph[] glyphs, double ageMilliseconds)
	{
		if (glyphs.Length == 0) _remoteHead = null;
		else (_remoteHead ??= new()).Receive(glyphs, ageMilliseconds);
	}

	internal ReadOnlySpan<HeadStainDisplay> RemoteHeadGlyphs() => _remoteHead == null ? default : _remoteHead.Draw(replica: true);

	internal void UpdateHeadEffects(ReadOnlySpan<HeadEffectGlyph> effects)
	{
		if (!HeadEffectGlyphs.Same(_headEffects, effects))
			_headEffects = effects.IsEmpty ? null : effects.ToArray();
	}

	internal void ReceiveHeadEffects(HeadEffectGlyph[] effects) => _headEffects = effects;

	internal SpriteStains Pixels(int width, int height)
	{
		if (_pixels == null) {
			_pixels = Stains.Load(_saved) ?? new SpriteStains(width, height);
			_saved = null;
		}
		return _pixels;
	}

	internal bool HasActive(StainRules rules)
	{
		return Values(rules) is { } values && Array.Exists(values, value => value >= SpriteStains.On);
	}

	// Only the client reads this cache. Each authoritative stain snapshot replaces it.
	internal float[] Values(StainRules rules)
	{
		if (_projectedValues != null) return _projectedValues;
		if ((_pixels ??= Stains.Load(_saved)) is not { Stained: > 0 } pixels) return null;
		_projectedValues = new float[rules.Statuses.Count];
		pixels.Effects(rules, _projectedValues);
		return _projectedValues;
	}

	internal void Clear() { _pixels = null; _saved = null; _projectedValues = null; }
	internal TagCompound Capture() => _pixels == null ? _saved ?? new() : Stains.Save(_pixels);
	internal void Restore(TagCompound tag) { _pixels = null; _saved = tag; _projectedValues = null; Stains.ForgetPlayer(Player); }
	public override void Initialize() { ResetHeads(); Clear(); }
	public override void UpdateDead() { ResetHeads(); Clear(); Stains.ForgetPlayer(Player); }
	public override void OnRespawn() { ResetHeads(); Clear(); Stains.ForgetPlayer(Player); }
	public override void OnEnterWorld() => ResetHeads();
	private void ResetHeads() { _remoteHead = null; _headEffects = null; }
	public override void SaveData(TagCompound tag) => tag["stains"] = Player.dead ? new TagCompound() : Capture();
	public override void LoadData(TagCompound tag) => Restore(tag.GetCompound("stains"));
}
