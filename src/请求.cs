using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace 感官;

/// <summary>
/// 外部注视请求通道。独立共享内存，不进槽 ABI——
/// 下游写「看这里」，感官读走即用，不改变任何既有字段语义。
///
/// v2（v37）：包 40→64 B —— 追加「已应用请求号(+40) / 状态(+48) / 丢弃计数(+52)」写回字段，
/// 感知确认式闭环 = 上层读回 已应用请求号==自己发的 && 状态==0x0101（0x0102=部分生效）。
/// 前缀兼容：v1 写端只写前 40 B，本端读到 版本=1 时照常应用、跳过回执写。
/// 布局固定 64 字节，跨语言按偏移读写。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct 请求包
{
    public int 魔数;            // +0   0x52514553 'REQS'
    public int 版本;            // +4   v2
    public long 请求号;         // +8   每次新请求 +1；感官只在变化时响应
    public int x;               // +16  屏幕像素坐标
    public int y;               // +20
    public int 模式;            // +24  1=一次性  2=持续
    public int 有效期ms;        // +28  持续模式的上限，0=不限
    public int 启用;            // +32  0=闭眼（下游不读了/不要了） 1=正常工作
    public int 保留0;           // +36
    public long 已应用请求号;   // +40  感知写回：最后应用的请求号
    public int 状态;            // +48  感知写回：两段编码 (解析码<<8)|生效码
    public int 丢弃计数;        // +52  感知写回：请求号跳号累计（上层发太快被并掉可见）
    public long 保留1;          // +56
}

public static class 请求道
{
    /// <summary>段名（--路=N 时改成 Taixu.Sense.Req.N；路 0 保留旧名兼容上层）。</summary>
    public static string 名 = "Taixu.Sense.Req";
    public const int 魔数 = 0x52514553;   // 'REQS'
    public const int 版本 = 2;
    public static readonly int 块长 = Marshal.SizeOf<请求包>();   // 64
    /// <summary>感知侧：请求号跳号累计（回执时写回 +52）。</summary>
    public static long 丢弃;

    // 必须全程持有：命名共享内存在没有任何句柄时会被销毁
    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;

    /// <summary>写端/读端初始化。感官进程启动时调用一次。</summary>
    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            // 只在「从没初始化过」时写初始值。
            // 无条件重置会让每次新进程的请求号都从 1 开始，第二个请求就被写端当成重复而丢掉。
            var 现 = new 请求包();
            _va.Read(0, out 现);
            if (现.魔数 != 魔数 || 现.版本 != 版本)
            {
                var 空 = new 请求包 { 魔数 = 魔数, 版本 = 版本, 请求号 = 0, 启用 = 1 };
                _va.Write(0, ref 空);
            }
        }
        catch (Exception e)
        {
            // 典型：旧 v1 段只有 40 B（容量不符）→ 不静默禁用，打印可读原因。
            // 请求/回执停用但采集继续（请求道只是可选上层接口，不是感知必需）。
            _坏因 = e.Message;
            _va = null; _mmf = null;
            Console.WriteLine($"[REQ] 建失败（{名}）：{e.Message} —— 旧 v1 段不兼容，先退旧进程/终止后重开");
        }
    }

    public static string 报() => _坏因 != null ? $"请求道：打开失败（{_坏因}）" : $"请求道：就绪（{名} v2 {块长} B）";

    /// <summary>下游侧：开/关感官。</summary>
    public static int 开关(bool 开)
    {
        建();
        if (_va == null) return 1;
        var 现 = new 请求包();
        _va.Read(0, out 现);
        if (现.魔数 != 魔数 || 现.版本 != 版本) 现 = new 请求包 { 魔数 = 魔数, 版本 = 版本, 启用 = 1 };
        现.启用 = 开 ? 1 : 0;
        _va.Write(0, ref 现);
        Console.WriteLine($"[REQ] 启用={现.启用}");
        return 0;
    }

    /// <summary>感官侧：轮询请求。返回值 = 魔数是否匹配（版本由调用方判：v1 照常应用、跳过回执）。</summary>
    public static bool 读(out 请求包 p)
    {
        p = default;
        if (_va == null) return false;
        _va.Read(0, out p);
        return p.魔数 == 魔数;
    }

    /// <summary>下游侧：发一个请求。</summary>
    public static int 发(int x, int y, int 模式, int 有效期ms = 5000)
    {
        try
        {
            建();
            if (_va == null) return 1;
            var 旧 = new 请求包();
            _va.Read(0, out 旧);
            if (旧.魔数 != 魔数 || 旧.版本 != 版本)
                旧 = new 请求包 { 魔数 = 魔数, 版本 = 版本, 请求号 = 0, 启用 = 1 };
            旧.请求号++;
            旧.x = x; 旧.y = y;
            旧.模式 = 模式;
            旧.有效期ms = 有效期ms;
            if (旧.启用 == 0) 旧.启用 = 1;    // 发注视请求隐含「我要用」
            _va.Write(0, ref 旧);
            Console.WriteLine($"[REQ] 请求号={旧.请求号} 看 ({x},{y}) 模式={模式} 有效期={有效期ms}ms");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("[REQ] 失败 " + e.Message); return 1; }
    }

    /// <summary>感知侧：回执（已应用请求号 + 两段状态 + 丢弃计数）。v1 写端跳过回执。</summary>
    public static void 回执(long 请求号, int 状态)
    {
        if (_va == null) return;
        _va.Write(Marshal.OffsetOf<请求包>(nameof(请求包.已应用请求号)), 请求号);
        _va.Write(Marshal.OffsetOf<请求包>(nameof(请求包.状态)), 状态);
        _va.Write(Marshal.OffsetOf<请求包>(nameof(请求包.丢弃计数)), (int)Math.Min(int.MaxValue, 丢弃));
    }
}
