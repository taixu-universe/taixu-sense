using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace 感官;

/// <summary>
/// v43 P2：Evt2 变化事件流段 `Taixu.Sense.Evt2.&lt;路&gt;`（**576 B = 128 B 头 + 8×56 B 条目**，10 Hz）。
/// 依据 `v43-借用整合-20261129.md §1`、`v43收敛设计 §3.2`、`口径统一 §2 #15`。
/// 定位：Chg2 的"精炼层"（不替代 Chg2 图）——Chg2 给 64×40 全图变化强度，Evt2 给 ≤8 条可靠 ROI；
///   下游可只订阅事件流，像素细节走 Patch3 槽引用（**不新开小裁剪段**）。
/// 精炼五步（0 新回读，复用 Chg2 已算块值）：① 阈值 T=max(3σ,2 码)（σ=ChgRaw 滚动底噪码值）
///   ② 8 邻接连通域合并 ③ 包围盒对齐 8 屏幕 px（块=40 屏px 天然 8 的倍数）
///   ④ 剔除面积<2 块 ⑤ 按峰值降序取 ≤8，超出记截断丢弃。
/// 头 128 B：+0 'EVT2'=0x32545645 / +4 u16 版本1 / +6 u16 头长128 / +8 i32 最大事件8 / +12 i32 条目字节56 /
///   +16 i32 槽版本(共享.版本) / +20 i32 更新档10 / +24 i32 头校验 FNV([0..24)，校验置0) / +28 i32 旗标（bit0=无新帧） /
///   +32 i64 发布号（奇=写中）/ +40 i64 写QPC / +48 i64 槽序号 / +56 i32 事件数 / +60 i32 截断丢弃 /
///   +64 f32 当前σ（码值）/ +68 f32 当前阈值 T / +72 i32 有效块数 / +76 i32 L0重试计数 / +80 i32 L0重试丢弃 / +84..127 保留。
/// 条目 56 B：+0 i64 t_qpc / +8..+20 i32 x,y,w,h（屏幕 px，8 px 对齐）/ +24 f32 峰值（码值）/ +28 i32 面积块数 /
///   +32 f32 置信度=clamp((峰值−T)/(峰值+T),0,1) / +36 u8 新出现 / +37 u8 旗标(bit0 来自块内max，bit1 截断合并) /
///   +38 u16 优先序 / +40 i32 Patch3 槽号（−1=无）/ +44 i32 Patch3 路号（−1=无）/ +48 f32 预测残差（ROI 内 Chg2 max，码值）
///   / +52 u8 子块码（v44.5 A3 W1：0=无 1=20×20 2=10×10）/ +53 u8 子块掩码（4bit）/ +54 u16 精细偏移（x:4,y:4,w:4,h:4，单位 10px，辅助；
///   旧读者忽略；--evt2=子块关 时恒 0 = v44.2e 逐字节）。
/// 纪律：sensor 唯一写者；seqlock+FNV；无事件=事件数 0（真测量，非 NaN）；容量/版本不符→停用段+采集继续。
/// </summary>
public static class Evt2道
{
    public static string 名 = "Taixu.Sense.Evt2.0";
    public const uint 魔数 = 0x32545645;        // 'EVT2'
    public const int 版本 = 1;
    public const int 头长 = 128, 条目长 = 56, 最大事件 = 8;
    public static readonly int 块长 = 头长 + 最大事件 * 条目长;   // 576
    public static readonly uint 布局哈希 = 0xA140283B;            // 构建期常量（FNV-1a32 覆盖布局描述串）

    /// <summary>一条变化事件（屏幕物理像素；rect 8 px 对齐）。</summary>
    public struct 事件
    {
        public long tQPC;
        public int x, y, w, h;
        public float 峰值;                       // 码值（ROI 内 Chg2 块 max）
        public int 面积块数;
        public float 置信;
        public byte 新出现, 旗标;                // bit0=来自块内 max；bit1=被截断合并
        public ushort 优先序;
        public int 槽号, 路号;                   // Patch3 槽引用（−1=无）
        public float 预测残差;                   // ROI 内 Chg2 max（码值）
        // ---- v44.5 A3 W1：子块细化（写保留字节 +52..55；0=未细化，旧读者忽略）----
        public byte 子块码;                      // +52：0=无 1=20×20 2=10×10
        public byte 子块掩码;                    // +53：4bit（20×20 子块命中；10×10 码时=所在 20×20 象限位）
        public ushort 精细偏移;                  // +54：x:4bit,y:4bit,w:4bit,h:4bit（单位 10px，相对事件块左上；辅助）
    }

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static long _发布号;
    static 事件[] _上次 = Array.Empty<事件>();
    static int _上次数;
    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new byte[头长];
            _va.ReadArray(0, h, 0, 头长);
            uint m = BitConverter.ToUInt32(h, 0);
            int 长读 = BitConverter.ToInt32(h, 12);
            if (m != 0 && (m != 魔数 || BitConverter.ToUInt16(h, 4) != 版本 || 长读 != 条目长))
            {
                _坏因 = $"旧段不兼容（魔数 0x{m:X8}/版本 {BitConverter.ToUInt16(h, 4)}/条目长 {长读}）→ 停用 Evt2，采集继续";
                Console.WriteLine("  [Evt2] " + _坏因);
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            _发布号 = BitConverter.ToInt64(h, 32);
            if ((_发布号 & 1) != 0) _发布号++;
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            Console.WriteLine("  [Evt2] 不可用（" + _坏因 + "）→ 采集继续");
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
        }
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    static uint 头FNV(byte[] b)
    {
        uint f = 2166136261;
        for (int i = 0; i < 24; i++) { byte v = (i >= 24 - 4) ? (byte)0 : b[i]; f ^= v; f *= 16777619; }
        return f;
    }

    /// <summary>精炼：从 Chg2 块值（64×40，行主序）生成 ≤8 条 ROI。返回事件数；outT=当前阈值，out有效块=命中块数。</summary>
    public static int 精炼(float[] 块max, int 块X, int 块Y, float σ, long tQPC,
                          out 事件[] 出, out float outT, out int 有效块, out int 截断丢弃)
    {
        出 = Array.Empty<事件>();
        截断丢弃 = 0; 有效块 = 0;
        float T = Math.Max(3f * σ, 2f);
        outT = T;
        int n = Math.Min(块X * 块Y, 块max.Length);
        var 命中 = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (!float.IsFinite(块max[i])) continue;
            if (块max[i] >= T) { 命中[i] = true; 有效块++; }
        }
        if (有效块 == 0) { _上次 = Array.Empty<事件>(); _上次数 = 0; return 0; }
        // 8 邻接连通域
        var 访问 = new bool[n];
        var 候选 = new List<事件>(有效块 / 2 + 1);
        var 栈 = new Stack<int>();
        int[] dx = { -1, 0, 1, -1, 1, -1, 0, 1 }, dy = { -1, -1, -1, 0, 0, 1, 1, 1 };
        for (int i = 0; i < n; i++)
        {
            if (!命中[i] || 访问[i]) continue;
            访问[i] = true; 栈.Push(i);
            int bx0 = i % 块X, bx1 = bx0, by0 = i / 块X, by1 = by0, 面 = 0;
            float 峰 = 0;
            while (栈.Count > 0)
            {
                int c = 栈.Pop(); 面++;
                int cx = c % 块X, cy = c / 块X;
                if (cx < bx0) bx0 = cx; if (cx > bx1) bx1 = cx;
                if (cy < by0) by0 = cy; if (cy > by1) by1 = cy;
                if (块max[c] > 峰) 峰 = 块max[c];
                for (int k = 0; k < 8; k++)
                {
                    int xx = cx + dx[k], yy = cy + dy[k];
                    if (xx < 0 || xx >= 块X || yy < 0 || yy >= 块Y) continue;
                    int ni = yy * 块X + xx;
                    if (命中[ni] && !访问[ni]) { 访问[ni] = true; 栈.Push(ni); }
                }
            }
            if (面 < 2) continue;   // ④ 剔除面积<2 块（<80×80 屏px）
            int x = bx0 * 40, y = by0 * 40, w = (bx1 - bx0 + 1) * 40, h = (by1 - by0 + 1) * 40;
            // ③ 包围盒对齐 8 屏px（块=40px 天然对齐；防御性 floor/ceil）
            x = (x / 8) * 8; y = (y / 8) * 8;
            w = Math.Min(256, ((w + 7) / 8) * 8); h = Math.Min(256, ((h + 7) / 8) * 8);
            float 置 = Math.Clamp((峰 - T) / (峰 + T), 0f, 1f);
            // ROI 内 Chg2 max（=峰值；显式再扫一遍，语义=预测残差）
            候选.Add(new 事件
            {
                tQPC = tQPC, x = x, y = y, w = w, h = h, 峰值 = 峰, 面积块数 = 面,
                置信 = 置, 新出现 = 0, 旗标 = 1, 槽号 = -1, 路号 = -1, 预测残差 = 峰,
            });
        }
        候选.Sort((a, b) => b.峰值.CompareTo(a.峰值));
        if (候选.Count > 最大事件) { 截断丢弃 = 候选.Count - 最大事件; 候选.RemoveRange(最大事件, 截断丢弃); }
        // 新出现：与上一拍各事件 IoU<0.1 且中心距 > max(w,h)/2
        for (int i = 0; i < 候选.Count; i++)
        {
            var e = 候选[i];
            bool 新 = true;
            double ecx = e.x + e.w / 2.0, ecy = e.y + e.h / 2.0;
            for (int j = 0; j < _上次数; j++)
            {
                var p = _上次[j];
                double ix = Math.Max(0, Math.Min(e.x + e.w, p.x + p.w) - Math.Max(e.x, p.x));
                double iy = Math.Max(0, Math.Min(e.y + e.h, p.y + p.h) - Math.Max(e.y, p.y));
                double inter = ix * iy;
                double uni = (double)e.w * e.h + (double)p.w * p.h - inter;
                double iou = uni > 0 ? inter / uni : 0;
                double pcx = p.x + p.w / 2.0, pcy = p.y + p.h / 2.0;
                double 距 = Math.Sqrt((ecx - pcx) * (ecx - pcx) + (ecy - pcy) * (ecy - pcy));
                if (iou >= 0.1 || 距 <= Math.Max(e.w, e.h) / 2.0) { 新 = false; break; }
            }
            e.新出现 = (byte)(新 ? 1 : 0);
            e.优先序 = (ushort)(i + 1);
            候选[i] = e;
        }
        出 = 候选.ToArray();
        _上次 = 出; _上次数 = 出.Length;
        return 出.Length;
    }

    // =================================================================================
    // v44.5 A3 W1：Evt2 子块细化（默认开；--evt2=子块关 时主循环零调用 → +52..55 全 0，= v44.2e）
    // 数据源（0 新回读）：焦点凹0 已回读的 1:1 BGRA8 256²「当前/上一帧」像素（主.cs 凹像素/凹像素旧）。
    // 只处理 **单 40×40 块事件**（w==40&&h==40）且该块完整落在凹 256² 内；无该块像素/无新像素 → 码 0、rect 不动。
    // 20×20 四子块 Δ（编码域 luma 平均绝对差）≥ max(2码, 2×中位) 为命中；
    //   · 命中 ≥2 子块 → 码1(20×20)，rect=命中子块包围盒外扩对齐 8px（不超出该 40×40 块）；
    //   · 仅 1 子块命中 → 在该 20×20 内切 4×4 个 10×10 → 码2(10×10)，rect=10×10 命中包围盒（8px 对齐）。
    // 硬界：每事件 ≤4×4 子块、每拍 ≤8 事件（事件数天然≤8）→ CPU 有界；超界/异常保持原 rect。
    // 统计：子块报()（结束行）。
    // =================================================================================
    public static long 细化事件总, 细化拍数, 细化耗时tick;
    public static int 细化事件最大, 细化码1总, 细化码2总;

    /// <summary>1:1 子块细化（原地改事件 rect + 保留字节字段）。返回本拍细化事件数。
    /// W1 范围：事件 rect 为块对齐且 w,h ≤80（≤2×2 个 40×40 块；更大事件保持块级，CPU/偏移编码有界）。
    /// 每个 40×40 块：20×20 四子块 Δ 命中 → 码1；仅 1 象限命中 → 该象限内 4×4 个 10×10 → 码2；
    /// 无命中块保持 40×40；事件 rect=各块细化结果的并包围盒（8px 对齐，不越出原块）。全部块无命中 → 码0、rect 不动。</summary>
    public static int 子块细化(事件[] 出, int n, byte[] 当前, byte[] 上次, int 凹x, int 凹y, bool 有上次)
    {
        if (n <= 0 || 出 == null || 当前 == null || 上次 == null || !有上次) return 0;
        if (当前.Length < 256 * 256 * 4 || 上次.Length < 256 * 256 * 4) return 0;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int 做 = 0;
        var 差20 = new double[4];
        var 差10 = new double[16];
        for (int k = 0; k < n && k < 最大事件; k++)
        {
            var e = 出[k];
            if (e.w <= 0 || e.h <= 0 || (e.w % 40) != 0 || (e.h % 40) != 0 || e.w > 80 || e.h > 80) continue;
            int nbX = e.w / 40, nbY = e.h / 40, nb = nbX * nbY;
            int 新x0 = int.MaxValue, 新y0 = int.MaxValue, 新x1 = int.MinValue, 新y1 = int.MinValue;
            int 码 = 0, 掩 = 0, 命中块 = 0; bool 有细化 = false;
            for (int b = 0; b < nb; b++)
            {
                int bx = e.x + (b % nbX) * 40, by = e.y + (b / nbX) * 40;
                int ix = bx - 凹x, iy = by - 凹y;
                int rx0 = 0, ry0 = 0, rx1 = 40, ry1 = 40;   // 默认保持整块
                bool 块细化 = false; int 块码 = 0, 块掩 = 0;
                if (ix >= 0 && iy >= 0 && ix + 40 <= 256 && iy + 40 <= 256)
                {
                    for (int sj = 0; sj < 2; sj++)
                        for (int si = 0; si < 2; si++)
                            差20[sj * 2 + si] = 子块差(当前, 上次, ix + si * 20, iy + sj * 20, 20);
                    double 门20 = Math.Max(2.0, 2.0 * 中位(差20, 4));
                    int 掩20 = 0;
                    for (int i = 0; i < 4; i++) if (差20[i] >= 门20) 掩20 |= 1 << i;
                    if (掩20 != 0)
                    {
                        块细化 = true; 命中块++;
                        int 单 = (掩20 & (掩20 - 1)) == 0 ? (掩20 == 1 ? 0 : 掩20 == 2 ? 1 : 掩20 == 4 ? 2 : 3) : -1;
                        if (单 < 0)
                        {
                            块码 = 1; 块掩 = 掩20;
                            rx0 = 40; ry0 = 40; rx1 = 0; ry1 = 0;
                            for (int i = 0; i < 4; i++) if ((掩20 & (1 << i)) != 0)
                                {
                                    int sx = (i & 1) * 20, sy = (i >> 1) * 20;
                                    if (sx < rx0) rx0 = sx; if (sy < ry0) ry0 = sy;
                                    if (sx + 20 > rx1) rx1 = sx + 20; if (sy + 20 > ry1) ry1 = sy + 20;
                                }
                        }
                        else
                        {
                            int qx = (单 & 1) * 20, qy = (单 >> 1) * 20;
                            for (int sj = 0; sj < 4; sj++)
                                for (int si = 0; si < 4; si++)
                                    差10[sj * 4 + si] = 子块差(当前, 上次, ix + qx + si * 10, iy + qy + sj * 10, 10);
                            double 门10 = Math.Max(2.0, 2.0 * 中位(差10, 16));
                            int 掩10 = 0;
                            for (int i = 0; i < 16; i++) if (差10[i] >= 门10) 掩10 |= 1 << i;
                            块码 = 2; 块掩 = (byte)(1 << 单);
                            if (掩10 == 0) { rx0 = qx; ry0 = qy; rx1 = qx + 20; ry1 = qy + 20; }
                            else
                            {
                                rx0 = 40; ry0 = 40; rx1 = 0; ry1 = 0;
                                for (int i = 0; i < 16; i++) if ((掩10 & (1 << i)) != 0)
                                    {
                                        int sx = qx + (i & 3) * 10, sy = qy + (i >> 2) * 10;
                                        if (sx < rx0) rx0 = sx; if (sy < ry0) ry0 = sy;
                                        if (sx + 10 > rx1) rx1 = sx + 10; if (sy + 10 > ry1) ry1 = sy + 10;
                                    }
                            }
                        }
                        // 外扩对齐 8（块原点 40 对齐 → 结果 8 对齐；不超出该 40×40 块）
                        rx0 = (rx0 / 8) * 8; ry0 = (ry0 / 8) * 8;
                        rx1 = Math.Min(40, ((rx1 + 7) / 8) * 8); ry1 = Math.Min(40, ((ry1 + 7) / 8) * 8);
                        if (rx1 - rx0 >= 40 && ry1 - ry0 >= 40) { 块细化 = false; 命中块--; }   // 与整块相同 → 本块不细化
                    }
                }
                if (块细化)
                {
                    有细化 = true;
                    if (块码 > 码) 码 = 块码;
                    if (nb == 1) 掩 = 块掩; else 掩 |= 1 << b;
                }
                int gx0 = bx + rx0, gy0 = by + ry0, gx1 = bx + rx1, gy1 = by + ry1;
                if (gx0 < 新x0) 新x0 = gx0; if (gy0 < 新y0) 新y0 = gy0;
                if (gx1 > 新x1) 新x1 = gx1; if (gy1 > 新y1) 新y1 = gy1;
            }
            if (!有细化 || 命中块 == 0) continue;
            int nw = 新x1 - 新x0, nh = 新y1 - 新y0;
            if (nw >= e.w && nh >= e.h) continue;       // 没有实际缩小 → 不写子块字段
            int ox10 = (新x0 - e.x) / 10, oy10 = (新y0 - e.y) / 10, ow10 = nw / 10, oh10 = nh / 10;
            e.x = 新x0; e.y = 新y0; e.w = nw; e.h = nh;
            e.子块码 = (byte)码;
            e.子块掩码 = (byte)(掩 & 0xF);
            e.精细偏移 = (ushort)(((ox10 & 15) << 12) | ((oy10 & 15) << 8) | ((ow10 & 15) << 4) | (oh10 & 15));
            出[k] = e; 做++;
        }
        细化事件总 += 做; 细化拍数++;
        细化耗时tick += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        if (做 > 细化事件最大) 细化事件最大 = 做;
        for (int k = 0; k < n; k++) { if (出[k].子块码 == 1) 细化码1总++; else if (出[k].子块码 == 2) 细化码2总++; }
        return 做;
    }
    /// <summary>子块内平均 |Δluma|（编码域码值；BGRA8 → Rec.601 luma 整数近似）。side=10/20。</summary>
    static double 子块差(byte[] 当前, byte[] 上次, int x, int y, int side)
    {
        int 和 = 0, 像素 = side * side;
        for (int yy = 0; yy < side; yy++)
        {
            int o = ((y + yy) * 256 + x) * 4;
            for (int xx = 0; xx < side; xx++, o += 4)
            {
                int ya = (当前[o] * 29 + 当前[o + 1] * 150 + 当前[o + 2] * 77) >> 8;
                int yb = (上次[o] * 29 + 上次[o + 1] * 150 + 上次[o + 2] * 77) >> 8;
                和 += Math.Abs(ya - yb);
            }
        }
        return 和 / (double)像素;
    }

    /// <summary>小数组取中位（4 或 16 元素；拷贝后插入排序，不修改入参）。</summary>
    static double 中位(double[] a, int n)
    {
        var b = new double[n];
        Array.Copy(a, b, n);
        for (int i = 1; i < n; i++)
        {
            double v = b[i]; int j = i - 1;
            while (j >= 0 && b[j] > v) { b[j + 1] = b[j]; j--; }
            b[j + 1] = v;
        }
        return (n & 1) == 1 ? b[n / 2] : (b[n / 2 - 1] + b[n / 2]) * 0.5;
    }

    /// <summary>结束行统计：细化事件数/拍、码分布、单拍耗时（CPU 有界证据）。</summary>
    public static string 子块报()
    {
        long 拍 = Math.Max(1, 细化拍数);
        double 每拍µs = 细化耗时tick * 1e6 / System.Diagnostics.Stopwatch.Frequency / 拍;
        return $"Evt2子块：细化 {细化事件总 / 拍} 事件/拍（最大 {细化事件最大}，上限 8；每事件 ≤4×4 子块） ｜ 码1(20×20) {细化码1总} ｜ 码2(10×10) {细化码2总} ｜ 单拍细化 {每拍µs:F1} µs ｜ 0 新回读";
    }

    /// <summary>写一拍（seqlock）：发布号 奇→写头+条目→偶。tQPC=槽时刻（槽对齐）。</summary>
    public static void 写(long tQPC, long 槽序号, 事件[] 出, int 事件数, int 截断丢弃, float σ, float T, int 有效块, int 旗标)
    {
        if (_va == null) return;
        var h = new byte[头长];
        BitConverter.GetBytes(魔数).CopyTo(h, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(h, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(h, 6);
        BitConverter.GetBytes(最大事件).CopyTo(h, 8);
        BitConverter.GetBytes(条目长).CopyTo(h, 12);
        BitConverter.GetBytes(共享.版本).CopyTo(h, 16);
        BitConverter.GetBytes(10).CopyTo(h, 20);
        // 头校验覆盖 [0..24)，校验自身(24..27)置0（写QPC/发布号在范围外）
        BitConverter.GetBytes(旗标).CopyTo(h, 28);   // v43.3：头旗标 bit0=无新帧（事件数=0 保持上值）
        BitConverter.GetBytes((int)头FNV(h)).CopyTo(h, 24);
        long 奇 = (++_发布号) | 1;
        _va.Write(32, 奇); Thread.MemoryBarrier();
        BitConverter.GetBytes(奇).CopyTo(h, 32);
        BitConverter.GetBytes(tQPC).CopyTo(h, 40);
        BitConverter.GetBytes(槽序号).CopyTo(h, 48);
        BitConverter.GetBytes(事件数).CopyTo(h, 56);
        BitConverter.GetBytes(截断丢弃).CopyTo(h, 60);
        BitConverter.GetBytes(σ).CopyTo(h, 64);
        BitConverter.GetBytes(T).CopyTo(h, 68);
        BitConverter.GetBytes(有效块).CopyTo(h, 72);
        _va.WriteArray(0, h, 0, 头长);
        var eb = new byte[条目长];
        for (int i = 0; i < Math.Min(事件数, 最大事件); i++)
        {
            Array.Clear(eb, 0, 条目长);
            var e = 出[i];
            BitConverter.GetBytes(e.tQPC).CopyTo(eb, 0);
            BitConverter.GetBytes(e.x).CopyTo(eb, 8);
            BitConverter.GetBytes(e.y).CopyTo(eb, 12);
            BitConverter.GetBytes(e.w).CopyTo(eb, 16);
            BitConverter.GetBytes(e.h).CopyTo(eb, 20);
            BitConverter.GetBytes(e.峰值).CopyTo(eb, 24);
            BitConverter.GetBytes(e.面积块数).CopyTo(eb, 28);
            BitConverter.GetBytes(e.置信).CopyTo(eb, 32);
            eb[36] = e.新出现; eb[37] = e.旗标;
            BitConverter.GetBytes(e.优先序).CopyTo(eb, 38);
            BitConverter.GetBytes(e.槽号).CopyTo(eb, 40);
            BitConverter.GetBytes(e.路号).CopyTo(eb, 44);
            BitConverter.GetBytes(e.预测残差).CopyTo(eb, 48);
            eb[52] = e.子块码; eb[53] = e.子块掩码;                       // v44.5 A3 W1：保留字节 +52..55
            BitConverter.GetBytes(e.精细偏移).CopyTo(eb, 54);
            _va.WriteArray(头长 + i * 条目长, eb, 0, 条目长);
        }
        Thread.MemoryBarrier();
        _va.Write(32, 奇 + 1);
        Thread.MemoryBarrier();
    }

    public static string 报()
    {
        if (_坏因 != null) return $"[Evt2] 不可用（{_坏因}）→ 采集继续";
        return "[Evt2] 就绪（576B@10Hz 0回读）";
    }
}
