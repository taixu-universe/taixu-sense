using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace 感官;

/// <summary>
/// task-103 小样：640×400 流场输入（GPU 派生）三档对比 —— 320 GRAY8（P1 默认）/ 640 GRAY8 / 640 ABGR8。
/// 离线：读取 Python 录制的全屏刺激帧（low320.bin + rgb640.bin + meta.json），
/// 同帧对跑三档，按渲染状态日志给逐对真值，输出 p50/p90/p99/覆盖/GPU 耗时/回读。
///
/// 用法：
///   感官 --自测640 --目录=D:\...\scroll [--输出=D:\...\结果.txt] [--彩序=RGBA|BGRA] [--最大对=120]
///   感官 --自测640 --校验Pass  （GPU pass vs CPU 同式公式一致性与耗时）
/// </summary>
static class 自测640
{
    static int 宽源 = 2560, 高源 = 1600;
    static string 目录 = "", 输出 = "", 彩序 = "RGBA";
    static int 最大对 = 100000;

    public static int 跑(string[] args)
    {
        bool 校验 = false;
        foreach (var a in args)
        {
            if (a.StartsWith("--目录=")) 目录 = a.Substring(5).Trim('"');
            else if (a.StartsWith("--输出=")) 输出 = a.Substring(5).Trim('"');
            else if (a.StartsWith("--彩序=")) 彩序 = a.Substring(5).Trim('"').ToUpperInvariant();
            else if (a.StartsWith("--最大对=") && int.TryParse(a.Substring(6), out int m)) 最大对 = Math.Max(1, m);
            else if (a == "--校验Pass") 校验 = true;
        }
        ID3D11Device? 设备 = null;
        try
        {
            设备 = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });
            if (设备 == null) { Console.WriteLine("[640] D3D11 设备创建失败"); return 2; }
            var 上下文 = 设备.ImmediateContext;
            Cuda共享.建上下文(设备.NativePointer);
            Console.WriteLine($"[640] CUDA 设备={Cuda共享.设备名}；D3D11={设备.FeatureLevel}");
            nuint 前空 = 0, 总 = 0;
            Cuda共享.cuMemGetInfo_v2(out 前空, out 总);
            流场输入640.初始化(设备, 上下文, 宽源, 高源);
            var e320 = new Nvof引擎("320GRAY", 320, 200, 1, false);
            var e640g = new Nvof引擎("640GRAY", 640, 400, 1, true);
            var e640a = new Nvof引擎("640ABGR", 640, 400, 3, true);
            if (!e320.初始化(设备, 上下文) || !e640g.初始化(设备, 上下文) || !e640a.初始化(设备, 上下文))
            { Console.WriteLine("[640] 引擎初始化失败"); return 2; }
            nuint 后空 = 0;
            Cuda共享.cuMemGetInfo_v2(out 后空, out 总);
            double 显存MiB = Math.Max(0, (double)前空 - (double)后空) / (1048576.0);
            Console.WriteLine($"[640] 三引擎就绪（320/640G/640A + 640 pass）；CUDA 上下文+资源显存增量≈{显存MiB:F1} MiB");

            // ---- pass 校验 + 耗时 ----
            校验GPU过(设备, 上下文, out var 校验行);
            Console.WriteLine(校验行);

            if (目录 == "") { Console.WriteLine("[640] 未给 --目录（pass 校验模式结束）"); return 0; }
            return 实测(设备, 上下文, e320, e640g, e640a, 显存MiB);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[640] 失败：{e.GetType().Name} {e.Message}\n{e.StackTrace}");
            return 2;
        }
        finally
        {
            Cuda共享.销毁();
            try { 设备?.Dispose(); } catch (Exception) { }
        }
    }

    // ================= GPU pass 校验（与 CPU 同式公式逐字节/逐码对比） =================
    static void 校验GPU过(ID3D11Device 设备, ID3D11DeviceContext 上下文, out string 行)
    {
        var rnd = new Random(20261201);
        var bgra = new byte[宽源 * 高源 * 4];
        // 类桌面合成图：渐变底 + 彩色块 + 细条纹（覆盖 RGB 三通道）
        for (int y = 0; y < 高源; y++)
            for (int x = 0; x < 宽源; x++)
            {
                int o = (y * 宽源 + x) * 4;
                byte b = (byte)(x * 255 / (宽源 - 1));
                byte g = (byte)(y * 255 / (高源 - 1));
                byte r = (byte)((x / 7 + y / 5) % 256);
                if (((x / 64) + (y / 48)) % 7 == 0) { r = 240; g = 30; b = 200; }
                if (y % 17 == 0) { r = 20; g = 20; b = 20; }
                bgra[o] = b; bgra[o + 1] = g; bgra[o + 2] = r; bgra[o + 3] = 255;
            }
        流场输入640.上传景(bgra);
        流场输入640.跑(流场输入640.源SRVReady);
        Cuda共享.Cu检查(Cuda共享.cuCtxSynchronize(), "sync pass");
        Cuda共享.cuMemGetInfo_v2(out _, out _);
        var (灰, 彩) = 流场输入640.回读一次();
        long 灰差 = 0, 彩差 = 0, 灰最大 = 0;
        for (int by = 0; by < 高源 / 4; by++)
            for (int bx = 0; bx < 宽源 / 4; bx++)
            {
                double sr = 0, sg = 0, sb = 0, sy = 0;
                for (int dy = 0; dy < 4; dy++)
                    for (int dx = 0; dx < 4; dx++)
                    {
                        int o = ((by * 4 + dy) * 宽源 + (bx * 4 + dx)) * 4;
                        double r = bgra[o + 2] / 255.0, g = bgra[o + 1] / 255.0, b = bgra[o] / 255.0;
                        sr += r; sg += g; sb += b; sy += 0.299 * r + 0.587 * g + 0.114 * b;
                    }
                int i = by * 640 + bx;
                int 期灰 = (int)Math.Round(sy / 16.0 * 255.0);
                int 期R = (int)Math.Round(sr / 16.0 * 255.0), 期G = (int)Math.Round(sg / 16.0 * 255.0), 期B = (int)Math.Round(sb / 16.0 * 255.0);
                int d灰 = Math.Abs(灰[i] - 期灰);
                if (d灰 > 灰最大) 灰最大 = d灰;
                灰差 += d灰;
                int dR, dG, dB;
                if (彩序 == "BGRA") { dR = Math.Abs(彩[i * 3] - 期B); dG = Math.Abs(彩[i * 3 + 1] - 期G); dB = Math.Abs(彩[i * 3 + 2] - 期R); }
                else { dR = Math.Abs(彩[i * 3] - 期R); dG = Math.Abs(彩[i * 3 + 1] - 期G); dB = Math.Abs(彩[i * 3 + 2] - 期B); }
                彩差 += dR + dG + dB;
            }
        double n = (宽源 / 4) * (高源 / 4) * 1.0;
        // pass 吞吐（异步 dispatch 流水；100 次后一次回读同步，含 1 次回读）
        for (int k = 0; k < 5; k++) 流场输入640.跑(流场输入640.源SRVReady);
        var sw = Stopwatch.StartNew();
        for (int k = 0; k < 100; k++) 流场输入640.跑(流场输入640.源SRVReady);
        流场输入640.回读一次();
        sw.Stop();
        double passms = sw.Elapsed.TotalMilliseconds / 100.0;
        行 = $"[640] GPU pass 校验（2560×1600 → 640×400，各 1 次 dispatch）：灰 平均差 {灰差 / n:F3} 码、最大 {灰最大}；" +
             $"彩({彩序}) 平均差 {彩差 / n / 3:F3} 码；pass 吞吐 {passms:F3} ms/帧（灰+彩，100 次流水，含 1 次回读同步）";
    }

    // ================= 实测：三档同帧对 =================
    static int 实测(ID3D11Device 设备, ID3D11DeviceContext 上下文, Nvof引擎 e320, Nvof引擎 e640g, Nvof引擎 e640a, double 显存MiB)
    {
        string metaPath = Path.Combine(目录, "meta.json");
        var meta = JsonDocument.Parse(File.ReadAllText(metaPath, System.Text.Encoding.UTF8)).RootElement;
        string 场景 = meta.GetProperty("scenario").GetString() ?? "?";
        double 屏速 = meta.TryGetProperty("v_screen_px_s", out var vv) && vv.ValueKind == JsonValueKind.Number ? vv.GetDouble() : 0;
        int 窗x = 0, 窗y = 0, 窗w = 2560, 窗h = 1600;
        if (meta.TryGetProperty("win_rect", out var wr))
        {
            窗x = wr[0].GetInt32(); 窗y = wr[1].GetInt32(); 窗w = wr[2].GetInt32(); 窗h = wr[3].GetInt32();
        }
        int appW = 900, appH = 540;
        if (meta.TryGetProperty("app_window_wh", out var app) && app.ValueKind == JsonValueKind.Array && app.GetArrayLength() >= 2)
        { appW = app[0].GetInt32(); appH = app[1].GetInt32(); }
        var ts = new List<long>();
        foreach (var t in meta.GetProperty("ts_us").EnumerateArray()) ts.Add(t.GetInt64());
        var 日志 = new List<(long t, double a, double b)>();
        foreach (var e in meta.GetProperty("render_log").EnumerateArray())
        {
            long t = e[0].GetInt64();
            double a = e.GetArrayLength() > 1 ? e[1].GetDouble() : 0;
            double b = e.GetArrayLength() > 2 ? e[2].GetDouble() : 0;
            日志.Add((t, a, b));
        }
        日志.Sort((p, q) => p.t.CompareTo(q.t));
        int N = ts.Count;
        Console.WriteLine($"[640] 场景={场景} 屏速={屏速:F1}px/s 帧={N} 窗口=({窗x},{窗y},{窗w}×{窗h}) 彩序={彩序}");

        string lowPath = Path.Combine(目录, "low320.bin");
        string rgbPath = Path.Combine(目录, "rgb640.bin");
        using var f低 = new FileStream(lowPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var f彩 = new FileStream(rgbPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 22);
        int 每低 = 320 * 200, 每彩 = 640 * 400 * 3;
        var 低 = new byte[每低]; var 彩 = new byte[每彩]; var 彩RGBA = new byte[640 * 400 * 4];
        var 灰 = new byte[640 * 400];
        // 统计容器：每个引擎 × 两个纹理掩膜集合
        var 收集 = new Dictionary<string, List<double>>();
        var 覆盖 = new Dictionary<string, (int 有效, int 总)>();
        var 时 = new Dictionary<string, List<double>>();
        var 阶段 = new Dictionary<string, List<double>[]>();
        foreach (var n in new[] { "320GRAY", "640GRAY", "640ABGR" })
        {
            收集[n + "|mask320"] = new(); 收集[n + "|mask640"] = new();
            覆盖[n] = (0, 0); 时[n] = new();
            阶段[n] = new[] { new List<double>(), new List<double>(), new List<double>(), new List<double>(), new List<double>() };
        }
        var 一致性 = new List<double>();
        int 对 = 0;
        // 首帧预热（三引擎各自第一帧只建参考，不参与统计）
        if (N >= 2 && 读帧(f低, 低, 每低) && 读帧(f彩, 彩, 每彩))
        {
            for (int k = 0; k < 640 * 400; k++)
                灰[k] = (byte)Math.Clamp((int)Math.Round(0.299 * 彩[k * 3] + 0.587 * 彩[k * 3 + 1] + 0.114 * 彩[k * 3 + 2]), 0, 255);
            流场输入640.上传灰(灰); 流场输入640.上传彩RGB(彩, 彩RGBA, 彩序 == "BGRA");
            e320.跑字节(低); e640g.跑纹理(流场输入640.灰资源); e640a.跑纹理(流场输入640.彩资源);
        }
        for (int i = 1; i < N && 对 < 最大对; i++)
        {
            if (!读帧(f低, 低, 每低) || !读帧(f彩, 彩, 每彩)) break;
            long t1 = ts[i - 1], t2 = ts[i];
            // 真值：内容位移（屏幕 px）由渲染状态日志给出；引擎内部按 50Hz 槽口径换算（320: /8*400、
            // 640: /4*200，均 = 位移×50 px/s），故期望 engine 输出 = 位移×50（与录制帧率无关，
            // 这样三档同一把尺；误差再 /400 得 320-低px/帧）。
            double dx屏 = 0, dy屏 = 0;
            var s1 = 状态(日志, t1); var s2 = 状态(日志, t2);
            if (场景 == "scroll") dy屏 = -(s2.a - s1.a);
            else if (场景 == "drag") dx屏 = s2.a - s1.a;
            double gtx = dx屏 * 50.0, gty = dy屏 * 50.0;
            // 灰 640（与 GPU pass 同式）
            for (int k = 0; k < 640 * 400; k++)
                灰[k] = (byte)Math.Clamp((int)Math.Round((0.299 * 彩[k * 3] + 0.587 * 彩[k * 3 + 1] + 0.114 * 彩[k * 3 + 2]) / 1.0) , 0, 255);
            流场输入640.上传灰(灰);
            流场输入640.上传彩RGB(彩, 彩RGBA, 彩序 == "BGRA");
            e320.跑字节(低);
            e640g.跑纹理(流场输入640.灰资源);
            e640a.跑纹理(流场输入640.彩资源);
            对++;
            // 掩膜（当前帧）：320 低图格 std、640 灰格 std
            var m320 = 掩膜(低, 320, 10, 8);       // 320: 每格 10×10 低px
            var m640 = 掩膜(灰, 640, 20, 4);       // 640: 每格 20×20
            // drag 场景：排除拖拽窗边界混合格（GT 在边界歧义）
            if (场景 == "drag")
            {
                double 窗左2 = 窗x + s2.a;
                var 边界 = 边界格(窗左2, 窗y, appW, appH, 8);
                for (int c = 0; c < 640; c++) { m320[c] &= !边界[c]; m640[c] &= !边界[c]; }
            }
            // 逐引擎误差
            void 评(Nvof引擎 e, string 名, bool 用窗GT)
            {
                for (int by = 0; by < 20; by++)
                    for (int bx = 0; bx < 32; bx++)
                    {
                        int c = by * 32 + bx;
                        float vx = e.网格x[c], vy = e.网格y[c];
                        if (!float.IsFinite(vx) || !float.IsFinite(vy)) continue;
                        double cgx = gtx, cgy = gty;
                        if (场景 == "drag")
                        {
                            bool 在窗 = 格在窗内(c, 窗x + 状态(日志, t2).a, 窗y, appW, appH);
                            cgx = 在窗 ? gtx : 0; cgy = 0;
                        }
                        double err = Math.Sqrt(Math.Pow((vx - cgx) / 400.0, 2) + Math.Pow((vy - cgy) / 400.0, 2));
                        覆盖[名] = (覆盖[名].有效 + 1, 覆盖[名].总 + 1);
                        if (m320[c]) 收集[名 + "|mask320"].Add(err);
                        if (m640[c]) 收集[名 + "|mask640"].Add(err);
                    }
                时[名].Add(e.上次上传ms + e.上次引擎ms + e.上次拷ms + e.上次归约ms + e.上次回读ms);
                阶段[名][0].Add(e.上次上传ms); 阶段[名][1].Add(e.上次引擎ms);
                阶段[名][2].Add(e.上次拷ms); 阶段[名][3].Add(e.上次归约ms); 阶段[名][4].Add(e.上次回读ms);
            }
            评(e320, "320GRAY", false);
            评(e640g, "640GRAY", false);
            评(e640a, "640ABGR", false);
            // ABGR vs GRAY（640）一致性
            for (int c = 0; c < 640; c++)
            {
                if (!float.IsFinite(e640g.网格x[c]) || !float.IsFinite(e640a.网格x[c])) continue;
                一致性.Add(Math.Sqrt(Math.Pow((e640g.网格x[c] - e640a.网格x[c]) / 400.0, 2) + Math.Pow((e640g.网格y[c] - e640a.网格y[c]) / 400.0, 2)));
            }
        }
        // ---- 输出 ----
        var 行 = new List<string>();
        行.Add($"# 640 流场输入实测（task-103）场景={场景} 彩序={彩序}");
        行.Add($"# 帧对={对} 屏速={屏速:F1}px/s 显存增量≈{显存MiB:F1}MiB 回读=每引擎 5,136 B/帧");
        行.Add("# 引擎 | 掩膜 | p50 | p90 | p99 | n | 覆盖(全体有效格/640) | 端到端ms/帧(中位) | 上传/引擎/拷/归约/回读 ms(中位)");
        foreach (var n in new[] { "320GRAY", "640GRAY", "640ABGR" })
        {
            double[] 阶 = new double[5];
            for (int k = 0; k < 5; k++)
            {
                var ls = 阶段[n][k]; ls.Sort();
                阶[k] = ls.Count > 0 ? ls[ls.Count / 2] : 0;
            }
            foreach (var mk in new[] { "mask320", "mask640" })
            {
                var a = 收集[n + "|" + mk];
                a.Sort();
                double p50 = a.Count > 0 ? a[a.Count / 2] : double.NaN;
                double p90 = a.Count > 0 ? a[Math.Min(a.Count - 1, (int)(a.Count * 0.9))] : double.NaN;
                double p99 = a.Count > 0 ? a[Math.Min(a.Count - 1, (int)(a.Count * 0.99))] : double.NaN;
                double cov = 覆盖[n].总 > 0 ? 覆盖[n].有效 / (double)覆盖[n].总 : 0;
                时[n].Sort();
                double ms = 时[n].Count > 0 ? 时[n][时[n].Count / 2] : 0;
                行.Add($"{n} | {mk} | {p50:F3} | {p90:F3} | {p99:F3} | {a.Count} | {cov:P1} | {ms:F2} | {阶[0]:F2}/{阶[1]:F2}/{阶[2]:F2}/{阶[3]:F2}/{阶[4]:F2}");
            }
        }
        if (一致性.Count > 0)
        {
            一致性.Sort();
            行.Add($"# 640GRAY vs 640ABGR 同格差：p50={一致性[一致性.Count / 2]:F3} p90={一致性[Math.Min(一致性.Count - 1, (int)(一致性.Count * 0.9))]:F3} 低px/帧（n={一致性.Count}）");
        }
        foreach (var l in 行) Console.WriteLine(l);
        if (输出 != "")
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"scenario={场景} 彩序={彩序} pairs={对} v={屏速}");
            foreach (var l in 行) if (!l.StartsWith("# ")) sb.AppendLine(l);
            File.WriteAllText(输出, sb.ToString(), new System.Text.UTF8Encoding(false));
            Console.WriteLine("[640] 已写 " + 输出);
        }
        return 0;
    }

    static bool 读帧(FileStream f, byte[] 缓, int 长)
    {
        int 读 = 0;
        while (读 < 长)
        {
            int n = f.Read(缓, 读, 长 - 读);
            if (n <= 0) return false;
            读 += n;
        }
        return true;
    }

    static (double a, double b) 状态(List<(long t, double a, double b)> 日志, long t)
    {
        int lo = 0, hi = 日志.Count - 1, idx = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (日志[mid].t <= t) { idx = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return (日志[idx].a, 日志[idx].b);
    }

    /// <summary>纹理掩膜：每格 10×10（320）或 20×20（640）码值 std > 2。</summary>
    static bool[] 掩膜(byte[] 图, int 边, int 格px, int _忽略)
    {
        var m = new bool[640];
        for (int by = 0; by < 20; by++)
            for (int bx = 0; bx < 32; bx++)
            {
                double s = 0, s2 = 0; int n = 0;
                for (int dy = 0; dy < 格px; dy++)
                    for (int dx = 0; dx < 格px; dx++)
                    {
                        int x = bx * 格px + dx, y = by * 格px + dy;
                        double v = 图[y * 边 + x];
                        s += v; s2 += v * v; n++;
                    }
                s /= n; s2 /= n;
                m[by * 32 + bx] = s2 - s * s > 4.0;
            }
        return m;
    }

    static bool 格在窗内(int c, double 窗左, double 窗上, int 窗宽, int 窗高)
    {
        int bx = c % 32, by = c / 32;
        // 320 口径格心（屏幕 px）
        double cx = (bx * 10 + 5) * 8.0, cy = (by * 10 + 5) * 8.0;
        return cx >= 窗左 && cx < 窗左 + 窗宽 && cy >= 窗上 && cy < 窗上 + 窗高;
    }

    static bool[] 边界格(double 窗左, double 窗上, int 窗宽, int 窗高, int _)
    {
        var m = new bool[640];
        for (int by = 0; by < 20; by++)
            for (int bx = 0; bx < 32; bx++)
            {
                double x0 = bx * 80.0, x1 = x0 + 80.0, y0 = by * 80.0, y1 = y0 + 80.0;
                bool 交 = x1 > 窗左 && x0 < 窗左 + 窗宽 && y1 > 窗上 && y0 < 窗上 + 窗高;
                bool 全内 = x0 >= 窗左 && x1 <= 窗左 + 窗宽 && y0 >= 窗上 && y1 <= 窗上 + 窗高;
                m[by * 32 + bx] = 交 && !全内;
            }
        return m;
    }
}
