using System;

namespace 感官;

/// <summary>
/// v44.7g2r P1 回退对拍用：v44.2e 主.算光流() 的**逐字参考复刻**（独立状态、独立辅助函数）。
/// 与 product 的 主.算光流旧核心 在同一批帧上必须 16 标量 + 640×vx/vy + 640 有效位全部位级相等。
/// 唯一改动：入口签名（数组形参）、去掉 _眼 取数（改由形参）、W/H 常量写死 320/200。
/// </summary>
public sealed class 旧块流参考
{
    public const int 流格X = 32, 流格Y = 20, 流块 = 10, 流搜索 = 4, 流步 = 2;
    public const int 流格总 = 流格X * 流格Y;
    public readonly double[] 流vx = new double[流格总];
    public readonly double[] 流vy = new double[流格总];
    public readonly bool[] 流有 = new bool[流格总];
    public double 流分x, 流分y, 流强, 流向, 流稳, 流有效比, 流峰x, 流峰y, 流峰速;

    // ---- 以下 采样双线/中位 与 v44.2e 主.cs 逐字相同 ----
    static double 采样双线(float[] img, int W, int H, double x, double y)
    {
        if (x < 0) x = 0; else if (x > W - 1.001) x = W - 1.001;
        if (y < 0) y = 0; else if (y > H - 1.001) y = H - 1.001;
        int x0 = (int)x, y0 = (int)y;
        double fx = x - x0, fy = y - y0;
        int i = y0 * W + x0;
        double a = img[i] * (1 - fx) + img[i + 1] * fx;
        double b = img[i + W] * (1 - fx) + img[i + W + 1] * fx;
        return a * (1 - fy) + b * fy;
    }

    static double 中位(Span<double> a, int n)
    {
        var b = a.Slice(0, n).ToArray();
        Array.Sort(b);
        return (n & 1) == 1 ? b[n / 2] : (b[n / 2 - 1] + b[n / 2]) * 0.5;
    }

    // ---- 以下 算() 与 v44.2e 主.cs 算光流() 逐字相同（仅入口签名/取数/常量三处改动，见上）----
    public void 算(float[] 现, float[] 旧)
    {
        流分x = 流分y = 流强 = 流向 = 流稳 = 流有效比 = 流峰x = 流峰y = 流峰速 = double.NaN;
        Array.Clear(流有, 0, 流格总);          // v36：块级 vx/vy 留给 散度/旋度/运动异质度
        const int W = 320, H = 200;

        double 权速 = 0, 权x = 0, 权y = 0, 总速 = 0, ux = 0, uy = 0;
        int 有效 = 0, 总 = 流格X * 流格Y;

        double 峰速 = -1; int 峰bx = 0, 峰by = 0;

        for (int by = 0; by < 流格Y; by++)
        for (int bx = 0; bx < 流格X; bx++)
        {
            int ox = bx * 流块, oy = by * 流块;

            // 方差：均匀块没有可匹配的纹理
            double m = 0, m2 = 0; int n0 = 0;
            for (int y = 0; y < 流块; y += 流步)
            for (int x = 0; x < 流块; x += 流步)
            {
                double v = 现[(oy + y) * W + ox + x];
                m += v; m2 += v * v; n0++;
            }
            m /= n0; m2 /= n0;
            if (m2 - m * m < 3e-5) continue;

            // 结构张量：λ1 纹理能量、ρ 孔径比（Shi-Tomasi）
            double Sxx = 0, Syy = 0, Sxy = 0;
            for (int y = 1; y < 流块 - 1; y++)
            for (int x = 1; x < 流块 - 1; x++)
            {
                int cx0 = ox + x, cy0 = oy + y;
                double Ix = (现[cy0 * W + cx0 + 1] - 现[cy0 * W + cx0 - 1]) * 0.5;
                double Iy = (现[(cy0 + 1) * W + cx0] - 现[(cy0 - 1) * W + cx0]) * 0.5;
                Sxx += Ix * Ix; Syy += Iy * Iy; Sxy += Ix * Iy;
            }
            double 根 = Math.Sqrt((Sxx - Syy) * (Sxx - Syy) / 4 + Sxy * Sxy);
            double λ1 = (Sxx + Syy) / 2 + 根;
            double λ2 = (Sxx + Syy) / 2 - 根;
            if (λ1 < 0.02) continue;
            if (λ1 > 1e-9 && λ2 / λ1 < 0.05) continue;

            double 最佳 = double.MaxValue; int 最佳dx = 0, 最佳dy = 0;
            int 边 = 2 * 流搜索 + 1;
            Span<double> sad网 = stackalloc double[边 * 边];
            for (int i = 0; i < sad网.Length; i++) sad网[i] = double.MaxValue;
            for (int dy = -流搜索; dy <= 流搜索; dy++)
            for (int dx = -流搜索; dx <= 流搜索; dx++)
            {
                int px = ox + dx, py = oy + dy;
                if (px < 0 || py < 0 || px + 流块 > W || py + 流块 > H) continue;
                double sad = 0; int n = 0;
                for (int y = 0; y < 流块; y += 流步)
                for (int x = 0; x < 流块; x += 流步)
                {
                    double d = 现[(oy + y) * W + ox + x] - 旧[(py + y) * W + px + x];
                    sad += d < 0 ? -d : d;
                    n++;
                }
                sad /= n;
                sad网[(dy + 流搜索) * 边 + (dx + 流搜索)] = sad;
                if (sad < 最佳) { 最佳 = sad; 最佳dx = dx; 最佳dy = dy; }
            }
            if (最佳 > 0.05) continue;

            // SAD 唯一性：去掉最优 3×3 邻域后的次小
            double 次小 = double.MaxValue;
            for (int yy = 0; yy < 边; yy++)
            for (int xx = 0; xx < 边; xx++)
            {
                if (Math.Abs(xx - (最佳dx + 流搜索)) <= 1 && Math.Abs(yy - (最佳dy + 流搜索)) <= 1) continue;
                double s2 = sad网[yy * 边 + xx];
                if (s2 < 次小) 次小 = s2;
            }
            if ((次小 + 1e-3) / (最佳 + 1e-3) < 1.2) continue;

            // 亚像素：SAD 曲面抛物线拟合（峰偏移 δ = 0.5(s₋−s₊)/(s₋−2s₀+s₊)）
            double 亚x = 0, 亚y = 0;
            int cx = 最佳dx + 流搜索, cy = 最佳dy + 流搜索;
            if (cx > 0 && cx < 边 - 1)
            {
                double a = sad网[cy * 边 + cx - 1], b = sad网[cy * 边 + cx + 1];
                double den = a - 2 * 最佳 + b;
                if (a < double.MaxValue && b < double.MaxValue && Math.Abs(den) > 0.02)
                    亚x = Math.Clamp(0.5 * (a - b) / den, -0.5, 0.5);
            }
            if (cy > 0 && cy < 边 - 1)
            {
                double a = sad网[(cy - 1) * 边 + cx], b = sad网[(cy + 1) * 边 + cx];
                double den = a - 2 * 最佳 + b;
                if (a < double.MaxValue && b < double.MaxValue && Math.Abs(den) > 0.02)
                    亚y = Math.Clamp(0.5 * (a - b) / den, -0.5, 0.5);
            }

            // 块级 LK 精化（4 次高斯牛顿，双线性采样上一帧；覆盖抛物线假流）
            double lku = 最佳dx + 亚x, lkv = 最佳dy + 亚y;
            for (int it = 0; it < 8; it++)
            {
                double A11 = 0, A22 = 0, A12 = 0, B1 = 0, B2 = 0;
                for (int y = 1; y < 流块 - 1; y++)
                for (int x = 1; x < 流块 - 1; x++)
                {
                    int cx0 = ox + x, cy0 = oy + y;
                    double Ix = (现[cy0 * W + cx0 + 1] - 现[cy0 * W + cx0 - 1]) * 0.5;
                    double Iy = (现[(cy0 + 1) * W + cx0] - 现[(cy0 - 1) * W + cx0]) * 0.5;
                    double It = 现[cy0 * W + cx0] - 采样双线(旧, W, H, cx0 + lku, cy0 + lkv);
                    A11 += Ix * Ix; A22 += Iy * Iy; A12 += Ix * Iy;
                    B1 += Ix * It; B2 += Iy * It;
                }
                double det = A11 * A22 - A12 * A12;
                if (Math.Abs(det) < 1e-12) break;
                double du = (B1 * A22 - B2 * A12) / det;
                double dv = (-B1 * A12 + B2 * A11) / det;
                lku += du; lkv += dv;
                if (Math.Abs(du) + Math.Abs(dv) < 1e-3) break;
            }
            if (lku < -4.5 || lku > 4.5 || lkv < -4.5 || lkv > 4.5) continue;   // LK 发散，丢块
            double vx = -lku * 8.0 * 50.0;
            double vy = -lkv * 8.0 * 50.0;
            double 速 = Math.Sqrt(vx * vx + vy * vy);
            流vx[by * 流格X + bx] = vx; 流vy[by * 流格X + bx] = vy; 流有[by * 流格X + bx] = true;
            有效++;
            总速 += 速; 权速 += 速 * 速; 权x += vx * 速; 权y += vy * 速;
            if (速 > 0.5) { ux += vx / 速; uy += vy / 速; }
            if (速 > 峰速) { 峰速 = 速; 峰bx = bx; 峰by = by; }
        }

        if (有效 == 0) return;
        // 速度加权：静止块不稀释运动目标（220px 窗只占 2.4% 面积，均值口径只有 22.5 px/s）
        if (总速 > 1e-9)
        {
            流分x = 权x / 总速; 流分y = 权y / 总速;
            流强 = 权速 / 总速;
        }
        else { 流分x = 0; 流分y = 0; 流强 = 0; }
        流稳 = Math.Sqrt(ux * ux + uy * uy) / 有效;
        流有效比 = 有效 / (double)总;
        if (流强 > 1.0) 流向 = (Math.Atan2(流分y, 流分x) * 180.0 / Math.PI + 360.0) % 360.0;
        if (峰速 > 0) { 流峰速 = 峰速; 流峰x = (峰bx + 0.5) / 流格X; 流峰y = (峰by + 0.5) / 流格Y; }
    }
}
