# 构建与演示验证（2026-12-02）

## 环境

- Windows 11 x64
- .NET SDK 8.0.428（便携 SDK：`D:\太虚宇宙\.sdk\dotnet8`）
- 构建命令：

```powershell
$env:PATH="D:\太虚宇宙\.sdk\dotnet8;$env:PATH"
./build.ps1 -SourceDir .\src -OutDir .\out
```

## 构建结果

- **0 warning / 0 error**
- 产物 `out\感官.dll`：**417,792 B**，SHA256 `1D27281996FD51C57BD1FD34768281586AF24BCD68E5A77656E920897DFDD3B3`
- **与冻结成品 `6D5B74ED…` 不同**：源码 build 不保证字节复现；只对发布产物承诺哈希（README/HASHES 已写明）
- 产物包含 13 个第三方 DLL（NAudio/Vortice/SharpGen/System.*）

## Demo 结果

```powershell
./demo/capture_last5.ps1 -ProductDir .\out -OutDir .\demo-out -Dotnet <dotnet.exe>
python demo\read_last5.py .\demo-out\last5.csv
```

- **exit 0**
- `last5.csv`：**346,695 B / 252 行 / 178 列 / 250 数据行**
- Python 解析：列数 178、数据行 250、命中关键列 35（亮度/梯度/峰强/响度/Rms/峰速/色峰…）
- 示例：亮度 ≈196.58、梯度 ≈2.388、响度 0（桌面静音）、Rms 0；NaN 语义正常。

## 已知问题

- 直接运行 `out\感官.exe` 在“只有便携 SDK、没有系统 .NET 8 runtime”的机器上会报
  `It was not possible to find any compatible framework version`。
  解决：安装 .NET 8 Desktop Runtime，或用 `dotnet out\感官.dll 30`；demo 脚本已默认走 `dotnet dll`。
- `demo-out/` 与 `out/` 是本地验证产物，不进入发布 zip（`.gitignore` 已排除）。
- 隐私：demo 采集了 6 秒桌面（默认只写共享内存/CSV，不联网）；发布前不要把 `demo-out` 原始内容打进包。
