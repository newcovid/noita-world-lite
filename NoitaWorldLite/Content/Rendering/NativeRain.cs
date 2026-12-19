using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Render ordinary Terraria rain with the Noita water-particle streak.</summary>
public sealed class NativeRain : ModSystem
{
	private static readonly Rectangle Pixel = new(0, 0, 1, 1);
	private ILHook _hook;
	private Color _water;
	private int _stockWaterStyles;
	private delegate void RainDraw(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth, Rain rain);

	public override void Load()
	{
		if (Main.dedServ)
			return;
		_stockWaterStyles = LoaderManager.Get<WaterStylesLoader>().VanillaCount;
		if (typeof(Main).GetMethod("DrawRain", BindingFlags.Instance | BindingFlags.NonPublic) is { } draw)
			_hook = new ILHook(draw, ReplaceDraw);
		else
			ReportUnavailable();
	}

	public override void OnWorldLoad()
	{
		if (!Main.dedServ && NoitaRuntime.Materials?["water"] is { } material)
			_water = new(material.R, material.G, material.B, material.A);
	}

	public override void OnWorldUnload() => _water = default;
	public override void Unload() => _hook?.Dispose();

	private void ReplaceDraw(ILContext il)
	{
		var cursor = new ILCursor(il);
		var rain = il.Body.Variables.FirstOrDefault(local => local.VariableType.FullName == typeof(Rain).FullName);
		if (rain == null || !cursor.TryGotoNext(MoveType.Before, instruction =>
			instruction.MatchCallvirt<SpriteBatch>(nameof(SpriteBatch.Draw)) || instruction.MatchCall<SpriteBatch>(nameof(SpriteBatch.Draw))) ||
			cursor.Next.Operand is not MethodReference draw || draw.Parameters.Count != 9 ||
			draw.Parameters[6].ParameterType.MetadataType != MetadataType.Single) {
			ReportUnavailable();
			return;
		}

		// Terraria updates the drop in the same method, even when a modded style supplies no texture.
		cursor.Emit(OpCodes.Ldloc, rain);
		cursor.Remove();
		cursor.EmitDelegate<RainDraw>(DrawDrop);
	}

	private static void ReportUnavailable() => NoitaWorldMod.Instance?.Logger.Warn("Native rain draw call unavailable. Terraria rain remains active.");

	private void DrawDrop(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? source, Color color,
		float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth, Rain rain)
	{
		if (Main.gameMenu || rain.waterStyle != WaterStyleID.Purity || _water.A == 0 ||
			ModContent.GetInstance<NoitaWorldClientConfig>()?.NativeRain != true) {
			batch.Draw(texture, position, source, color, rotation, origin, scale, effects, layerDepth);
			if (rain.waterStyle >= 0 && rain.waterStyle < _stockWaterStyles && ReferenceEquals(texture, TextureAssets.Rain.Value))
				HostForegroundCoverage.Record(HostForegroundCoverage.Kind.Rain, batch, texture, position, source, color,
					rotation, origin, new Vector2(scale), effects);
			return;
		}

		Color tint = new(_water.R * color.R / 255, _water.G * color.G / 255, _water.B * color.B / 255, color.A);
		// Anchor the streak behind the host drop so the leading edge follows Terraria's collision checks.
		Particles.DrawLong(batch, TextureAssets.MagicPixel.Value, Pixel, rain.position - rain.velocity,
			rain.velocity / NoitaScale.Px, tint * (_water.A / 255f), onGrid: true, coverage: HostForegroundCoverage.Kind.Rain);
	}
}
