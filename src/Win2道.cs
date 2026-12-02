using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

/// <summary>
/// v42 P5 窗口归属侧段 `Taixu.Sense.Win2.&lt;路&gt;`（2,176 B = 128 B 头 + 32×64 B 条目）。
/// 只给"结构"：匿名 ID/物理像素矩形/焦点/最小化/Z序/凹数；**不给标题/进程名/类名/任何语义**（器官只给眼睛，不给判断）。
/// 头（§5）：+0 'WIN2'=0x324E4957 / +4 u16 版本1 / +6 u16 头长128 / +8 i32 实际窗数≤32 / +12 i32 窗口总数 /
///   +16 i32 丢弃数(总数−32) / +20 i32 显示器序号(单屏=0) / +24 i32 屏宽 / +28 i32 屏高 /
///   +32 i64 发布号 / +40 i64 写QPC / +48 i32 头校验(FNV 覆盖 0..127，发布号+校验先置0) / +52..127 保留。
/// 条目 64 B：+0 ID / +4..+16 左上下右（物理像素）/ +20 焦点 / +24 最小化 / +28 Z序(0=最前) /
///   +32 凹数（P5 暂写 0，P3 分配器可回填）/ +36 保留0 / +40..+63 保留。
/// 截断：按 Z 序取前 32，丢弃数写头；ID 表覆盖全部枚举窗（Patch3 窗口ID 不悬空）。
/// 写端=感官（单写者）；seqlock 奇偶发布 + 头 FNV；读者自检。写时快照同时供 Patch3 窗口归属，
/// 保证 Patch3 的 窗口ID/窗口内坐标/交集 与 Win2 同一拍一致（交叉一致性）。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 窗口2条目
{
    public int Id;        // +0
    public int 左, 上, 右, 下;   // +4..+16
    public int 焦点;      // +20
    public int 最小化;    // +24
    public int Z序;       // +28
    public int 凹数;      // +32
    public int 保留0;     // +36
    public int 保留1, 保留2, 保留3, 保留4, 保留5, 保留6;   // +40..+63
}

[StructLayout(LayoutKind.Sequential)]
public struct 窗2头
{
    public uint 魔数;        // +0
    public ushort 版本;      // +4
    public ushort 头长;      // +6
    public int 实际窗数;     // +8
    public int 窗口总数;     // +12
    public int 丢弃数;       // +16
    public int 显示器序号;   // +20
    public int 屏宽;         // +24
    public int 屏高;         // +28
    public long 发布号;      // +32
    public long 写QPC;       // +40
    public int 头校验;       // +48
    public int 保留0, 保留1, 保留2, 保留3, 保留4, 保留5, 保留6, 保留7, 保留8, 保留9, 保留10, 保留11, 保留12,
               保留13, 保留14, 保留15, 保留16, 保留17, 保留18;   // +52..+127
}

/// <summary>v42 P5 Win2 段写端 + 归属查询（Patch3 交叉一致性用同一写时快照）。</summary>
public static class Win2道
{
    public static string 名 = "Taixu.Sense.Win2.0";
    public const int 魔数 = 0x324E4957;      // 'WIN2'
    public const int 版本 = 1;
    public const int 条目上限 = 32;
    public static readonly int 头长 = Marshal.SizeOf<窗2头>();
    public static readonly int 条目长 = Marshal.SizeOf<窗口2条目>();
    public static readonly int 块长 = 头长 + 条目上限 * 条目长;   // 128 + 2048 = 2,176

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static readonly byte[] _头字节 = new byte[128];
    static readonly 窗口2条目[] 快照 = new 窗口2条目[条目上限];
    public static int 快照数;
    public static int 窗口总数, 丢弃数;
    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    static Win2道()
    {
        if (头长 != 128) throw new InvalidOperationException($"Win2 头长必须 128 B，实际 {头长}");
        if (条目长 != 64) throw new InvalidOperationException($"Win2 条目必须 64 B，实际 {条目长}");
        if (块长 != 2176) throw new InvalidOperationException($"Win2 块长必须 2,176 B，实际 {块长}");
    }

    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new 窗2头();
            _va.Read(0, out h);
            bool 旧 = h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 头长;
            if (旧 && (h.魔数 != 0 || h.发布号 != 0))
            {
                _坏因 = $"旧段不兼容（魔数 0x{h.魔数:X8}/版本 {h.版本}/头 {h.头长}）：先退旧进程或换 --路";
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

    static uint 头FNV(in 窗2头 h)
    {
        var b = new byte[128];
        MemoryMarshal.Write(b.AsSpan(), in h);
        for (int i = 32; i < 40; i++) b[i] = 0;    // 发布号
        for (int i = 48; i < 52; i++) b[i] = 0;    // 头校验自身
        uint f = 2166136261;
        for (int i = 0; i < 128; i++) { f ^= b[i]; f *= 16777619; }
        return f;
    }

    /// <summary>写一拍快照（seqlock）。窗口列表按 Z 序（EnumWindows 返回即前→后），取前 32；丢弃数入头。
    /// 同时更新 归属查询 用的写时快照（Patch3 交叉一致性）。</summary>
    public static void 写快照(System.Collections.Generic.List<窗口项> 表, int 屏宽, int 屏高, int HDR模式)
    {
        if (_va == null || 表 == null) return;
        int 总 = 表.Count;
        int 实 = Math.Min(条目上限, 总);
        窗口总数 = 总; 丢弃数 = 总 - 实; 快照数 = 实;
        var h = new 窗2头
        {
            魔数 = 魔数, 版本 = 版本, 头长 = (ushort)头长,
            实际窗数 = 实, 窗口总数 = 总, 丢弃数 = 丢弃数,
            显示器序号 = 0, 屏宽 = 屏宽, 屏高 = 屏高,
            发布号 = 0, 写QPC = 钟.微秒(), 头校验 = 0,
        };
        int z = 0;
        for (int i = 0; i < 实; i++)
        {
            var w = 表[i];
            var e = new 窗口2条目
            {
                Id = w.Id, 左 = w.左, 上 = w.上, 右 = w.右, 下 = w.下,
                焦点 = w.焦点 ? 1 : 0, 最小化 = w.最小化 ? 1 : 0, Z序 = z++, 凹数 = 0,
            };
            快照[i] = e;
        }
        long p0 = _va.ReadInt64(32);
        if ((p0 & 1) != 0) p0++;
        long 奇 = p0 + 1;
        _va.Write(32, 奇); Thread.MemoryBarrier();
        h.发布号 = 奇;
        h.头校验 = unchecked((int)头FNV(in h));
        _va.Write(0, ref h);
        for (int i = 0; i < 实; i++) _va.Write(头长 + i * 条目长, ref 快照[i]);
        Thread.MemoryBarrier();
        _va.Write(32, 奇 + 1);
        Thread.MemoryBarrier();
    }

    /// <summary>Patch3 窗口归属（用**写时快照**保证与 Win2 同拍一致）：
    /// 优先 Z 最前且含矩形中心的窗口；否则取交集面积最大的窗口。返回 id=0 表示桌面（无归属）；
    /// 窗内坐标 = 凹左上 − 窗口左上（可负）；交集千分比 = 交面积×1000 / 凹面积。</summary>
    public static int 归属(int x, int y, int w, int h, out int 窗内x, out int 窗内y, out int 交集千分比)
    {
        窗内x = 0; 窗内y = 0; 交集千分比 = 0;
        if (快照数 <= 0 || w <= 0 || h <= 0) return 0;
        int cx = x + w / 2, cy = y + h / 2;
        for (int i = 0; i < 快照数; i++)
        {
            var e = 快照[i];
            if (e.最小化 != 0) continue;
            if (cx >= e.左 && cx < e.右 && cy >= e.上 && cy < e.下)
            {
                窗内x = x - e.左; 窗内y = y - e.上;
                 long ix = Math.Max(0, Math.Min(x + w, e.右) - Math.Max(x, e.左));
                long iy = Math.Max(0, Math.Min(y + h, e.下) - Math.Max(y, e.上));
                long 交 = ix * iy;
                交集千分比 = (int)Math.Clamp(交 * 1000 / ((long)w * h), 0, 1000);
                return e.Id;
            }
        }
        // 中心不在任何窗口：取交集面积最大的窗口（部分覆盖也算归属）
        int 最佳 = -1; long 最佳交 = 0;
        for (int i = 0; i < 快照数; i++)
        {
            var e = 快照[i];
            if (e.最小化 != 0) continue;
            long ix = Math.Max(0, Math.Min(x + w, e.右) - Math.Max(x, e.左));
            long iy = Math.Max(0, Math.Min(y + h, e.下) - Math.Max(y, e.上));
            long 交 = ix * iy;
            if (交 > 最佳交) { 最佳交 = 交; 最佳 = i; }
        }
        if (最佳 >= 0 && 最佳交 > 0)
        {
            var e = 快照[最佳];
            窗内x = x - e.左; 窗内y = y - e.上;
            交集千分比 = (int)Math.Clamp(最佳交 * 1000 / ((long)w * h), 0, 1000);
            return e.Id;
        }
        return 0;
    }

    public static string 报()
    {
        if (_坏因 != null) return $"Win2：不可用（{_坏因}）";
        if (_va == null) return "Win2：未建（--凹=关 或启动失败）";
        return $"Win2：就绪（{名} {块长} B = 128 头 + {条目上限}×64；窗口总数={窗口总数} 实际={快照数} 截断丢弃={丢弃数} ｜ 显示器序号=0 屏 {图道3.屏宽宿主}×{图道3.屏高宿主}（物理像素，DPI 已感知））";
    }
}
