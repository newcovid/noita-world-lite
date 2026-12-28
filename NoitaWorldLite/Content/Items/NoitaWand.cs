using NoitaWorld.Core;
using System;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.Multiplayer;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Items;

/// <summary>A Noita wand: per-item stats, spell slots, mana and timers; casting runs Noita's gun.lua.</summary>
public class NoitaWand : ModItem
{
	public override string Texture => $"{Mod.Name}/Content/Items/NoitaWand";
	public Guid NetworkId = Guid.NewGuid();
	public uint NetworkRevision;
	internal bool StorageSelection { get; set; }
	internal byte PerkUpgrades;
	internal bool Edited;
	internal string LiteSource;
	internal bool LimitedShopStock { get; set; }
	internal bool GroundPickupNoticePending;
	internal byte[] GroundWandTemplate;
	internal string GroundWandFile;
	internal Guid NativeWandId;
	internal Guid GroundDropId, GroundDeliveryId, GroundCarryId;
	internal float NpcPickupRadius;
	internal bool NpcPickupToFull;
	private long _npcPickupReadyFrame;
	public WandState State { get; set; } = NewState();
	private sealed record ManaSample(NetworkPeer Peer, float Mana, long Frame, WandRechargeWindow Window);
	private ManaSample _manaSample;
	private long _manaLoadedAt = Frame;

	internal void ReceiveMana(float mana, WandRechargeWindow window, long frame, double age)
	{
		State.Mana = mana;
		_manaSample = new(NetworkSession.Client, mana, window.RebaseFrame(frame, age), window);
	}

	internal (float Mana, long Frame, WandRechargeWindow Window) ProjectedMana(long frame)
	{
		if (_manaSample is { } sample && sample.Peer == NetworkSession.Client) {
			long elapsed = Math.Max(0, frame - sample.Frame);
			return (sample.Window.Project(sample.Mana, State.Stats.ManaMax, State.Stats.ManaChargeSpeed, elapsed),
				Math.Max(frame, sample.Frame), sample.Window.Advance(elapsed));
		}
		WandRechargeWindow baseline = default;
		return (baseline.Project(State.Mana, State.Stats.ManaMax, State.Stats.ManaChargeSpeed, frame - _manaLoadedAt), frame, baseline);
	}

	internal WandState DisplayState(ref long frame) => OwnerCastRuntime.DisplayState(this, ref frame);
	/// <summary>Progression tier 0..7 (damage multiplier and digging bonus).</summary>
	public int Tier { get; set; }
	/// <summary>Index into Noita's data/items_gfx/wands/wand_XXXX.png (0..999); used when SpritePath is empty.</summary>
	public int SpriteId { get; set; }
	/// <summary>Noita sprite of this wand (png or sprite xml), with grip and tip in sprite pixels.</summary>
	public string SpritePath { get; set; } = "";
	public float GripX { get; set; }
	public float GripY { get; set; }
	public float TipX { get; set; }
	public float TipY { get; set; }
	/// <summary>Noita wand level it was generated at (1-6, 10), 0 = hand made.</summary>
	public int Level { get; set; }
	public string WandName { get; set; } = "";
	/// <summary>A name given by hand (the demo save's wands), shown instead of Noita's; empty for every wand found or bought.</summary>
	public string OwnName { get; set; } = "";
	private long _pickupReadyFrame;
	private SpriteEmission _pickupEmission;

	public override void Update(ref float gravity, ref float maxFallSpeed)
	{
		if (Main.netMode == NetmodeID.Server || WandPickupVisuals.Source is not { } source)
			return;
		Effects effects = Main.netMode == NetmodeID.MultiplayerClient ? CosmeticReplica.ClientEffects : TWorld.Instance?.Effects;
		if (effects != null)
			(_pickupEmission ??= new SpriteEmission()).Update(source, Item.Center, 0, effects);
	}

	internal int PickupWaitFrames {
		get => (int)Math.Clamp(_pickupReadyFrame - Frame, 0, int.MaxValue);
		set => _pickupReadyFrame = Frame + Math.Max(0, value);
	}
	internal int NpcPickupWaitFrames {
		get => (int)Math.Clamp(_npcPickupReadyFrame - Frame, 0, int.MaxValue);
		set => _npcPickupReadyFrame = Frame + Math.Max(0, value);
	}
	public override bool CanPickup(Player player) => Frame >= _pickupReadyFrame;

	/// <summary>A wand item from Noita's generator output.</summary>
	public static Item Create(GeneratedWand g, int tier, Func<string, bool> allowed)
	{
		var item = new Item(ModContent.ItemType<NoitaWand>());
		var w = (NoitaWand)item.ModItem;
		w.State = g.ToState(NoitaRuntime.Catalog);
		if (allowed != null) {
			for (int i = 0; i < w.State.Slots.Length; i++)
				if (w.State.Slots[i] is { } slot && !allowed(slot.ActionId)) w.State.Slots[i] = null;
			w.State.Stats.AlwaysCasts.RemoveAll(id => !allowed(id));
		}
		w.Tier = tier;
		w.SpritePath = g.Sprite;
		w.GripX = g.GripX;
		w.GripY = g.GripY;
		w.TipX = g.TipX;
		w.TipY = g.TipY;
		w.Level = g.Level;
		w.WandName = g.Name;
		w.ApplyRarity();
		w.ApplyName();
		return item;
	}

	/// <summary>
	/// A wand given a name by hand goes by it; one Noita names with a text key (the kantele, the ocarina) by that name; others
	/// stay "wand".
	/// </summary>
	private void ApplyName()
	{
		if (OwnName.Length > 0)
			Item.SetNameOverride(OwnName);
		else if (WandName.StartsWith('$') && NoitaRuntime.T(WandName) is { Length: > 0 } name && name != WandName)
			Item.SetNameOverride(name);
	}

	private void ApplyRarity() => Item.rare = Math.Clamp(Tier + 1, ItemRarityID.Blue, ItemRarityID.Red);

	public static WandState NewState(int capacity = 5) => new() {
		Stats = new WandStats { Capacity = capacity },
		Slots = new WandSlot[capacity],
		Mana = 300,
	};

	public static int DurabilityBonus(int tier) => Math.Clamp(tier, 0, 10);

	public override void SetStaticDefaults()
	{
		// not researchable: every wand is a random item with its own state; the research menu's copy would be a blank
		// default wand made from nothing
		Item.ResearchUnlockCount = 0;
		var tex = NoitaRuntime.Texture2x("data/items_gfx/wands/wand_0000.png");
		if (tex != null)
			TextureAssets.Item[Type] = tex;
	}

	public override void SetDefaults()
	{
		Item.width = 32;
		Item.height = 16;
		Item.useStyle = ItemUseStyleID.Shoot;
		Item.useTime = Item.useAnimation = 1;
		Item.autoReuse = true;
		Item.noMelee = true;
		Item.DamageType = DamageClass.Magic;
		Item.rare = ItemRarityID.Blue;
		Item.value = Item.sellPrice(silver: 50);
		Item.UseSound = null;
		Item.noUseGraphic = true; // HeldWandLayer draws the actual Noita sprite
	}

	public override bool PreDrawInInventory(SpriteBatch sb, Vector2 position, Rectangle frame, Color drawColor, Color itemColor, Vector2 origin, float scale)
	{
		WandLook look = WandLook.For(this);
		if (!look.Ready)
			return true;
		look.DrawIcon(sb, position, 30f * Main.inventoryScale / 0.85f, drawColor);
		return false;
	}

	public override bool PreDrawInWorld(SpriteBatch sb, Color lightColor, Color alphaColor, ref float rotation, ref float scale, int whoAmI)
	{
		WandLook look = WandLook.For(this);
		if (!look.Ready)
			return true;
		look.DrawIcon(sb, Item.Center - Main.screenPosition, 64f, lightColor);
		return false;
	}

	public override ModItem Clone(Item newEntity)
	{
		var clone = (NoitaWand)base.Clone(newEntity);
		clone.State = CloneState(State);
		clone._pickupEmission = null;
		return clone;
	}

	internal void CopyTemplateFrom(NoitaWand source)
	{
		State = CloneState(source.State);
		Tier = source.Tier;
		SpriteId = source.SpriteId;
		SpritePath = source.SpritePath;
		GripX = source.GripX;
		GripY = source.GripY;
		TipX = source.TipX;
		TipY = source.TipY;
		Level = source.Level;
		WandName = source.WandName;
		OwnName = source.OwnName;
		LiteSource = source.LiteSource;
		ApplyRarity();
		ApplyName();
	}

	public override void OnCreated(ItemCreationContext context)
	{
		if (context is RecipeItemCreationContext)
			Ledger.Note("crafted wand", Item);
		if (context is BuyItemCreationContext && LimitedShopStock)
			Ledger.Note("shop wand", Item);
		if (context is RecipeItemCreationContext or BuyItemCreationContext) {
			NetworkId = Guid.NewGuid();
			NetworkRevision = 0;
			for (int i = 0; i < State.Slots.Length; i++)
				if (State.Slots[i] is { } slot)
					State.Slots[i] = new WandSlot(slot.ActionId, slot.UsesRemaining, Guid.NewGuid(), slot.Count);
			LimitedShopStock = false;
			Item.NetStateChanged();
		}
	}

	/// <summary>
	/// The frame wand timers run on: Terraria's update counter, which a world load sets back to 0, kept counting up
	/// (<see cref="WandClock"/>), so a wand carried into a sub-world or a world entered again casts at once.
	/// </summary>
	public static long Frame => Clock.Now(Main.GameUpdateCount);
	private static readonly WandClock Clock = new();

	public static WandState CloneState(WandState s) => s.CopyPhysical();

	public override bool CanUseItem(Player player) =>
		!player.shimmering && GroundDeliveryId == Guid.Empty && NoitaRuntime.Available && (Authority.IsOwner ? TWorld.Instance != null : NetworkSession.Ready) &&
		(State.Slots.Any(s => s != null) || Main.netMode == NetmodeID.SinglePlayer && State.Stats.AlwaysCasts.Count == 0) &&
		(Main.netMode == NetmodeID.MultiplayerClient || State.CanCast(Frame));

	public override bool? UseItem(Player player)
	{
		var observe = Diagnostics.RuntimeTestHooks.TimedWandUse;
		long started = observe == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
		float mana = observe == null ? 0 : State.Mana;
		if (player.whoAmI == Main.myPlayer) {
			if (Main.netMode == NetmodeID.MultiplayerClient) {
				player.GetModPlayer<LitePerkTactics>().Expose();
				NetworkWandTrigger.Begin(player, this, Runtime.PlayerAim.Of(player));
			}
			else WandCaster.Cast(player, this, Runtime.PlayerAim.Of(player));
		}
		observe?.Invoke(this, player, started, mana);
		return true;
	}

	public override void HoldItem(Player player)
	{
		NetworkWands.ObserveInput(player, this);
		// held down, Terraria uses the item every frame and the wand decides when it fires, as Noita's wands do: one with
		// no cast delay and no recharge casts every frame
		Item.useTime = Item.useAnimation = 1;
	}

	public override void ModifyTooltips(List<TooltipLine> tooltips)
	{
		WandStats s = State.Stats;
		int backupManaMax = Main.LocalPlayer?.statManaMax2 ?? 0;
		var lines = WandStatText.Rows(s, NoitaRuntime.T, backupManaMax).Select(r => $"{r.Label}: {r.Value}").ToList();
		if (s.AlwaysCasts.Count > 0)
			lines.Add($"{NoitaRuntime.T("$inventory_alwayscasts")}: {string.Join(", ", s.AlwaysCasts.Select(SpellName))}");
		lines.Add(string.Join(" ", State.Slots.Select(sl => sl == null ? "[ ]" : $"[{SpellName(sl.ActionId)}]")));
		foreach (string l in lines)
			tooltips.Add(new TooltipLine(Mod, "Wand" + tooltips.Count, l) { OverrideColor = new Color(200, 200, 160) });
	}

	/// <summary>The wand's title in Noita's tooltip: its own text key's name (the kantele, the ocarina) or Noita's "wand".</summary>
	public string NoitaTitle => OwnName.Length > 0 ? OwnName : NoitaRuntime.T(WandName.StartsWith('$') ? WandName : "$item_wand");

	private static string SpellName(string actionId)
	{
		ActionInfo a = NoitaRuntime.Catalog?[actionId];
		return a == null ? actionId : NoitaRuntime.T(a.NameKey);
	}

	// multiplayer: the item's whole Noita state travels with it, in the save format
	public override void NetSend(BinaryWriter writer)
	{
		var tag = new TagCompound();
		SaveData(tag);
		// The live component snapshot belongs to the world. A portable wand carries its installed prefab reference.
		tag.Remove("groundWandTemplate");
		if (StorageSelection) tag["storageSelection"] = true;
		TagIO.Write(tag, writer);
	}

	public override void NetReceive(BinaryReader reader)
	{
		TagCompound tag = TagIO.Read(reader);
		tag.Remove("groundWandTemplate");
		bool selection = tag.GetBool("storageSelection");
		LoadData(tag);
		StorageSelection = selection;
	}

	public override void SaveData(TagCompound tag)
	{
		SaveFormat.Write(tag);
		WandStats s = State.Stats;
		tag["networkId"] = NetworkId.ToString();
		tag["networkRevision"] = (long)NetworkRevision;
		tag["tier"] = Tier;
		if (PerkUpgrades != 0) tag["perkUpgrades"] = PerkUpgrades;
		if (Edited) tag["edited"] = true;
		if (!string.IsNullOrEmpty(LiteSource)) tag["liteSource"] = LiteSource;
		if (GroundPickupNoticePending) tag["groundPickupNotice"] = true;
		if (GroundWandFile != null) {
			tag["groundWandFile"] = GroundWandFile;
			tag["nativeWandId"] = NativeWandId.ToString("N");
			if (GroundWandTemplate != null) tag["groundWandTemplate"] = GroundWandTemplate;
			tag["npcPickupRadius"] = NpcPickupRadius;
			if (NpcPickupToFull) tag["npcPickupToFull"] = true;
		}
		if (GroundDropId != Guid.Empty) tag["groundDrop"] = GroundDropId.ToString("N");
		if (GroundDeliveryId != Guid.Empty) tag["groundDelivery"] = GroundDeliveryId.ToString("N");
		if (GroundCarryId != Guid.Empty) tag["groundCarry"] = GroundCarryId.ToString("N");
		if (NpcPickupWaitFrames > 0) tag["npcPickupWaitFrames"] = NpcPickupWaitFrames;
		tag["sprite"] = SpriteId;
		tag["spritePath"] = SpritePath;
		tag["anchors"] = new List<float> { GripX, GripY, TipX, TipY };
		tag["level"] = Level;
		tag["name"] = WandName;
		if (OwnName.Length > 0)
			tag["ownName"] = OwnName;
		tag["perCast"] = s.ActionsPerRound;
		tag["shuffle"] = s.Shuffle;
		tag["reload"] = s.ReloadTime;
		tag["delay"] = s.FireRateWait;
		tag["spread"] = s.SpreadDegrees;
		tag["speed"] = s.SpeedMultiplier;
		tag["capacity"] = s.Capacity;
		tag["manaMax"] = s.ManaMax;
		tag["manaCharge"] = s.ManaChargeSpeed;
		tag["always"] = s.AlwaysCasts.ToList();
		tag["slots"] = State.Slots.Select(sl => sl?.ActionId ?? "").ToList();
		tag["uses"] = State.Slots.Select(sl => sl?.UsesRemaining ?? -1).ToList();
		tag["cardIds"] = State.Slots.Select(sl => sl?.CardId.ToString("N") ?? "").ToList();
		if (State.Slots.Any(sl => sl?.Count > 1))
			tag["cardCounts"] = State.Slots.Select(sl => sl?.Count ?? 0).ToList();
		tag["mana"] = State.Mana;
		if (PickupWaitFrames > 0) tag["pickupWaitFrames"] = PickupWaitFrames;
	}

	public override void LoadData(TagCompound tag)
	{
		SaveFormat.Check(tag);
		StorageSelection = false;
		PickupWaitFrames = tag.GetInt("pickupWaitFrames");
		if (!Guid.TryParse(tag.GetString("networkId"), out NetworkId) || NetworkId == Guid.Empty) NetworkId = Guid.NewGuid();
		NetworkRevision = (uint)tag.GetLong("networkRevision");
		Tier = tag.GetInt("tier");
		PerkUpgrades = tag.GetByte("perkUpgrades");
		Edited = tag.GetBool("edited");
		LiteSource = tag.GetString("liteSource");
		GroundPickupNoticePending = tag.GetBool("groundPickupNotice");
		GroundWandTemplate = tag.GetByteArray("groundWandTemplate") is { Length: > 0 and <= GroundWandInventory.MaxTemplateBytes } template ? template : null;
		string native = tag.GetString("groundWandFile");
		GroundWandFile = World.WorldLoot.IsWandFile(native) && Guid.TryParseExact(tag.GetString("nativeWandId"), "N", out NativeWandId) && NativeWandId != Guid.Empty
			? native : null;
		NpcPickupRadius = tag.GetFloat("npcPickupRadius");
		NpcPickupToFull = tag.GetBool("npcPickupToFull");
		Guid.TryParseExact(tag.GetString("groundDrop"), "N", out GroundDropId);
		Guid.TryParseExact(tag.GetString("groundDelivery"), "N", out GroundDeliveryId);
		Guid.TryParseExact(tag.GetString("groundCarry"), "N", out GroundCarryId);
		NpcPickupWaitFrames = tag.GetInt("npcPickupWaitFrames");
		SpriteId = tag.GetInt("sprite");
		SpritePath = tag.GetString("spritePath") ?? "";
		if (tag.GetList<float>("anchors") is { Count: 4 } an)
			(GripX, GripY, TipX, TipY) = (an[0], an[1], an[2], an[3]);
		Level = tag.GetInt("level");
		WandName = tag.GetString("name") ?? "";
		OwnName = tag.GetString("ownName") ?? "";
		ApplyName();
		int cap = Math.Max(1, tag.GetInt("capacity"));
		if (Main.netMode != NetmodeID.SinglePlayer) cap = Math.Min(cap, 256);
		var s = new WandStats {
			ActionsPerRound = Math.Max(1, tag.GetInt("perCast")),
			Shuffle = tag.GetBool("shuffle"),
			ReloadTime = tag.GetInt("reload"),
			FireRateWait = tag.GetInt("delay"),
			SpreadDegrees = tag.GetFloat("spread"),
			SpeedMultiplier = tag.GetFloat("speed"),
			Capacity = cap,
			ManaMax = tag.GetFloat("manaMax"),
			ManaChargeSpeed = tag.GetFloat("manaCharge"),
		};
		s.AlwaysCasts.AddRange(tag.GetList<string>("always"));
		foreach (string id in s.AlwaysCasts)
			SaveFormat.NoteUnknownSpell(id);
		var ids = tag.GetList<string>("slots");
		var uses = tag.GetList<int>("uses");
		var cardIds = tag.GetList<string>("cardIds");
		var counts = tag.GetList<int>("cardCounts");
		var slots = new WandSlot[cap];
		for (int i = 0; i < cap && i < ids.Count; i++) {
			if (string.IsNullOrEmpty(ids[i])) continue;
			Guid cardId = i < cardIds.Count && Guid.TryParse(cardIds[i], out var parsed) ? parsed : Guid.Empty;
			int count = i < counts.Count ? Math.Clamp(counts[i], 1, CardStack.MaxStack) : 1;
			if (count > 1 && i < uses.Count && uses[i] >= 0)
				throw new InvalidDataException("A finite wand slot must contain one card.");
			slots[i] = new WandSlot(ids[i], i < uses.Count ? uses[i] : -1, cardId, count);
			SaveFormat.NoteUnknownSpell(ids[i]);
		}
		State = new WandState { Stats = s, Slots = slots, Mana = tag.GetFloat("mana") };
		_manaSample = null;
		_manaLoadedAt = Frame;
		ApplyRarity();
	}
}

/// <summary>Turns a wand use into a Noita cast: runs the wand engine and spawns the resulting shot tree.</summary>
public static class WandCaster
{
	public static CastResult LastResult { get; private set; }
	internal static Vector2 LastRecoil { get; private set; }
	internal static Vector2 LastRecoilApplied { get; private set; }
	internal static readonly System.Collections.Generic.List<Core.Entities.NoitaEntity> LastProjectiles = new();

	private static readonly HashSet<string> Noted = new();

	/// <summary>One log line the first time an approximation of a cast is used.</summary>
	private static void Note(string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"WandCaster [{key}]: {what}.");
	}

	public static bool Cast(Player player, NoitaWand wand, Vector2 target, OwnerCastMotion? ownerMotion = null) =>
		Cast(player, wand, target, out _, ownerMotion);

	internal static bool Cast(Player player, NoitaWand wand, Vector2 target, out uint shotRgb, OwnerCastMotion? ownerMotion = null)
	{
		if (ReferenceEquals(player.HeldItem.ModItem, wand))
			player.GetModPlayer<WandPlayer>().ObserveHeldWandSwitch(wand);
		if (!Cast(player, wand.State, wand.Tier, target, WandLook.For(wand), ownerMotion, out shotRgb, wand.Item))
			return false;
		player.GetModPlayer<WandPlayer>().HeldAudio.Refresh(player, wand, LastResult);
		if (LastResult.ActionsPlayed.Count > 0)
			player.GetModPlayer<LitePerkWandRecovery>().ObserveCast(wand);
		return true;
	}

	public static bool Cast(Player player, WandState state, int tier, Vector2 target, WandLook? look = null, OwnerCastMotion? ownerMotion = null) =>
		Cast(player, state, tier, target, look, ownerMotion, out _, player?.HeldItem);

	private static bool Cast(Player player, WandState state, int tier, Vector2 target, WandLook? look, OwnerCastMotion? ownerMotion, out uint shotRgb, Item heldItem = null)
	{
		shotRgb = 0;
		LastRecoil = Vector2.Zero;
		LastRecoilApplied = Vector2.Zero;
		TWorld w = TWorld.Instance;
		if (!Authority.Write() || w == null || NoitaRuntime.Engine == null || player.shimmering || PlayerCessation.IsAbsent(player) || ControlSuppressionPlayer.IsBlocked(player))
			return false;
		long frame = NoitaWand.Frame;
		if (!state.CanCast(frame))
			return false;
		using var money = NativeGoldWallet.BeginCast(player, state);
		if (!money.Allowed) return false;
		using var cast = new CastEvents.Scope(CastPredictionBridge.CurrentFormal is { } input ? CastEventKey.Root(input) : null);
		PlayerProxy shooter = w.PlayerEntity(player);
		var perks = player.GetModPlayer<LitePerkPlayer>();
		Item item = heldItem ?? player.HeldItem;
		bool autoPotionTriggered = false;
		WandManaPool backupMana = Main.netMode == NetmodeID.SinglePlayer
			? TerrariaBackupMana.PrepareBeforeCast(player, item, state, NoitaRuntime.Engine, NoitaRuntime.Engine.Catalog, perks.Unlimited, out autoPotionTriggered)
			: TerrariaBackupMana.PoolOf(player);
		using var inventory = new CasterInventory(w, shooter, state,
			player.inventory.Take(50).Select(i => (i.ModItem as NoitaWand)?.State), frame, backupMana);
		CastResult r;
		try {
			r = Draw(inventory, NoitaRuntime.Engine, state, shooter, frame, perks.ShotModifiers(), perks.Unlimited, NativeGoldWallet.CanPayMoneyMagic, backupMana);
		}
		catch (Exception e) {
			NoitaWorldMod.Instance.Logger.Error("Wand cast failed", e);
			state.NextCastFrame = frame + 30;
			return false;
		}
		TerrariaBackupMana.ApplyCastSpend(player, item, r, autoPotionTriggered);
		if (r.ActionsPlayed.Count > 0) player.GetModPlayer<LitePerkTactics>().Expose();
		LastResult = r; LastProjectiles.Clear();
		shotRgb = Launch(player, state, tier, target, look, ownerMotion, shooter, r, LastProjectiles, out Vector2 dir);
		bool empty = state.Stats.AlwaysCasts.Count == 0 && !state.Slots.Any(slot => slot != null);
		WandAudio.Cast(player, r, empty);
		if (perks.Has("ANGRY_GHOST")) player.GetModPlayer<LitePerkCompanions>().Echo(w, LastProjectiles, dir);
		// Noita: the camera kicks back from the aim, and the shooter's velocity loses recoil_knockback (Noita px/s) along the
		// shot's direction
		if (!empty && player.whoAmI == Main.myPlayer)
			Runtime.CameraShake.Kick(dir);
		LastRecoil = RecoilImpulse(dir, r.Recoil);
		LastRecoilApplied = NoitaImpulsePlayer.ApplyImpulse(player, LastRecoil);
		if (r.Recoil > 70)
			Note("recoil", "recoil over 70 marks the frame for Noita's camera, which then catches up with a player flung by two such shots; Terraria's camera follows the player without lag, so there is nothing to catch up");
		money.Complete();
		player.GetModPlayer<PlayerCessation>().CompleteWandCast(shooter);
		return true;
	}

	internal static Vector2 RecoilImpulse(Vector2 direction, float recoil) =>
		NoitaImpulsePlayer.ToXna(Core.Physics.CharacterImpulseChannel.RecoilImpulse(NoitaImpulsePlayer.ToNumeric(direction), recoil));

	internal static CastResult Draw(CasterInventory inventory, WandEngine engine, WandState state, NoitaEntity shooter,
		long frame, IReadOnlyList<string> modifiers, bool unlimited, Func<NoitaEntity, bool> canPayMoneyMagic = null,
		WandManaPool backupMana = default)
	{
		if (RuntimeTestHooks.BeforeWandDraw is { } observe && CastEvents.Current is { } key)
			observe(new(key, shooter, engine, state, frame, modifiers, unlimited));
		var result = engine.Cast(state, shooter, modifiers, unlimited, canPayMoneyMagic, backupMana);
		WandEngine.ApplyTimings(state, result, frame);
		inventory.ApplyAbilityTiming(state);
		return result;
	}
	internal readonly record struct LaunchGeometry(Vector2 Hand, Vector2 Tip, Vector2 Direction, int Tier, Vector2? RigidAim = null);

	/// <summary>Both cast hosts release the installed gun's shot from the same hand and pixel-tested muzzle.</summary>
	internal static uint Launch(Player player, WandState state, int tier, Vector2 target, WandLook? look, OwnerCastMotion? ownerMotion,
		NoitaEntity shooter, CastResult r, List<NoitaEntity> roots, out Vector2 dir)
	{
		Vector2 origin = player.RotatedRelativePoint(player.MountedCenter);
		dir = target - origin;
		Vector2 rigidAim = NoitaScale.FromWorld(dir);
		if (dir == Vector2.Zero)
			dir = new Vector2(player.direction, 0);
		dir.Normalize();
		player.direction = dir.X >= 0 ? 1 : -1;
		float angle = MathF.Atan2(dir.Y, dir.X);
		Vector2 tip = look is { } l && (l.Ready || Main.netMode == NetmodeID.Server) ? l.TipWorld(HeldWandLayer.GripWorld(player, angle), angle, player.direction) : origin + dir * 11 * WandLook.ItemScale;
		var geometry = new LaunchGeometry(origin, tip, dir, tier, rigidAim);
		if (RuntimeTestHooks.WandMuzzle is { } observe && CastEvents.Current is { } key) observe(key, geometry);
		uint shotRgb = LaunchFrom(geometry, shooter, r, roots, ownerMotion, out var color);
		if (shotRgb != 0 && Main.netMode != NetmodeID.Server && player.HeldItem?.ModItem is NoitaWand held &&
			(shooter.World.IsPrivateCast || ReferenceEquals(held.State, state)))
			player.GetModPlayer<HeldWandPlayer>().RecordShot(held, look, color, shotRgb);
		return shotRgb;
	}

	internal static uint LaunchFrom(LaunchGeometry geometry, NoitaEntity shooter, CastResult result, List<NoitaEntity> roots,
		OwnerCastMotion? motion, out Vector3 color)
	{
		var (hand, tip, direction, tier, rigidAim) = geometry;
		var world = (SpellWorld)shooter.World;
		// A blocked tip fires from the hand. Both paths query the current world's pixels.
		if (TileRay.SolidPixelAt(tip)) tip = hand;
		Vector3 rootColor = Vector3.Zero;
		// Native components register on the same entity clock as the held shot's first update.
		long firstEntityFrame = world.IsPrivateCast ? world.Frame : Math.Max(world.Frame, world.FrameCounter + 1);
		void RecordRoot(NoitaEntity root)
		{
			roots.Add(root);
			foreach (var component in root.Components)
				if (component is LifetimeBehaviour lifetime) lifetime.HeldCastFrame = firstEntityFrame;
			if (root.First<ProjectileBehaviour>(includeDisabled: true) is { } projectile)
				rootColor += new Vector3(Math.Max(0, projectile.I("shoot_light_flash_r", 255)),
					Math.Max(0, projectile.I("shoot_light_flash_g", 180)), Math.Max(0, projectile.I("shoot_light_flash_b", 150)));
		}
		long? previousHeldShotFrame = world.HeldShotFrame;
		world.HeldShotFrame = firstEntityFrame;
		try {
			ShotSpawner.SpawnShot(result.Root, shooter, tip.X / NoitaScale.Px, tip.Y / NoitaScale.Px, MathF.Atan2(direction.Y, direction.X),
				1f, NoitaWand.DurabilityBonus(tier), rootCreated: RecordRoot, ownerMotion: motion, rigidAim: rigidAim, directWand: true);
		}
		finally { world.HeldShotFrame = previousHeldShotFrame; }
		float peak = MathF.Max(rootColor.X, MathF.Max(rootColor.Y, rootColor.Z));
		color = peak > 0f ? rootColor / peak : Vector3.Zero;
		static uint Channel(float value) => (uint)MathF.Round(value * 255f);
		return Channel(color.X) | Channel(color.Y) << 8 | Channel(color.Z) << 16;
	}

}

public sealed class WandPlayer : ModPlayer
{
	internal readonly HeldWandLoops HeldAudio = new();
	internal long LastChargeFrame { get; private set; } = long.MinValue;
	internal long PredictionChargeFrame => LastChargeFrame == long.MinValue ? NoitaWand.Frame - 1 : LastChargeFrame;
	private Guid _chargedWand, _advertisedWand;
	private WandRechargeWindow _chargedWindow, _advertisedWindow;
	private long _advertisedAt;
	private NetworkPeer _advertisedPeer;
	private Guid _gaugeWand;
	private Guid _lastHeldWandId;
	private bool _gaugeInputHeld;
	private long _delayObserved = long.MinValue, _delayWarningEnd, _reloadWarningEnd;

	public override void OnEnterWorld() => _lastHeldWandId = Guid.Empty;

	internal static bool TimerRunning(long frame, long start, long end) => start <= frame && frame < end;
	internal bool ShowCastDelay(NoitaWand wand, WandState state, long frame) => _gaugeWand == wand.NetworkId &&
		_delayObserved >= state.CastDelayStartFrame && TimerRunning(frame, state.CastDelayStartFrame, state.CastDelayEndFrame);
	internal long DelayWarning => _delayWarningEnd - NoitaWand.Frame;
	internal long ReloadWarning => _reloadWarningEnd - NoitaWand.Frame;

	private void SelectGaugeWand(Guid wand)
	{
		if (_gaugeWand == wand) return;
		_gaugeWand = wand;
		_delayObserved = long.MinValue;
		_delayWarningEnd = _reloadWarningEnd = 0;
	}

	internal void ObserveHeldWandSwitch(NoitaWand held)
	{
		Guid heldId = held?.NetworkId ?? Guid.Empty;
		if (heldId == _lastHeldWandId) return;
		Guid previousId = _lastHeldWandId;
		_lastHeldWandId = heldId;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (Player.whoAmI == Main.myPlayer && previousId != Guid.Empty)
				OwnerCastRuntime.NotifyWandSwitchedAway(previousId);
			return;
		}
		if (!Authority.IsOwner) return;
		// Match Noita's active-wand deck reload when switching items: rebuild both the previously held wand
		// and any newly equipped wand (including from chests/drops) so limited-use cards exhausted mid-cycle (1 -> 0)
		// return at 0 uses for Greek letters without unslotting.
		if (previousId != Guid.Empty) {
			for (int i = 0; i < Player.inventory.Length; i++)
				if (Player.inventory[i].ModItem is NoitaWand prev && prev.NetworkId == previousId)
					prev.State.MarkDirty();
			if (Main.netMode == NetmodeID.SinglePlayer && Player.whoAmI == Main.myPlayer &&
				Main.mouseItem.ModItem is NoitaWand cursorPrev && cursorPrev.NetworkId == previousId)
				cursorPrev.State.MarkDirty();
			if (Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(Player.whoAmI, out var heldPeer))
				CastPredictionBridge.InvalidateHeld(heldPeer, previousId);
		}
		held?.State.MarkDirty();
		if (heldId != Guid.Empty && Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(Player.whoAmI, out var newPeer))
			CastPredictionBridge.InvalidateHeld(newPeer, heldId);
	}

	public override bool PreItemCheck()
	{
		if (Main.netMode == NetmodeID.Server || Player.whoAmI != Main.myPlayer) return true;
		bool pressed = Player.controlUseItem && !_gaugeInputHeld;
		_gaugeInputHeld = Player.controlUseItem;
		var wand = !Player.dead ? Player.HeldItem.ModItem as NoitaWand : null;
		ObserveHeldWandSwitch(wand);
		SelectGaugeWand(wand?.NetworkId ?? Guid.Empty);
		if (!pressed || wand == null || Player.mouseInterface || Main.drawingPlayerChat || Player.noItems || Player.CCed ||
			!NoitaRuntime.Available || !(Authority.IsOwner ? TWorld.Instance != null : NetworkSession.Ready) ||
			!wand.State.Slots.Any(slot => slot != null)) return true;

		long frame = NoitaWand.Frame;
		WandState state = wand.DisplayState(ref frame);
		if (TimerRunning(frame, state.ReloadStartFrame, state.ReloadEndFrame)) {
			_reloadWarningEnd = NoitaWand.Frame + WandState.ManaFlashFrames;
			if (!PlayerCessation.IsAbsent(Player) && !ControlSuppressionPlayer.IsBlocked(Player))
				WandAudio.Play(Player, "recharging");
		}
		else if (TimerRunning(frame, state.CastDelayStartFrame, state.CastDelayEndFrame)) {
			_delayObserved = frame;
			_delayWarningEnd = NoitaWand.Frame + WandState.ManaFlashFrames;
		}
		return true;
	}

	public override void PostUpdate()
	{
		HeldAudio.Update(Player);
		long frame = NoitaWand.Frame;
		NoitaWand held = Player.HeldItem.ModItem as NoitaWand;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (Player.whoAmI == Main.myPlayer) {
				ObserveHeldWandSwitch(held);
				CastPredictionBridge.FlushPendingCheckpointRequest();
			}
			NetworkWandTrigger.UpdateClient(Player);
			OwnerCastRuntime.AfterHeldInput(Player);
			LastChargeFrame = frame;
			return;
		}
		if (Authority.IsOwner)
			ObserveHeldWandSwitch(held);
		if (Main.netMode == NetmodeID.Server) NetworkWandTrigger.UpdateServer(Player);
		if (!Authority.IsOwner) return;
		WandRechargeWindow charge = BeforeCharge(held);
		for (int i = 0; i < 58; i++)
			if (Player.inventory[i].ModItem is NoitaWand wand)
				wand.State.RegenerateMana();
		if (charge.ExtraThisStep > 0) held.State.RegenerateMana(charge.ExtraThisStep);
		_chargedWand = held?.NetworkId ?? Guid.Empty;
		_chargedWindow = charge.Advance(1);
		LastChargeFrame = frame;
		if (Main.netMode == NetmodeID.Server) PublishRecharge(held, frame);
	}

	public override void UpdateDead()
	{
		HeldAudio.Stop();
		ObserveHeldWandSwitch(null);
	}

	private WandRechargeWindow BeforeCharge(NoitaWand held)
	{
		if (held == null || Player.dead) return new(0, 0, 0, BeforeCharge: true);
		var (frames, gap) = Player.GetModPlayer<LitePerkDiet>().ManaIngestionRecharge();
		return new(frames, Player.GetModPlayer<LitePerkWandRecovery>().ManaRecoveryFrames, gap, BeforeCharge: true);
	}

	internal WandRechargeWindow RechargeSample(NoitaWand wand, long frame)
	{
		if (LastChargeFrame == frame) return wand.NetworkId == _chargedWand ? _chargedWindow : default;
		return BeforeCharge(Player.HeldItem.ModItem == wand ? wand : null);
	}

	private void PublishRecharge(NoitaWand held, long frame)
	{
		if (!NetworkSession.Peers.TryGetValue(Player.whoAmI, out var peer) || !peer.Guard.Ready) return;
		if (_advertisedPeer != peer) {
			_advertisedPeer = peer;
			_advertisedWand = Guid.Empty;
			_advertisedWindow = default;
			_advertisedAt = frame;
		}
		if (_chargedWand == _advertisedWand && _chargedWindow == _advertisedWindow.Advance(frame - _advertisedAt)) return;
		if (_chargedWand != _advertisedWand && _advertisedWindow.BoostFrames > 0 &&
			Player.inventory.Select(item => item.ModItem).OfType<NoitaWand>().FirstOrDefault(wand => wand.NetworkId == _advertisedWand) is { } previous)
			NetworkWands.SendResult(peer, 0, CastStatus.Accepted, previous);
		if (held != null) NetworkWands.SendResult(peer, 0, CastStatus.Accepted, held);
		_advertisedWand = _chargedWand;
		_advertisedWindow = _chargedWindow;
		_advertisedAt = frame;
	}
}
