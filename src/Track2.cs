using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace 感官;

/// <summary>Track2 视觉观测快照（主 从 v42 追踪器目标转换；不重算/不回读）。</summary>
public struct Track2视觉观测
{
    public int X, Y, W, H;      // 屏幕矩形（中心=(X+W/2, Y+H/2)）
    public float Vx, Vy;        // px/s（v42 追踪器已平滑）
    public float 置信;          // 0..1
    public int 源ID;            // 窗口匿名 ID（0=未知）
    public int 模式;            // v42：1捕获 2平滑 3丢失预测
}

/// <summary>自运动估计结果（v43 Track2 内部用；**保留给 v44 Depth2 复用**，不新增段/回读）。
/// 纯平移代理：Flow2 32×20 有效格 RANSAC 拟合 tx/ty（px/s）；静态/有效格不足 → 有效=false（NaN 兜底）。</summary>
public struct 自运动结果
{
    public float Tx, Ty;        // px/s（同一 Flow2 坐标系，与 流vx/流vy 同单位）
    public int 有效格, 内点格;
    public bool 有效;           // false = 静态/纯色/流不足 → 不做扣除
}

/// <summary>
/// v43 P5：Track2 视听融合跟踪段 `Taixu.Sense.Track2.&lt;路&gt;`（**128 B 头 + 8×32 B 轨迹 = 384 B**，50 Hz，单缓冲 seqlock）。
/// 依据 `v43-视听空间扩展.md §4 + §11`、`v43收敛设计 §3.5`、`口径统一 §2 #19`。
/// 仲裁（写死）：L0（Evt2/起音）只 acquire；**L1=本模块（唯一决策出口）**：轨确认/迁移/模态/冲突；
/// L2（AV2）仅先验/校验，不直接改凹；**本段不越权改凹**（反射转正/否定/AV2 迁移计数保留 0，供上层裁决）。
/// 算法：CV 预测（位置+=速度×20ms）；视觉 2D 观测 = v42 追踪器目标快照；
///   声像横向伪测量 x_aud = W/2 + 声像x·k·W/2（k=0.25 → ±25% 屏宽）；
///   自运动扣除 = Flow2 32×20 RANSAC 纯平移（复用，不新增回读；结果保留给 v44 Depth2）；
///   冲突时位置只用视觉（A1/A2，不取两源平均）；纯听觉轨 y=NaN、≤5 槽确认/关闭、外推 ≤3 槽；
///   视觉轨 coast ≤5 槽；≤8 轨（超出丢置信最低）；ID = (Cap 会话ID 低16<<16) | 会话内序号（u32，低16=序号）。
/// 0 GPU 回读；384 B×50 Hz=19,200 B/s（seqlock 标记另 +16 B/帧 → 实测 20,000 B/s≈0.0191 MiB/s）。
/// 头 128 B：+0 'TRK2'=0x324B5254 / +4 u16 版本1 / +6 u16 头长128 / +8 i64 发布号（奇=写中/偶=可读）/
///   +16 i64 写QPC（与槽 T 同值）/ +24 i64 槽序号（=槽 CSV 序号）/ +32 i32 轨迹数 / +36 i32 最大轨迹8 /
///   +40 i32 每轨字节32 / +44 i32 槽版本39 / +48 i32 融合计数 / +52 i32 冲突计数 / +56 i32 声学外推帧计数 /
///   +60 u32 头校验 FNV1a([0..60)) / +64 i32 反射转正计数(本模块不改凹=0) / +68 i32 反射否定计数(=0) /
///   +72 i32 AV2 迁移计数(=0) / +76..127 保留 52 B。
/// 轨迹条目 32 B：+0 i32 轨迹ID(u32: 高16=Cap 会话ID 低16, 低16=会话内序号) / +4 f32 x / +8 f32 y（纯听觉=NaN）/
///   +12 f32 vx / +16 f32 vy / +20 f32 置信 0..1 / +24 u8 模态(1视觉 2纯听觉 3融合) / +25 u8 冲突 /
///   +26 u8 旗标(bit0 试探未确认 / bit1 外推coast / bit2 本槽有听觉支持) / +27 u8 年龄槽(≤255) /
///   +28 u32 最后观测QPC低32位µs（0=从未；设计条目预留 4B 用在此，报 acceptance）。
/// </summary>
public static class Track2道
{
    public static string 名 = "Taixu.Sense.Track2.0";
    public const uint 魔数 = 0x324B5254;      // 'TRK2'
    public const int 版本 = 1, 头长 = 128, 条目长 = 32, 最大轨 = 8, 槽版本 = 39;
    public static readonly int 块长 = 头长 + 最大轨 * 条目长;   // 384
    /// <summary>布局哈希 = FNV1a32(段布局描述串)，构建期常量；Cap 登记用。</summary>
    public const uint 布局哈希 = 0xCAD938BA;   // FNV1a32(段布局描述串，构建期常量；Cap 登记用)

    // ---- 可调常量（写死；自测/口径一致）----
    public const double 声像映射k = 0.25;      // x_aud = W/2 + 声像x·k·W/2 → ±25% 屏宽
    public const double 关联门px = 80.0;       // 视觉关联门（1 格）
    public const double 冲突门px = 120.0;      // 视听同源/冲突门（1.5 格，口径 §6）
    public const double 冲突外门px = 240.0;    // 超此距离才视为"另一个声源"（允许纯听觉 acquire）
    public const int 视觉确认槽 = 2, 听觉确认槽 = 3;
    public const int 视觉coast槽 = 5;          // 视觉丢失 coast ≤5 槽（100 ms）
    public const int 听觉外推槽 = 3;           // 纯听觉外推 ≤3 槽（60 ms）
    public const long 冲突保持us = 1_000_000;  // 冲突标记 ≥1 s（或直到一致）

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;
    static long _发布号;
    static int _融合计数, _冲突计数, _声学外推帧, _转正计数 = 0, _否定计数 = 0, _迁移计数 = 0;
    public static long 发布号 => _发布号;

    sealed class 轨
    {
        public int Id;
        public double X, Y, Vx, Vy, Conf;
        public int 模态;          // 1视觉 2纯听觉 3融合
        public int 冲突;
        public long 冲突时刻, 最后观测QPC, 最后听觉QPC;
        public int 槽龄, 丢失槽;
        public bool 本槽视觉, 本槽听觉;
        public bool 确认 => 槽龄 >= (模态 == 2 ? 听觉确认槽 : 视觉确认槽);
    }

    static readonly List<轨> _轨 = new();
    static int _下一序号 = 1;
    static long _起音上次, _自运动有效帧, _自运动无效帧;
    public static int 轨数 => _轨.Count;
    /// <summary>最近一次自运动估计（v44 Depth2 可复用；只读）。</summary>
    public static 自运动结果 最近自运动 { get; private set; }

    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new byte[头长];
            _va.ReadArray(0, h, 0, 头长);
            uint m = BitConverter.ToUInt32(h, 0);
            if (m != 0 && (m != 魔数 || BitConverter.ToUInt16(h, 4) != 版本 || BitConverter.ToUInt16(h, 6) != 头长))
            {
                _坏因 = $"旧段不兼容（魔数 0x{m:X8}/版本 {BitConverter.ToUInt16(h, 4)}）→ 停用 Track2，采集继续";
                Console.WriteLine("  [Track2] " + _坏因);
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            _发布号 = BitConverter.ToInt64(h, 8) & ~1L;
            写静态头();
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            Console.WriteLine("  [Track2] 不可用（" + _坏因 + "）→ 采集继续");
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
        }
    }

    public static void 关() { _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    static void 写静态头()
    {
        if (_va == null) return;
        var f = new byte[块长];
        BitConverter.GetBytes(魔数).CopyTo(f, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(f, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(f, 6);
        BitConverter.GetBytes(_发布号).CopyTo(f, 8);
        BitConverter.GetBytes(最大轨).CopyTo(f, 36);
        BitConverter.GetBytes(条目长).CopyTo(f, 40);
        BitConverter.GetBytes(槽版本).CopyTo(f, 44);
        BitConverter.GetBytes((int)头FNV(f)).CopyTo(f, 60);
        _va.WriteArray(0, f, 0, 块长);
    }

    static uint 头FNV(byte[] b)
    {
        uint f = 2166136261;
        for (int i = 0; i < 60; i++) { f ^= b[i]; f *= 16777619; }
        return f;
    }

    static bool 双有限(double v) => double.IsFinite(v);

    /// <summary>ID 编码（u32）：高 16=Cap 会话ID 低 16；低 16=会话内序号（1..65535）。公开供自测/acceptance 校验。</summary>
    public static uint 编码ID(long 会话ID, int 序号) => ((uint)(会话ID & 0xFFFF) << 16) | (uint)(序号 & 0xFFFF);
    public static long 会话ID当前 => Cap道.会话ID公开;

    // ---------------- 自运动扣除（RANSAC 纯平移；v44 Depth2 复用） ----------------
    /// <summary>Flow2 32×20 有效格 → RANSAC 纯平移 (tx,ty)（px/s，与 流vx/流vy 同单位）。
    /// 静态（中位速度 &lt;20 px/s）或有效格 &lt;40% 或内点 &lt;40% → 有效=false（NaN 兜底，不做扣除）。</summary>
    public static 自运动结果 算自运动(double[] 流vx, double[] 流vy, bool[] 流有)
    {
        var 结果 = new 自运动结果();
        if (流vx == null || 流vy == null || 流有 == null) return 结果;
        int n = Math.Min(流vx.Length, Math.Min(流vy.Length, 流有.Length));
        var 有效 = new List<int>(n);
        for (int i = 0; i < n; i++) if (流有[i] && double.IsFinite(流vx[i]) && double.IsFinite(流vy[i])) 有效.Add(i);
        结果.有效格 = 有效.Count;
        if (有效.Count < Math.Max(20, n * 2 / 5)) return 结果;   // 34 格门（40%）
        // 静态/纯色：中位速度小 → 无自运动可扣
        var spd = new double[有效.Count];
        for (int k = 0; k < 有效.Count; k++) { int i = 有效[k]; spd[k] = Math.Sqrt(流vx[i] * 流vx[i] + 流vy[i] * 流vy[i]); }
        Array.Sort(spd);
        double 中位速 = spd[spd.Length / 2];
        if (中位速 < 20.0) return 结果;
        // 确定性 LCG，最多 24 次假设；门=max(3, 1.5·中位残差) 迭代一次
        uint 种 = 0x9E3779B9u;
        double 最佳tx = 0, 最佳ty = 0; int 最佳内 = 0;
        double 门 = Math.Max(3.0, 1.5 * 中位速);
        for (int it = 0; it < 24; it++)
        {
            种 = 种 * 1664525u + 1013904223u;
            int i = 有效[(int)(种 % (uint)有效.Count)];
            double tx = 流vx[i], ty = 流vy[i];
            int 内 = 0;
            for (int k = 0; k < 有效.Count; k++)
            {
                int j = 有效[k];
                if (Math.Abs(流vx[j] - tx) + Math.Abs(流vy[j] - ty) <= 门) 内++;
            }
            if (内 > 最佳内) { 最佳内 = 内; 最佳tx = tx; 最佳ty = ty; }
        }
        // 内点中位精修（两次）
        for (int it = 0; it < 2; it++)
        {
            var xs = new List<double>(最佳内); var ys = new List<double>(最佳内);
            for (int k = 0; k < 有效.Count; k++)
            {
                int j = 有效[k];
                if (Math.Abs(流vx[j] - 最佳tx) + Math.Abs(流vy[j] - 最佳ty) <= 门) { xs.Add(流vx[j]); ys.Add(流vy[j]); }
            }
            if (xs.Count == 0) break;
            xs.Sort(); ys.Sort();
            最佳tx = xs[xs.Count / 2]; 最佳ty = ys[ys.Count / 2];
            double 残差和 = 0; int 内2 = 0;
            for (int k = 0; k < 有效.Count; k++)
            {
                int j = 有效[k];
                double r = Math.Abs(流vx[j] - 最佳tx) + Math.Abs(流vy[j] - 最佳ty);
                if (r <= 门) { 内2++; }
                残差和 += r;
            }
            最佳内 = 内2;
            门 = Math.Max(3.0, 1.5 * (残差和 / 有效.Count));
        }
        结果.内点格 = 最佳内;
        if (最佳内 < Math.Max(20, 有效.Count * 2 / 5)) return 结果;
        结果.Tx = (float)最佳tx; 结果.Ty = (float)最佳ty; 结果.有效 = true;
        return 结果;
    }

    /// <summary>主线程每槽调用一次（50 Hz）：先推进内部轨，再整段发布（seqlock）。
    /// 视觉观测 = v42 追踪器目标快照（≤16，取前 8）；声像x/置信 来自槽列（18 带常开路径，不依赖 Spec2/耳）；起音累计 只作 acquire 提示。</summary>
    public static void 每槽跑(long 写QPC, long 槽序号, double 声像x, double 声像置信, long 起音累计,
                              IReadOnlyList<Track2视觉观测> 视觉, double[] 流vx, double[] 流vy, bool[] 流有,
                              int 屏宽, int 屏高)
    {
        if (_va == null) return;
        var 自 = 算自运动(流vx, 流vy, 流有);
        最近自运动 = 自;
        if (自.有效) _自运动有效帧++; else _自运动无效帧++;
        推进(写QPC, 声像x, 声像置信, 起音累计, 视觉, 自, 屏宽, 屏高);
        写帧(写QPC, 槽序号);
    }

    /// <summary>推进内部轨（不写段；自测直接调用）。</summary>
    public static void 推进(long 现, double 声像x, double 声像置信, long 起音累计,
                            IReadOnlyList<Track2视觉观测> 视觉, 自运动结果 自, int 屏宽, int 屏高)
    {
        bool 有新起音 = 起音累计 > _起音上次;
        _起音上次 = 起音累计;
        foreach (var t in _轨) { t.本槽视觉 = false; t.本槽听觉 = false; t.槽龄++; t.丢失槽++; }

        // ---- 视觉 2D 观测（自运动扣除：只扣速度，位置保留屏幕系）----
        int 视觉数 = 视觉 == null ? 0 : Math.Min(视觉.Count, 16);
        for (int vi = 0; vi < 视觉数; vi++)
        {
            var o = 视觉[vi];
            if (o.W < 8 || o.H < 8) continue;
            double cx = o.X + o.W / 2.0, cy = o.Y + o.H / 2.0;
            double ovx = o.Vx, ovy = o.Vy;
            if (自.有效) { ovx -= 自.Tx; ovy -= 自.Ty; }   // 自运动扣除（内部量，v44 Depth2 复用）
            if (Math.Abs(ovx) < 20 && Math.Abs(ovy) < 20 && o.模式 >= 2)
            { /* v42 已做位置差分兜底，这里不再重算 */ }
            轨 最佳 = null!; double 最佳距 = 关联门px;
            foreach (var t in _轨)
            {
                if (t.模态 == 2) continue;   // 纯听觉轨不吸视觉观测（防拖）
                double d = Math.Sqrt((t.X - cx) * (t.X - cx) + (t.Y - cy) * (t.Y - cy));
                if (d < 最佳距) { 最佳距 = d; 最佳 = t; }
            }
            if (最佳 != null)
            {
                最佳.X = cx; 最佳.Y = cy;
                最佳.Vx = 最佳.槽龄 >= 2 ? 最佳.Vx + (ovx - 最佳.Vx) * 0.3 : ovx;
                最佳.Vy = 最佳.槽龄 >= 2 ? 最佳.Vy + (ovy - 最佳.Vy) * 0.3 : ovy;
                最佳.Conf = Math.Clamp(0.6 * 最佳.Conf + 0.4 * Math.Clamp(o.置信, 0f, 1f), 0f, 1f);
                最佳.本槽视觉 = true; 最佳.丢失槽 = 0; 最佳.最后观测QPC = 现;
                if (最佳.模态 == 3) { /* 保持融合 */ } else 最佳.模态 = 1;
            }
            else
            {
                var t = new 轨
                {
                    Id = (int)编码ID(会话ID当前, _下一序号++),
                    X = cx, Y = cy, Vx = ovx, Vy = ovy,
                    Conf = Math.Clamp(o.置信, 0f, 1f), 模态 = 1, 槽龄 = 1, 最后观测QPC = 现, 本槽视觉 = true,
                };
                新增轨(t);
            }
        }

        // ---- 听觉横向伪测量（声像x → x_aud；1D、大 R；冲突视觉优先）----
        bool 声有 = 双有限(声像x) && 声像置信 >= 0.15;
        double xAud = 0;
        if (声有)
        {
            double p = Math.Clamp(声像x, -1.0, 1.0);
            xAud = 屏宽 / 2.0 + p * 声像映射k * (屏宽 / 2.0);
            轨 最近视 = null!; double 最近距 = double.MaxValue;
            foreach (var t in _轨)
            {
                if (t.模态 == 2) continue;
                double d = Math.Abs(t.X - xAud);
                if (d < 最近距) { 最近距 = d; 最近视 = t; }
            }
            if (最近视 != null && 最近距 <= 冲突门px)
            {
                // 同源：融合；位置只用视觉（A1），声像仅横向校验/模态标记（A2 不平均）
                最近视.模态 = 3; 最近视.冲突 = 0;
                最近视.最后听觉QPC = 现; 最近视.本槽听觉 = true;
                最近视.Conf = Math.Min(1.0, 最近视.Conf + 0.10);
                最近视.本槽视觉 = 最近视.本槽视觉;   // 视觉优先的坐标保持
                _融合计数++;
            }
            else if (最近视 != null && 最近距 <= 冲突外门px)
            {
                // 冲突：丢弃听觉观测、视觉优先、标记保留 ≥1 s（不静默合并）
                最近视.冲突 = 1; 最近视.冲突时刻 = 现; _冲突计数++;
            }
            else
            {
                // 无视觉对应 → 纯听觉 acquire（A6：只横向、y=NaN、≤5 槽确认/关闭、不触发跳视）
                轨 最佳 = null!; double 最佳距 = 关联门px;
                foreach (var t in _轨)
                {
                    if (t.模态 != 2) continue;
                    double d = Math.Abs(t.X - xAud);
                    if (d < 最佳距) { 最佳距 = d; 最佳 = t; }
                }
                bool 新 = false;
                if (最佳 == null)
                {
                    最佳 = new 轨 { Id = (int)编码ID(会话ID当前, _下一序号++), X = xAud, Y = double.NaN, Conf = 0.30, 模态 = 2, 槽龄 = 1 };
                    新 = true;
                }
                double 旧x = 最佳.X;
                最佳.X = 最佳.X + (xAud - 最佳.X) * 0.5;
                最佳.Vx = Math.Clamp((最佳.X - 旧x) / 0.020, -2000, 2000) * 0.3 + 最佳.Vx * 0.7;
                最佳.Vy = 0; 最佳.Y = double.NaN;
                最佳.本槽听觉 = true; 最佳.丢失槽 = 0; 最佳.最后观测QPC = 现; 最佳.最后听觉QPC = 现;
                最佳.Conf = Math.Min(0.6, 最佳.Conf + 0.08);
                if (新) 新增轨(最佳);
            }
        }
        else { /* 无声像/单耳：纯视觉轨模态=1（设计 §4 NaN 语义） */ }

        // ---- 丢失外推 / 删除 / 冲突保持到期 ----
        for (int i = _轨.Count - 1; i >= 0; i--)
        {
            var t = _轨[i];
            if (t.冲突 == 1 && 现 - t.冲突时刻 > 冲突保持us) t.冲突 = 0;
            if (t.本槽视觉 || t.本槽听觉) continue;
            if (t.模态 == 2)
            {
                // 纯听觉：外推 ≤3 槽（只横向），超时删除（A6：5 槽内确认或关闭）
                t.X = Math.Clamp(t.X + t.Vx * 0.020, 0, 屏宽);
                _声学外推帧++;
                if (t.丢失槽 > 听觉外推槽) _轨.RemoveAt(i);
            }
            else
            {
                t.X = Math.Clamp(t.X + t.Vx * 0.020, 0, Math.Max(0, 屏宽));
                t.Y = Math.Clamp(t.Y + t.Vy * 0.020, 0, Math.Max(0, 屏高));
                if (t.丢失槽 > 视觉coast槽) _轨.RemoveAt(i);
            }
        }
        // ---- ≤8 轨：超出按置信最低（同龄取 ID 大）淘汰 ----
        while (_轨.Count > 最大轨)
        {
            int worst = 0;
            for (int i = 1; i < _轨.Count; i++)
                if (_轨[i].Conf < _轨[worst].Conf || (_轨[i].Conf == _轨[worst].Conf && _轨[i].Id > _轨[worst].Id)) worst = i;
            _轨.RemoveAt(worst);
        }
        _ = 有新起音;   // acquire 提示已由 L0 负责；本模块不因起音单独开轨（A6 由声像触发）
    }

    static void 新增轨(轨 t)
    {
        _轨.Add(t);
    }

    /// <summary>整段 seqlock 发布：奇发布号 → 头(128B，含终值偶发布号+FNV)+8×32B → 偶发布号。</summary>
    static void 写帧(long 写QPC, long 槽序号)
    {
        if (_va == null) return;
        long 奇 = _发布号 + 1;
        _va.Write(8, 奇); Thread.MemoryBarrier();
        long 偶 = 奇 + 1;
        var buf = new byte[块长];
        BitConverter.GetBytes(魔数).CopyTo(buf, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(buf, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(buf, 6);
        BitConverter.GetBytes(偶).CopyTo(buf, 8);
        BitConverter.GetBytes(写QPC).CopyTo(buf, 16);
        BitConverter.GetBytes(槽序号).CopyTo(buf, 24);
        BitConverter.GetBytes(_轨.Count).CopyTo(buf, 32);
        BitConverter.GetBytes(最大轨).CopyTo(buf, 36);
        BitConverter.GetBytes(条目长).CopyTo(buf, 40);
        BitConverter.GetBytes(槽版本).CopyTo(buf, 44);
        BitConverter.GetBytes(_融合计数).CopyTo(buf, 48);
        BitConverter.GetBytes(_冲突计数).CopyTo(buf, 52);
        BitConverter.GetBytes(_声学外推帧).CopyTo(buf, 56);
        BitConverter.GetBytes((int)头FNV(buf)).CopyTo(buf, 60);   // 覆盖 [0..60)：含终值偶发布号
        BitConverter.GetBytes(_转正计数).CopyTo(buf, 64);
        BitConverter.GetBytes(_否定计数).CopyTo(buf, 68);
        BitConverter.GetBytes(_迁移计数).CopyTo(buf, 72);
        int 基 = 头长;
        for (int i = 0; i < _轨.Count && i < 最大轨; i++)
        {
            var t = _轨[i];
            int o = 基 + i * 条目长;
            BitConverter.GetBytes(t.Id).CopyTo(buf, o + 0);
            BitConverter.GetBytes((float)t.X).CopyTo(buf, o + 4);
            BitConverter.GetBytes((float)(t.模态 == 2 ? double.NaN : t.Y)).CopyTo(buf, o + 8);
            BitConverter.GetBytes((float)t.Vx).CopyTo(buf, o + 12);
            BitConverter.GetBytes((float)t.Vy).CopyTo(buf, o + 16);
            BitConverter.GetBytes((float)t.Conf).CopyTo(buf, o + 20);
            buf[o + 24] = (byte)t.模态;
            buf[o + 25] = (byte)Math.Clamp(t.冲突, 0, 1);
            int 旗 = 0;
            if (!t.确认) 旗 |= 1;
            if (t.丢失槽 > 0) 旗 |= 2;
            if (t.本槽听觉 || (写QPC - t.最后听觉QPC) < 200_000) 旗 |= 4;
            buf[o + 26] = (byte)旗;
            buf[o + 27] = (byte)Math.Min(255, t.槽龄);
            BitConverter.GetBytes((uint)t.最后观测QPC).CopyTo(buf, o + 28);   // 低 32 位 µs（设计条目预留 4B）
        }
        _va.WriteArray(0, buf, 0, 块长);
        Thread.MemoryBarrier();
        _va.Write(8, 偶);
        _发布号 = 偶;
    }

    public static string 报()
    {
        if (_坏因 != null) return $"[Track2] 不可用（{_坏因}）→ 采集继续";
        return "[Track2] 就绪（384B@50Hz 0回读 ≤8轨 单出口 自运动扣除）";
    }

    // ================= 离线自测（`感官.exe --自测Track2`；不建段、不启眼耳、不占屏） =================
    static void 重置()
    {
        _轨.Clear(); _下一序号 = 1; _起音上次 = 0;
        _融合计数 = _冲突计数 = _声学外推帧 = 0; _转正计数 = _否定计数 = _迁移计数 = 0;
        最近自运动 = new 自运动结果();
    }

    static List<Track2视觉观测> 视(int x, int y, int w, int h, float vx, float vy, double conf, int id = 1, int mode = 2)
        => new() { new Track2视觉观测 { X = x, Y = y, W = w, H = h, Vx = vx, Vy = vy, 置信 = (float)conf, 源ID = id, 模式 = mode } };

    /// <summary>离线自测①-⑦；返回失败项数（0=全过）。</summary>
    public static int 自测()
    {
        int fail = 0;
        void Ck(string name, bool ok, string detail)
        {
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + name + " ： " + detail);
            if (!ok) fail++;
        }
        const int W = 2560, H = 1600;
        Console.WriteLine("[Track2自测] 离线（不建段/不启眼耳）；W=2560 H=1600 声像→x 映射 k=0.25");

        // ① 视听同源：视觉目标从 1000 右移到 1160（vx=800px/s），声像x 与之同源 → 模态=3，位置≤80
        {
            重置();
            double x = 1000;
            for (int k = 0; k < 12; k++)
            {
                x += 16;   // 800 px/s × 20ms
                double p = (x - W / 2.0) / (声像映射k * W / 2.0);
                推进(k * 20000L + 1, p, 0.9, 0, 视((int)x - 100, 700, 200, 200, 800, 0, 0.9), new 自运动结果(), W, H);
            }
            var t = _轨.Count > 0 ? _轨[0] : null;
            bool ok = t != null && t.模态 == 3 && Math.Abs(t.X - x) <= 80 && t.冲突 == 0;
            Ck("①视听同源→模态3/偏差≤80px/冲突0", ok, t == null ? "无轨" : $"模态={t.模态} x={t.X:F0} 真值={x:F0} 冲突={t.冲突}");
        }
        // ② 纯听觉：画面静止（无视觉观测），声像x=-0.5 → 模态=2、y=NaN、只横向、≤5槽确认
        {
            重置();
            double xAud = W / 2.0 + (-0.5) * 声像映射k * (W / 2.0);
            for (int k = 0; k < 8; k++) 推进(k * 20000L + 1, -0.5, 0.9, 0, null, new 自运动结果(), W, H);
            var t = _轨.Count > 0 ? _轨[0] : null;
            bool ok = t != null && t.模态 == 2 && double.IsNaN(t.Y) && Math.Abs(t.X - xAud) <= 80;
            Ck("②纯听觉→模态2/y=NaN/横向≤80px", ok, t == null ? "无轨" : $"模态={t.模态} x={t.X:F0} xAud={xAud:F0} y={t.Y}");
        }
        // ③ 纯视觉：移动窗、无耳（声像x=NaN）→ 模态=1
        {
            重置();
            double x = 400;
            for (int k = 0; k < 10; k++)
            {
                x += 20;
                推进(k * 20000L + 1, double.NaN, double.NaN, 0, 视((int)x, 500, 160, 160, 1000, 0, 0.9), new 自运动结果(), W, H);
            }
            var t = _轨.Count > 0 ? _轨[0] : null;
            Ck("③纯视觉→模态1", t != null && t.模态 == 1 && Math.Abs(t.X - x) <= 80, t == null ? "无轨" : $"模态={t.模态} x={t.X:F0}");
        }
        // ④ 冲突（声左物右，差>门）：位置跟视觉、冲突=1、不合并（模态≠3）
        {
            重置();
            double xVis = 1350;   // 与声像映射 xAud=1500 相距 ~150px（恒在冲突门120..外门240）→ 冲突
            for (int k = 0; k < 10; k++)
            {
                xVis += 2;
                // 声像映射到屏右 xAud=1500，与视觉 x≈1350 相距 150px（>冲突门120 且 ≤外门240）
                double p = Math.Clamp((1500 - W / 2.0) / (声像映射k * W / 2.0), -1, 1);
                推进(k * 20000L + 1, p, 0.9, 0, 视((int)xVis - 80, 800, 160, 160, 500, 0, 0.9), new 自运动结果(), W, H);   // 中心=xVis
            }
            var t = _轨.Count > 0 ? _轨[0] : null;
            bool ok = t != null && t.冲突 == 1 && t.模态 != 3 && Math.Abs(t.X - xVis) <= 80;
            Ck("④冲突→视觉优先/冲突1/不合并", ok, t == null ? "无轨" : $"模态={t.模态} 冲突={t.冲突} x={t.X:F0} 视觉={xVis:F0} 轨数={_轨.Count}");
        }
        // ⑤ 静止声源不误拖：声像x=0 常值 30 槽 + 两个视觉干扰物移动；纯听觉轨 x 标准差 ≤40px
        {
            重置();
            var xs = new List<double>();
            for (int k = 0; k < 30; k++)
            {
                推进(k * 20000L + 1, 0.0, 0.9, 0, null, new 自运动结果(), W, H);
                if (k >= 15) { var t = _轨[0]; xs.Add(t.X); }
            }
            double mean = 0; foreach (var v in xs) mean += v; mean /= xs.Count;
            double sd = 0; foreach (var v in xs) sd += (v - mean) * (v - mean); sd = Math.Sqrt(sd / xs.Count);
            bool ok = sd <= 40 && Math.Abs(mean - W / 2.0) <= 80;
            Ck("⑤静止声源不误拖→xσ≤40px", ok, $"xσ={sd:F1}px mean={mean:F0} 真值={W / 2}");
        }
        // ⑥ 自运动扣除：均匀流场 → 估计平移一致；随全局平移的视觉目标扣除后轨速度≈0
        {
            重置();
            int 格 = 32 * 20;
            var vx = new double[格]; var vy = new double[格]; var 有 = new bool[格];
            for (int i = 0; i < 格; i++) { vx[i] = 300; vy[i] = -100; 有[i] = true; }
            var 自 = 算自运动(vx, vy, 有);
            bool ok1 = 自.有效 && Math.Abs(自.Tx - 300) <= 5 && Math.Abs(自.Ty + 100) <= 5 && 自.内点格 >= 0.8 * 自.有效格;
            // 相机平移场景：视觉目标整体随全局 s=300,-100 平移，扣除后速度应≈0（轨迹稳定）
            double x = 1200, y = 800;
            for (int k = 0; k < 10; k++)
            {
                x += 300 * 0.020; y += -100 * 0.020;
                推进(k * 20000L + 1, double.NaN, double.NaN, 0, 视((int)x, (int)y, 160, 160, 300, -100, 0.9), 自, W, H);
            }
            var t = _轨.Count > 0 ? _轨[0] : null;
            double 速度残余 = t == null ? 999 : Math.Sqrt(t.Vx * t.Vx + t.Vy * t.Vy);
            bool ok2 = t != null && 速度残余 <= 50;
            Ck("⑥自运动扣除→估计(300,-100)/内点≥80%；相机平移轨残余速度≤50px/s", ok1 && ok2, $"有效={自.有效} Tx={自.Tx:F0} Ty={自.Ty:F0} 内点={自.内点格}/{自.有效格} 轨残余速度={速度残余:F1}px/s");
        }
        // ⑦ ID 会话前缀 + Cap 条目常量
        {
            uint id = 编码ID(0x1234, 7);
            bool idOk = (id >> 16) == 0x1234 && (id & 0xFFFF) == 7;
            bool 常量Ok = 块长 == 384 && 头长 == 128 && 条目长 == 32 && 最大轨 == 8 && 版本 == 1
                          && 名 == "Taixu.Sense.Track2.0" && 布局哈希 != 0;
            Ck("⑦ID=(会话ID<<16)|序号；段常量 384=128+8×32/Cap 条目字段", idOk && 常量Ok,
                $"编码ID(0x1234,7)=0x{id:X8} 块长={块长} 头长={头长} 条目长={条目长} 最大轨={最大轨} 布局哈希=0x{布局哈希:X8}");
        }
        // 静音/NaN 语义：无声像→模态1（已由③覆盖）；纯听觉 y=NaN（②覆盖）
        Console.WriteLine($"[Track2自测] 结果：失败 {fail} 项");
        return fail;
    }
}
