using System;
using System.Collections.Generic;

namespace 感官;

/// <summary>
/// 声学特征：FFT、MFCC（谱包络）、LPC 共振峰、HNR（谐噪比）、限带 YIN 基频。
/// 照搬自 感知\采集\音频采集器\声学特征.cs —— 比 服务 里自带的那套全：
///   · 基频用 YIN（抗谐波），不是裸自相关
///   · 有 LPC 共振峰（F1/F2/F3）和 HNR（噪声度）
///   · 有 MFCC 13 维（谱包络）
/// 每 20 ms 块（960 样本）调用一次。
/// </summary>
static class 声学特征
{
    public const int FFT长 = 1024;
    public const int FFT半 = FFT长 / 2;

    public static void FFT(float[] re, float[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int u = i + k, v = i + k + len / 2;
                    double tr = re[v] * cr - im[v] * ci;
                    double ti = re[v] * ci + im[v] * cr;
                    re[v] = (float)(re[u] - tr);
                    im[v] = (float)(im[u] - ti);
                    re[u] = (float)(re[u] + tr);
                    im[u] = (float)(im[u] + ti);
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }
    }

    /// <summary>预处理：预加重 + 汉明窗 + 补零到 1024，返回功率谱（512 点）。</summary>
    public static double[] 功率谱(float[] x, int 采样率)
    {
        var re = new float[FFT长];
        var im = new float[FFT长];
        int n = Math.Min(x.Length, FFT长);
        for (int i = 0; i < n; i++)
        {
            double v = x[i] - (i > 0 ? 0.97 * x[i - 1] : 0);
            double w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / Math.Max(1, n - 1));
            re[i] = (float)(v * w);
        }
        FFT(re, im);
        var p = new double[FFT半];
        for (int k = 0; k < FFT半; k++)
            p[k] = re[k] * re[k] + im[k] * im[k];
        return p;
    }

    static double 梅尔(double f) => 2595 * Math.Log10(1 + f / 700.0);
    static double 反梅尔(double m) => 700 * (Math.Pow(10, m / 2595.0) - 1);

    /// <summary>MFCC（默认 13 维）：梅尔滤波器组 + 对数 + DCT。</summary>
    public static double[] MFCC(double[] 功率, int 采样率, int 滤波器数 = 26, int 维数 = 13)
    {
        int 下限 = 20, 上限 = Math.Min(8000, 采样率 / 2);
        double m0 = 梅尔(下限), m1 = 梅尔(上限);
        var 中心 = new double[滤波器数 + 2];
        for (int i = 0; i < 中心.Length; i++)
            中心[i] = 反梅尔(m0 + (m1 - m0) * i / (滤波器数 + 1));
        var 能量 = new double[滤波器数];
        for (int m = 0; m < 滤波器数; m++)
        {
            double sum = 0;
            for (int k = 1; k < FFT半; k++)
            {
                double f = (double)k * 采样率 / FFT长;
                if (f < 中心[m] || f > 中心[m + 2]) continue;
                double w = f <= 中心[m + 1]
                    ? (f - 中心[m]) / Math.Max(1e-9, 中心[m + 1] - 中心[m])
                    : (中心[m + 2] - f) / Math.Max(1e-9, 中心[m + 2] - 中心[m + 1]);
                sum += 功率[k] * w;
            }
            能量[m] = Math.Log(Math.Max(1e-12, sum));
        }
        var c = new double[维数];
        for (int k = 0; k < 维数; k++)
        {
            double s = 0;
            for (int m = 0; m < 滤波器数; m++)
                s += 能量[m] * Math.Cos(Math.PI * k * (m + 0.5) / 滤波器数);
            c[k] = s;
        }
        return c;
    }

    /// <summary>限带基频：去均值后直接做 YIN，滞后范围限定在 [低, 高] 对应区间。</summary>
    public static double 带通基频(float[] x, int 采样率, double 低 = 80, double 高 = 500)
    {
        int n = x.Length;
        if (n < 8) return 0;

        // 这里原来有个 biquad 带通（从旧 声学特征.cs 搬来），但它的 alpha ≈ 1.3e-5，
        // 极点半径 0.9999935，衰减时间约 3 秒；而块只有 20 ms —— 滤波器还在冲激响应阶段，
        // 送进 YIN 的其实是振铃，不是信号。实测纯正弦 110 Hz 被判成 102、330 被判成 107。
        // YIN 自己会做累积均值归一化，不需要前置带通；只去均值即可。
        var y = new float[n];
        double 均值 = 0;
        for (int i = 0; i < n; i++) 均值 += x[i];
        均值 /= n;
        for (int i = 0; i < n; i++) y[i] = (float)(x[i] - 均值);

        int 最小 = Math.Max(2, (int)(采样率 / 高)), 最大 = Math.Min((int)(采样率 / 低), n - 2);
        if (最大 <= 最小) return 0;
        var d = new double[最大 + 2];
        for (int tau = 1; tau <= 最大 + 1; tau++)
        {
            double s = 0;
            for (int i = 0; i + tau < n; i++)
            {
                double dx = y[i] - y[i + tau];
                s += dx * dx;
            }
            d[tau] = s;
        }
        var 累 = new double[最大 + 2];
        for (int tau = 1; tau <= 最大 + 1; tau++) 累[tau] = 累[tau - 1] + d[tau];
        var cmnd = new double[最大 + 2];
        for (int tau = 1; tau <= 最大 + 1; tau++)
            cmnd[tau] = d[tau] * tau / (累[tau] + 1e-12);

        int 选 = 0;
        for (int tau = 最小; tau <= 最大; tau++)
        {
            if (cmnd[tau] < 0.15)
            {
                while (tau + 1 <= 最大 && cmnd[tau + 1] < cmnd[tau]) tau++;
                选 = tau;
                break;
            }
        }
        if (选 == 0)
        {
            double 最低 = double.MaxValue;
            for (int tau = 最小; tau <= 最大; tau++)
                if (cmnd[tau] < 最低) { 最低 = cmnd[tau]; 选 = tau; }
            if (最低 > 0.35) return 0;
        }
        return 选 > 0 ? (double)采样率 / 选 : 0;
    }

    /// <summary>
    /// 归一自相关峰（60–400 Hz 默认区间）：去均值、**不加重叠窗**，重叠段各自能量归一。
    ///
    /// 为什么不是"先乘 Hann 窗再归一"：Hann 两端 taper 后，分母 √(Σ_早段 w²x² · Σ_晚段 w²x²)
    /// 随 lag 增大越来越失衡——纯 220 Hz 正弦（960 样本）也被压到 r≈0.73、峰 lag 偏到 215
    /// （实测 周期 p50=0.733 / HNR=5.5 dB，验收 FAIL）。改成原始信号 + 重叠段归一后：
    /// 纯音 r≈0.99999、峰 lag=218（=48000/220 的整数 lag，4.5417 ms，对 1/220=4.5455 ms 量化误差 0.7%），
    /// 白噪 r≈0.20（HNR≈−6 dB），220 Hz+白噪(SNR20dB) r≈0.994。语义不变：仍是"60–400 Hz 内
    /// 最大归一化自相关"（矩阵 #28/#29 的口径）。
    /// </summary>
    public static double 归一自相关峰(float[] x, int 采样率, double 低F0, double 高F0, out int 峰Lag)
    {
        峰Lag = 0;
        int n = x.Length;
        if (n < 8 || 采样率 <= 0 || 低F0 <= 0 || 高F0 <= 低F0) return 0;
        double 均 = 0;
        for (int i = 0; i < n; i++) 均 += x[i];
        均 /= n;
        int 最小Lag = Math.Max(2, (int)(采样率 / 高F0));
        int 最大Lag = Math.Min((int)(采样率 / 低F0), n - 2);
        if (最大Lag <= 最小Lag) return 0;
        double 最大 = 0;
        for (int lag = 最小Lag; lag <= 最大Lag; lag++)
        {
            double 点 = 0, 能1 = 0, 能2 = 0;
            int m = n - lag;
            for (int i = 0; i < m; i++)
            {
                double a = x[i] - 均, b = x[i + lag] - 均;
                点 += a * b; 能1 += a * a; 能2 += b * b;
            }
            double 归 = 点 / (Math.Sqrt(能1 * 能2) + 1e-12);
            if (归 > 最大) { 最大 = 归; 峰Lag = lag; }
        }
        return Math.Max(0, Math.Min(1, 最大));
    }

    /// <summary>归一自相关 → HNR(dB)。钳到 0.999999 防 r→1 时 +∞；r=0 → 低 HNR（有限）。</summary>
    static double 相关到HNR(double r)
    {
        double rc = Math.Min(0.999999, Math.Max(1e-6, r));
        return 10 * Math.Log10(rc / (1 - rc));
    }

    /// <summary>周期度（0–1）与 HNR(dB)：60–400 Hz 归一化自相关峰（去窗、重叠段归一，见上）。
    /// v44.6o1 D1：可传入调用方已算好的同参数自相关峰（<paramref name="周期相关预"/>）避免每 hop 重算。</summary>
    public static (double 周期度, double hnr) 周期与HNR(float[] x, int 采样率, double? 周期相关预 = null)
    {
        if (x.Length < 8) return (0, 0);
        double 周期度 = 周期相关预 ?? 归一自相关峰(x, 采样率, 60, 400, out _);
        return (周期度, 相关到HNR(周期度));
    }

    /// <summary>LPC 共振峰：自相关 + Levinson-Durbin，取 LPC 频谱在 200–4000 Hz 的峰。
    /// v44.6o1 D1：可传入调用方已算好的 60–400 Hz 归一自相关峰（<paramref name="周期相关预"/>），HNR 复用之。</summary>
    public static (double f1, double f2, double f3, double hnr) 共振峰(float[] x, int 采样率, int 阶 = 12, double? 周期相关预 = null)
    {
        int n = x.Length;
        if (n < 阶 + 2) return (0, 0, 0, 0);
        var 窗 = new double[n];
        for (int i = 0; i < n; i++)
        {
            double v = x[i] - (i > 0 ? 0.97 * x[i - 1] : 0);
            double w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / Math.Max(1, n - 1));
            窗[i] = v * w;
        }
        var r = new double[阶 + 1];
        for (int k = 0; k <= 阶; k++)
        {
            double s = 0;
            for (int i = k; i < n; i++) s += 窗[i] * 窗[i - k];
            r[k] = s;
        }
        if (r[0] < 1e-12) return (0, 0, 0, 0);

        var a = new double[阶 + 1];
        var tmp = new double[阶 + 1];
        double err = r[0];
        a[0] = 1;
        for (int i = 1; i <= 阶; i++)
        {
            double acc = r[i];
            for (int j = 1; j < i; j++) acc += a[j] * r[i - j];
            double k = -acc / err;
            a[i] = k;
            Array.Copy(a, tmp, i + 1);
            for (int j = 1; j < i; j++) a[j] = tmp[j] + k * tmp[i - j];
            err *= (1 - k * k);
        }

        var 峰 = new List<(double f, double v)>();
        for (double f = 200; f <= Math.Min(4000, 采样率 / 2 - 100); f += 10)
        {
            double w = 2 * Math.PI * f / 采样率;
            double re = 1, im = 0;
            for (int k = 1; k <= 阶; k++)
            {
                re += a[k] * Math.Cos(-w * k);
                im += a[k] * Math.Sin(-w * k);
            }
            double 幅 = re * re + im * im;
            峰.Add((f, 幅 > 1e-12 ? 1 / 幅 : 0));
        }
        var 候选 = new List<(double f, double v)>();
        for (int i = 1; i < 峰.Count - 1; i++)
        {
            if (峰[i].v > 峰[i - 1].v && 峰[i].v >= 峰[i + 1].v && 峰[i].v > 1e-6)
                候选.Add(峰[i]);
        }
        候选.Sort((p, q) => q.v.CompareTo(p.v));
        if (候选.Count < 3)
        {
            var 功 = 功率谱(x, 采样率);
            var 谱峰 = new List<(double f, double v)>();
            for (int k = 2; k < FFT半 - 1; k++)
            {
                double f = (double)k * 采样率 / FFT长;
                if (f < 200 || f > Math.Min(4000, 采样率 / 2 - 100)) continue;
                if (功[k] > 功[k - 1] && 功[k] >= 功[k + 1])
                    谱峰.Add((f, 功[k]));
            }
            谱峰.Sort((p, q) => q.v.CompareTo(p.v));
            foreach (var q in 谱峰)
            {
                bool 近 = false;
                foreach (var c in 候选) if (Math.Abs(c.f - q.f) < 80) { 近 = true; break; }
                if (!近) 候选.Add(q);
                if (候选.Count >= 3) break;
            }
            候选.Sort((p, q) => q.v.CompareTo(p.v));
        }
        var 取 = 候选.Count >= 3
            ? new[] { 候选[0].f, 候选[1].f, 候选[2].f }
            : new[] { 候选.Count > 0 ? 候选[0].f : 0, 候选.Count > 1 ? 候选[1].f : 0, 0 };
        Array.Sort(取);

        // HNR：与 周期与HNR 同一口径（60–400 Hz 归一自相关峰，去窗/重叠段归一）。
        // 原来这里复算一遍"Hann 窗 + 分段能量归一"，和 周期与HNR 是同一个 bug：
        // 纯 220 Hz 被压到 hnr≈5.5 dB（验收 FAIL），且与 声学.算 里的 HNR 是两套实现（对抗审查 2 #2-⑧）。
        // v44.6o1 D1：同参数自相关峰由调用方传入时直接复用（同值逐位），否则仍自算（旧调用语义不变）。
        double 周期相关 = 周期相关预 ?? 归一自相关峰(x, 采样率, 60, 400, out _);
        double hnr = 相关到HNR(周期相关);
        return (取[0], 取[1], 取[2], hnr);
    }
}
