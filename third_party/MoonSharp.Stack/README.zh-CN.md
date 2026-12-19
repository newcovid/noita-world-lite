# MoonSharp 按需栈与空变参补丁

[English](README.md)

本目录记录随模组分发的 MoonSharp 2.0.0 运行时补丁清单。上游来自 NuGet `MoonSharp/2.0.0` 的 `lib/netstandard1.6/MoonSharp.Interpreter.dll`，固定输入与确定性输出 SHA-256 保存在 [source-manifest.json](source-manifest.json)。上游源码版本对应 [v2.0.0.0](https://github.com/moonsharp-devs/moonsharp/tree/v2.0.0.0)，完整 BSD-3-Clause 及 KopiLua 等归属声明保留在 [LICENSE.MoonSharp.txt](../../NoitaWorldLite/lib/LICENSE.MoonSharp.txt)。项目编写的补丁工具采用 **GPL-3.0-only** 许可。

## 补丁设计

- **按需栈扩容（`FastStack<T>`）**：上游默认给每个处理器的值栈与执行栈各预分配 `131,072` 槽、编译循环栈预分配 `16,384` 槽。补丁将 `FastStack<T>` 的初始物理数组缩减为至多 `256` 槽，在实际访问、压栈、寄存器展开与裁剪清零时按 2 倍按需扩容，上限保持原构造容量不变，显著降低大量轻量 Lua 状态驻留时的内存占用。
- **Lua 空变参语义（`EmptyVarargs`）**：[Program.cs](../../tools/NoitaWorld.MoonSharpStack/Program.cs) 与 [LuaVarargsCompatibility.cs](../../tools/NoitaWorld.MoonSharpStack/LuaVarargsCompatibility.cs) 使用本机 tModLoader 自带的 `Mono.Cecil 0.11.6` 在初始化、缺参绑定、参数展开、元组展开与标量转换五处保留零长度可变参数尾部，使无实参调用时 `select("#", ...)` 正确返回 `0`，而显式传入 `nil` 或标量化 `(...)` 时仍按单值 `nil` 处理。
- **确定性输出**：补丁工具严格校验上游 DLL 的 SHA-256，并以固定 MVID 与零时间戳写出可逐字节复现的 `MoonSharp.Interpreter.dll`（SHA-256：`1ead0c4103ff72694d21e209a55fc44362212e2b5b4fff0d4cb224ac26ec9fc3`）。`Mono.Cecil` 仅用于本地补丁构建，不随模组分发。

## 复现构建与校验

普通模组编译直接使用 `NoitaWorldLite/lib/MoonSharp.Interpreter.dll`。如需独立复现并校验该补丁，可在 `NoitaWorld.local.props` 中将 `MoonSharpPackagePath` 指向本机缓存路径（或通过 `--package` 传入），并使用 .NET SDK `8.0.428` 运行 [build_moonsharp.py](../../tools/build_moonsharp.py)：

```powershell
# 首次下载固定 NuGet 输入包，重编补丁并核对已分发的 DLL
python -I tools/build_moonsharp.py --fetch --check

# 输入包已缓存时直接核对，或重编输出至指定路径
python -I tools/build_moonsharp.py --check
python -I tools/build_moonsharp.py --out out/MoonSharp.Interpreter.dll
```

完整许可证说明见根目录 [THIRD_PARTY_NOTICES.zh-CN.md](../../THIRD_PARTY_NOTICES.zh-CN.md)。
