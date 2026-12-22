# 第三方声明

[English](THIRD_PARTY_NOTICES.md)

项目原创代码与文档采用 **GPL-3.0-only**，见 [LICENSE](LICENSE)（随包副本为 [NoitaWorldLite/LICENSE.txt](NoitaWorldLite/LICENSE.txt)）。以下组件与游戏内容保留各自的版权和许可，项目许可证不替代它们的授权。

## 随源码携带的运行时组件

| 组件 | 仓库文件 / 已核对版本 | 许可与全文 | 上游 |
| --- | --- | --- | --- |
| MoonSharp | `NoitaWorldLite/lib/MoonSharp.Interpreter.dll`，基于 2.0.0 的按需栈与空变参补丁；[构建与来源](third_party/MoonSharp.Stack/README.zh-CN.md) | BSD-3-Clause；[完整上游声明](NoitaWorldLite/lib/LICENSE.MoonSharp.txt)，保留其中的 KopiLua 等归属说明；项目补丁工具（[Program.cs](tools/NoitaWorld.MoonSharpStack/Program.cs)）采用 GPL-3.0-only | [moonsharp-devs/moonsharp](https://github.com/moonsharp-devs/moonsharp/tree/v2.0.0.0) |
| Box2D.NetStandard | `NoitaWorldLite/lib/Box2D.NetStandard.dll`，基于 2.4.7-alpha 的双精度源码分支；[构建与来源](third_party/Box2D.Double/README.zh-CN.md) | 上游 MIT；[完整声明](NoitaWorldLite/lib/LICENSE.Box2D.txt)，Erin Catto、Ben Ukhanov、Hugh Phoenix-Hulme 的版权行以原文为准；项目修改采用 GPL-3.0-only | [codingben/box2d-netstandard](https://github.com/codingben/box2d-netstandard/tree/v2.4) |
| Clipper（C# 源码） | `NoitaWorldLite/Core/Physics/Clipper/clipper.cs`，5.1.6（polyclipping SVN r330 的 `trunk/C#/clipper_library/clipper.cs`） | Boost Software License 1.0；[完整许可](NoitaWorldLite/Core/Physics/Clipper/LICENSE.Clipper.txt)，Angus Johnson 的版权与归属说明保留在源码文件头 | [polyclipping（SourceForge）](https://sourceforge.net/projects/polyclipping/) |
| libtess2（C# 移植） | `NoitaWorldLite/Core/Physics/LibTess/*.cs`，memononen/libtess2 提交 `56d5c87`（2018-05-23） | SGI Free Software License B 2.0；[完整许可](NoitaWorldLite/Core/Physics/LibTess/LICENSE.libtess2.txt)，SGI 的版权与许可声明及 Eric Veach 的作者行保留在每个源文件头 | [memononen/libtess2](https://github.com/memononen/libtess2/tree/56d5c87b596bfe792f79b2e41fde83b769f6406d) |
| Windows FMOD 音频桥接进程 | `NoitaWorldLite/Audio/audio-host.exe`，项目自有的 32 位进程间音频工作程序；源码 [worker.c](tools/NoitaWorld.AudioHost/worker.c)，构建脚本 [build_audio_host.ps1](tools/build_audio_host.ps1) | GPL-3.0-only（项目原创 C11 源码，使用标准 Win32 API 动态加载用户本机 Noita 的 FMOD DLL，不含任何 FMOD SDK 头文件或静态库） | 本仓库 `tools/NoitaWorld.AudioHost/` |

MoonSharp DLL 基于 NuGet `MoonSharp/2.0.0` 的 `netstandard1.6` 运行时，固定上游输入与确定性补丁输出哈希记录在 [MoonSharp 清单](third_party/MoonSharp.Stack/source-manifest.json)，可通过 [build_moonsharp.py](tools/build_moonsharp.py) 与 [NoitaWorld.MoonSharpStack](tools/NoitaWorld.MoonSharpStack/Program.cs) 完整复现并 `--check` 校验（Mono.Cecil 仅作为本地补丁构建工具引用自 tModLoader 安装目录，不随模组分发）。

Box2D 双精度源码分支的受管源文件哈希与输出哈希记录在 [Box2D 清单](third_party/Box2D.Double/source-manifest.json)，内核采用 `double` 向量、矩阵与标量（含转动关节标志、有符号扭矩、逐点接触求解及 `6/2` 迭代），宿主接口保留 `float` 读回兼容，可通过 [build_box2d.py](tools/build_box2d.py) 以固定 .NET SDK `8.0.428` 确定性重建并 `--check` 校验。

| 分发二进制文件 | SHA-256 |
| --- | --- |
| `NoitaWorldLite/lib/MoonSharp.Interpreter.dll` | `1ead0c4103ff72694d21e209a55fc44362212e2b5b4fff0d4cb224ac26ec9fc3` |
| `NoitaWorldLite/lib/Box2D.NetStandard.dll` | `cc1ac2aca55949e63c8388d82f9f1539ad50520c3159fe517beb5c05877dc818` |
| `NoitaWorldLite/Audio/audio-host.exe` | `2e3524c8f46a0b433736f382b23144c511ac9dc79b1b7ffdae1c221135f1f8cc` |

Clipper 源码来自上游 SVN r330；上游原始文件（UTF-8 BOM、CRLF）的 SHA-256 为 `b082fb67e2700b7810697c5b88d93abbdfc41f9e566e58f044a62ca5a6e7ab03`，仓库按 [.gitattributes](.gitattributes) 统一以 LF 行尾保存，使用 5.1.6 的 `OffsetPolygons` 处理刚体地形轮廓内缩。

libtess2 部分由上游提交 `56d5c87b596bfe792f79b2e41fde83b769f6406d` 的 C 源码（`Source/mesh.c`、`geom.c`、`dict.c`、`priorityq.c`、`sweep.c`、`tess.c`）移植为 C#，仅包含刚体多边形剖分所需逻辑；坐标保持 `float`，桶式分配器由托管 GC 替代。

再分发本仓库源码或构建包时须完整保留上述许可与版权声明。`NoitaWorldLite/LICENSE.txt` 与根目录 [LICENSE](LICENSE) 逐字节一致；**本项目的授权版本限定为 GPL-3.0-only**。

## 用户本机提供的游戏与运行环境

- **Noita © Nolla Games**：Lua、XML、贴图、音频及翻译等游戏内容均在运行时只读读取自用户本机的 Noita 安装（`data.wak`），不附带在本仓库或 `.tmod` 包中，也不受本项目 GPL 许可证覆盖。该运行时读取机制不代表 Nolla Games 的官方背书或额外授权。
- **FMOD Studio by Firelight Technologies Pty Ltd.**：Windows 客户端在运行时将 `NoitaWorldLite/Audio/audio-host.exe` 释放至本机用户临时子目录并启动，用于跨位数只读加载用户本机 Noita 安装目录中的 32 位 `fmod.dll`、`fmodstudio.dll` 与 `.bank` 音频库；本仓库不分发任何 FMOD 程序集或声音资产。
- **Terraria © ReLogic / tModLoader**：由用户自行安装。编译时引用本机 tModLoader 的公开 API 与元数据，项目许可证不覆盖游戏本体或加载器。tModLoader 许可见其[上游仓库](https://github.com/tModLoader/tModLoader)。

## 研究与社区参考

法杖求值语义参考了 NathanSnail 的 `wand_eval_tree`；群系、机制与术语核对参考了 [Noita 社区维基](https://noita.wiki.gg/)。外部参考资料不构成项目代码的许可证声明；引入任何新的第三方代码或资产时，须同步登记具体来源、版本、范围与许可证全文。
