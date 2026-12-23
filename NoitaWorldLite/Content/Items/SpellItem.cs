using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Items;

/// <summary>
/// One Terraria item type per Noita spell, registered at load time from the player's Noita install.
/// Icon = Noita's spell-type card background + spell icon, upscaled 2×. Name/description come from Noita's translations.
/// </summary>
[Autoload(false)]
public class SpellItem : ModItem
{
	private const string CardIdTag = "cardId";
	public ActionInfo Action { get; }
	internal Guid CardId { get; set; }
	internal bool LimitedShopStock { get; set; }

	/// <summary>Remaining uses for limited spells (-1 = unlimited).</summary>
	public int UsesRemaining { get; set; } = -1;

	public SpellItem(ActionInfo action) => Action = action;

	public override string Name => "Spell_" + Action.Id;
	public override string Texture => $"{Mod.Name}/Content/Items/SpellItem";
	protected override bool CloneNewInstances => true;

	public override LocalizedText DisplayName => NoitaRuntime.LiveText($"{ModIdentity.LivePrefix}Spells.{Action.Id}.DisplayName", () => NoitaRuntime.T(Action.NameKey), Action.Id);
	public override LocalizedText Tooltip => NoitaRuntime.LiveText($"{ModIdentity.LivePrefix}Spells.{Action.Id}.Tooltip", () => NoitaRuntime.T(Action.DescriptionKey), "");

	public static string TypeKey(ActionType t) => t switch {
		ActionType.Projectile => "projectile",
		ActionType.StaticProjectile => "static_projectile",
		ActionType.Modifier => "modifier",
		ActionType.DrawMany => "draw_many",
		ActionType.Material => "material",
		ActionType.Utility => "utility",
		ActionType.Passive => "passive",
		_ => "other",
	};

	internal static string IconPath(ActionInfo action) =>
		!string.IsNullOrEmpty(action.Sprite) && NoitaRuntime.Image(action.Sprite) != null
			? action.Sprite : "data/ui_gfx/gun_actions/unidentified.png";

	public static PngImage CardImage(ActionInfo a)
	{
		PngImage bg = NoitaRuntime.Image($"data/ui_gfx/inventory/item_bg_{TypeKey(a.Type)}.png");
		PngImage icon = NoitaRuntime.Image(IconPath(a));
		if (bg == null)
			return icon?.Upscale(2);
		var card = new PngImage(bg.Width, bg.Height, (byte[])bg.Rgba.Clone());
		if (icon != null)
			card.DrawOver(icon, (bg.Width - icon.Width) / 2, (bg.Height - icon.Height) / 2);
		return card.Upscale(2);
	}

	/// <summary>
	/// Journey research: one card, as Terraria asks of its weapons, spell tomes and rare drops. A card duplicated from
	/// the research menu is a fresh one (SetDefaults: all its uses), the same item a shop sells.
	/// </summary>
	public const int ResearchCount = 1;

	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = ResearchCount;
		var tex = NoitaRuntime.Texture("card:" + Action.Id, () => CardImage(Action));
		if (tex != null)
			TextureAssets.Item[Type] = tex;
	}

	public override void AddRecipes() => LiteAcquisition.AddRecipes(this);

	public override void SetDefaults()
	{
		CardId = Guid.NewGuid();
		Item.width = 40;
		Item.height = 40;
		Item.maxStack = Item.CommonMaxStack;
		Item.value = Item.sellPrice(copper: Action.Price * 25);
		if (LiteAcquisition.Rules.Spells.TryGetValue(Action.Id, out var entry)) {
			int price = entry.Routes.Where(route => route.PriceCopper > 0 && LiteAcquisition.Rules.Sources[route.Source].Kind == "shop")
				.Select(route => route.PriceCopper).DefaultIfEmpty(int.MaxValue).Min();
			Item.value = Math.Min(Item.value, price);
		}
		Item.rare = Action.SpawnLevels.Length == 0 ? ItemRarityID.Purple : RarityFor(Action.SpawnLevels);
		UsesRemaining = Action.MaxUses;
	}

	private static int RarityFor(int[] levels)
	{
		int min = int.MaxValue;
		foreach (int l in levels)
			min = System.Math.Min(min, l);
		return min switch {
			<= 1 => ItemRarityID.White,
			2 => ItemRarityID.Blue,
			3 => ItemRarityID.Green,
			4 => ItemRarityID.Orange,
			5 => ItemRarityID.LightRed,
			6 => ItemRarityID.Pink,
			_ => ItemRarityID.Red,
		};
	}

	public override bool CanStack(Item source) =>
		source.ModItem is SpellItem spell && spell.Action.Id == Action.Id && spell.UsesRemaining == UsesRemaining;

	public override bool CanStackInWorld(Item source) => CanStack(source);

	internal static void RegisterStorageComparison(Mod mod)
	{
		if (!ModLoader.TryGetMod("MagicStorage", out var storage)) return;
		// Magic Storage compares a temporary save tag after tML's ordinary stacking checks.
		// The stack identity is only needed for inventory transactions and real saves.
		try {
			storage.Call("Create Aggregator", mod, "SpellCards", (Func<Item, bool>)(item => item.ModItem is SpellItem), null,
				(Action<ModItem, TagCompound>)((item, tag) => { if (item is SpellItem) tag.Remove(CardIdTag); }));
		}
		catch (Exception error) {
			mod.Logger.Warn($"Could not register Magic Storage spell card aggregator (version {storage.Version}).", error);
		}
	}

	public override void OnCreated(ItemCreationContext context)
	{
		if (context is RecipeItemCreationContext) Ledger.Note("crafted spell", Item);
		if (context is BuyItemCreationContext) {
			Ledger.Note("shop spell", Item);
			LimitedShopStock = false;
		}
		if (context is JourneyDuplicationItemCreationContext or BuyItemCreationContext) {
			CardId = Guid.NewGuid();
			if (context is JourneyDuplicationItemCreationContext) UsesRemaining = Action.MaxUses;
			Item.NetStateChanged();
		}
	}

	public override void SplitStack(Item source, int numToTransfer)
	{
		if (numToTransfer < source.stack)
			CardId = Guid.NewGuid();
	}

	public override void ModifyTooltips(List<TooltipLine> tooltips)
	{
		if (Action.Id == "SUMMON_PORTAL") {
			string explanation = Language.GetTextValue(ModIdentity.LocalizationPrefix + "SpellAdaptations.ReturnPortal");
			var description = tooltips.FirstOrDefault(t => t.Mod == "Terraria" && t.Name == "Tooltip0");
			if (description != null) description.Text = explanation;
			else tooltips.Add(new TooltipLine(Mod, "LiteEffect", explanation));
		}
		var lines = new List<string>();
		foreach (WandStatText.Row row in WandStatText.SpellRows(Action, UsesRemaining, NoitaRuntime.T))
			lines.Add($"{row.Label}: {row.Value}");
		foreach (string stat in SpellStats.Describe(Action))
			lines.Add(stat);
		int insertAt = tooltips.FindIndex(t => t.Name == "Tooltip0");
		if (insertAt < 0)
			insertAt = tooltips.Count;
		for (int i = 0; i < lines.Count; i++)
			tooltips.Insert(insertAt + i, new TooltipLine(Mod, "NoitaStat" + i, lines[i]) { OverrideColor = new Color(200, 200, 160) });
	}

	public override void NetSend(BinaryWriter writer)
	{
		writer.Write(UsesRemaining);
		writer.Write(CardId.ToByteArray());
	}

	public override void NetReceive(BinaryReader reader)
	{
		UsesRemaining = reader.ReadInt32();
		CardId = new Guid(reader.ReadBytes(16));
	}

	public override void SaveData(TagCompound tag)
	{
		SaveFormat.Write(tag);
		tag[CardIdTag] = CardId.ToString("N");
		if (Action.MaxUses > 0)
			tag["uses"] = UsesRemaining;
	}

	public override void LoadData(TagCompound tag)
	{
		SaveFormat.Check(tag);
		if (Guid.TryParse(tag.GetString(CardIdTag), out var id) && id != Guid.Empty)
			CardId = id;
		if (tag.ContainsKey("uses"))
			UsesRemaining = tag.GetInt("uses");
	}
}

/// <summary>A spell's modifier stats as Noita's spell tooltip lists them, from reflecting its action (numbers cached per spell).</summary>
public static class SpellStats
{
	private static readonly Dictionary<string, float[]> Values = new();
	private static readonly string[] Fields = ["fire_rate_wait", "", "spread_degrees", "speed_multiplier", "damage_projectile_add", "damage_electricity_add", "damage_fire_add", "damage_explosion_add", "explosion_radius", "bounces", "damage_critical_chance", "knockback_force"];
	public static float[] Numeric(string id)
	{
		if (Values.TryGetValue(id, out var values)) return values;
		if (NoitaRuntime.Engine == null) return null;
		var (data, _, reload) = NoitaRuntime.Engine.Reflect(id);
		values = Fields.Select(key => key == "" ? reload : data.F(key)).ToArray();
		Values[id] = values;
		return values;
	}
	public static void Receive(string id, float[] values) => Values[id] = values;

	/// <summary>The non-zero modifier stats with Noita's icons, labels and values (signed, in the current language).</summary>
	public static List<WandStatText.Row> Rows(ActionInfo a)
	{
		var rows = new List<WandStatText.Row>();
		if (Numeric(a.Id) is not { } values)
			return rows;
		Func<string, string> t = NoitaRuntime.T;
		void Add(string icon, string key, float v, Func<float, string> format, bool mult = false)
		{
			if (mult ? v == 1 || v == 0 : v == 0)
				return;
			rows.Add(new WandStatText.Row(WandStatText.IconDir + icon, t(key), format(v)));
		}
		string Plus(float v) => v.ToString("+0.#;-0.#", CultureInfo.InvariantCulture);
		Add("icon_fire_rate_wait.png", "$inventory_mod_castdelay", values[0], v => WandStatText.Seconds(v, t, signed: true));
		Add("icon_reload_time.png", "$inventory_mod_rechargetime", values[1], v => WandStatText.Seconds(v, t, signed: true));
		Add("icon_spread_degrees.png", "$inventory_mod_spread", values[2], v => WandStatText.Degrees(v, t, signed: true));
		Add("icon_speed_multiplier.png", "$inventory_mod_speed", values[3], v => "×" + v.ToString("0.##", CultureInfo.InvariantCulture), mult: true);
		Add("icon_damage_projectile.png", "$inventory_mod_damage", values[4] * 25, Plus);
		Add("icon_damage_electricity.png", "$inventory_mod_damage_electric", values[5] * 25, Plus);
		Add("icon_damage_fire.png", "$inventory_mod_damage_fire", values[6] * 25, Plus);
		Add("icon_damage_explosion.png", "$inventory_mod_damage_explosion", values[7] * 25, Plus);
		Add("icon_explosion_radius.png", "$inventory_mod_explosion_radius", values[8], Plus);
		Add("icon_bounces.png", "$inventory_mod_bounces", values[9], v => v.ToString("+0;-0", CultureInfo.InvariantCulture));
		Add("icon_damage_critical_chance.png", "$inventory_mod_critchance", values[10], v => v.ToString("+0'%';-0'%'", CultureInfo.InvariantCulture));
		Add("icon_knockback.png", "$inventory_mod_knockback", values[11], Plus);
		return rows;
	}

	/// <summary>The same stats as "label: value" lines for Terraria's tooltip.</summary>
	public static IEnumerable<string> Describe(ActionInfo a) => Rows(a).Select(r => $"{r.Label}: {r.Value}");

	public static void Clear() => Values.Clear();
}
