# Taixu Sense / 太虚感官 v44.7 — Release Notes（草稿）

- 版本：**v44.7**（2026-12-01 冻结）
- 类型：**研究原型 / 参考实现**，不是产品/SDK
- 平台：Windows 10/11 x64，.NET 8；默认档需 NVIDIA 驱动（NVOF/CUDA），无 N 卡回退旧块流
- 许可：Apache-2.0（版权署名待填）
- 仓库：`https://github.com/taixu-universe/taixu-sense`（Gitee 镜像 `<gitee>`

## 这个版本有什么

- 50 Hz 连续屏幕 + 系统声音采集；500 槽环 = 10 s；
- 178 列物理量（亮度/颜色/运动/流/响度/谱带/声像/事件/窗口等）；
- Patch3 原始细节像素（8 焦点 1:1 BGRA8 + 20 瓦片 1:2）；
- 旁路段：Flow2/Chg2/Win2/Evt2/Spec2/Space2/Track2/AV2；
- 控制/请求道：Ctl2/Fov/Ctl/Req，主动央凹/请求回执；
- 默认不落盘、不联网；NaN=没测到。

## 已知限制（必须读）

- HDR 真路径 UNVERIFIED；真实断流 UNVERIFIED；640 vs 320 严格 50Hz 增益 UNVERIFIED；
- 多屏/多实例/长稳未验收；音频仅环回；声像不是真实空间方向/距离；
- 50.31 MiB/s 是回读计量，不是整机 CPU/延迟结论；
- Track2 决策层未接；Spec2 仅 48/96 带；注意力默认关；
- 屏幕/声音采集有隐私风险，默认不落盘但采集本身敏感。

## 安装/构建

```powershell
./build.ps1 -SourceDir .\src -OutDir .\out
```

## 验证状态

- v44.7 冻结验收：L1 4/4 + ABI、L2 20/20、L3 48 组 + V36-22；AV2/HDR/真实断流等仍 UNVERIFIED；
- 本仓库不新增“已验证”声明；所有数字以冻结报告为准。

## 不承诺

- 无 SLA、无技术支持保证、无跨 GPU/多屏/长稳承诺；
- 不提供 OCR/ASR/语义/动作能力。
