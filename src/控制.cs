using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace 感官;

/// <summary>
/// 控制道：**上层领导**对感知的控制接口。
///
/// 感知没有自己的"家位"——锚点、模式、灵敏度、回位策略、初始视点全部由上层给。
/// 没给（启用=0）就按默认：不自动回位、灵敏度 1.0、无偏置、初始视点=屏心临时值。
///
/// 独立共享内存，不进槽 ABI；上层写、感知读，感知把「已应用序号」写回同一个块。
/// 布局固定 **152 字节（v2）**，跨语言按偏移读写即可（见 输出接口-20261128.md）。
///
/// v2（v38 注意力，包 88→152 B，版本 1→2）只**追加**尾部：
///   +88..+127  11 个注意力参数（float）
///   +128/+132  注_预热帧(int) / 注_启用(int：0=跟启动参数 1=强制开 2=强制关)
///   +136/+140  初始视点x/y(int；int.MinValue=未指定；启动时读一次，**不是家位**)
///   +144       保留(long)
/// **向后兼容 v1 88 B**：读端接受 88 或 152 B——
///   · 段容量仍是 152、但包版本=1（旧 v1 上层只写前 88 B）：照旧应用前缀字段，注意力参数用启动参数/默认；
///   · 段容量只有 88 B（旧 v1 上层先建了段）：打印可读原因、退 88 B 兼容模式（注意力参数不可用），采集继续。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 控制包
{
    public int 魔数;            // +0   0x43544C31 'CTL1'
    public int 版本;            // +4   1=旧 v1（88 B 语义） 2=v2（152 B）
    public long 序号;           // +8   上层每写一次 +1
    public int 启用;            // +16  0=不控制（默认） 1=控制
    public int 模式;            // +20  0=不指定 1=任务 2=巡检 3=警报
    public int 锚x;             // +24  回位锚点/任务区（屏幕像素）
    public int 锚y;             // +28
    public int 锚宽;            // +32  宽高=0 表示一个点
    public int 锚高;            // +36
    public float 灵敏度;        // +40  0.5~2.0；0=默认 1.0；越大越不敏感（v38：同时除格证据）
    public int 回位策略;        // +44  0=有锚才回 1=不回 2=强制回锚
    public int 偏置x;           // +48  区域加权（只在启用=1时生效）
    public int 偏置y;           // +52
    public int 偏置宽;          // +56  宽高=0 表示不加权
    public int 偏置高;          // +60
    public float 偏置权重;      // +64  0=屏蔽 1=无偏 >1=加权（上限 4）
    public long 已应用序号;     // +72  感知写回：最后应用的上层序号
    public int 状态;            // +80  感知写回：(解析码<<8)|生效码（0x0101=全部生效，0x0201=部分参数无效）
    public int 保留;            // +84  感知写回：被拒字段位图（v38：bit6=注意力参数被 clamp 过）
    // ---- v2（v38 注意力）：只在 启用=1 且版本=2 时解析；0/NaN=用默认（启动参数 --注:*），越界 clamp ----
    public float 注_v_ref;      // +88  流证据归一 px/s（默认 200；[20,5000]）
    public float 注_ΔE_ref;     // +92  色证据归一 ΔE76/帧（默认 10；[1,100]）
    public float 注_θ;          // +96  证据死区（默认 0.25；[0,2]）
    public float 注_e2;         // +100 反效能半衰（屏宽归一；默认 0.25=640 px；[0.05,2]）
    public float 注_冷却ms;     // +104 自主跳视最小间隔 ms（默认 250；[80,2000]）
    public float 注_k;          // +108 全局证据增益（默认 1.0；[0.25,4]）
    public float 注_w_c;        // +112 色证据权重（默认 0.5；[0,4]）
    public float 注_w_m;        // +116 运动证据权重（默认 1.0；[0,4]）
    public float 注_B_acc;      // +120 触发阈值（默认 0.01；[0.005,0.2]）
    public float 注_τ_acc;      // +124 累积衰减时间常数 s（默认 0.6；[0.1,5]）
    public int 注_预热帧;       // +128 启动/清空后最少新帧数（默认 25；[0,250]）
    public int 注_启用;         // +132 0=跟启动参数 --注意力 1=强制开 2=强制关
    public int 初始视点x;       // +136 int.MinValue=未指定；启动时读一次（不是家位，不是回位目标）
    public int 初始视点y;       // +140
    public long 保留1;          // +144
}

public static class 控制道
{
    public static string 名 = "Taixu.Sense.Ctl";   // v37：--路=N 时改成 Taixu.Sense.Ctl.N（路 0 保留旧名兼容）
    public const int 魔数 = 0x43544C31;   // 'CTL1'
    public const int 版本 = 2;            // v38：v2 包 152 B（读端兼容 v1 88 B）
    public const int 旧块长 = 88;         // v1 包长（前缀兼容判据）
    public static readonly int 块长 = Marshal.SizeOf<控制包>();

    static readonly long 偏已应用 = Marshal.OffsetOf<控制包>(nameof(控制包.已应用序号));
    static readonly long 偏状态 = Marshal.OffsetOf<控制包>(nameof(控制包.状态));
    static readonly long 偏保留 = Marshal.OffsetOf<控制包>(nameof(控制包.保留));

    // 必须全程持有：命名共享内存在没有任何句柄时会被销毁
    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    static bool _旧段;        // 打开的是旧 v1 88 B 段（容量不符回退）：注意力尾不可用

    /// <summary>当前是否退到旧 88 B 段兼容模式（上位层仍写 v1 包；注意力参数不可用=用启动参数/默认）。</summary>
    public static bool 旧段 => _旧段;

    /// <summary>感知启动时调用一次。上层先建也可以，容量必须一致（88 B 旧段可兼容，见类注释）。</summary>
    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            _旧段 = false;
        }
        catch (Exception e)
        {
            // 典型：旧 v1 段只有 88 B（容量不符）→ 回退 88 B 兼容模式，打印可读原因、采集继续
            _mmf?.Dispose(); _mmf = null; _va?.Dispose(); _va = null;
            try
            {
                _mmf = MemoryMappedFile.CreateOrOpen(名, 旧块长);
                _va = _mmf.CreateViewAccessor(0, 旧块长);
                _旧段 = true;
                Console.WriteLine($"[CTL] 读到旧 v1 段「{名}」（88 B，容量不符新 {块长} B）：控制道退 v1 兼容模式——前缀 8 参数照旧生效，注意力参数=启动参数/默认，初始视点=启动参数/屏心；退旧上层进程后重开本进程即恢复 v2。（原因：{e.Message}）");
            }
            catch (Exception e2)
            {
                _坏因 = e2.Message;
                _va = null; _mmf = null;
                Console.WriteLine($"[CTL] 建失败（{名}）：{e2.Message} —— 控制道禁用，采集继续");
                return;
            }
        }

        var 现 = new 控制包();
        if (_旧段) 读旧(ref 现); else _va.Read(0, out 现);
        // 识别"从没初始化过"：魔数/版本都不认。只在这时写全套初始值（避免每进程重置序号）。
        bool 认 = 现.魔数 == 魔数 && (现.版本 == 1 || 现.版本 == 版本);
        if (!认)
        {
            var 空 = new 控制包
            {
                魔数 = 魔数, 版本 = 版本, 序号 = 0, 启用 = 0,
                灵敏度 = 1f, 偏置权重 = 1f,
                注_启用 = 0,
                初始视点x = int.MinValue, 初始视点y = int.MinValue,
            };
            if (_旧段) 写旧(in 空); else _va.Write(0, ref 空);
        }
        else if (!_旧段 && 现.版本 == 1 && 现.魔数 == 魔数)
        {
            // 段是 152 B、但包版本=1（旧 v1 上层只写前 88 B）：不重置（会丢上层刚写的序号），
            // 注意力尾按"未指定/默认"处理。主 读到这里会自己用默认值。
        }
    }

    /// <summary>读一帧控制。返回 false = 未接/魔数不对。版本 1（旧 88 B 包）照常返回，交由 主 判语义。</summary>
    public static bool 读(out 控制包 p)
    {
        p = default;
        if (_va == null) return false;
        if (_旧段) 读旧(ref p); else _va.Read(0, out p);
        return p.魔数 == 魔数 && (p.版本 == 1 || p.版本 == 版本);
    }

    static void 读旧(ref 控制包 p)
    {
        // 88 B 视图里没有 v2 尾部：先读 152 B 缓冲（尾部=0），再按结构体解释
        var b = new byte[块长];
        _va!.ReadArray(0, b, 0, Math.Min(旧块长, 块长));
        p = MemoryMarshal.Read<控制包>(b);
    }

    static void 写旧(in 控制包 p)
    {
        var b = new byte[块长];
        MemoryMarshal.Write(b.AsSpan(), in p);
        _va!.WriteArray(0, b, 0, Math.Min(旧块长, 块长));
    }

    /// <summary>上层侧：读—改—写。改完把 <c>序号</c> +1 再写。</summary>
    public static int 写(ref 控制包 p)
    {
        try
        {
            建();
            if (_va == null) return 1;
            p.魔数 = 魔数;
            if (_旧段)
            {
                p.版本 = 1;                 // 88 B 段只能是 v1 语义
                写旧(in p);
            }
            else
            {
                p.版本 = 版本;
                _va.Write(0, ref p);
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine("[CTL] 写失败 " + e.Message);
            return 1;
        }
    }

    /// <summary>
    /// 感知侧：回执。上层靠它确认「这一版控制已经被读到、参数是否有效」。
    /// 状态 = (解析码&lt;&lt;8)|生效码；拒位 写回 +84（-1 = 不写，保持旧行为）。v38 起 主 会写拒位（bit6=注意力参数无效）。
    /// </summary>
    public static void 回执(long 序号, int 状态) => 回执(序号, 状态, -1);

    public static void 回执(long 序号, int 状态, int 拒位)
    {
        if (_va == null) return;
        _va.Write(偏已应用, 序号);
        _va.Write(偏状态, 状态);
        if (拒位 >= 0) _va.Write(偏保留, 拒位);
    }

    /// <summary>一行诊断。</summary>
    public static string 报()
    {
        if (_坏因 != null) return $"控制道：打开失败（{_坏因}）";
        if (!读(out var p)) return "控制道：未接（默认：不回位、灵敏度 1.0、无偏置）";
        string 模 = _旧段 ? "旧 v1 88 B 兼容模式（注意力参数=启动参数/默认）" : $"v{版本} {块长} B";
        if (p.启用 == 0)
            return $"控制道：接了，{模} 启用=0（默认行为） 序号={p.序号}";
        string 注 = p.版本 >= 2
            ? $" 注_启用={p.注_启用} 注_v_ref={p.注_v_ref:F1} 注_冷却={p.注_冷却ms:F0}ms 初始视点=({(p.初始视点x == int.MinValue ? "未指定" : p.初始视点x.ToString())},{(p.初始视点y == int.MinValue ? "未指定" : p.初始视点y.ToString())})"
            : " 注=（v1 包：默认）";
        return $"控制道：启用=1 {模} 模式={p.模式} 锚=({p.锚x},{p.锚y},{p.锚宽},{p.锚高}) 灵敏度={p.灵敏度:F2} 回位={p.回位策略}{注}";
    }
}
