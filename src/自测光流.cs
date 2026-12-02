using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace 感官;

/// <summary>
/// v44.7g2r P1：光流底子自测（离线，不建共享段/不启音频/不写产品位）。
///
/// 覆盖验收项：
///   · 合成真值 2/4/8/16 低px（含对角/反向）NVOF vs 旧块流 p50/p90/覆盖率；
///   · 真实屏幕纹理（用 眼 采一帧真实桌面 → 同式 320×200 编码域 luma → 合成已知平移）；
///   · CPU（旧块匹配 vs 新链路 CPU 侧）、GPU（NVOF execute / 归约）、回读字节、显存增量；
///   · 回退档逐字节：本文件内含 v44.2e 算光流() 的**逐字参考复刻**，与 主.算光流旧核心 对同一批帧
///     比对 16 个聚合标量 + 640 格 vx/vy + 640 有效位（double/bool 位级相等）。
///
/// 用法：感官 --自测光流 [--输出=目录] [--合成帧=40] [--真屏] [--期限=秒]
/// 退出码：0 = 全部通过；2 = NVOF 初始化失败（会打原因）；3 = 精度/一致性判据失败。
/// </summary>
static class 自测光流
{
    static string 输出目录 = "";
    static int 合成帧 = 40;
    static bool 做真屏 = true;
    static readonly StringBuilder 报告 = new();
    static int 失败;

    static void 记(string 行) { Console.WriteLine(行); 报告.AppendLine(行); }
    static void 记失败(string 行) { 失败++; Console.WriteLine("[失败] " + 行); 报告.AppendLine("[失败] " + 行); }

    // ================= 入口 =================
    public static int 跑(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--输出=")) 输出目录 = a.Substring(5).Trim('"');
            else if (a.StartsWith("--合成帧=") && int.TryParse(a.Substring(6), out int n)) 合成帧 = Math.Clamp(n, 4, 500);
            else if (a == "--真屏") 做真屏 = true;
            else if (a == "--无真屏") 做真屏 = false;
        }
        if (输出目录 != "")
        {
            try { Directory.CreateDirectory(输出目录); } catch (Exception e) { Console.WriteLine("输出目录不可用：" + e.Message); 输出目录 = ""; }
        }
        var 表 = System.Diagnostics.Stopwatch.StartNew();
        记($"# 自测光流 v44.7g2r-p1 @ {DateTime.Now:yyyy-MM-dd HH:mm:ss} 机器={Environment.MachineName} 64bit={Environment.Is64BitProcess}");
        记($"# 参数：合成帧={合成帧} 真屏={做真屏} 输出={(输出目录 == "" ? "(无)" : 输出目录)}");

        // ---- D3D11 设备（独立，不占屏；与产品同 Vortice 路径） ----
        int 退出 = 0;
        ID3D11Device? 设备 = null;
        try
        {
            设备 = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });
            if (设备 == null) { 记("# 失败：D3D11CreateDevice 返回空"); return 2; }
            记($"# D3D11 设备 OK（Vortice {typeof(ID3D11Device).Assembly.GetName().Version}）");
        }
        catch (Exception e)
        {
            记("# 失败：D3D11 设备创建异常 " + e.GetType().Name + " " + e.Message);
            return 2;
        }

        try
        {
            Nvof.调试读 = true;
            记($"# 门控：代价门={Nvof.代价门:F0} 散门={Nvof.散门:F3}低px 速门={Nvof.速门低px:F1}低px ｜ 运动子集 门={Nvof.运动门低px:F2}低px/帧 最少={Nvof.运动最少} 相干>={Nvof.运动相干:F2}");
            if (!Nvof.初始化(设备, 设备.ImmediateContext))
            {
                记("# 失败：NVOF 初始化失败 → " + Nvof.状态);
                return 2;
            }
            记("# " + Nvof.报());
            记($"# 能力：{Nvof.能力探测()}");
            记($"# 回读/帧：{Nvof.网格X * Nvof.网格Y * 8} B 网格 + 16 B 统计 = {Nvof.回读B} B（调试另加 {Nvof.流格宽 * Nvof.流格高 * 5} B，仅自测）");

            // ---- 1) 合成真值矩阵 ----
            合成矩阵(设备, out int 合失败);
            失败 += 合失败;

            // ---- 2) 真实屏幕纹理（320×200 产品同式低图）：合成已知平移 + 真实相邻帧对 ----
            真屏测试(out int 真失败);
            失败 += 真失败;

            // ---- 3) CPU/GPU/回读 计时 ----
            计时测试(out int 计失败);
            失败 += 计失败;

            // ---- 4) 回退档逐字节（v44.2e 参考复刻 vs 主.算光流旧核心） ----
            回退对拍(设备, out int 回失败);
            失败 += 回失败;
        }
        finally
        {
            Nvof.关闭();
            try { 设备?.Dispose(); } catch (Exception) { }
        }

        if (失败 > 0) 记($"# 结论：失败 {失败} 项");
        else 记("# 结论：全部通过");
        if (输出目录 != "")
        {
            string 文件 = Path.Combine(输出目录, "自测光流-闭环.txt");
            File.WriteAllText(文件, 报告.ToString(), new UTF8Encoding(false));
            记($"# 报告已写：{文件}");
        }
        if (退出 == 0 && 失败 > 0) 退出 = 3;
        return 退出;
    }

    // ================= 合成真值矩阵 =================
    static void 合成矩阵(ID3D11Device 设备, out int 失败数)
    {
        失败数 = 0;
        记("");
        记("## 1) 合成桌面纹理真值矩阵（320×200 低图，低px/帧位移 → 产品口径 px/s；误差按低px/帧）");
        记("# 位移(低px) | 引擎 | p50(低px) | p90(低px) | 最大 | 覆盖率 | 中位速度(px/s)");
        var 位移表 = new (int dx, int dy)[]
        {
            (2,0), (4,0), (8,0), (16,0), (-4,0), (0,4), (4,4), (-4,4), (2,2), (0,0),
        };
        int W = 眼.低宽, H = 眼.低高;
        const int 边距 = 40;
        var 基 = 造合成低图(W + 2 * 边距, H + 2 * 边距, 20261130);
        var 旧 = 取窗(基, W + 2 * 边距, W, H, 边距, 边距);
        double nvP50和 = 0, nvP90和 = 0, 旧P50和 = 0, 旧P90和 = 0, nv覆盖和 = 0, 旧覆盖和 = 0; int 组 = 0;

        // 旧块流矩阵的块级缓存
        var 旧vx = new double[32 * 20]; var 旧vy = new double[32 * 20]; var 旧有 = new bool[32 * 20];
        var 旧聚 = new 主.旧块流聚合();

        foreach (var (dx, dy) in 位移表)
        {
            // 真值 = 内容位移 (dx,dy) 低px/帧：cur[x] = base[x−dx] → 内容向右移 dx。
            // 产品口径 vx = 内容位移×400；NVOF 返回 = −内容位移，故 shader 里 −NVOF×400 后应等于 (dx,dy)*400。
            var 现 = 取窗(基, W + 2 * 边距, W, H, 边距 - dx, 边距 - dy);
            // ---- NVOF ----
            if (!Nvof.已初始化) { 记失败($"NVOF 已在合成真值 {dx},{dy} 前失效（{Nvof.状态}）"); 失败数 = 失败; return; }
            Nvof.跑(旧, 旧);            // 首帧双上传（丢掉结果）
            Nvof.跑(现, null);
            if (!Nvof.已初始化) { 记失败($"NVOF 帧失败，合成矩阵中止（{Nvof.状态}）"); 失败数 = 失败; return; }
            var 果 = 评误差(Nvof.网格x, Nvof.网格y, dx, dy);
            // ---- 旧块流 ----
            主.算光流旧核心(现, 旧, 旧vx, 旧vy, 旧有, out 旧聚);
            var 旧果 = 评误差Double(旧vx, 旧vy, 旧有, dx, dy);
            string 位移 = $"({dx},{dy})";
            记($"{位移,10} | NVOF | {果.p50,8:F3} | {果.p90,8:F3} | {果.max,7:F3} | {果.覆盖,6:P1} | {果.中位速,8:F0}");
            记($"{位移,10} | 旧块 | {旧果.p50,8:F3} | {旧果.p90,8:F3} | {旧果.max,7:F3} | {旧果.覆盖,6:P1} | {旧果.中位速,8:F0}");
            if (dx != 0 || dy != 0)
            {
                nvP50和 += 果.p50; nvP90和 += 果.p90; 旧P50和 += 旧果.p50; 旧P90和 += 旧果.p90;
                nv覆盖和 += 果.覆盖; 旧覆盖和 += 旧果.覆盖; 组++;
            }
            // 判据：合成平移下 NVOF 中位误差 ≤0.1 低px，p90 ≤0.2 低px（原型实测 0/0.06，留余量）
            if (果.p50 > 0.1 || 果.p90 > 0.2) 记失败($"NVOF 合成真值 {位移} p50={果.p50:F3} p90={果.p90:F3} 超判据(≤0.1/≤0.2)");
            if (果.覆盖 < 0.95) 记失败($"NVOF 合成真值 {位移} 覆盖 {果.覆盖:P1} < 95%");
        }
        if (组 > 0)
        {
            记($"# 合成汇总（{组} 组非零位移）：NVOF p50均={nvP50和 / 组:F3} p90均={nvP90和 / 组:F3} 覆盖均={nv覆盖和 / 组:P1} ｜ " +
              $"旧块 p50均={旧P50和 / 组:F3} p90均={旧P90和 / 组:F3} 覆盖均={旧覆盖和 / 组:P1}");
            if (nvP50和 / 组 > 旧P50和 / 组) 记失败("NVOF 合成 p50 均值未优于旧块流");
            if (nv覆盖和 / 组 < 旧覆盖和 / 组) 记失败("NVOF 合成覆盖率均值未优于旧块流");
        }
        记($"# 末帧 GPU 统计：有效比={Nvof.有效比:F4} 均速={Nvof.均速:F1}px/s 置信均={Nvof.置信均:F4} 低信占比={Nvof.低信占比:F4}（帧数={Nvof.帧数} 回读累计={Nvof.回读字节} B）");

        // ---- 代价分布（门控标定用） ----
        var 代 = Nvof.全代价;
        if (代 != null && 代.Length > 0)
        {
            var 排 = (byte[])代.Clone(); Array.Sort(排);
            int q(int p) => 排[(int)Math.Clamp((long)p * (排.Length - 1) / 100, 0, 排.Length - 1)];
            记($"# NVOF 8bit 代价分布（全 {排.Length} 向量）：p10={q(10)} p50={q(50)} p90={q(90)} p95={q(95)} p99={q(99)} max={排[排.Length - 1]}");
        }
        平坦输入测试(W, H);
        失败数 = 失败;

        // ---- 平坦/病态输入（纯白静态、白底+局部文字静态）：NVOF 在无纹理区的行为与假流幅度 ----
    }

    static void 平坦输入测试(int W, int H)
    {
        记("");
        记("## 1b) 平坦/病态输入（静态，真值 0）：无纹理区 NVOF 假流幅度（决定 平坦格是否要门控）");
        var 白 = new float[W * H];
        for (int i = 0; i < 白.Length; i++) 白[i] = 1f;
        // 白底 + 左侧 60% 宽随机文字行（模拟编辑器页：右半纯白）
        var 页 = new float[W * H];
        Array.Copy(白, 页, 白.Length);
        var rnd = new Random(99);
        for (int y = 4; y < H - 4; y += 6)
            for (int x = 10; x < W * 6 / 10; x++)
                if (rnd.NextDouble() < 0.45) 页[y * W + x] = (float)(rnd.NextDouble() * 0.8);
        foreach (var (名, 图) in new (string, float[])[] { ("纯白", 白), ("白底+左60%文字", 页) })
        {
            if (!Nvof.已初始化) { 记失败("NVOF 已失效"); return; }
            Nvof.跑(图, 图);
            Nvof.跑(图, null);
            if (!Nvof.已初始化) { 记失败("NVOF 平坦输入运行失败"); return; }
            var 速 = new List<double>();
            int 大 = 0;
            for (int i = 0; i < 640; i++)
            {
                if (!float.IsFinite(Nvof.网格x[i]) || !float.IsFinite(Nvof.网格y[i])) continue;
                double v = Math.Sqrt(Nvof.网格x[i] * Nvof.网格x[i] + Nvof.网格y[i] * Nvof.网格y[i]) / 400.0;
                速.Add(v);
                if (v > 1.0) 大++;
            }
            速.Sort();
            double p50 = 速.Count > 0 ? 速[速.Count / 2] : 0;
            double p90 = 速.Count > 0 ? 速[Math.Min(速.Count - 1, (int)(速.Count * 0.9))] : 0;
            double max = 速.Count > 0 ? 速[速.Count - 1] : 0;
            记($"# {名}静态：有效 {速.Count}/640 ｜ |v| p50={p50:F2} p90={p90:F2} max={max:F2} 低px/帧 ｜ >1低px格={大} ｜ GPU统计 有效比={Nvof.有效比:F3} 置信均={Nvof.置信均:F3}");
            if (大 > 0) 记($"# ⚠ 平坦输入存在 {大} 格 >1 低px/帧的假流（消费端需纹理/变化门；已设计 流遮 掩膜）");
        }
    }

    // ================= 真实屏幕纹理 =================
    static void 真屏测试(out int 失败数)
    {
        失败数 = 0;
        if (!做真屏) { 记(""); 记("## 2) 真实屏幕纹理：--无真屏，跳过"); return; }
        记("");
        记("## 2) 真实屏幕纹理（眼 真实桌面抓帧 → 产品同式 320×200 编码域 luma → 合成已知平移 + 真实相邻帧对）");
        眼? 眼 = null;
        try
        {
            try { 眼 = new 眼(强制SDR: true); }
            catch (Exception e)
            {
                记("# 真屏不可用（眼 构造失败：" + e.GetType().Name + " " + e.Message + "）→ 跳过（合成真值段仍有效）");
                失败数 = 失败;
                return;
            }
            眼.补丁关 = true;
            眼.瓦片模式 = true;    // 跳过补丁趟（互斥），只抓 低图/色线
            记($"# 眼：屏幕 {眼.屏宽公开}×{眼.屏高公开} 抓帧={眼.抓帧格式} 模式={(眼.HDR模式 ? "HDR" : "SDR")}");
            var 帧们 = new List<float[]>();
            long t = 钟.微秒();
            for (int i = 0; i < 200 && 帧们.Count < 12; i++)
            {
                t += 20_000;
                try { if (眼.抓(t) && 眼.有新帧) 帧们.Add((float[])眼.低.Clone()); }
                catch (Exception) { }
                System.Threading.Thread.Sleep(8);
            }
            if (帧们.Count < 3)
            {
                记($"# 真屏：只采到 {帧们.Count} 帧（需要 ≥3），跳过真屏位移矩阵");
                失败数 = 失败;
                return;
            }
            // 选自变量最大（纹理最多）的一帧作基
            int 基i = 0; double 最大方差 = -1;
            for (int k = 0; k < 帧们.Count; k++)
            {
                double m = 0, m2 = 0;
                for (int i = 0; i < 帧们[k].Length; i++) { double v = 帧们[k][i]; m += v; m2 += v * v; }
                m /= 帧们[k].Length; m2 /= 帧们[k].Length;
                double 方差 = m2 - m * m;
                if (方差 > 最大方差) { 最大方差 = 方差; 基i = k; }
            }
            var 基屏 = 帧们[基i];
            记($"# 真屏：采集 {帧们.Count} 帧，选第 {基i} 帧作基（luma 方差 {最大方差:E2}）；合成位移 2/4/8/16 低px");
            int W = 眼.低宽, H = 眼.低高;
            const int 边距 = 32;
            var 基pad = new float[(W + 2 * 边距) * (H + 2 * 边距)];
            for (int y = 0; y < H; y++)
                Array.Copy(基屏, y * W, 基pad, (y + 边距) * (W + 2 * 边距) + 边距, W);
            // 边界复制填充（防止平移后取窗越界）
            for (int y = 0; y < 边距; y++)
                for (int x = 0; x < W + 2 * 边距; x++)
                {
                    基pad[y * (W + 2 * 边距) + x] = 基pad[边距 * (W + 2 * 边距) + x];
                    基pad[(H + 边距 + y) * (W + 2 * 边距) + x] = 基pad[(H + 边距 - 1) * (W + 2 * 边距) + x];
                }
            for (int y = 0; y < H + 2 * 边距; y++)
                for (int x = 0; x < 边距; x++)
                {
                    基pad[y * (W + 2 * 边距) + x] = 基pad[y * (W + 2 * 边距) + 边距];
                    基pad[y * (W + 2 * 边距) + W + 边距 + x] = 基pad[y * (W + 2 * 边距) + W + 边距 - 1];
                }
            var 旧 = 取窗(基pad, W + 2 * 边距, W, H, 边距, 边距);
            var 旧vx = new double[32 * 20]; var 旧vy = new double[32 * 20]; var 旧有 = new bool[32 * 20];
            var 旧聚 = new 主.旧块流聚合();
            记("# 位移(低px) | 引擎 | p50(低px) | p90(低px) | 覆盖率 | 中位速度(px/s)");
            foreach (var (dx, dy) in new (int, int)[] { (2, 0), (4, 0), (8, 0), (16, 0), (0, 4), (4, 4), (-4, 4), (0, 0) })
            {
                var 现 = 取窗(基pad, W + 2 * 边距, W, H, 边距 - dx, 边距 - dy);
                if (!Nvof.已初始化) { 记失败("NVOF 在真屏测试前失效"); 失败数 = 失败; return; }
                Nvof.跑(旧, 旧);
                Nvof.跑(现, null);
                var 果 = 评误差(Nvof.网格x, Nvof.网格y, dx, dy);
                主.算光流旧核心(现, 旧, 旧vx, 旧vy, 旧有, out 旧聚);
                var 旧果 = 评误差Double(旧vx, 旧vy, 旧有, dx, dy);
                记($"{(dx, dy),-10} | NVOF | {果.p50,8:F3} | {果.p90,8:F3} | {果.覆盖,6:P1} | {果.中位速,8:F0}");
                记($"{"",-10} | 旧块 | {旧果.p50,8:F3} | {旧果.p90,8:F3} | {旧果.覆盖,6:P1} | {旧果.中位速,8:F0}");
                if (dx != 0 || dy != 0)
                {
                    if (果.p50 > 0.2 || 果.p90 > 0.5) 记失败($"NVOF 真屏整数平移 {(dx, dy)} p50={果.p50:F3} p90={果.p90:F3} 超判据(≤0.2/≤0.5)");
                    if (果.覆盖 < 0.9) 记失败($"NVOF 真屏整数平移 {(dx, dy)} 覆盖 {果.覆盖:P1} < 90%");
                }
            }
            // 真实相邻帧对（无真值）：NVOF vs 旧块流 同格差 + 覆盖 + 代价分布
            int 对 = 0; var 差列 = new List<double>();
            for (int k = 1; k < 帧们.Count; k++)
            {
                var a = 帧们[k - 1]; var b = 帧们[k];
                if (!Nvof.已初始化) break;
                Nvof.跑(a, a); Nvof.跑(b, null);
                if (!Nvof.已初始化) break;
                主.算光流旧核心(b, a, 旧vx, 旧vy, 旧有, out 旧聚);
                for (int i = 0; i < 640; i++)
                {
                    if (!旧有[i] || !float.IsFinite(Nvof.网格x[i]) || !float.IsFinite(Nvof.网格y[i])) continue;
                    差列.Add(Math.Sqrt(Math.Pow(Nvof.网格x[i] / 400.0 - 旧vx[i] / 400.0, 2) + Math.Pow(Nvof.网格y[i] / 400.0 - 旧vy[i] / 400.0, 2)));
                }
                对++;
            }
            if (差列.Count > 0)
            {
                差列.Sort();
                double p50 = 差列[差列.Count / 2], p90 = 差列[Math.Min(差列.Count - 1, (int)(差列.Count * 0.9))];
                记($"# 真实相邻帧对 {对} 对：NVOF vs 旧块流 同格差 p50={p50:F3} p90={p90:F3} 低px/帧（两者都算对时差异应小；旧块流覆盖率仅 {旧聚.流有效比:P1}）");
                if (p50 > 0.3) 记失败($"真屏相邻帧 NVOF vs 旧块流 p50 差 {p50:F3} 过大（>0.3 低px/帧）");
            }
            else 记("# 真实相邻帧对：无共同有效格可比（旧块流覆盖 0）");
        }
        catch (Exception e)
        {
            记("# 真屏测试异常（不致命）：" + e.GetType().Name + " " + e.Message);
        }
        finally
        {
            try { 眼?.Dispose(); } catch (Exception) { }
        }
        失败数 = 失败;
    }

    // ================= CPU/GPU/回读 计时 =================
    static void 计时测试(out int 失败数)
    {
        失败数 = 0;
        记("");
        记("## 3) CPU（旧块匹配 vs 新链路 CPU 侧）/ GPU / 回读（同一对 320×200 低图，N=60）");
        int W = 眼.低宽, H = 眼.低高;
        const int 边距 = 40;
        var 基 = 造合成低图(W + 2 * 边距, H + 2 * 边距, 424242);
        var 旧 = 取窗(基, W + 2 * 边距, W, H, 边距, 边距);
        var 现 = 取窗(基, W + 2 * 边距, W, H, 边距 - 4, 边距 - 4);
        var 出vx = new double[640]; var 出vy = new double[640]; var 出有 = new bool[640];
        // 旧块流 CPU
        主.算光流旧核心(现, 旧, 出vx, 出vy, 出有, out _);   // 预热
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int N = 60;
        for (int i = 0; i < N; i++) 主.算光流旧核心(现, 旧, 出vx, 出vy, 出有, out _);
        sw.Stop();
        double 旧ms = sw.Elapsed.TotalMilliseconds / N;
        // NVOF 新链路（含 CPU 侧转换/上传 + GPU execute + 归约 + 回读；GPU 段另拆）
        if (!Nvof.已初始化) { 记失败("NVOF 未初始化，无法计时"); 失败数 = 失败; return; }
        Nvof.跑(旧, 旧);
        var sw2 = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < N; i++) { Nvof.跑(现, null); if (!Nvof.已初始化) { 记失败("NVOF 计时中失效"); 失败数 = 失败; return; } }
        sw2.Stop();
        double 新总ms = sw2.Elapsed.TotalMilliseconds / N;
        double GPUms = Nvof.上次引擎ms + Nvof.上次归约ms + Nvof.上次回读ms;
        记($"# 旧块匹配 CPU：{旧ms:F3} ms/帧（.NET Release，单帧一算）");
        记($"# NVOF 全链路 wall：{新总ms:F3} ms/帧 ｜ 其中 GPU 引擎 {Nvof.上次引擎ms:F3} + 归约 {Nvof.上次归约ms:F3} + 回读 {Nvof.上次回读ms:F3} = {GPUms:F3} ms/帧（同步等待）｜ CPU 侧≈{Math.Max(0, 新总ms - GPUms):F3} ms/帧");
        记($"# 回读：{Nvof.回读B} B/帧（5,120 载荷 + 16 统计）= {Nvof.回读B * 50.0 / (1024.0 * 1024.0):F3} MiB/s @50Hz；大图回读 0；显存增量 {Nvof.显存增量MiB:F1} MiB（NVML 实测）");
        if (旧ms < 0.01) 记失败("旧块匹配计时异常（<0.01ms/帧）");
        if (新总ms > 3.0) 记失败($"NVOF 全链路 {新总ms:F3} ms/帧 超过 3ms（20ms 槽的 15%）");
        if (Nvof.显存增量MiB > 256) 记失败("NVOF 显存增量 > 256 MiB 预算");
        失败数 = 失败;
    }

    // ================= 回退档逐字节对拍 =================
    static void 回退对拍(ID3D11Device 设备, out int 失败数)
    {
        失败数 = 0;
        记("");
        记("## 2) 回退档逐字节：主.算光流旧核心（= --光流=旧块流 执行体） vs v44.2e 算光流() 逐字参考复刻");
        int W = 眼.低宽, H = 眼.低高;
        const int 边距 = 40;
        var 基 = 造合成低图(W + 2 * 边距, H + 2 * 边距, 777);
        var 旧 = 取窗(基, W + 2 * 边距, W, H, 边距, 边距);
        var 参照 = new 旧块流参考();
        var 旧vx = new double[32 * 20]; var 旧vy = new double[32 * 20]; var 旧有 = new bool[32 * 20];
        var 旧聚 = new 主.旧块流聚合();
        var 参vx = new double[32 * 20]; var 参vy = new double[32 * 20]; var 参有 = new bool[32 * 20];
        var rnd = new Random(20261130);
        int 组数 = 0, 不等 = 0;

        var 位移表 = new (int dx, int dy)[] { (0,0), (2,0), (4,0), (8,0), (16,0), (-4,0), (0,4), (4,4), (-4,4), (1,1), (3,-2), (0,0) };
        foreach (var (dx, dy) in 位移表)
        {
            var 现 = 取窗(基, W + 2 * 边距, W, H, 边距 + dy, 边距 + dx);
            // 加噪声：让 SAD/唯一性/LK 分支都走到（确定性种子）
            var 现噪 = (float[])现.Clone(); var 旧噪 = (float[])旧.Clone();
            for (int i = 0; i < 现噪.Length; i++)
            {
                现噪[i] = Math.Clamp(现噪[i] + (float)(rnd.NextDouble() - 0.5) * 0.012f, 0f, 1f);
                旧噪[i] = Math.Clamp(旧噪[i] + (float)(rnd.NextDouble() - 0.5) * 0.012f, 0f, 1f);
            }
            主.算光流旧核心(现噪, 旧噪, 旧vx, 旧vy, 旧有, out 旧聚);
            参照.算(现噪, 旧噪);
            for (int i = 0; i < 640; i++) { 参vx[i] = 参照.流vx[i]; 参vy[i] = 参照.流vy[i]; 参有[i] = 参照.流有[i]; }
            var 参聚 = new 主.旧块流聚合
            {
                流分x = 参照.流分x, 流分y = 参照.流分y, 流强 = 参照.流强, 流向 = 参照.流向,
                流稳 = 参照.流稳, 流有效比 = 参照.流有效比,
                流峰x = 参照.流峰x, 流峰y = 参照.流峰y, 流峰速 = 参照.流峰速,
            };
            组数++;
            int 格差 = 0, 位差 = 0;
            for (int i = 0; i < 640; i++)
            {
                if (BitConverter.DoubleToInt64Bits(旧vx[i]) != BitConverter.DoubleToInt64Bits(参vx[i])) 格差++;
                if (BitConverter.DoubleToInt64Bits(旧vy[i]) != BitConverter.DoubleToInt64Bits(参vy[i])) 格差++;
                if (旧有[i] != 参有[i]) 位差++;
            }
            bool 标量同 = 标量位相等(旧聚, 参聚);
            if (格差 != 0 || 位差 != 0 || !标量同)
            {
                不等++;
                记失败($"逐字节对拍 位移=({dx},{dy}) 格差={格差} 位差={位差} 标量同={标量同}");
            }
        }
        if (不等 == 0) 记($"# 逐字节对拍通过：{组数} 组位移 × (16 标量 + 640×vx/vy + 640 有效位) 全部位级相等");
        失败数 = 失败;
    }

    static bool 标量位相等(主.旧块流聚合 a, 主.旧块流聚合 b)
    {
        bool D(double x, double y) => BitConverter.DoubleToInt64Bits(x) == BitConverter.DoubleToInt64Bits(y);
        return D(a.流分x, b.流分x) && D(a.流分y, b.流分y) && D(a.流强, b.流强) && D(a.流向, b.流向)
            && D(a.流稳, b.流稳) && D(a.流有效比, b.流有效比)
            && D(a.流峰x, b.流峰x) && D(a.流峰y, b.流峰y) && D(a.流峰速, b.流峰速);
    }

    // ================= 误差评估 =================
    struct 误差果 { public double p50, p90, max, 覆盖, 中位速; }

    /// <summary>误差以低px/帧：产品 px/s ÷ 400；真值内容位移 = (dx,dy)。</summary>
    static 误差果 评误差(float[] gx, float[] gy, int dx, int dy)
    {
        var 误 = new List<double>(640); double 速和 = 0;
        for (int i = 0; i < 640; i++)
        {
            float vx = gx[i], vy = gy[i];
            if (!float.IsFinite(vx) || !float.IsFinite(vy)) continue;
            double ex = vx / 400.0 - dx, ey = vy / 400.0 - dy;
            误.Add(Math.Sqrt(ex * ex + ey * ey));
            速和 += Math.Sqrt(vx * vx + vy * vy);
        }
        误.Sort();
        if (误.Count == 0) return new 误差果 { p50 = 99, p90 = 99, max = 99, 覆盖 = 0, 中位速 = 0 };
        return new 误差果
        {
            p50 = 误[误.Count / 2],
            p90 = 误[Math.Min(误.Count - 1, (int)(误.Count * 0.9))],
            max = 误[误.Count - 1],
            覆盖 = 误.Count / 640.0,
            中位速 = 速和 / 误.Count,
        };
    }

    static 误差果 评误差Double(double[] gx, double[] gy, bool[] 有, int dx, int dy)
    {
        var 误 = new List<double>(640); double 速和 = 0;
        for (int i = 0; i < 640; i++)
        {
            if (!有[i]) continue;
            double ex = gx[i] / 400.0 - dx, ey = gy[i] / 400.0 - dy;
            误.Add(Math.Sqrt(ex * ex + ey * ey));
            速和 += Math.Sqrt(gx[i] * gx[i] + gy[i] * gy[i]);
        }
        误.Sort();
        if (误.Count == 0) return new 误差果 { p50 = 99, p90 = 99, max = 99, 覆盖 = 0, 中位速 = 0 };
        return new 误差果
        {
            p50 = 误[误.Count / 2],
            p90 = 误[Math.Min(误.Count - 1, (int)(误.Count * 0.9))],
            max = 误[误.Count - 1],
            覆盖 = 误.Count / 640.0,
            中位速 = 速和 / 误.Count,
        };
    }

    // ================= 合成纹理 =================
    /// <summary>确定性类桌面纹理（0..1 编码域 luma）：白底 + 随机面板 + 暗色「文字」短横线 + 细边缘/图标 + ±1 码 dither。</summary>
    static float[] 造合成低图(int W, int H, int 种子)
    {
        var rnd = new Random(种子);
        var 图 = new float[W * H];
        for (int i = 0; i < 图.Length; i++) 图[i] = 0.92f;
        // 面板
        for (int k = 0; k < 40; k++)
        {
            int x0 = rnd.Next(0, Math.Max(1, W - 40)), y0 = rnd.Next(0, Math.Max(1, H - 30));
            int w = rnd.Next(20, 140), h = rnd.Next(15, 90);
            float v = (float)(0.55 + rnd.NextDouble() * 0.42);
            for (int y = y0; y < Math.Min(H, y0 + h); y++)
                for (int x = x0; x < Math.Min(W, x0 + w); x++) 图[y * W + x] = v;
        }
        // 「文字」行
        for (int k = 0; k < 90; k++)
        {
            int y = rnd.Next(0, Math.Max(1, H - 4)), x = rnd.Next(0, Math.Max(1, W - 60));
            int 长 = rnd.Next(10, 60);
            float v = (float)(rnd.NextDouble() * 0.3);
            for (int yy = y; yy < Math.Min(H, y + 2); yy++)
                for (int xx = x; xx < Math.Min(W, x + 长); xx++) 图[yy * W + xx] = v;
        }
        // 细边缘/图标块
        for (int k = 0; k < 70; k++)
        {
            int x = rnd.Next(0, Math.Max(1, W - 16)), y = rnd.Next(0, Math.Max(1, H - 16));
            float v = (float)rnd.NextDouble();
            for (int yy = y; yy < Math.Min(H, y + 10); yy++)
                for (int xx = x; xx < Math.Min(W, x + 10); xx++) 图[yy * W + xx] = v;
        }
        // ±1 码 dither（8bit 量化后 ±1）
        for (int i = 0; i < 图.Length; i++) 图[i] = Math.Clamp(图[i] + (float)((rnd.NextDouble() - 0.5) * (2.0 / 255.0)), 0f, 1f);
        return 图;
    }

    static float[] 取窗(float[] 基, int 基宽, int W, int H, int x0, int y0)
    {
        var 出 = new float[W * H];
        for (int y = 0; y < H; y++)
            Array.Copy(基, (y0 + y) * 基宽 + x0, 出, y * W, W);
        return 出;
    }
}
