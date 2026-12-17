using System.Net;
using System.Text;
using System.Text.Json;
using SDemo.App.Meeting.Contracts;
using SDemo.App.Meeting.Core;

namespace SDemo.Meeting.Tests;

/// <summary>议题引用 → KB `/v1/refs` 登记/撤销（X-17）。</summary>
public sealed class KbRefSyncTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly MeetingRecord _meeting;
    private readonly MeetingDomainService _domain;

    public KbRefSyncTests()
    {
        _domain = new MeetingDomainService(_db.Session);
        var now = DateTimeOffset.UtcNow;
        _meeting = _db.Session.InsertMeeting(new MeetingRecord(
            MeetingIds.NewId(), "引用登记测试", MeetingKind.Weekly, now, null,
            MeetingStatus.Ready, null, now, now));
    }

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task 带版本的_KB_文档引用会登记到_v1_refs()
    {
        var topic = _domain.AddTopic(_meeting.Id, "部署方案", refs: new[]
        {
            "sdemo.kb/doc/01H9@v7",
            "sdemo.planner/todo/01HTODO",
        });
        var handler = new RecordingHandler();
        var service = CreateService(handler);

        var result = await service.SyncOnceAsync();

        Assert.False(result.Skipped);
        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.SkippedRefs);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.EndsWith("/v1/refs", request.Url);
        Assert.Equal("Bearer test-token", request.Authorization);

        using var doc = JsonDocument.Parse(request.Body);
        var root = doc.RootElement;
        Assert.Equal("sdemo.meeting", root.GetProperty("source").GetProperty("appId").GetString());
        Assert.Equal($"sdemo.meeting/topic/{topic.Id}", root.GetProperty("source").GetProperty("entityUri").GetString());
        Assert.Equal("sdemo.kb/doc/01H9@v7", root.GetProperty("to").GetString());
        Assert.Equal("mentions", root.GetProperty("rel").GetString());
    }

    [Fact]
    public async Task 重复同步是幂等的_不再发请求()
    {
        _domain.AddTopic(_meeting.Id, "部署方案", refs: new[] { "sdemo.kb/doc/01H9@v7" });
        var handler = new RecordingHandler();
        var service = CreateService(handler);

        await service.SyncOnceAsync();
        handler.Requests.Clear();
        var again = await service.SyncOnceAsync();

        Assert.Equal(0, again.Added);
        Assert.Equal(0, again.Removed);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task 改引用会撤销旧登记并登记新的_删议题会撤销()
    {
        var topic = _domain.AddTopic(_meeting.Id, "部署方案", refs: new[] { "sdemo.kb/doc/01H9@v7" });
        var handler = new RecordingHandler();
        var service = CreateService(handler);
        await service.SyncOnceAsync();
        handler.Requests.Clear();

        _domain.UpdateTopic(topic.Id, refs: new[] { "sdemo.kb/doc/02H9@v3" });
        var changed = await service.SyncOnceAsync();

        Assert.Equal(1, changed.Added);
        Assert.Equal(1, changed.Removed);
        Assert.Equal(2, handler.Requests.Count);
        var retract = Assert.Single(handler.Requests, r => r.Url.EndsWith("/v1/refs/retract"));
        Assert.Contains("sdemo.kb/doc/01H9@v7", retract.Body);
        var register = Assert.Single(handler.Requests, r => r.Url.EndsWith("/v1/refs"));
        Assert.Contains("sdemo.kb/doc/02H9@v3", register.Body);

        handler.Requests.Clear();
        _domain.RemoveTopic(topic.Id);
        var removed = await service.SyncOnceAsync();

        Assert.Equal(0, removed.Added);
        Assert.Equal(1, removed.Removed);
        var lastRetract = Assert.Single(handler.Requests);
        Assert.EndsWith("/v1/refs/retract", lastRetract.Url);
        Assert.Contains("sdemo.kb/doc/02H9@v3", lastRetract.Body);
    }

    [Fact]
    public async Task KB_未就绪时跳过且不报错()
    {
        _domain.AddTopic(_meeting.Id, "部署方案", refs: new[] { "sdemo.kb/doc/01H9@v7" });
        var handler = new RecordingHandler();
        var service = new KbRefSyncService(_db.Session, () => null, http: new HttpClient(handler));

        var result = await service.SyncOnceAsync();

        Assert.True(result.Skipped);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task KB_返回错误时保留快照下轮重试()
    {
        _domain.AddTopic(_meeting.Id, "部署方案", refs: new[] { "sdemo.kb/doc/01H9@v7" });
        var handler = new RecordingHandler { FailNext = true };
        var service = CreateService(handler);

        var failed = await service.SyncOnceAsync();
        Assert.Equal(0, failed.Added);
        Assert.Equal(0, failed.Removed);
        Assert.NotNull(failed.Message);

        // 第一次实际失败（handler 返回 500）：不应把快照写成"已登记"，下轮还会重试
        var handler2 = new RecordingHandler();
        var service2 = new KbRefSyncService(
            _db.Session,
            () => new KbConnection("http://127.0.0.1:18110", "test-token"),
            http: new HttpClient(handler2));

        var retried = await service2.SyncOnceAsync();

        Assert.Equal(1, retried.Added);
        Assert.Single(handler2.Requests);
    }

    private KbRefSyncService CreateService(HttpMessageHandler handler) => new(
        _db.Session,
        () => new KbConnection("http://127.0.0.1:18110", "test-token"),
        http: new HttpClient(handler));

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        public bool FailNext { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add(new CapturedRequest(
                request.Method.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString() ?? string.Empty,
                body));

            if (FailNext)
            {
                FailNext = false;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{\"error\":\"boom\"}", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed record CapturedRequest(string Method, string Url, string Authorization, string Body);
}
