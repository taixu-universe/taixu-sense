# v44.7 冻结哈希

## 成品（`E:\太虚宇宙\感官\`）

| 文件 | 大小 | SHA256 |
|---|---:|---|
| `感官.dll` | 417,792 | `6D5B74ED9BFA83A15FEDA57D98FF7E1B50D3B836216478B416B2F0B2B005DF8A` |
| `感官.exe` | 151,552 | `58F5C13A5255B6EE4B736A60918B244F5BE76E2DF8F4DA83A993DD443B264779` |
| `感官.deps.json` | 11,041 | `1555CE2FA63C5A8F2748F8ACC0D868E2BC656B3F193FB7901A78496586C5D0E1` |
| `感官.runtimeconfig.json` | 340 | `28329CF08F6505E73806B17558B187C02F0C1C516FE47EBFB7A013D082AAA306` |

## 本次公开包构建（2026-12-02）

- `out\感官.dll` 417,792 B，SHA256 `1D27281996FD51C57BD1FD34768281586AF24BCD68E5A77656E920897DFDD3B3`
- 与冻结成品不同；源码构建不保证字节复现。详见 `BUILD-VERIFY.md`。

## 源码

- v44.7 原始源码树：37 文件（32 .cs + csproj/bat/ps1），聚合 `092396A66A9B42455FFAC801B0BE079BE71915A22FB9217FB1600EA4361CEFE2`；
- 公开仓 `src/`：33 文件（32 .cs + csproj）；4 个内部启动脚本已移除，见 `docs/INTERNAL-SCRIPTS.md`；
- **源码 build 产物与成品 DLL 不保证字节一致**；只对发布产物承诺 SHA256。

## 发布前

```powershell
Get-FileHash .\out\感官.dll -Algorithm SHA256
Get-FileHash .\out\感官.exe -Algorithm SHA256
```

把完整哈希写进 Release notes 和 `SHA256SUMS`；不要只写前缀。
