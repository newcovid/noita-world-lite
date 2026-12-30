using NoitaWorld.Content;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Items;
#if NOITAWORLD_DEVTEST
using NoitaWorld.DevTest;
#endif
using ReLogic.Content.Sources;
using Terraria;
using Terraria.ModLoader;
using Content = NoitaWorld.Content;

namespace NoitaWorldLite;

public class NoitaWorldMod : Mod
{
	public static NoitaWorldMod Instance { get; private set; }
	private LiteBossHeadContent _bossHeads;

	public override IContentSource CreateDefaultContentSource() =>
		_bossHeads = new LiteBossHeadContent(base.CreateDefaultContentSource());

	public override void HandlePacket(System.IO.BinaryReader reader, int whoAmI)
	{
		Content.Multiplayer.NetworkSession.Receive(reader, whoAmI);
	}

	public override void Load()
	{
		Instance = this;
		if (ModLoader.HasMod("NoitaWorld"))
			throw new System.InvalidOperationException("Enable Noita World Lite on its own; Noita World and Lite provide the same simulation host.");
		NoitaRuntime.Load(this);
		if (!NoitaRuntime.Available)
			throw new System.InvalidOperationException("Noita World Lite requires a readable Noita installation (data.wak). " + NoitaRuntime.Error);
		if (NoitaRuntime.Available)
			foreach (var action in NoitaRuntime.Catalog.All)
				AddContent(new SpellItem(action));
		SpellItem.RegisterStorageComparison(this);
		if (NoitaRuntime.Available)
			foreach (ThingInfo thing in NoitaThing.Scan(NoitaRuntime.Vfs, NoitaRuntime.Factory.Xml))
				AddContent(new NoitaThing(thing));
		if (NoitaRuntime.Available) {
			foreach (NoitaWorld.Core.Lite.TestWandPreset preset in NoitaWorld.Core.Lite.TestItemCatalog.WandPresets)
				AddContent(new TestWandItem(preset));
			foreach (string material in NoitaWorld.Core.Lite.TestItemCatalog.FlaskMaterials)
				AddContent(new TestFlaskItem(material));
		}
		Content.Perks.LitePerks.Register(this);
#if NOITAWORLD_DEVTEST
		LiteSmoke.Install(this);
#endif
		LiteEnemyRegistry.Register(this);
		LiteBossSummons.Register(this);
		_bossHeads.Register(this, LiteEnemyRegistry.All);
	}

	/// <summary>
	/// For other mods: <c>Call("TileMaterial", tileType, "sand_static")</c> says which Noita material their block
	/// stands for ("inert": none), instead of the guess from its sets, name and pickaxe power;
	/// <c>Call("GetTileMaterial", tileType)</c> returns the material in use (null: inert).
	/// </summary>
	public override object Call(params object[] args)
	{
		try {
			string command = args.Length > 0 ? args[0] as string : null;
			switch (command) {
				case "ReviewSceneV1":
					return Content.Review.ReviewSceneBridge.Call(args);
				case "TileMaterial" when args.Length >= 3 && args[2] is string material:
					Content.Cells.TileClassifier.Declare(System.Convert.ToInt32(args[1]), material);
					return true;
				case "GetTileMaterial" when args.Length >= 2:
					return Content.Cells.MatterSystem.MaterialNameOfType(System.Convert.ToInt32(args[1]));
				case "RegisterEventBanner" when args.Length == 2 && args[1] is string announcementKey:
					return Content.UI.HostNoticeBanners.RegisterEvent(announcementKey);
				case "ShowEventBanner" when args.Length == 2 && args[1] is string eventKey:
					return Content.Multiplayer.NetworkNotices.PublishModNotice(eventKey, boss: false);
				case "ShowBossBanner" when args.Length == 2 && args[1] is NPC { active: true, boss: true, friendly: false, ModNPC: { } boss }:
					return Content.Multiplayer.NetworkNotices.PublishModNotice(boss.DisplayName.Key, boss: true);
				case "RegisterBossNpc" when args.Length >= 2: {
					bool registered = false;
					for (int i = 1; i < args.Length; i++)
						registered |= Content.Runtime.HostBossClassifier.RegisterExternalBoss(args[i]);
					return registered;
				}
			}
			Logger.Warn($"Call: unknown or malformed call {command ?? "(no command)"} with {args.Length} arguments");
		}
		catch (System.Exception e) {
			Logger.Warn("Call failed", e);
		}
		return null;
	}

	public override void Unload()
	{
#if NOITAWORLD_DEVTEST
		LiteSmoke.Unload();
#endif
		SpellStats.Clear();
		Content.Creatures.LiteEnemyRegistry.Clear();
		LiteBossSummons.Clear();
		NoitaRuntime.Unload();
		LiteRuntimePolicy.Clear();
		Content.Runtime.HostBossClassifier.ClearExternalRegistrations();
		Content.UI.HostNoticeBanners.ClearRegisteredEvents();
		Instance = null;
	}
}
