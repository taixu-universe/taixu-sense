# 贡献指南

## 我们最需要的人

- Windows 图形/音频/NVOF 工程师：DDA/WASAPI/共享内存/性能；
- computer-use/桌面 agent 团队：真实使用场景、接入反馈；
- 主动感知/自监督研究者：实验设计、对抗复核；
- 能复现、能挑错的人：优先于“加功能”。

## 开发环境

- Windows 10/11 x64，.NET 8 SDK；
- 推荐 NVIDIA GPU + 驱动（NVOF/CUDA）；
- 构建：`./build.ps1 -SourceDir .\src -OutDir .\out`

## 提交

- 先开 issue 说明问题/场景，避免大改无讨论；
- 一个 PR 只做一件事；附复现步骤/日志/截图（脱敏）；
- **不要**提交 `bin/`、`obj/`、第三方 DLL、NVIDIA DLL、个人数据、屏幕截图原始内容；
- 不要改 178 列/ABI 兼容性；需要改先开 RFC；
- 不要用“改阈值凑绿”的方式修测试。

## 对抗复核

欢迎提交：

- 同场景逐值/独立 ground truth；
- 失败/降级/边界条件；
- 性能/资源/长稳数据；
- “README 说 A，实测是 B”的 issue。

## 许可

贡献默认按 Apache-2.0 授权；提交即同意。
