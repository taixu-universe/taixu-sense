using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

/// <summary>
/// 1:1 补丁通道 v2（v37）：视点处 256×256 原生像素，覆盖式单槽。
/// 不是队列、不是历史——上层按发布号取"最近一张"。
///
/// v2 相对 v1（IMG1/1/56 B 头）的变化（同名换义必须升版本）：
///   · 段名换 Taixu.Sense.Patch2.&lt;路号&gt;：旧 v1 读者看到的是"段不存在"而不是读到半套布局。
///   · 魔数 'PAT2'=0x32544150、版本 2、头 128 B、块长 1,048,704 B。
///   · 像素格式仍 float RGBA（编码域 0–1）；格式码 = 2（1 在 v1 是 BGRA8，同名换义已作废）。
///   · 防撕裂 = 奇偶 seqlock（发布号奇=写中/偶=可读）+ 头 FNV-1a 校验 + 读者重试 ≤3。
///
/// 写序（写端）：发布号 +1（奇）→ 屏障 → 写头（含校验）+ 写像素 → 屏障 → 发布号 +2（偶）→ 屏障。
/// 读序（读端）：读发布号 → 奇则重试；读头+像素；再读发布号，两次相等且偶、头校验过 → 收。
/// .NET MemoryMappedViewAccessor 没有跨线程次序保证，所以发布号前后必须 Thread.MemoryBarrier()。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 图头2
{
    // 声明顺序即偏移；Marshal.SizeOf 必须 =128（构造时断言，不符就报错）
    public int 魔数;        // 0   'PAT2' 0x32544150
    public int 版本;        // 4   2
    public int 宽, 高;      // 8/12   256/256
    public int 行步长B;     // 16  4096（256 像素 × 16 B）
    public int 格式;        // 20  2 = float RGBA（编码域 0–1）
    public int 像素B;       // 24  1,048,576
    public int 头长;        // 28  128
    public long 发布号;     // 32  奇=写中 / 偶=可读
    public long 帧槽号;     // 40  采集时 主.序号
    public long 槽时刻;     // 48  该槽 T（µs，逐位相等）
    public long 帧时刻;     // 56  最近真新帧 QPC µs（0=无）
    public long 写入时刻;   // 64  诊断：写这张补丁的 QPC µs
    public int 中心x;       // 72  视点（未 clamp）
    public int 中心y;       // 76
    public int 左上x;       // 80  = clamp(中心−128, 0, 屏宽−256)
    public int 左上y;       // 84
    public int 屏宽, 屏高;  // 88/92   2560/1600
    public int 眼活;        // 96  1
    public int 写入原因;    // 100 1=周期 2=跳视当帧 3=静止强制 5=满速测试
    public int 旗标;        // 104 bit0=clamp过 bit1=复用旧帧
    public int 头校验;      // 108 FNV1a(前 128 B，发布号/本字段先置 0)
    public long 保留0;      // 112
    public long 保留1;      // 120
}

/// <summary>写端每张补丁的输入（12 字段小结构，不进 MMF）。</summary>
[StructLayout(LayoutKind.Sequential)]
public struct 图发布
{
    public long 帧槽号, 槽时刻, 帧时刻;
    public int 中心x, 中心y, 左上x, 左上y;
    public int 屏宽, 屏高, 眼活, 原因, 旗标;
}

public static class 图道
{
    /// <summary>段名带路号（--路=N 同时改四段名；路 0 = 默认名）。</summary>
    public static string 名 = "Taixu.Sense.Patch2.0";
    /// <summary>v44 M1 B2：false = `--patch2=关`（不建段/不写/不读；Cap 不登记）。默认 true=兼容。</summary>
    public static bool 启用 = true;
    public const int 魔数 = 0x32544150;   // 'PAT2'
    public const int 版本 = 2;
    public const int 边长 = 256;
    public const int 格式_floatRGBA = 2;

    public static readonly int 头长 = Marshal.SizeOf<图头2>();
    public const int 像素B = 边长 * 边长 * 4 * 4;      // 1,048,576
    public static readonly int 块长 = 头长 + 像素B;      // 128 + 1,048,576 = 1,048,704
    /// <summary>v43 Cap：写端是否就绪（Cap 只读查询，不改变行为）。</summary>
    public static bool 可写 => _va != null;

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static readonly byte[] _头字节 = new byte[Marshal.SizeOf<图头2>()];

    static 图道()
    {
        if (头长 != 128)
            throw new InvalidOperationException($"图道 v2 头长必须 128 B，实际 {头长} B（布局漂移）");
    }

    /// <summary>写端启动建段。旧段不兼容 → 打印可读原因并弃用（不静默）；拿到奇发布号 = 上家崩溃 → 复位。</summary>
    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new 图头2();
            _va.Read(0, out h);
            long 发布 = _va.ReadInt64(32);
            bool 旧段 = h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 头长 || h.像素B != 像素B;
            if (旧段 && (h.魔数 != 0 || 发布 != 0))
            {
                _坏因 = $"旧段不兼容（魔数 0x{h.魔数:X8}/版本 {h.版本}/头 {h.头长}/像素 {h.像素B}）：先退旧进程或换 --路";
                _va.Dispose();
                _mmf.Dispose();
                _va = null; _mmf = null;
                return;
            }
            if ((发布 & 1) != 0)
            {
                // 上家写到一半崩了：发布号是奇数则无人可读，复位为 0（不沿用半张）
                _va.Write(32, 0L);
                Thread.MemoryBarrier();
            }
            if (旧段)
            {
                var 空 = 新头(new 图发布 { 眼活 = 0 }, 0);
                _va.Write(0, ref 空);
            }
        }
        catch (Exception e)
        {
            _坏因 = e.Message;
            _va = null; _mmf = null;
        }
    }

    static 图头2 新头(in 图发布 p, long 发布号)
    {
        var h = new 图头2
        {
            魔数 = 魔数, 版本 = 版本, 宽 = 边长, 高 = 边长,
            行步长B = 边长 * 16, 格式 = 格式_floatRGBA, 像素B = 像素B, 头长 = 头长,
            发布号 = 发布号, 帧槽号 = p.帧槽号, 槽时刻 = p.槽时刻, 帧时刻 = p.帧时刻,
            写入时刻 = 钟.微秒(),
            中心x = p.中心x, 中心y = p.中心y, 左上x = p.左上x, 左上y = p.左上y,
            屏宽 = p.屏宽, 屏高 = p.屏高, 眼活 = p.眼活,
            写入原因 = p.原因, 旗标 = p.旗标, 头校验 = 0,
        };
        h.头校验 = unchecked((int)头FNV(in h));
        return h;
    }

    /// <summary>头 FNV-1a：发布号（+32..39）与 头校验（+108..111）先置 0 再算。</summary>
    static uint 头FNV(in 图头2 h)
    {
        MemoryMarshal.Write(_头字节.AsSpan(), in h);
        for (int i = 32; i < 40; i++) _头字节[i] = 0;
        for (int i = 108; i < 112; i++) _头字节[i] = 0;
        uint f = 2166136261;
        for (int i = 0; i < _头字节.Length; i++) { f ^= _头字节[i]; f *= 16777619; }
        return f;
    }

    /// <summary>感知侧：seqlock 写一张补丁。返回新发布号（偶）。</summary>
    public static long 写(in 图发布 p, float[] rgba)
    {
        if (_va == null) return 0;
        long p0 = _va.ReadInt64(32);
        if ((p0 & 1) != 0) p0++;                 // 防御：上次写到一半崩溃后不再叠奇
        long 奇 = p0 + 1;
        _va.Write(32, 奇);
        Thread.MemoryBarrier();
        var h = 新头(in p, 奇);
        _va.Write(0, ref h);
        int n = Math.Min(rgba.Length, 边长 * 边长 * 4);
        _va.WriteArray(头长, rgba, 0, n);
        Thread.MemoryBarrier();
        _va.Write(32, 奇 + 1);
        Thread.MemoryBarrier();
        return 奇 + 1;
    }

    /// <summary>读端启动：只打开已存在的段（不创建、不初始化）。false = 写端没跑/段不存在。</summary>
    public static bool 建只读()
    {
        if (_va != null) return true;
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(名, MemoryMappedFileRights.Read);
            _va = _mmf.CreateViewAccessor(0, 块长, MemoryMappedFileAccess.Read);
            return true;
        }
        catch
        {
            _va = null; _mmf = null;
            return false;
        }
    }

    /// <summary>读端关闭（H4：写端退出后可重开）。</summary>
    public static void 关()
    {
        _va?.Dispose(); _mmf?.Dispose();
        _va = null; _mmf = null;
    }

    /// <summary>上层：seqlock 读一版（头 + 可选像素）。成功 = 两次发布号相等且偶、头校验过。</summary>
    public static bool 读(out 图头2 h, float[]? 出 = null)
    {
        h = default;
        if (_va == null) return false;
        int 要像素 = 出 == null ? 0 : Math.Min(出.Length, 边长 * 边长 * 4);
        for (int 试 = 0; 试 < 3; 试++)
        {
            long r1 = _va.ReadInt64(32);
            if ((r1 & 1) != 0) continue;          // 写中
            Thread.MemoryBarrier();
            _va.Read(0, out 图头2 t);
            if (要像素 > 0) _va.ReadArray(头长, 出!, 0, 要像素);
            Thread.MemoryBarrier();
            long r2 = _va.ReadInt64(32);
            if (r1 != r2 || (r2 & 1) != 0) continue;
            if (t.魔数 != 魔数 || t.版本 != 版本) continue;
            if (t.发布号 != r2) continue;
            if ((uint)t.头校验 != 头FNV(in t)) continue;
            h = t;
            return true;
        }
        return false;
    }

    /// <summary>上层：只读像素（与一次 seqlock 读一致；长度 256*256*4）。</summary>
    public static bool 读像素(float[] 出)
    {
        if (出 == null || 出.Length < 边长 * 边长 * 4) return false;
        return 读(out _, 出);
    }

    /// <summary>读端 ABI 门：段头是否自洽（不符给可读原因）。</summary>
    public static bool 验头(in 图头2 h, out string 因)
    {
        因 = "";
        if (h.魔数 != 魔数) { 因 = $"魔数 0x{h.魔数:X8} != PAT2"; return false; }
        if (h.版本 != 版本) { 因 = $"版本 {h.版本} != {版本}"; return false; }
        if (h.头长 != 头长) { 因 = $"头长 {h.头长} != {头长}"; return false; }
        if (h.像素B != 像素B) { 因 = $"像素B {h.像素B} != {像素B}"; return false; }
        if (h.格式 != 格式_floatRGBA) { 因 = $"格式 {h.格式} != {格式_floatRGBA}"; return false; }
        return true;
    }

    public static string 报() => _坏因 != null
        ? $"图道：打开失败（{_坏因}）"
        : $"图道：就绪（{名} v2 128 B 头 / {块长} B，256×256 float RGBA，seqlock+FNV）";
}
