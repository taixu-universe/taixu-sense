using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace 感官;

// =====================================================================================
// v44.7g2r-p1-640 小样（task-103）：640×400 流场输入（GPU 派生）+ 三档同帧对对比。
// 本文件只在独立副本 感官-g2r-640 中存在；P1 主树（感官-g2r）不改。
// 结构：
//   Cuda共享   —— 一个 CUDA 上下文（cuD3D11CtxCreate）+ 驱动 API；三个引擎共用
//   流场输入640 —— GPU pass：全分辨率 景(2560×1600) → 640×400 灰度(R8)/彩色(RGBA8) 纹理（不读回、不进段），
//                 CUDA 注册后由各引擎 array→device 拷入 NVOF 输入缓冲（记录双跳拷贝耗时）
//   Nvof引擎   —— 参数化 NVOF 实例（输入 320 或 640，GRAY8/ABGR8，CPU/GPU 输入源），32×20 归约 + 5,136B 回读
// =====================================================================================

/// <summary>CUDA 上下文/驱动 API（三个引擎 + 640 pass 共用同一个 CUDA 上下文）。</summary>
static class Cuda共享
{
    public const int CU_SUCCESS = 0;
    public const int CU_MEMTYPE_HOST = 1, CU_MEMTYPE_DEVICE = 2, CU_MEMTYPE_ARRAY = 3;
    public const uint CU_GRAPHICS_REGISTER_FLAGS_NONE = 0;

    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuInit(uint flags);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuCtxSynchronize")]
    public static extern int cuCtxSynchronize();
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuCtxDestroy_v2")]
    static extern int cuCtxDestroy_v2(IntPtr ctx);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuD3D11CtxCreate_v2")]
    static extern int cuD3D11CtxCreate_v2(out IntPtr ctx, out int cudaDevice, uint flags, IntPtr d3d11Device);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuDeviceGet(out int device, int ordinal);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuDeviceGetName(byte[] name, int len, int device);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuMemGetInfo_v2")]
    public static extern int cuMemGetInfo_v2(out nuint free, out nuint total);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int cuGraphicsD3D11RegisterResource(out IntPtr resource, IntPtr d3dResource, uint flags);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int cuGraphicsUnregisterResource(IntPtr resource);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int cuGraphicsMapResources(uint count, IntPtr resources, IntPtr stream);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int cuGraphicsUnmapResources(uint count, IntPtr resources, IntPtr stream);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    public static extern int cuGraphicsSubResourceGetMappedArray(out IntPtr array, IntPtr resource, uint arrayIndex, uint mipLevel);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "cuMemcpy2D_v2")]
    public static extern int cuMemcpy2D_v2(ref CUDA_MEMCPY2D copy);
    [DllImport("nvcuda.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int cuGetErrorName(int error, out IntPtr name);

    [StructLayout(LayoutKind.Sequential)]
    public struct CUDA_MEMCPY2D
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

    public static IntPtr 上下文;
    public static string 设备名 = "";

    public static void 建上下文(IntPtr d3d11Device)
    {
        Cu检查(cuInit(0), "cuInit");
        Cu检查(cuDeviceGet(out int dev, 0), "cuDeviceGet");
        var 名 = new byte[128];
        if (cuDeviceGetName(名, 名.Length, dev) == CU_SUCCESS) 设备名 = System.Text.Encoding.ASCII.GetString(名).TrimEnd('\0');
        Cu检查(cuD3D11CtxCreate_v2(out 上下文, out _, 0, d3d11Device), "cuD3D11CtxCreate");
        if (上下文 == IntPtr.Zero) throw new InvalidOperationException("cuD3D11CtxCreate 返回空上下文");
    }

    public static void 销毁()
    {
        if (上下文 != IntPtr.Zero) { try { cuCtxDestroy_v2(上下文); } catch (Exception) { } }
        上下文 = IntPtr.Zero;
    }

    public static void Cu检查(int 结果, string 动作)
    {
        if (结果 == CU_SUCCESS) return;
        string 名 = "?";
        try { if (cuGetErrorName(结果, out IntPtr p) == 0 && p != IntPtr.Zero) 名 = Marshal.PtrToStringAnsi(p) ?? "?"; } catch (Exception) { }
        throw new InvalidOperationException($"{动作} → CUresult={结果}（{名}）");
    }

    /// <summary>CUarray → 设备指针（双跳：array→device，记录耗时）。</summary>
    public static double 拷数组到设备(IntPtr cuda资源, IntPtr 设备指针, int 步长, int 宽, int 高, int 行字节)
    {
        long t0 = Stopwatch.GetTimestamp();
        unsafe
        {
            IntPtr* r = stackalloc IntPtr[1];
            r[0] = cuda资源;
            Cu检查(cuGraphicsMapResources(1, (IntPtr)r, IntPtr.Zero), "map");
            try
            {
                Cu检查(cuGraphicsSubResourceGetMappedArray(out IntPtr arr, cuda资源, 0, 0), "getArray");
                var m = new CUDA_MEMCPY2D
                {
                    srcMemoryType = CU_MEMTYPE_ARRAY, srcArray = arr,
                    dstMemoryType = CU_MEMTYPE_DEVICE, dstDevice = (ulong)设备指针, dstPitch = (nuint)步长,
                    WidthInBytes = (nuint)行字节, Height = (nuint)高,
                };
                Cu检查(cuMemcpy2D_v2(ref m), "cuMemcpy2D array→device");
            }
            finally
            {
                Cu检查(cuGraphicsUnmapResources(1, (IntPtr)r, IntPtr.Zero), "unmap");
            }
        }
        Cu检查(cuCtxSynchronize(), "sync(array→device)");
        return (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
    }

    public static double 上传主机到设备(byte[] 字节, IntPtr 设备指针, int 步长, int 宽, int 高, int 行字节)
    {
        long t0 = Stopwatch.GetTimestamp();
        unsafe
        {
            fixed (byte* p = 字节)
            {
                var m = new CUDA_MEMCPY2D
                {
                    srcMemoryType = CU_MEMTYPE_HOST, srcHost = (IntPtr)p, srcPitch = (nuint)行字节,
                    dstMemoryType = CU_MEMTYPE_DEVICE, dstDevice = (ulong)设备指针, dstPitch = (nuint)步长,
                    WidthInBytes = (nuint)行字节, Height = (nuint)高,
                };
                Cu检查(cuMemcpy2D_v2(ref m), "cuMemcpy2D host→device");
            }
        }
        return (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
    }
}

/// <summary>
/// 640×400 流场输入（GPU 派生）：全分辨率 景(2560×1600 BGRA8) 用计算着色器 4×4 盒平均 →
///   灰度 R8_UNORM 640×400（GRAY8 用）与 彩色 R8G8B8A8_UNORM 640×400（ABGR8 用）。
/// 两种纹理都 CUDA 注册（与引擎共用 CUDA 上下文），引擎用 array→device 拷入 NVOF 输入缓冲；**不读回、不进段**。
/// 另提供一次性回读（仅自测校验 GPU pass 与 CPU 同式公式一致，不用于稳态）。
/// </summary>
static class 流场输入640
{
    public const int 宽 = 640, 高 = 400;
    static ID3D11Device 设备;
    static ID3D11DeviceContext 上下文;
    static ID3D11ComputeShader 灰着色, 彩着色;
    static ID3D11Texture2D 灰纹, 彩纹, 源纹;
    static ID3D11UnorderedAccessView 灰UAV, 彩UAV;
    static ID3D11ShaderResourceView 灰SRV, 彩SRV, 源SRV;
    static ID3D11Texture2D 灰暂, 彩暂;                       // staging 读（回读校验）
    static ID3D11Texture2D 灰写暂, 彩写暂, 源写暂;           // staging 写（UpdateSubresource 的替代：Map Write + CopyResource）
    static int 源宽, 源高;
    public static ID3D11ShaderResourceView 源SRVReady => 源SRV;
    public static IntPtr 灰资源, 彩资源;
    public static double 上次灰ms, 上次彩ms;
    public static bool 已初始化;
    /// <summary>v44.7-merge：产品模式=只建灰图/只跑灰 pass（ABGR8 不启用；复用 眼 的全分辨率 景，不建复制源纹）。</summary>
    public static bool 产品模式;

    static string 灰HLSL => @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float> Dst : register(u0);
[numthreads(16, 16, 1)]
void gray_main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 640 || id.y >= 400) return;
    float acc = 0.0;
    [unroll] for (int dy = 0; dy < 4; ++dy)
        [unroll] for (int dx = 0; dx < 4; ++dx)
        {
            float4 c = Src.Load(int3((int)(id.x * 4 + dx), (int)(id.y * 4 + dy), 0));
            acc += dot(c.rgb, float3(0.299, 0.587, 0.114));
        }
    Dst[id.xy] = acc * (1.0 / 16.0);
}
";

    static string 彩HLSL => @"
Texture2D<float4> Src : register(t0);
RWTexture2D<float4> Dst : register(u0);
[numthreads(16, 16, 1)]
void color_main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= 640 || id.y >= 400) return;
    float3 acc = float3(0.0, 0.0, 0.0);
    [unroll] for (int dy = 0; dy < 4; ++dy)
        [unroll] for (int dx = 0; dx < 4; ++dx)
        {
            float4 c = Src.Load(int3((int)(id.x * 4 + dx), (int)(id.y * 4 + dy), 0));
            acc += c.rgb;
        }
    Dst[id.xy] = float4(acc * (1.0 / 16.0), 1.0);   // R8G8B8A8 memory order R,G,B,A (= A8B8G8R8 little-endian hypothesis)
}
";

    public static void 初始化(ID3D11Device d, ID3D11DeviceContext c, int 源宽_, int 源高_, bool 产品 = false)
    {
        设备 = d; 上下文 = c; 源宽 = 源宽_; 源高 = 源高_; 产品模式 = 产品;
        if (!产品模式)
        {
            源纹 = 建纹理(源宽, 源高, Format.B8G8R8A8_UNorm, BindFlags.ShaderResource, ResourceUsage.Default);
            源SRV = 设备.CreateShaderResourceView(源纹);
            源写暂 = 建纹理(源宽, 源高, Format.B8G8R8A8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Write);
        }
        灰纹 = 建纹理(宽, 高, Format.R8_UNorm, BindFlags.ShaderResource | BindFlags.UnorderedAccess, ResourceUsage.Default);
        灰UAV = 设备.CreateUnorderedAccessView(灰纹);
        灰SRV = 设备.CreateShaderResourceView(灰纹);
        灰着色 = 造CS(灰HLSL, "gray_main", "640灰");
        if (!产品模式)
        {
            灰暂 = 建纹理(宽, 高, Format.R8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
            灰写暂 = 建纹理(宽, 高, Format.R8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Write);
            彩纹 = 建纹理(宽, 高, Format.R8G8B8A8_UNorm, BindFlags.ShaderResource | BindFlags.UnorderedAccess, ResourceUsage.Default);
            彩UAV = 设备.CreateUnorderedAccessView(彩纹);
            彩SRV = 设备.CreateShaderResourceView(彩纹);
            彩暂 = 建纹理(宽, 高, Format.R8G8B8A8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
            彩写暂 = 建纹理(宽, 高, Format.R8G8B8A8_UNorm, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Write);
            彩着色 = 造CS(彩HLSL, "color_main", "640彩");
        }
        Cuda共享.Cu检查(Cuda共享.cuGraphicsD3D11RegisterResource(out 灰资源, 灰纹.NativePointer, Cuda共享.CU_GRAPHICS_REGISTER_FLAGS_NONE), "注册640灰");
        if (!产品模式)
            Cuda共享.Cu检查(Cuda共享.cuGraphicsD3D11RegisterResource(out 彩资源, 彩纹.NativePointer, Cuda共享.CU_GRAPHICS_REGISTER_FLAGS_NONE), "注册640彩");
        已初始化 = true;
    }

    /// <summary>v44.7-merge：释放 640 输入 pass 的 D3D11/CUDA 资源（产品退出用；幂等）。必须在 CUDA 上下文销毁前调用。</summary>
    public static void 关()
    {
        try { if (灰资源 != IntPtr.Zero) Cuda共享.cuGraphicsUnregisterResource(灰资源); } catch (Exception) { }
        try { if (彩资源 != IntPtr.Zero) Cuda共享.cuGraphicsUnregisterResource(彩资源); } catch (Exception) { }
        灰资源 = 彩资源 = IntPtr.Zero;
        foreach (var o in new IDisposable[] { 灰着色, 彩着色, 灰UAV, 彩UAV, 灰SRV, 彩SRV, 源SRV })
            try { o?.Dispose(); } catch (Exception) { }
        foreach (var o in new IDisposable[] { 灰纹, 彩纹, 源纹, 灰暂, 彩暂, 灰写暂, 彩写暂, 源写暂 })
            try { o?.Dispose(); } catch (Exception) { }
        灰着色 = null; 彩着色 = null; 灰UAV = null; 彩UAV = null; 灰SRV = null; 彩SRV = null; 源SRV = null;
        灰纹 = null; 彩纹 = null; 源纹 = null; 灰暂 = null; 彩暂 = null; 灰写暂 = null; 彩写暂 = null; 源写暂 = null;
        已初始化 = false;
    }

    static ID3D11Texture2D 建纹理(int w, int h, Format 式, BindFlags 绑, ResourceUsage 用, CpuAccessFlags cpu = CpuAccessFlags.None)
        => 设备.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 式,
            SampleDescription = new SampleDescription(1, 0), Usage = 用, BindFlags = 绑,
            CPUAccessFlags = cpu, MiscFlags = ResourceOptionFlags.None,
        });

    static ID3D11ComputeShader 造CS(string 源, string 入口, string 名)
    {
        byte[] 码 = 着色器.编译(源, 入口, 名);
        unsafe { fixed (byte* p = 码) return 设备.CreateComputeShader(p, (nuint)码.Length, null); }
    }

    /// <summary>真实产品路径：从全分辨率 景 SRV 生成 640 输入图（产品模式只跑灰；自测模式灰+彩各一次）。</summary>
    public static void 跑(ID3D11ShaderResourceView 景SRV)
    {
        跑灰(景SRV);
        if (!产品模式) 跑彩(景SRV);
    }

    /// <summary>v44.7-merge 产品默认：640×400 GRAY8（4×4 盒平均，编码域 Rec.601 luma；不读回、不进段）。</summary>
    public static void 跑灰(ID3D11ShaderResourceView 景SRV)
    {
        上下文.CSSetShader(灰着色, null, 0);
        上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new[] { 灰UAV });
        long t0 = Stopwatch.GetTimestamp();
        上下文.Dispatch(40, 25, 1);
        上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null });
        上次灰ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
    }

    static void 跑彩(ID3D11ShaderResourceView 景SRV)
    {
        上下文.CSSetShader(彩着色, null, 0);
        上下文.CSSetShaderResources(0, 1, new[] { 景SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new[] { 彩UAV });
        long t0 = Stopwatch.GetTimestamp();
        上下文.Dispatch(40, 25, 1);
        上下文.CSSetShaderResources(0, 1, new ID3D11ShaderResourceView[] { null });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null });
        上次彩ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>实验用：把录制好的 640 灰度帧写进注册纹理（等价于 pass 输出，已校验一致）。</summary>
    public static void 上传灰(byte[] 灰字节640)
    {
        写纹理(灰字节640, 宽, 高, 宽, 灰纹, 灰写暂);
    }

    /// <summary>实验用：把录制好的 640 RGB 三通道帧写进彩色注册纹理（RGBA8，A=255）。
    /// 交换= true 时写 B,G,R,255（用于实证 NVOF ABGR8 期望的字节序）。</summary>
    public static void 上传彩RGB(byte[] rgb, byte[] 缓冲复, bool 交换 = false)
    {
        int n = 宽 * 高;
        for (int i = 0; i < n; i++)
        {
            if (!交换)
            {
                缓冲复[i * 4] = rgb[i * 3]; 缓冲复[i * 4 + 1] = rgb[i * 3 + 1];
                缓冲复[i * 4 + 2] = rgb[i * 3 + 2];
            }
            else
            {
                缓冲复[i * 4] = rgb[i * 3 + 2]; 缓冲复[i * 4 + 1] = rgb[i * 3 + 1];
                缓冲复[i * 4 + 2] = rgb[i * 3];
            }
            缓冲复[i * 4 + 3] = 255;
        }
        写纹理(缓冲复, 宽, 高, 宽 * 4, 彩纹, 彩写暂);
    }

    /// <summary>实验用：把 CPU 全分辨率 BGRA 帧写进 景（GPU pass 校验用）。</summary>
    public static void 上传景(byte[] bgra)
    {
        写纹理(bgra, 源宽, 源高, 源宽 * 4, 源纹, 源写暂);
    }

    static void 写纹理(byte[] 数据, int w, int h, int 行字节, ID3D11Texture2D 目标, ID3D11Texture2D 暂)
    {
        上下文.Map(暂, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None, out var m);
        for (int y = 0; y < h; y++)
            Marshal.Copy(数据, y * 行字节, IntPtr.Add(m.DataPointer, (int)(y * m.RowPitch)), 行字节);
        上下文.Unmap(暂, 0);
        上下文.CopyResource(目标, 暂);
    }
    /// <summary>一次性回读（仅自测校验 pass；返回 灰 640×400 码值 / 彩 RGB）。</summary>
    public static (byte[] 灰, byte[] 彩) 回读一次()
    {
        上下文.CopyResource(灰暂, 灰纹);
        上下文.CopyResource(彩暂, 彩纹);
        var 灰 = new byte[宽 * 高];
        var 彩 = new byte[宽 * 高 * 3];
        上下文.Map(灰暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var m1);
        for (int y = 0; y < 高; y++)
            Marshal.Copy(IntPtr.Add(m1.DataPointer, (int)(y * m1.RowPitch)), 灰, y * 宽, 宽);
        上下文.Unmap(灰暂, 0);
        上下文.Map(彩暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var m2);
        for (int y = 0; y < 高; y++)
        {
            var 行 = new byte[宽 * 4];
            Marshal.Copy(IntPtr.Add(m2.DataPointer, (int)(y * m2.RowPitch)), 行, 0, 宽 * 4);
            for (int x = 0; x < 宽; x++)
            {
                彩[(y * 宽 + x) * 3] = 行[x * 4];
                彩[(y * 宽 + x) * 3 + 1] = 行[x * 4 + 1];
                彩[(y * 宽 + x) * 3 + 2] = 行[x * 4 + 2];
            }
        }
        上下文.Unmap(彩暂, 0);
        return (灰, 彩);
    }

}

/// <summary>
/// 参数化 NVOF 引擎实例（一个 CUDA 上下文内可并存多个会话）：
///   输入 320×200 (GRAY8, CPU 上传) 或 640×400 (GRAY8/ABGR8, GPU 640 输入图 array→device)；
///   输出 outGrid=2；GPU 归约 32×20（格内 5×5 抽样中位+离散度+cost → 置信/有效位）；回读 5,120 B + 16 B。
/// 产品口径：320 输入 1px=8 屏px → v_px_s = −NVOF×400；640 输入 1px=4 屏px → v_px_s = −NVOF×200。
/// </summary>
sealed class Nvof引擎
{
    const uint NV_OF_API_VERSION_V2 = 32;
    const int GRID_2 = 2, HINT_2 = 2, MODE_OF = 1, PERF_MEDIUM = 10;
    const int BUF_INPUT = 1, BUF_OUTPUT = 2, BUF_COST = 4;
    const int FMT_GRAY8 = 1, FMT_ABGR8 = 3, FMT_SHORT2 = 5, FMT_UINT8 = 7;
    const int CU_BUFFER_CUDEVICEPTR = 2;
    const int NV_OF_SUCCESS = 0;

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
    struct NV_OF_BUFFER_DESCRIPTOR { public uint width, height; public int bufferUsage, bufferFormat; }
    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_EXECUTE_INPUT_PARAMS
    {
        public IntPtr inputFrame, referenceFrame, externalHints;
        public int disableTemporalHints; public uint padding; public IntPtr hPrivData;
        public uint padding2, numRois; public IntPtr roiData;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_EXECUTE_OUTPUT_PARAMS { public IntPtr outputBuffer, outputCostBuffer, hPrivData; }
    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_CUDA_BUFFER_STRIDE { public uint strideXInBytes, strideYInBytes; }
    [StructLayout(LayoutKind.Sequential)]
    struct NV_OF_CUDA_BUFFER_STRIDE_INFO { public NV_OF_CUDA_BUFFER_STRIDE s0, s1, s2; public uint numPlanes; }
    [StructLayout(LayoutKind.Sequential)]
    struct NvOfCUDAFunctionList
    {
        public IntPtr nvCreateOpticalFlowCuda, nvOFInit, nvOFCreateGPUBufferCuda, nvOFGPUBufferGetCUarray,
                      nvOFGPUBufferGetCUdeviceptr, nvOFGPUBufferGetStrideInfo, nvOFSetIOCudaStreams,
                      nvOFExecute, nvOFDestroyGPUBufferCuda, nvOFDestroy, nvOFGetLastError, nvOFGetCaps;
    }

    [DllImport("nvofapi64.dll", CallingConvention = CallingConvention.StdCall)]
    static extern int NvOFAPICreateInstanceCuda(uint apiVersion, IntPtr functionList);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_CREATE(IntPtr ctx, out IntPtr hof);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_INIT(IntPtr hof, ref NV_OF_INIT_PARAMS p);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_CREATEGPUBUF(IntPtr hof, ref NV_OF_BUFFER_DESCRIPTOR d, int type, out IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate ulong PFN_GETPTR(IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_STRIDE(IntPtr buf, ref NV_OF_CUDA_BUFFER_STRIDE_INFO si);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_EXEC(IntPtr hof, ref NV_OF_EXECUTE_INPUT_PARAMS i, ref NV_OF_EXECUTE_OUTPUT_PARAMS o);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_DESTROYBUF(IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int PFN_DESTROY(IntPtr hof);

    public readonly int 输入宽, 输入高, 输出宽, 输出高;
    public readonly int 格式;          // FMT_GRAY8 / FMT_ABGR8
    public readonly bool GPU输入;      // true = 640 输入图（array→device）；false = CPU 字节（host→device）
    public readonly int 格跨度;        // 每个 32×20 格覆盖的流向量数（320:5, 640:10）
    public readonly int 抽样步;        // 抽样步（320:1, 640:2）
    public readonly double 每流向量px_s;  // 320: 400, 640: 200
    public readonly string 名;

    ID3D11Device 设备; ID3D11DeviceContext 上下文;
    IntPtr _会话;
    PFN_CREATE _fnCreate; PFN_INIT _fnInit; PFN_CREATEGPUBUF _fnCreateBuf; PFN_GETPTR _fnGetPtr;
    PFN_STRIDE _fnStride; PFN_EXEC _fnExec; PFN_DESTROYBUF _fnDestroyBuf; PFN_DESTROY _fnDestroy;

    IntPtr _入A, _入B, _入A指, _入B指; int _入A步, _入B步;
    IntPtr _输出Buf, _代价Buf, _输出指, _代价指; int _输出步, _代价步;
    bool _有前帧, _下用A;
    ID3D11Texture2D _流纹, _代价纹; ID3D11ShaderResourceView _流纹SRV, _代价纹SRV;
    IntPtr _流资源, _代价资源;
    ID3D11Texture2D _网格x纹, _网格y纹, _置信纹; ID3D11UnorderedAccessView _网格xUAV, _网格yUAV, _置信UAV;
    ID3D11ShaderResourceView _网格xSRV, _网格ySRV, _置信SRV;
    ID3D11Texture2D _统计纹; ID3D11UnorderedAccessView _统计UAV;
    ID3D11Texture2D _网格x暂, _网格y暂, _统计暂;
    ID3D11ComputeShader _归约着色, _统计着色;

    public readonly float[] 网格x = new float[640];
    public readonly float[] 网格y = new float[640];
    public float 有效比, 均速, 置信均, 低信占比;
    public double 上次上传ms, 上次引擎ms, 上次拷ms, 上次归约ms, 上次回读ms;
    public long 回读字节, 帧数;
    public bool 已初始化;

    public Nvof引擎(string 名, int inW, int inH, int fmt, bool gpuInput)
    {
        this.名 = 名; 输入宽 = inW; 输入高 = inH; 输出宽 = inW / 2; 输出高 = inH / 2;
        格式 = fmt; GPU输入 = gpuInput;
        格跨度 = 输出宽 / 32;             // 160/32=5, 320/32=10
        抽样步 = 格跨度 >= 10 ? 2 : 1;    // 640 → 5×5 抽样覆盖 20×20 流向量
        每流向量px_s = inW == 320 ? 400.0 : 200.0;
    }

    public bool 初始化(ID3D11Device d, ID3D11DeviceContext c)
    {
        设备 = d; 上下文 = c;
        try
        {
            IntPtr 表缓冲 = Marshal.AllocHGlobal(Marshal.SizeOf<NvOfCUDAFunctionList>());
            NvOfCUDAFunctionList 表;
            try
            {
                int st = NvOFAPICreateInstanceCuda(NV_OF_API_VERSION_V2, 表缓冲);
                if (st != NV_OF_SUCCESS) throw new InvalidOperationException($"NvOFAPICreateInstanceCuda → {st}");
                表 = Marshal.PtrToStructure<NvOfCUDAFunctionList>(表缓冲);
            }
            finally { Marshal.FreeHGlobal(表缓冲); }
            _fnCreate = B<PFN_CREATE>(表.nvCreateOpticalFlowCuda);
            _fnInit = B<PFN_INIT>(表.nvOFInit);
            _fnCreateBuf = B<PFN_CREATEGPUBUF>(表.nvOFCreateGPUBufferCuda);
            _fnGetPtr = B<PFN_GETPTR>(表.nvOFGPUBufferGetCUdeviceptr);
            _fnStride = B<PFN_STRIDE>(表.nvOFGPUBufferGetStrideInfo);
            _fnExec = B<PFN_EXEC>(表.nvOFExecute);
            _fnDestroyBuf = B<PFN_DESTROYBUF>(表.nvOFDestroyGPUBufferCuda);
            _fnDestroy = B<PFN_DESTROY>(表.nvOFDestroy);
            Nv检查(_fnCreate(Cuda共享.上下文, out _会话), "nvCreateOpticalFlowCuda");
            var ini = new NV_OF_INIT_PARAMS
            {
                width = (uint)输入宽, height = (uint)输入高,
                outGridSize = GRID_2, hintGridSize = HINT_2, mode = MODE_OF, perfLevel = PERF_MEDIUM,
                enableExternalHints = 0, enableOutputCost = 1, hPrivData = IntPtr.Zero, disparityRange = 0, enableRoi = 0,
            };
            Nv检查(_fnInit(_会话, ref ini), "nvOFInit");
            if (!GPU输入)
            {
                _入A = 建缓冲(输入宽, 输入高, BUF_INPUT, 格式, out _入A步, out _入A指, "入A");
                _入B = 建缓冲(输入宽, 输入高, BUF_INPUT, 格式, out _入B步, out _入B指, "入B");
            }
            else
            {
                _入A = 建缓冲(输入宽, 输入高, BUF_INPUT, 格式, out _入A步, out _入A指, "入A(640)");
                _入B = 建缓冲(输入宽, 输入高, BUF_INPUT, 格式, out _入B步, out _入B指, "入B(640)");
            }
            _输出Buf = 建缓冲(输出宽, 输出高, BUF_OUTPUT, FMT_SHORT2, out _输出步, out _输出指, "输出");
            _代价Buf = 建缓冲(输出宽, 输出高, BUF_COST, FMT_UINT8, out _代价步, out _代价指, "代价");
            建D3D();
            已初始化 = true;
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"[640] 引擎 {名} 初始化失败：{e.GetType().Name} {e.Message}");
            已初始化 = false;
            return false;
        }
    }

    static T B<T>(IntPtr p) where T : Delegate => (T)Marshal.GetDelegateForFunctionPointer(p, typeof(T));

    IntPtr 建缓冲(int w, int h, int 用途, int 格式_, out int 步长, out IntPtr 指, string 名_)
    {
        var d = new NV_OF_BUFFER_DESCRIPTOR { width = (uint)w, height = (uint)h, bufferUsage = 用途, bufferFormat = 格式_ };
        Nv检查(_fnCreateBuf(_会话, ref d, CU_BUFFER_CUDEVICEPTR, out IntPtr buf), $"创建{名_}");
        var si = new NV_OF_CUDA_BUFFER_STRIDE_INFO();
        Nv检查(_fnStride(buf, ref si), $"步长{名_}");
        步长 = (int)si.s0.strideXInBytes;
        int 最小 = 格式_ == FMT_ABGR8 ? w * 4 : w;
        if (步长 < 最小) 步长 = 最小;
        指 = (IntPtr)(long)_fnGetPtr(buf);
        if (指 == IntPtr.Zero) throw new InvalidOperationException($"nvOFGPUBufferGetCUdeviceptr({名_}) 空");
        return buf;
    }

    ID3D11Texture2D 建纹理(int w, int h, Format 式, BindFlags 绑, ResourceUsage 用, CpuAccessFlags cpu = CpuAccessFlags.None)
        => 设备.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = 式,
            SampleDescription = new SampleDescription(1, 0), Usage = 用, BindFlags = 绑,
            CPUAccessFlags = cpu, MiscFlags = ResourceOptionFlags.None,
        });

    ID3D11ComputeShader 造CS(string 源, string 入口, string 名_)
    {
        byte[] 码 = 着色器.编译(源, 入口, 名_);
        unsafe { fixed (byte* p = 码) return 设备.CreateComputeShader(p, (nuint)码.Length, null); }
    }

    void 建D3D()
    {
        _流纹 = 建纹理(输出宽, 输出高, Format.R16G16_SInt, BindFlags.ShaderResource, ResourceUsage.Default);
        _流纹SRV = 设备.CreateShaderResourceView(_流纹);
        _代价纹 = 建纹理(输出宽, 输出高, Format.R8_UNorm, BindFlags.ShaderResource, ResourceUsage.Default);
        _代价纹SRV = 设备.CreateShaderResourceView(_代价纹);
        _网格x纹 = 建纹理(32, 20, Format.R32_Float, BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default);
        _网格y纹 = 建纹理(32, 20, Format.R32_Float, BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default);
        _置信纹 = 建纹理(32, 20, Format.R32_Float, BindFlags.UnorderedAccess | BindFlags.ShaderResource, ResourceUsage.Default);
        _网格xUAV = 设备.CreateUnorderedAccessView(_网格x纹);
        _网格yUAV = 设备.CreateUnorderedAccessView(_网格y纹);
        _置信UAV = 设备.CreateUnorderedAccessView(_置信纹);
        _网格xSRV = 设备.CreateShaderResourceView(_网格x纹);
        _网格ySRV = 设备.CreateShaderResourceView(_网格y纹);
        _置信SRV = 设备.CreateShaderResourceView(_置信纹);
        _统计纹 = 建纹理(1, 1, Format.R32G32B32A32_Float, BindFlags.UnorderedAccess, ResourceUsage.Default);
        _统计UAV = 设备.CreateUnorderedAccessView(_统计纹);
        _网格x暂 = 建纹理(32, 20, Format.R32_Float, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _网格y暂 = 建纹理(32, 20, Format.R32_Float, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _统计暂 = 建纹理(1, 1, Format.R32G32B32A32_Float, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _归约着色 = 造CS(归约HLSL(), "reduce_main", 名 + "归约");
        _统计着色 = 造CS(统计HLSL(), "stats_main", 名 + "统计");
        Cuda共享.Cu检查(Cuda共享.cuGraphicsD3D11RegisterResource(out _流资源, _流纹.NativePointer, Cuda共享.CU_GRAPHICS_REGISTER_FLAGS_NONE), "注册流纹");
        Cuda共享.Cu检查(Cuda共享.cuGraphicsD3D11RegisterResource(out _代价资源, _代价纹.NativePointer, Cuda共享.CU_GRAPHICS_REGISTER_FLAGS_NONE), "注册代价纹");
    }

    string 归约HLSL()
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
            int fx = cx * CELL_SPAN + dx * SAMPLE_STEP;
            int fy = cy * CELL_SPAN + dy * SAMPLE_STEP;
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
    // v44.7-merge-fix: motion-preserving subset (same rule as the 320 path, see Nvof.cs).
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
            CellX[id.xy] = -mv.x * PX_TO_PXS;
            CellY[id.xy] = -mv.y * PX_TO_PXS;
            ConfTx[id.xy] = saturate(0.5 + 0.5 * coh);
            return;
        }
    }
    bool ok = (cost <= COST_GATE) && (mad <= MAD_GATE) && (speed <= SPEED_GATE);
    float nanv = asfloat(0x7FC00000);
    if (!ok)
    {
        CellX[id.xy] = nanv; CellY[id.xy] = nanv; ConfTx[id.xy] = -1.0; return;
    }
    float conf = saturate((1.0 - cost * (1.0 / 255.0)) * saturate(1.0 - mad * (1.0 / MAD_GATE)));
    CellX[id.xy] = -mx * PX_TO_PXS;
    CellY[id.xy] = -my * PX_TO_PXS;
    ConfTx[id.xy] = conf;
}
";
        return src.Replace("CELL_SPAN", 格跨度.ToString(CultureInfo.InvariantCulture))
                  .Replace("SAMPLE_STEP", 抽样步.ToString(CultureInfo.InvariantCulture))
                  .Replace("PX_TO_PXS", 每流向量px_s.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("COST_GATE", Nvof.代价门.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("MAD_GATE", Nvof.散门.ToString("0.####", CultureInfo.InvariantCulture))
                  .Replace("SPEED_GATE", Nvof.速门低px.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("MOTION_MIN", Nvof.运动门低px.ToString("0.###", CultureInfo.InvariantCulture))
                  .Replace("MOTION_NMIN", Nvof.运动最少.ToString(CultureInfo.InvariantCulture))
                  .Replace("MOTION_COH", Nvof.运动相干.ToString("0.###", CultureInfo.InvariantCulture));
    }

    string 统计HLSL() => @"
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
            if (c < 0.0) continue;
            valid++;
            speedsum += sqrt(vx * vx + vy * vy);
            confsum += c;
            if (c < 0.3) lowconf++;
        }
    float n = max((float)valid, 1.0);
    Stats[int2(0, 0)] = float4((float)valid / 640.0, speedsum / n, confsum / n, (float)lowconf / n);
}
";

    /// <summary>CPU 字节输入（320 基线路径）。</summary>
    public bool 跑字节(byte[] 当前帧)
    {
        if (!已初始化) return false;
        try
        {
            long t0 = Stopwatch.GetTimestamp();
            IntPtr 入, 参;
            if (!_有前帧)
            {
                Cuda共享.上传主机到设备(当前帧, _入A指, _入A步, 输入宽, 输入高, 行字节(格式));
                Cuda共享.上传主机到设备(当前帧, _入B指, _入B步, 输入宽, 输入高, 行字节(格式));
                入 = _入A; 参 = _入B; _下用A = false; _有前帧 = true;
            }
            else
            {
                入 = _下用A ? _入A : _入B;
                参 = _下用A ? _入B : _入A;
                Cuda共享.上传主机到设备(当前帧, _下用A ? _入A指 : _入B指, _下用A ? _入A步 : _入B步, 输入宽, 输入高, 行字节(格式));
                _下用A = !_下用A;
            }
            上次上传ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            return 执行(入, 参);
        }
        catch (Exception e) { Console.WriteLine($"[640] {名} 帧失败：{e.Message}"); 已初始化 = false; return false; }
    }

    /// <summary>GPU 640 输入图（array→device）路径。</summary>
    public bool 跑纹理(IntPtr cuda资源)
    {
        if (!已初始化) return false;
        try
        {
            IntPtr 入, 参;
            if (!_有前帧) { 入 = _入A; 参 = _入B; _下用A = false; _有前帧 = true; }
            else
            {
                入 = _下用A ? _入A : _入B;
                参 = _下用A ? _入B : _入A;
                _下用A = !_下用A;
            }
            上次上传ms = Cuda共享.拷数组到设备(cuda资源, 入 == _入A ? _入A指 : _入B指,
                入 == _入A ? _入A步 : _入B步, 输入宽, 输入高, 行字节(格式));
            return 执行(入, 参);
        }
        catch (Exception e) { Console.WriteLine($"[640] {名} 帧失败：{e.Message}"); 已初始化 = false; return false; }
    }

    int 行字节(int 格式_) => 格式_ == FMT_ABGR8 ? 输入宽 * 4 : 输入宽;

    bool 执行(IntPtr 入, IntPtr 参)
    {
        var ein = new NV_OF_EXECUTE_INPUT_PARAMS
        {
            inputFrame = 入, referenceFrame = 参, externalHints = IntPtr.Zero, disableTemporalHints = 1,
            padding = 0, hPrivData = IntPtr.Zero, padding2 = 0, numRois = 0, roiData = IntPtr.Zero,
        };
        var eout = new NV_OF_EXECUTE_OUTPUT_PARAMS { outputBuffer = _输出Buf, outputCostBuffer = _代价Buf, hPrivData = IntPtr.Zero };
        long t1 = Stopwatch.GetTimestamp();
        Nv检查(_fnExec(_会话, ref ein, ref eout), "nvOFExecute");
        Cuda共享.Cu检查(Cuda共享.cuCtxSynchronize(), "sync(exec)");
        long t2 = Stopwatch.GetTimestamp();
        上次引擎ms = (t2 - t1) * 1000.0 / Stopwatch.Frequency;
        拷到纹理();
        long t3 = Stopwatch.GetTimestamp();
        上次拷ms = (t3 - t2) * 1000.0 / Stopwatch.Frequency;
        归约与回读();
        long t4 = Stopwatch.GetTimestamp();
        上次回读ms = (t4 - t3) * 1000.0 / Stopwatch.Frequency;
        帧数++;
        return true;
    }

    unsafe void 拷到纹理()
    {
        IntPtr* 资源 = stackalloc IntPtr[2];
        资源[0] = _流资源; 资源[1] = _代价资源;
        Cuda共享.Cu检查(Cuda共享.cuGraphicsMapResources(2, (IntPtr)资源, IntPtr.Zero), "map");
        try
        {
            Cuda共享.Cu检查(Cuda共享.cuGraphicsSubResourceGetMappedArray(out IntPtr 流数组, _流资源, 0, 0), "getArray流");
            Cuda共享.Cu检查(Cuda共享.cuGraphicsSubResourceGetMappedArray(out IntPtr 代价数组, _代价资源, 0, 0), "getArray代价");
            var m1 = new Cuda共享.CUDA_MEMCPY2D
            {
                srcMemoryType = Cuda共享.CU_MEMTYPE_DEVICE, srcDevice = (ulong)_输出指, srcPitch = (nuint)_输出步,
                dstMemoryType = Cuda共享.CU_MEMTYPE_ARRAY, dstArray = 流数组,
                WidthInBytes = (nuint)(输出宽 * 4), Height = (nuint)输出高,
            };
            Cuda共享.Cu检查(Cuda共享.cuMemcpy2D_v2(ref m1), "流→纹理");
            var m2 = new Cuda共享.CUDA_MEMCPY2D
            {
                srcMemoryType = Cuda共享.CU_MEMTYPE_DEVICE, srcDevice = (ulong)_代价指, srcPitch = (nuint)_代价步,
                dstMemoryType = Cuda共享.CU_MEMTYPE_ARRAY, dstArray = 代价数组,
                WidthInBytes = (nuint)输出宽, Height = (nuint)输出高,
            };
            Cuda共享.Cu检查(Cuda共享.cuMemcpy2D_v2(ref m2), "代价→纹理");
        }
        finally
        {
            Cuda共享.Cu检查(Cuda共享.cuGraphicsUnmapResources(2, (IntPtr)资源, IntPtr.Zero), "unmap");
        }
        Cuda共享.Cu检查(Cuda共享.cuCtxSynchronize(), "sync(拷)");
    }

    void 归约与回读()
    {
        上下文.CSSetShader(_归约着色, null, 0);
        上下文.CSSetShaderResources(0, 2, new[] { _流纹SRV, _代价纹SRV });
        上下文.CSSetUnorderedAccessViews(0, 3, new[] { _网格xUAV, _网格yUAV, _置信UAV });
        上下文.Dispatch(4, 3, 1);
        上下文.CSSetShaderResources(0, 2, new ID3D11ShaderResourceView[] { null, null });
        上下文.CSSetUnorderedAccessViews(0, 3, new ID3D11UnorderedAccessView[] { null, null, null });
        上下文.CSSetShader(_统计着色, null, 0);
        上下文.CSSetShaderResources(0, 3, new[] { _网格xSRV, _网格ySRV, _置信SRV });
        上下文.CSSetUnorderedAccessViews(0, 1, new[] { _统计UAV });
        上下文.Dispatch(1, 1, 1);
        上下文.CSSetShaderResources(0, 3, new ID3D11ShaderResourceView[] { null, null, null });
        上下文.CSSetUnorderedAccessViews(0, 1, new ID3D11UnorderedAccessView[] { null });
        上下文.CopyResource(_网格x暂, _网格x纹);
        上下文.CopyResource(_网格y暂, _网格y纹);
        上下文.CopyResource(_统计暂, _统计纹);
        var 缓x = new float[640]; var 缓y = new float[640]; var 统计 = new float[4];
        上下文.Map(_网格x暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mx);
        for (int y = 0; y < 20; y++) Marshal.Copy(IntPtr.Add(mx.DataPointer, (int)(y * mx.RowPitch)), 缓x, y * 32, 32);
        上下文.Unmap(_网格x暂, 0);
        上下文.Map(_网格y暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var my);
        for (int y = 0; y < 20; y++) Marshal.Copy(IntPtr.Add(my.DataPointer, (int)(y * my.RowPitch)), 缓y, y * 32, 32);
        上下文.Unmap(_网格y暂, 0);
        上下文.Map(_统计暂, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var ms);
        Marshal.Copy(ms.DataPointer, 统计, 0, 4);
        上下文.Unmap(_统计暂, 0);
        回读字节 += 32 * 20 * 8 + 16;
        for (int i = 0; i < 640; i++) { 网格x[i] = 缓x[i]; 网格y[i] = 缓y[i]; }
        有效比 = 统计[0]; 均速 = 统计[1]; 置信均 = 统计[2]; 低信占比 = 统计[3];
    }

    /// <summary>v44.7-merge：释放本引擎的 NVOF buffer/会话与 D3D11 资源（产品退出用；幂等）。
    /// 必须在 CUDA 上下文销毁前调用；全部逐项 try，避免清理阶段二次崩溃。</summary>
    public void 关()
    {
        try
        {
            if (_fnDestroyBuf != null && _会话 != IntPtr.Zero)
                foreach (var b in new[] { _入A, _入B, _输出Buf, _代价Buf })
                    if (b != IntPtr.Zero) { try { _fnDestroyBuf(b); } catch (Exception) { } }
        }
        catch (Exception) { }
        _入A = _入B = _输出Buf = _代价Buf = IntPtr.Zero;
        _入A指 = _入B指 = _输出指 = _代价指 = IntPtr.Zero;
        try { if (_fnDestroy != null && _会话 != IntPtr.Zero) _fnDestroy(_会话); } catch (Exception) { }
        _会话 = IntPtr.Zero;
        try { if (_流资源 != IntPtr.Zero) Cuda共享.cuGraphicsUnregisterResource(_流资源); } catch (Exception) { }
        try { if (_代价资源 != IntPtr.Zero) Cuda共享.cuGraphicsUnregisterResource(_代价资源); } catch (Exception) { }
        _流资源 = _代价资源 = IntPtr.Zero;
        foreach (var o in new IDisposable[] { _流纹SRV, _代价纹SRV, _网格xUAV, _网格yUAV, _置信UAV, _网格xSRV, _网格ySRV, _置信SRV, _统计UAV })
            try { o?.Dispose(); } catch (Exception) { }
        foreach (var o in new IDisposable[] { _流纹, _代价纹, _网格x纹, _网格y纹, _置信纹, _统计纹, _网格x暂, _网格y暂, _统计暂 })
            try { o?.Dispose(); } catch (Exception) { }
        _流纹SRV = null; _代价纹SRV = null; _网格xUAV = null; _网格yUAV = null; _置信UAV = null;
        _网格xSRV = null; _网格ySRV = null; _置信SRV = null; _统计UAV = null;
        _流纹 = null; _代价纹 = null; _网格x纹 = null; _网格y纹 = null; _置信纹 = null; _统计纹 = null;
        _网格x暂 = null; _网格y暂 = null; _统计暂 = null;
        已初始化 = false;
    }

    static void Nv检查(int 结果, string 动作)
    {
        if (结果 == NV_OF_SUCCESS) return;
        throw new InvalidOperationException($"{动作} → NV_OF_STATUS={结果}");
    }
}

/// <summary>
/// v44.7-merge：640×400 GRAY8 流场输入（**默认档**）产品封装。
/// 链路：眼.抓() 的全分辨率 景 →(D3D11 CS 4×4 盒平均，不读回、不进段)→ 640×400 R8 → CUDA 注册纹理
///       →(array→device 双跳)→ NVOF 640 GRAY8 会话 → outGrid=2 → GPU 归约 32×20 → 回读 5,120+16 B/帧。
/// 口径：640 输入 1 px = 4 屏 px → v = −NVOF×200 px/s（与 320 的 ×400 同为屏幕 px/s；178/Flow2/段 ABI 零改动）。
/// 回退：--流场输入=320 / 非 2560×1600 屏 / HDR 模式 / 初始化失败 → 主.cs 回 320 GRAY8 或旧块流（不静默）。
/// 证据：task-103（640 小样）；**50Hz 小位移产品级增益仍 UNVERIFIED**（该小样 15fps 位移偏大）。
/// 资源：独立 CUDA 上下文（≈99 MiB，与 320 档同量级，不叠加）+ 640 专属 ≈3 MiB（灰图/缓冲）
///       + 输入派生 pass ≈0.08 ms/帧（灰）+ array→device ≈0.16–0.19 ms/帧；回读不变。
/// </summary>
static class Nvof640产品
{
    public const int 输入宽 = 640, 输入高 = 400;
    /// <summary>回读字节/帧（32×20 float2 = 5,120 + 16 B 统计；与 320 档同口径，0 大图回读）。</summary>
    public const int 回读B = 32 * 20 * 8 + 16;
    public static bool 已初始化 { get; private set; }
    public static string 状态 = "未初始化";
    public static double 显存增量MiB;
    public static long 回读字节;
    static Nvof引擎 _引擎;

    /// <summary>用 眼 的 D3D11 设备建 CUDA 上下文 + 640 输入 pass + NVOF 640 会话（默认档；失败返回 false 时主.cs 回 320）。</summary>
    public static bool 初始化(ID3D11Device 设备, ID3D11DeviceContext 上下文, int 屏宽, int 屏高)
    {
        if (已初始化) return true;
        if (屏宽 != 流场输入640.宽 * 4 || 屏高 != 流场输入640.高 * 4)
        {
            状态 = $"屏幕 {屏宽}×{屏高} 不是 4×(640×400)（本机 2560×1600），640 GRAY8 输入不可用";
            return false;
        }
        try
        {
            double 前 = Nvof.显存用量MiB公开();
            Cuda共享.建上下文(设备.NativePointer);
            流场输入640.初始化(设备, 上下文, 屏宽, 屏高, true);
            _引擎 = new Nvof引擎("640GRAY", 输入宽, 输入高, 1, true);
            if (!_引擎.初始化(设备, 上下文)) { 状态 = "640 GRAY8 NVOF 会话初始化失败"; 关(); return false; }
            double 后 = Nvof.显存用量MiB公开();
            显存增量MiB = (前 >= 0 && 后 >= 0) ? Math.Max(0, 后 - 前) : 0;
            已初始化 = true;
            状态 = $"NVOF-640 GRAY8（全分辨率 景 → GPU 派生 640×400 灰，outGrid=2 → GPU 归约 32×20；" +
                   $"回读 {回读B} B/帧；显存 +{显存增量MiB:F1} MiB；设备={Cuda共享.设备名}）";
            return true;
        }
        catch (Exception e)
        {
            状态 = $"640 GRAY8 不可用：{e.GetType().Name} {e.Message}";
            try { 关(); } catch (Exception) { }
            return false;
        }
    }

    /// <summary>每新帧：景→640 灰 pass→CUDA array→device→NVOF execute→GPU 归约→回读 5,136 B。
    /// 结果镜像进 Nvof 公开面（下游 9 标量/Flow2 v3/掩膜/预算口径全部不变）。</summary>
    public static bool 跑(ID3D11ShaderResourceView 景SRV)
    {
        if (!已初始化) return false;
        try
        {
            流场输入640.跑灰(景SRV);
            if (!_引擎.跑纹理(流场输入640.灰资源)) return false;
            Array.Copy(_引擎.网格x, Nvof.网格x, 640);
            Array.Copy(_引擎.网格y, Nvof.网格y, 640);
            Nvof.有效比 = _引擎.有效比; Nvof.均速 = _引擎.均速;
            Nvof.置信均 = _引擎.置信均; Nvof.低信占比 = _引擎.低信占比;
            Nvof.上次引擎ms = _引擎.上次引擎ms;
            Nvof.上次归约ms = _引擎.上次拷ms + _引擎.上次归约ms;   // 与 320 档 "CUDA→D3D 拷贝 + GPU 归约" 同分段
            Nvof.上次回读ms = _引擎.上次回读ms;
            Nvof.回读字节 += 回读B;
            Nvof.帧数++;
            回读字节 += 回读B;
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine("[NVOF640] 帧失败：" + e.GetType().Name + " " + e.Message + "（主循环将回退旧块流）");
            已初始化 = false;
            try { 关(); } catch (Exception) { }
            return false;
        }
    }

    /// <summary>释放顺序：NVOF 引擎 buffer/会话 → 640 输入 pass → CUDA 上下文。必须在 眼.Dispose 之前调用。</summary>
    public static void 关()
    {
        try { _引擎?.关(); } catch (Exception) { }
        _引擎 = null;
        try { 流场输入640.关(); } catch (Exception) { }
        try { Cuda共享.销毁(); } catch (Exception) { }
        已初始化 = false;
    }

    /// <summary>启动行。</summary>
    public static string 报() => "光流底子：" + 状态;
}
