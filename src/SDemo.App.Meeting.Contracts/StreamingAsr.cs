namespace SDemo.App.Meeting.Contracts;

/// <summary>实时转写开始事件参数。PCM 统一为 16 kHz / 单声道 / 16-bit 小端。</summary>
public sealed record AsrStreamStart(string? Model = null, string? Language = null, string? Prompt = null);

/// <summary>实时转写修订事件：同一 utteranceId 的新事件是整句替换（不是追加），UI 直接覆盖当前行。</summary>
public sealed record AsrStreamUpdate(
    string Kind,
    string UtteranceId,
    int Revision,
    int StartMs,
    int EndMs,
    string Text,
    string? StableText = null,
    string? Language = null,
    string? ErrorCode = null);

public interface IAsrStream : IAsyncDisposable
{
    event Action<AsrStreamUpdate>? Updated;

    /// <summary>非阻塞投递一段 16 kHz 单声道 s16le PCM；内部按顺序发送。</summary>
    void PushAudio(byte[] pcm);

    /// <summary>发送 end、等待服务端把所有未定稿句子定稿并关闭流。</summary>
    Task FinishAsync(CancellationToken ct = default);
}

/// <summary>支持实时转写的引擎（当前为 ModelHost）。</summary>
public interface IStreamingAsrProvider : IAsrProvider
{
    string? DefaultStreamModel { get; }

    Task<IAsrStream> OpenStreamAsync(AsrStreamStart start, CancellationToken ct = default);
}

/// <summary>实时转写界面快照里的一行已定稿文本。</summary>
public sealed record LiveTranscriptSegment(string UtteranceId, int StartMs, int EndMs, string Text, string? Language = null);
