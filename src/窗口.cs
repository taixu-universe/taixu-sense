using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace 感官;

/// <summary>屏幕空间的「物体表」：窗口、位置、Z 序、焦点、鼠标。</summary>
public record 窗口项(string 标题, int 左, int 上, int 右, int 下, bool 可见, bool 最小化, bool 焦点)
{
    /// <summary>P5 匿名窗口 ID（单调分配、退役不复用；同一 HWND 重现=新 ID；0=未知）。</summary>
    public int Id { get; init; }
    public int 宽 => Math.Max(0, 右 - 左);
    public int 高 => Math.Max(0, 下 - 上);
    public double 面积 => (double)宽 * 高;
    public int 中心x => 左 + 宽 / 2;
    public int 中心y => 上 + 高 / 2;
    public bool 含(int x, int y) => x >= 左 && x < 右 && y >= 上 && y < 下;
}

/// <summary>P5 窗口身份：HWND→匿名 ID（单调递增、退役不复用；连续 2 次枚举未见→退役）。
/// ID 递增本身会泄露"出现顺序"，属结构信息——文档明示；上层把 ID 与外观/行为关联学语义，器官不给标题/进程/类名。
/// 多显示器：单屏预留（Win2 头显示器序号=0）；DPI：全程物理像素（进程已 SetProcessDPIAware）。</summary>
public static class 窗口身份
{
    static readonly Dictionary<IntPtr, int> _id = new();
    static readonly Dictionary<IntPtr, int> _miss = new();
    static readonly HashSet<IntPtr> _本拍 = new();
    static int _下一 = 1;
    public static int 当前数 => _id.Count;
    public static int 本拍分配(IntPtr h)
    {
        _本拍.Add(h);
        if (_id.TryGetValue(h, out int id)) { _miss[h] = 0; return id; }
        id = _下一++;
        _id[h] = id; _miss[h] = 0;
        return id;
    }
    public static int 收拍()
    {
        int 退役 = 0;
        foreach (var h in new List<IntPtr>(_id.Keys))
            if (!_本拍.Contains(h))
            {
                _miss[h] = _miss.TryGetValue(h, out int m) ? m + 1 : 1;
                if (_miss[h] >= 2) { _id.Remove(h); _miss.Remove(h); 退役++; }
            }
        _本拍.Clear();
        return 退役;
    }
}

/// <summary>
/// 窗口表：给跳视当注意力用——跳到有东西的窗口，而不是只跳像素块峰。
/// 照抄自 感知\服务\窗口.cs。
/// </summary>
public static class 窗口表
{
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int 左, 上, 右, 下; }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int x, y; }

    delegate bool 枚举回调(IntPtr h, IntPtr p);

    [DllImport("user32.dll")] static extern bool EnumWindows(枚举回调 cb, IntPtr p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();

    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;

    /// <summary>按 Z 序（前→后）列出可见且有标题的顶层窗口。</summary>
    public static List<窗口项> 取()
    {
        var 焦点句柄 = GetForegroundWindow();
        var 表 = new List<窗口项>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if ((GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            var sb = new StringBuilder(256);
            GetWindowTextW(h, sb, sb.Capacity);
            var 标题 = sb.ToString();
            if (标题.Length == 0) return true;
            if (!GetWindowRect(h, out var r)) return true;
            if (r.右 - r.左 < 16 || r.下 - r.上 < 16) return true;   // v42 修：小窗（≥16px）也要进 Win2/观测（TrackS 48×48）
            表.Add(new 窗口项(标题, r.左, r.上, r.右, r.下, true, IsIconic(h), h == 焦点句柄) { Id = 窗口身份.本拍分配(h) });
            return true;
        }, IntPtr.Zero);
        窗口身份.收拍();
        return 表;
    }

    /// <summary>v42 P4 追踪观测专用：同 取() 但**允许无标题窗口**（移动/刺激窗口常无标题；P5 Win2 匿名 ID 后统一）。
    /// 只给追踪器/分配器候选用，不改变 取() 的注意力语义。</summary>
    public static List<窗口项> 取观测()
    {
        var 焦点句柄 = GetForegroundWindow();
        var 表 = new List<窗口项>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if ((GetWindowLongW(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (!GetWindowRect(h, out var r)) return true;
            if (r.右 - r.左 < 16 || r.下 - r.上 < 16) return true;   // v42 修：小窗（≥16px）也要进 Win2/观测（TrackS 48×48）
            var sb = new StringBuilder(64);
            GetWindowTextW(h, sb, sb.Capacity);
            表.Add(new 窗口项(sb.ToString(), r.左, r.上, r.右, r.下, true, IsIconic(h), h == 焦点句柄) { Id = 窗口身份.本拍分配(h) });
            return true;
        }, IntPtr.Zero);
        窗口身份.收拍();
        return 表;
    }

    public static (int x, int y) 鼠标()
    {
        GetCursorPos(out var p);
        return (p.x, p.y);
    }

    /// <summary>
    /// 自己的控制台窗口。
    /// 我们要往屏幕上打字，那一片会一直动；不剔掉的话，自己打印就成了「世界在动」。
    /// </summary>
    public static 窗口项 自身控制台()
    {
        var h = GetConsoleWindow();
        if (h == IntPtr.Zero) return null;
        if (!IsWindowVisible(h)) return null;     // 隐藏运行：屏幕上一笔没画，就不该排除
        if (!GetWindowRect(h, out var r)) return null;
        return new 窗口项("(自己的控制台)", r.左, r.上, r.右, r.下, true, false, false);
    }

    /// <summary>在屏幕坐标 (x,y) 处 Z 序最前的窗口。</summary>
    public static 窗口项 命中(List<窗口项> 表, int x, int y)
    {
        foreach (var w in 表) if (!w.最小化 && w.含(x, y)) return w;
        return null;
    }
}
