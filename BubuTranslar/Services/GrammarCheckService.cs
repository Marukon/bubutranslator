using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

/// <summary>
/// 纯本地离线语法纠错、地道润色与语言学差异归因解释引擎
/// 全程在本地 C# 进程运行，不依赖任何外部网络或大模型 API
/// </summary>
public static class GrammarCheckService
{
    private sealed class RuleDef
    {
        public GrammarIssueKind Kind { get; }
        public GrammarIssueCategory Category { get; }
        public Regex CompiledRegex { get; }
        public Func<Match, string> Replacer { get; }
        public Func<Match, string> ReasonBuilder { get; }
        public bool RequiresChinese { get; }
        public string? RequiredLiteral { get; }
        public StringComparison LiteralComparison { get; }

        public RuleDef(
            GrammarIssueKind kind,
            GrammarIssueCategory category,
            string pattern,
            Func<Match, string> replacer,
            Func<Match, string> reasonBuilder,
            RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.Compiled,
            bool requiresChinese = false,
            string? requiredLiteral = null)
        {
            Kind = kind;
            Category = category;
            CompiledRegex = new Regex(pattern, options);
            Replacer = replacer;
            ReasonBuilder = reasonBuilder;
            RequiresChinese = requiresChinese;
            RequiredLiteral = requiredLiteral ?? ExtractLongestRequiredWord(pattern);
            LiteralComparison = (options & RegexOptions.IgnoreCase) != 0
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        }

        private static string? ExtractLongestRequiredWord(string pattern)
        {
            // Only extract from pure \bword1\s+word2...\b literal-word patterns with no regex metacharacters
            if (!pattern.StartsWith(@"\b", StringComparison.Ordinal) || !pattern.EndsWith(@"\b", StringComparison.Ordinal))
                return null;

            string inner = pattern[2..^2];
            if (inner.Length == 0)
                return null;

            string? longest = null;
            int i = 0;
            while (i < inner.Length)
            {
                int start = i;
                while (i < inner.Length && ((uint)(inner[i] - 'a') <= 'z' - 'a' || (uint)(inner[i] - 'A') <= 'Z' - 'A'))
                    i++;

                int wordLen = i - start;
                if (wordLen == 0)
                    return null;

                if (longest == null || wordLen > longest.Length)
                    longest = inner.Substring(start, wordLen);

                if (i == inner.Length)
                    break;

                if (i + 3 <= inner.Length && inner[i] == '\\' && inner[i + 1] == 's' && inner[i + 2] == '+')
                {
                    i += 3;
                }
                else
                {
                    return null;
                }
            }

            return longest;
        }
    }

    private static readonly RegexOptions IC = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private static readonly RegexOptions CS = RegexOptions.Compiled;

    private static readonly Regex MultiSpaceRegex = new(@"[ \t]{2,}", RegexOptions.Compiled);
    private static readonly Regex ProtectedSpanRegex = new(
        @"`[^`\r\n]+`|https?://[^\s<>""']+|www\.[^\s<>""']+|[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|[A-Za-z]:\\[^\s""']+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> Prepositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "on", "at", "to", "for", "with", "of", "from", "by", "about", "into",
        "onto", "upon", "over", "under", "between", "among", "through", "during",
        "against", "toward", "towards", "across", "within", "without", "behind", "beyond"
    };

    private static readonly HashSet<string> Articles = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the"
    };

    private static readonly HashSet<string> Connectors = new(StringComparer.OrdinalIgnoreCase)
    {
        "however", "therefore", "moreover", "furthermore", "nevertheless", "meanwhile",
        "consequently", "although", "though", "while", "whereas", "because", "since",
        "unless", "thus", "hence", "otherwise", "instead", "additionally", "besides",
        "overall", "ultimately", "specifically", "notably", "for instance", "for example",
        "in addition", "as a result", "on the other hand"
    };

    private static readonly HashSet<string> Modals = new(StringComparer.OrdinalIgnoreCase)
    {
        "can", "could", "may", "might", "shall", "should", "will", "would", "must", "ought"
    };

    private static readonly HashSet<string> LightVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "make", "take", "give", "have", "do", "get", "put", "perform", "conduct", "carry"
    };

    private static readonly HashSet<string> PassiveAux = new(StringComparer.OrdinalIgnoreCase)
    {
        "is", "are", "was", "were", "be", "been", "being"
    };

    private static readonly HashSet<string> SilentHWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "hour", "hours", "hourly", "honest", "honestly", "honesty", "honor", "honors",
        "honour", "honours", "honorable", "honourable", "honorary", "heir", "heirs",
        "heiress", "herb", "herbal", "homage"
    };

    private static readonly HashSet<string> ConsonantSoundVowelWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "university", "universities", "universal", "universe", "unique", "uniquely",
        "unit", "units", "united", "union", "unions", "uniform", "uniforms", "unicorn",
        "unilateral", "unidirectional", "user", "users", "use", "used", "useful", "useless",
        "usual", "usually", "utility", "utilities", "utilize", "utensil", "utensils",
        "uranium", "ukulele", "european", "europe", "euro", "euros", "eulogy", "euphemism",
        "one", "once", "ouija", "url", "usb", "ufo", "ui", "ux", "uuid", "utf"
    };

    private static readonly HashSet<string> VowelSoundAcronyms = new(StringComparer.Ordinal)
    {
        "MBA", "FAQ", "HTML", "HTTP", "HTTPS", "MP3", "MP4", "FBI", "NBA", "NFL",
        "SMS", "SQL", "SSH", "SSL", "XML", "NGO", "NPC", "RPG", "LED", "LCD", "SSD",
        "HDD", "SDK", "API", "AI", "ML", "OS", "IP", "ID", "HR", "PR", "QA", "RD", "VIP"
    };

    private static readonly HashSet<string> AllowedRepeatedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "had", "that", "can", "bye", "ha", "blah", "no", "so", "very", "tsk",
        "bang", "knock", "pom", "cha", "yada", "ding", "tick", "boo", "choo", "wee"
    };

    private static readonly Dictionary<string, string> IrregularPastToBaseMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["went"] = "go", ["saw"] = "see", ["made"] = "make", ["took"] = "take",
        ["gave"] = "give", ["came"] = "come", ["wrote"] = "write", ["spoke"] = "speak",
        ["did"] = "do", ["had"] = "have", ["got"] = "get", ["bought"] = "buy",
        ["thought"] = "think", ["found"] = "find", ["knew"] = "know", ["ate"] = "eat",
        ["ran"] = "run", ["drank"] = "drink", ["heard"] = "hear", ["said"] = "say",
        ["learned"] = "learn", ["began"] = "begin", ["broke"] = "break", ["brought"] = "bring",
        ["built"] = "build", ["caught"] = "catch", ["chose"] = "choose", ["drove"] = "drive",
        ["fell"] = "fall", ["felt"] = "feel", ["flew"] = "fly", ["forgot"] = "forget",
        ["grew"] = "grow", ["held"] = "hold", ["kept"] = "keep", ["left"] = "leave",
        ["lost"] = "lose", ["meant"] = "mean", ["met"] = "meet", ["paid"] = "pay",
        ["rode"] = "ride", ["rose"] = "rise", ["sang"] = "sing", ["sat"] = "sit",
        ["sent"] = "send", ["shook"] = "shake", ["slept"] = "sleep", ["sold"] = "sell",
        ["spent"] = "spend", ["stood"] = "stand", ["stole"] = "steal", ["swam"] = "swim",
        ["taught"] = "teach", ["told"] = "tell", ["threw"] = "throw", ["understood"] = "understand",
        ["woke"] = "wake", ["won"] = "win", ["wore"] = "wear",
        ["is"] = "be", ["are"] = "be", ["was"] = "be", ["were"] = "be", ["has"] = "have",
        ["goes"] = "go", ["does"] = "do", ["makes"] = "make", ["takes"] = "take",
        ["gives"] = "give", ["comes"] = "come", ["works"] = "work", ["likes"] = "like",
        ["wants"] = "want", ["needs"] = "need", ["knows"] = "know", ["thinks"] = "think",
        ["says"] = "say", ["gets"] = "get", ["sees"] = "see", ["lives"] = "live",
        ["plays"] = "play", ["uses"] = "use", ["helps"] = "help", ["seems"] = "seem",
        ["looks"] = "look", ["feels"] = "feel", ["means"] = "mean", ["tries"] = "try",
        ["studies"] = "study",
        ["liked"] = "like", ["wanted"] = "want", ["worked"] = "work", ["played"] = "play",
        ["studied"] = "study", ["finished"] = "finish", ["tried"] = "try", ["used"] = "use",
        ["helped"] = "help", ["asked"] = "ask", ["started"] = "start", ["stopped"] = "stop",
        ["called"] = "call", ["needed"] = "need", ["moved"] = "move", ["lived"] = "live",
        ["happened"] = "happen", ["decided"] = "decide", ["received"] = "receive", ["believed"] = "believe"
    };

    private static readonly Dictionary<string, string> PastOrBaseToParticipleMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["went"] = "gone", ["go"] = "gone",
        ["saw"] = "seen", ["see"] = "seen",
        ["wrote"] = "written", ["write"] = "written",
        ["spoke"] = "spoken", ["speak"] = "spoken",
        ["did"] = "done", ["do"] = "done",
        ["ate"] = "eaten", ["eat"] = "eaten",
        ["ran"] = "run",
        ["drank"] = "drunk", ["drink"] = "drunk",
        ["took"] = "taken", ["take"] = "taken",
        ["gave"] = "given", ["give"] = "given",
        ["came"] = "come",
        ["began"] = "begun", ["begin"] = "begun",
        ["broke"] = "broken", ["break"] = "broken",
        ["chose"] = "chosen", ["choose"] = "chosen",
        ["fell"] = "fallen", ["fall"] = "fallen",
        ["forgot"] = "forgotten", ["forget"] = "forgotten",
        ["knew"] = "known", ["know"] = "known",
        ["sang"] = "sung", ["sing"] = "sung",
        ["stole"] = "stolen", ["steal"] = "stolen",
        ["threw"] = "thrown", ["throw"] = "thrown",
        ["drove"] = "driven", ["drive"] = "driven",
        ["flew"] = "flown", ["fly"] = "flown",
        ["grew"] = "grown", ["grow"] = "grown",
        ["hid"] = "hidden", ["hide"] = "hidden",
        ["rode"] = "ridden", ["ride"] = "ridden",
        ["rose"] = "risen", ["rise"] = "risen",
        ["shook"] = "shaken", ["shake"] = "shaken",
        ["show"] = "shown", ["showed"] = "shown",
        ["swam"] = "swum", ["swim"] = "swum",
        ["woke"] = "woken", ["wake"] = "woken",
        ["wore"] = "worn", ["wear"] = "worn",
        ["bite"] = "bitten", ["bit"] = "bitten",
        ["draw"] = "drawn", ["drew"] = "drawn",
        ["forgive"] = "forgiven", ["forgave"] = "forgiven",
        ["freeze"] = "frozen", ["froze"] = "frozen",
        ["prove"] = "proven"
    };

    private static readonly Dictionary<string, string> PresentToPastMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["go"] = "went", ["goes"] = "went",
        ["see"] = "saw", ["sees"] = "saw",
        ["eat"] = "ate", ["eats"] = "ate",
        ["buy"] = "bought", ["buys"] = "bought",
        ["come"] = "came", ["comes"] = "came",
        ["make"] = "made", ["makes"] = "made",
        ["take"] = "took", ["takes"] = "took",
        ["give"] = "gave", ["gives"] = "gave",
        ["write"] = "wrote", ["writes"] = "wrote",
        ["speak"] = "spoke", ["speaks"] = "spoke",
        ["do"] = "did", ["does"] = "did",
        ["have"] = "had", ["has"] = "had",
        ["meet"] = "met", ["meets"] = "met",
        ["find"] = "found", ["finds"] = "found",
        ["get"] = "got", ["gets"] = "got",
        ["tell"] = "told", ["tells"] = "told",
        ["leave"] = "left", ["leaves"] = "left",
        ["begin"] = "began", ["begins"] = "began",
        ["break"] = "broke", ["breaks"] = "broke",
        ["choose"] = "chose", ["chooses"] = "chose",
        ["drink"] = "drank", ["drinks"] = "drank",
        ["drive"] = "drove", ["drives"] = "drove",
        ["fall"] = "fell", ["falls"] = "fell",
        ["fly"] = "flew", ["flies"] = "flew",
        ["forget"] = "forgot", ["forgets"] = "forgot",
        ["know"] = "knew", ["knows"] = "knew",
        ["run"] = "ran", ["runs"] = "ran",
        ["send"] = "sent", ["sends"] = "sent",
        ["sing"] = "sang", ["sings"] = "sang",
        ["sit"] = "sat", ["sits"] = "sat",
        ["sleep"] = "slept", ["sleeps"] = "slept",
        ["spend"] = "spent", ["spends"] = "spent",
        ["swim"] = "swam", ["swims"] = "swam",
        ["teach"] = "taught", ["teaches"] = "taught",
        ["think"] = "thought", ["thinks"] = "thought",
        ["understand"] = "understood", ["understands"] = "understood",
        ["win"] = "won", ["wins"] = "won",
        ["am"] = "was", ["is"] = "was", ["are"] = "were"
    };

    private readonly record struct WordRule(string Replacement, string Reason);

    private static readonly (Dictionary<string, WordRule> Rules, int MinLength, int MaxLength) SingleWordRuleTable = BuildSingleWordRules();
    private static readonly Dictionary<string, WordRule> SingleWordRules = SingleWordRuleTable.Rules;
    private static readonly int MinWordRuleLength = SingleWordRuleTable.MinLength;
    private static readonly int MaxWordRuleLength = SingleWordRuleTable.MaxLength;
    private static readonly List<RuleDef> GrammarRules = BuildGrammarRules();
    private static readonly List<RuleDef> IdiomaticRules = BuildIdiomaticRules();

    /// <summary>
    /// 执行纯本地离线语法纠错与地道润色
    /// </summary>
    public static GrammarCheckResult Analyze(
        string input,
        bool enableGrammar = true,
        bool enablePolish = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string original = input ?? string.Empty;
        if (string.IsNullOrWhiteSpace(original) || (!enableGrammar && !enablePolish))
        {
            return new GrammarCheckResult
            {
                OriginalText = original,
                CorrectedText = original,
                GrammarEnabled = enableGrammar,
                PolishEnabled = enablePolish
            };
        }

        // 保护 URL、邮箱、行内代码与文件路径，防止规则误改技术内容
        var protectedMap = new List<string>();
        string current = MaskProtectedSpans(original, protectedMap);
        var issues = new List<GrammarIssue>();

        if (enableGrammar)
        {
            current = ApplySingleWordRules(current, issues, cancellationToken);
            current = ApplyRules(current, GrammarRules, issues, cancellationToken);
        }

        if (enablePolish)
        {
            current = ApplyRules(current, IdiomaticRules, issues, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 整理多余连续空格（保留换行）
        current = MultiSpaceRegex.Replace(current, " ");
        current = RestoreProtectedSpans(current, protectedMap);

        cancellationToken.ThrowIfCancellationRequested();

        // 计算词级 Diff 与可点击 Hunks（绝不对整段画删除线）
        var rawDiff = TextDiffService.ComputeWordDiff(original, current);
        var (indexedTokens, hunks) = TextDiffService.ExtractDiffHunks(rawDiff, issues);

        return new GrammarCheckResult
        {
            OriginalText = original,
            CorrectedText = current,
            GrammarEnabled = enableGrammar,
            PolishEnabled = enablePolish,
            DiffTokens = indexedTokens,
            Hunks = hunks,
            Issues = issues
        };
    }

    /// <summary>
    /// 在已有本地语法检查结果之上仅叠加本地地道润色规则，避免重复执行 GrammarRules
    /// </summary>
    public static GrammarCheckResult ApplyIdiomaticPolish(
        GrammarCheckResult grammarOnlyResult,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (grammarOnlyResult == null)
            return new GrammarCheckResult { PolishEnabled = true };

        string original = grammarOnlyResult.OriginalText ?? string.Empty;
        string baseText = grammarOnlyResult.CorrectedText ?? original;
        if (string.IsNullOrWhiteSpace(baseText))
        {
            return new GrammarCheckResult
            {
                OriginalText = original,
                CorrectedText = baseText,
                GrammarEnabled = grammarOnlyResult.GrammarEnabled,
                PolishEnabled = true
            };
        }

        var protectedMap = new List<string>();
        string current = MaskProtectedSpans(baseText, protectedMap);
        var issues = new List<GrammarIssue>(grammarOnlyResult.Issues);

        current = ApplyRules(current, IdiomaticRules, issues, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        current = MultiSpaceRegex.Replace(current, " ");
        current = RestoreProtectedSpans(current, protectedMap);

        cancellationToken.ThrowIfCancellationRequested();

        var rawDiff = TextDiffService.ComputeWordDiff(original, current);
        var (indexedTokens, hunks) = TextDiffService.ExtractDiffHunks(rawDiff, issues);

        return new GrammarCheckResult
        {
            OriginalText = original,
            CorrectedText = current,
            GrammarEnabled = grammarOnlyResult.GrammarEnabled,
            PolishEnabled = true,
            DiffTokens = indexedTokens,
            Hunks = hunks,
            Issues = issues
        };
    }

    /// <summary>
    /// 将本地正则语法检查结果与本地混元模型回译润色结果融合：
    /// 保留已有正则规则的精准原因，并为回译产生的新差异通过 ExplainIdiomaticDiffHunk 生成语言学归因解释
    /// </summary>
    public static GrammarCheckResult MergeWithBackTranslation(
        string original,
        GrammarCheckResult localResult,
        string backTranslatedText)
    {
        string orig = original ?? string.Empty;
        string polished = (backTranslatedText ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(polished))
            return localResult;

        polished = MultiSpaceRegex.Replace(polished, " ");

        // 计算原文与最终回译润色稿之间的精准词级 Diff
        var rawDiff = TextDiffService.ComputeWordDiff(orig, polished);
        var (indexedTokens, hunks) = TextDiffService.ExtractDiffHunks(rawDiff, localResult.Issues);

        // 构造完整的 Issues 列表（保留本地规则命中记录 + 补充回译新增差异）
        var mergedIssues = new List<GrammarIssue>(localResult.Issues);
        foreach (var hunk in hunks)
        {
            bool alreadyCovered = mergedIssues.Any(i =>
                string.Equals(i.Original.Trim(), hunk.OriginalText, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(i.Replacement.Trim(), hunk.RevisedText, StringComparison.OrdinalIgnoreCase));

            if (!alreadyCovered)
            {
                mergedIssues.Add(new GrammarIssue
                {
                    Kind = hunk.Kind,
                    Category = hunk.Category,
                    Original = hunk.OriginalText,
                    Replacement = hunk.RevisedText,
                    Reason = hunk.Reason
                });
            }
        }

        return new GrammarCheckResult
        {
            OriginalText = orig,
            CorrectedText = polished,
            GrammarEnabled = localResult.GrammarEnabled,
            PolishEnabled = true,
            DiffTokens = indexedTokens,
            Hunks = hunks,
            Issues = mergedIssues
        };
    }

    /// <summary>
    /// 仅采纳某一条修改建议，返回部分应用后的新文本（供逐条采纳功能使用）
    /// </summary>
    public static string ApplySingleHunk(GrammarCheckResult result, int targetHunkIndex)
    {
        if (result == null || result.DiffTokens.Count == 0 ||
            targetHunkIndex < 0 || targetHunkIndex >= result.Hunks.Count)
        {
            return result?.OriginalText ?? string.Empty;
        }

        var sb = new StringBuilder(result.OriginalText.Length + 32);
        foreach (var token in result.DiffTokens)
        {
            switch (token.Kind)
            {
                case DiffTokenKind.Equal:
                    sb.Append(token.Text);
                    break;
                case DiffTokenKind.Delete:
                    if (token.HunkIndex != targetHunkIndex)
                        sb.Append(token.Text);
                    break;
                case DiffTokenKind.Insert:
                    if (token.HunkIndex == targetHunkIndex)
                        sb.Append(token.Text);
                    break;
            }
        }

        return MultiSpaceRegex.Replace(sb.ToString(), " ");
    }

    /// <summary>
    /// 忽略某一条修改建议，仅保留其余未忽略的修改并重新构建 Diff 与 Hunks
    /// </summary>
    public static GrammarCheckResult DismissSingleHunk(GrammarCheckResult result, int targetHunkIndex)
    {
        if (result == null || result.DiffTokens.Count == 0 ||
            targetHunkIndex < 0 || targetHunkIndex >= result.Hunks.Count)
        {
            return result ?? new GrammarCheckResult();
        }

        var sb = new StringBuilder(result.CorrectedText.Length + 32);
        foreach (var token in result.DiffTokens)
        {
            switch (token.Kind)
            {
                case DiffTokenKind.Equal:
                    sb.Append(token.Text);
                    break;
                case DiffTokenKind.Delete:
                    if (token.HunkIndex == targetHunkIndex)
                        sb.Append(token.Text);
                    break;
                case DiffTokenKind.Insert:
                    if (token.HunkIndex != targetHunkIndex)
                        sb.Append(token.Text);
                    break;
            }
        }

        string nextCorrected = MultiSpaceRegex.Replace(sb.ToString(), " ");

        // 将剩余 Hunks 转为已知 Issues，确保重新 Diff 后保留原有分类与原因
        var remainingIssues = new List<GrammarIssue>(result.Hunks.Count);
        foreach (var h in result.Hunks)
        {
            if (h.Index == targetHunkIndex) continue;
            remainingIssues.Add(new GrammarIssue
            {
                Kind = h.Kind,
                Category = h.Category,
                Original = h.OriginalText,
                Replacement = h.RevisedText,
                Reason = h.Reason
            });
        }
        remainingIssues.AddRange(result.Issues);

        var rawDiff = TextDiffService.ComputeWordDiff(result.OriginalText, nextCorrected);
        var (indexedTokens, hunks) = TextDiffService.ExtractDiffHunks(rawDiff, remainingIssues);

        return new GrammarCheckResult
        {
            OriginalText = result.OriginalText,
            CorrectedText = nextCorrected,
            GrammarEnabled = result.GrammarEnabled,
            PolishEnabled = result.PolishEnabled,
            DiffTokens = indexedTokens,
            Hunks = hunks,
            Issues = remainingIssues
        };
    }

    private static string MaskProtectedSpans(string text, List<string> store)
    {
        return ProtectedSpanRegex.Replace(text, m =>
        {
            int idx = store.Count;
            store.Add(m.Value);
            return $"\uE000{idx}\uE001";
        });
    }

    private static string RestoreProtectedSpans(string text, List<string> store)
    {
        if (store.Count == 0) return text;
        for (int i = store.Count - 1; i >= 0; i--)
        {
            text = text.Replace($"\uE000{i}\uE001", store[i], StringComparison.Ordinal);
        }
        return text;
    }

    private static bool IsRegexWordChar(char c)
    {
        if ((uint)(c - 'a') <= 'z' - 'a' ||
            (uint)(c - 'A') <= 'Z' - 'A' ||
            (uint)(c - '0') <= '9' - '0' ||
            c == '_')
        {
            return true;
        }

        if (c < 128)
            return false;

        return CharUnicodeInfo.GetUnicodeCategory(c) is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or
            UnicodeCategory.NonSpacingMark or
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.ConnectorPunctuation;
    }

    private static string ApplySingleWordRules(
        string text,
        List<GrammarIssue> issues,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        cancellationToken.ThrowIfCancellationRequested();

        var lookup = SingleWordRules.GetAlternateLookup<ReadOnlySpan<char>>();
        ReadOnlySpan<char> span = text.AsSpan();
        StringBuilder? sb = null;
        int lastIndex = 0;
        int i = 0;
        int len = span.Length;

        while (i < len)
        {
            if (!IsRegexWordChar(span[i]))
            {
                i++;
                continue;
            }

            int start = i;
            bool allAsciiLetters = true;
            while (i < len && IsRegexWordChar(span[i]))
            {
                char c = span[i];
                if (!((uint)(c - 'a') <= 'z' - 'a' || (uint)(c - 'A') <= 'Z' - 'A'))
                {
                    allAsciiLetters = false;
                }
                i++;
            }

            int tokenLen = i - start;
            if (!allAsciiLetters || tokenLen < MinWordRuleLength || tokenLen > MaxWordRuleLength)
                continue;

            ReadOnlySpan<char> tokenSpan = span.Slice(start, tokenLen);
            if (!lookup.TryGetValue(tokenSpan, out var wordRule))
                continue;

            string origSpan = text.Substring(start, tokenLen);
            if (origSpan.Contains('\uE000'))
                continue;

            string replacement = wordRule.Replacement;
            if (string.Equals(origSpan, replacement, StringComparison.Ordinal))
                continue;

            replacement = PreserveLeadingCase(origSpan, replacement, GrammarIssueCategory.Spelling);
            if (string.Equals(origSpan, replacement, StringComparison.Ordinal))
                continue;

            issues.Add(new GrammarIssue
            {
                Kind = GrammarIssueKind.Grammar,
                Category = GrammarIssueCategory.Spelling,
                Original = origSpan,
                Replacement = replacement,
                Reason = wordRule.Reason,
                StartIndex = start,
                Length = tokenLen
            });

            sb ??= new StringBuilder(len + 32);
            sb.Append(text, lastIndex, start - lastIndex);
            sb.Append(replacement);
            lastIndex = i;
        }

        if (sb == null)
            return text;

        sb.Append(text, lastIndex, len - lastIndex);
        return sb.ToString();
    }

    private static bool ContainsChinese(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c >= 0x4E00 && c <= 0x9FFF)
                return true;
        }
        return false;
    }

    private static string ApplyRules(
        string text,
        List<RuleDef> rules,
        List<GrammarIssue> issues,
        CancellationToken cancellationToken = default)
    {
        string current = text;
        bool hasChinese = ContainsChinese(current);

        for (int r = 0; r < rules.Count; r++)
        {
            if ((r & 15) == 0 && cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var rule = rules[r];
            if (rule.RequiresChinese && !hasChinese) continue;
            if (rule.RequiredLiteral != null && current.IndexOf(rule.RequiredLiteral, rule.LiteralComparison) < 0)
                continue;

            var m = rule.CompiledRegex.Match(current);
            if (!m.Success) continue;

            StringBuilder? sb = null;
            int lastIndex = 0;

            do
            {
                string origSpan = m.Value;
                if (!origSpan.Contains('\uE000'))
                {
                    string replacement = rule.Replacer(m);

                    if (!string.Equals(origSpan, replacement, StringComparison.Ordinal))
                    {
                        // 保持首字母大写风格（仅针对英文非全大写的句首或专有开头）
                        replacement = PreserveLeadingCase(origSpan, replacement, rule.Category);

                        if (!string.Equals(origSpan, replacement, StringComparison.Ordinal))
                        {
                            issues.Add(new GrammarIssue
                            {
                                Kind = rule.Kind,
                                Category = rule.Category,
                                Original = origSpan,
                                Replacement = replacement,
                                Reason = rule.ReasonBuilder(m),
                                StartIndex = m.Index,
                                Length = m.Length
                            });

                            sb ??= new StringBuilder(current.Length + 32);
                            sb.Append(current, lastIndex, m.Index - lastIndex);
                            sb.Append(replacement);
                            lastIndex = m.Index + m.Length;
                        }
                    }
                }

                m = m.NextMatch();
            }
            while (m.Success);

            if (sb != null)
            {
                sb.Append(current, lastIndex, current.Length - lastIndex);
                current = sb.ToString();
            }
        }

        return current;
    }

    private static string PreserveLeadingCase(string original, string replacement, GrammarIssueCategory category)
    {
        if (category == GrammarIssueCategory.Capitalization) return replacement;
        if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(replacement)) return replacement;

        if (char.IsUpper(original[0]) && char.IsLower(replacement[0]))
        {
            return char.ToUpper(replacement[0]) + replacement[1..];
        }
        return replacement;
    }

    private static string ToGerund(string baseVerb)
    {
        string lower = baseVerb.ToLowerInvariant();
        if (lower.EndsWith("ie", StringComparison.Ordinal) && lower.Length > 2)
            return lower[..^2] + "ying";
        if (lower.EndsWith('e') && !lower.EndsWith("ee", StringComparison.Ordinal) &&
            !lower.EndsWith("be", StringComparison.Ordinal) && !lower.EndsWith("oe", StringComparison.Ordinal) &&
            lower.Length > 2)
            return lower[..^1] + "ing";

        string[] doubleFinal =
        [
            "run", "stop", "sit", "get", "put", "cut", "swim", "plan", "begin", "forget",
            "prefer", "shop", "chat", "drop", "skip", "hit", "let", "set", "win", "dig",
            "jog", "nap", "rob", "rub", "slip", "step", "wrap", "submit", "commit", "admit",
            "permit", "occur", "refer", "travel", "control", "regret", "cancel"
        ];
        if (doubleFinal.Contains(lower))
            return lower + lower[^1] + "ing";

        return lower + "ing";
    }

    private static string ToThirdPersonSingular(string baseVerb)
    {
        string lower = baseVerb.ToLowerInvariant();
        return lower switch
        {
            "have" => "has",
            "do" => "does",
            "go" => "goes",
            "be" => "is",
            _ when lower.EndsWith("ch", StringComparison.Ordinal) ||
                   lower.EndsWith("sh", StringComparison.Ordinal) ||
                   lower.EndsWith("ss", StringComparison.Ordinal) ||
                   lower.EndsWith('x') || lower.EndsWith('z') || lower.EndsWith('o') => lower + "es",
            _ when lower.Length > 1 && lower.EndsWith('y') && !"aeiou".Contains(lower[^2]) => lower[..^1] + "ies",
            _ => lower + "s"
        };
    }

    private static string ObjectToSubjectPronoun(string obj) => obj.ToLowerInvariant() switch
    {
        "me" => "I",
        "you" => "you",
        "him" => "he",
        "her" => "she",
        "us" => "we",
        "them" => "they",
        _ => obj
    };

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        int n = a.Length, m = b.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    /// <summary>
    /// 纯本地语言学差异归因解释器（类似 explainIdiomaticDiffHunk）
    /// 对任意未直接命中规则表的润色差异，按语言学维度动态生成具体原因
    /// </summary>
    public static (GrammarIssueCategory Category, string Label, string AccentHex, string Reason) ExplainIdiomaticDiffHunk(
        string original,
        string revised)
    {
        string orig = (original ?? string.Empty).Trim();
        string rev = (revised ?? string.Empty).Trim();
        string origLower = orig.ToLowerInvariant();
        string revLower = rev.ToLowerInvariant();

        var origWords = origLower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var revWords = revLower.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // 0a. 仅大小写差异
        if (!string.IsNullOrEmpty(orig) && !string.IsNullOrEmpty(rev) &&
            string.Equals(orig, rev, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(orig, rev, StringComparison.Ordinal))
        {
            return (GrammarIssueCategory.Capitalization, "大小写规范", "#6366F1",
                $"调整了大小写格式（{orig} → {rev}），符合句首或专有名词书写规范。");
        }

        // 0b. 仅标点符号差异
        if (IsPunctuationOnly(orig) || IsPunctuationOnly(rev))
        {
            return (GrammarIssueCategory.Punctuation, "标点/空格", "#6366F1",
                string.IsNullOrEmpty(orig)
                    ? $"补充了标点「{rev}」，让句子停顿和层次更清晰。"
                    : string.IsNullOrEmpty(rev)
                        ? $"去除了多余标点「{orig}」，使行文更规范。"
                        : $"调整了标点用法（{orig} → {rev}），使断句和语气更准确。");
        }

        // 0c. 单词形态/拼写/单复数/时态细粒度识别
        if (origWords.Length == 1 && revWords.Length == 1 &&
            origWords[0].All(c => char.IsLetter(c) || c == '\'') &&
            revWords[0].All(c => char.IsLetter(c) || c == '\''))
        {
            string ow = origWords[0];
            string rw = revWords[0];

            // 缩写/撇号修正
            if (ow.Replace("'", "") == rw.Replace("'", ""))
            {
                return (GrammarIssueCategory.Spelling, "拼写纠错", "#E11D48",
                    $"补全或修正了缩略撇号（{orig} → {rev}），确保拼写规范。");
            }

            // 单复数变化
            if (ow + "s" == rw || rw + "s" == ow || ow + "es" == rw || rw + "es" == ow ||
                (ow.EndsWith("y") && ow[..^1] + "ies" == rw) || (rw.EndsWith("y") && rw[..^1] + "ies" == ow))
            {
                return (GrammarIssueCategory.PluralQuantifier, "单复数/一致", "#2563EB",
                    $"调整了名词单复数或动词第三人称单数形式（{orig} → {rev}），确保前后语法一致。");
            }

            // 动词时态或分词变化
            if ((ow.Length >= 3 && rw.Length >= 3 && ow[..3] == rw[..3] &&
                 (rw.EndsWith("ing") || ow.EndsWith("ing") || rw.EndsWith("ed") || ow.EndsWith("ed"))) ||
                (PresentToPastMap.TryGetValue(ow, out var past) && past == rw) ||
                (IrregularPastToBaseMap.TryGetValue(ow, out var baseV) && baseV == rw))
            {
                return (GrammarIssueCategory.Tense, "时态/动词形态", "#D97706",
                    $"调整了动词形态或时态（{orig} → {rev}），使句子时态与语法结构保持一致。");
            }

            // 近距离拼写纠错（编辑距离 1~2 且长度 >= 4）
            if (ow.Length >= 4 && rw.Length >= 4 && LevenshteinDistance(ow, rw) <= 2 &&
                !Prepositions.Contains(ow) && !Prepositions.Contains(rw))
            {
                return (GrammarIssueCategory.Spelling, "拼写/用词修正", "#E11D48",
                    $"修正了疑似拼写或近形词偏差（{orig} → {rev}），使词形准确无误。");
            }
        }

        // 1. 冗余精简
        if (string.IsNullOrEmpty(rev) && !string.IsNullOrEmpty(orig))
        {
            return (GrammarIssueCategory.Conciseness, "冗余精简", "#0D9488",
                $"删除了语义重复或非必要的成分「{orig}」，使句子更加紧凑利落。");
        }
        if (origWords.Length >= revWords.Length + 2 && revWords.Length > 0)
        {
            return (GrammarIssueCategory.Conciseness, "冗余精简", "#0D9488",
                $"将较冗长的「{orig}」精简为「{rev}」，去除冗余表达后核心意思更直接清晰。");
        }

        // 2. 介词搭配
        if ((origWords.Length == 1 && Prepositions.Contains(origWords[0])) ||
            (revWords.Length == 1 && Prepositions.Contains(revWords[0])))
        {
            return (GrammarIssueCategory.Preposition, "介词搭配", "#2563EB",
                $"调整介词搭配（{orig} → {rev}），使动词/形容词与宾语的固定搭配更符合母语习惯。");
        }

        // 3. 冠词限定
        if ((origWords.Length == 1 && Articles.Contains(origWords[0])) ||
            (revWords.Length == 1 && Articles.Contains(revWords[0])))
        {
            return (GrammarIssueCategory.Article, "冠词限定", "#2563EB",
                $"优化冠词限定（{orig} → {rev}），准确区分泛指与特指，让名词短语更自然。");
        }

        // 4. 衔接词与逻辑连词
        if (Connectors.Contains(origLower) || Connectors.Contains(revLower))
        {
            return (GrammarIssueCategory.Connector, "衔接词优化", "#7C3AED",
                $"调整衔接表达（{orig} → {rev}），强化上下文之间的逻辑过渡与自然度。");
        }

        // 5. 情态与语气
        if (origWords.Any(w => Modals.Contains(w)) || revWords.Any(w => Modals.Contains(w)))
        {
            return (GrammarIssueCategory.ToneModal, "情态语气", "#7C3AED",
                $"调整情态动词或委婉表达（{orig} → {rev}），使语气更贴合目标语境与礼貌程度。");
        }

        // 6. 轻动词搭配
        if (origWords.Length >= 2 && LightVerbs.Contains(origWords[0]) && revWords.Length == 1)
        {
            return (GrammarIssueCategory.LightVerb, "轻动词搭配", "#0D9488",
                $"将「{orig}」这一轻动词短语替换为实义动词「{rev}」，表达更有力、更地道。");
        }

        // 7. 语态转换
        if ((origWords.Any(w => PassiveAux.Contains(w)) && !revWords.Any(w => PassiveAux.Contains(w))) ||
            (!origWords.Any(w => PassiveAux.Contains(w)) && revWords.Any(w => PassiveAux.Contains(w))))
        {
            return (GrammarIssueCategory.Voice, "语态/句式", "#D97706",
                $"调整了语态或谓语结构（{orig} → {rev}），让句式更清晰自然。");
        }

        // 8. 词序调整（词集合相同但顺序不同）
        if (origWords.Length > 1 && origWords.Length == revWords.Length &&
            origWords.OrderBy(w => w).SequenceEqual(revWords.OrderBy(w => w)))
        {
            return (GrammarIssueCategory.WordOrder, "词序调整", "#7C3AED",
                $"调整了语序（{orig} → {rev}），使修饰关系与信息重心更符合地道阅读节奏。");
        }

        // 9. 中文表达检查
        if (LanguageDetector.DetectScript(orig + rev) == "zh")
        {
            return (GrammarIssueCategory.ChineseUsage, "中文语病/用词", "#059669",
                $"将「{orig}」调整为「{rev}」，使中文表述更自然流畅、简洁得体。");
        }

        // 10. 默认地道表达升级
        return (GrammarIssueCategory.Idiomatic, "地道表达", "#059669",
            $"将「{orig}」替换为「{rev}」，用词更地道自然，贴近母语者常见表达。");
    }

    private static bool IsPunctuationOnly(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
        {
            if (!char.IsPunctuation(c) && !char.IsWhiteSpace(c)) return false;
        }
        return true;
    }

    private static (Dictionary<string, WordRule> Rules, int MinLength, int MaxLength) BuildSingleWordRules()
    {
        var dict = new Dictionary<string, WordRule>(430, StringComparer.OrdinalIgnoreCase);
        int minLength = int.MaxValue;
        int maxLength = 0;

        // ── 1. 高频拼写纠错（220+ 高置信度常见英文拼写错误 + 缩略撇号还原）──
        var typos = new (string Wrong, string Right)[]
        {
            ("teh", "the"), ("adn", "and"), ("taht", "that"), ("wiht", "with"), ("waht", "what"),
            ("thsi", "this"), ("tihs", "this"), ("fo", "of"), ("ot", "to"), ("hte", "the"),
            ("recieve", "receive"), ("recieved", "received"), ("recieving", "receiving"),
            ("beleive", "believe"), ("beleived", "believed"), ("achive", "achieve"), ("acheive", "achieve"),
            ("definately", "definitely"), ("definatly", "definitely"), ("definitly", "definitely"),
            ("seperate", "separate"), ("seperated", "separated"), ("seperation", "separation"),
            ("occured", "occurred"), ("occuring", "occurring"), ("occurence", "occurrence"), ("occurrance", "occurrence"),
            ("untill", "until"), ("accomodate", "accommodate"), ("acommodate", "accommodate"),
            ("enviroment", "environment"), ("enviornment", "environment"), ("goverment", "government"), ("governement", "government"),
            ("bussiness", "business"), ("buisness", "business"), ("begining", "beginning"), ("calender", "calendar"),
            ("collegue", "colleague"), ("colleage", "colleague"), ("commitee", "committee"), ("comittee", "committee"),
            ("embarass", "embarrass"), ("embarassing", "embarrassing"), ("existance", "existence"), ("existant", "existent"),
            ("foriegn", "foreign"), ("grammer", "grammar"), ("happend", "happened"), ("hapened", "happened"),
            ("immediatly", "immediately"), ("imediately", "immediately"), ("independant", "independent"), ("independance", "independence"),
            ("knowlege", "knowledge"), ("knowladge", "knowledge"), ("liason", "liaison"), ("maintainance", "maintenance"),
            ("maintenence", "maintenance"), ("neccessary", "necessary"), ("necesary", "necessary"), ("unneccessary", "unnecessary"),
            ("occassion", "occasion"), ("ocassion", "occasion"), ("persistant", "persistent"), ("priviledge", "privilege"),
            ("recomend", "recommend"), ("reccomend", "recommend"), ("recommand", "recommend"), ("refered", "referred"),
            ("relevent", "relevant"), ("irrelevent", "irrelevant"), ("succesful", "successful"), ("successfull", "successful"),
            ("sucess", "success"), ("sucessful", "successful"), ("tommorow", "tomorrow"), ("tomorow", "tomorrow"),
            ("truely", "truly"), ("wierd", "weird"), ("wich", "which"), ("whcih", "which"),
            ("becuase", "because"), ("beacuse", "because"), ("becasue", "because"), ("bcause", "because"),
            ("alot", "a lot"), ("thier", "their"), ("freind", "friend"), ("freinds", "friends"),
            ("langauge", "language"), ("languge", "language"), ("importnat", "important"), ("improtant", "important"),
            ("diffrent", "different"), ("diferent", "different"), ("diffrence", "difference"),
            ("experiance", "experience"), ("exprience", "experience"), ("adress", "address"), ("addres", "address"),
            ("arguement", "argument"), ("concious", "conscious"), ("subconcious", "subconscious"),
            ("decison", "decision"), ("desicion", "decision"), ("developement", "development"), ("devlopment", "development"),
            ("explaination", "explanation"), ("familar", "familiar"), ("garentee", "guarantee"), ("garantee", "guarantee"),
            ("guidence", "guidance"), ("intelligance", "intelligence"), ("inteligence", "intelligence"),
            ("messge", "message"), ("mesage", "message"), ("noticable", "noticeable"), ("oppurtunity", "opportunity"),
            ("oppertunity", "opportunity"), ("parrallel", "parallel"), ("paralel", "parallel"), ("peice", "piece"),
            ("possibe", "possible"), ("posible", "possible"), ("publically", "publicly"), ("quater", "quarter"),
            ("rediculous", "ridiculous"), ("rember", "remember"), ("remeber", "remember"),
            ("responsability", "responsibility"), ("reponsibility", "responsibility"), ("scedule", "schedule"), ("shedule", "schedule"),
            ("similiar", "similar"), ("simlar", "similar"), ("speach", "speech"), ("strenght", "strength"),
            ("studing", "studying"), ("surprize", "surprise"), ("suprise", "surprise"), ("temperture", "temperature"),
            ("temprature", "temperature"), ("throught", "through"), ("togehter", "together"), ("togather", "together"),
            ("writting", "writing"), ("writen", "written"), ("writted", "written"),
            // 新增 100+ 高频学术/办公/日常拼写错误
            ("absense", "absence"), ("acceptible", "acceptable"), ("accidently", "accidentally"), ("accomlish", "accomplish"),
            ("acknowlege", "acknowledge"), ("actualy", "actually"), ("aditional", "additional"), ("agressive", "aggressive"),
            ("amature", "amateur"), ("anniversery", "anniversary"), ("aparent", "apparent"), ("apparantly", "apparently"),
            ("apreciate", "appreciate"), ("aproximate", "approximate"), ("artical", "article"), ("assistence", "assistance"),
            ("attendence", "attendance"), ("availabe", "available"), ("availible", "available"), ("basicly", "basically"),
            ("beautifull", "beautiful"), ("benifit", "benefit"), ("benificial", "beneficial"), ("bizzare", "bizarre"),
            ("boundry", "boundary"), ("brillant", "brilliant"), ("catagory", "category"), ("cemetery", "cemetery"),
            ("certian", "certain"), ("changable", "changeable"), ("charactor", "character"), ("cheif", "chief"),
            ("colaborate", "collaborate"), ("comercial", "commercial"), ("commited", "committed"), ("commiting", "committing"),
            ("comparsion", "comparison"), ("competetive", "competitive"), ("completly", "completely"), ("concentrat", "concentrate"),
            ("concensus", "consensus"), ("consistant", "consistent"), ("continous", "continuous"), ("convienent", "convenient"),
            ("conveniant", "convenient"), ("correspondance", "correspondence"), ("critisize", "criticize"), ("curiousity", "curiosity"),
            ("deffinite", "definite"), ("dependant", "dependent"), ("desparate", "desperate"), ("disapoint", "disappoint"),
            ("disapointed", "disappointed"), ("dissapear", "disappear"), ("disapear", "disappear"), ("disipline", "discipline"),
            ("documnet", "document"), ("efficent", "efficient"), ("effecient", "efficient"), ("eligable", "eligible"),
            ("encouragment", "encouragement"), ("entrepeneur", "entrepreneur"), ("equiptment", "equipment"), ("especialy", "especially"),
            ("essencial", "essential"), ("exagerate", "exaggerate"), ("excellant", "excellent"), ("excercise", "exercise"),
            ("exibition", "exhibition"), ("expresion", "expression"), ("facinate", "fascinate"), ("Febuary", "February"),
            ("finaly", "finally"), ("fianlly", "finally"), ("flourescent", "fluorescent"), ("forcast", "forecast"),
            ("forsee", "foresee"), ("fourty", "forty"), ("foward", "forward"), ("frenquency", "frequency"),
            ("fullfill", "fulfill"), ("futher", "further"), ("generaly", "generally"), ("gratefull", "grateful"),
            ("greatful", "grateful"), ("harass", "harass"), ("harrass", "harass"), ("hieght", "height"),
            ("heirarchy", "hierarchy"), ("humourous", "humorous"), ("hygene", "hygiene"), ("ignorance", "ignorance"),
            ("ilumination", "illumination"), ("imaginery", "imaginary"), ("imitate", "imitate"), ("incidently", "incidentally"),
            ("incredible", "incredible"), ("incredable", "incredible"), ("indispensible", "indispensable"), ("influencial", "influential"),
            ("infomation", "information"), ("inital", "initial"), ("intresting", "interesting"), ("interupt", "interrupt"),
            ("irresistable", "irresistible"), ("jealousy", "jealousy"), ("judgement", "judgment"), ("knowledgable", "knowledgeable"),
            ("labratory", "laboratory"), ("leasure", "leisure"), ("lenght", "length"), ("libary", "library"),
            ("lisence", "license"), ("lightening", "lightning"), ("lonelyness", "loneliness"), ("managment", "management"),
            ("manuever", "maneuver"), ("marshmellow", "marshmallow"), ("mathemetics", "mathematics"), ("medecine", "medicine"),
            ("millenium", "millennium"), ("minature", "miniature"), ("mispell", "misspell"), ("momento", "memento"),
            ("morgage", "mortgage"), ("mysterous", "mysterious"), ("naturaly", "naturally"), ("neigbor", "neighbor"),
            ("nieghbor", "neighbor"), ("neice", "niece"), ("nineth", "ninth"), ("normaly", "normally"),
            ("objecitve", "objective"), ("obsolute", "obsolete"), ("officialy", "officially"), ("omision", "omission"),
            ("optomistic", "optimistic"), ("orignal", "original"), ("outstandng", "outstanding"), ("overwhelmed", "overwhelmed"),
            ("overwheming", "overwhelming"), ("parliment", "parliament"), ("particualr", "particular"), ("passtime", "pastime"),
            ("paticular", "particular"), ("percieve", "perceive"), ("performace", "performance"), ("permanant", "permanent"),
            ("perseverence", "perseverance"), ("personel", "personnel"), ("pharoah", "pharaoh"), ("phenominon", "phenomenon"),
            ("physicial", "physical"), ("playwrite", "playwright"), ("plesant", "pleasant"), ("politicain", "politician"),
            ("posession", "possession"), ("potatos", "potatoes"), ("practicle", "practical"), ("preceed", "precede"),
            ("prefered", "preferred"), ("prejudice", "prejudice"), ("presense", "presence"), ("prevelant", "prevalent"),
            ("probaly", "probably"), ("probbly", "probably"), ("procede", "proceed"), ("proffesional", "professional"),
            ("profesional", "professional"), ("programing", "programming"), ("prominent", "prominent"), ("pronounciation", "pronunciation"),
            ("propoganda", "propaganda"), ("psycology", "psychology"), ("questionaire", "questionnaire"), ("realy", "really"),
            ("reciept", "receipt"), ("recognise", "recognize"), ("refference", "reference"), ("refrence", "reference"),
            ("reguar", "regular"), ("rehersal", "rehearsal"), ("religous", "religious"), ("repetion", "repetition"),
            ("requirment", "requirement"), ("resistence", "resistance"), ("restaraunt", "restaurant"), ("resturant", "restaurant"),
            ("rhythem", "rhythm"), ("rythm", "rhythm"), ("sacrafice", "sacrifice"), ("saftey", "safety"),
            ("scissers", "scissors"), ("secratary", "secretary"), ("seige", "siege"), ("sence", "sense"),
            ("sentance", "sentence"), ("sergeant", "sergeant"), ("sergent", "sergeant"), ("severly", "severely"),
            ("signficant", "significant"), ("signifcant", "significant"), ("sincerly", "sincerely"), ("skilful", "skillful"),
            ("soverign", "sovereign"), ("specifc", "specific"), ("spontanous", "spontaneous"), ("statment", "statement"),
            ("stragety", "strategy"), ("stratagy", "strategy"), ("strugle", "struggle"), ("stuborn", "stubborn"),
            ("substanial", "substantial"), ("sufficent", "sufficient"), ("sumary", "summary"), ("supercede", "supersede"),
            ("suposed", "supposed"), ("surpress", "suppress"), ("sustainble", "sustainable"), ("symetry", "symmetry"),
            ("technolgy", "technology"), ("tecnology", "technology"), ("tendancy", "tendency"), ("therefor", "therefore"),
            ("threshhold", "threshold"), ("thru", "through"), ("tounge", "tongue"), ("traditonal", "traditional"),
            ("transfered", "transferred"), ("transperent", "transparent"), ("tremenduous", "tremendous"), ("twelth", "twelfth"),
            ("tyrany", "tyranny"), ("understnd", "understand"), ("unfortunatly", "unfortunately"), ("univeristy", "university"),
            ("usualy", "usually"), ("vacume", "vacuum"), ("valuble", "valuable"), ("varity", "variety"),
            ("vegtable", "vegetable"), ("vehical", "vehicle"), ("vengence", "vengeance"), ("visable", "visible"),
            ("volunter", "volunteer"), ("weild", "wield"), ("wellcome", "welcome"), ("Wensday", "Wednesday"),
            ("whereever", "wherever"), ("wether", "whether"), ("withold", "withhold"), ("wonderfull", "wonderful"),
            ("worldwide", "worldwide"), ("yeild", "yield")
        };

        foreach (var (wrong, right) in typos)
        {
            if (string.Equals(wrong, right, StringComparison.OrdinalIgnoreCase)) continue;
            dict[wrong] = new WordRule(right, $"常见拼写错误：应拼写为「{right}」。");
            if (wrong.Length < minLength) minLength = wrong.Length;
            if (wrong.Length > maxLength) maxLength = wrong.Length;
        }

        // 常见遗漏撇号的英文缩略形式
        var contractions = new (string Wrong, string Right)[]
        {
            ("dont", "don't"), ("doesnt", "doesn't"), ("didnt", "didn't"),
            ("cant", "can't"), ("wont", "won't"), ("isnt", "isn't"),
            ("arent", "aren't"), ("wasnt", "wasn't"), ("werent", "weren't"),
            ("havent", "haven't"), ("hasnt", "hasn't"), ("hadnt", "hadn't"),
            ("wouldnt", "wouldn't"), ("couldnt", "couldn't"), ("shouldnt", "shouldn't"),
            ("mustnt", "mustn't"), ("youre", "you're"), ("theyre", "they're"),
            ("weve", "we've"), ("thats", "that's"), ("whats", "what's"),
            ("heres", "here's"), ("theres", "there's"), ("im", "I'm"), ("ive", "I've")
        };

        foreach (var (wrong, right) in contractions)
        {
            dict[wrong] = new WordRule(right, $"缩略形式规范：应添加撇号写作「{right}」。");
            if (wrong.Length < minLength) minLength = wrong.Length;
            if (wrong.Length > maxLength) maxLength = wrong.Length;
        }

        return (dict, minLength, maxLength);
    }

    private static List<RuleDef> BuildGrammarRules()
    {
        var rules = new List<RuleDef>();

        // ── 2. 易混词辨析 (your/you're, loose/lose, then/than, its/it's, to/too, affect/effect 等) ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\byour\s+(welcome|right|wrong|going|not|doing|ready|late|early|very|so|a\s+great|the\s+best|always|never|sure|amazing|awesome|correct|mistaken|busy|free|tired|happy|sad|angry|here|there)\b",
            m => $"you're {m.Groups[1].Value}",
            _ => "易混词：这里需要主谓缩写「you're」（you are），而不是形容词性物主代词「your」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\byou're\s+(book|name|email|phone|password|account|home|house|car|job|work|time|money|turn|fault|choice|idea|life|friend|family|team|question|answer|help|support|advice|opinion|plan|project|report|file|code)\b",
            m => $"your {m.Groups[1].Value}",
            _ => "易混词：名词前应使用物主代词「your」，而不是「you're」（you are）。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(don't|do\s+not|didn't|did\s+not|will|would|could|might|can't|cannot|may|should|to)\s+loose\b",
            m => $"{m.Groups[1].Value} lose",
            _ => "易混词：「lose」表示“丢失/输掉”（动词）；「loose」表示“宽松的”（形容词）。",
            requiredLiteral: "loose"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(better|worse|more|less|fewer|bigger|smaller|faster|slower|higher|lower|older|younger|longer|shorter|easier|harder|cheaper|stronger|weaker|smarter|larger|greater|rather|other|earlier|later|closer|further|farther)\s+then\b",
            m => $"{m.Groups[1].Value} than",
            _ => "易混词：比较级后引出比较对象应使用「than」，而不是表示时间的「then」。",
            requiredLiteral: "then"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(their|there)\s+(going|coming|doing|not|very|so|always|never|trying|working|getting|making|having|being|looking|waiting|planning|hoping|ready|here|sure|wrong|right)\b",
            m => $"they're {m.Groups[2].Value}",
            m => $"易混词：此处表示“他们正在/是”，应使用「they're」（they are），而不是「{m.Groups[1].Value}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(their|they're)\s+(is|are|was|were|has\s+been|have\s+been|will\s+be)\b",
            m => $"there {m.Groups[2].Value}",
            m => $"易混词：表示“存在/有”（There be 句型）应使用「there」，而不是「{m.Groups[1].Value}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\bits\s+(a\s+good|a\s+great|a\s+big|an\s+important|important|necessary|possible|impossible|hard|easy|difficult|clear|obvious|not|very|too|always|never|been|going|time\s+to|worth|okay|ok|fine|better|best|true|false)\b",
            m => $"it's {m.Groups[1].Value}",
            _ => "易混词：此处为「it is / it has」的缩写，应加撇号写作「it's」；「its」表示“它的”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(should|could|would|must|might|may)\s+of\b",
            m => $"{m.Groups[1].Value} have",
            _ => "易混表达：情态动词后应接「have」，不能把缩略音 /əv/ 误写为「of」。",
            requiredLiteral: "of"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(way|far|much|all|and|or|but|so|still|not|already|always|never|often|really|just|quite|slightly|almost|nearly|a\s+bit|a\s+little|is|are|was|were|be|been|being|feel|feels|felt|look|looks|looked|seem|seems|seemed|get|gets|got|become|became|speak|speaks|spoke|walk|walks|walked|run|runs|ran|drive|drives|drove|eat|ate|spend|spent|cost|costs)\s+to\s+(much|many|late|early|big|small|hard|fast|slow|far|tired|busy|expensive|difficult|easy|hot|cold|long|short|old|young|high|low|loud|quiet|heavy|light|bad|good|dark|bright|close|soon|often|little|few)\b",
            m => $"{m.Groups[1].Value} too {m.Groups[2].Value}",
            m => $"易混词：表示程度“太/过于……”修饰形容词或副词「{m.Groups[2].Value}」时应使用「too」，而不是介词「to」。",
            requiredLiteral: "to"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(will|would|can|could|may|might|must|should|does|doesn't|did|didn't|don't|to|directly|strongly|greatly|negatively|positively|adversely|significantly)\s+effect\s+(the|this|that|these|those|our|your|my|their|his|her|its|people|users|performance|results|quality|health|life|work|business|market|price|prices|outcome|outcomes)\b",
            m => $"{m.Groups[1].Value} affect {m.Groups[2].Value}",
            _ => "易混词：表示“影响”（动词）通常使用「affect」；「effect」多作名词表示“效果/影响”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(a|an|the|no|any|great|big|major|huge|significant|positive|negative|side|adverse|direct|long-term|short-term)\s+affect\b",
            m => $"{m.Groups[1].Value} effect",
            _ => "易混词：此处作名词表示“效果/影响”，应使用「effect」，而不是动词「affect」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(will|would|can|could|cannot|can't|please|to|gladly|happily|refuse\s+to|agree\s+to)\s+except\s+(the|this|that|my|your|our|their|his|her|it|an?|any)\b",
            m => $"{m.Groups[1].Value} accept {m.Groups[2].Value}",
            _ => "易混词：表示“接受”应使用动词「accept」；「except」表示“除了……之外”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(give|gave|need|needs|needed|good|bad|some|helpful|useful|valuable|great|my|your|his|her|their|our)\s+advise\b",
            m => $"{m.Groups[1].Value} advice",
            _ => "易混词：「advice」是名词（建议，不可数）；「advise」是动词（建议）。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(I|we|they|he|she|strongly|would|will|can)\s+advice\s+(you|him|her|them|us|that|against)\b",
            m => $"{m.Groups[1].Value} advise {m.Groups[2].Value}",
            _ => "易混词：此处作谓语动词“建议/劝告”，应使用「advise」，而不是名词「advice」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(take\s+a|deep|out\s+of|hold\s+(?:my|your|his|her|their|our))\s+breathe\b",
            m => $"{m.Groups[1].Value} breath",
            _ => "易混词：名词“呼吸/一口气”应拼写为「breath」；「breathe」是动词。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(can't|cannot|hard\s+to|difficult\s+to|unable\s+to|to)\s+breath\b",
            m => $"{m.Groups[1].Value} breathe",
            _ => "易混词：动词“呼吸”应拼写为「breathe」；「breath」是名词。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(happen|happens|happened|go|goes|went|work|works|worked|study|studies|studied|practice|practices|exercise|exercises|learn|learns|run|runs|read|reads|write|writes|use|uses|happen|check|checks|walk|walks)\s+everyday\b",
            m => $"{m.Groups[1].Value} every day",
            _ => "易混词：作时间状语表示“每天”时应分开写作「every day」；合写的「everyday」是形容词（日常的）。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(know|knows|knew|wonder|wonders|wondered|ask|asked|check|checked|decide|decided|see|determine|unsure|not\s+sure|depends\s+on)\s+weather\b",
            m => $"{m.Groups[1].Value} whether",
            _ => "易混词：引导“是否”从句应使用「whether」；「weather」表示“天气”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\bweather\s+or\s+not\b",
            _ => "whether or not",
            _ => "易混词：固定搭配“无论是否”应写作「whether or not」，而非「weather」（天气）。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\bwhose\s+(going|coming|doing|there|here|ready|responsible|in\s+charge|the\s+best)\b",
            m => $"who's {m.Groups[1].Value}",
            _ => "易混词：此处为「who is / who has」的缩写，应写作「who's」；「whose」表示“谁的”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\bwho's\s+(book|name|car|phone|idea|turn|fault|house|bag|dog|cat|job|project|responsibility)\b",
            m => $"whose {m.Groups[1].Value}",
            _ => "易混词：表示所属关系“谁的……”应使用「whose」，而不是「who's」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(is|are|was|were|not|be|been)\s+aloud\s+to\b",
            m => $"{m.Groups[1].Value} allowed to",
            _ => "易混词：“被允许做某事”应写作「allowed to」；「aloud」表示“出声地”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\bquiet\s+(good|well|sure|clear|easy|hard|difficult|different|interesting|important|simple|fast|slow|nice|happy|right|wrong|a\s+few|a\s+lot)\b",
            m => $"quite {m.Groups[1].Value}",
            _ => "易混词：表示程度“相当/很”的副词是「quite」；「quiet」是形容词“安静的”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(a|the|very|so|stay|keep|be)\s+quite\s+(place|room|library|street|night|evening|moment|area|person|voice)\b",
            m => $"{m.Groups[1].Value} quiet {m.Groups[2].Value}",
            _ => "易混词：修饰名词表示“安静的”应使用形容词「quiet」，而不是副词「quite」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(basic|core|key|main|fundamental|moral|guiding|first|in)\s+principal\b",
            m => $"{m.Groups[1].Value} principle",
            _ => "易混词：表示“原则/原理”应写作「principle」；「principal」表示“校长/主要的/本金”。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Confusable,
            @"\b(they|we|you|there)\s+where\b",
            m => $"{m.Groups[1].Value} were",
            _ => "易混词：be 动词过去式复数应写作「were」；「where」表示地点“在哪里”。"));

        // ── 3. 主谓一致（代词、第三人称单数、名词短语、There be、集合/限定词）──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\bI\s+(is|are)\b",
            _ => "I am",
            m => $"主谓一致：第一人称单数「I」现在时应搭配「am」，而不是「{m.Groups[1].Value}」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\bI\s+has\b",
            _ => "I have",
            _ => "主谓一致：第一人称「I」应搭配「have」，而非第三人称单数「has」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\bI\s+does\b",
            _ => "I do",
            _ => "主谓一致：第一人称「I」应搭配「do」，而非「does」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(the\s+(?:most\s+|least\s+)?(?:\w+\s+){0,3}(?:thing|reason|point|problem|issue|fact|idea|question|goal|way|part|key|step|result|answer|difference|advantage|disadvantage|challenge|benefit|purpose|truth|lesson|tip|rule|option|choice|solution|method|approach|factor|feature|detail|aspect|effect|impact|cause))\s+are\b",
            m => $"{m.Groups[1].Value} is",
            m => $"主谓一致：中心名词「{m.Groups[1].Value}」为单数名词短语，系动词应使用「is」而不是「are」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(the\s+(?:most\s+|least\s+)?(?:\w+\s+){0,3}(?:thing|reason|point|problem|issue|fact|idea|question|goal|way|part|key|step|result|answer|difference|solution))\s+were\b",
            m => $"{m.Groups[1].Value} was",
            m => $"主谓一致：单数名词短语「{m.Groups[1].Value}」作主语，过去式系动词应使用「was」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(one\s+of\s+(?:the\s+|my\s+|our\s+|your\s+|their\s+|these\s+|those\s+)?\w+(?:\s+\w+){0,3})\s+are\b",
            m => $"{m.Groups[1].Value} is",
            _ => "主谓一致：「one of + 复数名词」作主语时中心词是单数「one」，谓语动词用「is」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(one\s+of\s+(?:the\s+|my\s+|our\s+|your\s+|their\s+|these\s+|those\s+)?\w+(?:\s+\w+){0,3})\s+were\b",
            m => $"{m.Groups[1].Value} was",
            _ => "主谓一致：「one of + 复数名词」作主语时中心词是单数「one」，过去式用「was」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(the\s+number\s+of\s+\w+(?:\s+\w+){0,2})\s+are\b",
            m => $"{m.Groups[1].Value} is",
            _ => "主谓一致：「the number of ...」强调“……的数量”（单数），谓语动词用「is」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(a\s+number\s+of\s+\w+(?:\s+\w+){0,2})\s+is\b",
            m => $"{m.Groups[1].Value} are",
            _ => "主谓一致：「a number of ...」意为“许多……”（复数），谓语动词用「are」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(everyone|everybody|someone|somebody|anyone|anybody|no\s+one|nobody|everything|something|anything|nothing|each\s+[a-z]+|neither\s+of\s+(?:us|them|you|the\s+\w+)|either\s+of\s+(?:us|them|you|the\s+\w+))\s+are\b",
            m => $"{m.Groups[1].Value} is",
            m => $"主谓一致：不定代词/限定词「{m.Groups[1].Value}」语法上为单数，应搭配「is」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(everyone|everybody|someone|somebody|anyone|anybody|no\s+one|nobody|everything|something|anything|nothing|each\s+[a-z]+)\s+have\b",
            m => $"{m.Groups[1].Value} has",
            m => $"主谓一致：「{m.Groups[1].Value}」作主语时为单数概念，助动词/实义动词用「has」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(everyone|everybody|someone|somebody|anyone|anybody|nobody)\s+don't\b",
            m => $"{m.Groups[1].Value} doesn't",
            m => $"主谓一致：「{m.Groups[1].Value}」作主语时为单数，否定助动词应用「doesn't」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(he|she|it)\s+don't\b",
            m => $"{m.Groups[1].Value} doesn't",
            m => $"主谓一致：第三人称单数「{m.Groups[1].Value}」的否定助动词应为「doesn't」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(he|she|it)\s+do\s+not\b",
            m => $"{m.Groups[1].Value} does not",
            m => $"主谓一致：第三人称单数「{m.Groups[1].Value}」的否定形式应为「does not」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(they|we|you|I)\s+doesn't\b",
            m => $"{m.Groups[1].Value} don't",
            m => $"主谓一致：主语「{m.Groups[1].Value}」应搭配「don't」，而非第三人称单数「doesn't」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(they|we|you|I)\s+does\s+not\b",
            m => $"{m.Groups[1].Value} do not",
            m => $"主谓一致：主语「{m.Groups[1].Value}」应搭配「do not」，而非「does not」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(he|she|it)\s+are\b",
            m => $"{m.Groups[1].Value} is",
            m => $"主谓一致：第三人称单数主语「{m.Groups[1].Value}」应搭配「is」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"(?<!\b(?:if|wish|wishes|wished|as\s+if|as\s+though|suppose|imagine)\s+)\b(he|she|it)\s+were\b",
            m => $"{m.Groups[1].Value} was",
            m => $"主谓一致：非虚拟语气中，第三人称单数「{m.Groups[1].Value}」的过去式 be 动词应为「was」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"(?<!\b(?:do|does|did|can|could|will|would|shall|should|may|might|must|don't|doesn't|didn't|won't|wouldn't|can't|couldn't|shouldn't|make|makes|made|let|lets|help|helps|helped|watch|watched|see|saw|hear|heard|that|if|lest)\s+)\b(he|she|it)\s+have\b",
            m => $"{m.Groups[1].Value} has",
            m => $"主谓一致：第三人称单数主语「{m.Groups[1].Value}」在一般现在时应使用「has」。"));

        // 第三人称单数漏加 -s / -es（严格排除助动词/情态动词/使役动词/虚拟从句等上下文，避免误伤）
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"(?<!\b(?:do|does|did|can|could|will|would|shall|should|may|might|must|don't|doesn't|didn't|won't|wouldn't|can't|couldn't|shouldn't|make|makes|made|let|lets|help|helps|helped|watch|watched|see|saw|hear|heard|feel|felt|have|had|that|if|lest)\s+)\b(he|she|it)\s+(go|want|need|like|love|hate|know|think|work|live|play|study|try|make|take|give|get|come|see|say|tell|feel|seem|look|keep|use|find|become|mean|believe|hope|plan|start|stop|run|walk|talk|speak|write|eat|drink|sleep|help|ask|show|bring|leave|move|stay|pay|enjoy|prefer|remember|forget|understand|agree|depend|belong|exist|happen|appear|remain|contain|include|require|involve|allow|cause|create|provide|support|offer|follow|lead|change|grow|turn|open|close|hold|stand|sit|fall|rise|win|lose|send|spend|build|buy|sell|teach|learn)\b",
            m => $"{m.Groups[1].Value} {ToThirdPersonSingular(m.Groups[2].Value)}",
            m => $"主谓一致：一般现在时第三人称单数主语「{m.Groups[1].Value}」后的动词需加单三词尾，应写作「{ToThirdPersonSingular(m.Groups[2].Value)}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(they|we|you)\s+is\b",
            m => $"{m.Groups[1].Value} are",
            m => $"主谓一致：主语「{m.Groups[1].Value}」应搭配「are」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(they|we|you)\s+was\b",
            m => $"{m.Groups[1].Value} were",
            m => $"主谓一致：主语「{m.Groups[1].Value}」在过去时应搭配「were」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(they|we|you)\s+has\b",
            m => $"{m.Groups[1].Value} have",
            m => $"主谓一致：主语「{m.Groups[1].Value}」应搭配「have」，而非「has」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\b(these|those|many|several|both|few)\s+([a-z]+s)\s+(is|was|has)\b",
            m =>
            {
                string verb = m.Groups[3].Value.ToLowerInvariant() switch
                {
                    "is" => "are",
                    "was" => "were",
                    "has" => "have",
                    _ => m.Groups[3].Value
                };
                return $"{m.Groups[1].Value} {m.Groups[2].Value} {verb}";
            },
            m => $"主谓一致：复数名词短语「{m.Groups[1].Value} {m.Groups[2].Value}」作主语时应搭配复数谓语动词。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\bthere\s+is\s+(many|several|multiple|two|three|four|five|six|seven|eight|nine|ten|few|a\s+few|lots\s+of|plenty\s+of\s+\w+s|a\s+lot\s+of\s+\w+s)\b",
            m => $"there are {m.Groups[1].Value}",
            _ => "主谓一致：There be 句型中后面接复数名词/量词时，be 动词应用「are」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Agreement,
            @"\bthere\s+are\s+(a|an)\s+([a-z]+)\b",
            m =>
            {
                string next = m.Groups[2].Value.ToLowerInvariant();
                if (next is "few" or "lot" or "number" or "couple" or "dozen" or "bunch" or "variety" or "group" or "handful")
                    return m.Value; // there are a few / a lot of / a number of
                return $"there is {m.Groups[1].Value} {m.Groups[2].Value}";
            },
            _ => "主谓一致：There be 句型后面接单数可数名词（a/an ...）时，be 动词应用「is」。"));

        // ── 4. 动名词 / 不定式 / 情态动词 / 助动词 ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(keep|keeps|kept|avoid|avoids|avoided|enjoy|enjoys|enjoyed|finish|finishes|finished|mind|minds|suggest|suggests|suggested|recommend|recommends|recommended|consider|considers|considered|practice|practices|practiced|quit|admit|admits|admitted|delay|delays|delayed|deny|denies|denied|postpone|postpones|risk|risks|imagine|imagines|miss|misses|appreciate|appreciates|worth|busy|can't\s+help|cannot\s+help|can't\s+stand)\s+(learn|work|study|read|write|speak|talk|listen|play|run|walk|watch|eat|drink|try|use|make|do|go|come|build|grow|improve|move|live|think|help|ask|buy|sell|cook|drive|sleep|wait|stay|check|test|stop|plan|begin|forget|send|take|give|tell|meet|visit|travel|clean|fix|open|close|share|create|develop|design|solve|spend|save|pay|leave|arrive|sing|dance|swim|draw|paint)\b",
            m => $"{m.Groups[1].Value} {ToGerund(m.Groups[2].Value)}",
            m => $"动名词用法：「{m.Groups[1].Value}」后需接动名词 (V-ing)，因此「{m.Groups[2].Value}」应改为「{ToGerund(m.Groups[2].Value)}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(look\s+forward\s+to|looks\s+forward\s+to|looking\s+forward\s+to|(?:am|is|are|was|were|get|gets|got|getting)\s+used\s+to|(?:am|is|are|was|were)\s+accustomed\s+to|object\s+to|contribute\s+to|in\s+addition\s+to|good\s+at|bad\s+at|interested\s+in|tired\s+of|afraid\s+of|capable\s+of|thank\s+you\s+for|thanks\s+for|apologize\s+for|sorry\s+for|instead\s+of|without|have\s+trouble|have\s+difficulty)\s+(hear|meet|see|work|talk|speak|visit|receive|learn|read|write|join|start|get|go|do|make|use|try|run|walk|play|eat|drink|sleep|wait|stay|live|study|check|fix|solve|build|share|help|buy|sell|travel|drive|cook|swim|sing|dance|attend|participate|communicate|understand|explain|decide|think|find|keep)\b",
            m => $"{m.Groups[1].Value} {ToGerund(m.Groups[2].Value)}",
            m => $"动名词用法：「{m.Groups[1].Value}」中后接动词时必须使用动名词形式「{ToGerund(m.Groups[2].Value)}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(want|wants|wanted|decide|decides|decided|hope|hopes|hoped|plan|plans|planned|agree|agrees|agreed|refuse|refuses|refused|promise|promises|promised|offer|offers|offered|choose|chooses|chose|expect|expects|expected|learn|learns|learned|manage|manages|managed|fail|fails|failed|afford|pretend|tend|tends|seem|seems|appear|appears|would\s+like)\s+(going|doing|making|learning|working|studying|buying|selling|coming|leaving|starting|building|trying|using|visiting|meeting|reading|writing|eating|drinking|sleeping|running|walking|speaking|talking|listening|watching|helping|living|moving|staying|travelling|traveling|improving|joining|finding|getting|taking|giving|seeing)\b",
            m => $"{m.Groups[1].Value} to {InfinitiveFromGerund(m.Groups[2].Value)}",
            m => $"不定式用法：动词「{m.Groups[1].Value}」后通常接不定式 (to + 动词原形)，而不是动名词。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(can|could|will|would|shall|should|may|might|must)\s+to\s+([a-z]+)\b",
            m => $"{m.Groups[1].Value} {m.Groups[2].Value}",
            m => $"情态动词用法：情态动词「{m.Groups[1].Value}」后直接接动词原形，不加「to」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(can|could|will|would|shall|should|may|might|must)\s+(went|saw|made|took|gave|came|wrote|spoke|did|had|got|bought|thought|found|knew|ate|ran|drank|is|are|was|were|has|goes|does|makes|takes|gives|comes|works|likes|wants|needs|knows|thinks|says|gets|sees|lives|plays|uses|helps|seems|looks|feels|means|tries|studies)\b",
            m => $"{m.Groups[1].Value} {IrregularToBase(m.Groups[2].Value)}",
            m => $"情态动词用法：情态动词「{m.Groups[1].Value}」后必须接动词原形「{IrregularToBase(m.Groups[2].Value)}」，不能接变位或过去式。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\bto\s+(learned|went|saw|made|took|gave|came|wrote|spoke|did|had|got|bought|thought|found|knew|ate|ran|drank|began|broke|chose|fell|forgot|sang|stole|threw|drove|flew|grew|rode|rose|shook|swam|woke|wore|studied|worked|played|finished|tried|liked|wanted|needed|happened|decided)\b",
            m => $"to {IrregularToBase(m.Groups[1].Value)}",
            m => $"不定式用法：不定式标记「to」后面必须接动词原形「{IrregularToBase(m.Groups[1].Value)}」，不能接过去式「{m.Groups[1].Value}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(didn't|did\s+not|doesn't|does\s+not|don't|do\s+not)\s+(went|saw|made|took|gave|came|wrote|spoke|did|had|got|bought|thought|found|knew|ate|ran|drank|heard|said|began|broke|brought|built|caught|chose|drove|fell|felt|flew|forgot|grew|held|kept|left|lost|meant|met|paid|rode|rose|sang|sat|sent|shook|slept|sold|spent|stood|stole|swam|taught|told|threw|understood|woke|won|wore|liked|wanted|worked|played|studied|finished|tried|used|helped|asked|started|stopped|called|needed|moved|lived|happened|decided|received|believed|has|goes|makes|takes|works|likes|wants|needs|knows|thinks|comes|lives|plays|uses|helps|seems|looks|feels|means)\b",
            m => $"{m.Groups[1].Value} {IrregularToBase(m.Groups[2].Value)}",
            m => $"助动词用法：助动词「{m.Groups[1].Value}」后的实义动词必须还原为原形「{IrregularToBase(m.Groups[2].Value)}」。"));

        // 使役动词 make/let + 宾语 + 裸不定式（去掉多余 to）
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(make|makes|made|let|lets)\s+(me|you|him|her|us|them|it)\s+to\s+([a-z]+)\b",
            m => $"{m.Groups[1].Value} {m.Groups[2].Value} {m.Groups[3].Value}",
            m => $"使役动词用法：「{m.Groups[1].Value} + 宾语」后接不带 to 的动词原形，去掉多余的「to」。"));

        // 中式英语 suggest/recommend sb to do
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Chinglish,
            @"\b(suggest|suggests|suggested|recommend|recommends|recommended)\s+(me|you|him|her|us|them)\s+to\s+([a-z]+)\b",
            m => $"{m.Groups[1].Value} that {ObjectToSubjectPronoun(m.Groups[2].Value)} {m.Groups[3].Value}",
            m => $"动词句型：「{m.Groups[1].Value}」不能接「sb to do」，应改为「{m.Groups[1].Value} that + 从句」或「{m.Groups[1].Value} doing」。"));

        // be + 动词原形（明显进行时遗漏 -ing，如 I am study / He is work）
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.VerbForm,
            @"\b(am|is|are|was|were)\s+(go|come|work|study|learn|eat|drink|sleep|play|run|walk|talk|speak|write|try|wait|live|stay|watch|listen|think|make|do|take|give|buy|sell|drive|cook|sit|stand|swim)\b",
            m => $"{m.Groups[1].Value} {ToGerund(m.Groups[2].Value)}",
            m => $"动词形态：be 动词「{m.Groups[1].Value}」后不能直接接动词原形「{m.Groups[2].Value}」，构成进行时应改为「{ToGerund(m.Groups[2].Value)}」。"));

        // ── 4B. 显式过去时间状语与一般现在时冲突（时态一致）──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Tense,
            @"\b(I|you|we|they|he|she)\s+(go|goes|see|sees|eat|eats|buy|buys|come|comes|make|makes|take|takes|give|gives|write|writes|speak|speaks|meet|meets|find|finds|get|gets|tell|tells|leave|leaves|drink|drinks|drive|drives|swim|swims|sleep|sleeps|spend|spends|win|wins|am|is|are)\b([^.!?;\r\n]{0,60}\b(?:yesterday|last\s+(?:night|week|month|year)|(?:\d+|two|three|four|five|a\s+few|several)\s+(?:days|weeks|months|years)\s+ago)\b)",
            m =>
            {
                string subj = m.Groups[1].Value;
                string verb = m.Groups[2].Value;
                string rest = m.Groups[3].Value;
                if (verb.Equals("are", StringComparison.OrdinalIgnoreCase) &&
                    subj.Equals("I", StringComparison.OrdinalIgnoreCase))
                    return m.Value;
                string past = PresentToPastMap.TryGetValue(verb, out var p) ? p : verb;
                if (verb.Equals("am", StringComparison.OrdinalIgnoreCase) || verb.Equals("is", StringComparison.OrdinalIgnoreCase))
                    past = "was";
                else if (verb.Equals("are", StringComparison.OrdinalIgnoreCase))
                    past = "were";
                return $"{subj} {past}{rest}";
            },
            m => $"时态一致：句中出现明确的过去时间状语，谓语动词「{m.Groups[2].Value}」应使用一般过去时。"));

        // ── 5. 介词搭配与中式英语高频纠错 ──
        var prepRules = new (string Pattern, string Replacement, GrammarIssueCategory Cat, string Reason)[]
        {
            (@"\binterested\s+on\b", "interested in", GrammarIssueCategory.Preposition, "固定介词搭配：「对……感兴趣」应使用「interested in」。"),
            (@"\binterested\s+about\b", "interested in", GrammarIssueCategory.Preposition, "固定介词搭配：「对……感兴趣」应使用「interested in」。"),
            (@"\bgood\s+in\b", "good at", GrammarIssueCategory.Preposition, "固定介词搭配：「擅长某事」应使用「good at」。"),
            (@"\bdepend\s+of\b", "depend on", GrammarIssueCategory.Preposition, "固定介词搭配：「取决于」应使用「depend on」。"),
            (@"\bdepends\s+of\b", "depends on", GrammarIssueCategory.Preposition, "固定介词搭配：「取决于」应使用「depends on」。"),
            (@"\bdiscuss\s+about\b", "discuss", GrammarIssueCategory.Preposition, "及物动词误用介词：「discuss」本身意为“讨论某事”，后面直接接宾语，不加「about」。"),
            (@"\bmarry\s+with\b", "marry", GrammarIssueCategory.Preposition, "及物动词误用介词：「marry」意为“和……结婚”，直接接宾语，不加「with」。"),
            (@"\bmarried\s+with\b", "married to", GrammarIssueCategory.Preposition, "固定介词搭配：「与某人结婚（状态）」应使用「married to」。"),
            (@"\bcontact\s+with\s+(me|you|him|her|us|them|the|our|your)\b", "contact $1", GrammarIssueCategory.Preposition, "及物动词误用介词：「contact」作动词时直接接宾语，无需加「with」。"),
            (@"\bemphasize\s+on\b", "emphasize", GrammarIssueCategory.Preposition, "及物动词误用介词：「emphasize」直接接宾语，不加「on」。"),
            (@"\bmention\s+about\b", "mention", GrammarIssueCategory.Preposition, "及物动词误用介词：「mention」直接接宾语，不加「about」。"),
            (@"\bapproach\s+to\s+(the|this|that|a|an|me|him|her|us|them)\b", "approach $1", GrammarIssueCategory.Preposition, "及物动词误用介词：「approach」作动词“接近”时直接接宾语，不加「to」。"),
            (@"\benter\s+into\s+(the\s+)?(room|house|building|office|hall|classroom|shop|store|car)\b", "enter $1$2", GrammarIssueCategory.Preposition, "及物动词误用介词：表示“进入具体空间”时「enter」直接接宾语，不加「into」。"),
            (@"\bcope\s+up\s+with\b", "cope with", GrammarIssueCategory.Preposition, "固定搭配：「应对/处理」应写作「cope with」，不加「up」。"),
            (@"\blisten\s+(music|me|him|her|them|us|the\s+radio|the\s+teacher)\b", "listen to $1", GrammarIssueCategory.Preposition, "固定搭配：「listen」为不及物动词，接宾语需加介词「to」。"),
            (@"\bwait\s+(you|me|him|her|them|us)\b", "wait for $1", GrammarIssueCategory.Preposition, "固定搭配：「等待某人」应使用「wait for」。"),
            (@"\barrive\s+to\b", "arrive at", GrammarIssueCategory.Preposition, "固定介词搭配：到达具体地点/小地方用「arrive at」（大城市/国家用「arrive in」），不用「arrive to」。"),
            (@"\bresponsible\s+of\b", "responsible for", GrammarIssueCategory.Preposition, "固定介词搭配：「对……负责」应使用「responsible for」。"),
            (@"\bafraid\s+from\b", "afraid of", GrammarIssueCategory.Preposition, "固定介词搭配：「害怕……」应使用「afraid of」。"),
            (@"\bproud\s+for\b", "proud of", GrammarIssueCategory.Preposition, "固定介词搭配：「为……骄傲」应使用「proud of」。"),
            (@"\bfocus\s+in\b", "focus on", GrammarIssueCategory.Preposition, "固定介词搭配：「专注于……」应使用「focus on」。"),
            (@"\bbased\s+in\s+(this|that|the\s+fact|these|those|my|our|your|their|evidence|data|research)\b", "based on $1", GrammarIssueCategory.Preposition, "固定介词搭配：「基于……」应使用「based on」，「based in」用于表示地点。"),
            (@"\bdifferent\s+with\b", "different from", GrammarIssueCategory.Preposition, "固定介词搭配：「与……不同」应使用「different from」。"),
            (@"\bsimilar\s+with\b", "similar to", GrammarIssueCategory.Preposition, "固定介词搭配：「与……相似」应使用「similar to」。"),
            (@"\bsame\s+with\b", "same as", GrammarIssueCategory.Preposition, "固定介词搭配：「与……相同」应使用「same as」。"),
            (@"\bangry\s+to\s+(me|you|him|her|us|them)\b", "angry with $1", GrammarIssueCategory.Preposition, "固定介词搭配：「生某人的气」应使用「angry with」。"),
            (@"\bstrict\s+to\s+(me|you|him|her|us|them|students|children)\b", "strict with $1", GrammarIssueCategory.Preposition, "固定介词搭配：「对某人严格」应使用「strict with」。"),
            (@"\bbelong\s+with\b", "belong to", GrammarIssueCategory.Preposition, "固定介词搭配：「属于」应使用「belong to」。"),
            (@"\bpay\s+attention\s+on\b", "pay attention to", GrammarIssueCategory.Preposition, "固定介词搭配：「注意……」应使用「pay attention to」。"),
            (@"\blook\s+forward\s+for\b", "look forward to", GrammarIssueCategory.Preposition, "固定介词搭配：「期待……」应使用「look forward to」。"),
            (@"\bthank\s+you\s+about\b", "thank you for", GrammarIssueCategory.Preposition, "固定介词搭配：「因……感谢」应使用「thank you for」。"),
            (@"\bapologize\s+about\b", "apologize for", GrammarIssueCategory.Preposition, "固定介词搭配：「因……道歉」应使用「apologize for」。"),
            (@"\bsucceed\s+to\s+([a-z]+ing)\b", "succeed in $1", GrammarIssueCategory.Preposition, "固定介词搭配：「成功做到……」应使用「succeed in doing」。"),
            (@"\binsist\s+to\s+([a-z]+ing)\b", "insist on $1", GrammarIssueCategory.Preposition, "固定介词搭配：「坚持做……」应使用「insist on doing」。"),
            (@"\b(in|at)\s+(Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)\b", "on $2", GrammarIssueCategory.Preposition, "时间介词规范：具体星期几前应使用介词「on」。"),
            (@"\b(on|at)\s+(January|February|March|April|May|June|July|August|September|October|November|December)\b(?!\s+\d)", "in $2", GrammarIssueCategory.Preposition, "时间介词规范：月份前（未带具体日期时）应使用介词「in」。"),
            (@"\b(on|at)\s+(19\d{2}|20\d{2})\b", "in $2", GrammarIssueCategory.Preposition, "时间介词规范：年份前应使用介词「in」。"),
            (@"\bon\s+the\s+(morning|afternoon|evening)\b(?!\s+of\b)", "in the $1", GrammarIssueCategory.Preposition, "时间介词规范：泛指上午/下午/晚上应使用「in the morning/afternoon/evening」。"),
            (@"\b(go|goes|went|going|come|comes|came|coming|back)\s+to\s+(home|abroad|here|there)\b", "$1 $2", GrammarIssueCategory.Preposition, "副词前不加介词：「home / abroad / here / there」作地点副词时前面不加「to」。"),
            (@"\bstay\s+in\s+home\b", "stay at home", GrammarIssueCategory.Preposition, "固定介词搭配：「待在家里」应使用「stay at home」。"),
            (@"\b(on|for)\s+my\s+opinion\b", "in my opinion", GrammarIssueCategory.Preposition, "固定介词搭配：「在我看来」应使用「in my opinion」。"),
            (@"\bin\s+my\s+point\s+of\s+view\b", "from my point of view", GrammarIssueCategory.Preposition, "固定介词搭配：「从我的角度看」应使用「from my point of view」。"),
            (@"\bunder\s+the\s+help\s+of\b", "with the help of", GrammarIssueCategory.Chinglish, "中式英语纠错：「在……的帮助下」英文固定搭配为「with the help of」，不用 under。"),
            (@"\bby\s+this\s+way\b", "in this way", GrammarIssueCategory.Chinglish, "中式英语纠错：「用这种方式」应使用「in this way」。"),
            (@"\bin\s+the\s+same\s+time\b", "at the same time", GrammarIssueCategory.Chinglish, "中式英语纠错：「同时」固定搭配为「at the same time」。"),
            (@"\baccording\s+to\s+me\b", "in my opinion", GrammarIssueCategory.Chinglish, "中式英语纠错：表达个人观点不能说「according to me」，应使用「in my opinion」。"),
            (@"\bthe\s+reason\s+(is|was)\s+because\b", "the reason $1 that", GrammarIssueCategory.Chinglish, "句式规范：「the reason is/was that ...」不用 because（避免语义重复）。"),
            (@"\bvery\s+(like|love|enjoy|want|hope|need|appreciate|miss|hate|prefer|agree)\b", "really $1", GrammarIssueCategory.Chinglish, "中式英语纠错：「very」通常不直接修饰实义动词，修饰动词应用「really」或在句末加「very much」。"),
            (@"\bopen\s+the\s+(light|lights|TV|computer|radio|AC|air\s+conditioner|fan|power)\b", "turn on the $1", GrammarIssueCategory.Chinglish, "中式英语纠错：打开电器/开关应使用「turn on」，而不是「open」。"),
            (@"\bclose\s+the\s+(light|lights|TV|computer|radio|AC|air\s+conditioner|fan|power)\b", "turn off the $1", GrammarIssueCategory.Chinglish, "中式英语纠错：关闭电器/开关应使用「turn off」，而不是「close」。"),
            (@"\beat\s+(the\s+|some\s+|your\s+|my\s+)?medicine\b", "take $1medicine", GrammarIssueCategory.Chinglish, "中式英语纠错：“吃药”在英语中固定搭配为「take medicine」，不用 eat。"),
            (@"\blearn\s+knowledge\b", "acquire knowledge", GrammarIssueCategory.Chinglish, "中式英语纠错：“学习知识”英文习惯用「acquire/gain knowledge」，一般不直接搭配 learn knowledge。"),
            (@"\bprice\s+(is|was)\s+(very\s+)?expensive\b", "price $1 $2high", GrammarIssueCategory.Chinglish, "中式英语纠错：价格论高低（high/low），物品论贵贱（expensive/cheap）。"),
            (@"\bprice\s+(is|was)\s+(very\s+)?cheap\b", "price $1 $2low", GrammarIssueCategory.Chinglish, "中式英语纠错：价格论高低（high/low），物品论贵贱（expensive/cheap）。")
        };

        foreach (var (pat, rep, cat, reason) in prepRules)
        {
            string localPat = pat;
            string localRep = rep;
            var rx = new Regex(localPat, IC);
            rules.Add(new RuleDef(
                GrammarIssueKind.Grammar, cat, localPat,
                m => rx.Replace(m.Value, localRep),
                _ => reason, IC));
        }

        // 经典中式英语连词叠用：Although ... , but ... / Because ... , so ...
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Chinglish,
            @"\b(although|though|even\s+though)\b([^.!?\r\n]{2,120}),\s*but\b",
            m => $"{m.Groups[1].Value}{m.Groups[2].Value},",
            _ => "中式英语纠错：英语中「although/though」与「but」不能在同一句中连用，已去掉多余的「but」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Chinglish,
            @"\bbecause\b([^.!?\r\n]{2,120}),\s*so\b",
            m => $"because{m.Groups[1].Value},",
            _ => "中式英语纠错：英语中「because」与「so」不能在同一句中连用，已去掉多余的「so」。"));

        // ── 6. 冠词限定与重复限定词 (a / an / determiners) ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Article,
            @"\ba\s+([aeiou][a-z]+)\b",
            m =>
            {
                string next = m.Groups[1].Value;
                if (ConsonantSoundVowelWords.Contains(next))
                    return m.Value;
                return $"an {next}";
            },
            m => $"冠词规则：单词「{m.Groups[1].Value}」以元音音素开头，不定冠词应使用「an」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Article,
            @"\ba\s+(hour|hours|hourly|honest|honestly|honor|honour|honorable|honourable|honorary|heir|heiress|herb|herbal)\b",
            m => $"an {m.Groups[1].Value}",
            m => $"冠词规则：单词「{m.Groups[1].Value}」首字母 h 不发音，以元音音素开头，应使用「an」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Article,
            $@"\ba\s+({string.Join("|", VowelSoundAcronyms)})\b",
            m => $"an {m.Groups[1].Value}",
            m => $"冠词规则：缩写词「{m.Groups[1].Value}」读音以元音音素开头，应使用「an」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Article,
            @"\ban\s+([bcdfghjklmnpqrstvwxyz][a-z]+)\b",
            m =>
            {
                string next = m.Groups[1].Value;
                if (SilentHWords.Contains(next) || VowelSoundAcronyms.Contains(next))
                    return m.Value;
                return $"a {next}";
            },
            m => $"冠词规则：单词「{m.Groups[1].Value}」以辅音音素开头，不定冠词应使用「a」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Article,
            @"\ban\s+(university|unique|unit|united|union|uniform|unicorn|user|useful|useless|usual|utility|utensil|European|euro|one-time|one-way|URL|USB|UFO|UI|UX|UUID)\b",
            m => $"a {m.Groups[1].Value}",
            m => $"冠词规则：「{m.Groups[1].Value}」虽以元音字母开头，但发音以辅音音素 /j/ 或 /w/ 开头，应使用「a」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Article,
            @"\b(the|a|an)\s+(my|your|his|her|our|their)\b",
            m => m.Groups[2].Value,
            m => $"限定词重复：冠词「{m.Groups[1].Value}」不能与物主代词「{m.Groups[2].Value}」叠加使用，保留「{m.Groups[2].Value}」。"));

        // ── 7. 比较级与最高级错误 (more better / most best 等) ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Comparison,
            @"\bmore\s+(better|worse|easier|faster|slower|bigger|smaller|cheaper|stronger|weaker|harder|older|younger|taller|shorter|louder|nicer|safer|higher|lower|closer|earlier|later|larger|greater|smarter|cleaner|simpler|richer|poorer|heavier|lighter|happier|busier|luckier|healthier|warmer|cooler|colder|hotter)\b",
            m => m.Groups[1].Value,
            m => $"双重比较级：「{m.Groups[1].Value}」本身已经是比较级形式，不能再加「more」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Comparison,
            @"\bmost\s+(best|worst|easiest|fastest|slowest|biggest|smallest|cheapest|strongest|weakest|hardest|oldest|youngest|tallest|shortest|loudest|nicest|safest|highest|lowest|closest|earliest|latest|largest|greatest|smartest|cleanest|simplest|richest|poorest|heaviest|lightest|happiest|busiest|healthiest|warmest|coldest|hottest)\b",
            m => m.Groups[1].Value,
            m => $"双重最高级：「{m.Groups[1].Value}」本身已是最高级，不能再加「most」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Comparison,
            @"\b(gooder|goodest|badder|baddest)\b",
            m => m.Groups[1].Value.ToLowerInvariant() switch
            {
                "gooder" => "better",
                "goodest" => "best",
                "badder" => "worse",
                "baddest" => "worst",
                _ => m.Value
            },
            _ => "不规则比较级/最高级：good 的比较级/最高级为 better/best；bad 为 worse/worst。"));

        // ── 8. 双重否定 ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.DoubleNegative,
            @"\b(don't|do\s+not|doesn't|does\s+not|didn't|did\s+not|can't|cannot|won't|wouldn't|couldn't|shouldn't|never)\s+([a-z]+\s+){0,2}(nothing|nobody|nowhere|no\s+one)\b",
            m =>
            {
                string neg = m.Groups[1].Value;
                string mid = m.Groups[2].Value;
                string replaced = m.Groups[3].Value.ToLowerInvariant() switch
                {
                    "nothing" => "anything",
                    "nobody" => "anybody",
                    "nowhere" => "anywhere",
                    "no one" => "anyone",
                    _ => m.Groups[3].Value
                };
                return $"{neg} {mid}{replaced}";
            },
            _ => "双重否定：标准英语中避免在同一分句内叠加两个否定词，后一个应改为 any- 系列不定代词。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.DoubleNegative,
            @"\b(don't|do\s+not|doesn't|didn't|can't|cannot)\s+(hardly|scarcely|barely)\b",
            m => $"{m.Groups[1].Value.Replace("n't", "").Replace(" not", "")} {m.Groups[2].Value}".Trim(),
            m => $"双重否定：「{m.Groups[2].Value}」本身已含否定含义（几乎不），不应与否定助动词连用。"));

        // ── 9. 完成时与被动语态过去分词错误 ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Voice,
            @"\b(has|have|had)\s+(went|go|saw|see|wrote|write|spoke|speak|did|do|ate|eat|ran|drank|drink|took|take|gave|give|came|began|begin|broke|break|chose|choose|fell|fall|forgot|forget|knew|know|sang|sing|stole|steal|threw|throw|drove|drive|flew|fly|grew|grow|hid|hide|rode|ride|rose|rise|shook|shake|show|swam|swim|woke|wake|wore|wear|drew|draw|froze|freeze)\b",
            m => $"{m.Groups[1].Value} {ToPastParticiple(m.Groups[2].Value)}",
            m => $"完成时态/分词：助动词「{m.Groups[1].Value}」后需接过去分词「{ToPastParticiple(m.Groups[2].Value)}」，而不是「{m.Groups[2].Value}」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Voice,
            @"\b(is|are|was|were|been|being)\s+(wrote|spoke|took|gave|broke|chose|stole|threw|ate|saw|did|drove|flew|grew|hid|rode|shook|woke|wore|drew|froze|forgot)\b",
            m => $"{m.Groups[1].Value} {ToPastParticiple(m.Groups[2].Value)}",
            m => $"被动语态：be 动词后构成被动语态必须使用过去分词「{ToPastParticiple(m.Groups[2].Value)}」。"));

        // ── 10. 单复数、不可数名词、量词与代词格 ──
        var uncountables = new (string Wrong, string Right, string Reason)[]
        {
            ("informations", "information", "不可数名词：「information」通常不可数，不加复数词尾 -s。"),
            ("advices", "advice", "不可数名词：「advice」通常不可数，不加复数词尾 -s。"),
            ("equipments", "equipment", "不可数名词：「equipment」通常不可数，不加复数词尾 -s。"),
            ("furnitures", "furniture", "不可数名词：「furniture」通常不可数，不加复数词尾 -s。"),
            ("knowledges", "knowledge", "不可数名词：「knowledge」通常不可数，不加复数词尾 -s。"),
            ("homeworks", "homework", "不可数名词：「homework」通常不可数，不加复数词尾 -s。"),
            ("softwares", "software", "不可数名词：「software」在英语中通常不可数，不加复数 -s。"),
            ("hardwares", "hardware", "不可数名词：「hardware」在英语中通常不可数，不加复数 -s。"),
            ("feedbacks", "feedback", "不可数名词：「feedback」通常不可数，不加复数 -s。"),
            ("evidences", "evidence", "不可数名词：「evidence」通常不可数，不加复数 -s。"),
            ("progresses", "progress", "不可数名词：「progress」作名词通常不可数，不加复数 -s。"),
            ("luggages", "luggage", "不可数名词：「luggage」通常不可数，不加复数 -s。"),
            ("baggages", "baggage", "不可数名词：「baggage」通常不可数，不加复数 -s。"),
            ("researches", "research", "不可数名词：「research」作名词通常不可数，不加复数 -s。"),
            ("stuffs", "stuff", "不可数名词：「stuff」作名词“东西”时不可数，不加 -s。"),
            ("sceneries", "scenery", "不可数名词：「scenery」通常不可数，不加复数词尾。"),
            ("machineries", "machinery", "不可数名词：「machinery」为集合不可数名词，不加复数词尾。"),
            ("traffics", "traffic", "不可数名词：「traffic」通常不可数，不加复数 -s。"),
            ("weathers", "weather", "不可数名词：「weather」通常不可数，不加复数 -s。"),
            ("newses", "news", "不可数名词：「news」本身已是标准形式，不加 -es。"),
            ("criterias", "criteria", "不规则复数：「criteria」本身已是 criterion 的复数，无需再加 -s。"),
            ("phenomenas", "phenomena", "不规则复数：「phenomena」本身已是 phenomenon 的复数，无需再加 -s。"),
            ("childs", "children", "不规则复数：「child」的复数形式为「children」。"),
            ("womans", "women", "不规则复数：「woman」的复数形式为「women」。"),
            ("mans", "men", "不规则复数：「man」的复数形式为「men」。"),
            ("foots", "feet", "不规则复数：「foot」的复数形式为「feet」。"),
            ("tooths", "teeth", "不规则复数：「tooth」的复数形式为「teeth」。"),
            ("sheeps", "sheep", "单复数同形：「sheep」的复数仍为「sheep」。"),
            ("deers", "deer", "单复数同形：「deer」的复数仍为「deer」。"),
            ("hisself", "himself", "反身代词规范：标准英语中应写作「himself」。"),
            ("theirselves", "themselves", "反身代词规范：标准英语中应写作「themselves」。"),
            ("ourself", "ourselves", "反身代词规范：复数第一人称反身代词应写作「ourselves」。")
        };

        foreach (var (wrong, right, reason) in uncountables)
        {
            rules.Add(new RuleDef(
                GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
                $@"\b{wrong}\b", _ => right, _ => reason, IC));
        }

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\ba\s+lots\s+of\b", _ => "a lot of",
            _ => "量词搭配：应写作「a lot of」或「lots of」，不能混用为「a lots of」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\bmuch\s+(people|friends|books|things|questions|problems|students|cars|times|ways|days|years|hours|ideas|errors|mistakes|users|options|items)\b",
            m => $"many {m.Groups[1].Value}",
            m => $"量词搭配：「{m.Groups[1].Value}」为复数可数名词，应使用「many」而非「much」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\bmany\s+(information|money|time|water|advice|homework|work|furniture|equipment|music|news|knowledge|traffic|weather|research|feedback|progress|software|hardware)\b",
            m => $"much {m.Groups[1].Value}",
            m => $"量词搭配：「{m.Groups[1].Value}」为不可数名词，应使用「much」而非「many」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\bless\s+(people|errors|mistakes|items|students|problems|issues|questions|bugs|users|options|friends|books|days|hours)\b",
            m => $"fewer {m.Groups[1].Value}",
            m => $"量词辨析：修饰复数可数名词「{m.Groups[1].Value}」在规范英语中应使用「fewer」，而非「less」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\bevery\s+(days|years|months|weeks|times|students|persons|books|things|questions|problems|users)\b",
            m =>
            {
                string w = m.Groups[1].Value;
                string sing = w.Equals("persons", StringComparison.OrdinalIgnoreCase) ? "person" : w[..^1];
                return $"every {sing}";
            },
            _ => "单复数一致：「every」后面需接单数可数名词。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\banother\s+(things|people|ways|options|problems|questions|ideas|days|years|users|items|files)\b",
            m => $"other {m.Groups[1].Value}",
            _ => "限定词一致：「another」后接单数名词；接复数名词时应使用「other」。"));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.PluralQuantifier,
            @"\b(between|for|with|from|to)\s+you\s+and\s+I\b",
            m => $"{m.Groups[1].Value} you and me",
            m => $"代词宾格：介词「{m.Groups[1].Value}」后的人称代词必须使用宾格，应写作「you and me」。"));

        // ── 11. 重复词 / 大小写 / 标点与空格规范 ──
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"\b([A-Za-z]{2,})\s+\1\b",
            m =>
            {
                string w = m.Groups[1].Value;
                if (AllowedRepeatedWords.Contains(w)) return m.Value;
                return w;
            },
            m => $"重复用词：检测到连续重复的单词「{m.Groups[1].Value}」，已保留一个。"));

        // 英文标点前多余空格 (word , -> word,)
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"([A-Za-z0-9])\s+([,\.;:?!])",
            m => $"{m.Groups[1].Value}{m.Groups[2].Value}",
            m => $"标点空格规范：英文标点「{m.Groups[2].Value}」前面不应有空格。"));

        // 英文逗号/分号/问号/感叹号后遗漏空格
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"([A-Za-z]{2,})([,;?!])([A-Za-z])",
            m => $"{m.Groups[1].Value}{m.Groups[2].Value} {m.Groups[3].Value}",
            m => $"标点空格规范：英文标点「{m.Groups[2].Value}」后面应留一个空格。"));

        // 英文句号后紧跟新句大写字母（避免误伤 System.Text、e.g.、3.14 等）
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"(\s[a-z]{2,})\.([A-Z][a-z]+)",
            m => $"{m.Groups[1].Value}. {m.Groups[2].Value}",
            _ => "标点空格规范：英文句号与下一句首字母之间应保留一个空格。", CS));

        // 重复英文标点 (,, / ;;)
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"(,,+|;;+)",
            m => m.Value[0].ToString(),
            m => $"重复标点：检测到多余的连续标点「{m.Value}」，已保留一个。"));

        // 中文语境下混用的英文标点（逗号、分号、问号、感叹号）
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"([\u4E00-\u9FFF]),([\u4E00-\u9FFF])",
            m => $"{m.Groups[1].Value}，{m.Groups[2].Value}",
            _ => "中英文标点混用：中文语境下应使用全角逗号「，」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"([\u4E00-\u9FFF]);([\u4E00-\u9FFF])",
            m => $"{m.Groups[1].Value}；{m.Groups[2].Value}",
            _ => "中英文标点混用：中文语境下应使用全角分号「；」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"([\u4E00-\u9FFF])\?(?=\s|$|[\u4E00-\u9FFF])",
            m => $"{m.Groups[1].Value}？",
            _ => "中英文标点混用：中文疑问句末应使用全角问号「？」。", CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Punctuation,
            @"([\u4E00-\u9FFF])!(?=\s|$|[\u4E00-\u9FFF])",
            m => $"{m.Groups[1].Value}！",
            _ => "中英文标点混用：中文感叹句末应使用全角感叹号「！」。", CS));

        // 大小写规范：i / i'm / i've / i'll / i'd / 星期 / 无歧义月份 / 句首
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Capitalization,
            @"(?<![A-Za-z0-9'])\bi\b(?![A-Za-z0-9'])",
            _ => "I",
            _ => "大小写规范：英文第一人称代词「I」在任何位置都必须大写。",
            CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Capitalization,
            @"\bi'(m|ve|ll|d)\b",
            m => $"I'{m.Groups[1].Value}",
            m => $"大小写规范：第一人称缩写「I'{m.Groups[1].Value}」首字母必须大写。",
            CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Capitalization,
            @"\b(monday|tuesday|wednesday|thursday|friday|saturday|sunday|january|february|april|june|july|september|october|november|december)\b",
            m => char.ToUpper(m.Value[0]) + m.Value[1..],
            m => $"大小写规范：英文星期/月份专有名词「{char.ToUpper(m.Value[0]) + m.Value[1..]}」首字母应大写。",
            CS));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.Capitalization,
            @"(^|[.!?]\s+|\r?\n)([a-z])",
            m => m.Groups[1].Value + char.ToUpper(m.Groups[2].Value[0]),
            _ => "大小写规范：英文句首字母应大写。",
            CS));

        // ── 12. 中文常见错别字、成语纠错、“的地得”与语病（大幅增强）──
        var zhRules = new (string Wrong, string Right, string Reason)[]
        {
            // 日常高频错别字
            ("做为", "作为", "常见错别字：表示身份、角色或依据时应写作「作为」。"),
            ("因该", "应该", "常见错别字：表示情理上必然或应当，应写作「应该」。"),
            ("以经", "已经", "常见错别字：表示动作完成或时间已过，应写作「已经」。"),
            ("按排", "安排", "常见错别字：应写作「安排」。"),
            ("报歉", "抱歉", "常见错别字：应写作「抱歉」。"),
            ("倍受", "备受", "常见错别字：表示完全/普遍承受，应写作「备受」。"),
            ("必须的", "必需的", "近义辨析：作定语修饰物品或条件（不可或缺的）时通常用「必需的」。"),
            ("即然", "既然", "常见错别字：表示连词“既然”，应写作「既然」。"),
            ("既使", "即使", "常见错别字：表示假设让步“即使”，应写作「即使」。"),
            ("竞然", "竟然", "常见错别字：表示出乎意料，应写作「竟然」。"),
            ("竟争", "竞争", "常见错别字：应写作「竞争」。"),
            ("布署", "部署", "常见错别字：安排布置工作/兵力应写作「部署」。"),
            ("部置", "布置", "常见错别字：应写作「布置」。"),
            ("苍促", "仓促", "常见错别字：匆忙急促应写作「仓促」。"),
            ("沉缅", "沉湎", "常见错别字：深深迷恋应写作「沉湎」。"),
            ("穿带", "穿戴", "常见错别字：应写作「穿戴」。"),
            ("凑和", "凑合", "常见错别字：应写作「凑合」。"),
            ("大慨", "大概", "常见错别字：应写作「大概」。"),
            ("锻练", "锻炼", "常见错别字：体育/意志锻炼应写作「锻炼」。"),
            ("幅射", "辐射", "常见错别字：应写作「辐射」。"),
            ("覆行", "履行", "常见错别字：履行义务/职责应写作「履行」。"),
            ("急燥", "急躁", "常见错别字：性情急躁应写作「急躁」（足字旁）。"),
            ("决对", "绝对", "常见错别字：应写作「绝对」。"),
            ("蓝球", "篮球", "常见错别字：球类运动应写作「篮球」（竹字头）。"),
            ("浪废", "浪费", "常见错别字：应写作「浪费」。"),
            ("历害", "厉害", "常见错别字：应写作「厉害」。"),
            ("脉博", "脉搏", "常见错别字：脉搏跳动应写作「脉搏」（提手旁）。"),
            ("冒然", "贸然", "常见错别字：轻率行事应写作「贸然」。"),
            ("迷漫", "弥漫", "常见错别字：烟雾/气息充满空间应写作「弥漫」。"),
            ("欧打", "殴打", "常见错别字：应写作「殴打」。"),
            ("配带", "佩戴", "常见错别字：戴在身上应写作「佩戴」。"),
            ("迁徒", "迁徙", "常见错别字：迁移应写作「迁徙」。"),
            ("热哀", "热衷", "常见错别字：应写作「热衷」。"),
            ("溶洽", "融洽", "常见错别字：感情和谐应写作「融洽」。"),
            ("松驰", "松弛", "常见错别字：放松不紧张应写作「松弛」（弓字旁）。"),
            ("题纲", "提纲", "常见错别字：内容要点应写作「提纲」。"),
            ("通谍", "通牒", "常见错别字：外交/正式文书应写作「通牒」。"),
            ("忘想", "妄想", "常见错别字：荒诞打算应写作「妄想」。"),
            ("泻气", "泄气", "常见错别字：失去信心应写作「泄气」。"),
            ("宣泻", "宣泄", "常见错别字：疏导情绪应写作「宣泄」。"),
            ("暄哗", "喧哗", "常见错别字：声音大而杂乱应写作「喧哗」（口字旁）。"),
            ("一惯", "一贯", "常见错别字：一向如此应写作「一贯」。"),
            ("招唤", "召唤", "常见错别字：应写作「召唤」。"),
            ("震憾", "震撼", "常见错别字：震动摇撼应写作「震撼」（提手旁）。"),
            ("振撼", "震撼", "常见错别字：应写作「震撼」。"),
            ("证卷", "证券", "常见错别字：金融凭证应写作「证券」（刀字底）。"),
            ("装祯", "装帧", "常见错别字：书籍装潢设计应写作「装帧」。"),
            ("装璜", "装潢", "常见错别字：装饰布置应写作「装潢」。"),
            ("座落", "坐落", "常见错别字：建筑物位于某处应写作「坐落」。"),
            ("坐位", "座位", "常见错别字：供人坐的位置应写作「座位」。"),
            ("象样", "像样", "常见错别字：达到标准应写作「像样」。"),
            ("欢渡", "欢度", "常见错别字：度过节日/时光应写作「欢度」。"),
            ("登陆账号", "登录账号", "用词规范：进入系统/网站账户应写作「登录」（登陆指渡海登岸）。"),
            ("登陆系统", "登录系统", "用词规范：进入软件或网站系统应写作「登录」。"),
            ("账号登陆", "账号登录", "用词规范：账户认证进入应写作「登录」。"),
            // 高频成语错别字
            ("再接再励", "再接再厉", "成语错别字：正确写法为「再接再厉」（厉：磨砺）。"),
            ("迫不急待", "迫不及待", "成语错别字：正确写法为「迫不及待」（来不及等待）。"),
            ("一如即往", "一如既往", "成语错别字：正确写法为「一如既往」（既：已经）。"),
            ("不径而走", "不胫而走", "成语错别字：正确写法为「不胫而走」（胫：小腿）。"),
            ("走头无路", "走投无路", "成语错别字：正确写法为「走投无路」（投：投奔）。"),
            ("变本加利", "变本加厉", "成语错别字：正确写法为「变本加厉」。"),
            ("不可思义", "不可思议", "成语错别字：正确写法为「不可思议」。"),
            ("穿流不息", "川流不息", "成语错别字：正确写法为「川流不息」（川：河流）。"),
            ("一愁莫展", "一筹莫展", "成语错别字：正确写法为「一筹莫展」（筹：计策）。"),
            ("出奇不意", "出其不意", "成语错别字：正确写法为「出其不意」。"),
            ("烂竽充数", "滥竽充数", "成语错别字：正确写法为「滥竽充数」。"),
            ("默守成规", "墨守成规", "成语错别字：正确写法为「墨守成规」（墨子守城）。"),
            ("名列前矛", "名列前茅", "成语错别字：正确写法为「名列前茅」。"),
            ("谈笑风声", "谈笑风生", "成语错别字：正确写法为「谈笑风生」。"),
            ("世外桃园", "世外桃源", "成语错别字：正确写法为「世外桃源」。"),
            ("水泻不通", "水泄不通", "成语错别字：正确写法为「水泄不通」。"),
            ("通霄达旦", "通宵达旦", "成语错别字：正确写法为「通宵达旦」（宵：夜晚）。"),
            ("委屈求全", "委曲求全", "成语错别字：正确写法为「委曲求全」。"),
            ("无精打彩", "无精打采", "成语错别字：正确写法为「无精打采」。"),
            ("相形见拙", "相形见绌", "成语错别字：正确写法为「相形见绌」（绌：不足）。"),
            ("兴高彩烈", "兴高采烈", "成语错别字：正确写法为「兴高采烈」。"),
            ("雅雀无声", "鸦雀无声", "成语错别字：正确写法为「鸦雀无声」。"),
            ("原型毕露", "原形毕露", "成语错别字：正确写法为「原形毕露」。"),
            ("再所不辞", "在所不辞", "成语错别字：正确写法为「在所不辞」。"),
            ("责无旁代", "责无旁贷", "成语错别字：正确写法为「责无旁贷」（贷：推卸）。"),
            ("直接了当", "直截了当", "成语错别字：正确写法为「直截了当」。"),
            ("中流底柱", "中流砥柱", "成语错别字：正确写法为「中流砥柱」。"),
            ("按步就班", "按部就班", "成语错别字：正确写法为「按部就班」。"),
            ("不记其数", "不计其数", "成语错别字：正确写法为「不计其数」。"),
            ("不加思索", "不假思索", "成语错别字：正确写法为「不假思索」（假：借助）。"),
            ("察颜观色", "察言观色", "成语错别字：正确写法为「察言观色」。"),
            ("陈词烂调", "陈词滥调", "成语错别字：正确写法为「陈词滥调」。"),
            ("大显伸手", "大显身手", "成语错别字：正确写法为「大显身手」。"),
            ("发扬广大", "发扬光大", "成语错别字：正确写法为「发扬光大」。"),
            ("费寝忘食", "废寝忘食", "成语错别字：正确写法为「废寝忘食」。"),
            ("甘败下风", "甘拜下风", "成语错别字：正确写法为「甘拜下风」。"),
            ("各行其事", "各行其是", "成语错别字：正确写法为「各行其是」。"),
            ("黄梁美梦", "黄粱美梦", "成语错别字：正确写法为「黄粱美梦」。"),
            ("烩炙人口", "脍炙人口", "成语错别字：正确写法为「脍炙人口」。"),
            ("既往不究", "既往不咎", "成语错别字：正确写法为「既往不咎」。"),
            ("金榜提名", "金榜题名", "成语错别字：正确写法为「金榜题名」。"),
            ("精兵减政", "精兵简政", "成语错别字：正确写法为「精兵简政」。"),
            ("开源截流", "开源节流", "成语错别字：正确写法为「开源节流」。"),
            ("克不容缓", "刻不容缓", "成语错别字：正确写法为「刻不容缓」。"),
            ("礼上往来", "礼尚往来", "成语错别字：正确写法为「礼尚往来」。"),
            ("留连忘返", "流连忘返", "成语错别字：正确写法为「流连忘返」。"),
            ("美仑美奂", "美轮美奂", "成语错别字：正确写法为「美轮美奂」。"),
            ("莫明其妙", "莫名其妙", "成语错别字：正确写法为「莫名其妙」（名：说出）。"),
            ("破斧沉舟", "破釜沉舟", "成语错别字：正确写法为「破釜沉舟」（釜：锅）。"),
            ("凭心而论", "平心而论", "成语错别字：正确写法为「平心而论」。"),
            ("恰如其份", "恰如其分", "成语错别字：正确写法为「恰如其分」。"),
            ("声名雀起", "声名鹊起", "成语错别字：正确写法为「声名鹊起」。"),
            ("实事求事", "实事求是", "成语错别字：正确写法为「实事求是」。"),
            ("手屈一指", "首屈一指", "成语错别字：正确写法为「首屈一指」。"),
            ("提纲契领", "提纲挈领", "成语错别字：正确写法为「提纲挈领」。"),
            ("挺而走险", "铤而走险", "成语错别字：正确写法为「铤而走险」。"),
            ("忘自菲薄", "妄自菲薄", "成语错别字：正确写法为「妄自菲薄」。"),
            ("无庸置疑", "毋庸置疑", "成语错别字：正确写法为「毋庸置疑」。"),
            ("寻序渐进", "循序渐进", "成语错别字：正确写法为「循序渐进」。"),
            ("言简意该", "言简意赅", "成语错别字：正确写法为「言简意赅」。"),
            ("意不容辞", "义不容辞", "成语错别字：正确写法为「义不容辞」。"),
            ("饮鸠止渴", "饮鸩止渴", "成语错别字：正确写法为「饮鸩止渴」（鸩：毒酒）。"),
            ("真知卓见", "真知灼见", "成语错别字：正确写法为「真知灼见」。"),
            ("重倒覆辙", "重蹈覆辙", "成语错别字：正确写法为「重蹈覆辙」。"),
            ("自抱自弃", "自暴自弃", "成语错别字：正确写法为「自暴自弃」。"),
            ("坐收鱼利", "坐收渔利", "成语错别字：正确写法为「坐收渔利」。")
        };

        foreach (var (wrong, right, reason) in zhRules)
        {
            if (wrong == right) continue;
            rules.Add(new RuleDef(
                GrammarIssueKind.Grammar, GrammarIssueCategory.ChineseUsage,
                Regex.Escape(wrong), _ => right, _ => reason, CS, requiresChinese: true));
        }

        // 中文“的/地/得”高置信度上下文纠错
        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.ChineseUsage,
            @"(慢慢|迅速|认真|仔细|快速|安静|悄悄|轻轻|逐渐|不断|持续|积极|主动|顺利|成功|有效|彻底|充分|准确|清晰|显著|大幅|紧紧|牢牢|默默|偷偷|深深|缓缓)的(说|看|走|跑|写|读|听|想|做|问|答|笑|哭|工作|学习|推进|开展|完成|解决|提升|提高|改善|优化|分析|处理|执行|落实|检查|思考|观察|发现|理解|掌握|增长|下降|变化|发展|推动|支持|配合)",
            m => $"{m.Groups[1].Value}地{m.Groups[2].Value}",
            m => $"「的/地/得」辨析：状语「{m.Groups[1].Value}」修饰动词「{m.Groups[2].Value}」时应使用土也「地」。", CS, requiresChinese: true));

        rules.Add(new RuleDef(
            GrammarIssueKind.Grammar, GrammarIssueCategory.ChineseUsage,
            @"(说|写|做|跑|走|唱|跳|看|听|学|表现|处理|完成|解决|发展|变化|理解|掌握|准备|配合|设计|控制)(?:的|地)(很好|不错|很棒|非常|十分|极了|清楚|明白|透彻|顺利|漂亮|出色|专业|仔细|认真|干净|彻底|完整|准确|自然|流畅)",
            m => $"{m.Groups[1].Value}得{m.Groups[2].Value}",
            m => $"「的/地/得」辨析：动词「{m.Groups[1].Value}」后引出程度或状态补语「{m.Groups[2].Value}」时应使用双人「得」。", CS, requiresChinese: true));

        // 中文常见语病（双重否定误用、句式杂糅、范围重复）
        var zhGrammarFixes = new (string Pattern, string Replacement, string Reason)[]
        {
            (@"切忌(?:不要|不可|不能)", "切忌", "中文否定误用：「切忌」本身已含“千万不要”之意，后接否定词会造成语义反转。"),
            (@"(防止|避免|以免)不再", "$1", "中文否定误用：「$1」已含否定含义，与「不再」连用会造成逻辑反转。"),
            (@"原因是因为", "原因是", "中文句式杂糅：「原因」与「因为」语义重复，应简化为「原因是」。"),
            (@"之所以([^，。；！？]{2,30})的原因是", "之所以$1，是因为", "中文句式杂糅：「之所以……」应与「是因为……」搭配，或改用「……的原因是」。"),
            (@"(超过|至少)([零一二三四五六七八九十百千万亿0-9.%]+(?:个|名|人|次|倍|元|天|年|小时|分钟)?)以上", "$1$2", "中文语义重复：「$1」与「以上」均表示下限，保留其一即可。"),
            (@"最多([零一二三四五六七八九十百千万亿0-9.%]+(?:个|名|人|次|倍|元|天|年|小时|分钟)?)以下", "最多$1", "中文语义重复：「最多」与「以下」均表示上限，保留其一即可。"),
            (@"无时无刻都(?!不)", "无时无刻不", "中文否定误用：「无时无刻」表示“没有哪一刻”，必须与「不」连用才表示“每时每刻都”。"),
            (@"截止目前为止", "截至目前", "中文规范：「截止」表示到某时间停止，引出时间节点应用「截至」；「目前」已含“为止”之意。"),
            (@"截止到目前", "截至目前", "中文规范：引出时间节点应用「截至」，「截至目前」更简洁规范。"),
            (@"截止目前", "截至目前", "中文规范：引出统计时间节点时应写作「截至目前」。")
        };

        foreach (var (pat, rep, reason) in zhGrammarFixes)
        {
            string localPat = pat;
            string localRep = rep;
            var rx = new Regex(localPat, CS);
            rules.Add(new RuleDef(
                GrammarIssueKind.Grammar, GrammarIssueCategory.ChineseUsage,
                localPat,
                m => rx.Replace(m.Value, localRep),
                m => reason.Replace("$1", m.Groups.Count > 1 ? m.Groups[1].Value : ""),
                CS,
                requiresChinese: true));
        }

        return rules;
    }

    private static List<RuleDef> BuildIdiomaticRules()
    {
        var rules = new List<RuleDef>();

        // ── 冗余精简 (Conciseness) ──
        var conciseness = new (string Pattern, string Replacement, string Reason)[]
        {
            (@"\bin\s+order\s+to\b", "to", "冗余精简：「in order to」通常可直接精简为「to」，句意不变且更利落自然。"),
            (@"\bdue\s+to\s+the\s+fact\s+that\b", "because", "冗余精简：「due to the fact that」过于繁琐，替换为「because」更清晰直接。"),
            (@"\bin\s+spite\s+of\s+the\s+fact\s+that\b", "although", "冗余精简：「in spite of the fact that」可精简为「although」，表达更利落。"),
            (@"\bdespite\s+the\s+fact\s+that\b", "although", "冗余精简：「despite the fact that」可直接简化为「although」。"),
            (@"\bat\s+this\s+point\s+in\s+time\b", "now", "冗余精简：「at this point in time」是典型冗余短语，用「now」或「currently」更简洁。"),
            (@"\bat\s+the\s+present\s+time\b", "currently", "冗余精简：「at the present time」可精简为「currently」或「now」。"),
            (@"\bin\s+the\s+near\s+future\b", "soon", "冗余精简：「in the near future」在多数语境下可直接写作「soon」。"),
            (@"\bat\s+all\s+times\b", "always", "冗余精简：「at all times」可精简为「always」。"),
            (@"\bfor\s+the\s+purpose\s+of\b", "for", "冗余精简：「for the purpose of」可精简为「for」或「to」。"),
            (@"\bin\s+the\s+event\s+that\b", "if", "冗余精简：「in the event that」可精简为「if」，读起来更自然。"),
            (@"\bwith\s+regard\s+to\b", "about", "冗余精简：日常或清晰书面表达中「with regard to」可简化为「about」或「regarding」。"),
            (@"\bwith\s+the\s+exception\s+of\b", "except for", "冗余精简：「with the exception of」可精简为「except for」。"),
            (@"\bhas\s+the\s+ability\s+to\b", "can", "冗余精简：「has the ability to」可直接替换为「can」，更有力简洁。"),
            (@"\bhave\s+the\s+ability\s+to\b", "can", "冗余精简：「have the ability to」可直接替换为「can」。"),
            (@"\ba\s+large\s+number\s+of\b", "many", "冗余精简：「a large number of」在简洁表达中可直接用「many」。"),
            (@"\beach\s+and\s+every\b", "each", "冗余精简：「each and every」语义重复，保留「each」或「every」更干练。"),
            (@"\breturn\s+back\b", "return", "冗余精简：「return」本身已包含“回来/回去”的含义，无需再加「back」。"),
            (@"\brepeat\s+again\b", "repeat", "冗余精简：「repeat」已含“再次”之意，去掉「again」避免语义重复。"),
            (@"\bfree\s+gift\b", "gift", "冗余精简：礼物本身通常是免费的，去掉「free」表达更精准。"),
            (@"\bpast\s+history\b", "history", "冗余精简：「history」已指过去发生的事，去掉重复修饰词「past」。"),
            (@"\bend\s+result\b", "result", "冗余精简：「result」已表示最终结果，多数语境下无需「end」。"),
            (@"\bcompletely\s+eliminate\b", "eliminate", "冗余精简：「eliminate」意为彻底消除，无需再加「completely」。"),
            (@"\bvery\s+unique\b", "unique", "用词精准：「unique」表示独一无二，通常不与程度副词「very」搭配。"),
            (@"\ba\s+lot\s+of\s+different\b", "many", "冗余精简：可精简为「many」或「various」，避免多层修饰。"),
            (@"\bfuture\s+plans\b", "plans", "冗余精简：计划本身指向未来，去掉「future」更干练。"),
            (@"\bclose\s+proximity\b", "proximity", "冗余精简：「proximity」已表示接近，无需再加「close」。"),
            (@"\badded\s+bonus\b", "bonus", "冗余精简：「bonus」本身即额外奖励，去掉「added」。")
        };

        foreach (var (pat, rep, reason) in conciseness)
        {
            rules.Add(new RuleDef(
                GrammarIssueKind.Idiomatic, GrammarIssueCategory.Conciseness, pat,
                _ => rep, _ => reason, IC));
        }

        // ── 轻动词搭配 (LightVerb) ──
        var lightVerbs = new (string Pattern, string Replacement, string Reason)[]
        {
            (@"\bmake\s+a\s+decision\b", "decide", "轻动词搭配：将「make a decision」直接改为实义动词「decide」，句子更有力地道。"),
            (@"\bmake\s+an\s+improvement\b", "improve", "轻动词搭配：替换为实义动词「improve」更简洁直接。"),
            (@"\bmake\s+a\s+suggestion\b", "suggest", "轻动词搭配：替换为实义动词「suggest」表达更紧凑。"),
            (@"\bmake\s+an\s+assumption\b", "assume", "轻动词搭配：替换为实义动词「assume」更干练。"),
            (@"\bmake\s+a\s+contribution\s+to\b", "contribute to", "轻动词搭配：直接用实义动词「contribute to」更简洁有力。"),
            (@"\btake\s+into\s+consideration\b", "consider", "轻动词搭配：「take into consideration」可浓缩为「consider」，更符合现代地道写作。"),
            (@"\btake\s+into\s+account\b", "consider", "轻动词搭配：「take into account」可精简为「consider」。"),
            (@"\bgive\s+consideration\s+to\b", "consider", "轻动词搭配：直接用实义动词「consider」更利落。"),
            (@"\bgive\s+an\s+explanation\b", "explain", "轻动词搭配：直接用实义动词「explain」代替名词化短语。"),
            (@"\breach\s+a\s+conclusion\b", "conclude", "轻动词搭配：直接用实义动词「conclude」更紧凑。"),
            (@"\bput\s+an\s+end\s+to\b", "end", "轻动词搭配：直接用「end」或「stop」更干练。"),
            (@"\bhave\s+a\s+discussion\s+about\b", "discuss", "轻动词搭配：直接用「discuss」代替冗余的轻动词结构。"),
            (@"\bperform\s+an\s+analysis\s+of\b", "analyze", "轻动词搭配：直接用「analyze」让学术和商务表达都更利落。"),
            (@"\bconduct\s+an\s+investigation\s+into\b", "investigate", "轻动词搭配：直接用「investigate」避免不必要的名词化。")
        };

        foreach (var (pat, rep, reason) in lightVerbs)
        {
            rules.Add(new RuleDef(
                GrammarIssueKind.Idiomatic, GrammarIssueCategory.LightVerb, pat,
                _ => rep, _ => reason, IC));
        }

        // ── 地道表达升级 (Idiomatic / Tone / Connector) ──
        var idiomatic = new (string Pattern, string Replacement, GrammarIssueCategory Cat, string Reason)[]
        {
            (@"\bvery\s+good\b", "excellent", GrammarIssueCategory.Idiomatic, "地道表达：用「excellent」替代平淡的「very good」，语义更鲜明准确。"),
            (@"\bvery\s+bad\b", "terrible", GrammarIssueCategory.Idiomatic, "地道表达：用「terrible」替代「very bad」，表达更具表现力。"),
            (@"\bvery\s+big\b", "huge", GrammarIssueCategory.Idiomatic, "地道表达：用「huge」替代「very big」，避免泛滥使用 very。"),
            (@"\bvery\s+small\b", "tiny", GrammarIssueCategory.Idiomatic, "地道表达：用「tiny」替代「very small」，更自然紧凑。"),
            (@"\bvery\s+important\b", "crucial", GrammarIssueCategory.Idiomatic, "地道表达：在正式或重点阐述中，「crucial」比「very important」更有分量。"),
            (@"\bvery\s+tired\b", "exhausted", GrammarIssueCategory.Idiomatic, "地道表达：用「exhausted」替代「very tired」，表达更精准地道。"),
            (@"\bvery\s+happy\b", "delighted", GrammarIssueCategory.Idiomatic, "地道表达：用「delighted」替代「very happy」，用词更有层次感。"),
            (@"\bvery\s+angry\b", "furious", GrammarIssueCategory.Idiomatic, "地道表达：用「furious」替代「very angry」，情绪表达更准确。"),
            (@"\bvery\s+fast\b", "rapid", GrammarIssueCategory.Idiomatic, "地道表达：用「rapid」或「swift」替代「very fast」，书面语更自然。"),
            (@"\bvery\s+hard\b", "challenging", GrammarIssueCategory.Idiomatic, "地道表达：用「challenging」替代「very hard」，表达更成熟客观。"),
            (@"\bmore\s+and\s+more\s+people\b", "a growing number of people", GrammarIssueCategory.Idiomatic, "地道表达：书面语中用「a growing number of people」比「more and more people」更成熟。"),
            (@"\bin\s+my\s+opinion,\s+I\s+think\b", "I think", GrammarIssueCategory.Conciseness, "冗余精简：「in my opinion」和「I think」都表示个人观点，保留其一即可。"),
            (@"\bas\s+we\s+all\s+know\b", "it is widely known that", GrammarIssueCategory.ToneModal, "语气优化：英文写作中尽量少用过于口语化/中式的「as we all know」，改用客观表达更自然。"),
            (@"\bplease\s+tell\s+me\b", "could you please let me know", GrammarIssueCategory.ToneModal, "语气优化：请求信息时用「could you please let me know」更委婉地道。"),
            (@"\bbut\s+however\b", "however", GrammarIssueCategory.Connector, "衔接词优化：「but」与「however」均为转折词，二者不宜连用。"),
            (@"\balso\s+too\b", "also", GrammarIssueCategory.Connector, "衔接词优化：「also」与「too」语义重复，保留一个即可。")
        };

        foreach (var (pat, rep, cat, reason) in idiomatic)
        {
            rules.Add(new RuleDef(
                GrammarIssueKind.Idiomatic, cat, pat, _ => rep, _ => reason, IC));
        }

        // ── 中文高频地道表达与冗余精简 ──
        var zhIdiomatic = new (string Pattern, string Replacement, GrammarIssueCategory Cat, string Reason)[]
        {
            (@"非常十分", "非常", GrammarIssueCategory.Conciseness, "冗余精简：「非常」和「十分」程度副词重复叠加，保留一个即可。"),
            (@"我个人觉得我认为", "我认为", GrammarIssueCategory.Conciseness, "冗余精简：主观看法表达重复，精简为「我认为」更干净利落。"),
            (@"进行了?(?:一个|一次)([^，。；！？]{1,8})的(操作|处理|分析|讨论|修改|优化|检查|评估|测试)", "$2了$1", GrammarIssueCategory.ChineseUsage, "中文地道化：消除“进行一个……的……”这一翻译腔/冗长结构，直接用动宾结构更自然。"),
            (@"(?:大约|约|大概|将近)([零一二三四五六七八九十百千万0-9]+(?:个|名|人|次|元|天|年|小时|分钟)?)左右", "约$1", GrammarIssueCategory.Conciseness, "冗余精简：前面已有概数词，与「左右」语义重复，精简为「约……」更利落。"),
            (@"凯旋归来", "凯旋", GrammarIssueCategory.Conciseness, "冗余精简：「凯旋」本身即表示胜利归来，去掉「归来」更精炼。"),
            (@"忍俊不禁地?笑(?:了起来|了)?", "忍俊不禁", GrammarIssueCategory.Conciseness, "冗余精简：「忍俊不禁」本身已含“忍不住发笑”之意，无需再加「笑」。"),
            (@"悬殊很大", "悬殊", GrammarIssueCategory.Conciseness, "冗余精简：「悬殊」本身即指相差很大，去掉重复的「很大」。"),
            (@"涉及到的", "涉及的", GrammarIssueCategory.Conciseness, "冗余精简：「涉及」本身包含“到”的方向义，直接说「涉及的」更凝练。"),
            (@"囊括(?:了)?(?:所有|全部)", "囊括", GrammarIssueCategory.Conciseness, "冗余精简：「囊括」意为全部包罗在内，无需再加「所有/全部」。"),
            (@"(?:首次第一次|第一次首次)", "首次", GrammarIssueCategory.Conciseness, "冗余精简：「首次」与「第一次」语义重复，保留一个即可。"),
            (@"互相彼此", "彼此", GrammarIssueCategory.Conciseness, "冗余精简：「互相」与「彼此」语义重复，保留一个即可。"),
            (@"可以堪称", "堪称", GrammarIssueCategory.Conciseness, "冗余精简：「堪」本身即“可以/能够”之意，去掉「可以」。"),
            (@"不必要的浪费", "浪费", GrammarIssueCategory.Conciseness, "冗余精简：浪费本身就是不必要的，去掉冗余修饰语。")
        };

        foreach (var (pat, rep, cat, reason) in zhIdiomatic)
        {
            string localPat = pat;
            string localRep = rep;
            var rx = new Regex(localPat, CS);
            rules.Add(new RuleDef(
                GrammarIssueKind.Idiomatic, cat, localPat,
                m => rx.Replace(m.Value, localRep),
                _ => reason, CS, requiresChinese: true));
        }

        return rules;
    }

    private static string IrregularToBase(string word) =>
        IrregularPastToBaseMap.TryGetValue(word, out var baseForm) ? baseForm : word.ToLowerInvariant();

    private static string InfinitiveFromGerund(string gerund)
    {
        string lower = gerund.ToLowerInvariant();
        return lower switch
        {
            "making" => "make",
            "buying" => "buy",
            "leaving" => "leave",
            "coming" => "come",
            "using" => "use",
            "writing" => "write",
            "studying" => "study",
            "trying" => "try",
            "running" => "run",
            "living" => "live",
            "moving" => "move",
            "improving" => "improve",
            "getting" => "get",
            "taking" => "take",
            "giving" => "give",
            "travelling" => "travel",
            "traveling" => "travel",
            _ when lower.EndsWith("ing", StringComparison.Ordinal) && lower.Length > 4 => lower[..^3],
            _ => lower
        };
    }

    private static string ToPastParticiple(string form) =>
        PastOrBaseToParticipleMap.TryGetValue(form, out var pp) ? pp : form.ToLowerInvariant();
}
