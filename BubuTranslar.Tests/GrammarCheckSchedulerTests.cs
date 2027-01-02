using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BubuTranslar.Models;
using BubuTranslar.Services;
using Xunit;

namespace BubuTranslar.Tests;

public class GrammarCheckSchedulerTests
{
    [Fact]
    public async Task RapidConsecutiveUpdatesOnlyPublishFinalResultOffCallingThread()
    {
        int uiThreadId = -1;
        var analyzerThreadIds = new ConcurrentBag<(int ThreadId, bool IsThreadPool)>();
        var published = new ConcurrentQueue<GrammarCheckRunOutcome>();
        var finalPublished = new TaskCompletionSource<GrammarCheckRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scheduler = new GrammarCheckScheduler(
            publishToUi: action => action(),
            debounceDelay: TimeSpan.FromMilliseconds(160),
            analyzer: (text, grammar, polish, ct) =>
            {
                analyzerThreadIds.Add((Environment.CurrentManagedThreadId, Thread.CurrentThread.IsThreadPoolThread));
                return GrammarCheckService.Analyze(text, grammar, polish, ct);
            });

        string baseDoc = GrammarCheckEquivalenceTests.BuildSampleDocument(5000);
        const int keystrokes = 15;
        string finalText = string.Empty;

        // Simulate a dedicated WPF UI thread (non-ThreadPool thread) dispatching rapid keystrokes
        var uiThreadDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            uiThreadId = Environment.CurrentManagedThreadId;
            for (int i = 0; i < keystrokes; i++)
            {
                string currentText = baseDoc + $" edit_{i} teh";
                finalText = currentText;
                scheduler.Schedule(
                    currentText,
                    enableGrammar: true,
                    enablePolish: false,
                    useModelPolish: false,
                    debounce: true,
                    immediatePolish: false,
                    onPublished: outcome =>
                    {
                        published.Enqueue(outcome);
                        if (outcome.OriginalText == finalText)
                        {
                            finalPublished.TrySetResult(outcome);
                        }
                    });
                Thread.Sleep(10);
            }
            uiThreadDone.TrySetResult();
        })
        {
            IsBackground = true
        };
        uiThread.Start();
        await uiThreadDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var winner = await finalPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(250);

        Assert.Single(published);
        Assert.Equal(finalText, winner.OriginalText);
        Assert.EndsWith($" edit_{keystrokes - 1} the", winner.Result.CorrectedText);
        Assert.NotEmpty(analyzerThreadIds);
        Assert.All(analyzerThreadIds, info =>
        {
            Assert.NotEqual(uiThreadId, info.ThreadId);
            Assert.True(info.IsThreadPool);
        });
    }

    [Fact]
    public async Task InFlightAnalysisIsCancelledAndStaleResultIsNeverPublished()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPublished = new TaskCompletionSource<GrammarCheckRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishedTexts = new ConcurrentQueue<string>();

        using var scheduler = new GrammarCheckScheduler(
            publishToUi: action => action(),
            debounceDelay: TimeSpan.FromMilliseconds(30),
            analyzer: (text, grammar, polish, ct) =>
            {
                if (text == "first teh")
                {
                    firstStarted.TrySetResult();
                    try
                    {
                        Task.Delay(TimeSpan.FromSeconds(5), ct).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        firstCancelled.TrySetResult();
                        throw;
                    }
                }
                return GrammarCheckService.Analyze(text, grammar, polish, ct);
            });

        scheduler.Schedule("first teh", true, false, false, debounce: false, immediatePolish: false,
            outcome => publishedTexts.Enqueue(outcome.OriginalText));

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        scheduler.Schedule("second teh", true, false, false, debounce: true, immediatePolish: false,
            outcome =>
            {
                publishedTexts.Enqueue(outcome.OriginalText);
                secondPublished.TrySetResult(outcome);
            });

        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var outcome = await secondPublished.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("second teh", outcome.OriginalText);
        Assert.Equal("Second the", outcome.Result.CorrectedText);
        Assert.Equal(["second teh"], publishedTexts.ToArray());
    }

    [Fact]
    public async Task ModelPolishReadyRunsGrammarRulesOnlyOncePerSettledEdit()
    {
        var calls = new ConcurrentBag<(bool EnableGrammar, bool EnablePolish)>();
        var published = new TaskCompletionSource<GrammarCheckRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scheduler = new GrammarCheckScheduler(
            publishToUi: action => action(),
            debounceDelay: TimeSpan.FromMilliseconds(40),
            analyzer: (text, grammar, polish, ct) =>
            {
                calls.Add((grammar, polish));
                return GrammarCheckService.Analyze(text, grammar, polish, ct);
            });

        scheduler.Schedule(
            "Teh quick brown fox in order to make a decision.",
            enableGrammar: true,
            enablePolish: true,
            useModelPolish: true,
            debounce: true,
            immediatePolish: false,
            outcome => published.TrySetResult(outcome));

        var result = await published.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(calls);
        var call = Assert.Single(calls);
        Assert.True(call.EnableGrammar);
        Assert.False(call.EnablePolish);
        Assert.True(result.UseModelPolish);
        Assert.StartsWith("The quick brown fox", result.Result.CorrectedText);
    }

    [Fact]
    public void Scheduling5000CharDocumentReturnsUnder2MsOnCallerThread()
    {
        string doc5000 = GrammarCheckEquivalenceTests.BuildSampleDocument(5000);
        using var scheduler = new GrammarCheckScheduler(
            publishToUi: action => action(),
            debounceDelay: TimeSpan.FromMilliseconds(200));

        // Warmup scheduler path
        scheduler.Schedule("warmup", true, true, false, debounce: true, immediatePolish: false, _ => { });
        scheduler.Cancel();

        var sw = Stopwatch.StartNew();
        scheduler.Schedule(doc5000, true, true, false, debounce: true, immediatePolish: false, _ => { });
        sw.Stop();
        scheduler.Cancel();

        Assert.True(sw.Elapsed.TotalMilliseconds < 2.0,
            $"Expected caller-thread Schedule time < 2 ms, actual: {sw.Elapsed.TotalMilliseconds:F3} ms");
    }
}
