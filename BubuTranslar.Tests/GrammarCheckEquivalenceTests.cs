using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using BubuTranslar.Models;
using BubuTranslar.Services;
using Xunit;

namespace BubuTranslar.Tests;

public class GrammarCheckEquivalenceTests
{
    internal static readonly (string Name, string Text, bool Grammar, bool Polish)[] EquivalenceCases =
    [
        (
            "TyposAndContractions",
            "Teh quick brown fox recieved alot of mesage becuase it dont know taht weve been waiting untill tommorow. Im sure theyre commiting to a seperate enviroment.",
            true,
            false
        ),
        (
            "LeadingCaseAndUpperCase",
            "Teh goverment definately acheive great sucess. Recieve teh documnet! Dont forget Wensday in Febuary. Im ready and Ive finished.",
            true,
            false
        ),
        (
            "ProtectedSpans",
            "Check `teh dont recieve` and https://example.com/teh/dont/recieve or www.teh-dont.org/recieve and email teh.dont@recieve.com and path C:\\teh\\dont\\recieve.txt while fixing teh actual dont recieve outside.",
            true,
            true
        ),
        (
            "WordBoundaryEdgeCases",
            "teh_var foo_teh teh123 123teh teh中文 中文teh teh's teh-based (teh) \"dont\"! Cant't cant? im_here im.",
            true,
            false
        ),
        (
            "ConfusablesAndGrammar",
            "Your welcome to loose more then their going to expect. Its a good idea that he should of went to school yesterday, and she don't likes apples.",
            true,
            false
        ),
        (
            "IdiomaticPolishAndGrammar",
            "In order to make a decision, we need to take into consideration teh fact taht at this point in time it is very important to utilize a large number of tools due to the fact that we dont have enough time.",
            true,
            true
        ),
        (
            "PolishOnly",
            "In order to make a decision, at this point in time we should utilize a large number of resources due to the fact that it is very important.",
            false,
            true
        ),
        (
            "ChineseAndEnglishMixed",
            "这个方案非常的好，我们应该在 Febuary 之前完成 teh 报告，因为 dont 拖延是很重要的。请访问 https://teh.example.com/dont 查看详情。",
            true,
            true
        ),
        (
            "MultiParagraphEssay",
            BuildSampleDocument(1500),
            true,
            true
        )
    ];

    internal static string BuildSampleDocument(int targetChars)
    {
        const string paragraph =
            "Teh modern software enviroment requires careful attention to grammer and clear comunication. " +
            "Many teams dont realize taht recieveing feedback early helps them acheive a seperate, more reliable architecture. " +
            "In order to make a decision at this point in time, engineers should take into consideration teh performance impact. " +
            "For details see https://docs.example.com/teh/dont/guide or `teh_code_snippet` or C:\\Users\\dev\\teh\\report.md and contact dev.teh@example.com. " +
            "Alot of developers beleive theyre ready untill tommorow, but im sure weve seen how neccessary it is to test definately every edge case. " +
            "Your welcome to review teh documnet before Wensday in Febuary so we dont loose track of our goals.\n\n";

        var sb = new StringBuilder(targetChars + paragraph.Length);
        while (sb.Length < targetChars)
        {
            sb.Append(paragraph);
        }
        return sb.ToString(0, targetChars);
    }

    private sealed record HunkSnapshot(
        int Index,
        string OriginalText,
        string RevisedText,
        GrammarIssueKind Kind,
        GrammarIssueCategory Category,
        string CategoryLabel,
        string AccentHex,
        string Reason);

    private sealed record IssueSnapshot(
        GrammarIssueKind Kind,
        GrammarIssueCategory Category,
        string Original,
        string Replacement,
        string Reason,
        int Length);

    private sealed record CaseSnapshot(
        string Name,
        string CorrectedText,
        List<HunkSnapshot> Hunks,
        List<IssueSnapshot> Issues,
        string ApplyFirstHunkText,
        string DismissFirstHunkCorrectedText,
        string MergedBackTranslationText);

    [Fact]
    public void MatchesBaselineSnapshotIdenticallyWhenAvailable()
    {
        const string snapshotPath = "/tmp/baseline_snapshot.json";
        if (!File.Exists(snapshotPath))
            return;

        var baseline = JsonSerializer.Deserialize<List<CaseSnapshot>>(File.ReadAllText(snapshotPath))!;
        Assert.Equal(EquivalenceCases.Length, baseline.Count);

        for (int idx = 0; idx < EquivalenceCases.Length; idx++)
        {
            var (name, text, grammar, polish) = EquivalenceCases[idx];
            var expected = baseline[idx];
            Assert.Equal(name, expected.Name);

            var actual = GrammarCheckService.Analyze(text, grammar, polish);
            Assert.Equal(expected.CorrectedText, actual.CorrectedText);

            var actualHunks = actual.Hunks
                .Select(h => new HunkSnapshot(h.Index, h.OriginalText, h.RevisedText, h.Kind, h.Category, h.CategoryLabel, h.AccentHex, h.Reason))
                .ToList();
            Assert.Equal(expected.Hunks, actualHunks);

            // Issues set (Kind, Category, Original, Replacement, Reason, Length) must match identically
            var expectedIssues = expected.Issues
                .OrderBy(i => i.Kind).ThenBy(i => i.Category).ThenBy(i => i.Original, StringComparer.Ordinal).ThenBy(i => i.Replacement, StringComparer.Ordinal).ThenBy(i => i.Reason, StringComparer.Ordinal)
                .ToList();
            var actualIssues = actual.Issues
                .Select(i => new IssueSnapshot(i.Kind, i.Category, i.Original, i.Replacement, i.Reason, i.Length))
                .OrderBy(i => i.Kind).ThenBy(i => i.Category).ThenBy(i => i.Original, StringComparer.Ordinal).ThenBy(i => i.Replacement, StringComparer.Ordinal).ThenBy(i => i.Reason, StringComparer.Ordinal)
                .ToList();
            Assert.Equal(expectedIssues, actualIssues);

            string applyFirst = actual.Hunks.Count > 0 ? GrammarCheckService.ApplySingleHunk(actual, 0) : actual.OriginalText;
            string dismissFirst = actual.Hunks.Count > 0 ? GrammarCheckService.DismissSingleHunk(actual, 0).CorrectedText : actual.CorrectedText;
            string merged = GrammarCheckService.MergeWithBackTranslation(text, actual, actual.CorrectedText + " Indeed.").CorrectedText;

            Assert.Equal(expected.ApplyFirstHunkText, applyFirst);
            Assert.Equal(expected.DismissFirstHunkCorrectedText, dismissFirst);
            Assert.Equal(expected.MergedBackTranslationText, merged);
        }
    }

    [Fact]
    public void PreservesProtectedSpansAndFixesOutsideText()
    {
        const string input =
            "Check `teh dont recieve` and https://example.com/teh/dont/recieve or www.teh-dont.org/recieve " +
            "and email teh.dont@recieve.com and path C:\\teh\\dont\\recieve.txt while fixing teh actual dont recieve outside.";

        var result = GrammarCheckService.Analyze(input, enableGrammar: true, enablePolish: false);

        Assert.Contains("`teh dont recieve`", result.CorrectedText);
        Assert.Contains("https://example.com/teh/dont/recieve", result.CorrectedText);
        Assert.Contains("www.teh-dont.org/recieve", result.CorrectedText);
        Assert.Contains("teh.dont@recieve.com", result.CorrectedText);
        Assert.Contains(@"C:\teh\dont\recieve.txt", result.CorrectedText);
        Assert.EndsWith("while fixing the actual don't receive outside.", result.CorrectedText);
    }

    [Fact]
    public void PreservesLeadingCaseAndWordBoundaries()
    {
        const string input = "Teh goverment dont forget Wensday in Febuary, teh_var teh123 teh中文 teh's (teh) im.";
        var result = GrammarCheckService.Analyze(input, enableGrammar: true, enablePolish: false);

        Assert.Equal("The government don't forget Wednesday in February, teh_var teh123 teh中文 the's (the) I'm.", result.CorrectedText);
        Assert.All(result.Issues, issue =>
        {
            Assert.Equal(GrammarIssueKind.Grammar, issue.Kind);
            Assert.Equal(GrammarIssueCategory.Spelling, issue.Category);
            Assert.True(issue.StartIndex >= 0);
            Assert.Equal(issue.Original.Length, issue.Length);
        });
    }

    [Fact]
    public void ApplyIdiomaticPolishMatchesFullAnalyze()
    {
        string doc = BuildSampleDocument(1500);
        var full = GrammarCheckService.Analyze(doc, enableGrammar: true, enablePolish: true);
        var grammarOnly = GrammarCheckService.Analyze(doc, enableGrammar: true, enablePolish: false);
        var overlaid = GrammarCheckService.ApplyIdiomaticPolish(grammarOnly);

        Assert.Equal(full.CorrectedText, overlaid.CorrectedText);
        Assert.Equal(full.Hunks.Count, overlaid.Hunks.Count);
        for (int i = 0; i < full.Hunks.Count; i++)
        {
            Assert.Equal(full.Hunks[i].OriginalText, overlaid.Hunks[i].OriginalText);
            Assert.Equal(full.Hunks[i].RevisedText, overlaid.Hunks[i].RevisedText);
            Assert.Equal(full.Hunks[i].Kind, overlaid.Hunks[i].Kind);
            Assert.Equal(full.Hunks[i].Category, overlaid.Hunks[i].Category);
            Assert.Equal(full.Hunks[i].Reason, overlaid.Hunks[i].Reason);
        }
    }

    [Fact]
    public void AnalyzeRespectsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            GrammarCheckService.Analyze(BuildSampleDocument(5000), true, true, cts.Token));
    }
}
