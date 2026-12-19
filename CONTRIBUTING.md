# Contributing

[简体中文](CONTRIBUTING.zh-CN.md)

Thank you for your interest in contributing to Noita World Lite! Before starting, please read [README.md](README.md) for the mod's scope, runtime requirements, and build steps.

Original code and documentation in this repository are licensed under **GPL-3.0-only** (see [LICENSE](LICENSE)). By submitting a pull request, you confirm that you have the right to contribute your changes under GPL-3.0-only. If you introduce compatible third-party code, include the upstream copyright notice, source version, and full license text in the same commit and update [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Reporting Issues

When opening a bug report, please include:

- The Noita World Lite version or commit hash, tModLoader version, and Noita build version;
- World size, difficulty (Classic / Expert / Master / Journey), world seed, singleplayer or dedicated server setup, and other enabled mods;
- Minimal reproduction steps, separating **observed behavior** from **expected behavior**.

Before uploading logs, save excerpts, or screenshots, follow [SECURITY.md](SECURITY.md) to strip local usernames, absolute paths, Steam IDs, server IPs, and credentials. For security vulnerabilities, report privately per [SECURITY.md](SECURITY.md) instead of posting exploit details in a public issue.

## Architecture & Code Boundaries

- **Read-only local game assets**: All Noita data, scripts, sprites, audio, and game translations are loaded read-only at runtime from the player's own Noita installation. Never commit copyrighted game assets or unpacked Noita files to this repository.
- **Core vs. host separation**: Keep `NoitaWorldLite/Core/**` pure .NET with zero direct references to Terraria or tModLoader assemblies; place host integration, networking, and rendering bridges under `NoitaWorldLite/Content/**`. Use `WorldScale` / `NoitaScale` for cross-engine coordinate conversion (`1 Noita pixel = 4 Terraria world pixels`; each Terraria tile is `4×4 = 16` matter cells).
- **Server authority & item ledger**: In multiplayer, the server owns authoritative casting, damage, terrain, matter, and world drops. Noita item grants go through [Ledger.cs](NoitaWorldLite/Content/Ledger.cs), and spell acquisition and natural spawns are driven by [LiteAcquisition.json](NoitaWorldLite/Data/LiteAcquisition.json) and [LiteSpawns.json](NoitaWorldLite/Data/LiteSpawns.json).
- **Localization key isolation**: Runtime strings read from the local Noita install use the `NoitaWorldLiteLive.*` prefix, while original mod localization keys use `Mods.NoitaWorldLite.*` (under `NoitaWorldLite/Localization/*.hjson`), preventing tModLoader dev mode from writing dynamic game text back into `.hjson` files.

## Local Build & Pre-PR Checks

Before opening a pull request, verify a clean Release build locally (see [NoitaWorld.local.props.example](NoitaWorld.local.props.example) for optional path overrides):

```powershell
# Build and package the Release mod (ensure 0 errors and 0 new warnings)
dotnet build NoitaWorldLite/NoitaWorldLite.csproj -c Release -maxcpucount:2

# If your change touches third_party/ or build scripts, verify deterministic manifests
python -I tools/build_box2d.py --check
python -I tools/build_moonsharp.py --check
```

In your pull request description, explain the player-facing problem solved, summarize the changes, state what builds and in-game scenarios you verified, and note any remaining limits.
