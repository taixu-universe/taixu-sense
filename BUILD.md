# 构建（草稿）

## 要求

- Windows 10/11 x64
- .NET 8 SDK
- （运行默认档）NVIDIA 驱动 + `nvofapi64`/CUDA；无则回退旧块流

## 脚本

```powershell
./build.ps1 -SourceDir <v44.7源码目录> -OutDir <输出目录>
```

`build.ps1` 不写死本机路径；只做：

1. `dotnet restore`
2. `dotnet build -c Release`
3. 把 `bin/Release/net8.0/` 发布到 `OutDir`

## 注意

- 源码 build 产物（421,376 B）与冻结成品 `感官.dll`（417,792 B）**不保证字节一致**；只对发布产物承诺 SHA256。
- v44.7 源码是 37 文件（32 .cs + csproj/bat/ps1）；不要混入 `E:\太虚宇宙` 的其他目录。
- 运行需要 13 个第三方 DLL（NAudio/Vortice/SharpGen/System.*）；用 NuGet 还原，不要手工拷贝来源不明 DLL。
- `启动.ps1` 里的本机路径（`D:\...`）不要带进开源包；如保留，改成参数/环境变量。
