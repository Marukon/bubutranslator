using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace BubuTranslar.Services;

/// <summary>
/// 专业级 PDF / 学术文献 / 网页复制文本全方位智能清洗服务：
/// 1. 过滤隐形控制符（软连字符 \u00ad、零宽字符 \u200b 等）与全角/不间断空格规范化
/// 2. 西文印刷体连字（Ligatures）还原（如 ﬁ -> fi, ﬂ -> fl, ﬀ -> ff, ﬃ -> ffi 等）
/// 3. 跨行连字符截断单词自动平滑拼接（如 "differ-\n ent" -> "different"）
/// 4. 自动剔除跨页复制产生的孤立页码与页眉页脚（如 "- 12 -", "Page 12 of 45", 单独纯数字行）
/// 5. 智能列表与项目符号保护（•, 1., -, * 等保留行首换行，段内换行平滑合并）
/// 6. 中西文智能分流：CJK 中文换行无缝接合无多余空格，西文折行变单空格
/// 7. 标点符号前异常悬空空格修整（如 "word ," -> "word,"）
/// 8. 规范化破折号与数学减号，保留自然段落双换行
/// </summary>
public static partial class TextCleanService
{
    // 连字符跨行截断单词 (含多种连字符：ASCII -, 软连字符, Unicode连字符)
    private static readonly Regex HyphenBreakRegex = new(
        @"(\b[a-zA-Z]+)[-\u2010\u2011]\s*[\r\n]+\s*([a-zA-Z]+\b)",
        RegexOptions.Compiled
    );

    // 跨页孤立页码与页脚匹配（独占一行的页码格式）
    private static readonly Regex PageNumberRegex = new(
        @"(?<=\n|^)\s*(?:[-–—\s]*\d{1,4}[-–—\s]*|Page\s+\d+(?:\s+of\s+\d+)?|\[\s*\d{1,4}\s*\])\s*(?=\n|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    // 标记两个及以上空行的段落边界
    private static readonly Regex ParagraphSplitRegex = new(
        @"(\r?\n\s*){2,}",
        RegexOptions.Compiled
    );

    // 列表项起始标记 (如 "• ", "1. ", "a) ", "- ", "* ", "(1) ")
    private static readonly Regex ListItemRegex = new(
        @"^\s*(?:[•·▪▫●○\*\-–—]|\d+[\.\)]|\([0-9a-zA-Z]+\)|[a-zA-Z][\.\)])\s+",
        RegexOptions.Compiled
    );

    // 英文标点前异常悬空空格修整: "word ," -> "word,", "word ." -> "word."
    private static readonly Regex FloatingPunctuationRegex = new(
        @"\s+([,\.!?:;\)\]\}])",
        RegexOptions.Compiled
    );

    // 左括号后异常空格修整: "( word" -> "(word"
    private static readonly Regex OpeningBracketSpaceRegex = new(
        @"([\(\[\{])\s+",
        RegexOptions.Compiled
    );

    // 中文全角标点前后的多余空格
    private static readonly Regex CjkPunctuationSpaceRegex = new(
        @"\s*([，。！？；：、“”‘’（）【】《》])\s*",
        RegexOptions.Compiled
    );

    // 多个连续水平空格/制表符
    private static readonly Regex MultipleSpacesRegex = new(
        @"[ \t]{2,}",
        RegexOptions.Compiled
    );

    /// <summary>
    /// 全能清洗文本
    /// </summary>
    public static string CleanPdfText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        // 1. 过滤隐形字符与标准化特殊空白
        string text = input
            .Replace("\u00AD", "")   // Soft hyphen
            .Replace("\u200B", "")   // Zero width space
            .Replace("\u200C", "")   // ZWNJ
            .Replace("\u200D", "")   // ZWJ
            .Replace("\uFEFF", "")   // Byte order mark
            .Replace("\u200E", "")   // Left-to-right mark
            .Replace("\u200F", "")   // Right-to-left mark
            .Replace('\u00A0', ' ')  // Non-breaking space
            .Replace('\u3000', ' ')  // Full-width ideographic space
            .Replace('\u2212', '-'); // Unicode minus sign to ASCII dash

        // 2. 西文印刷连字 (Unicode Ligatures) 还原
        text = text
            .Replace("\uFB00", "ff")
            .Replace("\uFB01", "fi")
            .Replace("\uFB02", "fl")
            .Replace("\uFB03", "ffi")
            .Replace("\uFB04", "ffl")
            .Replace("\uFB05", "ft")
            .Replace("\uFB06", "st");

        // 3. 修复跨行英文单词连字符断折 (如 "inter-\n national" -> "international")
        text = HyphenBreakRegex.Replace(text, "$1$2");

        // 4. 统一换行符
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");

        // 5. 剔除跨页孤立页码（如独占一行的纯数字、- 12 - 等）
        text = PageNumberRegex.Replace(text, "");

        // 6. 按照 2 个或以上换行符拆分自然段落
        var rawParagraphs = ParagraphSplitRegex.Split(text);
        var cleanedParagraphs = new List<string>();

        foreach (var rawPara in rawParagraphs)
        {
            if (string.IsNullOrWhiteSpace(rawPara)) continue;

            string cleaned = CleanSingleParagraph(rawPara);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                cleanedParagraphs.Add(cleaned);
            }
        }

        return string.Join("\r\n\r\n", cleanedParagraphs).Trim();
    }

    private static string CleanSingleParagraph(string paragraph)
    {
        var lines = paragraph.Split('\n');
        var resultLines = new List<string>();
        var currentItem = new StringBuilder();

        foreach (var line in lines)
        {
            string trimmedLine = line.Trim();
            if (string.IsNullOrEmpty(trimmedLine)) continue;

            // 如果当前行是以列表符号开头，则另起一行
            if (ListItemRegex.IsMatch(trimmedLine))
            {
                if (currentItem.Length > 0)
                {
                    resultLines.Add(CleanLineContent(currentItem.ToString()));
                    currentItem.Clear();
                }
                currentItem.Append(trimmedLine);
            }
            else
            {
                if (currentItem.Length > 0)
                {
                    char lastChar = currentItem[^1];
                    char firstChar = trimmedLine[0];

                    if (IsCjk(lastChar) && IsCjk(firstChar))
                    {
                        // 中文接中文：直接拼接
                        currentItem.Append(trimmedLine);
                    }
                    else
                    {
                        // 英文或中西文混排：留一空格
                        currentItem.Append(' ').Append(trimmedLine);
                    }
                }
                else
                {
                    currentItem.Append(trimmedLine);
                }
            }
        }

        if (currentItem.Length > 0)
        {
            resultLines.Add(CleanLineContent(currentItem.ToString()));
        }

        return string.Join("\r\n", resultLines);
    }

    private static string CleanLineContent(string line)
    {
        // 1. 修复标点前多余悬空空格
        string s = FloatingPunctuationRegex.Replace(line, "$1");

        // 2. 修复开括号后多余空格
        s = OpeningBracketSpaceRegex.Replace(s, "$1");

        // 3. 修复全角中文标点多余空格
        s = CjkPunctuationSpaceRegex.Replace(s, "$1");

        // 4. 合并多余连续水平空格
        s = MultipleSpacesRegex.Replace(s, " ");

        return s.Trim();
    }

    private static bool IsCjk(char c)
    {
        return (c >= 0x4E00 && c <= 0x9FFF) ||
               (c >= 0x3400 && c <= 0x4DBF) ||
               (c >= 0x3040 && c <= 0x30FF) ||
               (c >= 0xAC00 && c <= 0xD7AF) ||
               (c >= 0xFF00 && c <= 0xFFEF);
    }
}
