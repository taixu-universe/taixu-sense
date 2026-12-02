# 内部脚本说明

v44.7 原始源码树里的 4 个内部启动脚本**没有进入公开仓库**：

- `启动.ps1`：写死 `D:\太虚宇宙\.sdk\dotnet8`、`D:\实战.csv`；
- `跑.bat` / `跑30分.bat`：写死本机便携 SDK/NuGet 缓存和测试视频路径；
- `实战.bat`：调用不存在的 `start.ps1`。

公开流程只用：

```powershell
./build.ps1 -SourceDir .\src -OutDir .\out
.\out\感官.exe 30
.\out\感官.exe 读 5 > last5.csv
```

如果以后要恢复这些内部脚本，请先把路径参数化、去掉个人数据路径，再放进 `src/internal/` 并加说明。
