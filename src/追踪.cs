using System;
using System.Collections.Generic;

namespace 感官;

/// <summary>v42 P4 平滑追踪器（**单实例**；v43 Track2 直接复用，不另起第二个追踪器）。
/// 职责边界（写死，外部审查要求）：**分配器只决定"开几个/多大/预算/刷新率"；追踪器只维护"每个凹跟谁"**。
/// 分配器不得直接改追踪目标；v42 只输出每凹的 目标ID/模式/速度/质量（Patch3 槽头 +120/+124/+128/+132/+136），
/// 融合决策（Track2）是 v43 出口。
/// 观测源可插拔：现在注入视觉观测（窗口矩形+历史差分速度，P5 换 Win2 匿名 ID；Flow2 逐格速度可作第二源），
/// v43 接声像伪测量；本模块不认识"画面/声音"，只吃 追踪观测 列表。
/// 目标模型：矩形 + 速度 + 状态；三模式：1=跳视捕获（首见） 2=平滑追踪（有观测，速度 α 平滑） 3=丢失预测
/// （无观测 → 按速度外推，**5 槽=100ms** 内等恢复；超时删除、ID 不复用）。
/// 追踪凹刷新 ≥20Hz（分配器写槽时把被追踪凹的刷新率抬到 ≥20Hz）。
/// </summary>
public readonly record struct 追踪观测(int x, int y, int w, int h, float vx, float vy, float 置信, int 来源, int 源ID = 0);

public sealed class 追踪目标
{
    public int Id;
    public int 源ID;          // 观测源身份（窗口匿名 ID；0=未知）；丢失时防止把目标误关联到别的窗
    public int X, Y, W, H;
    public float Vx, Vy, 质量;
    public int 模式;          // 1捕获 2平滑 3丢失预测
    public int 丢失槽;
    public long 上次QPC;
}

public static class 追踪器
{
    public const int 丢失预测槽 = 5;      // 100ms（外部审查：3 槽遮挡不够）
    public const float 速度平滑 = 0.30f;
    public const float 最小IoU = 0.20f;
    static readonly List<追踪目标> 目标 = new();
    static int 下一Id = 1;
    static bool 已建;

    public static void 建()
    {
        if (已建) return;
        已建 = true;
        Console.WriteLine($"  追踪器：单实例（目标模型=矩形+速度+状态；模式 1捕获/2平滑/3丢失预测≤{丢失预测槽}槽；观测源=可插拔；追踪凹刷新≥20Hz）");
    }

    static double IoU(追踪目标 t, int x, int y, int w, int h)
    {
        double ix = Math.Max(0, Math.Min(t.X + t.W, x + w) - Math.Max(t.X, x));
        double iy = Math.Max(0, Math.Min(t.Y + t.H, y + h) - Math.Max(t.Y, y));
        double inter = ix * iy;
        double uni = (double)t.W * t.H + (double)w * h - inter;
        return uni > 0 ? inter / uni : 0;
    }

    /// <summary>每槽喂观测（视觉源预聚合；v43 可再插声像源）。关联=IoU 最大且 ≥0.2；未关联→新目标（跳视捕获）。
    /// 已关联→平滑更新（位置取观测、速度 α=0.3）；无观测→丢失预测（外推 ≤5 槽后删除，ID 不复用）。</summary>
    public static void 喂观测(IReadOnlyList<追踪观测> 观测, long t)
    {
        if (!已建) return;
        var 已用 = new bool[观测.Count];
        foreach (var tg in 目标)
        {
            int 最佳 = -1; double 最佳IoU = 最小IoU;
            for (int i = 0; i < 观测.Count; i++)
            {
                if (已用[i]) continue;
                var o = 观测[i];
                double iou = IoU(tg, o.x, o.y, o.w, o.h);
                if (iou > 最佳IoU) { 最佳IoU = iou; 最佳 = i; }
            }
            if (最佳 >= 0)
            {
                var o = 观测[最佳];
                if (tg.源ID != 0 && o.源ID != 0 && tg.源ID != o.源ID) 最佳 = -1;   // 身份不符=不是同一目标（关窗后不误关联）
            }
            if (最佳 >= 0)
            {
                var o = 观测[最佳]; 已用[最佳] = true;
                long dt = Math.Max(1, t - tg.上次QPC);
                float 观测vx = o.vx, 观测vy = o.vy;
                if (Math.Abs(观测vx) < 20f && Math.Abs(观测vy) < 20f)
                {   // 观测源速度弱/为 0（如纯色窗内部无流场）→ 位置差分兜底（可插拔源最小契约：位置必须给）
                    观测vx = (float)((o.x - tg.X) * 1_000_000.0 / dt);
                    观测vy = (float)((o.y - tg.Y) * 1_000_000.0 / dt);
                }
                tg.X = o.x; tg.Y = o.y; tg.W = o.w; tg.H = o.h;
                tg.Vx = tg.模式 >= 2 ? tg.Vx + (观测vx - tg.Vx) * 速度平滑 : 观测vx;
                tg.Vy = tg.模式 >= 2 ? tg.Vy + (观测vy - tg.Vy) * 速度平滑 : 观测vy;
                tg.模式 = 2; tg.丢失槽 = 0; tg.质量 = Math.Clamp(o.置信, 0f, 1f); tg.上次QPC = t;
                if (o.源ID != 0) tg.源ID = o.源ID;
            }
            else
            {
                tg.丢失槽++;
                tg.X = (int)Math.Clamp(tg.X + tg.Vx * 0.020, 0, Math.Max(0, 图道3.屏宽宿主 - tg.W));
                tg.Y = (int)Math.Clamp(tg.Y + tg.Vy * 0.020, 0, Math.Max(0, 图道3.屏高宿主 - tg.H));
                if (tg.模式 != 3) Console.WriteLine($"  [追踪] 目标 {tg.Id} → 模式3（丢失预测，≤{丢失预测槽}槽；槽头保留 mode=3）");
                tg.模式 = 3; tg.质量 *= 0.8f;
            }
        }
        for (int i = 目标.Count - 1; i >= 0; i--)
            if (目标[i].丢失槽 > 丢失预测槽) { Console.WriteLine($"  [追踪] 目标 {目标[i].Id} 删除（丢失超 {丢失预测槽} 槽，ID 不复用）"); 目标.RemoveAt(i); }
        for (int i = 0; i < 观测.Count; i++)
        {
            if (已用[i]) continue;
            var o = 观测[i];
            目标.Add(new 追踪目标
            {
                Id = 下一Id++, 源ID = o.源ID, X = o.x, Y = o.y, W = o.w, H = o.h,
                Vx = o.vx, Vy = o.vy, 质量 = Math.Clamp(o.置信, 0f, 1f),
                模式 = 1, 丢失槽 = 0, 上次QPC = t,
            });
        }
    }

    /// <summary>给"某个凹"配对目标：IoU 最大 ≥0.2（或中心距 <max(w,h)/2）。返回 false = 该凹无追踪目标（目标ID=0）。</summary>
    /// <summary>分配器候选用：当前目标快照（只读用途；调用方不得改追踪器内部状态）。</summary>
    public static IReadOnlyList<追踪目标> 目标快照() => 目标;

    public static bool 配对(int x, int y, int w, int h, out 追踪目标 tg)
    {
        tg = null!;
        double 最佳 = 最小IoU;
        foreach (var t in 目标)
        {
            double iou = IoU(t, x, y, w, h);
            if (iou > 最佳) { 最佳 = iou; tg = t; }
        }
        if (tg != null) return true;
        double 最佳距 = double.MaxValue;
        double cx = x + w / 2.0, cy = y + h / 2.0;
        foreach (var t in 目标)
        {
            double d = Math.Sqrt(Math.Pow(t.X + t.W / 2.0 - cx, 2) + Math.Pow(t.Y + t.H / 2.0 - cy, 2));
            double 门 = t.模式 == 3 ? Math.Max(w, h) : Math.Max(w, h) * 0.5;   // 丢失预测：放宽到 max(w,h)，保住 ≤5 槽可见
            if (d < 门 && d < 最佳距) { 最佳距 = d; tg = t; }
        }
        return tg != null;
    }
}
