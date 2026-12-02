using System;
using System.Collections.Generic;
using System.Globalization;

namespace 感官;

/// <summary>
/// v42 P3 多凹分配器（100 ms 拍 + 联合触发插队）：候选 → 打分/滞回/预算 → 焦点槽 1..7 的 1:1 凹。
/// 纪律：
///   · **只写 Patch3 焦点槽 1..7/瓦片槽**；槽 0 = 视点凹由主循环直接写，分配器不碰（K_max 含视点凹0 → 候选 ≤ K_max−1）。
///   · 不伪造：候选来自 Fov 请求（R）/窗口表（W）/变化图 top-k（C，P6 接）/注意力（A，P6 接）；没有候选就不开凹。
///   · 槽里不等待凹：每个凹按自己的刷新率（50/10/5/1 Hz）到期才抓一次；不刷新时发布号/写QPC 停（S1 语义，读者算 stale）。
///   · 打分 = wA·A+wC·C+wW·W+wR·R+wR2·R2+wP·P − wIOR·IOR − wO·Overlap（wO=0.5·wIOR 派生）。
///   · 滞回：新增要连续 2 拍出现；删除要连续 3 拍缺失；位置死区 8 px（移动 ≥8 px 当拍强制刷新一次并凹序号+1）；
///     关凹后同区（IoU>0.3）250 ms 冷却。
///   · 预算：常态硬上限 180 MiB/s（Ctl2 可调 1..256）；B_free = 预算 − 固定层 50.31 − Patch2 兼容 10.00。
///     口径注释：50.31=固定层回读（色线 48.828+Flow2 段写 0.25+Chg2 段写 0.986+NVOF 回读 0.245；v44 低图派生不再单独回读）；
///     10.00=Patch2 兼容预留；119.69=B_free=180−50.31−10.00；256=突发顶。
///     v44.6fix G2：Σ凹 回读喂 预算.记凹（统一记账：色线+slot0+Σ凹+瓦片+段写）。
///     v44.7-merge：固定层加 v44.7g2r P1 的 NVOF 回读 0.245（5,136B/帧@50Hz），与 预算.分项 同口径。
///   · **事件插队必须绕过 100ms 拍**（P7 AV 触发）：事件路径独立于分配器拍，直接标记"下一槽开凹"；
///     延迟目标：事件路径 P50/P95（P95≤60ms），常规拍路径 P50≤100ms、P95≤120ms（拍100ms+处理≤20ms）。
///     超预算降级序列：凹刷新 10→5→1 Hz → 尺寸 256²→256×48→64² → 丢弃最低分；瓦片不在 P3 运行范围。
///   · 任意 w×h ≤256²：按面积计预算 cost = w·h·4 B × 刷新Hz；抓取用 眼.抓凹（1:1 BGRA8 纯格式转换）。
/// 职责边界（外部审查）：**分配器只决定"开几个/多大/预算/刷新率"；追踪器只维护"每个凹跟谁"**；分配器不得直接改追踪目标。
/// </summary>
public static class 凹分配器
{
    public const int 拍ms = 100;
    public const int 最大候选 = 7;              // K_max−1（视点凹0 恒占槽0）
    public const double 固定层MiBs = 50.31;     // v44.7-merge：v44.6fix G2 固定层 50.06（色线 48.828 + Flow2 段写 0.25 + Chg2 段写 0.986）+ P1 NVOF 回读 0.245（v43 低图 12.207 已删，不再扣）
    public const double Patch2兼容MiBs = 10.00; // Patch2 视点凹0 float@10Hz（双写保留一版）
    public const int 位置死区px = 8;
    public const int 新增拍数 = 2;
    public const int 删除拍数 = 3;
    public const int 冷却ms = 250;
    public const double 合并IoU = 0.6, 冷却IoU = 0.3;

    /// <summary>一个候选/已选凹（屏幕物理像素矩形；w,h ≤256）。</summary>
    sealed class 凹
    {
        public int x, y, w, h;
        public int 原因码;      // 2注意力 3变化图 4窗口表 5凹请求（6控制 7瓦片 8视听联合）
        public int 窗口ID = 0;  // P5 Win2 前：0=桌面级（-2147483648=无归属）
        public int 窗口内x, 窗口内y, 交集千分比 = 1000;
        public double 分数;
        public int 凹级;        // 0=64² 1=256×48 2=≤256²
        public int 刷新Hz = 10;
        public int 降级原因;    // 0无 1刷新降档 2尺寸降档
        public long 凹序号;
        public int 目标ID;      // P4：P3=0
        public int 模式;        // P4：P3=0
        public float 速度x, 速度y, 追踪质量 = float.NaN;
        public long 下次到期;
        public int 缺拍;
        public long 键;         // 候选稳定身份（Fov 请求号/窗口序号/追踪目标ID）——移动目标靠它过滞回
        // v42 P7 事件插队（原因码=8 视听联合）：绕过 100ms 拍，下一槽直接开凹；由追踪器接管
        public bool 是事件凹;
        public long 事件起音QPC, 事件变化QPC, 事件插入QPC;
        public float AV2r = float.NaN;
        public bool 已记日志;
        public int 槽;          // 1..7
        public long 最后写帧槽号 = -1;   // v44.2e R2b：最近一次写 Patch3 时的帧槽号（同槽窗判定）
        public byte[] 像素 = Array.Empty<byte>();
        public int 上次x = int.MinValue, 上次y = int.MinValue;
    }

    static readonly List<凹> 候选 = new();
    static readonly 凹?[] 槽 = new 凹?[最大候选 + 1];   // 下标 1..7；槽0 保留给视点凹（不碰）
    static readonly Dictionary<long, int> 待新增 = new();
    static readonly List<(int x, int y, int w, int h, long t)> 冷却 = new();
    static 眼? _眼;              // 抓取用（主 在 建 时注入）
    static long 凹序号计;
    static long 下次拍;
    static long 上一拍;
    static bool 已建;
    public static double 预算MiBs = 180;
    public static double 已用MiBs;
    public static int 开凹数, 本拍丢弃, 降级次数, 合并次数;
    static int 上次总凹数 = -1, 上次总字节 = -1, 上次丢弃 = -1;
    // v42 P7：事件插队（独立于 100ms 拍；最高优先级，不破坏 K_max/预算——先踢最低分非事件凹）
    static 凹? 待事件凹;
    public static long AV事件数, AV开凹数, AV丢弃数;
    static readonly List<double> AV延迟ms = new();
    static (int x, int y, int w, int h, long t) 上次事件区;
    static int 诊断拍计数;
    public static string 最近诊断 = "";

    public static void 建(眼 眼实例)
    {
        if (已建) return;
        _眼 = 眼实例;
        已建 = true;
        预算MiBs = Math.Clamp(Ctl2.预算, 1, 256);
        long 今 = 钟.微秒();
        下次拍 = 今; 上一拍 = 今;
        Console.WriteLine(报());
    }

    /// <summary>v42 P7 事件插队：主 检测到 AV 关联后直接调用（**绕过 100ms 拍**）；下一槽立即开 1:1 凹（原因码=8），
    /// 由追踪器接管；若槽满先踢最低分非事件凹；事件凹分数=999，不参与常规淘汰（插入后 1s 内豁免缺失淘汰）。</summary>
    public static void 事件开凹(int x, int y, int w, int h, long 起音QPC, long 变化QPC, float av2r)
    {
        var (bx, by, bw, bh) = 定尺寸(x, y, w, h, -1);
        待事件凹 = new 凹
        {
            x = bx, y = by, w = bw, h = bh, 原因码 = 8, 分数 = 999, 凹级 = 尺寸档(bw, bh),
            刷新Hz = Math.Max(20, 100), 目标ID = 0, 模式 = 0, 速度x = 0, 速度y = 0, 追踪质量 = float.NaN,
            是事件凹 = true, 事件起音QPC = 起音QPC, 事件变化QPC = 变化QPC, 事件插入QPC = 钟.微秒(), AV2r = av2r,
            下次到期 = 0,
        };
    }

    /// <summary>v42 P7 结束行统计：事件数/开凹数/丢弃数 + 起音→开凹延迟 P50/P95（ms）。</summary>
    /// <summary>v43 P2/v44.2e：Evt2 事件查 Patch3 槽引用（E5）。规则（R2b）：
    ///   ① 候选 = 焦点槽0（仅当 槽0有效：出过凹且本槽刚写）+ 追踪槽 1..7；各自算 ∩/ROI ≥0.8 的覆盖；
    ///   ② 同槽候选 = 槽0 + `最后写帧槽号 == 当前槽号` 的追踪槽；同槽取覆盖最大者；
    ///   ③ 同槽覆盖 ≥ 异步覆盖 − 0.02 即取同槽；同槽无 ≥0.8 才回退异步；都没有返回 false（条目写 −1）。
    /// 只读查询，不改变分配器状态。</summary>
    public static bool 查槽引用(int x, int y, int w, int h, long 当前槽号, bool 槽0有效, double 槽0占比, out int 槽号, out int 路号)
    {
        槽号 = -1; 路号 = -1;
        if (w <= 0 || h <= 0) return false;
        double 面积 = (double)w * h;
        double 门槛 = 0.8 - 1e-9;
        double 同槽最佳 = 0; int 同槽槽 = -1;
        double 异步最佳 = 0; int 异步槽 = -1;
        if (槽0有效 && 槽0占比 >= 门槛) { 同槽最佳 = 槽0占比; 同槽槽 = 0; }
        for (int s = 1; s <= 最大候选; s++)
        {
            var a = 槽[s];
            if (a == null) continue;
            double ix = Math.Max(0, Math.Min(x + w, a.x + a.w) - Math.Max(x, a.x));
            double iy = Math.Max(0, Math.Min(y + h, a.y + a.h) - Math.Max(y, a.y));
            double 占 = ix * iy / 面积;
            if (占 < 门槛) continue;
            if (a.最后写帧槽号 == 当前槽号)
            {
                if (占 > 同槽最佳) { 同槽最佳 = 占; 同槽槽 = s; }
            }
            else if (占 > 异步最佳) { 异步最佳 = 占; 异步槽 = s; }
        }
        if (同槽槽 >= 0 && (异步槽 < 0 || 同槽最佳 >= 异步最佳 - 0.02))
        { 槽号 = 同槽槽; 路号 = 0; return true; }
        if (异步槽 >= 0) { 槽号 = 异步槽; 路号 = 0; return true; }
        return false;
    }

    /// <summary>v44.2e R2b 自测（测试入口，不改运行态）：构造 槽0+追踪槽1 同覆盖、仅异步槽、无覆盖三种场景。</summary>
    public static int 自测查槽引用()
    {
        var 原 = (凹?[])槽.Clone();
        int 失败 = 0;
        void 查(string 名, bool 槽0有效, double 槽0覆盖, int s1槽号, int 期望槽, double 期望覆盖)
        {
            槽[1] = s1槽号 >= 0 ? new 凹 { x = 100, y = 100, w = 50, h = 50, 最后写帧槽号 = s1槽号 } : null;
            bool 有 = 查槽引用(100, 100, 50, 50, 10, 槽0有效, 槽0覆盖, out int 得槽, out int 路);
            double 得覆盖 = -1;
            if (有 && 得槽 == 0) 得覆盖 = 槽0覆盖;
            else if (有 && 得槽 == 1) 得覆盖 = 1.0;   // 构造为完全覆盖
            bool ok = (期望槽 < 0) ? (!有) : (有 && 得槽 == 期望槽 && Math.Abs(得覆盖 - 期望覆盖) < 1e-9);
            if (!ok) 失败++;
            Console.WriteLine($"[自测R2b] {名}: 槽0有效={槽0有效} 槽0覆盖={槽0覆盖:F3} 槽1最后写帧槽号={s1槽号} → 得槽={得槽} 覆盖={(有 ? 得覆盖.ToString("F3") : "无")} 期望槽={期望槽} 期望覆盖={期望覆盖:F3} → {(ok ? "ok" : "FAIL")}");
        }
        查("A 同槽槽0(1.000)+异步槽1(0.975)", true, 1.000, 11, 0, 1.000);   // 槽1 异步（最后写 11≠当前10）
        查("B 仅异步槽1覆盖", false, 0, 11, 1, 1.0);
        查("C 无覆盖", false, 0, -1, -1, -1.0);
        for (int s = 0; s <= 最大候选; s++) 槽[s] = 原[s];
        Console.WriteLine($"[自测R2b] 结果：{(失败 == 0 ? "3/3 ok" : 失败 + " 失败")}");
        return 失败 == 0 ? 0 : 4;
    }

    public static string AV统计()
    {
        var a = AV延迟ms.ToArray();
        if (a.Length == 0) return $"AV事件：起音关联 {AV事件数} 次 ｜ 开凹 {AV开凹数} ／ 丢弃 {AV丢弃数} ｜ 延迟无样本";
        Array.Sort(a);
        double p50 = a[(int)(a.Length * 0.50)];
        double p95 = a[Math.Min(a.Length - 1, (int)Math.Ceiling(a.Length * 0.95) - 1)];
        return $"AV事件：起音关联 {AV事件数} 次 ｜ 开凹 {AV开凹数} ／ 丢弃 {AV丢弃数} ｜ 起音→开凹 P50={p50:F2}ms P95={p95:F2}ms（n={a.Length}）";
    }

    /// <summary>事件插队处理（每槽开头、拍之前）：下一槽立即落槽，不等 100ms 拍。</summary>
    static void 处理待事件(long 现)
    {
        var ev = 待事件凹;
        if (ev == null) return;
        待事件凹 = null;
        int 空槽 = -1;
        for (int s = 1; s <= 最大候选; s++) if (槽[s] == null) { 空槽 = s; break; }
        if (空槽 < 0)
        {
            // 槽满：先踢最低分**非事件**凹（事件优先级最高；不破坏 K_max/预算）
            int 最弱 = -1; double 最弱分 = double.MaxValue;
            for (int s = 1; s <= 最大候选; s++)
                if (槽[s] != null && !槽[s]!.是事件凹 && 槽[s]!.分数 < 最弱分) { 最弱分 = 槽[s]!.分数; 最弱 = s; }
            if (最弱 > 0)
            {
                冷却.Add((槽[最弱]!.x, 槽[最弱]!.y, 槽[最弱]!.w, 槽[最弱]!.h, 现));
                Console.WriteLine($"  [凹] 事件插队：踢最低分非事件凹 槽{最弱}（{最弱分:F2}）");
                槽[最弱] = null; 空槽 = 最弱;
            }
            else { AV丢弃数++; Console.WriteLine("  [AV] 丢弃（7 槽全为事件凹，事件优先级下仍无法插队）"); return; }
        }
        ev.槽 = 空槽; ev.凹序号 = ++凹序号计; ev.下次到期 = 现;   // 下一槽（或本槽）立即写
        槽[空槽] = ev;
        开凹数++;
        Console.WriteLine($"  [凹] 事件插队：槽{空槽} 原因=8 屏幕({ev.x},{ev.y},{ev.w}×{ev.h}) 刷新={ev.刷新Hz}Hz（绕过 100ms 拍，下一槽即写）");
    }

    public static string 报()
    {
        double bfree = 预算MiBs - 固定层MiBs - Patch2兼容MiBs;
        return string.Format(CultureInfo.InvariantCulture,
            "[凹] 分配器：拍={0}ms K_max={1}（槽0=视点恒占，候选≤{2}） 预算={3}/256 固定层={4:F2}+Patch2兼容={5:F2} " +
            "→ B_free={6:F2} MiB/s ｜ 滞回 新增{7}拍/删除{8}拍/死区{9}px/冷却{10}ms ｜ 降级=刷新10→5→1Hz→尺寸256²→256×48→64²→丢弃 ｜ 瓦片=P3不跑 ｜ 事件路径=P7独立插队（P95≤60ms）；常规拍路径 P50≤100ms/P95≤120ms ｜ 口径：50.31=固定层（色线48.828+Flow2段写0.25+Chg2段写0.986+NVOF回读0.245） 10.00=Patch2兼容预留 119.69=B_free=180−50.31−10.00 256=突发顶（v44.7-merge） ",
            拍ms, Ctl2.K_max, 最大候选, 预算MiBs, 固定层MiBs, Patch2兼容MiBs, bfree, 新增拍数, 删除拍数, 位置死区px, 冷却ms);
    }

    static double MiB(double 字节) => 字节 / (1024.0 * 1024.0);

    static bool 相交(double ax, double ay, double aw, double ah, double bx, double by, double bw, double bh)
        => ax < bx + bw && bx < ax + aw && ay < by + bh && by < ay + ah;

    static double IoU(in 凹 a, int bx, int by, int bw, int bh)
    {
        double ix = Math.Max(0, Math.Min(a.x + a.w, bx + bw) - Math.Max(a.x, bx));
        double iy = Math.Max(0, Math.Min(a.y + a.h, by + bh) - Math.Max(a.y, by));
        double inter = ix * iy;
        double uni = (double)a.w * a.h + (double)bw * bh - inter;
        return uni > 0 ? inter / uni : 0;
    }

    static (int x, int y, int w, int h) 定尺寸(int x, int y, int w, int h, int 级)
    {
        // 尺寸级：0=64² 1=256×48 2=≤256²；任意 w×h 按面积档归级（>256×48 → 2）
        if (级 < 0) { w = Math.Clamp(w, 1, 256); h = Math.Clamp(h, 1, 256); }   // 级<0=任意 w×h（≤256）保留原尺寸（老板追加①）
        else if (级 == 0) { w = 64; h = 64; }
        else if (级 == 1) { w = 256; h = 48; }
        else
        {
            w = Math.Clamp(w, 1, 256); h = Math.Clamp(h, 1, 256);
            if ((long)w * h > 256 * 256) { w = 256; h = 256; }
        }
        int 屏宽 = 图道3.屏宽宿主, 屏高 = 图道3.屏高宿主;
        x = Math.Clamp(x, 0, Math.Max(0, 屏宽 - w));
        y = Math.Clamp(y, 0, Math.Max(0, 屏高 - h));
        return (x, y, w, h);
    }

    static int 归级(int w, int h, int 请求级)
    {
        if (请求级 >= 0 && 请求级 <= 2) return 请求级;
        if (w <= 64 && h <= 64) return 0;
        if (w <= 256 && h <= 48) return 1;
        return 2;
    }

    /// <summary>追踪凹尺寸：目标矩形 + 对称边距（margin=min(8,max(1,min(w,h)/24))，48→2px、256→8px），
    /// clamp ≤256²，**中心对齐目标中心**；保证 目标被凹覆盖≈1、凹/目标 IoU≥0.8（TrackS 分级②）。</summary>
    static (int x, int y, int w, int h) 追踪凹尺寸(int tx, int ty, int tw, int th)
    {
        int m = Math.Min(8, Math.Max(1, Math.Min(tw, th) / 24));
        int w = Math.Min(256, tw + 2 * m), h = Math.Min(256, th + 2 * m);
        int cx = tx + tw / 2, cy = ty + th / 2;
        int 屏宽 = 图道3.屏宽宿主, 屏高 = 图道3.屏高宿主;
        int x = Math.Clamp(cx - w / 2, 0, Math.Max(0, 屏宽 - w));
        int y = Math.Clamp(cy - h / 2, 0, Math.Max(0, 屏高 - h));
        return (x, y, w, h);
    }

    /// <summary>实际尺寸→凹级档（槽头字段用）：64²=0，256×48=1，其他（含任意 w×h）=2。</summary>
    static int 尺寸档(int w, int h)
        => (w == 64 && h == 64) ? 0 : (w == 256 && h == 48) ? 1 : 2;

    static double 估分(int 原因码, bool 焦点)
    {
        return 原因码 switch
        {
            5 => Ctl2.wR,                       // 凹请求（最高）
            4 => Ctl2.wW * (焦点 ? 1.2 : 1.0),  // 窗口表
            3 => Ctl2.wC,                       // 变化图（P6）
            2 => Ctl2.wA,                       // 注意力（P6）
            _ => Ctl2.wP,
        };
    }

    /// <summary>候选收集（每拍）：Fov 请求（R）+ 窗口表（W，P5 前窗口ID=0）。变化图/注意力 P6 接。</summary>
    static void 收候选(long 现, List<窗口项> 窗表)
    {
        候选.Clear();
        // 1) Fov 请求（写端序号/请求数已在 Fov道.每槽读 快照里）
        int n = Math.Min(Fov道.请求数, Fov道.请求槽数);
        for (int i = 0; i < n; i++)
        {
            var r = Fov道.请求[i];
            if (r.w <= 0 || r.h <= 0) continue;
            var (x, y, w, h) = 定尺寸(r.x, r.y, r.w, r.h, 归级(r.w, r.h, -1));
            var a = new 凹 { 键 = 10_000 + i, x = x, y = y, w = w, h = h, 原因码 = 5, 分数 = 估分(5, false), 凹级 = 归级(w, h, -1), 刷新Hz = 10 };
            候选.Add(a);
        }
        // 2b) 追踪目标（P4：Flow2 观测源；原因码=2 注意力档 + 追踪加成；追踪凹刷新 ≥20Hz）
        foreach (var tg in 追踪器.目标快照())
        {
            if (tg.W < 16 || tg.H < 16) continue;   // v42 修：≥16px 小目标也进候选（TrackS 48×48）
            // 只把"在动/丢失预测"的目标当凹候选（静态窗口不占槽；动态目标才需要追踪凹）
            if (tg.模式 != 3 && Math.Abs(tg.Vx) + Math.Abs(tg.Vy) < 30) continue;
            var (x, y, w, h) = 追踪凹尺寸(tg.X, tg.Y, tg.W, tg.H);   // 追踪凹 = 目标+边距（48×48 → 52×52），中心对齐
            候选.Add(new 凹 { 键 = 50_000 + tg.Id, x = x, y = y, w = w, h = h, 原因码 = 2, 窗口ID = tg.源ID, 分数 = 估分(2, false) + 0.5, 凹级 = 尺寸档(w, h), 刷新Hz = 100 });   // 追踪凹刷新 100Hz（≥20Hz 要求；每槽都抓，槽头位置=当前观测，避免跟随滞后）
        }
        // 2) 窗口表（焦点/可见；大地图→256² 居中；只取前 8 个，避免候选爆炸）
        if (窗表 != null)
        {
            int 取 = 0;
            foreach (var wnd in 窗表)
            {
                if (wnd == null || wnd.最小化 || wnd.宽 < 16 || wnd.高 < 16) continue;   // v42 修：≥16px 小窗也进候选
                if (取++ >= 8) break;
                int cx = wnd.中心x, cy = wnd.中心y;
                int w = Math.Min(256, wnd.宽), h = Math.Min(256, wnd.高);
                var (x, y, ww, hh) = 定尺寸(cx - w / 2, cy - h / 2, w, h, 归级(w, h, -1));
                var a = new 凹 { x = x, y = y, w = ww, h = hh, 原因码 = 4, 窗口ID = 0, 分数 = 估分(4, wnd.焦点), 凹级 = 归级(ww, hh, -1), 刷新Hz = 10 };
                候选.Add(a);
            }
        }
    }

    /// <summary>每槽调用：100ms 拍做候选/打分/分配；每槽检查各凹到期 → 抓一次写 Patch3 焦点槽。</summary>
    public static void 每槽跑(long 现, long 槽号, List<窗口项> 窗表)
    {
        if (!已建) return;   // v42 P6 互斥：瓦片模式由主循环不调用本函数（段头模式由瓦片写者置 2）
        处理待事件(现);   // v42 P7：事件插队最先处理（优先级最高，绕过 100ms 拍）
        // 预算可能被 Ctl2 改
        if (Math.Abs(预算MiBs - Math.Clamp(Ctl2.预算, 1, 256)) > 0.5)
        {
            预算MiBs = Math.Clamp(Ctl2.预算, 1, 256);
            Console.WriteLine("  [凹] 预算更新 → " + 报());
        }
        if (现 >= 下次拍)
        {
            下次拍 = 现 + 拍ms * 1000L;
            拍(现, 窗表);
        }
        // 到期凹抓取（槽 1..7；槽0 由主循环写）
        for (int s = 1; s <= 最大候选; s++)
        {
            var a = 槽[s];
            if (a == null || 现 < a.下次到期) continue;
            if (!图道3.可写 || _眼 == null) break;
            // P4：先配对追踪目标（分配器不改目标；只把追踪器给的 ID/模式/速度/质量填槽头，并让追踪凹**跟随目标矩形**）
            if (追踪器.配对(a.x, a.y, a.w, a.h, out var tg))
            {
                // 追踪凹尺寸跟随目标（目标+边距，中心对齐；48×48→52×52），槽头如实写实际尺寸
                // 半槽预测补偿：观测/槽时刻差 ~10ms → 目标中心前移 v*0.010，减小凹中心滞后（TrackS 中心距/IoU）
                int 预x = tg.X + (int)Math.Round(tg.Vx * 0.010), 预y = tg.Y + (int)Math.Round(tg.Vy * 0.010);
                var (追x, 追y, 追w, 追h) = 追踪凹尺寸(预x, 预y, tg.W, tg.H);
                if (追w != a.w || 追h != a.h || Math.Abs(追x - a.x) >= 4 || Math.Abs(追y - a.y) >= 4)
                {
                    a.x = 追x; a.y = 追y; a.w = 追w; a.h = 追h; a.凹级 = 尺寸档(a.w, a.h);
                    a.下次到期 = 现;
                }
                a.目标ID = tg.Id; a.模式 = tg.模式; a.速度x = tg.Vx; a.速度y = tg.Vy; a.追踪质量 = tg.质量;
                // v42 修：被追踪的凹（无论候选来源 窗口/请求）刷新率必须 ≥20Hz；追踪目标凹取 100Hz（每槽抓，槽头位置新鲜）
                if (a.刷新Hz < 20) a.刷新Hz = 20;
                if (a.目标ID > 0) a.刷新Hz = Math.Max(a.刷新Hz, 20);
                if (a.目标ID > 0) a.刷新Hz = Math.Max(a.刷新Hz, 100);
            }
            else { a.目标ID = 0; a.模式 = 0; a.速度x = 0; a.速度y = 0; a.追踪质量 = float.NaN; }
            int 需 = a.w * a.h * 4;
            if (a.像素.Length < 需) a.像素 = new byte[需];
            if (!_眼.抓凹(a.x, a.y, a.w, a.h, a.像素)) continue;
            int 窗ID = Win2道.归属(a.x, a.y, a.w, a.h, out int 窗内x, out int 窗内y, out int 交集千分);   // P5 交叉一致：与 Win2 同拍快照
            bool 移位 = a.x != a.上次x || a.y != a.上次y;
            if (移位) { a.凹序号 = ++凹序号计; a.上次x = a.x; a.上次y = a.y; }
            var hd = new 槽头3
            {
                帧槽号 = 槽号, 槽时刻 = 现, 帧时刻 = 现,
                槽号 = s, 凹级 = a.凹级, 采样比 = 1, 刷新Hz = a.刷新Hz, 像素格式 = 图道3.格式_BGRA8,
                有效宽 = a.w, 有效高 = a.h,
                屏幕x = a.x, 屏幕y = a.y, 屏幕w = a.w, 屏幕h = a.h,
                窗口ID = 窗ID, 窗口内x = 窗内x, 窗口内y = 窗内y, 交集千分比 = (ushort)交集千分, 原因码 = (ushort)a.原因码,
                眼活 = 1, 旗标 = (_眼.HDR模式 ? 4 | 32 : 0), 凹序号 = (int)a.凹序号, 降级原因 = a.降级原因,
                写QPC = 钟.微秒(), 目标ID = a.目标ID, 模式 = a.模式,
                速度x = a.速度x, 速度y = a.速度y, 追踪质量 = a.追踪质量,
            };
            图道3.写槽(s, hd, a.像素);
            a.最后写帧槽号 = 槽号;   // v44.2e R2b：同槽窗判定依据
            a.下次到期 = 现 + (long)(1_000_000.0 / Math.Max(1, a.刷新Hz));
            if (a.是事件凹 && !a.已记日志)
            {
                a.已记日志 = true;
                long 开QPC = 钟.微秒();
                double lat = Math.Max(0, (开QPC - a.事件起音QPC) / 1000.0);
                AV延迟ms.Add(lat); AV开凹数++;
                Console.WriteLine($"  [AV] 起音QPC={a.事件起音QPC} 变化QPC={a.事件变化QPC} 开凹QPC={开QPC} 起音→开凹={lat:F2}ms 槽={s} 位置=({a.x},{a.y}) 原因=8 AV2事后r={(float.IsNaN(a.AV2r) ? "NaN" : a.AV2r.ToString("F3"))}");
            }
        }
        // 段头统计：只在变化时写（段级发布号只标模式/段头变化；本拍凹数含视点凹0）
        int 总凹数 = 开凹数 + 1, 总字节 = (int)(已用字节() + 262144);
        if (总凹数 != 上次总凹数 || 总字节 != 上次总字节 || 本拍丢弃 != 上次丢弃)
        {
            图道3.写段头(模式: 1, 凹数: 总凹数, 凹总字节: 总字节, 丢弃: 本拍丢弃,
                hdr: _眼 != null && _眼.HDR模式 ? 1 : 0, 写qpc: 钟.微秒());
            上次总凹数 = 总凹数; 上次总字节 = 总字节; 上次丢弃 = 本拍丢弃;
        }
    }

    static long 已用字节()
    {
        long s = 0;
        for (int i = 1; i <= 最大候选; i++) if (槽[i] != null) s += 槽[i]!.w * 槽[i]!.h * 4;
        return s;
    }

    /// <summary>100ms 拍：候选→合并→滞回→贪心分配/降级→更新槽状态与冷却。</summary>
    static void 拍(long 现, List<窗口项> 窗表)
    {
        收候选(现, 窗表);
        // 候选去重合并（IoU>0.6 取高分/大）
        var 合并后 = new List<凹>();
        foreach (var c in 候选)
        {
            bool 并 = false;
            foreach (var m in 合并后)
                if (IoU(m, c.x, c.y, c.w, c.h) > 合并IoU)
                {
                    if (c.分数 > m.分数) { m.原因码 = c.原因码; m.分数 = c.分数; m.窗口ID = c.窗口ID; }
                    合并次数++; 并 = true; break;
                }
            if (!并) 合并后.Add(c);
        }
        // 冷却清理
        冷却.RemoveAll(q => 现 - q.t > 冷却ms * 1000L);
        // 滞回：候选持续 2 拍
        var 新键 = new Dictionary<long, int>();
        foreach (var c in 合并后)
        {
            long k = c.键;
            int cnt = 待新增.TryGetValue(k, out var pc) ? pc + 1 : 1;
            待新增[k] = cnt; 新键[k] = cnt;
        }
        foreach (var k in new List<long>(待新增.Keys)) if (!新键.ContainsKey(k)) 待新增[k] = 0;
        // 已有槽：缺失 3 拍删除；否则刷新目标矩形
        for (int s = 1; s <= 最大候选; s++)
        {
            var a = 槽[s];
            if (a == null) continue;
            凹? 命中 = null;
            foreach (var c in 合并后)
                if (c.原因码 == a.原因码 && IoU(a, c.x, c.y, c.w, c.h) > 0.3) { 命中 = c; break; }
            if (命中 == null)
            {
                if (a.是事件凹 && 现 - a.事件插入QPC < 1_000_000) { a.缺拍 = 0; continue; }   // 事件凹插入 1s 内不被缺失淘汰（由追踪器接管）
                if (++a.缺拍 >= 删除拍数)
                {
                    冷却.Add((a.x, a.y, a.w, a.h, 现));
                    Console.WriteLine($"  [凹] 关凹 槽{s} 屏幕({a.x},{a.y},{a.w}×{a.h}) 原因={a.原因码}");
                    槽[s] = null; continue;
                }
            }
            else
            {
                a.缺拍 = 0;
                if (Math.Abs(命中.x - a.x) >= 位置死区px || Math.Abs(命中.y - a.y) >= 位置死区px
                    || 命中.w != a.w || 命中.h != a.h)
                {
                    a.x = 命中.x; a.y = 命中.y; a.w = 命中.w; a.h = 命中.h;
                    a.下次到期 = 现;       // 移动 ≥8px/尺寸变 → 当拍强制刷新一次（计入自身刷新预算）
                }
                a.分数 = 命中.分数;
            }
        }
        // 新候选：连续 2 拍 → 分配（预算内）
        var 待分配 = new List<凹>();
        foreach (var c in 合并后)
        {
            long k = c.键;
            if (待新增.TryGetValue(k, out var cnt) && cnt >= 新增拍数)
            {
                bool 已在 = false;
                for (int s = 1; s <= 最大候选; s++) if (槽[s] != null && IoU(槽[s]!, c.x, c.y, c.w, c.h) > 0.3) { 已在 = true; break; }
                if (已在) continue;
                bool 冷却中 = false;
                foreach (var q in 冷却) if (q.w > 0 && IoU2(c.x, c.y, c.w, c.h, q.x, q.y, q.w, q.h) > 冷却IoU) { 冷却中 = true; break; }
                if (冷却中) continue;
                待分配.Add(c);
            }
        }
        待分配.Sort((p, q) => q.分数.CompareTo(p.分数));
        double 已用 = 0;
        for (int s = 1; s <= 最大候选; s++) if (槽[s] != null) 已用 += MiB(槽[s]!.w * 槽[s]!.h * 4.0 * 槽[s]!.刷新Hz);
        double bfree = 预算MiBs - 固定层MiBs - Patch2兼容MiBs;
        foreach (var c in 待分配)
        {
            int 空槽 = -1;
            for (int s = 1; s <= 最大候选; s++) if (槽[s] == null) { 空槽 = s; break; }
            if (空槽 < 0)
            {
                // 槽满：高分新候选可抢占最低分槽（滞回：分数需高出 0.3；被抢占记冷却，不伪造）
                int 最弱 = -1; double 最弱分 = double.MaxValue;
                for (int s = 1; s <= 最大候选; s++) if (槽[s] != null && 槽[s]!.分数 < 最弱分) { 最弱分 = 槽[s]!.分数; 最弱 = s; }
                if (最弱 > 0 && c.分数 > 最弱分 + 0.3)
                {
                    冷却.Add((槽[最弱]!.x, 槽[最弱]!.y, 槽[最弱]!.w, 槽[最弱]!.h, 现));
                    Console.WriteLine($"  [凹] 抢占 槽{最弱}（分数 {最弱分:F2} → {c.分数:F2}）");
                    槽[最弱] = null; 空槽 = 最弱;
                }
                else { 本拍丢弃++; continue; }
            }
            // 降级：先降刷新 10→5→1，再降尺寸 256²→256×48→64²
            int hz = 10, 级 = c.凹级, 降 = 0;
            int w = c.w, h = c.h;
            double cost = MiB(w * (double)h * 4 * hz);
            while (已用 + cost > bfree)
            {
                降 = 1;
                if (hz > 1) { hz = hz >= 10 ? 5 : 1; cost = MiB(w * (double)h * 4 * hz); continue; }
                降 = 2;
                if (级 == 2) { 级 = 1; (w, h) = (256, 48); }
                else if (级 == 1) { 级 = 0; (w, h) = (64, 64); }
                else break;
                var t = 定尺寸(c.x, c.y, w, h, 级); c.x = t.x; c.y = t.y; w = t.w; h = t.h;
                cost = MiB(w * (double)h * 4 * hz);
            }
            if (已用 + cost > bfree) { 本拍丢弃++; continue; }   // 最小档也放不下 → 丢弃
            var a = new 凹
            {
                x = c.x, y = c.y, w = w, h = h, 原因码 = c.原因码, 窗口ID = c.窗口ID,
                分数 = c.分数, 凹级 = 级, 刷新Hz = hz, 降级原因 = 降, 凹序号 = ++凹序号计,
                下次到期 = 现, 槽 = 空槽, 目标ID = 0, 模式 = 0, 追踪质量 = float.NaN,
            };
            槽[空槽] = a; 已用 += cost;
            开凹数++; 降级次数 += 降 > 0 ? 1 : 0;
            Console.WriteLine($"  [凹] 开凹 槽{空槽} 级={级} 屏幕({a.x},{a.y},{a.w}×{a.h}) 刷新={hz}Hz 原因={a.原因码} 分数={a.分数:F2} 降级={降} 预算={已用:F2}/{bfree:F2} MiB/s");
        }
        已用MiBs = 已用;
        预算.记凹(已用);   // v44.6fix G2：Σ凹 实时计入统一回读记账
        int nFov = 0, nWin = 0, nTrack = 0, nOther = 0;
        foreach (var c in 合并后) { if (c.原因码 == 5) nFov++; else if (c.原因码 == 4) nWin++; else if (c.原因码 == 2) nTrack++; else nOther++; }
        最近诊断 = $"拍：候选 Fov={nFov} 窗口={nWin} 追踪={nTrack} 其他={nOther}（合并后 {合并后.Count}）已开={开凹数} 丢弃={本拍丢弃}";
        if (++诊断拍计数 % 10 == 0) Console.WriteLine("  [凹] " + 最近诊断);
    }

    static double IoU2(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh)
    {
        double ix = Math.Max(0, Math.Min(ax + aw, bx + bw) - Math.Max(ax, bx));
        double iy = Math.Max(0, Math.Min(ay + ah, by + bh) - Math.Max(ay, by));
        double inter = ix * iy;
        double uni = (double)aw * ah + (double)bw * bh - inter;
        return uni > 0 ? inter / uni : 0;
    }
}
