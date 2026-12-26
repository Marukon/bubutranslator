using System;
using System.IO;

namespace BubuTranslar.Models;

public class ModelInfo
{
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string FileSizeFormatted => FormatBytes(FileSizeBytes);
    public string Description { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public bool IsRecommended { get; set; }
    public bool IsCompatible { get; set; } = true;

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / 1024.0:F0} KB";
    }

    public override string ToString() => Name;
}
