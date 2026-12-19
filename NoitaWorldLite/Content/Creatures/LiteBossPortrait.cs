using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using ReLogic.Content;
using Terraria;

namespace NoitaWorld.Content.Creatures;

internal sealed class LiteBossPortrait(Asset<Texture2D> image)
{
	private readonly record struct Layer(PngImage Image, Point Position, float Z);

	internal static LiteBossPortrait Load(LiteEnemyRegistry.Enemy boss)
	{
		if (Main.dedServ) return null;
		var asset = NoitaRuntime.Texture($"boss-portrait:{boss.Entry.Id}", () => Build(boss));
		return asset == null ? null : new(asset);
	}

	internal void Draw(SpriteBatch batch, Rectangle area, Color mask)
	{
		if (image is not { IsLoaded: true, Value: { IsDisposed: false } texture })
			return;
		float scale = Math.Min((area.Width * .82f) / texture.Width, (float)Math.Max(1, area.Height - 150) / texture.Height);
		Rectangle destination = new(0, 0, Math.Max(1, (int)(texture.Width * scale)), Math.Max(1, (int)(texture.Height * scale)));
		destination.Offset(area.Center - destination.Center);
		batch.Draw(texture, destination, mask);
	}

	private static PngImage Build(LiteEnemyRegistry.Enemy boss)
	{
		// Paths are entity-relative. They select the visible body rather than the inherited humanoid or a health bar.
		string[] files = boss.Entry.Id switch {
			"boss_dragon" => ["data/enemies_gfx/dragon_head.xml"],
			"boss_limbs" => ["body.xml", "eyeA.xml", "eyeB.xml"],
			"boss_meat" or "boss_pit" or "boss_robot" or "boss_centipede" => ["body.xml"],
			"boss_alchemist" => ["boss_alchemist_sprite.xml"],
			"parallel_alchemist" or "parallel_tentacles" => ["sprite.xml"],
			"boss_ghost" => ["body.xml", "eye.xml"],
			"islandspirit" => ["boss_spirit_sprite.xml"],
			"fish_giga" => ["body.png", "eye.xml", "tentacle_1.png", "tentacle_2.png", "tentacle_3.png", "tentacle_4.png"],
			"maggot_tiny" => ["data/enemies_gfx/maggot_tiny_head.xml"],
			"boss_wizard" => ["wizard_body.xml", "wizard_helmet.xml"],
			_ => [boss.Entry.Id + ".png"],
		};
		string directory = boss.Entry.File[..(boss.Entry.File.LastIndexOf('/') + 1)];
		var layers = new List<Layer>(files.Length);
		foreach (string file in files) {
			string path = file.StartsWith("data/", StringComparison.Ordinal) ? file : directory + file;
			var component = FindSprite(boss.Definition, path);
			Point translation = Point.Zero;
			if (component == null && boss.Entry.Id == "fish_giga") {
				foreach (EntityDef child in boss.Definition.Children) {
					component = FindSprite(child, path);
					if (component == null) continue;
					var transform = child.Components.FirstOrDefault(c => c.Type == "InheritTransformComponent")?.Objects.GetValueOrDefault("Transform");
					translation = new((int)NoitaComponent.ToFloat(transform?.GetValueOrDefault("position.x"), 0),
						(int)NoitaComponent.ToFloat(transform?.GetValueOrDefault("position.y"), 0));
					break;
				}
			}
			if (ReadLayer(path, component, file == "eye.xml" && boss.Entry.Id == "fish_giga" ? "opened" : null) is { } layer)
				layers.Add(layer with { Position = layer.Position + translation });
		}
		if (layers.Count == 0) return null;
		int left = layers.Min(l => l.Position.X), top = layers.Min(l => l.Position.Y);
		int right = layers.Max(l => l.Position.X + l.Image.Width), bottom = layers.Max(l => l.Position.Y + l.Image.Height);
		var canvas = new PngImage(right - left, bottom - top);
		foreach (var layer in layers.OrderByDescending(l => l.Z))
			canvas.DrawOver(layer.Image, layer.Position.X - left, layer.Position.Y - top);
		return canvas.Upscale(Math.Clamp(256 / Math.Max(canvas.Width, canvas.Height), 1, 8));
	}

	private static ComponentDef FindSprite(EntityDef definition, string path) =>
		definition.Components.FirstOrDefault(c => c.Type is "SpriteComponent" or "PhysicsImageShapeComponent" &&
			string.Equals(c.Attr("image_file"), path, StringComparison.OrdinalIgnoreCase));

	private static Layer? ReadLayer(string path, ComponentDef component, string animationName)
	{
		if (SpriteDef.Load(NoitaRuntime.Vfs, path) is not { } sprite ||
			NoitaRuntime.Image(sprite.ImageFile) is not { } source)
			return null;
		var animation = sprite.Get(animationName ?? component?.Attr("rect_animation"));
		var (x, y, width, height) = animation is { FrameWidth: > 0, FrameHeight: > 0 }
			? animation.Frame(0) : (0, 0, source.Width, source.Height);
		float anchorX = animation is { HasOffset: true } ? animation.OffsetX : NoitaComponent.ToFloat(component?.Attr("offset_x"), sprite.OffsetX);
		float anchorY = animation is { HasOffset: true } ? animation.OffsetY : NoitaComponent.ToFloat(component?.Attr("offset_y"), sprite.OffsetY);
		int left = Math.Max(0, x + width), top = Math.Max(0, y + height), right = x, bottom = y;
		for (int row = Math.Max(y, 0); row < Math.Min(y + height, source.Height); row++) {
			for (int col = Math.Max(x, 0); col < Math.Min(x + width, source.Width); col++) {
				if (source.Rgba[(row * source.Width + col) * 4 + 3] == 0) continue;
				left = Math.Min(left, col); top = Math.Min(top, row);
				right = Math.Max(right, col + 1); bottom = Math.Max(bottom, row + 1);
			}
		}
		if (right <= left || bottom <= top) return null;
		return new(source.Crop(left, top, right - left, bottom - top),
			new Point(left - x - (int)MathF.Round(anchorX), top - y - (int)MathF.Round(anchorY)),
			EntityDrawOrder.Depth(NoitaComponent.ToFloat(component?.Attr("z_index"), 1)));
	}
}
