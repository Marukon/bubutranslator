using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BubuTranslar.Services;

public class HardwareSummary
{
    public string CpuName { get; set; } = "未知处理器";
    public int PhysicalCores { get; set; }
    public int LogicalCores { get; set; }
    public List<string> GpuNames { get; set; } = [];
    public bool HasDedicatedGpu { get; set; }
    public string DedicatedGpuName { get; set; } = string.Empty;
    public double TotalRamGb { get; set; }
    public double AvailableRamGb { get; set; }
    public string InstructionSetSupport { get; set; } = "未知";
    public bool IsAvx512Supported { get; set; }
    public bool IsAvx2Supported { get; set; }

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
            LogicalCores = Environment.ProcessorCount,
            PhysicalCores = Math.Max(1, Environment.ProcessorCount / 2)
        };

        // 0. 指令集检测 (AVX512 / AVX2 / AVX)
        try
        {
            summary.IsAvx512Supported = System.Runtime.Intrinsics.X86.Avx512F.IsSupported;
            summary.IsAvx2Supported = System.Runtime.Intrinsics.X86.Avx2.IsSupported;

            if (summary.IsAvx512Supported)
            {
                summary.InstructionSetSupport = "AVX-512";
            }
            else if (summary.IsAvx2Supported)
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
                summary.AvailableRamGb = Math.Round(memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0), 1);
            }
        }
        catch { }

        // 3. 获取 GPU 状态 (通过注册表显卡显示类枚举，极速毫秒级响应且无需 WMI 外部依赖)
        try
        {
            using var videoClassKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (videoClassKey != null)
            {
                foreach (string subKeyName in videoClassKey.GetSubKeyNames())
                {
                    if (subKeyName.Length == 4 && char.IsDigit(subKeyName[0]))
                    {
                        using var cardKey = videoClassKey.OpenSubKey(subKeyName);
                        string? desc = cardKey?.GetValue("DriverDesc") as string;
                        if (!string.IsNullOrWhiteSpace(desc) && !summary.GpuNames.Contains(desc))
                        {
                            summary.GpuNames.Add(desc);

                            // 判断是否为独立显卡 (如 NVIDIA GeForce MX250 / GTX / RTX 或 AMD Radeon 独立显卡)
                            if (desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                                desc.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                                desc.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                                desc.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
                                desc.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase))
                            {
                                summary.HasDedicatedGpu = true;
                                summary.DedicatedGpuName = desc;
                            }
                        }
                    }
                }
            }
        }
        catch { }

        // 4. 计算针对当前机器的推荐推理参数
        // 线程数推荐：保留 1~2 核心给 UI 与系统，最低 2，最高 8
        summary.RecommendedThreads = Math.Clamp(summary.LogicalCores > 4 ? summary.LogicalCores - 2 : summary.LogicalCores - 1, 2, 8);

        return summary;
    }
}
