using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using SDemo.App.Meeting.Contracts;

namespace SDemo.App.Meeting.Asr;

/// <summary>
/// Qwen3-ASR 0.6B 升级档引擎：由 Meeting 管理一个本机 llama.cpp <c>llama-server.exe</c> 子进程
/// （必须同时加载 <c>--mmproj</c> 音频投影），HTTP 请求/解析复用 <see cref="ChatAudioProvider"/>。
///
/// 为什么不用 LM Studio 的 OpenAI 服务：实测它会静默丢弃音频（返回 200 + 空转写）；
/// 这里只借它缓存里的两份 GGUF，以及可选的随附 llama-server 可执行文件。
/// 配置优先级：显式参数 &gt; 环境变量（SDEMO_QWEN3_MODEL_DIR / SDEMO_LLAMA_SERVER）&gt; 常见位置自动发现。
/// </summary>
public sealed class Qwen3AsrProvider : IAsrProvider, IDisposable
{
    public const string EngineId = "qwen3-asr";
    public const string Alias = "qwen3-asr";
    public const string MainFileName = "Qwen3-ASR-0.6B-Q8_0.gguf";
    public const string MmprojFileName = "mmproj-Qwen3-ASR-0.6B-Q8_0.gguf";
    public const string ModelDirEnvVar = "SDEMO_QWEN3_MODEL_DIR";
    public const string ServerPathEnvVar = "SDEMO_LLAMA_SERVER";

    private const int DefaultContextSize = 8192;
    private const int ServerReadyTimeoutSeconds = 120;

    private readonly string? _requestedModelDir;
    private readonly string? _requestedServerPath;
    private readonly object _gate = new();
    private readonly Queue<string> _logLines = new();
    private readonly HttpClient _health = new() { Timeout = TimeSpan.FromSeconds(2) };

    private string? _resolvedModelDir;
    private string? _resolvedModelPath;
    private string? _resolvedMmprojPath;
    private string? _resolvedServerPath;
    private string? _resolveError;

    private Process? _server;
    private ChatAudioProvider? _delegate;
    private int _port;
    private bool _disposed;

    /// <param name="modelDir">显式模型目录（内含主 GGUF 与 mmproj）。</param>
    /// <param name="llamaServerPath">显式 llama-server.exe 路径（或所在目录）。</param>
    public Qwen3AsrProvider(string? modelDir = null, string? llamaServerPath = null)
    {
        _requestedModelDir = string.IsNullOrWhiteSpace(modelDir) ? null : modelDir.Trim();
        _requestedServerPath = string.IsNullOrWhiteSpace(llamaServerPath) ? null : llamaServerPath.Trim();
        ResolvePaths();
    }

    public string Id => EngineId;

    public AsrCapabilities Capabilities { get; } = new(
        Timestamps: TimestampPrecision.Segment,
        Punctuation: PunctuationMode.Native,
        Languages: new[] { "zh", "en", "ja", "auto" },
        SupportsHotwords: false,
        NeedsVad: true,
        SupportsGpu: false,
        Endpoint: AsrEndpointKind.HttpLoopback);

    public IReadOnlyList<AsrModelPack> Packs
    {
        get
        {
            var bytes = ExistingSize(_resolvedModelPath) + ExistingSize(_resolvedMmprojPath);
            return new[]
            {
                new AsrModelPack(
                    ModelPacks.Qwen3Asr06b,
                    "Qwen3-ASR 0.6B (Q8_0, GGUF + mmproj)",
                    bytes,
                    TimestampPrecision.Segment,
                    new[] { "zh", "en", "ja", "auto" },
                    Optional: true),
            };
        }
    }

    public string? ModelDir => _resolvedModelDir;
    public string? ModelPath => _resolvedModelPath;
    public string? MmprojPath => _resolvedMmprojPath;
    public string? ServerPath => _resolvedServerPath;

    public AsrAvailability Probe()
    {
        if (_resolvedModelPath is not null && _resolvedMmprojPath is not null && _resolvedServerPath is not null)
            return new AsrAvailability(true, null, $"{_resolvedModelDir} · {Path.GetFileName(_resolvedServerPath)}");

        if (_resolvedModelPath is null || _resolvedMmprojPath is null)
        {
            return AsrAvailability.No(
                "Qwen3-ASR 模型文件缺失",
                _resolveError ?? $"需要 {MainFileName} 与 {MmprojFileName}；可设置 {ModelDirEnvVar}，或用 --qwen-dir 指定目录");
        }

        return AsrAvailability.No(
            "llama-server 未找到",
            _resolveError ?? $"需要 llama-server.exe；可设置 {ServerPathEnvVar}，或用 --llama-server 指定路径");
    }

    public async Task<AsrResult> TranscribeAsync(AsrJob job, IProgress<AsrProgress>? progress, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var availability = Probe();
        if (!availability.Available)
            throw new MeetingException(MeetingErrorCodes.AsrUnavailable,
                $"{availability.Reason}{(string.IsNullOrWhiteSpace(availability.Detail) ? "" : $"（{availability.Detail}）")}");

        await EnsureServerAsync(ct).ConfigureAwait(false);
        var delegateProvider = _delegate
            ?? throw new MeetingException(MeetingErrorCodes.AsrFailed, "qwen3-asr 本地服务尚未启动");

        AsrResult result;
        try
        {
            result = await delegateProvider.TranscribeAsync(job, progress, ct).ConfigureAwait(false);
        }
        catch (Exception) when (_server is { HasExited: true })
        {
            throw new MeetingException(MeetingErrorCodes.AsrFailed,
                $"qwen3-asr 本地服务异常退出（{_server.ExitCode}）：{Tail()}");
        }

        return result with { EngineId = EngineId, ModelId = ModelPacks.Qwen3Asr06b };
    }

    // ── 路径解析 ────────────────────────────────────────────────────────

    private void ResolvePaths()
    {
        var modelDir = _requestedModelDir
                       ?? NonEmpty(Environment.GetEnvironmentVariable(ModelDirEnvVar))
                       ?? FindFirstModelDir();

        if (modelDir is not null)
        {
            _resolvedModelDir = modelDir;
            (_resolvedModelPath, _resolvedMmprojPath) = FindModelFiles(modelDir);
        }

        if (_resolvedModelPath is null || _resolvedMmprojPath is null)
        {
            _resolveError = modelDir is null
                ? $"找不到 Qwen3-ASR 模型目录（可设置 {ModelDirEnvVar} 或 --qwen-dir，或者把 {MainFileName} 与 {MmprojFileName} 放到模型目录）"
                : $"目录 {modelDir} 里缺少 {MainFileName} 或 {MmprojFileName}";
        }

        _resolvedServerPath = ResolveServerPath();
    }

    private static string? FindFirstModelDir()
    {
        var candidates = new List<string>
        {
            MeetingConstants.ResolveModelDir(),
        };

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var ggmlOrg = Path.Combine(home, ".lmstudio", "models", "ggml-org");
            candidates.Add(Path.Combine(ggmlOrg, "Qwen3-ASR-0.6B-GGUF"));

            try
            {
                if (Directory.Exists(ggmlOrg))
                {
                    candidates.AddRange(Directory.EnumerateDirectories(ggmlOrg, "*Qwen3-ASR*"));
                }
            }
            catch
            {
                // 自动发现失败不影响显式配置
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (main, mmproj) = FindModelFiles(candidate);
            if (main is not null && mmproj is not null) return candidate;
        }

        return null;
    }

    private static (string? Main, string? Mmproj) FindModelFiles(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return (null, null);

            var main = Path.Combine(dir, MainFileName);
            if (!File.Exists(main))
            {
                main = Directory.EnumerateFiles(dir, "*.gguf")
                    .Where(f => Path.GetFileName(f).Contains("Qwen3", StringComparison.OrdinalIgnoreCase)
                                && Path.GetFileName(f).Contains("ASR", StringComparison.OrdinalIgnoreCase)
                                && !Path.GetFileName(f).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => Path.GetFileName(f).Equals(MainFileName, StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault() ?? string.Empty;
            }

            var mmproj = Path.Combine(dir, MmprojFileName);
            if (!File.Exists(mmproj))
            {
                mmproj = Directory.EnumerateFiles(dir, "mmproj*.gguf")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault() ?? string.Empty;
            }

            return (File.Exists(main) ? Path.GetFullPath(main) : null,
                    File.Exists(mmproj) ? Path.GetFullPath(mmproj) : null);
        }
        catch
        {
            return (null, null);
        }
    }

    private string? ResolveServerPath()
    {
        var explicitPath = _requestedServerPath
                           ?? NonEmpty(Environment.GetEnvironmentVariable(ServerPathEnvVar));
        if (explicitPath is not null)
        {
            var candidate = NormalizeServerPath(explicitPath);
            if (candidate is not null) return candidate;
            _resolveError = $"指定的 llama-server 不存在：{explicitPath}";
            return null;
        }

        var baseDir = AppContext.BaseDirectory;
        var localCandidates = new[]
        {
            Path.Combine(baseDir, "llama-server.exe"),
            Path.Combine(baseDir, "llama-server", "llama-server.exe"),
            Path.Combine(baseDir, "tools", "llama-server", "llama-server.exe"),
        };

        foreach (var candidate in localCandidates)
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        // 兼容已有 LM Studio 的 llama.cpp 后端：只挑 CPU 版 llama-server.exe，不使用它的 OpenAI 服务。
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var backends = Path.Combine(home, ".lmstudio", "extensions", "backends");
            try
            {
                if (Directory.Exists(backends))
                {
                    var found = Directory.EnumerateDirectories(backends, "llama.cpp-*")
                        .Select(dir => new
                        {
                            Dir = dir,
                            Name = Path.GetFileName(dir),
                            Exe = Path.Combine(dir, "llama-server.exe"),
                        })
                        .Where(x => File.Exists(x.Exe))
                        // CPU 版优先（不依赖 CUDA / Vulkan 运行库）；同档取版本号更大的
                        .OrderBy(x => x.Name.StartsWith("llama.cpp-win-x86_64-avx2-", StringComparison.OrdinalIgnoreCase) ? 0
                                   : x.Name.Contains("vulkan", StringComparison.OrdinalIgnoreCase) ? 1
                                   : 2)
                        .ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(x => x.Exe)
                        .FirstOrDefault();

                    if (found is not null) return Path.GetFullPath(found);
                }
            }
            catch
            {
                // 自动发现失败不影响 Probe 给出明确原因
            }
        }

        return null;
    }

    private static string? NormalizeServerPath(string raw)
    {
        var path = raw.Trim().Trim('"');
        if (Directory.Exists(path)) path = Path.Combine(path, "llama-server.exe");
        return File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    // ── 子进程生命周期 ──────────────────────────────────────────────────

    private async Task EnsureServerAsync(CancellationToken ct)
    {
        if (_server is { HasExited: false } && _delegate is not null && _port > 0) return;

        StopServer();
        _port = FindFreePort();

        var process = new Process
        {
            StartInfo = BuildStartInfo(_resolvedServerPath!, _resolvedModelPath!, _resolvedMmprojPath!, _port),
            EnableRaisingEvents = true,
        };
        process.OutputDataReceived += (_, e) => AddLog(e.Data);
        process.ErrorDataReceived += (_, e) => AddLog(e.Data);

        try
        {
            if (!process.Start()) throw new InvalidOperationException("无法启动 llama-server 进程");
        }
        catch (Exception ex)
        {
            process.Dispose();
            throw new MeetingException(MeetingErrorCodes.AsrUnavailable,
                $"无法启动 llama-server：{ex.Message}（{_resolvedServerPath}）");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _server = process;

        try
        {
            await WaitUntilReadyAsync(process, _port, ct).ConfigureAwait(false);
        }
        catch
        {
            StopServer();
            throw;
        }

        _delegate = new ChatAudioProvider(
            $"http://127.0.0.1:{_port}",
            Alias,
            ChatAudioShape.OpenAiInputAudio,
            apiKey: null,
            allowRemote: false);
    }

    private static ProcessStartInfo BuildStartInfo(string serverPath, string modelPath, string mmprojPath, int port)
    {
        var threads = EnvInt("SDEMO_QWEN3_THREADS", Math.Clamp(Environment.ProcessorCount - 2, 1, 8));
        var ngl = EnvInt("SDEMO_QWEN3_NGL", 0);

        var info = new ProcessStartInfo
        {
            FileName = serverPath,
            WorkingDirectory = Path.GetDirectoryName(serverPath) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        AddArgs(info, "-m", modelPath);
        AddArgs(info, "--mmproj", mmprojPath);
        AddArgs(info, "--host", "127.0.0.1");
        AddArgs(info, "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddArgs(info, "--alias", Alias);
        AddArgs(info, "--jinja");
        AddArgs(info, "-ngl", ngl.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddArgs(info, "-c", DefaultContextSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddArgs(info, "-t", threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddArgs(info, "--no-webui");
        return info;
    }

    private static void AddArgs(ProcessStartInfo info, params string[] args)
    {
        foreach (var arg in args) info.ArgumentList.Add(arg);
    }

    private async Task WaitUntilReadyAsync(Process process, int port, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        var url = $"http://127.0.0.1:{port}/health";

        while (deadline.Elapsed < TimeSpan.FromSeconds(ServerReadyTimeoutSeconds))
        {
            ct.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                throw new MeetingException(MeetingErrorCodes.AsrUnavailable,
                    $"llama-server 启动失败（退出码 {process.ExitCode}）：{Tail()}");
            }

            try
            {
                using var response = await _health.GetAsync(url, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 进程仍在加载模型，继续等
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
        }

        throw new MeetingException(MeetingErrorCodes.AsrUnavailable,
            $"llama-server 在 {ServerReadyTimeoutSeconds} 秒内未就绪：{Tail()}");
    }

    private void AddLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_gate)
        {
            _logLines.Enqueue(line.Trim());
            while (_logLines.Count > 60) _logLines.Dequeue();
        }
    }

    private string Tail()
    {
        lock (_gate)
        {
            var lines = _logLines.TakeLast(6).ToArray();
            return lines.Length == 0 ? "(无日志输出)" : string.Join(" | ", lines);
        }
    }

    private void StopServer()
    {
        var delegateProvider = _delegate;
        _delegate = null;
        try { delegateProvider?.Dispose(); } catch { /* 释放失败不阻断 */ }

        var process = _server;
        _server = null;
        _port = 0;
        if (process is null) return;

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch
        {
            // 进程可能已退出
        }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static long ExistingSize(string? path) =>
        path is not null && File.Exists(path) ? new FileInfo(path).Length : 0;

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value >= 0 ? value : fallback;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopServer();
        _health.Dispose();
    }
}
