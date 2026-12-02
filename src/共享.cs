using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace 感官;

/// <summary>六带能量（dB 域，100–9000 Hz 分六段）。
/// NaN 语义（v36.1）：只有"最近一个 20 ms 块 有声(VAD=1) 且 谱帧有效"时才有限；
/// 起音/停音/段切换边界块即使 VAD=1，若谱帧无效 → 六带全 NaN（有声≠谱有效，不伪造）。
/// 主 只在读到新音频块时更新，槽内保持；耳掉线 → NaN。</summary>
[StructLayout(LayoutKind.Sequential)]
struct 六带值
{
    public double b0, b1, b2, b3, b4, b5;
}

/// <summary>v38：**18 带滤波器组序列**（24→18 带，几何中心 100·80^(k/23) 的幅度均值 → dB），单套（下混 (L+R)/2，双耳共同）。
/// 与 legacy 的 带0–5（声学.算 的 6 带 FFT 分解：edges 100/300/600/1200/2400/4800/9000 Hz）是**两套不同分解**，
/// 故意不混在同一命名序列里（下游不会误读单位口径）。只追加在槽尾；带0–5 语义一列不动。
/// NaN 语义与带0–5 一致：本槽没有有声块（VAD=0）或耳掉线 → NaN（不拿底噪/0 冒充测量）。
/// 值口径：本槽内所有 VAD=1 音频块的 18 带幅度（耳 块.带18）按带均值 → 20·log10；可表示范围 dB ∈ [−160,+20]，
/// 低于下限（幅度 ≤1e-8，滤波器泄漏/数值底）饱和到 −160 dB、高于 +20 dB 同理（截断，表示"超出可表示范围"）；
/// 只有"本槽没有 VAD=1 块/耳掉"才是 NaN（VAD=1 槽必须给有限值）。</summary>
[StructLayout(LayoutKind.Sequential)]
struct 十八带组值
{
    public double b0, b1, b2, b3, b4, b5, b6, b7, b8, b9, b10, b11, b12, b13, b14, b15, b16, b17;
}

/// <summary>
/// 一个槽的内存布局（定长、blittable）。
/// 读者必须按同一布局解——改了布局就改版本号。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
struct 槽二进制
{
    public long T;              // 槽时刻 QPC µs
    public long 听T;            // 最近音频块时刻 QPC µs
    public double capture_ts;   // 抓帧 API 返回时刻（**不是**呈现时刻）；无有效帧时 NaN
    public long emit_ts;        // 槽关闭时刻；约束 emit_ts ≥ capture_ts（capture_ts 非 NaN 时）
    public int clock_domain;    // 0未知 1monotonicQPC 2media 3audio（capture_ts/emit_ts 用 1）
    public int db_reference;    // 0未标定 1dBFS 2SPL（0 = dB 值存在但参考未定，禁绝对定量）
    public int 旗标;            // bit0 眼活  bit1 耳活  bit2 降级  bit4=1 本槽无新帧；v41：bit5=1 抓帧为 HDR/scRGB(FP16) 模式
    public double Itd;              // 样本；静音时为 NaN
    public int 视点x, 视点y;    // 中央凹中心，屏幕像素
    public int 跳视数;          // 累计跳视次数
    public int VAD;             // 0/1：这一块有没有有效声音
    public double SNRdB, 响度dB;
    public double 底噪dB;       // 噪声底（dB），静音时也有值 —— 这是测量值
    public int 方位源;          // 0=无效 1=仅视觉 2=仅听觉 3=融合
    public int 方位冲突;        // v15 起恒为 0（方位不再融合），仅为 ABI 兼容保留
    public int 方位无效原因;    // 0有效 1单声道 2ITD超限 3PSR低 4静音（v16 删掉 clamp/doubt 两道死门）
    public double 方位疑;       // doubt：两路分歧 + 信噪不足（自定规格）
    public double 峰次比;       // PSR：ITD 互相关主峰/次峰（次峰排除主瓣半高宽）
    public int 满量程µs;        // 本域 ITD 满量程：环回 525 / 双耳 720
    // ---- 信标标定（B3）----
    public int 标定中;          // 1 = 标定模式，全表受白闪/短鸣影响
    public long 标定事件号;     // 标定短鸣的独立序列；标定期间正常事件号不递增
    // 下面 4 列的真实语义（v36.1 起以 Schema 为准；旧注释定义所需的 t_a/t_v/swapchain 测量不存在，故语义修订、
    // 不升版本、名字从此绑定新义；将来若要旧义必须新增列，不得复用这些名字）
    public double dt_observed_ms;  // 【实义】相邻槽到达间隔 T_k−T_{k−1}（ms）；首槽无前值→NaN。（旧义 t_v−t_a 作废）
    public double t_v_present;     // 【实义】本槽 QPC（µs，=T；眼活=0→NaN）。与 t_v_capture 之差=帧龄，0⇔本槽有新帧
    public double t_v_capture;     // 【实义】最近一次新帧的槽 QPC（µs，=capture_ts；无新帧时停在旧值；眼活=0→NaN）
    public double 提交间隔ms;      // 两次提交 API 调的 QPC 差（非播放/呈现时刻差）
    public double u_beacon_p95;    // 【实义】槽间隔抖动 p95 = |dt_observed_ms−20| 最近 64 槽 p95（ms）；无样本→NaN
    public double 提交抖动_p95; // sw_adjacent 提交抖动 p95（非呈现抖动）
    public int 标定有效;        // 1 = 样本 ≥30 且抖动达标
    public int 跳视源;          // 1=自主（v38：证据累积跳视） 2=外部请求 3=控制（巡检/警报/回位；v37 起）
    public long 请求注视号;     // 外部请求号；0=从未收到
    public int 上次视点x;       // 最近一次跳视**之前**的视点（用于「回到原处」）
    public int 上次视点y;
    public double 峰距视点px;   // 周边变化峰离当前视点的像素距离；后端用它判「值不值得撇一眼」
    public double 色峰x, 色峰y, 色峰强;   // 颜色变化峰（rg/by 帧差），与运动峰分开，不合成；**事件量**：无新帧→NaN
    public int 跳视因;          // 0=非自主（外部请求/控制/回位） 1=流峰归属 2=色峰归属 3=证据累积（自主跳视；v38 起初值 0 并真正赋值）
    public int 降级原因;        // bit0 眼降级  bit1 耳降级
    public int 环有效槽;        // 环里已写过多少槽（<= 环长）
    public int 峰事件;          // 内部：这一槽是不是视峰（不进 CSV）
    public int 已配;            // 内部：这一槽的事件已被配对（不进 CSV）
    public long 事件号;         // 本槽首个起音事件号，0 = 本槽无起音
    public int 事件数;          // 本槽里落进了几个起音（≥1 时 事件号 是首号，顺着数）
    public long 起音累计;       // 诊断：检测器自开机以来的起音总数（应等于 Σ事件数）
    public long 同步号;         // 这条同步测量所属的事件号，0 = 未测量
    public long 融合号;         // 这条融合结果归属的起音事件号，0 = 无融合
    public int 块内平坦;        // 墓碑：只描述块内 5ms 子包络的谷/峰，**不参与起音判定**
    public int 包络分辨率ms;    // 事件轴分辨率（5ms 包络帧）
    public int 谱帧移ms;        // 谱轴**帧移**（hop），不是窗长；窗长固定 20 ms
    public const int 谱窗长ms = 20;
    public int 预热;            // 0=环未写满（历史不足） 1=已满
    public double 亮度, 梯度, 动100, 动1s, 动10s, 峰强, 峰x, 峰y;
    // 动*/峰强/峰速 = **变化量**（当前低图与背景 EMA 的差）。要点（v36.1）：
    //  · 无新帧时背景 EMA 仍用最近一帧继续追 → 静止屏上 动100(τ=.1s)/动1s(τ=1s)/动10s(τ=10s)/峰强 会衰减到≈0，
    //    不"保持上值"（旧行为切静止屏后 动1s 会冻在切换前的大值）；亮度/颜色/对比等静态量照旧保持上值。
    //  · 峰位置只在 峰强≥1 码（可测变化）时更新；无新帧槽 = 同一画面无位移 → 峰速=0、峰向=NaN（真测量，不是没测到）。
    public double 颜色R, 颜色G, 颜色B, 色饱和;   // 低层颜色统计（0–255），与亮度同源同门控
    public double 对比;        // 中心-外围对比（DoG）全局均值；人眼的第一手量
    public double 起音强;
    public double 响度, RmsL, RmsR, Ild;
    public double 音高, 重心, 平坦, 周期, HNR, F1, F2, F3;
    public double 同步强, 同步时延ms, 方位;
    public double 视能, 听能;                  // 互相关两侧的能量（判断相关是否可信）
    public 六带值 带六;                        // 六带能量
    public double 事件融合强, 事件置信, 事件时延ms, 事件方位;
    public double 增益, 一致性, 双耳能量;

    // ---- v32：派生量（只从现有量算，不新增采样）----
    public double 峰速x, 峰速y, 峰速, 峰向, 峰向稳;      // 峰轨迹：速度/方向/相干
    public double 亮100, 亮率, 动率, 对比率;            // 100 ms 均值与变化率（每秒）
    public double 亮方差, 对比方差, 边缘密度;           // 空间分布
    public double 谱通量, 起音率, 静音比, 音高斜率;     // 听觉时间/谱

    // ---- v33：全场光流（160×90 底图，16×9 块，±3 搜索）----
    public double 流分x, 流分y, 流强;       // 有效块的平均速度分量 / 速率，px/s
    public double 流向, 流稳, 流有效比;     // 圆周平均方向 / 一致性 / 有效块占比
    public double 流峰x, 流峰y, 流峰速;     // 最快块的位置（归一化）与速度

    // ---- v34：线性光底图（160×90 RGBA，先解码后平均，Rec.709）----
    public double 线性亮度;        // 平Y × 255，线性光
    public double 亮度等效码;      // enc(平Y) × 255，可读/兼容
    public double 亮线方差;        // E[Y²]−E[Y]²，线性
    public double 色R线, 色G线, 色B线;   // 平R/G/B × 255，线性
    public double 色L, 色a, 色b;   // Lab(平均线性色, D65)
    public double 色度C;           // √(a²+b²)
    public double 色相;            // atan2(b,a) 度；C<2 时 NaN
    public double 白占比线, 黑占比线;   // Y>0.95597 / Y<0.005182 的块占比

    // ---- v36：维度补齐 22 字段（只追加在槽尾，前 132 列一列不动）----
    // 全部由现有 低图/色线/补丁/槽环/光流场/18 带/DXGI 帧信息派生，回读增量 0。
    // 语义/单位/NaN 约定（下游必读；未就绪一律 NaN，0 只表示真测量到 0）：
    //  · 低图 = 编码域 601 luma 0–1（**不是线性光**）：朝向/多尺度的对比口径都按编码域。
    //  · 朝向c2/s2 = cos2θe/sin2θe（切线，0°=横线、90°=竖线，合成长度=朝向相干）；
    //    朝向熵 = 8 桶梯度法向直方图的 H/3，桶 22.5°、桶心 0°/22.5°/…/157.5°（折叠 180°）。
    //  · 闪频 = **50 Hz 采样观测到的亮度调制频率**（编码域码值序列，100 ms 栅格零阶保持），
    //    1–25 Hz、Δf=0.195 Hz；f>25 Hz 会折叠（60 Hz 刷新/内容 → 10 Hz 假峰），
    //    **不得**当物理闪烁频率用；闪幅 = (P95−P5)/(P95+P5)，闪纯 = 带内谱峰占比，时谱重心 = 带内加权频率。
    //  · 散度/旋度 [1/s]：块流场（px/s）中心差分 ÷ 160 屏px；旋度正 = 屏幕上顺时针；逐块取中位（抗离群）。
    //  · 谱倾斜 [dB/oct]：18 带幅度²×带宽 = 带功率，10·log10(P) 对 log2(f) 的 LSQ 斜率；
    //    白噪声 ≈ +3、粉红 ≈ 0、红 ≈ −3；静音/单音（平坦<0.05）→ NaN。高频占比 = >4 kHz 带功率占比。
    //  · 更新率Hz：最近 1 s ΣAccumulatedFrames（DXGI 桌面真实更新次数；本机 180 Hz 屏静止内容实测 ≈180）。
    //    眼活且 1 s 窗填满但零更新 → 0（真测量）；眼掉/预热/从未抓到有效帧 → NaN（不把"没抓到"写成 0）。
    //    抓帧滞后ms = median(max(0, t−LastPresentTime))（vsync 提前量可使差为负，年龄 clamp 0）；<5 样本 → NaN。
    //  · 纹理3列在"收到过补丁且眼活"时有效；桌面静止（抓帧超时=内容没变）时旧补丁仍代表当前屏幕，
    //    量保持稳定不置 NaN。结构周期px 用 256² 补丁行/列均值自相关（τ=6..128，r_max<0.3→NaN）。
    public double 朝向c2, 朝向s2, 朝向相干, 朝向熵;      // 结构张量主轴（无卷绕）/相干/8 桶熵
    public double 尺度对比中, 尺度对比粗, 尺度斜率;      // 2 级金字塔 DoG 带通 RMS 对比 + 跨尺度斜率
    public double 闪频, 闪幅, 闪纯, 时谱重心;            // 环亮度 256 槽 FFT（1–25 Hz；观测频率，会混叠）
    public double 散度, 旋度, 运动异质度;                // 32×20 块流场分解（1/s，旋度正=顺时针）
    public double 纹理熵, 结构周期px, 局部对比均;        // 1:1 补丁 LBP/自相关/8×8 局部 Michelson
    public double 谱倾斜, 高频占比, 包络拍频;            // 18 带功率谱倾斜 dB/oct、>4 kHz 占比、响度包络拍频
    public double 更新率Hz, 抓帧滞后ms;                  // DXGI 帧信息：1 s 内 ΣAccumulatedFrames / 抓帧年龄中位

    // ---- v37：补丁引用 + 音频源（只追加在槽尾；像素不进槽，见 图道 v2）----
    // 补丁号/补丁x/补丁y 指向 图道（Patch2.<路号>）最近一张已发布补丁；null 语义用 NaN/0 区分。
    public double 补丁号;   // 图道发布号（偶 2,4,6…）；0 = 本槽无可用补丁
    public double 补丁x;    // 最近一张补丁左上角屏幕 px；补丁号==0 时 NaN
    public double 补丁y;
    public double 音源;     // 0=环回 1=麦克风（v37 保留，不产生） NaN=无音频（耳未活/未配置）

    // ---- v38：18 带滤波器组进槽（只追加在槽尾；与 legacy 带0–5 的 6 带 FFT 是两套分解，命名 带组*）----
    public 十八带组值 带组;  // 带组0..带组17（dB）；NaN = 本槽无有声块/耳掉线

    // ---- v39：立体声声像定位（只追加在槽尾；ABI 176→178）----
    /// <summary>声像x ∈ [−1,+1]：−左 / +右，按全带 L/R 能量比 (ER−EL)/(ER+EL)；NaN = 本槽最后一块 VAD=0 或耳掉。
    /// 注意：这是环回立体声的**声像**（左右电平），不是真实空间方向/距离。
    /// **解耦声明**：声像x 走 18 带常开路径（每 10ms 块 RmsL/RmsR，v39 槽列），**不依赖 Spec2（v43）**；
    /// Spec2/谱模式只影响 v43 听觉特征，停用/降级不影响 声像x/声像置信度 的产出与 NaN 语义。</summary>
    public double 声像x;
    /// <summary>声像置信度 ∈ [0,1]：能量相对 VAD 最小可听级（0.05 RMS）的测量可信度代理（满 1），非统计置信；
    /// NaN 同 声像x。</summary>
    public double 声像置信度;
}

/// <summary>
/// 共享内存块布局：
///   [0,64)            头
///   [槽起, 带起)      500 × 槽二进制
///   [带起, ...)       500 × 18 float（双耳带）
///
/// 写顺序：先写槽与带，最后更新序号。读者按序号取，永远读不到半截。
/// </summary>
static class 共享
{
    public static string 名 = "Taixu.Sense.0";   // 每路一个段，靠段号区分（--路=N）
    public const int 环长 = 500;
    public const int 头长 = 64;
    public const int 带数 = 18;

    // 头内偏移
    public const int 头_魔数 = 0, 头_版本 = 4, 头_槽大小 = 8, 头_环长 = 12;
    public const int 头_序号 = 16, 头_写时刻 = 24, 头_槽起 = 32, 头_带起 = 40;
    public const int 头_字段数 = 48, 头_校验 = 52;

    public const int 魔数 = 0x53454E53;   // "SENS"
    public const int 版本 = 39;           // v39：+2 字段（声像x/声像置信度，立体声声像定位），176→178 列，
                                          // 槽 1336→1352 B，块 704,064→712,064 B（带侧段 500×18 float 不变），回读 71.0 不变；
                                          // 前 176 列顺序/语义不动；Schema 侧段换 .Schema4（容量 11,392→11,520 B，P2-6 避旧段）

    /// <summary>
    /// 通道名原始表。**槽布局只追加，不重排、不删。**
    /// 新增量一律加到末尾；要废弃某个字段就写 NaN 保留槽位，不回收。
    /// 读者只认前 N 个字段也能工作，N 从头的「字段数」里读。
    /// v36.1 起本表只是名字；对外用 通道名（= 列定义 生成），Schema 侧段由同一份 列Meta 生成。
    /// </summary>
    static readonly string[] 名字表 =
    {
        "序号", "T", "眼活", "耳活", "降级原因",        "亮度", "梯度", "动100", "动1s", "动10s", "峰强", "峰x", "峰y",
        "颜色R", "颜色G", "颜色B", "色饱和", "对比",
        "起音强", "响度", "RmsL", "RmsR", "Ild", "Itd",
        "音高", "重心", "平坦", "周期", "HNR", "F1", "F2", "F3",
        "同步强", "同步时延ms", "方位", "视能", "听能",
        "带0", "带1", "带2", "带3", "带4", "带5",
        "事件融合强", "事件置信", "增益", "一致性", "双耳能量",
        "视点x", "视点y", "跳视数",
        "VAD", "SNRdB", "响度dB",
        "听T", "capture_ts", "emit_ts", "clock_domain", "db_reference", "底噪dB", "方位源", "预热",
        "环有效槽", "方位冲突", "方位无效原因", "方位疑", "峰次比", "满量程µs",
        "事件号", "事件数", "起音累计", "同步号", "融合号",
        "块内平坦", "包络分辨率ms", "谱帧移ms",
        "标定中", "标定事件号", "dt_observed_ms", "t_v_present", "t_v_capture", "提交间隔ms",
        "u_beacon_p95", "提交抖动_p95", "标定有效", "跳视源", "请求注视号", "上次视点x", "上次视点y", "峰距视点px", "色峰x", "色峰y", "色峰强", "跳视因",
        "峰速x", "峰速y", "峰速", "峰向", "峰向稳",
        "亮100", "亮率", "动率", "对比率",
        "亮方差", "对比方差", "边缘密度",
        "谱通量", "起音率", "静音比", "音高斜率",
        "流分x", "流分y", "流强", "流向", "流稳", "流有效比", "流峰x", "流峰y", "流峰速",
        "线性亮度", "亮度等效码", "亮线方差", "色R线", "色G线", "色B线",
        "色L", "色a", "色b", "色度C", "色相", "白占比线", "黑占比线",
        // ---- v36：22 个新维度（顺序与 槽二进制 字段、造行 取值一致，只追加）----
        "朝向c2", "朝向s2", "朝向相干", "朝向熵",
        "尺度对比中", "尺度对比粗", "尺度斜率",
        "闪频", "闪幅", "闪纯", "时谱重心",
        "散度", "旋度", "运动异质度",
        "纹理熵", "结构周期px", "局部对比均",
        "谱倾斜", "高频占比", "包络拍频",
        "更新率Hz", "抓帧滞后ms",
        // ---- v37：补丁引用 3 列 + 音源列（顺序与 槽二进制 字段、造行 取值一致，只追加在槽尾）----
        "补丁号", "补丁x", "补丁y", "音源",
        // ---- v38：18 带滤波器组进槽——带组0..带组17（独立命名序列，不和 legacy 带0–5 的 6 带 FFT 混排；
        //      口径/NaN 见 十八带组值 注释；只追加，前 158 列不动）----
        "带组0", "带组1", "带组2", "带组3", "带组4", "带组5", "带组6", "带组7", "带组8",
        "带组9", "带组10", "带组11", "带组12", "带组13", "带组14", "带组15", "带组16", "带组17",
        // ---- v39：立体声声像定位 2 列（只追加；顺序与 槽二进制 字段、造行 一致；ABI 176→178）----
        "声像x", "声像置信度",
    };

    // =====================================================================================
    // Schema 侧段（v36.1 / S1 起；v37 .Schema2；v38 .Schema3；v39 .Schema4）：段名 <名>.Schema4，
    // 容量固定 11,520 = 128 头 + 178×64（v39）。列不随槽变，写端启动一次写满；单一来源 = 列定义[]
    // （名字/单位/速率类/NaN政策/实现状态/消费方位图），通道名 由它生成，启动逐列校验偏移
    // （Marshal.OffsetOf）→ 任一不符打印原因退出（不许静默）。
    // 为什么每换容量就换段名：CreateOrOpen 遇已存在段容量不符会静默沿用旧容量/或建视图失败（P2-6），
    // v39 容量 11,392→11,520 必须避开旧 .Schema3；旧段留给旧读者，不删不改。
    // =====================================================================================
    public const int Schema头长 = 128, Schema列长 = 64;
    public const int Schema魔数 = 0x53434831;   // "SCH1"
    public const int Schema版本 = 1;
    public static string Schema名 => 名 + ".Schema4";
    public static int Schema长 => Schema头长 + 通道名.Length * Schema列长;   // v39：178 列 → 11,520 B

    /// <summary>列元数据（Schema 记录 + 启动自检的单一来源；0 ABI）。</summary>
    public readonly struct 列Meta
    {
        public readonly string 名字;      // 与槽/CSV 列名逐字一致
        public readonly string 单位;      // 规格词表：µs/ms/dB/px/px·s⁻¹/Hz/度/s⁻¹/0–255/0–1/1/…（无量纲写 1）
        public readonly string 字段;      // 槽二进制 字段名（"" = 计算列，无 struct 偏移，Schema 偏移记 0xFFFF）
        public readonly byte 速率类;      // 0每槽 1每新帧 2=100Hz 3=10Hz 4=1Hz 5=事件 6=常数/标签
        public readonly byte NaN政策;     // 0从不 1掉线 2未预热 3不适用 4无事件 5未实现 6退役
        public readonly byte 实现状态;    // 0未实现 1在算未验 2已验（刺激+判据+实测）
        public readonly uint 消费方位图;  // bit0=下游学习器（S1 只记录不判）
        public 列Meta(string 名字, string 单位, string 字段, byte 速率类, byte NaN政策, byte 实现状态, uint 消费方位图)
        {
            this.名字 = 名字; this.单位 = 单位; this.字段 = 字段;
            this.速率类 = 速率类; this.NaN政策 = NaN政策; this.实现状态 = 实现状态; this.消费方位图 = 消费方位图;
        }
    }

    // ---- 列分组（Schema 六项的分类依据；改列定义时同批改这里）----
    static readonly HashSet<string> 计算列 = new(StringComparer.Ordinal) { "序号", "眼活", "耳活" };
    static readonly HashSet<string> 帧率列 = new(StringComparer.Ordinal)
    {
        "亮度","梯度","动100","动1s","动10s","峰强","峰x","峰y","颜色R","颜色G","颜色B","色饱和","对比",
        "流分x","流分y","流强","流向","流稳","流有效比","流峰x","流峰y","流峰速",
        "线性亮度","亮度等效码","亮线方差","色R线","色G线","色B线","色L","色a","色b","色度C","色相",
        "白占比线","黑占比线","朝向c2","朝向s2","朝向相干","朝向熵","尺度对比中","尺度对比粗","尺度斜率",
        "散度","旋度","运动异质度","亮方差","对比方差","边缘密度",
        "峰速x","峰速y","峰速","峰向","峰向稳","色峰x","色峰y","色峰强",
    };
    static readonly HashSet<string> 补丁率列 = new(StringComparer.Ordinal) { "纹理熵", "结构周期px", "局部对比均", "补丁号", "补丁x", "补丁y" };
    static readonly HashSet<string> 秒级列 = new(StringComparer.Ordinal)
    { "闪频","闪幅","闪纯","时谱重心","包络拍频","更新率Hz","抓帧滞后ms" };
    static readonly HashSet<string> 事件列 = new(StringComparer.Ordinal)
    { "起音强","起音率","事件融合强","事件置信","事件时延ms","事件方位","事件号","事件数","起音累计","同步号","融合号","峰事件" };
    static readonly HashSet<string> 标签常数列 = new(StringComparer.Ordinal)
    { "clock_domain","db_reference","满量程µs","包络分辨率ms","谱帧移ms","块内平坦","环有效槽","方位冲突","标定中","标定有效","预热","跳视源","跳视因","方位源","方位无效原因","VAD","降级原因","音源" };
    static readonly HashSet<string> 未预热列 = new(StringComparer.Ordinal)
    { "动1s","动10s","亮100","亮率","动率","对比率","峰速x","峰速y","峰速","峰向","峰向稳",
      "纹理熵","结构周期px","局部对比均","谱倾斜","高频占比","包络拍频","更新率Hz","抓帧滞后ms","闪频","闪幅","闪纯","时谱重心" };
    static readonly HashSet<string> 已验列 = new(StringComparer.Ordinal)
    {   // 官方 3/3（19 条）+ 232 条断言 + v36 逐列刺激实测覆盖到的列
        "序号","T","眼活","耳活","降级原因","亮度","梯度","动100","动1s","动10s","峰强","峰x","峰y",
        "颜色R","颜色G","颜色B","色饱和","对比","起音强","响度","RmsL","RmsR","Ild","Itd",
        "音高","重心","平坦","周期","HNR","F1","F2","F3","同步强","同步时延ms","方位","视能","听能",
        "带0","带1","带2","带3","带4","带5","事件融合强","事件置信","增益","一致性","双耳能量",
        "视点x","视点y","跳视数","VAD","SNRdB","响度dB","听T","capture_ts","emit_ts","clock_domain",
        "db_reference","底噪dB","方位源","预热","环有效槽","方位冲突","方位无效原因","方位疑","峰次比","满量程µs",
        "事件号","事件数","起音累计","同步号","融合号","块内平坦","包络分辨率ms","谱帧移ms",
        "标定中","标定事件号","dt_observed_ms","t_v_present","t_v_capture","提交间隔ms",
        "u_beacon_p95","提交抖动_p95","标定有效","跳视源","请求注视号","上次视点x","上次视点y","峰距视点px",
        "色峰x","色峰y","色峰强","跳视因","峰速x","峰速y","峰速","峰向","峰向稳","亮100","亮率","动率","对比率",
        "亮方差","对比方差","边缘密度","谱通量","起音率","静音比","音高斜率",
        "流分x","流分y","流强","流向","流稳","流有效比","流峰x","流峰y","流峰速",
        "线性亮度","亮度等效码","亮线方差","色R线","色G线","色B线","色L","色a","色b","色度C","色相","白占比线","黑占比线",
        "朝向c2","朝向s2","朝向相干","朝向熵","尺度对比中","尺度对比粗","尺度斜率",
        "闪频","闪幅","闪纯","时谱重心","散度","旋度","运动异质度",
        "纹理熵","结构周期px","局部对比均","谱倾斜","高频占比","包络拍频","更新率Hz","抓帧滞后ms",
        // v37：补丁引用 3 列（H1–H4 + C9 实测）+ 音源列（AU1/AU2 实测）→ 已验
        "补丁号","补丁x","补丁y","音源",
    };
    static readonly Dictionary<string, string> 单位特例 = new(StringComparer.Ordinal)
    {
        ["序号"]="1", ["T"]="µs", ["眼活"]="0–1", ["耳活"]="0–1", ["降级原因"]="位图",
        ["亮度"]="0–255", ["梯度"]="0–255", ["动100"]="0–255", ["动1s"]="0–255", ["动10s"]="0–255",
        ["峰强"]="0–255", ["峰x"]="0–1", ["峰y"]="0–1", ["颜色R"]="0–255", ["颜色G"]="0–255", ["颜色B"]="0–255",
        ["色饱和"]="0–255", ["对比"]="0–255", ["起音强"]="0–1", ["响度"]="0–1", ["RmsL"]="0–1", ["RmsR"]="0–1",
        ["Ild"]="dB", ["Itd"]="样本", ["音高"]="Hz", ["重心"]="Hz", ["平坦"]="0–1", ["周期"]="s", ["HNR"]="dB",
        ["F1"]="Hz", ["F2"]="Hz", ["F3"]="Hz", ["同步强"]="0–1", ["同步时延ms"]="ms", ["方位"]="0–1",
        ["视能"]="0–1", ["听能"]="0–1", ["带0"]="dB", ["带1"]="dB", ["带2"]="dB", ["带3"]="dB", ["带4"]="dB", ["带5"]="dB",
        ["事件融合强"]="0–1", ["事件置信"]="0–1", ["事件时延ms"]="ms", ["事件方位"]="0–1",
        ["增益"]="1", ["一致性"]="0–1", ["双耳能量"]="0–1", ["视点x"]="px", ["视点y"]="px", ["跳视数"]="1",
        ["VAD"]="0–1", ["SNRdB"]="dB", ["响度dB"]="dB", ["听T"]="µs", ["capture_ts"]="µs", ["emit_ts"]="µs",
        ["clock_domain"]="0–3", ["db_reference"]="0–2", ["底噪dB"]="dB", ["方位源"]="0–3", ["预热"]="0–1",
        ["环有效槽"]="1", ["方位冲突"]="0–1", ["方位无效原因"]="0–4", ["方位疑"]="0–1", ["峰次比"]="1", ["满量程µs"]="µs",
        ["事件号"]="1", ["事件数"]="1", ["起音累计"]="1", ["同步号"]="1", ["融合号"]="1",
        ["块内平坦"]="0–1", ["包络分辨率ms"]="ms", ["谱帧移ms"]="ms",
        ["标定中"]="0–1", ["标定事件号"]="1", ["dt_observed_ms"]="ms", ["t_v_present"]="µs", ["t_v_capture"]="µs",
        ["提交间隔ms"]="ms", ["u_beacon_p95"]="ms", ["提交抖动_p95"]="ms", ["标定有效"]="0–1",
        ["跳视源"]="0–2", ["请求注视号"]="1", ["上次视点x"]="px", ["上次视点y"]="px", ["峰距视点px"]="px",
        ["色峰x"]="0–1", ["色峰y"]="0–1", ["色峰强"]="ΔE", ["跳视因"]="0–3",
        ["峰速x"]="px·s⁻¹", ["峰速y"]="px·s⁻¹", ["峰速"]="px·s⁻¹", ["峰向"]="度", ["峰向稳"]="0–1",
        ["亮100"]="0–255", ["亮率"]="0–255·s⁻¹", ["动率"]="0–255·s⁻¹", ["对比率"]="0–255·s⁻¹",
        ["亮方差"]="码值²", ["对比方差"]="码值²", ["边缘密度"]="0–1",
        ["谱通量"]="0–1", ["起音率"]="个/s", ["静音比"]="0–1", ["音高斜率"]="Hz/s",
        ["流分x"]="px·s⁻¹", ["流分y"]="px·s⁻¹", ["流强"]="px·s⁻¹", ["流向"]="度", ["流稳"]="0–1", ["流有效比"]="0–1",
        ["流峰x"]="0–1", ["流峰y"]="0–1", ["流峰速"]="px·s⁻¹",
        ["线性亮度"]="0–255", ["亮度等效码"]="0–255", ["亮线方差"]="1", ["色R线"]="0–255", ["色G线"]="0–255", ["色B线"]="0–255",
        ["色L"]="1", ["色a"]="1", ["色b"]="1", ["色度C"]="1", ["色相"]="度", ["白占比线"]="0–1", ["黑占比线"]="0–1",
        ["朝向c2"]="−1–1", ["朝向s2"]="−1–1", ["朝向相干"]="0–1", ["朝向熵"]="0–1",
        ["尺度对比中"]="0–1", ["尺度对比粗"]="0–1", ["尺度斜率"]="1",
        ["闪频"]="Hz", ["闪幅"]="0–1", ["闪纯"]="0–1", ["时谱重心"]="Hz",
        ["散度"]="s⁻¹", ["旋度"]="s⁻¹", ["运动异质度"]="0–1",
        ["纹理熵"]="0–1", ["结构周期px"]="px", ["局部对比均"]="0–1",
        ["谱倾斜"]="dB/oct", ["高频占比"]="0–1", ["包络拍频"]="Hz",
        ["更新率Hz"]="Hz", ["抓帧滞后ms"]="ms",
        // v37 追加 4 列
        ["补丁号"]="1", ["补丁x"]="px", ["补丁y"]="px", ["音源"]="0–1",
        // v38 追加 18 带滤波器组（与 legacy 带0–5 同单位 dB，但不同分解；见 十八带组值 注释）
        ["带组0"]="dB", ["带组1"]="dB", ["带组2"]="dB", ["带组3"]="dB", ["带组4"]="dB", ["带组5"]="dB",
        ["带组6"]="dB", ["带组7"]="dB", ["带组8"]="dB", ["带组9"]="dB", ["带组10"]="dB", ["带组11"]="dB",
        ["带组12"]="dB", ["带组13"]="dB", ["带组14"]="dB", ["带组15"]="dB", ["带组16"]="dB", ["带组17"]="dB",
        // v39 追加 2 列：声像（左右电平比）/置信度（无量纲）
        ["声像x"]="−1–1", ["声像置信度"]="0–1",
    };

    static readonly Dictionary<string, int> 偏移表 = 建偏移表();
    public static readonly 列Meta[] 列定义 = 建列定义();
    public static readonly string[] 通道名 = 列名数组(列定义);

    static Dictionary<string, int> 建偏移表()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in typeof(槽二进制).GetFields(BindingFlags.Public | BindingFlags.Instance))
            d[f.Name] = (int)Marshal.OffsetOf<槽二进制>(f.Name);
        int 带基 = (int)Marshal.OffsetOf<槽二进制>("带六");
        foreach (var f in typeof(六带值).GetFields(BindingFlags.Public | BindingFlags.Instance))
            d["带" + f.Name.Substring(1)] = 带基 + (int)Marshal.OffsetOf<六带值>(f.Name);
        int 带组基 = (int)Marshal.OffsetOf<槽二进制>("带组");
        foreach (var f in typeof(十八带组值).GetFields(BindingFlags.Public | BindingFlags.Instance))
            d["带组" + f.Name.Substring(1)] = 带组基 + (int)Marshal.OffsetOf<十八带组值>(f.Name);
        return d;
    }

    static string[] 列名数组(列Meta[] m)
    {
        var a = new string[m.Length];
        for (int i = 0; i < m.Length; i++) a[i] = m[i].名字;
        return a;
    }

    /// <summary>Schema 里显示的槽二进制字段路径（带0–5 → 带六.bN；带组0–17 → 带组.bN；其余同名）。</summary>
    static string 槽字段名(string n)
    {
        if (n.StartsWith("带组") && int.TryParse(n.AsSpan(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bj))
            return "带组.b" + bj.ToString(CultureInfo.InvariantCulture);
        if (n.StartsWith("带") && int.TryParse(n.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bi))
            return "带六.b" + bi.ToString(CultureInfo.InvariantCulture);   // legacy 带0–5（6 带 FFT）
        return n;
    }

    static 列Meta[] 建列定义()
    {
        var a = new 列Meta[名字表.Length];
        for (int i = 0; i < 名字表.Length; i++)
        {
            string n = 名字表[i];
            bool 计算 = 计算列.Contains(n);
            string 字段 = "";
            if (!计算 && 偏移表.ContainsKey(n)) 字段 = 槽字段名(n);
            string 单位 = 单位特例.TryGetValue(n, out var u) ? u : "1";
            byte 速率 = 标签常数列.Contains(n) ? (byte)6 : 事件列.Contains(n) ? (byte)5
                      : 秒级列.Contains(n) ? (byte)4 : 补丁率列.Contains(n) ? (byte)3
                      : 帧率列.Contains(n) ? (byte)1 : (byte)0;
            byte nan = 事件列.Contains(n) ? (byte)4 : 未预热列.Contains(n) ? (byte)2
                     : 标签常数列.Contains(n) ? (byte)(n == "方位冲突" ? 6 : 3) : (byte)1;
            if (n == "序号" || n == "T" || n == "眼活" || n == "耳活" || n == "预热" || n == "clock_domain" || n == "db_reference"
                || n == "满量程µs" || n == "包络分辨率ms" || n == "谱帧移ms" || n == "环有效槽" || n == "块内平坦")
                nan = 0;   // 从不 NaN
            // v37：补丁 3 列 + 音源 的 NaN 语义（补丁号 0=无补丁，从不为 NaN；x/y 无补丁→NaN；音源 无音频→NaN）
            if (n == "补丁号") nan = 0;
            else if (n == "补丁x" || n == "补丁y") nan = 4;
            else if (n == "音源") nan = 1;
            byte 状 = 已验列.Contains(n) ? (byte)2 : (byte)1;
            a[i] = new 列Meta(n, 单位, 字段, 速率, nan, 状, 1u);
        }
        return a;
    }

    /// <summary>计算列（序号/眼活/耳活）没有 struct 偏移，Schema 里记 0xFFFF。</summary>
    public const ushort 偏移_计算列 = 0xFFFF;

    /// <summary>头 FNV-1a（跳过 +32 的 FNV 字段本身），覆盖整个 schema 字节数组。</summary>
    public static uint SchemaFNV(byte[] b)
    {
        uint h = 2166136261;
        for (int i = 0; i < b.Length; i++)
        {
            if (i >= 32 && i < 36) continue;
            h ^= b[i]; h *= 16777619;
        }
        return h;
    }

    /// <summary>把 schema 写进一块 11,392 B 的视图（写端启动一次；v38 = 128 + 176×64）。</summary>
    public static void 写Schema(MemoryMappedViewAccessor va, int 槽大小, int 校验和, long 写端QPC)
    {
        int n列 = 通道名.Length;
        int 总 = Schema头长 + n列 * Schema列长;
        var b = new byte[总];
        void I32(int off, int v) => BitConverter.GetBytes(v).CopyTo(b, off);
        void U32(int off, uint v) => BitConverter.GetBytes(v).CopyTo(b, off);
        void I16(int off, short v) => BitConverter.GetBytes(v).CopyTo(b, off);
        void U16(int off, ushort v) => BitConverter.GetBytes(v).CopyTo(b, off);
        void I64(int off, long v) => BitConverter.GetBytes(v).CopyTo(b, off);
        U32(0, (uint)Schema魔数);
        U16(4, (ushort)Schema版本);
        U16(6, (ushort)版本);
        I32(8, 槽大小);
        I32(12, n列);
        I32(16, Schema列长);
        I32(20, 校验和);
        I64(24, 写端QPC);
        U32(32, 0);   // FNV 稍后回填
        for (int i = 0; i < n列; i++)
        {
            var m = 列定义[i];
            int 基 = Schema头长 + i * Schema列长;
            U16(基 + 0, (ushort)i);
            ushort 偏移 = 偏移_计算列;
            if (!计算列.Contains(m.名字) && 偏移表.TryGetValue(m.名字, out int off)) 偏移 = (ushort)off;
            U16(基 + 2, 偏移);
            U32(基 + 4, m.消费方位图);
            var 名 = Encoding.UTF8.GetBytes(m.名字);
            Array.Copy(名, 0, b, 基 + 8, Math.Min(名.Length, 32));
            var 单 = Encoding.UTF8.GetBytes(m.单位);
            Array.Copy(单, 0, b, 基 + 40, Math.Min(单.Length, 8));
            b[基 + 48] = Dtype(m.名字);
            b[基 + 49] = m.速率类;
            b[基 + 50] = m.NaN政策;
            b[基 + 51] = m.实现状态;
        }
        U32(32, SchemaFNV(b));
        va.WriteArray(0, b, 0, b.Length);
    }

    static byte Dtype(string 名)
    {
        if (名 == "序号" || 名 == "T" || 名 == "听T" || 名 == "capture_ts" || 名 == "emit_ts"
            || 名 == "dt_observed_ms" || 名 == "t_v_present" || 名 == "t_v_capture" || 名 == "u_beacon_p95"
            || 名 == "提交间隔ms" || 名 == "提交抖动_p95") return 2;   // double
        if (!偏移表.ContainsKey(名) || 名.StartsWith("带")) return 2;   // 计算列/带 = double（序号 int64）
        var f = typeof(槽二进制).GetField(名);
        if (f == null) return 2;
        if (f.FieldType == typeof(double)) return 2;
        if (f.FieldType == typeof(int)) return 1;
        if (f.FieldType == typeof(long)) return 3;
        return 2;
    }

    /// <summary>校验 schema 与本地 ABI（0=ok，非 0=原因码）。读端硬拒依据。</summary>
    public static int 验Schema(MemoryMappedViewAccessor va, int 槽大小, out string 原因)
    {
        原因 = "";
        int n列 = 通道名.Length;
        int 总 = Schema头长 + n列 * Schema列长;
        var b = new byte[总];
        va.ReadArray(0, b, 0, 总);
        uint 魔 = BitConverter.ToUInt32(b, 0);
        if (魔 != (uint)Schema魔数) { 原因 = $"魔数 0x{魔:X8} != SCH1"; return 1; }
        if (BitConverter.ToUInt16(b, 4) != Schema版本) { 原因 = "schema 版本不符"; return 2; }
        if (BitConverter.ToUInt16(b, 6) != 版本) { 原因 = $"写端槽版本 {BitConverter.ToUInt16(b, 6)} != 本地 {版本}"; return 3; }
        if (BitConverter.ToInt32(b, 8) != 槽大小) { 原因 = "槽大小不符"; return 4; }
        if (BitConverter.ToInt32(b, 12) != n列) { 原因 = $"列数 {BitConverter.ToInt32(b, 12)} != {n列}"; return 5; }
        if (BitConverter.ToInt32(b, 16) != Schema列长) { 原因 = "列记录长不符"; return 6; }
        if (BitConverter.ToInt32(b, 20) != 校验和(槽大小)) { 原因 = "槽校验和不符（版本/通道名已变）"; return 7; }
        uint 存 = BitConverter.ToUInt32(b, 32);
        if (存 != SchemaFNV(b)) { 原因 = "头 FNV 校验失败（schema 被改坏）"; return 8; }
        for (int i = 0; i < n列; i++)
        {
            int 基 = Schema头长 + i * Schema列长;
            int 实列 = BitConverter.ToUInt16(b, 基 + 0);
            if (实列 != i) { 原因 = $"第 {i} 列列号={实列}"; return 9; }
            string 名 = Encoding.UTF8.GetString(b, 基 + 8, 32).TrimEnd('\0');
            if (名 != 通道名[i]) { 原因 = $"第 {i} 列名 '{名}' != '{通道名[i]}'"; return 10; }
            ushort 偏移 = BitConverter.ToUInt16(b, 基 + 2);
            ushort 应 = 偏移_计算列;
            if (!计算列.Contains(名) && 偏移表.TryGetValue(名, out int off)) 应 = (ushort)off;
            if (偏移 != 应) { 原因 = $"第 {i} 列 '{名}' 偏移 {偏移} != {应}"; return 11; }
            if (b[基 + 49] > 6 || b[基 + 50] > 6 || b[基 + 51] > 2 || b[基 + 48] > 3)
            { 原因 = $"第 {i} 列 '{名}' 六项字段出现 0xFF/越界"; return 12; }
            if (b[基 + 40] == 0) { 原因 = $"第 {i} 列 '{名}' 单位为空"; return 13; }
        }
        return 0;
    }

    public static long 块长()
    {
        int 槽大小 = Marshal.SizeOf<槽二进制>();
        return 头长 + (long)环长 * 槽大小 + (long)环长 * 带数 * 4;
    }

    /// <summary>
    /// ABI 校验和：通道名序列 + 槽大小。
    /// 单结构体只堵了「漏字段」，堵不了「布局漂移」——读者算一遍对不上就拒绝解析。
    /// </summary>
    public static int 校验和(int 槽大小)
    {
        uint h = 2166136261;
        foreach (var n in 通道名)
            foreach (var c in n) { h ^= c; h *= 16777619; }
        h ^= (uint)版本; h *= 16777619;      // 版本折进校验和：同名换义时旧读者必须拒解析
        h ^= (uint)槽大小; h *= 16777619;
        return (int)h;
    }
}

sealed class 共享写 : IDisposable
{
    readonly MemoryMappedFile _mmf;
    readonly MemoryMappedViewAccessor _va;
    // Schema 侧段必须保持句柄打开，否则命名段随 using 作用域销毁 → 读端 OpenExisting 找不到
    readonly MemoryMappedFile _schemaMmf;
    readonly MemoryMappedViewAccessor _schemaVa;
    readonly int 槽大小;
    readonly long 槽起, 带起;

    public 共享写()
    {
        槽大小 = Marshal.SizeOf<槽二进制>();
        long 总 = 共享.块长();
        _mmf = MemoryMappedFile.CreateOrOpen(共享.名, 总, MemoryMappedFileAccess.ReadWrite);
        _va = _mmf.CreateViewAccessor(0, 总, MemoryMappedFileAccess.ReadWrite);
        槽起 = 共享.头长;
        带起 = 槽起 + (long)共享.环长 * 槽大小;

        _va.Write(共享.头_魔数, 共享.魔数);
        _va.Write(共享.头_版本, 共享.版本);
        _va.Write(共享.头_槽大小, 槽大小);
        _va.Write(共享.头_环长, 共享.环长);
        _va.Write(共享.头_槽起, 槽起);
        _va.Write(共享.头_带起, 带起);
        _va.Write(共享.头_字段数, 共享.通道名.Length);
        int 校验 = 共享.校验和(槽大小);
        _va.Write(共享.头_校验, 校验);

        // ---- v36.1 S1：Schema 侧段（启动写一次；0 ABI）。写失败/自检不符 → 打印原因退出，不许静默 ----
        try
        {
            _schemaMmf = MemoryMappedFile.CreateOrOpen(共享.Schema名, 共享.Schema长, MemoryMappedFileAccess.ReadWrite);
            _schemaVa = _schemaMmf.CreateViewAccessor(0, 共享.Schema长, MemoryMappedFileAccess.ReadWrite);
            共享.写Schema(_schemaVa, 槽大小, 校验, 钟.微秒());
            int 码 = 共享.验Schema(_schemaVa, 槽大小, out string 因);
            if (码 != 0)
            {
                Console.WriteLine($"[SCHEMA] 自检失败 code={码}：{因}");
                Environment.Exit(9);
            }
            Console.WriteLine($"schema: {共享.通道名.Length} 列 校验和 0x{校验:X8} 段={共享.Schema名} {共享.Schema长} B（128 头 + {共享.通道名.Length}×64，偏移逐列核对 ok）");
        }
        catch (Exception e)
        {
            Console.WriteLine("[SCHEMA] 写失败：" + e.Message);
            Environment.Exit(9);
        }
    }

    public void 写(long 序号, ref 槽二进制 s, float[] 带18)
    {
        int i = (int)(序号 % 共享.环长);
        _va.Write(槽起 + (long)i * 槽大小, ref s);
        _va.WriteArray(带起 + (long)i * 共享.带数 * 4, 带18, 0, 共享.带数);
        _va.Write(共享.头_序号, 序号 + 1);        // 最后才发布
        _va.Write(共享.头_写时刻, 钟.微秒());
    }

    public void Dispose()
    {
        _schemaVa?.Dispose();
        _schemaMmf?.Dispose();
        _va?.Dispose();
        _mmf?.Dispose();
    }
}

/// <summary>读端：同一块内存，取「现在」或最近 N 槽，按 CSV 打出来。</summary>
static class 共享读
{
    public static int 跑(string[] args)
    {
        int 秒 = 10;
        if (args.Length > 1) int.TryParse(args[1], out 秒);
        int 要 = Math.Max(1, Math.Min(共享.环长, 秒 * 50));

        MemoryMappedFile mmf;
        try
        {
            mmf = MemoryMappedFile.OpenExisting(共享.名, MemoryMappedFileRights.Read);
        }
        catch
        {
            Console.WriteLine($"打不开共享内存「{共享.名}」——感官进程是不是没在跑？");
            return 2;
        }

        using (mmf)
        using (var va = mmf.CreateViewAccessor(0, 共享.块长(), MemoryMappedFileAccess.Read))
        {
            int 魔 = va.ReadInt32(共享.头_魔数);
            if (魔 != 共享.魔数) { Console.WriteLine($"魔数不对：0x{魔:X8}"); return 3; }
            int 版本 = va.ReadInt32(共享.头_版本);
            int 槽大小 = va.ReadInt32(共享.头_槽大小);
            int 环长 = va.ReadInt32(共享.头_环长);
            long 槽起 = va.ReadInt64(共享.头_槽起);
            long 带起 = va.ReadInt64(共享.头_带起);
            long 序号 = va.ReadInt64(共享.头_序号);
            long 写时刻 = va.ReadInt64(共享.头_写时刻);
            int 字段数 = va.ReadInt32(共享.头_字段数);
            int 校验 = va.ReadInt32(共享.头_校验);

            int 应槽大小 = Marshal.SizeOf<槽二进制>();
            int 应校验 = 共享.校验和(应槽大小);
            if (槽大小 != 应槽大小 || 字段数 != 共享.通道名.Length || 校验 != 应校验)
            {
                Console.WriteLine($"# ABI 不匹配，拒绝解析：");
                Console.WriteLine($"#   槽大小 {槽大小} vs 本地 {应槽大小}");
                Console.WriteLine($"#   字段数 {字段数} vs 本地 {共享.通道名.Length}");
                Console.WriteLine($"#   校验 {校验} vs 本地 {应校验}（写端 v{版本} 与读端不同版本）");
                return 4;
            }

            // ---- v36.1 S1：Schema 侧段校验（有则硬核对；缺失=旧写端，S1 兼容窗口回退内置表）----
            // 注意：CSV 前只能有**一行** # 注释（验收/读端按第 2 行当表头），schema 状态并进这一行。
            string schema注 = "";
            try
            {
                using var sm = MemoryMappedFile.OpenExisting(共享.Schema名, MemoryMappedFileRights.Read);
                using var sv = sm.CreateViewAccessor(0, 共享.Schema长, MemoryMappedFileAccess.Read);
                int 码 = 共享.验Schema(sv, 槽大小, out string 因);
                if (码 != 0)
                {
                    Console.WriteLine($"# Schema 与槽头不一致（code={码}：{因}），拒绝解析（防布局漂移）");
                    return 5;
                }
                schema注 = $" ｜ schema {共享.通道名.Length} 列 0x{应校验:X8} {共享.Schema长}B 偏移/名字/FNV ok";
            }
            catch (System.IO.FileNotFoundException)
            {
                schema注 = $" ｜ 无 schema 侧段（{共享.Schema名}），退回内置通道名表";
            }

            Console.WriteLine($"# 共享 {共享.名} v{版本} 槽大小{槽大小} 字段数{字段数} 环{环长} 序号{序号} 写于{写时刻}µs{schema注}");
            Console.WriteLine(string.Join(",", 共享.通道名));

            // v37 稳健化：读整环（要=环长）时与写端竞争——写端每 20 ms 覆盖最老一槽，
            // 读者若正读那一槽会拿到"下一圈"的数据（实测：动10s 预热/动率恒等式各挂 1 槽）。
            // 两段读：先缓冲，再读一次 头_序号，丢掉可能被覆盖/正在写的行（k <= 序号2−环长），其余照打。
            long 起 = Math.Max(0, 序号 - 要);
            var 行 = new List<string>((int)(序号 - 起));
            var s = new 槽二进制();
            for (long k = 起; k < 序号; k++)
            {
                int i = (int)(k % 环长);
                va.Read(槽起 + (long)i * 槽大小, out s);
                行.Add(造行(s, k));
            }
            long 序号2 = va.ReadInt64(共享.头_序号);
            long 危 = 序号2 - 环长;      // k <= 危：本次读期间可能被写端覆盖或正在写
            for (int z = 0; z < 行.Count; z++)
            {
                if (起 + z <= 危) continue;
                Console.WriteLine(行[z]);
            }
        }
        return 0;
    }

    /// <summary>一槽 → 一行 CSV。</summary>
    static string 造行(槽二进制 s, long k)
    {
        int 眼 = (s.旗标 & 1) != 0 ? 1 : 0;
        int 耳 = (s.旗标 & 2) != 0 ? 1 : 0;
        var 值 = new object[]
        {
            k, s.T, 眼, 耳, s.降级原因,
            s.亮度, s.梯度, s.动100, s.动1s, s.动10s, s.峰强, s.峰x, s.峰y,
            s.颜色R, s.颜色G, s.颜色B, s.色饱和, s.对比,
            s.起音强, s.响度, s.RmsL, s.RmsR, s.Ild, s.Itd,
            s.音高, s.重心, s.平坦, s.周期, s.HNR, s.F1, s.F2, s.F3,
            s.同步强, s.同步时延ms, s.方位, s.视能, s.听能,
            s.带六.b0, s.带六.b1, s.带六.b2, s.带六.b3, s.带六.b4, s.带六.b5,
            s.事件融合强, s.事件置信, s.增益, s.一致性, s.双耳能量,
            s.视点x, s.视点y, s.跳视数,
            s.VAD, s.SNRdB, s.响度dB,
            s.听T, s.capture_ts, s.emit_ts, s.clock_domain, s.db_reference,
            s.底噪dB, s.方位源, s.预热,
            s.环有效槽, s.方位冲突, s.方位无效原因, s.方位疑, s.峰次比, s.满量程µs,
            s.事件号, s.事件数, s.起音累计, s.同步号, s.融合号,
            s.块内平坦, s.包络分辨率ms, s.谱帧移ms,
            s.标定中, s.标定事件号, s.dt_observed_ms, s.t_v_present, s.t_v_capture, s.提交间隔ms,
            s.u_beacon_p95, s.提交抖动_p95, s.标定有效, s.跳视源, s.请求注视号, s.上次视点x, s.上次视点y, s.峰距视点px, s.色峰x, s.色峰y, s.色峰强, s.跳视因,
            s.峰速x, s.峰速y, s.峰速, s.峰向, s.峰向稳,
            s.亮100, s.亮率, s.动率, s.对比率,
            s.亮方差, s.对比方差, s.边缘密度,
            s.谱通量, s.起音率, s.静音比, s.音高斜率,
            s.流分x, s.流分y, s.流强, s.流向, s.流稳, s.流有效比, s.流峰x, s.流峰y, s.流峰速,
            s.线性亮度, s.亮度等效码, s.亮线方差, s.色R线, s.色G线, s.色B线,
            s.色L, s.色a, s.色b, s.色度C, s.色相, s.白占比线, s.黑占比线,
            s.朝向c2, s.朝向s2, s.朝向相干, s.朝向熵,
            s.尺度对比中, s.尺度对比粗, s.尺度斜率,
            s.闪频, s.闪幅, s.闪纯, s.时谱重心,
            s.散度, s.旋度, s.运动异质度,
            s.纹理熵, s.结构周期px, s.局部对比均,
            s.谱倾斜, s.高频占比, s.包络拍频,
            s.更新率Hz, s.抓帧滞后ms,
            // ---- v37：补丁引用 + 音源（只追加；顺序与 通道名/结构体 一致）----
            s.补丁号, s.补丁x, s.补丁y, s.音源,
            // ---- v38：18 带滤波器组进槽——带组0..带组17（只追加；顺序与 通道名/结构体 一致）----
            s.带组.b0, s.带组.b1, s.带组.b2, s.带组.b3, s.带组.b4, s.带组.b5,
            s.带组.b6, s.带组.b7, s.带组.b8, s.带组.b9, s.带组.b10, s.带组.b11,
            s.带组.b12, s.带组.b13, s.带组.b14, s.带组.b15, s.带组.b16, s.带组.b17,
            // ---- v39：声像 2 列（只追加；顺序与 通道名/结构体 一致）----
            s.声像x, s.声像置信度,
        };
        if (值.Length != 共享.通道名.Length)
            return $"# 字段数不匹配：值 {值.Length} vs 名 {共享.通道名.Length}";
        var sb = new StringBuilder(512);
        for (int z = 0; z < 值.Length; z++)
        {
            if (z > 0) sb.Append(',');
            sb.Append(Convert.ToString(值[z], CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>持续记录：每秒扫一次环，把新槽追加到文件。实战用。</summary>
    public static int 记录(string 路径, int 分钟)
    {
        bool 新文件 = !File.Exists(路径) || new FileInfo(路径).Length == 0;
        using var w = new StreamWriter(路径, append: true, new UTF8Encoding(false));
        if (新文件) { w.WriteLine(string.Join(",", 共享.通道名)); w.Flush(); }

        long 上次 = -1;
        var 停 = DateTime.UtcNow.AddMinutes(分钟);
        long 写了 = 0;
        Console.WriteLine($"记录中 → {路径}（{分钟} 分钟，Ctrl+C 停）");
        while (DateTime.UtcNow < 停)
        {
            try
            {
                using var mmf = MemoryMappedFile.OpenExisting(共享.名, MemoryMappedFileRights.Read);
                using var va = mmf.CreateViewAccessor(0, 共享.块长(), MemoryMappedFileAccess.Read);
                if (va.ReadInt32(共享.头_魔数) != 共享.魔数) { Thread.Sleep(1000); continue; }
                int 槽大小 = va.ReadInt32(共享.头_槽大小);
                int 环长 = va.ReadInt32(共享.头_环长);
                long 槽起 = va.ReadInt64(共享.头_槽起);
                long 序号 = va.ReadInt64(共享.头_序号);
                if (槽大小 != Marshal.SizeOf<槽二进制>()) { Console.WriteLine("# ABI 不匹配"); return 4; }
                // v36.1：记录模式也核对 Schema（有则硬拒，缺失回退内置表不阻断）
                try
                {
                    using var sm = MemoryMappedFile.OpenExisting(共享.Schema名, MemoryMappedFileRights.Read);
                    using var sv = sm.CreateViewAccessor(0, 共享.Schema长, MemoryMappedFileAccess.Read);
                    int 码 = 共享.验Schema(sv, 槽大小, out string 因);
                    if (码 != 0) { Console.WriteLine($"# Schema 不一致 code={码}：{因}，停止记录"); return 5; }
                }
                catch (System.IO.FileNotFoundException) { Console.WriteLine("# 无 schema 侧段，退回内置通道名表（v36.1 兼容窗口）"); }

                if (上次 < 0) 上次 = Math.Max(0, 序号 - 环长);
                long 起 = Math.Max(上次, 序号 - 环长);   // 落后太多就只补环内
                var s = new 槽二进制();
                var 行 = new List<string>();
                for (long k = 起; k < 序号; k++)
                {
                    va.Read(槽起 + (long)(k % 环长) * 槽大小, out s);
                    行.Add(造行(s, k));
                }
                // v37：与 共享读.跑 同一条护栏——补读一整环时最老一槽可能正被写端覆盖，跳过 k<=序号2−环长
                long 序号2 = va.ReadInt64(共享.头_序号);
                long 危 = 序号2 - 环长;
                for (int z = 0; z < 行.Count; z++)
                {
                    long k = 起 + z;
                    if (k <= 危) continue;
                    w.WriteLine(行[z]);
                    写了++;
                }
                if (序号 > 上次)
                {
                    上次 = 序号;
                    w.Flush();
                    Console.WriteLine($"  +{写了} 行，序号 {序号}");
                }
            }
            catch (FileNotFoundException) { Console.WriteLine("  （写端没在跑，等）"); }
            catch (Exception e) { Console.WriteLine("  异常 " + e.Message); }
            Thread.Sleep(1000);
        }
        return 0;
    }
}

// =====================================================================================
// v41：光流局部化 —— 独立段 Taixu.Sense.Flow2.<路>（不改槽 ABI）
// 目的：让"小物体的运动"能从数据里看见（32×20 格，每格屏幕 px/s），而不是只有全局平均。
// 布局：128 B 头 + 32×20 格 × float2(vx,vy) = 5,248 B；每槽整段重写（50 Hz → 写映射 256 KB/s，
// GPU→CPU 回读 +0）；seqlock 防撕裂（发布号奇=写中/偶=可读 + 头 FNV 校验 + 读者重试）。
// 单位/符号：屏幕 px/s，+vx 向右、+vy 向下（= 低图像素速度 ×8 屏px ×50 Hz，与槽 流分x/流分y 同口径）。
// 无效格：vx=vy=NaN（有效格门控同现有 流有：ρ/λ1 等）。无位图（用 NaN 表达有效位，简化）。
// =====================================================================================

/// <summary>v41 Flow2 段头（恰 128 B；小端；布局改动必须升版本）。
/// v44.7g2r P1 → 版本 3：**布局/长度不变**（仍 128 B 头 + 5,120 B 载荷），只在原 保留 区落新统计/置信：
///   +56 double 置信均 / +64 double 低信占比 / +72 i64 引擎(0=旧版无统计,2=NVOF) / +80 i64 GPU微秒 / +88 i64 回读字节。
/// 回退档（--光流=旧块流）这 5 个字段保持 0、版本仍写 3（ABI 换代）→ 除 版本 外与原 v44.2e 头逐字节一致。</summary>
[StructLayout(LayoutKind.Sequential)]
struct 流场头
{
    public uint 魔数;          // +0  'FLW2' = 0x32574C46
    public ushort 版本;        // +4   v3（NVOF 统计）
    public ushort 头长;        // +6  = 128
    public int 格X;            // +8  = 32
    public int 格Y;            // +12 = 20
    public int 槽版本;         // +16 = 共享.版本（与槽 ABI 对齐）
    public int 格字节;         // +20 = 8
    public int 有效格数;       // +24
    public int 头校验;         // +28 FNV-1a(头[0..28))（布局常量校验，不含动态字段）
    public long 发布号;        // +32 seqlock：奇=写中/偶=可读
    public long 写QPC;         // +40 µs（与槽 T 同钟）
    public long 槽序号;        // +48
    public double 置信均;      // +56 v3：有效格平均置信 0..1（0 = 该槽无 NVOF 统计/回退档）
    public double 低信占比;    // +64 v3：有效格中 置信<0.3 占比（0 = 未测）
    public long 引擎;          // +72 v3：2=NVOF 硬件光流；0=旧版/回退档（保 v44.2e 头字节一致）
    public long GPU微秒;       // +80 v3：引擎 execute+归约+回读 µs/帧（0 = 未测）
    public long 回读字节;      // +88 v3：该实现每帧回读字节（5,136 = 5,120 网格 + 16 统计）
    public long 保留5;         // +96
    public long 保留6;         // +104
    public long 保留7;         // +112
    public long 保留8;         // +120
}

/// <summary>v44.7g2r P1：Flow2 v3 新统计（写端→段头）。回退档传 default（全 0）以保持 v44.2e 头字节一致。</summary>
struct 流场v3统计
{
    public double 置信均;      // 有效格平均置信 0..1
    public double 低信占比;    // 有效格中 置信<0.3 占比
    public long 引擎;          // 2 = NVOF 硬件光流
    public long GPU微秒;       // 本帧 引擎+归约+回读 µs
    public long 回读字节;      // 每帧回读字节（5,120+16）
}

/// <summary>v41 Flow2 写端/读端。单写端（感官进程）；读者按发布号双读 + 头校验防撕裂。</summary>
static class 流场道
{
    public static string 名 = "Taixu.Sense.Flow2.0";   // 路号后缀与槽段一致（--路=N）
    public const int 魔数 = 0x32574C46;                // 'FLW2'
    // v44.7g2r P1：v1 → v3（v2 未发布）。布局不变（128 B 头 + 5,120 B 载荷），新增头统计/置信字段（原 保留 区）。
    // 版本随实际段（本构建两种光流引擎都写 v3；回退档新统计字段为 0）。
    public const int 版本 = 3;
    public const int 格X = 32, 格Y = 20, 格总 = 格X * 格Y, 格字节 = 8;
    public static readonly int 头长 = Marshal.SizeOf<流场头>();   // 128
    public const int 载荷B = 格总 * 格字节;                       // 5,120
    public static readonly int 块长 = 头长 + 载荷B;               // 5,248

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static long _发布号;
    static string? _坏因;
    static readonly byte[] _头字节 = new byte[128];
    static readonly byte[] _载荷字节 = new byte[载荷B];   // v41：整段 payload 一次 WriteArray（缩短 seqlock 写窗口）

    static 流场道()
    {
        if (头长 != 128) throw new InvalidOperationException($"Flow2 头长必须 128 B，实际 {头长} B（布局漂移）");
        if (载荷B != 5120) throw new InvalidOperationException($"Flow2 载荷必须 5,120 B，实际 {载荷B} B");
    }

    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    /// <summary>写端启动建段；成功后启动行打印段名/尺寸。失败打印原因不静默（传感器其余功能继续）。</summary>
    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            long 发布 = _va.ReadInt64(32);
            if ((发布 & 1) != 0) { _va.Write(32, 0L); Thread.MemoryBarrier(); _发布号 = 0; }
            else _发布号 = 发布;
            // 布局头（发布号保持当前偶值）+ payload 全 NaN（未写前即"整场无效"，不伪造 0 速度）
            var 空 = 新头(0, 0, 0, 0);
            _va.Write(0, ref 空);
            for (int i = 0; i < 格总; i++) { _va.Write(头长 + i * 格字节, float.NaN); _va.Write(头长 + i * 格字节 + 4, float.NaN); }
        }
        catch (Exception e)
        {
            _坏因 = e.Message;
            _va?.Dispose(); _va = null;
            _mmf?.Dispose(); _mmf = null;
        }
    }

    public static void 释放()
    {
        _va?.Dispose(); _va = null;
        _mmf?.Dispose(); _mmf = null;
    }

    /// <summary>每槽整段重写（seqlock）：发布号+1(奇)→屏障→payload→头→屏障→发布号+1(偶)→屏障。
    /// v41：payload 用**一次 WriteArray(5120 B)**+128 B 头（原来是 640 次逐 float 写）；写窗口 ≤~100 µs，
    /// 50 Hz 写 × 100 ms 读下读者撕裂重试实测 0/2 s（偶发 1–2 次属 seqlock 正常重试，重试后数据完整）。</summary>
    public static void 写(long 槽序号, long 写QPC, double[] vx, double[] vy, bool[] 有)
        => 写(槽序号, 写QPC, vx, vy, 有, default);

    /// <summary>v44.7g2r P1：带 v3 新统计的整段写（NVOF 引擎传真实置信/耗时/回读；回退档传 default = 全 0）。</summary>
    public static void 写(long 槽序号, long 写QPC, double[] vx, double[] vy, bool[] 有, 流场v3统计 统)
    {
        if (_va == null) return;
        if (vx == null || vy == null || 有 == null || vx.Length < 格总) return;
        _发布号++;
        _va.Write(32, _发布号);                  // 奇 = 写中
        Thread.MemoryBarrier();
        int 有效 = 0;
        long 基 = 头长;
        for (int i = 0; i < 格总; i++)
        {
            float a, b;
            if (i < 有.Length && 有[i])
            {
                a = (float)vx[i]; b = (float)vy[i];
                if (float.IsFinite(a) && float.IsFinite(b)) 有效++;
                else { a = float.NaN; b = float.NaN; }
            }
            else { a = float.NaN; b = float.NaN; }
            int o = i * 格字节;
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(_载荷字节.AsSpan(o), a);
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(_载荷字节.AsSpan(o + 4), b);
        }
        _va.WriteArray(基, _载荷字节, 0, 载荷B);   // 一次批量写（单次 Write 640 次会让奇窗口变长 → 撕裂重试增多）
        var h = 新头(写QPC, 槽序号, 有效, _发布号, 统);
        _va.Write(0, ref h);
        Thread.MemoryBarrier();
        _发布号++;
        _va.Write(32, _发布号);                  // 偶 = 可读
        Thread.MemoryBarrier();
    }

    static 流场头 新头(long 写QPC, long 槽序号, int 有效格数, long 发布号, 流场v3统计 统 = default)
    {
        var h = new 流场头
        {
            魔数 = 魔数, 版本 = 版本, 头长 = (ushort)头长,
            格X = 格X, 格Y = 格Y, 槽版本 = 共享.版本, 格字节 = 格字节,
            有效格数 = 有效格数, 头校验 = 0,
            发布号 = 发布号, 写QPC = 写QPC, 槽序号 = 槽序号,
            置信均 = 统.置信均, 低信占比 = 统.低信占比,
            引擎 = 统.引擎, GPU微秒 = 统.GPU微秒, 回读字节 = 统.回读字节,
        };
        h.头校验 = (int)头FNV(in h);
        return h;
    }

    /// <summary>头 FNV-1a：只覆盖头[0..28) 的布局常量（魔数/版本/头长/格X/格Y/槽版本/格字节/有效格数/头校验位）。</summary>
    static uint 头FNV(in 流场头 h)
    {
        MemoryMarshal.Write(_头字节.AsSpan(), in h);
        uint f = 2166136261;
        for (int i = 0; i < 28; i++) { f ^= _头字节[i]; f *= 16777619; }
        return f;
    }

    static bool 布局OK(in 流场头 h)
        => h.魔数 == 魔数 && h.版本 == 版本 && h.头长 == 头长
           && h.格X == 格X && h.格Y == 格Y && h.格字节 == 格字节
           && h.槽版本 == 共享.版本 && h.头校验 == (int)头FNV(in h);

    /// <summary>CLI：感官.exe 流场读 [秒]（也接受 -流场读）。在时长内每 100 ms 读一次最新快照，
    /// 输出**最后一个成功快照** CSV（注释行 + 表头 + 640 行）；exit 0=成功 / 4=段不存在或 ABI 不符。</summary>
    public static int 读打印(int 秒)
    {
        秒 = Math.Clamp(秒, 1, 60);
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(名, MemoryMappedFileRights.Read);
            using var va = mmf.CreateViewAccessor(0, 块长, MemoryMappedFileAccess.Read);
            long 起 = 钟.微秒();
            long 截止 = 起 + 秒 * 1_000_000L;
            流场头 好头 = default;
            float[]? 好vx = null, 好vy = null;
            int 撕裂 = 0;
            // 只按截止退出（v41 修：旧 `|| 好vx == null` 在拿不到有效快照时永不退出 → CLI 挂死）；
            // 到截止仍无成功快照 → 打原因并 exit 4。
            while (钟.微秒() < 截止)
            {
                if (读一次(va, out var hh, out var x, out var y, out int 撕, out string? 因))
                {
                    好头 = hh; 好vx = x; 好vy = y; 撕裂 += 撕;
                }
                else
                {
                    撕裂 += 撕;
                    if (因 != null) { Console.WriteLine($"# Flow2 读失败：{因}"); return 4; }   // ABI 不符：立即报错，不空转到截止
                }
                Thread.Sleep(100);
            }
            if (好vx == null || 好vy == null) { Console.WriteLine($"# Flow2 读失败：{秒}s 内无成功快照（段={名}；撕裂重试={撕裂}）"); return 4; }
            Console.WriteLine($"# Flow2 段={名} 版本={好头.版本} 发布号={好头.发布号} 写QPC={好头.写QPC} 槽序号={好头.槽序号} 有效格={好头.有效格数}/{格总} 撕裂重试={撕裂}" +
                $" ｜ v3统计：引擎={好头.引擎}（2=NVOF/0=旧块流或未测） 置信均={好头.置信均:F3} 低信占比={好头.低信占比:F3} GPUµs={好头.GPU微秒} 回读B={好头.回读字节}");
            Console.WriteLine("格x,格y,vx,vy");
            for (int gy = 0; gy < 格Y; gy++)
                for (int gx = 0; gx < 格X; gx++)
                {
                    int i = gy * 格X + gx;
                    string sx = float.IsNaN(好vx[i]) ? "NaN" : 好vx[i].ToString("R", CultureInfo.InvariantCulture);
                    string sy = float.IsNaN(好vy[i]) ? "NaN" : 好vy[i].ToString("R", CultureInfo.InvariantCulture);
                    Console.WriteLine($"{gx},{gy},{sx},{sy}");
                }
            return 0;
        }
        catch (FileNotFoundException)
        {
            Console.WriteLine($"# Flow2 段不存在：{名}（先启动 感官）");
            return 4;
        }
        catch (Exception e)
        {
            Console.WriteLine($"# Flow2 读异常：{e.GetType().Name} {e.Message}");
            return 4;
        }
    }

    static bool 读一次(MemoryMappedViewAccessor va, out 流场头 h, out float[] vx, out float[] vy, out int 撕裂, out string? 因)
    {
        h = default; vx = new float[格总]; vy = new float[格总]; 撕裂 = 0; 因 = null;
        for (int 试 = 0; 试 < 5; 试++)
        {
            long s1 = va.ReadInt64(32);
            if ((s1 & 1) != 0) { 撕裂++; Thread.Sleep(5); continue; }
            var hh = new 流场头();
            va.Read(0, out hh);
            if (!布局OK(in hh)) { 因 = $"ABI 不符：实测 槽版本={hh.槽版本}（期望 {共享.版本}） 格字节={hh.格字节}（期望 {格字节}） magic=0x{hh.魔数:X8}（期望 0x{魔数:X8}） 版本={hh.版本} 头长={hh.头长}（期望 {头长}） 格={hh.格X}x{hh.格Y}（期望 {格X}x{格Y}） 头校验={(hh.头校验 == (int)头FNV(in hh) ? "ok" : "bad")}"; return false; }
            for (int i = 0; i < 格总; i++)
            {
                vx[i] = va.ReadSingle(头长 + i * 格字节);
                vy[i] = va.ReadSingle(头长 + i * 格字节 + 4);
            }
            long s2 = va.ReadInt64(32);
            if (s1 != s2 || (s2 & 1) != 0) { 撕裂++; continue; }   // 读期间被覆盖 → 重试
            h = hh;
            return true;
        }
        return false;
    }
}

// =====================================================================================
// v41：画面声源定位 —— 独立段 Taixu.Sense.AV2.<路>（不改槽 ABI；声像 2 列已进槽 = v39）
// 每格 = 「该格视觉活动」与「音频包络」在滑动窗（≈1 s）内的归一化相关（−1..+1），10 Hz 更新；
// 视觉活动 = 低图 32×20 格逐格帧差（与 Flow2 同格划分）；音频包络 = 响度（10ms 块聚合成 10Hz 窗）。
// 无效格 NaN（无新帧/眼掉/音频无效/任一方差≈0）。撕裂防护同 Flow2（seqlock + 头 FNV）。
// 布局：128 B 头 + 32×20 float = 2,688 B；头沿用 Flow2 的 流场头（格字节=4 区分），magic 'AV20'。
// 用途/局限（如实）：只对**有视觉对应**的声音有效（爆炸/脚步/说话人可见局部运动），不是真实方向/距离；
// 画面无对应运动时相关≈0 或无效，属正常物理结果。
// =====================================================================================
static class 声源图道
{
    public static string 名 = "Taixu.Sense.AV2.0";
    public const int 魔数 = 0x30325641;                     // 'AV20'
    public const int 版本 = 1;
    public const int 格X = 32, 格Y = 20, 格总 = 格X * 格Y, 格字节 = 4;
    public static readonly int 头长 = Marshal.SizeOf<流场头>();   // 128（与 Flow2 同布局）
    public const int 载荷B = 格总 * 格字节;                       // 2,560
    public static readonly int 块长 = 头长 + 载荷B;               // 2,688

    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static long _发布号;
    static string? _坏因;
    static readonly byte[] _头字节 = new byte[128];
    static readonly byte[] _载荷字节 = new byte[载荷B];   // v41：整段 payload 一次 WriteArray（缩短 seqlock 写窗口）

    static 声源图道()
    {
        if (头长 != 128) throw new InvalidOperationException($"AV2 头长必须 128 B，实际 {头长} B（布局漂移）");
        if (载荷B != 2560) throw new InvalidOperationException($"AV2 载荷必须 2,560 B，实际 {载荷B} B");
    }

    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            long 发布 = _va.ReadInt64(32);
            if ((发布 & 1) != 0) { _va.Write(32, 0L); Thread.MemoryBarrier(); _发布号 = 0; }
            else _发布号 = 发布;
            var 空 = 新头(0, 0, 0, 0);
            _va.Write(0, ref 空);
            for (int i = 0; i < 格总; i++) _va.Write(头长 + i * 格字节, float.NaN);
        }
        catch (Exception e)
        {
            _坏因 = e.Message;
            _va?.Dispose(); _va = null;
            _mmf?.Dispose(); _mmf = null;
        }
    }

    public static void 释放()
    {
        _va?.Dispose(); _va = null;
        _mmf?.Dispose(); _mmf = null;
    }

    /// <summary>10 Hz 整段重写（seqlock）：发布号+1(奇)→屏障→payload→头→屏障→发布号+1(偶)→屏障。</summary>
    public static void 写(long 槽序号, long 写QPC, float[] 相关, int 有效格数)
    {
        if (_va == null || 相关 == null || 相关.Length < 格总) return;
        _发布号++;
        _va.Write(32, _发布号);
        Thread.MemoryBarrier();
        int 有效 = 0;
        for (int i = 0; i < 格总; i++)
        {
            float v = 相关[i];
            if (float.IsFinite(v)) 有效++;
            else v = float.NaN;
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(_载荷字节.AsSpan(i * 格字节), v);
        }
        _va.WriteArray(头长, _载荷字节, 0, 载荷B);   // 一次批量写（缩短奇窗口）
        var h = 新头(写QPC, 槽序号, 有效, _发布号);
        _va.Write(0, ref h);
        Thread.MemoryBarrier();
        _发布号++;
        _va.Write(32, _发布号);
        Thread.MemoryBarrier();
    }

    static 流场头 新头(long 写QPC, long 槽序号, int 有效格数, long 发布号)
    {
        var h = new 流场头
        {
            魔数 = 魔数, 版本 = 版本, 头长 = (ushort)头长,
            格X = 格X, 格Y = 格Y, 槽版本 = 共享.版本, 格字节 = 格字节,
            有效格数 = 有效格数, 头校验 = 0,
            发布号 = 发布号, 写QPC = 写QPC, 槽序号 = 槽序号,
        };
        h.头校验 = (int)头FNV(in h);
        return h;
    }

    static uint 头FNV(in 流场头 h)
    {
        MemoryMarshal.Write(_头字节.AsSpan(), in h);
        uint f = 2166136261;
        for (int i = 0; i < 28; i++) { f ^= _头字节[i]; f *= 16777619; }
        return f;
    }

    static bool 布局OK(in 流场头 h)
        => h.魔数 == 魔数 && h.版本 == 版本 && h.头长 == 头长
           && h.格X == 格X && h.格Y == 格Y && h.格字节 == 格字节
           && h.槽版本 == 共享.版本 && h.头校验 == (int)头FNV(in h);

    /// <summary>CLI：感官.exe 声源图读 [秒]（也接受 -声源图读）。在时长内每 100 ms 读最新快照，
    /// 输出最后一个成功快照 CSV（注释行 + 表头 + 640 行）；exit 0=成功 / 4=段不存在或 ABI 不符。</summary>
    public static int 读打印(int 秒)
    {
        秒 = Math.Clamp(秒, 1, 60);
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(名, MemoryMappedFileRights.Read);
            using var va = mmf.CreateViewAccessor(0, 块长, MemoryMappedFileAccess.Read);
            long 起 = 钟.微秒();
            long 截止 = 起 + 秒 * 1_000_000L;
            流场头 好头 = default;
            float[]? 好r = null;
            int 撕裂 = 0;
            // 只按截止退出（同 Flow2：旧条件在无成功快照时永不退出）；到截止无成功快照 → exit 4。
            while (钟.微秒() < 截止)
            {
                if (读一次(va, out var hh, out var r, out int 撕, out string? 因))
                {
                    好头 = hh; 好r = r; 撕裂 += 撕;
                }
                else
                {
                    撕裂 += 撕;
                    if (因 != null) { Console.WriteLine($"# AV2 读失败：{因}"); return 4; }   // ABI 不符：立即报错
                }
                Thread.Sleep(100);
            }
            if (好r == null) { Console.WriteLine($"# AV2 读失败：{秒}s 内无成功快照（段={名}；撕裂重试={撕裂}）"); return 4; }
            Console.WriteLine($"# AV2 段={名} 发布号={好头.发布号} 写QPC={好头.写QPC} 槽序号={好头.槽序号} 有效格={好头.有效格数}/{格总} 撕裂重试={撕裂}");
            Console.WriteLine("格x,格y,r");
            for (int gy = 0; gy < 格Y; gy++)
                for (int gx = 0; gx < 格X; gx++)
                {
                    float v = 好r[gy * 格X + gx];
                    string s = float.IsNaN(v) ? "NaN" : v.ToString("R", CultureInfo.InvariantCulture);
                    Console.WriteLine($"{gx},{gy},{s}");
                }
            return 0;
        }
        catch (FileNotFoundException)
        {
            Console.WriteLine($"# AV2 段不存在：{名}（先启动 感官）");
            return 4;
        }
        catch (Exception e)
        {
            Console.WriteLine($"# AV2 读异常：{e.GetType().Name} {e.Message}");
            return 4;
        }
    }

    static bool 读一次(MemoryMappedViewAccessor va, out 流场头 h, out float[] r, out int 撕裂, out string? 因)
    {
        h = default; r = new float[格总]; 撕裂 = 0; 因 = null;
        for (int 试 = 0; 试 < 5; 试++)
        {
            long s1 = va.ReadInt64(32);
            if ((s1 & 1) != 0) { 撕裂++; Thread.Sleep(5); continue; }
            var hh = new 流场头();
            va.Read(0, out hh);
            if (!布局OK(in hh)) { 因 = $"ABI 不符：实测 槽版本={hh.槽版本}（期望 {共享.版本}） 格字节={hh.格字节}（期望 {格字节}） magic=0x{hh.魔数:X8}（期望 0x{魔数:X8}） 版本={hh.版本} 头长={hh.头长}（期望 {头长}） 格={hh.格X}x{hh.格Y}（期望 {格X}x{格Y}） 头校验={(hh.头校验 == (int)头FNV(in hh) ? "ok" : "bad")}"; return false; }
            for (int i = 0; i < 格总; i++) r[i] = va.ReadSingle(头长 + i * 格字节);
            long s2 = va.ReadInt64(32);
            if (s1 != s2 || (s2 & 1) != 0) { 撕裂++; continue; }
            h = hh;
            return true;
        }
        return false;
    }
}
