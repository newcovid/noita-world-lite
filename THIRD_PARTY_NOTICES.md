# Third-Party Notices

[简体中文](THIRD_PARTY_NOTICES.zh-CN.md)

Original code and documentation in this project are licensed under **GPL-3.0-only**; see [LICENSE](LICENSE) (packaged copy at [NoitaWorldLite/LICENSE.txt](NoitaWorldLite/LICENSE.txt)). The third-party components and external game assets listed below retain their own copyrights and licenses; this project's license does not replace or alter them.

## Bundled Runtime Components

| Component | Repository File / Verified Version | License & Full Text | Upstream |
| --- | --- | --- | --- |
| MoonSharp | `NoitaWorldLite/lib/MoonSharp.Interpreter.dll`, 2.0.0 with on-demand stack and empty-varargs patch; [build & source details](third_party/MoonSharp.Stack/README.md) | BSD-3-Clause; [full upstream notice](NoitaWorldLite/lib/LICENSE.MoonSharp.txt) preserving KopiLua and related attributions; patch tool ([Program.cs](tools/NoitaWorld.MoonSharpStack/Program.cs)) under GPL-3.0-only | [moonsharp-devs/moonsharp](https://github.com/moonsharp-devs/moonsharp/tree/v2.0.0.0) |
| Box2D.NetStandard | `NoitaWorldLite/lib/Box2D.NetStandard.dll`, double-precision source fork of 2.4.7-alpha; [build & source details](third_party/Box2D.Double/README.md) | Upstream MIT; [full notice](NoitaWorldLite/lib/LICENSE.Box2D.txt) preserving Erin Catto, Ben Ukhanov, and Hugh Phoenix-Hulme copyright lines; project modifications under GPL-3.0-only | [codingben/box2d-netstandard](https://github.com/codingben/box2d-netstandard/tree/v2.4) |
| Clipper (C# source) | `NoitaWorldLite/Core/Physics/Clipper/clipper.cs`, 5.1.6 (`trunk/C#/clipper_library/clipper.cs`, polyclipping SVN r330) | Boost Software License 1.0; [full license](NoitaWorldLite/Core/Physics/Clipper/LICENSE.Clipper.txt), preserving Angus Johnson's copyright and attribution header | [polyclipping (SourceForge)](https://sourceforge.net/projects/polyclipping/) |
| libtess2 (C# port) | `NoitaWorldLite/Core/Physics/LibTess/*.cs`, ported from `memononen/libtess2` commit `56d5c87` (2018-05-23) | SGI Free Software License B 2.0; [full license](NoitaWorldLite/Core/Physics/LibTess/LICENSE.libtess2.txt), preserving SGI copyright/license headers and Eric Veach author lines in each file | [memononen/libtess2](https://github.com/memononen/libtess2/tree/56d5c87b596bfe792f79b2e41fde83b769f6406d) |
| Windows FMOD Audio Bridge | `NoitaWorldLite/Audio/audio-host.exe`, first-party 32-bit IPC audio worker; source at [worker.c](tools/NoitaWorld.AudioHost/worker.c), build script at [build_audio_host.ps1](tools/build_audio_host.ps1) | GPL-3.0-only (original C11 source using standard Win32 APIs to load the user's local Noita FMOD DLLs dynamically; contains no FMOD SDK headers or static libraries) | This repository (`tools/NoitaWorld.AudioHost/`) |

The bundled MoonSharp assembly is built from NuGet `MoonSharp/2.0.0` (`netstandard1.6`). Pinned upstream input and deterministic patched output hashes are recorded in [third_party/MoonSharp.Stack/source-manifest.json](third_party/MoonSharp.Stack/source-manifest.json) and can be reproduced and verified with `--check` via [build_moonsharp.py](tools/build_moonsharp.py) and [Program.cs](tools/NoitaWorld.MoonSharpStack/Program.cs) (`Mono.Cecil` is referenced from the local tModLoader install strictly as a build-time patch tool and is not redistributed with the mod).

The Box2D double-precision fork records all tracked source hashes and deterministic output hashes in [third_party/Box2D.Double/source-manifest.json](third_party/Box2D.Double/source-manifest.json). Its solver uses `double` vectors, matrices, and scalars (with revolute joint sign preservation, signed max-torque handling, per-point contact solving, and `6/2` iterations) while preserving `float` readback compatibility for the host, and is deterministically rebuilt and verified via [build_box2d.py](tools/build_box2d.py) with pinned .NET SDK `8.0.428`.

| Distributed Binary | SHA-256 |
| --- | --- |
| `NoitaWorldLite/lib/MoonSharp.Interpreter.dll` | `1ead0c4103ff72694d21e209a55fc44362212e2b5b4fff0d4cb224ac26ec9fc3` |
| `NoitaWorldLite/lib/Box2D.NetStandard.dll` | `cc1ac2aca55949e63c8388d82f9f1539ad50520c3159fe517beb5c05877dc818` |
| `NoitaWorldLite/Audio/audio-host.exe` | `2e3524c8f46a0b433736f382b23144c511ac9dc79b1b7ffdae1c221135f1f8cc` |

Clipper source comes from upstream SVN r330 (upstream UTF-8 BOM/CRLF SHA-256 `b082fb67e2700b7810697c5b88d93abbdfc41f9e566e58f044a62ca5a6e7ab03`, stored with LF line endings per [.gitattributes](.gitattributes)) and is used via `OffsetPolygons` for rigid-body contour insetting.

The `libtess2` C# port covers only the polygon triangulation subset from upstream commit `56d5c87b596bfe792f79b2e41fde83b769f6406d` (`Source/mesh.c`, `geom.c`, `dict.c`, `priorityq.c`, `sweep.c`, `tess.c`); coordinates stay `float`, and the C bucket allocator is replaced by managed GC.

Redistributions of this repository or built packages must retain all license and copyright notices above. `NoitaWorldLite/LICENSE.txt` is a byte-identical copy of [LICENSE](LICENSE); **this project is licensed specifically under GPL-3.0-only**.

## User-Provided Games & Runtime Environment

- **Noita © Nolla Games**: Lua scripts, XML definitions, sprites, audio, and translations are loaded strictly read-only at runtime from the user's own Noita installation (`data.wak`). No Noita assets are included in this repository or `.tmod` package, nor covered by this project's GPL license. Local runtime loading does not imply endorsement or affiliation with Nolla Games.
- **FMOD Studio by Firelight Technologies Pty Ltd.**: On Windows, the client extracts and launches `NoitaWorldLite/Audio/audio-host.exe` in a temporary directory to bridge 64-bit tModLoader to the 32-bit `fmod.dll`, `fmodstudio.dll`, and `.bank` files in the user's own Noita installation; this repository distributes no FMOD binaries or sound banks.
- **Terraria © ReLogic / tModLoader**: Installed by the user. Builds reference public tModLoader APIs and metadata from the local installation; this project's license does not cover Terraria or tModLoader. See the [tModLoader upstream repository](https://github.com/tModLoader/tModLoader) for its license.

## Community & Reference Acknowledgements

Wand evaluation semantics drew reference from NathanSnail's `wand_eval_tree`; biome, mechanic, and terminology cross-checks referenced the [Noita Wiki](https://noita.wiki.gg/). External references do not serve as license grants for project code; any future third-party code or asset additions must document exact provenance, version, scope, and full license text here.
