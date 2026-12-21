![Noita World Lite](assets/hero-banner-en.png)

# Noita World Lite

[简体中文](README.zh-CN.md) · [Public Wiki](https://wiki.mchaut.top/noita-world-lite/en/) · [Changelog](CHANGELOG.md) · [Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Third-Party Notices](THIRD_PARTY_NOTICES.md)

Noita World Lite is a tModLoader mod that brings Noita wands, spells, reactive pixel matter and liquid chemistry, creatures, perks, environmental props, and rigid bodies into ordinary Terraria worlds while keeping vanilla world generation, dimensions, and main progression. Game data, art, audio, and translations are loaded read-only at runtime from the player's local Noita installation.

## Features

- Native `gun.lua` evaluation, randomized wands, spell cards, anywhere-in-inventory wand editing, independent wand mana (with Terraria mana as reserve), and automatic dawn refills for limited-use spells carried in your backpack.
- Pixel matter simulation, liquid chemistry, burning, explosions, electricity, pixel terrain destruction, rigid bodies, and entity component behaviors.
- 11 craftable emerald tablets (the starter tablet crafts at a Work Bench from 30 Stone Blocks, 3 Fallen Stars, and 10 Gel; thrown tablets slice vanilla pots, rolling cacti, and cobwebs, and physical trick kills on ordinary enemies grant double base coins), craftable and throwable Paha Silmä (`evil_eye`, revealing nearby ghosts and ethereal enemies while firing its plasma beam), companion binding crystals for naturally spawned ghosts, flasks and powder pouches, and the Witch Robe via [LiteItemAcquisition.json](NoitaWorldLite/Data/LiteItemAcquisition.json) and [LiteFlaskRecipes.json](NoitaWorldLite/Data/LiteFlaskRecipes.json).
- All 422 runtime spells have explicit acquisition routes in [LiteAcquisition.json](NoitaWorldLite/Data/LiteAcquisition.json) across Terraria progression, enemy families and biomes, bosses, treasure bags, fishing crates, crafting, and NPC shops, paired with 5 progression-spanning wand recipes and 4 NPC moon-phase wand shops in [LiteWandRecipes.json](NoitaWorldLite/Data/LiteWandRecipes.json). Every spell and wand tier can be obtained in a single ordinary Corruption or Crimson world. Browse the full catalog on the [Public Wiki](https://wiki.mchaut.top/noita-world-lite/en/).
- Generating a new world (ordinary or special seed) with Lite enabled adds bonus wands and spells to free natural chest slots and populates underground, cavern, aquatic, and Underworld biomes with 26 original Noita environmental prop types, a 27-liquid stratified natural potion flask pool, and weathered cave micro-nooks scaled by world area and server setting `NaturalPropDensity` (`0–3×`, default `1.0×`). Vanilla melee swings and ranged projectiles hit environmental props, summoned rigid bodies, and ghost crystals directly. Existing worlds retain their chest contents and unlock gear through all other routes.
- 192 Noita creature identities and variants spawn across Terraria biomes, events, and progression via [LiteSpawns.json](NoitaWorldLite/Data/LiteSpawns.json) with dedicated Bestiary entries, kill counts, and banners; summoned and polymorphed creatures share the same entity host.
- 100 Noita perks adapted as Terraria accessories, consumables, wand upgrades, a summon item, and a world-use item; 19 Noita bosses integrate with Terraria's native boss flag and minimap heads.
- Classic, Expert, and Master map to Noita's Normal, NG+1, and Nightmare combat rules (with Journey following its effective difficulty slider), scaling enemy health and vanilla-weapon defense curves across Terraria progression tiers.
- Native gold nuggets, gold powder, blood money, and economy perks settle at `1 Noita gold = 10 copper`; Money Magic automatically draws and makes change from the Piggy Bank (`player.bank`) when coin slots and main inventory are insufficient.
- Vanilla water, lava, honey, shimmer, and all Noita pixel liquids share pixel fluid flow across slopes, half-blocks, and natural tile openings with player/rigid-body contact, splashes, shimmer tinting, and grappling-hook anchoring onto Noita solids and rigid bodies. Spell terrain cuts and chemistry protect blocks in front of player-placed background walls, platforms, ropes, and torches by default; enemy terrain destruction defaults to off.
- Multiplayer runs authoritatively on the server for damage, terrain, wands, matter, and drops while providing responsive local projectile and supported terrain-cut previews for the caster.

Current version: **0.7.1** (multiplayer protocol `223`).

## Installation, Runtime Data & Saves

- **Local Noita Installation Required**: Requires Terraria, tModLoader, and a locally readable Noita `data/data.wak`. Neither this repository nor the `.tmod` package distributes copyrighted Noita or Terraria assets; `data.wak` is opened strictly read-only at runtime (along with Noita's Better Chinese workshop CSV if installed), and missing data stops mod loading. Clients and dedicated servers must run matching Noita World Lite builds.
- **Windows 32-bit FMOD Audio Bridge**: Because tModLoader runs as a 64-bit .NET 8 process while Noita ships 32-bit FMOD libraries, Windows clients stage and launch the mod's open-source 32-bit helper process `NoitaWorldLite/Audio/audio-host.exe` (compiled from [worker.c](tools/NoitaWorld.AudioHost/worker.c)) in an isolated temporary directory to load `fmod.dll`, `fmodstudio.dll`, and `.bank` files read-only from the user's Noita installation. Volume follows Terraria's sound and ambient sliders with live output-device hot-switching and automatic fallback recovery; original Noita music can be enabled in client settings (`NativeMusic`). macOS, Linux, or missing banks fall back cleanly to vanilla Terraria audio.
- **Saves & Compatibility**: Uses the standalone `NoitaWorldLite` mod identity and loads into new or existing ordinary worlds without map regeneration (back up important worlds and characters first). Mod matter, persistent objects, character state, wands, and spell cards save via tModLoader; uninstalling does not undo terrain changes that already occurred. Save identities are separate from full Noita World with no automatic conversion — do not enable both mods together. See the [Public Wiki configuration reference](https://wiki.mchaut.top/noita-world-lite/en/reference/configuration/) for all client and server settings.

## Building from Source

### Prerequisites

- **.NET 8 SDK** (`8.0.428` when verifying deterministic third-party assemblies)
- A local **tModLoader** installation (provides `tMLMod.targets` and reference assemblies)
- **Python 3** (optional, for checking or rebuilding the bundled Box2D and MoonSharp assemblies)
- **PowerShell 7** and **`i686-w64-mingw32-clang`** (optional, only required on Windows to recompile `audio-host.exe`)

### Build Steps

1. **Configure local paths (optional)**: [Directory.Build.props](Directory.Build.props) auto-detects standard Steam installations of `tModLoader`. For non-standard install locations, copy [NoitaWorld.local.props.example](NoitaWorld.local.props.example) to `NoitaWorld.local.props` and set `<TModLoaderPath>` (run `python -I tools/local_paths.py` to inspect resolved paths).
2. **Build the Release `.tmod` package**:

```powershell
dotnet build NoitaWorldLite/NoitaWorldLite.csproj -c Release -maxcpucount:2
```

The packaged mod is written to `out/tml-save/Mods/NoitaWorldLite.tmod` (alongside versioned `NoitaWorldLite-v<version>.tmod` and `.zip` copies in `out/tml-save/Releases/`) without touching your personal tModLoader save profile.

### Verifying & Rebuilding Bundled Open-Source Binaries

All three bundled runtime binaries include full corresponding source and reproducible verification scripts in this repository:

- **`NoitaWorldLite/lib/Box2D.NetStandard.dll`** (double-precision Box2D fork; details in [third_party/Box2D.Double/README.md](third_party/Box2D.Double/README.md)):

```powershell
python -I tools/build_box2d.py --check
```

- **`NoitaWorldLite/lib/MoonSharp.Interpreter.dll`** (MoonSharp 2.0.0 on-demand stack & empty-varargs patch; details in [third_party/MoonSharp.Stack/README.md](third_party/MoonSharp.Stack/README.md); configure `MoonSharpPackagePath` in `NoitaWorld.local.props` or pass `--package`):

```powershell
python -I tools/build_moonsharp.py --fetch --check
```

- **`NoitaWorldLite/Audio/audio-host.exe`** (Windows x86 FMOD audio bridge worker; source in [tools/NoitaWorld.AudioHost/worker.c](tools/NoitaWorld.AudioHost/worker.c), build script in [tools/build_audio_host.ps1](tools/build_audio_host.ps1)):

```powershell
pwsh tools/build_audio_host.ps1
```

## License & Contributing

Original code and documentation are licensed under **GPL-3.0-only**; see [LICENSE](LICENSE) (packaged copy at [NoitaWorldLite/LICENSE.txt](NoitaWorldLite/LICENSE.txt)) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Issue reporting and pull request guidelines are in [CONTRIBUTING.md](CONTRIBUTING.md).
