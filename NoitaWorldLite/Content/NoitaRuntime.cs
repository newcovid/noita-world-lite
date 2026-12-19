using NoitaWorld.Content.Diagnostics;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Audio;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Wand;
using NoitaWorld.Core.Multiplayer;
using ReLogic.Content;
using Terraria;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>
/// Process-wide access to the player's Noita install: VFS, translations, the wand engine and runtime textures.
/// Loaded once in <see cref="NoitaWorldMod.Load"/>, which requires the Noita installation to be readable.
/// </summary>
public static class NoitaRuntime
{
	public static bool Available { get; private set; }
	public static string Error { get; private set; }
	public static string InstallDir { get; private set; }
	public static string DataVersion { get; private set; }
	public static NoitaVfs Vfs { get; private set; }
	public static Translations Translations { get; private set; }
	private static WandEngine _engine;
	public static ActionCatalog Catalog { get; private set; }
	public static WandEngine Engine {
		get {
			if (!Available || !Authority.IsOwner) return null;
			return _engine ??= new WandEngine(Vfs);
		}
	}
	public static EntityFactory Factory { get; private set; }
	/// <summary>Noita's wand generator, in its own headless world (only LuaComponent behaviour, nothing Terraria-side).</summary>
	public static WandGenerator Generator { get; private set; }
	public static Materials Materials { get; private set; }
	internal static NoitaSeedAllocator SeedAllocator { get; private set; }
	internal static uint EngineRandomState;
	public static HerdRelations HerdRelations { get; private set; }
	internal static MaterialAudioRelations MaterialAudio { get; private set; }
	internal static InstalledAudioEvents AudioEvents { get; private set; }
	/// <summary>Noita's status effects as its status list registers them (a stain's id to its effect entity).</summary>
	public static StatusList Statuses { get; private set; }

	private static readonly ConcurrentDictionary<(int Scale, string Path), Lazy<Asset<Texture2D>>> Textures = new();
	private static readonly ConcurrentDictionary<string, Lazy<PngImage>> Images = new(StringComparer.Ordinal);
	private static readonly Dictionary<LocalizedText, Func<string>> LiveTexts = new();
	private static MethodInfo _setValue;

	public static string Language => Translations.NoitaLanguageFor(Terraria.Localization.Language.ActiveCulture?.Name);

	public static void Load(Mod mod)
	{
		long started = Stopwatch.GetTimestamp();
		Authority.Role = () => (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient || RuntimeTestHooks.ClientRole) ? PeerRole.Client
			: Main.dedServ || Main.netMode == Terraria.ID.NetmodeID.Server ? PeerRole.Server : PeerRole.SinglePlayer;
		LuaHost.Log = s => mod.Logger.Info(s);
		try {
			InstallDir = NoitaInstall.Locate();
			if (InstallDir == null) {
				Error = "Noita installation not found";
				mod.Logger.Warn("NoitaWorld: " + Error + " - no spells will be registered.");
				return;
			}
			Vfs = new NoitaVfs(InstallDir);
			using (var data = File.OpenRead(Vfs.Wak.Path))
				DataVersion = "sha256:" + Convert.ToHexString(SHA256.HashData(data));
			Translations = new Translations(Vfs.ReadText(Translations.Path));
			string chinese = NoitaInstall.ReadBetterChineseCsv(InstallDir, out Exception translationReadError);
			if (translationReadError != null)
				mod.Logger.Warn("Could not read the optional Better Chinese translation. Using translations from the Noita installation.", translationReadError);
			else if (chinese != null)
				mod.Logger.Info($"NoitaWorld: Chinese text from the Better Chinese mod: {Translations.Overlay(chinese, "zh-cn")} texts");
			Catalog = ActionCatalog.LoadData(Vfs);
			Factory = new EntityFactory(ComponentSchema.Load(InstallDir), new EntityXml(Vfs));
			Behaviours.RegisterAll(Factory);
			Materials = new Materials(Vfs);
			Particles.SetMaterialLooks(Materials);
			HerdRelations = new HerdRelations(Vfs.ReadText("data/genome_relations.csv"));
			LoadMaterialAudio(mod);
			try {
				AudioEvents = new InstalledAudioEvents(Path.Combine(InstallDir, "data", "audio", "Desktop"));
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) {
				mod.Logger.Warn("Could not read Noita's authored audio events.", e);
			}
			Statuses = StatusList.Load(Vfs);
			var genFactory = new EntityFactory(Factory.Schema, Factory.Xml);
			genFactory.Register("LuaComponent", () => new LuaScriptComponent());
			Generator = new WandGenerator(Vfs, genFactory, Catalog, Materials);
			WandSpriteScript.Prepare(Vfs);
			double elapsed = (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
			SeedAllocator = new(NoitaSeedAllocator.FromStartup(unchecked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
				elapsed, (uint)Environment.ProcessId));
			EngineRandomState = SeedAllocator.Take() ^ 12u; // before the main grid is built.
			Available = true;
			mod.Logger.Info($"NoitaWorld: Noita found at {InstallDir}; {Catalog.All.Count} spells");
		}
		catch (Exception e) {
			Error = e.Message;
			mod.Logger.Error("NoitaWorld: failed to load Noita data", e);
		}
		_setValue = typeof(LocalizedText).GetMethod("SetValue", BindingFlags.Instance | BindingFlags.NonPublic);
		On_LanguageManager.ReloadLanguage += RefreshLiveTexts;
		if (Available)
			RegisterNames();
	}

	private static void LoadMaterialAudio(Mod mod)
	{
		try {
			if (Vfs.Exists(MaterialAudioRelations.Path))
				MaterialAudio = new MaterialAudioRelations(Vfs.ReadText(MaterialAudioRelations.Path));
			else
				mod.Logger.Warn("Noita's material audio relationship table is missing.");
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			mod.Logger.Warn("Could not read Noita's material audio relationship table.", e);
		}
	}

	/// <summary>The key of a material's name (<see cref="MaterialName"/>) in each side's own language.</summary>
	public static string MaterialKey(string material) => "NoitaWorldLiteLive.Materials." + material;

	/// <summary>The key of a death cause's or damage type's name ("$damage_fire", "$animal_islandspirit") in each side's own language.</summary>
	public static string CauseKey(string cause) => "NoitaWorldLiteLive.Causes." + cause.TrimStart('$');

	/// <summary>The key of a spell's name in each side's own language (the spell item's own).</summary>
	public static string SpellKey(string action) => $"NoitaWorldLiteLive.Spells.{action}.DisplayName";

	/// <summary>
	/// Registers on every side the names a death message carries as keys (materials, death causes, spells), so each
	/// client reads them in its own language, whoever composed the message.
	/// </summary>
	private static void RegisterNames()
	{
		foreach (MaterialInfo m in Materials.All) {
			string name = m.Name;
			LiveText(MaterialKey(name), () => MaterialName(name), name);
		}
		foreach (string key in Translations.Keys)
			if (key.StartsWith("damage_", StringComparison.Ordinal) || key is "animal_islandspirit" or "action_blood_to_power")
				LiveText(CauseKey(key), () => T("$" + key), key);
		foreach (ActionInfo a in Catalog.All) {
			ActionInfo action = a;
			if (!Terraria.Localization.Language.Exists(SpellKey(action.Id)))
				LiveText(SpellKey(action.Id), () => T(action.NameKey), action.Id);
		}
	}

	public static void Unload()
	{
		LuaHost.Log = Console.WriteLine;
		MaterialAudio = null;
		AudioEvents = null;
		Runtime.BodyFireVisual.Clear();
		On_LanguageManager.ReloadLanguage -= RefreshLiveTexts;
		LiveTexts.Clear();
		DisposeUntrackedTextures();
		Images.Clear();
		Vfs?.Dispose();
		Vfs = null;
		DataVersion = null;
		_engine = null;
		Catalog = null;
		Factory = null;
		Generator = null;
		Materials = null;
		SeedAllocator = null;
		EngineRandomState = 0;
		Particles.SetMaterialLooks(null);
		HerdRelations = null;
		Statuses = null;
		SpriteDef.ClearCache();
		Translations = null;
		Available = false;
	}

	private static void DisposeUntrackedTextures()
	{
		List<Asset<Texture2D>> created = null;
		foreach (var lazy in Textures.Values) {
			if (lazy.IsValueCreated && lazy.Value is { IsDisposed: false } asset)
				(created ??= new List<Asset<Texture2D>>()).Add(asset);
		}
		Textures.Clear();
		if (created is not { Count: > 0 })
			return;
		if (AssetRepository.IsMainThread)
			DisposeAssets(created);
		else
			Main.QueueMainThreadAction(() => DisposeAssets(created));
	}

	private static void DisposeAssets(List<Asset<Texture2D>> assets)
	{
		foreach (Asset<Texture2D> asset in assets) {
			try {
				if (asset.State == AssetState.Loading)
					asset.Wait?.Invoke();
				asset.Dispose();
			}
			catch (ObjectDisposedException) { }
		}
	}

	/// <summary>Translated Noita text ("$action_bomb") in the current game language.</summary>
	public static string T(string key) => Translations?.Get(key, Language) ?? key;

	/// <summary>
	/// A material's name as Noita shows it: its ui_name translated (slime's is "$mat_slime_pink"), else its own name; the
	/// Better Chinese mod names every material by "$mat_" and its name, as it rewrites the ui_names.
	/// </summary>
	public static string MaterialName(string material)
	{
		if (Translations != null && Translations.Overlaid("mat_" + material, Language, out string own))
			return own;
		string ui = Materials?[material]?.UiName is { Length: > 0 } u ? u : "$mat_" + material;
		string text = ui.StartsWith('$') ? T(ui) : ui;
		return text.Length == 0 || text.StartsWith('$') || text == ui.TrimStart('$') ? material : text;
	}

	/// <summary>
	/// A tML LocalizedText whose value always mirrors a Noita translation in the active language
	/// (the mod ships no translation files of its own for Noita content).
	/// </summary>
	/// <summary>
	/// A localized text whose value comes from Noita at runtime (and follows language changes). Keys are outside the
	/// mod's "Mods.NoitaWorldLite." space (they start "NoitaWorldLiteLive."): in developer mode tML writes every key of that space
	/// missing from the source .hjson with its current value, and Noita's text must never end up in our files (the
	/// emerald tablets' texts did). <paramref name="placeholder"/> is the value until Noita's is set.
	/// </summary>
	public static LocalizedText LiveText(string key, Func<string> value, string placeholder)
	{
		LocalizedText text = Terraria.Localization.Language.GetOrRegister(key, () => placeholder);
		_setValue?.Invoke(text, new object[] { value() });
		LiveTexts.TryAdd(text, value);
		return text;
	}

	private static void RefreshLiveTexts(On_LanguageManager.orig_ReloadLanguage orig, LanguageManager self, bool resetValuesToKeysFirst)
	{
		orig(self, resetValuesToKeysFirst);
		// The content-source and mod reload paths can reset the values without changing culture.
		foreach (var (text, value) in LiveTexts)
			_setValue?.Invoke(text, new object[] { value() });
	}

	/// <summary>Memory diagnostics: decoded images kept, their bytes, textures created.</summary>
	public static string CacheStats()
	{
		long bytes = 0;
		int images = 0;
		foreach (var entry in Images.Values) {
			images++;
			if (entry.IsValueCreated)
				bytes += entry.Value?.Rgba.Length ?? 0;
		}
		int textures = Textures.Count;
		return $"images {images} ({bytes / 1048576.0:0.0} MB), textures {textures}, managed heap {GC.GetTotalMemory(false) / 1048576.0:0} MB";
	}

	public static PngImage Image(string path) =>
		Images.TryGetValue(path, out var existing) ? existing.Value : LoadImageSlow(path);

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static PngImage LoadImageSlow(string path) =>
		Images.GetOrAdd(path, static p => new Lazy<PngImage>(
			() => p.StartsWith("box:", StringComparison.Ordinal) ? Runtime.BodyRig.BoxImage(p)
				: Vfs?.ReadBytes(p, allowMissing: true) is { } bytes ? PngImage.Decode(bytes) : null,
			LazyThreadSafetyMode.ExecutionAndPublication)).Value;

	/// <summary>Creates (once) a texture from an RGBA image; async so it can be called from loading threads.</summary>
	public static Asset<Texture2D> Texture(string cacheKey, Func<PngImage> build)
	{
		if (Main.dedServ) return null;
		// Explicitly named textures also share the installed image cache when they name one of its keys.
		var key = cacheKey.StartsWith("1x:", StringComparison.Ordinal) ? (1, cacheKey[3..]) :
			cacheKey.StartsWith("2x:", StringComparison.Ordinal) ? (2, cacheKey[3..]) :
			cacheKey.StartsWith("3x:", StringComparison.Ordinal) ? (3, cacheKey[3..]) :
			cacheKey.StartsWith("4x:", StringComparison.Ordinal) ? (4, cacheKey[3..]) : (0, cacheKey);
		return Textures.TryGetValue(key, out var existing) ? existing.Value : LoadCustomTextureSlow(key, cacheKey, build);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static Asset<Texture2D> LoadCustomTextureSlow((int Scale, string Path) key, string cacheKey, Func<PngImage> build) =>
		Textures.GetOrAdd(key, _ => new Lazy<Asset<Texture2D>>(
			() => CreateUntrackedRawTexture(cacheKey, build()),
			LazyThreadSafetyMode.ExecutionAndPublication)).Value;

	private static Asset<Texture2D> CreateUntrackedRawTexture(string assetName, PngImage image, AssetRequestMode mode = AssetRequestMode.AsyncLoad)
	{
		if (image == null) return null;
		return Main.Assets.CreateUntracked<Texture2D>(
			new MemoryStream(image.EncodeRawImgPremultiplied(), writable: false), assetName + ".rawimg", mode);
	}

	private static Asset<Texture2D> InstalledTexture(string path, int scale, AssetRequestMode mode = AssetRequestMode.AsyncLoad)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(scale, 1);
		if (Main.dedServ) return null;
		var key = (scale, path);
		return Textures.TryGetValue(key, out var existing) ? existing.Value : LoadInstalledTextureSlow(key, mode);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static Asset<Texture2D> LoadInstalledTextureSlow((int Scale, string Path) key, AssetRequestMode mode) =>
		Textures.GetOrAdd(key, _ => new Lazy<Asset<Texture2D>>(() => {
			var image = Image(key.Path);
			return CreateUntrackedRawTexture($"{key.Scale}x:{key.Path}", key.Scale == 1 ? image : image?.Upscale(key.Scale), mode);
		}, LazyThreadSafetyMode.ExecutionAndPublication)).Value;

	/// <summary>A Noita image at its native size (drawn at the world scale with point sampling).</summary>
	public static Asset<Texture2D> Texture1x(string path) => InstalledTexture(path, 1);

	// A first-frame effect can upload a cold image directly on the graphics thread.
	// An earlier asynchronous request keeps its cache entry and completes through the asset queue.
	internal static void PrepareTexture1x(string path) =>
		InstalledTexture(path, 1, AssetRepository.IsMainThread ? AssetRequestMode.ImmediateLoad : AssetRequestMode.AsyncLoad);

	/// <summary>A Noita image upscaled 2× for item and interface icons, which keep Terraria's item size.</summary>
	public static Asset<Texture2D> Texture2x(string path) => InstalledTexture(path, 2);

	/// <summary>A Noita image upscaled 4× (nearest-neighbour) so icons and held sprites drawn at 2×–4× scale stay crisp under Terraria's smooth-sampled batches.</summary>
	public static Asset<Texture2D> Texture4x(string path) => InstalledTexture(path, 4);
}
