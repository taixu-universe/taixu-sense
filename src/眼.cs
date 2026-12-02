using System;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;

namespace 感官;

/// <summary>
/// 眼：DXGI 桌面复制 → 三张固定口径底图（v35：散点采样已退役）。
///
/// 每帧固定三个 pass：320×200 亮度图（光流底图）、320×200 线性 RGB 图（颜色底图）、
/// 视点处 1:1 的 256×256 补丁（编码域 RGBA，供下游认清；v37 默认 10 Hz、跳视/请求强制 ≤1 张/帧）。
/// 视觉的所有物理量都在 主 里从这三张图上汇总得到。
/// </summary>
public sealed class 眼 : IDisposable
{
    readonly ID3D11Device 设备;
    readonly ID3D11DeviceContext 上下文;
    readonly IDXGIOutputDuplication 复制;

    // ---- v41：HDR / 广色域格式自适应（不改槽列数；模式进 槽.旗标 bit5）----
    /// <summary>true = 抓帧格式 R16G16B16A16_FLOAT（scRGB 线性 / HDR 桌面合成）；false = B8G8R8A8（SDR）。</summary>
    public bool HDR模式;
    /// <summary>实际抓帧 DXGI 格式。</summary>
    public Format 抓帧格式 = Format.B8G8R8A8_UNorm;
    /// <summary>IDXGIOutput6 描述符里的输出色彩空间（读不到 → RgbFullG22NoneP709）。</summary>
    public ColorSpaceType 显示器色彩空间 = ColorSpaceType.RgbFullG22NoneP709;
    public uint 位深 = 8;
    public float 最小亮度nits, 最大亮度nits, 全屏最大亮度nits;
    /// <summary>scRGB 中"SDR 白"的标称值（默认 2.5 = 200 nits / 80 nits）。HDR 抓帧时把 scRGB 除以它，
    /// 使现有线性管线继续以「SDR 白 = 1.0」为参考（HDR 高光可 &gt;1）。--hdr白= 可覆盖。</summary>
    public double 白参考 = 2.5;
    public const int 旗标位HDR = 32;   // 槽.旗标 bit5
    /// <summary>HDR 首帧探针（原样 scRGB，不归一）：min/max/&gt;1 占比，只测一次。</summary>
    public float 原始最小, 原始最大, 原始大于一占比;
    public bool 探针完成;
    /// <summary>v41 日志权威口径：本次 DuplicateOutput1 实际请求并成功的格式描述；"" = 走 v40 DuplicateOutput 回退。</summary>
    public string 请求描述 = "";
    /// <summary>true = DuplicateOutput1 成功（格式由单格式请求唯一确定）；false = 回退 DuplicateOutput(BGRA8)。</summary>
    public bool 用Output1;
    /// <summary>首帧 GetDesc().Format 是否已打印（一次性权威核对行）。</summary>
    public bool 首帧已报;
    ID3D11Buffer? 眼CB;

    ID3D11Texture2D? 景;
    ID3D11ShaderResourceView? 景SRV;

    // ---- 低分辨率亮度图（320×200）：光流的底图，不是给人看的 ----
    public const int 低宽 = 320, 低高 = 200;
    ID3D11ComputeShader? 低着色, 低着色HDR;
    ID3D11Texture2D? 低图, 低暂;
    ID3D11UnorderedAccessView? 低UAV;
    /// <summary>当前帧 320×200 亮度（0–1）。</summary>
    public readonly float[] 低 = new float[低宽 * 低高];
    /// <summary>上一帧 320×200 亮度。</summary>
    public readonly float[] 低旧 = new float[低宽 * 低高];
    /// <summary>低旧 是否有效（第一帧还没有上一帧）。</summary>
    public bool 低有旧;

    // ---- 320×200 线性 RGB 底图（v34）：颜色统计用，线性光 ----
    ID3D11ComputeShader? 色着色, 色着色HDR;
    ID3D11Texture2D? 色图, 色暂;
    ID3D11UnorderedAccessView? 色UAV;
    /// <summary>每像素 4 float：线性 R,G,B + 1。</summary>
    public readonly float[] 色线 = new float[低宽 * 低高 * 4];

    // ---- 1:1 补丁（v35）：视点处 256×256 原生像素，每 5 帧一次 ----
    public const int 图边 = 256;
    ID3D11ComputeShader? 图着色, 图着色HDR;
    // ---- v42：通用凹抓取（任意 w×h ≤256²，1:1 BGRA8，纯格式转换；不改全局层）----
    ID3D11ComputeShader? 凹着色;
    ID3D11Texture2D? 凹纹, 凹暂;
    ID3D11UnorderedAccessView? 凹UAV;
    ID3D11Buffer? 凹CB;
    // ---- v42 P6：全屏瓦片（1:2 = 2×2 盒平均 → 1280×800 BGRA8；一次 pass + 一次 map）----
    public bool 瓦片模式;
    ID3D11ComputeShader? 瓦着色;
    ID3D11Texture2D? 瓦纹, 瓦暂;
    ID3D11UnorderedAccessView? 瓦UAV;
    ID3D11Buffer? 瓦CB;
    struct 瓦常量 { public float White; public int Hdr, Pad0, Pad1; }
    ID3D11Texture2D? 图纹, 图暂;
    ID3D11UnorderedAccessView? 图UAV;
    ID3D11Buffer? 图CB;
    public readonly float[] 补丁 = new float[图边 * 图边 * 4];
    /// <summary>v44.1：Patch2 关档时 抓凹 产出的同区域 256² BGRA8（供 Patch3 slot0 + 重建补丁 float）。</summary>
    public readonly byte[] 补丁BGRA = new byte[图边 * 图边 * 4];
    public bool 补丁新;
    public int 补丁x, 补丁y;
    /// <summary>强制补一张（跳视/请求/控制巡检改视点后置 true；每帧最多消费一次 → 跳视强制 ≤1 张/帧）。</summary>
    public bool 补丁要抓;
    /// <summary>仅 H2 压测：每次抓帧都出补丁（≈50 Hz 写；丢槽单列统计，不动默认预算）。</summary>
    public bool 补丁满速;
    /// <summary>v44 M1 B3：低图/色线合并默认开（低图由色线 A 通道派生）；true = `--低图=独立` 旧双回读回退。</summary>
    public bool 低图独立;
    /// <summary>v44 M1 B2：Patch2 关档（不回读/不发布；源纹理仍生成）。false = 兼容（v43 行为）。</summary>
    public bool 补丁关;
    /// <summary>v44.2 K：关档跳过旧浮点 Pass 的一次性日志标记。</summary>
    bool 关档已报;
    /// <summary>v44.2d：色线回读完成标志（替代"首块全 0=未产出"哨兵；纯黑帧 R=G=B=0 也是有效数据）。</summary>
    public bool 色线已回读;
    /// <summary>v44 M1 B3 校验：同时跑旧低图回读与 A 派生并打印 max|A−Y|（仅诊断，测试用；默认 false）。</summary>
    public bool 低图校验;
    /// <summary>本张补丁的写入原因：1=周期 2=跳视当帧 3=静止强制(复用旧帧) 5=满速测试。</summary>
    public int 补丁原因;
    /// <summary>本张补丁旗标：bit0=左上被 clamp 过 bit1=复用旧帧（帧时刻停在最近真新帧）。</summary>
    public int 补丁旗标;
    long 上次补丁时刻;      // 10 Hz 由槽时基定（不再"第 5 个成功帧"；静止桌面也按 10 Hz 出）

    readonly int 屏宽, 屏高;
    public int 屏宽公开 => 屏宽;
    public int 屏高公开 => 屏高;

    /// <summary>最近一次抓帧是否成功过（1 元素数组，保持原接口）。</summary>
    public readonly bool[] 有帧 = new bool[1];
    int 连败;   // 连续抓帧失败计数：短暂超时算活，持续失败才算眼死

    public int 视点x, 视点y;
    public int 采集数;
    /// <summary>真失败次数（不含 WAIT_TIMEOUT；v36.1 起超时只进 超时数）。</summary>
    public long 抓失败;
    /// <summary>WAIT_TIMEOUT 次数（桌面没变=正常，不是故障）。v36.1 新增，0 ABI。</summary>
    public long 超时数;
    /// <summary>本槽是否真的拿到新桌面帧（超时/失败时 false）。</summary>
    public bool 有新帧;
    /// <summary>最近一次新帧的槽 QPC µs（0 = 还没见过画面；t_v_capture/capture_ts 的来源）。</summary>
    public long 上次新帧时刻;

    // ---- v36：DXGI 帧信息（原来 AcquireNextFrame 的 out _ 丢弃，现在保留给 主 派生两个屏幕量）----
    /// <summary>本次新桌面帧的 LastPresentTime（QPC 计次；0 = 只有鼠标更新，桌面没变）。</summary>
    public long 帧LastPresentTime;
    /// <summary>距上次处理累积的桌面更新数（>1 = OS 合并了脏区）。</summary>
    public uint 帧AccumulatedFrames;
    /// <summary>本帧是否含被涂黑的受保护（DRM）内容。</summary>
    public bool 帧保护内容;
    /// <summary>本次抓帧是否有真正的桌面更新（LastPresentTime != 0）。</summary>
    public bool 帧信息有效;

    /// <summary>v44.7g2r P1：D3D11 设备/上下文只读出口（NVOF CUDA×D3D11 互操作/GPU 归约要用同一设备）。</summary>
    internal ID3D11Device 设备公开 => 设备;
    /// <summary>v44.7g2r P1：立即上下文只读出口。</summary>
    internal ID3D11DeviceContext 上下文公开 => 上下文;
    /// <summary>v44.7-merge：当前抓帧 景 的 SRV 只读出口（640×400 GRAY8 输入派生 pass 要用全分辨率景；不新增回读）。</summary>
    internal ID3D11ShaderResourceView 景SRV公开 => 景SRV;

    public 眼(bool 强制SDR = false)
    {
        using var 厂 = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        厂.EnumAdapters1(0, out var 卡);
        bool 描述符HDR = false;
        bool 旧复制路径 = false;
        using (卡)
        {
            卡.EnumOutputs(0, out var 出);
            using (出)
            {
                // v41：D3D11 设备必须建在**该输出所属的 adapter** 上；否则 IDXGIOutput5::DuplicateOutput1
                // 会以 DXGI_ERROR_UNSUPPORTED 拒绝（混合显卡/多 adapter 机器实测；v40 用默认 adapter + DuplicateOutput 不触发此限制）。
                try
                {
                    ID3D11Device? 设 = null; ID3D11DeviceContext? 上下 = null;
                    _ = D3D11CreateDevice(卡, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                        new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out 设!, out 上下!);
                    设备 = 设 ?? D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                        new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });
                    上下文 = 设 != null ? 上下! : 设备.ImmediateContext;
                    if (设 == null) Console.WriteLine("[眼] v41 指定 adapter 建设备失败 → 回退默认 adapter");
                }
                catch (Exception e)
                {
                    设备 = D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                        new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });
                    上下文 = 设备.ImmediateContext;
                    Console.WriteLine("[眼] v41 指定 adapter 建设备异常 → 回退默认 adapter：" + e.GetType().Name);
                }

                // v41 HDR：先读 IDXGIOutput6 描述符（色彩空间/位深/亮度范围）。老系统无 Output6 → 保持 SDR 缺省。
                try
                {
                    using var 出6 = 出.QueryInterface<IDXGIOutput6>();
                    var d = 出6.Description1;
                    显示器色彩空间 = d.ColorSpace;
                    位深 = d.BitsPerColor;
                    最小亮度nits = d.MinLuminance;
                    最大亮度nits = d.MaxLuminance;
                    全屏最大亮度nits = d.MaxFullFrameLuminance;
                }
                catch (Exception) { }

                描述符HDR = 显示器色彩空间 == ColorSpaceType.RgbFullG2084NoneP2020
                          || 显示器色彩空间 == ColorSpaceType.RgbStudioG2084NoneP2020
                          || 显示器色彩空间 == ColorSpaceType.RgbFullG10NoneP709;
                // --hdr=关：即使显示器 HDR 也强制走 v40 的 BGRA8/SDR 路径（给 SDR 回归用，不改系统 HDR）
                if (强制SDR) 描述符HDR = false;

                // v41 格式自适应（**单格式请求**：成功哪个格式就唯一确定实际格式，启动行 模式= 才有权威性；
                // 不做「多格式候选 → 猜哪一个」的模糊路径）。
                复制 = null!;
                用Output1 = false;
                请求描述 = "";
                try
                {
                    using var 出5 = 出.QueryInterface<IDXGIOutput5>();
                    if (描述符HDR)
                    {
                        try
                        {
                            复制 = 出5.DuplicateOutput1(设备, new[] { Format.R16G16B16A16_Float });
                            用Output1 = true; 请求描述 = "R16G16B16A16_FLOAT";
                        }
                        catch (Exception e1)
                        {
                            Console.WriteLine($"[眼] v41 DuplicateOutput1(FP16) 失败：hresult=0x{e1.HResult:X8}");
                            try
                            {
                                复制 = 出5.DuplicateOutput1(设备, new[] { Format.B8G8R8A8_UNorm });
                                用Output1 = true; 请求描述 = "B8G8R8A8（FP16 不可用回退）";
                            }
                            catch (Exception e2)
                            {
                                Console.WriteLine($"[眼] v41 DuplicateOutput1(BGRA8) 也失败：hresult=0x{e2.HResult:X8}");
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            复制 = 出5.DuplicateOutput1(设备, new[] { Format.B8G8R8A8_UNorm });
                            用Output1 = true; 请求描述 = "B8G8R8A8";
                        }
                        catch (Exception e1)
                        {
                            Console.WriteLine($"[眼] v41 DuplicateOutput1(BGRA8) 失败：hresult=0x{e1.HResult:X8}");
                        }
                    }
                }
                catch (Exception e)
                {
                    Console.WriteLine($"[眼] v41 取 IDXGIOutput5 失败：{e.GetType().Name}");
                }
                if (复制 == null)
                {
                    using var 出1 = 出.QueryInterface<IDXGIOutput1>();
                    复制 = 出1.DuplicateOutput(设备);
                    旧复制路径 = true;
                    请求描述 = "B8G8R8A8（v40 DuplicateOutput 回退）";
                    Console.WriteLine("[眼] v41 回退 v40 DuplicateOutput（BGRA8，SDR）");
                }
            }
        }
        屏宽 = (int)复制.Description.ModeDescription.Width;
        屏高 = (int)复制.Description.ModeDescription.Height;

        // 初始格式：**单格式请求**成功哪个就唯一确定（HDR 路径只有「FP16 请求成功」这一种）；
        // 首帧再用 GetDesc().Format 做权威核对并打印（见 抓()）。
        HDR模式 = 用Output1 && 请求描述 == "R16G16B16A16_FLOAT";
        抓帧格式 = HDR模式 ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;
        重建景();

        // 初始视点 = 屏心**临时值，不是家位**：启动时由 主 按「控制道 +136/+140 > --视点 > 屏心」覆盖；
        // 之后只由跳视改（视觉就是连续探索），感知不设"回家的位置"。
        视点x = 屏宽 / 2; 视点y = 屏高 / 2;

        // 低分辨率亮度：光流底图（320×200 = 1/8 边长，每像素 8×8 屏幕块）
        低图 = 建(低宽, 低高, Format.R32_Float, BindFlags.ShaderResource | BindFlags.UnorderedAccess);
        低UAV = 设备.CreateUnorderedAccessView(低图);
        低暂 = 暂存格式(低宽, 低高, Format.R32_Float);
        {
            byte[] 低字节 = 着色器.编译(低HLSL, "low", "低图");
            unsafe { fixed (byte* p = 低字节) 低着色 = 设备.CreateComputeShader(p, (nuint)低字节.Length, null); }
        }

        // 线性 RGB 底图（320×200，R32G32B32A32F）
        色图 = 建(低宽, 低高, Format.R32G32B32A32_Float, BindFlags.ShaderResource | BindFlags.UnorderedAccess);
        色UAV = 设备.CreateUnorderedAccessView(色图);
        色暂 = 暂存(低宽, 低高);
        {
            byte[] 色字节 = 着色器.编译(色HLSL, "color", "色图");
            unsafe { fixed (byte* p = 色字节) 色着色 = 设备.CreateComputeShader(p, (nuint)色字节.Length, null); }
        }

        // 1:1 补丁：256×256 原生像素
        图纹 = 建(图边, 图边, Format.R32G32B32A32_Float, BindFlags.ShaderResource | BindFlags.UnorderedAccess);
        图UAV = 设备.CreateUnorderedAccessView(图纹);
        图暂 = 暂存(图边, 图边);
        图CB = 设备.CreateBuffer(new[] { new 图常量() }, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 16, 0);
        {
            byte[] 图字节 = 着色器.编译(图HLSL, "patch", "补丁");
            unsafe { fixed (byte* p = 图字节) 图着色 = 设备.CreateComputeShader(p, (nuint)图字节.Length, null); }
        }

        // ---- v41 HDR：归一化常量缓冲 b1（白参考）+ HDR 着色器（scRGB 线性输入）----
        眼CB = 设备.CreateBuffer(new[] { new 眼常量 { 白 = (float)白参考, 模式 = 0, P0 = 0, P1 = 0 } },
            BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 16, 0);
        {
            byte[] b = 着色器.编译(低HLSL_HDR, "lowH", "低图HDR");
            unsafe { fixed (byte* p = b) 低着色HDR = 设备.CreateComputeShader(p, (nuint)b.Length, null); }
        }
        {
            byte[] b = 着色器.编译(色HLSL_HDR, "colorH", "色图HDR");
            unsafe { fixed (byte* p = b) 色着色HDR = 设备.CreateComputeShader(p, (nuint)b.Length, null); }
        }
        {
            byte[] b = 着色器.编译(图HLSL_HDR, "patchH", "补丁HDR");
            unsafe { fixed (byte* p = b) 图着色HDR = 设备.CreateComputeShader(p, (nuint)b.Length, null); }
        }

        // ---- v42 凹抓取：256² BGRA8 纹理 + staging + 通用 w×h 着色器（一次 map）----
        凹纹 = 建(图边, 图边, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource | BindFlags.UnorderedAccess);
        凹UAV = 设备.CreateUnorderedAccessView(凹纹);
        凹暂 = 暂存格式(图边, 图边, Format.B8G8R8A8_UNorm);
        凹CB = 设备.CreateBuffer(new[] { new 凹常量() }, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 32, 0);
        {
            byte[] b = 着色器.编译(凹HLSL, "fovgrab", "凹抓取");
            unsafe { fixed (byte* p = b) 凹着色 = 设备.CreateComputeShader(p, (nuint)b.Length, null); }
        }
        // ---- v42 P6 瓦片：1:2 盒平均 pass（全屏 1280×800 BGRA8）----
        瓦纹 = 建(1280, 800, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource | BindFlags.UnorderedAccess);
        瓦UAV = 设备.CreateUnorderedAccessView(瓦纹);
        瓦暂 = 暂存格式(1280, 800, Format.B8G8R8A8_UNorm);
        瓦CB = 设备.CreateBuffer(new[] { new 瓦常量() }, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 16, 0);
        {
            byte[] b = 着色器.编译(瓦HLSL, "tile1", "瓦片");
            unsafe { fixed (byte* p = b) 瓦着色 = 设备.CreateComputeShader(p, (nuint)b.Length, null); }
        }
    }

    /// <summary>v42 P6 瓦片抓取：全屏 1:2（2×2 盒平均）→ 1280×800 BGRA8 缓冲（4,096,000 B）；一次 pass + 一次 map。
    /// 值域：SDR=编码域盒平均（纯格式转换，通道序 BGRA）；HDR 代理=scRGB 平均/白参考→编码→BGRA，旗标 bit5 由调用方标。</summary>
    public bool 抓瓦片(byte[] 出)
    {
        if (瓦着色 == null || 瓦UAV == null || 瓦暂 == null || 瓦CB == null || 景SRV == null) return false;
        const int W = 1280, H = 800;
        if (出 == null || 出.Length < W * H * 4) return false;
        上下文.UpdateSubresource(new[] { new 瓦常量 { White = (float)白参考, Hdr = HDR模式 ? 1 : 0 } }, 瓦CB, 0, 0, 0, null);
        上下文.CSSetShader(瓦着色, null, 0);
        上下文.CSSetConstantBuffers(0, 1, new[] { 瓦CB });
        上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new[] { 瓦UAV });
        上下文.Dispatch((uint)(W / 8), (uint)(H / 8), 1u);
        上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null! });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null! });
        上下文.CopyResource(瓦暂, 瓦纹);
        unsafe
        {
            上下文.Map(瓦暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mm);
            byte* 起 = (byte*)mm.DataPointer;
            int 行B = W * 4;
            fixed (byte* d = 出)
            {
                for (int y = 0; y < H; y++)
                    Buffer.MemoryCopy(起 + y * (int)mm.RowPitch, d + y * 行B, 行B, 行B);
            }
            上下文.Unmap(瓦暂, 0);
        }
        return true;
    }

    const string 瓦HLSL = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
cbuffer C : register(b0) { float White; int Hdr; int2 Pad; };
float l2s(float c) { c = max(c, 0); return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
[numthreads(8, 8, 1)]
void tile1(uint3 id : SV_DispatchThreadID)
{
    uint W, H; Dst.GetDimensions(W, H);
    if (id.x >= W || id.y >= H) return;
    float3 acc = float3(0, 0, 0);
    [unroll] for (int dy = 0; dy < 2; dy++)
        [unroll] for (int dx = 0; dx < 2; dx++)
        {
            float4 c = Src.Load(int3((int)(id.x * 2 + dx), (int)(id.y * 2 + dy), 0));
            if (Hdr == 1) c.rgb /= max(White, 0.001);   // scRGB linear, R,G,B order
            acc += c.rgb;
        }
    acc *= 0.25;
    if (Hdr == 1) acc = float3(l2s(acc.r), l2s(acc.g), l2s(acc.b));
    // SDR: shader Load on BGRA returns logical RGBA; write logical rgb -> dst B8G8R8A8 memory [B,G,R,A] (true BGRA8)
    // HDR: scRGB linear Load is logical RGB too; encode then write logical rgb (G1: was c.bgr double-swapped to RGBA)
    Dst[id.xy] = float4(clamp(acc.rgb, 0.0, 1.0), 1.0);
}";

    /// <summary>v42 凹抓取常量：源左上 + 输出宽高 + HDR 白参考/标志。32 B。</summary>
    struct 凹常量 { public int Sx, Sy, W, H; public float White; public int Hdr, Pad0, Pad1; }

    /// <summary>16 字节常量缓冲：补丁左上角偏移。</summary>
    struct 图常量 { public int Ox, Oy, P0, P1; }

    /// <summary>16 字节常量缓冲（b1）：v41 HDR 的 scRGB→SDR 白归一参考。</summary>
    struct 眼常量 { public float 白, 模式, P0, P1; }

    /// <summary>按当前 抓帧格式（重）建 景 与 SRV；首帧格式校正与初始化共用。</summary>
    void 重建景()
    {
        景SRV?.Dispose(); 景?.Dispose();
        景 = 建(屏宽, 屏高, 抓帧格式, BindFlags.ShaderResource);
        景SRV = 设备.CreateShaderResourceView(景);
    }

    /// <summary>HDR 首帧探针（只做一次）：把 景 原样拷到 FP16 staging，统计**未归一**的 scRGB 范围与 &gt;1 占比。
    /// 用于诚实报告"HDR 路径真的拿到了 &gt;1 的线性值"；一次性 ~32 MiB 读回，只在首帧，不计入稳态预算。</summary>
    void HDR首帧探针()
    {
        try
        {
            using var staging = 设备.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)屏宽, Height = (uint)屏高, MipLevels = 1, ArraySize = 1,
                Format = Format.R16G16B16A16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging, BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
            });
            上下文.CopyResource(staging, 景);
            上下文.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mm);
            unsafe
            {
                byte* 起 = (byte*)mm.DataPointer;
                float 最小 = float.MaxValue, 最大 = float.MinValue;
                long 总数 = 0, 大于一 = 0;
                for (int y = 0; y < 屏高; y++)
                {
                    ushort* 行 = (ushort*)(起 + y * (int)mm.RowPitch);
                    for (int x = 0; x < 屏宽; x++)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            float v = (float)BitConverter.UInt16BitsToHalf(行[x * 4 + c]);
                            if (v < 最小) 最小 = v;
                            if (v > 最大) 最大 = v;
                            总数++;
                            if (v > 1.0f) 大于一++;
                        }
                    }
                }
                原始最小 = 最小; 原始最大 = 最大; 原始大于一占比 = 总数 > 0 ? 大于一 / (float)总数 : 0f;
                Console.WriteLine($"[HDR] 首帧 scRGB 原始探针：min={原始最小:F4} max={原始最大:F4} >1.0 占比={原始大于一占比 * 100:F2}% 白参考={白参考:F2}（{显示器色彩空间} {位深}bit {最小亮度nits:F2}~{最大亮度nits:F0}nits）");
            }
            上下文.Unmap(staging, 0);
        }
        catch (Exception e) { Console.WriteLine("[HDR] 首帧探针失败：" + e.GetType().Name + " " + e.Message); }
        探针完成 = true;
    }

    ID3D11Texture2D 建(int w, int h, Format 格式, BindFlags 绑) =>
        设备.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 格式,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = 绑,
            CPUAccessFlags = CpuAccessFlags.None, MiscFlags = ResourceOptionFlags.None,
        });

    ID3D11Texture2D 暂存(int w, int h) =>
        设备.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.R32G32B32A32_Float,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging, BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
        });

    ID3D11Texture2D 暂存格式(int w, int h, Format 式) =>
        设备.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 式,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging, BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
        });

    const string 色HLSL = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
float s2l(float c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
[numthreads(16, 10, 1)]
void color(uint3 id : SV_DispatchThreadID)
{
    uint W, H; Src.GetDimensions(W, H);
    uint cw, ch; Dst.GetDimensions(cw, ch);
    if (id.x >= cw || id.y >= ch) return;
    uint x0 = id.x * W / cw, x1 = (id.x + 1) * W / cw;
    uint y0 = id.y * H / ch, y1 = (id.y + 1) * H / ch;
    float3 s = float3(0, 0, 0); float sy = 0; float n = 0;
    for (uint y = y0; y < y1; y++)
        for (uint x = x0; x < x1; x++)
        {
            float3 e = Src.Load(int3(x, y, 0)).rgb;
            s += float3(s2l(e.r), s2l(e.g), s2l(e.b));
            sy += dot(e, float3(0.299, 0.587, 0.114));   // v44 M1 B3: encoded-domain luma block mean (same expr/order as low HLSL)
            n += 1;
        }
    Dst[id.xy] = float4(s / max(n, 1), sy / max(n, 1));   // A = encoded luma block mean (B3 channel)
}";

    const string 图HLSL = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
cbuffer C : register(b0) { int2 Off; int2 Pad; };
[numthreads(16, 8, 1)]
void patch(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 256 || id.y >= 256) return;
    int2 p = int2(Off.x + (int)id.x, Off.y + (int)id.y);
    Dst[id.xy] = Src.Load(int3(p, 0));
}";

    const string 低HLSL = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float> Dst : register(u0);
[numthreads(16, 8, 1)]
void low(uint3 id : SV_DispatchThreadID)
{
    uint W, H; Src.GetDimensions(W, H);
    uint cw, ch; Dst.GetDimensions(cw, ch);
    if (id.x >= cw || id.y >= ch) return;
    uint x0 = id.x * W / cw, x1 = (id.x + 1) * W / cw;
    uint y0 = id.y * H / ch, y1 = (id.y + 1) * H / ch;
    float s = 0; float n = 0;
    for (uint y = y0; y < y1; y++)
        for (uint x = x0; x < x1; x++)
        {
            float4 c = Src.Load(int3(x, y, 0));
            s += dot(c.rgb, float3(0.299, 0.587, 0.114));
            n += 1;
        }
    Dst[id.xy] = s / max(n, 1);
}";

    // ---- v41 HDR（输入 = R16G16B16A16_FLOAT / scRGB 线性；除以 白参考 后接现有「SDR 白=1」管线）----
    // scRGB 约定 1.0 = 80 nits；Windows HDR 桌面里 SDR 白被映射到 ≈ 白参考（默认 2.5 = 200 nits）。
    // SDR 白（1.0/参考）→ 编码域 ~1.0，与 SDR 路径一致；HDR 高光 >参考 时线性值 >1、编码域也 >1（保留信息）。
    const string 色HLSL_HDR = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
cbuffer H : register(b1) { float White; float M; float P0; float P1; };
float l2s(float c) { c = max(c, 0); return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
[numthreads(16, 10, 1)]
void colorH(uint3 id : SV_DispatchThreadID)
{
    uint W, Hh; Src.GetDimensions(W, Hh);
    uint cw, ch; Dst.GetDimensions(cw, ch);
    if (id.x >= cw || id.y >= ch) return;
    uint x0 = id.x * W / cw, x1 = (id.x + 1) * W / cw;
    uint y0 = id.y * Hh / ch, y1 = (id.y + 1) * Hh / ch;
    float3 s = float3(0, 0, 0); float sy = 0; float n = 0;
    for (uint y = y0; y < y1; y++)
        for (uint x = x0; x < x1; x++)
        {
            float3 e = Src.Load(int3(x, y, 0)).rgb / White;   // scRGB -> linear, SDR white referenced
            s += e;
            sy += dot(float3(l2s(e.r), l2s(e.g), l2s(e.b)), float3(0.299, 0.587, 0.114));   // v44 M1 B3: same expr/order as lowH HLSL
            n += 1;
        }
    Dst[id.xy] = float4(s / max(n, 1), sy / max(n, 1));   // A = encoded luma block mean (B3 channel)
}";

    const string 低HLSL_HDR = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float> Dst : register(u0);
cbuffer H : register(b1) { float White; float M; float P0; float P1; };
float l2s(float c) { c = max(c, 0); return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
[numthreads(16, 8, 1)]
void lowH(uint3 id : SV_DispatchThreadID)
{
    uint W, Hh; Src.GetDimensions(W, Hh);
    uint cw, ch; Dst.GetDimensions(cw, ch);
    if (id.x >= cw || id.y >= ch) return;
    uint x0 = id.x * W / cw, x1 = (id.x + 1) * W / cw;
    uint y0 = id.y * Hh / ch, y1 = (id.y + 1) * Hh / ch;
    float s = 0; float n = 0;
    for (uint y = y0; y < y1; y++)
        for (uint x = x0; x < x1; x++)
        {
            float3 e = Src.Load(int3(x, y, 0)).rgb / White;
            float3 enc = float3(l2s(e.r), l2s(e.g), l2s(e.b));   // encoded domain, same as SDR low map
            s += dot(enc, float3(0.299, 0.587, 0.114));
            n += 1;
        }
    Dst[id.xy] = s / max(n, 1);
}";

    const string 凹HLSL = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
cbuffer C : register(b0) { int2 Off; int2 Size; float White; int Hdr; int2 Pad; };
float l2s(float c) { c = max(c, 0); return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
[numthreads(16, 8, 1)]
void fovgrab(uint3 id : SV_DispatchThreadID)
{
    if ((int)id.x >= Size.x || (int)id.y >= Size.y) return;
    float4 c = Src.Load(int3(Off.x + (int)id.x, Off.y + (int)id.y, 0));
    float3 e;
    if (Hdr == 1)
    {
        // HDR (scRGB linear, logical R,G,B): divide by white ref, then encode; dst B8G8R8A8 memory = [B,G,R,A]
        e = saturate(c.rgb / max(White, 0.001));
        e = float3(l2s(e.r), l2s(e.g), l2s(e.b));
    }
    else
    {
        // SDR: shader Load on BGRA returns logical RGBA; write logical rgb -> dst memory [B,G,R,A] (true BGRA8).
        // v44.6fix G1: writing c.bgr double-swapped channels (memory was RGBA); fixed to true BGRA8.
        // Pure format conversion (no sRGB decode / white-ref); value = round(encoded*255).
        e = c.rgb;
    }
    Dst[id.xy] = float4(clamp(e, 0.0, 1.0), 1.0);
}";

    /// <summary>
    /// v42：通用凹抓取（任意 w×h ≤256²，1:1，BGRA8 输出）。一次 compute pass + 一次 map（与瓦片同法）。
    /// 值域：SDR = 纯格式转换 `round(clamp(编码域,0,1)×255)`（不做白参考归一/色调映射，A1）；
    /// HDR 代理 = scRGB/白参考→编码后截断（旗标 bit5 由调用方标"截断代理"）。
    /// 输出 出.Length 必须 ≥ w*h*4；返回 false=参数非法/管线未就绪。
    /// </summary>
    public bool 抓凹(int sx, int sy, int w, int h, byte[] 出)
    {
        if (凹着色 == null || 凹UAV == null || 凹暂 == null || 凹CB == null || 景SRV == null) return false;
        if (w <= 0 || h <= 0 || w > 图边 || h > 图边) return false;
        if (出 == null || 出.Length < w * h * 4) return false;
        if (sx < 0) sx = 0; if (sy < 0) sy = 0;
        if (sx + w > 屏宽) sx = Math.Max(0, 屏宽 - w);
        if (sy + h > 屏高) sy = Math.Max(0, 屏高 - h);
        上下文.UpdateSubresource(new[] { new 凹常量 { Sx = sx, Sy = sy, W = w, H = h, White = (float)白参考, Hdr = HDR模式 ? 1 : 0 } }, 凹CB, 0, 0, 0, null);
        上下文.CSSetShader(凹着色, null, 0);
        上下文.CSSetConstantBuffers(0, 1, new[] { 凹CB });
        上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new[] { 凹UAV });
        上下文.Dispatch((uint)((w + 15) / 16), (uint)((h + 7) / 8), 1u);
        上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null! });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null! });
        上下文.CopyResource(凹暂, 凹纹);
        unsafe
        {
            上下文.Map(凹暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mm);
            byte* 起 = (byte*)mm.DataPointer;
            int 行B = w * 4;
            fixed (byte* d = 出)
            {
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(起 + y * (int)mm.RowPitch, d + y * 行B, 行B, 行B);
            }
            上下文.Unmap(凹暂, 0);
        }
        return true;
    }

    const string 图HLSL_HDR = @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
cbuffer C : register(b0) { int2 Off; int2 Pad; };
cbuffer H : register(b1) { float White; float M; float P0; float P1; };
float l2s(float c) { c = max(c, 0); return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
[numthreads(16, 8, 1)]
void patchH(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 256 || id.y >= 256) return;
    int2 p = int2(Off.x + (int)id.x, Off.y + (int)id.y);
    float3 e = Src.Load(int3(p, 0)).rgb / White;
    Dst[id.xy] = float4(l2s(e.r), l2s(e.g), l2s(e.b), 1);
}";

    /// <summary>
    /// 抓一帧。返回值语义 = **管线是否活着**（不是"有没有新帧"）：
    ///   · 有新帧 → 本次成功取到新桌面帧，三张底图已更新，返回 true；
    ///   · WAIT_TIMEOUT（桌面没变，正常）→ 超时数++、不截断补丁链（有帧时补一张旧景，跳视/请求用），返回 true；
    ///   · 真失败（access lost 等）→ 抓失败++，连续失败 50 次算眼死；**不补旧帧**，返回 (连败<50 && 有帧[0])。
    /// 调用方用 <see cref="有新帧"/> 区分「本槽是否真拿到新帧」；用返回 false 判眼死。
    /// </summary>
    public bool 抓(long t)
    {
        有新帧 = false;
        帧信息有效 = false;
        var 果 = 复制.AcquireNextFrame(8, out var 帧信息, out var 资源);
        if (果.Failure)
        {
            // 0x887A0027 = DXGI_ERROR_WAIT_TIMEOUT：桌面没变，不是掉线
            if (果.Code == unchecked((int)0x887A0027))
            {
                超时数++; 连败 = 0;
                if (有帧[0]) { 补丁趟(t); return true; }     // 旧 景 补一张（只在强制/到点时才真发）
                return false;                                // 还没见过画面
            }
            抓失败++; 连败++;                                // 真失败才计数
            return 连败 < 50 && 有帧[0];
        }
        连败 = 0;

        // v36：保留帧信息（LastPresentTime=QPC、AccumulatedFrames、ProtectedContentMaskedOut）。
        // 注意：只有鼠标更新时 LastPresentTime/AccumulatedFrames 为 0，那不算桌面更新，主 不计数。
        if (帧信息.LastPresentTime != 0)
        {
            帧LastPresentTime = 帧信息.LastPresentTime;
            帧AccumulatedFrames = 帧信息.AccumulatedFrames;
            帧保护内容 = 帧信息.ProtectedContentMaskedOut;
            帧信息有效 = true;
        }

        using (资源)
        {
            using var 帧 = 资源.QueryInterface<ID3D11Texture2D>();
            // v41 权威口径：首帧用 **ID3D11Texture2D.GetDesc().Format 的真实值**核对（不是请求数组、不是描述符）。
            var 实式 = 帧.Description.Format;
            if (!首帧已报)
            {
                首帧已报 = true;
                bool 与请求一致 = 实式 == 抓帧格式;
                if (!与请求一致)
                {
                    switch (实式)
                    {
                        case Format.R16G16B16A16_Float: 抓帧格式 = 实式; HDR模式 = true; break;
                        case Format.B8G8R8A8_UNorm: 抓帧格式 = 实式; HDR模式 = false; break;
                        default: break;   // 其他格式：保持请求值，下面打印告警
                    }
                    重建景();
                }
                Console.WriteLine($"[眼] v41 首帧实测 GetDesc.Format={实式}（请求={请求描述}，Output1={用Output1}）" +
                    (与请求一致 ? "，一致" : "，与请求不一致→已按实测纠正") + $" → 模式={(HDR模式 ? "HDR/scRGB" : "SDR")}");
            }
            上下文.CopyResource(景, 帧);
            复制.ReleaseFrame();
        }
        有新帧 = true;
        上次新帧时刻 = t;
        if (HDR模式 && 眼CB != null)
            上下文.UpdateSubresource(new[] { new 眼常量 { 白 = (float)白参考, 模式 = 1, P0 = 0, P1 = 0 } }, 眼CB, 0, 0, 0, null);
        if (HDR模式 && !探针完成) HDR首帧探针();

        // 低分辨率亮度（320×200）：给光流做底图（v41：HDR=scRGB→/白参考→sRGB 编码域 luma；SDR 原路径）
        var 用低 = HDR模式 ? 低着色HDR : 低着色;
        if ((低图独立 || 低图校验) && 用低 != null && 低UAV != null && 低暂 != null)
        {
            上下文.CSSetShader(用低, null, 0);
            if (HDR模式) 上下文.CSSetConstantBuffers(1, 1, new[] { 眼CB });
            上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
            上下文.CSSetUnorderedAccessViews(0, 1, new[] { 低UAV });
            上下文.Dispatch((低宽 + 15) / 16, (低高 + 7) / 8, 1);
            上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null! });
            上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null! });
            if (HDR模式) 上下文.CSSetConstantBuffers(1, 1, new ID3D11Buffer[] { null! });
            上下文.CopyResource(低暂, 低图);
            Array.Copy(低, 低旧, 低.Length);
            unsafe
            {
                上下文.Map(低暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mm);
                byte* 起 = (byte*)mm.DataPointer;
                for (int y = 0; y < 低高; y++)
                {
                    float* 行 = (float*)(起 + y * (int)mm.RowPitch);
                    for (int x = 0; x < 低宽; x++) 低[y * 低宽 + x] = 行[x];
                }
                上下文.Unmap(低暂, 0);
            }
            低有旧 = true;
        }

        // 线性 RGB 底图（320×200）：颜色统计用（v41：HDR 时 scRGB/白参考 → 线性，SDR 白=1 的同一管线）
        var 用色 = HDR模式 ? 色着色HDR : 色着色;
        if (用色 != null && 色UAV != null && 色暂 != null)
        {
            上下文.CSSetShader(用色, null, 0);
            if (HDR模式) 上下文.CSSetConstantBuffers(1, 1, new[] { 眼CB });
            上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
            上下文.CSSetUnorderedAccessViews(0, 1, new[] { 色UAV });
            上下文.Dispatch((低宽 + 15) / 16, (低高 + 9) / 10, 1);
            上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null! });
            上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null! });
            if (HDR模式) 上下文.CSSetConstantBuffers(1, 1, new ID3D11Buffer[] { null! });
            上下文.CopyResource(色暂, 色图);
            unsafe
            {
                上下文.Map(色暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mm);
                byte* 起 = (byte*)mm.DataPointer;
                for (int y = 0; y < 低高; y++)
                {
                    float* 行 = (float*)(起 + y * (int)mm.RowPitch);
                    for (int x = 0; x < 低宽; x++)
                    {
                        int o = (y * 低宽 + x) * 4;
                        色线[o] = 行[x * 4]; 色线[o + 1] = 行[x * 4 + 1];
                        色线[o + 2] = 行[x * 4 + 2]; 色线[o + 3] = 行[x * 4 + 3];
                    }
                }
                上下文.Unmap(色暂, 0);
            }
        }
        色线已回读 = true;   // v44.2d：显式回读完成标志（纯黑帧也置位；替代主.cs 的"首块全 0"哨兵）

        // v44 M1 B3：默认低图 = 色线 A 通道（编码域 luma 块均值；HLSL 与 低HLSL 同表达式/同累加顺序）→ G1 逐值 0 差
        if (!低图独立)
        {
            Array.Copy(低, 低旧, 低.Length);
            if (低图校验)
            {
                double 最大差 = 0; int 超 = 0;
                for (int i = 0; i < 低宽 * 低高; i++)
                {
                    double d = Math.Abs(色线[i * 4 + 3] - 低[i]);
                    if (d > 最大差) 最大差 = d;
                    if (d > 1e-7) 超++;
                }
                Console.WriteLine($"[v44校验] 低图=A vs 独立 maxAbs={最大差:E3} 超1e-7={超}/{低宽 * 低高}（G1 0 差判据）");
            }
            for (int i = 0; i < 低宽 * 低高; i++) 低[i] = 色线[i * 4 + 3];
            低有旧 = true;
        }

        补丁趟(t);
        采集数++;              // = 新帧率（不是抓帧尝试数）
        有帧[0] = true;
        return true;
    }

    /// <summary>
    /// 1:1 补丁（v37 / 图道 v2）：视点处原生 256×256，从当前 景 抓一张。
    /// 门控 = **强制**（跳视/请求/控制改视点，每帧最多消费一次 → 跳视强制 ≤1 张/帧）
    ///      ‖ **满速**（仅 H2 压测）
    ///      ‖ 距上次补丁 ≥100 ms（默认 10 Hz；由槽时基定，**静止桌面/超时复用旧帧也照出**）。
    /// 代价：静止 10 Hz 复读同一像素 ≈10.0 MiB/s（已计入预算 71.0）；H2 满速 ≈121 仅压测。
    /// 旗标 bit0=左上被 clamp 过、bit1=复用旧帧（超时路径：帧时刻停在最近真新帧，消费者不得当时刻量）。
    /// </summary>
    void 补丁趟(long t)
    {
        if (!有帧[0] || 瓦片模式) return;   // v42 P6 互斥：瓦片模式停写 Patch2（不产生 10.0 MiB/s 回读）
        var 用图 = HDR模式 ? 图着色HDR : 图着色;
        bool 强制 = 补丁要抓; 补丁要抓 = false;      // 强制每帧最多 1 张
        if (!(强制 || 补丁满速 || t - 上次补丁时刻 >= 100_000)) return;
        bool 复用旧帧 = !有新帧;

        int 想x = 视点x - 图边 / 2, 想y = 视点y - 图边 / 2;
        int ox = Math.Clamp(想x, 0, Math.Max(0, 屏宽 - 图边));
        int oy = Math.Clamp(想y, 0, Math.Max(0, 屏高 - 图边));
        if (补丁关)
        {
            // v44.2 K：关档跳过旧浮点 Patch Pass（不渲染图纹/不回读 float），只走 抓凹→BGRA8；
            // v44.6fix G1：BGRA8 字节序 = B,G,R,A（真 BGRA8 内存序）；补丁 float 仍按 RGBA 语义重建（见下）。
            if (!关档已报) { 关档已报 = true; Console.WriteLine("  [PATCH2] 关档：跳过旧浮点补丁 Pass，仅 抓凹 256² BGRA8（slot0；SDR 0 差，HDR 已知差异）"); }
            // v44.6fix G4（A6）：静止跳过——无新帧的 10Hz 超时拍、凹区域未变、非强制/非满速时不再重抓同一 256²。
            // 有帧路径与改前逐位一致；上次补丁时刻照样推进，保证有帧时下一次抓取时机不变（10Hz 节拍不变）。
            if (复用旧帧 && !强制 && !补丁满速 && ox == 补丁x && oy == 补丁y && 上次新帧时刻 <= 上次补丁时刻)
            {
                上次补丁时刻 = t;
                return;
            }
            if (抓凹(ox, oy, 图边, 图边, 补丁BGRA))
            {
                // v44.6fix G1：补丁BGRA = 真 BGRA8 内存序（B,G,R,A）；补丁 float 语义仍为 RGBA（下游 luma/对照/存帧口径不变）
                for (int p = 0; p < 图边 * 图边; p++)
                {
                    int o = p * 4;
                    补丁[o] = 补丁BGRA[o + 2] / 255f;       // R
                    补丁[o + 1] = 补丁BGRA[o + 1] / 255f;   // G
                    补丁[o + 2] = 补丁BGRA[o] / 255f;       // B
                    补丁[o + 3] = 补丁BGRA[o + 3] / 255f;   // A
                }
                补丁x = ox; 补丁y = oy; 补丁新 = true;
                补丁旗标 = ((ox != 想x || oy != 想y) ? 1 : 0) | (复用旧帧 ? 2 : 0);
                补丁原因 = 强制 ? 2 : (补丁满速 ? 5 : (复用旧帧 ? 3 : 1));
                上次补丁时刻 = t;
            }
            return;
        }
        if (用图 == null || 图UAV == null || 图暂 == null) return;
        上下文.UpdateSubresource(new[] { new 图常量 { Ox = ox, Oy = oy, P0 = 0, P1 = 0 } }, 图CB, 0, 0, 0, null);
        上下文.CSSetShader(用图, null, 0);
        上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new[] { 图UAV });
        上下文.CSSetConstantBuffers(0, 1, new[] { 图CB });
        if (HDR模式) 上下文.CSSetConstantBuffers(1, 1, new[] { 眼CB });
        上下文.Dispatch(16, 32, 1);
        上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null! });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null! });
        if (HDR模式) 上下文.CSSetConstantBuffers(1, 1, new ID3D11Buffer[] { null! });
        上下文.CopyResource(图暂, 图纹);
        unsafe
        {
            上下文.Map(图暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mm);
            byte* 起 = (byte*)mm.DataPointer;
            for (int y = 0; y < 图边; y++)
            {
                float* 行 = (float*)(起 + y * (int)mm.RowPitch);
                for (int x = 0; x < 图边; x++)
                {
                    int o = (y * 图边 + x) * 4;
                    补丁[o] = 行[x * 4]; 补丁[o + 1] = 行[x * 4 + 1];
                    补丁[o + 2] = 行[x * 4 + 2]; 补丁[o + 3] = 行[x * 4 + 3];
                }
            }
            上下文.Unmap(图暂, 0);
        }
        补丁x = ox; 补丁y = oy; 补丁新 = true;
        补丁旗标 = ((ox != 想x || oy != 想y) ? 1 : 0) | (复用旧帧 ? 2 : 0);
        补丁原因 = 强制 ? 2 : (补丁满速 ? 5 : (复用旧帧 ? 3 : 1));
        上次补丁时刻 = t;
    }

    /// <summary>
    /// v38：强制补一张 1:1 补丁（自主跳视当槽出图用）。只是「置强制位 + 复用 补丁趟」的 1 行包装：
    /// 补丁趟 内部仍保证 ≤1 张/帧，并写 补丁新/补丁x/y/补丁原因=2（跳视当帧）；调用方负责随后发布到 图道。
    /// </summary>
    public void 强制补丁(long t)
    {
        if (!有帧[0]) return;
        补丁要抓 = true;
        补丁趟(t);
    }

    public void Dispose()
    {
        瓦着色?.Dispose(); 瓦UAV?.Dispose(); 瓦CB?.Dispose(); 瓦纹?.Dispose(); 瓦暂?.Dispose();
        低着色?.Dispose(); 低着色HDR?.Dispose(); 低UAV?.Dispose(); 低图?.Dispose(); 低暂?.Dispose();
        色着色?.Dispose(); 色着色HDR?.Dispose(); 色UAV?.Dispose(); 色图?.Dispose(); 色暂?.Dispose();
        图着色?.Dispose(); 图着色HDR?.Dispose(); 图UAV?.Dispose(); 图CB?.Dispose(); 眼CB?.Dispose(); 图纹?.Dispose(); 图暂?.Dispose();
        凹着色?.Dispose(); 凹UAV?.Dispose(); 凹CB?.Dispose(); 凹纹?.Dispose(); 凹暂?.Dispose();
        景SRV?.Dispose(); 景?.Dispose();
        复制?.Dispose(); 上下文?.Dispose(); 设备?.Dispose();
    }
}
