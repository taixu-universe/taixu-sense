using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

/// <summary>
/// v42 Patch3 多凹段（新段，不改槽 ABI）：焦点 8 槽（1:1，≤256×256 BGRA8）+ 瓦片 20 槽（1:2 全屏覆盖）。
/// 段名 `Taixu.Sense.Patch3.&lt;路&gt;`；沿用 Patch2 的 seqlock/FNV 先例，但**槽级独立 seqlock**
/// （瓦片一拍写多槽，段级锁在 4 MiB/拍下不可达：段发布号只标模式/段头变化）。
///
/// 段头 128 B（§3.1；槽头长按老板新增②扩到 160 B，见下）：
///   +0 'PAT3'=0x33544150 / +4 u16 版本=3 / +6 u16 头长=128 / +8 i32 槽数=28 / +12 焦点=8 / +16 瓦片=20 /
///   +20 i32 槽头长=160 / +24 焦点槽像素B=262,144（BGRA8 256²×4；设计 §3.1 的 1,048,576 为 Patch2 float 口径）/ +28 瓦片槽像素B=262,144 / +32 屏宽 / +36 屏高 /
///   +40 i64 段发布号（奇=写段头中；只标模式/段头变化）/ +48 i64 写QPC / +56 i32 模式(1焦点 2瓦片) /
///   +60 i32 头校验（FNV1a 覆盖 0..127，发布号+校验先置 0）/ +64 本拍凹数 / +68 本拍凹总字节 /
///   +72 i32 显示器序号 / +76 本拍丢弃候选 / +80 i32 HDR模式 / +84..127 i32 保留×11。
///
/// 槽头 160 B（§3.2 + 老板新增②：目标ID/模式/速度/追踪质量；**写QPC=+112、头校验=+156**）：
///   +0 i64 槽发布号（奇=写中）/+8 帧槽号/+16 槽时刻/+24 帧时刻/
///   +32 i32 槽号/+36 凹级/+40 采样比/+44 刷新Hz/+48 像素格式(1=BGRA8)/+52 有效宽/+56 有效高/+60 行步长B/
///   +64 屏幕x/+68 屏幕y/+72 屏幕w/+76 屏幕h/+80 窗口ID/+84 窗口内x/+88 窗口内y/
///   +92 u16 交集千分比/+94 u16 原因码(1视点2注意力3变化图4窗口表5凹请求6控制7瓦片8视听联合9调试)/
///   +96 眼活/+100 旗标(bit0 clamp bit1 复用旧帧 bit2 HDR浮点 bit3 降过档 bit4 停更 bit5 1:1截断代理)/
///   +104 凹序号/+108 降级原因(0无 1刷新降档 2尺寸降档)/
///   +112 i64 写QPC µs/+120 目标ID(0=无)/+124 模式(0无 1静态 2平滑追踪 3丢失预测)/
///   +128 f32 速度x/+132 f32 速度y/+136 f32 追踪质量(0..1, NaN=未追踪)/+140..+152 保留/
///   +156 i32 头校验（FNV1a 覆盖 +0..+155，槽发布号+校验先置 0）。
/// 值域（A4/S5）：SDR 1:1 只做格式转换 `BGRA8 = round(clamp(Patch2浮点编码值,0,1)×255)`，通道序 BGRA（屏幕原生）；
/// 不做白参考归一/色调映射；HDR 代理由旗标 bit5 标记（编码后截断）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 段头3
{
    public uint 魔数;        // +0
    public ushort 版本;      // +4
    public ushort 头长;      // +6
    public int 槽数;         // +8
    public int 焦点槽;       // +12
    public int 瓦片槽;       // +16
    public int 槽头长;       // +20
    public int 焦点槽像素B;  // +24
    public int 瓦片槽像素B;  // +28
    public int 屏宽;         // +32
    public int 屏高;         // +36
    public long 发布号;      // +40
    public long 写QPC;       // +48
    public int 模式;         // +56 1=焦点 2=瓦片
    public int 头校验;       // +60
    public int 本拍凹数;     // +64
    public int 本拍凹总字节; // +68
    public int 显示器序号;   // +72
    public int 本拍丢弃候选; // +76
    public int HDR模式;      // +80
    public int 保留0, 保留1, 保留2, 保留3, 保留4, 保留5, 保留6, 保留7, 保留8, 保留9, 保留10; // +84..127
}

[StructLayout(LayoutKind.Sequential)]
public struct 槽头3
{
    public long 槽发布号;    // +0
    public long 帧槽号;      // +8
    public long 槽时刻;      // +16
    public long 帧时刻;      // +24
    public int 槽号;         // +32
    public int 凹级;         // +36 0=64² 1=256×48 2=≤256² 3=瓦片
    public int 采样比;       // +40 1=1:1 2=1:2
    public int 刷新Hz;       // +44
    public int 像素格式;     // +48 1=BGRA8
    public int 有效宽;       // +52
    public int 有效高;       // +56
    public int 行步长B;      // +60
    public int 屏幕x, 屏幕y, 屏幕w, 屏幕h;    // +64..+76
    public int 窗口ID;       // +80 0=桌面 -2147483648=无归属
    public int 窗口内x, 窗口内y;              // +84/+88
    public ushort 交集千分比; // +92
    public ushort 原因码;     // +94
    public int 眼活;         // +96
    public int 旗标;         // +100
    public int 凹序号;       // +104
    public int 降级原因;     // +108
    public long 写QPC;       // +112
    public int 目标ID;       // +120
    public int 模式;         // +124
    public float 速度x;      // +128
    public float 速度y;      // +132
    public float 追踪质量;   // +136
    public int 保留0, 保留1, 保留2, 保留3;   // +140..+152
    public int 头校验;       // +156
}

/// <summary>v42 Patch3 写端/读端（单写者=感官进程；读者 per-slot seqlock）。</summary>
public static class 图道3
{
    public static string 名 = "Taixu.Sense.Patch3.0";
    public const int 魔数 = 0x33544150;      // 'PAT3'
    public const int 版本 = 3;
    public const int 焦点槽数 = 8;
    public const int 瓦片槽数 = 20;
    public const int 槽数 = 焦点槽数 + 瓦片槽数;   // 28
    public const int 焦点边长 = 256;
    public const int 焦点像素B = 焦点边长 * 焦点边长 * 4;   // 262,144（BGRA8；设计 §3.1 的 1,048,576 是 Patch2 float 16B 口径，BGRA8 应按 4B/像素）
    public const int 瓦片宽 = 256, 瓦片高 = 200;            // 1:2 覆盖 1280×800 → 5×4 块
    public const int 瓦片像素B = 瓦片宽 * 瓦片高 * 4;       // 204,800（槽容量按 256² 预留=262,144）
    public const int 瓦片槽容量B = 256 * 256 * 4;           // 262,144（段布局固定）
    public const int 格式_BGRA8 = 1;
    public static readonly int 段头长 = Marshal.SizeOf<段头3>();
    public static readonly int 槽头长 = Marshal.SizeOf<槽头3>();
    static readonly int 焦点步长 = 槽头长 + 焦点像素B;       // 160 + 262,144 = 262,304（焦点与瓦片同容量，BGRA8 256²）
    static readonly int 瓦片步长 = 槽头长 + 瓦片槽容量B;     // 160 + 262,144 = 262,304
    public static readonly int 块长 = 段头长 + 焦点槽数 * 焦点步长 + 瓦片槽数 * 瓦片步长;   // 7,344,640

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static readonly byte[] _头字节 = new byte[128];
    static readonly byte[] _槽头字节 = new byte[160];

    static 图道3()
    {
        if (段头长 != 128) throw new InvalidOperationException($"Patch3 段头必须 128 B，实际 {段头长}（布局漂移）");
        if (槽头长 != 160) throw new InvalidOperationException($"Patch3 槽头必须 160 B，实际 {槽头长}（布局漂移）");
        if (块长 != 7_344_640) throw new InvalidOperationException($"Patch3 块长必须 7,344,640 B，实际 {块长}");
    }

    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    /// <summary>写端启动建段：旧布局不兼容 → 打印可读原因并弃用；上家崩溃（发布号奇）→ 复位。</summary>
    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new 段头3();
            _va.Read(0, out h);
            bool 旧 = h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 段头长 || h.槽头长 != 槽头长
                    || h.焦点槽像素B != 焦点像素B || h.瓦片槽像素B != 瓦片槽容量B || h.槽数 != 槽数;
            if (旧 && (h.魔数 != 0 || h.发布号 != 0))
            {
                _坏因 = $"旧段不兼容（魔数 0x{h.魔数:X8}/版本 {h.版本}/头 {h.头长}/槽头 {h.槽头长}/槽数 {h.槽数}）：先退旧进程或换 --路";
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            if ((h.发布号 & 1) != 0) { _va.Write(40, 0L); Thread.MemoryBarrier(); }
            if (旧) 写段头(模式: 1, 凹数: 0, 凹总字节: 0, 丢弃: 0, hdr: 0, 写qpc: 钟.微秒());
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
        }
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    /// <summary>写段头（发布号 +2 偶；FNV 覆盖 0..127，发布号与校验先置 0）。模式/本拍统计变化时调用。</summary>
    public static void 写段头(int 模式, int 凹数, int 凹总字节, int 丢弃, int hdr, long 写qpc)
    {
        if (_va == null) return;
        long p0 = _va.ReadInt64(40);
        if ((p0 & 1) != 0) p0++;
        long 奇 = p0 + 1;
        _va.Write(40, 奇); Thread.MemoryBarrier();
        var h = new 段头3
        {
            魔数 = 魔数, 版本 = 版本, 头长 = (ushort)段头长,
            槽数 = 槽数, 焦点槽 = 焦点槽数, 瓦片槽 = 瓦片槽数, 槽头长 = 槽头长,
            焦点槽像素B = 焦点像素B, 瓦片槽像素B = 瓦片槽容量B,
            屏宽 = 屏宽宿主, 屏高 = 屏高宿主,
            发布号 = 奇, 写QPC = 写qpc, 模式 = 模式, 头校验 = 0,
            本拍凹数 = 凹数, 本拍凹总字节 = 凹总字节, 显示器序号 = 0, 本拍丢弃候选 = 丢弃,
            HDR模式 = hdr,
        };
        h.头校验 = unchecked((int)段头FNV(in h));
        _va.Write(0, ref h);
        Thread.MemoryBarrier();
        _va.Write(40, 奇 + 1);
        Thread.MemoryBarrier();
    }

    public static int 屏宽宿主 = 2560, 屏高宿主 = 1600;

    static uint 段头FNV(in 段头3 h)
    {
        MemoryMarshal.Write(_头字节.AsSpan(), in h);
        for (int i = 40; i < 48; i++) _头字节[i] = 0;
        for (int i = 60; i < 64; i++) _头字节[i] = 0;
        uint f = 2166136261;
        for (int i = 0; i < 128; i++) { f ^= _头字节[i]; f *= 16777619; }
        return f;
    }

    static uint 槽头FNV(in 槽头3 h)
    {
        MemoryMarshal.Write(_槽头字节.AsSpan(), in h);
        for (int i = 0; i < 8; i++) _槽头字节[i] = 0;       // 发布号
        for (int i = 156; i < 160; i++) _槽头字节[i] = 0;   // 头校验自身
        uint f = 2166136261;
        for (int i = 0; i < 160; i++) { f ^= _槽头字节[i]; f *= 16777619; }
        return f;
    }

    static long 槽偏移(int 槽号)
    {
        if (槽号 < 焦点槽数) return 段头长 + (long)槽号 * 焦点步长;
        return 段头长 + (long)焦点槽数 * 焦点步长 + (long)(槽号 - 焦点槽数) * 瓦片步长;
    }

    /// <summary>写焦点/瓦片槽：per-slot seqlock。像素 BGRA8 行主序（行步长=有效宽×4）；焦点槽像素 ≤256²；
    /// 瓦片槽像素 ≤瓦片像素B（只写有效高，禁止写满槽容量）。返回新发布号（偶）。</summary>
    public static long 写槽(int 槽号, in 槽头3 头, byte[] 像素)
    {
        if (_va == null || 槽号 < 0 || 槽号 >= 槽数) return 0;
        long 基 = 槽偏移(槽号);
        long p0 = _va.ReadInt64(基);
        if ((p0 & 1) != 0) p0++;
        long 奇 = p0 + 1;
        _va.Write(基, 奇); Thread.MemoryBarrier();
        var h = 头;
        h.槽发布号 = 奇; h.头校验 = 0;
        int 容 = 槽号 < 焦点槽数 ? 焦点像素B : 瓦片槽容量B;
        int n = Math.Min(像素.Length, 容);
        h.有效宽 = Math.Max(0, h.有效宽);
        h.有效高 = Math.Max(0, h.有效高);
        h.行步长B = h.有效宽 * 4;
        h.头校验 = unchecked((int)槽头FNV(in h));
        _va.Write(基, ref h);
        _va.WriteArray(基 + 槽头长, 像素, 0, n);
        Thread.MemoryBarrier();
        _va.Write(基, 奇 + 1);
        Thread.MemoryBarrier();
        return 奇 + 1;
    }

    /// <summary>读槽（per-slot seqlock + 头 FNV）。出=null 只读头。</summary>
    public static bool 读槽(int 槽号, out 槽头3 h, byte[]? 出 = null)
    {
        h = default;
        if (_va == null || 槽号 < 0 || 槽号 >= 槽数) return false;
        long 基 = 槽偏移(槽号);
        int 容 = 槽号 < 焦点槽数 ? 焦点像素B : 瓦片槽容量B;
        int n = 出 == null ? 0 : Math.Min(出.Length, 容);
        for (int 试 = 0; 试 < 3; 试++)
        {
            long r1 = _va.ReadInt64(基);
            if ((r1 & 1) != 0) { Thread.SpinWait(20); continue; }
            Thread.MemoryBarrier();
            _va.Read(基, out 槽头3 t);
            if (n > 0) _va.ReadArray(基 + 槽头长, 出!, 0, n);
            Thread.MemoryBarrier();
            long r2 = _va.ReadInt64(基);
            if (r1 != r2 || (r2 & 1) != 0) continue;
            if ((uint)t.头校验 != 槽头FNV(in t)) continue;
            h = t;
            return true;
        }
        return false;
    }

    /// <summary>段头只读快照（模式/统计；段发布号奇=写中 → 重试）。</summary>
    public static bool 读段头(out 段头3 h)
    {
        h = default;
        if (_va == null) return false;
        for (int 试 = 0; 试 < 3; 试++)
        {
            long r1 = _va.ReadInt64(40);
            if ((r1 & 1) != 0) { Thread.SpinWait(20); continue; }
            _va.Read(0, out 段头3 t);
            long r2 = _va.ReadInt64(40);
            if (r1 != r2 || (r2 & 1) != 0) continue;
            if ((uint)t.头校验 != 段头FNV(in t)) continue;
            h = t;
            return true;
        }
        return false;
    }

    public static string 报() => _坏因 != null
        ? $"Patch3：打开失败（{_坏因}）"
        : $"Patch3：就绪（{名} v3 段头 {段头长} B/槽头 {槽头长} B，焦点 {焦点槽数}×1:1 BGRA8 + 瓦片 {瓦片槽数}×1:2，{块长} B，per-slot seqlock+FNV）";
}
