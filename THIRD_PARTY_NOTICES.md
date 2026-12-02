# 第三方依赖与许可（草稿）

本包源码/成品依赖以下第三方组件。**发布前请按实际 NuGet 版本核对许可证原文**。

## NuGet / .NET

| 组件 | 版本（v44.7 csproj） | 许可证 | 说明 |
|---|---|---|---|
| NAudio.Wasapi | 2.2.1 | MIT | WASAPI 环回 |
| NAudio.Core | 2.2.1 | MIT | 音频基础 |
| NAudio.WinMM | 2.2.1 | MIT | 兼容 |
| Vortice.Direct3D11 | 3.8.3 | MIT | D3D11 |
| Vortice.DXGI | 3.8.3 | MIT | DXGI/DDA |
| Vortice.D3DCompiler | 3.8.3 | MIT | Shader 编译 |
| Vortice.Mathematics | 2.1.1 | MIT | 数学 |
| SharpGen.Runtime | 2.4.2-beta | MIT | COM 互操作；注意是 beta |
| Microsoft.Win32.Registry | 5.0.0 | MIT | 注册表 |
| .NET 8 Runtime | 8.x | MIT | 运行时 |

> 不要 commit `bin/`、`obj/` 或产品目录里的第三方 DLL；用 `dotnet restore` 还原。

## NVIDIA（专有）

源码通过 P/Invoke 调用：

- `nvcuda.dll`（CUDA Driver API）
- `nvofapi64.dll`（NVIDIA Optical Flow）
- `nvml.dll`（NVML）

这些是 **NVIDIA 驱动/SDK 组件**，不是本项目的代码：

- **不要随源码/发布包分发**；
- 用户需自行安装兼容的 NVIDIA 驱动；
- 使用受 NVIDIA 许可约束；本项目不授予任何 NVIDIA 权利；
- 无 NVIDIA 时程序应回退旧块流（能力下降但可跑）。

## Windows

D3D11/DXGI/Desktop Duplication、WASAPI、user32 等为 Windows 系统 API；调用不构成对 Windows 源代码的分发。

## 发布前动作

1. 生成 `THIRD_PARTY_NOTICES.md` 最终版（含每个包的 LICENSE 原文/链接、版权行）；
2. 生成 SBOM（CycloneDX 或 SPDX）；
3. 确认没有把 NVIDIA DLL、Windows SDK 二进制、个人路径/数据打进包；
4. 如选 Apache-2.0，补 `NOTICE` 文件。
