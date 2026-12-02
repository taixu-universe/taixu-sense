using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace 感官;

/// <summary>
/// v43 P4：Space2 听觉空间线索段 `Taixu.Sense.Space2.&lt;路&gt;`（**128 B 头 + 7×f32 payload（+4 B 对齐）= 160 B**，50 Hz 单缓冲 seqlock）。
/// 依据 `v43-视听空间扩展.md §2`、`v43收敛设计 §3.4`、`口径统一 §2 #18`。
/// 数据源：耳 10 ms 块（L/R 波形 → 中/侧能量、逐耳低/中/高能量、起音包络 D/R）+ 槽级 声像x/音高历史；**不依赖 Spec2**（Spec2 关也出）。
/// 0 GPU 回读；标称 160 B×50 Hz=8,000 B/s（seqlock 标记另写 +16 B/帧 → 实测 8,800 B/s ≈0.0084 MiB/s）。
/// 头 128 B：+0 'SPA2'=0x32415053 / +4 u16 版本1 / +6 u16 头长128 / +8 i64 发布号（奇=写中/偶=可读）/
///   +16 i64 写QPC（与槽 T 同值，同钟）/ +24 i64 槽序号（=槽 CSV 序号）/ +32 i64 起音计数 / +40 i64 最近起音QPC /
///   +48 i32 字段数7 / +52 i32 字段字节4 / +56 i32 槽版本39 / +60 i32 单声道(1=本槽单声道) /
///   +64 i32 D/R 有效起音数 / +68 u32 头校验 FNV1a([0..68)) / +72 i32 有效位掩码（bit0..6=字段0..6非NaN）/
///   +76 i32 NaN 原因位（bit0 单声道 / bit1 无空间处理 / bit2 静音或无有效块 / bit3 耳掉 / bit4 起音不足(D/R NaN) /
///   bit5 历史不足(变化率/Doppler 预热)）/ +80..127 保留 48 B。
/// 帧 160 B：+128 f32 宽度(0..1) / +132 f32 D/R(dB，代理) / +136 f32 声像变化率(/s) / +140 f32 Doppler(比例/0.1s 代理) /
///   +144 f32 低平衡(−1..+1) / +148 f32 中平衡 / +152 f32 高平衡 / +156 f32 保留。
/// NaN 四态：单声道（宽度=0/平衡=0 真测量，标签在原因位 bit0）、无空间处理（宽度≈0 且非单声道，真测量 bit1）、
///   静音/无有效块（全 NaN，bit2）、耳掉（发布停：转坏当拍写一帧全 NaN 原因 bit3，之后不再写，读者按写QPC 判 stale）。
/// </summary>
public static class Space2道
{
    public static string 名 = "Taixu.Sense.Space2.0";
    public const uint 魔数 = 0x32415053;      // 'SPA2'
    public const int 版本 = 1, 头长 = 128, 块长 = 160, 槽版本 = 39;
    /// <summary>布局哈希 = FNV1a32(段布局描述串)，构建期常量；Cap 目录登记用（只读、不自引用）。</summary>
    public const uint 布局哈希 = 0xCA450EAB;

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    static long _发布号;          // 奇=写中 / 偶=可读；单写者=主线程
    static long _槽计数;          // 本段已处理槽数（历史/预热用，不是槽序号）
    static readonly double[] _声像史 = new double[6];
    static readonly double[] _音高史 = new double[6];
    static bool _耳掉已报;
    public static long 发布号 => _发布号;

    // v43.7：环回按 ~50 ms 突发交付（每突发 5×10 ms 块），20 ms 槽多数槽没有新块 → 沿用上一帧测量（标 bit6 保持），
    // 只有"本槽确实到了新块且全部无声"才判静音。避免 50 Hz 帧一半是假静音 NaN。
    static long _上次总块数 = -1;
    static bool _有上帧;
    static double _上宽, _上DR, _上率, _上多, _上低, _上中, _上高;
    static bool _上单声道;
    static int _上DR有效, _上掩码, _上原因;
    static long _上起音累计, _上最近起音;

    // 原因位
    const int 因_单声道 = 1, 因_无空间 = 2, 因_静音 = 4, 因_耳掉 = 8, 因_起音不足 = 16, 因_历史不足 = 32, 因_保持 = 64;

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
            if (m != 0 && (m != 魔数 || BitConverter.ToUInt16(h, 4) != 版本 || BitConverter.ToUInt16(h, 6) != 头长))
            {
                _坏因 = $"旧段不兼容（魔数 0x{m:X8}/版本 {BitConverter.ToUInt16(h, 4)}）→ 停用 Space2，采集继续";
                Console.WriteLine("  [Space2] " + _坏因);
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            _发布号 = BitConverter.ToInt64(h, 8);
            _发布号 &= ~1L;   // 旧写者已死：复位到偶（可读）
            写静态头();
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            Console.WriteLine("  [Space2] 不可用（" + _坏因 + "）→ 采集继续");
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
        }
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    static void 写静态头()
    {
        if (_va == null) return;
        var f = new byte[块长];
        BitConverter.GetBytes(魔数).CopyTo(f, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(f, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(f, 6);
        BitConverter.GetBytes(_发布号).CopyTo(f, 8);
        BitConverter.GetBytes(7).CopyTo(f, 48);
        BitConverter.GetBytes(4).CopyTo(f, 52);
        BitConverter.GetBytes(槽版本).CopyTo(f, 56);
        BitConverter.GetBytes((int)头FNV(f)).CopyTo(f, 68);
        _va.WriteArray(0, f, 0, 块长);
    }

    static uint 头FNV(byte[] b)
    {
        uint f = 2166136261;
        for (int i = 0; i < 68; i++) { f ^= b[i]; f *= 16777619; }
        return f;
    }

    static bool 双有限(double v) => double.IsFinite(v);

    static double 平衡(double l, double r)
    {
        double s = l + r;
        if (!(s > 1e-20)) return double.NaN;
        return Math.Clamp((r - l) / s, -1.0, 1.0);
    }

    /// <summary>主线程每槽调用一次（50 Hz）：算派生量并发布一帧。声像x/音高来自槽（18 带常开路径，不依赖 Spec2）。</summary>
    public static void 每槽跑(long 写QPC, long 槽序号, bool 耳坏, double 声像x, double 音高, in Space2输入 输入)
    {
        if (_va == null) return;

        // 历史：先算（用 5 槽=100 ms 前）后推本槽
        int hi = (int)(_槽计数 % 6);
        double 声像5 = _槽计数 >= 5 ? _声像史[(int)((_槽计数 - 5) % 6)] : double.NaN;
        double 音高5 = _槽计数 >= 5 ? _音高史[(int)((_槽计数 - 5) % 6)] : double.NaN;
        double 变化率 = (双有限(声像x) && 双有限(声像5)) ? Math.Clamp((声像x - 声像5) / 0.1, -20.0, 20.0) : double.NaN;
        // Doppler：单音源代理（相对音高偏移 / 0.1 s），不是 m/s；音高不可测（NaN/≤0）→ NaN
        double doppler = (双有限(音高) && 音高 > 0 && 双有限(音高5) && 音高5 > 0)
            ? Math.Clamp((音高 / 音高5 - 1.0) / 0.1, -0.2, 0.2) : double.NaN;
        _声像史[hi] = 声像x;
        _音高史[hi] = 音高;
        _槽计数++;

        if (耳坏)
        {
            // 耳掉：发布停（读者按写QPC 判 stale）；转坏当拍写一帧全 NaN 并标原因 bit3，之后不再写
            if (!_耳掉已报)
            {
                _耳掉已报 = true;
                写帧(写QPC, 槽序号, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                      false, 0, 0, 因_耳掉, 输入.起音累计, 输入.最近起音QPC);
            }
            return;
        }
        _耳掉已报 = false;

        bool 新块 = 输入.总块数 != _上次总块数;
        _上次总块数 = 输入.总块数;
        if (输入.有声块数 <= 0)
        {
            if (!新块 && _有上帧)
            {
                // 本槽无新 10 ms 块（环回突发间隙）：沿用上一帧测量，标 bit6 保持（不伪造新测量、也不报假静音）
                写帧(写QPC, 槽序号, _上宽, _上DR, _上率, _上多, _上低, _上中, _上高, _上单声道,
                     _上DR有效, _上掩码, _上原因 | 因_保持, _上起音累计, _上最近起音);
                return;
            }
            _有上帧 = false;
            // 有新块但全部 VAD=0（真静音）/ 无有效块/未预热：全 NaN（不拿底噪或 0 冒充）
            写帧(写QPC, 槽序号, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                  false, 0, 0, 因_静音, 输入.起音累计, 输入.最近起音QPC);
            return;
        }

        int 块 = 输入.有声块数;
        double rmsMid = Math.Sqrt(Math.Max(0.0, 输入.中能) / 块);
        double rmsSide = Math.Sqrt(Math.Max(0.0, 输入.侧能) / 块);
        double 宽度 = (rmsMid + rmsSide) > 1e-12 ? Math.Clamp(rmsSide / (rmsMid + rmsSide), 0.0, 1.0) : double.NaN;
        double dr = 输入.DR有效数 >= 2 ? 输入.DR : double.NaN;       // 有效起音<2 → NaN（设计 §2）
        bool 单声道 = 输入.单声部块数 * 2 >= 块;
        double 低 = 平衡(输入.低L, 输入.低R);
        double 中 = 平衡(输入.中L, 输入.中R);
        double 高 = 平衡(输入.高L, 输入.高R);

        int 掩码 = 0;
        if (双有限(宽度)) 掩码 |= 1;
        if (双有限(dr)) 掩码 |= 2;
        if (双有限(变化率)) 掩码 |= 4;
        if (双有限(doppler)) 掩码 |= 8;
        if (双有限(低)) 掩码 |= 16;
        if (双有限(中)) 掩码 |= 32;
        if (双有限(高)) 掩码 |= 64;

        int 原因 = 0;
        if (单声道) 原因 |= 因_单声道;
        else if (双有限(宽度) && 宽度 < 0.01) 原因 |= 因_无空间;
        if (!双有限(dr)) 原因 |= 因_起音不足;
        if (!双有限(变化率) || !双有限(doppler)) 原因 |= 因_历史不足;

        // 保存本帧测量供突发间隙"保持"（原因位 bit6 在保持时另置；这里存原值）
        _上宽 = 宽度; _上DR = dr; _上率 = 变化率; _上多 = doppler; _上低 = 低; _上中 = 中; _上高 = 高;
        _上单声道 = 单声道; _上DR有效 = 输入.DR有效数; _上掩码 = 掩码; _上原因 = 原因;
        _上起音累计 = 输入.起音累计; _上最近起音 = 输入.最近起音QPC; _有上帧 = true;

        写帧(写QPC, 槽序号, 宽度, dr, 变化率, doppler, 低, 中, 高, 单声道,
              输入.DR有效数, 掩码, 原因, 输入.起音累计, 输入.最近起音QPC);
    }

    /// <summary>单缓冲 seqlock 发布：奇发布号 → 整帧 160B（头含终值偶发布号+校验）→ 偶发布号。
    /// 读者：读 +8 偶且两次一致、FNV([0..68)) 通过 → 帧一致（双读≤3 次）。</summary>
    static void 写帧(long 写QPC, long 槽序号, double 宽度, double dr, double 变化率, double doppler,
                     double 低, double 中, double 高, bool 单声道, int dr有效, int 有效掩码, int 原因,
                     long 起音累计, long 最近起音QPC)
    {
        if (_va == null) return;
        long 奇 = _发布号 + 1;
        _va.Write(8, 奇); Thread.MemoryBarrier();
        long 偶 = 奇 + 1;
        var f = new byte[块长];
        BitConverter.GetBytes(魔数).CopyTo(f, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(f, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(f, 6);
        BitConverter.GetBytes(偶).CopyTo(f, 8);
        BitConverter.GetBytes(写QPC).CopyTo(f, 16);
        BitConverter.GetBytes(槽序号).CopyTo(f, 24);
        BitConverter.GetBytes(起音累计).CopyTo(f, 32);
        BitConverter.GetBytes(最近起音QPC).CopyTo(f, 40);
        BitConverter.GetBytes(7).CopyTo(f, 48);
        BitConverter.GetBytes(4).CopyTo(f, 52);
        BitConverter.GetBytes(槽版本).CopyTo(f, 56);
        BitConverter.GetBytes(单声道 ? 1 : 0).CopyTo(f, 60);
        BitConverter.GetBytes(dr有效).CopyTo(f, 64);
        BitConverter.GetBytes((int)头FNV(f)).CopyTo(f, 68);   // 覆盖 [0..68)：含终值偶发布号
        BitConverter.GetBytes(有效掩码).CopyTo(f, 72);
        BitConverter.GetBytes(原因).CopyTo(f, 76);
        BitConverter.GetBytes((float)宽度).CopyTo(f, 128);
        BitConverter.GetBytes((float)dr).CopyTo(f, 132);
        BitConverter.GetBytes((float)变化率).CopyTo(f, 136);
        BitConverter.GetBytes((float)doppler).CopyTo(f, 140);
        BitConverter.GetBytes((float)低).CopyTo(f, 144);
        BitConverter.GetBytes((float)中).CopyTo(f, 148);
        BitConverter.GetBytes((float)高).CopyTo(f, 152);
        _va.WriteArray(0, f, 0, 块长);
        Thread.MemoryBarrier();
        _va.Write(8, 偶);
        _发布号 = 偶;
    }

    public static string 报()
    {
        if (_坏因 != null) return $"[Space2] 不可用（{_坏因}）→ 采集继续";
        return "[Space2] 就绪（160B@50Hz 0回读 声像宽度/D-R/Doppler/频带平衡 ｜ 单声道/无空间/静音/耳掉 NaN 可辨）";
    }
}
