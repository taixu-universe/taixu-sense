using System;

namespace 感官;

/// <summary>
/// 预算：感知这一路的资源上限。
///
/// 规则只有一条：**每加一路机制，从余量里扣；扣完为止。**
/// 不为一个功能吃掉下游——感知是给下一层供原料的，不是整机的主角。
///
/// 改这里就是改预算。四个数都是"上限"，不是"目标"。
///
/// v44.6fix G2（v44.7-merge 保留）：回读改为**统一记账**（不再只报启动估算）：
///   当前 = 色线 + 低图(回退档) + 补丁兼容 + slot0(按需) + Σ焦点凹 + 瓦片 + 段写 + NVOF 回读；
///   `报()` 打印 当前/峰值/上限（另给分项行）；凹分配器/瓦片写/焦点凹0 都喂同一计数器。
/// v44.7g2r P1（v44.7-merge 合入）：NVOF 运动底子 —— 显存加 CUDA 上下文/会话（实测增量 nvof显存MiB），
///   回读加 5,136 B/帧（32×20 float2 网格 5,120 + 16 统计 = 0.245 MiB/s @50Hz；0 大图回读）。
///   回退档（--光流=旧块流 / NVOF 不可用）两项均为 0（旧口径）。
/// </summary>
public static class 预算
{
    // ================= 上限（2026-11-27 起点） =================

    /// <summary>CPU 最多占几个核。</summary>
    public static double Cpu核 = 1.0;

    /// <summary>GPU→CPU 回读上限（MiB/s）。用户已放开：按需用，先给 256。</summary>
    public static double 回读MiBs = 256.0;

    /// <summary>显存上限（MiB）。</summary>
    public static double 显存MiB = 256.0;

    /// <summary>
    /// 下游每秒最多吃多少个数（2026-11-28 用户批准：8000 → 50000 = 1000 字段 @50 Hz）。
    /// 这是**纪律线**（每字段必须有消费方），不是带宽上限——感知层只负责供原料。
    /// </summary>
    public static double 下游字段每秒 = 50000.0;

    // ================= 当前用量（G2 分项） =================

    /// <summary>当前回读（MiB/s）= 分项之和。</summary>
    public static double 当前回读MiBs;

    /// <summary>自启动以来回读峰值（MiB/s）。</summary>
    public static double 峰值回读MiBs;

    /// <summary>当前显存（MiB）。</summary>
    public static double 当前显存MiB;

    /// <summary>当前下游摄入（数/秒）。</summary>
    public static double 当前字段每秒;

    /// <summary>当前槽字段数（启动时定）。</summary>
    public static int 当前字段数;

    /// <summary>当前槽率 Hz（启动时定）。</summary>
    public static int 当前槽率;

    /// <summary>色线回读（320×200×16B×槽率；v44 M1 B3 低图由色线 A 派生，不再单独回读）。</summary>
    public static double 色线MiBs;

    /// <summary>低图独立回读（仅 --低图=独立 回退档；320×200×4B×槽率）。</summary>
    public static double 低图回退MiBs;

    /// <summary>Patch2 兼容档回读（256²×16B×10Hz=10.0；仅 --patch2=兼容）。</summary>
    public static double 补丁兼容MiBs;

    /// <summary>Patch3 焦点槽0（256²×4B×10Hz=2.5；A6 静止跳过，有帧抓取后 250ms 内计）。</summary>
    public static double slot0MiBs;

    /// <summary>Σ焦点凹（w·h·4B·刷新Hz；由凹分配器每拍喂）。</summary>
    public static double 凹MiBs;

    /// <summary>瓦片（1280×800×4B×10Hz=39.06；仅瓦片模式）。</summary>
    public static double 瓦片MiBs;

    /// <summary>段写（Flow2 v3 5,248B×50Hz + Chg2 20,672B×50Hz；稳态段写口径）。</summary>
    public static double 段写MiBs;

    /// <summary>v44.7g2r P1：NVOF 回读（5,136 B/帧 = 5,120 网格 + 16 统计；0.245 MiB/s @50Hz）。</summary>
    public static double 光流回读MiBs;

    /// <summary>v44.7g2r P1：NVOF 实测显存增量（MiB；0 = 回退档/未启用）。</summary>
    public static double Nvof显存MiB;

    static long _slot0最后活动 = long.MinValue / 2;

    /// <summary>下游上限折成的字段数（= 下游字段每秒 / 槽率，50 Hz 时 1000）。</summary>
    public static int 上限字段数 => 当前槽率 > 0 ? (int)Math.Floor(下游字段每秒 / 当前槽率) : 0;

    /// <summary>启动时算一次：建立上限与各常驻分项（凹/瓦片/光流回读由运行时或启动参数喂，初始 0）。
    /// v44.7-merge = v44.6fix G2 统一记账 + v44.7g2r P1 NVOF 显存/回读参数（回退档后两项传 0/deafult）。</summary>
    public static void 算(int 槽率, int 字段数, bool HDR = false, bool 低图独立 = false, bool 补丁兼容 = true, bool 补丁关 = false,
        bool nvof = false, double nvof显存MiB = 0, double nvof回读MiBs = 0)
    {
        色线MiBs = 320.0 * 200.0 * 16.0 * 槽率 / (1024.0 * 1024.0);              // 48.828 @50Hz
        低图回退MiBs = 低图独立 ? 320.0 * 200.0 * 4.0 * 槽率 / (1024.0 * 1024.0) : 0;   // 12.207（仅回退档）
        补丁兼容MiBs = 补丁兼容 ? 256.0 * 256.0 * 16.0 * 10.0 / (1024.0 * 1024.0) : 0;  // 10.0
        段写MiBs = (5248.0 * 槽率 + 20672.0 * 槽率) / (1024.0 * 1024.0);           // Flow2 v3 0.25 + Chg2 0.99
        光流回读MiBs = nvof ? Math.Max(0.0, nvof回读MiBs) : 0;                    // P1：5,136B×50Hz ≈ 0.245
        凹MiBs = 0; 瓦片MiBs = 0; slot0MiBs = 0;
        _slot0最后活动 = long.MinValue / 2;   // 启动未抓 slot0 → 0（有帧后由 记槽0活动 开计）
        当前字段每秒 = 字段数 * (double)槽率;
        当前字段数 = 字段数;
        当前槽率 = 槽率;
        当前显存MiB = (HDR ? 32.5 : 16.0) + (nvof ? Math.Max(0.0, nvof显存MiB) : 0);   // v41/HDR 32.5；P1 NVOF 实测增量另加
        Nvof显存MiB = nvof ? Math.Max(0.0, nvof显存MiB) : 0;
        更新();
        峰值回读MiBs = 当前回读MiBs;
    }

    /// <summary>凹分配器每拍喂 Σ凹（MiB/s）。</summary>
    public static void 记凹(double mib) { 凹MiBs = Math.Max(0.0, mib); 更新(); }

    /// <summary>瓦片模式开/关（MiB/s）。</summary>
    public static void 记瓦片(bool 开) { 瓦片MiBs = 开 ? 1280.0 * 800.0 * 4.0 * 10.0 / (1024.0 * 1024.0) : 0; 更新(); }

    /// <summary>焦点槽0 每次实际抓取/写入时调用（A6 静止跳过 → 250ms 后自动归 0）。</summary>
    public static void 记槽0活动() { _slot0最后活动 = Environment.TickCount64; 更新(); }

    /// <summary>重算当前/峰值（A6 的 slot0 按需窗口在每次调用时刷新）。</summary>
    public static void 更新()
    {
        double 活 = (Environment.TickCount64 - _slot0最后活动 <= 250) ? 256.0 * 256.0 * 4.0 * 10.0 / (1024.0 * 1024.0) : 0;
        if (活 > 0) slot0MiBs = 活; else if (slot0MiBs > 0) slot0MiBs = 0;
        当前回读MiBs = 色线MiBs + 低图回退MiBs + 补丁兼容MiBs + slot0MiBs + 凹MiBs + 瓦片MiBs + 段写MiBs + 光流回读MiBs;
        if (当前回读MiBs > 峰值回读MiBs) 峰值回读MiBs = 当前回读MiBs;
        if (当前槽率 > 0) 当前字段每秒 = 当前字段数 * (double)当前槽率;
    }

    /// <summary>一行诊断：当前/峰值/上限 + 下游字段。字段数 / 上限字段数 / 已用百分比都打出来。</summary>
    public static string 报()
    {
        更新();
        double 百分比 = 下游字段每秒 > 0 ? 当前字段每秒 / 下游字段每秒 * 100.0 : 0;
        return $"预算：CPU ≤{Cpu核:F1} 核 ｜ 回读 {当前回读MiBs:F1}/{回读MiBs:F0} MiB/s（当前/上限，峰值 {峰值回读MiBs:F1}） ｜ " +
               $"显存 {当前显存MiB:F0}/{显存MiB:F0} MiB ｜ " +
               $"下游 {当前字段数}/{上限字段数} 字段（{当前字段每秒:F0}/{下游字段每秒:F0} 数/秒，{百分比:F0}%）";
    }

    /// <summary>回读分项（统一记账明细；G2 验收用；v44.7-merge 加 NVOF 回读一项）。</summary>
    public static string 分项()
    {
        更新();
        return $"回读分项：色线 {色线MiBs:F2} + 低图 {低图回退MiBs:F2} + 补丁兼容 {补丁兼容MiBs:F2} + slot0 {slot0MiBs:F2} + Σ凹 {凹MiBs:F2} + 瓦片 {瓦片MiBs:F2} + 段写 {段写MiBs:F2} + 光流回读 {光流回读MiBs:F2} = {当前回读MiBs:F2} MiB/s（峰值 {峰值回读MiBs:F2}/{回读MiBs:F0}）";
    }

    /// <summary>超了哪几项（空串 = 没超）。</summary>
    public static string 超了()
    {
        var s = "";
        if (当前回读MiBs > 回读MiBs) s += "回读 ";
        if (当前显存MiB > 显存MiB) s += "显存 ";
        if (当前字段每秒 > 下游字段每秒) s += "下游 ";
        return s;
    }
}
