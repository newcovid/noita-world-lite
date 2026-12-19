using System;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Replaces the sprite of a Terraria weather flake while its host dust owns motion and lifetime.</summary>
public sealed class NativeSnow : ModSystem
{
	private static readonly Rectangle PixelSource = new(0, 0, 1, 1);
	private readonly Flake[] _flakes = new Flake[Main.maxDust];
	private bool _streaks, _storm, _stormSlush;
	private double _flakeRandom, _stormRandom;
	private ulong _previousTick;
	private Palette _snow, _slush;

	private struct Flake
	{
		public Vector2 Previous;
		public byte X, Y;
		public bool Weather, OnGrid, Slush;
	}

	private sealed record Palette(PngImage Texture, Color Fallback)
	{
		public Color At(byte x, byte y) => Texture == null ? Fallback :
			new Color { PackedValue = Texture.GetPixel(x % Texture.Width, y % Texture.Height) };
	}

	private delegate void DustSprite(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth, int slot, bool allowWeather);

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		On_Player.ManageSpecialBiomeVisuals += ManageBlizzard;
		On_Dust.NewDust += ResetSlot;
		IL_Main.snowing += MarkWeatherCreation;
		IL_Main.DrawDust += ReplaceStockDraw;
	}

	public override void Unload()
	{
		On_Player.ManageSpecialBiomeVisuals -= ManageBlizzard;
		On_Dust.NewDust -= ResetSlot;
		IL_Main.snowing -= MarkWeatherCreation;
		IL_Main.DrawDust -= ReplaceStockDraw;
	}

	public override void OnWorldLoad()
	{
		// Snow's stock shape roll is stable for a world. Keep independent visual RNGs for
		// host storm onset and the flakes born through Main.snowing.
		_streaks = SnowParticle.Streaks(Main.worldID);
		_flakeRandom = NoitaRandom.Seeded(7893434, 3458934, unchecked((uint)Main.worldID));
		_stormRandom = NoitaRandom.Seeded(7893434, 3458935, unchecked((uint)Main.worldID));
		_storm = _stormSlush = false;
		_previousTick = ulong.MaxValue;
	}

	public override void OnWorldUnload() => Array.Clear(_flakes);

	private static void ManageBlizzard(On_Player.orig_ManageSpecialBiomeVisuals original, Player player, string biomeName,
		bool inZone, Vector2 activationSource)
	{
		if (player.whoAmI == Main.myPlayer && biomeName == "Blizzard" &&
			ModContent.GetInstance<NoitaWorldClientConfig>() is { HostBlizzardVisuals: false })
			inZone = false;
		original(player, biomeName, inZone, activationSource);
	}

	private int ResetSlot(On_Dust.orig_NewDust original, Vector2 position, int width, int height, int type,
		float speedX, float speedY, int alpha, Color color, float scale)
	{
		int slot = original(position, width, height, type, speedX, speedY, alpha, color, scale);
		if ((uint)slot < (uint)_flakes.Length)
			_flakes[slot] = default;
		return slot;
	}

	private void MarkWeatherCreation(ILContext il)
	{
		var cursor = new ILCursor(il);
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchCall<Dust>(nameof(Dust.NewDust)))) {
			Mod.Logger.Warn("Noita snow appearance could not identify the host weather dust creation.");
			return;
		}
		cursor.Emit(OpCodes.Dup);
		cursor.EmitDelegate<Action<int>>(MarkSlot);
	}

	private void MarkSlot(int slot)
	{
		if ((uint)slot >= (uint)_flakes.Length || Main.dust[slot] is not { active: true, type: DustID.Snow } dust)
			return;
		ObserveStorm();
		// The native pass samples the material texture at inclusive (X,Y) in [0,32], rolling Y first. The native pass
		// advances for bounce before the native pass rolls grid snap.
		byte y = (byte)NoitaRandom.Range(ref _flakeRandom, 0, 32);
		byte x = (byte)NoitaRandom.Range(ref _flakeRandom, 0, 32);
		NoitaRandom.Step(ref _flakeRandom);
		bool onGrid = NoitaRandom.Range(ref _flakeRandom, 0, 100) >= 75;
		_flakes[slot] = new Flake { Previous = dust.position, X = x, Y = y, Weather = true, OnGrid = onGrid, Slush = _stormSlush };
	}

	private void ObserveStorm()
	{
		if (_storm == Main.raining)
			return;
		_storm = Main.raining;
		_stormSlush = _storm && NoitaRandom.Range(ref _stormRandom, 1, 4) == 1;
	}

	public override void PreUpdateDusts()
	{
		ObserveStorm();
		if (!_streaks || !ModContent.GetInstance<NoitaWorldClientConfig>().NativeSnow)
			return;
		_previousTick = Main.GameUpdateCount;
		for (int i = 0; i < _flakes.Length; i++)
			if (_flakes[i].Weather && Main.dust[i] is { active: true, type: DustID.Snow } dust)
				_flakes[i].Previous = dust.position;
	}

	private void ReplaceStockDraw(ILContext il)
	{
		var cursor = new ILCursor(il);
		int slotLocal = -1;
		if (!cursor.TryGotoNext(MoveType.After, op => op.MatchLdsfld<Main>(nameof(Main.dust)),
			op => op.MatchLdloc(out slotLocal), op => op.OpCode == OpCodes.Ldelem_Ref) ||
			!cursor.TryGotoNext(MoveType.After, op => op.MatchCall(typeof(DustLoader), "GetDust")) ||
			!cursor.TryGotoNext(MoveType.After, op => op.MatchCallvirt<Dust>(nameof(Dust.GetVisualRotation))) ||
			!cursor.TryGotoNext(MoveType.Before, op => op.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Draw))) ||
			cursor.Next.Operand is not MethodReference draw || draw.Parameters.Count != 9 ||
			draw.Parameters[6].ParameterType.MetadataType != MetadataType.Single) {
			Mod.Logger.Warn("Noita snow appearance could not identify the host dust draw.");
			return;
		}

		Instruction mainDraw = cursor.Next;
		var draws = il.Body.Instructions.Where(op => (op.OpCode == OpCodes.Callvirt || op.OpCode == OpCodes.Call) &&
			op.Operand is MethodReference call && call.FullName == draw.FullName).ToArray();
		if (draws.Length != 8) {
			Mod.Logger.Warn("Lite host dust coverage could only identify the primary stock draw.");
			draws = [mainDraw];
		}
		// Keep culling, shader transitions and color evaluation in the stock method, including every trail quad.
		foreach (Instruction submission in draws) {
			cursor.Goto(submission);
			cursor.Emit(OpCodes.Ldloc, il.Body.Variables[slotLocal]);
			cursor.Emit(submission == mainDraw ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
			cursor.Remove();
			cursor.EmitDelegate<DustSprite>(DrawStockDust);
		}
	}

	private void DrawStockDust(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float depth, int slot, bool allowWeather)
	{
		Dust dust = (uint)slot < (uint)_flakes.Length ? Main.dust[slot] : null;
		if (allowWeather && dust != null && _flakes[slot].Weather &&
			dust.type == DustID.Snow && dust.shader == null && dust.color.PackedValue == 0 &&
			ModContent.GetInstance<NoitaWorldClientConfig>().NativeSnow) {
			ref Flake flake = ref _flakes[slot];
			Palette palette = GetPalette(flake.Slush);
			if (palette != null) {
				DrawWeatherSnow(batch, dust, color, palette.At(flake.X, flake.Y), in flake, depth);
				return;
			}
		}
		batch.Draw(texture, position, source, color, rotation, origin, scale, effects, depth);
		if (dust is { shader: null } && (uint)dust.type < (uint)DustID.Count && ReferenceEquals(texture, TextureAssets.Dust.Value))
			HostForegroundCoverage.Record(HostForegroundCoverage.Kind.Dust, batch, texture, position, source, color,
				rotation, origin, new Vector2(scale), effects);
	}

	private Palette GetPalette(bool slush)
	{
		if (!slush)
			return _snow ??= ReadPalette("snow");
		return _slush ??= ReadPalette("slush") ?? (_snow ??= ReadPalette("snow"));
	}

	private Palette ReadPalette(string name)
	{
		if (NoitaRuntime.Materials?[name] is not { } material)
			return null;
		PngImage texture = null;
		if (material.Attrs.TryGetValue("@texture_file", out string path)) {
			string failure = null;
			try {
				texture = NoitaRuntime.Image(path);
				if (texture == null || texture.Width <= 0 || texture.Height <= 0) {
					failure = "Image is missing or empty.";
					texture = null;
				}
			}
			catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
				ArgumentException or NotSupportedException or InvalidOperationException or IndexOutOfRangeException or OverflowException) {
				failure = error.Message;
			}
			if (failure != null)
				Mod.Logger.Warn($"Noita weather texture {path} unavailable. Using its material color. {failure}");
		}
		return new(texture, new Color(material.R, material.G, material.B, material.A));
	}

	private void DrawWeatherSnow(SpriteBatch batch, Dust dust, Color light, Color tint, in Flake flake, float depth)
	{
		Texture2D pixel = TextureAssets.MagicPixel.Value;
		Color color = new Color(light.R * tint.R / 255, light.G * tint.G / 255, light.B * tint.B / 255, (int)light.A) * (tint.A / 255f);
		const float width = NoitaScale.Px;
		Vector2 at = dust.position / width;
		if (flake.OnGrid)
			at = _streaks ? new(ParticleRaster.GridAnchor(at.X), ParticleRaster.GridAnchor(at.Y)) :
				new(ParticleRaster.PointAnchor(at.X), ParticleRaster.PointAnchor(at.Y));
		Vector2 start = at * width - Main.screenPosition - new Vector2(width);
		Vector2 scale = new(width);
		float rotation = 0f;
		if (_streaks) {
			Vector2 displacement = _previousTick == Main.GameUpdateCount ? dust.position - flake.Previous : Vector2.Zero;
			var (length, angle) = ParticleRaster.Long(displacement.X / width, displacement.Y / width);
			scale.X *= length;
			rotation = angle;
			batch.Draw(pixel, start, PixelSource, color, rotation, Vector2.Zero, scale, SpriteEffects.None, depth);
		}
		else
			batch.Draw(pixel, start, PixelSource, color, 0f, Vector2.Zero, width, SpriteEffects.None, depth);
		HostForegroundCoverage.Record(HostForegroundCoverage.Kind.Dust, batch, pixel, start, PixelSource, color,
			rotation, Vector2.Zero, scale, SpriteEffects.None);
	}
}
