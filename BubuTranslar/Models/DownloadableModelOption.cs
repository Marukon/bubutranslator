using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BubuTranslar.Models;

public class DownloadableModelOption : INotifyPropertyChanged
{
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string RepoId { get; set; } = string.Empty;
    public long FileSizeBytes { get; set; }
    public string FileSizeFormatted { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public bool IsRecommended { get; set; }

    public string DownloadUrl => $"https://modelscope.cn/api/v1/models/{RepoId}/repo?Revision=master&FilePath={FileName}";

    private bool _isDownloaded;
    public bool IsDownloaded
    {
        get => _isDownloaded;
        set => SetField(ref _isDownloaded, value);
    }

    private bool _isDownloading;
    public bool IsDownloading
    {
        get => _isDownloading;
        set => SetField(ref _isDownloading, value);
    }

    private double _downloadProgress;
    public double DownloadProgress
    {
        get => _downloadProgress;
        set => SetField(ref _downloadProgress, value);
    }

    private string _speedText = string.Empty;
    public string SpeedText
    {
        get => _speedText;
        set => SetField(ref _speedText, value);
    }

    private string _statusText = "未下载";
    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    public static List<DownloadableModelOption> GetPresetModels()
    {
        return
        [
            new DownloadableModelOption
            {
                Name = "Hy-MT3 1.8B (标准 Q4 量化版)",
                FileName = "Hy-MT3-1.8B-Q4_K_M.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-1.8B-GGUF",
                FileSizeBytes = 1348432160,
                FileSizeFormatted = "1.26 GB",
                Description = "最新三代官方推荐模型，支持 102 种语言及游戏/OCR 场景优化，轻薄本流畅运行",
                Badge = "官方推荐",
                IsRecommended = true
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 1.8B (Q8_0 高精度量化)",
                FileName = "Hy-MT3-1.8B-Q8_0.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-1.8B-GGUF",
                FileSizeBytes = 1908528448,
                FileSizeFormatted = "1.78 GB",
                Description = "三代 1.8B 8-bit 高保真量化，精度接近原生 FP16，适合追求更优译文质量的场景",
                Badge = "高保真",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 7B (主力 Q4 量化版)",
                FileName = "Hy-MT3-7B-Q4_K_M.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-7B-GGUF",
                FileSizeBytes = 5145531232,
                FileSizeFormatted = "4.79 GB",
                Description = "三代 7B 稠密主力模型，长难句、文献及多语种表现更强（建议 8GB+ 显存或 16GB+ 内存）",
                Badge = "7B主力",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 7B (IQ2 轻量量化版)",
                FileName = "Hy-MT3-7B-IQ2.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-7B-GGUF",
                FileSizeBytes = 3868365664,
                FileSizeFormatted = "3.60 GB",
                Description = "三代 7B imatrix 2-bit 轻量量化，兼顾 7B 模型理解力与较低显存/内存占用",
                Badge = "7B轻量",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 7B (Q8_0 高精度量化)",
                FileName = "Hy-MT3-7B-Q8_0.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-7B-GGUF",
                FileSizeBytes = 8725748608,
                FileSizeFormatted = "8.13 GB",
                Description = "三代 7B 8-bit 高保真量化版（建议 12GB+ 显存或 16GB+ 内存）",
                Badge = "7B高保真",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 30B-A3B (旗舰 MoE Q4)",
                FileName = "Hy-MT3-30B-A3B-Q4_K_M.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-30B-A3B-GGUF",
                FileSizeBytes = 19502694048,
                FileSizeFormatted = "18.16 GB",
                Description = "三代 30B MoE 旗舰模型（每次仅激活 3B 参数），翻译水准顶尖（建议 24GB+ 内存或大显存）",
                Badge = "30B旗舰",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 30B-A3B (MoE IQ2 轻量版)",
                FileName = "Hy-MT3-30B-A3B-IQ2.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-30B-A3B-GGUF",
                FileSizeBytes = 13083836064,
                FileSizeFormatted = "12.19 GB",
                Description = "三代 30B MoE imatrix 2-bit 轻量版，降低高阶旗舰模型的内存门槛（建议 16GB+ 内存）",
                Badge = "30B轻量",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT3 30B-A3B (MoE Q8_0 无损版)",
                FileName = "Hy-MT3-30B-A3B-Q8_0.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT3-30B-A3B-GGUF",
                FileSizeBytes = 32791821792,
                FileSizeFormatted = "30.54 GB",
                Description = "三代 30B MoE 8-bit 极高保真版（建议 40GB+ 可用内存/显存）",
                Badge = "30B无损",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT2 1.8B (标准 Q4 量化版)",
                FileName = "Hy-MT2-1.8B-Q4_K_M.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT2-1.8B-GGUF",
                FileSizeBytes = 1133080448,
                FileSizeFormatted = "1.05 GB",
                Description = "二代轻量标准模型，兼顾翻译质量与速度，轻薄本CPU无缝畅跑（35~50字/秒）",
                Badge = "二代标准",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT2 1.8B (Q6_K 中高精度版)",
                FileName = "Hy-MT2-1.8B-Q6_K.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT2-1.8B-GGUF",
                FileSizeBytes = 1474785120,
                FileSizeFormatted = "1.37 GB",
                Description = "二代 6-bit 中高精度量化版，保留更多上下文语义细节，翻译流畅自然",
                Badge = "二代进阶",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT2 1.8B (Q8_0 高精度量化)",
                FileName = "Hy-MT2-1.8B-Q8_0.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT2-1.8B-GGUF",
                FileSizeBytes = 1908528192,
                FileSizeFormatted = "1.77 GB",
                Description = "二代 8-bit 高保真量化，精度近乎FP16无损",
                Badge = "二代高保真",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT2 1.8B (1.25Bit 极批量化版)",
                FileName = "Hy-MT2-1.8B-1.25Bit.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT2-1.8B-1.25Bit-GGUF",
                FileSizeBytes = 461860800,
                FileSizeFormatted = "440 MB",
                Description = "AngelSlim 极端压缩模型，占用内存极少，需配合专用 AngelSlim 运行时",
                Badge = "极低功耗",
                IsRecommended = false
            },
            new DownloadableModelOption
            {
                Name = "Hy-MT2 7B (旗舰翻译模型 Q4)",
                FileName = "Hy-MT2-7B-Q4_K_M.gguf",
                RepoId = "Tencent-Hunyuan/Hy-MT2-7B-GGUF",
                FileSizeBytes = 4624648896,
                FileSizeFormatted = "4.30 GB",
                Description = "二代 7B 翻译模型，处理专业领域文献与长难句更强（需8GB+空闲内存）",
                Badge = "二代7B",
                IsRecommended = false
            }
        ];
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}
