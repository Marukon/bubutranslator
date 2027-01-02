using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

public readonly record struct GrammarCheckRunOutcome(
    long JobId,
    string OriginalText,
    GrammarCheckResult Result,
    double ElapsedMilliseconds,
    bool UseModelPolish,
    bool ImmediatePolish);

/// <summary>
/// 防抖且在后台线程池执行本地语法分析的调度器。
/// 保证快速连续输入时取消过期任务，并通过单调递增 JobId 防止陈旧结果覆盖 UI。
/// </summary>
public sealed class GrammarCheckScheduler : IDisposable
{
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(200);

    private readonly TimeSpan _debounceDelay;
    private readonly Action<Action> _publishToUi;
    private readonly Func<string, bool, bool, CancellationToken, GrammarCheckResult> _analyzer;
    private readonly object _gate = new();

    private CancellationTokenSource? _activeCts;
    private long _activeJobId;
    private bool _disposed;

    public GrammarCheckScheduler(
        Action<Action> publishToUi,
        TimeSpan? debounceDelay = null,
        Func<string, bool, bool, CancellationToken, GrammarCheckResult>? analyzer = null)
    {
        _publishToUi = publishToUi ?? throw new ArgumentNullException(nameof(publishToUi));
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        _analyzer = analyzer ?? GrammarCheckService.Analyze;
    }

    public long CurrentJobId => Interlocked.Read(ref _activeJobId);

    public bool IsCurrentJob(long jobId) => !_disposed && Interlocked.Read(ref _activeJobId) == jobId;

    public long Cancel()
    {
        CancellationTokenSource? previous;
        long nextJobId;
        lock (_gate)
        {
            nextJobId = Interlocked.Increment(ref _activeJobId);
            previous = _activeCts;
            _activeCts = null;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        return nextJobId;
    }

    public long Schedule(
        string originalText,
        bool enableGrammar,
        bool enablePolish,
        bool useModelPolish,
        bool debounce,
        bool immediatePolish,
        Action<GrammarCheckRunOutcome> onPublished)
    {
        ArgumentNullException.ThrowIfNull(onPublished);

        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        long jobId;
        CancellationToken ct;

        lock (_gate)
        {
            if (_disposed)
                return Interlocked.Read(ref _activeJobId);

            jobId = Interlocked.Increment(ref _activeJobId);
            previous = _activeCts;
            cts = new CancellationTokenSource();
            _activeCts = cts;
            ct = cts.Token;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }

        // 若启用混元模型深度润色，本地仅执行一次语法规则扫描，避免重复扫描 GrammarRules
        bool runLocalPolish = enablePolish && !useModelPolish;

        _ = Task.Run(async () =>
        {
            try
            {
                if (debounce && _debounceDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_debounceDelay, ct).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested || !IsCurrentJob(jobId))
                    return;

                var sw = Stopwatch.StartNew();
                var result = _analyzer(originalText, enableGrammar, runLocalPolish, ct);
                sw.Stop();

                if (ct.IsCancellationRequested || !IsCurrentJob(jobId))
                    return;

                var outcome = new GrammarCheckRunOutcome(
                    jobId,
                    originalText,
                    result,
                    sw.Elapsed.TotalMilliseconds,
                    useModelPolish,
                    immediatePolish);

                _publishToUi(() =>
                {
                    if (ct.IsCancellationRequested || !IsCurrentJob(jobId))
                        return;

                    onPublished(outcome);
                });
            }
            catch (OperationCanceledException)
            {
                // 被新输入抢占取消，静默退出
            }
            catch
            {
                // 避免后台任务未观察异常导致进程崩溃
            }
        });

        return jobId;
    }

    public void Dispose()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _activeJobId);
            previous = _activeCts;
            _activeCts = null;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }
}
