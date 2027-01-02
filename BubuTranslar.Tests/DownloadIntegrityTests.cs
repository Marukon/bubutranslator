using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BubuTranslar.Models;
using BubuTranslar.Services;
using Xunit;

namespace BubuTranslar.Tests;

public class DownloadIntegrityTests : IDisposable
{
    private static readonly Regex Hex40Regex = new("^[0-9a-f]{40}$", RegexOptions.Compiled);
    private static readonly Regex Hex64Regex = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

    private readonly string _tempDir;

    public DownloadIntegrityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "BubuTranslarTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp directory
        }
    }

    [Fact]
    public void GetPresetModels_AllEntriesUseImmutablePinnedRevisionsAndValidSha256()
    {
        List<DownloadableModelOption> presets = DownloadableModelOption.GetPresetModels();

        Assert.Equal(13, presets.Count);

        foreach (DownloadableModelOption model in presets)
        {
            Assert.False(string.IsNullOrWhiteSpace(model.Revision), $"{model.FileName} has empty Revision");
            Assert.NotEqual("master", model.Revision, StringComparer.OrdinalIgnoreCase);
            Assert.Matches(Hex40Regex, model.Revision);

            Assert.False(string.IsNullOrWhiteSpace(model.ExpectedSha256), $"{model.FileName} has empty ExpectedSha256");
            Assert.Matches(Hex64Regex, model.ExpectedSha256);

            Assert.Contains($"Revision={model.Revision}", model.DownloadUrl, StringComparison.Ordinal);
            Assert.DoesNotContain("Revision=master", model.DownloadUrl, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void BuildProcessStartInfo_UsesArgumentListWithChecksumAndPartStaging()
    {
        string expectedHash = new string('a', 64);
        var psi = Aria2DownloadManager.BuildProcessStartInfo(
            "/fake/aria2c",
            "https://example.com/model.gguf",
            "/tmp/models",
            "model.gguf.part",
            expectedHash);

        Assert.Equal(string.Empty, psi.Arguments);
        Assert.Contains($"--checksum=sha-256={expectedHash}", psi.ArgumentList);
        Assert.Contains("-o", psi.ArgumentList);
        Assert.Contains("model.gguf.part", psi.ArgumentList);
        Assert.Equal("https://example.com/model.gguf", psi.ArgumentList[^1]);
    }

    [Fact]
    public void BuildProcessStartInfo_OmitsChecksumWhenNull()
    {
        var psi = Aria2DownloadManager.BuildProcessStartInfo(
            "/fake/aria2c",
            "https://example.com/model.gguf",
            "/tmp/models",
            "model.gguf.part",
            null);

        Assert.Equal(string.Empty, psi.Arguments);
        Assert.DoesNotContain(psi.ArgumentList, arg => arg.StartsWith("--checksum=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("  ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789  ", true, "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("not-a-sha256", false, null)]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", false, null)]
    public void TryNormalizeSha256_ValidatesAndNormalizesInput(string? input, bool expectedValid, string? expectedNormalized)
    {
        bool actualValid = Aria2DownloadManager.TryNormalizeSha256(input, out string? actualNormalized);

        Assert.Equal(expectedValid, actualValid);
        Assert.Equal(expectedNormalized, actualNormalized);
    }

    [Fact]
    public async Task StartDownloadAsync_RejectsInvalidSha256BeforeSpawningDownloader()
    {
        bool resolverCalled = false;
        var manager = new Aria2DownloadManager(() =>
        {
            resolverCalled = true;
            return "/nonexistent/aria2c";
        });

        string? failedMessage = null;
        manager.Failed += (_, msg) => failedMessage = msg;

        bool result = await manager.StartDownloadAsync(
            "https://example.com/model.gguf",
            _tempDir,
            "model.gguf",
            expectedSha256: "invalid-hash");

        Assert.False(result);
        Assert.False(resolverCalled);
        Assert.NotNull(failedMessage);
    }

    [Fact]
    public async Task StartDownloadAsync_ValidSha256_MovesPartToTargetAndEmitsCompleted()
    {
        byte[] payload = Encoding.UTF8.GetBytes("valid-gguf-payload-for-sha256-test");
        string expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(payload));

        string fakeAria = CreateFakeDownloaderScript(payload, exitCode: 0);
        var manager = new Aria2DownloadManager(() => fakeAria);

        string? completedPath = null;
        string? failedMessage = null;
        manager.Completed += (_, path) => completedPath = path;
        manager.Failed += (_, msg) => failedMessage = msg;

        string outputDir = Path.Combine(_tempDir, "valid");
        bool result = await manager.StartDownloadAsync(
            "https://example.com/model.gguf",
            outputDir,
            "model.gguf",
            expectedSha256);

        string targetPath = Path.Combine(outputDir, "model.gguf");
        string partPath = targetPath + ".part";

        Assert.True(result, $"Expected success but failed with: {failedMessage}");
        Assert.Null(failedMessage);
        Assert.Equal(targetPath, completedPath);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(partPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(targetPath));
    }

    [Fact]
    public async Task StartDownloadAsync_MismatchedSha256_DeletesPartAndEmitsFailed()
    {
        byte[] tamperedPayload = Encoding.UTF8.GetBytes("tampered-gguf-payload");
        string expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("legitimate-gguf-payload")));

        string fakeAria = CreateFakeDownloaderScript(tamperedPayload, exitCode: 0, createControlFile: true);
        var manager = new Aria2DownloadManager(() => fakeAria);

        string? completedPath = null;
        string? failedMessage = null;
        manager.Completed += (_, path) => completedPath = path;
        manager.Failed += (_, msg) => failedMessage = msg;

        string outputDir = Path.Combine(_tempDir, "mismatch");
        bool result = await manager.StartDownloadAsync(
            "https://example.com/model.gguf",
            outputDir,
            "model.gguf",
            expectedSha256);

        string targetPath = Path.Combine(outputDir, "model.gguf");
        string partPath = targetPath + ".part";
        string controlPath = partPath + ".aria2";

        Assert.False(result);
        Assert.Null(completedPath);
        Assert.NotNull(failedMessage);
        Assert.Contains("SHA-256", failedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(targetPath));
        Assert.False(File.Exists(partPath));
        Assert.False(File.Exists(controlPath));
    }

    [Fact]
    public async Task StartDownloadAsync_WithoutSha256_AllowsCustomDownloadAndMovesPartToTarget()
    {
        byte[] payload = Encoding.UTF8.GetBytes("custom-unverified-gguf-payload");

        string fakeAria = CreateFakeDownloaderScript(payload, exitCode: 0);
        var manager = new Aria2DownloadManager(() => fakeAria);

        string? completedPath = null;
        manager.Completed += (_, path) => completedPath = path;

        string outputDir = Path.Combine(_tempDir, "custom");
        bool result = await manager.StartDownloadAsync(
            "https://example.com/custom.gguf",
            outputDir,
            "custom.gguf",
            expectedSha256: null);

        string targetPath = Path.Combine(outputDir, "custom.gguf");
        Assert.True(result);
        Assert.Equal(targetPath, completedPath);
        Assert.True(File.Exists(targetPath));
        Assert.False(File.Exists(targetPath + ".part"));
    }

    private string CreateFakeDownloaderScript(byte[] payload, int exitCode, bool createControlFile = false)
    {
        string payloadPath = Path.Combine(_tempDir, "payload_" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(payloadPath, payload);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            string scriptPath = Path.Combine(_tempDir, "fake_aria2_" + Guid.NewGuid().ToString("N") + ".cmd");
            string controlLine = createControlFile ? "type nul > \"%OUT_DIR%\\%OUT_FILE%.aria2\"\r\n" : string.Empty;
            string script =
                "@echo off\r\n" +
                "setlocal enabledelayedexpansion\r\n" +
                "set \"OUT_DIR=.\"\r\n" +
                "set \"OUT_FILE=out.part\"\r\n" +
                ":loop\r\n" +
                "if \"%~1\"==\"\" goto done\r\n" +
                "if \"%~1\"==\"-d\" (set \"OUT_DIR=%~2\" & shift & shift & goto loop)\r\n" +
                "if \"%~1\"==\"-o\" (set \"OUT_FILE=%~2\" & shift & shift & goto loop)\r\n" +
                "shift\r\n" +
                "goto loop\r\n" +
                ":done\r\n" +
                $"copy /Y \"{payloadPath}\" \"%OUT_DIR%\\%OUT_FILE%\" >nul\r\n" +
                controlLine +
                $"exit /b {exitCode}\r\n";
            File.WriteAllText(scriptPath, script);
            return scriptPath;
        }
        else
        {
            string scriptPath = Path.Combine(_tempDir, "fake_aria2_" + Guid.NewGuid().ToString("N") + ".sh");
            string controlLine = createControlFile ? "touch \"$OUT_DIR/$OUT_FILE.aria2\"\n" : string.Empty;
            string script =
                "#!/usr/bin/env bash\n" +
                "set -e\n" +
                "OUT_DIR=\".\"\n" +
                "OUT_FILE=\"out.part\"\n" +
                "while [ $# -gt 0 ]; do\n" +
                "  case \"$1\" in\n" +
                "    -d) OUT_DIR=\"$2\"; shift 2 ;;\n" +
                "    -o) OUT_FILE=\"$2\"; shift 2 ;;\n" +
                "    *) shift ;;\n" +
                "  esac\n" +
                "done\n" +
                $"cp \"{payloadPath}\" \"$OUT_DIR/$OUT_FILE\"\n" +
                controlLine +
                $"exit {exitCode}\n";
            File.WriteAllText(scriptPath, script);
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            return scriptPath;
        }
    }
}
