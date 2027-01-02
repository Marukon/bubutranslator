using System;
using System.Collections.Generic;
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

    private static readonly char[] WindowsInvalidFileNameChars =
    [
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    ];

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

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

    public static bool TryValidateDownloadUrl(string? url, out Uri? validatedUri, out string error)
    {
        validatedUri = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(url))
        {
            error = "下载地址不能为空。";
            return false;
        }

        foreach (char c in url)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                error = "下载地址不能包含空白字符或控制字符。";
                return false;
            }

            if (c == '"')
            {
                error = "下载地址不能包含双引号。";
                return false;
            }
        }

        if (url.StartsWith('-'))
        {
            error = "下载地址不能以连字符 (-) 开头。";
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            error = "下载地址格式无效，请输入完整的 HTTP/HTTPS 链接。";
            return false;
        }

        bool isHttpOrHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                          || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttpOrHttps)
        {
            error = "仅支持 HTTP 或 HTTPS 下载地址。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "下载地址缺少有效的主机名。";
            return false;
        }

        validatedUri = uri;
        return true;
    }

    public static bool TryValidateFileName(string? fileName, out string error)
    {
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(fileName))
        {
            error = "保存文件名不能为空。";
            return false;
        }

        if (!string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal))
        {
            error = "保存文件名首尾不能包含空白字符。";
            return false;
        }

        if (fileName.StartsWith('-'))
        {
            error = "保存文件名不能以连字符 (-) 开头。";
            return false;
        }

        if (fileName.Contains("..", StringComparison.Ordinal))
        {
            error = "保存文件名不能包含路径遍历片段 (..)。";
            return false;
        }

        char[] platformInvalidChars = Path.GetInvalidFileNameChars();
        foreach (char c in fileName)
        {
            if (char.IsControl(c) ||
                c == '/' ||
                c == '\\' ||
                c == Path.DirectorySeparatorChar ||
                c == Path.AltDirectorySeparatorChar ||
                Array.IndexOf(WindowsInvalidFileNameChars, c) >= 0 ||
                Array.IndexOf(platformInvalidChars, c) >= 0)
            {
                error = "保存文件名包含非法字符或路径分隔符。";
                return false;
            }
        }

        if (!fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || fileName.Length <= ".gguf".Length)
        {
            error = "保存文件名必须为有效的 .gguf 文件名。";
            return false;
        }

        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            error = "保存文件名必须是单个文件名，不能包含路径。";
            return false;
        }

        string baseName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(baseName) || WindowsReservedDeviceNames.Contains(baseName))
        {
            error = "保存文件名使用了系统保留名称。";
            return false;
        }

        return true;
    }

    internal static string StripTrailingDirectorySeparatorsIfNotRoot(string fullPath)
    {
        string result = fullPath;
        while (result.Length > 1)
        {
            // Preserve Windows drive roots such as "D:\" or "D:/"
            if (result.Length == 3 &&
                char.IsAsciiLetter(result[0]) &&
                result[1] == ':' &&
                (result[2] == '\\' || result[2] == '/'))
            {
                break;
            }

            if (OperatingSystem.IsWindows())
            {
                string trimmed = Path.TrimEndingDirectorySeparator(result);
                if (trimmed.Length == result.Length)
                {
                    break;
                }
                result = trimmed;
            }
            else if (result[^1] == '\\' || result[^1] == '/')
            {
                result = result[..^1];
            }
            else
            {
                break;
            }
        }

        return result;
    }

    public static bool TryValidateDownloadInputs(
        string? url,
        string? outputDir,
        string? fileName,
        out Uri? validatedUri,
        out string normalizedOutputDir,
        out string targetFilePath,
        out string error)
    {
        validatedUri = null;
        normalizedOutputDir = string.Empty;
        targetFilePath = string.Empty;

        if (!TryValidateDownloadUrl(url, out validatedUri, out error))
        {
            return false;
        }

        if (!TryValidateFileName(fileName, out error))
        {
            validatedUri = null;
            return false;
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            validatedUri = null;
            error = "模型保存目录不能为空。";
            return false;
        }

        char[] invalidPathChars = Path.GetInvalidPathChars();
        foreach (char c in outputDir)
        {
            if (char.IsControl(c) || c == '"' || Array.IndexOf(invalidPathChars, c) >= 0)
            {
                validatedUri = null;
                error = "模型保存目录包含非法字符。";
                return false;
            }
        }

        string fullOutputDir;
        try
        {
            fullOutputDir = Path.GetFullPath(outputDir);
        }
        catch (Exception)
        {
            validatedUri = null;
            error = "模型保存目录路径无效。";
            return false;
        }

        normalizedOutputDir = StripTrailingDirectorySeparatorsIfNotRoot(fullOutputDir);

        string candidateTargetPath;
        try
        {
            candidateTargetPath = Path.GetFullPath(Path.Combine(normalizedOutputDir, fileName!));
        }
        catch (Exception)
        {
            validatedUri = null;
            normalizedOutputDir = string.Empty;
            error = "目标文件路径无效。";
            return false;
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string baseDirWithSeparator = Path.EndsInDirectorySeparator(normalizedOutputDir)
            ? normalizedOutputDir
            : normalizedOutputDir + Path.DirectorySeparatorChar;

        string? targetDirectory = Path.GetDirectoryName(candidateTargetPath);
        if (!candidateTargetPath.StartsWith(baseDirWithSeparator, pathComparison) ||
            !string.Equals(targetDirectory, normalizedOutputDir, pathComparison))
        {
            validatedUri = null;
            normalizedOutputDir = string.Empty;
            error = "保存路径超出允许的模型目录范围。";
            return false;
        }

        targetFilePath = candidateTargetPath;
        error = string.Empty;
        return true;
    }

    public static ProcessStartInfo BuildProcessStartInfo(
        string ariaPath,
        Uri validatedUri,
        string normalizedOutputDir,
        string fileName,
        string? normalizedSha256 = null)
    {
        return BuildProcessStartInfoCore(ariaPath, validatedUri.AbsoluteUri, normalizedOutputDir, fileName, normalizedSha256);
    }

    internal static ProcessStartInfo BuildProcessStartInfo(
        string ariaPath,
        string url,
        string outputDir,
        string partFileName,
        string? normalizedSha256)
    {
        string normalizedUrl = Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            ? parsed.AbsoluteUri
            : url;
        return BuildProcessStartInfoCore(ariaPath, normalizedUrl, outputDir, partFileName, normalizedSha256);
    }

    private static ProcessStartInfo BuildProcessStartInfoCore(
        string ariaPath,
        string url,
        string outputDir,
        string outputFileName,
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

        // aria2c 16 线程断点续传加速参数（通过 ArgumentList 传参，避免命令行注入）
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
        psi.ArgumentList.Add(outputFileName);
        psi.ArgumentList.Add("--");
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
        if (!TryValidateDownloadInputs(url, outputDir, fileName, out Uri? validatedUri, out string normalizedOutputDir, out string targetFilePath, out string validationError))
        {
            Failed?.Invoke(this, validationError);
            return false;
        }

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

        if (!Directory.Exists(normalizedOutputDir))
        {
            Directory.CreateDirectory(normalizedOutputDir);
        }

        string partFileName = fileName + ".part";
        string partFilePath = Path.Combine(normalizedOutputDir, partFileName);

        Cancel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = _cts.Token;

        var psi = BuildProcessStartInfo(ariaPath, validatedUri!, normalizedOutputDir, partFileName, normalizedSha256);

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
