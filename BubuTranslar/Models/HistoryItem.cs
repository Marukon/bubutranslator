using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace BubuTranslar.Models;

public class HistoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string SourceText { get; set; } = string.Empty;
    public string TargetText { get; set; } = string.Empty;
    public bool IsDictionary { get; set; }
    public string SourceLangName { get; set; } = string.Empty;
    public string TargetLangName { get; set; } = string.Empty;

    [JsonIgnore]
    public string DisplayTime => Timestamp.ToString("yyyy-MM-dd HH:mm");

    [JsonIgnore]
    public string LanguageBadge => IsDictionary ? "📖 词典" : $"{SourceLangName} ➔ {TargetLangName}";
}

public class HistoryData
{
    public List<HistoryItem> Translations { get; set; } = [];
    public List<HistoryItem> Dictionaries { get; set; } = [];
}
