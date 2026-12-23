using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SDemo.App.Meeting.Contracts;

namespace SDemo.App.Meeting.Asr;

/// <summary>
/// 经 ModelHost 调用的转写 provider（Meeting 零模型凭证：只读 ModelHost 运行期文件与自己的 per-app token）。
/// 同时支持同步 /v1/audio/transcriptions（整文件）与 /v1/ext/asr/stream（实时增量 + 上下文修订）。
/// </summary>
public sealed class ModelHostAsrProvider : IStreamingAsrProvider
{
    public const string EngineId = "modelhost";
    public const string ModelEnvVar = "SDEMO_MODELHOST_ASR_MODEL";
    public const string RuntimeEnvVar = "SDEMO_MODELHOST_RUNTIME_FILE";
    public const string JobThresholdEnvVar = "SDEMO_MODELHOST_ASR_JOB_THRESHOLD_SECONDS";
    private const int DefaultJobThresholdSeconds = 120;

    private readonly HttpClient _http;
    private readonly string _model;

    public ModelHostAsrProvider(string? model = null)
    {
        _model = FirstNonEmpty(model, Environment.GetEnvironmentVariable(ModelEnvVar), "asr.local")!;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public string Id => EngineId;

    public string DefaultStreamModel => _model;

    public AsrCapabilities Capabilities { get; } = new(
        Timestamps: TimestampPrecision.Segment,
        Punctuation: PunctuationMode.Native,
        Languages: new[] { "zh", "en", "ja", "auto" },
        SupportsHotwords: true,
        NeedsVad: false,
        SupportsGpu: true,
        Endpoint: AsrEndpointKind.HttpLoopback);

    public IReadOnlyList<AsrModelPack> Packs { get; private set; } = Array.Empty<AsrModelPack>();

    public static string RuntimeFilePath =>
        Environment.GetEnvironmentVariable(RuntimeEnvVar)
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SDemo", "Hub", "apps", "sdemo.modelhost.json");

    public static bool TryDiscover(out string? apiBase, out string? token, out string? error)
    {
        apiBase = null;
        token = null;
        error = null;
        try
        {
            var path = RuntimeFilePath;
            if (!File.Exists(path))
            {
                error = $"找不到 ModelHost 运行期文件：{path}";
                return false;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            apiBase = root.TryGetProperty("apiBase", out var a) ? a.GetString() : null;
            var tokenDir = root.TryGetProperty("tokenDirectory", out var d) ? d.GetString() : null;
            if (string.IsNullOrWhiteSpace(apiBase) || string.IsNullOrWhiteSpace(tokenDir))
            {
                error = "ModelHost 运行期文件缺少 apiBase/tokenDirectory";
                return false;
            }

            var tokenPath = Path.Combine(tokenDir, "sdemo.meeting.token");
            if (!File.Exists(tokenPath))
            {
                error = $"找不到 Meeting 的 ModelHost token：{tokenPath}";
                return false;
            }

            token = File.ReadAllText(tokenPath).Trim();
            if (token.Length == 0)
            {
                error = "ModelHost token 文件为空";
                return false;
            }

            apiBase = apiBase.TrimEnd('/');
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            error = $"读取 ModelHost 运行期信息失败：{ex.Message}";
            return false;
        }
    }

    public AsrAvailability Probe()
    {
        if (!TryDiscover(out var apiBase, out var token, out var error))
            return AsrAvailability.No("ModelHost 不可用", error);

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(HttpMethod.Get, apiBase + "/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = _http.SendAsync(request, cts.Token).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                return AsrAvailability.No("ModelHost 拒绝访问", $"HTTP {(int)response.StatusCode}");

            var json = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out var id) && id.GetString() == _model)
                    {
                        Packs = new[]
                        {
                            new AsrModelPack(_model, $"ModelHost · {_model}", 0, TimestampPrecision.Segment,
                                Capabilities.Languages, Optional: false),
                        };
                        return AsrAvailability.Ok();
                    }
                }
            }

            return AsrAvailability.No("ModelHost 未授权该别名", $"当前 token 看不到 {_model}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return AsrAvailability.No("ModelHost 不可达", ex.Message);
        }
    }

    public async Task<AsrResult> TranscribeAsync(AsrJob job, IProgress<AsrProgress>? progress, CancellationToken ct)
    {
        if (!TryDiscover(out var apiBase, out var token, out var error))
            throw new MeetingException(MeetingErrorCodes.AsrUnavailable, error ?? "ModelHost 不可用");

        if (!WavFormatReader.TryRead(job.AudioPath, out var info, out var readError) || info is null)
            throw new MeetingException(MeetingErrorCodes.AudioUnreadable, $"音频无法解析：{readError}");

        var threshold = int.TryParse(Environment.GetEnvironmentVariable(JobThresholdEnvVar), out var configured) && configured > 0
            ? configured
            : DefaultJobThresholdSeconds;
        if (info.Seconds > threshold)
        {
            return await TranscribeViaJobAsync(apiBase!, token!, job, info, progress, ct).ConfigureAwait(false);
        }

        progress?.Report(new AsrProgress(5, TimeSpan.Zero, "uploading"));
        var bytes = await File.ReadAllBytesAsync(job.AudioPath, ct).ConfigureAwait(false);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", Path.GetFileName(job.AudioPath));
        form.Add(new StringContent(_model), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        if (!string.IsNullOrWhiteSpace(job.LanguageHint) && job.LanguageHint != "auto")
            form.Add(new StringContent(job.LanguageHint), "language");
        if (job.EffectiveHotwords.Count > 0)
            form.Add(new StringContent(string.Join(" ", job.EffectiveHotwords)), "prompt");

        using var request = new HttpRequestMessage(HttpMethod.Post, apiBase + "/audio/transcriptions") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new MeetingException(MeetingErrorCodes.AsrFailed, $"ModelHost 转写失败：HTTP {(int)response.StatusCode}");

        progress?.Report(new AsrProgress(90, TimeSpan.Zero, "parsing"));
        var segments = new List<AsrSegment>();
        string? language = null;
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            language = root.TryGetProperty("language", out var lang) ? lang.GetString() : null;
            var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in segs.EnumerateArray())
                {
                    var segText = seg.TryGetProperty("text", out var st) ? st.GetString() ?? "" : "";
                    if (segText.Length == 0) continue;
                    var start = seg.TryGetProperty("start", out var s) && s.TryGetDouble(out var sv) ? (int)Math.Round(sv * 1000) : 0;
                    var end = seg.TryGetProperty("end", out var e) && e.TryGetDouble(out var ev) ? (int)Math.Round(ev * 1000) : (int)info.DurationMs;
                    segments.Add(new AsrSegment(start, end, segText, null, language));
                }
            }

            if (segments.Count == 0 && !string.IsNullOrWhiteSpace(text))
                segments.Add(new AsrSegment(0, (int)info.DurationMs, text, null, language));
        }

        progress?.Report(new AsrProgress(100, TimeSpan.Zero, "done"));
        var result = new AsrResult(EngineId, _model, TimestampPrecision.Segment, segments,
            Array.Empty<AsrWarning>(), TimeSpan.Zero);
        return result;
    }

    private async Task<AsrResult> TranscribeViaJobAsync(
        string apiBase,
        string token,
        AsrJob job,
        WavFormat info,
        IProgress<AsrProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new AsrProgress(1, TimeSpan.Zero, "uploading"));
        var bytes = await File.ReadAllBytesAsync(job.AudioPath, ct).ConfigureAwait(false);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("audio.transcription"), "kind");
        form.Add(new StringContent(_model), "model");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", Path.GetFileName(job.AudioPath));
        if (!string.IsNullOrWhiteSpace(job.LanguageHint) && job.LanguageHint != "auto")
            form.Add(new StringContent(job.LanguageHint), "language");
        if (job.EffectiveHotwords.Count > 0)
            form.Add(new StringContent(string.Join(" ", job.EffectiveHotwords)), "prompt");

        string jobId;
        using (var create = new HttpRequestMessage(HttpMethod.Post, apiBase + "/ext/jobs") { Content = form })
        {
            create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(create, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new MeetingException(MeetingErrorCodes.AsrFailed, $"ModelHost 创建异步转写失败：HTTP {(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(body);
            jobId = doc.RootElement.GetProperty("id").GetString()
                    ?? throw new MeetingException(MeetingErrorCodes.AsrFailed, "ModelHost 未返回任务 id");
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(400, ct).ConfigureAwait(false);
                using var poll = new HttpRequestMessage(HttpMethod.Get, apiBase + "/ext/jobs/" + jobId);
                poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _http.SendAsync(poll, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new MeetingException(MeetingErrorCodes.AsrFailed, $"ModelHost 查询异步转写失败：HTTP {(int)response.StatusCode}");
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                var ratio = root.TryGetProperty("progress", out var p) && p.TryGetDouble(out var pv) ? pv : 0;
                progress?.Report(new AsrProgress(
                    Math.Clamp((int)(ratio * 100), 0, 99),
                    TimeSpan.Zero,
                    $"job {status}"));

                if (status == "succeeded")
                {
                    if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                        throw new MeetingException(MeetingErrorCodes.AsrFailed, "异步转写结果为空");
                    return ParseTranscriptionResult(result, info);
                }

                if (status == "cancelled")
                    throw new OperationCanceledException(ct);
                if (status == "failed")
                {
                    var message = root.TryGetProperty("error", out var err) && err.TryGetProperty("message", out var m)
                        ? m.GetString()
                        : "异步转写失败";
                    throw new MeetingException(MeetingErrorCodes.AsrFailed, $"ModelHost 异步转写失败：{message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            await TryCancelJobAsync(apiBase, token, jobId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryCancelJobAsync(string apiBase, string token, string jobId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var cancel = new HttpRequestMessage(HttpMethod.Post, $"{apiBase}/ext/jobs/{jobId}/cancel")
            {
                Content = new StringContent("", Encoding.UTF8, "application/json"),
            };
            cancel.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var _ = await _http.SendAsync(cancel, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 取消是尽力而为；应用侧已中止等待。
        }
    }

    private AsrResult ParseTranscriptionResult(JsonElement root, WavFormat info)
    {
        var language = root.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null;
        var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var segments = new List<AsrSegment>();
        if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
        {
            foreach (var seg in segs.EnumerateArray())
            {
                var segText = seg.TryGetProperty("text", out var st) ? st.GetString() ?? "" : "";
                if (segText.Length == 0) continue;
                var start = seg.TryGetProperty("start", out var s) && s.TryGetDouble(out var sv) ? (int)Math.Round(sv * 1000) : 0;
                var end = seg.TryGetProperty("end", out var e) && e.TryGetDouble(out var ev) ? (int)Math.Round(ev * 1000) : (int)info.DurationMs;
                segments.Add(new AsrSegment(start, end, segText, null, language));
            }
        }

        if (segments.Count == 0 && !string.IsNullOrWhiteSpace(text))
            segments.Add(new AsrSegment(0, (int)info.DurationMs, text, null, language));
        return new AsrResult(EngineId, _model, TimestampPrecision.Segment, segments,
            Array.Empty<AsrWarning>(), TimeSpan.Zero);
    }

    public async Task<IAsrStream> OpenStreamAsync(AsrStreamStart start, CancellationToken ct = default)
    {
        if (!TryDiscover(out var apiBase, out var token, out var error))
            throw new MeetingException(MeetingErrorCodes.AsrUnavailable, error ?? "ModelHost 不可用");

        var stream = new ModelHostAsrStream(apiBase + "/ext/asr/stream", token!, _model,
            start.Language, start.Prompt);
        await stream.StartAsync(ct).ConfigureAwait(false);
        return stream;
    }

    public void Dispose() => _http.Dispose();

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

internal sealed class ModelHostAsrStream : IAsrStream
{
    private readonly string _url;
    private readonly string _token;
    private readonly string _model;
    private readonly string? _language;
    private readonly string? _prompt;
    private readonly HttpClient _http;
    private readonly Channel<string> _outgoing = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<HttpResponseMessage>? _sendTask;
    private Task? _readTask;
    private HttpResponseMessage? _response;
    private int _disposed;

    public ModelHostAsrStream(string url, string token, string model, string? language, string? prompt)
    {
        _url = url;
        _token = token;
        _model = model;
        _language = language;
        _prompt = prompt;
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public event Action<AsrStreamUpdate>? Updated;

    public async Task StartAsync(CancellationToken ct)
    {
        WriteEvent(new { type = "start", model = _model, language = _language, prompt = _prompt, sampleRate = 16000, channels = 1, bits = 16 });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new ChannelNdjsonContent(_outgoing.Reader, _cts.Token),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        // 服务端先写 ready 再读 body，所以 SendAsync 会在请求体尚未结束时返回，可同时收发。
        var sendTask = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        _sendTask = sendTask;
        _response = await sendTask.WaitAsync(TimeSpan.FromSeconds(30), linked.Token).ConfigureAwait(false);
        if (!_response.IsSuccessStatusCode)
        {
            var status = (int)_response.StatusCode;
            _response.Dispose();
            throw new MeetingException(MeetingErrorCodes.AsrFailed, $"ModelHost 实时转写失败：HTTP {status}");
        }

        _readTask = Task.Run(() => ReadLoopAsync(_response, _cts.Token));
    }

    public void PushAudio(byte[] pcm)
    {
        if (pcm.Length == 0 || _disposed == 1) return;
        WriteEvent(new { type = "audio", pcm = Convert.ToBase64String(pcm) });
    }

    public async Task FinishAsync(CancellationToken ct = default)
    {
        if (_disposed == 1) return;
        WriteEvent(new { type = "end" });
        _outgoing.Writer.TryComplete();
        try
        {
            if (_readTask is not null)
                await _readTask.WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            await _done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 收尾超时不阻塞停录后的整文件转写。
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void WriteEvent(object payload)
    {
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
        _outgoing.Writer.TryWrite(json + "\n");
    }

    private async Task ReadLoopAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                    if (type == "done")
                    {
                        _done.TrySetResult();
                        continue;
                    }

                    if (type is "partial" or "final" or "error")
                    {
                        Updated?.Invoke(new AsrStreamUpdate(
                            type,
                            Str(root, "utteranceId") ?? "",
                            Int(root, "revision") ?? 0,
                            Int(root, "startMs") ?? 0,
                            Int(root, "endMs") ?? 0,
                            Str(root, "text") ?? "",
                            Str(root, "stableText"),
                            Str(root, "language"),
                            Str(root, "code")));
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || _disposed == 1)
        {
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException)
        {
        }
        finally
        {
            _done.TrySetResult();
        }
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt32(out var v) ? v : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _outgoing.Writer.TryComplete();
        _cts.Cancel();
        try { if (_readTask is not null) await _readTask.ConfigureAwait(false); } catch { }
        try { if (_sendTask is not null) await _sendTask.ConfigureAwait(false); } catch { }
        _response?.Dispose();
        _http.Dispose();
        _cts.Dispose();
    }

    private sealed class ChannelNdjsonContent(ChannelReader<string> reader, CancellationToken token) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await SerializeToStreamAsync(stream, context, token).ConfigureAwait(false);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken);
            await foreach (var line in reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
            {
                var bytes = Encoding.UTF8.GetBytes(line);
                await stream.WriteAsync(bytes, linked.Token).ConfigureAwait(false);
                await stream.FlushAsync(linked.Token).ConfigureAwait(false);
            }
        }
    }
}
