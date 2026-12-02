using System;

namespace 感官;

/// <summary>
/// 声学特征：FFT 512 + 六带 + 自相关基频。
/// 照抄自 感知\服务\Program.cs 的 声学 类（已跑通：视补=0 的标定就是在这条链上做的）。
/// 不要改这里的数值——改了，学习器的 20 维输入就变了，旧的实测结论全部作废。
/// </summary>
static class 声学
{
    public const int N = 512;
    static readonly double[] 窗 = new double[N];

    static 声学()
    {
        for (int i = 0; i < N; i++) 窗[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1));
    }

    public static void FFT(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            double wRe = Math.Cos(ang), wIm = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double curRe = 1, curIm = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double tRe = re[b] * curRe - im[b] * curIm;
                    double tIm = re[b] * curIm + im[b] * curRe;
                    re[b] = re[a] - tRe; im[b] = im[a] - tIm;
                    re[a] += tRe; im[a] += tIm;
                    double nRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe; curRe = nRe;
                }
            }
        }
    }

    /// <summary>一块样本 → 重心 / 平坦度 / 六带 / 基频 / 周期度。</summary>
    public static void 算(float[] 块, int 采样率,
        out double 重心, out double 平坦度, out double[] 六带, out double f0, out double 周期度)
        => 算(块, 采样率, (double?)null, out 重心, out 平坦度, out 六带, out f0, out 周期度);

    /// <summary>v44.6o1 D1：调用方已算好 60–400 Hz 归一自相关峰时传入，避免与 共振峰 重复 O(n·680) 计算；
    /// <paramref name="周期相关"/> = null 表示未预算（内部自算/早退，与旧路径逐位相同；静音/低能帧用）。</summary>
    public static void 算(float[] 块, int 采样率, double? 周期相关,
        out double 重心, out double 平坦度, out double[] 六带, out double f0, out double 周期度)
    {
        var re = new double[N]; var im = new double[N];
        for (int i = 0; i < N; i++) re[i] = (i < 块.Length ? 块[i] : 0) * 窗[i];
        FFT(re, im);
        int 半 = N / 2;
        double 总 = 0, 加权 = 0, log和 = 0; int 有效 = 0;
        var 功率 = new double[半];
        for (int k = 1; k < 半; k++)
        {
            double p = re[k] * re[k] + im[k] * im[k];
            功率[k] = p;
            double f = (double)k * 采样率 / N;
            总 += p; 加权 += f * p;
            if (p > 1e-12) { log和 += Math.Log(p); 有效++; }
        }
        重心 = 总 > 1e-12 ? 加权 / 总 : 0;
        平坦度 = 有效 > 0 ? Math.Exp(log和 / 有效) / (总 / 半 + 1e-12) : 0;

        double[] 边 = { 100, 300, 600, 1200, 2400, 4800, 9000 };
        六带 = new double[6];
        for (int b = 0; b < 6; b++)
        {
            double s = 0;
            int k0 = (int)(边[b] * N / 采样率), k1 = (int)(边[b + 1] * N / 采样率);
            for (int k = Math.Max(1, k0); k < Math.Min(半, k1); k++) s += 功率[k];
            六带[b] = Math.Log10(s + 1e-12) + 6;
        }

        f0 = 0; 周期度 = 0;
        double 能 = 0;
        for (int i = 0; i < 块.Length; i++) 能 += 块[i] * 块[i];
        if (能 / 块.Length < 1e-6) return;

        // 基频改用限带 YIN（声学特征）：80–500 Hz 带通后做差分函数，比裸自相关抗谐波
        f0 = 声学特征.带通基频(块, 采样率, 80, 500);
        var (周期, _) = 周期相关.HasValue
            ? 声学特征.周期与HNR(块, 采样率, 周期相关.Value)
            : 声学特征.周期与HNR(块, 采样率);
        周期度 = 周期;
    }
}
