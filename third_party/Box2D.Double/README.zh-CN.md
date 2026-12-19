# Box2D.NetStandard 双精度源码分支

[English](README.md)

本目录保存 Noita World Lite 刚体物理依赖的可构建源码。上游基于 `Box2D.NetStandard/2.4.7-alpha` 的 `netstandard2.1` 程序集，其 MIT 版权声明与许可全文保存在 [LICENSE.Box2D.txt](LICENSE.Box2D.txt)；项目修改部分采用本仓库的 **GPL-3.0-only** 许可。

受管源文件与上游基准的 SHA-256 清单保存在 [source-manifest.json](source-manifest.json)（上游 NuGet 程序集 SHA-256 为 `94f1903594b0ba12084b582b9ea66c5f0f1da4b7d232cd31b2554d2abd29628f`，前序单精度补丁基准为 `00aa8f85edee65b102f490ea42beba93dab5878fe26c56b1722fd1a06cc5c81d`）。

## 技术特性

- **双精度物理内核**：刚体求解采用 `double` 向量、矩阵与标量，保留转动关节旋转标志修正、负最大扭矩的 `max(low, min(value, high))` 钳制语义、保留两点流形的逐点接触求解，以及按多边形顶点平均参考位置计算质量分布。`FloatCompatibility.cs` 为宿主保留 `float` 读回兼容接口，内核通过 `*Precise` 接口运算；坐标换算、材料密度与关节桥接位于 `NoitaWorldLite/Core/Physics`。
- **低分配岛与碰撞暂存**：碰撞距离单纯形顶点与索引采用内联／栈上存储；每个物理世界复用普通岛与 TOI 岛及接触求解器工作数组（使用前按构造顺序重置有效约束，TOI 容量为 `64/32`，求解采用 `6/2` 次迭代）。
- **宽相接触索引与栈上裁剪**：宽相碰撞按夹具及子形状索引查询已建接触，求解与监听回调保持原有链表遍历顺序；多边形与边接触裁剪复用栈上双顶点缓冲区，流形顶点、接触 ID 与求解输入保持一致。

## 复现构建与校验

`global.json` 固定使用 .NET SDK `8.0.428`，开启确定性编译与源码路径映射，所有源码按 LF 行尾保存。从仓库根目录运行 [build_box2d.py](../../tools/build_box2d.py)：

```powershell
# 核对源码清单哈希、重编并验证已分发的 Box2D.NetStandard.dll
python -I tools/build_box2d.py --check
```

去掉 `--check` 会就地更新 `NoitaWorldLite/lib/Box2D.NetStandard.dll`，也可通过 `--out` 输出到独立路径进行比对。当前分发 DLL 的确定性 SHA-256 为 `827c9f7674024734e479ee2b64597da721133b7dc6d07c111c9fd80f641747f8`。
