using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BubuTranslar.Services;

public class HardwareSummary
{
    public string CpuName { get; set; } = "未知处理器";
    public int LogicalCores { get; set; }
    public double TotalRamGb { get; set; }
    public string InstructionSetSupport { get; set; } = "未知";

    // 推荐配置
    public int RecommendedThreads { get; set; } = 4;
}

public static class HardwareService
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    public static HardwareSummary DetectHardware()
    {
        var summary = new HardwareSummary
        {
            LogicalCores = Environment.ProcessorCount
        };

        // 0. 指令集检测 (AVX512 / AVX2 / AVX)
        try
        {
            if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported)
            {
                summary.InstructionSetSupport = "AVX-512";
            }
            else if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                summary.InstructionSetSupport = "AVX2";
            }
            else if (System.Runtime.Intrinsics.X86.Avx.IsSupported)
            {
                summary.InstructionSetSupport = "AVX";
            }
            else
            {
                summary.InstructionSetSupport = "SSE4.2 / x64";
            }
        }
        catch
        {
            summary.InstructionSetSupport = "未知";
        }

        // 1. 获取 CPU 型号
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key != null)
            {
                string? name = key.GetValue("ProcessorNameString") as string;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    summary.CpuName = name.Trim();
                }
            }
        }
        catch { }

        // 2. 获取内存状态 (Win32 API)
        try
        {
            var memStatus = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(memStatus))
            {
                summary.TotalRamGb = Math.Round(memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
            }
        }
        catch { }

        // 3. 计算针对当前机器的推荐推理参数
        // 线程数推荐：保留 1~2 核心给 UI 与系统，最低 2，最高 8
        summary.RecommendedThreads = Math.Clamp(summary.LogicalCores > 4 ? summary.LogicalCores - 2 : summary.LogicalCores - 1, 2, 8);

        return summary;
    }
}
