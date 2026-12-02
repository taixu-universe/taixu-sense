using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

/// <summary>
/// v42 凹请求侧段 `Taixu.Sense.Fov.&lt;路&gt;`（512 B = 128 B 头 + 12×32 B 请求）。
/// 写端=上层（只请求凹，不改视点；单点 `看` 仍走旧请求道 64 B）。感知每槽读整段快照（512 B 极廉价），
/// 变化即应用（P3 分配器映射为最高分候选 R=2.0；P2 只读取/记录，不分配）。
/// 头：+0 'FOVR'=0x52564F46 / +4 u16 版本=1 / +6 u16 头长=128 / +8 i32 请求槽=12 / +12 请求数 /
///   +16 i32 写端序号 / +20 i32 已应用序号（感知写回）/ +24 i32 丢弃计数（感知写回）/ +28 i32 状态 /
///   +32 i64 发布号 / +40 i64 写QPC / +48 i32 头校验（FNV 覆盖 0..127，发布号+校验先置 0）/ +52..127 保留。
/// 每项：+0 i64 请求号 / +8 i32 x / +12 i32 y / +16 i32 w / +20 i32 h / +24 i32 模式(0一次性 1持续) /
///   +28 i32 有效期ms。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct Fov项
{
    public long 请求号;     // +0
    public int x, y, w, h;  // +8..+20
    public int 模式;        // +24 0=一次性 1=持续
    public int 有效期ms;    // +28
}

[StructLayout(LayoutKind.Sequential)]
public struct Fov头
{
    public uint 魔数;        // +0
    public ushort 版本;      // +4
    public ushort 头长;      // +6
    public int 请求槽数;     // +8
    public int 请求数;       // +12
    public int 写端序号;     // +16
    public int 已应用序号;   // +20（感知写回）
    public int 丢弃计数;     // +24（感知写回）
    public int 状态;         // +28（(解析码<<8)|生效码）
    public long 发布号;      // +32
    public long 写QPC;       // +40
    public int 头校验;       // +48
    public int 保留0, 保留1, 保留2, 保留3, 保留4, 保留5, 保留6, 保留7, 保留8, 保留9, 保留10, 保留11, 保留12,
               保留13, 保留14, 保留15, 保留16, 保留17, 保留18;   // +52..+127（19×4=76）
}

/// <summary>v42 Fov 段：感知读快照 + 回执（已应用序号/丢弃/状态）。段由感知 CreateOrOpen（空段头），
/// 上层写请求（CreateOrOpen 同容量）。</summary>
public static class Fov道
{
    public static string 名 = "Taixu.Sense.Fov.0";
    public const int 魔数 = 0x52564F46;      // 'FOVR'
    public const int 版本 = 1;
    public const int 请求槽数 = 12;
    public static readonly int 头长 = Marshal.SizeOf<Fov头>();
    public static readonly int 项长 = Marshal.SizeOf<Fov项>();
    public static readonly int 块长 = 头长 + 请求槽数 * 项长;     // 128 + 384 = 512

    public static bool 可读;
    public static string? 坏因;
    public static int 请求数, 写端序号, 已应用序号, 状态;
    static int 丢弃累计;                 // sensor 侧累计（写回 +24；超出请求槽数的丢弃）
    static int 上次看写端序号 = int.MinValue;   // 只在写端序号变化时累加溢出，避免重复计
    public static readonly Fov项[] 请求 = new Fov项[请求槽数];

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static readonly byte[] _字节 = new byte[512];

    static Fov道()
    {
        if (头长 != 128) throw new InvalidOperationException($"Fov 头长必须 128 B，实际 {头长}");
        if (块长 != 512) throw new InvalidOperationException($"Fov 块长必须 512 B，实际 {块长}");
    }

    public static void 建()
    {
        if (_va != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new Fov头();
            _va.Read(0, out h);
            bool 旧 = h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 头长 || h.请求槽数 != 请求槽数;
            if (旧 && (h.魔数 != 0 || h.发布号 != 0))
            {
                坏因 = $"旧段不兼容（魔数 0x{h.魔数:X8}/版本 {h.版本}/头 {h.头长}/槽 {h.请求槽数}）：先退旧进程或换 --路";
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            if ((h.发布号 & 1) != 0) { _va.Write(32, 0L); Thread.MemoryBarrier(); }
            if (旧) 写头(0, 0, 0, 0, 0, 0);
            可读 = true;
            每槽读();
        }
        catch (Exception e)
        {
            坏因 = e.GetType().Name + " " + e.Message;
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
        }
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    static void 写头(int 请求数_, int 写端序号_, int 已应用_, int 丢弃_, int 状态_, long 写qpc)
    {
        if (_va == null) return;
        long p0 = _va.ReadInt64(32);
        if ((p0 & 1) != 0) p0++;
        var h = new Fov头
        {
            魔数 = 魔数, 版本 = 版本, 头长 = (ushort)头长, 请求槽数 = 请求槽数,
            请求数 = 请求数_, 写端序号 = 写端序号_, 已应用序号 = 已应用_,
            丢弃计数 = 丢弃_, 状态 = 状态_, 发布号 = p0 + 1, 写QPC = 写qpc, 头校验 = 0,
        };
        h.头校验 = unchecked((int)头FNV(in h));
        _va.Write(32, h.发布号); Thread.MemoryBarrier();
        _va.Write(0, ref h);
        Thread.MemoryBarrier();
        _va.Write(32, h.发布号 + 1);
        Thread.MemoryBarrier();
    }

    static uint 头FNV(in Fov头 h)
    {
        var b = new byte[128];
        MemoryMarshal.Write(b.AsSpan(), in h);
        for (int i = 32; i < 40; i++) b[i] = 0;     // 发布号
        for (int i = 48; i < 52; i++) b[i] = 0;     // 头校验自身
        uint f = 2166136261;
        for (int i = 0; i < 128; i++) { f ^= b[i]; f *= 16777619; }
        return f;
    }

    /// <summary>每槽一次：整段 512 B 快照（不创建新段内部结构；写端可随时改）。返回 true = 请求集变化。</summary>
    public static bool 每槽读()
    {
        if (_va == null) return false;
        try
        {
            long r1 = _va.ReadInt64(32);
            if ((r1 & 1) != 0) return false;        // 写端正在写整段 → 本槽跳过（下一槽再读）
            Thread.MemoryBarrier();
            _va.ReadArray(0, _字节, 0, 512);
            long r2 = _va.ReadInt64(32);
            if (r1 != r2 || (r2 & 1) != 0) return false;
            var h = MemoryMarshal.Read<Fov头>(_字节.AsSpan(0, 128));
            if (h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 头长 || h.请求槽数 != 请求槽数)
            {
                if (坏因 == null) { 坏因 = $"ABI 不符（魔数 0x{h.魔数:X8}/版本 {h.版本}）"; 状态 = 3; }
                return false;
            }
            if ((uint)h.头校验 != 头FNV(in h)) return false;   // 头校验不过：本槽跳过
            bool 变化 = 请求数 != h.请求数 || 写端序号 != h.写端序号;
            int 溢出 = Math.Max(0, h.请求数 - 请求槽数);   // 请求数 > 12：超出槽数的请求丢弃并写回
            if (上次看写端序号 == int.MinValue) { 上次看写端序号 = h.写端序号; 丢弃累计 = Math.Max(0, h.丢弃计数) + 溢出; }   // 首个有效批次也要计溢出
            else if (h.写端序号 != 上次看写端序号)
            {
                上次看写端序号 = h.写端序号;
                丢弃累计 += 溢出;
                if (溢出 > 0) Console.WriteLine($"[Fov] 请求数 {h.请求数} > 槽 {请求槽数} → 丢弃 +{溢出}（累计 {丢弃累计}，状态 0x0201 部分生效）");
            }
            请求数 = Math.Clamp(h.请求数, 0, 请求槽数);
            写端序号 = h.写端序号;
            for (int i = 0; i < 请求槽数; i++)
                请求[i] = MemoryMarshal.Read<Fov项>(_字节.AsSpan(128 + i * 项长, 项长));
            if (变化)
            {
                // v42 修：超出请求槽数 → 丢弃计数累计 + 状态 0x0201（部分生效）；未超出 = 0x0101（全部生效）
                已应用序号 = h.写端序号;
                状态 = 溢出 > 0 ? 0x0201 : 0x0101;
                写头(请求数, 写端序号, 已应用序号, 丢弃累计, 状态, 钟.微秒());
            }
            return 变化;
        }
        catch (Exception e)
        {
            坏因 = e.GetType().Name + " " + e.Message;
            return false;
        }
    }

    public static string 报() => 坏因 != null
        ? $"Fov：不可用（{坏因}）"
        : $"Fov：就绪（{名} v1 512 B = 128 头 + {请求槽数}×32 B 请求，seqlock+FNV；写端=上层）";
}
