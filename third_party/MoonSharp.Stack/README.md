# MoonSharp On-Demand Stack & Empty-Varargs Patch

[简体中文](README.zh-CN.md)

This directory tracks the runtime patch manifest for the distributed MoonSharp 2.0.0 dependency. Upstream comes from NuGet `MoonSharp/2.0.0` (`lib/netstandard1.6/MoonSharp.Interpreter.dll`), with pinned input and deterministic output SHA-256 hashes recorded in [source-manifest.json](source-manifest.json). Upstream source matches [v2.0.0.0](https://github.com/moonsharp-devs/moonsharp/tree/v2.0.0.0), and the full BSD-3-Clause license plus KopiLua attributions are preserved in [LICENSE.MoonSharp.txt](../../NoitaWorldLite/lib/LICENSE.MoonSharp.txt). The patch tool written by this project is licensed under **GPL-3.0-only**.

## Patch Design

- **On-demand stack growth (`FastStack<T>`)**: Upstream pre-allocates `131,072` slots each for the value and execution stacks per processor and `16,384` slots for the compiler loop stack. The patch reduces the initial backing array of `FastStack<T>` to at most `256` slots and doubles capacity on demand during access, push, register expansion, and crop/clear while preserving the original maximum constructor capacity, dramatically cutting memory overhead when many lightweight Lua states coexist.
- **Lua empty-varargs semantics (`EmptyVarargs`)**: [Program.cs](../../tools/NoitaWorld.MoonSharpStack/Program.cs) and [LuaVarargsCompatibility.cs](../../tools/NoitaWorld.MoonSharpStack/LuaVarargsCompatibility.cs) use `Mono.Cecil 0.11.6` from the local tModLoader installation to preserve zero-length vararg tails at five sites (initialization, missing-argument binding, argument expansion, tuple unpacking, and scalar conversion), ensuring `select("#", ...)` returns `0` with no arguments while explicit `nil` or parenthesized `(...)` still yields a single `nil`.
- **Deterministic output**: The patcher verifies the upstream DLL SHA-256 and writes a byte-reproducible `MoonSharp.Interpreter.dll` with a fixed MVID and zero timestamp (SHA-256: `1ead0c4103ff72694d21e209a55fc44362212e2b5b4fff0d4cb224ac26ec9fc3`). `Mono.Cecil` is used only at patch-build time and is not redistributed with the mod.

## Reproducible Build & Verification

Regular mod builds reference `NoitaWorldLite/lib/MoonSharp.Interpreter.dll` directly. To independently reproduce and verify the patch, point `MoonSharpPackagePath` in `NoitaWorld.local.props` to your cached package (or pass `--package`) and run [build_moonsharp.py](../../tools/build_moonsharp.py) with .NET SDK `8.0.428`:

```powershell
# Download the pinned NuGet input package on first run, rebuild, and verify the distributed DLL
python -I tools/build_moonsharp.py --fetch --check

# Verify when the input package is already cached, or rebuild to an explicit output path
python -I tools/build_moonsharp.py --check
python -I tools/build_moonsharp.py --out out/MoonSharp.Interpreter.dll
```

For full licensing details, see [THIRD_PARTY_NOTICES.md](../../THIRD_PARTY_NOTICES.md).
