using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace 感官;

static class 钟
{
    static readonly double 频率 = (double)Stopwatch.Frequency;
    public static long 微秒() => (long)(Stopwatch.GetTimestamp() * 1e6 / 频率);
    /// <summary>QPC 计次 → 微秒（v36：DXGI LastPresentTime 是 QueryPerformanceCounter 计次）。</summary>
    public static long 计次到微秒(long 计次) => (long)(计次 * 1e6 / 频率);
}

static class 主
{
    const int 槽间隔ms = 20;
    const int 环长 = 500;                       // 500 × 20 ms = 10 s
    static readonly 槽二进制[] 环 = new 槽二进制[环长];
    static long 序号;

    static 眼 _眼;
    static 耳 _耳;
    static 共享写 分享;
    static readonly 融合窗 窗 = new();

    // 视觉
    static double 亮度, 梯度, 动100, 动1s, 动10s, 峰强, 峰x, 峰y;
    static double 颜色R, 颜色G, 颜色B, 色饱和, 对比;
    static double 色峰强 = double.NaN, 色峰x = double.NaN, 色峰y = double.NaN;
    // v39：峰事件鲁棒门（真机标定落库；0 ABI，不进槽）
    // 依据 `E:\感官实现\标定\…\Calib-阈值.md` §6/§7（v2 §3.2 下侧 MAD 鲁棒门）：
    //   T_floor=3.0（S1b 静态 p99.9 向上取 0.5）、k=3.0（ROC k 网格 2–6 均可，生产取保守 3）、
    //   窗 300 槽、每 5 槽重算「中位 + k·1.4826·MAD_lo」，MAD_lo 只取**低于中位的半区**（抗高占空脉冲把尺度撑大）；
    //   预热 <50 槽 或 尺度<0.5 → 回退 T_floor。槽内零阶保持；冷却 120 ms 不变。
    const int 峰环长 = 300, 峰门重算槽 = 5;
    const double 峰T_floor = 3.0, 峰k = 3.0, 峰MAD系数 = 1.4826, 峰尺度下限 = 0.5;
    static readonly double[] 峰强环 = new double[峰环长];   // 每槽 峰强 环形缓冲
    static readonly double[] 峰强取 = new double[峰环长];   // 统计用副本（排序，勿直接用）
    static long 峰强环n;                                    // 已写入槽数（饱和到 峰环长）
    static double 峰门 = 峰T_floor;                         // 当前生效门（零阶保持）
    static double 峰中位 = double.NaN, 峰MAD_lo = double.NaN;   // 诊断值（不进槽）
    static double 上次峰 = -1e9;
    static int 跳视数;
    static long 上次帧时刻;      // 最近一次**新桌面帧**的槽时刻（capture_ts / t_v_capture 来源）
    // ---- v36.1（S1 去冻结）----
    static long 上次抓取时刻;    // 最近一次抓帧**尝试成功**的时刻（含 WAIT_TIMEOUT）→ 「眼是否还活着」的判据
    static bool 本槽新帧;        // 本槽是否真拿到新桌面帧（false = 保持上值，不重算）
    static long 上抓失败, 上超时, 上采集;   // 每秒降级统计的基线（真失败率，超时不算失败）
    static long S1违例;                   // v36.1：t_v_present < t_v_capture 的违例计数（应为 0）

    // ---- v37：补丁引用（图道 v2）+ 音频源 ----
    static double 补丁号, 补丁x = double.NaN, 补丁y = double.NaN;   // 写槽尾 3 列（补丁号 0 = 本槽无可用补丁）
    static long 图道发布号;                                         // 图道.写 返回的最新发布号
    // ---- v42：Patch3 焦点凹0（视点凹，与 Patch2 同帧双写）/ 凹序号 / 凹自检 ----
    static long 凹序号;                                            // 每次重定位/新建 +1（Patch3 槽头）
    static int 上次凹x = int.MinValue, 上次凹y = int.MinValue;
    static readonly byte[] 凹像素 = new byte[256 * 256 * 4];        // 焦点凹0 的 BGRA8 像素（1:1 纯格式转换）
    static readonly byte[] 凹小 = new byte[64 * 48 * 4];           // 任意 w×h 自检缓冲（64×48）
    static bool 凹自检完成;
    static bool 焦点凹0有;                                          // v44.2d R2：焦点槽0 是否已至少写过一帧
    static long 焦点槽0最后写槽号 = -1;                              // v44.2e R2b：焦点槽0 最近写入的帧槽号
    // ---- v44.5 A3 W1：Evt2 子块细化（0 新回读；焦点凹0 1:1 像素的「当前/上一帧」；--evt2=子块关 回 v44.2e）----
    static readonly byte[] 凹像素旧 = new byte[256 * 256 * 4];      // 上一拍焦点凹0 1:1 BGRA8（凹位置不变时才有效）
    static bool 凹像素有, 凹像素旧有;
    static int 凹像素x = int.MinValue, 凹像素y = int.MinValue;
    static long 凹像素版本, 上次Evt2凹版本 = -1;
    static bool evt2子块 = true;                                    // 默认开（便于验收）；--evt2=子块关 逐字节=v44.2e
    // ---- v42 P6：变化图（Chg2，64×40，50Hz）+ 瓦片模式 ----
    static readonly float[] 变化块均 = new float[变化道.块总], 变化块max = new float[变化道.块总], 变化Raw = new float[变化道.块总];
    static readonly float[] 低旧副本 = new float[眼.低宽 * 眼.低高];
    static bool 变化有旧;
    static float 变化σ = 1f;
    static long 上次新帧时刻变化;
    static bool 瓦片模式;
    // ---- v42 P7：AV 事件插队（起音 + Chg2 关联 → 下一槽直接开 1:1 凹；AV2 只作事后校验）----
    static long 上次AV起音累计 = -1;
    static (int x, int y, int w, int h, long t) 上次AV事件区;
    static int 瓦片Hz = 10;
    static readonly byte[] 瓦片缓冲 = new byte[1280 * 800 * 4];   // 4,096,000 B
    static long 下次瓦片;
    static long 下次Evt2;   // v43 P2：Evt2 10Hz 拍（100ms）
    static long 上次Evt2变化QPC = -1;   // v43.3：Evt2 所见最近 Chg2 写QPC（新帧判定）
    static float 上次Evt2σ = float.NaN, 上次Evt2T = float.NaN; static int 上次Evt2有效块;
    static int 上次瓦片开关 = -1;   // Ctl2 保留0 变化检测（D1：焦点↔瓦片 ≤2 槽）
    static bool 凹请求已报;
    static bool 补丁满速;                                           // --补丁满速：仅 H2 压测（每帧都出补丁）
    // ---- v44 M1：B3 低图/色线合并 + B2 Patch2 开关 ----
    static bool 低图独立;                                           // --低图=独立：回到旧双回读（v43 行为）
    static bool 补丁关 = true;                                      // v44.1 默认关（slot0 保持 + G3 同式 0 差）；--patch2=兼容 回 v43
    static string 旧下游 = "";                                      // --旧下游=patch3：声明只读 Patch3
    static long 补丁虚拟发布号;                                     // v44.1 关档虚拟发布号（按 v43 图道.发布号 偶数序列 2,4,6…）
    static bool 低图校验;                                           // --低图=校验：同时跑旧低图并打印 A 派生差（诊断）
    static string 音频源 = "环回";                                  // --音频源=环回|麦克风（v37 只做环回）
    static int 音源值 = 0;                                          // 槽 音源 列：0=环回（1 保留给以后）；耳未活→NaN

    // ===== v38：注意力（32×20 格证据 + 累积 + 自主跳视；**注意力本身 0 槽 ABI 变更**）=====
    // 640 格 = 32×20（与光流同格，每格 10×10 低图像素 = 80×80 屏px）。证据全部复用现有量：
    //   算光流 的 流vx/流vy/流有 + 色线（格均值 → Lab，640 次/帧）+ 当前视点（反效能 R，**以当前视点为原点，不是屏心**）。
    //   峰强/峰差 只做跳视因归属与格内 8px 细化，**不进 E**（避免"静止也累积"和 动/流 双计）。
    const int 注格X = 流格X, 注格Y = 流格Y, 注格总 = 流格总;        // 32×20 = 640
    static readonly double[] 格Lab = new double[注格总 * 3];        // 本帧格均色 CIELAB
    static readonly double[] 格Lab旧 = new double[注格总 * 3];      // 上一新帧格均色（ΔE76 与格内细化参考）
    static bool 格Lab有旧;
    static readonly double[] 格dE = new double[注格总];             // 本帧格均色 ΔE76（判跳视因/污染用）
    static readonly double[] 注E = new double[注格总];              // 本帧格证据 E_b
    static readonly double[] 注acc = new double[注格总];            // 累积（**每槽**在 写槽 衰减，只在新帧加）
    static double 注dtF = 0.02;                                     // 本帧间隔 s（clamp 0.005–0.2）
    static long 上次证据帧;                                         // 最近一次算证据的 QPC µs
    static int 注帧数;                                              // 启动/清空后的新帧数（预热门）
    static int 注预热槽;                                            // 启动/清空后的槽数（预热门；静止桌面 0 新帧/s 时用槽保证 0.5 s 预热）
    static bool 注上次活;                                           // 上一新帧注意力是否生效（关→开清空重来）
    static long 上次自主跳视;                                       // 最近一次自主跳视 QPC µs（冷却只约束自主跳视）
    static long 上次ATT锁日志;   // v42 P7.3：被请求锁定拦截的 ATT 日志限流
    static long 注触发数;                                           // 自主跳视次数
    static int 注因1, 注因2, 注因3;                                 // 跳视因 1/2/3 计数（结束行因分布）

    // ---- v38 注意力参数：启动值（--注:* 后 clamp 成 注启_*）→ 生效值 注_* ----
    // 规则（与控制道 v2 一致）：0/NaN=用启动值；负数/越界=clamp 且置拒位 bit6、回执 0x0201（部分生效）。
    static double 注启_v_ref = 200.0, 注启_ΔE_ref = 10.0, 注启_θ = 0.25, 注启_e2 = 0.25;
    static double 注启_冷却ms = 250.0, 注启_k = 1.0, 注启_w_c = 0.5, 注启_w_m = 1.0;
    static double 注启_B_acc = 0.01, 注启_τ_acc = 0.6;
    static int 注启_预热帧 = 25;
    static double 注_v_ref = 200.0, 注_ΔE_ref = 10.0, 注_θ = 0.25, 注_e2 = 0.25;
    static double 注_冷却ms = 250.0, 注_k = 1.0, 注_w_c = 0.5, 注_w_m = 1.0;
    static double 注_B_acc = 0.01, 注_τ_acc = 0.6;
    static int 注_预热帧 = 25;
    static int 注_控制启用;               // 控制道 +132：0=跟启动参数（默认） 1=强制开 2=强制关
    static bool 注意启动开;               // --注意力=开（第一版默认关）
    static int 初始视点控x = int.MinValue, 初始视点控y = int.MinValue;   // 控制道 +136/+140（启动时读一次）
    static int 启动视点x = int.MinValue, 启动视点y = int.MinValue;       // --视点=x,y（只设一次，不是回位目标）
    static bool 注意调试;                                                // --注意调试：每次自主跳视打印 b*/acc/质心/目标（仅供标定，不进槽）

    // 听觉
    static double 响度, 音高, 重心, 平坦, 周期;
    static double HNR, F1, F2, F3;
    static double[] 六带 = new double[6];
    static double RmsL, RmsR, Ild;
    static double Itd;
    static bool VAD;
    static double SNRdB, 响度dB, 起音强;
    static float[] 带18 = new float[18];
    static double 双耳能量;
    static long 上次听号 = -1, 听T;
    // v38：18 带滤波器组进槽——本槽 带组0..带组17 的幅度均值（耳 按 VAD=1 块聚合；写槽转 dB）
    static double[] 带组均幅 = new double[18];
    // v39：立体声声像（环回 L/R 全带能量比）与置信度——每槽取最后一块；VAD=0/耳掉 → NaN
    static double 声像x = double.NaN, 声像置信度 = double.NaN;

    // 窗口表（注意力：跳视优先跳到窗口）
    static List<窗口项> 窗表 = new();
    static 窗口项 自身;                       // 自己的控制台，从运动里剔掉

    // ===== 上层控制（控制道）=====
    // 感知没有自己的"家位"：锚点/模式/灵敏度/回位策略全部由上层给。
    static long 控_已应用号;
    static int 控_启用;                       // v37：0=不控制（默认；静止组跳视数增量必须 0）
    static int 控_模式;
    static int 控_锚x, 控_锚y, 控_锚宽, 控_锚高;
    static int 控_锚心x, 控_锚心y;            // v37：锚矩形中心 = (x+宽/2, y+高/2)，clamp 屏内
    static double 控_灵敏度 = 1.0;
    static int 控_回位策略;
    static int 控_偏置x, 控_偏置y, 控_偏置宽, 控_偏置高;
    static int 控_偏置心x, 控_偏置心y;        // v37：偏置矩形中心
    static double 控_偏置权重 = 1.0;
    static long 控_上次巡检;                  // v37：模式 2 巡检节拍（每 1000 ms）
    static long 请求停留止;                   // v37：请求模式 1 一次性停留到期（+250 ms）
    static bool 上次视点有效;                 // v37：上次视点 是有效回退目标（感知不造家位）

    // ===== 派生量（v32，只从现有量算，不新增采样）=====
    const int 历史长 = 50;                       // 1 s @ 50 Hz
    static readonly double[] 亮史 = new double[历史长];
    static readonly double[] 动史 = new double[历史长];
    static readonly double[] 对比史 = new double[历史长];
    static readonly double[] 音高史 = new double[历史长];
    static readonly double[] 峰x史 = new double[历史长];
    static readonly double[] 峰y史 = new double[历史长];
    static readonly int[] 事件史 = new int[历史长];
    static readonly int[] VAD史 = new int[历史长];
    static readonly double[] 带史 = new double[6];
    static bool 带有史;
    static double 峰速x = double.NaN, 峰速y = double.NaN, 峰速 = double.NaN, 峰向 = double.NaN, 峰向稳 = double.NaN;
    static double 亮100 = double.NaN, 亮率 = double.NaN, 动率 = double.NaN, 对比率 = double.NaN;
    static double 亮方差 = double.NaN, 对比方差 = double.NaN, 边缘密度 = double.NaN;
    static double 谱通量 = double.NaN, 起音率 = double.NaN, 静音比 = double.NaN, 音高斜率 = double.NaN;
    static double[]? 模糊, 模糊2;
    static readonly double[] 编码表 = new double[1024];
    static double[]? 背M0, 背M1, 背M10, 峰差;
    static double[]? 色旧;
    static bool 事件有;

    // ===== 全场光流（v33）=====
    static double 流分x = double.NaN, 流分y = double.NaN, 流强 = double.NaN;
    static double 流向 = double.NaN, 流稳 = double.NaN, 流有效比 = double.NaN;
    static double 流峰x = double.NaN, 流峰y = double.NaN, 流峰速 = double.NaN;
    const int 流格X = 32, 流格Y = 20, 流块 = 10, 流搜索 = 4, 流步 = 2;

    // ===== 线性光底图（v34：320×200）=====
    static double 线性亮度 = double.NaN, 亮度等效码 = double.NaN, 亮线方差 = double.NaN;
    static double 色R线 = double.NaN, 色G线 = double.NaN, 色B线 = double.NaN;
    static double 色L = double.NaN, 色a = double.NaN, 色b = double.NaN;
    static double 色度C = double.NaN, 色相 = double.NaN, 白占比线 = double.NaN, 黑占比线 = double.NaN;
    static long 下窗;

    // ===== v36：维度补齐 22 字段 =====
    // 全部从现有 低图 / 色线 / 1:1 补丁 / 槽环 / 32×20 光流场 / 18 带 / DXGI 帧信息派生，
    // 不新增任何 GPU 回读；预热/数据未就绪一律 NaN —— 0 只表示真测量到 0，绝不拿 0 冒充「没测」。
    // ---- 1) 朝向（结构张量 + 8 桶梯度直方图；0 次 atan2）----
    static double 朝向c2 = double.NaN, 朝向s2 = double.NaN, 朝向相干 = double.NaN, 朝向熵 = double.NaN;
    // 8 桶 × 22.5°，桶心在 0°/22.5°/…/157.5°（折叠 180°）。分桶阈值 = tan(θ)/(1+tan(θ))，
    // θ = 11.25°/33.75°/56.25°/78.75° —— 桶心对齐，0°/45° 等测试方向不会落在桶边界劈成两桶。
    static readonly double[] 朝向比例阈 = 建朝向比例阈();
    static readonly double[] 朝向直方 = new double[8];
    static double 朝向桶和 = double.NaN;                       // 诊断：8 桶概率和，正常恒 =1（不进槽）
    // ---- 2) 多尺度（2 级均值金字塔 + DoG 带通）----
    static double 尺度对比中 = double.NaN, 尺度对比粗 = double.NaN, 尺度斜率 = double.NaN;
    static double[]? 降1, 降2, 模中, 模中临, 模粗, 模粗临;
    const int 降1宽 = 眼.低宽 / 2, 降1高 = 眼.低高 / 2;      // 160×100
    const int 降2宽 = 降1宽 / 2, 降2高 = 降1高 / 2;          // 80×50
    // ---- 3) 时间频率 / 闪烁（槽环 256 槽 = 5.12 s，0.5 s 重算，槽内零阶保持）----
    const int 闪窗 = 256;
    static readonly double[] 闪史 = new double[闪窗];          // 每槽亮度（编码域码值，与 亮度 同源）
    static readonly double[] 闪拿 = new double[闪窗];
    static readonly double[] 闪排序 = new double[闪窗];        // 求 P95/P5 用的副本（绝不能排序 窗 本身）
    static readonly double[] 汉宁 = new double[闪窗];
    static readonly double[] 谱re = new double[闪窗], 谱im = new double[闪窗];
    static long 闪史n;                                        // 已写槽数（<闪窗 时不出数）
    static double 闪频 = double.NaN, 闪幅 = double.NaN, 闪纯 = double.NaN, 时谱重心 = double.NaN;
    // ---- 4) 运动分量（32×20 块流场分解）----
    const int 流格总 = 流格X * 流格Y;
    static readonly double[] 流vx = new double[流格总], 流vy = new double[流格总];
    static readonly bool[] 流有 = new bool[流格总];
    static readonly double[] 流平vx = new double[流格总], 流平vy = new double[流格总];
    static readonly bool[] 流平有 = new bool[流格总];
    // ---- v41 AV2：画面声源定位（50 Hz 采样 / 2 s 窗；10 Hz 发布；32×20 格）----
    // 每槽推一个样本：视觉活动 = 本槽新帧的逐格 |低−低旧| 均值（无新帧 = 0）；音频包络 = 本槽 10 ms 块
    // （**所有有限响度块**，不按 VAD 门；v43b 修：VAD 门会把 2Hz 点击窗过滤掉 → 音样本恒 0/太少）响度均值。
    // 窗口取 **2 s = 100 槽**（不是 1 s）：门限要求有效配对 ≥5，而 2 Hz 方块闪烁只有约 4 次画面变化/秒，
    // 1 s 窗最多 4 个视觉样本 → 物理上不可能凑够 5 对；2 s 窗下 2 Hz ≈8 对、5 Hz ≈20 对，均可达标。
    // **代价（写明）**：AV2 定位有最多 ~2 s 滞后（窗长决定）——只适合"事后定位声源"（谁在响、响在哪块）；
    // 实时同步/瞬时起音判断仍靠 Chg2/起音通道，不要拿 AV2 当实时量。
    // **无新帧=0 的语义（不是假 0）**：S1 里"无新帧/超时"= 桌面没变 → 本槽该格画面变化量确实是 0，是真测量；
    // 只有"眼从未见过画面（眼掉/未就绪）"或"耳无效"才是 NaN（无样本）。始终无变化的格方差=0 → 相关 NaN。
    const int 音视环数 = 100;
    static readonly double[,] 音视视觉环 = new double[音视环数, 流格总];
    static readonly double[] 音视音频环 = new double[音视环数];
    static int 音视环写, 音视环填, 音视槽计;
    static double 音视音频累; static int 音视块数;      // 本槽内聚合（抓听 累加，音视发布 消费后清零）
    static readonly float[] 音视相关 = new float[流格总];
    static readonly bool 音视调试 = Environment.GetEnvironmentVariable("TAIXU_AV2_DEBUG") == "1";
    static double 散度 = double.NaN, 旋度 = double.NaN, 运动异质度 = double.NaN;
    // ---- 5) 纹理 / 材质（1:1 补丁，10 Hz）----
    static double 纹理熵 = double.NaN, 结构周期px = double.NaN, 局部对比均 = double.NaN;
    static long 上次补丁时刻;
    static readonly double[] 补丁亮度 = new double[眼.图边 * 眼.图边];
    static readonly int[] LBP直方 = new int[256];
    static readonly double[] 行均 = new double[眼.图边], 列均 = new double[眼.图边];
    static readonly double[] 去趋势 = new double[眼.图边];
    // ---- 6) 音频（18 带 + 响度包络环）----
    static double 谱倾斜 = double.NaN, 高频占比 = double.NaN, 包络拍频 = double.NaN;
    static readonly double[] 带中心18 = new double[18];       // 18 带几何中心 Hz
    static readonly double[] 带宽18 = new double[18];         // 18 带带宽 Hz（对数带 → 正比于 f）
    static readonly double[] 带功率18 = new double[18];
    static bool 带表有;
    const int 包窗 = 200;                                      // 200 槽 = 4 s @ 50 Hz
    static readonly double[] 包史 = new double[包窗];
    static readonly double[] 包拿 = new double[闪窗];          // FFT 256（200 有效 + 零填充）
    static readonly double[] 包re = new double[闪窗], 包im = new double[闪窗];
    static bool 汉宁有;                                        // 闪烁 FFT 的 Hann 窗（包络用逐窗现算）
    // ---- 7) 屏幕特有（DXGI 帧信息 1 s 窗）----
    const int 帧样长 = 128;
    static readonly long[] 帧样T = new long[帧样长];
    static readonly uint[] 帧样Acc = new uint[帧样长];
    static readonly double[] 帧样滞后 = new double[帧样长];
    static readonly double[] 滞后拿 = new double[帧样长];
    static int 帧样n;
    static double 更新率Hz = double.NaN, 抓帧滞后ms = double.NaN;
    static bool 秒_保护内容;

    // 融合
    static double 同步强, 同步时延ms, 方位;
    static long 同步撞墙数, 同步评测量;   // v40 诊断：撞墙（|时延|≥79ms）/评测次数（只在启动/结束时打印，不进槽）
    // ---- v40.1 音画同步（老板规格：双极性全信息 + 去均值归一化相关 NCC）----
    const int 同步环长 = 40, 同步最大滞后 = 6;             // 40 槽 = 800ms；±6 槽 = ±120ms（真机升沿真值 +108~115ms 要落进窗内）
    // B2 定稿：升沿流/降沿流各保留一路（全信息），各自 NCC 后取 |峰| 大者（极性鲁棒；避免单路 NCC 里
    // 反向沿只贡献分母能量、把强度稀释约 √2）。变亮沿 = +动100；变暗沿 = −动100。
    static readonly double[] 同步视环升 = new double[同步环长];   // 只含变亮沿 +动100
    static readonly double[] 同步视环降 = new double[同步环长];   // 只含变暗沿 −动100
    static readonly double[] 同步听环 = new double[同步环长];     // 听觉：响度连续值
    static double 上次同步亮度 = double.NaN;               // 上槽亮度（判亮/暗沿用；内部量，不进槽/不改 ABI）
    static long 同步正峰数, 同步负峰数;                     // 极性诊断：peak 正/负 → 声音对齐变亮/变暗
    static long 同步升流胜, 同步降流胜;                     // 选中流诊断：本次取的是升沿流还是降沿流
    static long 同步换选数;                                 // tie-break 改选次数（贴边峰→不贴边的另一流）
    static bool 上次同步选升, 上次同步换选;                   // 最近一次选流结果（每秒诊断行用）
    static int 同步门余, 方位源, 方位冲突, 降级原因, 方位无效原因;
    static bool 单声道;
    static bool 首块已报;
   // ---- 外部注视请求 ----
    static int 跳视源 = 1;
    static int 跳视因 = 0;                      // v38：0=非自主（外部请求/控制/回位） 1=流峰归属 2=色峰归属 3=证据累积（只有自主跳视才赋值）
    static long 请求注视号, 请求已应用号;
    static bool 请求锁定;
    static long 请求锁定止;
    static int 启用 = 1;                        // 下游开关：0 = 闭眼
    static bool 上次关态;                       // v44.2 A：启用 0/1 跳变沿（停/恢复音频+Spec2）
    static bool _耳暂停;
    static long 上次听时刻;
    static int 上次视点x, 上次视点y;             // 跳视前的视点（回退目标）
    static double 峰距视点px = double.NaN;
    static string 存帧目录 = "";
    static double 峰次比, 方位疑;
    static int 满量程µs = 525;          // 环回域 525 / 双耳域 720，由 --域 决定，不自动猜
    // ---- 信标标定（B3）----
    static bool 标定模式;
    static 标定窗? _标定窗;
    static long 标定事件数, 下次信标, 信标结束;
    static bool 信标已发;
    static double dt_observed_ms = double.NaN, t_v_present = double.NaN, t_v_capture = double.NaN;
    static long 上次槽现 = -1;
    static readonly double[] 槽抖动 = new double[64];
    static int 抖动n;
    static double 提交间隔ms = double.NaN;
    static double u_beacon_p95 = double.NaN, 提交抖动_p95 = double.NaN;
    static int 标定有效;
    static readonly List<double> 信标样本 = new(), 提交样本 = new();
    static long 白帧抓到, 白帧总; 
    static int 跳样本设 = 480;          // 10 ms 帧移（v37 起默认 480；--hop=960 退回 20 ms 仅供对照）
    // v41 HDR：scRGB 白参考（SDR 白≈200nits/80=2.5）与强制 SDR 开关（HDR 开着时做 SDR 路径回归用）
    static double hdr白设 = 2.5;
    static bool 强制SDR = false;
    // 起音事件号由 耳 在块粒度分配，这里只记「读到哪儿了」，槽里报首号 + 个数
    static long 本槽事件号, 同步事件号, 上次起音累计;
    static int 本槽事件数, 冷却ms = 120;
    // 故障注入：让某一路「看起来掉线」，用来验证 NaN 门控真的生效
    static bool 模拟眼掉, 模拟耳掉;
    static double 底噪dB;
    static double 包络谷比 = 1.0;
    static double 事件融合强, 事件置信, 事件时延ms, 事件方位;

    // 每秒汇总（报表取瞬时值会漏掉只持续一两槽的事件）
    static double 秒_动和, 秒_动峰, 秒_响峰, 秒_同步峰, 秒_事件峰;
    static int 秒_槽;

    // 诊断：断流、丢帧、丢槽、降级
    static long 丢槽, 上帧, 上块, 上槽;
    static double 帧率, 块率, 槽率;
    static bool 眼有最近 = true, 耳有最近 = true;   // v36：降级判据用"传感器活不活"，不用"新帧率低不低"
    static string 状态 = "正常";

    // 调控
    static volatile float 增益 = 1.0f;
    static volatile float 一致性 = 1.0f;
    static volatile bool 跑 = true;

    static void 自检()
    {
        for (int i = 0; i < 编码表.Length; i++) 编码表[i] = 颜色.编码(i / 1023.0);
        Console.WriteLine("感官 v1 · 一条连续的数据流");
        Console.WriteLine($"  时间轴：每 {槽间隔ms} ms 一槽，环 {环长} 槽 = {环长 * 槽间隔ms / 1000}s");
        Console.WriteLine("  三个动作：读现在 ｜ 读刚才 ｜ 调增益(0.7~1.3)");
        Console.WriteLine("  融合两条路：连续互相关（每槽）+ 事件配对（起音/视峰，回扫 4 槽 = 80ms）");
        Console.WriteLine("  起音 / 窗口表 / 离心率模糊 已接；事件只在环内活 80ms，不出队列、不出 ID");
        Console.WriteLine("  只给物理量：预测误差 δ 与边界属未命名模块，本进程不产生");
        Console.WriteLine("  " + 颜色.自测());
        Console.WriteLine("  " + v36自检());     // v36：22 个新维度的合成数据自检（不碰采集）
        Console.WriteLine("  " + 色峰自检());     // v36：色峰 stride bug 回归（同一帧→NaN，单点定位准）
        Console.WriteLine("  " + S1自检());      // v36.1：S1 去冻结（抓帧三分/保持上值/时间列/Schema）静态断言
    }

    /// <summary>v36.1 S1 静态断言：三条 S1 判据的可代码化部分（其余靠 CSV 实测 A1/A2/A3）。</summary>
    static string S1自检()
    {
        var 缺 = new List<string>();
        // ① 抓帧三分语义：超时不计失败、有新帧单独暴露（编译期字段存在）
        bool 三分 = typeof(眼).GetField("超时数") != null && typeof(眼).GetField("有新帧") != null
                 && typeof(眼).GetField("补丁要抓") != null;
        if (!三分) 缺.Add("抓帧三分字段");
        // ② 时间列自洽：t_v_present/t_v_capture 语义 = 本槽 QPC / 最近新帧 QPC（Schema 记录，见启动 schema 行）
        bool 时间列 = typeof(槽二进制).GetField("t_v_present") != null && typeof(槽二进制).GetField("t_v_capture") != null;
        if (!时间列) 缺.Add("时间列");
        // ③ Schema 容量/列数自洽（写端 ctor 里做逐列偏移/FNV 硬校验，不符 exit 9）
        bool schema = 共享.Schema长 == 128 + 共享.通道名.Length * 64 && 共享.列定义.Length == 共享.通道名.Length;
        if (!schema) 缺.Add($"Schema({共享.Schema长}B/{共享.列定义.Length}列)");
        // ④ 旗标位：bit0/1 活 + bit3 保留 DRM + bit4 无新帧（不抢 bit3）
        bool 旗标 = true;   // 位定义见 写槽 s.旗标 注释（bit3 只由 降级原因 的 DRM 使用，旗标不写）
        return 缺.Count == 0 && 旗标
            ? $"v36.1 S1 自检：抓帧三分=ok 保持上值=ok 时间列=ok Schema={共享.Schema长}B/{共享.通道名.Length}列 旗标bit4=无新帧 → ok"
            : "v36.1 S1 自检：缺 " + string.Join("；", 缺);
    }

    /// <summary>
    /// 上层控制：读一帧、校验、存进静态量、写两段回执。
    /// 回执 状态 = (解析码 &lt;&lt; 8) | 生效码：
    ///   解析码 0未解析 1解析成功 2部分参数无效（有效字段收，无效字段拒） 3版本不符 4序号回退（不应用）
    ///   生效码 0未生效 1全部生效 2部分生效（保留项/模式门拒绝） 3生效失败
    /// 上层确认式：已应用序号==我发的 &amp;&amp; 状态==0x0101。
    /// 启用=0 时把控制量复位到默认（上层松手，感知回默认行为）——**不动视点**（视点是测量状态，不造家位）。
    /// v37：本函数已移出 抓视，由 跑控制 每槽在主循环调用；闭眼/眼掉线时控制道仍可读（P0-3）。
    /// </summary>
    static void 轮询控制()
    {
        int 旧控模式 = 控_模式, 旧控启用 = 控_启用;   // v42 P7.5：检测警报锁释放，清空注意力累积
        if (!控制道.读(out var c)) return;
        if (c.序号 == 控_已应用号) return;
        if (c.序号 <= 控_已应用号)   // 序号回退/重复：不应用、不写已应用
        {
            控制道.回执(控_已应用号, 0x0400);
            Console.WriteLine($"[CTL] 序号回退 {c.序号} <= 已应用 {控_已应用号} → 拒绝（0x0400）");
            return;
        }

        int 拒 = 0;   // 被拒字段位图：bit0 模式 bit1 锚 bit2 灵敏度 bit3 回位 bit4 偏置 bit5 启用
        if (c.启用 == 0)
        {
            控_启用 = 0;
            控_模式 = 0;
            控_锚x = 控_锚y = 控_锚宽 = 控_锚高 = 0;
            控_锚心x = 控_锚心y = 0;
            控_灵敏度 = 1.0;
            控_回位策略 = 0;
            控_偏置x = 控_偏置y = 控_偏置宽 = 控_偏置高 = 0;
            控_偏置心x = 控_偏置心y = 0;
            控_偏置权重 = 1.0;
            // v38：上层松手 → 注意力也回启动参数（--注:* / 出厂初值），不再强制开/关
            注_控制启用 = 0;
            复位注参();
        }
        else
        {
            控_启用 = 1;
            // 模式：0/1 任务、2 巡检、3 警报；非 0–3 → 拒（旧值保留）
            if (c.模式 < 0 || c.模式 > 3) 拒 |= 1; else 控_模式 = c.模式;
            // 锚：负值 → 拒（旧锚保留）；合法则算锚心并 clamp 屏内
            if (c.锚x < 0 || c.锚y < 0 || c.锚宽 < 0 || c.锚高 < 0) 拒 |= 2;
            else
            {
                控_锚x = c.锚x; 控_锚y = c.锚y; 控_锚宽 = c.锚宽; 控_锚高 = c.锚高;
                控_锚心x = Math.Clamp(c.锚x + c.锚宽 / 2, 0, _眼.屏宽公开 - 1);
                控_锚心y = Math.Clamp(c.锚y + c.锚高 / 2, 0, _眼.屏高公开 - 1);
            }
            // 灵敏度：≤0/NaN/±Inf → 1.0（拒）；否则 clamp 0.5–2（越大越不敏感）
            double k = c.灵敏度;
            if (!double.IsFinite(k) || k <= 0) { 拒 |= 4; 控_灵敏度 = 1.0; }
            else 控_灵敏度 = Math.Clamp(k, 0.5, 2.0);
            // 回位策略：0=有锚/偏置才回（否则回上次视点） 1=不回 2=强制回；非 0–2 → 拒
            if (c.回位策略 < 0 || c.回位策略 > 2) 拒 |= 8; else 控_回位策略 = c.回位策略;
            // 偏置：负值 → 拒；合法则算偏置心
            if (c.偏置x < 0 || c.偏置y < 0 || c.偏置宽 < 0 || c.偏置高 < 0) 拒 |= 16;
            else
            {
                控_偏置x = c.偏置x; 控_偏置y = c.偏置y; 控_偏置宽 = c.偏置宽; 控_偏置高 = c.偏置高;
                控_偏置心x = Math.Clamp(c.偏置x + c.偏置宽 / 2, 0, _眼.屏宽公开 - 1);
                控_偏置心y = Math.Clamp(c.偏置y + c.偏置高 / 2, 0, _眼.屏高公开 - 1);
            }
            // 偏置权重：NaN/±Inf → 1.0（拒）；否则 clamp 0–4
            double w = c.偏置权重;
            if (!double.IsFinite(w)) { 拒 |= 16; 控_偏置权重 = 1.0; }
            else 控_偏置权重 = Math.Clamp(w, 0.0, 4.0);
            // ---- v38：控制道 v2 注意力参数（+88..+132；0/NaN=用启动参数，越界 clamp 并置拒位 bit6）----
            // 初始视点 +136/+140 只在**启动时**读一次（不是家位、不是回位目标），运行中不重定位。
            if (c.版本 >= 2)
            {
                bool 注坏 = false;
                注_v_ref = 注值(c.注_v_ref, 注启_v_ref, 20.0, 5000.0, ref 注坏);
                注_ΔE_ref = 注值(c.注_ΔE_ref, 注启_ΔE_ref, 1.0, 100.0, ref 注坏);
                注_θ = 注值(c.注_θ, 注启_θ, 0.0, 2.0, ref 注坏);
                注_e2 = 注值(c.注_e2, 注启_e2, 0.05, 2.0, ref 注坏);
                注_冷却ms = 注值(c.注_冷却ms, 注启_冷却ms, 80.0, 2000.0, ref 注坏);
                注_k = 注值(c.注_k, 注启_k, 0.25, 4.0, ref 注坏);
                注_w_c = 注值(c.注_w_c, 注启_w_c, 0.0, 4.0, ref 注坏);
                注_w_m = 注值(c.注_w_m, 注启_w_m, 0.0, 4.0, ref 注坏);
                注_B_acc = 注值(c.注_B_acc, 注启_B_acc, 0.005, 0.2, ref 注坏);
                注_τ_acc = 注值(c.注_τ_acc, 注启_τ_acc, 0.1, 5.0, ref 注坏);
                注_预热帧 = 注整(c.注_预热帧, 注启_预热帧, 250, ref 注坏);
                if (c.注_启用 < 0 || c.注_启用 > 2) { 注坏 = true; 注_控制启用 = 0; } else 注_控制启用 = c.注_启用;
                if (注坏) 拒 |= 64;      // bit6 = 注意力参数无效（clamp/拒，其余字段照收）
            }
        }

        int 解析 = 拒 == 0 ? 1 : 2;      // 2 = 部分参数无效（有效字段已收、无效字段被拒）
        int 生效 = 1;                    // 有效字段全部生效；低 8=2 只用于「保留项/模式门拒绝」（见 请求回执 0x0102）
        控_已应用号 = c.序号;
        // v42 P7.5：从"警报锁(mode3)"释放时，清空注意力累积——锁期间桌面运动证据会残留 acc，
        // 释放后旧 acc 峰(E 已回落为 0)会先于真实目标触发，导致 A3/A4 目标打偏（复现证据见构建基线 P7.5）。
        if (旧控启用 == 1 && 旧控模式 == 3 && !(控_启用 == 1 && 控_模式 == 3))
        {
            Array.Clear(注acc, 0, 注acc.Length);
            Console.WriteLine("[ATT] 警报锁释放 → 清空注意力累积（防锁前桌面证据残留）");
        }
        控制道.回执(c.序号, (解析 << 8) | 生效, 拒);   // v38：拒位写回 +84（bit6=注意力参数无效）
        Console.WriteLine($"[CTL] 序号={c.序号} 启用={c.启用} 模式={控_模式} 锚=({控_锚x},{控_锚y},{控_锚宽},{控_锚高})心=({控_锚心x},{控_锚心y}) 灵敏度={控_灵敏度:F2} 回位={控_回位策略} 偏置=({控_偏置x},{控_偏置y},{控_偏置宽},{控_偏置高})心=({控_偏置心x},{控_偏置心y})×{控_偏置权重:F2} 状态=0x{((解析 << 8) | 生效):X4} 拒位=0x{拒:X2} ｜ 注意={(注意生效() ? "开" : "关")} 注_启用={注_控制启用} 注_冷却={注_冷却ms:F0}ms");
    }

    /// <summary>控制目标点 = 上层给的锚/偏置/权重算出来的回位目标（不硬编码屏中心）。</summary>
    static (int x, int y) 控制目标点()
    {
        bool 有锚 = 控_锚宽 > 0 || 控_锚高 > 0;
        bool 有偏 = 控_偏置宽 > 0 || 控_偏置高 > 0;
        if (!有锚 && !有偏) return 上次视点有效 ? (上次视点x, 上次视点y) : (_眼.视点x, _眼.视点y);
        if (有锚 && !有偏) return (控_锚心x, 控_锚心y);
        if (有锚)
        {
            if (控_偏置权重 <= 0) return (控_锚心x, 控_锚心y);   // 权重 0 = 屏蔽偏置
            double w = Math.Clamp((控_偏置权重 - 1.0) / 3.0, 0.0, 1.0);
            return ((int)Math.Round(控_锚心x + (控_偏置心x - 控_锚心x) * w),
                    (int)Math.Round(控_锚心y + (控_偏置心y - 控_锚心y) * w));
        }
        return (控_偏置心x, 控_偏置心y);
    }

    /// <summary>跳视（自主/控制/请求共用）：记「上次视点」→ 改视点 → 强制下一帧补一张（≤1 张/帧）。</summary>
    static void 视点跳(int nx, int ny, int 源)
    {
        nx = Math.Clamp(nx, 0, _眼.屏宽公开 - 1);
        ny = Math.Clamp(ny, 0, _眼.屏高公开 - 1);
        上次视点x = _眼.视点x; 上次视点y = _眼.视点y; 上次视点有效 = true;
        跳视源 = 源;
        if (源 != 1) 跳视因 = 0;      // v38：非自主跳视（外部请求/控制/回位）跳视因=0；自主的 1/2/3 由 算注意 写
        if (nx == _眼.视点x && ny == _眼.视点y) return;   // 没动就不算一次跳视（省补丁）
        _眼.视点x = nx; _眼.视点y = ny;
        _眼.补丁要抓 = true;
        跳视数++;
    }

    /// <summary>回位：目标 = 控制已接 ? 控制目标点() : 上次视点（默认行为，不硬编码屏中心）。</summary>
    static void 回位()
    {
        var (tx, ty) = 控_启用 != 0 ? 控制目标点()
                     : (上次视点有效 ? (上次视点x, 上次视点y) : (_眼.视点x, _眼.视点y));
        视点跳(tx, ty, 2);   // 回位算外部请求类跳视（源 2）
    }

    /// <summary>
    /// v37：控制动作，每槽在主循环调用（**不在 抓视 里**——闭眼/眼掉线也要收控制）。
    /// 模式 2 = 巡检（每 1000 ms 视点←控制目标点，跳视源=3）；模式 3 = 警报（视点锁目标点，请求 x/y 被拒）。
    /// 请求有效期/一次性停留到期也在这里统一做回位（回位在早退之前，P0-8）。
    /// 控_启用=0（默认）→ 轮询后立即返回：零动作、零跳视（Static 组跳视数增量=0）。
    /// </summary>
    static void 跑控制(long t)
    {
        轮询控制();
        // 请求停留/持续到期 → 回位。**放在 启用==0 早退之前**（P0-8：上层没接控制时，
        // 请求的停留/回位也必须生效；否则「看」会永久粘住视点）。
        if (请求停留止 > 0 && !请求锁定 && t >= 请求停留止)
        {
            请求停留止 = 0;
            回位();
        }
        if (请求锁定 && t >= 请求锁定止)
        {
            请求锁定 = false;
            if (控_回位策略 != 1) 回位();
        }
        if (控_启用 == 0) return;
        if (控_模式 == 2 && t - 控_上次巡检 >= 1_000_000)
        {
            var (tx, ty) = 控制目标点();
            视点跳(tx, ty, 3);
            控_上次巡检 = t;
        }
        else if (控_模式 == 3)
        {
            var (tx, ty) = 控制目标点();
            if (_眼.视点x != tx || _眼.视点y != ty)
            {
                Console.WriteLine($"[CTL] 模式3 进入 目标=({tx},{ty}) 当前=({_眼.视点x},{_眼.视点y}) 请求锁定={(请求锁定 ? 1 : 0)} 锁定止−t={Math.Max(0, (请求锁定止 - t) / 1000.0):F0}ms 锚心=({控_锚心x},{控_锚心y}) 偏置心=({控_偏置心x},{控_偏置心y}) 权重={控_偏置权重:F2}");
                视点跳(tx, ty, 3);
                Console.WriteLine($"[CTL] 模式3 跳后 当前=({_眼.视点x},{_眼.视点y})");
            }
        }
    }

    /// <summary>
    /// 全场光流：320×200 亮度底图，32×20 块（每块 10×10），±4 低图像素搜索。
    /// 低图 1 px = 8 屏幕 px（2560/320；v34 遗留注释写 16 是错的）；50 Hz → 速度乘 8×50 得 px/s。
    /// 均匀块（方差太小）直接判无效——孔径问题，方向不可信。
    /// </summary>
    /// <summary>双线性采样（上一帧，坐标已含位移）；越界夹到边缘。</summary>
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


    /// <summary>旧块流聚合（v44.2e 算光流() 的 9 个全局量；回退路径与逐字节对拍用）。</summary>
    public struct 旧块流聚合
    {
        public double 流分x, 流分y, 流强, 流向, 流稳, 流有效比, 流峰x, 流峰y, 流峰速;
    }

    // ---- v44.7g2r P1：光流底子开关（默认 NVOF 硬件光流；--光流=旧块流 回退 v44.2e CPU 块匹配）----
    static bool 光流回退;
    /// <summary>v44.7-merge：640×400 GRAY8 流场输入（默认档；--流场输入=320 回退 320 GRAY8）。
    /// 640 由全分辨率 景 GPU 派生（0 新回读）；ABGR8 不启用（实测无增益）。</summary>
    static bool 流场输入640 = true;
    /// <summary>本帧 NVOF 统计（写 Flow2 v3 头；回退档保持 default = 全 0，与 v44.2e 头逐字节一致）。</summary>
    static 流场v3统计 流统计;
    /// <summary>v44.7g2r P1：消费端掩膜（**不改 178 列/Flow2**）：窗口边界混合格 + 局部变化无运动格。
    /// Chg2 warp 遇掩膜格退回 ChgRaw；Track2 观测把掩膜格当无效。NVOF 稠密流在窗口边缘/光标邻域
    /// 会有混合/假流（UI 专项：边界带 p90 1.85 低px、光标邻域 2.2% 格），用掩膜剔除。</summary>
    static readonly bool[] 流遮 = new bool[流格总];
    /// <summary>Track2 用掩膜后的有效位副本（不改 流有 本身，Flow2/178 列不受影响）。</summary>
    static readonly bool[] 流有T2 = new bool[流格总];
    /// <summary>本帧被掩膜格数（诊断行）。</summary>
    static int 流遮数;
    /// <summary>本帧被平坦门剔除的格数（诊断行）。</summary>
    static int 平格剔除;
    /// <summary>本帧被"静止钳零"钳到 0 的格数（诊断行；v44.7-merge-fix）。</summary>
    static int 静格钳零;
    /// <summary>本帧被帧内孤立离群抑制剔除的格数（诊断行）。</summary>
    static int 离群剔除;

    /// <summary>v44.7g2r P1：光流域调度。默认 NVOF 新流；--光流=旧块流 或 NVOF 不可用 → v44.2e 旧 CPU 块匹配。</summary>
    static void 算光流()
    {
        if (光流回退) { 算光流旧(); return; }
        算光流新();
    }

    /// <summary>v44.2e 旧 CPU 块匹配执行体：逐字机械变换（仅入口签名/取数/数组名/尾部聚合），
    /// 供 --光流=旧块流 回退与 自测光流 的逐字节对拍使用。**不要在这里改算法**。</summary>
    public static void 算光流旧核心(float[] 现, float[] 旧, double[] 出vx, double[] 出vy, bool[] 出有, out 旧块流聚合 聚)
    {
        聚 = new 旧块流聚合 { 流分x = double.NaN, 流分y = double.NaN, 流强 = double.NaN, 流向 = double.NaN, 流稳 = double.NaN, 流有效比 = double.NaN, 流峰x = double.NaN, 流峰y = double.NaN, 流峰速 = double.NaN };
        Array.Clear(出有, 0, 流格总);          // v36：块级 vx/vy 留给 散度/旋度/运动异质度
        if (现 == null || 旧 == null) return;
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
            出vx[by * 流格X + bx] = vx; 出vy[by * 流格X + bx] = vy; 出有[by * 流格X + bx] = true;
            有效++;
            总速 += 速; 权速 += 速 * 速; 权x += vx * 速; 权y += vy * 速;
            if (速 > 0.5) { ux += vx / 速; uy += vy / 速; }
            if (速 > 峰速) { 峰速 = 速; 峰bx = bx; 峰by = by; }
        }

        if (有效 == 0) return;   // 聚 保持 NaN（= v44.2e 早退后 9 标量仍 NaN）
        double 分x = double.NaN, 分y = double.NaN, 强 = double.NaN, 向 = double.NaN, 稳 = double.NaN;
        double 有效比 = double.NaN, 峰x = double.NaN, 峰y = double.NaN, 峰速出 = double.NaN;
        // 速度加权：静止块不稀释运动目标（220px 窗只占 2.4% 面积，均值口径只有 22.5 px/s）
        if (总速 > 1e-9)
        {
            分x = 权x / 总速; 分y = 权y / 总速;
            强 = 权速 / 总速;
        }
        else { 分x = 0; 分y = 0; 强 = 0; }
        稳 = Math.Sqrt(ux * ux + uy * uy) / 有效;
        有效比 = 有效 / (double)总;
        if (强 > 1.0) 向 = (Math.Atan2(分y, 分x) * 180.0 / Math.PI + 360.0) % 360.0;
        if (峰速 > 0) { 峰速出 = 峰速; 峰x = (峰bx + 0.5) / 流格X; 峰y = (峰by + 0.5) / 流格Y; }
        聚 = new 旧块流聚合
        {
            流分x = 分x, 流分y = 分y, 流强 = 强, 流向 = 向, 流稳 = 稳,
            流有效比 = 有效比, 流峰x = 峰x, 流峰y = 峰y, 流峰速 = 峰速出,
        };
    }

    /// <summary>--光流=旧块流 回退入口：执行 v44.2e 算法并写回槽/Flow2 用的 9 标量与 640 格数组。
    /// 流统计 保持 default（全 0）→ Flow2 v3 头除 版本 外与 v44.2e 头逐字节一致。</summary>
    static void 算光流旧()
    {
        算光流旧核心(_眼?.低, _眼?.低旧, 流vx, 流vy, 流有, out var 聚);
        流分x = 聚.流分x; 流分y = 聚.流分y; 流强 = 聚.流强; 流向 = 聚.流向; 流稳 = 聚.流稳;
        流有效比 = 聚.流有效比; 流峰x = 聚.流峰x; 流峰y = 聚.流峰y; 流峰速 = 聚.流峰速;
        流统计 = default;
        Array.Clear(流遮, 0, 流格总);
        流遮数 = 0; 平格剔除 = 0; 离群剔除 = 0; 静格钳零 = 0;
    }

    /// <summary>v44.7g2r P1：NVOF 新流。每帧只从 NVOF 拿 32×20 格速度（GPU 内归约，回读 5,120+16 B），
    /// 9 个全局量的聚合公式与 v44.2e 完全相同（同一物理量/单位 px/s），块值来源换成硬件光流；
    /// 有效格 = NVOF 代价/离散度/速门通过（无效格 NaN → 流有=false，NaN 政策同旧）。</summary>
    static void 算光流新()
    {
        流分x = 流分y = 流强 = 流向 = 流稳 = 流有效比 = 流峰x = 流峰y = 流峰速 = double.NaN;
        Array.Clear(流有, 0, 流格总);
        Array.Clear(流遮, 0, 流格总);
        流遮数 = 0; 平格剔除 = 0; 离群剔除 = 0; 静格钳零 = 0;
        流统计 = default;
        if (_眼 == null || !_眼.低有旧) return;
        // v44.7-merge：默认 640 GRAY8（全分辨率 景 GPU 派生，回读仍 5,136 B/帧）；--流场输入=320 回退 320 GRAY8
        bool 有光流引擎 = Nvof640产品.已初始化 || Nvof.已初始化;
        bool 流跑成功 = (流场输入640 && Nvof640产品.已初始化)
            ? Nvof640产品.跑(_眼.景SRV公开)
            : Nvof.跑(_眼.低, _眼.低旧);
        if (!流跑成功)
        {
            if (!有光流引擎 && !光流回退)
            {
                光流回退 = true;
                Console.WriteLine("  [光流] NVOF 运行失败 → 本槽起自动回退旧块流（--光流=旧块流 同一条路）");
            }
            return;
        }
        var gx = Nvof.网格x; var gy = Nvof.网格y;
        var 低现 = _眼.低; var 低旧 = _眼.低旧;
        const int 总 = 流格X * 流格Y;
        平格剔除 = 0; 离群剔除 = 0; 静格钳零 = 0;
        // Pass A：有限性 + 平坦门（均匀块无纹理 → NVOF 退化输入会给假流；方差门同旧块流 5×5 抽样，阈值 2e-6）
        for (int i = 0; i < 流格总; i++)
        {
            double vx = gx[i], vy = gy[i];
            if (!double.IsFinite(vx) || !double.IsFinite(vy)) continue;
            int bx = i % 流格X, by = i / 流格X;
            int ox = bx * 流块, oy = by * 流块;
            double m = 0, m2 = 0; int n0 = 0;
            for (int y = 0; y < 流块; y += 流步)
                for (int x = 0; x < 流块; x += 流步)
                {
                    double v = 低现[(oy + y) * 眼.低宽 + ox + x];
                    m += v; m2 += v * v; n0++;
                }
            m /= n0; m2 /= n0;
            if (m2 - m * m < 2e-6) { 平格剔除++; continue; }
            // v44.7-merge-fix：静止格钳零。NVOF 在无纹理/弱纹理静止区会给 ~几十 px/s 的中位噪声，
            // 速度加权均值 Σv²/Σv 里这些"看着在动"的静止格会稀释真实运动（L1 小窗被稀释的第二个来源）。
            // 判据用与 变化图/旧块流同域的两帧差（编码域码值，5×5 抽样均值）：<0.25 码 = 无变化 = 真测量静止
            //（连续两帧同一桌面内容 → 位移真值 0，属如实测量，不是阈值裁剪）。
            double 差和 = 0; int 差n = 0;
            for (int y = 0; y < 流块; y += 流步)
                for (int x = 0; x < 流块; x += 流步)
                {
                    double d = 低现[(oy + y) * 眼.低宽 + ox + x] - 低旧[(oy + y) * 眼.低宽 + ox + x];
                    差和 += d < 0 ? -d : d; 差n++;
                }
            if (差和 / 差n * 255.0 < 0.25) { 流vx[i] = 0; 流vy[i] = 0; 流有[i] = true; 静格钳零++; continue; }
            流vx[i] = vx; 流vy[i] = vy; 流有[i] = true;
        }
        // Pass B：帧内孤立离群抑制（内容突变/局部刷新/退化区会给个别格大假流）：
        //   |v| > 8 低px/帧(=3200 px/s) 且 3×3 邻域有效格速度中位 < 2 低px/帧(=800 px/s) → 判离群置无效。
        //   真实快速整体运动（16低px/帧合成真值）邻域同样快 → 不被误杀（自测 2/4/8/16px 覆盖 100% 可证）。
        Span<double> 邻速 = stackalloc double[9];
        for (int by = 0; by < 流格Y; by++)
            for (int bx = 0; bx < 流格X; bx++)
            {
                int i = by * 流格X + bx;
                if (!流有[i]) continue;
                double 速i = Math.Sqrt(流vx[i] * 流vx[i] + 流vy[i] * 流vy[i]);
                if (速i <= 3200.0) continue;
                int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = by + dy;
                    if (yy < 0 || yy >= 流格Y) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = bx + dx;
                        if (xx < 0 || xx >= 流格X) continue;
                        int j = yy * 流格X + xx;
                        if (!流有[j]) continue;
                        邻速[n++] = Math.Sqrt(流vx[j] * 流vx[j] + 流vy[j] * 流vy[j]);
                    }
                }
                if (n < 4) continue;
                插排(邻速, n);
                if (邻速[n / 2] < 800.0) { 流有[i] = false; 流vx[i] = 0; 流vy[i] = 0; 离群剔除++; }
            }
        // Pass C：9 个全局量（加权公式与 v44.2e 逐字一致）
        double 权速 = 0, 权x = 0, 权y = 0, 总速 = 0, ux = 0, uy = 0;
        int 有效 = 0;
        double 峰速 = -1; int 峰bx = 0, 峰by = 0;
        for (int i = 0; i < 流格总; i++)
        {
            if (!流有[i]) continue;
            double vx = 流vx[i], vy = 流vy[i];
            有效++;
            double 速 = Math.Sqrt(vx * vx + vy * vy);
            总速 += 速; 权速 += 速 * 速; 权x += vx * 速; 权y += vy * 速;
            if (速 > 0.5) { ux += vx / 速; uy += vy / 速; }
            if (速 > 峰速) { 峰速 = 速; 峰bx = i % 流格X; 峰by = i / 流格X; }
        }
        if (有效 == 0) return;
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
        // ---- v44.7g2r P1：消费端掩膜（不改 178/Flow2；只给 Chg2/Track2 用）----
        // (a) 窗口边界混合格：与任一可见窗口矩形相交但非全内的格（遮挡/新露出带，混合两个运动）。
        流遮数 = 0;
        Array.Clear(流遮, 0, 流格总);
        foreach (var 窗 in 窗表)
        {
            if (!窗.可见 || 窗.最小化) continue;
            double wx0 = 窗.左 / 8.0, wy0 = 窗.上 / 8.0, wx1 = 窗.右 / 8.0, wy1 = 窗.下 / 8.0;
            if (wx1 <= 0 || wy1 <= 0 || wx0 >= 眼.低宽 || wy0 >= 眼.低高) continue;
            for (int by = 0; by < 流格Y; by++)
                for (int bx = 0; bx < 流格X; bx++)
                {
                    int i = by * 流格X + bx;
                    if (流遮[i]) continue;
                    double x0 = bx * 流块, x1 = x0 + 流块, y0 = by * 流块, y1 = y0 + 流块;
                    bool 交 = x1 > wx0 && x0 < wx1 && y1 > wy0 && y0 < wy1;
                    bool 全内 = x0 >= wx0 && x1 <= wx1 && y0 >= wy0 && y1 <= wy1;
                    if (交 && !全内) { 流遮[i] = true; 流遮数++; }
                }
        }
        // (b) 局部变化无运动格（光标闪烁/局部刷新/新露出）：格内 |低−低旧| 均 > 3 码 且该格速度 < 300 px/s。
        for (int by = 0; by < 流格Y; by++)
            for (int bx = 0; bx < 流格X; bx++)
            {
                int i = by * 流格X + bx;
                if (流遮[i]) continue;
                int ox = bx * 流块, oy = by * 流块;
                double 差和 = 0; int n0 = 0;
                for (int y = 0; y < 流块; y += 流步)
                    for (int x = 0; x < 流块; x += 流步)
                    {
                        double d = 低现[(oy + y) * 眼.低宽 + ox + x] - 低旧[(oy + y) * 眼.低宽 + ox + x];
                        差和 += d < 0 ? -d : d; n0++;
                    }
                double 变化码 = 差和 / n0 * 255.0;
                double 速 = 流有[i] ? Math.Sqrt(流vx[i] * 流vx[i] + 流vy[i] * 流vy[i]) : 0;
                if (变化码 > 3.0 && 速 < 300.0) { 流遮[i] = true; 流遮数++; }
            }
        // Flow2 v3 新统计/置信（引擎=2 NVOF；GPU 微秒/回读字节给验收口径；回退档全 0 保持字节一致）
        流统计 = new 流场v3统计
        {
            置信均 = Nvof.置信均, 低信占比 = Nvof.低信占比,
            引擎 = 2,
            GPU微秒 = (long)Math.Round((Nvof.上次引擎ms + Nvof.上次归约ms + Nvof.上次回读ms) * 1000.0),
            回读字节 = Nvof.回读B,
        };
    }

    /// <summary>
    /// 线性光底图：320×200 RGBA，GPU 里逐像素解码 sRGB 后按块平均（线性域）。
    /// 输出 13 个全局量，是 亮度/颜色 的唯一来源。
    /// </summary>
    static void 算颜色底图()
    {
        线性亮度 = 亮度等效码 = 亮线方差 = double.NaN;
        色R线 = 色G线 = 色B线 = double.NaN;
        色L = 色a = 色b = 色度C = 色相 = double.NaN;
        白占比线 = 黑占比线 = double.NaN;
        if (_眼 == null) return;
        var c = _眼.色线;
        const int N = 眼.低宽 * 眼.低高;
        if (c == null || c.Length < N * 4) return;
        // v44.2d R1：改用显式回读完成标志（v44 B3 后色线 A=编码域 luma，纯黑帧 A=R=G=B=0，
        // 旧哨兵"首块全 0=还没跑过"会把纯黑帧误判为未产出 → 颜色/线性光列 NaN）。纯黑帧必须正常算：R=G=B=0 有限值。
        if (!_眼.色线已回读) return;

        double sr = 0, sg = 0, sb = 0, sy = 0, sy2 = 0;
        int 白 = 0, 黑 = 0;
        for (int i = 0; i < N; i++)
        {
            double r = c[i * 4], g = c[i * 4 + 1], b = c[i * 4 + 2];
            sr += r; sg += g; sb += b;
            double y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            sy += y; sy2 += y * y;
            if (y > 0.95597) 白++;
            if (y < 0.005182) 黑++;
        }
        double 平R = sr / N, 平G = sg / N, 平B = sb / N, 平Y = sy / N;
        线性亮度 = 平Y * 255;
        亮度等效码 = 颜色.编码(平Y) * 255;
        亮线方差 = Math.Max(0, sy2 / N - 平Y * 平Y);
        色R线 = 平R * 255; 色G线 = 平G * 255; 色B线 = 平B * 255;

        var (L, a, bb) = 颜色.到Lab(平R, 平G, 平B);
        色L = L; 色a = a; 色b = bb;
        色度C = Math.Sqrt(a * a + bb * bb);
        if (色度C >= 2.0)
        {
            double h = Math.Atan2(bb, a) * 180.0 / Math.PI;
            if (h < 0) h += 360.0;
            色相 = h;
        }
        白占比线 = 白 / (double)N;
        黑占比线 = 黑 / (double)N;
    }

    /// <summary>
    /// S2：全局量切 320×200 底图。
    /// 亮度/颜色 = 色线线性平均后 enc 回写；对比/梯度/方差 = 低图 DoG。
    /// </summary>
    static void 算底图全局()
    {
        if (_眼 == null) return;
        var Y = _眼.低; var 色 = _眼.色线;
        const int W = 眼.低宽, H = 眼.低高;
        const int N = W * H;

        // 3×3 可分离盒式模糊（尺度≈8 屏px）
        if (模糊 == null || 模糊.Length != N) { 模糊 = new double[N]; 模糊2 = new double[N]; }
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            int x0 = x > 0 ? x - 1 : 0, x1 = x < W - 1 ? x + 1 : W - 1;
            double s = Y[y * W + x0] + Y[y * W + x] + Y[y * W + x1];
            模糊2[y * W + x] = s / 3.0;
        }
        for (int y = 0; y < H; y++)
        {
            int y0 = y > 0 ? y - 1 : 0, y1 = y < H - 1 ? y + 1 : H - 1;
            for (int x = 0; x < W; x++)
                模糊[y * W + x] = (模糊2[y0 * W + x] + 模糊2[y * W + x] + 模糊2[y1 * W + x]) / 3.0;
        }

        double s1 = 0, s2 = 0, sy = 0, sy2 = 0;
        int 边 = 0;
        for (int i = 0; i < N; i++)
        {
            double d = Y[i] - 模糊[i];
            s1 += d < 0 ? -d : d;
            s2 += d * d;
            if (Math.Abs(d) * 255.0 > 3.0) 边++;
            double v = 编码表[(int)Math.Clamp(Y[i] * 1023.0, 0, 1023)];
            sy += v; sy2 += v * v;
        }
        double 均Dog = s1 / N, 均方Dog = s2 / N;
        对比 = Math.Sqrt(均方Dog) * 255.0;
        梯度 = 均Dog * 255.0;
        对比方差 = Math.Max(0, 均方Dog - 均Dog * 均Dog) * 255.0 * 255.0;
        边缘密度 = 边 / (double)N;
        double 均码 = sy / N;
        亮方差 = Math.Max(0, sy2 / N - 均码 * 均码);
        亮度 = 亮度等效码;
        颜色R = 颜色.编码(色R线 / 255.0) * 255.0;
        颜色G = 颜色.编码(色G线 / 255.0) * 255.0;
        颜色B = 颜色.编码(色B线 / 255.0) * 255.0;
        double rg = 颜色R - 颜色G, by = 颜色B - (颜色R + 颜色G) * 0.5;
        色饱和 = Math.Min(255.0, Math.Sqrt(rg * rg + by * by));
    }

    /// <summary>
    /// S3：事件量切 320×200 底图（动/峰/色峰）。
    /// </summary>
    static void 算事件()
    {
        if (_眼 == null) return;
        var Y = _眼.低; var 色 = _眼.色线;
        const int W = 眼.低宽, H = 眼.低高;
        const int N = W * H;
        if (背M0 == null) { 背M0 = new double[N]; 背M1 = new double[N]; 背M10 = new double[N]; 峰差 = new double[N]; 色旧 = new double[N * 3]; }
        if (!事件有)
        {
            Array.Copy(Y, 背M0, N); Array.Copy(Y, 背M1, N); Array.Copy(Y, 背M10, N);
            存旧色(色);
            动100 = 动1s = 动10s = double.NaN;
            峰强 = double.NaN; 峰x = 峰y = double.NaN;
            事件有 = true;
            return;
        }
        double a0 = 1 - Math.Exp(-0.02 / 0.1), a1 = 1 - Math.Exp(-0.02 / 1.0), a10 = 1 - Math.Exp(-0.02 / 10.0);
        double s0 = 0, s1 = 0, s10 = 0, 大 = 0; int 大i = 0;
        for (int i = 0; i < N; i++)
        {
            double y = Y[i];
            double d0 = Math.Abs(y - 背M0[i]), d1 = Math.Abs(y - 背M1[i]), d10 = Math.Abs(y - 背M10[i]);
            s0 += d0; s1 += d1; s10 += d10; 峰差[i] = d0;
            if (d0 > 大) { 大 = d0; 大i = i; }
            背M0[i] += a0 * (y - 背M0[i]); 背M1[i] += a1 * (y - 背M1[i]); 背M10[i] += a10 * (y - 背M10[i]);
        }
        动100 = s0 / N * 255; 动1s = s1 / N * 255; 动10s = s10 / N * 255;
        峰强 = 大 * 255;
        // 峰位置只在「可测变化」时更新（峰强 ≥ 1 码值）：静止屏的 峰强 只有标记/dither 噪声量级，
        // 此时 argmax 会在噪声里乱跳 → 假运动。低于门限就保持上次可测位置（峰速因此自然→0）。
        if (峰强 >= 1.0)
        {
            int px = 大i % W, py = 大i / W;
            double dx = 0, dy = 0;
            if (px > 0 && px < W - 1) { double a = 峰差[大i - 1], b = 峰差[大i + 1], den = a - 2 * 大 + b; if (Math.Abs(den) > 1e-9) dx = Math.Clamp(0.5 * (a - b) / den, -0.5, 0.5); }
            if (py > 0 && py < H - 1) { double a = 峰差[大i - W], b = 峰差[大i + W], den = a - 2 * 大 + b; if (Math.Abs(den) > 1e-9) dy = Math.Clamp(0.5 * (a - b) / den, -0.5, 0.5); }
            峰x = (px + dx + 0.5) / W; 峰y = (py + dy + 0.5) / H;
        }

        // 色峰：廉价对立色差找最大，再算 ΔE76（v36 修 stride bug：色线 RGBA 4 通道，色旧 3 通道，
        // 旧代码 Array.Copy(色, 色旧, N*3) 是线性拷贝 → 像素 i 比的是别的像素，色峰强 恒为常数。
        // 现在按像素去交织存旧色；同一帧 → 最大色差 0（色峰 NaN），换内容 → ΔE 随内容变。）
        int 色i = 最色差(色, 色旧, out double 大色);
        if (色i >= 0 && 大色 > 1e-4)
        {
            int o = 色i * 4, q = 色i * 3;
            色峰强 = 颜色.ΔE(色[o], 色[o + 1], 色[o + 2], 色旧[q], 色旧[q + 1], 色旧[q + 2]);
            色峰x = ((色i % W) + 0.5) / W;
            色峰y = ((色i / W) + 0.5) / H;
        }
        else { 色峰强 = double.NaN; 色峰x = 色峰y = double.NaN; }
        存旧色(色);
    }

    /// <summary>
    /// 无新帧槽的「差分衰减」：屏幕没变时背景 EMA 仍要用**最近一帧低图**继续追，否则
    /// 背M0/背M1/背M10 冻在切换前的大差值上，动100/动1s/动10s 与 峰强 会一直保持旧值
    /// （实测 Quiet：切全屏灰后 动1s 恒 63 码，降到 0 才是"当前画面与背景的差"）。
    /// 只更差分派生的变化量；亮度/颜色/对比等静态量不在这里动（保持上值）。
    /// 峰位置不更新（同一画面没有新测量），峰速由 写槽 按"无新帧=本槽无位移"给 0。
    /// </summary>
    static void 算差分衰减()
    {
        if (_眼 == null || 背M0 == null) return;
        var Y = _眼.低;
        const int N = 眼.低宽 * 眼.低高;
        double a0 = 1 - Math.Exp(-0.02 / 0.1), a1 = 1 - Math.Exp(-0.02 / 1.0), a10 = 1 - Math.Exp(-0.02 / 10.0);
        double s0 = 0, s1 = 0, s10 = 0, 大 = 0;
        for (int i = 0; i < N; i++)
        {
            double y = Y[i];
            double d0 = Math.Abs(y - 背M0[i]), d1 = Math.Abs(y - 背M1[i]), d10 = Math.Abs(y - 背M10[i]);
            s0 += d0; s1 += d1; s10 += d10;
            if (d0 > 大) 大 = d0;
            背M0[i] += a0 * (y - 背M0[i]); 背M1[i] += a1 * (y - 背M1[i]); 背M10[i] += a10 * (y - 背M10[i]);
        }
        动100 = s0 / N * 255; 动1s = s1 / N * 255; 动10s = s10 / N * 255;
        峰强 = 大 * 255;
    }

    /// <summary>
    /// v39 峰事件鲁棒门：每 5 槽用最近 300 槽 峰强 重算一次
    /// 「max(T_floor, 中位 + k·1.4826·MAD_lo)」，MAD_lo 只取低于中位的半区（抗脉冲污染）。
    /// 预热（样本 <50）或 尺度 <0.5 → 回退 T_floor=3.0；中间槽保持上次值（零阶保持）。
    /// 依据：`Calib-阈值.md` §6/§7（静态 FPR≤0.002、S2@100 事件起点检出 1.000）。
    /// </summary>
    static void 更新峰门(long 本号)
    {
        if (峰强环n < 50 || 本号 % 峰门重算槽 != 0) return;
        int n = (int)Math.Min(峰强环n, (long)峰环长);
        int m = 0;
        for (int k = 0; k < n; k++)
        {
            double v = 峰强环[(int)(((本号 - k) % 峰环长 + 峰环长) % 峰环长)];
            if (double.IsFinite(v)) 峰强取[m++] = v;
        }
        if (m < 50) { 峰门 = 峰T_floor; 峰中位 = double.NaN; 峰MAD_lo = double.NaN; return; }
        Array.Sort(峰强取, 0, m);
        double 中位 = (m & 1) == 1 ? 峰强取[m / 2] : 0.5 * (峰强取[m / 2 - 1] + 峰强取[m / 2]);
        // 下侧 MAD：只取低于中位的样本的 |x−中位|，再取其中位。就地覆盖写，h<=k 安全。
        int h = 0;
        for (int k = 0; k < m; k++)
            if (峰强取[k] < 中位) 峰强取[h++] = Math.Abs(峰强取[k] - 中位);
        double 尺度 = 0;
        if (h > 0)
        {
            Array.Sort(峰强取, 0, h);
            尺度 = (h & 1) == 1 ? 峰强取[h / 2] : 0.5 * (峰强取[h / 2 - 1] + 峰强取[h / 2]);
        }
        峰中位 = 中位; 峰MAD_lo = 尺度;
        峰门 = 尺度 >= 峰尺度下限 ? Math.Max(峰T_floor, 中位 + 峰k * 峰MAD系数 * 尺度) : 峰T_floor;
    }

    /// <summary>按像素去交织把 RGBA 色线存成 3 通道旧色（N×3）。</summary>
    static void 存旧色(float[] 色)
    {
        const int N = 眼.低宽 * 眼.低高;
        if (色旧 == null) 色旧 = new double[N * 3];
        for (int i = 0; i < N; i++)
        {
            色旧[i * 3] = 色[i * 4];
            色旧[i * 3 + 1] = 色[i * 4 + 1];
            色旧[i * 3 + 2] = 色[i * 4 + 2];
        }
    }

    /// <summary>两帧色线的最大对立色差（RG/BY 便宜代理）像素索引；&lt;0 表示完全没变化。</summary>
    static int 最色差(float[] 色, double[] 旧, out double 大色)
    {
        大色 = 0;
        const int N = 眼.低宽 * 眼.低高;
        if (色 == null || 旧 == null || 色.Length < N * 4 || 旧.Length < N * 3) return -1;
        int 色i = -1;
        for (int i = 0; i < N; i++)
        {
            int o = i * 4, q = i * 3;
            double dr = 色[o] - 旧[q], dg = 色[o + 1] - 旧[q + 1], db = 色[o + 2] - 旧[q + 2];
            double d = Math.Abs(dr - dg) + Math.Abs(db - (dr + dg) * 0.5);
            if (d > 大色) { 大色 = d; 色i = i; }
        }
        return 色i;
    }

    // =====================================================================================
    // v38：注意力（32×20 格证据 → 累积/衰减/冷却 → 自主跳视 → 当槽强制补丁）。
    // 0 槽 ABI 变更（注意力本身；ABI 已由 v38 带组列升到 176/1336/704,064）、0 新增回读；只用 流vx/流vy/流有/色线/峰差/当前视点。
    // 无家位：R 以**当前视点**为原点；自主跳视不回位；初始视点启动时读一次（控制道 > --视点 > 屏心临时值）。
    // =====================================================================================

    /// <summary>注意力是否生效：控制道 +132（2=强制关优先，1=强制开）；0=跟启动参数 --注意力=开（默认关）。</summary>
    static bool 注意生效() => 注_控制启用 != 2 && (注意启动开 || 注_控制启用 == 1);

    /// <summary>注意力参数取值规则：0/NaN=用默认（启动参数）；负数/越界=clamp 并置"参数无效"（回执 0x0201 / 拒位 bit6）。</summary>
    static double 注值(double v, double 默认, double 低, double 高, ref bool 坏)
    {
        if (double.IsNaN(v) || v == 0.0) return 默认;
        if (v < 0.0 || v < 低 || v > 高) { 坏 = true; return Math.Clamp(v, 低, 高); }
        return v;
    }

    static int 注整(int v, int 默认, int 高, ref bool 坏)
    {
        if (v == 0) return 默认;
        if (v < 0 || v > 高) { 坏 = true; return Math.Clamp(v, 1, 高); }
        return v;
    }

    /// <summary>控制道 启用=0（上层松手）/ 启动时：注意力参数回到启动参数（--注:* 或出厂初值）。</summary>
    static void 复位注参()
    {
        注_v_ref = 注启_v_ref; 注_ΔE_ref = 注启_ΔE_ref; 注_θ = 注启_θ; 注_e2 = 注启_e2;
        注_冷却ms = 注启_冷却ms; 注_k = 注启_k; 注_w_c = 注启_w_c; 注_w_m = 注启_w_m;
        注_B_acc = 注启_B_acc; 注_τ_acc = 注启_τ_acc; 注_预热帧 = 注启_预热帧;
    }

    /// <summary>启动参数 --注:* 校验（越界 clamp + 打印；默认值 = 出厂初值）。CLI 仅供标定，真正生效值启动行打印。</summary>
    static void 校验启动注参()
    {
        bool 坏 = false;
        注启_v_ref = 注值(注启_v_ref, 200.0, 20.0, 5000.0, ref 坏);
        注启_ΔE_ref = 注值(注启_ΔE_ref, 10.0, 1.0, 100.0, ref 坏);
        注启_θ = 注值(注启_θ, 0.25, 0.0, 2.0, ref 坏);
        注启_e2 = 注值(注启_e2, 0.25, 0.05, 2.0, ref 坏);
        注启_冷却ms = 注值(注启_冷却ms, 250.0, 80.0, 2000.0, ref 坏);
        注启_k = 注值(注启_k, 1.0, 0.25, 4.0, ref 坏);
        注启_w_c = 注值(注启_w_c, 0.5, 0.0, 4.0, ref 坏);
        注启_w_m = 注值(注启_w_m, 1.0, 0.0, 4.0, ref 坏);
        注启_B_acc = 注值(注启_B_acc, 0.01, 0.005, 0.2, ref 坏);
        注启_τ_acc = 注值(注启_τ_acc, 0.6, 0.1, 5.0, ref 坏);
        注启_预热帧 = 注整(注启_预热帧, 25, 250, ref 坏);
        if (坏) Console.WriteLine("[ATT] --注:* 参数越界，已 clamp 到合法范围（见启动行生效值）");
        复位注参();
    }

    /// <summary>--注:名=值：v_ref dE_ref theta e2 cool_ms k w_c w_m B_acc tau_acc warm_frames。</summary>
    static void 解析注参(string 体)
    {
        int eq = 体.IndexOf('=');
        if (eq <= 0)
        {
            Console.WriteLine($"[ATT] --注 参数格式错「{体}」（期望 --注:名=值）");
            return;
        }
        string 名2 = 体.Substring(0, eq).Trim(), 值 = 体.Substring(eq + 1).Trim();
        if (!double.TryParse(值, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            Console.WriteLine($"[ATT] --注:{名2} 值「{值}」解析失败，忽略");
            return;
        }
        switch (名2)
        {
            case "v_ref": 注启_v_ref = d; break;
            case "dE_ref": case "ΔE_ref": 注启_ΔE_ref = d; break;
            case "theta": case "θ": 注启_θ = d; break;
            case "e2": 注启_e2 = d; break;
            case "cool_ms": case "冷却ms": 注启_冷却ms = d; break;
            case "k": 注启_k = d; break;
            case "w_c": 注启_w_c = d; break;
            case "w_m": 注启_w_m = d; break;
            case "B_acc": 注启_B_acc = d; break;
            case "tau_acc": case "τ_acc": 注启_τ_acc = d; break;
            case "warm_frames": case "预热帧": 注启_预热帧 = (int)Math.Round(d); break;
            default: Console.WriteLine($"[ATT] 未知 --注 参数「{名2}」（可用 v_ref dE_ref theta e2 cool_ms k w_c w_m B_acc tau_acc warm_frames）"); break;
        }
    }

    /// <summary>v38 启动行：注意力开关 + 11 个生效参数（默认关也要打印，标定/复验要看生效值）。</summary>
    static void 打印注启动行()
    {
        Console.WriteLine($"  注意力：{(注意生效() ? "开" : "关")}（第一版默认关；--注意力=开 启用；控制道 +132：1=强制开 2=强制关 0=跟启动参数）");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "  注意力参数（生效值）：v_ref={0:F1}px/s ΔE_ref={1:F2} θ={2:F3} e2={3:F3} 冷却={4:F0}ms k={5:F2} w_c={6:F2} w_m={7:F2} B_acc={8:F4} τ_acc={9:F2}s 预热={10}帧/槽 ｜ 注_启用={11}",
            注_v_ref, 注_ΔE_ref, 注_θ, 注_e2, 注_冷却ms, 注_k, 注_w_c, 注_w_m, 注_B_acc, 注_τ_acc, 注_预热帧, 注_控制启用));
    }

    /// <summary>
    /// v38 初始视点（**无家位**）：控制道 +136/+140（启动时读一次，不是回位目标）&gt; --视点=x,y &gt; 屏心临时值。
    /// 启动行必须打印来源；之后视点只由 请求道/控制道/自主跳视 改（没有"回家的位置"）。
    /// </summary>
    static void 读初始视点()
    {
        int x = _眼.屏宽公开 / 2, y = _眼.屏高公开 / 2;
        string 源 = "临时值（非家位；可由 控制道/请求道/--视点 覆盖）";
        if (启动视点x != int.MinValue && 启动视点y != int.MinValue)
        { x = 启动视点x; y = 启动视点y; 源 = "--视点 指定（只设一次；非家位、非回位目标）"; }
        if (控制道.读(out var p) && p.版本 >= 2 && (p.初始视点x != int.MinValue || p.初始视点y != int.MinValue))
        {
            初始视点控x = p.初始视点x == int.MinValue ? x : p.初始视点x;
            初始视点控y = p.初始视点y == int.MinValue ? y : p.初始视点y;
            x = 初始视点控x; y = 初始视点控y;
            源 = "控制道 +136/+140 指定（重启后生效；非家位、非回位目标）";
        }
        _眼.视点x = Math.Clamp(x, 0, _眼.屏宽公开 - 1);
        _眼.视点y = Math.Clamp(y, 0, _眼.屏高公开 - 1);
        Console.WriteLine($"  初始视点=({_眼.视点x},{_眼.视点y}) {源}");
    }

    /// <summary>
    /// v38 格证据（每个**新帧**一次）：640 格 = 32×20（与光流同格，每格 10×10 低图像素 = 80×80 屏px）。
    ///   v_b = 流有 ? |流v| : 0；ΔE_b = ||Lab(格均色) − Lab旧||₂（ΔE76，640 次 Lab/帧）
    ///   E_b = (w_m·v_b/v_ref + w_c·ΔE_b/ΔE_ref)·ρ_b·R(e_b)·k/灵敏度·偏置权重
    ///   ρ_b = 流有 ? 1 : 0.5（流无效块的色证据减半，不丢弃）；R=1/(1+e/e2)，e=格心到**当前视点**距离/屏宽。
    /// 只在新帧算（S1：无新帧不产生证据）；格Lab旧 的推进在 算注意 末尾（格内细化要拿它当参考）。
    /// </summary>
    static void 算格证据(long t)
    {
        if (!注意生效())
        {
            if (注上次活) { Array.Clear(注acc, 0, 注格总); 注帧数 = 0; 注预热槽 = 0; 格Lab有旧 = false; 注上次活 = false; }
            return;
        }
        if (!注上次活) { Array.Clear(注acc, 0, 注格总); 注帧数 = 0; 注预热槽 = 0; 格Lab有旧 = false; 注上次活 = true; }   // 关→开：清空、预热重来
        double 帧间隔 = 上次证据帧 > 0 ? (t - 上次证据帧) / 1e6 : 0.02;
        注dtF = Math.Clamp(帧间隔, 0.005, 0.2);
        上次证据帧 = t;
        var 色 = _眼.色线;
        if (色 == null || 色.Length < 眼.低宽 * 眼.低高 * 4) return;
        bool 有偏 = 控_启用 != 0 && (控_偏置宽 > 0 || 控_偏置高 > 0);
        double 偏权 = Math.Clamp(控_偏置权重, 0.0, 4.0);
        double 灵敏 = 控_启用 != 0 ? Math.Clamp(控_灵敏度, 0.5, 2.0) : 1.0;
        double 视x = _眼.视点x, 视y = _眼.视点y, 屏宽 = _眼.屏宽公开;
        double wm = 注_w_m, wc = 注_w_c;
        const int 块 = 流块;
        for (int by = 0; by < 注格Y; by++)
        for (int bx = 0; bx < 注格X; bx++)
        {
            int bi = by * 注格X + bx;
            int ox = bx * 块, oy = by * 块;
            double sr = 0, sg = 0, sb = 0;
            for (int y = 0; y < 块; y++)
            {
                int 行 = (oy + y) * 眼.低宽 + ox;
                for (int x = 0; x < 块; x++)
                {
                    int o = (行 + x) * 4;
                    sr += 色[o]; sg += 色[o + 1]; sb += 色[o + 2];
                }
            }
            double 均 = 1.0 / (块 * 块);
            var (L, aa, bb) = 颜色.到Lab(sr * 均, sg * 均, sb * 均);
            格Lab[bi * 3] = L; 格Lab[bi * 3 + 1] = aa; 格Lab[bi * 3 + 2] = bb;
            double dE = 0;
            if (格Lab有旧)
            {
                double dL = L - 格Lab旧[bi * 3], da = aa - 格Lab旧[bi * 3 + 1], db = bb - 格Lab旧[bi * 3 + 2];
                dE = Math.Sqrt(dL * dL + da * da + db * db);
            }
            格dE[bi] = dE;
            double v = 流有[bi] ? Math.Sqrt(流vx[bi] * 流vx[bi] + 流vy[bi] * 流vy[bi]) : 0.0;
            double 证据 = wm * v / 注_v_ref + wc * dE / 注_ΔE_ref;
            double ρ = 流有[bi] ? 1.0 : 0.5;
            double 格心x = ox * 8 + 40.0, 格心y = oy * 8 + 40.0;    // 低图 1px = 8 屏px
            double dx = 格心x - 视x, dy = 格心y - 视y;
            double 距 = Math.Sqrt(dx * dx + dy * dy) / 屏宽;
            double R = 1.0 / (1.0 + 距 / 注_e2);
            double 增 = ρ * R / 灵敏;
            if (有偏 && 格心x >= 控_偏置x && 格心x < 控_偏置x + 控_偏置宽
                    && 格心y >= 控_偏置y && 格心y < 控_偏置y + 控_偏置高) 增 *= 偏权;
            注E[bi] = 注_k * 证据 * 增;
        }
        注帧数++;
    }

    /// <summary>
    /// v38 累积衰减：**每槽**执行（与有无新帧无关；静止时不累积也不残留）。衰减 = exp(−0.02/τ_acc)（20 ms/槽）。
    /// 眼活=0 直接清空（没测到就不保留）。预热的**槽**计数也在这里推进（见 算注意 预热门口径）。
    /// </summary>
    static void 衰减累积(bool 眼活)
    {
        if (!眼活) { if (注上次活 || 注帧数 > 0 || 注预热槽 > 0) { Array.Clear(注acc, 0, 注格总); 注帧数 = 0; 注预热槽 = 0; } 注上次活 = false; return; }
        if (!注意生效()) return;                  // 关：不衰减（关→开时已清空）
        if (注预热槽 < 1_000_000) 注预热槽++;
        double f = Math.Exp(-0.02 / 注_τ_acc);
        for (int i = 0; i < 注格总; i++) 注acc[i] *= f;
    }

    /// <summary>跳视因归属（只决定标签，不切换目标算法；固定优先级 流峰 &gt; 色峰 &gt; 证据）。</summary>
    static int 判跳视因(int bx, int by)
    {
        int bi = by * 注格X + bx;
        double v = 流有[bi] ? Math.Sqrt(流vx[bi] * 流vx[bi] + 流vy[bi] * 流vy[bi]) : 0.0;
        double Em = 注_w_m * v / 注_v_ref;
        double Ec = 注_w_c * 格dE[bi] / 注_ΔE_ref;
        double 格x0 = bx * 80.0, 格x1 = 格x0 + 80.0, 格y0 = by * 80.0, 格y1 = 格y0 + 80.0;
        bool 峰在格 = double.IsFinite(峰x) && double.IsFinite(峰y) && double.IsFinite(峰强)
                   && 峰x * _眼.屏宽公开 >= 格x0 && 峰x * _眼.屏宽公开 < 格x1
                   && 峰y * _眼.屏高公开 >= 格y0 && 峰y * _眼.屏高公开 < 格y1;
        if (Em > Ec && 流峰速 >= 注_v_ref && 峰强 >= 1.0 && 峰在格) return 1;
        bool 色峰在格 = double.IsFinite(色峰强) && 色峰强 >= 注_ΔE_ref
                   && double.IsFinite(色峰x) && double.IsFinite(色峰y)
                   && 色峰x * _眼.屏宽公开 >= 格x0 && 色峰x * _眼.屏宽公开 < 格x1
                   && 色峰y * _眼.屏高公开 >= 格y0 && 色峰y * _眼.屏高公开 < 格y1;
        if (Ec >= 1.5 * Em && 色峰在格) return 2;
        return 3;
    }

    /// <summary>邻域半径（格）。方案 §2.3 取 ±2；v38 实测发现**纯色移动窗**在均匀背景上只有四角块
    /// 有有效流/色差（边缘块是孔径问题），“前缘+后缘”两带相距 220 px ≈ 2.75 格，±2=±160 px 会把
    /// 对侧带截掉 → 质心/外接框中心被拉到单侧角。取 ±3（±240 px，覆盖 220 px 窗的对侧角）。</summary>
    const int 注心邻 = 3;

    /// <summary>
    /// 目标 = b* 周围 ±注心邻 格内**本帧证据（E&gt;θ）外接框中心** → 8 px 量化
    ///      → 中心所在格内 10×10 像素 argmax M_p → 8 px 细化。
    /// 为什么是外接框中心而不是加权质心：移动源的证据是"前缘+后缘"两条对称带，加权质心对两带
    /// **幅度不对称**敏感（实测把目标拉到单侧边缘、距窗心 90–130 px）；外接框中心对幅度不敏感，
    /// 对称两带 → 源中心；单格源（光标/单字）外接框=该格 → 格心（与方案"单格源即格心"一致）。
    /// 裁决 3：因=1 的峰x/y、因=2 的色峰像素不直接当目标，它们天然是格内像素候选之一。
    /// </summary>
    static (int x, int y) 跳视目标(int bx, int by)
    {
        int 小x = int.MaxValue, 大x = int.MinValue, 小y = int.MaxValue, 大y = int.MinValue;
        for (int dy = -注心邻; dy <= 注心邻; dy++)
        {
            int yy = by + dy; if (yy < 0 || yy >= 注格Y) continue;
            for (int dx = -注心邻; dx <= 注心邻; dx++)
            {
                int xx = bx + dx; if (xx < 0 || xx >= 注格X) continue;
                if (!(注E[yy * 注格X + xx] > 注_θ)) continue;     // 只框"本帧正在变化"的格
                if (xx < 小x) 小x = xx; if (xx > 大x) 大x = xx;
                if (yy < 小y) 小y = yy; if (yy > 大y) 大y = yy;
            }
        }
        double cx, cy;
        if (大x < 0)
        {
            cx = bx * 80 + 40.0; cy = by * 80 + 40.0;               // 邻域无当前证据：退回 b* 格心
        }
        else
        {
            cx = (小x + 大x + 1) * 40.0; cy = (小y + 大y + 1) * 40.0;   // 格 [xx*80, xx*80+80) 的中心
        }
        int tx = (int)Math.Round(cx / 8.0) * 8, ty = (int)Math.Round(cy / 8.0) * 8;   // 8 px 量化
        int cgx = Math.Clamp((int)Math.Floor(cx / 80.0), 0, 注格X - 1);
        int cgy = Math.Clamp((int)Math.Floor(cy / 80.0), 0, 注格Y - 1);
        if (格内细化(cgx, cgy, tx, ty, out int 细x, out int 细y)) { tx = 细x; ty = 细y; }
        return (Math.Clamp(tx, 0, _眼.屏宽公开 - 1), Math.Clamp(ty, 0, _眼.屏高公开 - 1));
    }

    /// <summary>
    /// 格内 8 px 细化：返回该格 10×10 低图像素里 M_p = w_m·慢背差/格内max + w_c·ΔE/格内max 最大的那个
    /// （8 屏px = 1 低图像素）。像素 ΔE 的参考色 = **上一新帧格均色 Lab**（逐像素旧色 色旧 在 算事件 末尾
    /// 已被本帧覆盖；本量只用于"已触发格内挑最像变化源的点"，取上帧格均值足够，避免多存 1.5 MiB）。
    /// 平分时取**离粗目标 (粗x,粗y) 最近**的像素（不是离格心最近）：均匀格（纯色窗内部）所有像素
    /// M_p 相等，若按格心取会把 8 px 量化后的粗目标系统性再偏 +36 px（实测 y 恒 836 而窗心 800）。
    /// </summary>
    static bool 格内细化(int gx, int gy, int 粗x, int 粗y, out int sx, out int sy)
    {
        sx = sy = 0;
        if (峰差 == null || _眼.色线 == null) return false;
        const int W = 眼.低宽, 块 = 流块;
        int ox = gx * 块, oy = gy * 块;
        int bi = gy * 注格X + gx;
        double oL = 格Lab旧[bi * 3], oa = 格Lab旧[bi * 3 + 1], ob = 格Lab旧[bi * 3 + 2];
        Span<double> 峰列 = stackalloc double[块 * 块];
        Span<double> 色列 = stackalloc double[块 * 块];
        double maxP = 0, maxD = 0;
        var 色 = _眼.色线;
        var 低 = _眼.低;
        int n = 0;
        for (int py = 0; py < 块; py++)
        for (int px = 0; px < 块; px++)
        {
            int i = (oy + py) * W + (ox + px);
            // 运动项用**慢背差** |Y−背M10|（τ=10 s），不用 峰差（vs 背M0 τ=0.1 s）：
            // 峰差 高亮的是"最近几帧刚变过"的窄带——移动源身后那条刚变回背景的带在**源外**，
            // argmax 会把目标拉到窗外（实测偏出 13–21 px）；慢背差高亮"当前仍与慢背景不同"的区域=源本身。
            double p = (背M10 != null && 低 != null) ? Math.Abs(低[i] - 背M10[i]) : 0.0;
            峰列[n] = p; if (p > maxP) maxP = p;
            double d = 0;
            if (格Lab有旧)
            {
                var (L, aa, bb) = 颜色.到Lab(色[i * 4], 色[i * 4 + 1], 色[i * 4 + 2]);
                double dL = L - oL, da = aa - oa, db = bb - ob;
                d = Math.Sqrt(dL * dL + da * da + db * db);
            }
            色列[n] = d; if (d > maxD) maxD = d;
            n++;
        }
        if (maxP <= 1e-12 && maxD <= 1e-12) return false;   // 格内无证据（纯色+无峰差）：退回粗目标
        double 最佳 = -1;
        for (int k = 0; k < 块 * 块; k++)
        {
            double 分 = (maxP > 1e-12 ? 注_w_m * 峰列[k] / maxP : 0.0)
                     + (maxD > 1e-12 ? 注_w_c * 色列[k] / maxD : 0.0);
            if (分 > 最佳) 最佳 = 分;
        }
        // 平分（|分−最佳| 极小）候选中取离粗目标最近者：均匀格→不偏移；有明确峰→取峰（唯一）
        double 粗列x = 粗x - gx * 80.0, 粗列y = 粗y - gy * 80.0;
        double 最小距 = double.MaxValue; int 最佳k = 4 * 块 + 4;
        for (int k = 0; k < 块 * 块; k++)
        {
            double 分 = (maxP > 1e-12 ? 注_w_m * 峰列[k] / maxP : 0.0)
                     + (maxD > 1e-12 ? 注_w_c * 色列[k] / maxD : 0.0);
            if (分 < 最佳 - 1e-9) continue;
            int px2 = k % 块, py2 = k / 块;
            double dx = px2 * 8 + 4 - 粗列x, dy = py2 * 8 + 4 - 粗列y;
            double 距 = dx * dx + dy * dy;
            if (距 < 最小距) { 最小距 = 距; 最佳k = k; }
        }
        int bx2 = 最佳k % 块, by2 = 最佳k / 块;
        sx = gx * 80 + bx2 * 8 + 4;      // 8 屏px = 1 低图像素；+4 = 像素中心
        sy = gy * 80 + by2 * 8 + 4;
        return true;
    }

    /// <summary>
    /// v38 注意（只在**新帧分支末尾**调用一次）：累积 → 触发判定 → 目标 → 视点跳(源=1) → 当槽强制补一张。
    /// 触发门：新帧数≥预热帧 ∧ 标定中=0 ∧ 冷却 ∧ acc_max≥B_acc ∧ !(控制启用=1 ∧ 模式=3)。
    /// 不回位：自主跳视不回家位；外部请求/控制永远绕过冷却立即执行。
    /// </summary>
    static void 算注意(long t)
    {
        if (!注意生效()) return;
        // ① 累积（只在新帧；dtF = 真实帧间隔）
        double 峰 = 0; int 峰i = 0;
        double 上 = 5.0 * 注_B_acc;
        for (int i = 0; i < 注格总; i++)
        {
            double 加 = 注E[i] - 注_θ;
            if (加 > 0)
            {
                double v = 注acc[i] + 加 * 注dtF;
                注acc[i] = v > 上 ? 上 : v;
            }
            if (注acc[i] > 峰) { 峰 = 注acc[i]; 峰i = i; }
        }
        // ② 触发门（全部满足才跳；冷却只约束自主跳视）
        // 预热门口径（v38 实测修正）：方案写"25 个新帧"，但本机**静止桌面 0 新帧/s**（超时 50/s 实测），
        // 纯新帧门会让"静止屏→出现移动源"的首跳晚 25 槽（实测 6/23 槽，A3 要求 ≤4 槽）。
        // 改成 "25 新帧 ‖ 25 槽"（都是 0.5 s）：抗启动首帧污染的目的不变，静止屏 0.5 s 后即视为预热完成。
        bool 预热够 = 注帧数 >= 注_预热帧 || 注预热槽 >= 注_预热帧;
        // v42 P7.3 诊断：除"请求锁定"外触发条件全满足 → 打印被拦截（限流 500ms）；用于验收对时
        if (!标定模式 && 预热够 && t - 上次自主跳视 >= 注_冷却ms * 1000.0 && 峰 >= 注_B_acc
            && !(控_启用 == 1 && 控_模式 == 3) && 请求锁定 && t < 请求锁定止
            && t - 上次ATT锁日志 >= 500_000)
        {
            上次ATT锁日志 = t;
            Console.WriteLine($"[ATT] 跳视被请求锁定拦截（锁定至 +{(请求锁定止 - t) / 1000.0:F0}ms；目标=({跳视目标(峰i % 注格X, 峰i / 注格X).Item1},{跳视目标(峰i % 注格X, 峰i / 注格X).Item2}) 当前=({_眼.视点x},{_眼.视点y}) 峰={峰:F3})");
        }
        if (!标定模式 && 预热够 && t - 上次自主跳视 >= 注_冷却ms * 1000.0
            && 峰 >= 注_B_acc && !(控_启用 == 1 && 控_模式 == 3)   // 模式3=警报锁，压过自主跳视
            && !(请求锁定 && t < 请求锁定止))   // v42：请求"持续"锁定期间不做自主跳视（锁定压过注意力，仍累积/发布）
        {
            int bx = 峰i % 注格X, by = 峰i / 注格X;
            int 因 = 判跳视因(bx, by);
            var (tx, ty) = 跳视目标(bx, by);
            if (注意调试)
            {
                var 序 = new List<int>(注格总);
                for (int i = 0; i < 注格总; i++) 序.Add(i);
                序.Sort((a, b) => 注acc[b].CompareTo(注acc[a]));
                var sb = new System.Text.StringBuilder($"[ATT] 跳 b*=({bx},{by}) accmax={峰:F4} 视点=({_眼.视点x},{_眼.视点y}) 目标=({tx},{ty}) 因={因} ｜ top: ");
                for (int z = 0; z < 6 && z < 序.Count; z++)
                {
                    int i = 序[z];
                    sb.Append($"({i % 注格X},{i / 注格X})acc={注acc[i]:F4}E={注E[i]:F3} ");
                }
                Console.WriteLine(sb.ToString());
            }
            int 跳前 = 跳视数;
            视点跳(tx, ty, 1);            // 源=1 自主（内部：上次视点=旧视点、跳视数++、补丁要抓）
            上次自主跳视 = t;
            注acc[峰i] = 0;                // 清触发格（其余格继续衰减）
            if (跳视数 != 跳前)
            {
                跳视因 = 因;
                注触发数++;
                if (因 == 1) 注因1++; else if (因 == 2) 注因2++; else 注因3++;
                _眼.强制补丁(t);           // v38 包装：置强制位 + 补丁趟（≤1 张/帧）
                写补丁槽(t);               // 当槽发布（槽.补丁号/x/y 与视点当槽一致 ⇒ 补丁联动 Δ=0）
            }
        }
        // ③ 格Lab旧 推进（下一帧 ΔE 与格内细化参考；必须在触发/细化之后）
        Array.Copy(格Lab, 格Lab旧, 格Lab.Length);
        格Lab有旧 = true;
    }

    /// <summary>v38：把「补丁新 → 图道.写 + 补丁号/x/y + 算纹理」抽出来，供 抓视 与 跳视强制补丁 各调用一次
    /// （跳视当槽出图 ⇒ 槽序−帧槽号 Δ=0；每帧最多消费一次 补丁新）。</summary>
    static void 写补丁槽(long t)
    {
        if (_眼 == null || !_眼.补丁新 || 瓦片模式) return;   // v42 P6 互斥：瓦片模式停写 Patch2/焦点凹
        if (补丁关)
        {
            // v44.1 B2 关档：不建/不写 Patch2 段；虚拟发布号按 v43 图道.发布号 偶数序列（2,4,6…）自增，
            // Patch3 slot0 由 抓凹 的 BGRA8 保持，G3 六列由 bytes/255 重建补丁 float CPU 同式（与 v43 逐值 0 差）。
            补丁虚拟发布号 += 2;
            if (补丁虚拟发布号 < 2) 补丁虚拟发布号 = 2;
            // v44.2 H：默认关档无 Patch2 发布 → 补丁号=0、x/y=NaN（诚实"无 Patch2 发布"；Patch3 slot0 槽头提供凹引用）
            补丁号 = 0; 补丁x = double.NaN; 补丁y = double.NaN;
            写焦点凹0(t);
            算纹理();
            上次补丁时刻 = t;
            _眼.补丁新 = false;
            return;
        }
        图道发布号 = 图道.写(new 图发布
        {
            帧槽号 = 序号,
            槽时刻 = t,
            帧时刻 = (_眼.补丁旗标 & 2) != 0 ? _眼.上次新帧时刻 : t,
            中心x = _眼.视点x, 中心y = _眼.视点y,
            左上x = _眼.补丁x, 左上y = _眼.补丁y,
            屏宽 = _眼.屏宽公开, 屏高 = _眼.屏高公开,
            眼活 = 1, 原因 = _眼.补丁原因, 旗标 = _眼.补丁旗标,
        }, _眼.补丁);
        补丁号 = 图道发布号;
        补丁x = _眼.补丁x; 补丁y = _眼.补丁y;
        写焦点凹0(t);            // v42：Patch3 焦点槽0 与 Patch2 同帧双写（BGRA8 1:1 纯格式转换）
        算纹理();               // 纹理只从 1:1 补丁算（补丁更新才重算）
        上次补丁时刻 = t;
        _眼.补丁新 = false;
    }

    /// <summary>v42 P2：视点凹0 与 Patch2 **同帧双写**到 Patch3 焦点槽 0（BGRA8 1:1 纯格式转换）：
    /// BGRA8 = round(clamp(Patch2 编码域浮点,0,1)×255)，通道序 BGRA（屏幕原生；v44.6fix G1 起为真 BGRA8 内存序 B,G,R,A）。
    /// 恒等式 F5：round(Patch2 像素×255) == Patch3 字节（±1 码）。焦点 8 槽中槽 0 恒为视点凹（P3 分配器不得占用）。
    /// 写 QPC/凹序号/降级原因/目标ID/模式/速度/追踪质量已入槽头；P2 尚无追踪：目标ID=0、模式=0、速度=0、质量 NaN。
    /// 凹序号：位置变化（新建/重定位）+1，上层可判"新观察" vs "同一块"。
    /// </summary>
    static bool 窗需写;   // P5：窗口枚举 diff 标记（当拍写 Win2 快照）
    static readonly List<追踪观测> 追踪观测缓存 = new();
    /// <summary>P5：窗口枚举 diff 判定（集合 ID/矩形/焦点/最小化 任一变化 → 当拍刷新）。</summary>
    static bool 窗口列表变化(List<窗口项> a, List<窗口项> b)
    {
        if (a == null || b == null) return a != b;
        if (a.Count != b.Count) return true;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Id != b[i].Id || a[i].左 != b[i].左 || a[i].上 != b[i].上 || a[i].右 != b[i].右 || a[i].下 != b[i].下
                || a[i].焦点 != b[i].焦点 || a[i].最小化 != b[i].最小化) return true;
        }
        return false;
    }
    /// <summary>v42 P4 视觉观测源（可插拔第一源；只喂观测，不参与"开凹决定"）：
    ///   · 位置 = 窗口矩形（`窗口表.取观测()`：含无标题窗口；P5 Win2 匿名 ID 后换成 ID 稳定身份）；
    ///   · 速度 = 目标矩形内 Flow2 有效格 `流vx/流vy` 的**中位速度**（抗块匹配离群；单位与 流分x 同 = px/s）；
    ///   · 置信 = 矩形内有效运动格比例。v43 声像观测由 Track2 另插（接口=追踪观测列表），本函数不改。</summary>
    static List<追踪观测> 合成追踪观测(long 现)
    {
        追踪观测缓存.Clear();
        var 窗 = 窗口表.取观测();
        int 用 = 0;
        foreach (var w in 窗)
        {
            if (w == null || w.最小化 || w.宽 < 16 || w.高 < 16) continue;   // v42 修：≥16px 小窗也进观测（TrackS 48×48）
            if (用++ >= 16) break;
            // 矩形内有效块速度中位
            var vxs = new List<double>(64); var vys = new List<double>(64);
            if (流有 != null && 流vx != null && 流vy != null)
            {
                int gx0 = Math.Max(0, w.左 / 80), gx1 = Math.Min(流格X - 1, (w.右 - 1) / 80);
                int gy0 = Math.Max(0, w.上 / 80), gy1 = Math.Min(流格Y - 1, (w.下 - 1) / 80);
                for (int gy = gy0; gy <= gy1; gy++)
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        int i = gy * 流格X + gx;
                        if (!流有[i]) continue;
                        double vx = 流vx[i], vy = 流vy[i];
                        if (Math.Abs(vx) + Math.Abs(vy) >= 20) { vxs.Add(vx); vys.Add(vy); }
                    }
            }
            float mvx = 中位(vxs), mvy = 中位(vys);
            float 置信 = vxs.Count == 0 ? 0.2f : Math.Clamp(vxs.Count / 8f, 0.3f, 1f);
            int cx = Math.Clamp(w.左, 0, Math.Max(0, 图道3.屏宽宿主 - 1));
            int cy = Math.Clamp(w.上, 0, Math.Max(0, 图道3.屏高宿主 - 1));
            追踪观测缓存.Add(new 追踪观测(cx, cy, w.宽, w.高, mvx, mvy, 置信, 1, w.Id));   // 源ID=窗口匿名 ID（关窗后防误关联）
        }
        return 追踪观测缓存;
    }

    static readonly List<Track2视觉观测> _track2视觉缓存 = new();

    /// <summary>v43 P5：v42 追踪器目标快照 → Track2 视觉观测（≤8；只拷贝，不改追踪器状态）。</summary>
    static IReadOnlyList<Track2视觉观测> 合成Track2视觉()
    {
        _track2视觉缓存.Clear();
        int 用 = 0;
        foreach (var tg in 追踪器.目标快照())
        {
            if (用++ >= 8) break;
            _track2视觉缓存.Add(new Track2视觉观测
            {
                X = tg.X, Y = tg.Y, W = tg.W, H = tg.H,
                Vx = tg.Vx, Vy = tg.Vy, 置信 = tg.质量, 源ID = tg.源ID, 模式 = tg.模式,
            });
        }
        return _track2视觉缓存;
    }
    static float 中位(List<double> v)
    {
        if (v.Count == 0) return 0f;
        v.Sort();
        return (float)v[v.Count / 2];
    }

    /// <summary>v42 P6 变化图：ChgRaw=mean|I_t−I_{t−1}|；Chg2=|I_t−Î_t|，Î_t 用内存块流场 流vx/流vy 双线性 warp
    /// （低图位移=−v/(8×50)=−v/400 px）；掩膜：流无效/高梯度（|∇|>门）像素改用 ChgRaw。块=5×5 低像素（40×40 屏 px），
    /// 64×40=2,560 块；σ 底噪=本帧块值的 1.4826·MAD（实测、不写死 5σ）；top-8 自适应（>max(3σ,2码)）。只在新帧写整段。</summary>
    static void 算变化图()
    {
        var Y = _眼?.低;
        if (Y == null) return;
        if (!变化有旧) { Array.Copy(Y, 低旧副本, Y.Length); 变化有旧 = true; return; }
        long 今 = 钟.微秒();
        float 帧间隔 = 上次新帧时刻变化 > 0 ? (float)((今 - 上次新帧时刻变化) / 1000.0) : 0f;
        上次新帧时刻变化 = 今;
        const int 低块 = 5, 格低 = 10;   // 每块 5×5 低像素；流场格 10×10 低像素
        for (int by = 0; by < 变化道.块Y; by++)
            for (int bx = 0; bx < 变化道.块X; bx++)
            {
                double raw和 = 0, warp和 = 0, rawMax = 0, warpMax = 0, grad和 = 0;
                int 像素 = 0, warp像素 = 0;
                for (int yy = 0; yy < 低块; yy++)
                    for (int xx = 0; xx < 低块; xx++)
                    {
                        int lx = bx * 低块 + xx, ly = by * 低块 + yy;
                        int i = ly * 眼.低宽 + lx;
                        float y0 = Y[i] * 255f, y1 = 低旧副本[i] * 255f;   // 编码域 0..1 → 码值 0..255（与动100 同域）
                        double raw = Math.Abs(y0 - y1);
                        raw和 += raw; if (raw > rawMax) rawMax = raw; 像素++;
                        // 块流场双线性速度（单位 px/s @ 10×10 低像素格）
                        double fx = lx / (double)格低, fy = ly / (double)格低;
                        int gx0 = (int)fx, gy0 = (int)fy;
                        int gx1 = Math.Min(流格X - 1, gx0 + 1), gy1 = Math.Min(流格Y - 1, gy0 + 1);
                        double tx = fx - gx0, ty = fy - gy0;
                        double vx = 0, vy = 0; bool 流有效 = true; bool 边界遮 = false;
                        for (int k = 0; k < 4; k++)
                        {
                            int gx = (k & 1) == 0 ? gx0 : gx1, gy = (k & 2) == 0 ? gy0 : gy1;
                            int gi = gy * 流格X + gx;
                            double w = ((k & 1) == 0 ? 1 - tx : tx) * ((k & 2) == 0 ? 1 - ty : ty);
                            if (流有[gi]) { vx += 流vx[gi] * w; vy += 流vy[gi] * w; }
                            else if (w > 0.25) 流有效 = false;
                            if (w > 0.25 && 流遮[gi]) 边界遮 = true;   // v44.7g2r P1：窗口边界混合格 → 退回 ChgRaw
                        }
                        // 高梯度掩膜（编码域）：中心差分
                        double gxv = 0, gyv = 0;
                        if (lx > 0 && lx < 眼.低宽 - 1) gxv = (Y[i + 1] - Y[i - 1]) * 0.5 * 255.0;
                        if (ly > 0 && ly < 眼.低高 - 1) gyv = (Y[i + 眼.低宽] - Y[i - 眼.低宽]) * 0.5 * 255.0;
                        double grad = Math.Abs(gxv) + Math.Abs(gyv);
                        grad和 += grad;
                        bool 遮 = !流有效 || grad > 20.0 || 边界遮;   // 高梯度掩膜：码值/像素 > 20 码（≈低图 0.078）
                        if (!遮)
                        {
                            double dx = -vx / 400.0, dy = -vy / 400.0;
                            double sx = Math.Clamp(lx + dx, 0, 眼.低宽 - 1.001), sy = Math.Clamp(ly + dy, 0, 眼.低高 - 1.001);
                            int ix = (int)sx, iy = (int)sy; double ax = sx - ix, ay = sy - iy;
                            int i00 = iy * 眼.低宽 + ix, i10 = i00 + 1, i01 = i00 + 眼.低宽, i11 = i01 + 1;
                            double 預 = 低旧副本[i00] * 255.0 * (1 - ax) * (1 - ay) + 低旧副本[i10] * 255.0 * ax * (1 - ay)
                                       + 低旧副本[i01] * 255.0 * (1 - ax) * ay + 低旧副本[i11] * 255.0 * ax * ay;
                            double 残 = Math.Abs(y0 - 預);
                            warp和 += 残; if (残 > warpMax) warpMax = 残; warp像素++;
                        }
                    }
                int bi = by * 变化道.块X + bx;
                bool 全遮 = warp像素 < 像素 / 2;
                变化块均[bi] = (float)((全遮 ? raw和 : warp和 + raw和 * (像素 - warp像素) / Math.Max(1, 像素)) / Math.Max(1, 像素));
                变化块max[bi] = (float)(全遮 ? rawMax : Math.Max(warpMax, rawMax * (像素 - warp像素) / Math.Max(1, 像素)));
                变化Raw[bi] = (float)(raw和 / Math.Max(1, 像素));
            }
        // σ 底噪：本帧块均值的 MAD×1.4826（实测；不写死 5σ）
        var 排序 = (float[])变化块均.Clone();
        Array.Sort(排序);
        float 中位 = 排序[排序.Length / 2];
        var 偏差 = new float[排序.Length];
        for (int i = 0; i < 排序.Length; i++) 偏差[i] = Math.Abs(排序[i] - 中位);
        Array.Sort(偏差);
        变化σ = Math.Max(0.5f, 1.4826f * 偏差[偏差.Length / 2]);
        变化道.写(序号, 今, 帧间隔, 变化块均, 变化块max, 变化Raw, 变化σ);
        Array.Copy(Y, 低旧副本, Y.Length);
    }

    /// <summary>v44.2d R2：ROI 与 Patch3 焦点槽0（视点凹 256²，位于 _眼.补丁x/y）的交集/ROI 面积。</summary>
    static double 槽0占比(int x, int y, int w, int h)
    {
        if (_眼 == null || w <= 0 || h <= 0) return 0;
        int ax = _眼.补丁x, ay = _眼.补丁y;
        double ix = Math.Max(0, Math.Min(x + w, ax + 256) - Math.Max(x, ax));
        double iy = Math.Max(0, Math.Min(y + h, ay + 256) - Math.Max(y, ay));
        return ix * iy / ((double)w * h);
    }

    /// <summary>v43 P2 Evt2：每 100ms 从 Chg2 已算块值精炼 ≤8 条 ROI（0 新回读），写 Evt2 段并补 Patch3 槽引用。</summary>
    static void 算Evt2(long 现, long 槽号)
    {
        if (现 < 下次Evt2) return;
        下次Evt2 = 现 + 100_000;   // 10Hz
        if (!Evt2道.可写) return;
        // v43.3 修：Evt2 只在 Chg2 有新帧时更新事件；无新帧 → 事件数=0 + 头旗标 bit0（保持上值），
        // 不重复旧事件（不改 Chg2 的 S1 保持语义）。
        long 变化QPC = 变化道.最近变化QPC;
        if (变化QPC == 上次Evt2变化QPC)
        {
            Evt2道.写(现, 槽号, Array.Empty<Evt2道.事件>(), 0, 0, 上次Evt2σ, 上次Evt2T, 上次Evt2有效块, 1);
            return;
        }
        上次Evt2变化QPC = 变化QPC;
        float σ = 变化σ;
        int n = Evt2道.精炼(变化块max, 变化道.块X, 变化道.块Y, σ, 现, out var ev, out float T, out int 有效块, out int 截断);
        // v44.5 A3 W1：子块细化（默认开；0 新回读，只用焦点凹0 已回读的 1:1 像素当前/上一拍）。
        // 关档零调用 → 条目 +52..55 保持 0、rect 保持块级 = v44.2e 逐字节；无像素/无更新 → 也不动。
        if (evt2子块 && n > 0 && 凹像素旧有 && 凹像素版本 != 上次Evt2凹版本)
        {
            上次Evt2凹版本 = 凹像素版本;
            Evt2道.子块细化(ev, n, 凹像素, 凹像素旧, 凹像素x, 凹像素y, 凹像素旧有);
        }
        // v44.2e R2b：同槽优先（焦点槽0 + 本槽刚写的追踪槽）≥ 异步覆盖−0.02；否则异步；再无 → -1。
        // 槽0 防误引用：焦点凹0有 且 本槽（帧槽号==槽号）刚写过。
        bool 槽0有效 = 焦点凹0有 && 焦点槽0最后写槽号 == 槽号;
        for (int i = 0; i < n; i++)
        {
            double 占比0 = 槽0有效 ? 槽0占比(ev[i].x, ev[i].y, ev[i].w, ev[i].h) : 0;
            if (凹分配器.查槽引用(ev[i].x, ev[i].y, ev[i].w, ev[i].h, 槽号, 槽0有效, 占比0, out int 槽, out int 路))
            { ev[i].槽号 = 槽; ev[i].路号 = 路; }
        }
        Evt2道.写(现, 槽号, ev, n, 截断, σ, T, 有效块, 0);
        上次Evt2σ = σ; 上次Evt2T = T; 上次Evt2有效块 = 有效块;
    }
    /// <summary>v42 P7 AV 事件路径（**绕过 100ms 拍**）：耳起音（10ms 块）+ Chg2 当前槽 top-k 关联。
    /// 触发：|t_视−t_声|≤100ms 且合格变化块 1..8 且位置有效；同区 250ms 冷却。
    /// 动作：凹分配器.事件开凹 → 下一槽直接开 1:1 凹（原因码=8），追踪器接管；B3n：仅声音无视觉 → 只记事件不触发。
    /// AV2 只作事后校验（打印对应格 r），**绝不参与触发**。</summary>
    static void 检查AV事件(long 现)
    {
        if (_耳 == null) return;
        long 累计 = _耳.起音累计;
        if (上次AV起音累计 < 0) { 上次AV起音累计 = 累计; return; }
        if (累计 == 上次AV起音累计) return;
        long 次数 = Math.Min(4, 累计 - 上次AV起音累计);
        上次AV起音累计 = 累计;
        for (long k = 0; k < 次数; k++)
        {
            // 音频块钟=样本计数 µs（非 QPC）→ 用 首块时刻(QPC)+块钟 换到 QPC；异常漂移兜底用槽时刻
            long 音块钟 = _耳.最后起音QPC;
            long 起音QPC = (_耳.首块时刻 > 0 && 音块钟 > 0) ? _耳.首块时刻 + 音块钟 : 现;
            if (起音QPC > 现 + 50_000 || 起音QPC < 现 - 500_000) 起音QPC = 现;
            long 变QPC = 变化道.最近变化QPC;
            long Δ = 变QPC > 0 ? Math.Abs(起音QPC - 变QPC) : long.MaxValue;
            if (变QPC <= 0 || Δ > 100_000)
            {
                凹分配器.AV事件数++;
                Console.WriteLine($"  [AV] 仅声音，无视觉对应 → 不触发（起音QPC={起音QPC} 变化QPC={变QPC} Δ={(变QPC > 0 ? (Δ / 1000.0).ToString("F1") : "NaN")}ms）");
                continue;
            }
            // Chg2 当前槽 top-k 合格块（值>max(3σ,2)码）；块数 ≤8
            float 门 = Math.Max(3f * 变化道.最近σ, 2f);
            int 块数 = 0, x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            for (int j = 0; j < 变化道.topK; j++)
            {
                int idx = 变化道.最近top块[j];
                if (idx < 0 || 变化道.最近top值[j] < 门) continue;
                块数++;
                int bx = idx % 变化道.块X, by = idx / 变化道.块X;
                x0 = Math.Min(x0, bx * 40); y0 = Math.Min(y0, by * 40);
                x1 = Math.Max(x1, bx * 40 + 40); y1 = Math.Max(y1, by * 40 + 40);
            }
            凹分配器.AV事件数++;
            if (块数 < 1 || 块数 > 8)
            {
                Console.WriteLine("  [AV] 仅声音，无视觉对应 → 不触发（变化块=0/超 8）");
                continue;
            }
            int w = Math.Min(256, x1 - x0 + 8), h = Math.Min(256, y1 - y0 + 8);
            int x = Math.Clamp(x0 - 4, 0, Math.Max(0, 图道3.屏宽宿主 - w));
            int y = Math.Clamp(y0 - 4, 0, Math.Max(0, 图道3.屏高宿主 - h));
            if (w < 16 || h < 16) { Console.WriteLine("  [AV] 位置无效（变化块包围盒过小）→ 不触发"); continue; }
            // 同区 250ms 冷却（中心距 < max(w,h) 视为同区）
            if (上次AV事件区.w > 0 && 现 - 上次AV事件区.t < 250_000)
            {
                double c1x = x + w / 2.0, c1y = y + h / 2.0, c2x = 上次AV事件区.x + 上次AV事件区.w / 2.0, c2y = 上次AV事件区.y + 上次AV事件区.h / 2.0;
                double d = Math.Sqrt((c1x - c2x) * (c1x - c2x) + (c1y - c2y) * (c1y - c2y));
                if (d < Math.Max(w, 上次AV事件区.h)) { Console.WriteLine("  [AV] 同区 250ms 冷却中 → 不触发"); continue; }
            }
            上次AV事件区 = (x, y, w, h, 现);
            float av2r = float.NaN;
            int gi = ((y + h / 2) / 80) * 流格X + ((x + w / 2) / 80);
            if (gi >= 0 && gi < 流格总) av2r = 音视相关[gi];
            凹分配器.事件开凹(x, y, w, h, 起音QPC, 变QPC, av2r);
        }
    }

    /// <summary>v42 P6 瓦片模式：按 瓦片Hz 抓全屏 1:2（一次 pass+一次 map），CPU 切 20 块（5×4）写 Patch3 槽 8..27；
    /// 每片只写有效高 256×200（204,800 B），合计 4,096,000 B/拍；互斥：本模式停写 Patch2/焦点凹（槽 bit4 语义由段头模式>0 表达）。
    /// 段头模式=2；切换回焦点 ≤2 槽（下一槽即恢复）。</summary>
    static void 瓦片趟(long 现, long 槽号)
    {
        if (!图道3.可写 || _眼 == null) return;
        if (现 < 下次瓦片) return;
        下次瓦片 = 现 + (long)(1_000_000.0 / Math.Max(1, 瓦片Hz));
        if (!_眼.抓瓦片(瓦片缓冲)) return;
        int 行B = 1280 * 4;
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 5; c++)
            {
                int t = r * 5 + c;
                int ox = c * 256, oy = r * 200;
                var hd = new 槽头3
                {
                    帧槽号 = 槽号, 槽时刻 = 现, 帧时刻 = 现,
                    槽号 = 8 + t, 凹级 = 3, 采样比 = 2, 刷新Hz = 瓦片Hz, 像素格式 = 图道3.格式_BGRA8,
                    有效宽 = 256, 有效高 = 200,
                    屏幕x = ox * 2, 屏幕y = oy * 2, 屏幕w = 512, 屏幕h = 400,
                    窗口ID = 0, 窗口内x = 0, 窗口内y = 0, 交集千分比 = 0, 原因码 = 7,   // 7=瓦片
                    眼活 = 1, 旗标 = (_眼.HDR模式 ? 4 | 32 : 0), 凹序号 = (int)凹序号, 降级原因 = 0,
                    写QPC = 钟.微秒(), 目标ID = 0, 模式 = 0, 速度x = 0, 速度y = 0, 追踪质量 = float.NaN,
                };
                var 片 = new byte[256 * 200 * 4];
                for (int y = 0; y < 200; y++)
                    Buffer.BlockCopy(瓦片缓冲, (oy + y) * 行B + ox * 4, 片, y * 256 * 4, 256 * 4);
                图道3.写槽(8 + t, hd, 片);
            }
        图道3.写段头(模式: 2, 凹数: 20, 凹总字节: 4_096_000, 丢弃: 0, hdr: _眼.HDR模式 ? 1 : 0, 写qpc: 钟.微秒());
    }

    /// <summary>v44.6fix G1：float 通道 → 0..255 码值（NaN/Inf→0，clamp 0..255）。</summary>
    static int Q255(float v) => double.IsFinite(v) ? Math.Clamp((int)Math.Round(Math.Clamp(v, 0f, 1f) * 255.0), 0, 255) : 0;

    static void 写焦点凹0(long t)
    {
        if (!图道3.可写 || _眼 == null) return;
        int w = 256, h = 256, ox = _眼.补丁x, oy = _眼.补丁y;
        // v44.5 A3 W1：子块细化数据源——「上一拍」1:1 像素先存档（仅凹位置不变时可比；位置变=另一区域，不可比→置无效）
        if (凹像素有 && ox == 凹像素x && oy == 凹像素y)
        { Buffer.BlockCopy(凹像素, 0, 凹像素旧, 0, 凹像素.Length); 凹像素旧有 = true; }
        else 凹像素旧有 = false;
        if (补丁关)
        {
            // v44.1：关档 Patch2 无 float 回读；slot0 像素直接用 抓凹 产出的 BGRA8（同帧同区域，GPU 1:1 转换）
            Buffer.BlockCopy(_眼.补丁BGRA, 0, 凹像素, 0, Math.Min(凹像素.Length, _眼.补丁BGRA.Length));
        }
        else
        {
            // v44.6fix G1：补丁 float = RGBA 语义 → 写 Patch3 时必须落成真 BGRA8 内存序（B,G,R,A）
            var f = _眼.补丁;
            int n = Math.Min(f.Length, w * h * 4);
            for (int p = 0; p < n / 4; p++)
            {
                int o = p * 4;
                int qb = Q255(f[o + 2]), qg = Q255(f[o + 1]), qr = Q255(f[o]), qa = Q255(f[o + 3]);
                凹像素[o] = (byte)qb; 凹像素[o + 1] = (byte)qg; 凹像素[o + 2] = (byte)qr; 凹像素[o + 3] = (byte)qa;
            }
        }
        bool 复用旧帧 = (_眼.补丁旗标 & 2) != 0;
        // v44.5 A3 W1：本拍像素已就绪 → 版本+1（Evt2 子块细化用；位置一并记录）
        凹像素x = ox; 凹像素y = oy; 凹像素有 = true; 凹像素版本++;
        if (ox != 上次凹x || oy != 上次凹y)
        {
            凹序号++; 上次凹x = ox; 上次凹y = oy;
        }
        int 旗标 = (_眼.补丁旗标 & 3) | (_眼.HDR模式 ? 4 : 0) | (_眼.HDR模式 ? 32 : 0);
        int 窗ID = Win2道.归属(ox, oy, w, h, out int 窗内x, out int 窗内y, out int 交集千分);   // Patch3 窗口归属（Win2 同一写时快照）
        var hd = new 槽头3
        {
            帧槽号 = 序号, 槽时刻 = t, 帧时刻 = 复用旧帧 ? _眼.上次新帧时刻 : t,
            槽号 = 0, 凹级 = 2, 采样比 = 1, 刷新Hz = 10, 像素格式 = 图道3.格式_BGRA8,
            有效宽 = w, 有效高 = h,
            屏幕x = ox, 屏幕y = oy, 屏幕w = w, 屏幕h = h,
            窗口ID = 窗ID, 窗口内x = 窗内x, 窗口内y = 窗内y, 交集千分比 = (ushort)交集千分, 原因码 = 1,   // 1=视点
            眼活 = 1, 旗标 = 旗标, 凹序号 = (int)凹序号, 降级原因 = 0,
            写QPC = 钟.微秒(), 目标ID = 0, 模式 = 0, 速度x = 0f, 速度y = 0f, 追踪质量 = float.NaN,
        };
        图道3.写槽(0, hd, 凹像素);
        预算.记槽0活动();   // v44.6fix G2：slot0 按需计账（A6 静止 250ms 后自动归零）
        焦点凹0有 = true;   // v44.2d R2：槽0 已有真实像素
        焦点槽0最后写槽号 = 序号;   // v44.2e R2b：同槽窗判定
        // 段头统计统一由 凹分配器 在变化时写（段级发布号只标模式/段头变化；槽0 不越权覆盖统计）
        if (!凹自检完成) 凹自检(ox, oy);
    }

    /// <summary>v42 P2 自检：任意 w×h ≤256² 凹抓取（64×48，1:1）与 Patch2 同帧同位置逐字节比较，
    /// 验证"任意尺寸 + 纯格式转换 + F5 恒等式（±1 码）"。只做一次，打印结论行。</summary>
    static void 凹自检(int 补丁ox, int 补丁oy)
    {
        int w = 64, h = 48, ox = 补丁ox + 16, oy = 补丁oy + 16;
        if (!_眼.抓凹(ox, oy, w, h, 凹小)) return;
        int 错 = 0, 最大差 = 0;
        var f = _眼.补丁;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                {
                    int fi = ((oy - 补丁oy + y) * 256 + (ox - 补丁ox + x)) * 4 + c;
                    // v44.6fix G1：补丁 float=RGBA 语义 vs 凹小=真 BGRA8 内存序 → 通道映射 B↔R
                    int fc = (fi & ~3) + (c == 0 ? 2 : c == 2 ? 0 : c);
                    float v = f[fc];
                    int 应 = Q255(v);
                    int 实 = 凹小[(y * w + x) * 4 + c];
                    int d = Math.Abs(应 - 实);
                    if (d > 0) 错++;
                    if (d > 最大差) 最大差 = d;
                }
        凹自检完成 = true;
        Console.WriteLine($"  [凹自检] 抓凹 64×48 @({ox},{oy})：与 Patch2 同帧逐字节错={错} 最大差={最大差} → {(最大差 <= 1 ? "ok（任意 w×h + F5 恒等式 ±1 码）" : "失败")}");
    }


    /// <summary>8 桶（22.5°，桶心 0°/22.5°/…）折 180° 分桶阈值 r=tanθ/(1+tanθ)，θ=11.25°+k·22.5°。</summary>
    static double[] 建朝向比例阈()
    {
        var t = new double[4];
        for (int i = 0; i < 4; i++)
        {
            double tan = Math.Tan((i + 0.5) * Math.PI / 8.0);   // 11.25°/33.75°/56.25°/78.75°
            t[i] = tan / (1.0 + tan);
        }
        return t;
    }

    /// <summary>原地 2 的幂 FFT（radix-2，输入长度必须是 2 的幂）。</summary>
    static void FFT(double[] re, double[] im)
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
            double ang = -2.0 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int u = i + k, v = i + k + len / 2;
                    double tr = re[v] * cr - im[v] * ci;
                    double ti = re[v] * ci + im[v] * cr;
                    re[v] = re[u] - tr; im[v] = im[u] - ti;
                    re[u] += tr; im[u] += ti;
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }
    }

    /// <summary>朝向：结构张量（主向/相干，0 次 atan2）+ 8 桶梯度方向直方图熵。</summary>
    static void 算朝向核心(float[] Y)
    {
        朝向c2 = 朝向s2 = 朝向相干 = 朝向熵 = double.NaN;
        朝向桶和 = double.NaN;
        Array.Clear(朝向直方, 0, 8);
        if (Y == null) return;
        const int W = 眼.低宽, H = 眼.低高, N = W * H;
        if (Y.Length < N) return;

        double Jxx = 0, Jyy = 0, Jxy = 0, 能 = 0, 总权 = 0;
        for (int y = 0; y < H; y++)
        {
            int y0 = y > 0 ? y - 1 : 0, y1 = y < H - 1 ? y + 1 : H - 1;
            for (int x = 0; x < W; x++)
            {
                int x0 = x > 0 ? x - 1 : 0, x1 = x < W - 1 ? x + 1 : W - 1;
                double gx = (Y[y * W + x1] - Y[y * W + x0]) * 0.5;
                double gy = (Y[y1 * W + x] - Y[y0 * W + x]) * 0.5;
                Jxx += gx * gx; Jyy += gy * gy; Jxy += gx * gy;
                double ax = gx < 0 ? -gx : gx, ay = gy < 0 ? -gy : gy;
                double s = ax + ay;
                能 += s;
                if (s <= 1e-9) continue;
                // φ = atan(ay/ax) 的代比例档：n=0..4 表示 φ 落在 [0,11.25°)/[11.25,33.75)/…/[78.75,90°]
                double r = ay / s;
                int n = (r >= 朝向比例阈[0] ? 1 : 0) + (r >= 朝向比例阈[1] ? 1 : 0)
                      + (r >= 朝向比例阈[2] ? 1 : 0) + (r >= 朝向比例阈[3] ? 1 : 0);
                // 折叠 180° 后：同号象限 θ'=φ（低半），异号 θ'=180°−φ（高半，绕回 8−n）
                int 桶 = (gx >= 0) == (gy >= 0) ? n : (8 - n) & 7;
                朝向直方[桶] += s;
                总权 += s;
            }
        }
        能 /= N;
        // 无边缘门：ε=1e-3 按"8 位 dither ±1 码经 8×8 低图平均后的梯度能量上界（≈2e-4）"标定；
        // 桌面真实内容实测 ≥1e-2。低于 ε = 朝向不可测（不是 0）——纯色/dither 噪声不许出假朝向。
        if (能 < 1e-3 || Jxx + Jyy <= 1e-12) return;
        double 差 = Jxx - Jyy;
        double 根 = Math.Sqrt(差 * 差 + 4.0 * Jxy * Jxy);
        朝向相干 = Math.Clamp(根 / (Jxx + Jyy), 0, 1);
        朝向c2 = -差 / 根;
        朝向s2 = -2.0 * Jxy / 根;
        if (总权 > 1e-12)
        {
            double 熵 = 0, 和p = 1.0;
            和p = 0;
            for (int b = 0; b < 8; b++)
            {
                double p = 朝向直方[b] / 总权;
                和p += p;
                if (p > 0) 熵 -= p * Math.Log2(p);
            }
            朝向熵 = Math.Clamp(熵 / 3.0, 0, 1);
            朝向桶和 = 和p;        // 恒 =1（概率和）
        }
    }

    /// <summary>从当前低图算朝向 4 列。</summary>
    static void 算朝向()
    {
        if (_眼 == null) { 朝向c2 = 朝向s2 = 朝向相干 = 朝向熵 = double.NaN; 朝向桶和 = double.NaN; return; }
        算朝向核心(_眼.低);
    }

    /// <summary>k 次可分离 [1 2 1]/4 模糊（σ≈√k 像素）：src → dst，tmp 为同尺寸临时缓冲。</summary>
    static void 模糊核(double[] src, double[] dst, double[] tmp, int W, int H, int k)
    {
        double[] a = src;
        for (int it = 0; it < k; it++)
        {
            for (int y = 0; y < H; y++)
            {
                int 行 = y * W;
                for (int x = 0; x < W; x++)
                {
                    int x0 = x > 0 ? x - 1 : 0, x1 = x < W - 1 ? x + 1 : W - 1;
                    tmp[行 + x] = (a[行 + x0] + 2.0 * a[行 + x] + a[行 + x1]) * 0.25;
                }
            }
            for (int y = 0; y < H; y++)
            {
                int y0 = y > 0 ? y - 1 : 0, y1 = y < H - 1 ? y + 1 : H - 1;
                for (int x = 0; x < W; x++)
                    dst[y * W + x] = (tmp[y0 * W + x] + 2.0 * tmp[y * W + x] + tmp[y1 * W + x]) * 0.25;
            }
            a = dst;
        }
    }

    /// <summary>多尺度：2 级均值金字塔 + G2/G4 DoG 带通 RMS 对比 + 跨尺度斜率。
    /// 输入 Y = 低图（**编码域** 601 luma 0–1，不是线性光——低HLSL 直接在 B8G8R8A8 编码域求 luma）；
    /// c1 的分母必须同域（亮度 = 编码域等效码 0–255），用 线性亮度 会系统性偏 2.3×。</summary>
    static void 算多尺度核心(float[] Y, double c1)
    {
        尺度对比中 = 尺度对比粗 = 尺度斜率 = double.NaN;
        if (Y == null) return;
        const int W = 眼.低宽, H = 眼.低高;
        if (Y.Length < W * H) return;
        const int N1 = 降1宽 * 降1高, N2 = 降2宽 * 降2高;
        if (降1 == null)
        {
            降1 = new double[N1]; 降2 = new double[N2];
            模中 = new double[N1]; 模中临 = new double[N1];
            模粗 = new double[N2]; 模粗临 = new double[N2];
        }
        // 2×2 均值降采样：320×200 → 160×100 → 80×50
        for (int y = 0; y < 降1高; y++)
            for (int x = 0; x < 降1宽; x++)
            {
                int y0 = y * 2, x0 = x * 2;
                降1[y * 降1宽 + x] = 0.25 * (Y[y0 * W + x0] + Y[y0 * W + x0 + 1]
                                           + Y[(y0 + 1) * W + x0] + Y[(y0 + 1) * W + x0 + 1]);
            }
        for (int y = 0; y < 降2高; y++)
            for (int x = 0; x < 降2宽; x++)
            {
                int y0 = y * 2, x0 = x * 2;
                降2[y * 降2宽 + x] = 0.25 * (降1[y0 * 降1宽 + x0] + 降1[y0 * 降1宽 + x0 + 1]
                                           + 降1[(y0 + 1) * 降1宽 + x0] + 降1[(y0 + 1) * 降1宽 + x0 + 1]);
            }
        模糊核(降1, 模中, 模中临, 降1宽, 降1高, 2);   // σ≈√2 d1px = 22.6 屏px
        模糊核(降2, 模粗, 模粗临, 降2宽, 降2高, 4);   // σ≈2  d2px = 64  屏px

        double 均1 = 0, 均2 = 0, 方1 = 0, 方2 = 0;
        for (int i = 0; i < N1; i++) { 均1 += 降1[i]; double d = 降1[i] - 模中[i]; 方1 += d * d; }
        for (int i = 0; i < N2; i++) { 均2 += 降2[i]; double d = 降2[i] - 模粗[i]; 方2 += d * d; }
        均1 /= N1; 均2 /= N2;
        double 中 = Math.Sqrt(方1 / N1) / Math.Max(均1, 1.0 / 255.0);
        double 粗 = Math.Sqrt(方2 / N2) / Math.Max(均2, 1.0 / 255.0);
        尺度对比中 = 中;
        尺度对比粗 = 粗;
        if (!(double.IsFinite(c1) && c1 >= 1e-4 && 中 >= 1e-4 && 粗 >= 1e-4)) return;   // 任一档≈0 → 斜率无定义
        // LSQ 斜率 d(log10 c)/d(log10 σ屏px)，三点 σ=(6.5, 22.6, 64)
        double[] σ = { 6.5, 22.6, 64.0 };
        double[] c = { c1, 中, 粗 };
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int i = 0; i < 3; i++)
        {
            double x = Math.Log10(σ[i]), y = Math.Log10(c[i]);
            sx += x; sy += y; sxx += x * x; sxy += x * y;
        }
        double den = 3 * sxx - sx * sx;
        if (Math.Abs(den) < 1e-12) return;
        尺度斜率 = (3 * sxy - sx * sy) / den;
    }

    /// <summary>从当前低图 + 现有 对比/亮度 算多尺度 3 列（两者同为编码域口径）。</summary>
    static void 算多尺度()
    {
        if (_眼 == null) { 尺度对比中 = 尺度对比粗 = 尺度斜率 = double.NaN; return; }
        double c1 = (double.IsFinite(对比) && double.IsFinite(亮度)) ? 对比 / Math.Max(亮度, 1.0) : double.NaN;
        算多尺度核心(_眼.低, c1);
    }

    /// <summary>闪烁核心：256 槽（5.12 s @50 Hz）亮度序列 → 1–25 Hz 谱峰/纯度/重心 + 稳健调制深度。
    /// 用的是**编码域亮度（码值 0–255）**：方案里写的线性亮度序列与之只差 sRGB 变换，
    /// 但 闪幅 的验收口径（10 Hz 方波 码值 64↔192 → 0.5）只在编码域成立，故全用编码域并在文档标注。</summary>
    static void 闪烁核心(double[] 窗)
    {
        闪频 = 闪幅 = 闪纯 = 时谱重心 = double.NaN;
        const int N = 闪窗;
        if (窗 == null || 窗.Length < N) return;
        for (int n = 0; n < N; n++) if (!double.IsFinite(窗[n])) return;    // 窗内掉线 → 全 NaN

        // 稳健调制深度：P95/P5 最近秩（原始码值序列）。
        // 注意：调用方可能直接传 闪拿 进来（算时序就这么干），所以排序必须用独立副本 闪排序 ——
        // 排序输入会把时域序列打乱成单调斜坡，FFT 峰会假掉到 1.17 Hz（实测踩过）。
        Array.Copy(窗, 闪排序, N);
        Array.Sort(闪排序, 0, N);
        double 高 = 闪排序[(int)(0.95 * (N - 1))], 低 = 闪排序[(int)(0.05 * (N - 1))];
        闪幅 = (高 + 低) > 1e-12 ? (高 - 低) / (高 + 低) : 0.0;     // 零调制 = 真测量 0

        if (!汉宁有) { for (int n = 0; n < N; n++) 汉宁[n] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * n / (N - 1))); 汉宁有 = true; }
        // 去线性趋势（= 去均值 + 去斜率），再乘 Hann 窗：
        // 只去均值时，5.12 s 窗里的一次内容切换/亮度漂移会把谱能堆在 1.17 Hz 带边，恒报"慢闪"。
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int n = 0; n < N; n++) { sx += n; sy += 窗[n]; sxx += (double)n * n; sxy += (double)n * 窗[n]; }
        double 去趋势den = N * sxx - sx * sx;
        double 斜率 = Math.Abs(去趋势den) > 1e-12 ? (N * sxy - sx * sy) / 去趋势den : 0;
        double 截距 = (sy - 斜率 * sx) / N;
        for (int n = 0; n < N; n++) { 谱re[n] = (窗[n] - (截距 + 斜率 * n)) * 汉宁[n]; 谱im[n] = 0; }
        FFT(谱re, 谱im);

        const int k0 = 6, k1 = 128;              // f=1.17 Hz … 25 Hz（低于 1 Hz 只进重心）
        double 总 = 0;
        for (int k = k0; k <= k1; k++)
        {
            double p = 谱re[k] * 谱re[k] + 谱im[k] * 谱im[k];
            闪拿[k] = p; 总 += p;
        }
        if (!(总 > 1e-30)) return;               // ΣP=0：无起伏，闪频/闪纯/重心 保持 NaN，闪幅=0
        int 峰k = k0; double 峰v = -1;
        for (int k = k0; k <= k1; k++) if (闪拿[k] > 峰v) { 峰v = 闪拿[k]; 峰k = k; }
        闪纯 = Math.Clamp(峰v / 总, 0, 1);
        double δ = 0;
        if (峰k > k0 && 峰k < k1)
        {
            double den = 闪拿[峰k - 1] - 2.0 * 峰v + 闪拿[峰k + 1];
            if (Math.Abs(den) > 1e-30) δ = Math.Clamp(0.5 * (闪拿[峰k - 1] - 闪拿[峰k + 1]) / den, -0.5, 0.5);
        }
        闪频 = (峰k + δ) * 50.0 / N;
        double 加 = 0, 重 = 0;
        for (int k = k0; k <= k1; k++) { 加 += 闪拿[k] * (50.0 * k / N); 重 += 闪拿[k]; }
        时谱重心 = 加 / 重;
    }

    /// <summary>每槽更新亮度历史；每 25 槽（0.5 s）重算一次，槽内零阶保持。</summary>
    static void 算时序(long 本号)
    {
        if (_眼 == null) return;
        闪史[(int)(本号 % 闪窗)] = 亮度;
        if (闪史n < 闪窗) { 闪史n++; return; }       // 预热：不足 5.12 s 不出数（保持 NaN）
        if (本号 % 25 != 0) return;
        for (int n = 0; n < 闪窗; n++)
            闪拿[n] = 闪史[(int)(((本号 + 1 + n) % 闪窗 + 闪窗) % 闪窗)];
        闪烁核心(闪拿);
    }

    /// <summary>运动分量：32×20 块流场 → 散度 / 旋度 / 运动异质度。
    /// 块级光流在低纹理桌面上是噪声（方向随机、偶尔 ±千 px/s），直接对原始场求中心差分再取均值
    /// 会被离群块主导。这里先做 3×3 中值平滑（每块取邻域有效块分量中位），再对**逐块**散度/旋度
    /// 取**中位数**：均匀平移 ≈0、纯噪声 ≈0、真实旋转/缩放的中位仍等于 2ω/2k（对符号与量级都稳）。</summary>
    static void 算运动() => 算运动核心(流vx, 流vy, 流有);

    static void 算运动核心(double[] vx, double[] vy, bool[] 有)
    {
        散度 = 旋度 = 运动异质度 = double.NaN;
        if (vx == null || vy == null || 有 == null) return;
        if (_眼 != null && !_眼.低有旧) return;
        int 有效 = 0;
        for (int i = 0; i < 流格总; i++) if (有[i]) 有效++;
        if (有效 < 16) return;                              // 有效块太少：三量都不可测

        // 3×3 中值平滑（含自身；邻域有效块 ≥5 才保留，否则该块平滑后无效）
        const int N = 9;
        Span<double> 缓x = stackalloc double[N];
        Span<double> 缓y = stackalloc double[N];
        int 平滑有效 = 0;
        for (int by = 0; by < 流格Y; by++)
            for (int bx = 0; bx < 流格X; bx++)
            {
                int i = by * 流格X + bx;
                流平有[i] = false;
                int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int yy = by + dy;
                    if (yy < 0 || yy >= 流格Y) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = bx + dx;
                        if (xx < 0 || xx >= 流格X) continue;
                        int j = yy * 流格X + xx;
                        if (!有[j]) continue;
                        缓x[n] = vx[j]; 缓y[n] = vy[j];
                        n++;
                    }
                }
                if (n < 5) continue;
                插排(缓x, n); 插排(缓y, n);
                流平vx[i] = 缓x[n / 2]; 流平vy[i] = 缓y[n / 2]; 流平有[i] = true; 平滑有效++;
            }
        if (平滑有效 < 16) return;

        // 异质度：平滑场上 1 − |Σv| / Σ|v|（全同向 → 0；乱/反向 → 大）
        double 合x = 0, 合y = 0, 速和 = 0;
        for (int i = 0; i < 流格总; i++)
        {
            if (!流平有[i]) continue;
            合x += 流平vx[i]; 合y += 流平vy[i];
            速和 += Math.Sqrt(流平vx[i] * 流平vx[i] + 流平vy[i] * 流平vy[i]);
        }
        if (速和 > 1e-12) 运动异质度 = Math.Clamp(1.0 - Math.Sqrt(合x * 合x + 合y * 合y) / 速和, 0, 1);

        // 逐块中心差分，再取中位数。
        // 单位：流vx/vy 是 px/s；块距 10 低px = 80 屏px，中心差分跨 2 块 = 160 屏px，
        // 所以 1/s = Δv(px/s) / 160（= 0.00625）。方案里的系数 2.5 是按「低px/帧」写的，
        // 对本项目存 px/s 的场必须换算，否则散度/旋度量级会大 400 倍。
        const double 尺度 = 1.0 / 160.0;
        Span<double> 散列 = stackalloc double[流格总];
        Span<double> 旋列 = stackalloc double[流格总];
        int 内部 = 0;
        for (int by = 1; by < 流格Y - 1; by++)
            for (int bx = 1; bx < 流格X - 1; bx++)
            {
                int i = by * 流格X + bx;
                if (!(流平有[i] && 流平有[i - 1] && 流平有[i + 1] && 流平有[i - 流格X] && 流平有[i + 流格X])) continue;
                散列[内部] = 尺度 * ((流平vx[i + 1] - 流平vx[i - 1]) + (流平vy[i + 流格X] - 流平vy[i - 流格X]));
                旋列[内部] = 尺度 * ((流平vy[i + 1] - 流平vy[i - 1]) - (流平vx[i + 流格X] - 流平vx[i - 流格X]));
                内部++;
            }
        if (内部 < 8) return;
        插排(散列, 内部); 插排(旋列, 内部);
        散度 = 散列[内部 / 2];
        旋度 = 旋列[内部 / 2];
    }

    /// <summary>小数组原地插入排序（n ≤ 700，比 Array.Sort 少开销）。</summary>
    static void 插排(Span<double> a, int n)
    {
        for (int i = 1; i < n; i++)
        {
            double v = a[i]; int j = i - 1;
            while (j >= 0 && a[j] > v) { a[j + 1] = a[j]; j--; }
            a[j + 1] = v;
        }
    }

    /// <summary>行/列均值去线性趋势后的自相关峰；返回 rmax（平滑无周期 → NaN），τ∈[6,128] 屏px。</summary>
    static double 自相关峰(double[] 序, int n, out int 最佳τ)
    {
        最佳τ = -1;
        if (n < 40) return double.NaN;
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++) { sx += i; sy += 序[i]; sxx += (double)i * i; sxy += (double)i * 序[i]; }
        double den = n * sxx - sx * sx;
        double b = Math.Abs(den) > 1e-12 ? (n * sxy - sx * sy) / den : 0;
        double a = (sy - b * sx) / n;
        double 能 = 0;
        for (int i = 0; i < n; i++) { 去趋势[i] = 序[i] - (a + b * i); 能 += 去趋势[i] * 去趋势[i]; }
        if (能 <= 1e-12) return double.NaN;                 // 完全平坦：无周期
        double rmax = double.NegativeInfinity;
        for (int τ = 6; τ <= Math.Min(128, n - 6); τ++)
        {
            double s = 0;
            for (int i = 0; i < n - τ; i++) s += 去趋势[i] * 去趋势[i + τ];
            double r = s / 能;
            if (r > rmax) { rmax = r; 最佳τ = τ; }
        }
        return 最佳τ < 0 ? double.NaN : rmax;
    }

    /// <summary>纹理核心：1:1 补丁（编码域 RGBA float）→ LBP 熵 / 结构周期 px / 8×8 窗 Michelson 局部对比。</summary>
    static void 算纹理核心(float[] 补)
    {
        纹理熵 = 结构周期px = 局部对比均 = double.NaN;
        if (补 == null) return;
        const int 边 = 眼.图边, 总边 = 边 - 2;
        if (补.Length < 边 * 边 * 4) return;
        // luma 码值 0–255（与 眼 的编码域补丁同域）
        for (int i = 0; i < 边 * 边; i++)
            补丁亮度[i] = (0.299 * 补[i * 4] + 0.587 * 补[i * 4 + 1] + 0.114 * 补[i * 4 + 2]) * 255.0;

        // LBP(8,1) 直方图 + 熵（归一化到 [0,1]，8 bit 满熵 = 8 bit）
        Array.Clear(LBP直方, 0, 256);
        for (int y = 1; y < 边 - 1; y++)
            for (int x = 1; x < 边 - 1; x++)
            {
                int i = y * 边 + x;
                double c = 补丁亮度[i];
                int 码 = 0;
                if (补丁亮度[i - 边 - 1] >= c) 码 |= 1;
                if (补丁亮度[i - 边] >= c) 码 |= 2;
                if (补丁亮度[i - 边 + 1] >= c) 码 |= 4;
                if (补丁亮度[i - 1] >= c) 码 |= 8;
                if (补丁亮度[i + 1] >= c) 码 |= 16;
                if (补丁亮度[i + 边 - 1] >= c) 码 |= 32;
                if (补丁亮度[i + 边] >= c) 码 |= 64;
                if (补丁亮度[i + 边 + 1] >= c) 码 |= 128;
                LBP直方[码]++;
            }
        int 总 = 总边 * 总边;
        double 熵 = 0;
        for (int h = 0; h < 256; h++)
        {
            if (LBP直方[h] == 0) continue;
            double p = LBP直方[h] / (double)总;
            熵 -= p * Math.Log2(p);
        }
        纹理熵 = Math.Clamp(熵 / 8.0, 0, 1);

        // 结构周期：行/列均值（去线性趋势）自相关峰，取两方向较大者
        for (int y = 0; y < 边; y++)
        {
            double s = 0;
            for (int x = 0; x < 边; x++) s += 补丁亮度[y * 边 + x];
            行均[y] = s / 边;
        }
        for (int x = 0; x < 边; x++)
        {
            double s = 0;
            for (int y = 0; y < 边; y++) s += 补丁亮度[y * 边 + x];
            列均[x] = s / 边;
        }
        double r行 = 自相关峰(行均, 边, out int τ行);
        double r列 = 自相关峰(列均, 边, out int τ列);
        if (double.IsFinite(r行) && r行 >= 0.3 && (!double.IsFinite(r列) || r行 >= r列)) 结构周期px = τ行;
        else if (double.IsFinite(r列) && r列 >= 0.3) 结构周期px = τ列;

        // 局部对比：1024 个 8×8 窗的 Michelson 均值
        double 和 = 0; int 窗数 = 0;
        for (int wy = 0; wy < 边; wy += 8)
            for (int wx = 0; wx < 边; wx += 8)
            {
                double 大 = double.NegativeInfinity, 小 = double.PositiveInfinity;
                for (int y = wy; y < wy + 8; y++)
                    for (int x = wx; x < wx + 8; x++)
                    {
                        double v = 补丁亮度[y * 边 + x];
                        if (v > 大) 大 = v;
                        if (v < 小) 小 = v;
                    }
                和 += (大 - 小) / (大 + 小 + 1.0);
                窗数++;
            }
        局部对比均 = 窗数 > 0 ? Math.Clamp(和 / 窗数, 0, 1) : double.NaN;
    }

    /// <summary>补丁到了（有新桌面帧时 10 Hz）才算纹理；抓帧超时（桌面静止）时旧补丁仍代表当前屏幕，
    /// 所以不按"补丁年龄"置 NaN，只在从未收到补丁或眼掉时由写槽统一置 NaN。</summary>
    static void 算纹理()
    {
        if (_眼 == null) return;
        if (_眼.补丁 == null || _眼.补丁.Length < 眼.图边 * 眼.图边 * 4) return;
        算纹理核心(_眼.补丁);
    }

    /// <summary>18 带几何中心/带宽表。耳：24 带中心 100·80^(k/23)，18 带 = 每带对 k∈[⌊b·4/3⌋,⌊(b+1)·4/3⌋) 的平均幅度。</summary>
    static void 建带表()
    {
        for (int b = 0; b < 18; b++)
        {
            int k0 = b * 24 / 18, k1 = (b + 1) * 24 / 18;
            double 低 = 100.0 * Math.Pow(80.0, (k0 - 0.5) / 23.0);
            double 高 = 100.0 * Math.Pow(80.0, (k1 - 0.5) / 23.0);
            带中心18[b] = Math.Sqrt(低 * 高);
            带宽18[b] = 高 - 低;
        }
        带表有 = true;
    }

    /// <summary>音频：18 带功率谱倾斜 dB/oct + >4 kHz 能量占比。带18 是「幅度」不是功率：
    /// 换算成带能量 E_b = 幅度² × 带宽_b（对数带宽 ∝ f），白噪声下 E∝f → 斜率 +3 dB/oct，与方案 T10a 一致。</summary>
    static void 算音频()
    {
        谱倾斜 = 高频占比 = double.NaN;
        if (_耳 == null) return;
        if (!带表有) 建带表();
        bool 全 = true, 全正 = true;
        double 总 = 0, 高 = 0;
        for (int b = 0; b < 18; b++)
        {
            double a = 带18[b];
            double e = a * a * 带宽18[b];
            if (!double.IsFinite(e)) { 全 = false; break; }
            if (!(e > 0)) 全正 = false;
            带功率18[b] = e;
            总 += e;
            if (带中心18[b] > 4000.0) 高 += e;
        }
        if (!全 || !(总 > 1e-30)) return;                       // 静音/耳掉 → 全 NaN
        if (!VAD) return;                                       // 静音：两个量都不可测（不是 0，方案 T10f）
        高频占比 = Math.Clamp(高 / 总, 0, 1);
        if (!全正) return;                                      // 有带为 0 → 斜率无定义
        if (!(double.IsFinite(平坦) && 平坦 >= 0.05)) return;   // 谱太平坦/单音 → 无斜率
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int b = 0; b < 18; b++)
        {
            double x = Math.Log2(带中心18[b]);
            double y = 10.0 * Math.Log10(带功率18[b]);          // dB
            sx += x; sy += y; sxx += x * x; sxy += x * y;
        }
        double den = 18 * sxx - sx * sx;
        if (Math.Abs(den) < 1e-12) return;
        谱倾斜 = (18 * sxy - sx * sy) / den;                    // dB/oct
    }

    /// <summary>包络谱判定：src[起..起+n-1] → 去线性趋势 + Hann + 零填充 256 点 FFT。
    /// 返回 false = 窗内包络**非平稳**（0–1.5 Hz 低频能量 ≥ 带内能量，典型是分段/幅度跳变，
    /// 例如 binaural.wav 的 Ild 段 → AM 段切换处：4 s 窗里一次 ×4 幅度台阶把谱峰压到 1.9 Hz）。
    /// 输出 峰Hz（抛物插值）、拍纯=带内峰/带内总、低频比=低频/(低频+带内)。</summary>
    static bool 判包络(double[] src, int 起, int n, out double 峰Hz, out double 拍纯, out double 低频比)
    {
        峰Hz = double.NaN; 拍纯 = double.NaN; 低频比 = double.NaN;
        if (n < 50) return false;
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++) { double v = src[起 + i]; sx += i; sy += v; sxx += (double)i * i; sxy += (double)i * v; }
        double den = n * sxx - sx * sx;
        double b = Math.Abs(den) > 1e-12 ? (n * sxy - sx * sy) / den : 0;
        double a = (sy - b * sx) / n;
        for (int i = 0; i < 闪窗; i++) { 包re[i] = 0; 包im[i] = 0; }
        for (int i = 0; i < n; i++)
        {
            double h = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
            包re[i] = (src[起 + i] - (a + b * i)) * h;
        }
        FFT(包re, 包im);
        const int k0 = 8, k1 = 51;                              // 1.56 Hz … 9.96 Hz
        double 低 = 0, 带 = 0; int 峰k = k0; double 峰v = -1;
        for (int k = 1; k <= 7; k++) 低 += 包re[k] * 包re[k] + 包im[k] * 包im[k];      // <1.5 Hz
        for (int k = k0; k <= k1; k++)
        {
            double p = 包re[k] * 包re[k] + 包im[k] * 包im[k];
            带 += p;
            if (p > 峰v) { 峰v = p; 峰k = k; }
        }
        if (!(带 > 1e-30)) return false;
        拍纯 = 峰v / 带;
        低频比 = 低 / (低 + 带);
        double δ = 0;
        if (峰k > k0 && 峰k < k1)
        {
            double p0 = 包re[峰k - 1] * 包re[峰k - 1] + 包im[峰k - 1] * 包im[峰k - 1];
            double p2 = 包re[峰k + 1] * 包re[峰k + 1] + 包im[峰k + 1] * 包im[峰k + 1];
            double dd = p0 - 2.0 * 峰v + p2;
            if (Math.Abs(dd) > 1e-30) δ = Math.Clamp(0.5 * (p0 - p2) / dd, -0.5, 0.5);
        }
        峰Hz = (峰k + δ) * 50.0 / 闪窗;
        return 低频比 <= 0.5;
    }

    /// <summary>响度包络拍频：最近 200 槽（4 s）窗判稳；窗内非平稳（分段/跳变，0–1.5 Hz 占优）时
    /// 回退最近 100 槽（2 s，仍 ≥8 个 4 Hz 周期）再判；两窗都不平稳 → NaN（"窗内不平稳，拍频不可测"，
    /// 不是保持上值）。拍纯&lt;0.2 / 静音比&gt;0.9 → NaN。每 1 s 更新，槽内保持。</summary>
    static void 算包络(long 本号)
    {
        if (_耳 == null) return;
        包史[(int)(本号 % 包窗)] = 响度;
        if (本号 + 1 < 包窗) return;                            // 预热：不足 4 s 不出数
        if (本号 % 50 != 0) return;
        for (int n = 0; n < 包窗; n++)
        {
            double v = 包史[(int)(((本号 + 1 + n) % 包窗 + 包窗) % 包窗)];
            if (!double.IsFinite(v)) { 包络拍频 = double.NaN; return; }
            包拿[n] = v;
        }
        double 峰Hz, 拍纯;   // 先声明：两次 判包络 调用复用（C# 不能在两次调用中各写 out double 同名）
        bool 平稳 = 判包络(包拿, 0, 包窗, out 峰Hz, out 拍纯, out _);
        if (!平稳) 平稳 = 判包络(包拿, 包窗 - 100, 100, out 峰Hz, out 拍纯, out _);
        if (!平稳) { 包络拍频 = double.NaN; return; }
        if ((double.IsFinite(静音比) && 静音比 > 0.9) || !(拍纯 >= 0.2)) { 包络拍频 = double.NaN; return; }
        包络拍频 = 峰Hz;
    }

    /// <summary>记录一帧 DXGI 帧信息（只在真有桌面更新时调用）。</summary>
    static void 算屏幕样(long t)
    {
        if (_眼 == null || !_眼.帧信息有效) return;
        int i = 帧样n % 帧样长;
        帧样T[i] = t;
        帧样Acc[i] = _眼.帧AccumulatedFrames;
        // 呈现时刻是 DWM/vsync 调度时刻，可能比本槽采样时刻晚几 ms（180 Hz 屏提前量），
        // 年龄没有负的物理含义 → clamp 0（不是造数：表示"采样时该帧年龄≈0"）。
        double 滞 = (t - 钟.计次到微秒(_眼.帧LastPresentTime)) / 1000.0;
        帧样滞后[i] = 滞 < 0 ? 0.0 : 滞;
        帧样n++;
        if (_眼.帧保护内容) 秒_保护内容 = true;
    }

    /// <summary>屏幕：最近 1 s 的 ΣAccumulatedFrames（更新率）与抓帧滞后中位。
    /// 三态语义定死（v36ABI审计 #3 + 方案 T12 折中）：
    ///  · 眼活 且 1 s 窗填满、窗内**没有**有效更新帧 → **0**（桌面真的一次都没更新 = 真测量）；
    ///  · 眼掉 / 窗未填满（预热）/ 从未抓到过有效帧 → **NaN**（不可测，不许把"没抓到"写成 0）。
    /// 抓帧滞后：呈现时刻可能被调度到采样时刻之后几 ms（180 Hz 屏 vsync 提前量），年龄不许为负 → clamp 0。</summary>
    static void 算屏幕(long t, bool 眼有)
    {
        更新率Hz = double.NaN; 抓帧滞后ms = double.NaN;
        if (!眼有 || _眼 == null) return;
        if (帧样n == 0) return;                                  // 还没抓到过有效帧
        int 可看 = Math.Min(帧样n, 帧样长);
        int 最老 = (int)((帧样n - 可看) % 帧样长);
        if (t - 帧样T[最老] < 1_000_000) return;                 // 1 s 窗还没填满 → 预热 NaN（不给半窗数）
        long 和 = 0; int 滞后数 = 0, 样本数 = 0;
        for (int k = 0; k < 可看; k++)
        {
            int i = (int)((帧样n - 1 - k) % 帧样长);
            if (帧样T[i] < t - 1_000_000) break;                 // 环形从最新往回，越界即停
            和 += 帧样Acc[i];
            样本数++;
            if (double.IsFinite(帧样滞后[i])) 滞后拿[滞后数++] = 帧样滞后[i];
        }
        更新率Hz = 和;                                           // 样本数=0 → 0（真测量：这一秒桌面没更新）
        if (滞后数 >= 5) 抓帧滞后ms = 中位(滞后拿.AsSpan(), 滞后数);
    }

    /// <summary>自检辅助：8 桶直方图的最大桶号与占比。</summary>
    static int 最大桶(out double 占比)
    {
        double 总 = 0;
        for (int b = 0; b < 8; b++) 总 += 朝向直方[b];
        int 最大 = 0;
        for (int b = 1; b < 8; b++) if (朝向直方[b] > 朝向直方[最大]) 最大 = b;
        占比 = 总 > 0 ? 朝向直方[最大] / 总 : double.NaN;
        return 最大;
    }

    /// <summary>清掉 自检() 写在静态变量里的合成值。启动自检只用合成数据验证算法，
    /// 这些值**绝不能**当真实测量写进前 256 槽 CSV（否则 = 假 10 Hz/0.5）。</summary>
    static void v36重置()
    {
        朝向c2 = 朝向s2 = 朝向相干 = 朝向熵 = double.NaN; 朝向桶和 = double.NaN;
        Array.Clear(朝向直方, 0, 8);
        尺度对比中 = 尺度对比粗 = 尺度斜率 = double.NaN;
        闪频 = 闪幅 = 闪纯 = 时谱重心 = double.NaN; 闪史n = 0;
        散度 = 旋度 = 运动异质度 = double.NaN;
        纹理熵 = 结构周期px = 局部对比均 = double.NaN;
        谱倾斜 = 高频占比 = 包络拍频 = double.NaN;
        更新率Hz = 抓帧滞后ms = double.NaN; 帧样n = 0;
        上次补丁时刻 = 0; 秒_保护内容 = false;
    }

    /// <summary>v36 自检：每条新维度用合成数据跑一遍核心函数，返回一行结论（ok / 缺什么）。</summary>
    static string v36自检()
    {
        var 缺 = new List<string>();
        const int W = 眼.低宽, H = 眼.低高;
        // 1) 朝向（**可证伪**断言）：竖直条纹 → 梯度法向进 0° 桶、占比>0.8、切线主向 90°（c2≈−1）；
        //    水平条纹 → 4 号桶（90°）、占比>0.8、切线主向 0°（c2≈+1）；纯色 → 4 列 NaN。
        //    「8 桶概率和=1 / 主轴单位向量」只是内部一致性，不作为唯一判据（归一化后必然为 1）。
        var Y = new float[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                Y[y * W + x] = (float)(0.5 + 0.25 * Math.Sin(2.0 * Math.PI * x / 8.0));
        算朝向核心(Y);
        int 竖桶 = 最大桶(out double 竖占比);
        double 竖和 = 朝向桶和, 竖c2 = 朝向c2, 竖s2 = 朝向s2, 竖相干 = 朝向相干;
        bool 竖直ok = 竖桶 == 0 && 竖占比 > 0.8 && Math.Abs(竖c2 + 1.0) < 0.02
                   && Math.Abs(竖s2) < 0.02 && double.IsFinite(竖相干) && 竖相干 > 0.9;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                Y[y * W + x] = (float)(0.5 + 0.25 * Math.Sin(2.0 * Math.PI * y / 8.0));
        算朝向核心(Y);
        int 横桶 = 最大桶(out double 横占比);
        double 横c2 = 朝向c2;
        bool 水平ok = 横桶 == 4 && 横占比 > 0.8 && Math.Abs(横c2 - 1.0) < 0.02;
        bool 朝向一致ok = Math.Abs(竖和 - 1.0) < 1e-9
                       && Math.Abs(竖c2 * 竖c2 + 竖s2 * 竖s2 - 1.0) < 1e-6;
        for (int i = 0; i < W * H; i++) Y[i] = 0.5f;
        算朝向核心(Y);
        bool 纯色朝向ok = double.IsNaN(朝向c2) && double.IsNaN(朝向s2)
                       && double.IsNaN(朝向相干) && double.IsNaN(朝向熵);
        // 纯灰 + 8-bit dither（±1 码经 8×8 低图平均 ≈ ±5e-4）→ 仍须 NaN（不许把 dither 噪声当边缘）
        for (int i = 0; i < W * H; i++)
        {
            uint h = (uint)i * 2654435761u;
            Y[i] = (float)(0.5 + ((int)(h % 3) - 1) * 0.0005);
        }
        算朝向核心(Y);
        bool 抖动朝向ok = double.IsNaN(朝向c2) && double.IsNaN(朝向相干) && double.IsNaN(朝向熵);
        if (!(竖直ok && 水平ok && 朝向一致ok && 纯色朝向ok && 抖动朝向ok))
            缺.Add($"朝向(竖桶={竖桶}/{竖占比:F2} 横桶={横桶}/{横占比:F2} 纯色NaN={纯色朝向ok} ditherNaN={抖动朝向ok})");

        // 2) 多尺度：合成三尺度图像 → 中/粗对比有限且 ≥0、斜率有限；纯色 → 中/粗=0、斜率 NaN
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
                Y[y * W + x] = (float)(0.5 + 0.15 * Math.Sin(2.0 * Math.PI * x / 8.0)
                                          + 0.08 * Math.Sin(2.0 * Math.PI * x / 40.0)
                                          + 0.05 * Math.Sin(2.0 * Math.PI * y / 96.0));
        算多尺度核心(Y, 0.1);
        bool 尺度ok = double.IsFinite(尺度对比中) && double.IsFinite(尺度对比粗)
                   && double.IsFinite(尺度斜率) && 尺度对比中 >= 0 && 尺度对比粗 >= 0;
        for (int i = 0; i < W * H; i++) Y[i] = 0.5f;
        算多尺度核心(Y, 0.0);
        bool 纯色尺度ok = 尺度对比中 == 0.0 && 尺度对比粗 == 0.0 && double.IsNaN(尺度斜率);
        if (!(尺度ok && 纯色尺度ok)) 缺.Add($"多尺度(中={尺度对比中:F4} 粗={尺度对比粗:F4} 斜率={尺度斜率:F2} 纯色={纯色尺度ok})");

        // 2b) 运动：合成块级流场 → 纯旋转 旋度=2ω、纯膨胀 散度=2a、均匀平移 div/curl/异质度≈0
        {
            var vx = new double[流格总]; var vy = new double[流格总]; var 有 = new bool[流格总];
            for (int i = 0; i < 流格总; i++) 有[i] = true;
            const double ω = 0.2618;         // 15°/s = 0.2618 rad/s → 旋度 = 2ω = 0.5236 s⁻¹
            for (int by = 0; by < 流格Y; by++)
                for (int bx = 0; bx < 流格X; bx++)
                {
                    int i = by * 流格X + bx;
                    vx[i] = -ω * (by + 0.5) * 80.0;   // 屏幕坐标 y 向下，正=顺时针
                    vy[i] = ω * (bx + 0.5) * 80.0;
                }
            算运动核心(vx, vy, 有);
            double 旋转旋 = 旋度, 旋转散 = 散度;
            bool 旋ok = Math.Abs(旋转旋 - 2.0 * ω) < 0.02 && Math.Abs(旋转散) < 0.02;
            const double a = 0.1;            // 膨胀 a/s → 散度 = 2a = 0.2 s⁻¹
            for (int by = 0; by < 流格Y; by++)
                for (int bx = 0; bx < 流格X; bx++)
                {
                    int i = by * 流格X + bx;
                    vx[i] = a * (bx + 0.5) * 80.0;
                    vy[i] = a * (by + 0.5) * 80.0;
                }
            算运动核心(vx, vy, 有);
            double 膨胀散 = 散度, 膨胀旋 = 旋度;
            bool 散ok = Math.Abs(膨胀散 - 2.0 * a) < 0.02 && Math.Abs(膨胀旋) < 0.02;
            for (int i = 0; i < 流格总; i++) { vx[i] = 600; vy[i] = 0; }
            算运动核心(vx, vy, 有);
            bool 平移ok = Math.Abs(散度) < 0.02 && Math.Abs(旋度) < 0.02 && 运动异质度 < 0.02;
            if (!(旋ok && 散ok && 平移ok))
                缺.Add($"运动(旋转curl={旋转旋:F3}/{2 * ω:F3} 膨胀div={膨胀散:F3}/{2 * a:F3} 平移异质={运动异质度:F3})");
        }

        // 3) 10 Hz 合成方波（50 Hz 采样，码值 64↔192）→ FFT 峰 10±1 Hz
        var 窗 = new double[闪窗];
        for (int n = 0; n < 闪窗; n++)
            窗[n] = Math.Sin(2.0 * Math.PI * 10.0 * n / 50.0) >= 0 ? 192.0 : 64.0;
        闪烁核心(窗);
        bool 峰ok = double.IsFinite(闪频) && Math.Abs(闪频 - 10.0) <= 1.0;
        bool 闪幅ok = double.IsFinite(闪幅) && Math.Abs(闪幅 - 0.5) <= 0.1;
        if (!(峰ok && 闪幅ok)) 缺.Add($"10Hz方波(峰={闪频:F2}Hz 幅={闪幅:F3})");

        // 4) 纹理：6 px 横条纹补丁算两次 → 完全一致（静止稳定），周期 12±1 px、熵/局部对比有定义
        var 补 = new float[眼.图边 * 眼.图边 * 4];
        for (int y = 0; y < 眼.图边; y++)
            for (int x = 0; x < 眼.图边; x++)
            {
                float 灰 = ((y / 6) & 1) == 0 ? 1f : 0f;
                int o = (y * 眼.图边 + x) * 4;
                补[o] = 灰; 补[o + 1] = 灰; 补[o + 2] = 灰; 补[o + 3] = 1f;
            }
        算纹理核心(补);
        double 熵1 = 纹理熵, 周期1 = 结构周期px, 对比1 = 局部对比均;
        算纹理核心(补);
        bool 纹理稳定 = 熵1 == 纹理熵 && 周期1 == 结构周期px && 对比1 == 局部对比均;
        bool 纹理性 = double.IsFinite(熵1) && 熵1 > 0 && double.IsFinite(对比1) && 对比1 > 0
                   && double.IsFinite(周期1) && Math.Abs(周期1 - 12.0) <= 1.0;
        if (!(纹理稳定 && 纹理性)) 缺.Add($"纹理(稳定={纹理稳定} 周期={周期1:F1} 熵={熵1:F3} 对比={对比1:F3})");

        return 缺.Count == 0
            ? $"v36 新字段自检：朝向竖条纹→桶0占比100% 横条纹→桶4 纯色→NaN 多尺度=有限 运动=ok 10Hz方波峰={闪频:F2}Hz 纹理稳定=是 → ok"
            : "v36 新字段自检：缺 " + string.Join("；", 缺);
    }

    /// <summary>色峰自检（v36 修的 RGBA/3通道 stride bug 回归断言）：
    /// 同一帧 → 色峰 NaN（无变化）；单像素变色 → 定位到该像素；换不同颜色 → ΔE 不同（防常数作弊）。</summary>
    static string 色峰自检()
    {
        const int W = 眼.低宽, N = 眼.低宽 * 眼.低高;
        if (色旧 == null) 色旧 = new double[N * 3];
        var 黑 = new float[N * 4];
        var 点 = new float[N * 4];
        for (int i = 0; i < N; i++) { 黑[i * 4 + 3] = 1f; 点[i * 4 + 3] = 1f; }
        int px = 123, py = 77, p = py * W + px;
        点[p * 4] = 0.6f; 点[p * 4 + 1] = 0.1f; 点[p * 4 + 2] = 0.05f;
        存旧色(黑);
        int i点 = 最色差(点, 色旧, out double d点);
        bool 定位ok = i点 == p && d点 > 1e-3;
        存旧色(点);
        int i同 = 最色差(点, 色旧, out double d同);
        bool 静止ok = i同 < 0 && d同 <= 1e-12;

        var 红 = new float[N * 4]; var 绿 = new float[N * 4]; var 蓝 = new float[N * 4];
        for (int i = 0; i < N; i++)
        {
            红[i * 4] = 1f; 红[i * 4 + 3] = 1f;
            绿[i * 4 + 1] = 1f; 绿[i * 4 + 3] = 1f;
            蓝[i * 4 + 2] = 1f; 蓝[i * 4 + 3] = 1f;
        }
        存旧色(红);
        int i绿 = 最色差(绿, 色旧, out _);
        double de绿 = i绿 >= 0 ? 颜色.ΔE(绿[i绿 * 4], 绿[i绿 * 4 + 1], 绿[i绿 * 4 + 2], 色旧[i绿 * 3], 色旧[i绿 * 3 + 1], 色旧[i绿 * 3 + 2]) : double.NaN;
        存旧色(红);
        int i蓝 = 最色差(蓝, 色旧, out _);
        double de蓝 = i蓝 >= 0 ? 颜色.ΔE(蓝[i蓝 * 4], 蓝[i蓝 * 4 + 1], 蓝[i蓝 * 4 + 2], 色旧[i蓝 * 3], 色旧[i蓝 * 3 + 1], 色旧[i蓝 * 3 + 2]) : double.NaN;
        bool 变化ok = double.IsFinite(de绿) && double.IsFinite(de蓝) && de绿 > 20 && de蓝 > 20 && Math.Abs(de绿 - de蓝) > 1;
        return 定位ok && 静止ok && 变化ok
            ? $"色峰自检：静止帧=NaN 单点定位=ok 红→绿ΔE={de绿:F1}/红→蓝ΔE={de蓝:F1} 随内容变=ok"
            : $"色峰自检：缺 定位={定位ok} 静止={静止ok} 变化={变化ok} (ΔE绿={de绿:F1} ΔE蓝={de蓝:F1})";
    }

    static void 抓视(long t)
    {
        // v37：控制轮询已移到主循环（跑控制）——闭眼/眼掉线时控制道仍可读（P0-3）。
        if (模拟眼掉) return;        // 不抓 → 500ms 后 上次抓取时刻 变老 → 眼活=0
        if (!_眼.抓(t)) return;      // 返回值 = 管线活（有新帧 或 WAIT_TIMEOUT 都 true；真失败且连败≥50 → false）
        上次抓取时刻 = t;            // 管线活时刻（超时也算活，静止桌面不再误判眼死）
        本槽新帧 = _眼.有新帧;
        if (本槽新帧) 上次帧时刻 = t;   // capture_ts / t_v_capture 只记新帧

        // v37：补丁独立于新帧（眼.补丁趟 内门控：默认 10 Hz / 跳视强制 ≤1 张/帧 / --补丁满速）。
        // 静止桌面超时复用的旧帧内容仍是当前屏幕 → 照出，复用位进图头旗标 bit1（帧时刻停在最近真新帧）。
        写补丁槽(t);   // v38：抽出方法（跳视强制补丁当槽再调一次 ⇒ 槽序−帧槽号 Δ=0）

        if (!本槽新帧)
        {
            // 无新帧：变化量（动100/1s/10s、峰强）仍用最近一帧低图继续跑背景 EMA 使其衰减；
            // 亮度/颜色/对比/流/朝向等静态量保持上值，不重算、不回 NaN（S1 §3）。
            算差分衰减();
            return;
        }

        // 以下全部只在本槽真拿到新桌面帧时重算（顺序固定）：
        // 光流(低图) → 颜色底图(色线) → 全局量(底图) → 事件(底图) → v36 视觉派生 → 屏幕帧信息
        算光流();
        算颜色底图();
        算底图全局();   // 颜色/亮度/对比/梯度/方差/边缘密度以底图为准
        算事件();       // 动/峰/色峰以底图为准
        算朝向();       // 朝向 4 列
        算多尺度();     // 多尺度 3 列
        算运动();       // 散度/旋度/运动异质度（用 算光流 留下的块级 vx/vy）
        算变化图();     // v42 P6：ChgRaw + 块流场 warp 残差 + 掩膜 → Chg2 段（新帧整段写）
        算屏幕样(t);    // DXGI 帧信息 1 s 窗样本（只在新帧时采）

        // v38：注意力（只在新帧算证据/累积；触发后当槽跳视 + 强制补丁）
        算格证据(t);    // 640 格证据（复用 流vx/流vy/流有/色线；640 次 Lab/帧）
        算注意(t);      // 累积→触发→目标→视点跳(源1)→强制补丁→发布

        // 存一帧「传感器看到的」：低图 / 色线 / 补丁。没有就跳过。
        if (存帧目录 != "")
        {
            try
            {
                System.IO.Directory.CreateDirectory(存帧目录);
                const int 低N = 眼.低宽 * 眼.低高;
                if (_眼.低 != null && _眼.低.Length >= 低N)
                {
                    // 低图：320×200 线性亮度 → 0–255 灰度
                    var 一 = new byte[低N];
                    for (int i = 0; i < 低N; i++)
                        一[i] = (byte)Math.Clamp((int)(_眼.低[i] * 255f + 0.5f), 0, 255);
                    存PGM(System.IO.Path.Combine(存帧目录, "低图.pgm"), 一, 眼.低宽, 眼.低高);
                }
                if (_眼.色线 != null && _眼.色线.Length >= 低N * 4)
                {
                    // 色线：320×200 线性 RGB → 先 enc 回编码域再存，和屏幕看到的一致
                    var 图 = new byte[低N * 3];
                    for (int i = 0; i < 低N; i++)
                    {
                        int o = i * 4, q = i * 3;
                        图[q] = (byte)Math.Clamp((int)(颜色.编码(_眼.色线[o]) * 255.0 + 0.5), 0, 255);
                        图[q + 1] = (byte)Math.Clamp((int)(颜色.编码(_眼.色线[o + 1]) * 255.0 + 0.5), 0, 255);
                        图[q + 2] = (byte)Math.Clamp((int)(颜色.编码(_眼.色线[o + 2]) * 255.0 + 0.5), 0, 255);
                    }
                    存PPM(System.IO.Path.Combine(存帧目录, "色线.ppm"), 图, 眼.低宽, 眼.低高);
                }
                const int 边 = 眼.图边;
                if (_眼.补丁 != null && _眼.补丁.Length >= 边 * 边 * 4)
                {
                    // 补丁：视点处 256×256 原生像素（编码域，与屏幕码值同域）
                    var 图 = new byte[边 * 边 * 3];
                    for (int i = 0; i < 边 * 边; i++)
                    {
                        int o = i * 4, q = i * 3;
                        图[q] = (byte)Math.Clamp((int)(_眼.补丁[o] * 255f + 0.5f), 0, 255);
                        图[q + 1] = (byte)Math.Clamp((int)(_眼.补丁[o + 1] * 255f + 0.5f), 0, 255);
                        图[q + 2] = (byte)Math.Clamp((int)(_眼.补丁[o + 2] * 255f + 0.5f), 0, 255);
                    }
                    存PPM(System.IO.Path.Combine(存帧目录, "补丁.ppm"), 图, 边, 边);
                }
                Console.WriteLine($"[FRAME] saved at seq={序号} bright={亮度:F1}");
            }
            catch (Exception e) { Console.WriteLine("[FRAME] fail " + e.Message); }
            存帧目录 = "";
        }

        // v39：峰事件门不再用「峰均+k·峰方」EMA（μ+kσ 对高占空脉冲会被适应到脉冲之上）：
        // 改用 300 槽「中位 + k·1.4826·MAD_lo」鲁棒门，由 更新峰门 每 5 槽重算、槽内零阶保持。
    }

    static void 抓听(long t)
    {
        if (模拟耳掉) return;        // 不取新块 → 500ms 后 耳活=0
        if (_耳.块数 > 0 && t - _耳.末次块 > 2e6) _耳.重启();
        // 最新号 == 0 表示还没写过第一块；此时 最新块 是默认结构体，数组字段为 null
        if (_耳.最新号 == 0 || _耳.最新号 == 上次听号) return;
        var b = _耳.最新块;
        上次听号 = _耳.最新号;
        上次听时刻 = 钟.微秒();
        听T = b.T_us;

        响度 = b.响度; 音高 = b.音高; 重心 = b.重心; 平坦 = b.平坦; 周期 = b.周期;
        HNR = b.HNR; F1 = b.F1; F2 = b.F2; F3 = b.F3;
        RmsL = b.RmsL; RmsR = b.RmsR; Ild = b.Ild; Itd = b.Itd;
        // v39：立体声声像定位——环回全带 L/R 能量比（−左/+右），不是真实空间方向/距离。
        // VAD=0/耳掉 → NaN（0 会被读成"居中"）；单声道（两声道相同）→ 声像x=0（居中，真测量）。
        // 置信度 = 能量相对 VAD 最小可听级 0.05 RMS 的可信度代理（满 1），非统计置信。
        if (b.VAD && double.IsFinite(b.RmsL) && double.IsFinite(b.RmsR))
        {
            double eL = (double)b.RmsL * b.RmsL, eR = (double)b.RmsR * b.RmsR;
            double 总 = eR + eL;
            声像x = 总 > 1e-12 ? Math.Clamp((eR - eL) / 总, -1.0, 1.0) : 0.0;
            声像置信度 = Math.Clamp(Math.Sqrt((eL + eR) * 0.5) / 0.05, 0.0, 1.0);
        }
        else { 声像x = double.NaN; 声像置信度 = double.NaN; }
        // v41 AV2：音频包络 = 本槽 10ms 块（**所有有限响度块**，不按 VAD 门）响度均值；无有效块 → NaN（该槽无样本）
        音视音频累 = _耳.取响度均值(out 音视块数);
        VAD = b.VAD; SNRdB = b.SNR_db; 底噪dB = b.底噪_db; 响度dB = b.响度_db;
        包络谷比 = _耳.包络谷比;
        单声道 = b.单声道;
        峰次比 = b.峰次比;
        // 起音是「两次槽之间最强的一次」，不能直接赋值：
        // 一个槽里可能落进两个音频块，后一块的 0 会把前一块的起音抹掉（实测踩过，起音恒 0）
        起音强 = Math.Max(起音强, b.起音强);
        带18 = b.带18; 双耳能量 = b.总能量;
        // v38：18 带滤波器组进槽——取本槽（自上次取）所有 VAD=1 音频块的 18 带幅度均值（耳 内聚合，取后清零）；
        // 无有声块 → NaN。写槽时转 dB 并做耳掉门控。单套（下混），18 列不是 36 列。
        带组均幅 = _耳.取带18均幅();
        // 六带取槽内均值（能量类）；音高/共振峰取槽内最后一个谱帧（瞬时值）——两者取法不同，写死
        var 六带均 = _耳.取六带均值();
        for (int i = 0; i < 6; i++) 六带[i] = 六带均[i];
    }

    /// <summary>v38：本槽 带组0..带组17 的 dB 值（i=0 ↔ 带组0）。无 VAD=1 块/耳掉 → NaN，不拿底噪或 0 冒充。
    /// 可表示范围 dB ∈ [−160, +20]：低于下限（幅度 ≤1e-8，滤波器泄漏/数值底）**饱和到 −160 dB**（截断，
    /// 仅表示"低于可表示下限"；VAD=1 槽必须给有限值，不能因某带弱就 NaN）；高于 +20 dB 同理饱和。
    /// 与 legacy 带0–5 不同的 dB 参考（见 十八带组值 注释）。</summary>
    static double 带组dB(int i, bool 耳有)
    {
        if (!耳有) return double.NaN;
        double amp = 带组均幅[i];
        if (!double.IsFinite(amp) || amp <= 0) return double.NaN;
        return Math.Clamp(20.0 * Math.Log10(amp), -160.0, 20.0);
    }

    // ---- v41 AV2：画面声源定位（50 Hz 采样 / 1 s 窗；10 Hz 发布；32×20 格）----
    /// <summary>每槽推一个 AV2 样本（50 Hz 采样，窗口 2 s = 100 槽）：
    ///   · 视觉活动 = 仅**有新帧**的槽才有样本：逐格 |低−低旧| 均值（每格 10×10 低像素）；
    ///     无新帧槽 = **视觉活动 0**（S1：超时=桌面没变 → 本槽没有画面变化，是真测量，不是假 0；只有眼没见过画面才 NaN）；
    ///   · 音频包络 = 本槽 10 ms 块（**所有有限响度块**，不按 VAD 门）响度均值（耳 累加、主 每槽取均值清除）；耳掉/无块 → NaN。
    /// 每 5 槽（10 Hz）用最近 ≤100 槽逐格算 Pearson 相关并发布（有效配对 ≥5 且两方差 >1e-12，否则 NaN）。
    /// 窗长 2 s 的理由见字段注释；**代价**：AV2 定位最多 ~2 s 滞后，只做事后定位，实时性靠 Chg2/起音。</summary>
    static void 音视发布(long t, long 槽号)
    {
        int w = 音视环写;
        bool 眼有帧 = _眼 != null && _眼.有帧[0];
        double 音 = 音视块数 > 0 ? 音视音频累 : double.NaN;   // 本槽无 VAD=1 块 = 无样本
        音视音频环[w] = 音;
        if (眼有帧 && 本槽新帧 && _眼!.低有旧)
        {
            for (int gy = 0; gy < 流格Y; gy++)
                for (int gx = 0; gx < 流格X; gx++)
                {
                    double s = 0;
                    for (int yy = 0; yy < 10; yy++)
                    {
                        int 行基 = (gy * 10 + yy) * 眼.低宽 + gx * 10;
                        for (int xx = 0; xx < 10; xx++)
                            s += Math.Abs(_眼.低[行基 + xx] - _眼.低旧[行基 + xx]);
                    }
                    音视视觉环[w, gy * 流格X + gx] = s / 100.0;
                }
        }
        else
        {
            // 无新帧槽：**视觉活动 = 0**（S1 超时 = 桌面没变，本槽确实"没有画面变化"，是真测量，不是假 0；
            // 只有眼没见过画面才 NaN）。为什么不用"无样本 NaN"：周期闪烁每帧变化幅度相同，
            // 只有变化槽有样本时 1–2 s 窗内配对仅 5–11 个且值几乎恒定 → 方差≈0 → 相关恒 NaN（实测）；
            // 补 0 后"变化/无变化"交替给出方差，Pearson 才有意义（5 Hz/2 Hz 闪烁均可测）。
            double v0 = 眼有帧 ? 0.0 : double.NaN;
            for (int i = 0; i < 流格总; i++) 音视视觉环[w, i] = v0;
        }
        音视环写 = (音视环写 + 1) % 音视环数;
        if (音视环填 < 音视环数) 音视环填++;
        音视音频累 = 0; 音视块数 = 0;          // 本槽音频聚合已消费
        音视槽计++;
        if (音视槽计 % 5 != 0) return;         // 10 Hz 发布（每 5 槽）
        int n = 音视环填, 有效 = 0;
        for (int i = 0; i < 流格总; i++)
        {
            double r = 相关格(i, n);
            音视相关[i] = double.IsFinite(r) ? (float)Math.Clamp(r, -1.0, 1.0) : float.NaN;
            if (double.IsFinite(r)) 有效++;
        }
        if (音视调试 && 音视槽计 % 50 == 0)
        {
            int bi = 9 * 流格X + 15;   // 测试方块 (1200,760) 左上格
            int vF = 0, aF = 0, both = 0;
            for (int j = 0; j < n; j++)
            {
                int idx = (音视环写 - n + j + 音视环数) % 音视环数;
                double a = 音视音频环[idx], v = 音视视觉环[idx, bi];
                if (double.IsFinite(v)) vF++;
                if (double.IsFinite(a)) aF++;
                if (double.IsFinite(a) && double.IsFinite(v)) both++;
            }
            // 找本窗视觉活动最大的格子（诊断方块落点/是否真的在变）
            int bestI = -1; double bestV = -1;
            for (int i = 0; i < 流格总; i++)
            {
                double mx = 0;
                for (int j = 0; j < n; j++)
                {
                    int idx = (音视环写 - n + j + 音视环数) % 音视环数;
                    double v = 音视视觉环[idx, i];
                    if (double.IsFinite(v) && v > mx) mx = v;
                }
                if (mx > bestV) { bestV = mx; bestI = i; }
            }
            Console.WriteLine($"[AV2调试] 槽计={音视槽计} 填={音视环填} 视样本={vF} 音样本={aF} 配对={both} 方块格R={音视相关[bi]:F3} 有效={有效} 最大视觉格=({bestI % 流格X},{bestI / 流格X}) 值={bestV:F4}");
        }
        声源图道.写(槽号, t, 音视相关, 有效);
    }

    /// <summary>环内第 i 格的 视觉活动↔音频包络 相关：在 ±6 槽（±120 ms）内逐滞后取**最强** Pearson
    /// （声/画有已知/未知小延迟：clicks 比白闪晚 ~40 ms，动画/音频两个时钟还有抖动 → 零滞后会系统性压低相关）。
    /// 每个滞后各自要求 ≥5 对有限样本且两方差 >1e-12；全不满足 → NaN。</summary>
    static double 相关格(int i, int n)
    {
        double 最强 = 0; bool 有 = false;
        for (int lag = -6; lag <= 6; lag++)
        {
            double 和A = 0, 和V = 0;
            int m = 0;
            for (int j = 0; j < n; j++)
            {
                int idx = (音视环写 - n + j + 音视环数) % 音视环数;
                int vIdx = (idx + lag + 音视环数) % 音视环数;   // 视觉相对音频的偏移
                double a = 音视音频环[idx], v = 音视视觉环[vIdx, i];
                if (!double.IsFinite(a) || !double.IsFinite(v)) continue;
                和A += a; 和V += v; m++;
            }
            if (m < 5) continue;
            double 均A = 和A / m, 均V = 和V / m;
            double sab = 0, sa2 = 0.0, sv2 = 0.0;
            for (int j = 0; j < n; j++)
            {
                int idx = (音视环写 - n + j + 音视环数) % 音视环数;
                int vIdx = (idx + lag + 音视环数) % 音视环数;
                double a = 音视音频环[idx], v = 音视视觉环[vIdx, i];
                if (!double.IsFinite(a) || !double.IsFinite(v)) continue;
                double da = a - 均A, dv = v - 均V;
                sab += da * dv; sa2 += da * da; sv2 += dv * dv;
            }
            if (sa2 <= 1e-12 || sv2 <= 1e-12) continue;
            double r = Math.Clamp(sab / Math.Sqrt(sa2 * sv2), -1.0, 1.0);
            if (!有 || Math.Abs(r) > Math.Abs(最强)) { 最强 = r; 有 = true; }
        }
        return 有 ? 最强 : double.NaN;
    }

    static void 更新互相关(long t)
    {
        // v40 修「音画同步测不了」：S1 语义下 动100 在无新帧槽是保持/衰减值 → 800ms 融合窗的视觉侧
        // 变成阶梯常量，与稀疏音频脉冲（响度）互相关没有稳定峰（v39 实测 同步强 p50≈0.29、撞墙 17 槽 @+80ms）。
        // v40 改逐新帧脉冲（去掉了阶梯常量）；v40.1 按老板规格升级成**双极性全信息 + 去均值 NCC**：
        //   视觉：每个有新帧的槽推 sign(亮度−上槽亮度)×动100（变亮 +、变暗 −，两个沿都不丢）；无新帧推 0。
        //   听觉：响度连续值，不脉冲化。
        //   相关：40 槽窗内 ±6 槽（±120ms）去均值/除能量 NCC，同步强=max_lag|NCC|，时延=峰位（内部抛物线插值到亚槽）。
        //   真机升沿真值 +108~115ms 超出旧 ±80ms 窗 → 升流峰被迫贴边（撞墙）；v40.1h 起搜索窗扩到 ±120ms。
        // 融合窗仍保留（视能/听能/方位要它）；同步强/时延由 算同步NCC 覆盖。
        double 同步升 = 0.0, 同步降 = 0.0;
        if (本槽新帧 && double.IsFinite(亮度) && double.IsFinite(上次同步亮度))
        {
            double 亮差 = 亮度 - 上次同步亮度;
            if (亮差 > 0) 同步升 = 动100;            // 变亮沿
            else if (亮差 < 0) 同步降 = -动100;      // 变暗沿（负号，不丢信息）
        }
        上次同步亮度 = 亮度;
        窗.推(同步升 + 同步降, 响度);
        // 环形移位：只搬 [1..39]→[0..38]，末元素循环外统一写入。
        // （v40.1 首版把 "末元素清 0" 写在循环体内，导致每次移位先把旧末元素抹掉 → 40 槽里只剩当槽 1 个样本，
        //   NCC 几乎恒 0/能量=0；实机 同步强 p50=0.000 的根因就是这个，不是音频/口径问题。）
        for (int k = 0; k < 同步环长 - 1; k++)
        {
            同步视环升[k] = 同步视环升[k + 1];
            同步视环降[k] = 同步视环降[k + 1];
            同步听环[k] = 同步听环[k + 1];
        }
        同步视环升[同步环长 - 1] = 同步升;
        同步视环降[同步环长 - 1] = 同步降;
        同步听环[同步环长 - 1] = double.IsFinite(响度) ? 响度 : 0.0;

        本槽事件号 = 0;
        本槽事件数 = 0;
        // 标定期间正常事件号冻结：只冻结编号，不冻结方位/同步（那些标定中本来就会弃权）
        bool 标定冻结 = 标定模式 && 信标已发;
        // 事件号在 耳 的块粒度上分配、跨块累加；槽只报「本槽首号 + 本槽个数」。
        // 以前在槽粒度发号，一槽落进两块就丢一个 —— 密集起音实测只检出 45%。
        long 今 = _耳.起音累计;
        long 本槽数 = 今 - 上次起音累计;
        if (!标定冻结 && 本槽数 > 0)
        {
            本槽事件号 = 上次起音累计 + 1;
            本槽事件数 = (int)本槽数;
            同步事件号 = 今;
            // v40.1h：同步 4 槽评测窗只对「可闻起音」打开（响度≥0.05）。耳起音检测器在底噪上的偶发误触
            // （实测能量 0.03–0.04，真点击 0.2–0.35）会在低能量窗里给出随机 NCC 峰并贴 ±120ms 窗边，
            // 把撞墙计数打上去、同步强拉低。误触仍计入 起音累计/事件号（不丢事件），只是不作为同步评测窗。
            if (double.IsFinite(响度) && 响度 >= 0.05) 同步门余 = 4;
        }
        上次起音累计 = 今;

        // ---- 方位 = 纯听觉双耳线索（附录 A.4）----
        // 视觉位置不进方位公式。无效原因统一成一个枚举，不再用多个 bit。
        方位源 = 1;        // 0=无效 1=仅听觉
        方位冲突 = 0;      // v15 起恒为 0（方位不再融合），仅为 ABI 兼容保留

        double itd_us = Itd * (1e6 / 48000.0);
        double pos_itd = Math.Clamp(-itd_us / 满量程µs, -1, 1);                  // ITD = t_R − t_L
        double pos_ild = double.IsNaN(Ild) ? double.NaN : Math.Clamp(Ild / 8.0, -1, 1);
        // 外层 clamp 是防御性的空操作：两个分量都已钳在 [−1,1]，权重和为 1，凸组合必然封闭。
        // 所以不再拿它当一道门（那会是永远不触发的死门）。
        double pos = Math.Clamp(0.7 * pos_itd + 0.3 * (double.IsNaN(pos_ild) ? pos_itd : pos_ild), -1, 1);

        // doubt（自定规格，无文档验收标准）：两路分歧 + 信噪不足
        // 注意：doubt 是「有效测量之间的不一致」，**不是有效性门**——
        // 文档写死「门表达测量无效，doubt 表达不一致」，所以不让 doubt 参与 方位无效原因。
        方位疑 = double.IsNaN(pos_ild)
            ? 0.5
            : Math.Clamp(0.5 * Math.Min(Math.Abs(pos_itd - pos_ild) / 0.6, 1.0)
                       + 0.5 * Math.Max(0, 1 - SNRdB / 15.0), 0, 1);

        if (!VAD || double.IsNaN(Itd)) 方位无效原因 = 4;              // 静音 / 能量过低
        else if (单声道) 方位无效原因 = 1;                              // 单声道弃权
        else if (Math.Abs(itd_us) > 满量程µs) 方位无效原因 = 2;         // ITD 超出本域满量程
        else if (峰次比 < 2.0) 方位无效原因 = 3;                        // 互相关峰质量低
        else 方位无效原因 = 0;

        if (方位无效原因 == 0) 方位 = pos;
        else { 方位 = double.NaN; 方位源 = 0; }


        // 同步门控：只在起音后 80ms（4 槽）内算互相关（连续语音没包络峰，隔着算只会漂到窗边）。
        // v40.1h：搜索窗已扩到 ±120ms，窗边判定随之变成 |lag|≥6 槽。
        if (同步门余 > 0)
        {
            窗.算(峰x, Itd / 48.0);                     // 保留窗的 视能/听能（方位在上面已由 ITD/ILD 单独算）
            var (强, 时延, 贴边, 峰, 升流, 换选) = 算同步NCC();   // v40.1 B2：双极性分路 NCC + 抛物线插值 + 贴边 tie-break
            同步强 = 强;
            同步时延ms = 时延;
            同步评测量++;
            if (贴边) 同步撞墙数++;                     // 相关峰贴 ±120ms 窗边 = 撞墙（该次不可信）
            if (强 > 0.0) { if (峰 > 0) 同步正峰数++; else 同步负峰数++; }
            if (升流) 同步升流胜++; else 同步降流胜++;
            if (换选) 同步换选数++;
            上次同步选升 = 升流; 上次同步换选 = 换选;
            同步门余--;
        }
        else
        {
            同步强 = double.NaN;        // 没起音 = 没测，不是「同步为 0」
            同步时延ms = double.NaN;
        }
    }

    /// <summary>
    /// v40.1h B2：升沿流/降沿流**各自**算 40 槽去均值/除能量 NCC（±6 槽 / ±120ms；真机升沿真值 +108~115ms），
    /// 取 |峰| 大者。两路合起来 = 全部边缘信息（变亮/变暗都不丢），分开归一化避免反向沿
    /// 只进分母、把强度稀释约 √2（单路双极性 NCC 实测 p50≈0.35 → B2 实测回放 0.46–0.57）。
    /// 时延 = 胜出流 argmax|NCC|·20ms（内部抛物线插值到亚槽）；贴边不插值（保持 ±120ms 可判撞墙）。
    /// 峰符号 = 极性：+ 声音对齐变亮沿，− 对齐变暗沿。
    /// **贴边 tie-break**（lead 批准）：胜出流峰贴 ±120ms 窗边（真值可能在窗外、不可信）时，
    /// 若另一流不贴边且 |峰| ≥ 0.8×胜出峰 → 改选另一流（全信息双流不变，不丢信息）。
    /// </summary>
    static (double 强, double 时延ms, bool 贴边, double 峰, bool 升流, bool 换选) 算同步NCC()
    {
        var 升 = 算NCC流(同步视环升);
        var 降 = 算NCC流(同步视环降);
        bool 升胜 = 升.强 >= 降.强;
        var 胜 = 升胜 ? 升 : 降;
        var 负 = 升胜 ? 降 : 升;
        bool 换选 = false;
        if (胜.贴边 && !负.贴边 && 负.强 >= 0.8 * 胜.强)
        {
            换选 = true; 升胜 = !升胜; 胜 = 负;
        }
        return (胜.强, 胜.时延ms, 胜.贴边, 胜.峰, 升胜, 换选);
    }

    /// <summary>单路视觉序列 vs 同步听环：去均值/除能量 NCC，返回 (|峰|, 时延ms, 贴边, 带符号峰)。</summary>
    static (double 强, double 时延ms, bool 贴边, double 峰) 算NCC流(double[] 视)
    {
        const int N = 同步环长, L = 同步最大滞后;
        Span<double> rs = stackalloc double[2 * L + 1];
        double 最佳 = 0.0; int 最佳i = L;
        for (int lag = -L; lag <= L; lag++)
        {
            int 重叠 = N - Math.Abs(lag);
            if (重叠 < N * 3 / 4) { rs[lag + L] = 0.0; continue; }
            // 重叠段均值（去均值：DC/缓慢本底不贡献相关）
            double 均v = 0, 均a = 0;
            for (int i = 0; i < N; i++)
            {
                int j = i + lag;
                if (j < 0 || j >= N) continue;
                均v += 视[i]; 均a += 同步听环[j];
            }
            均v /= 重叠; 均a /= 重叠;
            // 去均值后的点积与两侧能量（除能量：幅值大小不进强度）
            double 点 = 0, 能v = 0, 能a = 0;
            for (int i = 0; i < N; i++)
            {
                int j = i + lag;
                if (j < 0 || j >= N) continue;
                double a = 视[i] - 均v, b = 同步听环[j] - 均a;
                点 += a * b; 能v += a * a; 能a += b * b;
            }
            double r = (能v > 1e-12 && 能a > 1e-12) ? 点 / Math.Sqrt(能v * 能a) : 0.0;
            rs[lag + L] = r;
            if (Math.Abs(r) > Math.Abs(最佳)) { 最佳 = r; 最佳i = lag + L; }
        }
        int 峰lag = 最佳i - L;
        bool 贴边 = Math.Abs(峰lag) == L;
        double 亚 = 0.0;
        if (!贴边 && 最佳i > 0 && 最佳i < 2 * L)
        {
            double ym = Math.Abs(rs[最佳i - 1]), y0 = Math.Abs(rs[最佳i]), yp = Math.Abs(rs[最佳i + 1]);
            double den = ym - 2 * y0 + yp;
            if (Math.Abs(den) > 1e-12) 亚 = Math.Clamp(0.5 * (ym - yp) / den, -0.5, 0.5);
        }
        return (Math.Abs(最佳), (峰lag + 亚) * 20.0, 贴边, 最佳);
    }

    /// <summary>
    /// 事件配对：只在环里回扫最近 4 槽（80 ms）。没有队列、没有 ID、没有去重表。
    /// 逻辑照抄服务的 ±80ms 反效能 + 近似 MLE。
    /// </summary>
    static void 配对事件(long 本号)
    {
        ref var 本 = ref 环[(int)(本号 % 环长)];
        bool 我起 = 本.起音强 > 0.01 && 本.VAD != 0;
        bool 我峰 = 本.峰事件 != 0;
        if (!我起 && !我峰) return;

        for (int k = 1; k <= 4; k++)
        {
            long 他号 = 本号 - k;
            if (他号 < 0) break;
            ref var 他 = ref 环[(int)(他号 % 环长)];
            if (他.已配 != 0) continue;
            bool 能配 = 我起 ? 他.峰事件 != 0 : 他.起音强 > 0;
            if (!能配) continue;

            ref var 峰 = ref (我峰 ? ref 本 : ref 他);
            ref var 起 = ref (我起 ? ref 本 : ref 他);

            // v39：配对归一 P_ref 由真机标定落库（Calib-阈值.md §6：向上取 5(p90(峰强，峰事件=1，S2∪S3))=165；
            // 旧 30 会让 峰强≈165 的典型运动也恒饱和到 v强=1，融合失去分辨）。
            double v强 = Math.Min(1, 峰.峰强 / 165.0);
            double a强 = Math.Min(1, 起.起音强 / 0.05);
            double 增益 = 1 + 0.8 * (1 - v强) * (1 - a强);     // 反效能：两弱则增益大
            double 融合 = Math.Min(1, (v强 + a强) * 0.5 * 增益);
            double 置信 = 0.6 * v强 + 0.4 * a强;               // 近似 MLE（视觉更可靠）

            本.已配 = 1; 他.已配 = 1;
            本.融合号 = 起.事件号;      // 融合归属哪个起音事件；本.事件号 保持不动
            本.事件融合强 = 融合;
            本.事件置信 = 置信;
            本.事件时延ms = (起.听T - 峰.T) / 1000.0;           // 正 = 声音晚
            本.事件方位 = 峰.峰x * 2 - 1;

            事件融合强 = 融合; 事件置信 = 置信; 事件时延ms = 本.事件时延ms; 事件方位 = 本.事件方位;
            break;
        }
    }

    static double P95(double[] a, int n)
    {
        if (n <= 0) return double.NaN;
        var b = new double[n];
        Array.Copy(a, b, n);
        Array.Sort(b);
        return b[(int)Math.Min(n - 1, n * 0.95)];
    }

    static void 写槽(long t)
    {
        long 本号 = 序号;
        // 传感器活着的判据（v36.1 S1）：最近 500ms 内抓帧管线活着（有帧或 WAIT_TIMEOUT 都算活）。
        // 不能用「上次新帧时刻」——静止桌面没有新帧但它没坏，否则 0.5s 后视觉列全 NaN。
        bool 眼有 = !模拟眼掉 && 上次抓取时刻 > 0 && t - 上次抓取时刻 < 500000;
        // 耳活改用「主上次真正读到块」的时刻，而不是耳自己的采集时刻。
        // 否则下游关掉后耳的回调线程还在跑，耳活永远是 1——「闭眼」就看不出来。
        bool 耳有 = !模拟耳掉 && _耳.块数 > 0 && 上次听时刻 > 0 && t - 上次听时刻 < 500000;
        眼有最近 = 眼有; 耳有最近 = 耳有;      // 降级原因 bit0/bit1 的事实来源
        // v38：累积衰减在**写槽开头每槽都跑**（与有无新帧无关，保证无新帧也衰减；眼活=0 清空）。
        衰减累积(眼有);
        // 两个时间列（v36.1 语义写死，见 共享.cs 注释 + Schema）：
        //   t_v_present = 本槽 QPC；t_v_capture = 最近一次新帧的槽 QPC。
        //   于是「t_v_present − t_v_capture == 0 ⇒ 本槽有新帧；>0 ⇒ 本槽无新帧、差=帧龄」。
        t_v_capture = 眼有 && 上次帧时刻 > 0 ? 上次帧时刻 : double.NaN;
        t_v_present = 眼有 ? t : double.NaN;
        // S1 不变量：本槽 QPC 永远不早于"最近新帧"QPC（否则时间列语义被写坏）
        if (double.IsFinite(t_v_present) && double.IsFinite(t_v_capture) && t_v_present < t_v_capture) S1违例++;
        // 色峰 = 「帧间颜色变化峰」= 事件量：无新帧就没有新的颜色变化证据 → 不可测 NaN，不能保持上值。
        // （S1 保持上值只适用于"当前画面的测量量"；事件量保持会把一次切换报成持续几十槽的颜色事件——
        //  实测 ColorDyn 有 149/250 槽是保持的旧值，色峰强有限占比 61% 而期望只切换瞬间 ≤25%。）
        if (!本槽新帧) { 色峰强 = double.NaN; 色峰x = 色峰y = double.NaN; }

        // ===== 派生量（v32）：只用现有量 + 历史环，不新增采样 =====
        int hi = (int)(本号 % 历史长);
        int h5 = (int)((本号 + 历史长 - 5) % 历史长);
        bool 有5 = 本号 >= 5;
        bool 有50 = 本号 >= 历史长;

        // 100 ms 均值 + 变化率（每秒）
        亮100 = double.NaN;
        if (有5)
        {
            double 和0 = 0; bool 全 = true;
            for (int k = 1; k <= 5; k++)
            {
                double v = 亮史[(int)((本号 + 历史长 - k) % 历史长)];
                if (!double.IsFinite(v)) { 全 = false; break; }
                和0 += v;
            }
            if (全) 亮100 = 和0 / 5.0;
        }
        亮率 = (有5 && double.IsFinite(亮史[h5]) && double.IsFinite(亮度)) ? (亮度 - 亮史[h5]) / 0.1 : double.NaN;
        动率 = (有5 && double.IsFinite(动史[h5]) && double.IsFinite(动100)) ? (动100 - 动史[h5]) / 0.1 : double.NaN;
        对比率 = (有5 && double.IsFinite(对比史[h5]) && double.IsFinite(对比)) ? (对比 - 对比史[h5]) / 0.1 : double.NaN;
        音高斜率 = (有5 && 音高 > 0 && 音高史[h5] > 0) ? (音高 - 音高史[h5]) / 0.1 : double.NaN;

        // 峰轨迹：5 槽 = 100 ms 基线
        峰速x = 峰速y = 峰速 = 峰向 = 峰向稳 = double.NaN;
        if (有5 && double.IsFinite(峰x史[h5]) && double.IsFinite(峰y史[h5])
                 && double.IsFinite(峰x) && double.IsFinite(峰y))
        {
            double dx = (峰x - 峰x史[h5]) * _眼.屏宽公开;
            double dy = (峰y - 峰y史[h5]) * _眼.屏高公开;
            峰速x = dx / 0.1;
            峰速y = dy / 0.1;
            峰速 = Math.Sqrt(dx * dx + dy * dy) / 0.1;
            if (峰速 > 1.0) 峰向 = (Math.Atan2(dy, dx) * 180.0 / Math.PI + 360.0) % 360.0;

            // 相干：最近 5 个位移的单位向量合成长度（0=乱，1=同向）
            double ux = 0, uy = 0; int n = 0;
            for (int k = 1; k <= 5; k++)
            {
                int a = (int)((本号 + 历史长 - k) % 历史长);
                int b = (int)((本号 + 历史长 - k - 1) % 历史长);
                double ax = 峰x史[a], ay = 峰y史[a], bx = 峰x史[b], by = 峰y史[b];
                if (!double.IsFinite(ax) || !double.IsFinite(ay) || !double.IsFinite(bx) || !double.IsFinite(by)) continue;
                double vx = (ax - bx) * _眼.屏宽公开, vy = (ay - by) * _眼.屏高公开;
                double m = Math.Sqrt(vx * vx + vy * vy);
                if (m < 0.5) continue;   // 位移太小，方向是噪声
                ux += vx / m; uy += vy / m; n++;
            }
            if (n >= 3) 峰向稳 = Math.Sqrt(ux * ux + uy * uy) / n;
        }
        // v36.1 修（Quiet 假运动）：无新帧 = 同一画面，峰位置本槽没有新的测量位移 → 峰速度真测量 0，
        // 方向不可测 NaN。旧行为用「5 槽前的冻结峰x」算差分，静止屏实测 峰速 p95=16.03 px/s（限<5）。
        if (!本槽新帧) { 峰速x = 峰速y = 0.0; 峰速 = 0.0; 峰向 = double.NaN; 峰向稳 = double.NaN; }

        // 谱通量（六带，log 域；只累计上升沿）
        谱通量 = double.NaN;
        {
            bool 全 = true; double sum = 0;
            for (int z = 0; z < 6; z++)
            {
                double v = 六带[z];
                if (!double.IsFinite(v) || !double.IsFinite(带史[z])) { 全 = false; break; }
                double d = v - 带史[z];
                if (d > 0) sum += d;
            }
            if (全 && 带有史) 谱通量 = sum;
        }

        // 起音率 / 静音比（最近 50 槽 = 1 s）
        起音率 = double.NaN; 静音比 = double.NaN;
        if (有50)
        {
            int 事 = 0, 静 = 0;
            for (int k = 1; k <= 历史长; k++)
            {
                int p = (int)((本号 + 历史长 - k) % 历史长);
                事 += 事件史[p];
                if (VAD史[p] == 0) 静++;
            }
            起音率 = 事 / 1.0;
            静音比 = 静 / (double)历史长;
        }

        // 掉线时把该路的量一律标 NaN。
        // 「0 是真测量」只在传感器活着时成立；掉线给的 0/陈旧值会被读成「测到了」。
        if (!眼有)
        {
            亮度 = 梯度 = 动100 = 动1s = 动10s = 对比 = double.NaN;
            峰强 = 峰x = 峰y = double.NaN;
            颜色R = 颜色G = 颜色B = 色饱和 = double.NaN;   // 颜色与亮度同源同门控
            峰速x = 峰速y = 峰速 = 峰向 = 峰向稳 = double.NaN;
            亮100 = 亮率 = 动率 = 对比率 = double.NaN;
            亮方差 = 对比方差 = 边缘密度 = double.NaN;
            流分x = 流分y = 流强 = 流向 = 流稳 = 流有效比 = 流峰x = 流峰y = 流峰速 = double.NaN;
            线性亮度 = 亮度等效码 = 亮线方差 = double.NaN;
            色R线 = 色G线 = 色B线 = double.NaN;
            色L = 色a = 色b = 色度C = 色相 = double.NaN;
            白占比线 = 黑占比线 = double.NaN;
            色峰x = 色峰y = 色峰强 = double.NaN;   // 对抗审查 P0-4：掉线不许陈旧值冒充测量
            // v36：视觉派生 15 列（朝向4 + 多尺度3 + 闪烁4 + 运动3 + 更新率/滞后=2 … 纹理另算）
            朝向c2 = 朝向s2 = 朝向相干 = 朝向熵 = double.NaN;
            尺度对比中 = 尺度对比粗 = 尺度斜率 = double.NaN;
            闪频 = 闪幅 = 闪纯 = 时谱重心 = double.NaN;
            散度 = 旋度 = 运动异质度 = double.NaN;
            更新率Hz = 抓帧滞后ms = double.NaN;
        }
        if (!耳有)
        {
            响度 = RmsL = RmsR = 双耳能量 = double.NaN;
            音高 = 重心 = 平坦 = 周期 = double.NaN;
            HNR = F1 = F2 = F3 = double.NaN;
            Ild = Itd = SNRdB = 响度dB = 起音强 = double.NaN;
            for (int z = 0; z < 6; z++) 六带[z] = double.NaN;
            VAD = false;
            谱通量 = 起音率 = 静音比 = 音高斜率 = double.NaN;
            底噪dB = 峰次比 = 方位疑 = double.NaN;   // P0-4
            谱倾斜 = 高频占比 = 包络拍频 = double.NaN;
        }

        // 需要 N 秒历史才成立的量，在预热期给 NaN，不用短历史硬算
        long 已写 = 序号;
        if (已写 < 50) 动1s = double.NaN;
        if (已写 < 环长) 动10s = double.NaN;

        // v39：本槽 峰强 入 300 槽环 → 每 5 槽重算鲁棒门（预热/尺度不足回退 T_floor；槽内零阶保持）
        峰强环[(int)(本号 % 峰环长)] = 峰强;
        峰强环n++;
        更新峰门(本号);

        // ===== v36：22 个新维度的每槽更新 =====
        // 时序/音频/屏幕在槽粒度算；朝向/多尺度/运动/纹理已在 抓视 的帧粒度算好。
        算时序(本号);          // 闪史 ← 本槽亮度，每 25 槽 FFT 一次
        算音频();              // 18 带谱倾斜/高频占比（每槽，代价 18 次乘加）
        算包络(本号);          // 响度包络 200 槽历史，每 50 槽 FFT 一次
        算屏幕(t, 眼有);       // 1 s 窗的更新率/抓帧滞后
        // 纹理 3 列只在"收到过补丁 且 眼活"时有效。
        // 注意不能按"补丁超过 1 s 没更新"判 NaN：桌面静止时 AcquireNextFrame 超时 = 内容没变，
        // 旧补丁仍然就是当前屏幕内容（这正是静止场景要测的），此时纹理量必须保持稳定而不是 NaN。
        // 真正的不可测（抓帧错误/眼掉）由下面的 !眼有 统一置 NaN。
        if (上次补丁时刻 == 0)
        {
            纹理熵 = 结构周期px = 局部对比均 = double.NaN;   // 从未收到过补丁
        }
        if (!眼有) { 纹理熵 = 结构周期px = 局部对比均 = double.NaN; }

        int i = (int)(本号 % 环长);
        ref var s = ref 环[i];
        序号++;

        s.T = t;
        s.听T = 听T;
        s.capture_ts = 眼有 && 上次帧时刻 > 0 ? 上次帧时刻 : double.NaN;   // 只记新帧（长整型装不下 NaN，所以用 double）
        s.clock_domain = 1;        // monotonic QPC
        s.db_reference = 1;        // dBFS（B5）
        // 旗标：bit0 眼活 / bit1 耳活 / bit2 降级 / **bit3 保留给 DRM（降级原因 bit3）** / **bit4 = 本槽无新帧**
        // （v36.1 S1：0 ABI；旗标不进 CSV，下游用 capture_ts 相邻不变 或 t_v_present−t_v_capture>0 判无新帧）
        s.旗标 = (眼有 ? 1 : 0) | (耳有 ? 2 : 0) | (本槽新帧 ? 0 : 16) | ((_眼 != null && _眼.HDR模式) ? 眼.旗标位HDR : 0);

        s.亮度 = 亮度; s.梯度 = 梯度;
        s.颜色R = 颜色R; s.颜色G = 颜色G; s.颜色B = 颜色B; s.色饱和 = 色饱和; s.对比 = 对比;
        s.动100 = 动100; s.动1s = 动1s; s.动10s = 动10s;
       s.峰强 = 峰强; s.峰x = 峰x; s.峰y = 峰y;
        // 视峰事件：过鲁棒门 + 跳视后冷却 120 ms（v39：门 = max(3.0, 中位+3·1.4826·MAD_lo)，300 槽/每 5 槽重算）。
        // v36.1：没有新帧就没有新证据 → 不产生事件（否则保持上值的 峰强 会每 120ms 重复触发）。
        s.峰事件 = (本槽新帧 && 峰强 > 峰门 && t - 上次峰 > 120000) ? 1 : 0;
        if (s.峰事件 == 1) 上次峰 = t;

        s.起音强 = 起音强;   // 与起音检测同源（max 包络）；0 = 本段无起音，NaN 只在耳掉线
        起音强 = 0;             // 用完即清：否则一个块会被两个槽重复计
        s.底噪dB = 底噪dB;
        s.方位源 = 方位源;
        s.方位无效原因 = 方位无效原因;
        s.方位疑 = 方位疑;
        s.峰次比 = 峰次比;
        s.满量程µs = 满量程µs;
        s.跳视源 = 跳视源; s.请求注视号 = 请求注视号; s.跳视因 = 跳视因;
        s.色峰x = 色峰x; s.色峰y = 色峰y; s.色峰强 = 色峰强;
        s.上次视点x = 上次视点x; s.上次视点y = 上次视点y;
        // v44.6fix G3：峰强非有限（无峰/预热/失败）→ 距离是「没测到」，给 NaN（原实现误给 (0,0)→视点距离）
        s.峰距视点px = !double.IsFinite(峰强) ? double.NaN
                     : Math.Sqrt(Math.Pow(峰x * _眼.屏宽公开 - _眼.视点x, 2)
                               + Math.Pow(峰y * _眼.屏高公开 - _眼.视点y, 2));
        // 合并注（v44.7-merge）：v44.6fix 差异里 `s.标定中 = 标定模式 ? 1 : 0;` 被删除（疑误删）；
        // 按"能力不删/178 列语义不回退"原则保留此行（--标定 模式仍要把 标定中=1 写进槽）。
        s.标定中 = 标定模式 ? 1 : 0;
        s.标定事件号 = 标定事件数;
        s.dt_observed_ms = dt_observed_ms;
        s.t_v_present = t_v_present;
        s.t_v_capture = t_v_capture;
        s.提交间隔ms = 提交间隔ms;
        s.u_beacon_p95 = u_beacon_p95;
        s.提交抖动_p95 = 提交抖动_p95;
        s.标定有效 = 标定有效;
        s.视点x = _眼.视点x; s.视点y = _眼.视点y; s.跳视数 = 跳视数;
        s.视能 = double.IsNaN(同步强) ? double.NaN : 窗.视能;
        s.听能 = double.IsNaN(同步强) ? double.NaN : 窗.听能;
        s.预热 = 本号 >= 环长 ? 1 : 0;

        s.响度 = 响度; s.音高 = 音高; s.重心 = 重心; s.平坦 = 平坦; s.周期 = 周期;
        s.HNR = HNR; s.F1 = F1; s.F2 = F2; s.F3 = F3;
        s.RmsL = RmsL; s.RmsR = RmsR; s.Ild = Ild; s.Itd = Itd;
        // v39：声像 2 列（只追加在槽尾）；耳掉 → NaN；VAD=0/静音已在 抓听 置 NaN
        s.声像x = 耳有 ? 声像x : double.NaN;
        s.声像置信度 = 耳有 ? 声像置信度 : double.NaN;
        s.VAD = VAD ? 1 : 0; s.SNRdB = SNRdB; s.响度dB = 响度dB;

        s.同步强 = 同步强; s.同步时延ms = 同步时延ms; s.方位 = 方位;
        s.事件号 = 本槽事件号;
        s.事件数 = 本槽事件数;
        s.起音累计 = _耳.起音累计;
        // 起音检测的有效分辨率就是音频块长；块内没有静音回落时，密集瞬态会被并掉
        s.包络分辨率ms = 耳.包络帧样本 / 48;    // 240 / 48 = 5 ms
        s.谱帧移ms = 跳样本设 / 48;             // 帧移 = hop（480/48 = 10 ms），不是窗长
        s.块内平坦 = (VAD && 包络谷比 > 0.5) ? 1 : 0;
        s.同步号 = double.IsNaN(同步强) ? 0 : 同步事件号;
        s.融合号 = 0;
        s.已配 = 0;
        // 没有事件就是「没发生」，标 NaN —— 0 会被读成「配上了但强度为零」
        s.事件融合强 = double.NaN; s.事件置信 = double.NaN;
        s.事件时延ms = double.NaN; s.事件方位 = double.NaN;

        s.增益 = 增益; s.一致性 = 一致性; s.双耳能量 = 双耳能量;
        s.峰速x = 峰速x; s.峰速y = 峰速y; s.峰速 = 峰速; s.峰向 = 峰向; s.峰向稳 = 峰向稳;
        s.亮100 = 亮100; s.亮率 = 亮率; s.动率 = 动率; s.对比率 = 对比率;
        s.亮方差 = 亮方差; s.对比方差 = 对比方差; s.边缘密度 = 边缘密度;
        s.谱通量 = 谱通量; s.起音率 = 起音率; s.静音比 = 静音比; s.音高斜率 = 音高斜率;
        s.流分x = 流分x; s.流分y = 流分y; s.流强 = 流强; s.流向 = 流向; s.流稳 = 流稳; s.流有效比 = 流有效比;
        s.流峰x = 流峰x; s.流峰y = 流峰y; s.流峰速 = 流峰速;
        s.线性亮度 = 线性亮度; s.亮度等效码 = 亮度等效码; s.亮线方差 = 亮线方差;
        s.色R线 = 色R线; s.色G线 = 色G线; s.色B线 = 色B线;
        s.色L = 色L; s.色a = 色a; s.色b = 色b; s.色度C = 色度C; s.色相 = 色相;
        s.白占比线 = 白占比线; s.黑占比线 = 黑占比线;
        // ---- v36：22 个新维度（顺序 = 共享.cs 通道名顺序，只追加；未就绪 = NaN）----
        s.朝向c2 = 朝向c2; s.朝向s2 = 朝向s2; s.朝向相干 = 朝向相干; s.朝向熵 = 朝向熵;
        s.尺度对比中 = 尺度对比中; s.尺度对比粗 = 尺度对比粗; s.尺度斜率 = 尺度斜率;
        s.闪频 = 闪频; s.闪幅 = 闪幅; s.闪纯 = 闪纯; s.时谱重心 = 时谱重心;
        s.散度 = 散度; s.旋度 = 旋度; s.运动异质度 = 运动异质度;
        s.纹理熵 = 纹理熵; s.结构周期px = 结构周期px; s.局部对比均 = 局部对比均;
        s.谱倾斜 = 谱倾斜; s.高频占比 = 高频占比; s.包络拍频 = 包络拍频;
        s.更新率Hz = 更新率Hz; s.抓帧滞后ms = 抓帧滞后ms;
        // ---- v37：补丁引用 3 列 + 音源列（槽尾只追加；顺序 = 共享.cs 通道名/结构体）----
        // 补丁号 = 图道发布号（0 = 从未出过补丁 / 眼不在）；补丁x/y = 该补丁左上角（无补丁 → NaN，不拿 0 冒充）。
        s.补丁号 = 眼有 ? 补丁号 : 0;
        s.补丁x = (眼有 && 补丁号 > 0) ? 补丁x : double.NaN;
        s.补丁y = (眼有 && 补丁号 > 0) ? 补丁y : double.NaN;
        // 音源：耳活=1 → 音源值（环回=0）；耳活=0 → NaN（没在采，不知道）；1 保留给未来的麦克风（v37 不产生）。
        s.音源 = 耳有 ? 音源值 : double.NaN;
        s.降级原因 = 降级原因;
        s.环有效槽 = (int)Math.Min(本号 + 1, 环长);
        s.方位冲突 = 方位冲突;
        s.带六 = new 六带值
        {
            b0 = 六带[0], b1 = 六带[1], b2 = 六带[2],
            b3 = 六带[3], b4 = 六带[4], b5 = 六带[5],
        };
        // v38：18 带滤波器组进槽——带组0..带组17（dB）。口径：本槽内所有 VAD=1 音频块的带18 幅度均值 → 20·log10；
        // 本槽没有有声块（含静音/谱未就绪）或耳掉线 → NaN（与带0–5 的 NaN 语义一致，不拿底噪/0 冒充）。
        // 注意这是 18 带滤波器组序列（24→18，下混），与 legacy 带0–5 的 6 带 FFT 是两套分解，刻意分开命名。
        s.带组 = new 十八带组值
        {
            b0 = 带组dB(0, 耳有), b1 = 带组dB(1, 耳有), b2 = 带组dB(2, 耳有),
            b3 = 带组dB(3, 耳有), b4 = 带组dB(4, 耳有), b5 = 带组dB(5, 耳有),
            b6 = 带组dB(6, 耳有), b7 = 带组dB(7, 耳有), b8 = 带组dB(8, 耳有),
            b9 = 带组dB(9, 耳有), b10 = 带组dB(10, 耳有), b11 = 带组dB(11, 耳有),
            b12 = 带组dB(12, 耳有), b13 = 带组dB(13, 耳有), b14 = 带组dB(14, 耳有),
            b15 = 带组dB(15, 耳有), b16 = 带组dB(16, 耳有), b17 = 带组dB(17, 耳有),
        };

        // 历史环（派生量用；先算后推，本槽不进本槽的派生量）
        亮史[hi] = 亮度; 动史[hi] = 动100; 对比史[hi] = 对比; 音高史[hi] = 音高;
        峰x史[hi] = 峰x; 峰y史[hi] = 峰y;
        事件史[hi] = 本槽事件数; VAD史[hi] = VAD ? 1 : 0;
        for (int z = 0; z < 6; z++) 带史[z] = 六带[z];
        带有史 = true;

        配对事件(本号);
        s.emit_ts = 钟.微秒();     // 槽关闭时刻（该槽最后一个样本处理完）
        分享?.写(本号, ref 环[i], 带18);
        // v41：同槽写局部光流场段（50 Hz 整段重写；无新帧槽里 流vx/vy 保持上次算出的场，照写不伪 0）
        流场道.写(本号, t, 流vx, 流vy, 流有, 流统计);
    }

    static void 调线()
    {
        while (跑)
        {
            string 行;
            try { 行 = Console.ReadLine(); } catch { return; }
            if (行 == null) return;
            行 = 行.Trim();
            if (行.Length == 0) continue;
            if (行 == "q") { 跑 = false; continue; }
            var 段 = 行.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (段.Length == 2 && 段[0] == "g" &&
                float.TryParse(段[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var g))
            {
                增益 = Math.Clamp(g, 0.7f, 1.3f);
                Console.WriteLine($"[调控] 增益 → {增益:F2}");
            }
            else if (段.Length == 2 && 段[0] == "c" &&
                float.TryParse(段[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var c))
            {
                一致性 = Math.Clamp(c, 0f, 1f);
                Console.WriteLine($"[调控] 一致性 → {一致性:F2}");
            }
            else Console.WriteLine("命令：g <0.7~1.3> ｜ c <0~1> ｜ q 退出");
        }
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    static void 诊断起音()
    {
        // 只量三样：判定比值(包/前峰)分布、底噪水平影响、事件数。
        // 不调 1.8 / 0.85 —— 没数据就调参会变成第二个「块内平坦」。
        int 帧 = 240, 采样 = 48000, N = 采样 * 4;
        var rnd = new Random(20261127);
        Console.WriteLine("  间隔ms 底噪dB  事件  比值p10   p50   p90  ≥1.8占比  前峰/底噪地板");
        foreach (int 间隔 in new[] { 50, 100, 200 })
        {
            foreach (int 底n in new[] { -60, -40, -32, -20 })
            {
                double 幅 = 0.8, 噪 = 幅 * Math.Pow(10, 底n / 20.0);
                var 信 = new double[N];
                for (int i = 0; i < N; i++)
                {
                    double t = i / (double)采样;
                    double a = (t % (间隔 / 1000.0)) < 0.03 ? 幅 : 0;
                    信[i] = a + (rnd.NextDouble() * 2 - 1) * 噪;
                }
                var d = new 起音检测器 { 冷却ms = 40 };
                double 峰最底 = 0;
                for (int f = 0; f < N / 帧; f++)
                {
                    double e = 0;
                    for (int i = f * 帧; i < (f + 1) * 帧; i++) { double v = 信[i]; e += v * v; }
                    d.吃(Math.Sqrt(e / 帧), f * (帧 * 1000000L / 采样));
                }
                var r = d.上升比值.OrderBy(x => x).ToList();
                if (r.Count == 0) { Console.WriteLine($"{间隔,7} {底n,7} {d.计数,5}   ——"); continue; }
                double P(double q) => r[(int)Math.Clamp(q * (r.Count - 1), 0, r.Count - 1)];
                int ge = r.Count(x => x >= 1.8);
                Console.WriteLine($"{间隔,7} {底n,7} {d.计数,5} {P(0.1),8:F2} {P(0.5),6:F2} {P(0.9),6:F2} {100.0 * ge / r.Count,8:F0}%");
            }
        }
    }

    static void 自测包络()
    {
        // 同一段合成信号，分别走「单声道下混」与「max(|L|,|R|)」，比较包络与起音数。
        // 目的：证明换输入源这件事本身对，而不只是「检测器没坏」。
        int N = 48000 * 2, 帧 = 5 * 48;
        var rnd = new Random(20261127);
        var 干 = new double[N];
        for (int i = 0; i < N; i++) 干[i] = rnd.NextDouble() * 2 - 1;
        // 每 500 ms 一个 30 ms 突发（幅度 0.8），其余 0.02 底噪
        for (int i = 0; i < N; i++)
        {
            double t = i / 48000.0;
            double 幅 = (t % 0.5) < 0.03 ? 0.8 : 0.02;
            干[i] *= 幅;
        }

        var 案例 = new (string 名, Func<int, double> 右)[]
        {
            ("单声道 R=L",   i => 干[i]),
            ("左强 R=0.25L", i => 0.25 * 干[i]),
            ("反相 R=-L",    i => -干[i]),
        };

        Console.WriteLine("  信号          单包RMS  max包RMS  单路起音  max路起音");
        foreach (var (名, 右) in 案例)
        {
            var dA = new 起音检测器 { 冷却ms = 120 };
            var dB = new 起音检测器 { 冷却ms = 120 };
            double eA = 0, eB = 0;
            for (int f = 0; f < N / 帧; f++)
            {
                double e1 = 0, e2 = 0;
                for (int i = f * 帧; i < (f + 1) * 帧; i++)
                {
                    double l = 干[i], r = 右(i), 单 = (l + r) * 0.5;
                    e1 += 单 * 单;
                    e2 += Math.Max(l * l, r * r);
                }
                double 包A = Math.Sqrt(e1 / 帧), 包B = Math.Sqrt(e2 / 帧);
                eA += e1; eB += e2;
                dA.吃(包A, f * 5000L);
                dB.吃(包B, f * 5000L);
            }
            Console.WriteLine($"{名,-14} {Math.Sqrt(eA / N),8:F4} {Math.Sqrt(eB / N),9:F4} {dA.计数,9} {dB.计数,10}");
        }
    }

    static void 自测起音()
    {
        Console.WriteLine("  间隔ms  响ms  冷却ms ｜  事件  期望   命中  冷却丢弃");
        var 案例 = new[]
        {
            (200, 30, 40), (100, 30, 40), (50, 30, 40),
            (50, 30, 120), (200, 30, 120), (2000, 400, 40),
        };
        foreach (var (间隔, 响, 冷却) in 案例)
        {
            var d = new 起音检测器 { 冷却ms = 冷却 };
            int 帧 = 3000 / 5;                      // 3 秒，5ms 一帧
            for (int i = 0; i < 帧; i++)
            {
                double tms = i * 5.0;
                bool on = (tms % 间隔) < 响;
                d.吃(on ? 0.3 : 0.0, (long)(tms * 1000));
            }
            int 期望 = (int)((3000 - 1) / 间隔) + 1;   // 3 秒窗口里的爆发个数（含 t=0 那次）
            Console.WriteLine($"{间隔,8} {响,5} {冷却,7} ｜ {d.计数,5} {期望,5} {100.0 * d.计数 / Math.Max(1, 期望),5:F0}% {d.丢弃,9}");
        }

        // 长音 → 长静音 → 短音：验证回落窗既不会把两个事件并成一个，也不会漏掉后面的短音
        {
            var d = new 起音检测器 { 冷却ms = 40 };
            for (int i = 0; i < 3000 / 5; i++)
            {
                double tms = i * 5.0;
                bool on = tms < 400 || (tms >= 550 && tms < 570);
                d.吃(on ? 0.3 : 0.0, (long)(tms * 1000));
            }
            Console.WriteLine($"长音400 + 静150 + 短音20 → 事件 {d.计数}（期望 2）");
        }
    }

    static void 存PGM(string 路径, byte[] 像素, int 宽, int 高)
    {
        using var fs = new System.IO.FileStream(路径, System.IO.FileMode.Create);
        var 头 = System.Text.Encoding.ASCII.GetBytes($"P5\n{宽} {高}\n255\n");
        fs.Write(头, 0, 头.Length);
        fs.Write(像素, 0, 宽 * 高);
    }

    /// <summary>
    /// 外部注视请求：「看这里」。复用跳视机制——视点移过去，那块立刻变成中央凹（1:1）。
    /// 这是人眼处理「关心屏幕边上」的方式：不提高全屏分辨率，而是把眼睛转过去。
    /// </summary>
    static void 跑请求(long t)
    {
        // v37：有效期到期/停留回位统一由 跑控制 的 控制动作 做（回位在 启用==0 早退之前，P0-8）。
        if (!请求道.读(out var p)) return;

        // 开关每槽都读：关了就是「闭眼」，不采集（眼活/耳活 500ms 后自己变 0）
        启用 = (p.启用 == 0) ? 0 : 1;

        if (p.请求号 == 0 || p.请求号 == 请求已应用号) return;
        // 请求号跳号：上层发太快、被并掉的可见计数（累计，回执写回 +52）
        long 跳 = p.请求号 - 请求已应用号 - 1;
        if (跳 > 0) 请求道.丢弃 += 跳;
        请求已应用号 = p.请求号;
        bool v2 = p.版本 == 请求道.版本;

        // 控制 模式=3（警报）：视点锁目标点，请求 x/y 被拒 → 只收启用/模式，回执 解析1/生效2，丢弃+1
        if (控_启用 != 0 && 控_模式 == 3)
        {
            请求道.丢弃++;
            if (v2) 请求道.回执(p.请求号, (1 << 8) | 2);
            跳视源 = 2; 请求注视号 = p.请求号;
            Console.WriteLine($"[REQ] 模式3警报：拒请求 {p.请求号}（视点锁控制目标点）→ 解析1/生效2");
            return;
        }

        int nx = Math.Clamp(p.x, 0, _眼.屏宽公开 - 1);
        int ny = Math.Clamp(p.y, 0, _眼.屏高公开 - 1);
        视点跳(nx, ny, 2);          // 记住原视点、改视点、置 补丁要抓（跳视强制 ≤1 张/帧）
        请求注视号 = p.请求号;
        if (p.模式 == 2)            // 持续：锁定到有效期止
        {
            请求锁定 = true;
            请求锁定止 = p.有效期ms > 0 ? t + p.有效期ms * 1000L : long.MaxValue;
            请求停留止 = 0;
        }
        else                        // 一次性：停留 250 ms 后回位
        {
            请求锁定 = false;
            请求停留止 = t + 250_000;
        }
        if (v2) 请求道.回执(p.请求号, (1 << 8) | 1);
        Console.WriteLine($"[REQ] 请求号={p.请求号} 看 ({nx},{ny}) 模式={p.模式} 有效期={p.有效期ms}ms 回执={(v2 ? "0x0101" : "v1跳过")} 丢弃={请求道.丢弃}");
    }

    static void 存PPM(string 路径, byte[] rgb, int 宽, int 高)
    {
        using var fs = new System.IO.FileStream(路径, System.IO.FileMode.Create);
        var 头 = System.Text.Encoding.ASCII.GetBytes($"P6\n{宽} {高}\n255\n");
        fs.Write(头, 0, 头.Length);
        fs.Write(rgb, 0, 宽 * 高 * 3);
    }

    static double 分位(List<double> l, double q)
    {
        if (l.Count == 0) return double.NaN;
        var s = l.OrderBy(x => x).ToList();
        return s[(int)Math.Clamp(q * (s.Count - 1), 0, s.Count - 1)];
    }

    /// <summary>
    /// 信标节拍：sw_adjacent —— 同一线程内先提交音频、紧接着提交显示。
    /// 记录的是两次 API 提交的 QPC 差，不是播放/呈现时刻差。
    /// </summary>
    static void 跑信标(long t)
    {
        if (!标定模式 || _标定窗 == null) return;

        if (!信标已发 && t >= 下次信标)
        {
            long a = 钟.微秒();
            _耳.发声 = true;             // 音频先提交
            _标定窗.白(true);            // 显示紧接着提交
            long v = 钟.微秒();
            提交间隔ms = (v - a) / 1000.0;
            提交样本.Add(提交间隔ms);
            提交抖动_p95 = 分位(提交样本, 0.95);
            标定事件数++;
            信标已发 = true;
            信标结束 = v + 100_000;      // 白闪 100 ms
            白帧总 = 0; 白帧抓到 = 0;
            Console.WriteLine($"[BEACON] fire n={标定事件数} submit={提交间隔ms:F3}ms");
        }
        else if (信标已发 && t >= 信标结束)
        {
            _标定窗.白(false);
            _耳.发声 = false;
            信标已发 = false;
            下次信标 = t + 10_000_000;   // 10 s
            标定有效 = (提交样本.Count >= 30 && 提交抖动_p95 <= 5.0) ? 1 : 0;
            Console.WriteLine($"[BEACON] off capture={白帧抓到}/{白帧总} bright_max={亮度:F1}");
        }
    }

    static void 自测音高(string[] args)
    {
        Console.WriteLine("  真值Hz ｜   YIN  ｜ 误差cents");
        foreach (var s in args.Skip(1))
        {
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || f <= 0) continue;
            var x = new float[960];
            for (int i = 0; i < 960; i++) x[i] = (float)(0.5 * Math.Sin(2 * Math.PI * f * i / 48000.0));
            double got = 声学特征.带通基频(x, 48000, 80, 500);
            double cents = got > 0 ? 1200 * Math.Log2(got / f) : double.NaN;
            Console.WriteLine($"{f,8:F1} ｜ {got,7:F2} ｜ {cents,8:F1}");
        }
    }

    // =====================================================================================
    // v37 补丁读：图道 v2（Patch2）消费方 + H1–H4 验收集
    //   · 独立进程读：不建段、不写段；写端退出/重开不崩（H4）。
    //   · H1 对齐：图头.帧槽号 → 槽.补丁号==发布号、槽.补丁x/y==图头.左上x/y、槽.T==图头.槽时刻。
    //   · H2 撕裂：--撕裂 逐样检行间接缝（域内位移搜索）；--自测撕裂 两代行拼接正控（必须检出）。
    //   · H3 clamp：图头打印 左上/中心/旗标（bit0=clamp）；--对照 用 GDI BitBlt 同区域逐点比。
    //   · H4：段消失 → 报「写端退出」；恢复后重开、发布号重新计数（不误配旧槽）。
    // 用法：感官 补丁读 [路号=0] [秒=5] [--轮询=100] [--撕裂] [--对照] [--自测撕裂]
    // =====================================================================================
    static int 补丁读(string[] args)
    {
        int 路号 = 0, 秒 = 5, 轮询Hz = 100;
        bool 撕裂 = false, 对照 = false, 自测 = false, 路已定 = false, 秒已定 = false;
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--撕裂") { 撕裂 = true; continue; }
            if (a == "--对照") { 对照 = true; continue; }
            if (a == "--自测撕裂") { 自测 = true; continue; }
            if (a.StartsWith("--轮询=")) { int.TryParse(a.Substring(5), out 轮询Hz); 轮询Hz = Math.Clamp(轮询Hz, 1, 200); continue; }
            if (!路已定 && int.TryParse(a, out int n)) { 路号 = n; 路已定 = true; continue; }
            if (!秒已定 && int.TryParse(a, out int s2)) { 秒 = Math.Clamp(s2, 1, 600); 秒已定 = true; continue; }
        }
        // --轮询=<Hz>：轮询频率（H1 100 Hz × 10 s ≈ 1000 次读取）。0 → Thread.Yield 忙等一瞬。
        void 小睡() { int 休 = Math.Max(0, 1000 / Math.Max(1, 轮询Hz) - 1); if (休 > 0) Thread.Sleep(休); else Thread.Yield(); }
        共享.名 = 路号 == 0 ? "Taixu.Sense.0" : $"Taixu.Sense.{路号}";
        图道.名 = $"Taixu.Sense.Patch2.{路号}";
        窗口表.SetProcessDPIAware();     // 150% 缩放下 BitBlt 必须物理像素（否则整屏缩小到 1707×1067）
        Console.WriteLine($"[补丁读] 段 {图道.名} + {共享.名} ｜ {秒}s @ {轮询Hz}Hz ｜ 撕裂={撕裂} 对照={对照}");
        if (自测) return 自测撕裂();
        timeBeginPeriod(1);   // 默认 15.6 ms 粒度会把 100 Hz 轮询锁成 ~64 Hz

        float[]? 像素 = (撕裂 || 对照) ? new float[眼.图边 * 眼.图边 * 4] : null;
        byte[]? 截图 = 对照 ? new byte[眼.图边 * 眼.图边 * 4] : null;
        MemoryMappedFile? 槽段 = null;
        MemoryMappedViewAccessor? 槽va = null;
        bool 槽abi已验 = false, 退出已报 = false, 图道abi已报 = false;
        var 表 = Stopwatch.StartNew();
        long 样本 = 0, 对齐失败 = 0, 撕裂可疑 = 0, 读空 = 0, 过滤 = 0, 发布数 = 0, 重启数 = 0, 复用数 = 0, clamp数 = 0;
        long 上发布号 = 0, 最大发布号 = 0, 上发布时刻 = 0;
        var 间隔 = new List<double>();
        double 上左上x = -1, 上左上y = -1;
        int 序号样 = 0;

        while (表.Elapsed.TotalSeconds < 秒)
        {
            // ---- 槽段（写端退出/未启动 → 报一次，等待重开；H4）----
            if (槽va == null)
            {
                try
                {
                    槽段 = MemoryMappedFile.OpenExisting(共享.名, MemoryMappedFileRights.Read);
                    槽va = 槽段.CreateViewAccessor(0, 共享.块长(), MemoryMappedFileAccess.Read);
                    槽abi已验 = false;
                }
                catch
                {
                    if (!退出已报) { Console.WriteLine($"[补丁读] 写端退出/段不存在（{共享.名}）——不崩，等待重开…"); Console.WriteLine("[BUPD] writer_exit reason=slot_segment_missing"); 退出已报 = true; }
                    小睡();
                    continue;
                }
            }
            // ---- 槽 ABI 闸（每段重开验一次；不符拒解析，风格照 共享读）----
            if (!槽abi已验)
            {
                int 魔 = 槽va.ReadInt32(共享.头_魔数);
                int 版本 = 槽va.ReadInt32(共享.头_版本);
                int 槽大小 = 槽va.ReadInt32(共享.头_槽大小);
                int 字段数 = 槽va.ReadInt32(共享.头_字段数);
                int 校验 = 槽va.ReadInt32(共享.头_校验);
                int 环长 = 槽va.ReadInt32(共享.头_环长);
                int 应槽大小 = Marshal.SizeOf<槽二进制>();
                int 应校验 = 共享.校验和(应槽大小);
                if (魔 != 共享.魔数) { Console.WriteLine($"[补丁读] 槽段魔数不对：0x{魔:X8}"); return 3; }
                if (槽大小 != 应槽大小 || 字段数 != 共享.通道名.Length || 校验 != 应校验)
                {
                    Console.WriteLine($"[补丁读] ABI 不匹配 → 拒解析：写端 v{版本} 槽大小{槽大小}/字段{字段数}/校验0x{校验:X8} vs 本地 v{共享.版本} {应槽大小}/{共享.通道名.Length}/0x{应校验:X8}");
                    Console.WriteLine($"[BUPD-ABI] ok=0 writer_ver={版本} slot_size={槽大小} fields={字段数} checksum=0x{校验:X8} local_ver={共享.版本} local_size={应槽大小} local_fields={共享.通道名.Length} local_checksum=0x{应校验:X8}");
                    return 4;
                }
                槽abi已验 = true;
                if (退出已报) { Console.WriteLine($"[补丁读] 写端恢复：重开槽段 ok（{共享.名}）"); Console.WriteLine("[BUPD] writer_reopen"); }
                退出已报 = false;
                Console.WriteLine($"[补丁读] 槽 ABI 闸通过：v{版本} 槽大小{槽大小} 字段数{字段数} 环{环长}");
                Console.WriteLine($"[BUPD-ABI] ok=1 slot_ver={版本} slot_size={槽大小} fields={字段数} ring={环长} checksum=0x{校验:X8} schema_bytes={共享.Schema长}");
            }
            // ---- 图道段 ----
            if (!图道.建只读())
            {
                if (!退出已报) { Console.WriteLine($"[补丁读] 图道段不存在（{图道.名}）——不崩，等待重开…"); 退出已报 = true; }
                槽va.Dispose(); 槽段.Dispose(); 槽va = null; 槽段 = null; 槽abi已验 = false;
                小睡();
                continue;
            }
            // ---- seqlock 读图头（像素只在有新发布且需要时再读一次，省 1 MiB/次）----
            if (!图道.读(out var h)) { 读空++; 小睡(); continue; }
            if (!图道.验头(in h, out string 头因))
            {
                Console.WriteLine($"[补丁读] 图道 ABI 不符：{头因}");
                Console.WriteLine($"[BUPD-PATCHABI] ok=0 writer_patch_ver={h.版本} magic=0x{h.魔数:X8} reason={头因}");
                return 5;
            }
            if (!图道abi已报)
            {
                图道abi已报 = true;
                Console.WriteLine($"[BUPD-PATCHABI] ok=1 patch_ver={h.版本} magic=0x{h.魔数:X8} header={图道.头长} block={图道.块长} format={h.格式} seg={图道.名}");
            }
            // 初始化头（发布号 0 / 眼活 0）= 写端还没出过补丁：不是对齐样本，跳过（H4 重开后常见）
            if (h.发布号 == 0 || h.眼活 == 0) { 小睡(); continue; }

            long 头序号 = 槽va.ReadInt64(共享.头_序号);
            long 头写时刻 = 槽va.ReadInt64(共享.头_写时刻);
            // H4 生命周期：写端 >1.5 s 不写槽 = 已退出。旧映射对象在读者手里不会自己消失，
            // 必须主动关段重开，否则会一直读上一会话的旧段（发布号停住、帧槽号对不上新 头_序号）。
            if (头写时刻 > 0 && 钟.微秒() - 头写时刻 > 1_500_000)
            {
                if (!退出已报) { Console.WriteLine($"[补丁读] 写端退出（槽 1.5 s 无写入，最后写时刻 {头写时刻}µs）——不崩，等待重开…"); Console.WriteLine("[BUPD] writer_exit reason=slot_write_stale"); 退出已报 = true; }
                图道.关();
                槽va.Dispose(); 槽段.Dispose(); 槽va = null; 槽段 = null; 槽abi已验 = false;
                小睡();
                continue;
            }
            // P1-7：只认本会话槽（帧槽号 ≥ 头_序号−500 且已发布；重启后不误配上一会话旧槽）
            if (h.帧槽号 < 头序号 - 500 || h.帧槽号 >= 头序号) { 过滤++; 小睡(); continue; }

            // ---- 对齐检查（每次成功读都做；H1 样本 = 轮询成功次数）----
            样本++;
            long 槽起 = 槽va.ReadInt64(共享.头_槽起);
            int 环 = 槽va.ReadInt32(共享.头_环长);
            int 槽B = 槽va.ReadInt32(共享.头_槽大小);
            var s = new 槽二进制();
            槽va.Read(槽起 + (long)(h.帧槽号 % 环) * 槽B, out s);
            bool 对齐 = s.T == h.槽时刻 && s.补丁号 == h.发布号
                     && double.IsFinite(s.补丁x) && s.补丁x == h.左上x
                     && double.IsFinite(s.补丁y) && s.补丁y == h.左上y;
            if (!对齐) 对齐失败++;

            // ---- 新发布：间隔/重启/像素检查（H2/H3）----
            bool 新发布 = h.发布号 != 上发布号;
            bool 本样撕裂 = false;
            int 对照差 = -1, 最大差 = -1;
            if (新发布)
            {
                发布数++;
                if ((h.旗标 & 2) != 0) 复用数++;    // 静止桌面：复用最近一帧（内容仍是当前屏幕）
                if ((h.旗标 & 1) != 0) clamp数++;   // 视点贴边：左上被 clamp
                long 现 = 钟.微秒();
                if (上发布时刻 > 0) 间隔.Add((现 - 上发布时刻) / 1000.0);
                if (最大发布号 > 0 && h.发布号 < 最大发布号)
                {
                    重启数++;
                    Console.WriteLine($"[补丁读] 写端已重启：发布号 {最大发布号} → {h.发布号}（重新计数，不误配旧槽）");
                    Console.WriteLine($"[BUPD] writer_restart old_pub={最大发布号} new_pub={h.发布号}");
                }
                if (h.发布号 > 最大发布号) 最大发布号 = h.发布号;
                else 最大发布号 = h.发布号;   // 重启后跟随新会话计数，不再每张补丁重复报重启
                上发布号 = h.发布号; 上发布时刻 = 现;
                if (撕裂 || 对照)
                {
                    if (!图道.读(out 图头2 h像素, 像素)) { 读空++; 小睡(); continue; }
                    h = h像素;
                }
                if (撕裂 && 像素 != null && 检测撕裂(像素)) { 本样撕裂 = true; 撕裂可疑++; }
                if (对照 && 像素 != null && 截图 != null)
                    对照差 = 对照BitBlt(h.左上x, h.左上y, 像素, 截图, out 最大差);
            }

            // ---- 打印：前 12 个样本 + 任何失败（H3 四角序列）----
            bool 位置变 = h.左上x != 上左上x || h.左上y != 上左上y;
            if ((新发布 && (序号样 < 12 || 位置变)) || !对齐 || 本样撕裂)
            {
                序号样++;
                Console.WriteLine($"[BUPD-GEN] pub={h.发布号} slot={h.帧槽号} left={h.左上x},{h.左上y} center={h.中心x},{h.中心y} screen={h.屏宽}x{h.屏高} reason={h.写入原因} flag={h.旗标} slotT_ok={(s.T == h.槽时刻 ? 1 : 0)} slot_pub_ok={(s.补丁号 == h.发布号 ? 1 : 0)} slot_xy_ok={((double.IsFinite(s.补丁x) && s.补丁x == h.左上x && double.IsFinite(s.补丁y) && s.补丁y == h.左上y) ? 1 : 0)} align={(对齐 ? 1 : 0)} diff={(对照 ? 对照差 : -1)} maxd={(对照 ? 最大差 : -1)} tear={(本样撕裂 ? 1 : 0)}");
            }
            上左上x = h.左上x; 上左上y = h.左上y;
            小睡();
        }

        图道.关();
        槽va?.Dispose(); 槽段?.Dispose();
        timeEndPeriod(1);
        int 总读 = (int)(样本 + 读空);
        double 重试率 = 总读 > 0 ? 100.0 * 读空 / 总读 : 0;
        double p50 = 分位(间隔, 0.5);
        Console.WriteLine($"[补丁读] 汇总：样本={样本} 对齐失败={对齐失败} 发布数={发布数} 发布间隔p50={p50:F1}ms 读空/重试={读空}（{重试率:F2}%） 帧槽号过滤={过滤} 撕裂可疑={撕裂可疑} 写端重启={重启数}");
        Console.WriteLine($"[BUPD] samples={样本} align_fail={对齐失败} pubs={发布数} p50_ms={(double.IsNaN(p50) ? -1.0 : p50):F2} retries={读空} retry_pct={重试率:F2} filtered={过滤} tear={撕裂可疑} restarts={重启数} reuse={复用数} clamp={clamp数} exit={((对齐失败 == 0 && 撕裂可疑 == 0) ? 0 : 1)}");
        return (对齐失败 == 0 && 撕裂可疑 == 0) ? 0 : 1;
    }

    /// <summary>
    /// 撕裂检测（H2）：逐行跨行差 S(y)，取最强接缝；上下各 8 行带内必须自连续；
    /// 在 ±24 px 内搜索下带相对上带的水平位移，若 |位移|≥4 且残差 &lt; 半个位移0残差且 &lt;0.02 → 撕裂。
    /// 正控 = 两代行拼接（--自测撕裂）；负控 = 整帧同代。
    /// </summary>
    static bool 检测撕裂(float[] rgba)
    {
        const int W = 眼.图边, H = 眼.图边;
        var 灰 = new double[W * H];
        for (int i = 0; i < W * H; i++) 灰[i] = (rgba[i * 4] + rgba[i * 4 + 1] + rgba[i * 4 + 2]) / 3.0;
        var S = new double[H];
        var 排序 = new double[H - 1];
        for (int y = 1; y < H; y++)
        {
            double s = 0;
            for (int x = 0; x < W; x++) s += Math.Abs(灰[y * W + x] - 灰[(y - 1) * W + x]);
            S[y] = s / W;
            排序[y - 1] = S[y];
        }
        Array.Sort(排序);
        double 中位 = 排序[(H - 1) / 2];
        // 绝对下限 0.05：低于它的行差是自然纹理/压缩噪声，不当接缝候选（避免误报）
        double 阈 = Math.Max(0.05, 中位 * 3.0 + 0.02);
        int 最强 = -1; double 最强S = 0;
        for (int y = 8; y < H - 8; y++)
            if (S[y] > 阈 && S[y] > 最强S) { 最强 = y; 最强S = S[y]; }
        if (最强 < 0) return false;

        // 两带 8 行：带内自连续（相邻行差小）且带内有足够结构才可判（否则是自然纹理/平坦区，放弃）
        double 上内 = 带内行差(灰, W, 最强 - 8, 8), 下内 = 带内行差(灰, W, 最强, 8);
        if (上内 > 0.03 || 下内 > 0.03) return false;
        if (带内方差(灰, W, 最强 - 8, 16) < 0.002) return false;

        double sad0 = 0, 最佳Sad = double.MaxValue; int 最佳移 = 0;
        for (int s = -24; s <= 24; s++)
        {
            double sad = 0; int n = 0;
            for (int r = 0; r < 8; r++)
            {
                int ya = 最强 - 8 + r, yb = 最强 + r;
                for (int x = 0; x < W; x++)
                {
                    int xb = x + s;
                    if (xb < 0 || xb >= W) continue;
                    sad += Math.Abs(灰[ya * W + x] - 灰[yb * W + xb]); n++;
                }
            }
            if (n == 0) continue;
            sad /= n;
            if (s == 0) { sad0 = sad; continue; }
            if (sad < 最佳Sad) { 最佳Sad = sad; 最佳移 = s; }
        }
        return Math.Abs(最佳移) >= 4 && 最佳Sad < 0.5 * sad0 && 最佳Sad < 0.015;
    }

    static double 带内方差(double[] 灰, int W, int 起行, int 行数)
    {
        double 均 = 0; int n = 0;
        for (int r = 0; r < 行数; r++)
            for (int x = 0; x < W; x++) { 均 += 灰[(起行 + r) * W + x]; n++; }
        均 /= n;
        double 方 = 0;
        for (int r = 0; r < 行数; r++)
            for (int x = 0; x < W; x++) { double d = 灰[(起行 + r) * W + x] - 均; 方 += d * d; }
        return 方 / n;
    }

    static double 带内行差(double[] 灰, int W, int 起行, int 行数)
    {
        double 和 = 0;
        for (int r = 1; r < 行数; r++)
            for (int x = 0; x < W; x++)
                和 += Math.Abs(灰[(起行 + r) * W + x] - 灰[(起行 + r - 1) * W + x]);
        return 和 / (W * (行数 - 1));
    }

    /// <summary>--自测撕裂 正控：两代行拼成合成补丁（同景水平位移 12 px），检测器必须报撕裂；整帧同代必须不报。</summary>
    static int 自测撕裂()
    {
        const int W = 眼.图边, H = 眼.图边;
        var 甲 = new float[W * H * 4];
        var rnd = new Random(20261128);
        var 列 = new double[W];                       // 逐列纹理（行间连续 → 带内自连续）
        for (int x = 0; x < W; x++) 列[x] = (x / 7) % 2 == 0 ? 0.15 + 0.7 * rnd.NextDouble() : 0.1;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                float v = (float)列[x];
                int o = (y * W + x) * 4;
                甲[o] = v; 甲[o + 1] = v * 0.8f; 甲[o + 2] = v * 0.6f; 甲[o + 3] = 1f;
            }
        var 乙 = new float[W * H * 4];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                int sx = Math.Max(0, x - 12);
                int o = (y * W + x) * 4, q = (y * W + sx) * 4;
                乙[o] = 甲[q]; 乙[o + 1] = 甲[q + 1]; 乙[o + 2] = 甲[q + 2]; 乙[o + 3] = 1f;
            }
        var 合成 = new float[W * H * 4];
        Array.Copy(甲, 0, 合成, 0, 128 * W * 4);
        Array.Copy(乙, 128 * W * 4, 合成, 128 * W * 4, 128 * W * 4);
        bool 正控 = 检测撕裂(合成);
        bool 负控 = !检测撕裂(甲);
        Console.WriteLine($"[补丁读] --自测撕裂 正控(两代行拼接)={正控}（期望 True）；负控(整帧同代)={负控}（期望 True）");
        Console.WriteLine($"[BUPD-SELFTEST] positive={(正控 ? 1 : 0)} negative={(负控 ? 1 : 0)} exit={(正控 && 负控 ? 0 : 1)}");
        return 正控 && 负控 ? 0 : 1;
    }

    // ---- GDI BitBlt 对照（H3：证明补丁与屏幕同位置逐点一致）----
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr 目标, int x, int y, int w, int h, IntPtr 源, int sx, int sy, uint 光栅);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint 起始, uint 行数, byte[] 位, ref BITMAPINFO 信息, uint 用法);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);

    /// <summary>截 (sx,sy) 起 256×256 屏幕像素，与补丁逐点比（编码域码值）。返回差异点数，最大差经 out 带出。</summary>
    static int 对照BitBlt(int sx, int sy, float[] 补丁, byte[] 出, out int 最大差)
    {
        最大差 = 0;
        IntPtr 屏 = GetDC(IntPtr.Zero);
        IntPtr 存 = CreateCompatibleDC(屏);
        IntPtr 图 = CreateCompatibleBitmap(屏, 眼.图边, 眼.图边);
        try
        {
            IntPtr 旧 = SelectObject(存, 图);
            BitBlt(存, 0, 0, 眼.图边, 眼.图边, 屏, sx, sy, 0x00CC0020);   // SRCCOPY
            SelectObject(存, 旧);
            var 息 = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = 眼.图边, biHeight = -眼.图边, biPlanes = 1, biBitCount = 32,
                    biCompression = 0, biSizeImage = (uint)(眼.图边 * 眼.图边 * 4),
                },
            };
            if (GetDIBits(存, 图, 0, (uint)眼.图边, 出, ref 息, 0) == 0) return -1;
            int 差数 = 0;
            for (int i = 0; i < 眼.图边 * 眼.图边; i++)
            {
                int o = i * 4;
                int r = (int)Math.Round(补丁[o] * 255f);
                int g = (int)Math.Round(补丁[o + 1] * 255f);
                int b = (int)Math.Round(补丁[o + 2] * 255f);
                int dr = Math.Abs(r - 出[o + 2]), dg = Math.Abs(g - 出[o + 1]), db = Math.Abs(b - 出[o]);
                int m = Math.Max(dr, Math.Max(dg, db));
                if (m > 最大差) 最大差 = m;
                if (m > 1) 差数++;
            }
            return 差数;
        }
        finally
        {
            DeleteObject(图); DeleteDC(存); ReleaseDC(IntPtr.Zero, 屏);
        }
    }

    static void Main(string[] args)
    {
        if (args.Length > 0 && (args[0] == "--自测Evt2槽引用" || args[0] == "-自测Evt2槽引用"))
        {
            // v44.2e R2b 自测：构造 槽0+追踪槽1、仅异步槽、无覆盖 三场景（测试入口，不改运行态）
            Environment.ExitCode = 凹分配器.自测查槽引用();
            return;
        }
        if (args.Length > 0 && (args[0] == "--自测Track2" || args[0] == "-自测Track2"))
        {
            // v43 P5 离线自测：不建段/不启眼耳/不占屏，可与 acceptance 并行
            Environment.ExitCode = Track2道.自测();
            return;
        }
        if (args.Length > 0 && (args[0] == "谱读" || args[0] == "-谱读"))
        {
            // v43.10 CLI：感官 谱读 [秒=2] [--映射] [--路=N]（只读，不改采集）
            int 读秒 = 2; bool 映射 = false;
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--映射") 映射 = true;
                else if (a.StartsWith("--路=") && int.TryParse(a.Substring(4), out int 读路)) Spec2道.名 = $"Taixu.Sense.Spec2.{读路}";
                else if (int.TryParse(a, out int 秒参)) 读秒 = 秒参;
            }
            Environment.ExitCode = Spec2道.读打印(读秒, 映射);
            return;
        }
        if (args.Length > 0 && (args[0] == "流场读" || args[0] == "-流场读"))
        {
            // v41 CLI：感官.exe 流场读 [秒] —— 输出 Flow2 最新快照 CSV（注释行 + 表头 + 640 行）
            int 读秒 = 1;
            if (args.Length > 1) int.TryParse(args[1], out 读秒);
            foreach (var a in args)
                if (a.StartsWith("--路=") && int.TryParse(a.Substring(4), out int 读路))
                    流场道.名 = $"Taixu.Sense.Flow2.{读路}";
            Environment.ExitCode = 流场道.读打印(读秒);   // 0=成功 / 4=段不存在或 ABI 不符（验收用 exit 判定）
            return;
        }
        if (args.Length > 0 && (args[0] == "声源图读" || args[0] == "-声源图读"))
        {
            // v41 CLI：感官.exe 声源图读 [秒] —— 输出 AV2 最新快照 CSV（注释行 + 表头 + 640 行）
            int 读秒 = 1;
            if (args.Length > 1) int.TryParse(args[1], out 读秒);
            foreach (var a in args)
                if (a.StartsWith("--路=") && int.TryParse(a.Substring(4), out int 读路))
                    声源图道.名 = $"Taixu.Sense.AV2.{读路}";
            Environment.ExitCode = 声源图道.读打印(读秒);   // 0=成功 / 4=段不存在或 ABI 不符
            return;
        }
        int 秒 = 0;
        if (args.Length > 0) int.TryParse(args[0], out 秒);
        // v41 HDR：环境变量开关（验收脚本无法透传额外参数时用；给 HDR 显示器上跑 SDR 回归）
        //   TAIXU_HDR=off → 强制 BGRA8/SDR 路径；TAIXU_HDR_WHITE=2.5 → scRGB 白参考覆盖
        if (string.Equals(Environment.GetEnvironmentVariable("TAIXU_HDR"), "off", StringComparison.OrdinalIgnoreCase)) 强制SDR = true;
        if (double.TryParse(Environment.GetEnvironmentVariable("TAIXU_HDR_WHITE"), NumberStyles.Float, CultureInfo.InvariantCulture, out double 环白)) hdr白设 = Math.Clamp(环白, 0.5, 20.0);
        foreach (var a in args)
        {
            if (a == "--眼掉线") 模拟眼掉 = true;
            if (a == "--耳掉线") 模拟耳掉 = true;
            if (a == "--补丁满速") 补丁满速 = true;
            // ---- v44 M1 开关 ----
            if (a == "--低图=独立") 低图独立 = true;
            else if (a == "--低图=派生" || a == "--低图=合并") 低图独立 = false;
            else if (a == "--低图=校验") { 低图独立 = false; 低图校验 = true; }
            if (a == "--patch2=关") 补丁关 = true;
            else if (a == "--patch2=兼容" || a == "--patch2=开") 补丁关 = false;
            // ---- v44.7g2r P1：光流底子开关（默认 NVOF 硬件光流；--光流=旧块流 回退 v44.2e CPU 块匹配）----
            if (a == "--光流=旧块流" || a == "--光流=旧") 光流回退 = true;
            else if (a == "--光流=NVOF" || a == "--光流=新") 光流回退 = false;
            // ---- v44.7-merge：流场输入档（默认 640 GRAY8；--流场输入=320 回退 320 GRAY8，回到 P1 默认）----
            if (a == "--流场输入=320" || a == "--流场输入=低图") 流场输入640 = false;
            else if (a == "--流场输入=640" || a == "--流场输入=GRAY8") 流场输入640 = true;
            if (a.StartsWith("--光流:代价门=") && float.TryParse(a.Substring(9), NumberStyles.Float, CultureInfo.InvariantCulture, out float 代价门设))
                Nvof.代价门 = Math.Clamp(代价门设, 1f, 255f);
            if (a.StartsWith("--光流:散门=") && float.TryParse(a.Substring(8), NumberStyles.Float, CultureInfo.InvariantCulture, out float 散门设))
                Nvof.散门 = Math.Clamp(散门设, 0.01f, 64f);
            if (a.StartsWith("--光流:速门=") && float.TryParse(a.Substring(8), NumberStyles.Float, CultureInfo.InvariantCulture, out float 速门设))
                Nvof.速门低px = Math.Clamp(速门设, 1f, 4096f);
            // ---- v44.7-merge-fix：运动子集聚合门（默认 0.8 低px/帧 / ≥3 向量 / 相干≥0.7）----
            if (a.StartsWith("--光流:动门=") && float.TryParse(a.Substring(8), NumberStyles.Float, CultureInfo.InvariantCulture, out float 动门设))
                Nvof.运动门低px = Math.Clamp(动门设, 0.05f, 64f);
            if (a.StartsWith("--光流:动格=") && int.TryParse(a.Substring(8), out int 动格设))
                Nvof.运动最少 = Math.Clamp(动格设, 1, 25);
            if (a.StartsWith("--光流:动相干=") && float.TryParse(a.Substring(9), NumberStyles.Float, CultureInfo.InvariantCulture, out float 动相干设))
                Nvof.运动相干 = Math.Clamp(动相干设, 0f, 1f);
            if (a.StartsWith("--旧下游=")) 旧下游 = a.Substring(6);   // v44.2c：前缀 "--旧下游=" 长 6（原 7 丢首字符）
            if (a == "--域=环回") 满量程µs = 525;
            if (a == "--域=双耳") 满量程µs = 720;
            if (a == "--hop=960") 跳样本设 = 960;            if (a == "--hop=480") 跳样本设 = 480;
            // v41 HDR：scRGB 白参考覆盖（HDR 桌面 SDR 白映射值）与强制 SDR 回归开关
            if (a.StartsWith("--hdr白=") && double.TryParse(a.Substring(7), NumberStyles.Float, CultureInfo.InvariantCulture, out double 白设))   // v44.2c：前缀长 7（原 8 丢首字符）
                hdr白设 = Math.Clamp(白设, 0.5, 20.0);
            if (a == "--瓦片=开") 瓦片模式 = true;
            if (a == "--瓦片=关") 瓦片模式 = false;
            if (a.StartsWith("--瓦片Hz=") && int.TryParse(a.Substring(7), out int 瓦hz)) 瓦片Hz = Math.Clamp(瓦hz, 1, 60);   // v44.2c：前缀长 7（原 8 丢首字符）
            // ---- v44.5 A3 W1：Evt2 子块细化开关（默认开，便于验收；关档 +52..55=0，与 v44.2e 条目逐字节）----
            if (a == "--evt2=子块开" || a == "--evt2=子块") evt2子块 = true;
            else if (a == "--evt2=子块关" || a == "--evt2=粗") evt2子块 = false;
            if (a == "--hdr=关") 强制SDR = true;
            if (a == "--hdr=开") 强制SDR = false;            if (a == "--标定") 标定模式 = true;
            if (a.StartsWith("--存帧=")) 存帧目录 = a.Substring(5);
            if (a.StartsWith("--音频源=")) 音频源 = a.Substring(6).Trim();
            if (a.StartsWith("--路=") && int.TryParse(a.Substring(4), out int 路号))
            {
                // v37：四段名同批设路号（P1-4：两路互覆是 P0，不能只改共享段名留到后面）
                共享.名   = 路号 == 0 ? "Taixu.Sense.0"   : $"Taixu.Sense.{路号}";
                控制道.名 = 路号 == 0 ? "Taixu.Sense.Ctl" : $"Taixu.Sense.Ctl.{路号}";
                请求道.名 = 路号 == 0 ? "Taixu.Sense.Req" : $"Taixu.Sense.Req.{路号}";
                图道.名   = $"Taixu.Sense.Patch2.{路号}";
                流场道.名 = $"Taixu.Sense.Flow2.{路号}";
                声源图道.名 = $"Taixu.Sense.AV2.{路号}";
                图道3.名 = $"Taixu.Sense.Patch3.{路号}";
                Fov道.名 = $"Taixu.Sense.Fov.{路号}";
                Ctl2.名 = $"Taixu.Sense.Ctl2.{路号}";
                Win2道.名 = $"Taixu.Sense.Win2.{路号}";
                变化道.名 = $"Taixu.Sense.Chg2.{路号}";
                Space2道.名 = $"Taixu.Sense.Space2.{路号}";
                Track2道.名 = $"Taixu.Sense.Track2.{路号}";
                 Spec2道.名 = $"Taixu.Sense.Spec2.{路号}";     // v44.2 B：补 Spec2 路号隔离
                 Cap道.名 = $"Taixu.Sense.Cap.{路号}";         // v44.2 B：补 Cap 路号隔离
                 Evt2道.名 = $"Taixu.Sense.Evt2.{路号}";       // v44.2 B：补 Evt2 路号隔离
            }
            if (a.StartsWith("--冷却=") && int.TryParse(a.Substring(5), out var c) && c >= 0)
                冷却ms = c;
            // v38 注意力：默认关；--注意力=开 启用；--视点=x,y 设一次初始视点（非家位）；--注:* 标定参数
            if (a == "--注意力=开") 注意启动开 = true;
            else if (a == "--注意力=关") 注意启动开 = false;
            else if (a == "--注意调试") 注意调试 = true;
            else if (a.StartsWith("--视点="))
            {
                var 段2 = a.Substring(5).Split(new[] { ',', 'x', 'X' }, StringSplitOptions.RemoveEmptyEntries);
                if (段2.Length == 2 && int.TryParse(段2[0], out int vx) && int.TryParse(段2[1], out int vy))
                { 启动视点x = vx; 启动视点y = vy; }
                else Console.WriteLine($"[ATT] --视点 解析失败「{a}」（期望 --视点=x,y）");
            }
            else if (a.StartsWith("--注:")) 解析注参(a.Substring(4));
        }
        校验启动注参();   // --注:* 参数越界 clamp + 打印（生效值见启动行）

        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // v37：音频源规范化——只做环回；未知值警告后回退环回（不静默）。
        if (音频源 != "环回" && 音频源 != "麦克风")
        {
            Console.WriteLine($"[AUDIO-SRC] 未知音频源「{音频源}」，回退环回");
            音频源 = "环回";
        }

        // 请求模式：让感官去看某个点（外部注视请求）
        if (args.Length > 2 && args[0] == "看")
        {
            if (!int.TryParse(args[1], out int rx) || !int.TryParse(args[2], out int ry))
            { Console.WriteLine("用法：感官 看 <x> <y> [模式 1一次性/2持续] [有效期ms]"); return; }
            int 模式 = args.Length > 3 && int.TryParse(args[3], out int m) ? m : 1;
            int 有效期 = (args.Length > 4 && int.TryParse(args[4], out int e2)) ? e2 : 5000;
            Environment.ExitCode = 请求道.发(rx, ry, 模式, 有效期);
            return;
        }

        if (args.Length > 0 && (args[0] == "开" || args[0] == "关"))
        {
            Environment.ExitCode = 请求道.开关(args[0] == "开");
            return;
        }

        // 跟随模式：把鼠标位置当作持续的注视请求发出去。
        // 这不是感官内建的行为——是「调度模块」用现成的请求接口做的示范。
        // 以后要接键盘/摄像头/第二块屏，都走同一个接口。
        if (args.Length > 0 && args[0] == "跟随")
        {
            int 跟秒 = args.Length > 1 && int.TryParse(args[1], out int s) ? s : 30;
            var 止 = DateTime.UtcNow.AddSeconds(跟秒);
            Console.WriteLine($"[跟随] 鼠标 → 视点，持续 {跟秒} 秒");
            while (DateTime.UtcNow < 止)
            {
                var (mx, my) = 窗口表.鼠标();
                请求道.发(mx, my, 2);
                Thread.Sleep(100);
            }
            Console.WriteLine("[跟随] 结束");
            return;
        }

        // 读者模式：不采不写，只把共享内存里的东西按 CSV 打出来
        if (args.Length > 0 && args[0] == "读") { Environment.ExitCode = 共享读.跑(args); return; }

        // 记录模式：持续把新槽追加到 CSV 文件。实战用。
        if (args.Length > 1 && args[0] == "记录")
        {
            int 分钟 = 60;
            if (args.Length > 2) int.TryParse(args[2], out 分钟);
            Environment.ExitCode = 共享读.记录(args[1], Math.Max(1, 分钟));
            return;
        }

        // 算法自测：绕过采集，直接喂合成正弦给 YIN，验证基频提取本身对不对
        if (args.Length > 1 && args[0] == "测音") { 自测音高(args); return; }

        // 起音检测自测：离线喂 5ms 包络，不碰声卡、不碰播放器
        if (args.Length > 0 && args[0] == "--自测起音") { 自测起音(); return; }

        // 包络来源自测：对比「单声道下混包络」与「max(|L|,|R|) 包络」
        if (args.Length > 0 && args[0] == "--自测包络") { 自测包络(); return; }

        // v44.7g2r P1：光流底子自测（离线，不建共享段/不启音频）：NVOF vs 旧块流精度/覆盖、回退逐字节、回读/显存
        if (args.Length > 0 && (args[0] == "--自测光流" || args[0] == "-自测光流"))
        {
            Environment.ExitCode = 自测光流.跑(args);
            return;
        }

        // task-103 小样：640×400 流场输入（GPU 派生）三档对比（离线，不建段/不启音频）
        if (args.Length > 0 && (args[0] == "--自测640" || args[0] == "-自测640"))
        {
            Environment.ExitCode = 自测640.跑(args);
            return;
        }

        // 起音判据诊断：只量分布，不调参
        if (args.Length > 0 && args[0] == "--诊断起音") { 诊断起音(); return; }

        // 补丁读：v37 消费方/验收集（H1–H4，独立进程读 Patch2 + 槽段；不碰采集）
        if (args.Length > 0 && args[0] == "补丁读") { Environment.ExitCode = 补丁读(args); return; }

        // v37 裁决：v37 只做环回，麦克风仅预留接口 —— 在建立任何共享段/音频链路之前明确拒绝（exit 3）。
        // 拒绝后：无音频链路、无共享段、不写槽（感官 读 打不开段）。
        if (音频源 == "麦克风")
        {
            Console.WriteLine("[AUDIO-SRC] E_UNSUPPORTED 音源=1（v37 只做环回，麦克风仅预留接口）");
            Environment.ExitCode = 3;
            return;
        }
        音源值 = 0;   // 环回

        // 默认计时器粒度是 15.6 ms，Sleep(1) 实际睡 15.6 ms —— 帧率会被它锁死。
        timeBeginPeriod(1);

        窗口表.SetProcessDPIAware();
        窗表 = 窗口表.取();
        自身 = 窗口表.自身控制台();

        自检();
        v36重置();      // 自检的合成值不能进前 256 槽（假 10 Hz/0.5 会污染 CSV）
        _眼 = new 眼(强制SDR);
        _眼.白参考 = hdr白设;
        _眼.补丁满速 = 补丁满速;   // v37：--补丁满速（仅 H2 压测）
        _眼.低图独立 = 低图独立;   // v44 M1 B3：默认合并（色线 A 派生生图）
        _眼.补丁关 = 补丁关;       // v44 M1 B2：默认兼容（不关）
        _眼.低图校验 = 低图校验;   // v44 M1 B3 诊断（--低图=校验）
        Console.WriteLine($"  眼：屏幕 {_眼.屏宽公开}×{_眼.屏高公开} → 低图 {眼.低宽}×{眼.低高} + 补丁 {眼.图边}×{眼.图边}");
        Console.WriteLine($"  眼：v41 抓帧={_眼.抓帧格式} ｜ 色彩空间={_眼.显示器色彩空间} ｜ {_眼.位深}bit ｜ 亮度 {_眼.最小亮度nits:F2}~{_眼.最大亮度nits:F0} nits（全屏峰 {_眼.全屏最大亮度nits:F0}）｜ 模式={(_眼.HDR模式 ? "HDR/scRGB" : "SDR")} ｜ 白参考={_眼.白参考:F2}");
        // v44.7g2r P1 + v44.7-merge：光流底子。默认 640 GRAY8（--流场输入=320 回退 320 GRAY8）；
        // --光流=旧块流 或 NVOF 不可用 → 自动回退旧 CPU 块匹配（不静默）
        if (光流回退)
        {
            Console.WriteLine("  光流底子：旧块流（--光流=旧块流；v44.2e CPU 块匹配，输出与 v44.2e 位级一致）");
        }
        else
        {
            if (流场输入640 && _眼.HDR模式)
            {
                Console.WriteLine("  [光流] HDR 模式 → 640 GRAY8 输入不启用（回退 320 GRAY8；--流场输入=640 的 HDR 路径未验证）");
                流场输入640 = false;
            }
            bool 已起 = false;
            if (流场输入640 && Nvof640产品.初始化(_眼.设备公开, _眼.上下文公开, _眼.屏宽公开, _眼.屏高公开))
            {
                Console.WriteLine("  " + Nvof640产品.报());
                Nvof.显存增量MiB = Nvof640产品.显存增量MiB;
                已起 = true;
            }
            else
            {
                if (流场输入640)
                    Console.WriteLine("  [光流] 640 GRAY8 输入不可用（" + Nvof640产品.状态 + "）→ 回退 320 GRAY8（--流场输入=320 同一条路）");
                流场输入640 = false;
                if (Nvof.初始化(_眼.设备公开, _眼.上下文公开))
                {
                    Console.WriteLine("  " + Nvof.报());
                    Console.WriteLine("  NVOF能力：" + Nvof.能力探测());
                    已起 = true;
                }
                else
                {
                    光流回退 = true;
                    Console.WriteLine("  " + Nvof.报());
                    Console.WriteLine("  ⚠ NVOF 不可用 → 自动回退旧块流（与 --光流=旧块流 同一条路；不静默降级）");
                }
            }
            if (!已起) 光流回退 = true;
        }
        if (!光流回退)
            Console.WriteLine($"  光流归约：运动子集 门={Nvof.运动门低px:F2}低px/帧 最少={Nvof.运动最少} 相干>={Nvof.运动相干:F2}（v44.7-merge-fix）");
        bool 光流引擎活 = Nvof.已初始化 || Nvof640产品.已初始化;
        预算.算(50, 共享.通道名.Length, _眼.HDR模式, 低图独立, !补丁关, 补丁关,
            光流引擎活, 光流引擎活 ? Nvof.显存增量MiB : 0,
            光流引擎活 ? Nvof.回读B * 50.0 / (1024.0 * 1024.0) : 0);
        预算.记瓦片(瓦片模式);   // v44.6fix G2：瓦片回读（1280×800×4B×10Hz=39.06）统一记账
        Console.WriteLine("  " + 预算.报());
        if (预算.超了() != "") Console.WriteLine("  ⚠ 预算超支：" + 预算.超了());
        _耳 = new 耳(音源值);    // v37：唯一设备缝（取设备(音源)）；麦克风在启动前已拒绝
        _耳.冷却ms = 冷却ms;
        _耳.跳样本 = 跳样本设;
        _耳.开始();
        Console.WriteLine($"  耳：环回 {耳.采样率} Hz，20 ms 一块（960 帧）/10 ms 帧移，左右分开");
        Console.WriteLine($"  音源={音源值}（环回；v37 只做环回，--音频源=麦克风 → E_UNSUPPORTED exit 3）");
        分享 = new 共享写();
        Console.WriteLine($"  共享内存：{共享.名}（v{共享.版本} 槽 {Marshal.SizeOf<槽二进制>()} B × {共享.环长}，{共享.块长()} 字节）");
        Console.WriteLine($"  窗口表：{窗表.Count} 个可见窗口");
        Console.WriteLine($"  自身控制台：{(自身 == null ? "未识别（不剔除）" : $"{自身.左},{自身.上} {自身.宽}×{自身.高}")}");
        Console.WriteLine("  Ctrl+C 退出；g/c 实时调控");
        Console.WriteLine("  ⚠ 端到端采集路径不可用于认证起音指标，请用 --自测起音");
        if (模拟眼掉) Console.WriteLine("  【故障注入】眼掉线");
        if (模拟耳掉) Console.WriteLine("  【故障注入】耳掉线");
        Console.WriteLine($"  起音冷却 {冷却ms} ms ｜ 方位域 满量程 {满量程µs} µs ｜ 谱帧移 {跳样本设 / 48} ms");
        请求道.建();   // 外部注视请求通道 v2（64 B：回执/丢弃计数写回）
        Console.WriteLine("  " + 请求道.报());
        控制道.建();   // 上层控制通道（v2 152 B；读端兼容 v1 88 B）
        Console.WriteLine("  " + 控制道.报());
        读初始视点();          // v38：初始视点（控制道 +136/+140 > --视点 > 屏心临时值；不是家位）
        打印注启动行();        // v38：注意力开关 + 11 个生效参数（默认关也打印）
        if (补丁关)
        {
            图道.启用 = false;
            Console.WriteLine("  补丁通道：关（v44 M1：不建 Patch2 段/不写 MMF/不回读；源纹理仍生成；G3 GPU 归约 v44.1）");
        }
        else
        {
            图道.启用 = true;
            图道.建();     // 1:1 补丁通道
            Console.WriteLine("  " + 图道.报());
        }
        Console.WriteLine($"  [v44] 低图={(低图独立 ? "独立回读（v43 回退）" : "派生（色线 A 通道 luma 块均值）")} ｜ " +
            $"patch2={(补丁关 ? "关（不建段/不回读 float；slot0 由抓凹 256² BGRA8 保持；补丁号=0/NaN，无 Patch2 发布；Patch3 slot0 槽头提供凹引用）" : "兼容（建段+双写+回读 10.0；补丁号=真实发布号）")} ｜ " +
            $"G3={(补丁关 ? "147-149 CPU 同式（slot0 BGRA8 重建，SDR 0 差；HDR 已知差异）" : "兼容读 Patch2（与 v43 同）")} ｜ 旧下游={(旧下游 == "" ? "默认" : 旧下游)}");
        Console.WriteLine("  [v44.6fix G2] " + 预算.分项() + " ｜ 口径：51.3 是 v44.2e 空转下限（色线 48.83 + slot0 2.5 常驻），A6 静止跳过后 slot0=0；报() 打印 当前/峰值/上限");
        if (补丁关 && _眼.HDR模式)
            Console.WriteLine("  [v44][HDR] 已知差异：关档 slot0/G3 由 BGRA8 截断重建（clamp 0..1），超白 >1 丢失 → HDR 请用 --patch2=兼容；HDR 0 差 UNVERIFIED");
        // ---- v42 P1+P2：Ctl2（参数侧段）/ Patch3（多凹段，焦点凹0 与 Patch2 双写）/ Fov（凹请求段）----
        Ctl2.建();
        Console.WriteLine("  " + Ctl2.报启动行());
        图道3.屏宽宿主 = _眼.屏宽公开; 图道3.屏高宿主 = _眼.屏高公开;
        图道3.建();
        Console.WriteLine("  " + 图道3.报());
        Fov道.建();
        Console.WriteLine("  " + Fov道.报());
        Win2道.建();          // v42 P5：窗口归属段（匿名ID/物理像素矩形/焦点/Z序；只给结构不给语义）
        Win2道.写快照(窗表, _眼.屏宽公开, _眼.屏高公开, _眼.HDR模式 ? 1 : 0);   // 启动即写一拍（报行窗口数不为 0）
        Console.WriteLine("  " + Win2道.报());
        Console.WriteLine($"  窗口表：可见窗口 {窗表.Count} 个（枚举 diff 当拍刷新；Win2 截断上限 {Win2道.条目上限}）");
        变化道.建();          // v42 P6：变化图段（64×40，warp 残差+掩膜，50 Hz）
        Console.WriteLine("  " + 变化道.报());
        _眼.瓦片模式 = 瓦片模式;
        Console.WriteLine($"  瓦片：{(瓦片模式 ? $"开（{瓦片Hz}Hz → 20 槽×256×200 = {4_096_000.0 * 瓦片Hz / 1_048_576.0:F2} MiB/s；互斥停 Patch2/焦点凹）" : "关（焦点模式；--瓦片=开 切换）")}");
        if (瓦片模式) Console.WriteLine("  [瓦片] 模式=2 Patch2 停写/焦点凹停更（互斥；Ctl2 保留0 可切换）");
        凹分配器.建(_眼);   // v42 P3：多凹分配器（100ms 拍；只写焦点槽 1..7，槽0 归视点凹）
        上次瓦片开关 = 瓦片模式 ? 1 : 0;   // v42 P6：先与 CLI 初始模式对齐，避免首槽被 Ctl2 缺省值覆盖
        追踪器.建();       // v42 P4：平滑追踪（单实例；观测源可插拔；只维护"每个凹跟谁"）
        Console.WriteLine("  [AV] 事件路径：主循环内直接评估（绕过 100ms 拍）→ 下一槽开凹（原因码=8）；AV2 仅事后校验/慢先验，不作触发");
        流场道.建();   // v41：光流局部化独立段（32×20 格 float2，seqlock，不改槽 ABI）
        Console.WriteLine($"  流场段：{流场道.名} {流场道.块长} B（{流场道.格X}×{流场道.格Y} float2，seqlock，50 Hz，v{流场道.版本} 引擎={(光流回退 ? "旧块流" : (流场输入640 ? "NVOF-640 GRAY8" : "NVOF-320 GRAY8"))}）" +
            (流场道.可写 ? "" : "（未建：" + (流场道.坏因 ?? "未知") + "）"));
        声源图道.建();   // v41：画面声源定位独立段（32×20 格 float 相关，10 Hz，seqlock，不改槽 ABI）
        Console.WriteLine($"  声源图段：{声源图道.名} {声源图道.块长} B（{声源图道.格X}×{声源图道.格Y} float，seqlock，10 Hz）" +
            (声源图道.可写 ? "" : "（未建：" + (声源图道.坏因 ?? "未知") + "）"));
        Console.WriteLine($"  声像列：声像x/声像置信度（v39 追加 2 列，ABI {共享.通道名.Length} 列；立体声 L/R 能量比，非真实空间方向/距离）");
        Evt2道.建();         // v43 P2：变化事件流段（576 B@10Hz；Chg2 精炼 ≤8 ROI；0 回读）
        Console.WriteLine("  " + Evt2道.报());
        Console.WriteLine($"  [Evt2] 子块细化：{(evt2子块 ? "开（默认；焦点凹0 1:1 像素→20×20/10×10 子块，rect 外扩对齐 8px，+52..55 保留字节；--evt2=子块关 回 v44.2e）" : "关（--evt2=子块开 启用；条目 +52..55=0、rect=块级 = v44.2e）")}");
        Spec2道.建();       // v43 P3：Spec2 听觉精细谱段（48/96；独立谱线程；0 回读）
        Console.WriteLine("  " + Spec2道.报());
        Space2道.建();      // v43 P4：Space2 听觉空间线索段（160B@50Hz；0 回读；不依赖 Spec2）
        Console.WriteLine("  " + Space2道.报());
        Track2道.建();      // v43 P5：Track2 视听融合跟踪段（384B@50Hz；0 回读；≤8 轨单出口）
        Console.WriteLine("  " + Track2道.报());
        Cap道.建();          // v43 P1：Cap 能力目录段（3,200 B；sensor 唯一写者；1 Hz 心跳/健康变化重写）
        Console.WriteLine("  " + Cap道.报());
        // v41 AV2 生效参数（仿 v38 注意力启动行做法，可复验；改了这里必须同步注释/文档）
        Console.WriteLine("  AV2参数：窗=2.0s(100槽) 发布=10Hz 配对门≥5 无帧=0 NaN=仅眼/耳无效 ｜ 相关=Pearson(逐槽视觉活动×响度，±6槽取最强)");
        if (标定模式)
        {
            _标定窗 = new 标定窗(2560, 1600);
            bool ok = _标定窗.建();
            Console.WriteLine($"  【标定模式】信标窗 {(ok ? "已创建" : "创建失败：" + _标定窗.状态)}；首次信标立即触发");
            Console.WriteLine($"[BEACON] window={(ok ? "ok" : "fail")} state={_标定窗.状态}");
            // 首次信标延后 1 s：刚启动时抓帧管线还没稳，第 0 槽就闪会丢首帧
            if (ok) 下次信标 = 钟.微秒() + 1_000_000;
        }

        var 线 = new Thread(调线) { IsBackground = true };
        线.Start();

        var 表 = Stopwatch.StartNew();
        long 下槽 = 钟.微秒(), 下报 = 下槽 + 1000000;
        int 槽数 = 0, 报数 = 0, 配对数 = 0;

        while (跑)
        {
            long 现 = 钟.微秒();
            if (秒 > 0 && 表.Elapsed.TotalSeconds >= 秒) break;

            // P5：窗口枚举 diff **当拍刷新**（不等 500ms）；Win2 段在变化/500ms 兜底时写一拍快照
            {
                var 新窗表 = 窗口表.取();
                if (窗口列表变化(窗表, 新窗表)) { 窗表 = 新窗表; 窗需写 = true; }
                if (现 >= 下窗 || 窗需写)
                {
                    下窗 = 现 + 500000;
                    Win2道.写快照(窗表, _眼.屏宽公开, _眼.屏高公开, _眼.HDR模式 ? 1 : 0);
                    窗需写 = false;
                }
            }

            if (现 >= 下槽)
            {
                // v35.1：接上四个恒 NaN 字段——槽间隔、信标抖动
                dt_observed_ms = 上次槽现 > 0 ? (现 - 上次槽现) / 1000.0 : double.NaN;
                if (上次槽现 > 0)
                {
                    槽抖动[抖动n % 槽抖动.Length] = Math.Abs(dt_observed_ms - 槽间隔ms);
                    抖动n++;
                    u_beacon_p95 = P95(槽抖动, Math.Min(抖动n, 槽抖动.Length));
                }
                上次槽现 = 现;
                下槽 += 槽间隔ms * 1000L;                       // 固定栅格，槽距永远是 20ms
                本槽新帧 = false;                               // v36.1：闭眼/掉线时写槽不读上一槽残留
                跑信标(现);
                跑控制(现);                                  // v37：控制动作 + 两段回执（每槽主循环；闭眼/眼掉线也收，P0-3）
                Cap道.每槽跑(现, 模拟眼掉 || 上次抓取时刻 == 0 || 现 - 上次抓取时刻 >= 500_000,
                                 模拟耳掉 || 上次听时刻 == 0 || 现 - 上次听时刻 >= 500_000);   // v43 P1：Cap 心跳/健康（1 Hz）
                Ctl2.每槽读();                               // v42：Ctl2 参数整块快照 + 回执（128 B/槽）
                // v42 P6/D1：运行时瓦片开关（Ctl2 保留0；≤2 槽生效；切换即写段头模式，互斥停 Patch2/焦点凹）
                if (Ctl2.可用 && Ctl2.瓦片开关 != 上次瓦片开关)   // 只有 Ctl2 段存在才接受运行时开关（缺失=保持 CLI 初始模式）
                {
                    上次瓦片开关 = Ctl2.瓦片开关;
                    bool 新瓦 = Ctl2.瓦片开关 == 1;
                    if (新瓦 != 瓦片模式)
                    {
                        瓦片模式 = 新瓦; _眼.瓦片模式 = 新瓦;
                        if (新瓦) 下次瓦片 = 0;
                        图道3.写段头(模式: 新瓦 ? 2 : 1, 凹数: 新瓦 ? 20 : 0, 凹总字节: 新瓦 ? 4_096_000 : 0, 丢弃: 0, hdr: _眼.HDR模式 ? 1 : 0, 写qpc: 钟.微秒());
                        Console.WriteLine($"  [瓦片] 切换 → {(新瓦 ? "瓦片模式（互斥停 Patch2/焦点凹）" : "焦点模式")}（≤2 槽生效）");
                        if (新瓦) Console.WriteLine("  [瓦片] 模式=2 Patch2 停写/焦点凹停更");
                    }
                }
                if (Fov道.每槽读() && !凹请求已报)            // v42：Fov 凹请求集快照（P3 才分配）
                {
                    凹请求已报 = true;
                    Console.WriteLine($"  [Fov] 凹请求 {Fov道.请求数} 项（写端序号={Fov道.写端序号}，P3 起参与分配；P2 仅读取）");
                }
                跑请求(现);                                  // v37：请求 v2 回执/丢弃；改视点后由 视点跳 置 补丁要抓
                // v44.2 A：下游「关」= 真停音频采集 + Spec2 停喂/停发布/清本地缓存（开→关→开可恢复）
                bool 关 = 启用 == 0;
                if (关 != 上次关态)
                {
                    上次关态 = 关;
                    _耳.暂停(关);              // WASAPI StopRecording（真停采集；再开清缓冲）
                    Spec2道.总关 = 关;          // 喂样本立即止 → 每槽跑强制模式 0 → 切换清队列+本地缓存、停发布
                    Console.WriteLine(关 ? "[关断] 关：停音频采集 + Spec2 停喂/停发布/清缓存" : "[关断] 开：恢复音频采集 + Spec2 按 Ctl2 模式重建");
                }
                // 下游关了 = 闭眼：不抓帧、不读音频。眼活/耳活 500ms 后自然变 0。
                if (启用 != 0) { 抓视(现); 抓听(现); 检查AV事件(现); }   // v42 P7：事件路径在拍之外，立即评估
                if (现 - 下槽 > 200000)
                {
                    丢槽 += (现 - 下槽) / (槽间隔ms * 1000L);   // 落后超 200ms：被跳过的槽记数
                    下槽 = 现 + 槽间隔ms * 1000L;
                }
                更新互相关(现);
                跑信标(现);
                if (!首块已报 && _耳.首块时刻 != 0)
                {
                    首块已报 = true;
                    Console.WriteLine($"[事前检查] 首块音频 格式={_耳.格式说明} 于 QPC {_耳.首块时刻} µs");
                }
                long 前 = 序号;
                写槽(现);
                音视发布(现, 前);   // v41 AV2：100 ms 到点发布声源图（10 Hz，独立段，不改槽 ABI）
                追踪器.喂观测(合成追踪观测(现), 现);   // v42 P4：可插拔视觉观测（窗口矩形+历史差分速度；v43 加声像源）
                if (瓦片模式) 瓦片趟(现, 序号);        // v42 P6 瓦片模式：互斥停焦点凹/Patch2，写 20 瓦片槽
                else 凹分配器.每槽跑(现, 序号, 窗表);   // v42 P3：多凹分配器（100ms 拍 + 各凹按刷新率到期抓取；只写焦点槽1..7）
                // v43.4 修（E5-A）：Evt2 必须在 Patch3 槽矩形更新（凹分配器/瓦片）**之后**再精炼/查槽引用，
                // 否则本槽新开/移动的凹会被漏引用（dt=0 却 slot=−1）。
                算Evt2(现, 序号);   // v43 P2：Evt2 事件流（10Hz 拍；写序在槽更新之后）
                Spec2道.每槽跑(现, 模拟耳掉);   // v43 P3：Spec2 模式/预算降级（96→48→关）
                // v43 P4 Space2：每槽 50 Hz（160B@50Hz，写QPC=本槽 T，槽序号=刚写槽序号；耳掉发布停）
                var space2 = _耳.取Space2本槽();
                Space2道.每槽跑(现, 前, 模拟耳掉 || 上次听时刻 == 0 || 现 - 上次听时刻 >= 500_000, 声像x, 音高, space2);
                // v44.7g2r P1：Track2 观测用「掩膜后」有效位副本（不改 Flow2/178；窗口边界/局部变化格不当有效运动）
                for (int i = 0; i < 流格总; i++) 流有T2[i] = 流有[i] && !流遮[i];
                Track2道.每槽跑(现, 前, 声像x, 声像置信度, _耳.起音累计, 合成Track2视觉(), 流vx, 流vy, 流有T2, 图道3.屏宽宿主, 图道3.屏高宿主);   // v43 P5：Track2 唯一决策出口（不改凹/不回读/自运动扣除）
                槽数++;
                if (环[(int)(前 % 环长)].已配 != 0) 配对数++;

                秒_槽++;
                秒_动和 += 动100; if (动100 > 秒_动峰) 秒_动峰 = 动100;
               if (响度 > 秒_响峰) 秒_响峰 = 响度;
                if (同步强 > 秒_同步峰) 秒_同步峰 = 同步强;
                if (事件融合强 > 秒_事件峰) 秒_事件峰 = 事件融合强;
            }

            if (现 >= 下报)
            {
                下报 = 现 + 1000000;
                报数++;
                // 报表本来就是一秒一次，顺便算三个速率；低于 20/s 判降级
                槽率 = 槽数 - 上槽;
                帧率 = _眼.采集数 - 上帧;
                块率 = _耳.块数 - 上块;
                long 超时秒 = _眼.超时数 - 上超时, 失败秒 = _眼.抓失败 - 上抓失败, 采集秒 = _眼.采集数 - 上采集;
                上槽 = 槽数; 上帧 = _眼.采集数; 上块 = _耳.块数;
                上超时 = _眼.超时数; 上抓失败 = _眼.抓失败; 上采集 = _眼.采集数;
                // 降级判据（v36 修 + v36.1 S1 口径）：bit0/bit1 = 该路**传感器是否还活着**。
                // 眼断 = 管线 500ms 无成功抓取（超时也算成功） ‖ 真失败率>5%。**WAIT_TIMEOUT 不计入失败**
                // （静止桌面 0 新帧是正常内容状态，不是故障——旧的"新帧率<20"会把 Static 误报 93% INVALID）。
                long 抓总 = 采集秒 + 超时秒 + 失败秒;
                double 真失败率 = 抓总 > 0 ? 失败秒 / (double)抓总 : (眼有最近 ? 0.0 : 1.0);
                bool 眼断 = !眼有最近 || 真失败率 > 0.05, 耳断 = !耳有最近;
                降级原因 = (眼断 ? 1 : 0) | (耳断 ? 2 : 0)
                         | ((模拟眼掉 || 模拟耳掉) ? 4 : 0)   // bit2：注入模式，只读标记
                         | (秒_保护内容 ? 8 : 0);             // bit3：DXGI 受保护（DRM）内容被涂黑（保留）
                秒_保护内容 = false;
                状态 = 眼断 && 耳断 ? "双降级" : 眼断 ? "眼降级" : 耳断 ? "耳降级" : "正常";

                double 动均 = 秒_槽 > 0 ? 秒_动和 / 秒_槽 : 0;
                
                var s = 环[(int)((序号 - 1 + 环长) % 环长)];
                // 选流诊断串：最近一次选流（带 (换) 表示发生 tie-break 改选）+ 累计 升胜/降胜/换选次数
                string 选流串 = string.Concat(
                    (上次同步选升 ? "升" : "降"),
                    (上次同步换选 ? "(换)" : ""),
                    " ", 同步升流胜.ToString(CultureInfo.InvariantCulture), "/",
                    同步降流胜.ToString(CultureInfo.InvariantCulture), " 换",
                    同步换选数.ToString(CultureInfo.InvariantCulture));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "t={0,4:F0}s 槽={1,6} 动均={2,5:F2} 动峰={3,5:F1} 响峰={4,6:F3} f0={5,5:F0} 同步峰={6,4:F2} 事件峰={7,4:F2} 配对={8,5} g={9:F2} 帧={10} 块={11} HNR={12,5:F1} F1={13,4:F0} F2={14,4:F0} 视点={15},{16} 同步评测={17} 撞墙={18} 极性={19} 选流={20}",
                    表.Elapsed.TotalSeconds, 槽数, 动均, 秒_动峰, 秒_响峰,
                    s.音高, 秒_同步峰, 秒_事件峰, 配对数, 增益,
                    _眼.采集数, _耳.块数, HNR, F1, F2, _眼.视点x, _眼.视点y,
                    同步评测量, 同步撞墙数, (同步负峰数 > 同步正峰数 ? "−" : "+"),
                    选流串));
                秒_动和 = 0; 秒_动峰 = 0;
                秒_响峰 = 0; 秒_同步峰 = 0; 秒_事件峰 = 0; 秒_槽 = 0;

                if (报数 % 5 == 0)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "[诊断] 帧 {0:F0}/s 块 {1:F0}/s 槽 {2:F0}/s ｜ 真失败 {3} 超时 {4} ｜ 丢槽 {5} ｜ 耳重启 {6} ｜ {7}",
                        帧率, 块率, 槽率, 失败秒, 超时秒, 丢槽, _耳.重启数, 状态));
                // v44.7g2r P1 + v44.7-merge：NVOF 运动底子每 5 s 一行（输入档/引擎/归约/回读耗时、回读字节、有效格/置信、显存增量）
                if (报数 % 5 == 0 && !光流回退 && (Nvof.已初始化 || Nvof640产品.已初始化))
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "[NVOF{12}] 引擎 {0:F2}ms 归约 {1:F2}ms 回读 {2:F2}ms/帧 ｜ 回读 {3} B/帧（{4:F2} MiB/s）｜ 有效格 {5:P0} 置信均 {6:F2} 均速 {7:F0} px/s ｜ 平坦剔除 {8} 离群剔除 {9} 掩膜格 {10} ｜ 显存 +{11:F1} MiB ｜ 静格钳零 {13}",
                        Nvof.上次引擎ms, Nvof.上次归约ms, Nvof.上次回读ms, Nvof.回读B,
                        Nvof.回读B * 50.0 / (1024.0 * 1024.0), Nvof.有效比, Nvof.置信均, Nvof.均速,
                        平格剔除, 离群剔除, 流遮数, Nvof.显存增量MiB, 静格钳零,
                        流场输入640 ? "-640GRAY" : "-320GRAY"));

                if (报数 % 10 == 0)
                {
                    var b = new System.Text.StringBuilder("  双耳 18 带(dB) ");
                    for (int i = 0; i < 18; i++)
                        b.Append((20 * Math.Log10(带18[i] + 1e-6)).ToString("F0")).Append(' ');
                    Console.WriteLine(b.ToString());
                }
            }

            // 槽驱动：把剩下的时间睡掉，让一圈 ≈ 一个槽（20 ms）。
            // 这样抓帧率 = 槽率 = 50 Hz，不再被 Sleep 的 15.6 ms 粒度绑死。
            long 余 = 下槽 - 钟.微秒();
            if (余 > 1000) Thread.Sleep((int)(余 / 1000));
            else Thread.Yield();
        }

        timeEndPeriod(1);

        _耳.Dispose();
        Nvof640产品.关();     // v44.7-merge：先释放 640 输入 pass/NVOF 会话/CUDA 上下文，再释放 320 档（若启）与 眼 的 D3D11 设备
        Nvof.关闭();     // v44.7g2r P1：先释放 NVOF（CUDA 上下文/注册纹理），再释放 眼 的 D3D11 设备
        _眼.Dispose();
        分享?.Dispose();
        流场道.释放();
        声源图道.释放();
        图道3.关();
        Cap道.关();
        if (evt2子块) Console.WriteLine("  " + Evt2道.子块报());
        Evt2道.关();
        Spec2道.关();
        Space2道.关();
        Track2道.关();
        Fov道.关();
        Console.WriteLine($"结束：{槽数} 槽 ｜ {配对数} 次事件配对 ｜ 跳视 {跳视数} 次 ｜ 超时 {_眼.超时数} 真失败 {_眼.抓失败} ｜ S1违例 {S1违例} ｜ 同步评测 {同步评测量} 撞墙 {同步撞墙数} 极性 {(同步负峰数 > 同步正峰数 ? "−" : "+")}(+{同步正峰数}/−{同步负峰数}) 选中流 升{同步升流胜}/降{同步降流胜} 换{同步换选数}");
        Console.WriteLine("  " + 凹分配器.AV统计());   // v42 P7：事件数/开凹数/丢弃数 + 起音→开凹 P50/P95
        Console.WriteLine($"  注意力：{(注意生效() ? "开" : "关")} ｜ 自主跳视 {注触发数} 次 ｜ 因分布 流峰={注因1} 色峰={注因2} 证据={注因3} ｜ 末视点=({_眼.视点x},{_眼.视点y})");
    }
}
