using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

/// <summary>
/// 信标窗：全屏白、置顶、不抢焦点、不进任务栏。
/// 第一版用 STATIC 类 + SS_WHITERECT（不引 D3D），目的是先回答
/// 「DXGI 桌面复制到底能不能抓到我们自己画的白帧」。
/// 拿到 SyncQPCTime 的 swapchain 版本留 1b-2b。
/// </summary>
sealed class 标定窗 : IDisposable
{
    const int WS_POPUP = unchecked((int)0x80000000);
    const int WS_VISIBLE = 0x10000000;
    const int SS_WHITERECT = 0x00000006;
    const uint WS_EX_TOPMOST = 0x00000008;
    const uint WS_EX_TOOLWINDOW = 0x00000080;
    const uint WS_EX_NOACTIVATE = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX, ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassW(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetMessageW(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG m);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandleW(string name);

    static readonly IntPtr 空类 = IntPtr.Zero;
    static readonly IntPtr 委托指针;

    static 标定窗()
    {
        // DefWindowProc 直接用系统导出，省掉托管回调（避免 GC 移动委托）
        IntPtr 用户32 = LoadLibraryW("user32.dll");
        IntPtr proc = GetProcAddress(用户32, "DefWindowProcW");
        委托指针 = proc;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    static extern IntPtr GetProcAddress(IntPtr mod, string name);

    readonly int _宽, _高;
    IntPtr _hwnd = IntPtr.Zero;
    Thread? _线程;
    readonly object _锁 = new();
    public string 状态 = "未创建";

    public 标定窗(int 宽, int 高) { _宽 = 宽; _高 = 高; }

    public bool 建()
    {
        var 完 = new ManualResetEventSlim(false);
        _线程 = new Thread(() =>
        {            try
            {
                // 必须用系统 STATIC 类：SS_WHITERECT 是 STATIC 类自己的样式，
                // 自定义类 + DefWindowProc 不认这个样式，窗口会是一块空白。
                uint ex = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                int style = WS_POPUP | SS_WHITERECT;
                _hwnd = CreateWindowExW(ex, "STATIC", "beacon", style,
                    0, 0, _宽, _高, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                {
                    状态 = "CreateWindowEx 失败 " + Marshal.GetLastWin32Error();
                    完.Set(); return;
                }
                状态 = "已创建";
                完.Set();

                while (GetMessageW(out MSG m, IntPtr.Zero, 0, 0))
                {
                    TranslateMessage(ref m);
                    DispatchMessageW(ref m);
                }
            }
            catch (Exception e) { 状态 = "异常 " + e.Message; }
            finally { 完.Set(); }
        })
        { IsBackground = true, Name = "标定窗" };
        _线程.Start();
        完.Wait(3000);
        if (_hwnd == IntPtr.Zero) return false;

        // 预热：先真显示一帧白再隐藏，让 DWM 合成器有缓存。
        // 不预热的话，第一次 fire 的第一帧抓不到（实测 5/6）——
        // 「从第 2 帧起统计」是把缺陷写进统计口径，这里修根因。
        ShowWindow(_hwnd, 5);
        Thread.Sleep(150);
        ShowWindow(_hwnd, 0);
        Thread.Sleep(50);
        return true;
    }

    /// <summary>显示/隐藏白帧。返回是否成功。</summary>
    public bool 白(bool 开)
    {
        if (_hwnd == IntPtr.Zero) return false;
        lock (_锁)
        {
            bool r = ShowWindow(_hwnd, 开 ? 5 : 0);   // 5 = SW_SHOW, 0 = SW_HIDE
            if (!r && 开) { /* ShowWindow 返回的是“之前是否可见”，不是失败 */ }
            return true;
        }
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        PostQuitMessage(0);
    }
}
