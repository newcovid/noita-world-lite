using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Bestiary;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Biomes = Terraria.GameContent.Bestiary.BestiaryDatabaseNPCsPopulator.CommonTags.SpawnConditions.Biomes;

namespace NoitaWorld.Content.Creatures;

/// <summary>Stable identities shared by natural spawns, Lua summons, polymorphs, Bestiary and banners.</summary>
public static class LiteEnemyRegistry
{
	public sealed class Enemy(LiteSpawnEntry entry, EntityDef definition)
	{
		public LiteSpawnEntry Entry { get; } = entry;
		public EntityDef Definition { get; } = definition;
		public bool Physics => PhysicsCreature.Accepts(Definition);
		public int NpcType { get; internal set; }
		public int BannerItem { get; internal set; }
		public int BannerTile { get; internal set; }
		public string Name => Entry.Id == "book_physics" ? Language.GetTextValue(ModIdentity.LocalizationPrefix + "EnemyIntegration.Spellbook") : NoitaRuntime.T(Definition.Name);
		public LocalizedText DisplayName => NoitaRuntime.LiveText($"{ModIdentity.LivePrefix}Enemies.{Entry.Id}.DisplayName", () => Name, Entry.Id);
		public LocalizedText BannerName => NoitaRuntime.LiveText($"{ModIdentity.LivePrefix}Enemies.{Entry.Id}.Banner", () =>
			Language.GetTextValue(ModIdentity.LocalizationPrefix + "EnemyIntegration.BannerName", Name), Entry.Id);
		public PngImage Icon()
		{
			PngImage icon = Entry.IconId.Length > 0 ? NoitaRuntime.Image($"data/ui_gfx/animal_icons/{Entry.IconId}.png") : null;
			if (icon != null) return icon;
			foreach (var component in Definition.Components.Where(c => c.Type == "SpriteComponent")) {
				if (!component.Attrs.TryGetValue("image_file", out string file)) continue;
				SpriteDef sprite = SpriteDef.Load(NoitaRuntime.Vfs, file);
				if (sprite == null || NoitaRuntime.Image(sprite.ImageFile) is not { } image) continue;
				if (sprite.Get(null) is not { } animation) return image;
				var rect = animation.Frame(0);
				return image.Crop(rect.X, rect.Y, rect.W, rect.H);
			}
			foreach (var shape in Definition.Components.Where(c => c.Type == "PhysicsImageShapeComponent"))
				if (shape.Attrs.TryGetValue("image_file", out string file) && NoitaRuntime.Image(file) is { } shapeImage) return shapeImage;
			return null;
		}
	}
	private static readonly Dictionary<string, Enemy> Files = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Dictionary<int, Enemy> Types = new();
	public static IReadOnlyCollection<Enemy> All => Types.Values;
	public static Enemy ForFile(string file) => file != null && Files.TryGetValue(WakArchive.Normalize(file), out var enemy) ? enemy : null;
	public static Enemy ForType(int type) => Types.GetValueOrDefault(type);
	internal static string NameForFile(string file)
	{
		if (string.IsNullOrEmpty(file)) return null;
		// ExtraAI carries the current file, including aliases and transformed forms.
		string key = NoitaRuntime.Factory?.Xml.Load(file)?.Name;
		return string.IsNullOrEmpty(key) ? ForFile(file)?.Name : NoitaRuntime.T(key);
	}

	internal static NetworkText NetworkName(NPC npc)
	{
		string file = npc.ModNPC switch { NoitaCreature c => c.File, PhysicsCreature c => c.File, _ => null };
		return ForFile(file)?.DisplayName.ToNetworkText() ?? npc.GetFullNetName();
	}
	public static int TypeFor(string file, int fallback, bool physics = false) =>
		ForFile(file) is { } enemy && enemy.Physics == physics ? enemy.NpcType : fallback;
	public static void Register(Mod mod)
	{
		foreach (var entry in LiteNaturalSpawns.Rules.Entries) {
			var definition = NoitaRuntime.Factory.Xml.Load(entry.File) ?? throw new InvalidOperationException($"Missing Noita enemy: {entry.File}");
			var enemy = new Enemy(entry, definition);
			var tile = new EnemyBannerTile(enemy); mod.AddContent(tile); enemy.BannerTile = tile.Type;
			var item = new EnemyBannerItem(enemy); mod.AddContent(item); enemy.BannerItem = item.Type;
			ModNPC npc = enemy.Physics ? new RegisteredPhysicsCreature(enemy) : new RegisteredCreature(enemy);
			mod.AddContent(npc); enemy.NpcType = npc.Type;
			Types.Add(npc.Type, enemy);
			foreach (string file in entry.Aliases.Prepend(entry.File)) Files.Add(WakArchive.Normalize(file), enemy);
		}
	}
	public static void Clear() { Files.Clear(); Types.Clear(); }
	internal static void Defaults(ModNPC npc, Enemy enemy)
	{
		if (enemy.Entry.Critter) {
			npc.NPC.friendly = true;
			npc.NPC.chaseable = false;
		}
		else {
			npc.Banner = npc.Type;
			npc.BannerItem = enemy.BannerItem;
		}
		var damage = enemy.Definition.Components.FirstOrDefault(c => c.Type == "DamageModelComponent");
		float rawHp = NoitaComponent.ToFloat(damage?.Attrs.GetValueOrDefault("hp"), 1);
		npc.NPC.lifeMax = Difficulty.DefaultLifeMax(enemy.Entry.File, rawHp, enemy.Entry.Boss);
		npc.NPC.boss = enemy.Entry.Boss;
		npc.NPC.npcSlots = enemy.Entry.Boss ? 6 : 1;
	}
	internal static void StaticDefaults(ModNPC npc, Enemy enemy)
	{
		Main.npcFrameCount[npc.Type] = 1;
		NPCID.Sets.ShouldBeCountedAsBoss[npc.Type] = enemy.Entry.Boss;
		if (enemy.Entry.Critter) NPCID.Sets.CountsAsCritter[npc.Type] = true;
		NPCID.Sets.NPCBestiaryDrawOffset[npc.Type] = new NPCID.Sets.NPCBestiaryDrawModifiers { PortraitScale = 1, Scale = 1 };
		if (NoitaRuntime.Texture("enemy-icon:" + enemy.Entry.Id, () => enemy.Icon()?.Upscale(2)) is { } texture)
			TextureAssets.Npc[npc.Type] = texture;
	}
	internal static LiteSpawnEntry SpawnSource(LiteSpawnEntry entry) =>
		LiteNaturalSpawns.Rules.GroupByMember.TryGetValue(entry.Id, out var group)
			? LiteNaturalSpawns.Rules.Entries.Single(leader => leader.Id == group.Leader) : entry;

	internal static void Bestiary(BestiaryEntry bestiary, Enemy enemy)
	{
		var routes = SpawnSource(enemy.Entry).Routes;
		var biomes = routes.SelectMany(route => route.Biomes).Distinct().Where(biome => biome != "any")
			.Select(biome => biome switch {
				"snow" => Biomes.Snow, "jungle" => Biomes.Jungle, "desert" => Biomes.Desert, "ocean" => Biomes.Ocean,
				"dungeon" => Biomes.TheDungeon, "underworld" => Biomes.TheUnderworld, "hallow" => Biomes.TheHallow,
				"corruption" => Biomes.TheCorruption, "crimson" => Biomes.TheCrimson, "mushroom" => Biomes.UndergroundMushroom,
				"temple" => Biomes.TheTemple, _ => Biomes.Surface,
			});
		var layers = routes.SelectMany(route => route.Layers).Distinct().Select(layer => layer switch {
			"sky" => Biomes.Sky, "cavern" => Biomes.Caverns, "underground" => Biomes.Underground,
			"underworld" => Biomes.TheUnderworld, _ => Biomes.Surface,
		});
		foreach (var tag in biomes.Concat(layers).Distinct()) bestiary.Info.Add(tag);
	}
	internal static bool DrawBestiary(NPC npc, SpriteBatch batch, Vector2 screen, Color color)
	{
		if (!npc.IsABestiaryIconDummy) return false;
		Texture2D icon = TextureAssets.Npc[npc.type].Value;
		float scale = Math.Min(1f, 64f / Math.Max(icon.Width, icon.Height));
		batch.Draw(icon, npc.Center - screen, null, color, 0, icon.Size() * .5f, scale, SpriteEffects.None, 0);
		return false;
	}
	// Reuse Terraria's banner cloth and tML's ModBannerTile; only the emblem comes from the user's Noita install.
	internal static PngImage BannerImage(Enemy enemy)
	{
		Texture2D template = ModContent.Request<Texture2D>("Terraria/Images/Tiles_91", ReLogic.Content.AssetRequestMode.ImmediateLoad).Value;
		var pixels = new Color[18 * 54];
		Main.RunOnMainThread(() => template.GetData(0, new Rectangle(0, 0, 18, 54), pixels, 0, pixels.Length)).GetAwaiter().GetResult();
		var result = new PngImage(18, 54);
		for (int i = 0; i < pixels.Length; i++) {
			result.Rgba[i * 4] = pixels[i].R; result.Rgba[i * 4 + 1] = pixels[i].G;
			result.Rgba[i * 4 + 2] = pixels[i].B; result.Rgba[i * 4 + 3] = pixels[i].A;
		}
		if (enemy.Icon() is { } icon) {
			float scale = Math.Min(14f / icon.Width, 26f / icon.Height);
			var small = new PngImage(Math.Max(1, (int)(icon.Width * scale)), Math.Max(1, (int)(icon.Height * scale)));
			for (int y = 0; y < small.Height; y++) for (int x = 0; x < small.Width; x++)
				Array.Copy(icon.Rgba, ((int)(y / scale) * icon.Width + (int)(x / scale)) * 4, small.Rgba, (y * small.Width + x) * 4, 4);
			result.DrawOver(small, (16 - small.Width) / 2, 10 + (26 - small.Height) / 2);
		}
		return result;
	}
}

[Autoload(false)]
public sealed class RegisteredCreature(LiteEnemyRegistry.Enemy enemy) : NoitaCreature
{
	public override string Name => "Enemy_" + enemy.Entry.Id;
	public override LocalizedText DisplayName => enemy.DisplayName;
	protected override bool CloneNewInstances => true;
	protected override string RegisteredFile => enemy.Entry.File;
	protected override bool RegisteredBoss => enemy.Entry.Boss;
	public override void SetDefaults() { base.SetDefaults(); LiteEnemyRegistry.Defaults(this, enemy); }
	public override void SetStaticDefaults() => LiteEnemyRegistry.StaticDefaults(this, enemy);
	public override void SetBestiary(BestiaryDatabase database, BestiaryEntry entry) => LiteEnemyRegistry.Bestiary(entry, enemy);
	public override bool PreDraw(SpriteBatch batch, Vector2 screen, Color color) => LiteEnemyRegistry.DrawBestiary(NPC, batch, screen, color);
}

[Autoload(false)]
public sealed class RegisteredPhysicsCreature(LiteEnemyRegistry.Enemy enemy) : PhysicsCreature
{
	public override string Name => "Enemy_" + enemy.Entry.Id;
	public override LocalizedText DisplayName => enemy.DisplayName;
	protected override bool CloneNewInstances => true;
	protected override string RegisteredFile => enemy.Entry.File;
	protected override bool RegisteredBoss => enemy.Entry.Boss;
	public override void SetDefaults() { base.SetDefaults(); LiteEnemyRegistry.Defaults(this, enemy); }
	public override void SetStaticDefaults() => LiteEnemyRegistry.StaticDefaults(this, enemy);
	public override void SetBestiary(BestiaryDatabase database, BestiaryEntry entry) => LiteEnemyRegistry.Bestiary(entry, enemy);
	public override bool PreDraw(SpriteBatch batch, Vector2 screen, Color color) => LiteEnemyRegistry.DrawBestiary(NPC, batch, screen, color);
}

[Autoload(false)]
public sealed class EnemyBannerTile(LiteEnemyRegistry.Enemy enemy) : ModBannerTile
{
	public override string Name => "EnemyBannerTile_" + enemy.Entry.Id;
	public override string Texture => "Terraria/Images/Tiles_91";
	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		if (NoitaRuntime.Texture("enemy-banner:" + enemy.Entry.Id, () => LiteEnemyRegistry.BannerImage(enemy)) is { } texture)
			TextureAssets.Tile[Type] = texture;
	}
}

[Autoload(false)]
public sealed class EnemyBannerItem(LiteEnemyRegistry.Enemy enemy) : ModItem
{
	public override string Name => "EnemyBanner_" + enemy.Entry.Id;
	public override string Texture => "Terraria/Images/Item_" + ItemID.ZombieBanner;
	protected override bool CloneNewInstances => true;
	public override LocalizedText DisplayName => enemy.BannerName;
	public override LocalizedText Tooltip => Language.GetText(ModIdentity.LocalizationPrefix + "EnemyIntegration.BannerTooltip");
	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = 1;
		if (NoitaRuntime.Texture("enemy-banner:" + enemy.Entry.Id, () => LiteEnemyRegistry.BannerImage(enemy)) is { } texture)
			TextureAssets.Item[Type] = texture;
	}
	public override void SetDefaults() { Item.DefaultToPlaceableTile(enemy.BannerTile); Item.width = 12; Item.height = 28; Item.value = Item.buyPrice(silver: 10); }
}
