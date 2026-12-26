using System.Linq;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

public static class LanguageDetector
{
    public static string DetectScript(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "en";

        int chineseCount = 0;
        int japaneseCount = 0;
        int koreanCount = 0;
        int cyrillicCount = 0;
        int arabicCount = 0;
        int latinCount = 0;

        foreach (char c in text)
        {
            // CJK Unified Ideographs
            if (c >= 0x4E00 && c <= 0x9FFF)
            {
                chineseCount++;
            }
            // Japanese Hiragana & Katakana
            else if ((c >= 0x3040 && c <= 0x309F) || (c >= 0x30A0 && c <= 0x30FF))
            {
                japaneseCount++;
            }
            // Korean Hangul
            else if (c >= 0xAC00 && c <= 0xD7AF)
            {
                koreanCount++;
            }
            // Cyrillic (Russian etc.)
            else if (c >= 0x0400 && c <= 0x04FF)
            {
                cyrillicCount++;
            }
            // Arabic
            else if (c >= 0x0600 && c <= 0x06FF)
            {
                arabicCount++;
            }
            // Latin
            else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
            {
                latinCount++;
            }
        }

        if (japaneseCount > 0) return "ja";
        if (koreanCount > 0) return "ko";
        if (chineseCount > latinCount && chineseCount > 0) return "zh";
        if (cyrillicCount > latinCount) return "ru";
        if (arabicCount > 0) return "ar";

        return "en";
    }

    /// <summary>
    /// 当用户选择“自动检测”时，推断出最适合的目标语言
    /// </summary>
    public static string ResolveTargetForAuto(string text, string currentTargetCode)
    {
        string detected = DetectScript(text);

        // 如果输入的是中文，而当前目标语言也是中文，自动调整目标为英语
        if (detected == "zh" && (currentTargetCode == "zh" || currentTargetCode == "auto"))
        {
            return "en";
        }

        // 如果输入的是外语（如英语、日语、韩语），默认翻译为简体中文
        if (detected != "zh" && currentTargetCode == "auto")
        {
            return "zh";
        }

        return currentTargetCode;
    }

    /// <summary>
    /// 智能解析目标语言：
    /// 若输入语言不管是自动中文还是手动中文，则输出为英文；
    /// 若是自动英文或手动英文，则为中文；
    /// 智能选择默认为中文。
    /// </summary>
    public static string ResolveSmartTarget(LanguageOption sourceLang, string sourceText, LanguageOption targetLang)
    {
        // 如果目标语言不是“智能选择”，则保持手动选择的目标语言
        if (!targetLang.IsSmartTarget && targetLang.Code != "smart")
        {
            if (sourceLang.IsAutoDetect && !string.IsNullOrWhiteSpace(sourceText))
            {
                return ResolveTargetForAuto(sourceText, targetLang.Code);
            }
            return targetLang.Code;
        }

        // 目标语言是“智能选择” (smart)
        bool isChineseSource = false;
        bool isEnglishSource = false;

        if (sourceLang.IsAutoDetect)
        {
            if (string.IsNullOrWhiteSpace(sourceText))
            {
                // 没输入文字，智能选择默认为中文
                return "zh";
            }
            string detected = DetectScript(sourceText);
            isChineseSource = (detected == "zh");
            isEnglishSource = (detected == "en");
        }
        else
        {
            // 手动选择源语言
            string code = sourceLang.Code.ToLowerInvariant();
            if (code == "zh" || code == "zh-tw" || code == "yue" || code == "lzh")
            {
                isChineseSource = true;
            }
            else if (code == "en")
            {
                isEnglishSource = true;
            }
        }

        if (isChineseSource)
        {
            return "en";
        }

        if (isEnglishSource)
        {
            return "zh";
        }

        // 若为其他语种或默认状态，智能选择默认为中文
        return "zh";
    }
}
