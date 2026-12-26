using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

public static class HistoryService
{
    public const int MaxHistoryCount = 100;

    private static readonly string HistoryFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "BubuTranslar"
    );

    private static readonly string HistoryPath = Path.Combine(HistoryFolder, "history.json");
    private static readonly object _fileLock = new();

    public static HistoryData Load()
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(HistoryPath))
                {
                    string json = File.ReadAllText(HistoryPath);
                    var data = JsonSerializer.Deserialize<HistoryData>(json);
                    if (data != null)
                    {
                        data.Translations ??= [];
                        data.Dictionaries ??= [];
                        return data;
                    }
                }
            }
            catch { }

            return new HistoryData();
        }
    }

    public static void Save(IEnumerable<HistoryItem> translations, IEnumerable<HistoryItem> dictionaries)
    {
        lock (_fileLock)
        {
            try
            {
                if (!Directory.Exists(HistoryFolder))
                {
                    Directory.CreateDirectory(HistoryFolder);
                }

                var data = new HistoryData
                {
                    Translations = translations.Take(MaxHistoryCount).ToList(),
                    Dictionaries = dictionaries.Take(MaxHistoryCount).ToList()
                };

                string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(HistoryPath, json);
            }
            catch { }
        }
    }

    public static void AddRecord(IList<HistoryItem> list, HistoryItem item, int max = MaxHistoryCount)
    {
        // 查找是否已存在相同原文的旧记录，若存在则移除以置顶更新
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (string.Equals(list[i].SourceText.Trim(), item.SourceText.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                list.RemoveAt(i);
            }
        }

        list.Insert(0, item);

        while (list.Count > max)
        {
            list.RemoveAt(list.Count - 1);
        }
    }
}
