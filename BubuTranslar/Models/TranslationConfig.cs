using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BubuTranslar.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TranslationMode
{
    Auto,
    Dictionary,
    Translate
}

public record TranslationModeOption(TranslationMode Mode, string DisplayName, string Description);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InferenceEngine
{
    Auto,
    Cpu,
    Vulkan
}

public class TranslationConfig
{
    private string _modelDirectory = string.Empty;
    public string ModelDirectory
    {
        get => string.IsNullOrEmpty(_modelDirectory) ? BubuTranslar.Services.BackendManager.ResolveModelDirectory() : _modelDirectory;
        set => _modelDirectory = value;
    }
    public string SelectedModelFileName { get; set; } = "Hy-MT3-1.8B-Q4_K_M.gguf";
    public int BackendPort { get; set; } = 18080;
    public int Threads { get; set; } = Math.Max(2, Math.Min(8, Environment.ProcessorCount - 1));
    public InferenceEngine Engine { get; set; } = InferenceEngine.Auto;
    public string VulkanDevice { get; set; } = string.Empty;
    public int GpuLayers { get; set; } = 0; // Vulkan 模式下 0 交由引擎分配。
    public int ContextSize { get; set; } = 2048;
    public float Temperature { get; set; } = 0.7f;
    public int TopK { get; set; } = 20; // Hunyuan official recommendation
    public string DefaultSourceCode { get; set; } = "auto";
    public string DefaultTargetCode { get; set; } = "smart";
    public bool AutoCleanPdfNewlines { get; set; } = true;
    public bool RealtimeTranslation { get; set; } = true;
    public TranslationMode TranslationMode { get; set; } = TranslationMode.Auto;
    public bool DictShowPhonetics { get; set; } = false;
    public bool DictShowExamples { get; set; } = false;
    public bool EnableGrammarCheck { get; set; } = true;
    public bool EnableIdiomaticPolish { get; set; } = true;
    public bool IsDarkTheme { get; set; } = false;
    public bool EnableLogging { get; set; } = false;

    private static readonly string ConfigFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BubuTranslar"
    );
    private static readonly string ConfigPath = Path.Combine(ConfigFolder, "settings.json");

    public static TranslationConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var config = JsonSerializer.Deserialize<TranslationConfig>(json);
                if (config != null) return config;
            }
        }
        catch { }

        return new TranslationConfig();
    }

    public bool Save()
    {
        try
        {
            if (!Directory.Exists(ConfigFolder))
            {
                Directory.CreateDirectory(ConfigFolder);
            }
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
            return true;
        }
        catch { return false; }
    }
}
