using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using BubuTranslar.Models;
using BubuTranslar.Services;

namespace BubuTranslar.ViewModels;

public enum SettingsTab
{
    OutputOptions = 0,
    InferenceSettings = 1,
    EngineLogs = 2,
    ModelDownload = 3
}

public class RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
{
    private readonly Action<object?> _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    private readonly Predicate<object?>? _canExecute = canExecute;

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute == null || _canExecute(parameter);

    public void Execute(object? parameter) => _execute(parameter);
}

public class MainViewModel : INotifyPropertyChanged
{
    private readonly BackendManager _backendManager = new();
    private readonly TranslationService _translationService = new();
    private readonly Aria2DownloadManager _downloadManager = new();
    private readonly TranslationConfig _config;

    private string _sourceText = string.Empty;
    private string _targetText = string.Empty;
    private string _speedStats = string.Empty;
    private bool _isTranslating;
    private LanguageOption _selectedSourceLanguage;
    private LanguageOption _selectedTargetLanguage;
    private TranslationModeOption _selectedTranslationMode;
    private ModelInfo? _selectedModel;
    private BackendStatus _backendStatus = BackendStatus.Stopped;
    private string _statusBadgeText = "未启动";
    private string _statusDetail = "准备就绪";
    private bool _isTerminologyOpen;
    private string _terminologyText = string.Empty;
    private bool _isContextOpen;
    private string _contextText = string.Empty;
    private string _logsText = string.Empty;
    private bool _isSettingsOpen;
    private int _selectedSettingsTabIndex = (int)SettingsTab.OutputOptions;
    private const int LogRefreshIntervalMs = 250;
    private int _logsDirty;
    private int _logFlushScheduled;
    private readonly object _logTimerLock = new();
    private readonly Timer _logRefreshTimer;
    private bool _logTimerDisposed;
    private bool _isHistoryOpen;
    private bool _isInitialized;
    private bool _isShuttingDown;

    // 多标签工作区与语法/润色状态
    private WorkspaceTab _activeTab = WorkspaceTab.Translate;
    private GrammarCheckResult _grammarResult = new();
    private DiffHunk? _selectedDiffHunk;
    private bool _isStickyNoteOpen;
    private string _grammarStatusText = "纯本地离线运行 · 支持语法纠错与地道润色";
    private bool _isGrammarPolishing;
    private string _grammarPivotText = string.Empty;
    private readonly GrammarCheckScheduler _grammarScheduler;
    private CancellationTokenSource? _grammarPolishCts;

    // 下载相关状态
    private DownloadableModelOption? _currentDownloadingModel;
    private bool _isDownloading;
    private double _downloadProgressPercent;
    private string _downloadProgressText = string.Empty;
    private string _downloadSpeedText = string.Empty;

    private readonly DictionaryModeState _dictionaryModeState;
    private CancellationTokenSource? _translationCts;
    private StreamingFlushController? _activeStreamController;
    private long _activeTranslationId;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel()
    {
        _logRefreshTimer = new Timer(OnLogRefreshTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
        _grammarScheduler = new GrammarCheckScheduler(action =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                _ = dispatcher.InvokeAsync(action);
            }
            else
            {
                action();
            }
        });
        _config = TranslationConfig.Load();
        HardwareInfo = HardwareService.DetectHardware();
        InferenceSettings = new InferenceSettingsViewModel(_config, HardwareInfo.RecommendedThreads,
            () => SelectedModel != null, ApplyInferenceSettingsAsync);
        _backendManager.EnableLogging = _config.EnableLogging;
        App.IsLoggingEnabled = _config.EnableLogging;

        var langs = LanguageOption.GetSupportedLanguages(includeAuto: true);
        Languages = new ObservableCollection<LanguageOption>(langs);
        TargetLanguages = new ObservableCollection<LanguageOption>(LanguageOption.GetTargetLanguages());

        _selectedSourceLanguage = Languages.FirstOrDefault(l => l.Code == _config.DefaultSourceCode) ?? Languages[0];
        _selectedTargetLanguage = TargetLanguages.FirstOrDefault(l => l.Code == _config.DefaultTargetCode) ?? TargetLanguages[0];
        _selectedTranslationMode = TranslationModeOptions.FirstOrDefault(o => o.Mode == _config.TranslationMode) ?? TranslationModeOptions[0];
        _dictionaryModeState = new DictionaryModeState(_config.TranslationMode, _sourceText);
        _lastIsDictionary = _dictionaryModeState.IsCurrentDictionary;

        Models = [];
        DownloadableModels = new ObservableCollection<DownloadableModelOption>(DownloadableModelOption.GetPresetModels());
        ReloadModels();

        var historyData = HistoryService.Load();
        foreach (var item in historyData.Translations) TranslationHistory.Add(item);
        foreach (var item in historyData.Dictionaries) DictionaryHistory.Add(item);

        // 绑定后端状态事件
        _backendManager.StatusChanged += (status, msg) =>
        {
            try
            {
                Application.Current?.Dispatcher?.InvokeAsync(() =>
                {
                    BackendStatus = status;
                    StatusDetail = msg;
                    StatusBadgeText = status switch
                    {
                        BackendStatus.Ready => "引擎就绪",
                        BackendStatus.Loading => "加载中",
                        BackendStatus.Stopped => "已停止",
                        BackendStatus.Error => "异常",
                        _ => "未知"
                    };
                    OnPropertyChanged(nameof(ActiveBackendKernel));

                    if (status == BackendStatus.Ready && _config.RealtimeTranslation && !string.IsNullOrWhiteSpace(SourceText) && !IsTranslating)
                    {
                        TriggerRealtimeTranslation();
                    }
                });
            }
            catch { }
        };

        _backendManager.LogReceived += (_) =>
        {
            Interlocked.Exchange(ref _logsDirty, 1);
            if (!Volatile.Read(ref _isSettingsOpen) || Volatile.Read(ref _isShuttingDown))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _logFlushScheduled, 1, 0) == 0)
            {
                lock (_logTimerLock)
                {
                    if (!_logTimerDisposed && Volatile.Read(ref _isSettingsOpen) && !Volatile.Read(ref _isShuttingDown))
                    {
                        _logRefreshTimer.Change(LogRefreshIntervalMs, Timeout.Infinite);
                    }
                    else
                    {
                        Interlocked.Exchange(ref _logFlushScheduled, 0);
                    }
                }
            }
        };

        // 绑定 aria2 下载事件
        _downloadManager.ProgressChanged += (_, e) =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                DownloadProgressPercent = e.Percent;
                DownloadProgressText = $"{e.Downloaded} / {e.Total} ({e.Percent:F0}%)";
                DownloadSpeedText = $"🚀 {e.Speed} · 剩余: {e.Eta}";
                if (_currentDownloadingModel != null)
                {
                    _currentDownloadingModel.DownloadProgress = e.Percent;
                    _currentDownloadingModel.SpeedText = $"{e.Speed} (剩余 {e.Eta})";
                }
            });
        };

        _downloadManager.Completed += (_, filePath) =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                IsDownloading = false;
                DownloadProgressText = "✅ 下载完成！";
                DownloadSpeedText = string.Empty;
                if (_currentDownloadingModel != null)
                {
                    _currentDownloadingModel.IsDownloading = false;
                    _currentDownloadingModel.IsDownloaded = true;
                    _currentDownloadingModel.StatusText = "已就绪";
                }
                ReloadModels();
                var downloaded = Models.FirstOrDefault(m => m.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase))
                               ?? Models.FirstOrDefault(m => m.FileName.Equals(Path.GetFileName(filePath), StringComparison.OrdinalIgnoreCase));
                if (downloaded != null)
                {
                    SelectedModel = downloaded;
                }
            });
        };

        _downloadManager.Failed += (_, error) =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                IsDownloading = false;
                DownloadSpeedText = $"❌ {error}";
                if (_currentDownloadingModel != null)
                {
                    _currentDownloadingModel.IsDownloading = false;
                    _currentDownloadingModel.StatusText = "下载失败";
                }
            });
        };

        // 命令绑定
        TranslateCommand = new RelayCommand(async _ => await ExecuteTranslateAsync(),
            _ => !IsTranslating && !InferenceSettings.IsApplying && BackendStatus == BackendStatus.Ready);
        StopTranslateCommand = new RelayCommand(_ => StopTranslation(), _ => IsTranslating);
        SwapLanguagesCommand = new RelayCommand(_ => SwapLanguages());
        SwapContentCommand = new RelayCommand(_ => SwapContent(), _ => CanSwapContent);
        ClearSourceCommand = new RelayCommand(_ => SourceText = string.Empty);
        PasteSourceCommand = new RelayCommand(_ => PasteFromClipboard());
        CopySourceCommand = new RelayCommand(_ => CopySourceToClipboard());
        CleanPdfSourceCommand = new RelayCommand(_ => CleanSourceText());
        CopyTargetCommand = new RelayCommand(_ => CopyTargetToClipboard());
        OpenSettingsCommand = new RelayCommand(parameter =>
        {
            if (TryResolveSettingsTabIndex(parameter, out int tabIndex))
            {
                bool wasOpen = IsSettingsOpen;
                SelectedSettingsTabIndex = tabIndex;
                IsSettingsOpen = true;
                IsHistoryOpen = false;
                if (!wasOpen)
                {
                    _ = RefreshVulkanDevicesAsync();
                }
                return;
            }

            IsSettingsOpen = !IsSettingsOpen;
            if (IsSettingsOpen)
            {
                IsHistoryOpen = false;
                _ = RefreshVulkanDevicesAsync();
            }
        });
        CloseSettingsCommand = new RelayCommand(_ => IsSettingsOpen = false);

        OpenHistoryCommand = new RelayCommand(_ =>
        {
            IsHistoryOpen = !IsHistoryOpen;
            if (IsHistoryOpen) IsSettingsOpen = false;
        });
        CloseHistoryCommand = new RelayCommand(_ => IsHistoryOpen = false);

        CopyHistoryTargetCommand = new RelayCommand(param =>
        {
            if (param is HistoryItem item && !string.IsNullOrEmpty(item.TargetText))
            {
                Clipboard.SetText(item.TargetText);
            }
        });

        DeleteHistoryItemCommand = new RelayCommand(param =>
        {
            if (param is HistoryItem item)
            {
                if (item.IsDictionary)
                {
                    DictionaryHistory.Remove(item);
                    OnPropertyChanged(nameof(DictionaryHistoryCountText));
                    OnPropertyChanged(nameof(HasDictionaryHistory));
                }
                else
                {
                    TranslationHistory.Remove(item);
                    OnPropertyChanged(nameof(TranslationHistoryCountText));
                    OnPropertyChanged(nameof(HasTranslationHistory));
                }
                HistoryService.Save(TranslationHistory, DictionaryHistory);
            }
        });

        ClearTranslationHistoryCommand = new RelayCommand(_ =>
        {
            TranslationHistory.Clear();
            OnPropertyChanged(nameof(TranslationHistoryCountText));
            OnPropertyChanged(nameof(HasTranslationHistory));
            HistoryService.Save(TranslationHistory, DictionaryHistory);
        });

        ClearDictionaryHistoryCommand = new RelayCommand(_ =>
        {
            DictionaryHistory.Clear();
            OnPropertyChanged(nameof(DictionaryHistoryCountText));
            OnPropertyChanged(nameof(HasDictionaryHistory));
            HistoryService.Save(TranslationHistory, DictionaryHistory);
        });

        LoadHistoryToEditorCommand = new RelayCommand(param =>
        {
            if (param is HistoryItem item)
            {
                SourceText = item.SourceText;
                TargetText = item.TargetText;
                IsHistoryOpen = false;
            }
        });
        DownloadModelCommand = new RelayCommand(async param =>
        {
            if (param is DownloadableModelOption model)
            {
                await StartDownloadModelAsync(model);
            }
        }, _ => !IsDownloading);

        CancelDownloadCommand = new RelayCommand(_ =>
        {
            _downloadManager.Cancel();
            IsDownloading = false;
            if (_currentDownloadingModel != null)
            {
                _currentDownloadingModel.IsDownloading = false;
                _currentDownloadingModel.StatusText = "已取消";
            }
        }, _ => IsDownloading);

        OpenModelFolderCommand = new RelayCommand(_ =>
        {
            try
            {
                string dir = BackendManager.ResolveModelDirectory(_config.ModelDirectory);
                if (Directory.Exists(dir))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
                }
            }
            catch { }
        });

        StartCustomDownloadCommand = new RelayCommand(async _ => await StartCustomDownloadAsync(), _ => !IsDownloading && !string.IsNullOrWhiteSpace(CustomModelUrl) && !HasCustomSha256Error);

        PrimaryActionCommand = new RelayCommand(async _ =>
        {
            if (IsGrammarTab)
                ExecuteGrammarCheck(immediatePolish: true);
            else
                await ExecuteTranslateAsync();
        });
        RunGrammarCheckCommand = new RelayCommand(_ => ExecuteGrammarCheck(immediatePolish: true));
        ApplyGrammarResultCommand = new RelayCommand(_ => ApplyGrammarResult(), _ => _grammarResult.HasChanges);
        CopyGrammarResultCommand = new RelayCommand(_ => CopyGrammarResult(), _ => !string.IsNullOrWhiteSpace(_grammarResult.CorrectedText));
        ToggleThemeCommand = new RelayCommand(_ => IsDarkTheme = !IsDarkTheme);
        SelectHunkCommand = new RelayCommand(param =>
        {
            if (param is DiffHunk hunk)
            {
                OpenStickyNote(hunk);
            }
        });
        PrevHunkCommand = new RelayCommand(_ => NavigateHunk(-1), _ => CanPrevHunk);
        NextHunkCommand = new RelayCommand(_ => NavigateHunk(1), _ => CanNextHunk);
        AcceptHunkCommand = new RelayCommand(param => AcceptHunk(param as DiffHunk ?? SelectedDiffHunk),
            param => (param as DiffHunk ?? SelectedDiffHunk) != null);
        DismissHunkCommand = new RelayCommand(param => DismissHunk(param as DiffHunk ?? SelectedDiffHunk),
            param => (param as DiffHunk ?? SelectedDiffHunk) != null);
        CloseStickyNoteCommand = new RelayCommand(_ => IsStickyNoteOpen = false);
    }

    public async Task InitializeAsync()
    {
        _isInitialized = true;
        var startupModel = ResolvePreferredModel(Models, _config.SelectedModelFileName);
        if (startupModel != null)
        {
            _selectedModel = startupModel;
            OnPropertyChanged(nameof(SelectedModel));
            InferenceSettings.NotifyModelChanged();
            await _backendManager.StartBackendAsync(startupModel, _config);
        }
        else
        {
            // 如果本地没有任何模型，自动打开设置抽屉并切换到模型下载页引导下载
            SelectedSettingsTabIndex = (int)SettingsTab.ModelDownload;
            IsSettingsOpen = true;
            IsHistoryOpen = false;
            _ = RefreshVulkanDevicesAsync();
        }
    }

    private async Task RefreshVulkanDevicesAsync()
    {
        var inventory = await _backendManager.ScanVulkanAsync();
        if (!_isShuttingDown) InferenceSettings.SetVulkanInventory(inventory);
    }

    public void ReloadModels()
    {
        var list = _backendManager.DiscoverModels(_config.ModelDirectory);
        Models.Clear();
        foreach (var m in list)
        {
            Models.Add(m);
        }

        if (Models.Count == 0)
        {
            if (_selectedModel != null)
            {
                _selectedModel = null;
                OnPropertyChanged(nameof(SelectedModel));
                InferenceSettings.NotifyModelChanged();
            }
        }
        else if (SelectedModel == null)
        {
            SelectedModel = ResolvePreferredModel(Models, _config.SelectedModelFileName);
        }
        else if (!Models.Contains(SelectedModel))
        {
            var matchingCurrent = Models.FirstOrDefault(m =>
                string.Equals(m.FileName, SelectedModel.FileName, StringComparison.OrdinalIgnoreCase));
            if (matchingCurrent != null)
            {
                _selectedModel = matchingCurrent;
                OnPropertyChanged(nameof(SelectedModel));
                InferenceSettings.NotifyModelChanged();
            }
            else
            {
                SelectedModel = ResolvePreferredModel(Models, _config.SelectedModelFileName);
            }
        }

        UpdateDownloadableModelsStatus();
        OnPropertyChanged(nameof(HasNoModels));
    }

    internal static ModelInfo? ResolvePreferredModel(IEnumerable<ModelInfo> models, string? savedModelFileName)
    {
        var modelList = models as IList<ModelInfo> ?? models.ToList();
        if (modelList.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(savedModelFileName))
        {
            var savedFileName = savedModelFileName.Trim();
            var savedMatch = modelList.FirstOrDefault(m =>
                string.Equals(m.FileName, savedFileName, StringComparison.OrdinalIgnoreCase));
            if (savedMatch != null)
            {
                return savedMatch;
            }
        }

        return modelList.FirstOrDefault(m => m.IsRecommended) ?? modelList[0];
    }

    internal static bool TryResolveSettingsTabIndex(object? parameter, out int tabIndex)
    {
        const int minTabIndex = (int)SettingsTab.OutputOptions;
        const int maxTabIndex = (int)SettingsTab.ModelDownload;

        switch (parameter)
        {
            case SettingsTab tab when Enum.IsDefined(tab):
                tabIndex = (int)tab;
                return true;
            case int index when index >= minTabIndex && index <= maxTabIndex:
                tabIndex = index;
                return true;
            case string raw when !string.IsNullOrWhiteSpace(raw):
                var trimmed = raw.Trim();
                if (int.TryParse(trimmed, out int parsedIndex) && parsedIndex >= minTabIndex && parsedIndex <= maxTabIndex)
                {
                    tabIndex = parsedIndex;
                    return true;
                }
                if (Enum.TryParse<SettingsTab>(trimmed, ignoreCase: true, out var parsedTab) && Enum.IsDefined(parsedTab))
                {
                    tabIndex = (int)parsedTab;
                    return true;
                }
                break;
        }

        tabIndex = (int)SettingsTab.OutputOptions;
        return false;
    }

    private void UpdateDownloadableModelsStatus()
    {
        string dir = BackendManager.ResolveModelDirectory(_config.ModelDirectory);
        foreach (var m in DownloadableModels)
        {
            string fullPath = Path.Combine(dir, m.FileName);
            m.IsDownloaded = File.Exists(fullPath);
            m.StatusText = m.IsDownloaded ? "已存在" : "未下载";
        }
    }

    #region Properties

    public ObservableCollection<LanguageOption> Languages { get; }
    public ObservableCollection<LanguageOption> TargetLanguages { get; }
    public ObservableCollection<ModelInfo> Models { get; }
    public ObservableCollection<DownloadableModelOption> DownloadableModels { get; }

    public bool HasNoModels => Models.Count == 0;

    private bool _lastIsDictionary;

    public string SourceText
    {
        get => _sourceText;
        set
        {
            if (SetField(ref _sourceText, value))
            {
                bool currentIsDict = _dictionaryModeState.UpdateSourceText(value);
                if (_lastIsDictionary != currentIsDict)
                {
                    _lastIsDictionary = currentIsDict;
                    TargetText = string.Empty;
                }

                OnPropertyChanged(nameof(CharCountText));
                OnPropertyChanged(nameof(IsCurrentDictionary));
                OnPropertyChanged(nameof(CanSwapContent));
                OnPropertyChanged(nameof(TargetCardTitle));
                CommandManager.InvalidateRequerySuggested();
                if (IsGrammarTab)
                {
                    ExecuteGrammarCheck(immediatePolish: false, debounce: true);
                }
                else
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public string TargetText
    {
        get => _targetText;
        set
        {
            if (SetField(ref _targetText, value))
            {
                OnPropertyChanged(nameof(TargetWordCountText));
            }
        }
    }

    public string CharCountText => $"{SourceText.Length} 字符";
    public string TargetWordCountText => $"{TargetText.Length} 字符";

    public string SpeedStats
    {
        get => _speedStats;
        set => SetField(ref _speedStats, value);
    }

    public bool IsTranslating
    {
        get => _isTranslating;
        set
        {
            if (SetField(ref _isTranslating, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public LanguageOption SelectedSourceLanguage
    {
        get => _selectedSourceLanguage;
        set
        {
            if (SetField(ref _selectedSourceLanguage, value))
            {
                if (_isInitialized && value != null)
                {
                    _config.DefaultSourceCode = value.Code;
                    _config.Save();
                }
                if (_config.RealtimeTranslation && !string.IsNullOrWhiteSpace(SourceText))
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public LanguageOption SelectedTargetLanguage
    {
        get => _selectedTargetLanguage;
        set
        {
            if (SetField(ref _selectedTargetLanguage, value))
            {
                if (_isInitialized && value != null)
                {
                    _config.DefaultTargetCode = value.Code;
                    _config.Save();
                }
                if (_config.RealtimeTranslation && !string.IsNullOrWhiteSpace(SourceText))
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public ModelInfo? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!SetField(ref _selectedModel, value)) return;
            InferenceSettings.NotifyModelChanged();
            if (value != null && _isInitialized)
            {
                _config.SelectedModelFileName = value.FileName;
                _config.Save();
                // 异步无阻塞切换新模型（BackendManager 内部立刻杀死老模型）
                _ = _backendManager.StartBackendAsync(value, _config);
            }
        }
    }

    public BackendStatus BackendStatus
    {
        get => _backendStatus;
        set
        {
            if (SetField(ref _backendStatus, value))
            {
                OnPropertyChanged(nameof(StatusColor));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string StatusColor => BackendStatus switch
    {
        BackendStatus.Ready => "#10B981",    // Emerald green
        BackendStatus.Loading => "#F59E0B",  // Amber orange
        BackendStatus.Error => "#EF4444",    // Red
        _ => "#6B7280"                       // Gray
    };

    public string StatusBadgeText
    {
        get => _statusBadgeText;
        set => SetField(ref _statusBadgeText, value);
    }

    public string StatusDetail
    {
        get => _statusDetail;
        set => SetField(ref _statusDetail, value);
    }

    public string ActiveBackendKernel => string.IsNullOrEmpty(_backendManager.ActiveBackendKernel) 
        ? "未报告"
        : _backendManager.ActiveBackendKernel;

    public bool IsTerminologyOpen
    {
        get => _isTerminologyOpen;
        set => SetField(ref _isTerminologyOpen, value);
    }

    public string TerminologyText
    {
        get => _terminologyText;
        set => SetField(ref _terminologyText, value);
    }

    public bool IsContextOpen
    {
        get => _isContextOpen;
        set => SetField(ref _isContextOpen, value);
    }

    public string ContextText
    {
        get => _contextText;
        set => SetField(ref _contextText, value);
    }

    public string LogsText
    {
        get => _logsText;
        set => SetField(ref _logsText, value);
    }

    public bool IsSettingsOpen
    {
        get => Volatile.Read(ref _isSettingsOpen);
        set
        {
            if (Volatile.Read(ref _isSettingsOpen) == value) return;
            Volatile.Write(ref _isSettingsOpen, value);
            OnPropertyChanged();
            if (value)
            {
                RefreshLogsText();
            }
            else
            {
                CancelScheduledLogRefresh();
            }
        }
    }

    private void RefreshLogsText()
    {
        Interlocked.Exchange(ref _logsDirty, 0);
        LogsText = string.Join(Environment.NewLine, _backendManager.RecentLogs);
    }

    private void CancelScheduledLogRefresh()
    {
        lock (_logTimerLock)
        {
            if (!_logTimerDisposed)
            {
                _logRefreshTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
        Interlocked.Exchange(ref _logFlushScheduled, 0);
    }

    private void OnLogRefreshTimerElapsed(object? state)
    {
        Interlocked.Exchange(ref _logFlushScheduled, 0);
        if (!Volatile.Read(ref _isSettingsOpen) || Volatile.Read(ref _isShuttingDown))
        {
            return;
        }
        if (Volatile.Read(ref _logsDirty) == 0)
        {
            return;
        }

        try
        {
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                if (!Volatile.Read(ref _isSettingsOpen) || Volatile.Read(ref _isShuttingDown))
                {
                    return;
                }
                RefreshLogsText();
            });
        }
        catch { }
    }

    public int SelectedSettingsTabIndex
    {
        get => _selectedSettingsTabIndex;
        set => SetField(ref _selectedSettingsTabIndex, value);
    }

    public bool IsHistoryOpen
    {
        get => _isHistoryOpen;
        set => SetField(ref _isHistoryOpen, value);
    }

    public ObservableCollection<HistoryItem> TranslationHistory { get; } = [];
    public ObservableCollection<HistoryItem> DictionaryHistory { get; } = [];

    public string TranslationHistoryCountText => $"翻译记录 ({TranslationHistory.Count}/100)";
    public string DictionaryHistoryCountText => $"词典记录 ({DictionaryHistory.Count}/100)";
    public bool HasTranslationHistory => TranslationHistory.Count > 0;
    public bool HasDictionaryHistory => DictionaryHistory.Count > 0;

    // 下载属性
    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (SetField(ref _isDownloading, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public double DownloadProgressPercent
    {
        get => _downloadProgressPercent;
        set => SetField(ref _downloadProgressPercent, value);
    }

    public string DownloadProgressText
    {
        get => _downloadProgressText;
        set => SetField(ref _downloadProgressText, value);
    }

    public string DownloadSpeedText
    {
        get => _downloadSpeedText;
        set => SetField(ref _downloadSpeedText, value);
    }

    public DownloadableModelOption? CurrentDownloadingModel
    {
        get => _currentDownloadingModel;
        set => SetField(ref _currentDownloadingModel, value);
    }

    public TranslationConfig Config => _config;

    public HardwareSummary HardwareInfo { get; }
    public InferenceSettingsViewModel InferenceSettings { get; }

    public bool AutoCleanPdfNewlines
    {
        get => _config.AutoCleanPdfNewlines;
        set
        {
            if (_config.AutoCleanPdfNewlines != value)
            {
                _config.AutoCleanPdfNewlines = value;
                _config.Save();
                OnPropertyChanged();
                if (value && !string.IsNullOrEmpty(SourceText))
                {
                    SourceText = TextCleanService.CleanPdfText(SourceText);
                }
            }
        }
    }

    public bool RealtimeTranslation
    {
        get => _config.RealtimeTranslation;
        set
        {
            if (_config.RealtimeTranslation != value)
            {
                _config.RealtimeTranslation = value;
                _config.Save();
                OnPropertyChanged();
                if (value && !string.IsNullOrWhiteSpace(SourceText) && !IsTranslating)
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public IReadOnlyList<TranslationModeOption> TranslationModeOptions { get; } = new List<TranslationModeOption>
    {
        new(TranslationMode.Auto, "自动模式", "智能识别：输入单字或短语时启用词典解析，输入长句或段落时启用全文翻译"),
        new(TranslationMode.Dictionary, "词典模式", "强制词典：无论长短均按词典格式进行深度词条解析"),
        new(TranslationMode.Translate, "翻译模式", "强制翻译：所有输入均进行标准直译，不调用词典格式")
    };

    public TranslationModeOption SelectedTranslationMode
    {
        get => _selectedTranslationMode;
        set
        {
            if (value != null && _selectedTranslationMode != value)
            {
                _selectedTranslationMode = value;
                _config.TranslationMode = value.Mode;
                _dictionaryModeState.UpdateTranslationMode(value.Mode);
                _config.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(CurrentTranslationMode));
                OnPropertyChanged(nameof(IsCurrentDictionary));
                OnPropertyChanged(nameof(CanSwapContent));
                OnPropertyChanged(nameof(TargetCardTitle));
                CommandManager.InvalidateRequerySuggested();
                if (!string.IsNullOrWhiteSpace(SourceText))
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public TranslationMode CurrentTranslationMode
    {
        get => _config.TranslationMode;
        set
        {
            if (_config.TranslationMode != value)
            {
                _config.TranslationMode = value;
                _selectedTranslationMode = TranslationModeOptions.FirstOrDefault(o => o.Mode == value) ?? TranslationModeOptions[0];
                _dictionaryModeState.UpdateTranslationMode(value);
                _config.Save();
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedTranslationMode));
                OnPropertyChanged(nameof(IsCurrentDictionary));
                OnPropertyChanged(nameof(CanSwapContent));
                OnPropertyChanged(nameof(TargetCardTitle));
                CommandManager.InvalidateRequerySuggested();
                if (!string.IsNullOrWhiteSpace(SourceText))
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public bool DictShowPhonetics
    {
        get => _config.DictShowPhonetics;
        set
        {
            if (_config.DictShowPhonetics != value)
            {
                _config.DictShowPhonetics = value;
                _config.Save();
                OnPropertyChanged();
                if (IsCurrentDictionary && !string.IsNullOrWhiteSpace(SourceText))
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    public bool DictShowExamples
    {
        get => _config.DictShowExamples;
        set
        {
            if (_config.DictShowExamples != value)
            {
                _config.DictShowExamples = value;
                _config.Save();
                OnPropertyChanged();
                if (IsCurrentDictionary && !string.IsNullOrWhiteSpace(SourceText))
                {
                    TriggerRealtimeTranslation();
                }
            }
        }
    }

    private string _customModelUrl = string.Empty;
    public string CustomModelUrl
    {
        get => _customModelUrl;
        set
        {
            if (SetField(ref _customModelUrl, value))
            {
                CustomDownloadError = string.Empty;
                if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(_customModelFileName))
                {
                    if (Aria2DownloadManager.TryValidateDownloadUrl(value.Trim(), out Uri? uri, out _))
                    {
                        string fn = Path.GetFileName(uri!.LocalPath);
                        if (Aria2DownloadManager.TryValidateFileName(fn, out _))
                        {
                            CustomModelFileName = fn;
                        }
                    }
                }
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private string _customModelFileName = string.Empty;
    public string CustomModelFileName
    {
        get => _customModelFileName;
        set
        {
            if (SetField(ref _customModelFileName, value))
            {
                CustomDownloadError = string.Empty;
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private string _customModelSha256 = string.Empty;
    public string CustomModelSha256
    {
        get => _customModelSha256;
        set
        {
            if (SetField(ref _customModelSha256, value))
            {
                CustomDownloadError = string.Empty;
                OnPropertyChanged(nameof(ShowCustomSha256Warning));
                OnPropertyChanged(nameof(CustomModelSha256Error));
                OnPropertyChanged(nameof(HasCustomSha256Error));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool ShowCustomSha256Warning => string.IsNullOrWhiteSpace(_customModelSha256);

    public string CustomModelSha256Error =>
        !string.IsNullOrWhiteSpace(_customModelSha256) && !Aria2DownloadManager.TryNormalizeSha256(_customModelSha256, out _)
            ? "⚠️ SHA-256 校验值格式无效，请输入 64 位十六进制字符串或留空。"
            : string.Empty;

    public bool HasCustomSha256Error => !string.IsNullOrEmpty(CustomModelSha256Error);

    private string _customDownloadError = string.Empty;
    public string CustomDownloadError
    {
        get => _customDownloadError;
        set
        {
            if (SetField(ref _customDownloadError, value))
            {
                OnPropertyChanged(nameof(HasCustomDownloadError));
            }
        }
    }

    public bool HasCustomDownloadError => !string.IsNullOrWhiteSpace(_customDownloadError);

    public bool IsCurrentDictionary => _dictionaryModeState.IsCurrentDictionary;
    public bool CanSwapContent => !IsCurrentDictionary;
    public string TargetCardTitle => IsCurrentDictionary ? "📖 混元词典解析" : "混元译文";

    public bool EnableLogging
    {
        get => _config.EnableLogging;
        set
        {
            if (_config.EnableLogging != value)
            {
                _config.EnableLogging = value;
                _config.Save();
                _backendManager.EnableLogging = value;
                App.IsLoggingEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public WorkspaceTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (SetField(ref _activeTab, value))
            {
                OnPropertyChanged(nameof(IsTranslateTab));
                OnPropertyChanged(nameof(IsGrammarTab));
                IsStickyNoteOpen = false;
                if (value == WorkspaceTab.Grammar && !string.IsNullOrWhiteSpace(SourceText))
                {
                    // 切换至「语法和润色」标签页时保留并平移当前输入内容，自动执行本地离线检查
                    ExecuteGrammarCheck();
                }
                else if (value == WorkspaceTab.Translate)
                {
                    CancelGrammarPolish();
                    if (_config.RealtimeTranslation && !string.IsNullOrWhiteSpace(SourceText) && BackendStatus == BackendStatus.Ready)
                    {
                        TriggerRealtimeTranslation();
                    }
                }
            }
        }
    }

    public bool IsTranslateTab
    {
        get => ActiveTab == WorkspaceTab.Translate;
        set
        {
            if (value) ActiveTab = WorkspaceTab.Translate;
        }
    }

    public bool IsGrammarTab
    {
        get => ActiveTab == WorkspaceTab.Grammar;
        set
        {
            if (value) ActiveTab = WorkspaceTab.Grammar;
        }
    }

    public bool EnableGrammarCheck
    {
        get => _config.EnableGrammarCheck;
        set
        {
            if (_config.EnableGrammarCheck != value)
            {
                _config.EnableGrammarCheck = value;
                _config.Save();
                OnPropertyChanged();
                ExecuteGrammarCheck();
            }
        }
    }

    public bool EnableIdiomaticPolish
    {
        get => _config.EnableIdiomaticPolish;
        set
        {
            if (_config.EnableIdiomaticPolish != value)
            {
                _config.EnableIdiomaticPolish = value;
                _config.Save();
                OnPropertyChanged();
                ExecuteGrammarCheck();
            }
        }
    }

    public bool IsDarkTheme
    {
        get => _config.IsDarkTheme;
        set
        {
            if (_config.IsDarkTheme != value)
            {
                _config.IsDarkTheme = value;
                _config.Save();
                ThemeManager.ApplyTheme(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThemeToggleLabel));
                OnPropertyChanged(nameof(ThemeToggleToolTip));
            }
        }
    }

    public string ThemeToggleLabel => IsDarkTheme ? "☀️ 亮色" : "🌙 暗色";
    public string ThemeToggleToolTip => IsDarkTheme ? "切换为亮色主题" : "切换为暗色主题";

    public GrammarCheckResult GrammarResult
    {
        get => _grammarResult;
        private set
        {
            if (SetField(ref _grammarResult, value))
            {
                OnPropertyChanged(nameof(HasGrammarResult));
                OnPropertyChanged(nameof(HasGrammarHunks));
                OnPropertyChanged(nameof(GrammarCorrectedText));
                OnPropertyChanged(nameof(GrammarSummaryText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasGrammarResult => !string.IsNullOrWhiteSpace(_grammarResult.OriginalText);
    public bool HasGrammarHunks => _grammarResult.Hunks.Count > 0;
    public string GrammarCorrectedText => _grammarResult.CorrectedText;
    public string GrammarSummaryText => IsGrammarPolishing
        ? (_grammarResult.Hunks.Count > 0
            ? $"{_grammarResult.SummaryText} · 🔄 混元深度润色中..."
            : "🔄 正在润色中...")
        : _grammarResult.SummaryText;

    public string GrammarStatusText
    {
        get => _grammarStatusText;
        set => SetField(ref _grammarStatusText, value);
    }

    public bool IsGrammarPolishing
    {
        get => _isGrammarPolishing;
        set
        {
            if (SetField(ref _isGrammarPolishing, value))
            {
                OnPropertyChanged(nameof(GrammarSummaryText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string GrammarPivotText
    {
        get => _grammarPivotText;
        set
        {
            if (SetField(ref _grammarPivotText, value))
            {
                OnPropertyChanged(nameof(HasGrammarPivot));
            }
        }
    }

    public bool HasGrammarPivot => !string.IsNullOrWhiteSpace(_grammarPivotText);

    public DiffHunk? SelectedDiffHunk
    {
        get => _selectedDiffHunk;
        set
        {
            if (SetField(ref _selectedDiffHunk, value))
            {
                OnPropertyChanged(nameof(StickyNoteCounterText));
                OnPropertyChanged(nameof(CanPrevHunk));
                OnPropertyChanged(nameof(CanNextHunk));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsStickyNoteOpen
    {
        get => _isStickyNoteOpen;
        set => SetField(ref _isStickyNoteOpen, value);
    }

    public string StickyNoteCounterText =>
        _selectedDiffHunk == null || _grammarResult.Hunks.Count == 0
            ? string.Empty
            : $"{_selectedDiffHunk.Index + 1} / {_grammarResult.Hunks.Count}";

    public bool CanPrevHunk => _selectedDiffHunk != null && _selectedDiffHunk.Index > 0;
    public bool CanNextHunk => _selectedDiffHunk != null && _selectedDiffHunk.Index < _grammarResult.Hunks.Count - 1;

    #endregion

    #region Commands

    public ICommand TranslateCommand { get; }
    public ICommand StopTranslateCommand { get; }
    public ICommand SwapLanguagesCommand { get; }
    public ICommand SwapContentCommand { get; }
    public ICommand ClearSourceCommand { get; }
    public ICommand PasteSourceCommand { get; }
    public ICommand CopySourceCommand { get; }
    public ICommand CleanPdfSourceCommand { get; }
    public ICommand CopyTargetCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand CloseSettingsCommand { get; }
    public ICommand OpenHistoryCommand { get; }
    public ICommand CloseHistoryCommand { get; }
    public ICommand CopyHistoryTargetCommand { get; }
    public ICommand DeleteHistoryItemCommand { get; }
    public ICommand ClearTranslationHistoryCommand { get; }
    public ICommand ClearDictionaryHistoryCommand { get; }
    public ICommand LoadHistoryToEditorCommand { get; }
    public ICommand DownloadModelCommand { get; }
    public ICommand StartCustomDownloadCommand { get; }
    public ICommand CancelDownloadCommand { get; }
    public ICommand OpenModelFolderCommand { get; }
    public ICommand PrimaryActionCommand { get; }
    public ICommand RunGrammarCheckCommand { get; }
    public ICommand ApplyGrammarResultCommand { get; }
    public ICommand CopyGrammarResultCommand { get; }
    public ICommand ToggleThemeCommand { get; }
    public ICommand SelectHunkCommand { get; }
    public ICommand PrevHunkCommand { get; }
    public ICommand NextHunkCommand { get; }
    public ICommand AcceptHunkCommand { get; }
    public ICommand DismissHunkCommand { get; }
    public ICommand CloseStickyNoteCommand { get; }

    #endregion

    #region Execution Methods

    public async Task StartDownloadModelAsync(DownloadableModelOption model)
    {
        CurrentDownloadingModel = model;
        model.IsDownloading = true;
        model.StatusText = "连接魔搭...";
        IsDownloading = true;
        DownloadProgressPercent = 0;
        DownloadProgressText = $"准备从魔搭社区下载 {model.Name}...";
        DownloadSpeedText = "正在初始化 aria2 连接...";

        string targetDir = BackendManager.ResolveModelDirectory(_config.ModelDirectory);
        await _downloadManager.StartDownloadAsync(model.DownloadUrl, targetDir, model.FileName, model.ExpectedSha256);
    }

    public async Task StartCustomDownloadAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomModelUrl)) return;
        string url = CustomModelUrl.Trim();
        string fileName = CustomModelFileName.Trim();

        if (!Aria2DownloadManager.TryValidateDownloadUrl(url, out Uri? validatedUri, out string urlError))
        {
            IsDownloading = false;
            CustomDownloadError = $"❌ {urlError}";
            DownloadSpeedText = CustomDownloadError;
            return;
        }

        if (!Aria2DownloadManager.TryNormalizeSha256(CustomModelSha256, out string? expectedSha256))
        {
            IsDownloading = false;
            CustomDownloadError = "❌ SHA-256 校验值格式无效，应为 64 位十六进制字符串。";
            DownloadSpeedText = CustomDownloadError;
            return;
        }

        if (string.IsNullOrEmpty(fileName))
        {
            string derivedFileName = Path.GetFileName(validatedUri!.LocalPath);
            fileName = Aria2DownloadManager.TryValidateFileName(derivedFileName, out _)
                ? derivedFileName
                : "custom-model.gguf";
        }
        else if (!fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".gguf";
        }

        if (!Aria2DownloadManager.TryValidateFileName(fileName, out string fileNameError))
        {
            IsDownloading = false;
            CustomDownloadError = $"❌ {fileNameError}";
            DownloadSpeedText = CustomDownloadError;
            return;
        }

        CustomDownloadError = string.Empty;
        CustomModelFileName = fileName;

        CurrentDownloadingModel = null;
        IsDownloading = true;
        DownloadProgressPercent = 0;
        DownloadProgressText = string.IsNullOrEmpty(expectedSha256)
            ? $"准备下载自定义模型: {fileName} (未提供 SHA-256，将跳过校验)..."
            : $"准备下载自定义模型: {fileName}...";
        DownloadSpeedText = string.IsNullOrEmpty(expectedSha256)
            ? "⚠️ 警告：未提供 SHA-256 校验值，请确保来源可信。正在初始化 aria2 连接..."
            : "正在初始化 aria2 连接...";

        string targetDir = BackendManager.ResolveModelDirectory(_config.ModelDirectory);
        await _downloadManager.StartDownloadAsync(validatedUri!.AbsoluteUri, targetDir, fileName, expectedSha256);
    }

    public async Task ExecuteTranslateAsync()
    {
        string currentSource = SourceText;
        if (string.IsNullOrWhiteSpace(currentSource)) return;
        if (InferenceSettings.IsApplying || BackendStatus != BackendStatus.Ready) return;

        // 递增会话序列号，确保旧翻译任务的任何回调无法污染新翻译
        long sessionId = Interlocked.Increment(ref _activeTranslationId);

        _translationCts?.Cancel();
        _translationCts = new CancellationTokenSource();
        var ct = _translationCts.Token;

        bool isDict = IsCurrentDictionary;

        IsTranslating = true;
        TargetText = string.Empty;
        SpeedStats = isDict ? "📖 正在查词典中..." : "正在思考中...";

        var streamController = new StreamingFlushController(
            isDict,
            text => TargetText = text,
            stats => SpeedStats = stats);
        _activeStreamController = streamController;

        try
        {
            string resolvedTargetCode = LanguageDetector.ResolveSmartTarget(SelectedSourceLanguage, currentSource, SelectedTargetLanguage);
            var targetLang = TargetLanguages.FirstOrDefault(l => !l.IsSmartTarget && l.Code == resolvedTargetCode)
                          ?? Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == resolvedTargetCode)
                          ?? SelectedTargetLanguage;

            string prompt = HunyuanPromptEngine.BuildPrompt(
                currentSource,
                SelectedSourceLanguage,
                targetLang,
                IsTerminologyOpen ? TerminologyText : null,
                IsContextOpen ? ContextText : null,
                isDictionaryMode: isDict,
                showPhonetics: DictShowPhonetics,
                showExamples: DictShowExamples
            );

            await foreach (var chunk in _translationService.TranslateStreamAsync(prompt, _config, ct, SelectedModel))
            {
                if (ct.IsCancellationRequested || Interlocked.Read(ref _activeTranslationId) != sessionId)
                {
                    if (Interlocked.Read(ref _activeTranslationId) == sessionId)
                    {
                        streamController.FlushPendingOnCancel();
                    }
                    return;
                }

                streamController.AppendToken(chunk);
            }

            if (Interlocked.Read(ref _activeTranslationId) == sessionId)
            {
                string fullText = streamController.Complete();
                string finalText = fullText.Trim();
                if (!string.IsNullOrWhiteSpace(finalText) && !string.IsNullOrWhiteSpace(currentSource))
                {
                    RecordHistory(currentSource, finalText, isDict, SelectedSourceLanguage.ChineseName, targetLang.ChineseName);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (Interlocked.Read(ref _activeTranslationId) == sessionId)
            {
                streamController.FlushPendingOnCancel();
                SpeedStats = "已停止翻译";
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Read(ref _activeTranslationId) == sessionId)
            {
                TargetText = $"[翻译失败]: {ex.Message}";
                SpeedStats = "翻译异常中断";
            }
        }
        finally
        {
            if (Interlocked.Read(ref _activeTranslationId) == sessionId)
            {
                Interlocked.CompareExchange(ref _activeStreamController, null, streamController);
                IsTranslating = false;
            }
        }
    }

    private void RecordHistory(string source, string target, bool isDict, string sourceLang, string targetLang)
    {
        var item = new HistoryItem
        {
            SourceText = source,
            TargetText = target,
            IsDictionary = isDict,
            SourceLangName = sourceLang,
            TargetLangName = targetLang,
            Timestamp = DateTime.Now
        };

        if (isDict)
        {
            HistoryService.AddRecord(DictionaryHistory, item);
            OnPropertyChanged(nameof(DictionaryHistoryCountText));
            OnPropertyChanged(nameof(HasDictionaryHistory));
        }
        else
        {
            HistoryService.AddRecord(TranslationHistory, item);
            OnPropertyChanged(nameof(TranslationHistoryCountText));
            OnPropertyChanged(nameof(HasTranslationHistory));
        }

        HistoryService.Save(TranslationHistory, DictionaryHistory);
    }

    public void StopTranslation()
    {
        var controller = Interlocked.Exchange(ref _activeStreamController, null);
        Interlocked.Increment(ref _activeTranslationId);
        _translationCts?.Cancel();
        controller?.FlushPendingOnCancel();
        IsTranslating = false;
        SpeedStats = "已停止翻译";
    }

    public void SwapLanguages()
    {
        bool isSourceAuto = SelectedSourceLanguage.IsAutoDetect;
        bool isTargetSmart = SelectedTargetLanguage.IsSmartTarget;

        // 规则 A：如果二者都是智能/自动且没输入文字，点击后输入输出分别为中文和英文
        if (isSourceAuto && isTargetSmart && string.IsNullOrWhiteSpace(SourceText))
        {
            var zhSource = Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == "zh");
            var enTarget = TargetLanguages.FirstOrDefault(l => !l.IsSmartTarget && l.Code == "en");
            if (zhSource != null) SelectedSourceLanguage = zhSource;
            if (enTarget != null) SelectedTargetLanguage = enTarget;
            return;
        }

        // 规则 B：凡是点了切换，不在选择自动，除非用户再选择自动。
        SwapResolvedLanguages(isSourceAuto, isTargetSmart);
        SwapTargetToSourceText();
    }

    public void SwapContent()
    {
        if (!CanSwapContent) return;

        SwapLanguagesForContent();
        SwapTargetToSourceText();
    }

    public void SelectionSwapTranslate(string selectedText)
    {
        if (string.IsNullOrWhiteSpace(selectedText)) return;
        selectedText = selectedText.Trim();

        SwapLanguagesForContent();

        TargetText = string.Empty;
        SourceText = selectedText;

        if (!_config.RealtimeTranslation && BackendStatus == BackendStatus.Ready)
        {
            _ = ExecuteTranslateAsync();
        }
    }

    private void SwapLanguagesForContent()
    {
        bool isSourceAuto = SelectedSourceLanguage.IsAutoDetect;
        bool isTargetSmart = SelectedTargetLanguage.IsSmartTarget;

        // 语言设定交换逻辑：
        if (isSourceAuto && isTargetSmart)
        {
            // 规则1：如果均为自动智能的，不交换语言设定
            return;
        }

        if (!isSourceAuto && !isTargetSmart)
        {
            // 规则2：输入输出是固定语言的，输入输出语言设定也自动交换
            var oldSourceCode = SelectedSourceLanguage.Code;
            var oldTargetCode = SelectedTargetLanguage.Code;

            var newSource = Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == oldTargetCode);
            var newTarget = TargetLanguages.FirstOrDefault(l => !l.IsSmartTarget && l.Code == oldSourceCode);

            if (newSource != null) SelectedSourceLanguage = newSource;
            if (newTarget != null) SelectedTargetLanguage = newTarget;
            return;
        }

        // 规则3：如果一个智能一个手动的，均切换为手动，且交换
        SwapResolvedLanguages(isSourceAuto, isTargetSmart);
    }

    private void SwapResolvedLanguages(bool isSourceAuto, bool isTargetSmart)
    {
        // 解析当前源语言与目标语言的实际语种
        string effectiveSourceCode = isSourceAuto
            ? (string.IsNullOrWhiteSpace(SourceText) ? "zh" : LanguageDetector.DetectScript(SourceText))
            : SelectedSourceLanguage.Code;

        string effectiveTargetCode = isTargetSmart
            ? LanguageDetector.ResolveSmartTarget(SelectedSourceLanguage, SourceText, SelectedTargetLanguage)
            : SelectedTargetLanguage.Code;

        // 如果二者解析出来代码相同（例如都是 zh），则目标转为 en
        if (effectiveSourceCode == effectiveTargetCode)
        {
            effectiveTargetCode = effectiveSourceCode == "zh" ? "en" : "zh";
        }

        // 互换实际语种：新源语言 = 原目标语种，新目标语言 = 原源语言（两者均为固定语言）
        var newSource = Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == effectiveTargetCode)
                     ?? Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == "zh")
                     ?? Languages[1];

        var newTarget = TargetLanguages.FirstOrDefault(l => !l.IsSmartTarget && l.Code == effectiveSourceCode)
                     ?? TargetLanguages.FirstOrDefault(l => !l.IsSmartTarget && l.Code == "en")
                     ?? TargetLanguages[1];

        SelectedSourceLanguage = newSource;
        SelectedTargetLanguage = newTarget;
    }

    private void SwapTargetToSourceText()
    {
        if (!string.IsNullOrEmpty(TargetText))
        {
            string nextSource = TargetText;
            TargetText = string.Empty;
            SourceText = nextSource;
        }
        else if (!string.IsNullOrWhiteSpace(SourceText))
        {
            TriggerRealtimeTranslation();
        }
    }

    private CancellationTokenSource? _realtimeDebounceCts;

    private void TriggerRealtimeTranslation()
    {
        if (!_config.RealtimeTranslation) return;

        _realtimeDebounceCts?.Cancel();

        if (string.IsNullOrWhiteSpace(_sourceText))
        {
            Interlocked.Increment(ref _activeTranslationId);
            _translationCts?.Cancel();
            IsTranslating = false;
            TargetText = string.Empty;
            SpeedStats = string.Empty;
            return;
        }

        // 键入或粘贴新内容时，立即抢占中断上一轮翻译，让后端释放计算槽位
        Interlocked.Increment(ref _activeTranslationId);
        _translationCts?.Cancel();

        var cts = new CancellationTokenSource();
        _realtimeDebounceCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token);
                if (token.IsCancellationRequested) return;

                await Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    if (token.IsCancellationRequested) return;

                    // 抢占式调度：新内容防抖到期后直接开始翻译，无需受制于旧的 !IsTranslating 标志
                    if (!string.IsNullOrWhiteSpace(SourceText) && BackendStatus == BackendStatus.Ready)
                    {
                        await ExecuteTranslateAsync();
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private void PasteFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                string cleaned = _config.AutoCleanPdfNewlines ? TextCleanService.CleanPdfText(text) : text;
                if (SourceText == cleaned)
                {
                    if (_config.RealtimeTranslation)
                    {
                        TriggerRealtimeTranslation();
                    }
                }
                else
                {
                    SourceText = cleaned;
                }
            }
        }
        catch { }
    }

    private void CopySourceToClipboard()
    {
        try
        {
            if (!string.IsNullOrEmpty(SourceText))
            {
                Clipboard.SetText(SourceText);
                SpeedStats = "📋 原文已复制到剪贴板";
            }
        }
        catch { }
    }

    private void CleanSourceText()
    {
        if (!string.IsNullOrEmpty(SourceText))
        {
            SourceText = TextCleanService.CleanPdfText(SourceText);
            SpeedStats = "🧹 已智能清洗换行、连字、连字符与格式";
        }
    }

    private void CopyTargetToClipboard()
    {
        try
        {
            if (!string.IsNullOrEmpty(TargetText))
            {
                Clipboard.SetText(TargetText);
                SpeedStats = "✅ 译文已复制到剪贴板！";
            }
        }
        catch { }
    }

    private async Task<InferenceApplyResult> ApplyInferenceSettingsAsync(InferenceParameters values)
    {
        var model = SelectedModel;
        if (model == null)
            return SaveInferenceSettings(values, "已保存，加载模型时生效。");

        _realtimeDebounceCts?.Cancel();
        if (IsTranslating) StopTranslation();
        bool canRestore = _backendManager.Status == BackendStatus.Ready && values != InferenceParameters.From(_config);
        var startupConfig = new TranslationConfig { EnableLogging = _config.EnableLogging };
        values.CopyTo(startupConfig);

        bool ready = await _backendManager.StartBackendAsync(model, startupConfig);
        if (_isShuttingDown || SelectedModel != model)
            return new(false, "应用已取消。");

        if (ready)
            return SaveInferenceSettings(values, $"已应用 · {_backendManager.ActiveEngine}");

        string problem = _backendManager.StatusMessage;
        if (canRestore)
        {
            bool restored = await _backendManager.StartBackendAsync(model, _config);
            if (_isShuttingDown || SelectedModel != model)
                return new(false, "应用已取消。");

            string recovery = restored ? "引擎已按原设置恢复。" : "未能恢复引擎，请查看引擎日志。";
            return new(false, $"未应用：{problem} {recovery}", HasError: true);
        }
        return new(false, $"未应用：{problem}", HasError: true);
    }

    private InferenceApplyResult SaveInferenceSettings(InferenceParameters values, string message)
    {
        values.CopyTo(_config);
        return _config.Save() ? new(true, message) : new(true, "设置仅在本次运行生效，写入设置文件失败。", HasError: true);
    }

    public void ExecuteGrammarCheck(bool immediatePolish = false, bool debounce = false)
    {
        CancelGrammarPolish();
        GrammarPivotText = string.Empty;

        string original = SourceText;
        if (string.IsNullOrWhiteSpace(original))
        {
            GrammarResult = new GrammarCheckResult
            {
                GrammarEnabled = EnableGrammarCheck,
                PolishEnabled = EnableIdiomaticPolish
            };
            SelectedDiffHunk = null;
            IsStickyNoteOpen = false;
            GrammarStatusText = "纯本地运行 · 输入文本后自动检测（开启地道润色将联动本地混元回译）";
            return;
        }

        bool enableGrammar = EnableGrammarCheck;
        bool enablePolish = EnableIdiomaticPolish;

        if (!enableGrammar && !enablePolish)
        {
            GrammarResult = new GrammarCheckResult
            {
                OriginalText = original,
                CorrectedText = original,
                GrammarEnabled = false,
                PolishEnabled = false
            };
            SelectedDiffHunk = null;
            IsStickyNoteOpen = false;
            GrammarStatusText = "请开启「语法纠错」或「地道润色」开关";
            return;
        }

        bool useModelPolish = enablePolish && BackendStatus == BackendStatus.Ready;

        _grammarScheduler.Schedule(
            original,
            enableGrammar,
            enablePolish,
            useModelPolish,
            debounce,
            immediatePolish,
            outcome =>
            {
                if (_isShuttingDown || !string.Equals(SourceText, outcome.OriginalText, StringComparison.Ordinal))
                    return;

                GrammarResult = outcome.Result;
                SelectedDiffHunk = outcome.Result.Hunks.FirstOrDefault();
                IsStickyNoteOpen = false;

                // 若开启了「地道润色」且本地混元模型已就绪：
                // 先即时展示本地语法规则检查结果（避免空白等待），后台联动本地混元回译进行深度润色；
                // 若回译异常或返回为空，再按需在语法结果上叠加本地润色规则回退，避免重复扫描 GrammarRules
                if (outcome.UseModelPolish && EnableIdiomaticPolish && BackendStatus == BackendStatus.Ready)
                {
                    IsGrammarPolishing = true;
                    GrammarStatusText = outcome.Result.HasChanges
                        ? $"本地语法已发现 {outcome.Result.Hunks.Count} 处问题 · 正在混元深度润色中..."
                        : "正在混元深度润色中...";
                    ScheduleHyMtBackTranslationPolish(outcome.OriginalText, outcome.Result, outcome.JobId, outcome.ImmediatePolish);
                }
                else if (EnableIdiomaticPolish && BackendStatus != BackendStatus.Ready)
                {
                    GrammarStatusText = $"混元模型未就绪，已显示本地规则结果 ({outcome.ElapsedMilliseconds:F1} ms)";
                }
                else
                {
                    GrammarStatusText = $"本地语法规则检查完成 · 耗时 {outcome.ElapsedMilliseconds:F1} ms";
                }
            });
    }

    private void CancelGrammarPolish()
    {
        _grammarScheduler.Cancel();
        _grammarPolishCts?.Cancel();
        _grammarPolishCts = null;
        IsGrammarPolishing = false;
    }

    private void ScheduleHyMtBackTranslationPolish(
        string original,
        GrammarCheckResult grammarOnlyResult,
        long jobId,
        bool immediate)
    {
        if (!_grammarScheduler.IsCurrentJob(jobId))
            return;

        _grammarPolishCts?.Cancel();
        var cts = new CancellationTokenSource();
        _grammarPolishCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                {
                    await Task.Delay(650, ct);
                }
                if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                    return;

                await Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                        return;
                    await RunHyMtBackTranslationPolishAsync(original, grammarOnlyResult, jobId, ct);
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private async Task RunHyMtBackTranslationPolishAsync(
        string original,
        GrammarCheckResult localResult,
        long jobId,
        CancellationToken ct)
    {
        async Task ApplyLocalFallbackAsync(string? statusText)
        {
            try
            {
                var fallback = await Task.Run(() => GrammarCheckService.ApplyIdiomaticPolish(localResult, ct), ct);
                if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                    return;
                GrammarResult = fallback;
                SelectedDiffHunk = fallback.Hunks.FirstOrDefault();
                if (!string.IsNullOrEmpty(statusText))
                    GrammarStatusText = statusText;
            }
            catch (OperationCanceledException) { }
        }

        if (BackendStatus != BackendStatus.Ready)
        {
            await ApplyLocalFallbackAsync(null);
            if (_grammarScheduler.IsCurrentJob(jobId))
                IsGrammarPolishing = false;
            return;
        }

        // 以本地正则纠错后的文本作为输入送入混元回译，避免拼写/硬伤干扰中间译文质量
        string inputForPolish = string.IsNullOrWhiteSpace(localResult.CorrectedText)
            ? original
            : localResult.CorrectedText;

        string detected = LanguageDetector.DetectScript(inputForPolish);
        string pivotCode = detected == "zh" ? "en" : "zh";
        string backCode = detected == "zh" ? "zh" : (detected == "en" ? "en" : detected);

        var srcLang = Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == backCode)
                   ?? Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == "en")
                   ?? Languages[0];
        var pivotLang = Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == pivotCode)
                     ?? Languages.FirstOrDefault(l => !l.IsAutoDetect && l.Code == "zh")
                     ?? Languages[0];

        IsGrammarPolishing = true;
        var sw = Stopwatch.StartNew();

        try
        {
            // Step 1/2: 原语种 -> 中间语种
            GrammarStatusText = $"🔄 混元回译润色 (1/2)：生成{pivotLang.ChineseName}中间译文...";
            string forwardPrompt = HunyuanPromptEngine.BuildPrompt(
                inputForPolish,
                srcLang,
                pivotLang,
                isDictionaryMode: false);

            var pivotSb = new StringBuilder();
            await foreach (var chunk in _translationService.TranslateStreamAsync(forwardPrompt, _config, ct, SelectedModel))
            {
                if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                    return;
                pivotSb.Append(chunk);
            }

            string pivotText = pivotSb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(pivotText))
            {
                await ApplyLocalFallbackAsync("混元回译返回为空，已回退至本地规则结果");
                return;
            }

            GrammarPivotText = $"中间译文 ({pivotLang.ChineseName})：{pivotText}";

            // Step 2/2: 中间语种 -> 回译至原语种（产出更地道的自然表达）
            GrammarStatusText = $"🔄 混元回译润色 (2/2)：回译为地道{srcLang.ChineseName}...";
            string backPrompt = HunyuanPromptEngine.BuildPrompt(
                pivotText,
                pivotLang,
                srcLang,
                isDictionaryMode: false);

            var backSb = new StringBuilder();
            await foreach (var chunk in _translationService.TranslateStreamAsync(backPrompt, _config, ct, SelectedModel))
            {
                if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                    return;
                backSb.Append(chunk);
            }

            if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                return;

            string backText = backSb.ToString().Trim();
            sw.Stop();

            if (!string.IsNullOrWhiteSpace(backText))
            {
                var merged = GrammarCheckService.MergeWithBackTranslation(original, localResult, backText);
                if (ct.IsCancellationRequested || !_grammarScheduler.IsCurrentJob(jobId))
                    return;
                GrammarResult = merged;
                SelectedDiffHunk = merged.Hunks.FirstOrDefault();
                GrammarStatusText = merged.HasChanges
                    ? $"✅ 混元回译润色完成 · 共 {merged.Hunks.Count} 处改进 · 耗时 {sw.Elapsed.TotalSeconds:F2}s"
                    : $"✅ 混元回译润色完成 · 表达已非常地道自然 · 耗时 {sw.Elapsed.TotalSeconds:F2}s";
            }
            else
            {
                await ApplyLocalFallbackAsync("混元回译结果为空，已回退至本地规则结果");
            }
        }
        catch (OperationCanceledException)
        {
            // 被新输入或用户切换抢占取消，静默返回
        }
        catch (Exception ex)
        {
            if (_grammarScheduler.IsCurrentJob(jobId))
            {
                await ApplyLocalFallbackAsync($"混元回译异常（已回退本地规则结果）：{ex.Message}");
            }
        }
        finally
        {
            if (_grammarScheduler.IsCurrentJob(jobId))
            {
                IsGrammarPolishing = false;
            }
        }
    }

    public void ApplyGrammarResult()
    {
        if (!_grammarResult.HasChanges) return;
        SourceText = _grammarResult.CorrectedText;
        GrammarStatusText = "✅ 已将修正后全文应用回输入框";
    }

    public void AcceptHunk(DiffHunk? hunk)
    {
        if (hunk == null || _grammarResult.Hunks.Count == 0) return;
        string updated = GrammarCheckService.ApplySingleHunk(_grammarResult, hunk.Index);
        IsStickyNoteOpen = false;
        if (!string.Equals(updated, SourceText, StringComparison.Ordinal))
        {
            SourceText = updated;
            GrammarStatusText = $"✅ 已采纳「{hunk.DisplayChange}」";
        }
    }

    public void DismissHunk(DiffHunk? hunk)
    {
        if (hunk == null || _grammarResult.Hunks.Count == 0) return;
        int currentIndex = hunk.Index;
        var nextResult = GrammarCheckService.DismissSingleHunk(_grammarResult, currentIndex);
        GrammarResult = nextResult;
        if (nextResult.Hunks.Count == 0)
        {
            SelectedDiffHunk = null;
            IsStickyNoteOpen = false;
        }
        else
        {
            int nextIndex = Math.Clamp(currentIndex, 0, nextResult.Hunks.Count - 1);
            SelectedDiffHunk = nextResult.Hunks[nextIndex];
        }
        GrammarStatusText = $"已忽略「{hunk.DisplayChange}」";
    }

    public void CopyGrammarResult()
    {
        try
        {
            if (!string.IsNullOrEmpty(_grammarResult.CorrectedText))
            {
                Clipboard.SetText(_grammarResult.CorrectedText);
                GrammarStatusText = "📋 已复制修正结果到剪贴板";
            }
        }
        catch { }
    }

    public void OpenStickyNote(DiffHunk hunk)
    {
        SelectedDiffHunk = hunk;
        IsStickyNoteOpen = true;
    }

    public void NavigateHunk(int delta)
    {
        if (_selectedDiffHunk == null || _grammarResult.Hunks.Count == 0) return;
        int nextIdx = Math.Clamp(_selectedDiffHunk.Index + delta, 0, _grammarResult.Hunks.Count - 1);
        SelectedDiffHunk = _grammarResult.Hunks[nextIdx];
    }

    public void Shutdown()
    {
        Volatile.Write(ref _isShuttingDown, true);
        lock (_logTimerLock)
        {
            if (!_logTimerDisposed)
            {
                _logTimerDisposed = true;
                _logRefreshTimer.Dispose();
            }
        }
        _realtimeDebounceCts?.Cancel();
        _translationCts?.Cancel();
        _grammarScheduler.Dispose();
        _grammarPolishCts?.Cancel();
        _downloadManager.Cancel();
        _backendManager.Dispose();
        _config.Save();
    }

    #endregion

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
