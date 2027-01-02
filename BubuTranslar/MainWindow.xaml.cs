using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using BubuTranslar.Models;
using BubuTranslar.Services;
using BubuTranslar.ViewModels;
using Wpf.Ui.Controls;

namespace BubuTranslar;

public partial class MainWindow : FluentWindow
{
    private MainViewModel? ViewModel => DataContext as MainViewModel;
    private string _currentSelectedText = string.Empty;
    private readonly MarkdownStreamingRenderCoordinator _markdownCoordinator = new();
    private FlowDocument? _streamingDocument;
    private Paragraph? _streamingParagraph;
    private int _markdownUpdatePending;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            await ViewModel.InitializeAsync();
            UpdateGrammarDiffDocument();
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        ViewModel?.Shutdown();
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel == null) return;

        if (ViewModel.IsStickyNoteOpen)
        {
            if (e.Key == Key.Escape)
            {
                ViewModel.IsStickyNoteOpen = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Left && ViewModel.CanPrevHunk)
            {
                ViewModel.NavigateHunk(-1);
                e.Handled = true;
            }
            else if (e.Key == Key.Right && ViewModel.CanNextHunk)
            {
                ViewModel.NavigateHunk(1);
                e.Handled = true;
            }
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TargetText) ||
            e.PropertyName == nameof(MainViewModel.IsCurrentDictionary))
        {
            if (ViewModel?.IsCurrentDictionary == true)
            {
                ScheduleMarkdownUpdate();
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsTranslating))
        {
            if (ViewModel?.IsCurrentDictionary == true && !ViewModel.IsTranslating)
            {
                ScheduleMarkdownUpdate();
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsDarkTheme))
        {
            if (ViewModel?.IsCurrentDictionary == true)
            {
                ScheduleMarkdownUpdate();
            }
            Dispatcher.InvokeAsync(UpdateGrammarDiffDocument);
        }
        else if (e.PropertyName == nameof(MainViewModel.GrammarResult) ||
                 e.PropertyName == nameof(MainViewModel.IsGrammarPolishing))
        {
            Dispatcher.InvokeAsync(UpdateGrammarDiffDocument);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsStickyNoteOpen) && ViewModel?.IsStickyNoteOpen == true)
        {
            Dispatcher.InvokeAsync(() => PositionStickyNote(null));
        }
    }

    private void ScheduleMarkdownUpdate()
    {
        if (Interlocked.Exchange(ref _markdownUpdatePending, 1) != 0)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _markdownUpdatePending, 0);
            UpdateMarkdownDocument();
        });
    }

    private void ResetStreamingDocumentReferences()
    {
        _streamingDocument = null;
        _streamingParagraph = null;
    }

    private void UpdateMarkdownDocument()
    {
        if (ViewModel == null) return;

        if (!ViewModel.IsCurrentDictionary)
        {
            _markdownCoordinator.Reset();
            ResetStreamingDocumentReferences();
            return;
        }

        var primaryBrush = TryFindResource("TextPrimaryBrush") as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B"));
        var mutedBrush = TryFindResource("TextMutedBrush") as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#94A3B8"));
        var appFont = (FontFamily)FindResource("AppFont");

        bool isStreamingDocAttached = _streamingDocument != null &&
                                      _streamingParagraph != null &&
                                      ReferenceEquals(DictRichTextBox.Document, _streamingDocument);

        _markdownCoordinator.Update(
            isCurrentDictionary: true,
            isTranslating: ViewModel.IsTranslating,
            targetText: ViewModel.TargetText,
            isStreamingDocumentAttached: isStreamingDocAttached,
            renderPlaceholder: () =>
            {
                ResetStreamingDocumentReferences();
                var emptyDoc = new FlowDocument(new Paragraph(new Run("词典解析结果将通过混元大模型实时流式呈现...")
                {
                    Foreground = mutedBrush
                }))
                {
                    FontFamily = appFont,
                    FontSize = 15,
                    PagePadding = new Thickness(4)
                };
                DictRichTextBox.Document = emptyDoc;
            },
            startPlainTextStream: initialText =>
            {
                var paragraph = new Paragraph
                {
                    Foreground = primaryBrush
                };
                paragraph.Inlines.Add(new Run(initialText));

                var streamingDoc = new FlowDocument(paragraph)
                {
                    FontFamily = appFont,
                    FontSize = 15,
                    PagePadding = new Thickness(4),
                    Foreground = primaryBrush
                };

                _streamingParagraph = paragraph;
                _streamingDocument = streamingDoc;
                DictRichTextBox.Document = streamingDoc;
            },
            appendPlainTextDelta: delta =>
            {
                _streamingParagraph?.Inlines.Add(new Run(delta));
            },
            refreshPlainTextStyle: () =>
            {
                if (_streamingDocument != null)
                {
                    _streamingDocument.Foreground = primaryBrush;
                }
                if (_streamingParagraph != null)
                {
                    _streamingParagraph.Foreground = primaryBrush;
                }
            },
            renderFullMarkdown: fullText =>
            {
                ResetStreamingDocumentReferences();
                try
                {
                    var doc = Markdig.Wpf.Markdown.ToFlowDocument(fullText);
                    doc.FontFamily = appFont;
                    doc.FontSize = 15;
                    doc.PagePadding = new Thickness(4);
                    doc.Foreground = primaryBrush;
                    DictRichTextBox.Document = doc;
                }
                catch
                {
                    var fallbackDoc = new FlowDocument(new Paragraph(new Run(fullText)) { Foreground = primaryBrush })
                    {
                        FontFamily = appFont,
                        FontSize = 15,
                        PagePadding = new Thickness(4)
                    };
                    DictRichTextBox.Document = fallbackDoc;
                }
            });
    }

    /// <summary>
    /// 渲染词级 Diff 行内对比文档：仅对真正变化的词画删除线/高亮，绝不对整段原文画删除线
    /// 点击任意高亮错误词或修正词，弹出便利贴样式解析浮层
    /// </summary>
    private void UpdateGrammarDiffDocument()
    {
        if (ViewModel == null) return;

        var result = ViewModel.GrammarResult;
        var primaryBrush = TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Black;
        var mutedBrush = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;
        var delBg = TryFindResource("DiffDelBgBrush") as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFE4E6"));
        var delFg = TryFindResource("DiffDelFgBrush") as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#BE123C"));
        var insBg = TryFindResource("DiffInsBgBrush") as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D1FAE5"));
        var insFg = TryFindResource("DiffInsFgBrush") as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#047857"));

        var doc = new FlowDocument
        {
            FontFamily = (FontFamily)FindResource("AppFont"),
            FontSize = 14,
            PagePadding = new Thickness(2),
            Foreground = primaryBrush
        };

        var para = new Paragraph
        {
            Margin = new Thickness(0),
            LineHeight = 26
        };

        if (ViewModel.IsGrammarPolishing && result.DiffTokens.Count == 0)
        {
            para.Inlines.Add(new Run("🔄 正在润色中，请稍候...")
            {
                Foreground = mutedBrush,
                FontStyle = FontStyles.Italic
            });
            doc.Blocks.Add(para);
            GrammarDiffRichTextBox.Document = doc;
            return;
        }

        if (string.IsNullOrWhiteSpace(result.OriginalText))
        {
            para.Inlines.Add(new Run("在左侧输入英文或中文文本后，这里将实时呈现词级行内对比（仅对真正变化的词画删除线）。")
            {
                Foreground = mutedBrush
            });
            doc.Blocks.Add(para);
            GrammarDiffRichTextBox.Document = doc;
            return;
        }

        if (result.DiffTokens.Count == 0)
        {
            para.Inlines.Add(new Run(result.OriginalText) { Foreground = primaryBrush });
            doc.Blocks.Add(para);
            GrammarDiffRichTextBox.Document = doc;
            return;
        }

        foreach (var token in result.DiffTokens)
        {
            if (token.Kind == DiffTokenKind.Equal)
            {
                para.Inlines.Add(new Run(token.Text) { Foreground = primaryBrush });
                continue;
            }

            bool isDelete = token.Kind == DiffTokenKind.Delete;
            var run = new Run(token.Text)
            {
                Background = isDelete ? delBg : insBg,
                Foreground = isDelete ? delFg : insFg,
                FontWeight = isDelete ? FontWeights.Normal : FontWeights.SemiBold,
                TextDecorations = isDelete ? TextDecorations.Strikethrough : null
            };

            if (token.HunkIndex >= 0 && token.HunkIndex < result.Hunks.Count)
            {
                var hunk = result.Hunks[token.HunkIndex];
                var link = new Hyperlink(run)
                {
                    TextDecorations = isDelete ? TextDecorations.Strikethrough : null,
                    Foreground = isDelete ? delFg : insFg,
                    Cursor = Cursors.Hand,
                    ToolTip = $"{hunk.CategoryLabel} · 点击查看便利贴解析"
                };

                int capturedIndex = token.HunkIndex;
                link.Click += (_, _) =>
                {
                    if (ViewModel != null && capturedIndex >= 0 && capturedIndex < ViewModel.GrammarResult.Hunks.Count)
                    {
                        var targetHunk = ViewModel.GrammarResult.Hunks[capturedIndex];
                        Point? anchor = null;
                        try
                        {
                            Rect rect = link.ContentStart.GetCharacterRect(LogicalDirection.Forward);
                            if (!rect.IsEmpty)
                            {
                                anchor = GrammarDiffRichTextBox.TranslatePoint(new Point(rect.Left, rect.Bottom), GrammarResultCardBorder);
                            }
                        }
                        catch { }

                        ViewModel.OpenStickyNote(targetHunk);
                        PositionStickyNote(anchor);
                    }
                };
                para.Inlines.Add(link);
            }
            else
            {
                para.Inlines.Add(run);
            }
        }

        doc.Blocks.Add(para);
        GrammarDiffRichTextBox.Document = doc;
    }

    private void PositionStickyNote(Point? anchorInCard)
    {
        double popupWidth = 356;
        double popupHeight = 220;
        double cardWidth = GrammarResultCardBorder.ActualWidth > 0 ? GrammarResultCardBorder.ActualWidth : 520;
        double cardHeight = GrammarResultCardBorder.ActualHeight > 0 ? GrammarResultCardBorder.ActualHeight : 480;

        double x = anchorInCard?.X ?? Math.Max(16, (cardWidth - popupWidth) * 0.5);
        double y = anchorInCard?.Y ?? 150;

        // 边界自适应，确保便利贴不溢出窗口右侧或底部
        double maxX = Math.Max(8, cardWidth - popupWidth - 8);
        double maxY = Math.Max(8, cardHeight - popupHeight - 8);

        StickyNotePopup.HorizontalOffset = Math.Clamp(x - 24, 8, maxX);
        StickyNotePopup.VerticalOffset = y > maxY ? Math.Max(8, y - popupHeight - 24) : Math.Max(8, y + 4);
    }

    private void OnTargetTextBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (TargetTextBox.Visibility != Visibility.Visible) return;

        string selected = TargetTextBox.SelectedText;
        if (string.IsNullOrWhiteSpace(selected))
        {
            SelectionPopup.IsOpen = false;
            return;
        }

        _currentSelectedText = selected;

        try
        {
            Rect charRect = TargetTextBox.GetRectFromCharacterIndex(TargetTextBox.SelectionStart);
            if (charRect.IsEmpty)
            {
                charRect = TargetTextBox.GetRectFromCharacterIndex(TargetTextBox.SelectionStart, true);
            }

            Point p = TargetTextBox.TranslatePoint(new Point(charRect.Left, charRect.Top), TargetCardBorder);

            double popupHeight = 36;
            double targetY = p.Y - popupHeight - 6;
            if (targetY < 0)
            {
                targetY = p.Y + (charRect.Height > 0 ? charRect.Height : 20) + 6;
            }

            double maxX = Math.Max(10, TargetCardBorder.ActualWidth - 170);
            SelectionPopup.HorizontalOffset = Math.Max(10, Math.Min(maxX, p.X));
            SelectionPopup.VerticalOffset = targetY;
            SelectionPopup.IsOpen = true;
        }
        catch
        {
            SelectionPopup.IsOpen = false;
        }
    }

    private void OnDictRichTextBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (DictRichTextBox.Visibility != Visibility.Visible) return;

        string selected = DictRichTextBox.Selection.Text;
        if (string.IsNullOrWhiteSpace(selected))
        {
            SelectionPopup.IsOpen = false;
            return;
        }

        _currentSelectedText = selected;

        try
        {
            Rect charRect = DictRichTextBox.Selection.Start.GetCharacterRect(LogicalDirection.Forward);
            Point p = DictRichTextBox.TranslatePoint(new Point(charRect.Left, charRect.Top), TargetCardBorder);

            double popupHeight = 36;
            double targetY = p.Y - popupHeight - 6;
            if (targetY < 0)
            {
                targetY = p.Y + (charRect.Height > 0 ? charRect.Height : 20) + 6;
            }

            double maxX = Math.Max(10, TargetCardBorder.ActualWidth - 170);
            SelectionPopup.HorizontalOffset = Math.Max(10, Math.Min(maxX, p.X));
            SelectionPopup.VerticalOffset = targetY;
            SelectionPopup.IsOpen = true;
        }
        catch
        {
            SelectionPopup.IsOpen = false;
        }
    }

    private void CopySelection_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentSelectedText))
        {
            Clipboard.SetText(_currentSelectedText);
        }
        SelectionPopup.IsOpen = false;
    }

    private void SwapTranslateSelection_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_currentSelectedText) && ViewModel != null)
        {
            ViewModel.SelectionSwapTranslate(_currentSelectedText);
        }
        SelectionPopup.IsOpen = false;
    }

    private void OnSettingsBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.IsSettingsOpen = false;
        }
    }

    private void OnHistoryBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.IsHistoryOpen = false;
        }
    }
}