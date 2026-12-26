using System.Collections.Generic;

namespace BubuTranslar.Models;

public class LanguageOption
{
    public string Code { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ChineseName { get; set; } = string.Empty;
    public string EnglishName { get; set; } = string.Empty;

    public bool IsAutoDetect => Code == "auto";
    public bool IsSmartTarget => Code == "smart";

    public override string ToString() => DisplayName;

    public static List<LanguageOption> GetTargetLanguages()
    {
        var list = new List<LanguageOption>
        {
            new() { Code = "smart", DisplayName = "🌐 智能选择", ChineseName = "智能选择", EnglishName = "Smart Select" }
        };
        list.AddRange(GetSupportedLanguages(includeAuto: false));
        return list;
    }

    public static List<LanguageOption> GetSupportedLanguages(bool includeAuto = false)
    {
        var list = new List<LanguageOption>();

        if (includeAuto)
        {
            list.Add(new LanguageOption { Code = "auto", DisplayName = "🌐 自动检测", ChineseName = "自动检测", EnglishName = "Auto Detect" });
        }

        list.AddRange([
            new LanguageOption { Code = "zh", DisplayName = "🇨🇳 简体中文", ChineseName = "中文", EnglishName = "Chinese" },
            new LanguageOption { Code = "en", DisplayName = "🇺🇸 英语", ChineseName = "英语", EnglishName = "English" },
            new LanguageOption { Code = "ja", DisplayName = "🇯🇵 日语", ChineseName = "日语", EnglishName = "Japanese" },
            new LanguageOption { Code = "ko", DisplayName = "🇰🇷 韩语", ChineseName = "韩语", EnglishName = "Korean" },
            new LanguageOption { Code = "fr", DisplayName = "🇫🇷 法语", ChineseName = "法语", EnglishName = "French" },
            new LanguageOption { Code = "de", DisplayName = "🇩🇪 德语", ChineseName = "德语", EnglishName = "German" },
            new LanguageOption { Code = "es", DisplayName = "🇪🇸 西班牙语", ChineseName = "西班牙语", EnglishName = "Spanish" },
            new LanguageOption { Code = "ru", DisplayName = "🇷🇺 俄语", ChineseName = "俄语", EnglishName = "Russian" },
            new LanguageOption { Code = "it", DisplayName = "🇮🇹 意大利语", ChineseName = "意大利语", EnglishName = "Italian" },
            new LanguageOption { Code = "pt", DisplayName = "🇵🇹 葡萄牙语", ChineseName = "葡萄牙语", EnglishName = "Portuguese" },
            new LanguageOption { Code = "ar", DisplayName = "🇸🇦 阿拉伯语", ChineseName = "阿拉伯语", EnglishName = "Arabic" },
            new LanguageOption { Code = "th", DisplayName = "🇹🇭 泰语", ChineseName = "泰语", EnglishName = "Thai" },
            new LanguageOption { Code = "vi", DisplayName = "🇻🇳 越南语", ChineseName = "越南语", EnglishName = "Vietnamese" },
            new LanguageOption { Code = "id", DisplayName = "🇮🇩 印尼语", ChineseName = "印尼语", EnglishName = "Indonesian" },
            new LanguageOption { Code = "zh-TW", DisplayName = "🇭🇰 繁体中文", ChineseName = "繁体中文", EnglishName = "Traditional Chinese" },
            new LanguageOption { Code = "yue", DisplayName = "🥟 粤语", ChineseName = "粤语", EnglishName = "Cantonese" },
            new LanguageOption { Code = "lzh", DisplayName = "📜 文言文", ChineseName = "文言文", EnglishName = "Classical Chinese" },
            new LanguageOption { Code = "bo", DisplayName = "🏔️ 藏语", ChineseName = "藏语", EnglishName = "Tibetan" },
            new LanguageOption { Code = "ug", DisplayName = "🏜️ 维吾尔语", ChineseName = "维吾尔语", EnglishName = "Uyghur" },
            new LanguageOption { Code = "mn", DisplayName = "🐎 蒙古语", ChineseName = "蒙古语", EnglishName = "Mongolian" },
        ]);

        return list;
    }
}
