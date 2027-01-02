using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BubuTranslar.Models;

namespace BubuTranslar.Services;

public enum BackendStatus
{
    Stopped,
    Loading,
    Ready,
    Error
}

public class BackendManager : IDisposable
{
    public BackendStatus Status { get; private set; } = BackendStatus.Stopped;
    public string StatusMessage { get; private set; } = "未启动";
    public ModelInfo? CurrentModel { get; private set; }

    public event Action<BackendStatus, string>? StatusChanged;
    public event Action<string>? LogReceived;

    private Process? _serverProcess;
    private readonly VulkanDeviceDiscovery _vulkan = new();
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly string[] _recentLogs = new string[MaxLogs];
    private int _logHead;
    private int _logCount;
    private readonly object _logLock = new();
    private const int MaxLogs = 500;
    private const int FileLogChannelCapacity = 8192;
    private const int FileLogFlushBatchSize = 256;
    private static readonly Regex OffloadedLayersRegex = new(@"\boffloaded (\d+)/\d+ layers to GPU\b", RegexOptions.Compiled);
    private readonly object _fileLogLock = new();
    private volatile bool _enableLogging;
    private Channel<string>? _fileLogChannel;
    private Task? _fileLogTask;
    private IntPtr _jobHandle = IntPtr.Zero;

    public IReadOnlyList<string> RecentLogs
    {
        get
        {
            lock (_logLock)
            {
                if (_logCount == 0) return [];
                var snapshot = new string[_logCount];
                int firstPart = Math.Min(_logCount, MaxLogs - _logHead);
                Array.Copy(_recentLogs, _logHead, snapshot, 0, firstPart);
                int secondPart = _logCount - firstPart;
                if (secondPart > 0)
                {
                    Array.Copy(_recentLogs, 0, snapshot, firstPart, secondPart);
                }
                return snapshot;
            }
        }
    }

    private volatile bool _isDisposed = false;
    public bool EnableLogging
    {
        get => _enableLogging;
        set
        {
            if (value)
            {
                StartFileLogger();
            }
            else
            {
                StopFileLogger();
            }
        }
    }
    public string ActiveBackendKernel { get; private set; } = string.Empty;
    public string ActiveEngine { get; private set; } = string.Empty;
    public int ActiveGpuLayers { get; private set; }

    public Task<VulkanInventory> ScanVulkanAsync() => _vulkan.ScanAsync();

    public BackendManager()
    {
        InitializeJobObject();
    }

    #region Windows Job Object (确保父进程退出时内核自动杀死后端子进程)

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryLimit;
        public UIntPtr PeakJobMemoryLimit;
    }

    private void InitializeJobObject()
    {
        try
        {
            _jobHandle = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = 0x00002000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr extendedInfoPtr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, extendedInfoPtr, false);
                SetInformationJobObject(_jobHandle, 9, extendedInfoPtr, (uint)length);
            }
            finally
            {
                Marshal.FreeHGlobal(extendedInfoPtr);
            }
        }
        catch (Exception ex)
        {
            AddLog($"[JobObject] 初始化失败: {ex.Message}");
        }
    }

    #endregion

    /// <summary>
    /// 扫描指定目录下的混元模型
    /// </summary>
    public static string ResolveModelDirectory(string? preferredDir = null)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates = [
            Path.Combine(baseDir, "models"),
            Path.Combine(baseDir, "MODEL"),
            Path.Combine(baseDir, "..", "..", "..", "models"),
            preferredDir ?? string.Empty
        ];

        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            try
            {
                string full = Path.GetFullPath(c);
                if (Directory.Exists(full) && Directory.GetFiles(full, "*.gguf").Length > 0)
                {
                    return full;
                }
            }
            catch { }
        }

        // 默认返回 exe 同级 models 目录
        string defaultLocal = Path.Combine(baseDir, "models");
        if (!Directory.Exists(defaultLocal)) Directory.CreateDirectory(defaultLocal);
        return defaultLocal;
    }

    /// <summary>
    /// 扫描指定目录下的混元模型
    /// </summary>
    public List<ModelInfo> DiscoverModels(string? modelDirectory = null)
    {
        var result = new List<ModelInfo>();
        string targetDir = ResolveModelDirectory(modelDirectory);
        if (!Directory.Exists(targetDir)) return result;

        try
        {
            foreach (var file in Directory.GetFiles(targetDir))
            {
                var info = CreateModelInfo(file, new FileInfo(file));
                if (info != null)
                {
                    result.Add(info);
                }
            }

            result.Sort((a, b) =>
            {
                int cmp = GetModelSortPriority(a).CompareTo(GetModelSortPriority(b));
                return cmp != 0 ? cmp : string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase);
            });
        }
        catch (Exception ex)
        {
            AddLog($"[扫描模型失败]: {ex.Message}");
        }

        return result;
    }

    private static int GetModelSortPriority(ModelInfo model)
    {
        int gen = model.FileName.Contains("Hy-MT3", StringComparison.OrdinalIgnoreCase) ? 0
            : model.FileName.Contains("Hy-MT2", StringComparison.OrdinalIgnoreCase) ? 1
            : 2;
        int rec = model.IsRecommended ? 0 : 1;
        return gen * 10 + rec;
    }

    private static ModelInfo? CreateModelInfo(string filePath, FileInfo fileInfo)
    {
        string fileName = fileInfo.Name;
        bool isGguf = fileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);

        if (fileName.Contains("1.25Bit", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains("2Bit", StringComparison.OrdinalIgnoreCase))
        {
            string bitLabel = fileName.Contains("1.25Bit", StringComparison.OrdinalIgnoreCase) ? "1.25Bit" : "2Bit";
            return new ModelInfo
            {
                Name = $"Hy-MT2 1.8B ({bitLabel} 极低功耗版)",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = $"腾讯 AngelSlim {bitLabel} 极批量化（需专用 AngelSlim 运行时）",
                Badge = bitLabel,
                IsRecommended = false,
                IsCompatible = false
            };
        }

        if (!isGguf)
        {
            if (fileInfo.Length <= 100L * 1024 * 1024) return null;
            return new ModelInfo
            {
                Name = $"混元模型 ({fileName[..Math.Min(8, fileName.Length)]}...)",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = $"备选模型文件 ({fileInfo.Length / (1024 * 1024)} MB)",
                Badge = "测试版",
                IsRecommended = false,
                IsCompatible = false
            };
        }

        bool isMt3 = fileName.Contains("Hy-MT3", StringComparison.OrdinalIgnoreCase) ||
                     fileName.Contains("MT3", StringComparison.OrdinalIgnoreCase);
        bool isMt2 = fileName.Contains("Hy-MT2", StringComparison.OrdinalIgnoreCase) ||
                     fileName.Contains("MT2", StringComparison.OrdinalIgnoreCase);
        bool isMt15 = fileName.Contains("MT1.5", StringComparison.OrdinalIgnoreCase);
        string family = isMt3 ? "Hy-MT3" : isMt2 ? "Hy-MT2" : isMt15 ? "HY-MT1.5" : "混元";

        if (fileName.Contains("30B", StringComparison.OrdinalIgnoreCase))
        {
            string quant = fileName.Contains("IQ2", StringComparison.OrdinalIgnoreCase) ? "IQ2 轻量"
                : fileName.Contains("Q8", StringComparison.OrdinalIgnoreCase) ? "Q8_0 无损"
                : "Q4 旗舰";
            return new ModelInfo
            {
                Name = $"{family} 30B-A3B ({quant})",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = "30B MoE 旗舰翻译模型（每次激活 3B 参数，支持 102 种语言）",
                Badge = "30B旗舰",
                IsRecommended = false,
                IsCompatible = true
            };
        }

        if (fileName.Contains("7B", StringComparison.OrdinalIgnoreCase))
        {
            string quant = fileName.Contains("IQ2", StringComparison.OrdinalIgnoreCase) ? "IQ2 轻量"
                : fileName.Contains("Q8", StringComparison.OrdinalIgnoreCase) ? "Q8_0 高保真"
                : "Q4 主力";
            return new ModelInfo
            {
                Name = $"{family} 7B ({quant})",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = isMt3
                    ? "三代 7B 稠密翻译大模型，长难句与专业文献翻译更强"
                    : "7B 参数大模型，专业级多语言翻译",
                Badge = "7B主力",
                IsRecommended = false,
                IsCompatible = true
            };
        }

        if (fileName.Contains("Q8", StringComparison.OrdinalIgnoreCase))
        {
            return new ModelInfo
            {
                Name = $"{family} 1.8B (Q8_0 高保真量化)",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = "8-bit 高保真量化，精度接近原生 FP16",
                Badge = "高保真",
                IsRecommended = false,
                IsCompatible = true
            };
        }

        if (fileName.Contains("Q6", StringComparison.OrdinalIgnoreCase))
        {
            return new ModelInfo
            {
                Name = $"{family} 1.8B (Q6_K 中高精度版)",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = "6-bit 中高精度量化版，保留更多上下文语义细节",
                Badge = "进阶",
                IsRecommended = false,
                IsCompatible = true
            };
        }

        if (fileName.Contains("Q4", StringComparison.OrdinalIgnoreCase))
        {
            return new ModelInfo
            {
                Name = $"{family} 1.8B (标准 Q4 量化)",
                FileName = fileName,
                FilePath = filePath,
                FileSizeBytes = fileInfo.Length,
                Description = isMt3
                    ? "三代官方推荐标准模型，支持 102 种语言及游戏/OCR 场景优化"
                    : "高精度标准推荐模型，兼顾翻译质量与速度",
                Badge = isMt3 ? "推荐" : "二代标准",
                IsRecommended = isMt3 || isMt2,
                IsCompatible = true
            };
        }

        return new ModelInfo
        {
            Name = Path.GetFileNameWithoutExtension(fileName),
            FileName = fileName,
            FilePath = filePath,
            FileSizeBytes = fileInfo.Length,
            Description = $"自定义混元模型 ({fileInfo.Length / (1024 * 1024)} MB)",
            Badge = "GGUF",
            IsRecommended = false,
            IsCompatible = true
        };
    }

    private CancellationTokenSource? _startCts;

    private static bool RequiresAngelSlim(ModelInfo model) =>
        model.FileName.Contains("1.25Bit", StringComparison.OrdinalIgnoreCase) ||
        model.FileName.Contains("2Bit", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 定位推理引擎可执行文件（支持标准引擎与 AngelSlim 专用引擎双后端）
    /// </summary>
    public string? ResolveServerBinaryPath(ModelInfo? model = null)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;

        // 如果是 AngelSlim 1.25-bit 或 2-bit 极批量化模型，优先寻找 AngelSlim 专用引擎
        if (model != null && RequiresAngelSlim(model))
        {
            string[] angelCandidates = [
                Path.Combine(baseDir, "runtimes", "angelslim", "llama-server.exe"),
                Path.Combine(baseDir, "runtimes", "angelslim", "angelslim-server.exe"),
                Path.Combine(baseDir, "..", "..", "..", "runtimes", "angelslim", "llama-server.exe")
            ];
            foreach (var ac in angelCandidates)
            {
                string full = Path.GetFullPath(ac);
                if (File.Exists(full)) return full;
            }
        }

        string[] candidates = [
            Path.Combine(baseDir, "runtimes", "llama", "llama-server.exe"),
            Path.Combine(baseDir, "..", "..", "..", "runtimes", "llama", "llama-server.exe"),
            Path.Combine(baseDir, "llama-server.exe")
        ];

        foreach (var c in candidates)
        {
            string full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }

        return null;
    }

    /// <summary>
    /// 启动或切换模型（立刻停止旧模型，异步启动新模型）
    /// </summary>
    public async Task<bool> StartBackendAsync(ModelInfo model, TranslationConfig config, CancellationToken ct = default)
    {
        // 1. 立刻中止正在进行的旧启动任务，并强制杀死老模型后端进程
        _startCts?.Cancel();
        _startCts?.Dispose();
        _startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _startCts.Token;

        CurrentModel = model;
        EnableLogging = config.EnableLogging;
        ActiveBackendKernel = string.Empty;
        ActiveEngine = string.Empty;
        ActiveGpuLayers = 0;
        StopBackend(); // 即刻停止老模型

        if (token.IsCancellationRequested) return false;

        if (!File.Exists(model.FilePath))
        {
            UpdateStatus(BackendStatus.Error, $"未找到模型文件: {model.FilePath}");
            return false;
        }

        int port = config.BackendPort;

        if (port is < 1 or > 65535)
        {
            UpdateStatus(BackendStatus.Error, "本地端口须在 1–65535 之间。");
            return false;
        }

        // 避免把占用同一端口的其他服务误判为本次启动的引擎。
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }
        catch (SocketException ex)
        {
            string reason = ex.SocketErrorCode == SocketError.AddressAlreadyInUse ? "已被占用" : $"不可用（{ex.SocketErrorCode}）";
            UpdateStatus(BackendStatus.Error, $"本地端口 {port} {reason}，请在设置中更换端口后重启引擎。");
            return false;
        }

        string? gpuProblem = null;
        bool specialModel = RequiresAngelSlim(model);
        if (specialModel && config.Engine == InferenceEngine.Vulkan)
        {
            UpdateStatus(BackendStatus.Error, "该低比特模型需要 AngelSlim 专用引擎，请选「自动」或「CPU」。");
            return false;
        }

        if (!specialModel && config.Engine is InferenceEngine.Auto or InferenceEngine.Vulkan)
        {
            UpdateStatus(BackendStatus.Loading, "正在检测 Vulkan 显卡…");
            var inventory = await ScanVulkanAsync();
            if (token.IsCancellationRequested) return false;

            // 优先选择预计能完整放下模型的显卡；同一层级优先独显，实际层数由 llama.cpp 适配。
            double preferredFreeMiB = new FileInfo(model.FilePath).Length / 1048576.0 + 512;
            IEnumerable<VulkanAdapter> devices = inventory.Devices
                .OrderByDescending(device => device.FreeMiB >= preferredFreeMiB)
                .ThenByDescending(device => device.Dedicated)
                .ThenByDescending(device => device.FreeMiB);
            bool pinned = config.Engine == InferenceEngine.Vulkan && !string.IsNullOrWhiteSpace(config.VulkanDevice);
            if (pinned)
                devices = devices.Where(device => device.Key == config.VulkanDevice);

            string? vulkanPath = VulkanDeviceDiscovery.ResolveServer();
            gpuProblem = inventory.Problem ?? (pinned ? "所选 Vulkan 显卡当前不可用。" : "没有可用的 Vulkan 显卡。");
            if (vulkanPath != null)
            {
                foreach (var device in devices)
                {
                    if (await StartEngineAsync(model, config, vulkanPath, device, false, null, token)) return true;
                    if (token.IsCancellationRequested) return false;
                    gpuProblem = StatusMessage;
                    AddLog($"[Vulkan 启动失败] {device.Name}：{gpuProblem}");
                }
            }

            if (config.Engine == InferenceEngine.Vulkan)
            {
                UpdateStatus(BackendStatus.Error, gpuProblem);
                return false;
            }
            AddLog($"[自动回退 CPU] {gpuProblem}");
        }

        string? cpuPath = ResolveServerBinaryPath(model);
        if (cpuPath == null)
        {
            UpdateStatus(BackendStatus.Error, "未找到 CPU 引擎运行时文件。");
            return false;
        }

        bool angelSlim = specialModel && string.Equals(Path.GetFileName(Path.GetDirectoryName(cpuPath)), "angelslim", StringComparison.OrdinalIgnoreCase);
        if (specialModel && !angelSlim)
            AddLog("该低比特模型需要 AngelSlim 专用引擎。可以改用标准 Q4_K_M 模型。");

        return await StartEngineAsync(model, config, cpuPath, null, angelSlim, gpuProblem, token);
    }

    private async Task<bool> StartEngineAsync(ModelInfo model, TranslationConfig config, string binaryPath,
        VulkanAdapter? device, bool angelSlim, string? gpuProblem, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        ActiveBackendKernel = string.Empty;
        string engineName = device != null ? $"Vulkan · {device.Name}" : angelSlim ? "AngelSlim" : "CPU";
        UpdateStatus(BackendStatus.Loading, $"正在用 {engineName} 加载模型…");
        AddLog($"[启动引擎] {binaryPath}");
        AddLog($"[加载模型] {model.FilePath} ({model.FileSizeFormatted})");

        int port = config.BackendPort;
        int threads = config.Threads > 0 ? config.Threads : Math.Max(2, Environment.ProcessorCount - 1);
        int ctx = config.ContextSize > 0 ? config.ContextSize : 2048;
        string gpuLayers = device == null ? (angelSlim ? config.GpuLayers.ToString() : "0") :
            config.GpuLayers > 0 ? config.GpuLayers.ToString() : "auto";
        var psi = new ProcessStartInfo
        {
            FileName = binaryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(binaryPath)
        };
        foreach (string arg in new[] { "-m", model.FilePath, "--host", "127.0.0.1",
                 "--port", port.ToString(), "-c", ctx.ToString(), "-t", threads.ToString(),
                 "-ngl", gpuLayers.ToString() })
        {
            psi.ArgumentList.Add(arg);
        }
        if (!angelSlim)
        {
            psi.ArgumentList.Add("--reasoning");
            psi.ArgumentList.Add("off");
        }
        if (device != null)
        {
            foreach (string arg in new[] { "--device", device.Id, "--log-verbosity", "4", "--fit-target", "256" })
                psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var offloaded = device == null ? null : new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _serverProcess = process;
        bool IsCurrent() => ReferenceEquals(_serverProcess, process) && !token.IsCancellationRequested;
        void Observe(string line)
        {
            AddLog(line);
            DetectKernelFromLog(line);
            if (offloaded != null && !offloaded.Task.IsCompleted)
            {
                var match = OffloadedLayersRegex.Match(line);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int count))
                    offloaded.TrySetResult(count);
            }
        }
        try
        {
            process.OutputDataReceived += (_, e) =>
            {
                if (IsCurrent() && !string.IsNullOrEmpty(e.Data))
                {
                    Observe(e.Data);
                    if (e.Data.Contains("failed to load model", StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateStatus(BackendStatus.Error, "模型加载失败：该模型格式与当前引擎不兼容（如非标准 1.25Bit 极端量化），请选择推荐的 Q4_K_M 模型。");
                    }
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (IsCurrent() && !string.IsNullOrEmpty(e.Data))
                {
                    Observe(e.Data);
                    if (e.Data.Contains("offset", StringComparison.OrdinalIgnoreCase) && e.Data.Contains("expected", StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateStatus(BackendStatus.Error, "该模型采用腾讯 STQ1_0 极批量化，需专版 PR #22836 引擎 (待官方合并)。推荐切换至运行极佳的 Q4 官方标准版。");
                    }
                    else if (e.Data.Contains("failed to load model", StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateStatus(BackendStatus.Error, "模型加载失败：该模型格式与当前引擎不兼容，请选择推荐的 Q4_K_M 模型。");
                    }
                }
            };

            process.Exited += (_, _) =>
            {
                if (IsCurrent() && Status == BackendStatus.Ready)
                {
                    UpdateStatus(BackendStatus.Error, "后端引擎意外退出，请重启引擎或查看运行日志。");
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                if (_jobHandle != IntPtr.Zero)
                {
                    AssignProcessToJobObject(_jobHandle, process.Handle);
                }
            }
            catch (Exception ex)
            {
                AddLog($"[JobObject 提示]: {ex.Message}");
            }

            // 探针轮询 /health 接口（大模型按体积放宽加载等待上限）
            TimeSpan healthTimeout = model.FileSizeBytes > 6L * 1024 * 1024 * 1024
                ? TimeSpan.FromSeconds(120)
                : TimeSpan.FromSeconds(30);
            bool isHealthy = await WaitForHealthAsync(process, port, healthTimeout, token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return false;

            if (isHealthy && !process.HasExited && Status != BackendStatus.Error)
            {
                int layers = 0;
                if (offloaded != null)
                {
                    try { layers = await offloaded.Task.WaitAsync(TimeSpan.FromSeconds(1), token); }
                    catch (TimeoutException) { }
                    if (!IsCurrent()) return false;
                    if (layers == 0)
                    {
                        UpdateStatus(BackendStatus.Error, $"{device!.Name} 未能卸载模型层。请检查可用显存或降低上下文长度。");
                        StopBackend(silent: true);
                        return false;
                    }
                    if (process.HasExited)
                    {
                        UpdateStatus(BackendStatus.Error, "Vulkan 引擎在加载后退出，请查看引擎日志。");
                        StopBackend(silent: true);
                        return false;
                    }
                }
                ActiveGpuLayers = layers;
                ActiveEngine = gpuProblem != null ? "CPU · 自动回退" : engineName;
                string detail = gpuProblem != null ? $" · {gpuProblem}" : layers > 0 ? $" · 卸载 {layers} 层" : "";
                UpdateStatus(BackendStatus.Ready, $"引擎就绪 · {ActiveEngine}{detail}");
                return true;
            }
            else
            {
                if (Status != BackendStatus.Error)
                {
                    UpdateStatus(BackendStatus.Error, process.HasExited
                        ? $"后端启动时退出（代码 {process.ExitCode}），请查看运行日志。"
                        : "等待模型就绪超时，请查看运行日志或尝试较小的模型。");
                }
                StopBackend(silent: true);
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_serverProcess, process)) StopBackend();
            return false;
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                UpdateStatus(BackendStatus.Error, $"启动后端异常: {ex.Message}");
                AddLog($"[启动异常]: {ex}");
                StopBackend(silent: true);
            }
            return false;
        }
    }

    private async Task<bool> WaitForHealthAsync(Process process, int port, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string url = $"http://127.0.0.1:{port}/health";

        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_serverProcess, process) || process.HasExited || Status == BackendStatus.Error)
            {
                return false;
            }

            try
            {
                using var resp = await _httpClient.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (body.RootElement.ValueKind == JsonValueKind.Object &&
                        body.RootElement.TryGetProperty("status", out var status) &&
                        status.ValueKind == JsonValueKind.String && status.GetString() == "ok")
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                // 等待中，继续轮询
            }

            await Task.Delay(400, ct);
        }

        return false;
    }

    public void StopBackend(bool silent = false)
    {
        try
        {
            if (_serverProcess != null)
            {
                var process = _serverProcess;
                _serverProcess = null;
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(1000);
                    }
                }
                catch { }
                finally
                {
                    process.Dispose();
                }
            }

            if (!silent && !_isDisposed)
            {
                UpdateStatus(BackendStatus.Stopped, "引擎已停止");
            }
        }
        catch { }
    }

    private void UpdateStatus(BackendStatus status, string message)
    {
        try
        {
            Status = status;
            StatusMessage = message;
            AddLog($"[状态变更] {status}: {message}");
            if (!_isDisposed)
            {
                StatusChanged?.Invoke(status, message);
            }
        }
        catch { }
    }

    private void AddLog(string line)
    {
        if (_isDisposed) return;
        try
        {
            string formatted = $"[{DateTime.Now:HH:mm:ss}] {line}";
            lock (_logLock)
            {
                if (_logCount < MaxLogs)
                {
                    int writeIndex = (_logHead + _logCount) % MaxLogs;
                    _recentLogs[writeIndex] = formatted;
                    _logCount++;
                }
                else
                {
                    _recentLogs[_logHead] = formatted;
                    _logHead = (_logHead + 1) % MaxLogs;
                }
            }

            if (_enableLogging)
            {
                _fileLogChannel?.Writer.TryWrite(formatted);
            }

            if (!_isDisposed)
            {
                LogReceived?.Invoke(line);
            }
        }
        catch { }
    }

    private void StartFileLogger()
    {
        lock (_fileLogLock)
        {
            if (_isDisposed || _enableLogging) return;
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(FileLogChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _fileLogChannel = channel;
            _fileLogTask = Task.Run(() => RunFileLogWriterAsync(channel.Reader));
            _enableLogging = true;
        }
    }

    private void StopFileLogger()
    {
        Channel<string>? channel;
        Task? writerTask;
        lock (_fileLogLock)
        {
            _enableLogging = false;
            channel = _fileLogChannel;
            writerTask = _fileLogTask;
            _fileLogChannel = null;
            _fileLogTask = null;
        }

        channel?.Writer.TryComplete();
        if (writerTask != null)
        {
            try
            {
                writerTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch { }
        }
    }

    private static async Task RunFileLogWriterAsync(ChannelReader<string> reader)
    {
        StreamWriter? writer = null;
        try
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? AppContext.BaseDirectory;
            string logPath = Path.Combine(baseDir, "backend.log");

            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                if (writer == null)
                {
                    var stream = new FileStream(
                        logPath,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.ReadWrite,
                        bufferSize: 16384,
                        useAsync: true);
                    writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16384);
                }

                int batchCount = 0;
                while (reader.TryRead(out string? entry))
                {
                    await writer.WriteLineAsync(entry).ConfigureAwait(false);
                    batchCount++;
                    if (batchCount >= FileLogFlushBatchSize)
                    {
                        await writer.FlushAsync().ConfigureAwait(false);
                        batchCount = 0;
                    }
                }

                if (batchCount > 0)
                {
                    await writer.FlushAsync().ConfigureAwait(false);
                }
            }
        }
        catch { }
        finally
        {
            if (writer != null)
            {
                try
                {
                    await writer.FlushAsync().ConfigureAwait(false);
                    await writer.DisposeAsync().ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private void DetectKernelFromLog(string data)
    {
        if (string.IsNullOrEmpty(data)) return;

        if (data.Contains("ggml-cpu-", StringComparison.OrdinalIgnoreCase) ||
            data.Contains("loaded library", StringComparison.OrdinalIgnoreCase) ||
            data.Contains("AVX", StringComparison.OrdinalIgnoreCase))
        {
            if (data.Contains("icelake", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (IceLake/TigerLake 满血加速)";
            else if (data.Contains("skylakex", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (Skylake-X 满血加速)";
            else if (data.Contains("zen4", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (AMD Zen4/5 满血加速)";
            else if (data.Contains("sapphirerapids", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (SapphireRapids 满血加速)";
            else if (data.Contains("cannonlake", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (CannonLake 满血加速)";
            else if (data.Contains("cascadelake", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (CascadeLake 满血加速)";
            else if (data.Contains("cooperlake", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 (CooperLake 满血加速)";
            else if (data.Contains("alderlake", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "🚀 AVX2 (AlderLake/RaptorLake 混合架构加速)";
            else if (data.Contains("haswell", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "🚀 AVX2 (Haswell/CoffeeLake 经典加速)";
            else if (data.Contains("sse42", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "SSE4.2 基础模式";
            else if (data.Contains("AVX512 = 1", StringComparison.OrdinalIgnoreCase))
                ActiveBackendKernel = "⚡ AVX-512 满血加速";
            else if (data.Contains("AVX2 = 1", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(ActiveBackendKernel))
                ActiveBackendKernel = "🚀 AVX2 高速加速";
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _startCts?.Cancel();
        _startCts?.Dispose();
        StopBackend(silent: true);
        StopFileLogger();
        try { _httpClient.Dispose(); } catch { }
        if (_jobHandle != IntPtr.Zero)
        {
            try { CloseHandle(_jobHandle); } catch { }
            _jobHandle = IntPtr.Zero;
        }
        GC.SuppressFinalize(this);
    }
}
