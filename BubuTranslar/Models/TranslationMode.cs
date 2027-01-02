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
