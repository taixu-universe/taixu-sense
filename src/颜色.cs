// ============================================================================
// 颜色.cs —— 颜色域换算：sRGB 编码域 / 线性域 / CIELAB(D65) / ΔE76
//
// 【编码域 vs 线性域】——调用前务必分清，这是最容易出错的地方：
//   编码域 encoded（0..1）：屏幕/截图/像素缓冲里的 sRGB gamma 编码值，是「人眼压缩过的
//     存数」。它**不能直接做加减乘**：0.5+0.5 不等于「两倍亮」，两个 0.5 混色也不是 0.25。
//   线性域 linear（0..1）：按 sRGB 逆传递函数去 gamma 后的「物理光强」比例，可以线性
//     加权、可以混色、可以进 XYZ/Lab。亮度、CIELAB 都只在**线性域**定义。
//   本类规则：所有以 RGB 为输入的公开方法，默认输入都是**线性 RGB**（除 线性/线性RGB 本身
//   是转换函数）；手上有编码域像素值时，先过 线性RGB 再调其它函数。
//   sRGB 逆传递函数（编码→线性）：c≤0.04045 ? c/12.92 : ((c+0.055)/1.055)^2.4
//
// 【API】（供 主.cs 调用，签名不要改）
//   double 线性(double c)                                编码域分量 → 线性域分量
//   (r,g,b) 线性RGB(r,g,b)                               三分量各自线性化
//   double 亮度709(r,g,b)                                线性域 Rec.709 亮度 Y
//   (L,a,b) 到Lab(r,g,b)                                 线性 RGB → CIELAB，D65 白点
//   double ΔE(r1,g1,b1,r2,g2,b2)                         ΔE76（CIELAB 欧氏距离），线性 RGB
//   string 自测()                                        返回 "ok ..." 或逐项错误说明
//
// 【自测预期值】（实现里用公差判定，这里是四舍五入后的参考数字）
//   灰 128：编码 128/255 = 0.50196 → 线性 0.2158605      （要求 0.2158 ± 0.001）
//   纯红（线性 1,0,0）→ Lab (53.2408, 80.0925, 67.2032)
//                        （要求 L≈53.2±1.5, a≈80.1±2, b≈67.2±2）
//   同色 ΔE = 0                                          （要求 < 1e-9）
//   黑 vs 白 ΔE = 100.000004                             （要求 100±2）
//   附加：线性(2)=1、线性(-1)=0、线性(NaN)=NaN（clamp 与 NaN 约定）
//
// 纯 C#，无第三方依赖；不读文件、不碰 GPU、无 Main、不含 HLSL。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;

namespace 感官;

/// <summary>
/// 颜色换算纯函数集合：sRGB 编码域 ↔ 线性域、线性 RGB → CIELAB(D65)、CIELAB 空间的 ΔE76。
/// 所有 RGB 输入默认是**线性域**光强；编码域像素值请先过 <see cref="线性RGB"/>。
/// </summary>
public static class 颜色
{
    // ---- sRGB 传递函数常数 ------------------------------------------------
    /// <summary>sRGB 编码域分段阈值。</summary>
    const double 编码阈值 = 0.04045;
    /// <summary>sRGB 逆传递函数指数。</summary>
    const double 伽马 = 2.4;

    // ---- D65 白点（CIELAB 归一化用）-------------------------------------
    const double Xn = 0.95047;
    const double Yn = 1.0;
    const double Zn = 1.08883;

    // ---- sRGB(线性) → XYZ(D65) 矩阵，按行展开 ---------------------------
    const double Xr = 0.4124564, Xg = 0.3575761, Xb = 0.1804375;
    const double Yr = 0.2126729, Yg = 0.7151522, Yb = 0.0721750;
    const double Zr = 0.0193339, Zg = 0.1191920, Zb = 0.9503041;

    // ---- Rec.709 亮度权重（线性域）--------------------------------------
    const double Wr = 0.2126, Wg = 0.7152, Wb = 0.0722;

    /// <summary>把分量夹到 [0,1]；NaN 原样透传（±Inf 夹到端点）。</summary>
    static double 夹01(double c) => double.IsNaN(c) ? c : (c < 0.0 ? 0.0 : (c > 1.0 ? 1.0 : c));

    /// <summary>CIELAB 的 f(t)：t&gt;0.008856 时取立方根，否则线性段。NaN 透传为 NaN。</summary>
    static double f(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116.0;

    /// <summary>固定小数位、与区域设置无关的数字格式化（自测输出用）。</summary>
    static string F(double v, int 位) => v.ToString("F" + 位, CultureInfo.InvariantCulture);

    /// <summary>
    /// sRGB 编码域（0..1，屏幕存数）→ 线性域（0..1，物理光强）。
    /// 先 clamp 到 0..1；NaN 透传（返回 NaN）；±Inf 分别夹到 1 / 0。
    /// </summary>
    public static double 线性(double c)
    {
        if (double.IsNaN(c)) return double.NaN;   // NaN 透传，不参与比较
        c = 夹01(c);
        return c <= 编码阈值 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 伽马);
    }

    /// <summary>三个编码域分量分别线性化（各自 clamp、NaN 透传）。</summary>
    public static (double r, double g, double b) 线性RGB(double r, double g, double b)
    {
        return (线性(r), 线性(g), 线性(b));
    }

    /// <summary>
    /// Rec.709 亮度 Y = 0.2126r + 0.7152g + 0.0722b。输入必须是**线性** RGB。
    /// 分量先 clamp 0..1；任一为 NaN 则结果 NaN。
    /// </summary>
    public static double 亮度709(double r, double g, double b)
    {
        return Wr * 夹01(r) + Wg * 夹01(g) + Wb * 夹01(b);
    }

    /// <summary>
    /// **线性** RGB → CIELAB（D65 白点）。输入不要是编码域像素值——先过 <see cref="线性RGB"/>。
    /// 三分量先 clamp 0..1；任一分量为 NaN 时结果三分量均为 NaN。
    /// </summary>
    public static (double L, double a, double b) 到Lab(double r, double g, double b)
    {
        r = 夹01(r);
        g = 夹01(g);
        b = 夹01(b);

        // 线性 sRGB → XYZ（D65），再按白点归一化
        double X = (Xr * r + Xg * g + Xb * b) / Xn;
        double Y = (Yr * r + Yg * g + Yb * b) / Yn;
        double Z = (Zr * r + Zg * g + Zb * b) / Zn;

        double fx = f(X), fy = f(Y), fz = f(Z);
        return (L: 116.0 * fy - 16.0,
                a: 500.0 * (fx - fy),
                b: 200.0 * (fy - fz));
    }

    /// <summary>
    /// ΔE76 = CIELAB 空间欧氏距离。输入是两色各自的**线性** RGB。
    /// 完全相同返回 0；任一分量为 NaN 返回 NaN。
    /// </summary>
    public static double ΔE(double r1, double g1, double b1, double r2, double g2, double b2)
    {
        var (L1, a1, b1Lab) = 到Lab(r1, g1, b1);
        var (L2, a2, b2Lab) = 到Lab(r2, g2, b2);
        double dL = L1 - L2, da = a1 - a2, db = b1Lab - b2Lab;
        return Math.Sqrt(dL * dL + da * da + db * db);
    }

    /// <summary>
    /// 自测：覆盖 sRGB 分段、灰 128、纯红 Lab、同色 ΔE、黑白 ΔE、clamp 与 NaN 约定。
    /// 全部通过返回 "ok ..."（附带实测值）；否则返回逐项错误（"颜色自测失败: ..."）。
    /// </summary>
    public static string 自测()
    {
        var 错 = new List<string>();

        // 1) 灰 128：编码 128/255 = 0.50196 → 线性 ≈ 0.2158605
        double 灰 = 线性(128.0 / 255.0);
        if (Math.Abs(灰 - 0.2158) > 0.001)
            错.Add("灰128线性: 期望 0.2158±0.001，实得 " + F(灰, 6));

        // 2) 纯红（线性 1,0,0）→ Lab ≈ (53.2408, 80.0925, 67.2032)
        var 红 = 到Lab(1.0, 0.0, 0.0);
        if (Math.Abs(红.L - 53.2) > 1.5) 错.Add("纯红 L: 期望 53.2±1.5，实得 " + F(红.L, 3));
        if (Math.Abs(红.a - 80.1) > 2.0) 错.Add("纯红 a: 期望 80.1±2，实得 " + F(红.a, 3));
        if (Math.Abs(红.b - 67.2) > 2.0) 错.Add("纯红 b: 期望 67.2±2，实得 " + F(红.b, 3));

        // 3) 同色 ΔE 必须为 0（数值恒 0，要求 < 1e-9）
        double 同 = ΔE(0.3, 0.6, 0.2, 0.3, 0.6, 0.2);
        if (!(同 < 1e-9)) 错.Add("同色 ΔE: 期望 < 1e-9，实得 " + F(同, 12));

        // 4) 黑 vs 白 ΔE ≈ 100（实测 100.000004）
        double 黑白 = ΔE(0.0, 0.0, 0.0, 1.0, 1.0, 1.0);
        if (Math.Abs(黑白 - 100.0) > 2.0) 错.Add("黑白 ΔE: 期望 100±2，实得 " + F(黑白, 4));

        // 5) clamp / NaN 约定
        if (线性(2.0) != 1.0) 错.Add("线性(2) 应为 1.0，实得 " + F(线性(2.0), 6));
        if (线性(-1.0) != 0.0) 错.Add("线性(-1) 应为 0.0，实得 " + F(线性(-1.0), 6));
        if (!double.IsNaN(线性(double.NaN))) 错.Add("线性(NaN) 应为 NaN");
        if (!double.IsNaN(亮度709(double.NaN, 0.5, 0.5))) 错.Add("亮度709(NaN,0.5,0.5) 应为 NaN");

        if (错.Count > 0) return "颜色自测失败: " + string.Join("；", 错);

        return "ok 颜色：灰128→线性=" + F(灰, 6)
             + "；红Lab=(" + F(红.L, 2) + "," + F(红.a, 2) + "," + F(红.b, 2) + ")"
             + "；ΔE同色=" + F(同, 12)
             + "；ΔE黑白=" + F(黑白, 4);
    }

    /// <summary>线性 0..1 → sRGB 编码 0..1（逆变换；显示/存图/兼容码值用）。clamp + NaN 透传。</summary>
    public static double 编码(double x)
    {
        if (double.IsNaN(x)) return double.NaN;
        x = Math.Clamp(x, 0.0, 1.0);
        return x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1.0 / 2.4) - 0.055;
    }
}
