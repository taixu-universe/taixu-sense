using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace 感官;

/// <summary>
/// 起音检测器：跑在 5 ms 包络帧上（事件轴）。
/// 判据写死在这里，任何调用方都不许在外面改阈值。
/// 抽成独立类是为了能离线自测——端到端放音测冷却不可靠（播放器/环回/残留进程都会污染）。
/// </summary>
sealed class 起音检测器
{
    public long 计数, 丢弃;
    public long 最后起音QPC;   // v42 P7：最近一次起音的块钟（QPC 微秒），供 AV 事件路径测延迟
    double 底噪 = 1e-5, 前峰;
    long 下次可;
    public int 冷却ms = 120;
    /// <summary>诊断用：每一帧「有声且上升」时的 包/前峰 比值。判定阈值是 1.8。</summary>
    public readonly List<double> 上升比值 = new();

    /// <summary>吃一帧 5ms 包络。返回本帧是否产生起音。</summary>
    public bool 吃(double 包, long 钟)
    {
        bool 有声 = 包 > Math.Max(0.0005, 3 * 底噪);
        if (有声 && 前峰 > 1e-9 && 包 > 前峰) 上升比值.Add(包 / 前峰);

        // 判据：有声 且 包 > 1.8×前峰 且 过了冷却。
        //
        // 早期版本还要求「之前出现过静音回落」，已删除 —— 它结构上不可达：
        //   前峰 = max(包, 前峰×0.85)  ⇒ 前峰 ≥ 包 恒成立
        //   ⇒ 「包 < 0.5×前峰」要求 前峰 > 2×包，但前峰衰减到包就被钉住，永远到不了
        //   ⇒ 除非包精确为 0，否则回不了臂（实测：−32 dB 底噪下 2 秒 4 次突发只报 1 次）。
        // 而它想防的「持续音反复触发」已经由 1.8×前峰 自然解决：
        //   持续音里 前峰 = 包，包 > 1.8×包 恒假。
        bool 出 = false;
        if (有声 && 包 > 1.8 * 前峰)
        {
            if (钟 >= 下次可)
            {
                计数++;
                最后起音QPC = 钟;
                下次可 = 钟 + 冷却ms * 1000L;
                出 = true;
            }
            else 丢弃++;
        }

        底噪 = (包 < 底噪) ? 0.9 * 底噪 + 0.1 * 包 : 底噪 * 1.00005;
        if (底噪 < 1e-7) 底噪 = 1e-7;
        前峰 = Math.Max(包, 前峰 * 0.85);
        return 出;
    }
}

/// <summary>
/// 耳：WASAPI 环回，48 kHz，**保留左右声道**（不是平均成单声道——平均掉就没有方位了）。
/// 每 10 ms 出一块（跳样本 480；谱窗 20 ms = 960 帧，滑窗取最近 960）：RmsL/RmsR、ITD、ILD、响度、
/// 音高、谱重心、谱平坦、周期度、24 带、以及给下游（耳蜗核形状）的 18 带 + 起音时刻 + 总能量。
/// 槽仍 50 Hz（20 ms）：主 每槽读一次，六带/18 带按槽内均值聚合（音高/共振峰取本槽最后一个谱帧）。
/// 底子来自 感知\采集\抓屏器\音频.cs。
/// </summary>
sealed class 耳 : IDisposable
{
    public const int 采样率 = 48000;
    public const int 块样本 = 960;          // 20 ms 谱窗
    public int 跳样本 = 480;                // 10 ms 帧移（--hop=960 可退回 20 ms）
    readonly float[] _窗左 = new float[块样本];
    readonly float[] _窗右 = new float[块样本];
    readonly float[] _单 = new float[块样本];   // v44.6o1 D3：每 hop 复用（逐样本全写，数值不变）
    int _窗填充;
    readonly double[] 六带累计 = new double[6];
    int 六带帧数;
    // v38：18 带滤波器组进槽——带组0..带组17 的本槽幅度累积（只累计 VAD=1 块，与六带同口径）
    readonly double[] 带组累计 = new double[18];
    readonly int[] 带组帧数 = new int[18];
    // v41 AV2：本槽 10ms 块响度累计（所有有限响度块，不按 VAD 门；主 每槽取均值 → 20ms 槽音频包络样本）
    double 响度累;
    int 响度块数;
    long _已处理样本;                       // 事件时间轴基准：音频样本计数（墙钟会抖，样本不会）
    public string 格式说明 = "";             // 首块到达时填：采样率/声道/位深
    public long 首块时刻;                    // 首块音频到达的 QPC µs（0 = 还没到）
    int _回调数;
    long _上次回调;
    public const int 带数 = 24;
    public const int 带数18 = 18;

    // ---- v43 P4 Space2：本槽 10 ms 块聚合（耳 内累积，主 每槽取一次后清零）----
    double _s2中能, _s2侧能, _s2低L, _s2低R, _s2中L, _s2中R, _s2高L, _s2高R;
    int _s2块数, _s2有声块数, _s2单声部块数;
    readonly int[] _s2带组 = new int[带数];       // 0=低(100–500) 1=中(500–2000) 2=高(2000–8000)
    const int 包络环长 = 64;                      // 5 ms × 64 = 320 ms（D/R 尾窗 200 ms 够用）
    readonly double[] _包络环 = new double[包络环长];
    long _包络帧号;
    readonly List<(long 钟, double dr)> _DR列表 = new();

    readonly WasapiCapture _环;
    readonly List<float> _左 = new();
    readonly List<float> _右 = new();
    readonly object _锁 = new();

    /// <summary>音频源标识（v37）：0=环回（只做这个）｜1=麦克风（预留，接口在 取设备）。供槽写 音源 列。</summary>
    public int 音源 = 0;

    /// <summary>
    /// **唯一设备缝**（v37）：以后接麦克风只改这一处。
    /// 0 = 默认渲染设备环回（现在的行为）；1 = 麦克风（v37 只预留接口，明确拒绝，永不进采集链路）。
    /// 主 在启动前已把 --音频源=麦克风 拒绝（E_UNSUPPORTED exit 3），这里是第二道防线。
    /// </summary>
    static WasapiCapture 取设备(int 音源)
    {
        if (音源 == 0) return new WasapiLoopbackCapture();   // 默认渲染设备环回
        if (音源 == 1) throw new NotSupportedException("麦克风未实现（v37 只做环回，麦克风仅预留接口）");
        throw new ArgumentOutOfRangeException(nameof(音源), $"未知音源 {音源}（0=环回 1=麦克风）");
    }

    // 环回只在「有东西在渲染」时才吐数据。这里常驻播一条全零流把它顶住。
    // 零流不污染测量：静音就是响度 0，而不是「没有数据」。
    readonly WaveOutEvent _放 = new();
    /// <summary>写 true 让回流流发 4 kHz 单声道短鸣（信标用）。</summary>
    public bool 发声 { set => _静.发声 = value; }
    readonly 回流流 _静;

    readonly double[] 带中心 = new double[带数];
    readonly float[] 上带18 = new float[带数18];
    readonly float[] 起音时刻 = new float[带数18];

    public long 块数;
    public int 重启数;
    public double 末次块;
    public double 底噪 = 1e-6;          // 初值必须极低：min 跟踪遇到比初值更响的信号就永远降不下来
    double 前包强 = 0.001;              // 起音检测同源的前值（max 包络）

    // 起音事件在**块粒度**分配编号。放到槽粒度的话，一槽落进两块时前一块的起音会被覆盖丢掉
    // （实测密集起音只检出 45%，就是每两丢一）。
    public long 起音累计 => 检测器.计数;
    public long 最后起音QPC => 检测器.最后起音QPC;
    public long 起音丢弃 => 检测器.丢弃;
    public readonly 起音检测器 检测器 = new();
    public int 冷却ms { get => 检测器.冷却ms; set => 检测器.冷却ms = value; }
    public double 包络谷比 = 1.0;       // 块内 4 段 5ms 子包络的 谷/峰；接近 1 = 块内无静音回落
    public const int 包络帧样本 = 240;   // 48000 Hz 下 5 ms

    /// <summary>
    /// 感觉记忆：20 ms × 200 = 4 s 的环形缓冲。
    /// 消费者只读「最新」，不排队、不追赶、不补旧——听漏了就是听漏了，这正是耳朵的行为。
    /// </summary>
    public const int 记忆长 = 200;
    readonly 块[] 记忆 = new 块[记忆长];
    long 写入序号;

    public 块 最新块;
    public long 最新号 => 写入序号;

    public readonly record struct 块(
        long T_us,
        float RmsL, float RmsR, float Ild, double Itd,
        float 响度, float 音高, float 重心, float 平坦, float 周期,
        float HNR, float F1, float F2, float F3,
        bool VAD, float SNR_db, float 底噪_db, float 响度_db, float 起音强, bool 单声道, float 峰次比,
        float[] 六带6, float[] 带24, float[] 带18, float[] 起音18, float 总能量);

    public 耳(int 音源 = 0)
    {
        this.音源 = 音源;
        for (int i = 0; i < 带数; i++) 带中心[i] = 100.0 * Math.Pow(80.0, i / (double)(带数 - 1));
        // v43 P4 Space2：频带组（低 100–500 / 中 500–2000 / 高 2000–8000 Hz）
        for (int i = 0; i < 带数; i++) _s2带组[i] = 带中心[i] < 500.0 ? 0 : (带中心[i] < 2000.0 ? 1 : 2);
        _环 = 取设备(音源);                     // 唯一缝：0=环回；1=麦克风（v37 抛 NotSupportedException）
        var 格式 = _环.WaveFormat;
        _环.DataAvailable += (s, e) => 收(格式, e.Buffer, e.BytesRecorded);

        _静 = new 回流流(采样率, 2);
        _放.Init(_静);
    }

    public void 开始()
    {
        _环.StartRecording();
        try { _放.Play(); } catch { }
    }

    /// <summary>下游开关：关掉就真停采集（不是「不读」）。再开时清缓冲，避免旧块被当成新数据。</summary>
    public void 暂停(bool 停)
    {
        if (停)
        {
            try { _环.StopRecording(); } catch { }
            lock (_锁) { _左.Clear(); _右.Clear(); }
        }
        else
        {
            lock (_锁) { _左.Clear(); _右.Clear(); }
            try { _环.StartRecording(); } catch { }
        }
    }

    public void 重启()
    {
        重启数++;
        try { _环.StopRecording(); } catch { }
        lock (_锁) { _左.Clear(); _右.Clear(); }
        try { _环.StartRecording(); } catch { }
    }

    void 收(WaveFormat 格式, byte[] 缓冲, int 字节数)
    {
        int 通道 = Math.Max(1, 格式.Channels);
        // 止损检查：每次 DataAvailable 到底交付多少样本。
        // 这直接区分「51.7ms 是设备缓冲周期」还是「处理节流」。
        if (_回调数 < 8 || _回调数 % 500 == 0)
        {
            long 现 = 钟.微秒();
            double 隔 = _上次回调 == 0 ? 0 : (现 - _上次回调) / 1000.0;
            Console.WriteLine($"[AUDIO] cb={_回调数} bytes={字节数} samples={字节数 / (4 * 通道)} gap_ms={隔:F1}");
            _上次回调 = 现;
        }
        else if (_上次回调 == 0) _上次回调 = 钟.微秒();
        _回调数++;
        if (首块时刻 == 0)
        {
            格式说明 = $"{格式.SampleRate} Hz / {格式.Channels} ch / {格式.Encoding} / {格式.BitsPerSample} bit";
            首块时刻 = 钟.微秒();
        }
        lock (_锁)
        {
            if (格式.Encoding == WaveFormatEncoding.IeeeFloat && 格式.BitsPerSample == 32)
            {
                int n = 字节数 / 4;
                for (int i = 0; i + 通道 <= n; i += 通道)
                {
                    float a = BitConverter.ToSingle(缓冲, i * 4);
                    float b = 通道 > 1 ? BitConverter.ToSingle(缓冲, (i + 1) * 4) : a;
                    _左.Add(a); _右.Add(b);
                }
            }
            else if (格式.BitsPerSample == 16)
            {
                int n = 字节数 / 2;
                for (int i = 0; i + 通道 <= n; i += 通道)
                {
                    float a = BitConverter.ToInt16(缓冲, i * 2) / 32768f;
                    float b = 通道 > 1 ? BitConverter.ToInt16(缓冲, (i + 1) * 2) / 32768f : a;
                    _左.Add(a); _右.Add(b);
                }
            }
        }
        处理();
    }

    void 处理()
    {
        while (true)
        {
            float[] 新左, 新右;
            lock (_锁)
            {
                if (_左.Count < 跳样本) return;
                新左 = _左.GetRange(0, 跳样本).ToArray();
                新右 = _右.GetRange(0, 跳样本).ToArray();
                _左.RemoveRange(0, 跳样本);
                _右.RemoveRange(0, 跳样本);
            }

            // 谱路径：统一 960 滑窗（上次的 960−跳 + 本次跳）。YIN / 共振峰用全窗，FFT 取前 512。
            // 不单独拼帧 —— 三路同源。
            int 移 = 块样本 - 跳样本;
            if (移 > 0)
            {
                Array.Copy(_窗左, 跳样本, _窗左, 0, 移);
                Array.Copy(_窗右, 跳样本, _窗右, 0, 移);
            }
            Array.Copy(新左, 0, _窗左, 移, 跳样本);
            Array.Copy(新右, 0, _窗右, 移, 跳样本);
            _窗填充 = Math.Min(块样本, _窗填充 + 跳样本);

            float[] l = _窗左, r = _窗右;
            bool 谱有效 = _窗填充 >= 块样本;

            float[] 单 = _单;   // v44.6o1 D3：复用缓冲（下面逐样本全写）
            for (int i = 0; i < 块样本; i++) 单[i] = (l[i] + r[i]) * 0.5f;

            double 能 = 0;
            for (int i = 0; i < 块样本; i++) 能 += 单[i] * (double)单[i];
            double 响度 = Math.Sqrt(能 / 块样本);

            // v44.6o1 D1：每 10ms hop 只做一次 60–400 Hz 归一自相关峰（原 周期与HNR 与 共振峰 HNR 各做一次同参数 O(n·680)）；
            // 周期度与共振峰 HNR 复用同一次结果（同值逐位）。静音/低能帧不预算（与改前 0 次计算一致，周期/共振峰各自旧早退路径不变）。
            double? 周期相关 = (能 / 块样本 >= 1e-6)
                ? 声学特征.归一自相关峰(单, 采样率, 60, 400, out _)
                : (double?)null;
            声学.算(单, 采样率, 周期相关, out var 重心, out var 平坦, out var 六带, out var 音高, out var 周期);
            // YIN 失败时返回 0，那是「没测到」不是「0 Hz」。实测真实数据 75.9% 的音高有效帧是假零。
            if (音高 <= 0 || double.IsNaN(音高)) 音高 = double.NaN;

            // 共振峰 + HNR：音色用，来自 声学特征（旧版更全的那套）；HNR 复用上面同一次自相关峰
            var (f1, f2, f3, hnr) = 声学特征.共振峰(单, 采样率, 12, 周期相关);   // null=低能帧：共振峰内部按旧路径自算/早退

            // 谱预热：前 960 样本拼不出滑窗，谱特征给 NaN，不用零填充硬算
            if (!谱有效)
            {
                响度 = double.NaN;
                音高 = double.NaN; 重心 = double.NaN; 平坦 = double.NaN; 周期 = double.NaN;
                f1 = double.NaN; f2 = double.NaN; f3 = double.NaN; hnr = double.NaN;
                for (int i = 0; i < 6; i++) 六带[i] = double.NaN;
            }
            // 六带的累积挪到 VAD 之后（见下）：静音时 声学.算 给的是 -6 兜底，
            // 累进来就会变成「假测量」。门控必须在数据源这一层，不能靠调用处补。

            double rl = Rms(l), rr = Rms(r);
            Spec2道.喂样本(l, r);   // v43 P3：只下混拷 480 样本到无锁环（不做 FFT，不扰动采集时基）

            // ---- 两条时间轴在这里分开 ----
            // 事件轴：**只看本次新增的 跳样本**（= 跳/240 个 5ms 帧）。
            // 不重扫整窗，否则同一段音频算两遍，起音翻倍且不报错。
            int 帧数 = 跳样本 / 240;
            var 子包络 = new double[帧数];
            double 子峰 = 0, 子谷 = double.MaxValue;
            double 包能 = 0;
            int 尾 = 块样本 - 跳样本;
            for (int k = 0; k < 帧数; k++)
            {
                double e = 0;
                int a = 尾 + k * 240, b = a + 240;
                for (int i = a; i < b; i++)
                {
                    // 起音检测用 max(|L|,|R|)。逐样本取 max(L²,R²) 再做 RMS —— 对瞬态更敏感。
                    double L = l[i], R = r[i];
                    e += Math.Max(L * L, R * R);
                }
                包能 += e;
                子包络[k] = Math.Sqrt(e / 240);
                if (子包络[k] > 子峰) 子峰 = 子包络[k];
                if (子包络[k] < 子谷) 子谷 = 子包络[k];
            }
            double 包强 = Math.Sqrt(包能 / 跳样本);
            包络谷比 = 子峰 > 1e-9 ? 子谷 / 子峰 : 1.0;

            long 块钟 = _已处理样本 * 1000000L / 采样率;      // 音频样本计数，不是墙钟
            for (int k = 0; k < 帧数; k++)
            {
                // v43 P4 Space2：5 ms 包络入环（D/R 用）；起音当帧估 D/R（前 20 ms / 20–200 ms 尾）
                _包络环[(int)(_包络帧号 % 包络环长)] = 子包络[k];
                _包络帧号++;
                bool 起 = 检测器.吃(子包络[k], 块钟 + k * (240L * 1000000L / 采样率));
                if (起) 记DR();
            }
            _已处理样本 += 跳样本;
            var (itd样本, 峰次比) = 算ITD(l, r, 48);
            // ITD 来自互相关峰：峰质量低（PSR<2）时它是「没测到」，不是「正前方」。
            // 实测真实数据 85.2% 的 ITD 有效帧是假零。
            double itd = 峰次比 < 2.0 ? double.NaN : itd样本;
            double ild = 20 * Math.Log10((rr + 1e-9) / (rl + 1e-9));

            // 单声道检测：左右相关系数接近 1 且 ILD 接近 0。
            // 为什么不只看相关：纯增益 panning 的相关系数也恒 ≈1.0，只看相关会把立体声误判成单声道。
            // 为什么 ILD≈0 就要弃权：单声道混音和「正前方声源」物理上是同一个信号，
            // 方位在这一帧不可识别 —— 此时出「方位 0」是编的。
            double 左右积 = 0, 左能 = 0, 右能 = 0;
            for (int i = 0; i < 块样本; i++)
            {
                左右积 += l[i] * (double)r[i];
                左能 += l[i] * (double)l[i];
                右能 += r[i] * (double)r[i];
            }
            double 相关 = (左能 > 1e-12 && 右能 > 1e-12) ? 左右积 / Math.Sqrt(左能 * 右能) : 1.0;
            bool 单声道 = Math.Abs(相关) >= 0.99 && Math.Abs(ild) < 1.0;

            // ---- 有效性门控 ----
            // 静音时 ILD/ITD/音高/共振峰 都是在噪声里挑出来的：标 NaN 表示「没测到」，
            // 标 0 会被下游当成「正中 / 基频为零」，那是两回事。
            // 底噪：跟下快、上浮极慢。
            // 纯 min 跟踪的毛病是初值一旦高于信号就永远降不下来（实测踩过：初值 0.01、
            // 信号 0.0176，底噪卡在 0.01，SNR 恒 4.9 dB，VAD 恒 0）。
            if (底噪 <= 0) 底噪 = 1e-6;
            if (响度 < 底噪) 底噪 = 0.9 * 底噪 + 0.1 * 响度;
            else 底噪 *= 1.0001;                 // 每块涨 0.01%，约两分钟翻倍
            if (底噪 < 1e-6) 底噪 = 1e-6;

            // 判据 = 绝对地板 与 相对底噪 取大。
            // 绝对项保留：不能标定增益时，比 −46 dBFS 还弱的声音不承诺检出。
            bool 有声 = 响度 > Math.Max(0.005, 3 * 底噪);
            // v41 AV2：音频包络累计**所有**有效 10ms 块的响度（不按 VAD 门：VAD=0 的底噪/低电平也是包络的真实底部，
            // 只跳过 响度 NaN 的未预热块）。主 每槽取一次均值 → 20ms 槽样本；耳掉/整段无块才在取端返回 NaN。
            // v43b 修：旧实现只在 `if (有声)` 里累 → 2Hz 点击/低电平窗内音样本恒 0，AV2 配对永远 0（验收实测）。
            if (double.IsFinite(响度)) { 响度累 += 响度; 响度块数++; }
            // dB 是派生量：信号为 0 时 log 没有定义。
            // 之前用 20·log10(x + 1e-9) 兜底，静音就报 −180 dB —— 那是造出来的数，不是测量。
            double snr_db = 响度 > 1e-9 ? 20 * Math.Log10(响度 / (底噪 + 1e-9)) : double.NaN;
            double 响度_db = 响度 > 1e-9 ? 20 * Math.Log10(响度) : double.NaN;
            double 底噪_db = 20 * Math.Log10(底噪 + 1e-9);
            double 起音差 = Math.Max(0, 包强 - 1.8 * 前包强);
            前包强 = 包强;
            // 起音强与起音检测同源（max 包络），不再等于 响度（单声道下混）。
            // 这里只保留连续值起音差，供下游当强度用。

            if (!有声)
            {
                itd = double.NaN;
                ild = double.NaN;
                音高 = double.NaN;
                重心 = double.NaN;
                平坦 = double.NaN;
                周期 = double.NaN;
                hnr = double.NaN;
                f1 = double.NaN; f2 = double.NaN; f3 = double.NaN;
            }
            else if (谱有效)
            {
                // 六带只在「有声且谱有效」时累积；静音不累积 → 取六带均值() 自然返回 NaN
                for (int i = 0; i < 6; i++) 六带累计[i] += 六带[i];
                六带帧数++;
            }

            var 带24d = 频带能量(l, r);
            var 带24 = new float[带数];
            for (int i = 0; i < 带数; i++) 带24[i] = (float)带24d[i];

            var 带18 = new float[带数18];
            for (int b = 0; b < 带数18; b++)
            {
                int k0 = b * 带数 / 带数18, k1 = Math.Min(带数, (b + 1) * 带数 / 带数18);
                double s = 0; int n = 0;
                for (int k = k0; k < k1; k++) { s += 带24d[k]; n++; }
                带18[b] = n > 0 ? (float)(s / n) : 0f;
            }
            // v38：18 带滤波器组进槽（带组0..带组17）——只累计 VAD=1 块（静音/谱预热不累，主 侧由此得到 NaN
            // 而不是底噪）；槽内取幅度均值，主 在写槽时转 dB。与六带/六带累计同一时间轴（每个 hop 块一次）。
            // 单套：18 带来自 频带能量(l,r) 的下混 (L+R)/2（不是每耳一套），所以是 18 列而不是 36 列。
            if (有声)
            {
                for (int b = 0; b < 带数18; b++)
                {
                    double amp = 带18[b];
                    if (double.IsFinite(amp) && amp > 0) { 带组累计[b] += amp; 带组帧数[b]++; }
                }
            }

            // v43 P4 Space2：本 10 ms 块增量（只累计有声块）：中/侧能量、逐耳低/中/高能量（24 Goertzel × 2 耳）
            if (有声)
            {
                int 新起 = 块样本 - 跳样本;
                double 中能 = 0, 侧能 = 0;
                for (int i = 新起; i < 块样本; i++)
                {
                    double m = (l[i] + r[i]) * 0.5, sd = (l[i] - r[i]) * 0.5;
                    中能 += m * m; 侧能 += sd * sd;
                }
                _s2中能 += 中能; _s2侧能 += 侧能;
                double 低L = 0, 低R = 0, 中L = 0, 中R = 0, 高L = 0, 高R = 0;
                for (int b = 0; b < 带数; b++)
                {
                    double w = 2 * Math.PI * 带中心[b] / 采样率;
                    double 系 = 2 * Math.Cos(w);
                    double sl1 = 0, sl2 = 0, sr1 = 0, sr2 = 0;
                    for (int i = 新起; i < 块样本; i++)
                    {
                        double s0 = l[i] + 系 * sl1 - sl2; sl2 = sl1; sl1 = s0;
                        double t0 = r[i] + 系 * sr1 - sr2; sr2 = sr1; sr1 = t0;
                    }
                    double pl = sl1 * sl1 + sl2 * sl2 - 系 * sl1 * sl2; if (pl < 0) pl = 0;
                    double pr = sr1 * sr1 + sr2 * sr2 - 系 * sr1 * sr2; if (pr < 0) pr = 0;
                    switch (_s2带组[b])
                    {
                        case 0: 低L += pl; 低R += pr; break;
                        case 1: 中L += pl; 中R += pr; break;
                        default: 高L += pl; 高R += pr; break;
                    }
                }
                _s2低L += 低L; _s2低R += 低R; _s2中L += 中L; _s2中R += 中R; _s2高L += 高L; _s2高R += 高R;
                _s2有声块数++;
                if (单声道) _s2单声部块数++;
            }
            _s2块数++;

            long t = 钟.微秒();
            var 起音 = new float[带数18];
            float 总 = 0;
            for (int b = 0; b < 带数18; b++)
            {
                起音[b] = Math.Max(0f, 带18[b] - 上带18[b]);
                if (起音[b] > 0.05f) 起音时刻[b] = t;
                上带18[b] = 带18[b];
                总 += 带18[b];
            }
            var 时刻 = (float[])起音时刻.Clone();

            var 六带6 = new float[6];
            for (int i = 0; i < 6; i++) 六带6[i] = (float)六带[i];
            // 静音时六带是底噪算出来的地板值（-6），不是测量 —— 标 NaN
            if (!有声) for (int i = 0; i < 6; i++) 六带6[i] = float.NaN;

            块数++;
            末次块 = t;
            var 本块 = new 块(t, (float)rl, (float)rr, (float)ild, itd,
                (float)响度, (float)音高, (float)重心, (float)平坦, (float)周期,
                (float)hnr, (float)f1, (float)f2, (float)f3,
                有声, (float)snr_db, (float)底噪_db, (float)响度_db, (float)起音差,
                有声 && 单声道, (float)峰次比,
                六带6, 带24, 带18, 起音, 总);
            记忆[写入序号 % 记忆长] = 本块;
            写入序号++;
            最新块 = 本块;
        }
    }

    double[] 频带能量(float[] l, float[] r)
    {
        var 出 = new double[带数];
        for (int b = 0; b < 带数; b++)
        {
            double w = 2 * Math.PI * 带中心[b] / 采样率;
            double 系 = 2 * Math.Cos(w);
            double s1 = 0, s2 = 0;
            for (int i = 0; i < l.Length; i++)
            {
                double x = (l[i] + r[i]) * 0.5;
                double s0 = x + 系 * s1 - s2;
                s2 = s1; s1 = s0;
            }
            double 功 = s1 * s1 + s2 * s2 - 系 * s1 * s2;
            出[b] = Math.Sqrt(Math.Max(0, 功)) / l.Length;
        }
        return 出;
    }

    static double Rms(float[] x)
    {
        double s = 0;
        for (int i = 0; i < x.Length; i++) s += x[i] * (double)x[i];
        return Math.Sqrt(s / Math.Max(1, x.Length));
    }

    /// <summary>
    /// 双耳时间差 + 峰质量比。
    /// 返回 lag：使 r[i+lag] ≈ l[i] 的滞后，即 ITD = t_R − t_L（正 = 右耳晚 = 声源偏左）。
    /// PSR = 主峰 / 次峰；次峰**排除主瓣半高宽**（固定 ±2 样本会把宽带回声的肩部当次峰）。
    /// </summary>
    static (int itd, double psr) 算ITD(float[] l, float[] r, int 最大)
    {
        var 相 = new double[2 * 最大 + 1];
        for (int lag = -最大; lag <= 最大; lag++)
        {
            double 点 = 0, 能L = 0, 能R = 0;
            for (int i = 0; i < l.Length; i++)
            {
                int j = i + lag;
                if (j < 0 || j >= r.Length) continue;
                点 += l[i] * r[j];
                能L += l[i] * l[i];
                能R += r[j] * r[j];
            }
            相[lag + 最大] = 点 / (Math.Sqrt(能L * 能R) + 1e-12);
        }

        int 峰i = 0; double 峰v = -2;
        for (int k = 0; k < 相.Length; k++) if (相[k] > 峰v) { 峰v = 相[k]; 峰i = k; }

        double 半 = Math.Max(峰v, 0) * 0.5;
        int 左 = 峰i, 右 = 峰i;
        while (左 > 0 && 相[左 - 1] >= 半 && 相[左 - 1] <= 相[左]) 左--;
        while (右 < 相.Length - 1 && 相[右 + 1] >= 半 && 相[右 + 1] <= 相[右]) 右++;

        double 次 = -2;
        for (int k = 0; k < 相.Length; k++)
            if ((k < 左 || k > 右) && 相[k] > 次) 次 = 相[k];

        double psr = 峰v <= 0 ? 1.0 : (次 <= 1e-9 ? 99.0 : 峰v / 次);
        return (峰i - 最大, psr);
    }

    /// <summary>取本槽累计的六带均值并清零。六带是能量类，槽聚合用均值（音高/共振峰取最后一个谱帧）。</summary>
    public double[] 取六带均值()
    {
        var o = new double[6];
        if (六带帧数 > 0)
            for (int i = 0; i < 6; i++) o[i] = 六带累计[i] / 六带帧数;
        else
            for (int i = 0; i < 6; i++) o[i] = double.NaN;
        Array.Clear(六带累计, 0, 6);
        六带帧数 = 0;
        return o;
    }

    /// <summary>v41 AV2：取本槽累计的 10ms 块响度均值并清零（累计**所有**有限响度块，不按 VAD 门；
    /// 本槽无有效块 → NaN、块数 0）。主 每槽取一次 → 20ms 槽的音频包络样本；与 取带18均幅 同一时间轴。</summary>
    public double 取响度均值(out int 块数)
    {
        块数 = 响度块数;
        double v = 响度块数 > 0 ? 响度累 / 响度块数 : double.NaN;
        响度累 = 0; 响度块数 = 0;
        return v;
    }

    /// <summary>v38：取本槽累计的 18 带滤波器组幅度均值并清零（下标 0–17 ↔ 带组0..带组17）。
    /// 单套（下混 (L+R)/2，双耳共同），不是每耳一套。
    /// 只累计 VAD=1 块：本槽没有有声块 → 该带 NaN（主 再转 dB；不拿底噪/0 冒充测量）。</summary>
    public double[] 取带18均幅()
    {
        var o = new double[带数18];
        for (int i = 0; i < 带数18; i++)
        {
            o[i] = 带组帧数[i] > 0 ? 带组累计[i] / 带组帧数[i] : double.NaN;
            带组累计[i] = 0;
            带组帧数[i] = 0;
        }
        return o;
    }

    void 记DR()
    {
        if (_包络帧号 < 包络环长) return;   // 需要满 320 ms 历史（尾窗到 200 ms）
        long cur = _包络帧号 - 1;
        double 前 = 0, 尾 = 0;
        for (long j = cur - 3; j <= cur; j++) { double v = 包络(j); 前 += v * v; }        // 前 20 ms（4×5 ms）
        for (long j = cur - 39; j <= cur - 4; j++) { double v = 包络(j); 尾 += v * v; }   // 20–200 ms 尾（36×5 ms）
        if (!(前 > 1e-20) || !(尾 > 1e-20)) return;
        double dr = 10.0 * Math.Log10(前 / 尾);
        _DR列表.Add((钟.微秒(), dr));
        if (_DR列表.Count > 64) _DR列表.RemoveRange(0, _DR列表.Count - 64);
    }

    double 包络(long j) { long m = ((j % 包络环长) + 包络环长) % 包络环长; return _包络环[(int)m]; }

    /// <summary>v43 P4：取本槽 Space2 统计并清零（主 每槽一次）。D/R = 最近 1 s 起音中位；有效起音<2 → NaN（设计 §2）。</summary>
    public Space2输入 取Space2本槽()
    {
        var r = new Space2输入
        {
            中能 = _s2中能, 侧能 = _s2侧能,
            低L = _s2低L, 低R = _s2低R, 中L = _s2中L, 中R = _s2中R, 高L = _s2高L, 高R = _s2高R,
            有块数 = _s2块数, 有声块数 = _s2有声块数, 单声部块数 = _s2单声部块数,
            总块数 = 块数,
            起音累计 = 检测器.计数, 最近起音QPC = 检测器.最后起音QPC,
        };
        long 界 = 钟.微秒() - 1_000_000;
        _DR列表.RemoveAll(x => x.钟 < 界);
        r.DR有效数 = _DR列表.Count;
        if (_DR列表.Count > 0)
        {
            var arr = new double[_DR列表.Count];
            for (int i = 0; i < arr.Length; i++) arr[i] = _DR列表[i].dr;
            Array.Sort(arr);
            r.DR = arr[arr.Length / 2];
        }
        else r.DR = double.NaN;
        _s2中能 = _s2侧能 = 0;
        _s2低L = _s2低R = _s2中L = _s2中R = _s2高L = _s2高R = 0;
        _s2块数 = _s2有声块数 = _s2单声部块数 = 0;
        return r;
    }

    public void Dispose()
    {
        try { _环.StopRecording(); } catch { }
        _环.Dispose();
        try { _放.Stop(); } catch { }
        _放.Dispose();
    }

    /// <summary>
    /// 回流流：平时全零（保持环回端点渲染），标定时发 4 kHz 单声道短鸣。
    /// 单声道是刻意的——信标音不该产生方位，触发「单声道弃权」是正确的。
    /// </summary>
    sealed class 回流流 : IWaveProvider
    {
        public WaveFormat WaveFormat { get; }
        public volatile bool 发声;
        const double 频率 = 4000;
        double _相;
        int _采样率;

        public 回流流(int 采样率, int 声道)
        {
            _采样率 = 采样率;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(采样率, 声道);
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            if (!发声) return count;
            int n = count / 4;
            for (int i = 0; i < n; i++)
            {
                float v = (float)(0.5 * Math.Sin(_相));
                _相 += 2 * Math.PI * 频率 / _采样率;
                if (_相 > 2 * Math.PI) _相 -= 2 * Math.PI;
                BitConverter.TryWriteBytes(new Span<byte>(buffer, offset + i * 4, 4), v);
            }
            return count;
        }
    }
}

/// <summary>v43 P4：耳 每槽 Space2 输入快照（主 传给 Space2道；耳 取后清零）。</summary>
public struct Space2输入
{
    public double 中能, 侧能;                        // 10 ms 块 中/侧能量和（仅有声块）
    public double 低L, 低R, 中L, 中R, 高L, 高R;       // 逐耳低/中/高能量和
    public int 有块数, 有声块数, 单声部块数;           // 本槽 10 ms 块计数
    public long 总块数;                              // 耳 累计块数（判定"本槽有没有新 10ms 块"；环回按 ~50ms 突发交付）
    public double DR;                                // 最近 1 s 起音 D/R 中位（dB，代理）
    public int DR有效数;
    public long 起音累计, 最近起音QPC;
}
