using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace 感官;

/// <summary>
/// v44.7g2r P1：NVOF（NVIDIA 硬件光流）运动底子。
///
/// 链路（与调研原型 probe09/probe10 同一条，已实测）：
///   低图 320×200（CPU float，编码域 luma）→ 8bit 量化 → cuMemcpy2D 上传到 NVOF CUDA 输入缓冲
///   → nvofapi64.dll CUDA 接口（公开头 ABI v2.0）execute → 160×100 S10.5 流 + 160×100 UINT8 代价
///   → CUDA 设备指针经 cuMemcpy2D 写进已注册的 D3D11 纹理（R16G16_SINT / R8_UNORM）
///   → D3D11 计算着色器 GPU 内归约：160×100 → 32×20（逐格 5×5 中位 + 离散度 + 代价 → 置信/有效位；
///     v44.7-merge-fix：另做**运动子集聚合**——少数清楚快于噪声底且同向的向量构成运动证据时，
///     用子集均值作为格速度，避免小移动窗/细边被逐格中位吃掉）
///   → 统计着色器再归约成 16 B 全局统计 → 只回读 32×20 float2（5,120 B）+ 16 B。
///
/// 方向/符号（实测）：NVOF（输入=当前帧, 参考=上一帧）返回 = −(内容位移)，单位 低px/帧。
/// 产品口径：vx = −NVOF×400 px/s（低图 1px = 8 屏px，50 Hz）。本类输出的 网格x/网格y 已换算成 px/s。
///
/// 无效格：网格x/网格y = NaN（沿用 Flow2 的 NaN 有效位约定）。置信 ∈[0,1]，另出全局统计：
///   有效比/均速/置信均/低信占比（低信 = 置信 &lt; 0.3 占有效格比例）。
///
/// 回退：本类初始化失败（无 NVIDIA / 驱动/DLL 缺失 / 互操作失败）时 已初始化=false，
/// 主.cs 自动切回旧 CPU 块匹配（--光流=旧块流 同一条路），不静默降级也不崩。
///
/// 资源：CUDA 上下文实测 +≈99 MiB、NVOF 会话+buffer ≈+7 MiB（原型实测，本机复测见证据）。
/// 回读：稳态每帧 5,120 B + 16 B；0 大图回读（输入是已在 CPU 的低图，不新增回读）。
/// </summary>
static class Nvof
{
    public const int 流宽 = 320, 流高 = 200;              // NVOF 输入分辨率 = 产品低图
    public const int 网格X = 32, 网格Y = 20, 网格总 = 网格X * 网格Y;   // 产品 32×20 格
    public const int 输出格 = 2;                          // outGridSize=2 → 160×100（5×5 整除 32×20）
    public const int 流格宽 = 流宽 / 输出格, 流格高 = 流高 / 输出格;   // 160×100
    public const int 回读B = 网格总 * 8 + 16;             // 5,136 B/帧（5,120 载荷 + 16 统计）

    // ---------------- 公开状态 ----------------
    /// <summary>初始化成功且未关闭。</summary>
    public static bool 已初始化 { get; private set; }
    /// <summary>状态一行（启动行/失败原因）。</summary>
    public static string 状态 = "未初始化";
    /// <summary>CUDA 设备名（启动行）。</summary>
    public static string 设备名 = "";
    /// <summary>32×20 格速度 vx（px/s；+右）。NaN = 该格无效。</summary>
    public static readonly float[] 网格x = new float[网格总];
    /// <summary>32×20 格速度 vy（px/s；+下）。NaN = 该格无效。</summary>
    public static readonly float[] 网格y = new float[网格总];
    /// <summary>32×20 格置信（0..1；无效格 = 0）。</summary>
    public static readonly float[] 网格置信 = new float[网格总];
    /// <summary>本帧 GPU 统计：有效格比例。</summary>
    public static float 有效比;
    /// <summary>本帧 GPU 统计：有效格平均速度 px/s。</summary>
    public static float 均速;
    /// <summary>本帧 GPU 统计：有效格平均置信。</summary>
    public static float 置信均;
    /// <summary>本帧 GPU 统计：有效格里置信 &lt;0.3 的占比。</summary>
    public static float 低信占比;
    /// <summary>初始化时实测显存增量（MiB，CUDA 上下文 + NVOF 会话 + buffer）。</summary>
    public static double 显存增量MiB;
    /// <summary>回读累计字节（自初始化）。</summary>
    public static long 回读字节;
    /// <summary>成功出流的帧数。</summary>
    public static long 帧数;
    /// <summary>最近一帧：NVOF execute+sync 毫秒。</summary>
    public static double 上次引擎ms;
    /// <summary>最近一帧：CUDA→D3D11 拷贝 + GPU 归约 毫秒。</summary>
    public static double 上次归约ms;
    /// <summary>最近一帧：回读（3 次 map）毫秒。</summary>
    public static double 上次回读ms;
    /// <summary>累计丢帧（execute/互操作失败次数；成功后清零）。</summary>
    public static long 失败数;

    // ---- 有效位/置信门（自测标定；--光流:代价门=/--光流:散门= 可覆盖）----
    /// <summary>代价门（0..255，NVOF 8bit cost，越高越宽松）。</summary>
    public static float 代价门 = 200f;
    /// <summary>离散度门（低px/帧；25 个向量相对中位的平均绝对偏差）。</summary>
    public static float 散门 = 0.5f;
    /// <summary>速度门（低px/帧；单格中位速度上限，防水面/噪声病态输入）。</summary>
    public static float 速门低px = 40f;

    // ---- v44.7-merge-fix：运动子集聚合门（L1 默认回归修复）----
    // 根因：220px 小移动窗在 32×20 格（每格 80 屏px）里只占少数向量，逐格 5×5 中位被静止背景吃掉；
    // 640 输入更差（每格覆盖更大的均匀红窗内部）。旧块流能过是因为它把窗边小运动作为有效块。
    // 修复：25 个抽样的 |v| 超过运动门 → 构成运动子集；数量/方向相干达标 → 用子集均值作格速度
    //（不再要求 MAD 小，MAD 只用于旧的中位路径）。平坦格仍由 主.cs Pass A 方差门丢弃（均匀区无可测运动信息）。
    /// <summary>运动子集门（低px/帧）：|v| 超过它的抽样算运动证据。0.6 低px/帧 = 320 输入 240px/s、640 输入 120px/s。</summary>
    public static float 运动门低px = 0.6f;
    /// <summary>运动子集最少抽样数（25 个中）。</summary>
    public static int 运动最少 = 3;
    /// <summary>运动子集方向相干门（||Σ单位向量||/n；1=完全同向）。</summary>
    public static float 运动相干 = 0.7f;

    // ---------------- CUDA 常量 ----------------
    const int CU_SUCCESS = 0;
    const int CU_MEMTYPE_HOST = 1, CU_MEMTYPE_DEVICE = 2, CU_MEMTYPE_ARRAY = 3;
    const uint CU_GRAPHICS_REGISTER_FLAGS_NONE = 0;

    // NVOF 常量（公开头 v2.0 枚举值）
    const uint NV_OF_API_VERSION_V2 = 32;      // (2<<4)|0
    const int GRID_2 = 2, HINT_2 = 2, MODE_OF = 1, PERF_MEDIUM = 10;
    const int BUF_INPUT = 1, BUF_OUTPUT = 2, BUF_COST = 4;
    const int FMT_GRAY8 = 1, FMT_SHORT2 = 5, FMT_UINT8 = 7;
    const int CU_BUFFER_CUDEVICEPTR = 2;
    const int NV_OF_SUCCESS = 0;

    // ---------------- 结构体（按公开头，布局与原型 ctypes 断言一致） ----------------
    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_INIT_PARAMS
    {
        public uint width, height;
        public int outGridSize, hintGridSize, mode, perfLevel;
        public int enableExternalHints, enableOutputCost;
        public IntPtr hPrivData;
        public int disparityRange, enableRoi;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_BUFFER_DESCRIPTOR
    {
        public uint width, height;
        public int bufferUsage, bufferFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_EXECUTE_INPUT_PARAMS
    {
        public IntPtr inputFrame, referenceFrame, externalHints;
        public int disableTemporalHints;
        public uint padding;
        public IntPtr hPrivData;
        public uint padding2, numRois;
        public IntPtr roiData;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_EXECUTE_OUTPUT_PARAMS
    {
        public IntPtr outputBuffer, outputCostBuffer, hPrivData;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_CUDA_BUFFER_STRIDE
    {
        public uint strideXInBytes, strideYInBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_CUDA_BUFFER_STRIDE_INFO
    {
        public NV_OF_CUDA_BUFFER_STRIDE s0, s1, s2;
        public uint numPlanes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CUDA_MEMCPY2D
    {
        public nuint srcXInBytes, srcY;
        public int srcMemoryType;
        public IntPtr srcHost;
        public ulong srcDevice;
        public IntPtr srcArray;
        public nuint srcPitch;
        public nuint dstXInBytes, dstY;
        public int dstMemoryType;
        public IntPtr dstHost;
        public ulong dstDevice;
        public IntPtr dstArray;
        public nuint dstPitch;
        public nuint WidthInBytes, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NvOfCUDAFunctionList
    {
        public IntPtr nvCreateOpticalFlowCuda, nvOFInit, nvOFCreateGPUBufferCuda, nvOFGPUBufferGetCUarray,
                      nvOFGPUBufferGetCUdeviceptr, nvOFGPUBufferGetStrideInfo, nvOFSetIOCudaStreams,
                      nvOFExecute, nvOFDestroyGPUBufferCuda, nvOFDestroy, nvOFGetLastError, nvOFGetCaps;
    }

    // ---------------- nvcuda.dll / nvofapi64.dll ----------------
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuCtxSynchronize")]
    static extern int cuCtxSynchronize();
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuCtxDestroy_v2")]
    static extern int cuCtxDestroy_v2(IntPtr ctx);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuD3D11CtxCreate_v2")]
    static extern int cuD3D11CtxCreate_v2(out IntPtr ctx, out int cudaDevice, uint flags, IntPtr d3d11Device);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuDeviceGet(out int device, int ordinal);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuDeviceGetName(byte[] name, int len, int device);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuMemGetInfo_v2")]
    static extern int cuMemGetInfo_v2(out nuint free, out nuint total);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGraphicsD3D11RegisterResource(out IntPtr resource, IntPtr d3dResource, uint flags);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGraphicsUnregisterResource(IntPtr resource);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGraphicsMapResources(uint count, IntPtr resources, IntPtr stream);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGraphicsUnmapResources(uint count, IntPtr resources, IntPtr stream);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGraphicsSubResourceGetMappedArray(out IntPtr array, IntPtr resource, uint arrayIndex, uint mipLevel);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuMemcpy2D_v2")]
    static extern int cuMemcpy2D_v2(ref CUDA_MEMCPY2D copy);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGetErrorName(int error, out IntPtr name);

    [DllImport("nvofapi64.dll", CallingConvention = CallingConvention.StdCall)]
    static extern int NvOFAPICreateInstanceCuda(uint apiVersion, IntPtr functionList);
    [DllImport("nvofapi64.dll", CallingConvention = CallingConvention.StdCall)]
    static extern int NvOFGetMaxSupportedApiVersion(out uint apiVersion);

    // ---- NVML（nvml.dll，驱动自带）：进程显存增量实测（含 CUDA 上下文；cuMemGetInfo 只能在上下文内查）----
    [StructLayout(LayoutKind.Sequential)]
    struct NvmlMemory
    {
        public ulong total, free, used;
    }
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlInit_v2")]
    static extern int nvmlInit_v2();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlShutdown();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
    static IntPtr _nvmlDevice;
    static bool _nvml可用;

    static void Nvml开始()
    {
        try
        {
            if (nvmlInit_v2() != 0) return;
            if (nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) != 0) return;
            _nvml可用 = true;
        }
        catch (Exception) { _nvml可用 = false; }
    }

    static double Nvml用量MiB()
    {
        if (!_nvml可用) return -1;
        try
        {
            if (nvmlDeviceGetMemoryInfo(_nvmlDevice, out var m) != 0) return -1;
            return m.used / (1024.0 * 1024.0);
        }
        catch (Exception) { return -1; }
    }

    /// <summary>v44.7-merge：NVML 设备级显存用量（MiB；失败 -1）。供 640 输入档测初始化增量，
    /// 与 320 档同一 NVML 口径（设备级，同机他进程会影响绝对值，增量仍可用）。幂等初始化。</summary>
    internal static double 显存用量MiB公开()
    {
        if (!_nvml可用) Nvml开始();
        return Nvml用量MiB();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_CREATE(IntPtr ctx, out IntPtr hof);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_INIT(IntPtr hof, ref NV_OF_INIT_PARAMS p);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_CREATEGPUBUF(IntPtr hof, ref NV_OF_BUFFER_DESCRIPTOR desc, int cudaBufferType, out IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate ulong PFN_GETPTR(IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_STRIDE(IntPtr buf, ref NV_OF_CUDA_BUFFER_STRIDE_INFO si);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_EXEC(IntPtr hof, ref NV_OF_EXECUTE_INPUT_PARAMS inP, ref NV_OF_EXECUTE_OUTPUT_PARAMS outP);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_DESTROYBUF(IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_DESTROY(IntPtr hof);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int PFN_GETCAPS(IntPtr hof, int cap, IntPtr values, ref uint numValues);

    // ---------------- 状态 ----------------
    static ID3D11Device 设备;
    static ID3D11DeviceContext 上下文;
    static IntPtr _cudaCtx;
    static IntPtr _会话;
    static string 阶段 = "";   // 初始化阶段（失败时打在状态里）
    static PFN_CREATE _fnCreate;
    static PFN_INIT _fnInit;
    static PFN_CREATEGPUBUF _fnCreateBuf;
    static PFN_GETPTR _fnGetPtr;
    static PFN_STRIDE _fnStride;
    static PFN_EXEC _fnExec;
    static PFN_DESTROYBUF _fnDestroyBuf;
    static PFN_DESTROY _fnDestroy;
    static PFN_GETCAPS _fnGetCaps;

    static IntPtr _缓冲A, _缓冲B;          // 输入/参考（GRAYSCALE8，NVOF 句柄）
    static IntPtr _缓冲A指, _缓冲B指;      // 对应 CUdeviceptr（cuMemcpy2D 用）
    static int _缓冲A步长, _缓冲B步长;
    static IntPtr _输出Buf, _代价Buf;      // 输出 SHORT2 / 代价 UINT8（NVOF 句柄）
    static IntPtr _输出指, _代价指;        // 对应 CUdeviceptr
    static int _输出步长, _代价步长;
    static bool _有前帧;
    static bool _下用A;
    static readonly byte[] _低字节 = new byte[流宽 * 流高];
    static readonly byte[] _旧字节 = new byte[流宽 * 流高];
    static readonly byte[] _临时字节 = new byte[流格宽 * 流格高 * 4];

    // D3D11 侧（流/代价纹理由 CUDA 写，D3D11 只读 SRV；归约结果走 UAV+staging）
    static ID3D11Texture2D _流纹;        // 160×100 R16G16_SINT（SRV；CUDA 注册写）
    static ID3D11Texture2D _代价纹;      // 160×100 R8_UNORM  （SRV；CUDA 注册写）
    static ID3D11ShaderResourceView _流纹SRV, _代价纹SRV;
    static IntPtr _流资源, _代价资源;    // CUgraphicsResource
    static ID3D11Texture2D _网格x纹, _网格y纹, _置信纹;      // 32×20 R32_FLOAT（UAV 写 / SRV 读）
    static ID3D11UnorderedAccessView _网格xUAV, _网格yUAV, _置信UAV;
    static ID3D11ShaderResourceView _网格xSRV, _网格ySRV, _置信SRV;
    static ID3D11Texture2D _统计纹;      // 1×1 R32G32B32A32_FLOAT（UAV 写）
    static ID3D11UnorderedAccessView _统计UAV;
    static ID3D11Texture2D _网格x暂, _网格y暂, _统计暂;   // staging（Map 回读）
    static ID3D11ComputeShader _归约着色, _统计着色;
    static readonly float[] _缓x = new float[网格总], _缓y = new float[网格总];
    static readonly float[] _统计 = new float[4];

    // 自测调试通道（额外回读 160×100，仅 --自测光流 用，稳态不开）
    /// <summary>自测：true 时额外回读 160×100 原始流+代价（全流/全代价）。</summary>
    public static bool 调试读;
    static ID3D11Texture2D _全流暂, _全代价暂;
    /// <summary>调试：160×100 原始流（S10.5 整数，[y*160+x]*2 = vx,vy）。</summary>
    public static readonly short[] 全流 = new short[流格宽 * 流格高 * 2];
    /// <summary>调试：160×100 原始代价（0..255）。</summary>
    public static readonly byte[] 全代价 = new byte[流格宽 * 流格高];
    /// <summary>调试回读字节累计。</summary>
    public static long 调试回读字节;

    // ================= 初始化 =================
    /// <summary>用 眼 的 D3D11 设备建 CUDA 上下文 + NVOF 会话 + GPU 归约管线。失败返回 false 并写 状态。</summary>
    public static bool 初始化(ID3D11Device d3d设备, ID3D11DeviceContext d3d上下文)
    {
        if (已初始化) return true;
        设备 = d3d设备; 上下文 = d3d上下文;
        try
        {
            // 结构体布局自检（与公开头/原型 ctypes 断言一致；布局漂移会写坏 native 栈）
            if (Marshal.SizeOf<NV_OF_INIT_PARAMS>() != 48 || Marshal.SizeOf<NV_OF_BUFFER_DESCRIPTOR>() != 16
                || Marshal.SizeOf<NV_OF_EXECUTE_INPUT_PARAMS>() != 56 || Marshal.SizeOf<NV_OF_EXECUTE_OUTPUT_PARAMS>() != 24
                || Marshal.SizeOf<CUDA_MEMCPY2D>() != 128 || Marshal.SizeOf<NvOfCUDAFunctionList>() != 12 * IntPtr.Size)
                throw new InvalidOperationException(
                    $"NVOF/CUDA 结构体布局漂移：INIT={Marshal.SizeOf<NV_OF_INIT_PARAMS>()} DESC={Marshal.SizeOf<NV_OF_BUFFER_DESCRIPTOR>()} " +
                    $"EXECIN={Marshal.SizeOf<NV_OF_EXECUTE_INPUT_PARAMS>()} EXECOUT={Marshal.SizeOf<NV_OF_EXECUTE_OUTPUT_PARAMS>()} " +
                    $"MEMCPY2D={Marshal.SizeOf<CUDA_MEMCPY2D>()} FNLIST={Marshal.SizeOf<NvOfCUDAFunctionList>()}");
            阶段 = "显存基线/NVML";
            // ---- 显存基线（NVML，进程无关的总用量）→ 初始化后实测增量（含 CUDA 上下文） ----
            Nvml开始();
            double 显存前用量 = Nvml用量MiB();

            // ---- CUDA 上下文（从 D3D11 设备建，同一 adapter；原型已验证） ----
            阶段 = "cuInit";
            Cuda检查(cuInit(0), "cuInit");
            Cuda检查(cuDeviceGet(out int cudaDev, 0), "cuDeviceGet");
            var 名 = new byte[128];
            if (cuDeviceGetName(名, 名.Length, cudaDev) == CU_SUCCESS)
                设备名 = System.Text.Encoding.ASCII.GetString(名).TrimEnd('\0');

            阶段 = "cuD3D11CtxCreate";
            Cuda检查(cuD3D11CtxCreate_v2(out _cudaCtx, out _, 0, d3d设备.NativePointer), "cuD3D11CtxCreate");
            if (_cudaCtx == IntPtr.Zero) throw new InvalidOperationException("cuD3D11CtxCreate 返回空上下文");

            阶段 = "cuMemGetInfo";
            nuint 上下文后空 = 0;
            Cuda检查(cuMemGetInfo_v2(out 上下文后空, out _), "cuMemGetInfo(上下文后)");

            // ---- NVOF 实例 + CUDA 函数表（公开头 ABI v2.0，实测 12/12 函数） ----
            阶段 = "NVOF实例";
            uint 最高 = 0;
            try { NvOFGetMaxSupportedApiVersion(out 最高); } catch (Exception) { }
            var 函数表 = new NvOfCUDAFunctionList();
            IntPtr 表缓冲 = Marshal.AllocHGlobal(Marshal.SizeOf<NvOfCUDAFunctionList>());
            try
            {
                int st = NvOFAPICreateInstanceCuda(NV_OF_API_VERSION_V2, 表缓冲);
                if (st != NV_OF_SUCCESS) throw new InvalidOperationException($"NvOFAPICreateInstanceCuda(0x{NV_OF_API_VERSION_V2:X}) → NV_OF_STATUS={st}");
                函数表 = Marshal.PtrToStructure<NvOfCUDAFunctionList>(表缓冲);
            }
            finally { Marshal.FreeHGlobal(表缓冲); }
            if (函数表.nvCreateOpticalFlowCuda == IntPtr.Zero) throw new InvalidOperationException("NVOF CUDA 函数表为空");

            _fnCreate = 绑定<PFN_CREATE>(函数表.nvCreateOpticalFlowCuda);
            _fnInit = 绑定<PFN_INIT>(函数表.nvOFInit);
            _fnCreateBuf = 绑定<PFN_CREATEGPUBUF>(函数表.nvOFCreateGPUBufferCuda);
            _fnGetPtr = 绑定<PFN_GETPTR>(函数表.nvOFGPUBufferGetCUdeviceptr);
            _fnStride = 绑定<PFN_STRIDE>(函数表.nvOFGPUBufferGetStrideInfo);
            _fnExec = 绑定<PFN_EXEC>(函数表.nvOFExecute);
            _fnDestroyBuf = 绑定<PFN_DESTROYBUF>(函数表.nvOFDestroyGPUBufferCuda);
            _fnDestroy = 绑定<PFN_DESTROY>(函数表.nvOFDestroy);
            _fnGetCaps = 绑定<PFN_GETCAPS>(函数表.nvOFGetCaps);

            Nv检查(_fnCreate(_cudaCtx, out _会话), "nvCreateOpticalFlowCuda");
            if (_会话 == IntPtr.Zero) throw new InvalidOperationException("nvCreateOpticalFlowCuda 返回空句柄");

            阶段 = "nvOFInit";
            var 初始化 = new NV_OF_INIT_PARAMS
            {
                width = 流宽, height = 流高,
                outGridSize = 输出格, hintGridSize = HINT_2,
                mode = MODE_OF, perfLevel = PERF_MEDIUM,
                enableExternalHints = 0, enableOutputCost = 1,
                hPrivData = IntPtr.Zero, disparityRange = 0, enableRoi = 0,
            };
            Nv检查(_fnInit(_会话, ref 初始化), "nvOFInit");

            // ---- GPU 缓冲：输入/参考 GRAYSCALE8，输出 SHORT2，代价 UINT8 ----
            阶段 = "GPU缓冲";
            _缓冲A = 建缓冲(流宽, 流高, BUF_INPUT, FMT_GRAY8, out _缓冲A步长, out _缓冲A指, "输入A");
            _缓冲B = 建缓冲(流宽, 流高, BUF_INPUT, FMT_GRAY8, out _缓冲B步长, out _缓冲B指, "输入B");
            _输出Buf = 建缓冲(流格宽, 流格高, BUF_OUTPUT, FMT_SHORT2, out _输出步长, out _输出指, "输出");
            _代价Buf = 建缓冲(流格宽, 流格高, BUF_COST, FMT_UINT8, out _代价步长, out _代价指, "代价");

            // ---- D3D11 纹理（流/代价由 CUDA 写）+ 归约/统计管线 ----
            阶段 = "D3D管线";
            建D3D管线();
            阶段 = "CUDA互操作注册";
            建互操作();

            阶段 = "显存收尾";
            nuint 后空 = 0;
            Cuda检查(cuMemGetInfo_v2(out 后空, out _), "cuMemGetInfo(初始化后)");
            double 显存后用量 = Nvml用量MiB();
            if (显存前用量 >= 0 && 显存后用量 >= 0)
                显存增量MiB = Math.Max(0, 显存后用量 - 显存前用量);
            else
                显存增量MiB = Math.Max(0, (double)上下文后空 - (double)后空) / (1024.0 * 1024.0);   // 退路：仅会话+buffer

            已初始化 = true;
            状态 = $"NVOF CUDA 接口 ABI2.0（驱动最高 {(最高 >> 4)}.{最高 & 0xF}）outGrid=2 → {流格宽}×{流格高} → GPU 归约 {网格X}×{网格Y}；" +
                   $"回读 {网格总 * 8}+16 B/帧；显存 +{显存增量MiB:F1} MiB；设备={设备名}";
            return true;
        }
        catch (Exception e)
        {
            状态 = $"NVOF 不可用[阶段={阶段}]：{e.GetType().Name} {e.Message}";
            Console.Error.WriteLine("[NVOF] 初始化失败：" + 状态);
            已初始化 = false;
            try { 清理(); } catch (Exception) { }
            return false;
        }
    }

    static T 绑定<T>(IntPtr p) where T : Delegate
        => (T)Marshal.GetDelegateForFunctionPointer(p, typeof(T));

    static IntPtr 建缓冲(int w, int h, int 用途, int 格式, out int 步长, out IntPtr 设备指针, string 名)
    {
        var 描述 = new NV_OF_BUFFER_DESCRIPTOR { width = (uint)w, height = (uint)h, bufferUsage = 用途, bufferFormat = 格式 };
        Nv检查(_fnCreateBuf(_会话, ref 描述, CU_BUFFER_CUDEVICEPTR, out IntPtr buf), $"nvOFCreateGPUBufferCuda({名})");
        var 步 = new NV_OF_CUDA_BUFFER_STRIDE_INFO();
        Nv检查(_fnStride(buf, ref 步), $"nvOFGPUBufferGetStrideInfo({名})");
        步长 = (int)步.s0.strideXInBytes;
        if (步长 < w) 步长 = w;   // 防御：正常驱动不会小于宽
        设备指针 = (IntPtr)(long)_fnGetPtr(buf);
        if (设备指针 == IntPtr.Zero) throw new InvalidOperationException($"nvOFGPUBufferGetCUdeviceptr({名}) 返回空指针");
        return buf;
    }

    static int 建D3D管线()
    {
        // 流/代价纹理：默认用途 + SRV（CUDA 注册后由 cuMemcpy2D 写）
        _流纹 = 建纹理(流格宽, 流格高, Format.R16G16_SInt, BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None);
        _流纹SRV = 设备.CreateShaderResourceView(_流纹);
        _代价纹 = 建纹理(流格宽, 流格高, Format.R8_UNorm, BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None);
        _代价纹SRV = 设备.CreateShaderResourceView(_代价纹);

        // 32×20 归约输出（UAV 写，SRV 给统计着色器读）
        _网格x纹 = 建纹理(网格X, 网格Y, Format.R32_Float, BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None);
        _网格y纹 = 建纹理(网格X, 网格Y, Format.R32_Float, BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None);
        _置信纹 = 建纹理(网格X, 网格Y, Format.R32_Float, BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None);
        _网格xUAV = 设备.CreateUnorderedAccessView(_网格x纹);
        _网格yUAV = 设备.CreateUnorderedAccessView(_网格y纹);
        _置信UAV = 设备.CreateUnorderedAccessView(_置信纹);
        _网格xSRV = 设备.CreateShaderResourceView(_网格x纹);
        _网格ySRV = 设备.CreateShaderResourceView(_网格y纹);
        _置信SRV = 设备.CreateShaderResourceView(_置信纹);

        _统计纹 = 建纹理(1, 1, Format.R32G32B32A32_Float, BindFlags.UnorderedAccess, ResourceUsage.Default, CpuAccessFlags.None);
        _统计UAV = 设备.CreateUnorderedAccessView(_统计纹);

        // staging（Map 回读：5,120 B + 16 B）
        _网格x暂 = 建纹理(网格X, 网格Y, Format.R32_Float, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _网格y暂 = 建纹理(网格X, 网格Y, Format.R32_Float, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _统计暂 = 建纹理(1, 1, Format.R32G32B32A32_Float, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);

        _归约着色 = 造计算着色器(归约HLSL(), "reduce_main", "NVOF归约");
        _统计着色 = 造计算着色器(统计HLSL(), "stats_main", "NVOF统计");

        if (调试读)
        {
            _全流暂 = 建纹理(流格宽, 流格高, Format.R16G16_SInt, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
            _全代价暂 = 建纹理(流格宽, 流格高, Format.R8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        }
        return 0;
    }

    static ID3D11Texture2D 建纹理(int w, int h, Format 式, BindFlags 绑, ResourceUsage 用, CpuAccessFlags cpu)
        => 设备.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 式,
            SampleDescription = new SampleDescription(1, 0),
            Usage = 用, BindFlags = 绑, CPUAccessFlags = cpu, MiscFlags = ResourceOptionFlags.None,
        });

    static ID3D11ComputeShader 造计算着色器(string 源, string 入口, string 名)
    {
        byte[] 码 = 着色器.编译(源, 入口, 名);
        unsafe { fixed (byte* p = 码) return 设备.CreateComputeShader(p, (nuint)码.Length, null); }
    }

    static void 建互操作()
    {
        Cuda检查(cuGraphicsD3D11RegisterResource(out _流资源, _流纹.NativePointer, CU_GRAPHICS_REGISTER_FLAGS_NONE), "注册流纹");
        Cuda检查(cuGraphicsD3D11RegisterResource(out _代价资源, _代价纹.NativePointer, CU_GRAPHICS_REGISTER_FLAGS_NONE), "注册代价纹");
    }

    /// <summary>归约着色器（GPU 内 160×100 → 32×20）：逐格 5×5 中位（S10.5/32 → 低px/帧）、
    /// 绕中位的平均绝对偏差（离散度）、平均代价；门控 → 有效位（NaN）与置信。
    /// 输出已换算成产品口径 px/s（v = −NVOF×400）。HLSL 源码必须纯 ASCII（着色器.编译 强制）。</summary>
    static string 归约HLSL()
    {
        string src = @"
Texture2D<int2> FlowTx : register(t0);
Texture2D<float> CostTx : register(t1);
RWTexture2D<float> CellX : register(u0);
RWTexture2D<float> CellY : register(u1);
RWTexture2D<float> ConfTx : register(u2);

float med25(float v[25])
{
    float s[25];
    [unroll] for (int i = 0; i < 25; ++i) s[i] = v[i];
    float r = 0.0;
    // [loop] not [unroll]: the 13x25 unrolled median made fxc take ~1.95 s per process start.
    [loop] for (int k = 0; k < 13; ++k)
    {
        float mn = 3.4e38;
        int mi = 0;
        [unroll] for (int j = 0; j < 25; ++j)
        {
            if (s[j] < mn) { mn = s[j]; mi = j; }
        }
        r = mn;
        s[mi] = 3.4e38;
    }
    return r;
}

[numthreads(8, 8, 1)]
void reduce_main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 32 || id.y >= 20) return;
    int cx = (int)id.x;
    int cy = (int)id.y;
    float vx[25];
    float vy[25];
    float costsum = 0.0;
    [unroll] for (int dy = 0; dy < 5; ++dy)
        [unroll] for (int dx = 0; dx < 5; ++dx)
        {
            int fx = cx * 5 + dx;
            int fy = cy * 5 + dy;
            int2 f = FlowTx.Load(int3(fx, fy, 0));
            int k = dy * 5 + dx;
            vx[k] = (float)f.x * 0.03125;
            vy[k] = (float)f.y * 0.03125;
            costsum += CostTx.Load(int3(fx, fy, 0)).r * 255.0;
        }
    float mx = med25(vx);
    float my = med25(vy);
    float madsum = 0.0;
    [unroll] for (int k = 0; k < 25; ++k) madsum += abs(vx[k] - mx) + abs(vy[k] - my);
    float mad = madsum * 0.04;
    float cost = costsum * 0.04;
    float speed = sqrt(mx * mx + my * my);
    // v44.7-merge-fix: motion-preserving subset. A small moving window or a thin moving
    // edge only reaches a few of the 25 vectors of this cell; the plain median equals the
    // static background and erases the motion. If enough vectors are clearly faster than
    // the noise floor and point the same way, use their mean as the cell velocity.
    float2 dirsum = float2(0.0, 0.0);
    float2 velsum = float2(0.0, 0.0);
    int movn = 0;
    [unroll] for (int k2 = 0; k2 < 25; ++k2)
    {
        float sp2 = sqrt(vx[k2] * vx[k2] + vy[k2] * vy[k2]);
        if (sp2 > MOTION_MIN)
        {
            dirsum += float2(vx[k2] / sp2, vy[k2] / sp2);
            velsum += float2(vx[k2], vy[k2]);
            movn++;
        }
    }
    if (movn >= MOTION_NMIN && cost <= COST_GATE)
    {
        float coh = length(dirsum) / (float)movn;
        float2 mv = velsum / (float)movn;
        float msp = length(mv);
        if (coh >= MOTION_COH && msp > MOTION_MIN && msp <= SPEED_GATE)
        {
            CellX[id.xy] = -mv.x * 400.0;
            CellY[id.xy] = -mv.y * 400.0;
            ConfTx[id.xy] = saturate(0.5 + 0.5 * coh);
            return;
        }
    }
    bool ok = (cost <= COST_GATE) && (mad <= MAD_GATE) && (speed <= SPEED_GATE);
    float nanv = asfloat(0x7FC00000);
    if (!ok)
    {
        CellX[id.xy] = nanv;
        CellY[id.xy] = nanv;
        ConfTx[id.xy] = -1.0;
        return;
    }
    float conf = saturate((1.0 - cost * (1.0 / 255.0)) * saturate(1.0 - mad * (1.0 / MAD_GATE)));
    CellX[id.xy] = -mx * 400.0;
    CellY[id.xy] = -my * 400.0;
    ConfTx[id.xy] = conf;
}
";
        // 门控内联成常量（避免常量缓冲/P/Invoke；改门需重建会话，本构建只在启动时定一次）
        return src.Replace("COST_GATE", 代价门.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("MAD_GATE", 散门.ToString("0.####", CultureInfo.InvariantCulture))
                  .Replace("SPEED_GATE", 速门低px.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("MOTION_MIN", 运动门低px.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("MOTION_NMIN", 运动最少.ToString(CultureInfo.InvariantCulture))
                  .Replace("MOTION_COH", 运动相干.ToString("0.###", CultureInfo.InvariantCulture));
    }

    /// <summary>统计着色器：32×20 → 1×1 RGBA32F（有效比, 均速, 置信均, 低信占比）——16 B 回读。</summary>
    static string 统计HLSL() => @"
Texture2D<float> CellX : register(t0);
Texture2D<float> CellY : register(t1);
Texture2D<float> ConfTx : register(t2);
RWTexture2D<float4> Stats : register(u0);

[numthreads(1, 1, 1)]
void stats_main()
{
    float speedsum = 0.0;
    float confsum = 0.0;
    int valid = 0;
    int lowconf = 0;
    for (int y = 0; y < 20; ++y)
        for (int x = 0; x < 32; ++x)
        {
            float vx = CellX[int2(x, y)];
            float vy = CellY[int2(x, y)];
            float c = ConfTx[int2(x, y)];
            if (c < 0.0) continue;   // invalid cell marker: confidence channel = -1 (do not rely on isnan semantics)
            valid++;
            speedsum += sqrt(vx * vx + vy * vy);
            confsum += c;
            if (c < 0.3) lowconf++;
        }
    float n = max((float)valid, 1.0);
    Stats[int2(0, 0)] = float4((float)valid / 640.0, speedsum / n, confsum / n, (float)lowconf / n);
}
";

    // ================= 每帧 =================
    /// <summary>用当前低图（与上一新帧低图）跑一帧 NVOF + GPU 归约。成功返回 true 并填 网格x/网格y/网格置信/统计。</summary>
    public static bool 跑(float[] 现, float[] 旧)
    {
        if (!已初始化) return false;
        if (现 == null || 现.Length < 流宽 * 流高) return false;
        try
        {
            long t0 = Stopwatch.GetTimestamp();

            // 1) 8bit 量化（与旧块匹配同一份 CPU 低图；NVOF 只收 8bit）
            低转字节(现, _低字节);

            // 2) 上传（in/ref 缓冲轮转：稳态每帧只传 1 张 64 KB）
            IntPtr 入, 参;
            if (!_有前帧)
            {
                if (旧 == null || 旧.Length < 流宽 * 流高) return false;
                低转字节(旧, _旧字节);
                上传(_低字节, _缓冲A指, _缓冲A步长);
                上传(_旧字节, _缓冲B指, _缓冲B步长);
                入 = _缓冲A; 参 = _缓冲B;
                _下用A = false;
                _有前帧 = true;
            }
            else
            {
                入 = _下用A ? _缓冲A : _缓冲B;
                参 = _下用A ? _缓冲B : _缓冲A;
                上传(_低字节, _下用A ? _缓冲A指 : _缓冲B指, _下用A ? _缓冲A步长 : _缓冲B步长);
                _下用A = !_下用A;
            }
            Cuda检查(cuCtxSynchronize(), "cuCtxSynchronize(上传)");

            // 3) nvOFExecute
            var ein = new NV_OF_EXECUTE_INPUT_PARAMS
            {
                inputFrame = 入, referenceFrame = 参, externalHints = IntPtr.Zero,
                disableTemporalHints = 1, padding = 0, hPrivData = IntPtr.Zero,
                padding2 = 0, numRois = 0, roiData = IntPtr.Zero,
            };
            var eout = new NV_OF_EXECUTE_OUTPUT_PARAMS { outputBuffer = _输出Buf, outputCostBuffer = _代价Buf, hPrivData = IntPtr.Zero };
            long t1 = Stopwatch.GetTimestamp();
            Nv检查(_fnExec(_会话, ref ein, ref eout), "nvOFExecute");
            Cuda检查(cuCtxSynchronize(), "cuCtxSynchronize(执行)");
            long t2 = Stopwatch.GetTimestamp();
            上次引擎ms = (t2 - t1) * 1000.0 / Stopwatch.Frequency;

            // 4) CUDA → D3D11 纹理（流/代价），然后 GPU 归约 + 统计 + 回读
            拷到纹理();
            long t3 = Stopwatch.GetTimestamp();
            上次归约ms = (t3 - t2) * 1000.0 / Stopwatch.Frequency;

            GPU归约与回读();
            long t4 = Stopwatch.GetTimestamp();
            上次回读ms = (t4 - t3) * 1000.0 / Stopwatch.Frequency;
            帧数++;
            return true;
        }
        catch (Exception e)
        {
            失败数++;
            Console.WriteLine($"[NVOF] 帧失败 #{失败数}：{e.GetType().Name} {e.Message}（主循环将自动回退旧块流）");
            已初始化 = false;
            for (int i = 0; i < 网格总; i++) { 网格x[i] = float.NaN; 网格y[i] = float.NaN; 网格置信[i] = 0f; }
            有效比 = 均速 = 置信均 = 低信占比 = 0f;
            try { 清理(); } catch (Exception) { }
            return false;
        }
    }

    static void 低转字节(float[] 低, byte[] 出)
    {
        for (int i = 0; i < 出.Length; i++)
        {
            int q = (int)(低[i] * 255f + 0.5f);
            出[i] = (byte)(q < 0 ? 0 : (q > 255 ? 255 : q));
        }
    }

    static unsafe void 上传(byte[] 字节, IntPtr 设备指针, int 步长)
    {
        fixed (byte* p = 字节)
        {
            var m = new CUDA_MEMCPY2D
            {
                srcMemoryType = CU_MEMTYPE_HOST, srcHost = (IntPtr)p, srcPitch = (nuint)流宽,
                dstMemoryType = CU_MEMTYPE_DEVICE, dstDevice = (ulong)设备指针, dstPitch = (nuint)步长,
                WidthInBytes = (nuint)流宽, Height = (nuint)流高,
            };
            Cuda检查(cuMemcpy2D_v2(ref m), "cuMemcpy2D 上传");
        }
    }

    static unsafe void 拷到纹理()
    {
        IntPtr* 资源 = stackalloc IntPtr[2];
        资源[0] = _流资源; 资源[1] = _代价资源;
        Cuda检查(cuGraphicsMapResources(2, (IntPtr)资源, IntPtr.Zero), "cuGraphicsMapResources");
        try
        {
            Cuda检查(cuGraphicsSubResourceGetMappedArray(out IntPtr 流数组, _流资源, 0, 0), "getMappedArray(流)");
            Cuda检查(cuGraphicsSubResourceGetMappedArray(out IntPtr 代价数组, _代价资源, 0, 0), "getMappedArray(代价)");
            var m1 = new CUDA_MEMCPY2D
            {
                srcMemoryType = CU_MEMTYPE_DEVICE, srcDevice = (ulong)_输出指, srcPitch = (nuint)_输出步长,
                dstMemoryType = CU_MEMTYPE_ARRAY, dstArray = 流数组,
                WidthInBytes = (nuint)(流格宽 * 4), Height = (nuint)流格高,
            };
            Cuda检查(cuMemcpy2D_v2(ref m1), "cuMemcpy2D 流→纹理");
            var m2 = new CUDA_MEMCPY2D
            {
                srcMemoryType = CU_MEMTYPE_DEVICE, srcDevice = (ulong)_代价指, srcPitch = (nuint)_代价步长,
                dstMemoryType = CU_MEMTYPE_ARRAY, dstArray = 代价数组,
                WidthInBytes = (nuint)流格宽, Height = (nuint)流格高,
            };
            Cuda检查(cuMemcpy2D_v2(ref m2), "cuMemcpy2D 代价→纹理");
        }
        finally
        {
            Cuda检查(cuGraphicsUnmapResources(2, (IntPtr)资源, IntPtr.Zero), "cuGraphicsUnmapResources");
        }
        Cuda检查(cuCtxSynchronize(), "cuCtxSynchronize(拷到纹理)");
    }

    static void GPU归约与回读()
    {
        上下文.CSSetShader(_归约着色, null, 0);
        上下文.CSSetShaderResources(0, 2, new ID3D11ShaderResourceView[] { _流纹SRV, _代价纹SRV });
        上下文.CSSetUnorderedAccessViews(0, 3, new ID3D11UnorderedAccessView[] { _网格xUAV, _网格yUAV, _置信UAV });
        上下文.Dispatch(4, 3, 1);
        上下文.CSSetShaderResources(0, 2, new ID3D11ShaderResourceView[] { null, null });
        上下文.CSSetUnorderedAccessViews(0, 3, new ID3D11UnorderedAccessView[] { null, null, null });

        上下文.CSSetShader(_统计着色, null, 0);
        上下文.CSSetShaderResources(0, 3, new ID3D11ShaderResourceView[] { _网格xSRV, _网格ySRV, _置信SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { _统计UAV });
        上下文.Dispatch(1, 1, 1);
        上下文.CSSetShaderResources(0, 3, new ID3D11ShaderResourceView[] { null, null, null });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null });

        上下文.CopyResource(_网格x暂, _网格x纹);
        上下文.CopyResource(_网格y暂, _网格y纹);
        上下文.CopyResource(_统计暂, _统计纹);

        long 字节 = 0;
        上下文.Map(_网格x暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mx);
        for (int y = 0; y < 网格Y; y++)
            Marshal.Copy(IntPtr.Add(mx.DataPointer, (int)(y * mx.RowPitch)), _缓x, y * 网格X, 网格X);
        上下文.Unmap(_网格x暂, 0);
        字节 += 网格总 * 4;

        上下文.Map(_网格y暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var my);
        for (int y = 0; y < 网格Y; y++)
            Marshal.Copy(IntPtr.Add(my.DataPointer, (int)(y * my.RowPitch)), _缓y, y * 网格X, 网格X);
        上下文.Unmap(_网格y暂, 0);
        字节 += 网格总 * 4;

        上下文.Map(_统计暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var ms);
        Marshal.Copy(ms.DataPointer, _统计, 0, 4);
        上下文.Unmap(_统计暂, 0);
        字节 += 16;
        回读字节 += 字节;

        for (int i = 0; i < 网格总; i++)
        {
            float x = _缓x[i], y = _缓y[i];
            网格x[i] = x; 网格y[i] = y;
            网格置信[i] = float.IsFinite(x) && float.IsFinite(y) ? 1f : 0f;   // 置信由统计给出，逐格只留有效位
        }
        有效比 = _统计[0]; 均速 = _统计[1]; 置信均 = _统计[2]; 低信占比 = _统计[3];

        if (调试读 && _全流暂 != null)
        {
            上下文.CopyResource(_全流暂, _流纹);
            上下文.CopyResource(_全代价暂, _代价纹);
            上下文.Map(_全流暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mf);
            for (int y = 0; y < 流格高; y++)
                Marshal.Copy(IntPtr.Add(mf.DataPointer, (int)(y * mf.RowPitch)), 全流, y * 流格宽 * 2, 流格宽 * 2);
            上下文.Unmap(_全流暂, 0);
            上下文.Map(_全代价暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mc);
            for (int y = 0; y < 流格高; y++)
                Marshal.Copy(IntPtr.Add(mc.DataPointer, (int)(y * mc.RowPitch)), 全代价, y * 流格宽, 流格宽);
            上下文.Unmap(_全代价暂, 0);
            调试回读字节 += 流格宽 * 流格高 * 5;
        }
    }

    // ================= 清理 =================
    /// <summary>释放全部 CUDA/NVOF/D3D11 资源（幂等）。必须在 眼.Dispose 之前调用。</summary>
    public static void 关闭()
    {
        if (!已初始化 && _会话 == IntPtr.Zero && _cudaCtx == IntPtr.Zero) return;
        try { 清理(); } catch (Exception) { }
        已初始化 = false;
    }

    static void 清理()
    {
        // 顺序：先 buffer 后 session（NVOF 头要求；反过来可能野句柄）。全部逐项 try，避免清理阶段二次崩溃。
        if (_fnDestroyBuf != null && _会话 != IntPtr.Zero)
        {
            foreach (var b in new[] { _缓冲A, _缓冲B, _输出Buf, _代价Buf })
                if (b != IntPtr.Zero) { try { _fnDestroyBuf(b); } catch (Exception) { } }
        }
        _缓冲A = _缓冲B = _输出Buf = _代价Buf = IntPtr.Zero;
        _缓冲A指 = _缓冲B指 = _输出指 = _代价指 = IntPtr.Zero;
        if (_fnDestroy != null && _会话 != IntPtr.Zero) { try { _fnDestroy(_会话); } catch (Exception) { } }
        _会话 = IntPtr.Zero;
        if (_cudaCtx != IntPtr.Zero && _流资源 != IntPtr.Zero) { try { cuGraphicsUnregisterResource(_流资源); } catch (Exception) { } }
        if (_cudaCtx != IntPtr.Zero && _代价资源 != IntPtr.Zero) { try { cuGraphicsUnregisterResource(_代价资源); } catch (Exception) { } }
        _流资源 = _代价资源 = IntPtr.Zero;
        foreach (var d in new IDisposable[] { _流纹SRV, _代价纹SRV, _网格xUAV, _网格yUAV, _置信UAV, _网格xSRV, _网格ySRV, _置信SRV, _统计UAV })
            try { d?.Dispose(); } catch (Exception) { }
        foreach (var t in new IDisposable[] { _流纹, _代价纹, _网格x纹, _网格y纹, _置信纹, _统计纹, _网格x暂, _网格y暂, _统计暂, _全流暂, _全代价暂 })
            try { t?.Dispose(); } catch (Exception) { }
        _流纹SRV = null; _代价纹SRV = null;
        _网格xUAV = null; _网格yUAV = null; _置信UAV = null;
        _网格xSRV = null; _网格ySRV = null; _置信SRV = null;
        _统计UAV = null;
        _流纹 = _代价纹 = _网格x纹 = _网格y纹 = _置信纹 = _统计纹 = null;
        _网格x暂 = _网格y暂 = _统计暂 = _全流暂 = _全代价暂 = null;
        if (_cudaCtx != IntPtr.Zero) { try { cuCtxDestroy_v2(_cudaCtx); } catch (Exception) { } }
        _cudaCtx = IntPtr.Zero;
        if (_nvml可用) { try { nvmlShutdown(); } catch (Exception) { } _nvml可用 = false; _nvmlDevice = IntPtr.Zero; }
        _有前帧 = false; _下用A = false;
    }

    // ================= 诊断 =================
    static void Cuda检查(int 结果, string 动作)
    {
        if (结果 == CU_SUCCESS) return;
        throw new InvalidOperationException($"{动作} → CUresult={结果}（{Cuda错误名(结果)}）");
    }

    static string Cuda错误名(int 结果)
    {
        try { if (cuGetErrorName(结果, out IntPtr p) == 0 && p != IntPtr.Zero) return Marshal.PtrToStringAnsi(p) ?? ""; } catch (Exception) { }
        return "?";
    }

    static void Nv检查(int 结果, string 动作)
    {
        if (结果 == NV_OF_SUCCESS) return;
        throw new InvalidOperationException($"{动作} → NV_OF_STATUS={结果}");
    }

    /// <summary>能力探测（启动行用）：输出 grid/输入尺寸/ROI 支持。</summary>
    public static string 能力探测()
    {
        if (!已初始化) return "";
        try
        {
            string 报(int 项)
            {
                uint n = 0;
                if (_fnGetCaps(_会话, 项, IntPtr.Zero, ref n) != 0 || n == 0) return "?";
                IntPtr 缓 = Marshal.AllocHGlobal((int)n * 4);
                try
                {
                    if (_fnGetCaps(_会话, 项, 缓, ref n) != 0) return "?";
                    var 值 = new int[n];
                    Marshal.Copy(缓, 值, 0, (int)n);
                    return string.Join("/", 值);
                }
                finally { Marshal.FreeHGlobal(缓); }
            }
            return $"输出网格={报(0)} hint网格={报(1)} 输入宽[{报(4)},{报(6)}] 高[{报(5)},{报(7)}] ROI={报(8)}/{报(9)}";
        }
        catch (Exception) { return "?"; }
    }

    /// <summary>一行状态（启动/诊断打印）。</summary>
    public static string 报()
        => $"光流底子：{状态}";
}
