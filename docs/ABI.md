# ABI 草稿（需从源码/Schema4 补全）

> 本文件只列**入口与口径**；178 列逐列名字/单位/NaN 政策必须从 v44.7 `Schema4`（11,520 B）或源码生成，不要凭记忆写。

## 1. 共享内存段

| 段 | 用途 |
|---|---|
| `Taixu.Sense.N` | 178 列槽环（500 槽 × 1,352 B + 头） |
| `Taixu.Sense.N.Schema4` | 178 列定义（名字/单位/速率/NaN 政策/实现状态） |
| `Taixu.Sense.N.Cap` | 能力目录/健康（默认 14 项） |
| `Taixu.Sense.N.Patch3` | 8 焦点 1:1 BGRA8 + 20 瓦片 1:2 |
| `Taixu.Sense.N.Flow2` | 32×20 流场 |
| `Taixu.Sense.N.Chg2` | 64×40 变化图 |
| `Taixu.Sense.N.Win2` | 窗口表 |
| `Taixu.Sense.N.Evt2` | ≤8 事件@10Hz |
| `Taixu.Sense.N.Spec2` | 48/96 带谱（默认关） |
| `Taixu.Sense.N.Space2` | 空间线索 |
| `Taixu.Sense.N.Track2` | ≤8 轨（只输出） |
| `Taixu.Sense.N.AV2` | 32×20 声源图 |
| `Taixu.Sense.N.Fov/Ctl2/Ctl/Req` | 控制/请求/回执 |

## 2. 槽环

- 178 列 × 1,352 B/槽，环 500 槽（10s@50Hz）；
- 块 712,064 B = 64 头 + 500×1,352 + 500×18×4（18 带侧区）；
- Schema4 校验和 `0x9B10C716`（v44.7）；
- 槽布局只追加不重排；CSV 列序与 Schema 一致。

## 3. 语义口径

- **NaN = 没测到**（掉线/静音/预热/无效格），不是 0；
- 坐标 = 屏幕物理像素（不是逻辑像素）；
- `capture_ts`/`emit_ts` 是抓帧/发布时刻，不是物理呈现时刻；
- 控制优先级：控制道 → Ctl2 → Fov → 请求道“看”；
- 冲突后写覆盖并回执，不静默合并。

## 4. 待补

- [ ] 178 列逐列表（名字/单位/类型/NaN 政策/速率）
- [ ] 槽头 64 B 字段表
- [ ] 段头 128 B 字段表
- [ ] 各段 payload 布局（Patch3/Flow2/Chg2/...）
- [ ] 示例消费者（C#/Python）读 MMF 而非 CSV
- [ ] 版本/兼容矩阵（v39 ABI / v44.7 段版本）

> 在补全前，外部消费者只能通过 `感官.exe 读 N` 的 CSV 入门；这不足以“直接接”。
