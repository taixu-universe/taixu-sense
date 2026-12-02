using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

/// <summary>
/// v42 P6 变化图段 `Taixu.Sense.Chg2.&lt;路&gt;`（20,672 B = 128 B 头 + 10,240（块均值 f32）+ 10,240（块内 max f32）+ 64（top8））。
/// 两层：
///   · **ChgRaw** = mean|I_t − I_{t−1}|（物理量，编码域码值差，与 动100 同域）；
///   · **Chg2** = |I_t − Î_t|：Î_t = 上一帧低图用**内存块流场 流vx/流vy 双线性 warp**（低图像素位移 = −v/(8×50)；
///     与 算光流 同口径），把"运动解释不了的变化"圈出来（弹窗/文字/闪烁/变色）。
///   掩膜：流无效块 / 高梯度块（|∇|>门）不参 warp，改记 ChgRaw（锐边/遮挡的 bilinear 残差不可消除）。
/// 单位：payload 存**编码域码值差**（不归一化；归一化/log 只进打分）。阈值：底噪 σ 按本帧块残差的
/// 鲁棒估计 σ = 1.4826·MAD；top-8 自适应（>max(3σ,2码) 且 ≤8）。50 Hz，只在新帧整段重写；
/// 无新帧发布号停（S1 不伪造）。分工：发现=Chg2（40px 定位、无方向）→ 方向=光流 → 选择=注意力/AV 触发 → 认清=凹 1:1。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 变化头
{
    public uint 魔数;        // +0
    public ushort 版本;      // +4
    public ushort 头长;      // +6
    public int 块X;          // +8  64
    public int 块Y;          // +12 40
    public int 槽版本;       // +16
    public int 块字节;       // +20 4
    public int topK;         // +24 8
    public float ChgRaw均值; // +28
    public float ChgRaw最大; // +32
    public int 槽序号;       // +36
    public long 发布号;      // +40
    public long 写QPC;       // +48
    public long 帧时刻;      // +56
    public float 帧间隔ms;   // +64
    public int 眼活;         // +68
    public float Chg2均值;   // +72
    public float Chg2最大;   // +76
    public int 有效块数;     // +80
    public float 底噪σ;      // +84
    public float 归一码;     // +88
    public int 头校验;       // +92
    public int 保留0, 保留1, 保留2, 保留3, 保留4, 保留5, 保留6, 保留7;   // +96..+127
}

/// <summary>Chg2 写端/读端（单写者=感官；seqlock 奇偶 + 头 FNV；读者重试）。</summary>
public static class 变化道
{
    public static string 名 = "Taixu.Sense.Chg2.0";
    public const int 魔数 = 0x32474743;      // 'CHG2'
    public const int 版本 = 1;
    public const int 块X = 64, 块Y = 40, 块总 = 块X * 块Y;   // 2,560 块（每块 5×5 低像素 = 40×40 屏 px）
    public const int 块字节 = 4;
    public const int topK = 8;
    public static readonly int 头长 = Marshal.SizeOf<变化头>();
    public const int 块区B = 块总 * 4;                     // 10,240
    public const int 块max区B = 块总 * 4;                  // 10,240
    public const int top8B = topK * 8;                      // 64（每项 i32 块号 + f32 值）
    public static readonly int 块长 = 头长 + 块区B + 块max区B + top8B;   // 20,672

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static readonly byte[] _头字节 = new byte[128];
    static readonly byte[] _负载 = new byte[块区B + 块max区B + top8B];
    static long _发布号;
    // v42 P7：最新一帧 top-k（供 AV 事件路径直接取位置，绕过 100ms 拍）
    public static readonly int[] 最近top块 = new int[topK];
    public static readonly float[] 最近top值 = new float[topK];
    public static long 最近变化QPC;
    public static float 最近σ = 1f;

    static 变化道()
    {
        if (头长 != 128) throw new InvalidOperationException($"Chg2 头长必须 128 B，实际 {头长}");
        if (块长 != 20_672) throw new InvalidOperationException($"Chg2 块长必须 20,672 B，实际 {块长}");
    }

    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new 变化头();
            _va.Read(0, out h);
            bool 旧 = h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 头长 || h.块X != 块X || h.块Y != 块Y;
            if (旧 && (h.魔数 != 0 || h.发布号 != 0))
            {
                _坏因 = $"旧段不兼容（魔数 0x{h.魔数:X8}/版本 {h.版本}/头 {h.头长}/块 {h.块X}×{h.块Y}）：先退旧进程或换 --路";
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
            }
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
        }
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    static uint 头FNV(in 变化头 h)
    {
        MemoryMarshal.Write(_头字节.AsSpan(), in h);
        for (int i = 40; i < 48; i++) _头字节[i] = 0;   // 发布号
        for (int i = 92; i < 96; i++) _头字节[i] = 0;   // 头校验
        uint f = 2166136261;
        for (int i = 0; i < 128; i++) { f ^= _头字节[i]; f *= 16777619; }
        return f;
    }

    /// <summary>新帧写一整拍：均值[2560]+块内max[2560]+top8；发布号 +1(奇)→写头/负载→+1(偶)。</summary>
    public static void 写(long 槽号, long 帧时刻, float 帧间隔ms, float[] 均值, float[] 块max, float[] chgRaw均, float 底噪σ)
    {
        if (_va == null || 均值 == null || 块max == null) return;
        float raw均 = 0, rawMax = 0, chg均 = 0, chgMax = 0;
        for (int i = 0; i < 块总; i++)
        {
            float m = 均值[i], x = 块max[i];
            if (!float.IsFinite(m)) m = 0;
            if (!float.IsFinite(x)) x = 0;
            if (i < chgRaw均.Length) { raw均 += chgRaw均[i]; if (chgRaw均[i] > rawMax) rawMax = chgRaw均[i]; }
            chg均 += m; if (x > chgMax) chgMax = x;
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(_负载.AsSpan(i * 4), m);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(_负载.AsSpan(块区B + i * 4), x);
        }
        // top-8 自适应：块内 max > max(3σ,2码) 的前 8
        var 候选 = new int[块总];
        int n = 0;
        float 门 = Math.Max(3f * 底噪σ, 2f);
        for (int i = 0; i < 块总; i++)
            if (块max[i] > 门) { 候选[n++] = i; }
        Array.Sort(候选, (a, b) => 块max[b].CompareTo(块max[a]));
        int k = Math.Min(topK, n);
        long 写QPC = 钟.微秒();
        for (int j = 0; j < topK; j++)
        {
            int idx = j < k ? 候选[j] : -1;
            最近top块[j] = idx;
            最近top值[j] = idx >= 0 ? 块max[idx] : 0f;
        }
        最近变化QPC = 写QPC; 最近σ = 底噪σ;
        for (int j = 0; j < topK; j++)
        {
            int idx = j < k ? 候选[j] : -1;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(_负载.AsSpan(块区B + 块max区B + j * 8), idx);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(_负载.AsSpan(块区B + 块max区B + j * 8 + 4), idx >= 0 ? 块max[idx] : 0f);
        }
        _发布号++;
        _va.Write(40, _发布号); Thread.MemoryBarrier();
        var h = new 变化头
        {
            魔数 = 魔数, 版本 = 版本, 头长 = (ushort)头长,
            块X = 块X, 块Y = 块Y, 槽版本 = 共享.版本, 块字节 = 块字节, topK = topK,
            ChgRaw均值 = raw均 / 块总, ChgRaw最大 = rawMax,
            槽序号 = (int)槽号, 发布号 = _发布号, 写QPC = 写QPC, 帧时刻 = 帧时刻,
            帧间隔ms = 帧间隔ms, 眼活 = 1,
            Chg2均值 = chg均 / 块总, Chg2最大 = chgMax, 有效块数 = 块总,
            底噪σ = 底噪σ, 归一码 = 0, 头校验 = 0,
        };
        h.头校验 = unchecked((int)头FNV(in h));
        _va.Write(0, ref h);
        _va.WriteArray(头长, _负载, 0, _负载.Length);
        Thread.MemoryBarrier();
        _发布号++;
        _va.Write(40, _发布号); Thread.MemoryBarrier();
    }

    public static string 报()
    {
        if (_坏因 != null) return $"变化图：不可用（{_坏因}）";
        return $"变化段：{名} {块长} B（{块X}×{块Y}，均值+块内max+top{topK}，50 Hz，块流场双线性warp残差+掩膜，编码域码值）";
    }
}
