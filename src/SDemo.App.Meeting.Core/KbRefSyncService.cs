using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SDemo.App.Meeting.Contracts;

namespace SDemo.App.Meeting.Core;

/// <summary>
/// 把会议的议题引用登记到 KB（<c>/v1/refs</c>），让影响面 / 引用保护在会议议题上成立。
/// 不引用 KB 工程，只走回环 HTTP；连接信息取 KB 的运行期文件与给本应用签发的 token。
///
/// 只登记指向 KB 文档、且带版本的引用（<c>sdemo.kb/doc/...@vN</c>）；其它 URI 暂不登记。
/// </summary>
public sealed class KbRefSyncService : IDisposable
{
    public const string StateKey = "kb.refs.state";
    public const string TopicRel = "mentions";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Storage.MeetingSession _session;
    private readonly Func<KbConnection?> _connectionFactory;
    private readonly Action<string>? _log;
    private readonly HttpClient _http;
    private bool _warnedMissingConfig;

    public KbRefSyncService(
        Storage.MeetingSession session,
        Func<KbConnection?>? connectionFactory = null,
        Action<string>? log = null,
        HttpClient? http = null)
    {
        _session = session;
        _connectionFactory = connectionFactory ?? (() => KbConnection.TryRead());
        _log = log;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task<KbRefSyncResult> SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        var connection = _connectionFactory();
        if (connection is null)
        {
            if (!_warnedMissingConfig)
            {
                _warnedMissingConfig = true;
                _log?.Invoke("KB 引用同步跳过：未找到 sdemo.kb 运行期配置或 sdemo.meeting token。");
            }

            return new KbRefSyncResult(true, 0, 0, 0, "KB 未就绪");
        }

        _warnedMissingConfig = false;

        var desired = BuildDesired(out var skipped);
        var previous = LoadState();
        var plan = BuildPlan(desired, previous);

        if (plan.Additions.Count == 0 && plan.Removals.Count == 0)
        {
            return new KbRefSyncResult(false, 0, 0, skipped, null);
        }

        var refsUrl = connection.BaseUrl.TrimEnd('/') + "/v1/refs";
        var added = 0;
        var removed = 0;
        var failures = 0;

        foreach (var (from, target) in plan.Additions)
        {
            if (await PostAsync(refsUrl, BuildPayload(from, target), connection, cancellationToken).ConfigureAwait(false))
                added++;
            else
                failures++;
        }

        foreach (var (from, target) in plan.Removals)
        {
            if (await PostAsync(refsUrl + "/retract", BuildPayload(from, target), connection, cancellationToken).ConfigureAwait(false))
                removed++;
            else
                failures++;
        }

        // 只有全部成功才推进快照；失败的下一轮重试（登记与撤销都是幂等的）。
        if (failures == 0)
        {
            SaveState(desired);
            if (added > 0 || removed > 0)
                _log?.Invoke($"KB 引用同步：+{added} -{removed}（来源 {desired.Count} 个）");
        }
        else
        {
            _log?.Invoke($"KB 引用同步部分失败：+{added} -{removed}，失败 {failures} 条，下轮重试。");
        }

        return new KbRefSyncResult(false, added, removed, skipped, failures == 0 ? null : $"{failures} 条失败");
    }

    /// <summary>议题实体 URI：<c>sdemo.meeting/topic/{topicId}</c>。</summary>
    public static string TopicUriOf(string topicId) => $"{MeetingConstants.AppId}/topic/{topicId}";

    /// <summary>从所有未删除会议的未删除议题收集期望登记集合。纯函数，便于测试。</summary>
    public static Dictionary<string, HashSet<KbRefTarget>> BuildDesired(
        IReadOnlyList<TopicRecord> topics,
        out int skipped)
    {
        skipped = 0;
        var desired = new Dictionary<string, HashSet<KbRefTarget>>(StringComparer.Ordinal);

        foreach (var topic in topics)
        {
            var from = TopicUriOf(topic.Id);
            foreach (var raw in topic.Refs)
            {
                var uri = (raw ?? string.Empty).Trim();
                if (!uri.StartsWith("sdemo.kb/doc/", StringComparison.Ordinal))
                {
                    skipped++;
                    continue;
                }

                if (!uri.Contains('@'))
                {
                    // 没有版本的引用登记进去会让影响面漂；跳过并在结果里计数。
                    skipped++;
                    continue;
                }

                if (!desired.TryGetValue(from, out var targets))
                {
                    targets = [];
                    desired[from] = targets;
                }

                targets.Add(new KbRefTarget(uri, TopicRel));
            }
        }

        return desired;
    }

    internal static KbRefPlan BuildPlan(
        Dictionary<string, HashSet<KbRefTarget>> desired,
        Dictionary<string, HashSet<KbRefTarget>> previous)
    {
        var additions = new List<(string From, KbRefTarget Target)>();
        var removals = new List<(string From, KbRefTarget Target)>();

        foreach (var from in desired.Keys.Union(previous.Keys, StringComparer.Ordinal))
        {
            desired.TryGetValue(from, out var wanted);
            previous.TryGetValue(from, out var existed);
            wanted ??= [];
            existed ??= [];

            foreach (var item in wanted.Except(existed))
                additions.Add((from, item));

            foreach (var item in existed.Except(wanted))
                removals.Add((from, item));
        }

        return new KbRefPlan(additions, removals);
    }

    private Dictionary<string, HashSet<KbRefTarget>> BuildDesired(out int skipped) =>
        BuildDesired(_session.ListAllTopics(), out skipped);

    private Dictionary<string, HashSet<KbRefTarget>> LoadState()
    {
        var json = _session.GetMeta(StateKey);
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, HashSet<KbRefTarget>>(StringComparer.Ordinal);

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<KbRefTarget>>>(json, JsonOptions) ?? [];
            return parsed.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToHashSet(),
                StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, HashSet<KbRefTarget>>(StringComparer.Ordinal);
        }
    }

    private void SaveState(Dictionary<string, HashSet<KbRefTarget>> desired)
    {
        var serializable = desired.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(item => item.To, StringComparer.Ordinal).ToList(),
            StringComparer.Ordinal);

        _session.SetMeta(StateKey, JsonSerializer.Serialize(serializable, JsonOptions));
    }

    private static object BuildPayload(string from, KbRefTarget target) => new
    {
        source = new
        {
            appId = MeetingConstants.AppId,
            entityUri = from,
            projectionVersion = 1,
        },
        to = target.To,
        rel = target.Rel,
    };

    private async Task<bool> PostAsync(string url, object payload, KbConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
            request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return true;

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _log?.Invoke($"KB 引用同步 HTTP {(int)response.StatusCode}：{url} {Trim(body)}");
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            _log?.Invoke($"KB 引用同步连接失败：{ex.Message}");
            return false;
        }
    }

    private static string Trim(string text) =>
        text.Length <= 200 ? text : text[..200] + "…";

    public void Dispose() => _http.Dispose();
}

public sealed record KbRefTarget(string To, string Rel);

public sealed record KbRefPlan(
    IReadOnlyList<(string From, KbRefTarget Target)> Additions,
    IReadOnlyList<(string From, KbRefTarget Target)> Removals);

public sealed record KbRefSyncResult(
    bool Skipped,
    int Added,
    int Removed,
    int SkippedRefs,
    string? Message);

/// <summary>后台循环：启动即同步一次，之后每 30 秒兜底；议题变化时立即触发。</summary>
public sealed class KbRefSyncLoop : IDisposable
{
    private readonly KbRefSyncService _service;
    private readonly MeetingDomainService _domain;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Task _task;

    public KbRefSyncLoop(
        Storage.MeetingSession session,
        MeetingDomainService domain,
        Action<string>? log = null,
        TimeSpan? interval = null)
    {
        _domain = domain;
        _log = log;
        _service = new KbRefSyncService(session, log: log);
        _domain.TopicsChanged += Wake;
        _task = Task.Run(() => RunAsync(interval ?? TimeSpan.FromSeconds(30), _cts.Token));
    }

    /// <summary>写操作后可主动触发一次；不需要等 30 秒轮询。</summary>
    public void Trigger() => _wake.Set();

    private void Wake() => _wake.Set();

    private async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _service.SyncOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // 同步失败不能影响主流程；日志里留痕即可。
                _log?.Invoke($"KB 引用同步异常：{ex.Message}");
            }

            try
            {
                _wake.Wait(interval, cancellationToken);
                _wake.Reset();
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        _domain.TopicsChanged -= Wake;
        _wake.Set();
        _cts.Cancel();
        try { _task.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        _service.Dispose();
        _wake.Dispose();
        _cts.Dispose();
    }
}
