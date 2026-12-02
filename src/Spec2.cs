using System;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace 感官;

/// <summary>
/// v43 P3：Spec2 听觉精细谱段 `Taixu.Sense.Spec2.&lt;路&gt;`（**128 B 头 + 200×528 B 环 = 105,728 B**，100 Hz）。
/// 依据 `v43-Spec2听觉精细谱方案-v2.md §1–§8`、`v43收敛设计 §3.3`、`口径统一 §2 #16`。
/// v43 只做 **48/96 带**（16/32/128 不实现；128 v44）。
/// 路径：WASAPI 回调只 `mono=(L+R)/2` 拷 480 样本进无锁环（不做 FFT）；独立谱线程每 ~10 ms：
///   1920(40ms Hann) + 补零 2048 FFT → ERB 带积分（ceil/ceil bin）→ dBFS RMS → 写帧/段头。
/// 诚实：空带 NaN（结构性，非静音）；段头三字段（空带数/唯一bin映射带数/Rayleigh独立估计/分辨带宽Hz）；
///   NaN 四态：静音 bit3 / 预热 bit4 / 耳掉 bit5 / 增益 bit6(v44)；参数版本+1→换代+1→清环（200 帧 seq=0）；
///   降级仅 96→48→关；0 GPU 回读；MMF 写 0.020–0.038 MiB/s。
/// 头 128 B：+0 'SPC2'=0x32435053 / +4 u16 版本1 / +6 u16 头长128 / +8 FFT点数2048 / +12 帧移ms10 /
///   +16 窗长ms40 / +20 环长200 / +24 帧字节528 / +28 采样率48000 / +32 间隔码(0ERB) / +36 电平码(低8=0 dBFS RMS,高8=增益版本) /
///   +40 bin取整码(=1 ceil/ceil) / +44 头校验 FNV1a([0..44)) / +48 最新帧序号 / +56 写QPC / +64 音频样本计数 /
///   +72 头seq(奇=写中) / +76 当前模式 / +80 频段lo / +84 频段hi / +88 参数版本 / +92 换代计数 /
///   +96 空带数 / +100 唯一bin映射带数 / +104 Rayleigh独立估计 / +108 分辨带宽Hz / +112 触发状态 /
///   +116 保持剩余ms / +120 触发计数 / +124 降级计数。
/// 帧 528 B：+0 i64 seq(奇写中) / +8 u16 带数 / +10 u16 旗标 / +12 i32 参数版本 / +16..527 128×f32（前 N 有效）。
/// </summary>
public static class Spec2道
{
    public static string 名 = "Taixu.Sense.Spec2.0";
    public const uint 魔数 = 0x32435053;      // 'SPC2
    public const int 版本 = 1, 头长 = 128, 环长 = 200, 帧长 = 528, FFT点 = 2048, 窗样本 = 1920, 跳样本 = 480, 采样率 = 48000;
    public static readonly int 块长 = 头长 + 环长 * 帧长;   // 105,728
    /// <summary>布局哈希 = FNV1a32(段布局描述串)，构建期常量；Cap 目录登记用（只读、不自引用）。</summary>
    public const uint 布局哈希 = 0xC2680794;
    const int 环样本 = 4096;
    static MemoryMappedFile? _mmf;
    static MemoryMappedViewAccessor? _va;
    static string? _坏因;
    public static bool 可写 => _va != null;
    public static string? 坏因 => _坏因;

    // 当前生效模式/参数（谱线程读，主线程经 volatile 下发）
    static volatile int _模式;            // 0/48/96
    static volatile int _参数版本, _换代;
    static volatile bool _存活, _耳坏;
    // ---- v44.2 A/C：关断与断流/旧谱防护 ----
    static volatile bool _总关;              // A：下游「关」→ 强制请求模式 0、停喂、停发布
    static volatile int _缓存代;             // C：切档代，谱线程据此清本地上帧缓存
    static long _最后喂QPC;                  // C：>50 ms 无喂样本 → 真断流（NaN+bit5）
    static long _断流帧数;
    public static bool 总关 { get => _总关; set => _总关 = value; }
    public static long 断流帧计数 => Interlocked.Read(ref _断流帧数);
    static long _音频样本计数;
    static long _最新帧号;
    static long _写QPC;
    static long _头seq;
    static long _上次写QPC, _下次头;
    static int _降级计数;   // S8/S7 诊断（段头 +124：预算驱动降级切换次数，v43.6 起真计数）
    static int _空带数, _唯一带数, _Rayleigh, _分辨Hz;
    public static int 模式 => _模式;
    public static int 参数版本 => _参数版本;
    public static int 换代 => _换代;
    public static long 最新帧号 => _最新帧号;
    public static long 写QPC => _写QPC;
    public static int 空带数 => _空带数;
    public static int 唯一带数 => _唯一带数;
    public static int Rayleigh => _Rayleigh;
    public static int 分辨Hz => _分辨Hz;

    // 单声道无锁环（音频线程写，谱线程读）
    static readonly float[] _环 = new float[环样本];
    static long _写样本;      // 总写入样本数（Volatile）
    static long _谱已处理;

    // v43.9：帧队列（谱线程：每 hop 算一帧入队；发布按 10 ms 定拍出队 → 稳定 100 Hz）
    const int 队长 = 16;
    static readonly float[][] _队带 = new float[队长][];
    static readonly int[] _队旗 = new int[队长], _队模 = new int[队长], _队版 = new int[队长];
    static int _队头, _队尾, _队数;
    static readonly object _队锁 = new object();
    static readonly float[] _算带 = new float[128];
    static long _丢帧数, _保持帧数;
    public static long 丢帧计数 => Interlocked.Read(ref _丢帧数);
    public static long 保持帧计数 => Interlocked.Read(ref _保持帧数);

    // FFT/窗静态（谱线程专用）
    static readonly double[] _汉宁 = new double[窗样本];
    static readonly double[] _re = new double[FFT点], _im = new double[FFT点];
    static double _窗功率;
    static readonly int[] _带k0 = new int[129], _带k1 = new int[129];
    static readonly double[] _带中心 = new double[129];

    public static void 建()
    {
        if (_va != null || _坏因 != null) return;
        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(名, 块长);
            _va = _mmf.CreateViewAccessor(0, 块长);
            var h = new byte[头长];
            _va.ReadArray(0, h, 0, 头长);
            uint m = BitConverter.ToUInt32(h, 0);
            if (m != 0 && (m != 魔数 || BitConverter.ToUInt16(h, 4) != 版本 || BitConverter.ToInt32(h, 24) != 帧长))
            {
                _坏因 = $"旧段不兼容（魔数 0x{m:X8}/版本 {BitConverter.ToUInt16(h, 4)}）→ 停用 Spec2，采集继续";
                Console.WriteLine("  [Spec2] " + _坏因);
                _va.Dispose(); _mmf.Dispose(); _va = null; _mmf = null;
                return;
            }
            清环();
            写静态头();
            _存活 = true;
            new Thread(谱线程) { IsBackground = true, Priority = ThreadPriority.Normal, Name = "Spec2谱" }.Start();
        }
        catch (Exception e)
        {
            _坏因 = e.GetType().Name + " " + e.Message;
            Console.WriteLine("  [Spec2] 不可用（" + _坏因 + "）→ 采集继续");
            _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null;
            return;
        }
    }

    public static void 关() { _存活 = false; Thread.Sleep(20); _va?.Dispose(); _mmf?.Dispose(); _va = null; _mmf = null; }

    /// <summary>WASAPI 回调调用：只做 mono 下混拷贝（480 样本），不跑 FFT（S12 不扰动采集时基）。</summary>
    public static void 喂样本(float[] l, float[] r)
    {
        if (_va == null || _模式 == 0 || _总关) return;
        int n = Math.Min(跳样本, Math.Min(l.Length, r.Length));
        long w = Volatile.Read(ref _写样本);
        for (int i = 0; i < n; i++)
        {
            int k = (int)((w + i) % 环样本);
            _环[k] = (l[i] + r[i]) * 0.5f;
        }
        Interlocked.Add(ref _音频样本计数, n);
        Volatile.Write(ref _写样本, w + n);
        Volatile.Write(ref _最后喂QPC, 钟.微秒());   // v44.2 C：断流判定（真实/模拟同判定）
    }

    /// <summary>主线程每槽：从 Ctl2 听觉区取模式/预算/频段，做 96→48→关 降级与参数切换（≤4 帧生效）。</summary>
    public static void 每槽跑(long 现, bool 耳坏)
    {
        _耳坏 = 耳坏;
        if (_va == null) return;
        int 请求 = _总关 ? 0 : Ctl2.听_谱模式;
        if (请求 != 0 && 请求 != 48 && 请求 != 96) 请求 = 0;   // v43 只 48/96（Ctl2 非法值已 clamp 0 并置拒位 bit2）
        int 预算 = Math.Clamp(Ctl2.听_预算KB, 1, 200);
        int 模式 = 请求;
        int 降级 = 0;
        if (模式 == 96 && 预算 < 40) { 模式 = 48; 降级 = 1; }
        if (模式 == 48 && 预算 < 21) { 模式 = 0; 降级 = 1; }
        if (模式 != _模式)
        {
            string 原因;
            if (降级 == 1) 原因 = "预算降级";
            else if (请求 == 0 && (Ctl2.拒位 & 2) != 0) 原因 = "非法clamp";
            else if (请求 == 0) 原因 = "关断";
            else 原因 = "手动";
            if (降级 == 1) _降级计数++;   // S8：+124 只对预算驱动的真实降级切换计数（切换内写静态头 当拍落盘）
            切换(模式, 原因);
        }
        if (现 >= _下次头) { 写静态头(); _下次头 = 现 + 1_000_000; }   // 段头 1 Hz 心跳（S8 预算）
    }

    /// <summary>v43.6：模式/参数版本/换代 的唯一出口——每次变化恰好一行切换日志（QPC 与段头 写QPC 同源），
    /// 参数版本+1 / 换代+1 后写段头与环；日志带 旧QPC/新QPC/延迟µs 供 S7 计时。只加日志/计数，不动谱计算。</summary>
    static void 切换(int 新模式, string 原因)
    {
        if (新模式 == _模式) return;
        int 旧 = _模式;
        long 旧QPC = 钟.微秒();   // 与段头 写QPC 同一钟
        _模式 = 新模式;
        _参数版本++; _换代++;
        // v43.9：参数切换清空帧队列 + 把"已处理"对齐当前写样本，避免旧 hop 回放
        lock (_队锁) { _队头 = _队尾 = _队数 = 0; }
        _谱已处理 = Volatile.Read(ref _写样本);
        Interlocked.Increment(ref _缓存代);                    // v44.2 C：谱线程清 上带/上旗/有上帧
        Volatile.Write(ref _最后喂QPC, 钟.微秒());              // 切档后重新计时，避免误判断流
        if (新模式 == 0)
        {
            if (可写) { var 帧 = new float[128]; for (int i = 0; i < 128; i++) 帧[i] = float.NaN; 写帧(帧, 0, 0, 1); }
            写静态头();   // 降级计数/参数版本/换代 随切换当拍落盘
        }
        else
        {
            算带映射(新模式);
            清环();
            写静态头();
            写动态头(0);
        }
        long 新QPC = 钟.微秒();
        Console.WriteLine($"[Spec2] 切换 模式 {旧}→{新模式} 参数版本={_参数版本} 换代={_换代} 原因={原因} 旧QPC={旧QPC} 新QPC={新QPC} 延迟={新QPC - 旧QPC}µs");
    }

    // ---------- 带映射（ERB，ceil/ceil） ----------
    static double Erb(double f) => 21.4 * Math.Log10(1.0 + 4.37 * f / 1000.0);
    static double Erb反(double e) => (Math.Pow(10.0, e / 21.4) - 1.0) * 1000.0 / 4.37;

    static void 算带映射(int n)
    {
        for (int i = 0; i < _汉宁.Length; i++) _汉宁[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (_汉宁.Length - 1)));
        double 功率 = 0; for (int i = 0; i < _汉宁.Length; i++) 功率 += _汉宁[i] * _汉宁[i];
        _窗功率 = 功率;
        const double fLo = 80, fHi = 16000, Δb = 48000.0 / 2048.0;
        double eLo = Erb(fLo), eHi = Erb(fHi);
        var 有效 = new System.Collections.Generic.HashSet<long>();
        int 空 = 0;
        for (int i = 0; i <= n; i++)
        {
            double f = Erb反(eLo + (eHi - eLo) * i / n);
            if (i < n) _带中心[i] = f;
            if (i < n)
            {
                int k0 = (int)Math.Ceiling(f / Δb), k1 = (int)Math.Ceiling(Erb反(eLo + (eHi - eLo) * (i + 1) / n) / Δb);
                k0 = Math.Clamp(k0, 0, 1024); k1 = Math.Clamp(k1, 0, 1024);
                _带k0[i] = k0; _带k1[i] = k1;
                if (k1 <= k0) 空++;
                else 有效.Add(((long)k0 << 20) | k1);
            }
        }
        _空带数 = 空;
        _唯一带数 = 有效.Count;
        double Δe = (eHi - eLo) / n, Δfres = 1.5 / 0.040;   // 37.5 Hz
        _分辨Hz = (int)Math.Round(Δfres);
        double f星 = (Δfres / Δe - 24.6) / 0.1076;
        _Rayleigh = (int)Math.Round((eHi - Erb(f星)) / Δe + (f星 - fLo) / Δfres);
    }

    // ---------- FFT ----------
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
            double ang = -2 * Math.PI / len, wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    double nr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = nr;
                }
            }
        }
    }

    // ---------- 谱线程（v43.9：每 hop 一帧入队 + 10 ms 定拍发布 → 稳定 100 Hz） ----------
    // 旧版每循环只处理 1 个 hop 并把"已处理"推进到最新样本 → 丢 hop、写帧节奏=音频回调节奏
    // （验收实测播放 64.78 Hz / 静音 19.45 Hz）。新版：待处理 hop 全部算帧入队（每 hop 恰好一帧），
    // 发布端按 10 ms 墙钟定拍出队写段；队列空且音频块迟到 >22 ms 时 sample-hold 上一帧（不改带值/旗标，
    // 正常环回 ~60 ms 块/6~8 hop 不触发）；静音期同样 100 Hz 写静音帧（bit3），不停更。
    static void 谱线程()
    {
        long 下帧 = 钟.微秒();
        long 上次发布 = 0;
        bool 有上帧 = false;
        var 上带 = new float[128];
        var 发带 = new float[128];
        int 上旗 = 0, 上模 = 0, 上版 = 0;
        int 缓存代 = _缓存代;
        while (_存活 && _va != null)
        {
            int 模式 = _模式;
            if (模式 == 0)
            {
                lock (_队锁) { _队头 = _队尾 = _队数 = 0; }
                有上帧 = false;                                  // v44.2 A：关档清本地缓存，停发布
                Volatile.Write(ref _谱已处理, Volatile.Read(ref _写样本));
                下帧 = 钟.微秒() + 10_000;
                Thread.Sleep(5);
                continue;
            }
            // v44.2 C：切档代变化 → 清本地上帧缓存（旧谱不得按新参数版本发布）
            if (缓存代 != _缓存代) { 有上帧 = false; 缓存代 = _缓存代; }
            // 1) 计算：所有待处理 hop 各算一帧入队（不丢 hop）
            long w = Volatile.Read(ref _写样本);
            long 已 = Volatile.Read(ref _谱已处理);
            while (w - 已 >= 跳样本)
            {
                已 += 跳样本;
                算帧并入队(已, 模式);
            }
            Volatile.Write(ref _谱已处理, 已);

            // 2) 发布：10 ms 定拍
            long 现 = 钟.微秒();
            if (现 < 下帧)
            {
                int 睡 = (int)((下帧 - 现) / 1000);
                if (睡 < 0) 睡 = 0; if (睡 > 2) 睡 = 2;
                if (睡 == 0) Thread.Yield(); else Thread.Sleep(睡);
                continue;
            }
            // v44.2 C：断流（真实 >50 ms 无喂样本）→ 与模拟耳掉同一判定：发布 NaN 帧 + bit5，绝不把旧谱按新版本发布
            bool 断流 = _最后喂QPC > 0 && (现 - Volatile.Read(ref _最后喂QPC)) > 50_000;
            if (断流)
            {
                lock (_队锁) { _队头 = _队尾 = _队数 = 0; }
                有上帧 = false;
                for (int b = 0; b < 模式; b++) 发带[b] = float.NaN;
                写帧(发带, 模式, 1 << 5, 0);
                Interlocked.Increment(ref _断流帧数);
                上次发布 = 现;
                下帧 += 10_000;
                if (下帧 < 现 - 20_000) 下帧 = 现 + 10_000;
                continue;
            }
            bool 有 = false; int 出旗 = 0, 出模 = 0, 出版 = 0;
            lock (_队锁)
            {
                if (_队数 > 0)
                {
                    int 头 = _队头;
                    Array.Copy(_队带[头], 发带, 128);
                    出旗 = _队旗[头]; 出模 = _队模[头]; 出版 = _队版[头];
                    _队头 = (头 + 1) % 队长; _队数--;
                    有 = true;
                }
            }
            if (有 && 出版 == _参数版本)
            {
                写帧(发带, 出模, 出旗, 0);
                Array.Copy(发带, 上带, 128);
                上旗 = 出旗; 上模 = 出模; 上版 = 出版; 有上帧 = true;
                上次发布 = 现;
                下帧 += 10_000;                       // 固定 10 ms 栅格（不因迟到累积漂移）
                if (下帧 < 现 - 20_000) 下帧 = 现 + 10_000;
            }
            else if (有)
            {
                // 参数版本已变（切换）：丢弃旧帧，不推进节拍
                下帧 = 现 + 10_000;
            }
            else if (有上帧 && 上版 == _参数版本 && 上模 == 模式 && 现 - 上次发布 < 13_000)
            {
                // 队列空但音频块还没到：等最多 ~3 ms（10→13 ms），保持 100 Hz 节拍
                Thread.Sleep(1);
            }
            else if (有上帧 && 上版 == _参数版本 && 上模 == 模式)
            {
                // 音频块迟到（>13 ms 无新 hop）：sample-hold 上一帧（不改带值/旗标；不伪造新测量）
                写帧(上带, 上模, 上旗, 0);
                Interlocked.Increment(ref _保持帧数);
                上次发布 = 现;
                下帧 += 10_000;
                if (下帧 < 现 - 20_000) 下帧 = 现 + 10_000;
            }
            else if (有上帧)
            {
                // v44.2 C：旧参数版本/旧模式缓存 → 丢弃，不得按当前版本发布
                有上帧 = false;
                Thread.Sleep(1);
            }
            else if (!有上帧 && 现 - 上次发布 > 200_000)
            {
                // 尚无任何帧（预热前/音频未到）：等数据，不伪造
                Thread.Sleep(1);
                下帧 = 现 + 1_000;
            }
            else
            {
                // 队列空且尚未到发布点：等数据
                Thread.Sleep(1);
            }
        }
    }

    /// <summary>把一个 10 ms hop（窗口末尾=帧末样本）算成一帧并入队。只谱线程调用（_re/_im/_算带 独占）。</summary>
    static void 算帧并入队(long 帧末, int 模式)
    {
        var 带 = _算带;
        int 旗 = 0;
        long 总样本 = Interlocked.Read(ref _音频样本计数);
        if (总样本 < 窗样本 || 帧末 < 窗样本)   // 预热：首个窗样本未到 / 该 hop 窗口尚未成形（防负索引）
        {
            for (int i = 0; i < 128; i++) 带[i] = float.NaN;
            旗 |= 1 << 4;   // 预热
        }
        else
        {
            long 起 = 帧末 - 窗样本;
            for (int i = 0; i < 窗样本; i++) _re[i] = _环[(int)((起 + i) % 环样本)] * _汉宁[i];
            for (int i = 窗样本; i < FFT点; i++) _re[i] = 0;
            Array.Clear(_im, 0, FFT点);
            FFT(_re, _im);
            // 静音检测（窗 RMS；数字静音→NaN+bit3）
            double 能量 = 0;
            for (int i = 0; i < 窗样本; i++) { double v = _环[(int)((起 + i) % 环样本)]; 能量 += v * v; }
            bool 静音 = Math.Sqrt(能量 / 窗样本) < 1e-4;
            for (int b = 0; b < 128; b++)
            {
                if (b >= 模式) { 带[b] = float.NaN; continue; }
                int k0 = _带k0[b], k1 = _带k1[b];
                if (k1 <= k0 || 静音) { 带[b] = float.NaN; continue; }
                double 和 = 0;
                for (int k = k0; k < k1 && k < FFT点; k++) 和 += _re[k] * _re[k] + _im[k] * _im[k];
                double rms = Math.Sqrt(2.0 * 和 / ((double)窗样本 * _窗功率));
                double db = 20.0 * Math.Log10(Math.Max(rms, 1e-12));
                带[b] = float.IsFinite((float)db) ? (float)db : float.NaN;
            }
            if (静音) 旗 |= 1 << 3;
        }
        if (_耳坏) { 旗 |= 1 << 5; for (int i = 0; i < 128; i++) 带[i] = float.NaN; }
        lock (_队锁)
        {
            if (_队数 >= 队长) { _队头 = (_队头 + 1) % 队长; _队数--; Interlocked.Increment(ref _丢帧数); }
            int 槽 = _队尾;
            if (_队带[槽] == null) _队带[槽] = new float[128];
            Array.Copy(带, _队带[槽], 128);
            _队旗[槽] = 旗; _队模[槽] = 模式; _队版[槽] = _参数版本;
            _队尾 = (槽 + 1) % 队长; _队数++;
        }
    }

    // ---------- 写段 ----------
    static void 清环()
    {
        if (_va == null) return;
        // 初始化：每帧 seq=0、帧头清零、带值 NaN（尾部 NaN 保留给 N<128 的带；运行期只写 16+4N 字节）
        var z = new byte[帧长];
        for (int b = 0; b < 128; b++) BitConverter.GetBytes(float.NaN).CopyTo(z, 16 + b * 4);
        BitConverter.GetBytes(_参数版本).CopyTo(z, 12);
        for (int i = 0; i < 环长; i++) _va.WriteArray(头长 + i * 帧长, z, 0, 帧长);
    }

    static uint 头FNV(byte[] h)
    {
        uint f = 2166136261;
        for (int i = 0; i < 44; i++) { f ^= h[i]; f *= 16777619; }
        return f;
    }

    static void 写静态头()
    {
        if (_va == null) return;
        // v43.7 修（头 seqlock 真语义）：+72 头seq 奇=写中/偶=可读；此前 1 Hz 写入时直接写 _头seq 的任意奇偶，
        // 读者按"奇=写中"可能在整个心跳周期内跳过采样。现改为 奇→写 128 B→偶（每次仅 2×4 B）。
        _头seq |= 1L;
        _va.Write(72, (int)_头seq);
        Thread.MemoryBarrier();
        var h = new byte[头长];
        BitConverter.GetBytes(魔数).CopyTo(h, 0);
        BitConverter.GetBytes((ushort)版本).CopyTo(h, 4);
        BitConverter.GetBytes((ushort)头长).CopyTo(h, 6);
        BitConverter.GetBytes(FFT点).CopyTo(h, 8);
        BitConverter.GetBytes(10).CopyTo(h, 12);
        BitConverter.GetBytes(40).CopyTo(h, 16);
        BitConverter.GetBytes(环长).CopyTo(h, 20);
        BitConverter.GetBytes(帧长).CopyTo(h, 24);
        BitConverter.GetBytes(采样率).CopyTo(h, 28);
        BitConverter.GetBytes(0).CopyTo(h, 32);   // 间隔码 ERB
        BitConverter.GetBytes(0).CopyTo(h, 36);   // 电平码：低8=0 dBFS RMS；高8=增益版本0关
        BitConverter.GetBytes(1).CopyTo(h, 40);   // bin 取整码 ceil/ceil
        BitConverter.GetBytes((int)头FNV(h)).CopyTo(h, 44);
        BitConverter.GetBytes(_最新帧号).CopyTo(h, 48);
        BitConverter.GetBytes(_写QPC).CopyTo(h, 56);
        BitConverter.GetBytes(Interlocked.Read(ref _音频样本计数)).CopyTo(h, 64);
        BitConverter.GetBytes((int)_头seq).CopyTo(h, 72);
        BitConverter.GetBytes(_模式).CopyTo(h, 76);
        BitConverter.GetBytes(80).CopyTo(h, 80);
        BitConverter.GetBytes(16000).CopyTo(h, 84);
        BitConverter.GetBytes(_参数版本).CopyTo(h, 88);
        BitConverter.GetBytes(_换代).CopyTo(h, 92);
        BitConverter.GetBytes(_空带数).CopyTo(h, 96);
        BitConverter.GetBytes(_唯一带数).CopyTo(h, 100);
        BitConverter.GetBytes(_Rayleigh).CopyTo(h, 104);
        BitConverter.GetBytes(_分辨Hz).CopyTo(h, 108);
        BitConverter.GetBytes(0).CopyTo(h, 112);
        BitConverter.GetBytes(0).CopyTo(h, 116);
        BitConverter.GetBytes(0).CopyTo(h, 120);   // 触发计数：自动触发未实现（v43 P5 后接）→ 如实恒 0，不造假
        BitConverter.GetBytes(_降级计数).CopyTo(h, 124);   // v43.6 修：此前被紧随的 0 覆盖 → S8 段头恒 0
        _va.WriteArray(0, h, 0, 头长);
        Thread.MemoryBarrier();
        _头seq++;
        _va.Write(72, (int)_头seq);
    }

    /// <summary>帧写入：seq 奇→帧头余 8B + 4N 带值→seq 偶。**写 16+4N 字节/帧**（尾部 NaN 由清环预置），
    /// 序列尾再写段头 +48 最新帧号 / +56 写QPC（各 8 B 对齐单写，x64 原子）——保证"按时间读最新帧"与环快照同语义、
    /// 不再滞后 1 Hz 心跳；实测预算 96=41,600 B/s、48=22,400 B/s，均在设计 40,000/20,800 ±10% 内。</summary>
    static void 写帧(float[] 带值, int 模式, int 旗标, int 保留)
    {
        if (_va == null) return;
        long 帧号 = ++_最新帧号;
        long seq = 帧号 * 2 + 1;   // 奇
        int 槽 = (int)(帧号 % 环长);
        int 基 = 头长 + 槽 * 帧长;
        var sb = new byte[8]; BitConverter.GetBytes(seq).CopyTo(sb, 0);
        _va.WriteArray(基, sb, 0, 8);                    // seq 奇（8B）
        var pb = new byte[8 + 模式 * 4];
        BitConverter.GetBytes((ushort)模式).CopyTo(pb, 0);
        BitConverter.GetBytes((ushort)旗标).CopyTo(pb, 2);
        BitConverter.GetBytes(_参数版本).CopyTo(pb, 4);
        for (int b = 0; b < 模式; b++) BitConverter.GetBytes(带值[b]).CopyTo(pb, 8 + b * 4);
        _va.WriteArray(基 + 8, pb, 0, pb.Length);        // 带数/旗标/版本 + N×f32
        Thread.MemoryBarrier();
        BitConverter.GetBytes(seq + 1).CopyTo(sb, 0);
        _va.WriteArray(基, sb, 0, 8);                    // seq 偶（可读）
        _写QPC = 钟.微秒();
        // v43.7 修：段头 +48 最新帧号 / +56 写QPC 每帧发布（此前只在 1 Hz 心跳/切换更新，读者"按时间读最新帧"
        // 最多滞后 1 s，在回放开始/静音边界会读到旧静音帧，与环快照不一致）。i64 对齐单写，x64 原子。
        _va.Write(48, 帧号);
        _va.Write(56, _写QPC);
    }

    static void 写动态头(long 现)
    {
        if (_va == null) return;
        var h = new byte[头长];
        _va.ReadArray(0, h, 0, 头长);
        BitConverter.GetBytes(_模式).CopyTo(h, 76);
        BitConverter.GetBytes(_参数版本).CopyTo(h, 88);
        BitConverter.GetBytes(_换代).CopyTo(h, 92);
        BitConverter.GetBytes(_空带数).CopyTo(h, 96);
        BitConverter.GetBytes(_唯一带数).CopyTo(h, 100);
        BitConverter.GetBytes(_Rayleigh).CopyTo(h, 104);
        BitConverter.GetBytes(_分辨Hz).CopyTo(h, 108);
        _va.WriteArray(0, h, 0, 头长);
    }

    // ================= v43.10 谱读 CLI（只读；不改采集/谱算法/写端） =================

    /// <summary>ceil/ceil 带映射（只读侧复算；与 算带映射 同一 ERB 公式，不改实例状态）。</summary>
    static void 算映射(int n, int[] k0s, int[] k1s, double[] 中心)
    {
        const double fLo = 80, fHi = 16000, Δb = 48000.0 / 2048.0;
        double eLo = Erb(fLo), eHi = Erb(fHi);
        for (int i = 0; i < n; i++)
        {
            中心[i] = Erb反(eLo + (eHi - eLo) * i / n);
            int k0 = (int)Math.Ceiling(中心[i] / Δb);
            int k1 = (int)Math.Ceiling(Erb反(eLo + (eHi - eLo) * (i + 1) / n) / Δb);
            k0s[i] = Math.Clamp(k0, 0, 1024);
            k1s[i] = Math.Clamp(k1, 0, 1024);
        }
    }

    /// <summary>`感官 谱读 [秒=2] [--映射] [--路=N]`：读段头（+72 头seq 双读 + FNV[0..44)）+ 最近 N 秒帧（帧 +0 seq 双读，参数版本须一致）。
    /// 返回 0=成功；4=段不存在/ABI 不符/头读取失败。普通模式按帧号升序输出；--映射 输出 128 行 kmap（N 之外=OUT_OF_MODE）。</summary>
    public static int 读打印(int 秒, bool 映射)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }
        if (秒 < 1) 秒 = 1;
        if (秒 > 2) 秒 = 2;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? va = null;
        try
        {
            try { mmf = MemoryMappedFile.OpenExisting(名, MemoryMappedFileRights.Read); }
            catch (FileNotFoundException) { Console.WriteLine($"# 谱读 段不存在：{名}（exit 4）"); return 4; }
            catch (Exception e) { Console.WriteLine($"# 谱读 段打开失败：{名} {e.GetType().Name} {e.Message}（exit 4）"); return 4; }
            va = mmf.CreateViewAccessor(0, 块长, MemoryMappedFileAccess.Read);
            var h = new byte[头长];
            int 撕裂 = 0;
            bool 头好 = false; bool 校验好 = false; uint 头校验 = 0;
            for (int try2 = 0; try2 < 3 && !头好; try2++)
            {
                int s1 = va.ReadInt32(72);
                if ((s1 & 1) != 0) { 撕裂++; Thread.Sleep(2); continue; }
                va.ReadArray(0, h, 0, 头长);
                int s2 = va.ReadInt32(72);
                if (s1 != s2) { 撕裂++; Thread.Sleep(2); continue; }
                uint m = BitConverter.ToUInt32(h, 0);
                int 读帧长 = BitConverter.ToInt32(h, 24);
                if (m != 魔数 || BitConverter.ToUInt16(h, 4) != 版本 || BitConverter.ToUInt16(h, 6) != 头长 || 读帧长 != 帧长)
                {
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "# 谱读 ABI 不符 段={0} 魔数=0x{1:X8} 版本={2} 头长={3} 帧字节={4}（exit 4）", 名, m, BitConverter.ToUInt16(h, 4), BitConverter.ToUInt16(h, 6), 读帧长));
                    return 4;
                }
                头校验 = BitConverter.ToUInt32(h, 44);
                校验好 = 头FNV(h) == 头校验;
                if (!校验好) { 撕裂++; continue; }
                头好 = true;
            }
            if (!头好) { Console.WriteLine($"# 谱读 头 seqlock/FNV 读取失败（撕裂重试 {撕裂}）→ exit 4"); return 4; }
            long 最新帧 = BitConverter.ToInt64(h, 48);
            long 头写QPC = BitConverter.ToInt64(h, 56);
            long 样本计数 = BitConverter.ToInt64(h, 64);
            int 模式 = BitConverter.ToInt32(h, 76);
            int 频段lo = BitConverter.ToInt32(h, 80), 频段hi = BitConverter.ToInt32(h, 84);
            int 参数版本 = BitConverter.ToInt32(h, 88), 换代 = BitConverter.ToInt32(h, 92);
            int 空带 = BitConverter.ToInt32(h, 96), 唯一 = BitConverter.ToInt32(h, 100);
            int 瑞利 = BitConverter.ToInt32(h, 104), 分辨 = BitConverter.ToInt32(h, 108);
            int 降级 = BitConverter.ToInt32(h, 124);
            int 带数 = 模式 == 48 ? 48 : (模式 == 96 ? 96 : 0);
            var inv = CultureInfo.InvariantCulture;
            if (映射)
            {
                int n = 带数 > 0 ? 带数 : 96;
                var k0s = new int[128]; var k1s = new int[128]; var 中心 = new double[128];
                算映射(n, k0s, k1s, 中心);
                Console.WriteLine(string.Format(inv,
                    "# 映射 段={0} 模式={1} 带数={2}{3} 规则=ceil/ceil 频段={4}-{5}Hz FFT={6} 帧移=10ms 窗长=40ms 采样率={7}",
                    名, 模式, n, 带数 == 0 ? "（模式=0：映射未生效，按 96 带公式预览）" : "", 频段lo, 频段hi, FFT点, 采样率));
                Console.WriteLine("带号,k0,k1,中心Hz,BWHz,空带");
                for (int b = 0; b < 128; b++)
                {
                    if (b < n)
                    {
                        double bw = (k1s[b] - k0s[b]) * (采样率 / (double)FFT点);
                        Console.WriteLine(string.Format(inv, "{0},{1},{2},{3:F1},{4:F1},{5}", b, k0s[b], k1s[b], 中心[b], bw, k1s[b] <= k0s[b] ? 1 : 0));
                    }
                    else Console.WriteLine(string.Format(inv, "{0},0,0,NaN,NaN,OUT_OF_MODE", b));
                }
                return 0;
            }
            Console.WriteLine(string.Format(inv,
                "# 谱读 段={0} 发布号={1} 写QPC={2} 参数版本={3} 换代={4} 模式={5} 带数={6} 帧移=10ms 窗长=40ms 环={7} 采样率={8} 空带={9} 唯一bin={10} Rayleigh={11} 分辨Hz={12} FNV={13} 头撕裂重试={14} 样本计数={15} 降级={16}",
                名, 最新帧, 头写QPC, 参数版本, 换代, 模式, 带数, 环长, 采样率, 空带, 唯一, 瑞利, 分辨, 校验好 ? "ok" : "bad", 撕裂, 样本计数, 降级));
            Console.WriteLine(string.Format(inv,
                "# 逐帧写QPC=段头写QPC−(最新帧号−帧号)×10000µs（100Hz 栅格推算）；NaN=空带/静音/预热；列=带0..带{0}",
                Math.Max(0, 带数 - 1)));
            var 表头 = new System.Text.StringBuilder("帧号,seq,参数版本,带数,旗标,写QPC");
            for (int b = 0; b < 带数; b++) 表头.Append(",带").Append(b);
            Console.WriteLine(表头.ToString());
            if (最新帧 < 1) return 0;
            int 要 = Math.Min(环长, 秒 * 100);
            long 起 = Math.Max(1, 最新帧 - 要 + 1);
            var 帧头 = new byte[8];
            var 带字节 = new byte[512];
            long 缺帧 = 0, 缺首 = 0, 缺尾 = 0;
            for (long fn = 起; fn <= 最新帧; fn++)
            {
                int 槽 = (int)(fn % 环长);
                int 基 = 头长 + 槽 * 帧长;
                bool 好 = false; long seq = 0; int 带数帧 = 0, 旗 = 0, 版帧 = 0, 有效带 = 0;
                long 期望seq = fn * 2 + 2;   // v44.2 D：帧号→期望 seq（写帧 seq = 帧号×2+1 奇→+2 偶）
                for (int try2 = 0; try2 < 3 && !好; try2++)
                {
                    long s1 = va.ReadInt64(基);
                    if ((s1 & 1L) != 0 || s1 < 2) break;
                    if (s1 != 期望seq) { 缺帧++; if (缺首 == 0) 缺首 = fn; 缺尾 = fn; break; }   // 槽已被复用/错帧：跳过不输出
                    va.ReadArray(基 + 8, 帧头, 0, 8);
                    带数帧 = BitConverter.ToUInt16(帧头, 0);
                    旗 = BitConverter.ToUInt16(帧头, 2);
                    版帧 = BitConverter.ToInt32(帧头, 4);
                    有效带 = Math.Min(128, Math.Max(0, 带数帧));
                    if (有效带 > 0) va.ReadArray(基 + 16, 带字节, 0, 有效带 * 4);
                    long s2 = va.ReadInt64(基);
                    if (s2 != s1) { 撕裂++; continue; }
                    if (版帧 != 参数版本) break;   // 旧参数版本残留帧：不打印
                    seq = s1; 好 = true;
                }
                if (!好) continue;
                long 帧写QPC = 头写QPC - (最新帧 - fn) * 10_000L;
                var sb2 = new System.Text.StringBuilder();
                sb2.Append(fn).Append(',').Append(seq).Append(',').Append(版帧).Append(',').Append(带数帧).Append(',').Append(旗).Append(',').Append(帧写QPC);
                for (int b = 0; b < 带数; b++)
                {
                    sb2.Append(',');
                    if (b < 有效带)
                    {
                        float v = BitConverter.ToSingle(带字节, b * 4);
                        sb2.Append(float.IsNaN(v) ? "NaN" : v.ToString("F3", inv));
                    }
                    else sb2.Append("NaN");
                }
                Console.WriteLine(sb2.ToString());
            }
            Console.WriteLine(string.Format(inv, "# 缺帧={0}{1}（seq≠帧号×2+2 的槽已跳过，不输出错帧；满环与写端并发读时可能出现）",
                缺帧, 缺帧 > 0 ? $" 范围=[{缺首},{缺尾}]" : ""));
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine($"# 谱读 读取失败：{e.GetType().Name} {e.Message}（exit 4）");
            return 4;
        }
        finally
        {
            va?.Dispose();
            mmf?.Dispose();
        }
    }

    public static string 报()
    {
        if (_坏因 != null) return $"[Spec2] 不可用（{_坏因}）→ 采集继续";
        return $"[Spec2] 就绪（48带/96带 模式={_模式} 预算={Ctl2.听_预算KB}KB/s 空带={_空带数} 唯一bin={_唯一带数} " +
               $"Rayleigh={_Rayleigh} 分辨={_分辨Hz}Hz 环={环长}×{帧长}B 100Hz 0回读 降级=96→48→关 断流帧={断流帧计数} " +
               $"（频段固定 80–16000；Ctl2 频段/自动/间隔码/阈值=不支持字段））";
    }
}
