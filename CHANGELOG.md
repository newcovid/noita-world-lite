# Changelog

[简体中文](CHANGELOG.zh-CN.md)

## Unreleased

- Updated to multiplayer protocol `221` (adds server-authoritative Holy Mountain Perk Pouch container synchronization).
- Terraria and modded enemy spell defense scaling and 15+1 channel armor penetration: spells, explosions, electric shock, and material contact against Terraria and third-party modded enemies now resolve target `NPC.HitModifiers` through `SpellDefenseRule` (defaulting to smooth `BalancedTerraria` scaling or optional `StrictVanilla`) alongside player Magic/Summon armor penetration and per-channel natural armor penetration, mirrored in local cast prediction; Noita creatures and bosses retain zero base defense.
- Wand Editor collapse, third-party UI avoidance, and persistent dragging: added the `O` (`WandEditorToggle`) keybind to cycle open panel modes (`All -> HeldOnly -> Collapsed`) or toggle the closed quick-bar (with `ClosedQuickBarMode`), added draggable open panels and `Alt + Right-Click` closed quick-bar anchoring persisted per save, automatic avoidance of third-party UI panels and Calamity bars, and a reusable draggable window layout (`NoitaWindow`).
- Holy Mountain Perk Pouch: added a unique non-stackable 8-slot accessory container crafted at a Loom or Anvil from Silk, Gold/Platinum Bars, and Fallen Stars (Shimmer decrafting disabled, max 1 equipped across vanilla and modded accessory slots), scaling active capacity `2..8` with world progression while preserving prefixes and over-cap slots non-destructively, adding per-slot suspend toggles (resetting `NO_WAND_EDITING` oath commitment), and synchronizing authoritatively across portable and server-side multiplayer characters.

## 0.6.8

- Magic Storage, Master-mode boss summons, layered lighting, multiplayer wand editing, and teleport spell fixes: fixed Magic Storage exact wand and powder-pouch withdrawal matching and added bypass-deposit guards plus self-healing recovery for trapped managed flasks; added a clean `data.wak`-only Master-mode fallback when optional Nightmare scripts are absent and hardened multiplayer boss summon request timeouts and lifecycle cleanup; preserved additive and straight-alpha projectile glow (including modded weapons such as SHPC) under layered foreground lighting; eliminated multiplayer Wand UI spell-edit main-thread stutter with asynchronous custody checkpoints and dirty-slot synchronization; and fixed Small Teleport Bolt and sibling teleport spells to preserve impact-velocity wall/ceiling backoff, stay within playable world bounds, and synchronize reliably in multiplayer. Keeps multiplayer protocol `219`.

## 0.6.7

- Updated to multiplayer protocol `219`: integrated Terraria's built-in DPS Meter across singleplayer and dedicated-server multiplayer; added dedicated `NoitaEat` (`G`) keybind, mushroom ingestion (Terraria mushrooms / Quick Heal and Noita fungal bodies), and the 90% non-`FOOD_CLOCK` food satiety cap; enabled pickaxe/drill corpse clearing and added `CorpseDespawnSeconds` (default `120s`) and `GroundSpriteDespawnSeconds` (default `60s`) server settings (preserving natural vegetation, raised minions, and telekinesis-held corpses); hardened projectile death and terrain-cut hooks to eliminate ground-lingering projectiles; and eliminated Magic Storage and vanilla chest managed-potion deposit hitches with journal-authoritative reconciliation and non-blocking background saves.
- Wand acquisition routes, multiplayer container wands, and early progression rates: added 5 progression-spanning non-shuffle wand crafting recipes (single-world-universal materials, Shimmer decrafting disabled) and moon-phase wand offers on the Merchant, Demolitionist, Wizard, and Steampunker (only Level 1 starter wands preload Spark Bolt; all higher-tier crafted and shop wands come with empty slots); added multiplayer-safe Boss Treasure Bag wands (`100%` 1 Boss-tier wand + 3 cards per player's bag in Expert/Master) and fishing crate wands (`12%` Wood, `20%` Iron, `25%` Biome, `35%` Gold); expanded surface undead matching to all 29 vanilla zombie and Blood Moon undead variants, unlocked cave bats from Stage 0, and raised natural chest (`50%` surface forest, `30%` elsewhere) and ordinary enemy (`4%` undead, `2%` other families, `1.2%–2.2%` regional fallback) wand drop rates.

## 0.6.6

- Save, Magic Storage, and playability fixes: fixed natural potion validation rejecting stratified flask material codes beyond `1..2` (such as Unstable Teleportatium) and added bounded exponential backoff with deduplicated logging to background world-save retries; added full support for Mediumcore, Hardcore, and Journey characters across natural potion pickup and multiplayer flask/sun-seed throw, pour, and scoop handling; fixed a `StackOverflowException` when reloading worlds with a linked Magic Storage (`>= 0.7.0.11`) Remote Access unit; kept built-in Noita levitation active while the inventory is open; hardened `ElectricBox` and world-born prop persistence, thrown-flask cleanup, and Underworld natural prop activation boundaries.
- Runtime resource, audio bridge, VFS, and multiplayer hardening: added pre-allocation bounds checks to `data.wak`, loose VFS reads, and workshop translation CSV loading alongside directory-traversal and NTFS reparse-point confinement across all VFS loose-file lookups; disposed untracked dynamic GPU textures on mod unload; switched the Windows 32-bit FMOD audio bridge to content-addressed `%TEMP%\NoitaWorldLite-audio-cache\` binary reuse with stale temp cleanup, IPC newline filtering, and zero-span voice-stealing `NaN` guards in `worker.c`; reset paged-transfer state immediately on SHA-256 checksum failure, bounded scene-backdrop replication (`4096`), switched review undo closures to weak world references, and filtered non-finite floats across Lua spatial queries and vector/integer conversions. Keeps multiplayer protocol `218`.

## 0.6.5

- Updated to multiplayer protocol `218` (replicated rigid-body frames now carry pickaxeability and required pickaxe power tiers).
- Smart Cursor and solid matter mining: Smart Cursor now prioritizes passage-blocking pixel matter and mineable rigid bodies in the direction of your cursor (preserving Terraria's corridor-mining feel), eliminates diagonal, ray-endpoint, and mouse-neighborhood blind spots, and resists stray 1-pixel specks stealing focus; all passage-blocking grid matter (including static liquids and metallic/ore-tagged materials such as static gold, gold/silver/copper/diamond, brass, steel sand, and metal sand) can be cleared with a matching pickaxe tier (`0 / 55 / 210` by material durability) with zero ore drops and zero coin minting (`[indestructible]` no longer blocks character passage; burning pixels remain protected); blocking matter overlapping non-solid or actuated foreground tiles (platforms, torches, plants, furniture, actuated blocks) can be dug out cleanly without breaking the foreground structure; multiplayer clients align Smart Cursor targeting with local cast prediction and filter replicated rigid bodies by pickaxeability and pickaxe tier.
- Adopted the arcane violet-gold pixel-art mod icon suite (`icon_workshop.png` 512×512, `icon.png` 80×80, `icon_small.png` 30×30) unified with the [Public Wiki](https://wiki.mchaut.top/noita-world-lite/en/) emblem and repository hero banners, and switched `description_workshop.txt` to pure English for Steam Workshop native language slots.

## 0.6.4

- Runtime hardening and public source release: tightened the MoonSharp Lua runtime sandbox (removing `IO`, `OS_System`, `Debug`, `Dynamic`, and `Json`, and confining all VFS script loads to the local installation virtual root); switched world-generation memory load checks to pure managed `GC.GetGCMemoryInfo()` (zero P/Invoke); replaced inter-process shared memory traffic budgets with in-process thread-safe managed rate limiters; published clean Release packages with open mod inspection (`hideCode = false`, `hideResources = false`, `includeSource = false`, no `.pdb`) alongside English-first repository documentation. Keeps multiplayer protocol `217`.

## 0.6.3

- Dense spell performance and visual parity: incremental hitbox spatial indexing, zero-GC pure wand cast caching, fast paths for high-frequency spell modifiers, GPU vertex batching for glow quads, and controllable multithreading across singleplayer, multiplayer clients, and dedicated servers (with deterministic ascending writeback on dedicated servers); added High FPS Support sub-frame interpolation, sim-tick-locked temporal glow with continuous HDR `gfx_glow` weights, stretched spark rendering (`DrawLong`), hitbox swap-pop slot ordering, and same-frame dead-target filtering; added client setting `ShowProjectileDamageNumbers` (enabled by default). Keeps multiplayer protocol `217`.

## 0.6.2

- Broad performance update: improved throughput across the pixel matter grid, Box2D rigid-body solver and bridge, Lua scripting and dense spell/hitbox evaluation, texture uploads and layered rendering passes, font and audio IPC, and multiplayer chunk encoding and particle replication, reducing frame drops and stalls during heavy spell chains and dense particle bursts; fixed physics, RNG, and storage edge cases while keeping multiplayer protocol `217`.

## 0.6.1

- Third-party spawner compatibility (HERO's Mod, Cheat Sheet, DragonLens, etc.) for direct `NPC.NewNPC` spawns of all 192 Noita creatures and 19 bosses: authoritative first-tick `AI()` lazy initialization with full multiplayer sync and awake boss combat; bare host base shells despawn cleanly while keeping multiplayer protocol `217`.

## 0.6.0

- Updated to multiplayer protocol `217`.
- Connected Terraria character mana as a wand reserve mana pool included in total wand mana; added server setting `EnemyDeathMatter` to control enemy death matter spills; improved open-air boss hovering AI and fixed loose-footing ceiling clamps and Lukki grass raycasts.
- Introduced unified pixel-art mod icons (`icon_workshop.png` 512×512, `icon.png` 80×80, `icon_small.png` 30×30) and updated the bilingual [Public Wiki](https://wiki.mchaut.top/noita-world-lite/en/) with light/dark themes and refreshed wand, gold, difficulty, spell, and creature catalogs.

## 0.5.0

- Vanilla and modded Terraria grappling hooks anchor onto Noita solid/powder cells and dynamic/static rigid bodies (following body translation and rotation with clamped reaction impulses, releasing cleanly on destruction/carving/detachment, syncing in multiplayer, and preserving vanilla hook limits and tile behavior).
- Unified pixel fluid flow across slopes, half-blocks, and natural tile openings for vanilla Water, Lava, Honey, Shimmer, and all Noita liquids, preserving 16-unit volume conservation, tile extrusion, staggered multiplayer shore sync, and per-liquid seam rendering (material albedo, emissive lava glow, and shimmer tint); fixed `fusion_honey` footing and projectile platform interactions.
- Hardened multiplayer stability: stripped non-wire transient fields from cast snapshots, fixed multi-chain tentacle dismissal and private Verlet body lookups under FIFO slot reuse, isolated dual decorative particle clocks and stain aging across unfocused frames, and added budgeted delta packaging for cast matter delivery and flying particle settle states to prevent stalls under dense rainbow liquid firing.
- Expanded natural environmental generation for new worlds (ordinary and special seeds), populating underground, cavern, aquatic, and Underworld biomes with 26 original prop types, a 27-liquid stratified natural potion flask pool, and weathered cave micro-nooks scaled by world area and `NaturalPropDensity` (`0–3×`, default `1.0×`).
- Added craftable and throwable Paha Silmä (`evil_eye`, crafted at an Iron/Lead Anvil, revealing nearby ghosts and ethereal enemies while firing its plasma beam, right-click pickup on ground) and binding crystals for naturally spawned ghosts and shadow ghosts.
- Thrown and sliding emerald tablets break vanilla pots, rolling cacti, and cobwebs; Terraria projectiles and melee swings directly hit environmental props, summoned rigid bodies, and ghost crystals.
- Fixed world-edge bounds checks for water seam preparation, tile albedo masks, and natural puddle spawning.
- Money Magic (`MONEY_MAGIC`) automatically draws and makes change from the Piggy Bank (`player.bank`) when coin slots and main inventory are insufficient, backed by a generation-bound write-ahead wallet ledger on the server.
- Rebalanced all 158 ordinary Noita enemies and 19 bosses across Classic, Expert, and Master with progression-tiered HP and Terraria-weapon defense curves while preserving Noita spell armor penetration.
- Hardened Windows native FMOD audio bridging with live output device hot-switching, graceful fallback and polling recovery when no device is available, and singleplayer focus-loss mute/resume.
- Responsive local casting previews in multiplayer for triggers, bounces, explosions, and supported terrain cuts while the server validates mana, charges, terrain diffs, damage, and drops; adapted Magic Storage (`>= 0.7.0.11`) for per-charge spell card stacking and named flask persistence, and High FPS Support for slope and pixel-cut terrain visuals.
- Completed broad perk mechanics (Repulsion Field, Projectile Slow Field, Laser Eye, Repulsion Sector, Projectile Eater, Phasing Arc, Glass Cannon, Living on the Edge, Critical Plus, Homing Shots, Revenge/Close-range Crit, Pinpointer, Extra Knockback, Permanent Shield, typed immunities, Movement Faster, Breath Underwater, Lukki/Leggy Mutation, Feared, Gas Fire, Freeze Field, More Blood, Fungal Colony, Spontaneous Generation, Vomit, Bomb Materialization) alongside the bilingual [Public Wiki](https://wiki.mchaut.top/noita-world-lite/en/).

## 0.1.0

- Initial standalone `NoitaWorldLite` architecture bringing 422 spell acquisition routes, 192 creature identities (19 bosses), 100 perks, pixel matter and chemistry, rigid-body fracturing/burning/staining/backfill, layered lighting, glow and liquid refraction, original HUD elements, and dedicated-server multiplayer into ordinary Terraria worlds.
