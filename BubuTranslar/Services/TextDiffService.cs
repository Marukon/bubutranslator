using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

/// <summary>
/// 纯本地词级/字符级 Diff 引擎（LCS 算法）
/// 确保绝不对整段原文画删除线，仅标记真正发生变化的词或片段
/// </summary>
public static class TextDiffService
{
    private static bool IsAsciiAlphaNum(char c) =>
        (uint)(c - 'a') <= 'z' - 'a' ||
        (uint)(c - 'A') <= 'Z' - 'A' ||
        (uint)(c - '0') <= '9' - '0';

    public static List<string> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];

        var tokens = new List<string>(Math.Max(16, text.Length / 4));
        ReadOnlySpan<char> span = text.AsSpan();
        int len = span.Length;
        int i = 0;

        while (i < len)
        {
            char c = span[i];
            if (c >= '\u4E00' && c <= '\u9FFF')
            {
                tokens.Add(text.Substring(i, 1));
                i++;
            }
            else if (IsAsciiAlphaNum(c))
            {
                int start = i;
                i++;
                while (i < len && IsAsciiAlphaNum(span[i]))
                    i++;
                if (i + 1 < len && span[i] == '\'' && IsAsciiAlphaNum(span[i + 1]))
                {
                    i += 2;
                    while (i < len && IsAsciiAlphaNum(span[i]))
                        i++;
                }
                tokens.Add(text.Substring(start, i - start));
            }
            else if (char.IsWhiteSpace(c))
            {
                int start = i;
                i++;
                while (i < len && char.IsWhiteSpace(span[i]))
                    i++;
                tokens.Add(text.Substring(start, i - start));
            }
            else
            {
                tokens.Add(text.Substring(i, 1));
                i++;
            }
        }

        return tokens;
    }

    /// <summary>
    /// 计算词级 Diff 序列（类似 computeWordDiff）
    /// </summary>
    public static List<DiffToken> ComputeWordDiff(string original, string revised)
    {
        if (string.Equals(original, revised, StringComparison.Ordinal))
        {
            return string.IsNullOrEmpty(original)
                ? []
                : [new DiffToken(DiffTokenKind.Equal, original)];
        }

        var a = Tokenize(original);
        var b = Tokenize(revised);

        int n = a.Count;
        int m = b.Count;

        // 对极长文本进行公共前后缀裁剪，保证毫秒级本地响应
        int prefix = 0;
        while (prefix < n && prefix < m && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < n - prefix && suffix < m - prefix &&
               string.Equals(a[n - 1 - suffix], b[m - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var result = new List<DiffToken>();
        if (prefix > 0)
        {
            result.Add(new DiffToken(DiffTokenKind.Equal, string.Concat(a.GetRange(0, prefix))));
        }

        int midN = n - prefix - suffix;
        int midM = m - prefix - suffix;

        if (midN == 0 && midM > 0)
        {
            result.Add(new DiffToken(DiffTokenKind.Insert, string.Concat(b.GetRange(prefix, midM))));
        }
        else if (midM == 0 && midN > 0)
        {
            result.Add(new DiffToken(DiffTokenKind.Delete, string.Concat(a.GetRange(prefix, midN))));
        }
        else if (midN > 0 && midM > 0)
        {
            // 若中间差异块过大（避免 O(N*M) 内存爆炸），按行/句拆分或直接退化
            if ((long)midN * midM > 90000)
            {
                result.Add(new DiffToken(DiffTokenKind.Delete, string.Concat(a.GetRange(prefix, midN))));
                result.Add(new DiffToken(DiffTokenKind.Insert, string.Concat(b.GetRange(prefix, midM))));
            }
            else
            {
                var dp = new int[midN + 1, midM + 1];
                for (int i = midN - 1; i >= 0; i--)
                {
                    for (int j = midM - 1; j >= 0; j--)
                    {
                        if (string.Equals(a[prefix + i], b[prefix + j], StringComparison.Ordinal))
                        {
                            dp[i, j] = dp[i + 1, j + 1] + 1;
                        }
                        else
                        {
                            dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                        }
                    }
                }

                int x = 0, y = 0;
                while (x < midN && y < midM)
                {
                    if (string.Equals(a[prefix + x], b[prefix + y], StringComparison.Ordinal))
                    {
                        result.Add(new DiffToken(DiffTokenKind.Equal, a[prefix + x]));
                        x++;
                        y++;
                    }
                    else if (dp[x + 1, y] >= dp[x, y + 1])
                    {
                        result.Add(new DiffToken(DiffTokenKind.Delete, a[prefix + x]));
                        x++;
                    }
                    else
                    {
                        result.Add(new DiffToken(DiffTokenKind.Insert, b[prefix + y]));
                        y++;
                    }
                }

                while (x < midN)
                {
                    result.Add(new DiffToken(DiffTokenKind.Delete, a[prefix + x]));
                    x++;
                }

                while (y < midM)
                {
                    result.Add(new DiffToken(DiffTokenKind.Insert, b[prefix + y]));
                    y++;
                }
            }
        }

        if (suffix > 0)
        {
            result.Add(new DiffToken(DiffTokenKind.Equal, string.Concat(a.GetRange(n - suffix, suffix))));
        }

        return MergeAdjacentTokens(result);
    }

    /// <summary>
    /// 合并相邻的同类型 token，使行内对比显示更自然连续
    /// </summary>
    private static List<DiffToken> MergeAdjacentTokens(List<DiffToken> raw)
    {
        if (raw.Count <= 1) return raw;
        var merged = new List<DiffToken>(raw.Count);
        var currentKind = raw[0].Kind;
        var sb = new StringBuilder(raw[0].Text);

        for (int i = 1; i < raw.Count; i++)
        {
            if (raw[i].Kind == currentKind)
            {
                sb.Append(raw[i].Text);
            }
            else
            {
                merged.Add(new DiffToken(currentKind, sb.ToString()));
                currentKind = raw[i].Kind;
                sb.Clear();
                sb.Append(raw[i].Text);
            }
        }

        merged.Add(new DiffToken(currentKind, sb.ToString()));
        return merged;
    }

    private sealed class PairIgnoreCaseComparer : IEqualityComparer<(string Orig, string Rev)>
    {
        public static readonly PairIgnoreCaseComparer Instance = new();
        public bool Equals((string Orig, string Rev) x, (string Orig, string Rev) y) =>
            string.Equals(x.Orig, y.Orig, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Rev, y.Rev, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Orig, string Rev) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Orig),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Rev));
    }

    /// <summary>
    /// 从 Diff 序列提取可点击的修改块 (extractDiffHunks)，并为其绑定规则原因或语言学归因解释
    /// </summary>
    public static (List<DiffToken> IndexedTokens, List<DiffHunk> Hunks) ExtractDiffHunks(
        List<DiffToken> rawTokens,
        IReadOnlyList<GrammarIssue> knownIssues)
    {
        var indexed = new List<DiffToken>(rawTokens.Count);
        var hunks = new List<DiffHunk>();
        int issueCount = knownIssues.Count;
        var usedIssueIndices = new bool[issueCount];
        var trimmedIssues = new (string Orig, string Rev)[issueCount];
        var exactLookup = new Dictionary<(string Orig, string Rev), Queue<int>>(issueCount, PairIgnoreCaseComparer.Instance);

        for (int idx = 0; idx < issueCount; idx++)
        {
            var issue = knownIssues[idx];
            var pair = (issue.Original.Trim(), issue.Replacement.Trim());
            trimmedIssues[idx] = pair;
            if (!exactLookup.TryGetValue(pair, out var queue))
            {
                queue = new Queue<int>(2);
                exactLookup[pair] = queue;
            }
            queue.Enqueue(idx);
        }

        int i = 0;
        while (i < rawTokens.Count)
        {
            var token = rawTokens[i];
            if (token.Kind == DiffTokenKind.Equal)
            {
                indexed.Add(token);
                i++;
                continue;
            }

            // 收集一组连续的 Delete / Insert 作为一个独立可点击 Hunk
            var delBuilder = new StringBuilder();
            var insBuilder = new StringBuilder();
            int startIdx = i;

            while (i < rawTokens.Count && rawTokens[i].Kind != DiffTokenKind.Equal)
            {
                if (rawTokens[i].Kind == DiffTokenKind.Delete)
                    delBuilder.Append(rawTokens[i].Text);
                else if (rawTokens[i].Kind == DiffTokenKind.Insert)
                    insBuilder.Append(rawTokens[i].Text);
                i++;
            }

            string origText = delBuilder.ToString().Trim();
            string revText = insBuilder.ToString().Trim();

            if (string.IsNullOrEmpty(origText) && string.IsNullOrEmpty(revText))
            {
                // 纯空白变化不作为独立解析弹窗块
                for (int k = startIdx; k < i; k++)
                {
                    indexed.Add(rawTokens[k]);
                }
                continue;
            }

            int hunkIndex = hunks.Count;

            // 先尝试匹配已知规则记录
            GrammarIssue? matched = FindBestMatchingIssue(origText, revText, knownIssues, trimmedIssues, exactLookup, usedIssueIndices);
            DiffHunk hunk;

            if (matched != null)
            {
                hunk = new DiffHunk
                {
                    Index = hunkIndex,
                    OriginalText = origText,
                    RevisedText = revText,
                    Kind = matched.Kind,
                    Category = matched.Category,
                    CategoryLabel = matched.CategoryLabel,
                    AccentHex = matched.AccentHex,
                    Reason = matched.Reason
                };
            }
            else
            {
                // 使用纯本地语言学差异归因解释器生成具体原因
                var (cat, label, accent, reason) = GrammarCheckService.ExplainIdiomaticDiffHunk(origText, revText);
                hunk = new DiffHunk
                {
                    Index = hunkIndex,
                    OriginalText = origText,
                    RevisedText = revText,
                    Kind = GrammarIssueKind.Idiomatic,
                    Category = cat,
                    CategoryLabel = label,
                    AccentHex = accent,
                    Reason = reason
                };
            }

            hunks.Add(hunk);

            for (int k = startIdx; k < i; k++)
            {
                indexed.Add(rawTokens[k] with { HunkIndex = hunkIndex });
            }
        }

        return (indexed, hunks);
    }

    private static GrammarIssue? FindBestMatchingIssue(
        string origText,
        string revText,
        IReadOnlyList<GrammarIssue> knownIssues,
        (string Orig, string Rev)[] trimmedIssues,
        Dictionary<(string Orig, string Rev), Queue<int>> exactLookup,
        bool[] usedIndices)
    {
        // 1. 精确匹配原文与替换词 (O(1) 哈希查找)
        if (exactLookup.TryGetValue((origText, revText), out var queue))
        {
            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                if (!usedIndices[idx])
                {
                    usedIndices[idx] = true;
                    return knownIssues[idx];
                }
            }
        }

        // 2. 包含匹配（当 LCS 将短语拆分或合并时）
        for (int idx = 0; idx < trimmedIssues.Length; idx++)
        {
            if (usedIndices[idx]) continue;
            var (io, ir) = trimmedIssues[idx];

            bool origHit = !string.IsNullOrEmpty(origText) && !string.IsNullOrEmpty(io) &&
                           (io.Contains(origText, StringComparison.OrdinalIgnoreCase) ||
                            origText.Contains(io, StringComparison.OrdinalIgnoreCase));
            bool revHit = !string.IsNullOrEmpty(revText) && !string.IsNullOrEmpty(ir) &&
                          (ir.Contains(revText, StringComparison.OrdinalIgnoreCase) ||
                           revText.Contains(ir, StringComparison.OrdinalIgnoreCase));

            if (origHit && revHit)
            {
                usedIndices[idx] = true;
                return knownIssues[idx];
            }
        }

        return null;
    }
}
