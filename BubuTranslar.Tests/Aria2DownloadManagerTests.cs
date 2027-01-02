using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BubuTranslar.Services;
using Xunit;

namespace BubuTranslar.Tests;

public class Aria2DownloadManagerTests
{
    [Theory]
    [InlineData("https://modelscope.cn/api/v1/models/Tencent-Hunyuan/Hy-MT3-1.8B-GGUF/repo?Revision=master&FilePath=Hy-MT3-1.8B-Q4_K_M.gguf")]
    [InlineData("https://huggingface.co/org/repo/resolve/main/model%20v1.gguf?download=true")]
    [InlineData("http://127.0.0.1:8080/models/local-model.gguf")]
    public void TryValidateDownloadUrl_AcceptsValidHttpAndHttpsUrls(string url)
    {
        bool ok = Aria2DownloadManager.TryValidateDownloadUrl(url, out Uri? uri, out string error);

        Assert.True(ok, error);
        Assert.NotNull(uri);
        Assert.Equal(string.Empty, error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://example.com/model.gguf\" --on-download-complete=calc.exe")]
    [InlineData("https://example.com/a\"b.gguf")]
    [InlineData("--on-download-complete=calc.exe")]
    [InlineData("-d")]
    [InlineData("https://example.com/model with spaces.gguf")]
    [InlineData("https://example.com/model.gguf\n--on-download-complete=calc.exe")]
    [InlineData("https://example.com/model.gguf\t--help")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://example.com/model.gguf")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/plain;base64,SGVsbG8=")]
    [InlineData("/relative/path/model.gguf")]
    public void TryValidateDownloadUrl_RejectsUnsafeOrNonHttpUrls(string? url)
    {
        bool ok = Aria2DownloadManager.TryValidateDownloadUrl(url, out Uri? uri, out string error);

        Assert.False(ok);
        Assert.Null(uri);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("Hy-MT3-1.8B-Q4_K_M.gguf")]
    [InlineData("custom-model.gguf")]
    [InlineData("my_model.v2.GGUF")]
    [InlineData("model with spaces.gguf")]
    public void TryValidateFileName_AcceptsValidGgufFileNames(string fileName)
    {
        bool ok = Aria2DownloadManager.TryValidateFileName(fileName, out string error);

        Assert.True(ok, error);
        Assert.Equal(string.Empty, error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".gguf")]
    [InlineData("model.bin")]
    [InlineData("model.exe")]
    [InlineData("-leading-hyphen.gguf")]
    [InlineData("--on-download-complete.gguf")]
    [InlineData("evil\".gguf")]
    [InlineData("a\" --on-download-complete=calc.exe \".gguf")]
    [InlineData("../escape.gguf")]
    [InlineData("..\\escape.gguf")]
    [InlineData("sub/model.gguf")]
    [InlineData("sub\\model.gguf")]
    [InlineData("a..b.gguf")]
    [InlineData("bad:name.gguf")]
    [InlineData("bad*name.gguf")]
    [InlineData("bad?name.gguf")]
    [InlineData("bad<name>.gguf")]
    [InlineData("bad|name.gguf")]
    [InlineData("bad\nname.gguf")]
    [InlineData(" leading-space.gguf")]
    [InlineData("trailing-space.gguf ")]
    [InlineData("CON.gguf")]
    [InlineData("nul.gguf")]
    public void TryValidateFileName_RejectsUnsafeFileNames(string? fileName)
    {
        bool ok = Aria2DownloadManager.TryValidateFileName(fileName, out string error);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(@"D:\", @"D:\")]
    [InlineData(@"D:\\", @"D:\")]
    [InlineData(@"C:\Models\", @"C:\Models")]
    [InlineData(@"C:\Models\\\", @"C:\Models")]
    [InlineData(@"/", @"/")]
    [InlineData(@"/tmp/models/", @"/tmp/models")]
    [InlineData(@"/tmp/models///", @"/tmp/models")]
    public void StripTrailingDirectorySeparatorsIfNotRoot_PreservesRootsAndTrimsSubdirs(string input, string expected)
    {
        string actual = Aria2DownloadManager.StripTrailingDirectorySeparatorsIfNotRoot(input);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildProcessStartInfo_UsesArgumentListWithSeparatorBeforeAbsoluteUri()
    {
        string url = "https://modelscope.cn/api/v1/models/Tencent-Hunyuan/Hy-MT3-1.8B-GGUF/repo?Revision=master&FilePath=Hy-MT3-1.8B-Q4_K_M%20test.gguf";
        Assert.True(Aria2DownloadManager.TryValidateDownloadUrl(url, out Uri? validatedUri, out _));

        string ariaPath = @"C:\BubuTranslar\runtimes\aria2\aria2c.exe";
        string outputDir = @"D:\";
        string fileName = "Hy-MT3-1.8B-Q4_K_M.gguf";

        var psi = Aria2DownloadManager.BuildProcessStartInfo(ariaPath, validatedUri!, outputDir, fileName);

        Assert.Equal(ariaPath, psi.FileName);
        Assert.Equal(string.Empty, psi.Arguments);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
        Assert.Equal(outputDir, psi.WorkingDirectory);

        string[] expectedArgs =
        [
            "-x", "16",
            "-s", "16",
            "-k", "1M",
            "-c",
            "--show-console-readout=false",
            "--summary-interval=1",
            "--file-allocation=none",
            "-d", outputDir,
            "-o", fileName,
            "--",
            validatedUri!.AbsoluteUri
        ];

        Assert.Equal(expectedArgs, psi.ArgumentList.ToArray());
    }

    [Fact]
    public void TryValidateDownloadInputs_NormalizesOutputDirAndKeepsTargetInsideOutputDir()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bubu-test-" + Guid.NewGuid().ToString("N"));
        string dirWithTrailingSlash = tempRoot + Path.DirectorySeparatorChar;

        bool ok = Aria2DownloadManager.TryValidateDownloadInputs(
            "https://example.com/models/test.gguf?token=abc%20123",
            dirWithTrailingSlash,
            "test.gguf",
            out Uri? validatedUri,
            out string normalizedOutputDir,
            out string targetFilePath,
            out string error);

        Assert.True(ok, error);
        Assert.NotNull(validatedUri);
        Assert.Equal("https://example.com/models/test.gguf?token=abc%20123", validatedUri!.AbsoluteUri);
        Assert.Equal(Path.GetFullPath(tempRoot), normalizedOutputDir);
        Assert.Equal(Path.Combine(normalizedOutputDir, "test.gguf"), targetFilePath);
    }

    [Theory]
    [InlineData("https://example.com/model.gguf\" --on-download-complete=calc.exe", "model.gguf")]
    [InlineData("file:///etc/passwd", "model.gguf")]
    [InlineData("https://example.com/model.gguf", "../escape.gguf")]
    [InlineData("https://example.com/model.gguf", "--evil.gguf")]
    [InlineData("https://example.com/model.gguf", "bad\"quote.gguf")]
    public async Task StartDownloadAsync_RejectsInvalidInputsWithoutCreatingDirectory(string url, string fileName)
    {
        string nonExistentDir = Path.Combine(Path.GetTempPath(), "bubu-reject-" + Guid.NewGuid().ToString("N"));
        var manager = new Aria2DownloadManager();
        string? capturedError = null;
        manager.Failed += (_, err) => capturedError = err;

        bool started = await manager.StartDownloadAsync(url, nonExistentDir, fileName);

        Assert.False(started);
        Assert.False(string.IsNullOrWhiteSpace(capturedError));
        Assert.False(Directory.Exists(nonExistentDir));
    }
}
