using System;
using System.Diagnostics;
using System.Text;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

/// <summary>
/// Caches whether the current input/mode resolves to dictionary mode so token streaming
/// never repeatedly invokes <see cref="HunyuanPromptEngine.IsDictionaryCandidate"/> or script detection.
/// </summary>
public sealed class DictionaryModeState
{
    private readonly Func<string, bool> _isDictionaryCandidate;
    private string _sourceText = string.Empty;
    private TranslationMode _mode;
    private bool _isCurrentDictionary;

    public DictionaryModeState(
        TranslationMode initialMode,
        string initialSourceText = "",
        Func<string, bool>? isDictionaryCandidate = null)
    {
        _isDictionaryCandidate = isDictionaryCandidate ?? HunyuanPromptEngine.IsDictionaryCandidate;
        _mode = initialMode;
        _sourceText = initialSourceText ?? string.Empty;
        _isCurrentDictionary = Compute(_mode, _sourceText);
    }

    public bool IsCurrentDictionary => _isCurrentDictionary;

    public bool UpdateSourceText(string? sourceText)
    {
        _sourceText = sourceText ?? string.Empty;
        _isCurrentDictionary = Compute(_mode, _sourceText);
        return _isCurrentDictionary;
    }

    public bool UpdateTranslationMode(TranslationMode mode)
    {
        _mode = mode;
        _isCurrentDictionary = Compute(_mode, _sourceText);
        return _isCurrentDictionary;
    }

    private bool Compute(TranslationMode mode, string sourceText) => mode switch
    {
        TranslationMode.Dictionary => true,
        TranslationMode.Translate => false,
        _ => _isDictionaryCandidate(sourceText)
    };
}

/// <summary>
/// Throttles streaming UI updates for TargetText and SpeedStats to a fixed interval
/// (default 80 ms, within the 60-100 ms target window) while guaranteeing a final flush
/// on normal completion or mid-stream cancellation.
/// </summary>
public sealed class StreamingFlushController
{
    public const int DefaultFlushIntervalMs = 80;

    private readonly StringBuilder _buffer = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly Func<long>? _elapsedMsProvider;
    private readonly int _flushIntervalMs;
    private readonly bool _isDictionary;
    private readonly Action<string> _setTargetText;
    private readonly Action<string> _setSpeedStats;

    private long _lastFlushMs;
    private bool _hasPendingFlush;
    private int _tokenCount;

    public StreamingFlushController(
        bool isDictionary,
        Action<string> setTargetText,
        Action<string> setSpeedStats,
        int flushIntervalMs = DefaultFlushIntervalMs,
        Func<long>? elapsedMsProvider = null)
    {
        if (flushIntervalMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(flushIntervalMs));

        _isDictionary = isDictionary;
        _setTargetText = setTargetText ?? throw new ArgumentNullException(nameof(setTargetText));
        _setSpeedStats = setSpeedStats ?? throw new ArgumentNullException(nameof(setSpeedStats));
        _flushIntervalMs = flushIntervalMs;
        _elapsedMsProvider = elapsedMsProvider;

        if (_elapsedMsProvider == null)
        {
            _stopwatch.Start();
        }
    }

    public int TokenCount => _tokenCount;

    private long GetElapsedMs() => _elapsedMsProvider?.Invoke() ?? _stopwatch.ElapsedMilliseconds;

    private double GetElapsedSeconds() => _elapsedMsProvider != null
        ? _elapsedMsProvider() / 1000.0
        : _stopwatch.Elapsed.TotalSeconds;

    public void AppendToken(string chunk)
    {
        _tokenCount++;
        _buffer.Append(chunk);
        _hasPendingFlush = true;

        long nowMs = GetElapsedMs();
        if (nowMs - _lastFlushMs >= _flushIntervalMs)
        {
            _lastFlushMs = nowMs;
            _hasPendingFlush = false;
            _setTargetText(_buffer.ToString());

            double elapsed = GetElapsedSeconds();
            if (elapsed > 0.05)
            {
                double speed = _tokenCount / elapsed;
                string speedPrefix = _isDictionary ? "📖 词典解析" : "⚡";
                _setSpeedStats($"{speedPrefix} {speed:F1} 字/秒 · 耗时 {elapsed:F2}s");
            }
        }
    }

    public string Complete()
    {
        if (_elapsedMsProvider == null)
        {
            _stopwatch.Stop();
        }

        string fullText = _buffer.ToString();
        if (_hasPendingFlush)
        {
            _hasPendingFlush = false;
            _setTargetText(fullText);
        }

        double totalSec = GetElapsedSeconds();
        double finalSpeed = totalSec > 0 ? _tokenCount / totalSec : 0;
        string finishPrefix = _isDictionary ? "📖 词典解析完成" : "⚡ 翻译完成";
        _setSpeedStats($"{finishPrefix} · {finalSpeed:F1} 字/秒 · 共 {_tokenCount} 字 · 耗时 {totalSec:F2}s");
        return fullText;
    }

    public void FlushPendingOnCancel()
    {
        if (_hasPendingFlush)
        {
            _hasPendingFlush = false;
            _setTargetText(_buffer.ToString());
        }
    }
}

public enum MarkdownRenderAction
{
    None,
    Placeholder,
    StartPlainTextStream,
    AppendPlainTextDelta,
    RefreshPlainTextStyleOnly,
    RenderFullMarkdown
}

/// <summary>
/// Coordinates dictionary output rendering between incremental plain-text appends during active streaming
/// and a single full Markdown parse when streaming completes or when displaying static/history content.
/// </summary>
public sealed class MarkdownStreamingRenderCoordinator
{
    private bool _isStreamingPlainText;
    private string _streamedText = string.Empty;

    public bool IsStreamingPlainText => _isStreamingPlainText;
    public int StreamedLength => _streamedText.Length;

    public void Reset()
    {
        _isStreamingPlainText = false;
        _streamedText = string.Empty;
    }

    public MarkdownRenderAction Update(
        bool isCurrentDictionary,
        bool isTranslating,
        string? targetText,
        bool isStreamingDocumentAttached,
        Action renderPlaceholder,
        Action<string> startPlainTextStream,
        Action<string> appendPlainTextDelta,
        Action refreshPlainTextStyle,
        Action<string> renderFullMarkdown)
    {
        if (!isCurrentDictionary)
        {
            Reset();
            return MarkdownRenderAction.None;
        }

        string text = targetText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            Reset();
            renderPlaceholder();
            return MarkdownRenderAction.Placeholder;
        }

        if (isTranslating)
        {
            if (!_isStreamingPlainText ||
                !isStreamingDocumentAttached ||
                text.Length < _streamedText.Length ||
                !text.StartsWith(_streamedText, StringComparison.Ordinal))
            {
                _isStreamingPlainText = true;
                _streamedText = text;
                startPlainTextStream(text);
                return MarkdownRenderAction.StartPlainTextStream;
            }

            refreshPlainTextStyle();
            if (text.Length > _streamedText.Length)
            {
                string delta = text[_streamedText.Length..];
                _streamedText = text;
                appendPlainTextDelta(delta);
                return MarkdownRenderAction.AppendPlainTextDelta;
            }

            return MarkdownRenderAction.RefreshPlainTextStyleOnly;
        }

        Reset();
        renderFullMarkdown(text);
        return MarkdownRenderAction.RenderFullMarkdown;
    }
}
