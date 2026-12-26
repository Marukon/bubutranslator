using System;
using System.Text;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

/// <summary>
/// 腾讯混元大模型官方翻译提示词生成引擎 (严格对标 GitHub 官方文档)
/// </summary>
public static class HunyuanPromptEngine
{
    /// <summary>
    /// 判断输入文本是否满足自动触发词典查询的特征。
    /// 规则（a3406c7）：自动模式下的「自动切换词典或翻译」仅对英文输入生效；
    /// 当输入为中文（或非英文）时，直接进入翻译模式，不触发词典切换。
    /// </summary>
    public static bool IsDictionaryCandidate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();

        // 包含硬回车换行肯定不是单个单词/短语
        if (trimmed.Contains('\n') || trimmed.Contains('\r')) return false;

        // 包含句子终止标点符号
        if (trimmed.Contains('。') || trimmed.Contains('！') || trimmed.Contains('？') ||
            trimmed.Contains(';') || trimmed.Contains('；') || trimmed.Contains('!') || trimmed.Contains('?'))
        {
            return false;
        }

        // 若包含任何中文字符（CJK），直接进入翻译模式，不触发自动词典切换
        foreach (char c in trimmed)
        {
            if (c >= 0x4E00 && c <= 0x9FFF)
            {
                return false;
            }
        }

        // 仅对检测为英文的输入生效
        if (LanguageDetector.DetectScript(trimmed) != "en")
        {
            return false;
        }

        // 必须包含至少一个英文字母
        bool hasLatin = false;
        foreach (char c in trimmed)
        {
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
            {
                hasLatin = true;
                break;
            }
        }
        if (!hasLatin) return false;

        // 长度超过 50 个字符不按单字查词
        if (trimmed.Length > 50) return false;

        // 分词后超过 4 个词不按单字查词（支持短语如 look forward to / break down）
        string[] words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 4) return false;

        return true;
    }

    /// <summary>
    /// 构建词典解析提示词 (默认仅输出词性与释义，音标和例句由设置控制)
    /// </summary>
    public static string BuildDictionaryPrompt(
        string sourceText,
        LanguageOption sourceLang,
        LanguageOption targetLang,
        bool showPhonetics = false,
        bool showExamples = false)
    {
        string targetName = targetLang.ChineseName;
        var sb = new StringBuilder();
        sb.Append("请将以下词语作为词典词条进行解析，列出其词性和常用").Append(targetName).Append("释义");

        if (showPhonetics && showExamples)
        {
            sb.Append("，并附带音标/读音和双语例句");
        }
        else if (showPhonetics)
        {
            sb.Append("，并附带音标/读音");
        }
        else if (showExamples)
        {
            sb.Append("，并附带双语例句");
        }

        sb.AppendLine("：");
        sb.AppendLine();
        sb.AppendLine(sourceText.Trim());
        return sb.ToString();
    }

    /// <summary>
    /// 构建符合混元模型规范的 Prompt
    /// </summary>
    public static string BuildPrompt(
        string sourceText,
        LanguageOption sourceLang,
        LanguageOption targetLang,
        string? terminology = null,
        string? context = null,
        bool isDictionaryMode = false,
        bool showPhonetics = false,
        bool showExamples = false)
    {
        if (string.IsNullOrWhiteSpace(sourceText))
            return string.Empty;

        // 词典模式优先级最高
        if (isDictionaryMode)
        {
            return BuildDictionaryPrompt(sourceText, sourceLang, targetLang, showPhonetics, showExamples);
        }

        // 判断是否涉及中文互译 (ZH <=> XX)
        bool isChinesePair = sourceLang.Code == "zh" || sourceLang.Code == "zh-TW" ||
                             targetLang.Code == "zh" || targetLang.Code == "zh-TW";

        // 如果源语言是“自动检测”，我们检测文本内容
        if (sourceLang.IsAutoDetect)
        {
            string detected = LanguageDetector.DetectScript(sourceText);
            isChinesePair = detected == "zh" || targetLang.Code == "zh" || targetLang.Code == "zh-TW";
        }

        var sb = new StringBuilder();

        // 1. 上下文/语境支持 (Contextual Translation)
        if (!string.IsNullOrWhiteSpace(context))
        {
            if (isChinesePair)
            {
                sb.AppendLine(context.Trim());
                sb.Append("参考上面的信息，把下面的文本翻译成")
                  .Append(targetLang.ChineseName)
                  .AppendLine("，注意不需要翻译上文，也不要额外解释：");
                sb.AppendLine(sourceText.Trim());
            }
            else
            {
                sb.AppendLine("[Background Information]");
                sb.AppendLine(context.Trim());
                sb.AppendLine();
                sb.Append("Please translate the following text into ")
                  .Append(targetLang.EnglishName)
                  .AppendLine(", taking the provided background information into consideration.");
                sb.AppendLine();
                sb.AppendLine("[Source Text]");
                sb.AppendLine(sourceText.Trim());
            }
            return sb.ToString();
        }

        // 2. 术语干预 (Terminology Intervention)
        if (!string.IsNullOrWhiteSpace(terminology))
        {
            if (isChinesePair)
            {
                sb.AppendLine("参考下面的翻译：");
                sb.AppendLine(terminology.Trim());
                sb.AppendLine();
                sb.Append("将以下文本翻译为").Append(targetLang.ChineseName).AppendLine("，注意只需要输出翻译后的结果，不要额外解释：");
                sb.AppendLine(sourceText.Trim());
            }
            else
            {
                sb.AppendLine("Reference the following translations:");
                sb.AppendLine(terminology.Trim());
                sb.AppendLine();
                sb.Append("Translate the following text into ")
                  .Append(targetLang.EnglishName)
                  .AppendLine(". Note that you must ONLY output the translated result without any additional explanation:");
                sb.AppendLine();
                sb.AppendLine(sourceText.Trim());
            }
            return sb.ToString();
        }

        // 3. 标准翻译模板 (ZH <=> XX 还是 XX <=> XX)
        if (isChinesePair)
        {
            // 中文与其他语言互译：采用中文指令
            sb.Append("将以下文本翻译为")
              .Append(targetLang.ChineseName)
              .AppendLine("，注意只需要输出翻译后的结果，不要额外解释：");
            sb.AppendLine();
            sb.AppendLine(sourceText.Trim());
        }
        else
        {
            // 非中文语言之间互译：采用英文指令与全称英文语言名 (Hy-MT3 官方指令格式)
            sb.Append("Translate the following text into ")
              .Append(targetLang.EnglishName)
              .AppendLine(". Note that you should only output the translated result without any additional explanation:");
            sb.AppendLine();
            sb.AppendLine(sourceText.Trim());
        }

        return sb.ToString();
    }
}
