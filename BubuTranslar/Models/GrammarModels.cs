using System;
using System.Collections.Generic;

namespace BubuTranslar.Models;

public enum WorkspaceTab
{
    Translate,
    Grammar
}

public enum GrammarIssueCategory
{
    Spelling,
    Confusable,
    Agreement,
    VerbForm,
    Tense,
    Preposition,
    Article,
    Voice,
    DoubleNegative,
    PluralQuantifier,
    Comparison,
    Chinglish,
    Punctuation,
    Capitalization,
    Conciseness,
    LightVerb,
    Connector,
    ToneModal,
    WordOrder,
    Idiomatic,
    ChineseUsage
}

public enum GrammarIssueKind
{
    Grammar,
    Idiomatic
}

public sealed class GrammarIssue
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public GrammarIssueKind Kind { get; init; }
    public GrammarIssueCategory Category { get; init; }
    public string Original { get; init; } = string.Empty;
    public string Replacement { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public int StartIndex { get; init; }
    public int Length { get; init; }

    public string KindLabel => Kind == GrammarIssueKind.Grammar ? "语法纠错" : "地道润色";

    public string CategoryLabel => Category switch
    {
        GrammarIssueCategory.Spelling => "拼写纠错",
        GrammarIssueCategory.Confusable => "易混词辨析",
        GrammarIssueCategory.Agreement => "主谓一致",
        GrammarIssueCategory.VerbForm => "动名词/不定式",
        GrammarIssueCategory.Tense => "时态一致",
        GrammarIssueCategory.Preposition => "介词搭配",
        GrammarIssueCategory.Article => "冠词限定",
        GrammarIssueCategory.Voice => "语态/分词",
        GrammarIssueCategory.DoubleNegative => "双重否定",
        GrammarIssueCategory.PluralQuantifier => "单复数/量词",
        GrammarIssueCategory.Comparison => "比较级/最高级",
        GrammarIssueCategory.Chinglish => "中式英语",
        GrammarIssueCategory.Punctuation => "标点/空格",
        GrammarIssueCategory.Capitalization => "大小写规范",
        GrammarIssueCategory.Conciseness => "冗余精简",
        GrammarIssueCategory.LightVerb => "轻动词搭配",
        GrammarIssueCategory.Connector => "衔接词优化",
        GrammarIssueCategory.ToneModal => "情态语气",
        GrammarIssueCategory.WordOrder => "词序调整",
        GrammarIssueCategory.Idiomatic => "地道表达",
        GrammarIssueCategory.ChineseUsage => "中文语病/用词",
        _ => "表达优化"
    };

    public string AccentHex => Category switch
    {
        GrammarIssueCategory.Spelling or GrammarIssueCategory.Confusable => "#E11D48",
        GrammarIssueCategory.Agreement or GrammarIssueCategory.VerbForm or GrammarIssueCategory.Tense or GrammarIssueCategory.Voice => "#D97706",
        GrammarIssueCategory.Preposition or GrammarIssueCategory.Article or GrammarIssueCategory.PluralQuantifier or GrammarIssueCategory.Comparison => "#2563EB",
        GrammarIssueCategory.DoubleNegative or GrammarIssueCategory.Chinglish => "#DC2626",
        GrammarIssueCategory.Punctuation or GrammarIssueCategory.Capitalization => "#6366F1",
        GrammarIssueCategory.Conciseness or GrammarIssueCategory.LightVerb => "#0D9488",
        GrammarIssueCategory.Connector or GrammarIssueCategory.ToneModal or GrammarIssueCategory.WordOrder => "#7C3AED",
        GrammarIssueCategory.Idiomatic or GrammarIssueCategory.ChineseUsage => "#059669",
        _ => "#4F46E5"
    };
}

public enum DiffTokenKind
{
    Equal,
    Delete,
    Insert
}

public sealed record DiffToken(DiffTokenKind Kind, string Text, int HunkIndex = -1);

public sealed class DiffHunk
{
    public int Index { get; init; }
    public string OriginalText { get; init; } = string.Empty;
    public string RevisedText { get; init; } = string.Empty;
    public GrammarIssueKind Kind { get; init; }
    public GrammarIssueCategory Category { get; init; }
    public string CategoryLabel { get; init; } = string.Empty;
    public string AccentHex { get; init; } = "#2563EB";
    public string Reason { get; init; } = string.Empty;

    public string KindLabel => Kind == GrammarIssueKind.Grammar ? "语法纠错" : "地道润色";
    public string DisplayChange =>
        string.IsNullOrEmpty(OriginalText)
            ? $"＋ {RevisedText}"
            : string.IsNullOrEmpty(RevisedText)
                ? $"删除：{OriginalText}"
                : $"{OriginalText}  →  {RevisedText}";
}

public sealed class GrammarCheckResult
{
    public string OriginalText { get; init; } = string.Empty;
    public string CorrectedText { get; init; } = string.Empty;
    public bool HasChanges => !string.Equals(OriginalText, CorrectedText, StringComparison.Ordinal);
    public bool GrammarEnabled { get; init; }
    public bool PolishEnabled { get; init; }
    public List<DiffToken> DiffTokens { get; init; } = [];
    public List<DiffHunk> Hunks { get; init; } = [];
    public List<GrammarIssue> Issues { get; init; } = [];

    public int GrammarCount => Hunks.Count > 0
        ? Hunks.FindAll(h => h.Kind == GrammarIssueKind.Grammar).Count
        : Issues.FindAll(i => i.Kind == GrammarIssueKind.Grammar).Count;
    public int IdiomaticCount => Hunks.Count > 0
        ? Hunks.FindAll(h => h.Kind == GrammarIssueKind.Idiomatic).Count
        : Issues.FindAll(i => i.Kind == GrammarIssueKind.Idiomatic).Count;
    public string SummaryText
    {
        get
        {
            if (!GrammarEnabled && !PolishEnabled)
                return "请至少开启「语法纠错」或「地道润色」其中一项";
            if (!HasChanges || Hunks.Count == 0)
                return "✅ 未发现明显问题，表达已经很自然准确";
            return $"共发现 {Hunks.Count} 处改进（语法 {GrammarCount} · 润色 {IdiomaticCount}）";
        }
    }
}
