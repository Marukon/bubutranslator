using System;
using System.Diagnostics;
using System.IO;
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

    private Process? _ariaProcess;
    private CancellationTokenSource? _cts;

    private static readonly Regex AriaProgressRegex = new(
        @"\[#\w+\s+(?<dl>[^\/]+)\/(?<total>[^\(]+)\((?<pct>\d+)%\)\s+CN:\d+\s+DL:(?<spd>[^\s]+)(?:\s+ETA:(?<eta>[^\]]+))?\]",
        RegexOptions.Compiled
    );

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

    public async Task<bool> StartDownloadAsync(string url, string outputDir, string fileName, CancellationToken externalCt = default)
    {
        string? ariaPath = ResolveAria2Path();
        if (ariaPath == null || !File.Exists(ariaPath))
        {
            Failed?.Invoke(this, "未找到内置 aria2c.exe 下载器，请检查 runtimes\\aria2 目录。");
            return false;
        }

        if (!Directory.Exists(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        string targetFilePath = Path.Combine(outputDir, fileName);

        Cancel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _cts.Token;

        // aria2c 16 线程断点续传加速参数
        string args = $"-x 16 -s 16 -k 1M -c --show-console-readout=false --summary-interval=1 --file-allocation=none -d \"{outputDir}\" -o \"{fileName}\" \"{url}\"";

        var psi = new ProcessStartInfo
        {
            FileName = ariaPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = outputDir
        };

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

            if (_ariaProcess.ExitCode == 0 && File.Exists(targetFilePath))
            {
                ProgressChanged?.Invoke(this, new DownloadProgressEventArgs(100, "完成", "", "", "0s"));
                Completed?.Invoke(this, targetFilePath);
                return true;
            }
            else
            {
                Failed?.Invoke(this, $"下载中断 (退出代码: {_ariaProcess.ExitCode})");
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

    public void Cancel()
    {
        _cts?.Cancel();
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
