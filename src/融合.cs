using System;

namespace 感官;

/// <summary>
/// 融合：视听同步性的**连续测量**，不是事件配对。
///
/// 做法：留 800 ms 的视觉运动能量和听觉响度两条信号（每 20 ms 一个数），
/// 每一刻在 ±80 ms 内算归一化互相关，取绝对值最大的那个滞后。
///
/// 输出三个连续量：
///   强度 = |相关峰|          （视听在时间上有多同步）
///   时延 = 峰所在的滞后      （谁先谁后，ms）
///   方位 = 0.6·听觉 + 0.4·视觉
///
/// 没有事件、没有队列、没有配对、没有去重、没有晚到。
/// </summary>
sealed class 融合窗
{
    public const int 长度 = 40;       // 40 × 20 ms = 800 ms
    public const int 最大滞后 = 4;    // ±4 点 = ±80 ms

    readonly double[] 视 = new double[长度];
    readonly double[] 听 = new double[长度];

    public double 强度;
    public double 时延ms;
    public double 方位;
    public double 视能, 听能;

    public void 推(double 视觉, double 听觉)
    {
        for (int i = 0; i < 长度 - 1; i++) { 视[i] = 视[i + 1]; 听[i] = 听[i + 1]; }
        视[长度 - 1] = double.IsFinite(视觉) ? 视觉 : 0;
        听[长度 - 1] = double.IsFinite(听觉) ? 听觉 : 0;
    }

    /// <summary>算一次。视x ∈ [0,1] 是画面上的峰位置，听方 ∈ [−1,1] 是 ITD 换算的方位。</summary>
    public void 算(double 视x, double 听方)
    {
        // 先算能量：一方几乎没变化时，相关只是噪声，不能当同步性报出去
        视能 = 0; 听能 = 0;
        for (int i = 0; i < 长度; i++) { 视能 += 视[i] * 视[i]; 听能 += 听[i] * 听[i]; }
        视能 = Math.Sqrt(视能 / 长度);
        听能 = Math.Sqrt(听能 / 长度);

        if (视能 < 0.02 || 听能 < 0.005) { 强度 = 0; 时延ms = 0; 方位 = 0; return; }

        double 最佳 = 0;
        int 最佳滞后 = 0;

        for (int lag = -最大滞后; lag <= 最大滞后; lag++)
        {
            int 重叠 = 长度 - Math.Abs(lag);
            if (重叠 < 长度 * 3 / 4) continue;
            double 点 = 0, 能v = 0, 能a = 0;
            for (int i = 0; i < 长度; i++)
            {
                int j = i + lag;
                if (j < 0 || j >= 长度) continue;
                点 += 视[i] * 听[j];
                能v += 视[i] * 视[i];
                能a += 听[j] * 听[j];
            }
            // 按重叠长度降权：滞后越大，可比样本越少，相关系数越容易虚高
            double 归 = 点 / (Math.Sqrt(能v * 能a) + 1e-12) * Math.Sqrt(重叠 / (double)长度);
            if (Math.Abs(归) > Math.Abs(最佳)) { 最佳 = 归; 最佳滞后 = lag; }
        }

        // 参数贴在搜索窗边上 = 它在撞墙，不是真峰 → 降权
        if (Math.Abs(最佳滞后) == 最大滞后) 最佳 *= 0.5;

        强度 = Math.Abs(最佳);
        时延ms = 最佳滞后 * 20.0;

        var v = Math.Clamp(视x * 2 - 1, -1, 1);
        var a = Math.Clamp(听方, -1, 1);
        方位 = 0.6 * a + 0.4 * v;
    }
}
