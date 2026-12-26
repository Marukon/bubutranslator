using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using BubuTranslar.Models;
using BubuTranslar.Services;

namespace BubuTranslar.ViewModels;

internal sealed record InferenceParameters(int Threads, int ContextSize, int BackendPort, int GpuLayers,
    InferenceEngine Engine, string VulkanDevice)
{
    public static InferenceParameters From(TranslationConfig config)
        => new(config.Threads, config.ContextSize, config.BackendPort, config.GpuLayers,
            config.Engine, config.VulkanDevice ?? string.Empty);

    public void CopyTo(TranslationConfig config)
    {
        config.Threads = Threads;
        config.ContextSize = ContextSize;
        config.BackendPort = BackendPort;
        config.GpuLayers = GpuLayers;
        config.Engine = Engine;
        config.VulkanDevice = VulkanDevice;
    }
}

internal sealed record InferenceApplyResult(bool Applied, string Message, bool HasError = false);
public sealed record EngineChoice(InferenceEngine Value, string Label);
public sealed record AdapterChoice(string Key, string Label);

public sealed class InferenceSettingsViewModel : INotifyPropertyChanged
{
    private readonly Func<InferenceParameters, Task<InferenceApplyResult>> _apply;
    private readonly Func<bool> _hasModel;
    private InferenceParameters _applied;
    private InferenceParameters? _validDraft;
    private string? _validation;
    private InferenceApplyResult? _feedback;
    private string _threads = "", _context = "", _port = "", _gpu = "";
    private InferenceEngine _engine;
    private string _device = "";
    private VulkanInventory? _inventory;
    private bool _isApplying;

    internal InferenceSettingsViewModel(TranslationConfig config, int recommendedThreads,
        Func<bool> hasModel, Func<InferenceParameters, Task<InferenceApplyResult>> apply)
    {
        _applied = InferenceParameters.From(config);
        _hasModel = hasModel;
        _apply = apply;
        RecommendedThreads = recommendedThreads;
        ApplyCommand = new RelayCommand(async _ => await ApplyAsync(), _ => CanEdit && _validDraft != null);
        RecommendCommand = new RelayCommand(_ => SetDraft(_applied with
        {
            Threads = recommendedThreads, ContextSize = 2048, GpuLayers = 0, Engine = Engine, VulkanDevice = VulkanDevice
        }, preservePort: true), _ => CanEdit);
        RevertCommand = new RelayCommand(_ => SetDraft(_applied), _ => CanEdit && HasChanges);
        SetDraft(_applied);
    }

    public int RecommendedThreads { get; }
    public IReadOnlyList<EngineChoice> EngineChoices { get; } =
        [new(InferenceEngine.Auto, "自动"), new(InferenceEngine.Cpu, "CPU"), new(InferenceEngine.Vulkan, "GPU（Vulkan）")];

    public IReadOnlyList<AdapterChoice> AdapterChoices { get; private set; } = [new("", "自动选择")];
    public InferenceEngine Engine
    {
        get => _engine;
        set
        {
            if (_engine == value) return;
            _engine = value;
            if (value == InferenceEngine.Cpu &&
                (!int.TryParse(_gpu, out int layers) || (layers < 0 && layers != _applied.GpuLayers)))
            {
                _gpu = _applied.GpuLayers.ToString();
                Changed(nameof(GpuLayers));
            }
            Changed(nameof(Engine));
            Changed(nameof(AdapterSelection));
            Changed(nameof(CanSelectAdapter));
            Changed(nameof(UsesGpuTuning));
            Changed(nameof(EngineHint));
            ValidateDraft();
        }
    }
    public string VulkanDevice
    {
        get => _device;
        set
        {
            if (value == null || _device == value) return;
            _device = value;
            Changed(nameof(VulkanDevice));
            Changed(nameof(AdapterSelection));
            ValidateDraft();
        }
    }
    public string AdapterSelection
    {
        get => Engine == InferenceEngine.Vulkan ? VulkanDevice : string.Empty;
        set { if (Engine == InferenceEngine.Vulkan) VulkanDevice = value; }
    }
    public bool CanSelectAdapter => Engine == InferenceEngine.Vulkan && CanEdit;
    public bool UsesGpuTuning => Engine != InferenceEngine.Cpu && CanEdit;
    public string EngineHint => Engine switch
    {
        InferenceEngine.Cpu => "只用 CPU 推理。",
        InferenceEngine.Vulkan => _inventory?.Problem ?? "可指定显卡，也可交给程序选择。",
        _ => _inventory?.Problem is { } problem ? $"{problem} 将使用 CPU。" : "优先使用合适的显卡，GPU 无法加载时切回 CPU。"
    };
    public string Threads { get => _threads; set => Edit(ref _threads, value); }
    public string ContextSize { get => _context; set => Edit(ref _context, value); }
    public string BackendPort { get => _port; set => Edit(ref _port, value); }
    public string GpuLayers { get => _gpu; set => Edit(ref _gpu, value); }
    public bool IsApplying => _isApplying;
    public bool CanEdit => !_isApplying;
    public bool HasChanges => _validDraft != _applied;
    public bool HasError => _validation != null || _feedback?.HasError == true;
    public string ApplyLabel => _isApplying ? "正在应用…" : !_hasModel() ? "保存设置" : HasChanges ? "应用并重启" : "重启引擎";
    public string Feedback => _isApplying ? "正在重新加载模型…" :
        _validation ?? _feedback?.Message ?? (HasChanges ? "有未应用的修改" : "没有待应用的修改");

    public ICommand ApplyCommand { get; }
    public ICommand RecommendCommand { get; }
    public ICommand RevertCommand { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void NotifyModelChanged() => Changed(nameof(ApplyLabel));

    internal void SetVulkanInventory(VulkanInventory inventory)
    {
        _inventory = inventory;
        RefreshAdapters();
    }

    private void RefreshAdapters()
    {
        var choices = new List<AdapterChoice> { new("", "自动选择") };
        if (_inventory != null)
            choices.AddRange(_inventory.Devices.Select(device => new AdapterChoice(device.Key, device.Key)));
        if (_device.Length > 0 && !choices.Any(device => device.Key == _device))
            choices.Add(new(_device, _inventory == null ? _device : $"{_device}（不可用）"));
        AdapterChoices = choices;
        Changed(nameof(AdapterChoices));
        Changed(nameof(VulkanDevice));
        Changed(nameof(AdapterSelection));
        Changed(nameof(EngineHint));
    }

    private void SetDraft(InferenceParameters values, bool preservePort = false)
    {
        _threads = values.Threads.ToString();
        _context = values.ContextSize.ToString();
        if (!preservePort) _port = values.BackendPort.ToString();
        _gpu = values.GpuLayers.ToString();
        _engine = values.Engine;
        _device = values.VulkanDevice;
        RefreshAdapters();
        Changed(nameof(Engine));
        foreach (var name in new[] { nameof(Threads), nameof(ContextSize), nameof(BackendPort), nameof(GpuLayers) })
            Changed(name);
        ValidateDraft();
    }

    private void Edit(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        Changed(name);
        ValidateDraft();
    }

    private void ValidateDraft()
    {
        _feedback = null;
        _validDraft = null;
        if (!int.TryParse(Threads, out var threads) || (threads < 0 && threads != _applied.Threads))
            _validation = "CPU 线程数请输入 0 或正整数。";
        else if (!int.TryParse(ContextSize, out var context) || (context < 0 && context != _applied.ContextSize))
            _validation = "上下文长度请输入 0 或正整数。";
        else if (!int.TryParse(BackendPort, out var port) || port is < 1 or > 65535)
            _validation = "本地端口请输入 1–65535 之间的整数。";
        else if (!int.TryParse(GpuLayers, out var gpu) || (gpu < 0 && gpu != _applied.GpuLayers))
            _validation = "GPU 卸载层数请输入 0 或正整数。";
        else
        {
            _validation = null;
            _validDraft = new(threads, context, port, gpu, Engine, VulkanDevice);
        }
        RefreshActions();
    }

    private async Task ApplyAsync()
    {
        if (_isApplying || _validDraft is not { } values) return;
        _feedback = null;
        _isApplying = true;
        RefreshActions();
        try
        {
            _feedback = await _apply(values);
            if (_feedback.Applied) _applied = values;
        }
        catch (Exception ex)
        {
            _feedback = new(false, $"应用失败：{ex.Message}", HasError: true);
        }
        finally
        {
            _isApplying = false;
            RefreshActions();
        }
    }

    private void RefreshActions()
    {
        foreach (var name in new[] { nameof(IsApplying), nameof(CanEdit), nameof(CanSelectAdapter), nameof(UsesGpuTuning), nameof(HasChanges), nameof(HasError),
                     nameof(ApplyLabel), nameof(Feedback) })
            Changed(name);
        CommandManager.InvalidateRequerySuggested();
    }

    private void Changed(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
