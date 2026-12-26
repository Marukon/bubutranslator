using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BubuTranslar.Services;

public sealed record VulkanAdapter(string Id, string Name, int FreeMiB, bool Dedicated, string Key);
public sealed record VulkanInventory(IReadOnlyList<VulkanAdapter> Devices, string? Problem = null);

internal sealed partial class VulkanDeviceDiscovery
{
    private readonly object _probeLock = new();
    private Task<VulkanInventory>? _probe;

    public static string? ResolveServer() => new[] {
        Path.Combine(AppContext.BaseDirectory, "runtimes", "vulkan", "llama-server.exe"),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "runtimes", "vulkan", "llama-server.exe"))
    }.FirstOrDefault(File.Exists);

    public Task<VulkanInventory> ScanAsync()
    {
        lock (_probeLock)
            return _probe is { IsCompleted: false } ? _probe : _probe = ScanCoreAsync();
    }

    private static async Task<VulkanInventory> ScanCoreAsync()
    {
        var server = ResolveServer();
        if (server is null)
            return new([], "未找到内置 Vulkan 引擎。");

        // 正式包中的 bench 只执行设备枚举；额外日志提供 UMA 标记，区别独显和共享内存显卡。
        var folder = Path.GetDirectoryName(server)!;
        var executable = Path.Combine(folder, "llama-bench.exe");
        using var process = new Process { StartInfo = new ProcessStartInfo(executable, "--list-devices")
        {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        } };
        try
        {
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync();
            var log = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                return new([], "Vulkan 显卡检测超时。");
            }
            if (process.ExitCode != 0)
                return new([], $"Vulkan 显卡检测失败（代码 {process.ExitCode}）。");

            string stdout = await output.ConfigureAwait(false);
            string stderr = await log.ConfigureAwait(false);
            var dedicated = UmaPattern().Matches(stderr).Select(m => "Vulkan" + m.Groups[1].Value).ToHashSet();
            var listed = DevicePattern().Matches(stdout).ToArray();
            var names = listed.GroupBy(entry => entry.Groups[2].Value).ToDictionary(group => group.Key, group => group.Count());
            var devices = listed.Select(entry =>
            {
                string id = entry.Groups[1].Value;
                string name = entry.Groups[2].Value;
                int.TryParse(entry.Groups[3].Value, out int free);
                return new VulkanAdapter(id, name, free, dedicated.Contains(id), names[name] == 1 ? name : $"{name} · {id}");
            }).ToArray();
            return new(devices, devices.Length == 0 ? "未检测到兼容的 Vulkan 显卡。" : null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new([], $"Vulkan 显卡检测失败：{ex.Message}");
        }
    }

    [GeneratedRegex(@"^\s*(Vulkan\d+): (.+) \(\d+ MiB, (\d+) MiB free\)\r?$", RegexOptions.Multiline)]
    private static partial Regex DevicePattern();

    [GeneratedRegex(@"ggml_vulkan:\s*(\d+)\s*= [^\r\n]*?\| uma: 0\b")]
    private static partial Regex UmaPattern();
}
