![Noita World Lite](assets/hero-banner-zh.png)

# Noita World Lite

[English](README.md) · [公开 Wiki](https://wiki.mchaut.top/noita-world-lite/) · [更新日志](CHANGELOG.zh-CN.md) · [贡献指南](CONTRIBUTING.zh-CN.md) · [安全策略](SECURITY.zh-CN.md) · [第三方声明](THIRD_PARTY_NOTICES.zh-CN.md)

Noita World Lite 是面向普通 Terraria 世界的 tModLoader 模组，将 Noita 的法杖、法术、像素物质与液体化学、敌怪、天赋和物理刚体带入常规泰拉世界，同时保留原版地图生成、尺寸与主线进度。游戏数据、图像、音频与翻译均在运行时只读加载自玩家本机的 Noita 安装。

## 核心内容

- 原生 `gun.lua` 求值、随机法杖、法术卡、背包随地编排、独立法杖魔力池（衔接泰拉魔力备用）及随身背包内有限次法术的黎明自动刷新。
- 像素物质模拟、液体化学、燃烧、爆炸、导电、逐像素破坏、物理刚体及通用实体组件行为。
- 11 种可制作翡翠石板（入门石板在工作台用 30 石块、3 坠落之星和 10 凝胶制作；投掷石板可击碎原版罐子、滚刺球与蛛网，物理技巧击杀普通敌怪获得双倍基础钱币）；支持铁/铅砧合成与投掷的巴汗斯尔玛（`evil_eye`，显形附近幽灵与无形敌怪并射出等离子光束）；自然刷新幽灵配套绑定水晶；非卡物品、药瓶／粉末口袋与女巫长袍通过 [LiteItemAcquisition.json](NoitaWorldLite/Data/LiteItemAcquisition.json) 和 [LiteFlaskRecipes.json](NoitaWorldLite/Data/LiteFlaskRecipes.json) 定义。
- 全部 422 种运行时法术在 [LiteAcquisition.json](NoitaWorldLite/Data/LiteAcquisition.json) 中逐项配置获取路线，按泰拉进度、敌怪家族与群系、Boss、宝藏袋、钓鱼匣、合成与 NPC 商店分配，并通过 [LiteWandRecipes.json](NoitaWorldLite/Data/LiteWandRecipes.json) 提供 5 档跨阶段法杖合成配方与 4 家 NPC 月相轮换法杖货架，普通腐化或猩红世界均可在同一存档集齐。完整图鉴与获取来源见 [公开 Wiki](https://wiki.mchaut.top/noita-world-lite/)。
- 启用 Lite 新建世界（含普通与特殊种子）时，在天然宝箱空槽追加法杖与法术，并按地图面积与服务端配置 `NaturalPropDensity`（`0–3×`，默认 `1.0×`）在地下、洞穴、水体与地狱生成 26 类原装环境物件、27 液池分层天然魔药瓶与风化洞穴微据点；普通泰拉近战挥砍与远程弹体可直接命中环境刚体、召唤刚体与幽灵水晶。已有世界的宝箱保持原内容，安装后可通过敌怪、Boss、箱匣、商店和配方集齐装备。
- 192 种 Noita 生物身份及其变体通过 [LiteSpawns.json](NoitaWorldLite/Data/LiteSpawns.json) 接入泰拉群系、事件与进度，具备独立怪物图鉴、击杀计数与旗帜；召唤与变形复用同一实体宿主。
- 100 项 Noita 天赋实现为泰拉饰品、消耗品、法杖工艺、召唤道具与世界道具；19 个 Noita Boss 使用泰拉原生 Boss 标记与小地图头像。
- 经典、专家、大师分别对应 Noita 普通、NG+1 与噩梦战斗规则，旅途模式跟随有效难度强度，按泰拉进度阶段适配敌怪血量与原版武器防御曲线。
- 原装金块、金粉、血钱与经济天赋统一按 `1 Noita 金 = 10 铜币` 结算；金钱魔法在钱币格与主背包不足时自动从猪猪存钱罐（`player.bank`）扣款并破零找零。
- 原版水、熔岩、蜂蜜和微光与全部 Noita 像素液体共享斜坡、半砖及天然岸块开口像素流动，支持角色与刚体接触、泼溅、微光染色及原版/模组抓钩锚定固体物质与刚体。法术破坏与化学作用默认保护玩家背景墙前的建筑、平台、绳索与火把，敌怪地形破坏默认关闭。
- 多人联机由服务器统一裁定伤害、地形、法杖、物质与掉落，施法端提供顺滑的本地弹道与支持法术的地形切口反馈。

当前版本为 **0.7.1**（联机协议 `223`）。

## 安装、运行时数据与存档

- **本机 Noita 安装要求**：需要 Terraria、tModLoader 及本机可读取 `data/data.wak` 的 Noita 安装；仓库与 `.tmod` 包内不含任何 Noita 或 Terraria 版权资源，启动时以只读方式读取玩家安装中的 `data.wak`（若订阅了 Noita 创意工坊「完全汉化」也会自动读取对应译文），缺少可读 `data.wak` 时终止加载。客户端与专用服务器须使用相同版本的 Noita World Lite。
- **Windows 原装 FMOD 音频桥接**：由于 tModLoader 运行在 64 位 .NET 8 进程中，而原版 Noita 随附 32 位 FMOD 运行库，Windows 客户端会在临时目录启动项目自有的开源 32 位桥接进程 `NoitaWorldLite/Audio/audio-host.exe`（由 [worker.c](tools/NoitaWorld.AudioHost/worker.c) 编译），从玩家本机 Noita 安装只读载入 `fmod.dll`、`fmodstudio.dll` 与声音 bank，跟随泰拉音效与环境音量滑条，支持输出设备在线热切换及无设备自动降级恢复；可在客户端配置开启「Noita 原装配乐」。macOS、Linux 或缺少声音库时自动回退为泰拉原生音效。
- **世界存档与兼容说明**：模组标识为 `NoitaWorldLite`，可直接加入新建或已有普通世界，游玩前建议先备份世界与角色存档。模组物质、持久物件、角色状态、法杖与法术卡随 tModLoader 存档保存；卸载模组后已发生的地形破坏不会自动恢复。本模组与完整版 Noita World 存档身份独立、不提供自动转换，请勿同时启用两者。详细配置说明见 [公开 Wiki 配置参考](https://wiki.mchaut.top/noita-world-lite/reference/configuration/)。

## 从源码构建

### 环境要求

- **.NET 8 SDK**（校验或重建第三方确定性程序集时使用 `8.0.428`）
- 本机 **tModLoader** 安装（提供编译目标 `tMLMod.targets` 及引用程序集）
- **Python 3**（可选，用于核对或从源码重建 Box2D 与 MoonSharp 补丁）
- **PowerShell 7** 与 **`i686-w64-mingw32-clang`**（可选，仅在 Windows 上重编 32 位 `audio-host.exe` 时需要）

### 构建步骤

1. **配置本机路径（可选）**：[Directory.Build.props](Directory.Build.props) 默认自动从 Steam 安装路径定位 `tModLoader`。若安装在自定义路径，将 [NoitaWorld.local.props.example](NoitaWorld.local.props.example) 复制为 `NoitaWorld.local.props` 并填写 `<TModLoaderPath>`（可用 `python -I tools/local_paths.py` 查看解析结果）。
2. **编译 Release 模组包**：

```powershell
dotnet build NoitaWorldLite/NoitaWorldLite.csproj -c Release -maxcpucount:2
```

构建完成后，打包产物输出至 `out/tml-save/Mods/NoitaWorldLite.tmod`（并在 `out/tml-save/Releases/` 同步写出带版本号的 `NoitaWorldLite-v<version>.tmod` 与 `.zip`），不会覆盖个人日常 tModLoader 存档目录。

### 验证与重编随附开源二进制

仓库内随附的三项二进制均提供完整对应源码与可复现构建脚本：

- **`NoitaWorldLite/lib/Box2D.NetStandard.dll`**（双精度 Box2D 分支，说明见 [third_party/Box2D.Double/README.zh-CN.md](third_party/Box2D.Double/README.zh-CN.md)）：

```powershell
python -I tools/build_box2d.py --check
```

- **`NoitaWorldLite/lib/MoonSharp.Interpreter.dll`**（MoonSharp 2.0.0 按需栈与空变参补丁，说明见 [third_party/MoonSharp.Stack/README.zh-CN.md](third_party/MoonSharp.Stack/README.zh-CN.md)；在 `NoitaWorld.local.props` 设置 `MoonSharpPackagePath` 或传 `--package`）：

```powershell
python -I tools/build_moonsharp.py --fetch --check
```

- **`NoitaWorldLite/Audio/audio-host.exe`**（Windows x86 FMOD 音频桥接进程，源码位于 [tools/NoitaWorld.AudioHost/worker.c](tools/NoitaWorld.AudioHost/worker.c)，构建脚本 [tools/build_audio_host.ps1](tools/build_audio_host.ps1)）：

```powershell
pwsh tools/build_audio_host.ps1
```

## 许可与贡献

项目原创代码与文档采用 **GPL-3.0-only** 许可，详见 [LICENSE](LICENSE)（打包副本为 [NoitaWorldLite/LICENSE.txt](NoitaWorldLite/LICENSE.txt)）与 [THIRD_PARTY_NOTICES.zh-CN.md](THIRD_PARTY_NOTICES.zh-CN.md)。问题反馈与代码贡献约定见 [CONTRIBUTING.zh-CN.md](CONTRIBUTING.zh-CN.md)。
