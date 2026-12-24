using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Items;

/// <summary>What a Noita item entity file is: its name and description keys, its sprite, whether it carries matter.</summary>
public sealed record ThingInfo(string File, string Key, string NameKey, string DescKey, string Sprite, bool Carries, bool AutoPickup)
{
	internal string InventorySprite { get; init; }
	internal string TabletBodySprite { get; init; }
	internal string TabletHandSprite { get; init; }
	internal Vector2 TabletHandOrigin { get; init; }
	internal string PotionIcon { get; init; }
	internal int PotionCapacity { get; init; }
	internal bool Drinkable { get; init; }
	internal float SpraySpeed { get; init; }
	internal float MinimumSprayPressure { get; init; }
	internal bool RetainStatic { get; init; }
	internal bool VentGas { get; init; }
	internal int SuckMaterialType { get; init; }
	internal int SuckPerFrame { get; init; }
	internal string WithMaterialNameKey { get; init; }
	internal ComponentDef SprayAudio { get; init; }
}

/// <summary>
/// A Noita item that is not loot: emerald tablets, potions and jars, eggs, runestones, stones, instruments...
/// One Terraria item type per Noita entity file, registered from the player's Noita install like the spells. Picked up
/// from the world (<see cref="Pickups"/>) it becomes this item; used, it is thrown back into the world as the entity it
/// was, as in Noita (the right button reads a tablet). A potion keeps its contents both ways. No item comes from
/// nowhere: picking up removes the entity, throwing uses the item up.
/// </summary>
[Autoload(false)]
public class NoitaThing : ModItem
{
	internal const string PotionFile = "data/entities/items/pickup/potion.xml";
	internal const string PowderStashFile = "data/entities/items/pickup/powder_stash.xml";
	private const int PotionPreviewSize = 64;
	private const string PotionPreviewPadding = "PotionPreviewPadding";
	internal const string SunSeedFile = "data/entities/items/pickup/sun/sunseed.xml";
	internal const string EvilEyeFile = "data/entities/items/pickup/evil_eye.xml";
	private Asset<Texture2D> _potionIcon;
	private Asset<Texture2D> _potionTooltipIcon;
	private Asset<Texture2D> _potionFlashMask;
	private Asset<Texture2D> _potionTooltipFlashMask;
	private volatile Dictionary<string, float> _contents = new();
	private Dictionary<string, float> _beforeDrink;
	private uint? _lastDrink, _previousDrink;
	internal long PendingPotionDrink { get; set; }
	internal bool LimitedShopStock { get; set; }
	internal bool StorageSelection { get; set; }
	internal Guid StorageAction { get; set; }
	internal int StorageRoleSlot { get; set; } = -1;
	private sealed record NaturalContainer(Guid Id, Guid Epoch);
	private NaturalContainer _naturalContainer;
	internal Guid ContainerIdentity => _naturalContainer?.Id ?? Guid.Empty;
	internal Guid OwnershipEpoch => _naturalContainer?.Epoch ?? Guid.Empty;

	internal void SetNaturalContainer(Guid identity)
	{
		if (!IsPotion || identity == Guid.Empty || ContainerIdentity != Guid.Empty && ContainerIdentity != identity)
			throw new InvalidDataException("The natural potion container identity cannot be reassigned.");
		_naturalContainer ??= new(identity, Guid.Empty);
	}

	internal void SetOwnershipEpoch(Guid epoch)
	{
		if (_naturalContainer == null || epoch == Guid.Empty)
			throw new InvalidDataException("Only a known natural potion container can receive a valid custody epoch.");
		_naturalContainer = _naturalContainer with { Epoch = epoch };
	}

	public ThingInfo Info { get; }
	internal bool IsSunSeed => Info.File == SunSeedFile;
	internal bool IsEvilEye => Info.File == EvilEyeFile;
	internal bool IsPotion => Info.File == PotionFile;
	internal bool IsPowderStash => Info.File == PowderStashFile;
	internal bool IsContainer => IsPotion || IsPowderStash;
	internal bool IsTablet => LiteItemAcquisition.IsTablet(Info.File);
	internal bool HasContents => Contents.Values.Any(v => float.IsFinite(v) && v > 0);
	private bool Stackable => !Info.Carries && !IsSunSeed && !IsEvilEye && !IsTablet;

	/// <summary>The matter it carries (potions, jars, powder stashes): material → cells.</summary>
	public Dictionary<string, float> Contents => _contents;

	public NoitaThing(ThingInfo info) => Info = info;

	public override string Name => "Thing_" + Info.Key;
	public override string Texture => $"{Mod.Name}/Content/Items/SpellItem";
	protected override bool CloneNewInstances => true;

	public override LocalizedText DisplayName =>
		NoitaRuntime.LiveText($"NoitaWorldLiteLive.Things.{Info.Key}.DisplayName", () => NoitaRuntime.T(Info.NameKey), Info.Key);

	public override LocalizedText Tooltip =>
		NoitaRuntime.LiveText($"NoitaWorldLiteLive.Things.{Info.Key}.Tooltip", () => Info.DescKey.Length > 0 ? NoitaRuntime.T(Info.DescKey) : "", "");

	public override ModItem Clone(Item newEntity)
	{
		var clone = (NoitaThing)base.Clone(newEntity);
		clone._contents = new Dictionary<string, float>(Contents);
		clone._naturalContainer = _naturalContainer;
		return clone;
	}

	public override void SetStaticDefaults()
	{
		// not researchable: a thing is one entity of the world (a tablet, a potion and its matter, the Sampo); a copy
		// from the research menu would come from nothing, and empty
		Item.ResearchUnlockCount = 0;
		Types[WakArchive.Normalize(Info.File)] = Type;
		var tex = NoitaRuntime.Texture("thing:" + Info.File, () => Icon(Info));
		if (tex != null)
			TextureAssets.Item[Type] = tex;
		if (!Main.dedServ && IsContainer && Info.Sprite is { Length: > 0 } bottleSprite)
			_ = NoitaRuntime.Texture4x(bottleSprite);
		if (!Main.dedServ && Info.TabletBodySprite is { Length: > 0 } bodySprite)
			_ = NoitaRuntime.Texture4x(bodySprite);
		if (!Main.dedServ && Info.TabletHandSprite is { Length: > 0 } handSprite)
			_ = NoitaRuntime.Texture4x(handSprite);
		if (!Main.dedServ && Info.PotionIcon is { Length: > 0 } path) {
			_potionIcon = NoitaRuntime.Texture2x(path);
			_potionTooltipIcon = NoitaRuntime.Texture4x(path);
			_potionFlashMask = NoitaRuntime.Texture("potion-flash:" + path, () => PotionFlashImage(path, 2));
			_potionTooltipFlashMask = NoitaRuntime.Texture("potion-flash-4x:" + path, () => PotionFlashImage(path, 4));
		}
		ItemID.Sets.ItemNoGravity[Type] = false;
	}

	private static PngImage PotionFlashImage(string path, int scale)
	{
		PngImage image = NoitaRuntime.Image(path)?.Upscale(scale);
		if (image == null) return null;
		for (int i = 0; i < image.Rgba.Length; i += 4)
			image.Rgba[i] = image.Rgba[i + 1] = image.Rgba[i + 2] = byte.MaxValue;
		return image;
	}

	public override bool PreDrawInInventory(SpriteBatch spriteBatch, Vector2 position, Rectangle frame, Color drawColor, Color itemColor, Vector2 origin, float scale)
	{
		if (InventoryFillTexture() is not { } icon) return true;
		float iconScale = scale * Math.Max(frame.Width, frame.Height) / Math.Max(icon.Width, icon.Height);
		Vector2 snapped = new(MathF.Round(position.X), MathF.Round(position.Y));
		DrawPotion(spriteBatch, icon, snapped, drawColor, iconScale, tooltip: false);
		return false;
	}

	internal void ReplacePotionContents(PotionDrink drink) { _contents = drink.Remaining; RefreshContainerName(); }
	internal void ReplacePotionContents(PotionSpray spray) { _contents = spray.Remaining; RefreshContainerName(); }
	internal void ReplacePotionContents(PotionScoop scoop) { _contents = scoop.Updated; RefreshContainerName(); }

	internal string DominantMaterial(IReadOnlyDictionary<string, float> contents, out double total)
	{
		total = 0;
		float largest = 0;
		string dominant = null;
		bool tied = false;
		if (contents != null) {
			foreach (var (material, count) in contents) {
				if (!(count > 0 && float.IsFinite(count)))
					continue;
				total += count;
				if (count > largest) {
					largest = count;
					dominant = material;
					tied = false;
				}
				else if (count == largest)
					tied = true;
			}
		}
		if (tied && NoitaRuntime.Materials is { } materials)
			dominant = materials.All.FirstOrDefault(material => contents.TryGetValue(material.Name, out float count) && count == largest)?.Name ?? dominant;
		return dominant;
	}

	internal string ResolvedContainerName()
	{
		if (!IsContainer)
			return null;
		string dominant = DominantMaterial(Contents, out double total);
		if (total > 0 && !string.IsNullOrEmpty(dominant)) {
			string materialName = NoitaRuntime.MaterialName(dominant);
			string template = Info.WithMaterialNameKey is { Length: > 0 } key ? NoitaRuntime.T(key) : "";
			if (template.Contains("$0", StringComparison.Ordinal))
				return template.Replace("$0", materialName, StringComparison.Ordinal);
			return $"{materialName} {DisplayName.Value}";
		}
		return Language.GetTextValue(IsPowderStash
			? "Mods.NoitaWorldLite.Fusion.Flask.EmptyPouch"
			: "Mods.NoitaWorldLite.Fusion.Flask.EmptyFlask");
	}

	internal void RefreshContainerName()
	{
		if (!IsContainer || Item == null)
			return;
		if (ResolvedContainerName() is { Length: > 0 } label)
			Item.SetNameOverride(label);
	}

	internal void MarkPotionDrunk(uint presentedAt, Dictionary<string, float> before = null)
	{
		_beforeDrink = before;
		_previousDrink = _lastDrink;
		_lastDrink = presentedAt;
	}

	internal float PotionFlash(bool tooltip)
	{
		uint now = Main.GameUpdateCount;
		uint? stamp = !tooltip && _lastDrink == now ? _previousDrink : _lastDrink;
		return stamp is { } drankAt ? PotionDrink.Flash(now, drankAt) : 0f;
	}

	private Texture2D PotionTexture(bool tooltip = false)
	{
		if (Item.color != Color.Transparent || !ModContent.GetInstance<NoitaWorldClientConfig>().NativePotionFill)
			return null;
		if (tooltip && _potionTooltipIcon is { IsLoaded: true, Value: { IsDisposed: false } large })
			return large;
		return _potionIcon is { IsLoaded: true, Value: { IsDisposed: false } icon } ? icon : null;
	}

	private Texture2D InventoryFillTexture() => _potionIcon is { IsLoaded: true, Value: { IsDisposed: false } icon } &&
		Item.color == Color.Transparent && (HasContents || ModContent.GetInstance<NoitaWorldClientConfig>().NativePotionFill) ? icon : null;

	private void DrawPotion(SpriteBatch spriteBatch, Texture2D icon, Vector2 position, Color drawColor, float iconScale, bool tooltip)
	{
		var contents = !tooltip && _lastDrink == Main.GameUpdateCount && _beforeDrink != null ? _beforeDrink : Contents;
		string dominant = DominantMaterial(contents, out double amount);
		var ink = string.IsNullOrEmpty(dominant) ? null : NoitaRuntime.Materials?[dominant];
		Color liquid = ink == null ? Color.White : new Color(ink.R, ink.G, ink.B);
		Color fillTint = IsPowderStash && amount > 0 ? Color.Lerp(Color.White, liquid, 0.72f) : liquid;
		float baseShade = IsPowderStash ? 1f : 0.85f;
		// imgui_potion_icon.frag draws a small meniscus for a positive fill and uses white for the empty bottle.
		float fill = amount > 0 && Info.PotionCapacity > 0 ? (float)Math.Min(1, amount / Info.PotionCapacity) : 1f;
		float boundary = (0.85f - 0.67f * Math.Max(0.1f, fill)) * icon.Height;
		int upper = Math.Clamp((int)MathF.Ceiling(boundary - 0.5f), 0, icon.Height);
		Vector2 center = new(icon.Width * 0.5f, icon.Height * 0.5f);
		Asset<Texture2D> flashAsset = tooltip && _potionTooltipIcon is { IsLoaded: true, Value: { IsDisposed: false } large } && ReferenceEquals(icon, large)
			? _potionTooltipFlashMask : _potionFlashMask;
		Texture2D flashMask = flashAsset is { IsLoaded: true, Value: { IsDisposed: false } mask } ? mask : null;
		float flash = flashMask != null ? PotionFlash(tooltip) : 0f;
		DrawBand(0, upper, Color.White, 1f);
		DrawBand(upper, icon.Height - upper, fillTint, 1f - flash);
		if (flash > 0f && upper < icon.Height) {
			// The base already supplies coverage. Add the white term with zero source alpha.
			int white = (int)MathF.Round(flash * drawColor.A);
			spriteBatch.Draw(flashMask, position, new Rectangle(0, upper, icon.Width, icon.Height - upper),
				new Color(white, white, white, 0), 0f, center - new Vector2(0f, upper), iconScale, SpriteEffects.None, 0f);
		}

		void DrawBand(int y, int height, Color tint, float fade)
		{
			if (height == 0)
				return;
			float shade = (baseShade / 255f) * fade;
			Color color = new(
				(int)MathF.Round(drawColor.R * tint.R * shade),
				(int)MathF.Round(drawColor.G * tint.G * shade),
				(int)MathF.Round(drawColor.B * tint.B * shade),
				drawColor.A);
			spriteBatch.Draw(icon, position, new Rectangle(0, y, icon.Width, height), color, 0f,
				center - new Vector2(0f, y), iconScale, SpriteEffects.None, 0f);
		}
	}

	public override void SetDefaults()
	{
		Item.width = 20;
		Item.height = 20;
		Item.maxStack = Stackable ? Item.CommonMaxStack : 1;
		Item.useStyle = ItemUseStyleID.Swing;
		Item.useTime = Item.useAnimation = 18;
		Item.noMelee = true;
		Item.noUseGraphic = IsTablet || IsEvilEye; // The hand layer or live held entity draws the item until thrown.
		Item.consumable = !IsSunSeed && !IsEvilEye;
		Item.UseSound = IsContainer || IsSunSeed || IsEvilEye ? null : SoundID.Item1;
		Item.value = IsTablet ? 0 : Item.sellPrice(copper: 50);
		Item.rare = ItemRarityID.Green;
	}

	public override bool CanStack(Item source) => Stackable;

	// The server converts a just-dropped seed into its native entity before offering the host item to another player.
	public override bool CanPickup(Player player) => !IsSunSeed || Main.netMode != NetmodeID.Server || Item.ownTime <= 0 ||
		(uint)Item.ownIgnore >= Main.maxPlayers;

	public override bool AltFunctionUse(Player player) => !IsContainer && !IsSunSeed && !IsEvilEye;

	public override bool CanUseItem(Player player) => !player.shimmering && !IsContainer && !IsSunSeed && !IsEvilEye &&
		(player.altFunctionUse == 2
			? Info.DescKey.Length > 0
			: IsTablet
				? (Main.netMode != NetmodeID.MultiplayerClient || NetworkTabletThrow.CanBegin(player)) &&
					Pickups.CanThrowTablet(player, notify: player.whoAmI == Main.myPlayer)
				: Pickups.CanThrow(player));

	public override bool? UseItem(Player player)
	{
		if (player.whoAmI != Main.myPlayer || IsContainer || IsSunSeed || IsEvilEye)
			return true;
		if (player.altFunctionUse == 2)
			Main.NewText($"{NoitaRuntime.T(Info.NameKey)}: {NoitaRuntime.T(Info.DescKey)}", 160, 230, 160);
		else if (IsTablet && Main.netMode == NetmodeID.SinglePlayer) {
			if (Pickups.Throw(player, this, Main.MouseWorld) != null) {
				Pickups.NoteTabletThrown(player);
				Ledger.Retire("tablet thrown", Type);
				if (--Item.stack <= 0) Item.TurnToAir();
			}
		}
		else if (IsTablet && Main.netMode == NetmodeID.MultiplayerClient)
			NetworkTabletThrow.Request(player, (byte)player.selectedItem, Type, Main.MouseWorld);
		else if (Main.netMode == NetmodeID.MultiplayerClient)
			NetworkStory.RequestThrow(player, Main.MouseWorld);
		else
			Pickups.Throw(player, this, Main.MouseWorld);
		return true;
	}

	/// <summary>Thrown, it is used up (it is in the world again); read, it stays.</summary>
	public override bool ConsumeItem(Player player) => !IsSunSeed && !IsContainer && !IsEvilEye && !IsTablet && player.altFunctionUse != 2;

	public override void ModifyTooltips(List<TooltipLine> tooltips)
	{
		if (IsContainer && ResolvedContainerName() is { Length: > 0 } containerName) {
			Item.SetNameOverride(containerName);
			var nameLine = tooltips.FirstOrDefault(line => line.Mod == "Terraria" && line.Name == "ItemName");
			if (nameLine != null)
				nameLine.Text = containerName;
		}
		if (PotionTexture(tooltip: true) != null) {
			// The panel is measured before drawing. Its chat parser omits whitespace-only lines.
			Vector2 glyph = FontAssets.MouseText.Value.MeasureString("M");
			string row = new('M', (int)MathF.Ceiling(PotionPreviewSize / Math.Max(1f, glyph.X)));
			int rows = (int)MathF.Ceiling(PotionPreviewSize / Math.Max(1f, glyph.Y));
			tooltips.Add(new TooltipLine(Mod, "PotionPreview", row));
			for (int i = 1; i < rows; i++)
				tooltips.Add(new TooltipLine(Mod, PotionPreviewPadding + i, "M"));
		}
		foreach (var (material, amount) in Contents.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value))
			tooltips.Add(new TooltipLine(Mod, "Contents", $"{NoitaRuntime.MaterialName(material)} {amount:0}"));
		if (IsContainer) {
			if (Info.Drinkable) tooltips.Add(new TooltipLine(Mod, "Drink", Language.GetTextValue("Mods.NoitaWorldLite.Fusion.Flask.Drink")));
			tooltips.Add(new TooltipLine(Mod, "Use", Language.GetTextValue(IsPowderStash
				? "Mods.NoitaWorldLite.Fusion.Flask.UsePouch"
				: "Mods.NoitaWorldLite.Fusion.Flask.Use")));
			tooltips.Add(new TooltipLine(Mod, "Scoop", Language.GetTextValue(IsPowderStash
				? "Mods.NoitaWorldLite.Fusion.Flask.ScoopPouch"
				: "Mods.NoitaWorldLite.Fusion.Flask.Scoop")));
		}
	}

	public override bool PreDrawTooltipLine(DrawableTooltipLine line, ref int yOffset)
	{
		if (line.Mod != Mod.Name) return true;
		if (line.Name.StartsWith(PotionPreviewPadding, StringComparison.Ordinal)) return false;
		if (line.Name != "PotionPreview") return true;
		if (PotionTexture(tooltip: true) is { } icon)
			DrawPotion(Main.spriteBatch, icon, new Vector2(line.X + PotionPreviewSize / 2, line.Y + PotionPreviewSize / 2), Color.White,
				(float)PotionPreviewSize / Math.Max(icon.Width, icon.Height), tooltip: true);
		return false;
	}

	public override void OnCreated(ItemCreationContext context)
	{
		if (context is RecipeItemCreationContext) Ledger.Note("crafted native item", Item);
		if (context is BuyItemCreationContext) {
			Ledger.Note("shop flask", Item);
			LimitedShopStock = false;
		}
		RefreshContainerName();
	}

	public override void SaveData(TagCompound tag)
	{
		SaveFormat.Write(tag);
		if (ContainerIdentity is var identity && identity != Guid.Empty)
			tag["containerIdentity"] = identity.ToString("N");
		if (OwnershipEpoch is var epoch && epoch != Guid.Empty)
			tag["ownershipEpoch"] = epoch.ToString("N");
		if (Contents.Count > 0)
			tag["contents"] = Contents.Select(kv => new TagCompound { ["m"] = kv.Key, ["n"] = kv.Value }).ToList();
	}

	public override void LoadData(TagCompound tag)
	{
		SaveFormat.Check(tag);
		StorageSelection = false;
		StorageAction = Guid.Empty;
		StorageRoleSlot = -1;
		_naturalContainer = null;
		if (tag.ContainsKey("containerIdentity")) {
			if (!Guid.TryParseExact(tag.GetString("containerIdentity"), "N", out var identity))
				throw new InvalidDataException("The natural potion container identity is invalid.");
			SetNaturalContainer(identity);
		}
		if (tag.ContainsKey("ownershipEpoch")) {
			if (!Guid.TryParseExact(tag.GetString("ownershipEpoch"), "N", out var epoch))
				throw new InvalidDataException("The natural potion custody epoch is invalid.");
			SetOwnershipEpoch(epoch);
		}
		var contents = new Dictionary<string, float>();
		foreach (TagCompound c in tag.GetList<TagCompound>("contents"))
			contents[c.GetString("m")] = c.GetFloat("n");
		_contents = contents;
		RefreshContainerName();
	}

	public override void NetSend(BinaryWriter writer)
	{
		if (IsPotion) {
			Guid identity = ContainerIdentity;
			writer.Write((byte)((identity != Guid.Empty ? 1 : 0) | (StorageSelection ? 2 : 0) |
				(StorageAction != Guid.Empty ? 4 : 0)));
			if (identity != Guid.Empty) {
				writer.Write(identity.ToByteArray());
				writer.Write(OwnershipEpoch.ToByteArray());
			}
			if (StorageAction != Guid.Empty) {
				writer.Write(StorageAction.ToByteArray());
				writer.Write((sbyte)StorageRoleSlot);
			}
		}
		var contents = Contents;
		writer.Write(contents.Count);
		foreach (var (m, n) in contents) {
			writer.Write(m);
			writer.Write(n);
		}
	}

	public override void NetReceive(BinaryReader reader)
	{
		_naturalContainer = null;
		byte potionFlags = IsPotion ? reader.ReadByte() : (byte)0;
		StorageSelection = (potionFlags & 2) != 0;
		StorageAction = Guid.Empty;
		StorageRoleSlot = -1;
		if ((potionFlags & 1) != 0) {
			SetNaturalContainer(NoitaWorld.Core.Multiplayer.Protocol.Guid(reader));
			Guid epoch = NoitaWorld.Core.Multiplayer.Protocol.Guid(reader);
			if (epoch != Guid.Empty) SetOwnershipEpoch(epoch);
		}
		if ((potionFlags & 4) != 0) {
			StorageAction = NoitaWorld.Core.Multiplayer.Protocol.Guid(reader);
			StorageRoleSlot = reader.ReadSByte();
			if (StorageAction == Guid.Empty || StorageRoleSlot is < -1 or >= 50 || ContainerIdentity == Guid.Empty)
				throw new InvalidDataException("The native storage action does not describe an exact role carrier.");
		}
		var contents = new Dictionary<string, float>();
		int count = reader.ReadInt32();
		for (int i = 0; i < count; i++)
			contents[reader.ReadString()] = reader.ReadSingle();
		// tML can populate a visible chest slot on the network loop.
		_contents = contents;
		RefreshContainerName();
	}

	/// <summary>The item's icon: its sprite's first frame (an animated sprite's default animation), upscaled 2×.</summary>
	private static PngImage Icon(ThingInfo info) =>
		(IconFrame(info.Sprite) ?? IconFrame(info.InventorySprite))?.Upscale(2);

	private static PngImage IconFrame(string path)
	{
		if (string.IsNullOrEmpty(path) || NoitaRuntime.Vfs == null)
			return null;
		SpriteDef def = SpriteDef.Load(NoitaRuntime.Vfs, path);
		PngImage img = def == null ? null : NoitaRuntime.Image(def.ImageFile);
		if (img == null)
			return null;
		RectAnimation anim = def.Get(def.DefaultAnimation);
		if (anim != null && anim.FrameWidth > 0) {
			var (x, y, w, h) = anim.Frame(0);
			img = img.Crop(x, y, w, h);
		}
		return img;
	}

	// ---- the catalogue ------------------------------------------------------------------------------------------------

	private static readonly Regex Loot = new(@"^data/entities/items/(wand_|.*_wand|starting_|shop_|pickup/(heart|goldnugget|bloodmoney|perk|give_all_perks|test/)|orbs/|.*/test/|easter/)",
		RegexOptions.Compiled);

	/// <summary>Explicit ordinary-world pickups outside the egg catalogue.</summary>
	public static readonly string[] Elsewhere = { PotionFile, PowderStashFile, SunSeedFile };

	/// <summary>
	/// The Noita item files that become things: entities with an ItemComponent under data/entities/items, except loot
	/// (wands, hearts, gold: Terraria items of their own), the orbs (their pickup script takes them in) and perks; and
	/// <see cref="Elsewhere"/>.
	/// </summary>
	public static List<ThingInfo> Scan(NoitaVfs vfs, EntityXml xml)
	{
		var list = new List<ThingInfo>();
		var keys = new HashSet<string>();
		foreach (string file in vfs.List("data/entities/items/pickup/egg_").Where(f => f.EndsWith(".xml")).OrderBy(f => f, System.StringComparer.Ordinal)
			.Concat(Elsewhere.Where(vfs.Exists)).Concat(LiteItemAcquisition.Rules.EntityFiles).Distinct(StringComparer.Ordinal)) {
			if (Loot.IsMatch(file) || file.Contains("/base_") || file.EndsWith("_base.xml"))
				continue;
			EntityDef def;
			try {
				def = xml.Load(file);
			}
			catch (System.Exception) {
				continue;
			}
			ComponentDef item = def?.Components.FirstOrDefault(c => c.Type == "ItemComponent");
			// spell cards and wands are Terraria's spell and wand items
			if (item == null || def.Components.Any(c => c.Type == "ItemActionComponent" ||
				c.Type == "AbilityComponent" && c.Attrs.TryGetValue("use_gun_script", out string g) && g == "1"))
				continue;
			string key = Regex.Replace(file.StartsWith("data/entities/items/") ? file["data/entities/items/".Length..^4] : Path.GetFileNameWithoutExtension(file), "[^A-Za-z0-9]", "_");
			if (!keys.Add(key))
				continue;
			ComponentDef ui = def.Components.FirstOrDefault(c => c.Type == "UIInfoComponent");
			string name = Attr(item, "item_name") is { Length: > 0 } n ? n : Attr(ui, "name");
			if (name.Length == 0)
				name = def.Name;
			// The Sun Seed's world sprite is a fog mask, and the Evil Eye's first child sprite is its laser orb. Use the authored ui_sprite.
			string sprite = file == SunSeedFile || file == EvilEyeFile || LiteItemAcquisition.IsTablet(file) ? Attr(item, "ui_sprite") :
				def.Components.Concat(def.Children.SelectMany(ch => ch.Components)).Where(c => c.Type == "SpriteComponent")
					.OrderBy(c => Attr(c, "_tags") is var t && t.Contains("enabled_in_world") ? 0 : t.Contains("enabled_in_hand") || t.Contains("enabled_in_inventory") || t.Contains("orb_discovered") ? 2 : 1)
					.Select(c => Attr(c, "image_file")).FirstOrDefault(f => f.Length > 0) ?? Attr(item, "ui_sprite");
			bool carries = def.Components.Any(c => c.Type == "MaterialInventoryComponent");
			bool tablet = LiteItemAcquisition.IsTablet(file);
			var hand = tablet ? def.Components.FirstOrDefault(c => c.Type == "SpriteComponent" &&
				Attr(c, "_tags").Split(',').Contains("enabled_in_hand")) : null;
			var thing = new ThingInfo(file, key, name, Attr(item, "ui_description"), sprite, carries, Attr(item, "auto_pickup") == "1") {
				InventorySprite = Attr(item, "ui_sprite"),
				TabletBodySprite = tablet
					? Attr(def.Components.FirstOrDefault(c => c.Type == "PhysicsImageShapeComponent"), "image_file") : null,
				TabletHandSprite = Attr(hand, "image_file"),
				TabletHandOrigin = new(ReadFloat(hand, "offset_x"), ReadFloat(hand, "offset_y")),
			};
			if (file is PotionFile or PowderStashFile && carries &&
				def.Components.FirstOrDefault(c => c.Type == "MaterialSuckerComponent") is { } sucker &&
				int.TryParse(Attr(sucker, "barrel_size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int capacity) && capacity > 0) {
				var potion = def.Components.FirstOrDefault(c => c.Type == "PotionComponent");
				var ability = def.Components.FirstOrDefault(c => c.Type == "AbilityComponent");
				int suckType = int.TryParse(Attr(sucker, "material_type"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mt) ? mt : 0;
				int suckPerFrame = int.TryParse(Attr(sucker, "num_cells_sucked_per_frame"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int spf) && spf > 0
					? spf : (suckType == PotionScoop.PowderMaterialType ? PotionScoop.DefaultPowderPerFrame : PotionScoop.DefaultLiquidPerFrame);
				thing = thing with {
					PotionIcon = Attr(item, "ui_sprite"), PotionCapacity = capacity,
					Drinkable = Attr(item, "drinkable") is not ("0" or "false"),
					SpraySpeed = ReadFloat(potion, "spray_velocity_coeff"),
					MinimumSprayPressure = ReadFloat(potion, "spray_velocity_normalized_min"),
					RetainStatic = Attr(potion, "dont_spray_static_materials") is "1" or "true",
					VentGas = Attr(potion, "dont_spray_just_leak_gas_materials") is "1" or "true",
					SuckMaterialType = suckType,
					SuckPerFrame = suckPerFrame,
					WithMaterialNameKey = Attr(ability, "ui_name"),
					SprayAudio = def.Components.FirstOrDefault(c => c.Type == "AudioLoopComponent" &&
						Attr(c, "_tags").Split(',').Contains("sound_spray")),
				};
			}
			list.Add(thing);
		}
		return list;
	}

	private static float ReadFloat(ComponentDef component, string name) =>
		float.TryParse(Attr(component, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f;

	private static string Attr(ComponentDef c, string name) => c != null && c.Attrs.TryGetValue(name, out string v) ? v : "";

	/// <summary>The thing item type for an entity file (0: none).</summary>
	public static int TypeFor(string file) => Types.TryGetValue(WakArchive.Normalize(file), out int t) ? t : 0;

	/// <summary>Maps variant potion entities (such as alchemist-thrown bottles) onto the standard carried flask type.</summary>
	internal static int ItemTypeForEntity(string file)
	{
		string normalized = WakArchive.Normalize(file ?? "");
		if (normalized is "data/entities/items/pickup/potion_aggressive.xml"
			or "data/entities/items/pickup/potion_empty.xml"
			or "data/entities/items/pickup/potion_water.xml"
			or "data/entities/items/pickup/potion_random_material.xml")
			return TypeFor(PotionFile);
		return TypeFor(normalized);
	}

	internal static readonly Dictionary<string, int> Types = new(System.StringComparer.Ordinal);

	public override void Unload() => Types.Clear();

	/// <summary>Formats a number as Noita writes it in the material inventory.</summary>
	internal static string Num(float v) => v.ToString(CultureInfo.InvariantCulture);
}
