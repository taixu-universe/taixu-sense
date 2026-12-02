using System;
using System.Linq;
using Vortice.D3DCompiler;
using Vortice.Direct3D;

namespace 感官;

/// <summary>
/// 着色器编译的唯一入口。
/// D3D 的字符串封送会把非 ASCII 字节弄坏，报错却是莫名其妙的
/// "error X3000: Illegal character" / "unexpected end of file"，
/// 定位不到是哪一行。所以这里先自己检查，直接指出第几行第几列。
/// 规则：HLSL 源码必须 100% ASCII，注释也不例外。
/// </summary>
public static class 着色器
{
    public static byte[] 编译(string 源, string 入口, string 名)
        => 编译(源, 入口, 名, "cs_5_0");

    /// <summary>v44.7g2r P1：目标档可指定（cs_5_0 计算 / ps_5_0 像素 / vs_5_0 顶点）。ASCII 检查同前。</summary>
    public static byte[] 编译(string 源, string 入口, string 名, string 目标)
    {
        for (int i = 0; i < 源.Length; i++)
        {
            if (源[i] < 128) continue;
            int 行 = 1, 列 = 1;
            for (int k = 0; k < i; k++)
            {
                if (源[k] == '\n') { 行++; 列 = 1; } else 列++;
            }
            throw new InvalidOperationException(
                $"着色器「{名}」有非 ASCII 字符：第 {行} 行第 {列} 列 '{源[i]}'（U+{(int)源[i]:X4}）。" +
                "HLSL 源码必须纯 ASCII，注释也一样。");
        }
        return Compiler.Compile(源, 入口, 名, 目标,
            ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
    }
}
