using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.UI;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>World-space hit labels for accepted damage to Noita entities.</summary>
internal static class NativeDamageNumbers
{
	private const uint BlockLifetime = 19, BlockInterval = 30;
	private const int MaxLabels = 256;
	private const string FontRole = "font_default";
	private sealed class Label(Vector2 origin, int amount, uint at, string text)
	{
		internal Vector2 From = origin, To = origin;
		internal readonly uint At = at;
		internal int Amount = amount;
		internal string Text = text;
		internal float Restart, FadeAt = DamageModelRules.DamageLabelFadeAt;

		internal Vector2 Position(float age)
		{
			float t = DamageModelRules.DamageLabelProgress(age, Restart);
			return From + (To - From) * t - new Vector2(0, 35 * NoitaScale.Px * t);
		}
	}
	private sealed class BlockFrame { public uint? Tick; }
	private static readonly Dictionary<(int Target, bool Block), Label> Labels = new();
	private static readonly List<Label> Fading = new();
	private static readonly ConditionalWeakTable<NoitaEntity, BlockFrame> Blocked = new();
	private static NoitaVfs _vfs;
	private static string _language;
	private static PixelFont _pixelFont;
	internal static readonly List<CosmeticBatch.DamageNumber> Outgoing = new();
	internal static bool PlayerTextHookInstalled { get; private set; }

	internal static void InstallPlayerText() => IL_Player.Hurt_HurtInfo_bool += ReplacePlayerText;

	internal static void UninstallPlayerText()
	{
		IL_Player.Hurt_HurtInfo_bool -= ReplacePlayerText;
		PlayerTextHookInstalled = false;
	}

	private static void ReplacePlayerText(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.Before, i => i.MatchCall(typeof(CombatText), nameof(CombatText.NewText)))) {
			ModContent.GetInstance<EntitySystem>()?.Mod.Logger.Warn("Could not bind the native player damage label.");
			return;
		}
		cursor.Remove();
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.EmitDelegate<Func<Rectangle, Color, int, bool, bool, Player, Player.HurtInfo, int>>(
			static (area, color, amount, critical, dot, player, info) => player.GetModPlayer<NoitaEffectsPlayer>().ReplacesHurtText(info)
				? -1 : CombatText.NewText(area, color, amount, critical, dot));
		PlayerTextHookInstalled = true;
	}

	internal static bool Reports(NoitaEntity entity)
	{
		// The ui_report_damage setting can suppress damage popups globally while deck/pollen.xml omits
		// ui_report_damage="0". Terraria keeps enemy and boss damage numbers enabled, so projectile entities opt out
		// unless forced or enabled in client config.
		if (entity == null || Electric.DamageModelOf(entity) is not { } model)
			return false;
		if (model.B("ui_force_report_damage"))
			return true;
		if (!model.B("ui_report_damage", true))
			return false;
		if (entity.HasTag("projectile") && entity is not NpcProxy and not PlayerProxy and not CastActor { HostSlot: >= 0 })
			return ModContent.GetInstance<NoitaWorldClientConfig>()?.ShowProjectileDamageNumbers ?? true;
		return true;
	}

	internal static void Record(NoitaEntity entity, double noitaDamage, bool critical) =>
		RecordAt(entity, noitaDamage, critical);

	internal static bool RecordAt(NoitaEntity entity, double noitaDamage, bool critical, Vector2? origin = null)
	{
		if (!Authority.Write() || entity == null || entity.Id <= 0 || entity.World is not TWorld world || !double.IsFinite(noitaDamage) || noitaDamage <= 0) return false;
		const string Offset = "UI_DAMAGE_INDICATOR_RANDOM_OFFSET";
		string authored = world.MagicNumberOverride(Offset) ?? (NoitaRuntime.Vfs is { } vfs ? NoitaApi.MagicNumber(vfs, Offset) : null);
		float offset = NoitaComponent.ToFloat(authored, 5);
		// Only the accepted strike can publish a label. Its offsets own a cosmetic stream in network casts.
		var key = CastEvents.Current;
		const uint DamageLabelStream = 0x4c414245;
		uint offsetCursor = key?.RandomSeed(DamageLabelStream) ?? 0;
		ref uint cursor = ref (key.HasValue ? ref offsetCursor : ref world.MaterialEffectRandom);
		Vector2 at = origin ?? new Vector2(entity.X, entity.Y);
		var (amount, x, y) = DamageModelRules.DamageText((float)noitaDamage, at.X, at.Y, offset, ref cursor);
		return amount != 0 && Publish(new(entity.Id, x * NoitaScale.Px, y * NoitaScale.Px, amount, critical));
	}

	internal static void Block(PlayerProxy target)
	{
		if (!Authority.Write() || target.Id <= 0 || target.Player.creativeGodMode) return;
		PublishBlock(target, InheritTransformBehaviour.NativePlayerPosition(target) * NoitaScale.Px);
	}

	internal static void ProjectileBlock(CreatureProxy target)
	{
		if (!Authority.Write() || target.Id <= 0) return;
		foreach (var effect in CreatureAllegiance.Effects(target)) {
			if (effect.S("effect") != "PROTECTION_PROJECTILE") continue;
			// The native pass checks the blocking component's report flag before publishing.
			if (effect.B("report_block_msg", true))
				PublishBlock(target, NoitaScale.ToWorld(target.X, target.Y));
			return;
		}
	}

	private static void PublishBlock(NoitaEntity target, Vector2 position)
	{
		var frame = Blocked.GetValue(target, static _ => new BlockFrame());
		uint now = Main.GameUpdateCount;
		if (frame.Tick is uint last && unchecked(now - last) <= BlockInterval) return;
		frame.Tick = now;
		Publish(new(target.Id, position.X, position.Y, 0, false));
	}

	private static bool Publish(CosmeticBatch.DamageNumber shot)
	{
		if (Main.netMode != NetmodeID.Server)
			return Accept(shot, Main.GameUpdateCount);
		if (Outgoing.Count >= CosmeticBatch.MaxDamageNumbers) return false;
		Outgoing.Add(shot);
		return true;
	}

	internal static bool Accept(CosmeticBatch.DamageNumber number, uint tick)
	{
		int amount = number.Amount;
		var key = (Target: number.Target, Block: amount == 0);
		Vector2 origin = new(number.X, number.Y);
		Labels.TryGetValue(key, out var old);
		if (!key.Block && old != null && unchecked(tick - old.At) < DamageModelRules.DamageLabelFrames) {
			float age = DamageModelRules.DamageLabelAge(unchecked(tick - old.At));
			Vector2 current = old.Position(age);
			// The native pass accumulates nearby hits through half the lifetime and keeps the old deadline.
			const float maxDistance = 35 * NoitaScale.Px;
			if (age <= DamageModelRules.DamageLabelDuration * .5f && Vector2.DistanceSquared(current, origin) <= maxDistance * maxDistance) {
				old.From = current;
				old.To = origin;
				old.Restart = age;
				old.FadeAt = age + .35f;
				old.Amount = (int)Math.Min(int.MaxValue, (long)amount + old.Amount);
				old.Text = HitText(old.Amount, number.Critical);
				return true;
			}
			if (Labels.Count + Fading.Count >= MaxLabels) return false;
			Fading.Add(old);
		}
		else if (old == null && Labels.Count + Fading.Count >= MaxLabels) return false;
		string text = key.Block ? NoitaRuntime.T("$log_block_attack") : HitText(amount, number.Critical);
		if (key.Block && (string.IsNullOrEmpty(text) || text == "$log_block_attack")) text = "BLOCK";
		Labels[key] = new(origin, amount, tick, text);
		return true;
	}

	private static string HitText(int amount, bool critical) =>
		amount.ToString(CultureInfo.InvariantCulture) + (critical ? " - CRIT" : "");

	internal static string TextOf(int target, bool block = false) => Labels.TryGetValue((target, block), out var label) &&
		unchecked(Main.GameUpdateCount - label.At) < (block ? BlockLifetime : DamageModelRules.DamageLabelFrames) ? label.Text : null;

	internal static void Clear()
	{
		Labels.Clear();
		Fading.Clear();
		Blocked.Clear();
		Outgoing.Clear();
		_vfs = null;
		_language = null;
		_pixelFont = null;
	}

	internal static void Draw(SpriteBatch batch)
	{
		if (Labels.Count == 0 && Fading.Count == 0 || Main.gameMenu || Main.mapFullscreen) return;
		uint now = Main.GameUpdateCount;
		foreach (var (key, label) in Labels)
			if (unchecked(now - label.At) >= (key.Block ? BlockLifetime : DamageModelRules.DamageLabelFrames)) Labels.Remove(key);
		if (Fading.Count != 0)
			Fading.RemoveAll(label => unchecked(now - label.At) >= DamageModelRules.DamageLabelFrames);
		if (Labels.Count == 0 && Fading.Count == 0) return;

		if (!ReferenceEquals(_vfs, NoitaRuntime.Vfs) || _language != NoitaRuntime.Language) {
			_vfs = NoitaRuntime.Vfs;
			_language = NoitaRuntime.Language;
			_pixelFont = PixelFont.ForLanguage(_vfs, _language, FontRole);
		}
		Texture2D atlas = _pixelFont == null ? null : NoitaGui.Tex(_pixelFont.Texture);
		var generated = atlas == null ? GeneratedUiFonts.ForRole(FontRole, 24f) : null;
		float viewportScale = Main.screenWidth / 640f;
		var shadowOffset = new Vector2(0, viewportScale);
		batch.End();
		if (generated != null) GeneratedUiFonts.BeginBatch(batch, Matrix.Identity);
		else batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, Main.Rasterizer);
		try {
			foreach (Label label in Fading) DrawLabel(label, block: false);
			foreach (var (key, label) in Labels) DrawLabel(label, key.Block);
		}
		finally {
			batch.End();
			batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, Main.Rasterizer);
		}

		void DrawLabel(Label label, bool block)
		{
			uint elapsed = unchecked(now - label.At);
			float age = DamageModelRules.DamageLabelAge(elapsed + 1);
			Vector2 position = block ? label.From - new Vector2(0, Math.Clamp(elapsed * NoitaScale.Dt / .3125f, 0, 1) * 35 * NoitaScale.Px)
				: label.Position(age);
			Vector2 anchor = Vector2.Transform(position - Main.screenPosition, Main.GameViewMatrix.TransformationMatrix);
			float pulse = block ? 1 : DamageModelRules.DamageLabelScale(age, label.Restart);
			float opacity = block ? 1 : DamageModelRules.DamageLabelOpacity(age, label.FadeAt);
			Color colour = block ? Color.Yellow : Color.Red;
			if (atlas != null) {
				float scale = viewportScale * pulse;
				anchor -= new Vector2(_pixelFont.Measure(label.Text), _pixelFont.LineHeight) * (scale * .5f);
				anchor = new Vector2(MathF.Floor(anchor.X), MathF.Floor(anchor.Y));
				foreach (var (glyph, x, y) in _pixelFont.Layout(label.Text, _pixelFont.LineHeight)) {
					Vector2 at = anchor + new Vector2(x, y) * scale;
					var source = new Rectangle(glyph.X, glyph.Y, glyph.W, glyph.H);
					if (!block) batch.Draw(atlas, at + shadowOffset, source, Color.Black * opacity, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
					batch.Draw(atlas, at, source, colour * opacity, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
				}
			}
			else if (generated != null) {
				float scale = viewportScale * pulse * .5f;
				anchor -= generated.Measure(label.Text) * (scale * .5f);
				Vector2 glyphScale = new(generated.Scale * scale);
				if (!block) generated.Draw(batch, label.Text, anchor + shadowOffset, glyphScale, Color.Black * opacity);
				generated.Draw(batch, label.Text, anchor, glyphScale, new Color(colour.R, colour.G, colour.B, (int)(255 * opacity)));
			}
			else {
				var font = FontAssets.CombatText[0].Value;
				float scale = .75f * pulse;
				anchor -= font.MeasureString(label.Text) * (scale * .5f);
				if (!block) batch.DrawString(font, label.Text, anchor + shadowOffset, Color.Black * opacity, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
				batch.DrawString(font, label.Text, anchor, colour * opacity, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
			}
		}
	}
}
