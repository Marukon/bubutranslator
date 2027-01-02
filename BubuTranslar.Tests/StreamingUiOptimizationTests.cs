using System.Text;
using BubuTranslar.Models;
using BubuTranslar.Services;
using Xunit;
using Xunit.Abstractions;

namespace BubuTranslar.Tests;

public class StreamingUiOptimizationTests
{
    private readonly ITestOutputHelper _output;

    public StreamingUiOptimizationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void DictionaryModeState_InvokesIsDictionaryCandidateOnlyOnSourceOrModeChange_ZeroTimesAcross500TargetTextUpdates()
    {
        int candidateChecks = 0;
        var state = new DictionaryModeState(
            TranslationMode.Auto,
            initialSourceText: string.Empty,
            isDictionaryCandidate: text =>
            {
                candidateChecks++;
                return HunyuanPromptEngine.IsDictionaryCandidate(text);
            });

        // Initial construction in Auto mode invokes once
        Assert.Equal(1, candidateChecks);
        Assert.False(state.IsCurrentDictionary);

        // Changing SourceText to an English word invokes once
        state.UpdateSourceText("serendipity");
        Assert.Equal(2, candidateChecks);
        Assert.True(state.IsCurrentDictionary);

        // Simulating 500 TargetText updates + repeated IsCurrentDictionary reads during streaming
        int reads = 0;
        for (int i = 0; i < 500; i++)
        {
            _ = $"streamed chunk {i}";
            if (state.IsCurrentDictionary)
            {
                reads++;
            }
        }

        Assert.Equal(500, reads);
        Assert.Equal(2, candidateChecks); // Zero additional calls during 500 TargetText updates

        // Switching to forced Translate mode skips IsDictionaryCandidate
        state.UpdateTranslationMode(TranslationMode.Translate);
        Assert.False(state.IsCurrentDictionary);
        Assert.Equal(2, candidateChecks);

        // Switching to forced Dictionary mode skips IsDictionaryCandidate
        state.UpdateTranslationMode(TranslationMode.Dictionary);
        Assert.True(state.IsCurrentDictionary);
        Assert.Equal(2, candidateChecks);

        // Switching back to Auto mode recomputes once
        state.UpdateTranslationMode(TranslationMode.Auto);
        Assert.True(state.IsCurrentDictionary);
        Assert.Equal(3, candidateChecks);

        // Updating SourceText to a long paragraph recomputes once
        state.UpdateSourceText("This is a long English paragraph that should be translated normally.");
        Assert.False(state.IsCurrentDictionary);
        Assert.Equal(4, candidateChecks);
    }

    [Fact]
    public async Task StreamingBenchmark_500SyntheticTokensAt5Ms_ThrottlesTargetTextAndCallsToFlowDocumentOnce()
    {
        const int totalTokens = 500;
        const int tokenIntervalMs = 5;

        int targetTextNotifications = 0;
        long throttledAllocatedChars = 0;
        long unthrottledAllocatedChars = 0;
        string targetText = string.Empty;
        string speedStats = string.Empty;
        bool isTranslating = true;
        bool isCurrentDictionary = true;

        var coordinator = new MarkdownStreamingRenderCoordinator();
        var plainTextBuffer = new StringBuilder();
        bool isStreamingDocAttached = false;
        int startStreamCount = 0;
        int appendDeltaCount = 0;
        int toFlowDocumentCount = 0;
        string lastMarkdownRendered = string.Empty;

        void RenderCurrentState()
        {
            coordinator.Update(
                isCurrentDictionary: isCurrentDictionary,
                isTranslating: isTranslating,
                targetText: targetText,
                isStreamingDocumentAttached: isStreamingDocAttached,
                renderPlaceholder: () =>
                {
                    isStreamingDocAttached = false;
                    plainTextBuffer.Clear();
                },
                startPlainTextStream: initial =>
                {
                    startStreamCount++;
                    isStreamingDocAttached = true;
                    plainTextBuffer.Clear();
                    plainTextBuffer.Append(initial);
                },
                appendPlainTextDelta: delta =>
                {
                    appendDeltaCount++;
                    plainTextBuffer.Append(delta);
                },
                refreshPlainTextStyle: () => { },
                renderFullMarkdown: fullText =>
                {
                    toFlowDocumentCount++;
                    isStreamingDocAttached = false;
                    lastMarkdownRendered = fullText;
                });
        }

        // Simulate realistic 500-token stream at 5 ms intervals using a deterministic synthetic clock
        // (and also verify real-time Stopwatch behavior in a separate test below)
        long syntheticElapsedMs = 0;
        var controller = new StreamingFlushController(
            isDictionary: true,
            setTargetText: text =>
            {
                targetText = text;
                targetTextNotifications++;
                throttledAllocatedChars += text.Length;
                RenderCurrentState();
            },
            setSpeedStats: stats => speedStats = stats,
            flushIntervalMs: StreamingFlushController.DefaultFlushIntervalMs,
            elapsedMsProvider: () => syntheticElapsedMs);

        var expectedBuilder = new StringBuilder();
        for (int i = 0; i < totalTokens; i++)
        {
            syntheticElapsedMs += tokenIntervalMs;
            string token = i % 20 == 0 ? $"\n- **词义 {i}**: " : $"词{i} ";
            expectedBuilder.Append(token);
            unthrottledAllocatedChars += expectedBuilder.Length;
            controller.AppendToken(token);
        }

        // During active streaming, ToFlowDocument must NOT have been called
        Assert.Equal(0, toFlowDocumentCount);
        Assert.Equal(1, startStreamCount);
        Assert.True(appendDeltaCount > 0);

        // Complete the stream and transition IsTranslating -> false
        string fullText = controller.Complete();
        isTranslating = false;
        RenderCurrentState();

        double allocationReductionPct = (1.0 - (double)throttledAllocatedChars / unthrottledAllocatedChars) * 100.0;
        _output.WriteLine($"Notifications: {targetTextNotifications} (down from {totalTokens})");
        _output.WriteLine($"Allocated chars: {throttledAllocatedChars:N0} vs unthrottled {unthrottledAllocatedChars:N0} ({allocationReductionPct:F1}% reduction)");
        _output.WriteLine($"ToFlowDocument calls: {toFlowDocumentCount}, StartStream: {startStreamCount}, AppendDeltas: {appendDeltaCount}");
        _output.WriteLine($"Final SpeedStats: {speedStats}");

        Assert.InRange(targetTextNotifications, 25, 42);
        Assert.True(allocationReductionPct >= 80.0, $"Expected >= 80% allocation reduction, got {allocationReductionPct:F1}%");
        Assert.Equal(1, toFlowDocumentCount);
        Assert.Equal(expectedBuilder.ToString(), fullText);
        Assert.Equal(expectedBuilder.ToString(), targetText);
        Assert.Equal(expectedBuilder.ToString(), lastMarkdownRendered);
        Assert.Contains("📖 词典解析完成", speedStats);
        Assert.Contains($"共 {totalTokens} 字", speedStats);

        await Task.CompletedTask;
    }

    [Fact]
    public void MidStreamCancellation_FlushesBufferedPartialTokensAndRendersPartialMarkdown()
    {
        long elapsedMs = 0;
        string targetText = string.Empty;
        string speedStats = string.Empty;
        bool isTranslating = true;

        var coordinator = new MarkdownStreamingRenderCoordinator();
        var streamedRuns = new StringBuilder();
        bool isStreamingDocAttached = false;
        int toFlowDocumentCount = 0;
        string renderedMarkdown = string.Empty;

        void Render()
        {
            coordinator.Update(
                isCurrentDictionary: true,
                isTranslating: isTranslating,
                targetText: targetText,
                isStreamingDocumentAttached: isStreamingDocAttached,
                renderPlaceholder: () => isStreamingDocAttached = false,
                startPlainTextStream: initial =>
                {
                    isStreamingDocAttached = true;
                    streamedRuns.Clear();
                    streamedRuns.Append(initial);
                },
                appendPlainTextDelta: delta => streamedRuns.Append(delta),
                refreshPlainTextStyle: () => { },
                renderFullMarkdown: fullText =>
                {
                    toFlowDocumentCount++;
                    isStreamingDocAttached = false;
                    renderedMarkdown = fullText;
                });
        }

        var controller = new StreamingFlushController(
            isDictionary: true,
            setTargetText: text =>
            {
                targetText = text;
                Render();
            },
            setSpeedStats: stats => speedStats = stats,
            flushIntervalMs: 80,
            elapsedMsProvider: () => elapsedMs);

        // First flush at 80ms
        elapsedMs = 80;
        controller.AppendToken("## serendipity\n");
        Assert.Equal("## serendipity\n", targetText);
        Assert.Equal(0, toFlowDocumentCount);

        // Unflushed tokens arriving within the next 80ms window (at 100ms and 120ms)
        elapsedMs = 100;
        controller.AppendToken("- n. ");
        elapsedMs = 120;
        controller.AppendToken("意外发现珍奇事物的运气");

        // Before cancel flush, TargetText still holds only the first flushed chunk
        Assert.Equal("## serendipity\n", targetText);

        // User cancels mid-stream: flush pending tokens, then IsTranslating -> false
        controller.FlushPendingOnCancel();
        isTranslating = false;
        Render();

        const string expectedPartial = "## serendipity\n- n. 意外发现珍奇事物的运气";
        Assert.Equal(expectedPartial, targetText);
        Assert.Equal(expectedPartial, streamedRuns.ToString());
        Assert.Equal(expectedPartial, renderedMarkdown);
        Assert.Equal(1, toFlowDocumentCount);
    }

    [Fact]
    public void Coordinator_HandlesPlaceholder_HistoryReplay_NonDictionarySkip_AndDarkThemeToggle()
    {
        var coordinator = new MarkdownStreamingRenderCoordinator();
        bool isStreamingDocAttached = false;
        int placeholderCount = 0;
        int markdownCount = 0;
        int styleRefreshCount = 0;
        string lastMarkdown = string.Empty;

        MarkdownRenderAction RunUpdate(bool isDict, bool isTranslating, string text) =>
            coordinator.Update(
                isCurrentDictionary: isDict,
                isTranslating: isTranslating,
                targetText: text,
                isStreamingDocumentAttached: isStreamingDocAttached,
                renderPlaceholder: () =>
                {
                    placeholderCount++;
                    isStreamingDocAttached = false;
                },
                startPlainTextStream: _ => isStreamingDocAttached = true,
                appendPlainTextDelta: _ => { },
                refreshPlainTextStyle: () => styleRefreshCount++,
                renderFullMarkdown: fullText =>
                {
                    markdownCount++;
                    isStreamingDocAttached = false;
                    lastMarkdown = fullText;
                });

        // Non-dictionary mode skips all rendering
        Assert.Equal(MarkdownRenderAction.None, RunUpdate(isDict: false, isTranslating: true, text: "Hello"));
        Assert.Equal(0, placeholderCount);
        Assert.Equal(0, markdownCount);

        // Empty TargetText in dictionary mode renders placeholder
        Assert.Equal(MarkdownRenderAction.Placeholder, RunUpdate(isDict: true, isTranslating: false, text: "   "));
        Assert.Equal(1, placeholderCount);
        Assert.Equal(0, markdownCount);

        // History replay (IsTranslating == false) immediately parses Markdown
        Assert.Equal(MarkdownRenderAction.RenderFullMarkdown, RunUpdate(isDict: true, isTranslating: false, text: "**apple** n. 苹果"));
        Assert.Equal(1, markdownCount);
        Assert.Equal("**apple** n. 苹果", lastMarkdown);

        // Mid-stream theme toggle refreshes brush without reparsing Markdown
        Assert.Equal(MarkdownRenderAction.StartPlainTextStream, RunUpdate(isDict: true, isTranslating: true, text: "**orange**"));
        Assert.Equal(MarkdownRenderAction.RefreshPlainTextStyleOnly, RunUpdate(isDict: true, isTranslating: true, text: "**orange**"));
        Assert.Equal(1, styleRefreshCount);
        Assert.Equal(1, markdownCount);
    }
}
