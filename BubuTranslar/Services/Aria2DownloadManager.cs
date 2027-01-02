using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BubuTranslar.Services;

public class DownloadProgressEventArgs(double percent, string speed, string downloaded, string total, string eta) : EventArgs
{
    public double Percent { get; } = percent;
    public string Speed { get; } = speed;
    public string Downloaded { get; } = downloaded;
    public string Total { get; } = total;
    public string Eta { get; } = eta;
}

public class Aria2DownloadManager
{
    public event EventHandler<DownloadProgressEventArgs>? ProgressChanged;
    public event EventHandler<string>? Completed;
    public event EventHandler<string>? Failed;

    private readonly Func<string?> _aria2PathResolver;
    private Process? _ariaProcess;
    private CancellationTokenSource? _cts;

    private static readonly Regex AriaProgressRegex = new(
        @"\[#\w+\s+(?<dl>[^\/]+)\/(?<total>[^\(]+)\((?<pct>\d+)%\)\s+CN:\d+\s+DL:(?<spd>[^\s]+)(?:\s+ETA:(?<eta>[^\]]+))?\]",
        RegexOptions.Compiled
    );

    public Aria2DownloadManager(Func<string?>? aria2PathResolver = null)
    {
        _aria2PathResolver = aria2PathResolver ?? ResolveAria2Path;
    }

    public static bool TryNormalizeSha256(string? expectedSha256, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            normalized = null;
            return true;
        }

        string trimmed = expectedSha256.Trim();
        if (trimmed.Length != 64)
        {
            normalized = null;
            return false;
        }

        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c))
            {
                normalized = null;
                return false;
            }
        }

        normalized = trimmed.ToLowerInvariant();
        return true;
    }

    internal static ProcessStartInfo BuildProcessStartInfo(
        string ariaPath,
        string url,
        string outputDir,
        string partFileName,
        string? normalizedSha256)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ariaPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outputDir
        };

        // aria2c 16 线程断点续传加速参数
        psi.ArgumentList.Add("-x");
        psi.ArgumentList.Add("16");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("16");
        psi.ArgumentList.Add("-k");
        psi.ArgumentList.Add("1M");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("--show-console-readout=false");
        psi.ArgumentList.Add("--summary-interval=1");
        psi.ArgumentList.Add("--file-allocation=none");

        if (!string.IsNullOrEmpty(normalizedSha256))
        {
            psi.ArgumentList.Add($"--checksum=sha-256={normalizedSha256}");
        }

        psi.ArgumentList.Add("-d");
        psi.ArgumentList.Add(outputDir);
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(partFileName);
        psi.ArgumentList.Add(url);

        return psi;
    }

    public static string? ResolveAria2Path()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates = [
            Path.Combine(baseDir, "runtimes", "aria2", "aria2c.exe"),
            Path.Combine(baseDir, "..", "..", "..", "runtimes", "aria2", "aria2c.exe")
        ];

        foreach (var c in candidates)
        {
            string full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }

        return null;
    }

    public async Task<bool> StartDownloadAsync(
        string url,
        string outputDir,
        string fileName,
        string? expectedSha256 = null,
        CancellationToken externalCt = default)
    {
        if (!TryNormalizeSha256(expectedSha256, out string? normalizedSha256))
        {
            Failed?.Invoke(this, "提供的 SHA-256 校验值格式无效，应为 64 位十六进制字符串。");
            return false;
        }

        string? ariaPath = _aria2PathResolver();
        if (ariaPath == null || !File.Exists(ariaPath))
        {
            Failed?.Invoke(this, "未找到内置 aria2c.exe 下载器，请检查 runtimes\\aria2 目录。");
            return false;
        }

        if (!Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        string partFileName = fileName + ".part";
        string partFilePath = Path.Combine(outputDir, partFileName);
        string targetFilePath = Path.Combine(outputDir, fileName);

        Cancel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _cts.Token;

        var psi = BuildProcessStartInfo(ariaPath, url, outputDir, partFileName, normalizedSha256);

        try
        {
            _ariaProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };

            _ariaProcess.OutputDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;

                var match = AriaProgressRegex.Match(e.Data);
                if (match.Success)
                {
                    double.TryParse(match.Groups["pct"].Value, out double pct);
                    string dl = match.Groups["dl"].Value.Trim();
                    string total = match.Groups["total"].Value.Trim();
                    string spd = match.Groups["spd"].Value.Trim();
                    string eta = match.Groups["eta"].Value.Trim();

                    ProgressChanged?.Invoke(this, new DownloadProgressEventArgs(pct, spd, dl, total, eta));
                }
            };

            _ariaProcess.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data) && e.Data.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                {
                    // 记录错误
                }
            };

            _ariaProcess.Start();
            _ariaProcess.BeginOutputReadLine();
            _ariaProcess.BeginErrorReadLine();

            await _ariaProcess.WaitForExitAsync(ct);

            if (_ariaProcess.ExitCode == 0 && File.Exists(partFilePath))
            {
                if (!string.IsNullOrEmpty(normalizedSha256))
                {
                    ProgressChanged?.Invoke(this, new DownloadProgressEventArgs(99, "正在校验 SHA-256...", "", "", "0s"));

                    string actualSha256;
                    await using (var stream = new FileStream(
                        partFilePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        bufferSize: 81920,
                        useAsync: true))
                    {
                        byte[] hashBytes = await SHA256.HashDataAsync(stream, ct);
                        actualSha256 = Convert.ToHexStringLower(hashBytes);
                    }

                    if (!string.Equals(actualSha256, normalizedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteStagedFiles(partFilePath);
                        Failed?.Invoke(this, $"SHA-256 校验失败，已删除临时文件 (期望: {normalizedSha256[..12]}..., 实际: {actualSha256[..12]}...)");
                        return false;
                    }
                }

                File.Move(partFilePath, targetFilePath, overwrite: true);
                ProgressChanged?.Invoke(this, new DownloadProgressEventArgs(100, "完成", "", "", "0s"));
                Completed?.Invoke(this, targetFilePath);
                return true;
            }
            else
            {
                int exitCode = _ariaProcess.ExitCode;
                if (exitCode == 32)
                {
                    // aria2 exit code 32: checksum validation failed
                    TryDeleteStagedFiles(partFilePath);
                    Failed?.Invoke(this, "SHA-256 校验失败 (aria2 退出代码: 32)，已删除临时文件");
                }
                else
                {
                    Failed?.Invoke(this, $"下载中断 (退出代码: {exitCode})");
                }
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            Cancel();
            Failed?.Invoke(this, "用户已取消下载");
            return false;
        }
        catch (Exception ex)
        {
            Failed?.Invoke(this, $"下载发生异常: {ex.Message}");
            return false;
        }
    }

    private static void TryDeleteStagedFiles(string partFilePath)
    {
        try
        {
            if (File.Exists(partFilePath))
            {
                File.Delete(partFilePath);
            }
        }
        catch { }

        string controlFilePath = partFilePath + ".aria2";
        try
        {
            if (File.Exists(controlFilePath))
            {
                File.Delete(controlFilePath);
            }
        }
        catch { }
    }

    public void Cancel()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        if (_ariaProcess != null)
        {
            try
            {
                if (!_ariaProcess.HasExited)
                {
                    _ariaProcess.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                _ariaProcess.Dispose();
                _ariaProcess = null;
            }
        }
    }
}
