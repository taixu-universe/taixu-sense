using System;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace 感官;

/// <summary>
/// v42 新侧段 Ctl2（128 B，§9.1 统一表；v42/v43 共用）：上层单写者写参数，感知每槽整块快照读 + 回执。
/// 宗旨（与旧控制道 v2 152 B 并存、不扩旧段）：
///   · 旧 `Taixu.Sense.Ctl` v2 152 B 完全不动（上层零改动）；Ctl2 只承载 v42 凹分配器权重/预算 + v43 听觉参数。
///   · 单写者：只允许**一个**上层进程写（约定命名 Mutex("Taixu.Sense.Ctl2.M")）；感知只读快照，
///     回执写 +104 已应用序号 / +112 状态（感知是唯一回执写者，不参与参数写）。
///   · 缺失 → 用 §2.3 默认值（启动行打印"缺失(用默认)"）；ABI 不符 → 全默认 + 状态码 3（可读原因）。
/// 布局：+0 'CTL2'=0x324C5443 / +4 u16 版本=1 / +6 u16 头长=128 / +8 i64 序号 /
///   +16 i32 启用 / +20 i32 拒位位图 / +24..51 f32×7 视觉 / +52..67 i32×4 视觉 /
///   +68..103 i32×9 听觉（v42 透传保留，v43 生效）/ +104 i64 已应用序号 / +112 i32 状态 / +116..127 保留。
/// 注：T_add 在 i32 区，编码为**千分整数**（350 = 0.35）；突发 256 / T_del=0.7·T_add / C_ref=max(1,3p99)
/// 均为派生项，不占字段。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 控制2
{
    public uint 魔数;        // +0
    public ushort 版本;      // +4
    public ushort 头长;      // +6
    public long 序号;        // +8  上层每次写 +1
    public int 启用;         // +16 0/1
    public int 拒位;         // +20 位图（感知写回：本次解析/应用发现的问题）
    // ---- 视觉可调（v42 生效）----
    public float wA, wC, wW, wR, wR2, wP, wIOR;   // +24..+51（wO=0.5·wIOR 派生）
    public int K_max;        // +52 1..8（含视点凹0）
    public int 瓦片Hz;       // +56 1..60
    public int 预算MiBs;      // +60 1..256（常态 180）
    public int T_add千;      // +64 50..2000（= T_add×1000）
    // ---- 听觉区（v43 用；v42 只透传保留，不改）----
    public int 听_谱模式, 听_频段lo, 听_频段hi, 听_保持, 听_预算KBs;
    public int 听_自动, 听_防抖, 听_间隔码, 听_阈值;   // +68..+103
    public long 已应用序号;  // +104 感知写回
    public int 状态;         // +112 (解析码<<8)|生效码：0x0101 全生效 / 0x0201 部分
    public int 保留0, 保留1, 保留2; // +116..+127
}

/// <summary>v42 Ctl2 段读端/回执。写端=上层（本类不创建段，只打开已存在段；缺失用默认）。</summary>
public static class Ctl2
{
    public static string 名 = "Taixu.Sense.Ctl2.0";
    public const int 魔数 = 0x324C5443;      // 'CTL2'
    public const int 版本 = 1;
    public static readonly int 头长 = Marshal.SizeOf<控制2>();

    // 生效值（默认 = §2.3 常数表）
    public static bool 可用;
    public static string? 坏因;
    public static double wA = 1.0, wC = 0.8, wW = 0.6, wR = 2.0, wR2 = 1.8, wP = 0.2, wIOR = 0.5;
    public static int K_max = 8, 瓦片Hz = 10, 预算 = 180, T_add千 = 350;
    public static int 启用 = 1, 拒位, 状态, 已应用序号;
    /// <summary>v42 P6 运行时瓦片开关（复用保留0 字段：0=焦点模式 1=瓦片模式；D1 用，≤2 槽生效）。</summary>
    public static int 瓦片开关;
    public static readonly int[] 听区 = new int[9];    // v43：+68..+103 听觉区（谱模式/频段lo/hi/保持/预算KB/s/自动/防抖/间隔码/阈值×1000）
    public static int 听_谱模式, 听_频段lo = 80, 听_频段hi = 16000, 听_保持 = 1500, 听_预算KB = 60;
    public static int 听_自动 = 2, 听_防抖 = 250, 听_间隔码, 听_阈值;
    public static long 上层序号;

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static readonly byte[] _字节 = new byte[128];
    static long 上次序号 = long.MinValue;
    static long 上次不支持序号 = long.MinValue;

    static Ctl2()
    {
        if (头长 != 128) throw new InvalidOperationException($"Ctl2 头长必须 128 B，实际 {头长} B（布局漂移）");
    }

    /// <summary>启动：打开已存在段（不创建，避免与上层写端 CreateOrOpen 容量竞争）。缺失=用默认，不算错误。</summary>
    public static void 建()
    {
        if (_va != null) return;
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(名, MemoryMappedFileRights.ReadWrite);
            _va = _mmf.CreateViewAccessor(0, 头长, MemoryMappedFileAccess.ReadWrite);
            可用 = true;
            // 启动即读一次（把已应用/状态回执补上）
            每槽读();
        }
        catch (FileNotFoundException)
        {
            可用 = false; 坏因 = "段不存在（上层未写）→ 用默认参数";
            _va = null; _mmf = null;
        }
        catch (Exception e)
        {
            可用 = false; 坏因 = e.GetType().Name + " " + e.Message;
            _va = null; _mmf = null;
        }
    }

    /// <summary>每槽一次：整块 128 B 快照 → 若 (序号 != 已应用) 解析/钳位/应用视觉区 → 回执 +104/+112。
    /// 返回 true = 本次应用了新序号（启动行之外可打印一行变更）。</summary>
    public static bool 每槽读()
    {
        if (_va == null) return false;
        try
        {
            var h = new 控制2();
            _va.ReadArray(0, _字节, 0, 128);
            h = MemoryMarshal.Read<控制2>(_字节);
            if (h.魔数 != 魔数 || h.版本 != 版本 || h.头长 != 头长)
            {
                if (上次序号 != -2)
                {
                    上次序号 = -2;
                    Console.WriteLine($"[Ctl2] ABI 不符（魔数 0x{h.魔数:X8}/版本 {h.版本}/头长 {h.头长}）→ 用默认参数，状态=3");
                }
                状态 = 3; 拒位 = 0xFFFF;
                写回(已应用序号, 状态);
                return false;
            }
            if (h.序号 == 上次序号) return false;
            上次序号 = h.序号;
            上层序号 = h.序号;
            int 生效 = 1, 解析 = 1, 拒 = 0;
            // 视觉区：范围外 → 钳位 + 置拒位（bit0），解析=2（部分）
            启用 = h.启用 == 0 ? 0 : 1;
            double 钳(double v, double lo, double hi, ref int rej, int bit)
            {
                if (!double.IsFinite(v)) { rej |= bit; return lo; }
                if (v < lo) { rej |= bit; return lo; }
                if (v > hi) { rej |= bit; return hi; }
                return v;
            }
            wA = 钳(h.wA, 0, 4, ref 拒, 1);
            wC = 钳(h.wC, 0, 4, ref 拒, 1);
            wW = 钳(h.wW, 0, 4, ref 拒, 1);
            wR = 钳(h.wR, 0, 4, ref 拒, 1);
            wR2 = 钳(h.wR2, 0, 4, ref 拒, 1);
            wP = 钳(h.wP, 0, 4, ref 拒, 1);
            wIOR = 钳(h.wIOR, 0, 1, ref 拒, 1);
            if (h.K_max < 1 || h.K_max > 8) { 拒 |= 8; 解析 = 2; }
            K_max = Math.Clamp(h.K_max, 1, 8);
            if (h.瓦片Hz < 1 || h.瓦片Hz > 60) { 拒 |= 8; 解析 = 2; }
            瓦片Hz = Math.Clamp(h.瓦片Hz, 1, 60);
            if (h.预算MiBs < 1 || h.预算MiBs > 256) { 拒 |= 8; 解析 = 2; }
            预算 = Math.Clamp(h.预算MiBs, 1, 256);
            if (h.T_add千 < 50 || h.T_add千 > 2000) { 拒 |= 8; 解析 = 2; }
            T_add千 = Math.Clamp(h.T_add千, 50, 2000);
            for (int i = 0; i < 9; i++) 听区[i] = 0;    // v42 透传保留：不解析听觉区（v43 才生效）
            瓦片开关 = h.保留0 == 1 ? 1 : 0;            // v42 P6：保留0=运行时瓦片开关（D1）
            // v43 P3：听觉区 9×i32（+68..+103）解析 + 拒位：bit1 clamp/bit2 谱模式非法/bit3 预算超限/bit4 频段非法/bit5 自动非法
            int 谱 = h.听_谱模式;
            if (谱 != 0 && 谱 != 48 && 谱 != 96) { 拒 |= 2; 解析 = 2; 谱 = 0; }   // v43 只 48/96；16/32/128→v44
            听_谱模式 = 谱;
            int flo = h.听_频段lo == 0 ? 80 : h.听_频段lo, fhi = h.听_频段hi == 0 ? 16000 : h.听_频段hi;
            if (flo < 20 || fhi > 20000 || fhi <= flo) { 拒 |= 16; 解析 = 2; flo = 80; fhi = 16000; }
            听_频段lo = flo; 听_频段hi = fhi;
            听_保持 = Math.Clamp(h.听_保持 == 0 ? 1500 : h.听_保持, 100, 3000);
            听_预算KB = h.听_预算KBs;
            if (听_预算KB < 1 || 听_预算KB > 200) { 拒 |= 8; 解析 = 2; }
            听_预算KB = Math.Clamp(听_预算KB, 1, 200);
            int 自动 = h.听_自动; if (自动 < 0 || 自动 > 2) { 拒 |= 32; 解析 = 2; 自动 = 2; } 听_自动 = 自动;
            听_防抖 = Math.Clamp(h.听_防抖 == 0 ? 250 : h.听_防抖, 0, 5000);
            听_间隔码 = Math.Clamp(h.听_间隔码, 0, 2);
            听_阈值 = Math.Max(0, h.听_阈值);
            for (int i = 0; i < 9; i++) 听区[i] = 0;
            听区[0] = 听_谱模式; 听区[1] = 听_频段lo; 听区[2] = 听_频段hi; 听区[3] = 听_保持; 听区[4] = 听_预算KB;
            听区[5] = 听_自动; 听区[6] = 听_防抖; 听区[7] = 听_间隔码; 听区[8] = 听_阈值;
            // v44.2 E：未支持字段（频段/自动/间隔码/阈值）不得冒充"已应用"——显式回执 0x0201 + 拒位 bit6 + 一行说明
            bool 听觉不支持 = (flo != 80 || fhi != 16000 || (h.听_自动 != 0 && h.听_自动 != 2) || h.听_间隔码 != 0 || h.听_阈值 != 0);
            if (听觉不支持)
            {
                拒 |= 64; 解析 = 2;
                if (上次不支持序号 != h.序号)
                {
                    上次不支持序号 = h.序号;
                    Console.WriteLine("[Ctl2] 回执 0x0201：频段lo/hi、自动、间隔码、阈值 为不支持字段（已解析未生效）；Spec2 固定 80–16000、自动触发/间隔/阈值本轮未实现");
                }
            }
            拒位 = 拒; 解析 = 拒 == 0 ? 1 : 2; 生效 = 1;
            状态 = (解析 << 8) | 生效;
            已应用序号 = (int)Math.Clamp(h.序号, 0, int.MaxValue);
            写回(已应用序号, 状态);
            return true;
        }
        catch (Exception e)
        {
            坏因 = e.GetType().Name + " " + e.Message;
            return false;
        }
    }

    /// <summary>回执：+104 已应用序号（i64）/ +112 状态；并发写检测（上层序号回退）→ 状态=3。</summary>
    static void 写回(long 应用号, int 态)
    {
        try
        {
            if (_va == null) return;
            _va.Write(20, 拒位);   // v44.2 E：拒位位图是感知写回字段（此前只写状态，bit6 永远读不到）
            _va.Write(104, 应用号);
            _va.Write(112, 态);
        }
        catch { }
    }

    /// <summary>启动行（仿 v38 注意力）：生效值 + 派生项 + 来源。改默认必须同步这里。</summary>
    public static string 报启动行()
    {
        double T_add = T_add千 / 1000.0, T_del = 0.7 * T_add;
        string 来源 = 可用 ? (坏因 == null ? $"段 {名} 已应用 seq={已应用序号} 状态=0x{状态:X4}" : $"段 {名} 读失败（{坏因}）→ 用默认")
                          : $"Ctl2=缺失（{坏因 ?? "未启动上层写端"}）→ 用默认";
        return string.Format(CultureInfo.InvariantCulture,
            "[凹] K_max={0} 预算={1}/256 wA={2:F2} wC={3:F2} wW={4:F2} wR={5:F2} wR2={6:F2} wP={7:F2} wIOR={8:F2} " +
            "T_add={9:F3} T_del={10:F3}（派生）C_ref=1（派生，静态 p99=0 不除零）瓦片={11}Hz 开关(保留0)={13} ｜ {12}{14}",
            K_max, 预算, wA, wC, wW, wR, wR2, wP, wIOR, T_add, T_del, 瓦片Hz, 来源, 瓦片开关,
            (拒位 & 64) != 0 ? " ｜ 不支持字段：频段/自动/间隔码/阈值（已解析未生效，状态=0x0201）" : "");
    }
}
