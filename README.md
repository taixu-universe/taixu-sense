# Taixu Sense / 太虚感官 v44.7 — 桌面物理测量层（开源草稿）

> 项目名：**Taixu Sense / 太虚感官**｜版本：**v44.7**（2026-12-01 冻结）
> 仓库：`https://github.com/taixu-universe/taixu-sense`（Gitee 镜像：待建）
> 一句话：**把屏幕和声音变成一条 50 Hz 的物理量数据流，通过共享内存交给上层；只给测量值，不给语义、不判断、不预测、不动作。**
>
> **A 50 Hz raw screen + audio sensor for desktop agents — no OCR, no labels, just physics.**

## 这是什么

`感官` 是 Windows 10/11 x64 上的一个**桌面传感器层**：

- 眼：DXGI Desktop Duplication 连续抓屏；
- 耳：WASAPI 环回连续抓系统声音；
- 按 **50 Hz** 写一槽（20 ms），环 **500 槽 = 10 s**；
- **178 列**物理量（亮度/颜色/运动/流/响度/谱带/声像/事件/窗口等）+ 原始细节像素（Patch3 1:1 BGRA8）；
- 通过共享内存 `Taixu.Sense.*` 交给上层；**NaN = 没测到，不是 0**；
- 看哪里/看多快/开几个凹由上层通过控制道/请求道决定。

## 这不是什么

- 不是智能体：没有目标、奖励、分类、预测、语义标签；
- 不动作、不发声、不做 GUI/视频编码；
- 不默认落盘、不联网；
- 不是通用 SDK/产品：目前是**研究原型/参考实现**，没有稳定公共 API、没有安装包、没有 SLA。

## 适合谁

**主受众**：做 **computer-use / 桌面智能体**的工程与研究团队；需要真实桌面流、原始像素/PCM、50Hz 时间基、主动央凹，自己接策略/模型。
**副受众**：主动感知/具身研究者、Windows 图形/音频/性能工程师。
**不适合**：想要 OCR/ASR/目标检测的普通 AI 应用开发者、要开箱 SDK 的产品团队、非 Windows/非 NVIDIA 用户。

## 系统要求

- Windows 10/11 x64；
- .NET 8 运行时；
- 推荐 NVIDIA 驱动（`nvofapi64` + CUDA）用于默认 NVOF-640 光流；无 NVIDIA 会自动回退旧块流（能力下降但可跑）；
- 默认目标屏幕 **2560×1600@180Hz**；非该分辨率/ HDR 会降级（HDR 真路径 UNVERIFIED）；
- 单屏优先；多屏/多实例未验收；
- 仅 WASAPI 环回（无麦克风）。

## 构建

```powershell
# 需要 .NET 8 SDK
./build.ps1 -SourceDir .\src -OutDir .\out
```

公开源码：33 文件（32 个 .cs + csproj）；v44.7 原始树 37 文件，4 个内部启动脚本已移除（见 `docs/INTERNAL-SCRIPTS.md`）。产品冻结哈希见 `HASHES.md`。
**注意**：源码 build 产物与成品 DLL 不保证字节一致；只对发布产物承诺哈希。

## 快速试跑

```powershell
# 1) 构建后运行 30 秒（50Hz 写槽；0=常驻）
.\out\感官.exe 30
# 若 apphost 找不到 runtime（便携 .NET 常见），用：
# dotnet .\out\感官.dll 30

# 2) 另开终端，读最近 5 秒槽 CSV
.\out\感官.exe 读 5 > last5.csv
# 或：dotnet .\out\感官.dll 读 5 > last5.csv

# 3) 看 CSV（Python 无第三方依赖）
python demo\read_last5.py last5.csv
```

或直接：

```powershell
./demo/capture_last5.ps1 -ProductDir .\out -OutDir .\out\demo -Dotnet <dotnet.exe>
```

`记录 out.csv 1` 是“写完整 CSV 1 分钟”（第三参是分钟，不是秒）；`--存帧` 才落原始帧。

## 数据契约（简版）

- 槽环：`Taixu.Sense.N`，178 列 × 1,352 B/槽，500 槽；块 712,064 B；
- Schema4：`Taixu.Sense.N.Schema4`，178 列定义（名字/单位/NaN 政策）；
- 旁路段：Patch3/Flow2/Chg2/Win2/Evt2/Spec2/Space2/Track2/AV2/Fov/Ctl2/Ctl/Req/Cap；
- 坐标：屏幕物理像素；时间：QPC/槽序号；NaN 表示没测到；
- 详细见 `docs/ABI.md`（草稿，需从源码/Schema4 补全 178 列逐列表）。

## 已知限制（如实，不美化）

- HDR 真路径 UNVERIFIED（本机驱动不支持 FP16 抓帧）；
- 真实设备断流 UNVERIFIED；
- 640 vs 320 严格 50Hz 精度增益 UNVERIFIED；
- Track2 决策层未接；Spec2 仅 48/96 带；注意力默认关；
- 音频仅环回，声像不是真实空间方向/距离；
- 50.31 MiB/s 是回读计量，不是整机 CPU/延迟结论；
- UAC/锁屏/分辨率切换后视觉恢复、Evt2 槽序号等容器级欠债见源码/内部文档；
- 多屏、多实例、长稳未验收。

## 隐私与安全

- 会连续捕获**整个屏幕**和**系统声音**（含会议/聊天/DRM 内容）；
- 默认只写共享内存；`--存帧`/`记录` 显式才写文件；默认不联网；
- 安全桌面/UAC/DRM 是盲区；
- 使用者必须自行取得同意并遵守当地法律；不要把采集数据用于未经授权的监控。

## 许可证

**Apache-2.0**；版权署名 `Copyright 2026 太虚宇宙 (Taixu Universe)`（可在发布前改）。
第三方依赖与 NVIDIA 驱动约束见 `THIRD_PARTY_NOTICES.md`；NOTICE 见 `NOTICE`。

## 状态

- v44.7 冻结（2026-12-01）；当前仓库是**开源草稿**，不是产品发布；
- 后续 v2 契约/SDK 另仓，不混入本包；
- 欢迎复现、挑错、对抗复核；不接受“开箱即用产品”预期。
