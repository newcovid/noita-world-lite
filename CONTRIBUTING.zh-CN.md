# 贡献指南

[English](CONTRIBUTING.md)

欢迎为 Noita World Lite 提交问题反馈或改进补丁！开始前请先阅读 [README.zh-CN.md](README.zh-CN.md)（或 [README.md](README.md)）了解模组范围与构建方法。

本项目原创代码与文档采用 **GPL-3.0-only** 许可（见 [LICENSE](LICENSE)）。提交 Pull Request 即表示你有权按 GPL-3.0-only 许可贡献这些改动；若引入兼容的第三方代码，必须在同一提交中附上完整版权声明、来源版本与许可证文本并更新 [THIRD_PARTY_NOTICES.zh-CN.md](THIRD_PARTY_NOTICES.zh-CN.md)。

## 提交问题（Issues）

提交缺陷报告时请尽量附上：

- Noita World Lite 版本号或提交哈希、tModLoader 版本与 Noita 构建版本；
- 世界尺寸、难度（经典／专家／大师／旅途）、地图种子、单人或专用服务器联机环境，以及同时启用的其它模组列表；
- 最短可复现步骤，并区分**实际观察到的现象**与**预期行为**。

上传日志、存档摘要或截图前，请先按 [SECURITY.zh-CN.md](SECURITY.zh-CN.md) 检查并脱敏本机用户名、绝对路径、Steam ID、服务器 IP 及任何访问凭据。涉及安全隐患的问题请按 [SECURITY.zh-CN.md](SECURITY.zh-CN.md) 私密上报，不要在公开 Issue 中附带利用细节。

## 架构与代码边界

- **只读本机安装资源**：所有 Noita 游戏数据、脚本、图像、音频与原文翻译均在运行时从用户自己的 Noita 安装只读加载，严禁向仓库提交任何受版权保护的游戏资产或解包文件。
- **核心与宿主解耦**：`NoitaWorldLite/Core/**` 保持纯 .NET 代码，不直接引用 Terraria 或 tModLoader 程序集；宿主集成、网络同步与渲染桥接放在 `NoitaWorldLite/Content/**`。跨引擎坐标与像素换算统一使用 `WorldScale`／`NoitaScale`（`1 Noita 像素 = 4 泰拉世界像素`，每泰拉物块为 `4×4 = 16` 物质格）。
- **权威端与资源记账**：多人联机中服务器拥有正式施法、伤害、地形、物质与世界掉落；Noita 物品产出统一经过 [Ledger.cs](NoitaWorldLite/Content/Ledger.cs) 记账，法术获取与生物刷新分别由 [LiteAcquisition.json](NoitaWorldLite/Data/LiteAcquisition.json) 与 [LiteSpawns.json](NoitaWorldLite/Data/LiteSpawns.json) 驱动。
- **本地化键隔离**：运行时从 Noita 安装动态读取的文本使用 `NoitaWorldLiteLive.*` 前缀，模组原创本地化文本使用 `Mods.NoitaWorldLite.*`（位于 `NoitaWorldLite/Localization/*.hjson`），避免 tModLoader 开发模式把动态游戏原文写回 `.hjson` 文件。

## 本地构建与提交前检查

提交 Pull Request 前请在本机完成干净 Release 构建（配置说明见 [NoitaWorld.local.props.example](NoitaWorld.local.props.example)）：

```powershell
# 编译并打包 Release 模组（确保 0 错误、0 新增警告）
dotnet build NoitaWorldLite/NoitaWorldLite.csproj -c Release -maxcpucount:2

# 若改动涉及 third_party/ 或构建工具，同步校验确定性构建清单
python -I tools/build_box2d.py --check
python -I tools/build_moonsharp.py --check
```

请在 Pull Request 描述中写明要解决的玩家体验问题、改动摘要、已执行的本地构建／游戏内实测范围以及已知边界。
